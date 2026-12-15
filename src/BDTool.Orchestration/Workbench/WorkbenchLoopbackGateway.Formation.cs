using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BDTool.Contracts;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Workbench;
using BDTool.Contracts.Workspace;
using BDTool.Core.Formation;
using BDTool.Core.IO;
using BDTool.Core.Workspace;
using BDTool.Orchestration.Plugins;
using BDTool.Orchestration.Plugins.BuiltIn;

namespace BDTool.Orchestration.Workbench;

public sealed partial class WorkbenchLoopbackGateway
{
    private const int MaxSubagentDispatchDepth = 2;
    private static readonly AsyncLocal<int> s_subagentDispatchDepth = new();
    private readonly FileWorkspaceLeaseService _leaseService = new();
    private readonly ConcurrentDictionary<string, SubagentDispatchRecord> _subagentDispatches = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _pendingTurnStartBarriers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, FormationProposalRecord> _pendingFormationProposals = new(StringComparer.Ordinal);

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
            groupSeats = group is not null && string.Equals(group.Kind, "formation", StringComparison.OrdinalIgnoreCase) && group.WorkspaceId == seat.WorkspaceId && seat.OwnerSeatId is null
                ? _store.ListSeats(group.Id).Where(s => s.WorkspaceId == seat.WorkspaceId && s.OwnerSeatId is null).ToList() : [];
            activeTurnsSnapshot = new Dictionary<string, ActiveTurn>(_activeTurns, StringComparer.Ordinal);
        }

        var services = workspace is not null ? ResolveWorkspaceServices(workspace.Id) : null;
        var formationRunId = groupSeats.Count > 0 ? group?.FormationRunId : null;
        FormationData? formation = null;

        if (services is not null && !string.IsNullOrWhiteSpace(formationRunId))
        {
            var res = await services.Formation.GetFormationAsync(formationRunId, includeReceipts: false, cancellationToken).ConfigureAwait(false);
            if (res.Status == OperationStatus.Completed && FindMatchingFormationSeat(res.Data, seat.FormationMemberId, seat.Id) is not null)
            {
                formation = res.Data;
            }
        }

        var activeLeases = new List<WorkspaceLeaseEntry>();
        ActivityReviewEvidence activityEvidence = new();
        var gitChangedFiles = new List<string>();
        if (formation is not null && workspace is not null && Directory.Exists(workspace.RootPath))
        {
            var leaseRes = await _leaseService.ExecuteAsync(new WorkspaceLeaseRequest
            {
                ProjectPath = workspace.RootPath,
                Action = "list",
                DryRun = true
            }, cancellationToken).ConfigureAwait(false);
            activeLeases = leaseRes.Leases;

            activityEvidence = await FormationCollaborationTraceBuilder.ReadRecentActivityEvidenceAsync(workspace.RootPath, 15, cancellationToken).ConfigureAwait(false);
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

        var cards = new List<WorkbenchSeatSubagentCardDto>();
        var coveredFormationSeatIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var peer in groupSeats)
        {
            var isRunning = activeTurnsSnapshot.ContainsKey(peer.Id) || peer.Running;
            var matchedFormationSeat = FindMatchingFormationSeat(formation, peer.FormationMemberId, peer.Id);
            if (matchedFormationSeat is null) continue;
            coveredFormationSeatIds.Add(matchedFormationSeat.Id);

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
                var linkedSeat = groupSeats.FirstOrDefault(s => FindMatchingFormationSeat(formation, s.FormationMemberId, s.Id)?.Id == fSeat.Id);
                if (linkedSeat is null && !string.IsNullOrWhiteSpace(fSeat.SessionId)) continue;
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
        await AppendDispatchCardsAsync(seat, cards, formation, services, cancellationToken).ConfigureAwait(false);

        var trace = formation is not null
            ? FormationCollaborationTraceBuilder.BuildTrace(formation)
            : new List<FormationCollaborationEvent>();

        FormationReviewBundleData? reviewBundle = null;
        if (formation is not null)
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
            FormationRunId: formation?.Id,
            FormationObjective: formation?.Objective,
            FormationStatus: formation?.Status ?? (group?.Archived == true ? FormationStatuses.Archived : null),
            CollaborationTrace: trace,
            ActiveLeases: activeLeases,
            ReviewBundle: reviewBundle,
            CanDispatch: CanDispatchWebTask(seat, group),
            BackgroundWaits: ReadBackgroundWaits(seat.Id));
    }

    private static bool CanDispatchWebTask(WorkbenchSeatSessionDto seat, WorkbenchThreadGroupDto? group) =>
        !seat.Archived && group is { Archived: false };

    private WorkbenchSeatSubagentCardDto? FindInspectionCard(WorkbenchSeatSubagentsResponseDto snapshot, string id) =>
        snapshot.Cards.FirstOrDefault(c => c.Id == id || c.SeatId == id) ??
        snapshot.Cards.FirstOrDefault(c => c.Source == "formation" && c.SeatId is not null &&
            _store.FindSeat(c.SeatId)?.FormationMemberId is { } member && id == "formation:" + member);

    private async Task<JsonElement> DispatchWebTaskAsync(string seatId, JsonElement body, CancellationToken token)
    {
        lock (_seatGate)
        {
            var seat = RequireSeat(seatId);
            if (!CanDispatchWebTask(seat, _store.FindGroup(seat.GroupId))) throw Conflict("当前席位不可派发任务");
        }
        if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Any(p => p.Name is not ("requestId" or "prompt" or "model" or "taskCard")))
            throw BadRequest("单任务派发只接受 requestId、prompt、model 和 taskCard");
        var key = Required(RequiredText(body, "requestId"), "requestId");
        var prompt = Required(RequiredText(body, "prompt"), "prompt");
        var card = DirectLlmAgentRunner.ReadTaskCardJson(body) ?? throw BadRequest("缺少任务卡");
        var receipt = await DispatchSubagentCoreAsync(seatId, string.Empty, DirectLlmAgentRunner.BuildTaskCardPrompt(prompt, card), null, null, null,
            isAsync: true, token, requestKey: key, model: OptionalText(body, "model"), freshContext: true, taskCardJson: card).ConfigureAwait(false);
        return JsonSerializer.Deserialize<JsonElement>(receipt);
    }

    private Task<JsonElement> PreflightSubagentAsync(string callerSeatId, JsonElement body, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Any(p => p.Name is not ("seatId" or "model" or "taskCard" or "taskCardJson")))
            throw BadRequest("预检只接受 seatId、model 和 taskCard");
        var requestedSeatId = OptionalText(body, "seatId") ?? string.Empty;
        var requestedModel = OptionalText(body, "model");
        var cardJson = DirectLlmAgentRunner.ReadTaskCardJson(body) ?? throw BadRequest("缺少任务卡");

        WorkbenchSeatSessionDto callerSeat;
        WorkbenchThreadGroupDto? group;
        WorkbenchWorkspaceDto workspace;
        List<WorkbenchSeatSessionDto> workspaceSeats;
        HashSet<string> runningSeatIds;
        lock (_seatGate)
        {
            callerSeat = RequireSeat(callerSeatId);
            group = _store.FindGroup(callerSeat.GroupId);
            workspace = RequireWorkspace(callerSeat.WorkspaceId);
            workspaceSeats = _store.ListSeats()
                .Where(s => string.Equals(s.WorkspaceId, workspace.Id, StringComparison.Ordinal))
                .ToList();
            runningSeatIds = _activeTurns.Keys.ToHashSet(StringComparer.Ordinal);
        }

        static string Backend(WorkbenchSeatSessionDto seat) => WorkbenchWorkspaceStore.MapWireToBackend(seat.Provider, seat.InstanceId);

        static JsonElement BuildResult(bool supported, string? selectedBackend, string? targetSeatId, string? missingCapability, string? reason,
            IReadOnlyList<DispatchReadScope.PreflightPathDiagnostic> pathDiagnostics) =>
            JsonSerializer.SerializeToElement(new
            {
                supported,
                selectedBackend,
                targetSeatId,
                missingCapability,
                reason,
                pathDiagnostics = pathDiagnostics.Select(d => new { path = d.Path, mode = d.Mode, status = d.Status, message = d.Message }).ToArray()
            }, WorkbenchJson.Options);

        var callerRules = MergePermissionRules(callerSeat.Id);
        var trimmedRequested = requestedSeatId.Trim();
        var explicitSeat = string.IsNullOrWhiteSpace(trimmedRequested)
            ? null
            : _store.FindSeat(trimmedRequested) ?? workspaceSeats.FirstOrDefault(s =>
                MatchesSeatIdentity(s.FormationMemberId, trimmedRequested) || string.Equals(s.Title, trimmedRequested, StringComparison.OrdinalIgnoreCase));
        FormationSeatData? formationSeat = null;
        if (explicitSeat is null
            && !string.IsNullOrWhiteSpace(trimmedRequested)
            && !trimmedRequested.StartsWith("ses-", StringComparison.OrdinalIgnoreCase)
            && !trimmedRequested.StartsWith("ses_", StringComparison.OrdinalIgnoreCase))
        {
            formationSeat = FindInProgressFormationSeat(workspace.RootPath, trimmedRequested);
        }
        var initialDiagnostics = explicitSeat is not null && explicitSeat.Id != callerSeat.Id
            ? DispatchReadScope.DiagnosePaths(workspace.RootPath, cardJson, [callerRules, MergePermissionRules(explicitSeat.Id)])
            : DispatchReadScope.DiagnosePaths(workspace.RootPath, cardJson, [callerRules]);

        if (!CanDispatchWebTask(callerSeat, group))
            return Task.FromResult(BuildResult(false, Backend(callerSeat), explicitSeat?.Id, "subagent__dispatch", "当前席位或分组已归档，不可派发任务", initialDiagnostics));

        DispatchReadScope scope;
        try
        {
            scope = new DispatchReadScope(workspace.RootPath, AgentWorkbenchService.DirectModelBackendId, cardJson, journalGrant: true);
        }
        catch (DispatchReadScope.CapabilityMismatch ex)
        {
            return Task.FromResult(BuildResult(false, AgentWorkbenchService.DirectModelBackendId, explicitSeat?.Id, ex.Capability, ex.Reason, initialDiagnostics));
        }
        catch (Exception ex) when (ex is PathPolicyException or InvalidOperationException or ArgumentException)
        {
            var failing = initialDiagnostics.Where(d => d.Status is not ("ok" or "creatable_write_target")).ToArray();
            var hasWriteFailure = failing.Any(d => d.Mode is "write" or "read_write");
            var reason = failing.Length > 0 ? string.Join("；", failing.Select(d => d.Message)) : ex.Message;
            return Task.FromResult(BuildResult(false, AgentWorkbenchService.DirectModelBackendId, explicitSeat?.Id,
                hasWriteFailure ? "workspace.apply" : "workspace.read", reason, initialDiagnostics));
        }

        var needsWrite = scope.AllowsTool("workspace__apply");
        string Permission(WorkbenchSeatSessionDto seat) => NarrowDispatchPermission(callerSeat.PermissionMode, seat.PermissionMode, cardJson);
        string? deniedCapability = null;
        string? deniedReason = null;
        bool CanSelect(WorkbenchSeatSessionDto seat)
        {
            try
            {
                scope.CheckPermissions(WorkbenchWorkspaceStore.MapWireToPermission(Permission(seat)), MergePermissionRules(seat.Id));
                return true;
            }
            catch (DispatchReadScope.CapabilityMismatch ex)
            {
                deniedCapability ??= ex.Capability;
                deniedReason ??= ex.Reason;
                return false;
            }
        }

        var compatibleSeats = workspaceSeats.Where(s => (s.OwnerSeatId is null || s.OwnerSeatId == callerSeatId) && s.Id != callerSeatId && !s.Archived && !s.Running &&
            !runningSeatIds.Contains(s.Id) && Backend(s) == AgentWorkbenchService.DirectModelBackendId)
            .OrderByDescending(s => s.GroupId == callerSeat.GroupId)
            .ThenBy(s => s.Id, StringComparer.Ordinal).ToArray();

        if (!CanSelect(callerSeat))
        {
            var selectedBackend = explicitSeat is not null ? Backend(explicitSeat) : AgentWorkbenchService.DirectModelBackendId;
            return Task.FromResult(BuildResult(false, selectedBackend, explicitSeat?.Id, deniedCapability, deniedReason, initialDiagnostics));
        }

        WorkbenchSeatSessionDto? resolvedTarget = null;
        var synthesizedDirect = false;
        if (!string.IsNullOrWhiteSpace(trimmedRequested))
        {
            if (explicitSeat is not null)
            {
                if (explicitSeat.WorkspaceId != callerSeat.WorkspaceId || (explicitSeat.OwnerSeatId is not null && explicitSeat.OwnerSeatId != callerSeatId))
                    return Task.FromResult(BuildResult(false, Backend(explicitSeat), explicitSeat.Id, "subagent__dispatch", "执行席位不属于当前对话", initialDiagnostics));
                if (Backend(explicitSeat) != AgentWorkbenchService.DirectModelBackendId)
                {
                    var availableIds = compatibleSeats.Where(s => !needsWrite || CanSelect(s)).Select(s => s.Id).ToArray();
                    var cap = needsWrite ? "workspace.apply" : "subagent__dispatch";
                    var msg = $"TASK_SCOPE_UNSUPPORTED: 席位 {explicitSeat.Id} 的后端为 {Backend(explicitSeat)}；subagent__dispatch 要求 direct-model。" +
                        (availableIds.Length == 0 ? "当前工作区没有空闲的兼容席位，请创建 Direct 模型席位。" : "可选 Direct 席位：" + string.Join("、", availableIds));
                    return Task.FromResult(BuildResult(false, Backend(explicitSeat), explicitSeat.Id, cap, msg, initialDiagnostics));
                }
                if (string.Equals(explicitSeat.Id, callerSeatId, StringComparison.Ordinal))
                    return Task.FromResult(BuildResult(false, AgentWorkbenchService.DirectModelBackendId, explicitSeat.Id, "subagent__dispatch", "不能将子任务派发给当前正在执行的席位自身", initialDiagnostics));
                if (!CanSelect(explicitSeat))
                    return Task.FromResult(BuildResult(false, AgentWorkbenchService.DirectModelBackendId, explicitSeat.Id, deniedCapability, deniedReason, initialDiagnostics));
                resolvedTarget = explicitSeat;
            }
            else if (trimmedRequested.StartsWith("ses-", StringComparison.OrdinalIgnoreCase) || trimmedRequested.StartsWith("ses_", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(BuildResult(false, AgentWorkbenchService.DirectModelBackendId, trimmedRequested, "subagent__dispatch", "指定的执行会话不存在", initialDiagnostics));
            }
            else if (Backend(callerSeat) != AgentWorkbenchService.DirectModelBackendId)
            {
                var template = compatibleSeats.FirstOrDefault(CanSelect);
                if (template is not null)
                {
                    resolvedTarget = template;
                }
                else if (TryResolveDirectModelFallback(requestedModel, callerSeat, formationSeat, out _, out _, out var fallbackError))
                {
                    var defaultPerm = !string.IsNullOrWhiteSpace(callerSeat.PermissionMode)
                        ? callerSeat.PermissionMode
                        : _store.ReadPreferences().DefaultPermissionMode;
                    var syntheticPerm = NarrowDispatchPermission(callerSeat.PermissionMode, defaultPerm, cardJson);
                    try
                    {
                        scope.CheckPermissions(WorkbenchWorkspaceStore.MapWireToPermission(syntheticPerm), callerRules);
                    }
                    catch (DispatchReadScope.CapabilityMismatch ex)
                    {
                        return Task.FromResult(BuildResult(false, AgentWorkbenchService.DirectModelBackendId,
                            null, ex.Capability, ex.Reason, initialDiagnostics));
                    }
                    synthesizedDirect = true;
                }
                else if (!string.IsNullOrWhiteSpace(requestedModel))
                {
                    return Task.FromResult(BuildResult(false, AgentWorkbenchService.DirectModelBackendId,
                        null, "model", fallbackError ?? ("指定的执行模型不可用：" + requestedModel), initialDiagnostics));
                }
                else if (deniedCapability is not null)
                {
                    return Task.FromResult(BuildResult(false, AgentWorkbenchService.DirectModelBackendId,
                        null, deniedCapability, deniedReason, initialDiagnostics));
                }
                else
                {
                    return Task.FromResult(BuildResult(false, Backend(callerSeat),
                        null, needsWrite ? "workspace.apply" : "subagent__dispatch",
                        fallbackError ?? "当前工作区没有空闲的兼容 Direct 模型席位", initialDiagnostics));
                }
            }
        }
        else if (Backend(callerSeat) != AgentWorkbenchService.DirectModelBackendId)
        {
            var template = compatibleSeats.FirstOrDefault(CanSelect);
            if (template is not null)
            {
                resolvedTarget = template;
            }
            else if (TryResolveDirectModelFallback(requestedModel, callerSeat, formationSeat, out _, out _, out var fallbackError))
            {
                var defaultPerm = !string.IsNullOrWhiteSpace(callerSeat.PermissionMode)
                    ? callerSeat.PermissionMode
                    : _store.ReadPreferences().DefaultPermissionMode;
                var syntheticPerm = NarrowDispatchPermission(callerSeat.PermissionMode, defaultPerm, cardJson);
                try
                {
                    scope.CheckPermissions(WorkbenchWorkspaceStore.MapWireToPermission(syntheticPerm), callerRules);
                }
                catch (DispatchReadScope.CapabilityMismatch ex)
                {
                    return Task.FromResult(BuildResult(false, AgentWorkbenchService.DirectModelBackendId,
                        null, ex.Capability, ex.Reason, initialDiagnostics));
                }
                synthesizedDirect = true;
            }
            else if (!string.IsNullOrWhiteSpace(requestedModel))
            {
                return Task.FromResult(BuildResult(false, AgentWorkbenchService.DirectModelBackendId,
                    null, "model", fallbackError ?? ("指定的执行模型不可用：" + requestedModel), initialDiagnostics));
            }
            else if (deniedCapability is not null)
            {
                return Task.FromResult(BuildResult(false, AgentWorkbenchService.DirectModelBackendId,
                    null, deniedCapability, deniedReason, initialDiagnostics));
            }
            else
            {
                return Task.FromResult(BuildResult(false, Backend(callerSeat),
                    null, needsWrite ? "workspace.apply" : "subagent__dispatch",
                    fallbackError ?? "当前工作区没有空闲的兼容 Direct 模型席位", initialDiagnostics));
            }
        }

        var effectiveSeat = resolvedTarget ?? callerSeat;
        var effectiveDiagnostics = effectiveSeat.Id == callerSeat.Id
            ? initialDiagnostics
            : DispatchReadScope.DiagnosePaths(workspace.RootPath, cardJson, [callerRules, MergePermissionRules(effectiveSeat.Id)]);

        if (!synthesizedDirect && requestedModel is not null)
        {
            var selected = ResolveSeatModel(effectiveSeat, requestedModel, null);
            if (string.IsNullOrWhiteSpace(selected.ModelId) || (selected.ProfileId is not null &&
                !_modelProfiles.ListProfiles().Any(p => p.Id == selected.ProfileId && GetEffectiveEnabledModels(p).Contains(selected.ModelId))))
            {
                return Task.FromResult(BuildResult(false, AgentWorkbenchService.DirectModelBackendId, resolvedTarget?.Id,
                    "model", "指定的执行模型不可用：" + requestedModel, effectiveDiagnostics));
            }
        }

        var failingPaths = effectiveDiagnostics.Where(d => d.Status is not ("ok" or "creatable_write_target")).ToArray();
        if (failingPaths.Length > 0)
        {
            var hasWriteFailure = failingPaths.Any(d => d.Mode is "write" or "read_write");
            return Task.FromResult(BuildResult(false, AgentWorkbenchService.DirectModelBackendId, resolvedTarget?.Id,
                hasWriteFailure ? "workspace.apply" : "workspace.read",
                string.Join("；", failingPaths.Select(d => d.Message)), effectiveDiagnostics));
        }

        return Task.FromResult(BuildResult(true, AgentWorkbenchService.DirectModelBackendId, resolvedTarget?.Id, null, null, effectiveDiagnostics));
    }

    internal async Task<WorkbenchSubagentContextResponseDto> ReadSubagentContextAsync(
        string seatId,
        string subagentId,
        CancellationToken cancellationToken)
    {
        var snapshot = await ReadSeatSubagentsAsync(seatId, cancellationToken).ConfigureAwait(false);
        var card = FindInspectionCard(snapshot, subagentId);
        if (card is null)
        {
            throw NotFound("子智能体或编队成员不存在");
        }

        List<WorkbenchTranscriptItemDto> items;
        if (card.DispatchId is not null)
            card = RecheckReviewCard(card, RequireWorkspace(RequireSeat(seatId).WorkspaceId).RootPath, cancellationToken);
        if (!string.IsNullOrWhiteSpace(card.SeatId))
        {
            EnsureSubagentSeatTarget(seatId, card, snapshot.FormationRunId);
            items = _store.ListItems(card.SeatId);
            if (card.DispatchId is not null) items.RemoveAll(item => item.TurnId != card.TurnId);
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

        var sourceLabel = card.DispatchId is not null ? $"委派任务 · {card.AgentName}" : string.Equals(card.Source, "native", StringComparison.Ordinal)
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
        var card = FindInspectionCard(snapshot, subagentId);
        if (card is null)
        {
            throw NotFound("子智能体或编队成员不存在");
        }

        if (!string.IsNullOrWhiteSpace(card.SeatId))
        {
            var existing = _store.FindSeat(card.SeatId);
            if (existing is not null)
            {
                EnsureSubagentSeatTarget(seatId, card, snapshot.FormationRunId);
                if (card.DispatchId is not null && existing.OwnerSeatId != seatId)
                    throw Conflict("旧派发仅可查看本次尝试的上下文");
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
            if (group is null || group.WorkspaceId != workspace.Id ||
                card.Source != "native" && (card.Source != "formation" || snapshot.FormationRunId is null || group.FormationRunId != snapshot.FormationRunId))
                throw NotFound("子智能体或编队成员不存在");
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
            tsNow, OwnerSeatId: card.Source == "native" ? seatId : null);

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
        var card = FindInspectionCard(snapshot, subagentId);
        if (card is null)
        {
            throw NotFound("子智能体或编队成员不存在");
        }

        if (card.DispatchId is not null)
            return await UpdateDispatchInspectionAsync(seatId, card.DispatchId, RequiredText(body, "action"), body, cancellationToken).ConfigureAwait(false);

        var targetSeatId = card.SeatId;
        if (string.IsNullOrWhiteSpace(targetSeatId))
        {
            await EnsureSubagentSeatSessionAsync(seatId, subagentId, cancellationToken).ConfigureAwait(false);
            var after = await ReadSeatSubagentsAsync(seatId, cancellationToken).ConfigureAwait(false);
            targetSeatId = FindInspectionCard(after, subagentId)?.SeatId
                ?? throw Conflict("无法为该子智能体创建对话席位");
        }

        lock (_seatGate)
        {
            EnsureSubagentSeatTarget(seatId, card with { SeatId = targetSeatId }, snapshot.FormationRunId);
            return QueueMessage(targetSeatId, body);
        }
    }

    private void EnsureSubagentSeatTarget(string callerSeatId, WorkbenchSeatSubagentCardDto card, string? formationRunId)
    {
        if (string.IsNullOrWhiteSpace(card.SeatId))
            throw Conflict("子智能体尚未绑定可写入的执行席位");

        lock (_seatGate)
        {
            var caller = RequireSeat(callerSeatId);
            var target = _store.FindSeat(card.SeatId);
            if (target is null || target.WorkspaceId != caller.WorkspaceId)
                throw NotFound("子智能体不属于当前对话");

            if (card.Source == "dispatch")
            {
                if (card.CallerSeatId != callerSeatId || !_subagentDispatches.TryGetValue(card.DispatchId ?? string.Empty, out var dispatch) ||
                    dispatch.WorkspaceId != caller.WorkspaceId || dispatch.CallerSeatId != callerSeatId || dispatch.TargetSeatId != target.Id || dispatch.TurnId != card.TurnId)
                    throw NotFound("派发记录不属于当前对话");
                return;
            }

            if (card.Source == "native" && target.OwnerSeatId == caller.Id && target.FormationMemberId == card.Id) return;
            if (card.Source != "formation" || string.IsNullOrWhiteSpace(formationRunId) ||
                caller.OwnerSeatId is not null || target.OwnerSeatId is not null || target.GroupId != caller.GroupId ||
                _store.FindGroup(caller.GroupId)?.FormationRunId != formationRunId)
                throw NotFound("编队成员不属于当前对话");
        }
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

    internal async Task<string> HandleSubagentToolFromTurnAsync(
        string callerSeatId,
        DirectLlmAgentRunner.SubagentToolRequest req,
        CancellationToken cancellationToken,
        string? workspaceId = null,
        string? parentTurnId = null)
    {
        ArgumentNullException.ThrowIfNull(req);
        if (workspaceId is not null || parentTurnId is not null || DirectLlmAgentRunner.IsSeatTool(req.ToolName))
        {
            lock (_seatGate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (workspaceId != RequireSeat(callerSeatId).WorkspaceId || parentTurnId is null ||
                    !_activeTurns.TryGetValue(callerSeatId, out var active) || active.TurnId != parentTurnId || active.Token.IsCancellationRequested)
                    throw new ApiError(403, "active_parent_required", "需要当前对话的活动父轮");
                if (req.ToolName == DirectLlmAgentRunner.ListSeatsTool) return OwnedSeatRoster(callerSeatId).GetRawText();
                if (req.ToolName == DirectLlmAgentRunner.CollapseSeatTool) return CollapseOwnedSeatLocked(callerSeatId, req.SeatId);
                if (req.ToolName == DirectLlmAgentRunner.CreateSeatTool) return CreateOwnedDirectSeatLocked(callerSeatId, req);
            }
        }
        if (DirectLlmAgentRunner.IsHandoffTool(req.ToolName))
        {
            string inspectId;
            lock (_seatGate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (workspaceId is null || parentTurnId is null || RequireSeat(callerSeatId).WorkspaceId != workspaceId ||
                    !_activeTurns.TryGetValue(callerSeatId, out var turn) || turn.TurnId != parentTurnId || turn.Token.IsCancellationRequested)
                    throw new ApiError(403, "active_parent_required", "交接工具需要绑定当前工作区的活动父轮");
                var body = req.HandoffArguments ?? throw BadRequest("缺少交接参数");
                if (req.ToolName == DirectLlmAgentRunner.RegisterHandoffTool)
                    return RegisterBatchHandoff(callerSeatId, parentTurnId, body).GetRawText();
                inspectId = RequiredText(body, "handoffId");
                if (req.ToolName == DirectLlmAgentRunner.ReviewHandoffTool)
                    return ReviewBatchHandoff(callerSeatId, parentTurnId, inspectId).GetRawText();
            }
            return GetBatchHandoff(callerSeatId, inspectId, cancellationToken).GetRawText();
        }
        if (req.ToolName != "subagent__dispatch")
        {
            var requested = (req.DispatchIds ?? []).Append(req.DispatchId ?? string.Empty).Where(id => !string.IsNullOrWhiteSpace(id));
            if (requested.Any(id => !_subagentDispatches.TryGetValue(id.Trim(), out var r)
                    ? !_unreadableDispatchFiles.Contains(id.Trim()) : r.CallerSeatId != callerSeatId))
                return JsonSerializer.Serialize(new { status = "not_found", error = "派发记录不属于当前席位" });
        }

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
                cancellationToken, req.RequestId, req.CallId, req.Model, req.FreshContext, req.TaskCardJson).ConfigureAwait(false),
            "subagent__status" => BuildSubagentStatusJson(req.DispatchId),
            DirectLlmAgentRunner.ReviewEvidenceTool or DirectLlmAgentRunner.InspectReviewTool or DirectLlmAgentRunner.FinalizeReviewTool => await HandleReviewToolAsync(callerSeatId, req, cancellationToken).ConfigureAwait(false),
            "subagent__wait" => await WaitForSubagentsAsync(req, cancellationToken, callerSeatId).ConfigureAwait(false),
            "subagent__cancel" => await CancelSubagentAndWaitAsync(req.DispatchId, cancellationToken).ConfigureAwait(false),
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
        CancellationToken cancellationToken, string? requestKey = null, string? callId = null,
        string? model = null, bool freshContext = true, string? taskCardJson = null, string? reworkOfDispatchId = null, string? handoffId = null, Action? checkAdmission = null,
        string? approvedParentTurnId = null, bool manualRetry = false)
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
        if (!freshContext && trimmedFormationId is null && trimmedTaskId is not null)
        {
            var existing = _subagentDispatches.Values.Where(r => r.CallerSeatId == callerSeatId &&
                r.FormationId is null && r.TaskId == trimmedTaskId && (string.IsNullOrWhiteSpace(requestedSeatId) || requestedSeatId == r.TargetSeatId))
                .OrderByDescending(r => r.StartedAtUtc).FirstOrDefault();
            if (existing is null || !CanResumeOwnedTask(existing)) return JsonSerializer.Serialize(new { status = "not_found", taskId = trimmedTaskId });
            return SerializeDispatchSnapshot(existing, true);
        }
        if (!freshContext && reworkOfDispatchId is null && trimmedFormationId is not null && trimmedTaskId is not null)
        {
            var original = _subagentDispatches.Values.Where(r => r.CallerSeatId == callerSeatId && r.FormationId == trimmedFormationId &&
                r.TaskId == trimmedTaskId && (string.IsNullOrWhiteSpace(requestedSeatId) || r.TargetSeatId == requestedSeatId))
                .OrderByDescending(r => r.StartedAtUtc).FirstOrDefault();
            if (original is not null && CanResumeOwnedTask(original)) return SerializeDispatchSnapshot(original, true);
        }
        if (!freshContext && reworkOfDispatchId is null)
            return JsonSerializer.Serialize(new { status = "failed", error = "复用执行会话需要本对话原任务的派发记录" });
        if ((trimmedFormationId is null) != (trimmedTaskId is null))
        {
            return JsonSerializer.Serialize(new
            {
                status = "failed",
                error = "绑定编队任务时必须同时提供 formationId 与 taskId"
            }, WorkbenchJson.Options);
        }

        string? parentTurnId;
        lock (_seatGate) parentTurnId = handoffId == null ? _activeTurns.GetValueOrDefault(callerSeatId)?.TurnId :
            approvedParentTurnId ?? throw Conflict("缺少已批准的交接父轮");
        var key = !string.IsNullOrWhiteSpace(requestKey) ? requestKey : $"{parentTurnId}:{callId ?? Guid.NewGuid().ToString("N")}";
        var dispatchId = "disp-" + SubagentKey(callerSeatId, key);
        var fingerprint = SubagentKey(requestedSeatId, prompt, role, trimmedFormationId, trimmedTaskId, model, freshContext.ToString(), taskCardJson);
        IDisposable? admission = await KeyedFileLock.AcquireAsync(Path.Combine(DispatchDirectory, dispatchId + ".json"), cancellationToken).ConfigureAwait(false);
        var turnId = "turn-" + Guid.NewGuid().ToString("N");
        SubagentDispatchRecord? record = null;
        WorkbenchSeatSessionDto? targetSeat = null;
        var turnStartBarrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? barrierSeatId = null;
        var acquiredLeases = new List<WorkspaceLeaseRequest>();
        var leasesTransferred = false;

        try
        {
            lock (_seatGate)
                if (ReservedHandoff(callerSeatId, key) != handoffId) throw Conflict("requestId 已由批次交接保留");
            if (_unreadableDispatchFiles.Contains(dispatchId)) return UnreadableDispatch(dispatchId);
            if (_subagentDispatches.TryGetValue(dispatchId, out var prior)) return ExistingDispatch(prior, fingerprint);
            SubagentDispatchRecord? predecessor = null;
            if (reworkOfDispatchId is not null && (!_subagentDispatches.TryGetValue(reworkOfDispatchId, out predecessor) ||
                predecessor.CallerSeatId != callerSeatId || predecessor.TargetSeatId != requestedSeatId || predecessor.FormationId != trimmedFormationId ||
                !(predecessor.Snapshot().State is "completed" or "cancelled" || handoffId != null && predecessor.Snapshot().State == "failed" && (manualRetry || predecessor.ProviderOverloadedBeforeExecution))))
                throw Conflict("原尝试尚不可续办");
            if (!freshContext && predecessor is not null && !CanResumeOwnedTask(predecessor))
                throw Conflict("执行会话不专属于当前对话及原任务，不能复用");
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
                if (targetExecutorSeat?.DispatchMode == DispatchModes.Session)
                {
                    var pending = targetTask.Attempts.LastOrDefault();
                    var grant = targetFormation.SessionAuthorizations.FirstOrDefault(a => a.Id == pending?.SessionAuthorizationId);
                    if (targetTask.State != FormationTaskStates.DispatchRequested || pending?.DispatchMode != DispatchModes.Session ||
                        pending.State != AttemptStates.Dispatching || grant is null || grant.ExpiresAt <= DateTimeOffset.UtcNow ||
                        (grant.Scope != targetTask.Id && grant.Scope != "*"))
                        throw Conflict("Session 派发必须先由用户授权并准备本次任务尝试。");
                }
                if (targetTask.State is not (FormationTaskStates.Ready or FormationTaskStates.NeedsRework or FormationTaskStates.DispatchRequested))
                    throw Conflict($"任务状态为 {targetTask.State}，不能启动新的执行回合，请回查原任务。");
                if (targetTask.State == FormationTaskStates.DispatchRequested && targetExecutorSeat?.DispatchMode != DispatchModes.Session)
                    throw Conflict("任务已由其他请求准备派发，请回查原请求。");
            }

            var effectiveRequestedSeatId = !string.IsNullOrWhiteSpace(requestedSeatId)
                ? requestedSeatId
                : (targetTask?.ExecutorSeatId ?? string.Empty);
            var effectiveRole = !string.IsNullOrWhiteSpace(role)
                ? role
                : targetExecutorSeat?.Role;

            // All worker selection paths below require Direct. Check its scoped capabilities before materializing any worker.
            var scope = taskCardJson is null ? null : new DispatchReadScope(RequireWorkspace(callerSeat.WorkspaceId).RootPath,
                AgentWorkbenchService.DirectModelBackendId, taskCardJson);
            string Permission(WorkbenchSeatSessionDto seat) => targetTask?.Workspace.Access == "read" ? "ask" :
                NarrowDispatchPermission(callerSeat.PermissionMode, seat.PermissionMode, taskCardJson);
            var handoffPolicySeats = new HashSet<string>(StringComparer.Ordinal);
            string? writePolicySeat = null;
            void CheckSeat(WorkbenchSeatSessionDto seat)
            {
                if (scope is null) return;
                var rules = MergePermissionRules(seat.Id);
                if (handoffId is null)
                {
                    scope.CheckPermissions(WorkbenchWorkspaceStore.MapWireToPermission(Permission(seat)), rules);
                    if (scope.AllowsTool("workspace__apply")) writePolicySeat = seat.Id;
                }
                else
                {
                    scope.CheckHandoffPermissions(rules);
                    handoffPolicySeats.Add(seat.Id);
                }
            }
            CheckSeat(callerSeat);
            var selectedExisting = false;
            targetSeat = await ResolveOrCreateSubagentTargetSeatAsync(
                callerSeatId,
                effectiveRequestedSeatId,
                effectiveRole,
                targetExecutorSeat,
                cancellationToken, freshContext || (callId is null && string.IsNullOrWhiteSpace(requestedSeatId)), CheckSeat, Permission,
                scope?.AllowsTool("workspace__apply") == true, () => selectedExisting = true, model).ConfigureAwait(false);


            if (freshContext && selectedExisting && targetSeat.Id != callerSeatId)
            {
                var effectivePermWire = Permission(targetSeat);
                var effectivePerm = WorkbenchWorkspaceStore.MapWireToPermission(effectivePermWire);
                var isVirginExplicitOwnedSeat = false;
                if (!string.IsNullOrWhiteSpace(requestedSeatId)
                    && string.Equals(targetSeat.OwnerSeatId, callerSeatId, StringComparison.Ordinal)
                    && !targetSeat.Running
                    && !targetSeat.Archived
                    && !targetSeat.Collapsed)
                {
                    lock (_seatGate)
                    {
                        var liveSeat = _store.FindSeat(targetSeat.Id);
                        if (liveSeat is not null
                            && string.Equals(liveSeat.OwnerSeatId, callerSeatId, StringComparison.Ordinal)
                            && !liveSeat.Running
                            && !liveSeat.Archived
                            && !liveSeat.Collapsed
                            && !_activeTurns.ContainsKey(liveSeat.Id)
                            && !_subagentDispatches.Values.Any(r => string.Equals(r.TargetSeatId, liveSeat.Id, StringComparison.Ordinal))
                            && _store.ListReceipts(liveSeat.Id).Count == 0
                            && _store.ListItems(liveSeat.Id).Count == 0)
                        {
                            var workDir = liveSeat.WorkingDirectory ?? RequireWorkspace(callerSeat.WorkspaceId).RootPath;
                            var existingSession = _agentWorkbench.GetSession(workDir, liveSeat.ExternalSessionId ?? liveSeat.Id);
                            if (existingSession is null || existingSession.Messages.Count == 0)
                            {
                                isVirginExplicitOwnedSeat = true;
                                var updatedModel = model ?? liveSeat.Model;
                                if (!string.Equals(liveSeat.Model, updatedModel, StringComparison.Ordinal)
                                    || !string.Equals(liveSeat.PermissionMode, effectivePermWire, StringComparison.Ordinal))
                                {
                                    var events = new List<WorkbenchEventEnvelopeDto>();
                                    targetSeat = AppendSeatLocked(liveSeat with
                                    {
                                        Model = updatedModel,
                                        PermissionMode = effectivePermWire,
                                        UpdatedAt = DateTimeOffset.UtcNow
                                    }, events);
                                    PublishEvents(events);
                                }
                                else
                                {
                                    targetSeat = liveSeat;
                                }

                                if (existingSession is not null)
                                {
                                    existingSession.PermissionMode = effectivePerm;
                                }
                            }
                        }
                    }
                }

                if (!isVirginExplicitOwnedSeat)
                {
                    // The selected seat supplies its backend/model policy, never its transcript or linked contexts.
                    var backend = WorkbenchWorkspaceStore.MapWireToBackend(targetSeat.Provider, targetSeat.InstanceId);
                    var sessionDir = targetSeat.WorkingDirectory ?? RequireWorkspace(callerSeat.WorkspaceId).RootPath;
                    var session = _agentWorkbench.CreateSession(sessionDir,
                        targetSeat.Title, backend, ResolveSeatModel(targetSeat, model ?? targetSeat.Model, null).ProfileId ?? string.Empty,
                        effectivePerm);
                    MarkSessionInternalIfSupported(sessionDir, session.SessionId);
                    var now = DateTimeOffset.UtcNow;
                    lock (_seatGate)
                    {
                        var events = new List<WorkbenchEventEnvelopeDto>();
                        targetSeat = AppendSeatLocked(targetSeat with { Id = session.SessionId, ExternalSessionId = session.SessionId, GroupId = callerSeat.GroupId,
                            Model = model ?? targetSeat.Model, PermissionMode = effectivePermWire, Running = false, ActiveTurnId = null, LinkedContexts = null, LastSeq = 0,
                            CreatedAt = now, UpdatedAt = now, Archived = false, OwnerSeatId = callerSeatId, Collapsed = false }, events);
                        PublishEvents(events);
                    }
                }
            }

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

            var requestBody = JsonSerializer.SerializeToElement(new
            {
                clientRequestId = dispatchId,
                model,
                permissionMode = Permission(targetSeat),
                prompt
            });

            if (model is not null)
            {
                var selected = ResolveSeatModel(targetSeat, model, null);
                if (string.IsNullOrWhiteSpace(selected.ModelId) || (selected.ProfileId is not null &&
                    !_modelProfiles.ListProfiles().Any(p => p.Id == selected.ProfileId && GetEffectiveEnabledModels(p).Contains(selected.ModelId))))
                    throw BadRequest("指定的执行模型不可用：" + model);
            }

            var targetSessionId = !string.IsNullOrWhiteSpace(targetSeat.ExternalSessionId)
                ? targetSeat.ExternalSessionId
                : targetSeat.Id;
            var targetActorId = !string.IsNullOrWhiteSpace(targetSeat.FormationMemberId)
                ? targetSeat.FormationMemberId
                : targetSeat.Id;
            var startedAtUtc = DateTimeOffset.UtcNow;

            if (targetTask is not null && targetActorId != targetTask.ExecutorSeatId)
                throw Conflict("目标席位不是当前任务的执行席位。");

            if (targetTask?.Workspace.WritePaths.Count > 0)
            {
                var root = RequireWorkspace(callerSeat.WorkspaceId).RootPath;
                foreach (var path in targetTask.Workspace.WritePaths.Order(StringComparer.Ordinal))
                {
                    var leaseRequest = new WorkspaceLeaseRequest
                    {
                        ProjectPath = root, Action = "acquire", HolderId = targetTask.ExecutorSeatId, RelativePath = path,
                        ClaimId = $"formation:{trimmedFormationId}:task:{trimmedTaskId}:{dispatchId}-start",
                        Reason = $"formation:{trimmedFormationId}:task:{trimmedTaskId}", DryRun = false,
                        TtlSeconds = (int)Math.Clamp((long)targetFormation!.Budget.TimeoutMinutes * 60, 600, 86400)
                    };
                    var lease = await _leaseService.ExecuteAsync(leaseRequest, cancellationToken).ConfigureAwait(false);
                    if (!lease.Acquired || lease.ConflictDetected) throw Conflict(lease.Message);
                    acquiredLeases.Add(leaseRequest);
                }
            }

            lock (_seatGate)
            {
                if (_subagentDispatches.TryGetValue(dispatchId, out prior)) return ExistingDispatch(prior, fingerprint);
                checkAdmission?.Invoke();
                if (ReservedHandoff(callerSeatId, key) != handoffId) throw Conflict("requestId 已由批次交接保留");
                if (targetTask is not null && _subagentDispatches.Values.Where(r =>
                    r.WorkspaceId == callerSeat.WorkspaceId && r.FormationId == trimmedFormationId && r.TaskId == trimmedTaskId)
                    .OrderByDescending(r => r.StartedAtUtc).FirstOrDefault() is { } bound &&
                    (bound.Snapshot().State is "running" or "unknown" ||
                     (targetTask.State != FormationTaskStates.NeedsRework && !(targetExecutorSeat?.DispatchMode == DispatchModes.Session &&
                        targetTask.State == FormationTaskStates.DispatchRequested && targetTask.Attempts.LastOrDefault()?.Id != bound.AttemptId))))
                    return bound.CallerSeatId == callerSeatId ? SerializeDispatchSnapshot(bound, true) :
                        JsonSerializer.Serialize(new { status = "failed", error = "编队任务已由其他席位派发" });
                if (_activeTurns.ContainsKey(targetSeat.Id)) throw Conflict("当前席位正在执行上一轮对话");
                if (RequireSeat(targetSeat.Id) is { Collapsed: true } reopened)
                {
                    var events = new List<WorkbenchEventEnvelopeDto>();
                    AppendSeatLocked(reopened with { Collapsed = false }, events);
                    PublishEvents(events);
                }
                var parent = _subagentDispatches.Values.FirstOrDefault(r => r.TargetSeatId == callerSeatId && r.TurnId == parentTurnId);
                record = new(dispatchId, callerSeatId, targetSeat.Id, targetSessionId, turnId, effectiveRole, model ?? targetSeat.Model,
                    trimmedFormationId, predecessor?.TaskId ?? trimmedTaskId ?? "task-" + dispatchId[5..], "attempt-" + dispatchId[5..], startedAtUtc)
                {
                    WorkspaceId = callerSeat.WorkspaceId, ParentTurnId = parentTurnId ?? predecessor?.ParentTurnId,
                    ParentTaskId = parent?.TaskId ?? predecessor?.ParentTaskId, PreviousAttemptId = predecessor?.AttemptId,
                    RequestKey = key, Fingerprint = fingerprint, TaskCardJson = taskCardJson, Prompt = prompt,
                    HandoffPolicySeats = handoffId is null ? null : handoffPolicySeats.Append(targetSeat.Id).Distinct().ToArray(),
                    WritePolicySeat = writePolicySeat
                };
                SaveDispatch(record);
                _subagentDispatches[dispatchId] = record;
                barrierSeatId = turnId;
                _pendingTurnStartBarriers[turnId] = turnStartBarrier.Task;
                PublishDispatchUpdatedLocked(record);
                s_subagentDispatchDepth.Value++;
                try
                {
                    var queued = QueueMessageWithTurn(targetSeat.Id, requestBody, turnId);
                    if (queued.TurnId != turnId) throw Conflict("原派发回执与预留回合不一致，请人工核对");
                }
                finally { s_subagentDispatchDepth.Value--; }
            }
            if (trimmedFormationId is not null && trimmedTaskId is not null && targetTask is not null)
            {
                var targetServices = ResolveWorkspaceServices(targetSeat.WorkspaceId);
                var effectiveFormationService = targetServices.Formation ?? formationService!;
                var (boundOk, boundAttemptId, bindError) = await BindFormationTaskForSubagentDispatchAsync(
                    effectiveFormationService,
                    callerSeat,
                    targetSeat with { Model = model ?? targetSeat.Model },
                    targetActorId,
                    targetSessionId,
                    trimmedFormationId,
                    trimmedTaskId,
                    targetTask,
                    dispatchId,
                    turnId,
                    cancellationToken).ConfigureAwait(false);

                if (!boundOk)
                {
                    CancelTurnIfMatches(targetSeat.Id, turnId);
                    lock (_seatGate) FinishSubagentLocked(record, "failed", null, bindError);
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

                lock (_seatGate)
                {
                    record.AttemptId = boundAttemptId ?? record.AttemptId;
                    SaveDispatch(record);
                }
                leasesTransferred = true;
            }

            if (barrierSeatId is not null)
            {
                _pendingTurnStartBarriers.TryRemove(barrierSeatId, out _);
                turnStartBarrier.TrySetResult();
                barrierSeatId = null;
            }

            admission.Dispose();
            admission = null;

            if (isAsync)
            {
                return SerializeDispatchSnapshot(record, false);
            }

            await record.CompletionTask.WaitAsync(cancellationToken).ConfigureAwait(false);

            return SerializeDispatchSnapshot(record, includeDetails: true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (DispatchReadScope.CapabilityMismatch ex)
        {
            return JsonSerializer.Serialize(new { status = "failed", dispatchId, errorCode = "TASK_CAPABILITY_UNSUPPORTED",
                selectedBackend = AgentWorkbenchService.DirectModelBackendId, missingCapability = ex.Capability, reason = ex.Reason, error = ex.Message }, WorkbenchJson.Options);
        }
        catch (DispatchBackendMismatch ex)
        {
            return JsonSerializer.Serialize(new { status = "failed", dispatchId, seatId = ex.SeatId,
                formationId = trimmedFormationId, taskId = trimmedTaskId, errorCode = "TASK_SCOPE_UNSUPPORTED",
                selectedBackend = ex.Backend, requiredBackend = AgentWorkbenchService.DirectModelBackendId,
                missingCapability = ex.MissingCapability, reason = ex.Message,
                availableSeatIds = ex.Options, error = ex.Message }, WorkbenchJson.Options);
        }
        catch (Exception ex)
        {
            if (record is not null && _subagentDispatches.ContainsKey(dispatchId))
            {
                lock (_seatGate)
                    if (!_disposed) FinishSubagentLocked(record, "unknown", null, ex.Message);
                return SerializeDispatchSnapshot(record, true);
            }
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
                if (targetSeat is not null) CancelTurnIfMatches(targetSeat.Id, turnId);
                turnStartBarrier.TrySetCanceled();
                _pendingTurnStartBarriers.TryRemove(barrierSeatId, out _);
                lock (_seatGate)
                    if (!_disposed && record is not null && record.Snapshot().State == "running")
                        FinishSubagentLocked(record, "unknown", null, "派发准备中断，请核对原回执");
            }
            admission?.Dispose();
            if (!leasesTransferred)
            {
                foreach (var lease in acquiredLeases)
                {
                    lease.Action = "release";
                    await _leaseService.ExecuteAsync(lease, CancellationToken.None).ConfigureAwait(false);
                }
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
        FormationTaskData admittedTask,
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
        if (targetActorId != task.ExecutorSeatId || task.ExecutorSeatId != admittedTask.ExecutorSeatId ||
            task.Workspace.Access != admittedTask.Workspace.Access || !task.Workspace.WritePaths.SequenceEqual(admittedTask.Workspace.WritePaths) ||
            task.State != admittedTask.State || task.Attempts.LastOrDefault()?.Id != admittedTask.Attempts.LastOrDefault()?.Id)
            return (false, null, "任务执行席位、范围或尝试已变化，请回查原任务。");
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
                ActorId = callerActorId,
                ExpectedReviewId = task.Reviews.LastOrDefault()?.Id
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
                if (executorSeat.DispatchMode == DispatchModes.Session)
                    return (false, null, "Session 模式必须先授权并准备派发。");
                var prepRes = await formationService.PrepareTaskDispatchAsync(new PrepareTaskDispatchRequest
                {
                    FormationId = formationId,
                    TaskId = taskId,
                    RequestId = $"{dispatchId}-prepare",
                    ActorId = callerActorId,
                    DispatchMode = executorSeat.DispatchMode,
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
                var pending = task.Attempts.LastOrDefault();
                if (pending?.DispatchMode != executorSeat.DispatchMode || pending.State != AttemptStates.Dispatching ||
                    (executorSeat.DispatchMode == DispatchModes.Session && string.IsNullOrWhiteSpace(pending.SessionAuthorizationId)))
                    return (false, null, "任务没有当前模式下已准备的尝试或所需的 Session 授权。");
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
                    ExpectedAttemptId = pending.Id,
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
            else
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
                if (task.Attempts.LastOrDefault()?.DispatchMode != DispatchModes.Manual)
                    return (false, null, "当前任务没有待启动的手动尝试。");
                var startRes = await formationService.StartManualTaskAsync(new TaskCommandRequest
                {
                    FormationId = formationId,
                    TaskId = taskId,
                    RequestId = $"{dispatchId}-start",
                    ActorId = targetActorId,
                    AgentId = targetActorId,
                    SessionId = targetSessionId,
                    ExpectedAttemptId = task.Attempts.Last().Id,
                    DispatchId = dispatchId
                }, cancellationToken).ConfigureAwait(false);
                if (startRes.Status != OperationStatus.Completed)
                {
                    return (false, null, startRes.Errors.FirstOrDefault()?.Message ?? "启动任务执行失败");
                }

                formation = startRes.Data.Formation;
                task = formation.Tasks.FirstOrDefault(t => string.Equals(t.Id, taskId, StringComparison.Ordinal))!;
            }
            else
            {
                return (false, null, $"任务 {taskId} 当前状态为 {task.State}，无法启动执行");
            }
        }

        var bound = task.Attempts.LastOrDefault();
        if (bound?.DispatchId != dispatchId || bound.SessionId != targetSessionId || bound.AgentId != targetActorId ||
            task.ExecutorSeatId != admittedTask.ExecutorSeatId || task.Workspace.Access != admittedTask.Workspace.Access ||
            !task.Workspace.WritePaths.SequenceEqual(admittedTask.Workspace.WritePaths))
            return (false, null, "绑定结果与本派发或已取得的写范围不一致，未启动执行。");
        return (true, bound.Id, null);
    }

    private string BuildSubagentStatusJson(string? dispatchId)
    {
        if (string.IsNullOrWhiteSpace(dispatchId))
        {
            return JsonSerializer.Serialize(new { status = "failed", error = "dispatchId 不能为空" }, WorkbenchJson.Options);
        }

        var trimmed = dispatchId.Trim();
        if (_unreadableDispatchFiles.Contains(trimmed)) return UnreadableDispatch(trimmed);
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
        CancellationToken cancellationToken, string? callerSeatId = null)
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
        if (ids.FirstOrDefault(_unreadableDispatchFiles.Contains) is { } unreadable) return UnreadableDispatch(unreadable);
        if (req.NotifyOnCompletion && callerSeatId is not null)
            return RegisterSubagentWait(callerSeatId, ids);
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
                    selectedModel = record.InitialModel, actualModel = snap.Model,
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

        var aggregateStatus = ids.Any(id => !_subagentDispatches.TryGetValue(id, out var r) || r.Snapshot().State == "unknown")
            ? "unknown" : runningCount == 0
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
        if (_unreadableDispatchFiles.Contains(trimmed)) return UnreadableDispatch(trimmed);
        if (!_subagentDispatches.TryGetValue(trimmed, out var record))
        {
            return JsonSerializer.Serialize(new
            {
                status = "not_found",
                dispatchId = trimmed,
                error = $"未找到 dispatchId={trimmed}"
            }, WorkbenchJson.Options);
        }

        lock (_seatGate)
        {
            if (record.Snapshot().State == "running" && _activeTurns.TryGetValue(record.TargetSeatId, out var turn) && turn.TurnId == record.TurnId)
            {
                record.CancelRequested = true;
                SaveDispatch(record);
                turn.Cancel();
            }
        }
        var snap = record.Snapshot();

        return JsonSerializer.Serialize(new
        {
            status = snap.State,
            dispatchId = record.DispatchId,
            seatId = record.TargetSeatId,
            sessionId = record.SessionId,
            turnId = record.TurnId,
            record.CancelRequested
        }, WorkbenchJson.Options);
    }

    private async Task<string> CancelSubagentAndWaitAsync(string? id, CancellationToken cancellationToken)
    {
        var response = CancelSubagentDispatch(id);
        if (id is null || !_subagentDispatches.TryGetValue(id.Trim(), out var record)) return response;
        try { await record.CompletionTask.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException) { }
        return SerializeDispatchSnapshot(record, true);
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
                record.ParentTaskId, record.ParentTurnId, record.CallerSeatId, record.RequestKey,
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
            record.ParentTaskId, record.ParentTurnId, record.CallerSeatId, record.RequestKey, record.CancelRequested, record.PreviousAttemptId,
            record.TaskCardJson, record.Prompt, record.WorkspaceId, selectedModel = record.InitialModel,
            role = record.Role,
            actualModel = snap.Model,
            output = snap.Output ?? string.Empty,
            error = snap.Error,
            failureCode = snap.FailureCode,
            startedAtUtc = record.StartedAtUtc,
            completedAtUtc = snap.CompletedAtUtc
        }, WorkbenchJson.Options);
    }

    private sealed class DispatchBackendMismatch(string seatId, string backend, string[] options, string missingCapability) : Exception(
        $"TASK_SCOPE_UNSUPPORTED: 席位 {seatId} 的后端为 {backend}；subagent__dispatch 要求 direct-model。" +
        (options.Length == 0 ? "当前工作区没有空闲的兼容席位，请创建 Direct 模型席位。" : "可选 Direct 席位：" + string.Join("、", options)))
    {
        public string SeatId => seatId;
        public string Backend => backend;
        public string[] Options => options;
        public string MissingCapability => missingCapability;
    }

    private static bool IsDirectHttpProfile(ModelProfile profile) =>
        profile.ProviderKind is ModelProviderKind.OpenAiCompatible
            or ModelProviderKind.OpenAiResponses
            or ModelProviderKind.Anthropic
            or ModelProviderKind.Gemini;

    private static FormationSeatData? FindInProgressFormationSeat(string workspaceRoot, string requestedSeatId)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || string.IsNullOrWhiteSpace(requestedSeatId) || !Directory.Exists(workspaceRoot))
            return null;
        var formations = FormationWorkspaceScopeGuard.LoadInProgressFormations(workspaceRoot);
        foreach (var formation in formations)
        {
            var match = formation.Seats.FirstOrDefault(s =>
                string.Equals(s.Id, requestedSeatId, StringComparison.OrdinalIgnoreCase)
                || MatchesSeatIdentity(s.Id, requestedSeatId));
            if (match is not null) return match;
        }
        return null;
    }

    private bool TryResolveDirectModelFallback(
        string? requestedModel,
        WorkbenchSeatSessionDto callerSeat,
        FormationSeatData? formationSeat,
        out string? resolvedModel,
        out string? resolvedProfileId,
        out string? error)
    {
        var profiles = _modelProfiles.ListProfiles();

        bool TryResolveDirectCandidate(string? selection, out string? modelKey, out string? profileId)
        {
            modelKey = null;
            profileId = null;
            if (string.IsNullOrWhiteSpace(selection)) return false;
            var trimmed = selection.Trim();

            if (trimmed.StartsWith("agg::", StringComparison.Ordinal))
            {
                var parts = trimmed.Split("::", 3, StringSplitOptions.None);
                if (parts.Length != 3 || string.IsNullOrWhiteSpace(parts[1]) || string.IsNullOrWhiteSpace(parts[2]))
                    return false;
                var prof = profiles.FirstOrDefault(p => string.Equals(p.Id, parts[1], StringComparison.OrdinalIgnoreCase));
                if (prof is null || !IsDirectHttpProfile(prof)) return false;
                var enabled = GetEffectiveEnabledModels(prof);
                var exact = enabled.FirstOrDefault(m => string.Equals(m, parts[2], StringComparison.OrdinalIgnoreCase));
                if (exact is null) return false;
                profileId = prof.Id;
                modelKey = BuildAggregatedModelKey(prof.Id, exact);
                return true;
            }

            var marker = trimmed.IndexOf("::", StringComparison.Ordinal);
            var candidate = marker > 0 ? trimmed[..marker] : trimmed;
            var byId = profiles.FirstOrDefault(p => string.Equals(p.Id, candidate, StringComparison.OrdinalIgnoreCase));
            if (byId is not null)
            {
                if (!IsDirectHttpProfile(byId)) return false;
                var enabled = GetEffectiveEnabledModels(byId);
                if (enabled.Count == 0) return false;
                var exact = enabled.FirstOrDefault(m => string.Equals(m, byId.ModelId, StringComparison.OrdinalIgnoreCase)) ?? enabled[0];
                profileId = byId.Id;
                modelKey = BuildAggregatedModelKey(byId.Id, exact);
                return true;
            }

            foreach (var prof in profiles)
            {
                if (!IsDirectHttpProfile(prof)) continue;
                var matched = GetEffectiveEnabledModels(prof)
                    .FirstOrDefault(m => string.Equals(m, candidate, StringComparison.OrdinalIgnoreCase));
                if (matched is not null)
                {
                    profileId = prof.Id;
                    modelKey = BuildAggregatedModelKey(prof.Id, matched);
                    return true;
                }
            }

            return false;
        }

        if (!string.IsNullOrWhiteSpace(requestedModel))
        {
            if (TryResolveDirectCandidate(requestedModel, out resolvedModel, out resolvedProfileId))
            {
                error = null;
                return true;
            }
            resolvedModel = null;
            resolvedProfileId = null;
            error = "指定的执行模型不可用或不支持 Direct 模式：" + requestedModel.Trim();
            return false;
        }

        if (TryResolveDirectCandidate(formationSeat?.Model, out resolvedModel, out resolvedProfileId))
        {
            error = null;
            return true;
        }

        if (TryResolveDirectCandidate(callerSeat.Model, out resolvedModel, out resolvedProfileId))
        {
            error = null;
            return true;
        }

        var activeProfile = _modelProfiles.GetActiveProfile();
        if (activeProfile is not null && IsDirectHttpProfile(activeProfile))
        {
            var activeModels = GetEffectiveEnabledModels(activeProfile);
            if (activeModels.Count > 0)
            {
                resolvedProfileId = activeProfile.Id;
                resolvedModel = BuildAggregatedModelKey(activeProfile.Id, activeModels[0]);
                error = null;
                return true;
            }
        }

        foreach (var profile in profiles)
        {
            if (!IsDirectHttpProfile(profile)) continue;
            var enabled = GetEffectiveEnabledModels(profile);
            if (enabled.Count > 0)
            {
                resolvedProfileId = profile.Id;
                resolvedModel = BuildAggregatedModelKey(profile.Id, enabled[0]);
                error = null;
                return true;
            }
        }

        resolvedModel = null;
        resolvedProfileId = null;
        error = "当前工作区未配置可用的 Direct HTTP 模型。";
        return false;
    }

    private string CreateOwnedDirectSeatLocked(string callerSeatId, DirectLlmAgentRunner.SubagentToolRequest req)
    {
        var callerSeat = RequireSeat(callerSeatId);
        var group = _store.FindGroup(callerSeat.GroupId);
        var workspace = RequireWorkspace(callerSeat.WorkspaceId);
        if (!CanDispatchWebTask(callerSeat, group))
            throw Conflict("当前席位或分组已归档，不可创建执行席位");

        var memberId = string.IsNullOrWhiteSpace(req.SeatId) ? null : req.SeatId.Trim();
        var formationSeat = memberId is not null
            && !memberId.StartsWith("ses-", StringComparison.OrdinalIgnoreCase)
            && !memberId.StartsWith("ses_", StringComparison.OrdinalIgnoreCase)
            ? FindInProgressFormationSeat(workspace.RootPath, memberId)
            : null;

        if (!TryResolveDirectModelFallback(req.Model, callerSeat, formationSeat, out var resolvedModel, out var resolvedProfileId, out var modelError))
            throw BadRequest(modelError ?? "没有可用的 Direct HTTP 模型配置");

        string? requestedPerm = null;
        if (!string.IsNullOrWhiteSpace(req.PermissionMode))
        {
            requestedPerm = req.PermissionMode.Trim().ToLowerInvariant();
            if (requestedPerm is not ("ask" or "auto" or "full"))
                throw BadRequest("permissionMode 仅支持 ask、auto 或 full");
        }

        var basePerm = requestedPerm
            ?? (!string.IsNullOrWhiteSpace(callerSeat.PermissionMode)
                ? callerSeat.PermissionMode
                : _store.ReadPreferences().DefaultPermissionMode);
        var effectivePermWire = NarrowDispatchPermission(callerSeat.PermissionMode, basePerm, card: null);
        var permission = WorkbenchWorkspaceStore.MapWireToPermission(effectivePermWire);

        var trimmedRole = string.IsNullOrWhiteSpace(req.Role) ? formationSeat?.Role : req.Role.Trim();
        var label = memberId ?? trimmedRole ?? "worker-" + Guid.NewGuid().ToString("N")[..6];
        var title = !string.IsNullOrWhiteSpace(req.Title)
            ? req.Title.Trim()
            : !string.IsNullOrWhiteSpace(formationSeat?.DisplayName)
                ? formationSeat.DisplayName
                : !string.IsNullOrWhiteSpace(trimmedRole)
                    ? $"{RoleDisplayName(trimmedRole)} ({label})"
                    : $"子智能体 ({label})";

        var effectiveDir = !string.IsNullOrWhiteSpace(callerSeat.WorkingDirectory) && Directory.Exists(callerSeat.WorkingDirectory)
            ? callerSeat.WorkingDirectory
            : workspace.RootPath;
        var (wireProvider, wireInstanceId) = WorkbenchWorkspaceStore.MapBackendToWire(AgentWorkbenchService.DirectModelBackendId);
        var createdSession = _agentWorkbench.CreateSession(
            effectiveDir,
            title,
            AgentWorkbenchService.DirectModelBackendId,
            resolvedProfileId ?? string.Empty,
            permission);
        MarkSessionInternalIfSupported(effectiveDir, createdSession.SessionId);

        var now = DateTimeOffset.UtcNow;
        var workerSeat = new WorkbenchSeatSessionDto(
            createdSession.SessionId,
            group?.Id ?? callerSeat.GroupId,
            workspace.Id,
            wireProvider,
            wireInstanceId,
            createdSession.SessionId,
            title,
            resolvedModel!,
            formationSeat?.Effort ?? string.Empty,
            "workbench",
            memberId,
            WorkbenchWorkspaceStore.MapPermissionToWire(permission),
            false,
            null,
            effectiveDir,
            false,
            false,
            0,
            now,
            now,
            OwnerSeatId: callerSeatId);

        var events = new List<WorkbenchEventEnvelopeDto>();
        var saved = AppendSeatLocked(workerSeat, events);
        PublishEvents(events);
        return JsonSerializer.Serialize(new
        {
            status = "completed",
            seatId = saved.Id,
            backend = AgentWorkbenchService.DirectModelBackendId,
            model = saved.Model,
            ownerSeatId = callerSeatId,
            formationMemberId = saved.FormationMemberId,
            title = saved.Title,
            permissionMode = saved.PermissionMode,
            agentPermissionMode = permission switch
            {
                AgentPermissionMode.ReadOnly => "readOnly",
                AgentPermissionMode.AutoApprove => "autoApprove",
                _ => "confirmWrites"
            }
        }, WorkbenchJson.Options);
    }

    private void MarkSessionInternalIfSupported(string projectPath, string sessionId)
    {
        if (_agentWorkbench is AgentWorkbenchService concreteWorkbench)
        {
            concreteWorkbench.MarkSessionInternal(projectPath, sessionId);
        }
    }

    private async Task<WorkbenchSeatSessionDto> ResolveOrCreateSubagentTargetSeatAsync(
        string callerSeatId,
        string requestedSeatId,
        string? role,
        FormationSeatData? formationSeat,
        CancellationToken cancellationToken, bool freshContext, Action<WorkbenchSeatSessionDto> checkSeat, Func<WorkbenchSeatSessionDto, string> permissionFor,
        bool needsWrite, Action selectedExisting, string? requestedModel = null)
    {
        WorkbenchSeatSessionDto callerSeat;
        WorkbenchThreadGroupDto? group;
        WorkbenchWorkspaceDto workspace;
        List<WorkbenchSeatSessionDto> workspaceSeats;
        HashSet<string> runningSeatIds;

        lock (_seatGate)
        {
            callerSeat = RequireSeat(callerSeatId);
            group = _store.FindGroup(callerSeat.GroupId);
            workspace = RequireWorkspace(callerSeat.WorkspaceId);
            workspaceSeats = _store.ListSeats()
                .Where(s => string.Equals(s.WorkspaceId, workspace.Id, StringComparison.Ordinal))
                .ToList();
            runningSeatIds = _activeTurns.Keys.ToHashSet(StringComparer.Ordinal);
        }

        var trimmedRequested = requestedSeatId?.Trim() ?? string.Empty;
        if (formationSeat is null
            && !string.IsNullOrWhiteSpace(trimmedRequested)
            && !trimmedRequested.StartsWith("ses-", StringComparison.OrdinalIgnoreCase)
            && !trimmedRequested.StartsWith("ses_", StringComparison.OrdinalIgnoreCase))
        {
            formationSeat = FindInProgressFormationSeat(workspace.RootPath, trimmedRequested);
        }
        var trimmedRole = string.IsNullOrWhiteSpace(role) ? formationSeat?.Role : role.Trim();
        static string Backend(WorkbenchSeatSessionDto seat) => WorkbenchWorkspaceStore.MapWireToBackend(seat.Provider, seat.InstanceId);
        var compatibleSeats = workspaceSeats.Where(s => (s.OwnerSeatId is null || s.OwnerSeatId == callerSeatId) && s.Id != callerSeatId && !s.Archived && !s.Running &&
            !runningSeatIds.Contains(s.Id) && Backend(s) == AgentWorkbenchService.DirectModelBackendId)
            .OrderByDescending(s => s.GroupId == callerSeat.GroupId)
            .ThenByDescending(s => trimmedRole != null && (MatchesSeatIdentity(s.FormationMemberId, trimmedRole) || s.Title == trimmedRole))
            .ThenBy(s => s.Id, StringComparer.Ordinal).ToArray();
        WorkbenchSeatSessionDto RequireDirect(WorkbenchSeatSessionDto seat)
        {
            if (seat.WorkspaceId != callerSeat.WorkspaceId || seat.OwnerSeatId is not null && seat.OwnerSeatId != callerSeatId)
                throw Conflict("执行席位不属于当前对话");
            if (Backend(seat) != AgentWorkbenchService.DirectModelBackendId)
                throw new DispatchBackendMismatch(seat.Id, Backend(seat), compatibleSeats.Where(s => !needsWrite || CanSelect(s)).Select(s => s.Id).ToArray(),
                    needsWrite ? "workspace.apply" : "subagent__dispatch");
            checkSeat(seat);
            selectedExisting();
            return seat;
        }

        DispatchReadScope.CapabilityMismatch? rejected = null;
        bool CanSelect(WorkbenchSeatSessionDto seat)
        {
            try { checkSeat(seat); return true; }
            catch (DispatchReadScope.CapabilityMismatch ex) { rejected ??= ex; return false; }
        }

        // 1. Direct match against existing Workbench seats in the group (or workspace)
        if (!string.IsNullOrWhiteSpace(trimmedRequested))
        {
            if (_store.FindSeat(trimmedRequested) is { } explicitSeat) return RequireDirect(explicitSeat);
            if (trimmedRequested.StartsWith("ses-", StringComparison.OrdinalIgnoreCase) || trimmedRequested.StartsWith("ses_", StringComparison.OrdinalIgnoreCase))
                throw NotFound("指定的执行会话不存在");
            var workspaceSeat = workspaceSeats.FirstOrDefault(s => s.Id != callerSeatId &&
                (s.OwnerSeatId == callerSeatId || formationSeat is not null && s.OwnerSeatId is null && s.GroupId == callerSeat.GroupId) &&
                MatchesSeatIdentity(s.FormationMemberId, trimmedRequested));
            if (workspaceSeat is not null)
            {
                return RequireDirect(workspaceSeat);
            }
        }
        else if (!freshContext && !string.IsNullOrWhiteSpace(trimmedRole))
        {
            var roleSeat = compatibleSeats.FirstOrDefault(s => s.GroupId == callerSeat.GroupId &&
                (MatchesSeatIdentity(s.FormationMemberId, trimmedRole) || string.Equals(s.Title, trimmedRole, StringComparison.OrdinalIgnoreCase)) && CanSelect(s));
            if (roleSeat is not null)
            {
                return RequireDirect(roleSeat);
            }
        }

        // 2. Match against Formation / group subagent cards (materializing a seat if needed)
        var snapshot = formationSeat is null && freshContext ? null :
            await ReadSeatSubagentsAsync(callerSeatId, cancellationToken).ConfigureAwait(false);
        WorkbenchSeatSubagentCardDto? matchedCard = null;
        if (!string.IsNullOrWhiteSpace(trimmedRequested))
        {
            matchedCard = snapshot?.Cards.FirstOrDefault(c =>
                string.Equals(c.Id, trimmedRequested, StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.SeatId, trimmedRequested, StringComparison.Ordinal)
                || string.Equals(c.Id, "formation:" + trimmedRequested, StringComparison.OrdinalIgnoreCase)
                || MatchesSeatIdentity(c.Id, trimmedRequested));
        }
        else if (!string.IsNullOrWhiteSpace(trimmedRole))
        {
            matchedCard = snapshot?.Cards.FirstOrDefault(c =>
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
                    if (trimmedRequested.Length != 0 || Backend(materialized) == AgentWorkbenchService.DirectModelBackendId && CanSelect(materialized))
                        return RequireDirect(materialized);
                }
            }
        }

        // 3. Spawn an isolated worker seat in the caller's workspace & group
        // Borrow a compatible model configuration, never the template's transcript or broader permissions.
        var synthesizedDirect = false;
        string? synthesizedModel = null;
        string? synthesizedProfileId = null;
        var template = callerSeat;
        if (Backend(callerSeat) != AgentWorkbenchService.DirectModelBackendId)
        {
            var compatibleTemplate = compatibleSeats.FirstOrDefault(CanSelect);
            if (compatibleTemplate is not null)
            {
                template = compatibleTemplate;
            }
            else if (TryResolveDirectModelFallback(requestedModel, callerSeat, formationSeat, out var fallbackModel, out var fallbackProfileId, out var fallbackError))
            {
                synthesizedDirect = true;
                synthesizedModel = fallbackModel;
                synthesizedProfileId = fallbackProfileId;
            }
            else if (!string.IsNullOrWhiteSpace(requestedModel))
            {
                throw BadRequest(fallbackError ?? ("指定的执行模型不可用：" + requestedModel));
            }
            else if (rejected is not null)
            {
                throw rejected;
            }
            else
            {
                RequireDirect(callerSeat);
            }
        }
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

        var effectiveModel = synthesizedDirect
            ? synthesizedModel!
            : (!string.IsNullOrWhiteSpace(formationSeat?.Model)
                ? formationSeat.Model
                : template.Model);
        var effectiveThinking = !string.IsNullOrWhiteSpace(formationSeat?.Effort)
            ? formationSeat.Effort
            : (synthesizedDirect ? string.Empty : template.Thinking);

        var backendId = synthesizedDirect ? AgentWorkbenchService.DirectModelBackendId : Backend(template);
        var (wireProvider, wireInstanceId) = WorkbenchWorkspaceStore.MapBackendToWire(backendId);
        var profId = synthesizedDirect ? synthesizedProfileId : ResolveModelSelection(effectiveModel, null).ProfileId;
        var effectiveTemplate = synthesizedDirect
            ? callerSeat with
            {
                Provider = wireProvider,
                InstanceId = wireInstanceId,
                Model = effectiveModel,
                PermissionMode = !string.IsNullOrWhiteSpace(callerSeat.PermissionMode)
                    ? callerSeat.PermissionMode
                    : _store.ReadPreferences().DefaultPermissionMode
            }
            : template;
        checkSeat(effectiveTemplate);
        var permission = WorkbenchWorkspaceStore.MapWireToPermission(permissionFor(effectiveTemplate));
        var createdSession = _agentWorkbench.CreateSession(
            effectiveDir,
            workerTitle,
            backendId,
            profId ?? string.Empty,
            permission);
        MarkSessionInternalIfSupported(effectiveDir, createdSession.SessionId);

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
            now, OwnerSeatId: callerSeatId);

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
                SeatId: _store.ListSeats(RequireSeat(seatId).GroupId).FirstOrDefault(s => s.OwnerSeatId == seatId && s.FormationMemberId == cardId)?.Id,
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

        return formation.Seats.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.SessionId)
            ? s.SessionId == workbenchSeatId
            : MatchesSeatIdentity(s.Id, formationMemberId));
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
        private string? _failureCode;
        [JsonIgnore] public bool ProviderOverloadedBeforeExecution => Snapshot() is { State: "failed", FailureCode: DirectLlmAgentRunner.OverloadedBeforeOutput };
        private string? _model;
        private DateTimeOffset? _completedAtUtc;

        public string DispatchId { get; } = dispatchId;
        public string CallerSeatId { get; } = callerSeatId;
        public string TargetSeatId { get; } = targetSeatId;
        public string SessionId { get; } = sessionId;
        public string TurnId { get; } = turnId;
        public string? Role { get; } = role;
        public string? InitialModel { get; } = initialModel;
        public string? ResolvedProfileId { get; set; }
        public string? ResolvedModelId { get; set; }
        public string? FormationId { get; } = formationId;
        public string? TaskId { get; } = taskId;
        public string? AttemptId { get; set; } = attemptId;
        public string? ParentTaskId { get; init; }
        public string? PreviousAttemptId { get; init; }
        public string? ParentTurnId { get; init; }
        public string WorkspaceId { get; init; } = string.Empty;
        public string RequestKey { get; init; } = string.Empty;
        public string Fingerprint { get; init; } = string.Empty;
        public string? TaskCardJson { get; init; }
        public string[]? HandoffPolicySeats { get; init; }
        public string? WritePolicySeat { get; init; }
        public string? Prompt { get; init; }
        public bool CancelRequested { get; set; }
        public DateTimeOffset StartedAtUtc { get; } = startedAtUtc;
        public DateTimeOffset? CompletedAtUtc
        {
            get { lock (_gate) return _completedAtUtc; }
        }
        [JsonIgnore] public TaskCompletionSource CompletionTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        [JsonIgnore] public Task CompletionTask => CompletionTcs.Task;

        public void MarkTerminal(string state, DateTimeOffset completedAtUtc, string? output, string? error, string? model, string? failureCode = null)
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
                _failureCode = failureCode;
                if (!string.IsNullOrWhiteSpace(model))
                {
                    _model = model;
                }
            }
        }

        public (string State, string? Output, string? Error, string? Model, DateTimeOffset? CompletedAtUtc, string? FailureCode) Snapshot()
        {
            lock (_gate)
            {
                return (_state, _output, _error, _model, _completedAtUtc, _failureCode);
            }
        }
    }

    internal sealed record FormationProposalMemberRecord(
        string Role,
        string? Provider,
        string? InstanceId,
        string Model,
        string Effort,
        string? DisplayName,
        string? PermissionMode,
        string? RolePresetId,
        string? Task = null);

    internal sealed class FormationProposalRecord
    {
        public required string ProposalId { get; init; }
        public required string SeatId { get; init; }
        public required string WorkspaceId { get; init; }
        public required string TurnId { get; init; }
        public required string ItemId { get; init; }
        public required string Theme { get; init; }
        public required string Requirement { get; init; }
        public string Reason { get; init; } = string.Empty;
        public List<FormationProposalMemberRecord> Members { get; init; } = [];
        public bool Resolved { get; set; }
        public string? Decision { get; set; }
        public string? FormationRunId { get; set; }
        public string? GroupId { get; set; }
    }

    private static bool IsFormationProposalToolCall(AgentToolCallRecord call) =>
        string.Equals(call.ToolName, "formation__propose", StringComparison.OrdinalIgnoreCase);

    private FormationProposalRecord? HandleFormationProposalToolCallLocked(
        string seatId,
        string turnId,
        AgentToolCallRecord call,
        List<WorkbenchEventEnvelopeDto> events)
    {
        var policy = (_store.ReadPreferences().FormationPolicy ?? "ask").Trim().ToLowerInvariant();
        if (policy == "off")
        {
            return null;
        }

        var seat = _store.FindSeat(seatId);
        if (seat is null)
        {
            return null;
        }

        var proposal = TryParseFormationProposal(call, seat, turnId);
        if (proposal is null)
        {
            return null;
        }

        if (_pendingFormationProposals.ContainsKey(proposal.ProposalId))
        {
            return null;
        }

        if (policy == "auto")
        {
            proposal.Resolved = true;
            proposal.Decision = "auto";
            _pendingFormationProposals[proposal.ProposalId] = proposal;
            return proposal;
        }

        _pendingFormationProposals[proposal.ProposalId] = proposal;
        var payloadObj = BuildFormationProposalWirePayload(proposal);
        var payloadJson = JsonSerializer.Serialize(payloadObj, WorkbenchJson.Options);
        var item = new WorkbenchTranscriptItemDto(
            proposal.ItemId,
            seatId,
            turnId,
            "formationProposal",
            "pending",
            payloadJson,
            null,
            null,
            0,
            DateTimeOffset.UtcNow,
            FormationProposal: payloadObj);
        events.Add(_store.AppendEvent(seatId, turnId, proposal.ItemId, "formation.proposed", (seq, ts) =>
        {
            _store.UpsertItem(item with { Seq = seq, UpdatedAt = ts });
            return WorkbenchJson.ToElement(payloadObj);
        }));

        return null;
    }

    private async Task AutoCreateFormationFromProposalAsync(
        string seatId,
        string turnId,
        FormationProposalRecord proposal,
        CancellationToken cancellationToken)
    {
        try
        {
            var memberSpecs = proposal.Members
                .Select(m => new FormationPlugin.FormationMemberSpec(
                    m.Role,
                    m.Provider,
                    m.InstanceId,
                    m.Model,
                    m.Effort,
                    m.DisplayName,
                    m.PermissionMode,
                    m.RolePresetId))
                .ToList();

            var outcome = await FormationPlugin.CreateFormationCoreAsync(
                this,
                proposal.WorkspaceId,
                proposal.Theme,
                proposal.Requirement,
                memberSpecs,
                cancellationToken, ProposalCreateRequestId(proposal), Conflict).ConfigureAwait(false);

            proposal.FormationRunId = outcome.FormationId;
            proposal.GroupId = outcome.Group.Id;

            lock (_seatGate)
            {
                var events = new List<WorkbenchEventEnvelopeDto>();
                var noticeId = $"{turnId}:proposal-auto:{proposal.ProposalId}";
                AppendItemLocked(new WorkbenchTranscriptItemDto(
                    noticeId,
                    seatId,
                    turnId,
                    "systemNotice",
                    "completed",
                    $"已按编队策略（auto）自动创建编队「{proposal.Theme}」（{outcome.FormationId}）",
                    null,
                    null,
                    0,
                    DateTimeOffset.UtcNow), "item.upsert", events);

                var resolvedPayload = BuildFormationProposalWirePayload(proposal);
                events.Add(_store.AppendEvent(seatId, turnId, proposal.ItemId, "formation.resolved", (_, _) =>
                    WorkbenchJson.ToElement(resolvedPayload)));
                PublishEvents(events);
            }
        }
        catch (Exception ex)
        {
            lock (_seatGate)
            {
                var events = new List<WorkbenchEventEnvelopeDto>();
                AppendItemLocked(new WorkbenchTranscriptItemDto(
                    $"{turnId}:proposal-auto-err:{proposal.ProposalId}",
                    seatId,
                    turnId,
                    "systemNotice",
                    "failed",
                    $"自动创建编队失败：{ex.Message}",
                    null,
                    null,
                    0,
                    DateTimeOffset.UtcNow), "item.upsert", events);
                PublishEvents(events);
            }
        }
    }

    private static string ProposalCreateRequestId(FormationProposalRecord proposal) =>
        "proposal-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { proposal.SeatId, proposal.ItemId }))));

    private async Task<object> ResolveFormationProposalAsync(
        string seatId,
        string proposalId,
        JsonElement body,
        CancellationToken cancellationToken)
    {
        var decision = RequiredText(body, "decision").Trim().ToLowerInvariant();
        if (decision is not ("approve" or "reject"))
        {
            throw BadRequest("decision 只能为 approve 或 reject");
        }

        WorkbenchSeatSessionDto seat;
        FormationProposalRecord? proposal;
        WorkbenchTranscriptItemDto? existingItem = null;

        lock (_seatGate)
        {
            seat = RequireSeat(seatId);
            if (_pendingFormationProposals.TryGetValue(proposalId, out var stored)
                && string.Equals(stored.SeatId, seatId, StringComparison.Ordinal))
            {
                proposal = stored;
            }
            else
            {
                existingItem = _store.ListItems(seatId).FirstOrDefault(i =>
                    string.Equals(i.Kind, "formationProposal", StringComparison.OrdinalIgnoreCase)
                    && (string.Equals(i.ItemId, proposalId, StringComparison.Ordinal)
                        || i.ItemId.EndsWith(":" + proposalId, StringComparison.Ordinal)
                        || (!string.IsNullOrWhiteSpace(i.Text) && i.Text.Contains($"\"{proposalId}\"", StringComparison.Ordinal))));
                proposal = existingItem is not null ? TryParseProposalFromTranscriptItem(existingItem, seat) : null;
            }

            if (proposal is null)
            {
                throw NotFound("编队提案不存在");
            }

            if (proposal.Resolved || (existingItem is not null && !string.Equals(existingItem.Status, "pending", StringComparison.OrdinalIgnoreCase)))
            {
                throw Conflict("该编队提案已处理");
            }
        }

        if (decision == "approve")
        {
            var effectiveTheme = OptionalText(body, "theme")?.Trim();
            if (string.IsNullOrWhiteSpace(effectiveTheme))
            {
                effectiveTheme = proposal.Theme;
            }

            var effectiveRequirement = OptionalText(body, "requirement")?.Trim();
            if (string.IsNullOrWhiteSpace(effectiveRequirement))
            {
                effectiveRequirement = proposal.Requirement;
            }

            var memberSpecs = new List<FormationPlugin.FormationMemberSpec>();
            if (body.ValueKind == JsonValueKind.Object
                && body.TryGetProperty("members", out var membersProp)
                && membersProp.ValueKind == JsonValueKind.Array
                && membersProp.GetArrayLength() > 0)
            {
                foreach (var m in ReadProposalMembers(membersProp, seat))
                {
                    memberSpecs.Add(new FormationPlugin.FormationMemberSpec(
                        m.Role,
                        m.Provider,
                        m.InstanceId,
                        m.Model,
                        m.Effort,
                        m.DisplayName,
                        m.PermissionMode,
                        m.RolePresetId));
                }
            }
            else
            {
                foreach (var m in proposal.Members)
                {
                    memberSpecs.Add(new FormationPlugin.FormationMemberSpec(
                        m.Role,
                        m.Provider,
                        m.InstanceId,
                        m.Model,
                        m.Effort,
                        m.DisplayName,
                        m.PermissionMode,
                        m.RolePresetId));
                }
            }

            var outcome = await FormationPlugin.CreateFormationCoreAsync(
                this,
                seat.WorkspaceId,
                effectiveTheme,
                effectiveRequirement,
                memberSpecs,
                cancellationToken, ProposalCreateRequestId(proposal), Conflict).ConfigureAwait(false);

            proposal.Resolved = true;
            proposal.Decision = "approve";
            proposal.FormationRunId = outcome.FormationId;
            proposal.GroupId = outcome.Group.Id;
            _pendingFormationProposals[proposal.ProposalId] = proposal;

            lock (_seatGate)
            {
                var events = new List<WorkbenchEventEnvelopeDto>();
                var resolvedPayload = BuildFormationProposalWirePayload(proposal);
                var existing = _store.FindItem(seatId, proposal.ItemId) ?? existingItem;
                if (existing is not null)
                {
                    var updatedItem = existing with
                    {
                        Status = "completed",
                        Text = JsonSerializer.Serialize(resolvedPayload, WorkbenchJson.Options),
                        FormationProposal = resolvedPayload
                    };
                    events.Add(_store.AppendEvent(seatId, updatedItem.TurnId, updatedItem.ItemId, "formation.resolved", (seq, ts) =>
                    {
                        _store.UpsertItem(updatedItem with { Seq = seq, UpdatedAt = ts });
                        return WorkbenchJson.ToElement(resolvedPayload);
                    }));
                }
                else
                {
                    events.Add(_store.AppendEvent(seatId, proposal.TurnId, proposal.ItemId, "formation.resolved", (_, _) =>
                        WorkbenchJson.ToElement(resolvedPayload)));
                }

                AppendItemLocked(new WorkbenchTranscriptItemDto(
                    $"{proposal.TurnId}:proposal-approved:{proposal.ProposalId}",
                    seatId,
                    proposal.TurnId,
                    "systemNotice",
                    "completed",
                    $"已批准编队提案并创建编队「{effectiveTheme}」（{outcome.FormationId}）",
                    null,
                    null,
                    0,
                    DateTimeOffset.UtcNow), "item.upsert", events);

                PublishEvents(events);
            }

            return new
            {
                decision = "approve",
                proposalId = proposal.ProposalId,
                seatId,
                formationRunId = outcome.FormationId,
                groupId = outcome.Group.Id,
                outcome.Payload
            };
        }

        // decision == "reject": record notice and resume solo seat
        proposal.Resolved = true;
        proposal.Decision = "reject";
        _pendingFormationProposals[proposal.ProposalId] = proposal;

        var resumeRequested = OptionalBool(body, "resume") ?? true;
        var resumePrompt = OptionalText(body, "prompt")?.Trim();
        if (string.IsNullOrWhiteSpace(resumePrompt))
        {
            resumePrompt = "用户已拒绝组建多 Agent 编队提案，请直接在当前单席位独立继续完成任务。";
        }

        var resumed = false;
        var queuedToInbox = false;
        lock (_seatGate)
        {
            var events = new List<WorkbenchEventEnvelopeDto>();
            var resolvedPayload = BuildFormationProposalWirePayload(proposal);
            var existing = _store.FindItem(seatId, proposal.ItemId) ?? existingItem;
            if (existing is not null)
            {
                var updatedItem = existing with
                {
                    Status = "failed",
                    Text = JsonSerializer.Serialize(resolvedPayload, WorkbenchJson.Options),
                    FormationProposal = resolvedPayload
                };
                events.Add(_store.AppendEvent(seatId, updatedItem.TurnId, updatedItem.ItemId, "formation.resolved", (seq, ts) =>
                {
                    _store.UpsertItem(updatedItem with { Seq = seq, UpdatedAt = ts });
                    return WorkbenchJson.ToElement(resolvedPayload);
                }));
            }
            else
            {
                events.Add(_store.AppendEvent(seatId, proposal.TurnId, proposal.ItemId, "formation.resolved", (_, _) =>
                    WorkbenchJson.ToElement(resolvedPayload)));
            }

            AppendItemLocked(new WorkbenchTranscriptItemDto(
                $"{proposal.TurnId}:proposal-rejected:{proposal.ProposalId}",
                seatId,
                proposal.TurnId,
                "systemNotice",
                "completed",
                $"已拒绝编队提案「{proposal.Theme}」，已切回当前单席位继续执行。",
                null,
                null,
                0,
                DateTimeOffset.UtcNow), "item.upsert", events);

            if (resumeRequested && _activeTurns.ContainsKey(seatId))
            {
                _store.EnqueueInbox(seatId, new WorkbenchSessionInboxItem
                {
                    SeatId = seatId,
                    ClientRequestId = "proposal-reject-" + Guid.NewGuid().ToString("N")[..10],
                    Prompt = resumePrompt,
                    Mode = "queue",
                    Status = "queued",
                    CreatedAtUtc = DateTimeOffset.UtcNow
                });
                var inboxItems = _store.ListInbox(seatId);
                AppendInboxUpdatedLocked(seatId, inboxItems, events);
                queuedToInbox = true;
            }

            PublishEvents(events);
        }

        if (resumeRequested && !queuedToInbox)
        {
            var msgBody = JsonSerializer.SerializeToElement(new
            {
                clientRequestId = "proposal-reject-" + Guid.NewGuid().ToString("N")[..10],
                prompt = resumePrompt
            });
            QueueMessage(seatId, msgBody);
            resumed = true;
        }

        return new
        {
            decision = "reject",
            proposalId = proposal.ProposalId,
            seatId,
            resumed,
            queuedToInbox
        };
    }

    private static object BuildFormationProposalWirePayload(FormationProposalRecord proposal) => new
    {
        proposalId = proposal.ProposalId,
        seatId = proposal.SeatId,
        workspaceId = proposal.WorkspaceId,
        turnId = proposal.TurnId,
        itemId = proposal.ItemId,
        objective = proposal.Theme,
        rationale = proposal.Reason,
        theme = proposal.Theme,
        requirement = proposal.Requirement,
        reason = proposal.Reason,
        members = proposal.Members.Select(m => new
        {
            role = m.Role,
            displayName = m.DisplayName,
            provider = m.Provider,
            instanceId = m.InstanceId,
            model = m.Model,
            effort = m.Effort,
            permissionMode = m.PermissionMode,
            rolePresetId = m.RolePresetId,
            roleConstraint = m.RolePresetId,
            task = m.Task ?? m.RolePresetId
        }).ToList(),
        resolved = proposal.Resolved,
        decision = proposal.Decision,
        formationRunId = proposal.FormationRunId,
        groupId = proposal.GroupId
    };

    private static FormationProposalRecord? TryParseFormationProposal(
        AgentToolCallRecord call,
        WorkbenchSeatSessionDto seat,
        string turnId)
    {
        JsonDocument? resultDoc = TryExtractProposalJsonDocument(call.ResultSummary);
        JsonDocument? argsDoc = TryParseJsonObject(call.ArgumentsJson);
        using (resultDoc)
        using (argsDoc)
        {
            var root = resultDoc?.RootElement ?? default;
            var argsRoot = argsDoc?.RootElement ?? default;
            if (root.ValueKind != JsonValueKind.Object && argsRoot.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("proposal", out var nestedProp)
                && nestedProp.ValueKind == JsonValueKind.Object)
            {
                root = nestedProp;
            }

            var proposalId = ReadProposalText(root, argsRoot, "proposalId", "id")
                ?? ("prop-" + (string.IsNullOrWhiteSpace(call.CallId) ? Guid.NewGuid().ToString("N")[..10] : call.CallId));
            var theme = ReadProposalText(root, argsRoot, "theme", "title", "objective") ?? "协作编队";
            var requirement = ReadProposalText(root, argsRoot, "requirement", "prompt", "goal", "objective") ?? theme;
            var reason = ReadProposalText(root, argsRoot, "reason", "rationale", "summary") ?? string.Empty;

            JsonElement membersEl = default;
            foreach (var candidateRoot in new[] { root, argsRoot })
            {
                if (candidateRoot.ValueKind != JsonValueKind.Object) continue;
                if ((candidateRoot.TryGetProperty("members", out var mProp) && mProp.ValueKind == JsonValueKind.Array)
                    || (candidateRoot.TryGetProperty("seats", out mProp) && mProp.ValueKind == JsonValueKind.Array))
                {
                    membersEl = mProp;
                    break;
                }
            }

            JsonElement tasksEl = default;
            foreach (var candidateRoot in new[] { root, argsRoot })
            {
                if (candidateRoot.ValueKind == JsonValueKind.Object
                    && candidateRoot.TryGetProperty("tasks", out var tProp)
                    && tProp.ValueKind == JsonValueKind.Array)
                {
                    tasksEl = tProp;
                    break;
                }
            }

            var members = ReadProposalMembers(membersEl, seat, tasksEl);
            var itemId = $"{turnId}:proposal:{proposalId}";

            return new FormationProposalRecord
            {
                ProposalId = proposalId,
                SeatId = seat.Id,
                WorkspaceId = seat.WorkspaceId,
                TurnId = turnId,
                ItemId = itemId,
                Theme = theme,
                Requirement = requirement,
                Reason = reason,
                Members = members
            };
        }
    }

    private static FormationProposalRecord? TryParseProposalFromTranscriptItem(
        WorkbenchTranscriptItemDto item,
        WorkbenchSeatSessionDto seat)
    {
        if (string.IsNullOrWhiteSpace(item.Text))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(item.Text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var proposalId = ReadProposalText(root, default, "proposalId", "id") ?? item.ItemId;
            var theme = ReadProposalText(root, default, "theme", "title", "objective") ?? "协作编队";
            var requirement = ReadProposalText(root, default, "requirement", "prompt", "goal", "objective") ?? theme;
            var reason = ReadProposalText(root, default, "reason", "rationale", "summary") ?? string.Empty;
            if (!root.TryGetProperty("members", out var membersEl) || membersEl.ValueKind != JsonValueKind.Array)
            {
                root.TryGetProperty("seats", out membersEl);
            }
            root.TryGetProperty("tasks", out var tasksEl);
            var members = ReadProposalMembers(membersEl, seat, tasksEl);
            var resolved = root.TryGetProperty("resolved", out var resEl) && resEl.ValueKind == JsonValueKind.True;
            var decision = ReadProposalText(root, default, "decision");
            var runId = ReadProposalText(root, default, "formationRunId");
            var groupId = ReadProposalText(root, default, "groupId");

            return new FormationProposalRecord
            {
                ProposalId = proposalId,
                SeatId = seat.Id,
                WorkspaceId = seat.WorkspaceId,
                TurnId = item.TurnId,
                ItemId = item.ItemId,
                Theme = theme,
                Requirement = requirement,
                Reason = reason,
                Members = members,
                Resolved = resolved,
                Decision = decision,
                FormationRunId = runId,
                GroupId = groupId
            };
        }
        catch
        {
            return null;
        }
    }

    private static List<FormationProposalMemberRecord> ReadProposalMembers(
        JsonElement membersEl,
        WorkbenchSeatSessionDto fallbackSeat,
        JsonElement tasksEl = default)
    {
        var taskByRole = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (tasksEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var taskItem in tasksEl.EnumerateArray())
            {
                if (taskItem.ValueKind != JsonValueKind.Object) continue;
                var seatRole = ReadProposalText(taskItem, default, "seatRole", "role");
                var title = ReadProposalText(taskItem, default, "title", "description");
                if (!string.IsNullOrWhiteSpace(seatRole) && !string.IsNullOrWhiteSpace(title))
                {
                    taskByRole[seatRole] = taskByRole.TryGetValue(seatRole, out var prev)
                        ? $"{prev}；{title}"
                        : title;
                }
            }
        }

        var list = new List<FormationProposalMemberRecord>();
        if (membersEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in membersEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var role = (ReadProposalText(item, default, "role") ?? "executor").ToLowerInvariant();
                var provider = ReadProposalText(item, default, "provider") ?? fallbackSeat.Provider;
                var instanceId = ReadProposalText(item, default, "instanceId") ?? fallbackSeat.InstanceId;
                var model = ReadProposalText(item, default, "model")
                    ?? (string.Equals(instanceId, fallbackSeat.InstanceId, StringComparison.Ordinal) ? fallbackSeat.Model : string.Empty);
                var effort = ReadProposalText(item, default, "effort", "thinking") ?? string.Empty;
                var displayName = ReadProposalText(item, default, "displayName", "title");
                var permissionMode = ReadProposalText(item, default, "permissionMode");
                var roleConstraint = ReadProposalText(item, default, "rolePresetId", "roleConstraint");
                if (!string.IsNullOrWhiteSpace(roleConstraint))
                {
                    roleConstraint = RolePresetCatalog.FindById(roleConstraint)?.Id ?? roleConstraint;
                }
                var task = ReadProposalText(item, default, "task", "description")
                    ?? (taskByRole.TryGetValue(role, out var mappedTask) ? mappedTask : null);

                list.Add(new FormationProposalMemberRecord(
                    role,
                    provider,
                    instanceId,
                    model,
                    effort,
                    displayName,
                    permissionMode,
                    roleConstraint,
                    task));
            }
        }

        if (list.Count == 0)
        {
            list.Add(new FormationProposalMemberRecord("coordinator", fallbackSeat.Provider, fallbackSeat.InstanceId, fallbackSeat.Model, fallbackSeat.Thinking, null, null, null));
            list.Add(new FormationProposalMemberRecord("executor", fallbackSeat.Provider, fallbackSeat.InstanceId, fallbackSeat.Model, fallbackSeat.Thinking, null, null, null));
            list.Add(new FormationProposalMemberRecord("reviewer", fallbackSeat.Provider, fallbackSeat.InstanceId, fallbackSeat.Model, fallbackSeat.Thinking, null, null, RolePresetCatalog.CodeReviewerId));
        }

        return list;
    }

    private static JsonDocument? TryExtractProposalJsonDocument(string? resultSummary)
    {
        if (string.IsNullOrWhiteSpace(resultSummary))
        {
            return null;
        }

        var text = resultSummary;
        var markerIndex = text.IndexOf("[FORMATION_PROPOSAL]", StringComparison.Ordinal);
        if (markerIndex >= 0)
        {
            text = text[(markerIndex + "[FORMATION_PROPOSAL]".Length)..];
        }

        var jsonStart = text.IndexOf('{');
        if (jsonStart < 0)
        {
            return null;
        }

        var slice = text[jsonStart..];
        var jsonEnd = slice.LastIndexOf('}');
        if (jsonEnd >= 0)
        {
            slice = slice[..(jsonEnd + 1)];
        }

        return TryParseJsonObject(slice);
    }

    private static JsonDocument? TryParseJsonObject(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                return doc;
            }
            doc.Dispose();
        }
        catch
        {
        }

        return null;
    }

    private static string? ReadProposalText(JsonElement primary, JsonElement fallback, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (primary.ValueKind == JsonValueKind.Object
                && primary.TryGetProperty(key, out var p1)
                && p1.ValueKind == JsonValueKind.String
                && p1.GetString() is { } s1
                && !string.IsNullOrWhiteSpace(s1))
            {
                return s1.Trim();
            }
        }

        foreach (var key in keys)
        {
            if (fallback.ValueKind == JsonValueKind.Object
                && fallback.TryGetProperty(key, out var p2)
                && p2.ValueKind == JsonValueKind.String
                && p2.GetString() is { } s2
                && !string.IsNullOrWhiteSpace(s2))
            {
                return s2.Trim();
            }
        }

        return null;
    }
}
