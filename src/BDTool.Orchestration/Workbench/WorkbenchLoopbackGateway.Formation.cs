using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BDTool.Contracts;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Workspace;
using BDTool.Core.Formation;
using BDTool.Core.Workspace;

namespace BDTool.Orchestration.Workbench;

public sealed partial class WorkbenchLoopbackGateway
{
    private const int MaxSubagentDispatchDepth = 2;
    private static readonly TimeSpan SubagentTurnTimeout = TimeSpan.FromMinutes(3);
    private static readonly AsyncLocal<int> s_subagentDispatchDepth = new();
    private readonly FileWorkspaceLeaseService _leaseService = new();
    private readonly ConcurrentDictionary<string, SubagentDispatchRecord> _subagentDispatches = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _pendingTurnStartBarriers = new(StringComparer.Ordinal);

    private async Task<WorkbenchSeatSubagentsResponseDto> ReadSeatSubagentsAsync(
        string seatId,
        CancellationToken cancellationToken)
    {
        WorkbenchSeatSessionDto seat;
        WorkbenchThreadGroupDto? group;
        WorkbenchWorkspaceDto? workspace;
        List<WorkbenchSeatSessionDto> groupSeats;
        Dictionary<string, ActiveTurn> activeTurnsSnapshot;

        lock (_seatGate)
        {
            seat = RequireSeat(seatId);
            group = _store.FindGroup(seat.GroupId);
            workspace = _store.FindWorkspace(seat.WorkspaceId);
            groupSeats = group is not null ? _store.ListSeats(group.Id) : [];
            activeTurnsSnapshot = new Dictionary<string, ActiveTurn>(_activeTurns, StringComparer.Ordinal);
        }

        var services = workspace is not null ? ResolveWorkspaceServices(workspace.Id) : null;
        var formationRunId = group?.FormationRunId;
        FormationData? formation = null;

        if (services is not null)
        {
            if (!string.IsNullOrWhiteSpace(formationRunId))
            {
                var res = await services.Formation.GetFormationAsync(formationRunId, includeReceipts: false, cancellationToken).ConfigureAwait(false);
                if (res.Status == OperationStatus.Completed)
                {
                    formation = res.Data;
                }
            }
            else
            {
                var listRes = await services.Formation.ListFormationsAsync(cancellationToken).ConfigureAwait(false);
                var activeSummary = listRes.Data.Formations
                    .FirstOrDefault(f => string.Equals(f.Status, FormationStatuses.InProgress, StringComparison.OrdinalIgnoreCase))
                    ?? listRes.Data.Formations.FirstOrDefault();
                if (activeSummary is not null)
                {
                    var res = await services.Formation.GetFormationAsync(activeSummary.Id, includeReceipts: false, cancellationToken).ConfigureAwait(false);
                    if (res.Status == OperationStatus.Completed)
                    {
                        formation = res.Data;
                        formationRunId = formation.Id;
                    }
                }
            }
        }

        var activeLeases = new List<WorkspaceLeaseEntry>();
        ActivityReviewEvidence activityEvidence = new();
        var gitChangedFiles = new List<string>();
        if (workspace is not null && Directory.Exists(workspace.RootPath))
        {
            var leaseRes = await _leaseService.ExecuteAsync(new WorkspaceLeaseRequest
            {
                ProjectPath = workspace.RootPath,
                Action = "list",
                DryRun = true
            }, cancellationToken).ConfigureAwait(false);
            activeLeases = leaseRes.Leases;

            if (formation is not null || string.Equals(group?.Kind, "formation", StringComparison.OrdinalIgnoreCase))
            {
                activityEvidence = await FormationCollaborationTraceBuilder.ReadRecentActivityEvidenceAsync(
                    workspace.RootPath,
                    15,
                    cancellationToken).ConfigureAwait(false);
                if (workspace.IsGitRepository)
                {
                    try
                    {
                        var gitSnapshot = await _git.GetStatusAsync(workspace, cancellationToken).ConfigureAwait(false);
                        gitChangedFiles = gitSnapshot.Files.Select(f => f.Path).ToList();
                    }
                    catch
                    {
                        // 忽略 Git 读取异常，避免影响编队视图轮询。
                    }
                }
            }
        }

        var cards = new List<WorkbenchSeatSubagentCardDto>();
        var coveredFormationSeatIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var peer in groupSeats)
        {
            var isRunning = activeTurnsSnapshot.ContainsKey(peer.Id) || peer.Running;
            var matchedFormationSeat = FindMatchingFormationSeat(formation, peer.FormationMemberId, peer.Id);
            if (matchedFormationSeat is not null)
            {
                coveredFormationSeatIds.Add(matchedFormationSeat.Id);
            }

            var role = matchedFormationSeat?.Role.ToLowerInvariant()
                ?? peer.FormationMemberId?.Split(':', '-')[0].ToLowerInvariant()
                ?? "executor";
            var matchedTask = FindMatchingTask(formation, matchedFormationSeat?.Id, peer.FormationMemberId, peer.Id, matchedFormationSeat?.ActiveTaskId);
            var heldLeases = activeLeases
                .Where(l => MatchesSeatIdentity(l.HolderId, matchedFormationSeat?.Id, peer.FormationMemberId, peer.Id))
                .Select(l => l.RelativePath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var changedPaths = CollectSeatChangedPaths(formation, matchedFormationSeat?.Id, peer.FormationMemberId, peer.Id);
            var items = _store.ListItems(peer.Id);
            var receipts = _store.ListReceipts(peer.Id);
            var lastPreview = BuildTranscriptPreview(items);
            var state = MapMemberCardState(isRunning, matchedTask);
            var stage = BuildStageLabel(isRunning, role, matchedTask);
            var progressNow = BuildProgressSummary(isRunning, matchedTask, heldLeases);
            var detail = BuildCardDetail(role, peer.Model, matchedTask, heldLeases, changedPaths);
            var messageCount = items.Count(i => string.Equals(i.Kind, "userMessage", StringComparison.OrdinalIgnoreCase)
                || string.Equals(i.Kind, "assistantMessage", StringComparison.OrdinalIgnoreCase));
            var toolCallCount = items.Count(i => string.Equals(i.Kind, "toolCall", StringComparison.OrdinalIgnoreCase));
            var attentionCount = CountSeatAttention(items, receipts)
                + (string.Equals(state, "attention", StringComparison.Ordinal) || string.Equals(state, "failed", StringComparison.Ordinal) ? 1 : 0);
            if (attentionCount > 0 && string.Equals(state, "idle", StringComparison.Ordinal))
            {
                state = "attention";
            }

            cards.Add(new WorkbenchSeatSubagentCardDto(
                Id: "formation:" + peer.Id,
                Source: "formation",
                State: state,
                Title: peer.Title,
                AgentName: RoleDisplayName(role),
                Provider: peer.Provider,
                AvatarUrl: null,
                Stage: stage,
                Detail: detail,
                OutputPreview: lastPreview,
                ChildSessionId: peer.ExternalSessionId,
                ProgressNow: progressNow,
                SeatId: peer.Id,
                StartedAt: peer.CreatedAt,
                UpdatedAt: items.LastOrDefault()?.UpdatedAt ?? peer.UpdatedAt,
                Role: role,
                TaskId: matchedTask?.Id,
                TaskTitle: matchedTask?.Title,
                TaskState: matchedTask?.State,
                HeldLeases: heldLeases,
                ChangedPaths: changedPaths,
                InstanceId: peer.InstanceId,
                Model: string.IsNullOrWhiteSpace(peer.Model) ? null : peer.Model,
                Thinking: string.IsNullOrWhiteSpace(peer.Thinking) ? null : peer.Thinking,
                PermissionMode: peer.PermissionMode,
                WorkingDirectory: peer.WorkingDirectory,
                MessageCount: messageCount,
                ToolCallCount: toolCallCount,
                AttentionCount: attentionCount,
                TaskDescription: BuildTaskDescription(matchedTask),
                LastError: ExtractLastError(items, receipts)));
        }

        if (formation is not null)
        {
            foreach (var fSeat in formation.Seats)
            {
                if (coveredFormationSeatIds.Contains(fSeat.Id))
                {
                    continue;
                }

                var role = fSeat.Role.ToLowerInvariant();
                var matchedTask = FindMatchingTask(formation, fSeat.Id, null, null, fSeat.ActiveTaskId);
                var linkedSeat = FindLinkedWorkbenchSeat(groupSeats, fSeat);
                if (linkedSeat is not null && cards.Any(c => string.Equals(c.SeatId, linkedSeat.Id, StringComparison.Ordinal)))
                {
                    continue;
                }

                var isRunning = (linkedSeat is not null && (activeTurnsSnapshot.ContainsKey(linkedSeat.Id) || linkedSeat.Running))
                    || (matchedTask is not null && matchedTask.State is FormationTaskStates.Running or FormationTaskStates.ManualInProgress);
                var heldLeases = activeLeases
                    .Where(l => MatchesSeatIdentity(l.HolderId, fSeat.Id, null, linkedSeat?.Id))
                    .Select(l => l.RelativePath)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var changedPaths = CollectSeatChangedPaths(formation, fSeat.Id, null, linkedSeat?.Id);
                var linkedItems = linkedSeat is not null ? _store.ListItems(linkedSeat.Id) : [];
                var linkedReceipts = linkedSeat is not null ? _store.ListReceipts(linkedSeat.Id) : [];
                var state = MapMemberCardState(isRunning, matchedTask);
                var attentionCount = CountSeatAttention(linkedItems, linkedReceipts)
                    + (string.Equals(state, "attention", StringComparison.Ordinal) || string.Equals(state, "failed", StringComparison.Ordinal) ? 1 : 0);

                cards.Add(new WorkbenchSeatSubagentCardDto(
                    Id: "formation:" + fSeat.Id,
                    Source: "formation",
                    State: state,
                    Title: string.IsNullOrWhiteSpace(fSeat.DisplayName) ? fSeat.Id : fSeat.DisplayName,
                    AgentName: RoleDisplayName(role),
                    Provider: linkedSeat?.Provider,
                    AvatarUrl: null,
                    Stage: BuildStageLabel(isRunning, role, matchedTask),
                    Detail: BuildCardDetail(role, !string.IsNullOrWhiteSpace(linkedSeat?.Model) ? linkedSeat.Model : fSeat.Model, matchedTask, heldLeases, changedPaths),
                    OutputPreview: matchedTask?.Submissions.LastOrDefault()?.Summary ?? BuildTranscriptPreview(linkedItems),
                    ChildSessionId: string.IsNullOrWhiteSpace(fSeat.SessionId) ? null : fSeat.SessionId,
                    ProgressNow: BuildProgressSummary(isRunning, matchedTask, heldLeases),
                    SeatId: linkedSeat?.Id,
                    StartedAt: formation.CreatedAt,
                    UpdatedAt: matchedTask?.UpdatedAt ?? linkedSeat?.UpdatedAt ?? formation.UpdatedAt,
                    Role: role,
                    TaskId: matchedTask?.Id,
                    TaskTitle: matchedTask?.Title,
                    TaskState: matchedTask?.State,
                    HeldLeases: heldLeases,
                    ChangedPaths: changedPaths,
                    InstanceId: linkedSeat?.InstanceId,
                    Model: !string.IsNullOrWhiteSpace(linkedSeat?.Model) ? linkedSeat.Model : (string.IsNullOrWhiteSpace(fSeat.Model) ? null : fSeat.Model),
                    Thinking: !string.IsNullOrWhiteSpace(linkedSeat?.Thinking) ? linkedSeat.Thinking : (string.IsNullOrWhiteSpace(fSeat.Effort) ? null : fSeat.Effort),
                    PermissionMode: linkedSeat?.PermissionMode,
                    WorkingDirectory: linkedSeat?.WorkingDirectory ?? workspace?.RootPath,
                    MessageCount: linkedItems.Count(i => string.Equals(i.Kind, "userMessage", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(i.Kind, "assistantMessage", StringComparison.OrdinalIgnoreCase)),
                    ToolCallCount: linkedItems.Count(i => string.Equals(i.Kind, "toolCall", StringComparison.OrdinalIgnoreCase)),
                    AttentionCount: attentionCount,
                    TaskDescription: BuildTaskDescription(matchedTask),
                    LastError: ExtractLastError(linkedItems, linkedReceipts)));
            }
        }

        AppendNativeToolSubagentCards(seatId, cards);

        var trace = formation is not null
            ? FormationCollaborationTraceBuilder.BuildTrace(formation)
            : new List<FormationCollaborationEvent>();

        FormationReviewBundleData? reviewBundle = null;
        if (formation is not null || string.Equals(group?.Kind, "formation", StringComparison.OrdinalIgnoreCase))
        {
            reviewBundle = BuildLightweightReviewBundle(formation, trace, activeLeases, activityEvidence, gitChangedFiles);
        }

        var runningCount = cards.Count(c => string.Equals(c.State, "running", StringComparison.Ordinal));
        return new WorkbenchSeatSubagentsResponseDto(
            SeatId: seatId,
            RunningCount: runningCount,
            TotalCount: cards.Count,
            Cards: cards,
            UpdatedAt: DateTimeOffset.UtcNow,
            FormationRunId: formationRunId,
            FormationObjective: formation?.Objective ?? group?.Title,
            FormationStatus: formation?.Status ?? (group?.Archived == true ? FormationStatuses.Archived : null),
            CollaborationTrace: trace,
            ActiveLeases: activeLeases,
            ReviewBundle: reviewBundle);
    }

    private async Task<WorkbenchSubagentContextResponseDto> ReadSubagentContextAsync(
        string seatId,
        string subagentId,
        CancellationToken cancellationToken)
    {
        var snapshot = await ReadSeatSubagentsAsync(seatId, cancellationToken).ConfigureAwait(false);
        var card = snapshot.Cards.FirstOrDefault(c =>
            string.Equals(c.Id, subagentId, StringComparison.Ordinal) ||
            string.Equals(c.SeatId, subagentId, StringComparison.Ordinal));
        if (card is null)
        {
            throw NotFound("子智能体或编队成员不存在");
        }

        List<WorkbenchTranscriptItemDto> items;
        if (!string.IsNullOrWhiteSpace(card.SeatId))
        {
            items = _store.ListItems(card.SeatId);
        }
        else if (string.Equals(card.Source, "native", StringComparison.Ordinal))
        {
            items = BuildNativeSubagentItems(seatId, card);
        }
        else
        {
            items = [];
        }

        var sb = new StringBuilder();
        sb.AppendLine($"- **席位角色**: {RoleDisplayName(card.Role)}");
        sb.AppendLine($"- **当前阶段**: {card.Stage}");
        if (!string.IsNullOrWhiteSpace(card.InstanceId))
        {
            sb.AppendLine($"- **执行实例**: `{card.Provider}:{card.InstanceId}`");
        }
        if (!string.IsNullOrWhiteSpace(card.Model))
        {
            sb.AppendLine($"- **模型**: `{card.Model}`");
        }
        if (!string.IsNullOrWhiteSpace(card.Thinking))
        {
            sb.AppendLine($"- **思考档位**: `{card.Thinking}`");
        }
        if (!string.IsNullOrWhiteSpace(card.PermissionMode))
        {
            sb.AppendLine($"- **权限模式**: `{card.PermissionMode}`");
        }
        if (!string.IsNullOrWhiteSpace(card.TaskTitle))
        {
            sb.AppendLine($"- **关联任务**: {card.TaskTitle} (`{card.TaskState}`)");
        }
        if (!string.IsNullOrWhiteSpace(card.TaskDescription))
        {
            sb.AppendLine($"- **任务说明**: {card.TaskDescription}");
        }
        if (card.HeldLeases is { Count: > 0 })
        {
            sb.AppendLine($"- **持有写租约**: {string.Join(", ", card.HeldLeases.Select(p => $"`{p}`"))}");
        }
        if (card.ChangedPaths is { Count: > 0 })
        {
            sb.AppendLine($"- **已声明改动文件**: {string.Join(", ", card.ChangedPaths.Select(p => $"`{p}`"))}");
        }
        if (!string.IsNullOrWhiteSpace(card.LastError))
        {
            sb.AppendLine($"- **最近异常**: {card.LastError}");
        }
        if (!string.IsNullOrWhiteSpace(card.Detail))
        {
            sb.AppendLine();
            sb.AppendLine(card.Detail);
        }

        var sourceLabel = string.Equals(card.Source, "native", StringComparison.Ordinal)
            ? $"原生子代理 · {card.AgentName}"
            : $"编队成员 · {RoleDisplayName(card.Role)}";

        return new WorkbenchSubagentContextResponseDto(
            Card: card,
            Items: items,
            Summary: sb.ToString().Trim(),
            SourceLabel: sourceLabel,
            UpdatedAt: DateTimeOffset.UtcNow);
    }

    private async Task<object> EnsureSubagentSeatSessionAsync(
        string seatId,
        string subagentId,
        CancellationToken cancellationToken)
    {
        var snapshot = await ReadSeatSubagentsAsync(seatId, cancellationToken).ConfigureAwait(false);
        var card = snapshot.Cards.FirstOrDefault(c =>
            string.Equals(c.Id, subagentId, StringComparison.Ordinal) ||
            string.Equals(c.SeatId, subagentId, StringComparison.Ordinal));
        if (card is null)
        {
            throw NotFound("子智能体或编队成员不存在");
        }

        if (!string.IsNullOrWhiteSpace(card.SeatId))
        {
            var existing = _store.FindSeat(card.SeatId);
            if (existing is not null)
            {
                return new
                {
                    group = _store.FindGroup(existing.GroupId),
                    seat = WithActiveTurn(existing),
                    card
                };
            }
        }

        WorkbenchSeatSessionDto hostSeat;
        WorkbenchThreadGroupDto? group;
        WorkbenchWorkspaceDto workspace;
        lock (_seatGate)
        {
            hostSeat = RequireSeat(seatId);
            group = _store.FindGroup(hostSeat.GroupId);
            workspace = RequireWorkspace(hostSeat.WorkspaceId);
            if (group is null || !string.Equals(group.Kind, "formation", StringComparison.OrdinalIgnoreCase))
            {
                var runId = snapshot.FormationRunId ?? ("fmt-" + Guid.NewGuid().ToString("N")[..8]);
                var now = DateTimeOffset.UtcNow;
                group = new WorkbenchThreadGroupDto(
                    "grp-" + runId,
                    workspace.Id,
                    "formation",
                    snapshot.FormationObjective ?? card.Title,
                    runId,
                    false,
                    now,
                    now);
                _store.SaveGroup(group);
            }
        }

        var backendId = !string.IsNullOrWhiteSpace(card.InstanceId)
            ? WorkbenchWorkspaceStore.MapWireToBackend(card.Provider ?? "dsh", card.InstanceId)
            : WorkbenchWorkspaceStore.MapWireToBackend(hostSeat.Provider, hostSeat.InstanceId);
        var (wireProvider, wireInstanceId) = WorkbenchWorkspaceStore.MapBackendToWire(backendId);
        var (profId, _) = ResolveModelSelection(card.Model, null);
        var defaultPermission = WorkbenchWorkspaceStore.MapWireToPermission(card.PermissionMode ?? _store.ReadPreferences().DefaultPermissionMode);
        var createdSession = _agentWorkbench.CreateSession(workspace.RootPath, card.Title, backendId, profId ?? string.Empty, defaultPermission);
        var memberId = subagentId.StartsWith("formation:", StringComparison.Ordinal)
            ? subagentId["formation:".Length..]
            : subagentId;
        var tsNow = DateTimeOffset.UtcNow;
        var newSeat = new WorkbenchSeatSessionDto(
            createdSession.SessionId,
            group.Id,
            workspace.Id,
            wireProvider,
            wireInstanceId,
            createdSession.SessionId,
            card.Title,
            card.Model ?? string.Empty,
            card.Thinking ?? string.Empty,
            "workbench",
            memberId,
            WorkbenchWorkspaceStore.MapPermissionToWire(defaultPermission),
            false,
            null,
            workspace.RootPath,
            false,
            false,
            0,
            tsNow,
            tsNow);

        lock (_seatGate)
        {
            _store.SaveSeat(newSeat);
        }

        if (!string.IsNullOrWhiteSpace(card.TaskDescription) && !string.IsNullOrWhiteSpace(card.OutputPreview))
        {
            var turnId = "seed-" + Guid.NewGuid().ToString("N")[..8];
            lock (_seatGate)
            {
                var events = new List<WorkbenchEventEnvelopeDto>();
                AppendItemLocked(new WorkbenchTranscriptItemDto(
                    turnId + ":user",
                    newSeat.Id,
                    turnId,
                    "userMessage",
                    "completed",
                    card.TaskDescription,
                    null,
                    null,
                    0,
                    tsNow), "item.upsert", events);
                AppendItemLocked(new WorkbenchTranscriptItemDto(
                    turnId + ":assistant",
                    newSeat.Id,
                    turnId,
                    "assistantMessage",
                    "completed",
                    card.OutputPreview,
                    null,
                    null,
                    0,
                    tsNow), "item.upsert", events);
            }
        }

        var refreshed = await ReadSeatSubagentsAsync(seatId, cancellationToken).ConfigureAwait(false);
        var updatedCard = refreshed.Cards.FirstOrDefault(c => string.Equals(c.SeatId, newSeat.Id, StringComparison.Ordinal))
            ?? (card with { SeatId = newSeat.Id, ChildSessionId = newSeat.Id });

        return new
        {
            group,
            seat = WithActiveTurn(newSeat),
            card = updatedCard
        };
    }

    private async Task<object> SendSubagentMessageAsync(
        string seatId,
        string subagentId,
        JsonElement body,
        CancellationToken cancellationToken)
    {
        var snapshot = await ReadSeatSubagentsAsync(seatId, cancellationToken).ConfigureAwait(false);
        var card = snapshot.Cards.FirstOrDefault(c =>
            string.Equals(c.Id, subagentId, StringComparison.Ordinal) ||
            string.Equals(c.SeatId, subagentId, StringComparison.Ordinal));
        if (card is null)
        {
            throw NotFound("子智能体或编队成员不存在");
        }

        var targetSeatId = card.SeatId;
        if (string.IsNullOrWhiteSpace(targetSeatId))
        {
            await EnsureSubagentSeatSessionAsync(seatId, subagentId, cancellationToken).ConfigureAwait(false);
            var after = await ReadSeatSubagentsAsync(seatId, cancellationToken).ConfigureAwait(false);
            targetSeatId = after.Cards.FirstOrDefault(c =>
                string.Equals(c.Id, subagentId, StringComparison.Ordinal) ||
                string.Equals(c.SeatId, subagentId, StringComparison.Ordinal))?.SeatId
                ?? throw Conflict("无法为该子智能体创建对话席位");
        }

        return QueueMessage(targetSeatId, body);
    }

    private Task AwaitTurnStartBarrierAsync(string seatId, CancellationToken cancellationToken)
    {
        return _pendingTurnStartBarriers.TryGetValue(seatId, out var barrier)
            ? barrier.WaitAsync(cancellationToken)
            : Task.CompletedTask;
    }

    private void CancelTurnIfMatches(string seatId, string turnId)
    {
        lock (_seatGate)
        {
            if (_activeTurns.TryGetValue(seatId, out var turn)
                && string.Equals(turn.TurnId, turnId, StringComparison.Ordinal))
            {
                turn.Cancel();
            }
        }
    }

    private async Task<string> HandleSubagentToolFromTurnAsync(
        string callerSeatId,
        DirectLlmAgentRunner.SubagentToolRequest req,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(req);

        return req.ToolName switch
        {
            "subagent__dispatch" => await DispatchSubagentCoreAsync(
                callerSeatId,
                req.SeatId,
                req.Prompt,
                req.Role,
                req.FormationId,
                req.TaskId,
                req.Async,
                cancellationToken).ConfigureAwait(false),
            "subagent__status" => BuildSubagentStatusJson(req.DispatchId),
            "subagent__wait" => await WaitForSubagentsAsync(req, cancellationToken).ConfigureAwait(false),
            "subagent__cancel" => CancelSubagentDispatch(req.DispatchId),
            _ => JsonSerializer.Serialize(new
            {
                status = "failed",
                error = $"不支持的 subagent 工具：{req.ToolName}"
            }, WorkbenchJson.Options)
        };
    }

    private Task<string> DispatchSubagentFromTurnAsync(
        string callerSeatId,
        string requestedSeatId,
        string prompt,
        string? role,
        string? formationId,
        string? taskId,
        CancellationToken cancellationToken) =>
        DispatchSubagentCoreAsync(
            callerSeatId,
            requestedSeatId,
            prompt,
            role,
            formationId,
            taskId,
            isAsync: false,
            cancellationToken);

    private async Task<string> DispatchSubagentCoreAsync(
        string callerSeatId,
        string requestedSeatId,
        string prompt,
        string? role,
        string? formationId,
        string? taskId,
        bool isAsync,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(prompt))
        {
            return JsonSerializer.Serialize(new { status = "failed", error = "prompt 不能为空" }, WorkbenchJson.Options);
        }

        if (s_subagentDispatchDepth.Value >= MaxSubagentDispatchDepth)
        {
            return JsonSerializer.Serialize(new
            {
                status = "failed",
                error = "已达到子智能体最大嵌套深度限制"
            }, WorkbenchJson.Options);
        }

        var trimmedFormationId = string.IsNullOrWhiteSpace(formationId) ? null : formationId.Trim();
        var trimmedTaskId = string.IsNullOrWhiteSpace(taskId) ? null : taskId.Trim();
        if ((trimmedFormationId is null) != (trimmedTaskId is null))
        {
            return JsonSerializer.Serialize(new
            {
                status = "failed",
                error = "绑定编队任务时必须同时提供 formationId 与 taskId"
            }, WorkbenchJson.Options);
        }

        var dispatchId = "disp-" + Guid.NewGuid().ToString("N")[..12];
        WorkbenchSeatSessionDto? targetSeat = null;
        var turnStartBarrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? barrierSeatId = null;

        try
        {
            WorkbenchSeatSessionDto callerSeat;
            lock (_seatGate)
            {
                callerSeat = RequireSeat(callerSeatId);
            }

            FormationData? targetFormation = null;
            FormationTaskData? targetTask = null;
            FormationSeatData? targetExecutorSeat = null;
            IFormationService? formationService = null;

            if (trimmedFormationId is not null && trimmedTaskId is not null)
            {
                var callerServices = ResolveWorkspaceServices(callerSeat.WorkspaceId);
                formationService = callerServices.Formation;
                var getRes = await formationService.GetFormationAsync(trimmedFormationId, includeReceipts: false, cancellationToken).ConfigureAwait(false);
                if (getRes.Status != OperationStatus.Completed)
                {
                    return JsonSerializer.Serialize(new
                    {
                        status = "failed",
                        dispatchId,
                        formationId = trimmedFormationId,
                        taskId = trimmedTaskId,
                        error = getRes.Errors.FirstOrDefault()?.Message ?? $"未找到编队 {trimmedFormationId}"
                    }, WorkbenchJson.Options);
                }

                targetFormation = getRes.Data;
                targetTask = targetFormation.Tasks.FirstOrDefault(t => string.Equals(t.Id, trimmedTaskId, StringComparison.Ordinal));
                if (targetTask is null)
                {
                    return JsonSerializer.Serialize(new
                    {
                        status = "failed",
                        dispatchId,
                        formationId = trimmedFormationId,
                        taskId = trimmedTaskId,
                        error = $"编队 {trimmedFormationId} 中不存在任务 {trimmedTaskId}"
                    }, WorkbenchJson.Options);
                }

                targetExecutorSeat = targetFormation.Seats.FirstOrDefault(s =>
                    string.Equals(s.Id, targetTask.ExecutorSeatId, StringComparison.Ordinal));
            }

            var effectiveRequestedSeatId = !string.IsNullOrWhiteSpace(requestedSeatId)
                ? requestedSeatId
                : (targetTask?.ExecutorSeatId ?? string.Empty);
            var effectiveRole = !string.IsNullOrWhiteSpace(role)
                ? role
                : targetExecutorSeat?.Role;

            targetSeat = await ResolveOrCreateSubagentTargetSeatAsync(
                callerSeatId,
                effectiveRequestedSeatId,
                effectiveRole,
                targetExecutorSeat,
                cancellationToken).ConfigureAwait(false);

            if (string.Equals(targetSeat.Id, callerSeatId, StringComparison.Ordinal))
            {
                return JsonSerializer.Serialize(new
                {
                    status = "failed",
                    dispatchId,
                    seatId = targetSeat.Id,
                    error = "不能将子任务派发给当前正在执行的席位自身"
                }, WorkbenchJson.Options);
            }

            if (targetTask is not null && string.IsNullOrWhiteSpace(targetSeat.FormationMemberId))
            {
                lock (_seatGate)
                {
                    var latest = _store.FindSeat(targetSeat.Id) ?? targetSeat;
                    if (string.IsNullOrWhiteSpace(latest.FormationMemberId))
                    {
                        targetSeat = latest with { FormationMemberId = targetTask.ExecutorSeatId, UpdatedAt = DateTimeOffset.UtcNow };
                        _store.SaveSeat(targetSeat);
                    }
                    else
                    {
                        targetSeat = latest;
                    }
                }
            }

            if (targetTask is not null)
            {
                barrierSeatId = targetSeat.Id;
                _pendingTurnStartBarriers[barrierSeatId] = turnStartBarrier.Task;
            }

            var requestBody = JsonSerializer.SerializeToElement(new
            {
                clientRequestId = "sub-" + Guid.NewGuid().ToString("N")[..12],
                prompt
            });

            Task? completion;
            string turnId;
            var previousDepth = s_subagentDispatchDepth.Value;
            s_subagentDispatchDepth.Value = previousDepth + 1;
            try
            {
                (_, completion, turnId) = QueueMessageWithTurn(targetSeat.Id, requestBody);
            }
            finally
            {
                s_subagentDispatchDepth.Value = previousDepth;
            }

            var targetSessionId = !string.IsNullOrWhiteSpace(targetSeat.ExternalSessionId)
                ? targetSeat.ExternalSessionId
                : targetSeat.Id;
            var targetActorId = !string.IsNullOrWhiteSpace(targetSeat.FormationMemberId)
                ? targetSeat.FormationMemberId
                : targetSeat.Id;
            var startedAtUtc = DateTimeOffset.UtcNow;

            string? attemptId = null;
            if (trimmedFormationId is not null && trimmedTaskId is not null && targetTask is not null)
            {
                var targetServices = ResolveWorkspaceServices(targetSeat.WorkspaceId);
                var effectiveFormationService = targetServices.Formation ?? formationService!;
                var (boundOk, boundAttemptId, bindError) = await BindFormationTaskForSubagentDispatchAsync(
                    effectiveFormationService,
                    callerSeat,
                    targetSeat,
                    targetActorId,
                    targetSessionId,
                    trimmedFormationId,
                    trimmedTaskId,
                    dispatchId,
                    turnId,
                    cancellationToken).ConfigureAwait(false);

                if (!boundOk)
                {
                    CancelTurnIfMatches(targetSeat.Id, turnId);
                    return JsonSerializer.Serialize(new
                    {
                        status = "failed",
                        dispatchId,
                        seatId = targetSeat.Id,
                        sessionId = targetSessionId,
                        turnId,
                        formationId = trimmedFormationId,
                        taskId = trimmedTaskId,
                        error = bindError ?? "编队任务运行时绑定失败"
                    }, WorkbenchJson.Options);
                }

                attemptId = boundAttemptId;
            }

            if (barrierSeatId is not null)
            {
                _pendingTurnStartBarriers.TryRemove(barrierSeatId, out _);
                turnStartBarrier.TrySetResult();
                barrierSeatId = null;
            }

            var record = new SubagentDispatchRecord(
                dispatchId,
                callerSeatId,
                targetSeat.Id,
                targetSessionId,
                turnId,
                !string.IsNullOrWhiteSpace(effectiveRole) ? effectiveRole.Trim() : targetSeat.FormationMemberId,
                targetSeat.Model,
                trimmedFormationId,
                trimmedTaskId,
                attemptId,
                startedAtUtc);
            _subagentDispatches[dispatchId] = record;

            _ = Task.Run(async () =>
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, record.Cts.Token);
                timeoutCts.CancelAfter(SubagentTurnTimeout);

                try
                {
                    if (completion is not null)
                    {
                        await completion.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                    }

                    List<WorkbenchTranscriptItemDto> items;
                    List<WorkbenchCommandReceiptDto> receipts;
                    WorkbenchSeatSessionDto latestSeat;
                    lock (_seatGate)
                    {
                        items = _store.ListItems(targetSeat.Id);
                        receipts = _store.ListReceipts(targetSeat.Id);
                        latestSeat = _store.FindSeat(targetSeat.Id) ?? targetSeat;
                    }

                    var receipt = receipts.LastOrDefault(r => string.Equals(r.TurnId, turnId, StringComparison.Ordinal));
                    var assistantMessage = items.LastOrDefault(i =>
                        string.Equals(i.TurnId, turnId, StringComparison.Ordinal)
                        && string.Equals(i.Kind, "assistantMessage", StringComparison.Ordinal));
                    var errorItem = items.LastOrDefault(i =>
                        string.Equals(i.TurnId, turnId, StringComparison.Ordinal)
                        && string.Equals(i.Kind, "systemNotice", StringComparison.Ordinal)
                        && string.Equals(i.Status, "failed", StringComparison.Ordinal));

                    var terminalState = receipt?.State ?? "completed";
                    var mappedState = terminalState.ToLowerInvariant() switch
                    {
                        "completed" => "completed",
                        "cancelled" => "cancelled",
                        _ => "failed"
                    };
                    var errorMessage = mappedState != "completed"
                        ? (!string.IsNullOrWhiteSpace(receipt?.ErrorMessage) ? receipt.ErrorMessage : errorItem?.Text)
                        : null;

                    record.MarkTerminal(
                        mappedState,
                        DateTimeOffset.UtcNow,
                        assistantMessage?.Text ?? string.Empty,
                        errorMessage,
                        latestSeat.Model);
                }
                catch (OperationCanceledException) when (record.Cts.IsCancellationRequested)
                {
                    record.MarkTerminal("cancelled", DateTimeOffset.UtcNow, string.Empty, "子智能体派发已取消", targetSeat.Model);
                }
                catch (OperationCanceledException) when (!_lifetime.Token.IsCancellationRequested && timeoutCts.IsCancellationRequested)
                {
                    CancelTurnIfMatches(targetSeat.Id, turnId);
                    record.MarkTerminal(
                        "failed",
                        DateTimeOffset.UtcNow,
                        string.Empty,
                        $"子智能体席位执行超时（>{SubagentTurnTimeout.TotalSeconds:F0}s）",
                        targetSeat.Model);
                }
                catch (OperationCanceledException)
                {
                    record.MarkTerminal("cancelled", DateTimeOffset.UtcNow, string.Empty, "子智能体派发已取消", targetSeat.Model);
                }
                catch (Exception ex)
                {
                    record.MarkTerminal("failed", DateTimeOffset.UtcNow, string.Empty, ex.Message, targetSeat.Model);
                }
                finally
                {
                    record.CompletionTcs.TrySetResult();
                }
            }, CancellationToken.None);

