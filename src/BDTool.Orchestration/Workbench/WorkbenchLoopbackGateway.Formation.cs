using System.Text;
using BDTool.Contracts;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Workspace;
using BDTool.Core.Formation;
using BDTool.Core.Workspace;

namespace BDTool.Orchestration.Workbench;

public sealed partial class WorkbenchLoopbackGateway
{
    private readonly FileWorkspaceLeaseService _leaseService = new();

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
            var lastPreview = BuildTranscriptPreview(items);
            var state = MapMemberCardState(isRunning, matchedTask);
            var stage = BuildStageLabel(isRunning, role, matchedTask);
            var progressNow = BuildProgressSummary(isRunning, matchedTask, heldLeases);
            var detail = BuildCardDetail(role, peer.Model, matchedTask, heldLeases, changedPaths);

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
                ChangedPaths: changedPaths));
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
                var isRunning = matchedTask is not null &&
                    matchedTask.State is FormationTaskStates.Running or FormationTaskStates.ManualInProgress;
                var heldLeases = activeLeases
                    .Where(l => MatchesSeatIdentity(l.HolderId, fSeat.Id, null, null))
                    .Select(l => l.RelativePath)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var changedPaths = CollectSeatChangedPaths(formation, fSeat.Id, null, null);
                var linkedSeat = !string.IsNullOrWhiteSpace(fSeat.SessionId) ? _store.FindSeat(fSeat.SessionId) : null;
                var state = MapMemberCardState(isRunning, matchedTask);

                cards.Add(new WorkbenchSeatSubagentCardDto(
                    Id: "formation:" + fSeat.Id,
                    Source: "formation",
                    State: state,
                    Title: string.IsNullOrWhiteSpace(fSeat.DisplayName) ? fSeat.Id : fSeat.DisplayName,
                    AgentName: RoleDisplayName(role),
                    Provider: linkedSeat?.Provider,
                    AvatarUrl: null,
                    Stage: BuildStageLabel(isRunning, role, matchedTask),
                    Detail: BuildCardDetail(role, fSeat.Model, matchedTask, heldLeases, changedPaths),
                    OutputPreview: matchedTask?.Submissions.LastOrDefault()?.Summary,
                    ChildSessionId: string.IsNullOrWhiteSpace(fSeat.SessionId) ? null : fSeat.SessionId,
                    ProgressNow: BuildProgressSummary(isRunning, matchedTask, heldLeases),
                    SeatId: linkedSeat?.Id,
                    StartedAt: formation.CreatedAt,
                    UpdatedAt: matchedTask?.UpdatedAt ?? formation.UpdatedAt,
                    Role: role,
                    TaskId: matchedTask?.Id,
                    TaskTitle: matchedTask?.Title,
                    TaskState: matchedTask?.State,
                    HeldLeases: heldLeases,
                    ChangedPaths: changedPaths));
            }
        }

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

        var items = !string.IsNullOrWhiteSpace(card.SeatId)
            ? _store.ListItems(card.SeatId)
            : [];

        var sb = new StringBuilder();
        sb.AppendLine($"- **席位角色**: {RoleDisplayName(card.Role)}");
        sb.AppendLine($"- **当前阶段**: {card.Stage}");
        if (!string.IsNullOrWhiteSpace(card.TaskTitle))
        {
            sb.AppendLine($"- **关联任务**: {card.TaskTitle} (`{card.TaskState}`)");
        }
        if (card.HeldLeases is { Count: > 0 })
        {
            sb.AppendLine($"- **持有写租约**: {string.Join(", ", card.HeldLeases.Select(p => $"`{p}`"))}");
        }
        if (card.ChangedPaths is { Count: > 0 })
        {
            sb.AppendLine($"- **已声明改动文件**: {string.Join(", ", card.ChangedPaths.Select(p => $"`{p}`"))}");
        }
        if (!string.IsNullOrWhiteSpace(card.Detail))
        {
            sb.AppendLine();
            sb.AppendLine(card.Detail);
        }

        return new WorkbenchSubagentContextResponseDto(
            Card: card,
            Items: items,
            Summary: sb.ToString().Trim(),
            SourceLabel: $"编队成员 · {RoleDisplayName(card.Role)}",
            UpdatedAt: DateTimeOffset.UtcNow);
    }

    private (int ActiveFormations, int AttentionCount, int RunningSubagents) ComputeFormationActivityCountsLocked()
    {
        var formationGroups = _store.ListGroups()
            .Where(g => string.Equals(g.Kind, "formation", StringComparison.OrdinalIgnoreCase) && !g.Archived)
            .ToList();
        var activeFormations = formationGroups.Count;
        var runningSubagents = 0;
        foreach (var group in formationGroups)
        {
            foreach (var seat in _store.ListSeats(group.Id))
            {
                if (_activeTurns.ContainsKey(seat.Id) || seat.Running)
                {
                    runningSubagents++;
                }
            }
        }

        return (activeFormations, 0, runningSubagents);
    }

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
}