            if (isAsync)
            {
                return JsonSerializer.Serialize(new
                {
                    status = "running",
                    dispatchId,
                    seatId = targetSeat.Id,
                    sessionId = targetSessionId,
                    turnId,
                    formationId = trimmedFormationId,
                    taskId = trimmedTaskId,
                    attemptId,
                    startedAtUtc
                }, WorkbenchJson.Options);
            }

            try
            {
                await record.CompletionTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                record.Cts.Cancel();
                CancelTurnIfMatches(targetSeat.Id, turnId);
                throw;
            }

            return SerializeDispatchSnapshot(record, includeDetails: true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new
            {
                status = "failed",
                dispatchId,
                seatId = targetSeat?.Id,
                sessionId = targetSeat?.ExternalSessionId ?? targetSeat?.Id,
                formationId = trimmedFormationId,
                taskId = trimmedTaskId,
                error = ex.Message
            }, WorkbenchJson.Options);
        }
        finally
        {
            if (barrierSeatId is not null)
            {
                _pendingTurnStartBarriers.TryRemove(barrierSeatId, out _);
                turnStartBarrier.TrySetResult();
            }
        }
    }

    private async Task<(bool Success, string? AttemptId, string? Error)> BindFormationTaskForSubagentDispatchAsync(
        IFormationService formationService,
        WorkbenchSeatSessionDto callerSeat,
        WorkbenchSeatSessionDto targetSeat,
        string targetActorId,
        string targetSessionId,
        string formationId,
        string taskId,
        string dispatchId,
        string turnId,
        CancellationToken cancellationToken)
    {
        var currentRes = await formationService.GetFormationAsync(formationId, includeReceipts: false, cancellationToken).ConfigureAwait(false);
        if (currentRes.Status != OperationStatus.Completed)
        {
            return (false, null, currentRes.Errors.FirstOrDefault()?.Message ?? "读取编队失败");
        }

        var formation = currentRes.Data;
        var task = formation.Tasks.FirstOrDefault(t => string.Equals(t.Id, taskId, StringComparison.Ordinal));
        if (task is null)
        {
            return (false, null, $"编队 {formationId} 中不存在任务 {taskId}");
        }

        var executorSeat = formation.Seats.FirstOrDefault(s => string.Equals(s.Id, task.ExecutorSeatId, StringComparison.Ordinal));
        if (executorSeat is null)
        {
            return (false, null, $"编队任务 {taskId} 的执行席位 {task.ExecutorSeatId} 不存在");
        }

        var callerActorId = !string.IsNullOrWhiteSpace(callerSeat.FormationMemberId)
            ? callerSeat.FormationMemberId
            : callerSeat.Id;

        if (string.Equals(task.State, FormationTaskStates.NeedsRework, StringComparison.Ordinal))
        {
            var reworkRes = await formationService.PrepareReworkAsync(new TaskCommandRequest
            {
                FormationId = formationId,
                TaskId = taskId,
                RequestId = $"{dispatchId}-rework",
                ActorId = callerActorId
            }, cancellationToken).ConfigureAwait(false);
            if (reworkRes.Status != OperationStatus.Completed)
            {
                return (false, null, reworkRes.Errors.FirstOrDefault()?.Message ?? "准备返工失败");
            }

            formation = reworkRes.Data.Formation;
            task = formation.Tasks.FirstOrDefault(t => string.Equals(t.Id, taskId, StringComparison.Ordinal))!;
        }

        var isNativeOrSession = string.Equals(executorSeat.DispatchMode, DispatchModes.Native, StringComparison.Ordinal)
            || string.Equals(executorSeat.DispatchMode, DispatchModes.Session, StringComparison.Ordinal);

        if (isNativeOrSession)
        {
            if (string.Equals(task.State, FormationTaskStates.Ready, StringComparison.Ordinal))
            {
                var isSessionMode = string.Equals(executorSeat.DispatchMode, DispatchModes.Session, StringComparison.Ordinal);
                var prepRes = await formationService.PrepareTaskDispatchAsync(new PrepareTaskDispatchRequest
                {
                    FormationId = formationId,
                    TaskId = taskId,
                    RequestId = $"{dispatchId}-prepare",
                    ActorId = callerActorId,
                    DispatchMode = executorSeat.DispatchMode,
                    UserAuthorized = isSessionMode,
                    AuthorizationQuote = isSessionMode ? "Workbench subagent dispatch" : string.Empty,
                    AuthorizationScope = isSessionMode ? taskId : string.Empty,
                    Model = targetSeat.Model
                }, cancellationToken).ConfigureAwait(false);
                if (prepRes.Status != OperationStatus.Completed)
                {
                    return (false, null, prepRes.Errors.FirstOrDefault()?.Message ?? "准备运行时派发失败");
                }

                formation = prepRes.Data.Formation;
                task = formation.Tasks.FirstOrDefault(t => string.Equals(t.Id, taskId, StringComparison.Ordinal))!;
            }

            if (string.Equals(task.State, FormationTaskStates.DispatchRequested, StringComparison.Ordinal))
            {
                var rawHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{turnId}:{targetSeat.Id}")));
                var evidence = $"workbench seat={targetSeat.Id} turn={turnId}";
                var bindRes = await formationService.BindTaskRuntimeAsync(new BindTaskRuntimeRequest
                {
                    FormationId = formationId,
                    TaskId = taskId,
                    RequestId = $"{dispatchId}-bind",
                    ActorId = callerActorId,
                    AgentId = targetActorId,
                    SessionId = targetSessionId,
                    BindingEvidence = evidence,
                    HostAttestation = new FormationHostAttestationData
                    {
                        HostId = "workbench",
                        ToolCallId = dispatchId,
                        CapturedAt = DateTimeOffset.UtcNow,
                        RawResultSha256 = rawHash,
                        Evidence = evidence
                    }
                }, cancellationToken).ConfigureAwait(false);
                if (bindRes.Status != OperationStatus.Completed)
                {
                    return (false, null, bindRes.Errors.FirstOrDefault()?.Message ?? "绑定任务运行时身份失败");
                }

                formation = bindRes.Data.Formation;
                task = formation.Tasks.FirstOrDefault(t => string.Equals(t.Id, taskId, StringComparison.Ordinal))!;
            }
            else if (!string.Equals(task.State, FormationTaskStates.Running, StringComparison.Ordinal))
            {
                return (false, null, $"任务 {taskId} 当前状态为 {task.State}，无法绑定并进入 Running");
            }
        }
        else
        {
            if (string.Equals(task.State, FormationTaskStates.Ready, StringComparison.Ordinal))
            {
                var dispRes = await formationService.DispatchTaskAsync(new TaskCommandRequest
                {
                    FormationId = formationId,
                    TaskId = taskId,
                    RequestId = $"{dispatchId}-dispatch",
                    ActorId = callerActorId,
                    DispatchId = dispatchId
                }, cancellationToken).ConfigureAwait(false);
                if (dispRes.Status != OperationStatus.Completed)
                {
                    return (false, null, dispRes.Errors.FirstOrDefault()?.Message ?? "派发手动任务失败");
                }

                formation = dispRes.Data.Formation;
                task = formation.Tasks.FirstOrDefault(t => string.Equals(t.Id, taskId, StringComparison.Ordinal))!;
            }

            if (string.Equals(task.State, FormationTaskStates.DispatchRequested, StringComparison.Ordinal))
            {
                var startRes = await formationService.StartManualTaskAsync(new TaskCommandRequest
                {
                    FormationId = formationId,
                    TaskId = taskId,
                    RequestId = $"{dispatchId}-start",
                    ActorId = targetActorId,
                    AgentId = targetActorId,
                    SessionId = targetSessionId,
                    DispatchId = dispatchId
                }, cancellationToken).ConfigureAwait(false);
                if (startRes.Status != OperationStatus.Completed)
                {
                    return (false, null, startRes.Errors.FirstOrDefault()?.Message ?? "启动任务执行失败");
                }

                formation = startRes.Data.Formation;
                task = formation.Tasks.FirstOrDefault(t => string.Equals(t.Id, taskId, StringComparison.Ordinal))!;
            }
            else if (!string.Equals(task.State, FormationTaskStates.ManualInProgress, StringComparison.Ordinal))
            {
                return (false, null, $"任务 {taskId} 当前状态为 {task.State}，无法启动执行");
            }
        }

        return (true, task.Attempts.LastOrDefault()?.Id, null);
    }

    private string BuildSubagentStatusJson(string? dispatchId)
    {
        if (string.IsNullOrWhiteSpace(dispatchId))
        {
            return JsonSerializer.Serialize(new { status = "failed", error = "dispatchId 不能为空" }, WorkbenchJson.Options);
        }

        var trimmed = dispatchId.Trim();
        if (!_subagentDispatches.TryGetValue(trimmed, out var record))
        {
            return JsonSerializer.Serialize(new
            {
                status = "not_found",
                dispatchId = trimmed,
                error = $"未找到 dispatchId={trimmed}"
            }, WorkbenchJson.Options);
        }

        return SerializeDispatchSnapshot(record, includeDetails: true);
    }

    private async Task<string> WaitForSubagentsAsync(
        DirectLlmAgentRunner.SubagentToolRequest req,
        CancellationToken cancellationToken)
    {
        var ids = new List<string>();
        if (!string.IsNullOrWhiteSpace(req.DispatchId))
        {
            ids.Add(req.DispatchId.Trim());
        }

        if (req.DispatchIds is not null)
        {
            foreach (var rawId in req.DispatchIds)
            {
                if (!string.IsNullOrWhiteSpace(rawId))
                {
                    var trimmed = rawId.Trim();
                    if (!ids.Contains(trimmed, StringComparer.Ordinal))
                    {
                        ids.Add(trimmed);
                    }
                }
            }
        }

        if (ids.Count == 0)
        {
            return JsonSerializer.Serialize(new { status = "failed", error = "dispatchId 或 dispatchIds 不能为空" }, WorkbenchJson.Options);
        }

        var timeoutSeconds = Math.Clamp(req.TimeoutSeconds ?? 120, 1, 300);
        var pendingTasks = new List<Task>();
        foreach (var id in ids)
        {
            if (_subagentDispatches.TryGetValue(id, out var record) && !record.CompletionTask.IsCompleted)
            {
                pendingTasks.Add(record.CompletionTask);
            }
        }

        var timedOut = false;
        if (pendingTasks.Count > 0)
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            waitCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            try
            {
                await Task.WhenAll(pendingTasks).WaitAsync(waitCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && waitCts.IsCancellationRequested)
            {
                timedOut = true;
            }
        }

        var results = new List<object>(ids.Count);
        var runningCount = 0;
        var finishedCount = 0;
        foreach (var id in ids)
        {
            if (_subagentDispatches.TryGetValue(id, out var record))
            {
                var snap = record.Snapshot();
                if (string.Equals(snap.State, "running", StringComparison.Ordinal))
                {
                    runningCount++;
                }
                else
                {
                    finishedCount++;
                }

                results.Add(new
                {
                    status = snap.State,
                    dispatchId = record.DispatchId,
                    seatId = record.TargetSeatId,
                    sessionId = record.SessionId,
                    turnId = record.TurnId,
                    formationId = record.FormationId,
                    taskId = record.TaskId,
                    attemptId = record.AttemptId,
                    role = record.Role,
                    model = snap.Model ?? record.InitialModel,
                    output = snap.Output ?? string.Empty,
                    error = snap.Error,
                    startedAtUtc = record.StartedAtUtc,
                    completedAtUtc = snap.CompletedAtUtc
                });
            }
            else
            {
                results.Add(new
                {
                    status = "not_found",
                    dispatchId = id,
                    error = $"未找到 dispatchId={id}"
                });
            }
        }

        var aggregateStatus = runningCount == 0
            ? "completed"
            : (finishedCount > 0 ? "partial" : (timedOut ? "timeout" : "partial"));

        return JsonSerializer.Serialize(new
        {
            status = aggregateStatus,
            results
        }, WorkbenchJson.Options);
    }

    private string CancelSubagentDispatch(string? dispatchId)
    {
        if (string.IsNullOrWhiteSpace(dispatchId))
        {
            return JsonSerializer.Serialize(new { status = "failed", error = "dispatchId 不能为空" }, WorkbenchJson.Options);
        }

        var trimmed = dispatchId.Trim();
        if (!_subagentDispatches.TryGetValue(trimmed, out var record))
        {
            return JsonSerializer.Serialize(new
            {
                status = "not_found",
                dispatchId = trimmed,
                error = $"未找到 dispatchId={trimmed}"
            }, WorkbenchJson.Options);
        }

        var snap = record.Snapshot();
        if (string.Equals(snap.State, "running", StringComparison.Ordinal))
        {
            record.Cts.Cancel();
            CancelTurnIfMatches(record.TargetSeatId, record.TurnId);
            record.MarkTerminal("cancelled", DateTimeOffset.UtcNow, string.Empty, "子智能体派发已取消", snap.Model);
            record.CompletionTcs.TrySetResult();
            snap = record.Snapshot();
        }

        return JsonSerializer.Serialize(new
        {
            status = snap.State,
            dispatchId = record.DispatchId,
            seatId = record.TargetSeatId,
            sessionId = record.SessionId,
            turnId = record.TurnId
        }, WorkbenchJson.Options);
    }

    private static string SerializeDispatchSnapshot(SubagentDispatchRecord record, bool includeDetails)
    {
        var snap = record.Snapshot();
        if (!includeDetails)
        {
            return JsonSerializer.Serialize(new
            {
                status = snap.State,
                dispatchId = record.DispatchId,
                seatId = record.TargetSeatId,
                sessionId = record.SessionId,
                turnId = record.TurnId,
                formationId = record.FormationId,
                taskId = record.TaskId,
                attemptId = record.AttemptId,
                startedAtUtc = record.StartedAtUtc
            }, WorkbenchJson.Options);
        }

        return JsonSerializer.Serialize(new
        {
            status = snap.State,
            dispatchId = record.DispatchId,
            seatId = record.TargetSeatId,
            sessionId = record.SessionId,
            turnId = record.TurnId,
            formationId = record.FormationId,
            taskId = record.TaskId,
            attemptId = record.AttemptId,
            role = record.Role,
            model = snap.Model ?? record.InitialModel,
            output = snap.Output ?? string.Empty,
            error = snap.Error,
            startedAtUtc = record.StartedAtUtc,
            completedAtUtc = snap.CompletedAtUtc
        }, WorkbenchJson.Options);
    }

    private async Task<WorkbenchSeatSessionDto> ResolveOrCreateSubagentTargetSeatAsync(
        string callerSeatId,
        string requestedSeatId,
        string? role,
        FormationSeatData? formationSeat,
        CancellationToken cancellationToken)
    {
        WorkbenchSeatSessionDto callerSeat;
        WorkbenchThreadGroupDto? group;
        WorkbenchWorkspaceDto workspace;
        List<WorkbenchSeatSessionDto> groupSeats;
        List<WorkbenchSeatSessionDto> workspaceSeats;
        HashSet<string> runningSeatIds;

        lock (_seatGate)
        {
            callerSeat = RequireSeat(callerSeatId);
            group = _store.FindGroup(callerSeat.GroupId);
            workspace = RequireWorkspace(callerSeat.WorkspaceId);
            groupSeats = group is not null ? _store.ListSeats(group.Id) : [];
            workspaceSeats = _store.ListSeats()
                .Where(s => string.Equals(s.WorkspaceId, workspace.Id, StringComparison.Ordinal))
                .ToList();
            runningSeatIds = _activeTurns.Keys.ToHashSet(StringComparer.Ordinal);
        }

        var trimmedRequested = requestedSeatId?.Trim() ?? string.Empty;
        var trimmedRole = string.IsNullOrWhiteSpace(role) ? null : role.Trim();

        // 1. Direct match against existing Workbench seats in the group (or workspace)
        if (!string.IsNullOrWhiteSpace(trimmedRequested))
        {
            var directMatch = groupSeats.FirstOrDefault(s =>
                !string.Equals(s.Id, callerSeatId, StringComparison.Ordinal)
                && (string.Equals(s.Id, trimmedRequested, StringComparison.Ordinal)
                    || MatchesSeatIdentity(s.FormationMemberId, trimmedRequested)));
            if (directMatch is not null)
            {
                return directMatch;
            }

            if (string.Equals(trimmedRequested, callerSeatId, StringComparison.Ordinal))
            {
                return callerSeat;
            }

            var workspaceSeat = _store.FindSeat(trimmedRequested)
                ?? workspaceSeats.FirstOrDefault(s =>
                    !string.Equals(s.Id, callerSeatId, StringComparison.Ordinal)
                    && (string.Equals(s.Id, trimmedRequested, StringComparison.Ordinal)
                        || MatchesSeatIdentity(s.FormationMemberId, trimmedRequested)));
            if (workspaceSeat is not null && string.Equals(workspaceSeat.WorkspaceId, workspace.Id, StringComparison.Ordinal))
            {
                return workspaceSeat;
            }
        }
        else if (!string.IsNullOrWhiteSpace(trimmedRole))
        {
            var roleSeat = groupSeats.FirstOrDefault(s =>
                !string.Equals(s.Id, callerSeatId, StringComparison.Ordinal)
                && !runningSeatIds.Contains(s.Id)
                && (MatchesSeatIdentity(s.FormationMemberId, trimmedRole)
                    || string.Equals(s.Title, trimmedRole, StringComparison.OrdinalIgnoreCase)));
            if (roleSeat is not null)
            {
                return roleSeat;
            }
        }

        // 2. Match against Formation / group subagent cards (materializing a seat if needed)
        var snapshot = await ReadSeatSubagentsAsync(callerSeatId, cancellationToken).ConfigureAwait(false);
        WorkbenchSeatSubagentCardDto? matchedCard = null;
        if (!string.IsNullOrWhiteSpace(trimmedRequested))
        {
            matchedCard = snapshot.Cards.FirstOrDefault(c =>
                string.Equals(c.Id, trimmedRequested, StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.SeatId, trimmedRequested, StringComparison.Ordinal)
                || string.Equals(c.Id, "formation:" + trimmedRequested, StringComparison.OrdinalIgnoreCase)
                || MatchesSeatIdentity(c.Id, trimmedRequested));
        }
        else if (!string.IsNullOrWhiteSpace(trimmedRole))
        {
            matchedCard = snapshot.Cards.FirstOrDefault(c =>
                !string.Equals(c.SeatId, callerSeatId, StringComparison.Ordinal)
                && !string.Equals(c.State, "running", StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.Role, trimmedRole, StringComparison.OrdinalIgnoreCase));
        }

        if (matchedCard is not null)
        {
            var resolvedSeatId = matchedCard.SeatId;
            if (string.IsNullOrWhiteSpace(resolvedSeatId))
            {
                await EnsureSubagentSeatSessionAsync(callerSeatId, matchedCard.Id, cancellationToken).ConfigureAwait(false);
                var after = await ReadSeatSubagentsAsync(callerSeatId, cancellationToken).ConfigureAwait(false);
                resolvedSeatId = after.Cards.FirstOrDefault(c =>
                    string.Equals(c.Id, matchedCard.Id, StringComparison.Ordinal))?.SeatId;
            }

            if (!string.IsNullOrWhiteSpace(resolvedSeatId))
            {
                var materialized = _store.FindSeat(resolvedSeatId);
                if (materialized is not null)
                {
                    return materialized;
                }
            }
        }

        // 3. Spawn an isolated worker seat in the caller's workspace & group
        var effectiveDir = !string.IsNullOrWhiteSpace(callerSeat.WorkingDirectory) && Directory.Exists(callerSeat.WorkingDirectory)
            ? callerSeat.WorkingDirectory
            : workspace.RootPath;
        var memberLabel = !string.IsNullOrWhiteSpace(trimmedRequested)
            ? trimmedRequested
            : (!string.IsNullOrWhiteSpace(trimmedRole) ? trimmedRole : "worker-" + Guid.NewGuid().ToString("N")[..6]);
        var workerTitle = !string.IsNullOrWhiteSpace(formationSeat?.DisplayName)
            ? formationSeat.DisplayName
            : (!string.IsNullOrWhiteSpace(trimmedRole)
                ? $"{RoleDisplayName(trimmedRole)} ({memberLabel})"
                : $"子智能体 ({memberLabel})");

        var effectiveModel = !string.IsNullOrWhiteSpace(formationSeat?.Model)
            ? formationSeat.Model
            : callerSeat.Model;
        var effectiveThinking = !string.IsNullOrWhiteSpace(formationSeat?.Effort)
            ? formationSeat.Effort
            : callerSeat.Thinking;

        var backendId = WorkbenchWorkspaceStore.MapWireToBackend(callerSeat.Provider, callerSeat.InstanceId);
        var (wireProvider, wireInstanceId) = WorkbenchWorkspaceStore.MapBackendToWire(backendId);
        var (profId, _) = ResolveModelSelection(effectiveModel, null);
        var permission = WorkbenchWorkspaceStore.MapWireToPermission(callerSeat.PermissionMode);
        var createdSession = _agentWorkbench.CreateSession(
            effectiveDir,
            workerTitle,
            backendId,
            profId ?? string.Empty,
            permission);

        var now = DateTimeOffset.UtcNow;
        var targetGroupId = group?.Id ?? callerSeat.GroupId;
        var workerSeat = new WorkbenchSeatSessionDto(
            createdSession.SessionId,
            targetGroupId,
            workspace.Id,
            wireProvider,
            wireInstanceId,
            createdSession.SessionId,
            workerTitle,
            effectiveModel,
            effectiveThinking,
            "workbench",
            memberLabel,
            WorkbenchWorkspaceStore.MapPermissionToWire(permission),
            false,
            null,
            effectiveDir,
            false,
            false,
            0,
            now,
            now);

        lock (_seatGate)
        {
            var events = new List<WorkbenchEventEnvelopeDto>();
            var saved = AppendSeatLocked(workerSeat, events);
            PublishEvents(events);
            return saved;
        }
    }

    private (int ActiveFormations, int AttentionCount, int RunningSubagents) ComputeFormationActivityCountsLocked()
    {
        var formationGroups = _store.ListGroups()
            .Where(g => string.Equals(g.Kind, "formation", StringComparison.OrdinalIgnoreCase) && !g.Archived)
            .ToList();
        var activeFormations = formationGroups.Count;
        var runningSubagents = 0;
        var attentionCount = 0;
        foreach (var group in formationGroups)
        {
            foreach (var seat in _store.ListSeats(group.Id))
            {
                if (_activeTurns.ContainsKey(seat.Id) || seat.Running)
                {
                    runningSubagents++;
                }

                attentionCount += CountSeatAttention(_store.ListItems(seat.Id), _store.ListReceipts(seat.Id));
            }
        }

        return (activeFormations, attentionCount, runningSubagents);
    }

    private WorkbenchSeatSessionDto? FindLinkedWorkbenchSeat(List<WorkbenchSeatSessionDto> groupSeats, FormationSeatData fSeat)
    {
        if (!string.IsNullOrWhiteSpace(fSeat.SessionId))
        {
            var direct = _store.FindSeat(fSeat.SessionId);
            if (direct is not null)
            {
                return direct;
            }
        }

        return groupSeats.FirstOrDefault(s =>
            MatchesSeatIdentity(s.FormationMemberId, fSeat.Id, fSeat.SessionId) ||
            MatchesSeatIdentity(s.Id, fSeat.SessionId, fSeat.Id));
    }

    private static int CountSeatAttention(List<WorkbenchTranscriptItemDto> items, List<WorkbenchCommandReceiptDto> receipts)
    {
        var pendingItems = items.Count(i =>
            string.Equals(i.Status, "pending", StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(i.Kind, "userInput", StringComparison.OrdinalIgnoreCase) ||
             (string.Equals(i.Kind, "approval", StringComparison.OrdinalIgnoreCase) && i.Approval is { Resolved: false })));
        var unknownReceipts = receipts.Count(r => string.Equals(r.State, "deliveryUnknown", StringComparison.OrdinalIgnoreCase));
        return pendingItems + unknownReceipts;
    }

    private static string? BuildTaskDescription(FormationTaskData? task)
    {
        if (task is null) return null;
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(task.Objective)) parts.Add(task.Objective);
        if (!string.IsNullOrWhiteSpace(task.Instructions)) parts.Add(task.Instructions);
        if (!string.IsNullOrWhiteSpace(task.Acceptance)) parts.Add($"验收标准：{task.Acceptance}");
        return parts.Count > 0 ? string.Join("\n", parts) : null;
    }

    private static string? ExtractLastError(List<WorkbenchTranscriptItemDto> items, List<WorkbenchCommandReceiptDto> receipts)
    {
        var failedReceipt = receipts.LastOrDefault(r =>
            string.Equals(r.State, "failed", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(r.State, "deliveryUnknown", StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(failedReceipt?.ErrorMessage))
        {
            return failedReceipt.ErrorMessage;
        }

        var failedItem = items.LastOrDefault(i =>
            string.Equals(i.Status, "failed", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(i.Text));
        return failedItem?.Text;
    }

    private void AppendNativeToolSubagentCards(string seatId, List<WorkbenchSeatSubagentCardDto> cards)
    {
        var items = _store.ListItems(seatId);
        foreach (var item in items)
        {
            if (!string.Equals(item.Kind, "toolCall", StringComparison.OrdinalIgnoreCase) || item.Tool is null)
            {
                continue;
            }

            if (!IsSubagentToolName(item.Tool.Name))
            {
                continue;
            }

            var (title, role, model, prompt) = ParseSubagentToolArguments(item.Tool.InputJson, item.Tool.Name);
            var cardId = "native:" + item.Tool.CallId;
            if (cards.Any(c => string.Equals(c.Id, cardId, StringComparison.Ordinal)))
            {
                continue;
            }

            var state = item.Status switch
            {
                "running" or "streaming" or "pending" => "running",
                "failed" or "cancelled" => "failed",
                _ => item.Tool.IsError ? "failed" : "completed"
            };
            var outputPreview = !string.IsNullOrWhiteSpace(item.Tool.OutputText)
                ? (item.Tool.OutputText.Length > 160 ? item.Tool.OutputText[..160] + "…" : item.Tool.OutputText)
                : null;

            cards.Add(new WorkbenchSeatSubagentCardDto(
                Id: cardId,
                Source: "native",
                State: state,
                Title: title,
                AgentName: string.IsNullOrWhiteSpace(role) ? item.Tool.Name : role,
                Provider: null,
                AvatarUrl: null,
                Stage: state == "running" ? "执行中" : state == "failed" ? "失败" : "已完成",
                Detail: $"工具调用：{item.Tool.Name}",
                OutputPreview: outputPreview,
                ChildSessionId: item.Tool.CallId,
                ProgressNow: state == "running" ? (prompt ?? title) : null,
                SeatId: null,
                StartedAt: item.UpdatedAt,
                UpdatedAt: item.UpdatedAt,
                Role: role,
                TaskTitle: title,
                TaskState: state,
                Model: model,
                MessageCount: string.IsNullOrWhiteSpace(outputPreview) ? 1 : 2,
                ToolCallCount: 1,
                TaskDescription: prompt,
                LastError: state == "failed" ? outputPreview : null));
        }
    }

    private List<WorkbenchTranscriptItemDto> BuildNativeSubagentItems(string seatId, WorkbenchSeatSubagentCardDto card)
    {
        var toolItem = _store.ListItems(seatId).FirstOrDefault(i =>
            string.Equals(i.Kind, "toolCall", StringComparison.OrdinalIgnoreCase) &&
            i.Tool is not null &&
            string.Equals("native:" + i.Tool.CallId, card.Id, StringComparison.Ordinal));
        if (toolItem?.Tool is null)
        {
            return [];
        }

        var (_, _, _, prompt) = ParseSubagentToolArguments(toolItem.Tool.InputJson, toolItem.Tool.Name);
        var result = new List<WorkbenchTranscriptItemDto>
        {
            new(
                toolItem.ItemId + ":prompt",
                seatId,
                toolItem.TurnId,
                "userMessage",
                "completed",
                !string.IsNullOrWhiteSpace(prompt) ? prompt : toolItem.Tool.InputJson,
                null,
                null,
                toolItem.Seq,
                toolItem.UpdatedAt)
        };

        if (!string.IsNullOrWhiteSpace(toolItem.Tool.OutputText))
        {
            result.Add(new WorkbenchTranscriptItemDto(
                toolItem.ItemId + ":output",
                seatId,
                toolItem.TurnId,
                "assistantMessage",
                toolItem.Tool.IsError || toolItem.Status == "failed" ? "failed" : "completed",
                toolItem.Tool.OutputText,
                null,
                null,
                toolItem.Seq + 1,
                toolItem.UpdatedAt));
        }

        return result;
    }

    private static bool IsSubagentToolName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var lower = name.Trim().ToLowerInvariant();
        return lower is "task" or "agent" or "invoke_subagent" or "subagent" or "spawn_agent" or "collabtoolcall" or "swarm"
            || lower.Contains("subagent", StringComparison.Ordinal);
    }

    private static (string Title, string? Role, string? Model, string? Prompt) ParseSubagentToolArguments(string? inputJson, string fallbackName)
    {
        string? title = null;
        string? role = null;
        string? model = null;
        string? prompt = null;

        if (!string.IsNullOrWhiteSpace(inputJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(inputJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var root = doc.RootElement;
                    title = ReadJsonString(root, "description") ?? ReadJsonString(root, "title") ?? ReadJsonString(root, "name") ?? ReadJsonString(root, "Role");
                    role = ReadJsonString(root, "subagent_type") ?? ReadJsonString(root, "role") ?? ReadJsonString(root, "Role") ?? ReadJsonString(root, "TypeName");
                    model = ReadJsonString(root, "model") ?? ReadJsonString(root, "Model");
                    prompt = ReadJsonString(root, "prompt") ?? ReadJsonString(root, "Prompt") ?? ReadJsonString(root, "instruction") ?? ReadJsonString(root, "brief");
                }
            }
            catch
            {
                // 忽略非 JSON 工具参数。
            }
        }

        return (string.IsNullOrWhiteSpace(title) ? (role ?? fallbackName) : title, role, model, prompt);
    }

    private static string? ReadJsonString(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static FormationSeatData? FindMatchingFormationSeat(
        FormationData? formation,
        string? formationMemberId,
        string? workbenchSeatId)
    {
        if (formation is null)
        {
            return null;
        }

        return formation.Seats.FirstOrDefault(s =>
            MatchesSeatIdentity(s.Id, formationMemberId, workbenchSeatId, s.SessionId));
    }

    private static FormationTaskData? FindMatchingTask(
        FormationData? formation,
        string? formationSeatId,
        string? formationMemberId,
        string? workbenchSeatId,
        string? activeTaskId)
    {
        if (formation is null || formation.Tasks.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(activeTaskId))
        {
            var active = formation.Tasks.FirstOrDefault(t => string.Equals(t.Id, activeTaskId, StringComparison.Ordinal));
            if (active is not null)
            {
                return active;
            }
        }

        var matching = formation.Tasks
            .Where(t =>
                MatchesSeatIdentity(t.ExecutorSeatId, formationSeatId, formationMemberId, workbenchSeatId) ||
                MatchesSeatIdentity(t.ReviewerSeatId, formationSeatId, formationMemberId, workbenchSeatId))
            .ToList();
        return matching.LastOrDefault(t => !string.Equals(t.State, FormationTaskStates.Passed, StringComparison.Ordinal))
            ?? matching.LastOrDefault();
    }

    private static List<string> CollectSeatChangedPaths(
        FormationData? formation,
        string? formationSeatId,
        string? formationMemberId,
        string? workbenchSeatId)
    {
        if (formation is null)
        {
            return [];
        }

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var task in formation.Tasks)
        {
            var matchesSeat = MatchesSeatIdentity(task.ExecutorSeatId, formationSeatId, formationMemberId, workbenchSeatId)
                || MatchesSeatIdentity(task.ReviewerSeatId, formationSeatId, formationMemberId, workbenchSeatId);
            foreach (var sub in task.Submissions)
            {
                if (matchesSeat || MatchesSeatIdentity(sub.ActorId, formationSeatId, formationMemberId, workbenchSeatId))
                {
                    foreach (var p in sub.ChangedPaths)
                    {
                        paths.Add(p);
                    }
                }
            }
        }

        return paths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool MatchesSeatIdentity(string? candidate, params string?[] identities)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        var normalizedCandidate = candidate.Replace(':', '-');
        foreach (var id in identities)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            if (string.Equals(candidate, id, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalizedCandidate, id.Replace(':', '-'), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string MapMemberCardState(bool isRunning, FormationTaskData? task)
    {
        if (isRunning)
        {
            return "running";
        }

        if (task is null)
        {
            return "idle";
        }

        return task.State switch
        {
            FormationTaskStates.Running or FormationTaskStates.ManualInProgress => "running",
            FormationTaskStates.NeedsRework
                or FormationTaskStates.Submitted
                or FormationTaskStates.Reviewing
                or FormationTaskStates.Blocked
                or FormationTaskStates.DeliveryUnknown => "attention",
            FormationTaskStates.Unsupported or FormationTaskStates.Cancelled => "failed",
            FormationTaskStates.Passed => "completed",
            _ => "idle"
        };
    }

    private static string BuildStageLabel(bool isRunning, string role, FormationTaskData? task)
    {
        if (isRunning)
        {
            return "执行中";
        }

        if (task is null)
        {
            return role == "coordinator" ? "统筹待命" : role == "reviewer" ? "等待交接审核" : "待认领";
        }

        return task.State switch
        {
            FormationTaskStates.Ready => "待认领",
            FormationTaskStates.DispatchRequested => "派发中",
            FormationTaskStates.ManualInProgress or FormationTaskStates.Running => "执行中",
            FormationTaskStates.Submitted or FormationTaskStates.Reviewing => "待审核",
            FormationTaskStates.NeedsRework => "需返工",
            FormationTaskStates.Passed => "已验收",
            FormationTaskStates.Blocked => "阻塞",
            _ => task.State
        };
    }

    private static string? BuildProgressSummary(bool isRunning, FormationTaskData? task, List<string> heldLeases)
    {
        if (task is not null)
        {
            var prefix = isRunning ? "处理中" : task.State;
            return $"{prefix} · {task.Title}";
        }

        if (heldLeases.Count > 0)
        {
            return $"持有 {heldLeases.Count} 项写租约";
        }

        return null;
    }

    private static string BuildCardDetail(
        string role,
        string model,
        FormationTaskData? task,
        List<string> heldLeases,
        List<string> changedPaths)
    {
        var parts = new List<string> { $"角色：{RoleDisplayName(role)}" };
        if (!string.IsNullOrWhiteSpace(model))
        {
            parts.Add($"模型：{model}");
        }
        if (task is not null)
        {
            parts.Add($"任务：{task.Title} ({task.State})");
        }
        if (heldLeases.Count > 0)
        {
            parts.Add($"租约：{heldLeases.Count} 项");
        }
        if (changedPaths.Count > 0)
        {
            parts.Add($"改动：{changedPaths.Count} 个文件");
        }

        return string.Join(" · ", parts);
    }

    private static string? BuildTranscriptPreview(List<WorkbenchTranscriptItemDto> items)
    {
        for (var i = items.Count - 1; i >= 0; i--)
        {
            var text = items[i].Text?.Trim();
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text.Length > 140 ? text[..140] + "…" : text;
            }
        }

        return null;
    }

    private static string RoleDisplayName(string? role) => (role ?? string.Empty).ToLowerInvariant() switch
    {
        "coordinator" => "统筹",
        "reviewer" => "审核",
        "outsider" => "外援",
        "learner" => "学习",
        _ => "执行"
    };

    private static FormationReviewBundleData BuildLightweightReviewBundle(
        FormationData? formation,
        List<FormationCollaborationEvent> trace,
        List<WorkspaceLeaseEntry> activeLeases,
        ActivityReviewEvidence activityEvidence,
        List<string> gitChangedFiles)
    {
        var changedFiles = new HashSet<string>(gitChangedFiles, StringComparer.OrdinalIgnoreCase);
        var unverified = new List<string>();
        var artifactPaths = new List<string>(activityEvidence.ArtifactPaths);

        if (formation is not null)
        {
            foreach (var task in formation.Tasks)
            {
                foreach (var sub in task.Submissions)
                {
                    foreach (var p in sub.ChangedPaths)
                    {
                        changedFiles.Add(p);
                    }
                    foreach (var u in sub.Unverified)
                    {
                        if (!unverified.Contains(u, StringComparer.Ordinal))
                        {
                            unverified.Add(u);
                        }
                    }
                    foreach (var art in sub.Artifacts)
                    {
                        if (!string.IsNullOrWhiteSpace(art.Path) &&
                            !artifactPaths.Contains(art.Path, StringComparer.OrdinalIgnoreCase))
                        {
                            artifactPaths.Add(art.Path);
                        }
                    }
                }
            }
        }

        return new FormationReviewBundleData
        {
            FormationId = formation?.Id,
            Objective = formation?.Objective ?? string.Empty,
            FormationStatus = formation?.Status ?? FormationStatuses.InProgress,
            GeneratedAtUtc = DateTimeOffset.UtcNow,
            ChangedFiles = changedFiles.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList(),
            DiffSummary = string.Empty,
            CollaborationTrace = trace,
            ActiveLeases = activeLeases,
            ActivityIds = activityEvidence.ActivityIds,
            ArtifactPaths = artifactPaths,
            UnityZeroErrorsVerified = activityEvidence.UnityZeroErrorsVerified,
            UnverifiedItems = unverified,
            Message = $"变更 {changedFiles.Count} 项 · 轨迹 {trace.Count} 条 · Activity {activityEvidence.ActivityIds.Count} 条"
        };
    }

    private sealed class SubagentDispatchRecord(
        string dispatchId,
        string callerSeatId,
        string targetSeatId,
        string sessionId,
        string turnId,
        string? role,
        string? initialModel,
        string? formationId,
        string? taskId,
        string? attemptId,
        DateTimeOffset startedAtUtc)
    {
        private readonly object _gate = new();
        private string _state = "running";
        private string? _output;
        private string? _error;
        private string? _model = initialModel;
        private DateTimeOffset? _completedAtUtc;

        public string DispatchId { get; } = dispatchId;
        public string CallerSeatId { get; } = callerSeatId;
        public string TargetSeatId { get; } = targetSeatId;
        public string SessionId { get; } = sessionId;
        public string TurnId { get; } = turnId;
        public string? Role { get; } = role;
        public string? InitialModel { get; } = initialModel;
        public string? FormationId { get; } = formationId;
        public string? TaskId { get; } = taskId;
        public string? AttemptId { get; } = attemptId;
        public DateTimeOffset StartedAtUtc { get; } = startedAtUtc;
        public DateTimeOffset? CompletedAtUtc
        {
            get { lock (_gate) return _completedAtUtc; }
        }
        public CancellationTokenSource Cts { get; } = new();
        public TaskCompletionSource CompletionTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task CompletionTask => CompletionTcs.Task;

        public void MarkTerminal(string state, DateTimeOffset completedAtUtc, string? output, string? error, string? model)
        {
            lock (_gate)
            {
                if (!string.Equals(_state, "running", StringComparison.Ordinal))
                {
                    return;
                }

                _state = state;
                _completedAtUtc = completedAtUtc;
                _output = output;
                _error = error;
                if (!string.IsNullOrWhiteSpace(model))
                {
                    _model = model;
                }
            }
        }

        public (string State, string? Output, string? Error, string? Model, DateTimeOffset? CompletedAtUtc) Snapshot()
        {
            lock (_gate)
            {
                return (_state, _output, _error, _model, _completedAtUtc);
            }
        }
    }
}
