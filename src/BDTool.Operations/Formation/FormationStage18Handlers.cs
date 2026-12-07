using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Git;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Workspace;
using BDTool.Core.Formation;
using BDTool.Core.Workspace;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Formation;

/// <summary>formation.status：查询活跃编队、席位任务状态、写租约与协作轨迹。</summary>
public sealed class FormationStatusHandler(
    IFormationServiceFactory formationFactory,
    IWorkspaceLeaseService leaseService,
    IGitWorkspaceService? gitService = null) : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.FormationStatus;
    private static readonly string[] s_allowed = ["formationId", "includeTraces", "autoConvergeTimeouts", "compact", "includeCompleted"];
    private readonly IFormationServiceFactory _factory = formationFactory ?? throw new ArgumentNullException(nameof(formationFactory));
    private readonly IWorkspaceLeaseService _leases = leaseService ?? throw new ArgumentNullException(nameof(leaseService));
    private readonly IGitWorkspaceService? _git = gitService;

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string? formationId;
        bool includeTraces;
        bool autoConvergeTimeouts;
        bool compact;
        bool includeCompleted;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            formationId = OperationInputParser.GetNullableString(doc.RootElement, "formationId")?.Trim();
            includeTraces = OperationInputParser.GetBoolean(doc.RootElement, "includeTraces", true);
            autoConvergeTimeouts = OperationInputParser.GetBoolean(doc.RootElement, "autoConvergeTimeouts", true);
            compact = OperationInputParser.GetBoolean(doc.RootElement, "compact", false);
            includeCompleted = OperationInputParser.GetBoolean(doc.RootElement, "includeCompleted", !compact);
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<FormationStatusOperationData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var service = _factory.Create(request.ProjectPath);
        var warnings = new List<KernelWarning>();
        var timedOutFormationIds = new List<string>();
        if (autoConvergeTimeouts)
        {
            var convergence = await service.ConvergeTimedOutFormationsAsync(formationId, cancellationToken).ConfigureAwait(false);
            warnings.AddRange(convergence.Warnings);
            timedOutFormationIds.AddRange(convergence.Data.TimedOutFormationIds);
            if (convergence.Data.HolderIdsToRelease.Count > 0)
            {
                await ReleaseTimedOutLeasesAsync(
                    request.ProjectPath,
                    convergence.Data.HolderIdsToRelease,
                    warnings,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        var formations = new List<FormationData>();
        if (!string.IsNullOrWhiteSpace(formationId))
        {
            var single = await service.GetFormationAsync(formationId, includeReceipts: false, cancellationToken).ConfigureAwait(false);
            if (single.Status != OperationStatus.Completed)
            {
                return new OperationResult<FormationStatusOperationData>
                {
                    Status = single.Status,
                    Errors = single.Errors,
                    Warnings = single.Warnings,
                    Data = new FormationStatusOperationData { FormationId = formationId }
                };
            }
            formations.Add(single.Data);
        }
        else
        {
            var list = await service.ListFormationsAsync(cancellationToken).ConfigureAwait(false);
            if (list.Status != OperationStatus.Completed)
            {
                return new OperationResult<FormationStatusOperationData>
                {
                    Status = list.Status,
                    Errors = list.Errors,
                    Warnings = list.Warnings,
                    Data = new FormationStatusOperationData()
                };
            }

            foreach (var summary in list.Data.Formations)
            {
                var full = await service.GetFormationAsync(summary.Id, includeReceipts: false, cancellationToken).ConfigureAwait(false);
                if (full.Status == OperationStatus.Completed)
                {
                    formations.Add(full.Data);
                }
            }
        }

        var completedCount = formations.Count(f => IsFinishedStatus(f.Status));
        var pausedCount = formations.Count(f =>
            string.Equals(f.Status, FormationStatuses.Paused, StringComparison.OrdinalIgnoreCase));
        var staleTimedOutIds = formations
            .Where(f => string.Equals(f.Status, FormationStatuses.TimedOut, StringComparison.OrdinalIgnoreCase))
            .Select(f => f.Id)
            .ToList();
        if (staleTimedOutIds.Count > 0)
        {
            warnings.Add(new KernelWarning
            {
                Code = "FORMATION_TIMED_OUT_HISTORY",
                Message = $"存在 {staleTimedOutIds.Count} 个 TimedOut 编队（{string.Join(", ", staleTimedOutIds)}）：如需继续请调用 formation.renew，不再需要可调用 formation.close 归档清理。"
            });
        }

        var finishedUnarchivedIds = formations
            .Where(f => string.Equals(f.Status, FormationStatuses.Completed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(f.Status, FormationStatuses.Cancelled, StringComparison.OrdinalIgnoreCase))
            .Select(f => f.Id)
            .ToList();
        if (finishedUnarchivedIds.Count > 0)
        {
            warnings.Add(new KernelWarning
            {
                Code = "FORMATION_CLEANUP_HINT",
                Message = $"存在 {finishedUnarchivedIds.Count} 个已完成/已取消编队（{string.Join(", ", finishedUnarchivedIds)}）：可调用 formation.close(mode=\"archive\") 归档清理。"
            });
        }

        if (!includeCompleted)
        {
            formations = formations.Where(f => !IsFinishedStatus(f.Status)).ToList();
        }

        var leasesRes = await _leases.ExecuteAsync(new WorkspaceLeaseRequest
        {
            ProjectPath = request.ProjectPath,
            Action = "list",
            DryRun = true
        }, cancellationToken).ConfigureAwait(false);

        var traces = includeTraces && !compact
            ? formations.SelectMany(FormationCollaborationTraceBuilder.BuildTrace).OrderBy(e => e.Timestamp).ToList()
            : new List<FormationCollaborationEvent>();

        var recommendedHolders = compact
            ? new List<BDTool.Contracts.Projects.FormationRecommendedHolderData>()
            : FormationWorkspaceScopeGuard.BuildRecommendedHolders(formations);
        var (uncommittedCount, dirtySummary) = await InspectGitDirtySummaryAsync(request.ProjectPath, cancellationToken).ConfigureAwait(false);

        if (compact)
        {
            foreach (var formation in formations)
            {
                formation.RequestReceipts.Clear();
                formation.SessionAuthorizations.Clear();
                formation.Artifacts.Clear();
                foreach (var task in formation.Tasks)
                {
                    task.Instructions = string.Empty;
                    task.Acceptance = string.Empty;
                    task.Attempts.Clear();
                    task.Submissions.Clear();
                    task.Reviews.Clear();
                    task.Checkpoints.Clear();
                }
            }
        }

        var statusMessage = timedOutFormationIds.Count > 0
            ? $"共查询到 {formations.Count} 个编队（已自动超时收敛 {timedOutFormationIds.Count} 个），{leasesRes.Leases.Count} 条活跃写租约。"
            : $"共查询到 {formations.Count} 个编队，{leasesRes.Leases.Count} 条活跃写租约。";
        if (completedCount > 0 || pausedCount > 0)
        {
            statusMessage += $"（已完成/已归档={completedCount}，已暂停={pausedCount}）";
        }

        return new OperationResult<FormationStatusOperationData>
        {
            Status = OperationStatus.Completed,
            Warnings = warnings,
            Data = new FormationStatusOperationData
            {
                FormationId = formationId,
                ActiveFormationCount = formations.Count(f => string.Equals(f.Status, FormationStatuses.InProgress, StringComparison.OrdinalIgnoreCase)),
                CompletedCount = completedCount,
                PausedCount = pausedCount,
                Formations = formations,
                ActiveLeases = leasesRes.Leases,
                CollaborationTrace = traces,
                TimedOutFormationIds = timedOutFormationIds,
                RecommendedHolders = recommendedHolders,
                UncommittedChangesCount = uncommittedCount,
                WorkspaceDirtySummary = dirtySummary,
                Message = statusMessage
            }
        };
    }

    private static bool IsFinishedStatus(string? status) =>
        string.Equals(status, FormationStatuses.Completed, StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, FormationStatuses.Cancelled, StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, FormationStatuses.Archived, StringComparison.OrdinalIgnoreCase);

    private async Task<(int Count, string Summary)> InspectGitDirtySummaryAsync(string projectPath, CancellationToken cancellationToken)
    {
        if (_git is null || string.IsNullOrWhiteSpace(projectPath))
        {
            return (0, string.Empty);
        }

        try
        {
            var gitRes = await _git.GetStatusAsync(projectPath, includeUntracked: true, cancellationToken).ConfigureAwait(false);
            if (!gitRes.IsGitRepository)
            {
                return (0, string.Empty);
            }

            var total = gitRes.Files.Count;
            if (total == 0)
            {
                return (0, "工作区干净（无未提交变更）。");
            }

            var untracked = gitRes.Files.Count(f => f.Untracked);
            var tracked = total - untracked;
            return (total, $"工作区存在 {total} 项未提交变更（已跟踪={tracked}, 未跟踪={untracked}）。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (0, string.Empty);
        }
    }

    private async Task ReleaseTimedOutLeasesAsync(
        string projectPath,
        IReadOnlyList<string> holderIds,
        List<KernelWarning> warnings,
        CancellationToken cancellationToken)
    {
        try
        {
            var holderSet = new HashSet<string>(holderIds, StringComparer.OrdinalIgnoreCase);
            var leasesRes = await _leases.ExecuteAsync(new WorkspaceLeaseRequest
            {
                ProjectPath = projectPath,
                Action = "list",
                DryRun = true
            }, cancellationToken).ConfigureAwait(false);

            foreach (var lease in leasesRes.Leases.Where(l => !string.IsNullOrWhiteSpace(l.HolderId) && holderSet.Contains(l.HolderId)))
            {
                await _leases.ExecuteAsync(new WorkspaceLeaseRequest
                {
                    ProjectPath = projectPath,
                    Action = "release",
                    RelativePath = lease.RelativePath,
                    HolderId = lease.HolderId,
                    DryRun = false
                }, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            warnings.Add(new KernelWarning
            {
                Code = "FORMATION_TIMEOUT_LEASE_RELEASE_FAILED",
                Message = "超时编队写租约清理失败：" + ex.Message
            });
        }
    }
}

/// <summary>formation.task-claim：认领 Ready / NeedsRework 任务进入执行状态。</summary>
public sealed class FormationTaskClaimHandler(IFormationServiceFactory formationFactory) : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.FormationTaskClaim;
    private static readonly string[] s_allowed = ["formationId", "taskId", "seatId", "agentId", "sessionId", "requestId", "dryRun"];
    private readonly IFormationServiceFactory _factory = formationFactory ?? throw new ArgumentNullException(nameof(formationFactory));

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string formationId;
        string taskId;
        string seatId;
        string agentId;
        string sessionId;
        string reqId;
        bool dryRun;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            formationId = OperationInputParser.RequireString(root, "formationId").Trim();
            taskId = OperationInputParser.RequireString(root, "taskId").Trim();
            seatId = OperationInputParser.RequireString(root, "seatId").Trim();
            agentId = OperationInputParser.GetNullableString(root, "agentId")?.Trim() ?? string.Empty;
            sessionId = OperationInputParser.GetNullableString(root, "sessionId")?.Trim() ?? string.Empty;
            reqId = OperationInputParser.GetNullableString(root, "requestId")?.Trim() ?? ("claim-" + Guid.NewGuid().ToString("N")[..10]);
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<FormationTaskOperationData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var service = _factory.Create(request.ProjectPath);
        var current = await service.GetFormationAsync(formationId, includeReceipts: false, cancellationToken).ConfigureAwait(false);
        if (current.Status != OperationStatus.Completed)
        {
            return OperationResults.Failure<FormationTaskOperationData>(
                current.Errors.FirstOrDefault()?.Code ?? ErrorCodes.NotFound,
                "formation",
                current.Errors.FirstOrDefault()?.Message ?? "Formation 不存在。");
        }

        var task = current.Data.Tasks.FirstOrDefault(t => string.Equals(t.Id, taskId, StringComparison.Ordinal));
        if (task is null)
        {
            return OperationResults.Failure<FormationTaskOperationData>(ErrorCodes.NotFound, "formation", "未找到任务：" + taskId);
        }

        if (!string.Equals(task.ExecutorSeatId, seatId, StringComparison.Ordinal))
        {
            return OperationResults.Failure<FormationTaskOperationData>(
                ErrorCodes.PreconditionFailed,
                "formation",
                $"任务 {taskId} 分配给席位 {task.ExecutorSeatId}，不能由 {seatId} 认领。");
        }

        if (task.State is not (FormationTaskStates.Ready or FormationTaskStates.DispatchRequested or FormationTaskStates.NeedsRework))
        {
            return OperationResults.Failure<FormationTaskOperationData>(
                ErrorCodes.PreconditionFailed,
                "formation",
                $"当前任务状态为 {task.State}，不可认领。");
        }

        if (dryRun)
        {
            var seatPreview = current.Data.Seats.FirstOrDefault(s => string.Equals(s.Id, seatId, StringComparison.Ordinal));
            return new OperationResult<FormationTaskOperationData>
            {
                Status = OperationStatus.Completed,
                Data = new FormationTaskOperationData
                {
                    Action = "claim",
                    FormationId = formationId,
                    TaskId = taskId,
                    SeatId = seatId,
                    TaskState = task.State,
                    FormationStatus = current.Data.Status,
                    DryRun = true,
                    Executed = false,
                    RecommendedHolderId = seatId,
                    Access = task.Workspace.Access,
                    WritePaths = new List<string>(task.Workspace.WritePaths),
                    AgentId = !string.IsNullOrWhiteSpace(agentId) ? agentId : (seatPreview?.AgentId ?? string.Empty),
                    SessionId = !string.IsNullOrWhiteSpace(sessionId) ? sessionId : (seatPreview?.SessionId ?? string.Empty),
                    Message = $"dry-run：席位 {seatId} 可认领任务 {taskId}。"
                }
            };
        }

        if (task.State == FormationTaskStates.Ready)
        {
            var disp = await service.DispatchTaskAsync(new TaskCommandRequest
            {
                FormationId = formationId,
                TaskId = taskId,
                RequestId = reqId + "-disp",
                ActorId = seatId
            }, cancellationToken).ConfigureAwait(false);
            if (disp.Status != OperationStatus.Completed)
            {
                return ForwardFailure(disp, "claim", formationId, taskId, seatId);
            }
        }
        else if (task.State == FormationTaskStates.NeedsRework)
        {
            var rework = await service.PrepareReworkAsync(new TaskCommandRequest
            {
                FormationId = formationId,
                TaskId = taskId,
                RequestId = reqId + "-rework",
                ActorId = seatId
            }, cancellationToken).ConfigureAwait(false);
            if (rework.Status != OperationStatus.Completed)
            {
                return ForwardFailure(rework, "claim", formationId, taskId, seatId);
            }
        }

        var started = await service.StartManualTaskAsync(new TaskCommandRequest
        {
            FormationId = formationId,
            TaskId = taskId,
            RequestId = reqId + "-start",
            ActorId = seatId,
            AgentId = agentId,
            SessionId = sessionId
        }, cancellationToken).ConfigureAwait(false);
        if (started.Status != OperationStatus.Completed)
        {
            return ForwardFailure(started, "claim", formationId, taskId, seatId);
        }

        var updatedTask = started.Data.Formation.Tasks.FirstOrDefault(t => string.Equals(t.Id, taskId, StringComparison.Ordinal));
        var updatedSeat = started.Data.Formation.Seats.FirstOrDefault(s => string.Equals(s.Id, seatId, StringComparison.Ordinal));
        var updatedTaskState = updatedTask?.State ?? FormationTaskStates.ManualInProgress;
        return new OperationResult<FormationTaskOperationData>
        {
            Status = OperationStatus.Completed,
            Data = new FormationTaskOperationData
            {
                Action = "claim",
                FormationId = formationId,
                TaskId = taskId,
                SeatId = seatId,
                TaskState = updatedTaskState,
                FormationStatus = started.Data.Formation.Status,
                DryRun = false,
                Executed = true,
                RecommendedHolderId = seatId,
                Access = updatedTask?.Workspace.Access ?? task.Workspace.Access,
                WritePaths = new List<string>(updatedTask?.Workspace.WritePaths ?? task.Workspace.WritePaths),
                AgentId = updatedSeat?.AgentId ?? agentId,
                SessionId = updatedSeat?.SessionId ?? sessionId,
                Message = $"席位 {seatId} 已认领任务 {taskId}（状态：{updatedTaskState}）。"
            }
        };
    }

    internal static OperationResult<FormationTaskOperationData> ForwardFailure(
        OperationResult<FormationCommandData> source,
        string action,
        string formationId,
        string taskId,
        string seatId) => new()
        {
            Status = source.Status,
            Errors = source.Errors,
            Warnings = source.Warnings,
            Data = new FormationTaskOperationData
            {
                Action = action,
                FormationId = formationId,
                TaskId = taskId,
                SeatId = seatId
            }
        };
}

/// <summary>formation.task-submit：Executor 提交阶段性成果并交接 Reviewer。</summary>
public sealed class FormationTaskSubmitHandler(IFormationServiceFactory formationFactory) : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.FormationTaskSubmit;
    private static readonly string[] s_allowed =
    [
        "formationId", "taskId", "seatId", "summary", "changedPaths",
        "activityIds", "testJobIds", "artifactPaths", "unverified",
        "requestId", "dryRun"
    ];
    private readonly IFormationServiceFactory _factory = formationFactory ?? throw new ArgumentNullException(nameof(formationFactory));

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string formationId, taskId, seatId, summary, reqId;
        var changedPaths = new List<string>();
        var activityIds = new List<string>();
        var testJobIds = new List<string>();
        var artifactPaths = new List<string>();
        var unverified = new List<string>();
        bool dryRun;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            formationId = OperationInputParser.RequireString(root, "formationId").Trim();
            taskId = OperationInputParser.RequireString(root, "taskId").Trim();
            seatId = OperationInputParser.RequireString(root, "seatId").Trim();
            summary = OperationInputParser.RequireString(root, "summary").Trim();
            changedPaths = ReadStringArray(root, "changedPaths");
            activityIds = ReadStringArray(root, "activityIds");
            testJobIds = ReadStringArray(root, "testJobIds");
            artifactPaths = ReadStringArray(root, "artifactPaths");
            unverified = ReadStringArray(root, "unverified");
            reqId = OperationInputParser.GetNullableString(root, "requestId")?.Trim() ?? ("submit-" + Guid.NewGuid().ToString("N")[..10]);
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<FormationTaskOperationData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var service = _factory.Create(request.ProjectPath);
        var current = await service.GetFormationAsync(formationId, includeReceipts: false, cancellationToken).ConfigureAwait(false);
        if (current.Status != OperationStatus.Completed)
        {
            return OperationResults.Failure<FormationTaskOperationData>(
                current.Errors.FirstOrDefault()?.Code ?? ErrorCodes.NotFound,
                "formation",
                current.Errors.FirstOrDefault()?.Message ?? "Formation 不存在。");
        }

        var task = current.Data.Tasks.FirstOrDefault(t => string.Equals(t.Id, taskId, StringComparison.Ordinal));
        if (task is null)
        {
            return OperationResults.Failure<FormationTaskOperationData>(ErrorCodes.NotFound, "formation", "未找到任务：" + taskId);
        }

        var (evidenceVerification, resolvedArtifacts) = await FormationEvidenceVerifier.VerifySubmissionEvidenceAsync(
            request.ProjectPath,
            activityIds,
            testJobIds,
            artifactPaths,
            unverified,
            cancellationToken).ConfigureAwait(false);

        var warnings = BuildEvidenceWarnings(evidenceVerification);

        if (dryRun)
        {
            return new OperationResult<FormationTaskOperationData>
            {
                Status = OperationStatus.Completed,
                Warnings = warnings,
                Data = new FormationTaskOperationData
                {
                    Action = "submit",
                    FormationId = formationId,
                    TaskId = taskId,
                    SeatId = seatId,
                    TaskState = task.State,
                    FormationStatus = current.Data.Status,
                    DryRun = true,
                    Executed = false,
                    EvidenceVerification = evidenceVerification,
                    Message = $"dry-run：将由 {seatId} 提交任务 {taskId}。"
                }
            };
        }

        var submitted = await service.SubmitTaskAsync(new SubmitFormationTaskRequest
        {
            FormationId = formationId,
            TaskId = taskId,
            RequestId = reqId,
            ActorId = seatId,
            Summary = summary,
            ChangedPaths = changedPaths,
            ActivityIds = activityIds,
            TestJobIds = testJobIds,
            ArtifactPaths = artifactPaths,
            Artifacts = resolvedArtifacts,
            Unverified = unverified
        }, cancellationToken).ConfigureAwait(false);

        if (submitted.Status != OperationStatus.Completed)
        {
            return FormationTaskClaimHandler.ForwardFailure(submitted, "submit", formationId, taskId, seatId);
        }

        var updatedTaskState = submitted.Data.Formation.Tasks.FirstOrDefault(t => string.Equals(t.Id, taskId, StringComparison.Ordinal))?.State ?? FormationTaskStates.Submitted;
        return new OperationResult<FormationTaskOperationData>
        {
            Status = OperationStatus.Completed,
            ChangedAssets = changedPaths,
            Warnings = warnings,
            Data = new FormationTaskOperationData
            {
                Action = "submit",
                FormationId = formationId,
                TaskId = taskId,
                SeatId = seatId,
                TaskState = updatedTaskState,
                FormationStatus = submitted.Data.Formation.Status,
                DryRun = false,
                Executed = true,
                EvidenceVerification = evidenceVerification,
                Message = $"任务 {taskId} 已提交待审（状态：{updatedTaskState}）。"
            }
        };
    }

    internal static List<KernelWarning> BuildEvidenceWarnings(FormationEvidenceVerificationData verification)
    {
        var warnings = new List<KernelWarning>();
        var issues = new List<string>();
        if (verification.MissingActivityIds.Count > 0)
        {
            issues.Add("缺失 ActivityId: " + string.Join(", ", verification.MissingActivityIds));
        }

        if (verification.FailedActivityIds.Count > 0)
        {
            issues.Add("未成功 ActivityId: " + string.Join(", ", verification.FailedActivityIds));
        }

        if (verification.FailedOrMissingJobIds.Count > 0)
        {
            issues.Add("缺失或未完成 JobId: " + string.Join(", ", verification.FailedOrMissingJobIds));
        }

        if (verification.MissingArtifactPaths.Count > 0)
        {
            issues.Add("缺失产物路径: " + string.Join(", ", verification.MissingArtifactPaths));
        }

        if (verification.UnverifiedItems.Count > 0)
        {
            issues.Add("未验证项: " + string.Join(", ", verification.UnverifiedItems));
        }

        if (issues.Count > 0)
        {
            warnings.Add(new KernelWarning
            {
                Code = "FORMATION_EVIDENCE_UNVERIFIED",
                Message = string.Join("；", issues)
            });
        }

        return warnings;
    }

    internal static List<string> ReadStringArray(JsonElement root, string propName)
    {
        var list = new List<string>();
        if (!root.TryGetProperty(propName, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return list;
        }
        if (el.ValueKind != JsonValueKind.Array)
        {
            throw new OperationInputException(propName + " 必须是字符串数组。");
        }
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                throw new OperationInputException(propName + " 每项必须是非空字符串。");
            }
            list.Add(item.GetString()!);
        }
        return list;
    }
}

/// <summary>formation.task-review：Reviewer 席位结构化审核任务。</summary>
public sealed class FormationTaskReviewHandler(IFormationServiceFactory formationFactory) : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.FormationTaskReview;
    private static readonly string[] s_allowed =
    [
        "formationId", "taskId", "reviewerSeatId", "passed", "comment",
        "issues", "missingEvidence", "requireVerifiedEvidence",
        "requestId", "dryRun"
    ];
    private readonly IFormationServiceFactory _factory = formationFactory ?? throw new ArgumentNullException(nameof(formationFactory));

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string formationId, taskId, reviewerSeatId, comment, reqId;
        bool passed, dryRun, requireVerifiedEvidence;
        var issues = new List<FormationReviewIssueData>();
        var missingEvidence = new List<string>();
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            formationId = OperationInputParser.RequireString(root, "formationId").Trim();
            taskId = OperationInputParser.RequireString(root, "taskId").Trim();
            reviewerSeatId = OperationInputParser.RequireString(root, "reviewerSeatId").Trim();
            if (!root.TryGetProperty("passed", out var passedEl) || passedEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw new OperationInputException("passed 必须是布尔值。");
            }
            passed = passedEl.GetBoolean();
            comment = OperationInputParser.GetNullableString(root, "comment") ?? string.Empty;
            if (root.TryGetProperty("issues", out var issuesEl) && issuesEl.ValueKind != JsonValueKind.Null)
            {
                if (issuesEl.ValueKind != JsonValueKind.Array)
                {
                    throw new OperationInputException("issues 必须是数组。");
                }
                foreach (var item in issuesEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) throw new OperationInputException("issues 每项必须是对象。");
                    var sev = OperationInputParser.RequireString(item, "severity").Trim().ToLowerInvariant();
                    var sum = OperationInputParser.RequireString(item, "summary").Trim();
                    var path = OperationInputParser.GetNullableString(item, "path");
                    issues.Add(new FormationReviewIssueData { Severity = sev, Message = sum, Evidence = path ?? string.Empty });
                }
            }
            missingEvidence = FormationTaskSubmitHandler.ReadStringArray(root, "missingEvidence");
            requireVerifiedEvidence = OperationInputParser.GetBoolean(root, "requireVerifiedEvidence", true);
            reqId = OperationInputParser.GetNullableString(root, "requestId")?.Trim() ?? ("review-" + Guid.NewGuid().ToString("N")[..10]);
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<FormationTaskOperationData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var service = _factory.Create(request.ProjectPath);
        var current = await service.GetFormationAsync(formationId, includeReceipts: false, cancellationToken).ConfigureAwait(false);
        if (current.Status != OperationStatus.Completed)
        {
            return OperationResults.Failure<FormationTaskOperationData>(
                current.Errors.FirstOrDefault()?.Code ?? ErrorCodes.NotFound,
                "formation",
                current.Errors.FirstOrDefault()?.Message ?? "Formation 不存在。");
        }

        var task = current.Data.Tasks.FirstOrDefault(t => string.Equals(t.Id, taskId, StringComparison.Ordinal));
        if (task is null)
        {
            return OperationResults.Failure<FormationTaskOperationData>(ErrorCodes.NotFound, "formation", "未找到任务：" + taskId);
        }

        var latestSubmission = task.Submissions.LastOrDefault();
        if (latestSubmission is null)
        {
            return OperationResults.Failure<FormationTaskOperationData>(ErrorCodes.PreconditionFailed, "formation", "任务尚未提交，无法审核。");
        }

        var (evidenceVerification, _) = await FormationEvidenceVerifier.VerifySubmissionEvidenceAsync(
            request.ProjectPath,
            latestSubmission.ActivityIds,
            latestSubmission.TestJobIds,
            latestSubmission.ArtifactPaths,
            latestSubmission.Unverified,
            cancellationToken).ConfigureAwait(false);

        if (passed && requireVerifiedEvidence && !evidenceVerification.AllVerified)
        {
            var errSummary = string.Join("；", FormationTaskSubmitHandler.BuildEvidenceWarnings(evidenceVerification).Select(w => w.Message));
            return new OperationResult<FormationTaskOperationData>
            {
                Status = OperationStatus.Failed,
                Errors =
                {
                    new KernelError
                    {
                        Code = ErrorCodes.PreconditionFailed,
                        Stage = "formation",
                        Message = string.IsNullOrWhiteSpace(errSummary)
                            ? "requireVerifiedEvidence=true 时，存在未核验通过的提交证据，禁止审核通过。"
                            : "requireVerifiedEvidence=true 时禁止通过审核：" + errSummary,
                        Retryable = false
                    }
                },
                Data = new FormationTaskOperationData
                {
                    Action = "review",
                    FormationId = formationId,
                    TaskId = taskId,
                    SeatId = reviewerSeatId,
                    TaskState = task.State,
                    FormationStatus = current.Data.Status,
                    DryRun = dryRun,
                    Executed = false,
                    EvidenceVerification = evidenceVerification
                }
            };
        }

        var warnings = passed ? FormationTaskSubmitHandler.BuildEvidenceWarnings(evidenceVerification) : new List<KernelWarning>();

        if (dryRun)
        {
            return new OperationResult<FormationTaskOperationData>
            {
                Status = OperationStatus.Completed,
                Warnings = warnings,
                Data = new FormationTaskOperationData
                {
                    Action = "review",
                    FormationId = formationId,
                    TaskId = taskId,
                    SeatId = reviewerSeatId,
                    TaskState = task.State,
                    FormationStatus = current.Data.Status,
                    DryRun = true,
                    Executed = false,
                    EvidenceVerification = evidenceVerification,
                    Message = $"dry-run：Reviewer {reviewerSeatId} 将对任务 {taskId} 给出 passed={passed} 审核。"
                }
            };
        }

        var reviewed = await service.ReviewTaskAsync(new ReviewFormationTaskRequest
        {
            FormationId = formationId,
            TaskId = taskId,
            RequestId = reqId,
            ReviewerSeatId = reviewerSeatId,
            ActorId = reviewerSeatId,
            SubmissionId = latestSubmission.Id,
            Passed = passed,
            Issues = issues,
            MissingEvidence = missingEvidence,
            Feedback = comment,
            ReworkInstruction = passed ? string.Empty : (string.IsNullOrWhiteSpace(comment) ? "请按审核问题修复后重新提交。" : comment),
            RequireVerifiedEvidence = requireVerifiedEvidence
        }, cancellationToken).ConfigureAwait(false);

        if (reviewed.Status != OperationStatus.Completed)
        {
            return FormationTaskClaimHandler.ForwardFailure(reviewed, "review", formationId, taskId, reviewerSeatId);
        }

        var updatedTaskState = reviewed.Data.Formation.Tasks.FirstOrDefault(t => string.Equals(t.Id, taskId, StringComparison.Ordinal))?.State
            ?? (passed ? FormationTaskStates.Passed : FormationTaskStates.NeedsRework);
        return new OperationResult<FormationTaskOperationData>
        {
            Status = OperationStatus.Completed,
            Warnings = warnings,
            Data = new FormationTaskOperationData
            {
                Action = "review",
                FormationId = formationId,
                TaskId = taskId,
                SeatId = reviewerSeatId,
                TaskState = updatedTaskState,
                FormationStatus = reviewed.Data.Formation.Status,
                DryRun = false,
                Executed = true,
                EvidenceVerification = evidenceVerification,
                Message = passed ? $"审核通过：任务 {taskId} 状态={updatedTaskState}。" : $"已退回返工：任务 {taskId} 状态={updatedTaskState}。"
            }
        };
    }
}

/// <summary>formation.review-bundle：S18.3 汇总协作轨迹、Diff、ActivityId 与验证产物生成交付审查包。</summary>
public sealed class FormationReviewBundleHandler(
    IFormationServiceFactory formationFactory,
    IWorkspaceLeaseService leaseService,
    IGitWorkspaceService gitService) : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.FormationReviewBundle;
    private static readonly string[] s_allowed = ["formationId", "includeDiff", "maxActivityCount"];
    private readonly IFormationServiceFactory _factory = formationFactory ?? throw new ArgumentNullException(nameof(formationFactory));
    private readonly IWorkspaceLeaseService _leases = leaseService ?? throw new ArgumentNullException(nameof(leaseService));
    private readonly IGitWorkspaceService _git = gitService ?? throw new ArgumentNullException(nameof(gitService));

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string? formationId;
        bool includeDiff;
        int maxActivityCount;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            formationId = OperationInputParser.GetNullableString(doc.RootElement, "formationId")?.Trim();
            includeDiff = OperationInputParser.GetBoolean(doc.RootElement, "includeDiff", true);
            maxActivityCount = OperationInputParser.GetInt32(doc.RootElement, "maxActivityCount", 20);
            if (maxActivityCount < 1 || maxActivityCount > 100)
            {
                throw new OperationInputException("maxActivityCount 必须在 1 到 100 之间。");
            }
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<FormationReviewBundleData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var service = _factory.Create(request.ProjectPath);
        FormationData? targetFormation = null;
        if (!string.IsNullOrWhiteSpace(formationId))
        {
            var single = await service.GetFormationAsync(formationId, includeReceipts: false, cancellationToken).ConfigureAwait(false);
            if (single.Status != OperationStatus.Completed)
            {
                return OperationResults.Failure<FormationReviewBundleData>(
                    single.Errors.FirstOrDefault()?.Code ?? ErrorCodes.NotFound,
                    "formation",
                    single.Errors.FirstOrDefault()?.Message ?? "Formation 不存在。");
            }
            targetFormation = single.Data;
        }
        else
        {
            var list = await service.ListFormationsAsync(cancellationToken).ConfigureAwait(false);
            var latestId = list.Data.Formations.FirstOrDefault()?.Id;
            if (!string.IsNullOrWhiteSpace(latestId))
            {
                var single = await service.GetFormationAsync(latestId, includeReceipts: false, cancellationToken).ConfigureAwait(false);
                if (single.Status == OperationStatus.Completed)
                {
                    targetFormation = single.Data;
                }
            }
        }

        var leasesRes = await _leases.ExecuteAsync(new WorkspaceLeaseRequest
        {
            ProjectPath = request.ProjectPath,
            Action = "list",
            DryRun = true
        }, cancellationToken).ConfigureAwait(false);

        var changedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var diffSummary = string.Empty;
        try
        {
            var gitStatus = await _git.GetStatusAsync(request.ProjectPath, includeUntracked: true, cancellationToken).ConfigureAwait(false);
            foreach (var f in gitStatus.Files)
            {
                changedFiles.Add(f.Path);
            }
            if (includeDiff && gitStatus.IsGitRepository)
            {
                var diff = await _git.GetDiffAsync(request.ProjectPath, null, false, null, null, 65536, cancellationToken).ConfigureAwait(false);
                diffSummary = diff.DiffText;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Git 仓库异常或工作区未初始化 Git 时降级为空变更，不阻断交付审查包生成。
        }

        var activityEvidence = await FormationCollaborationTraceBuilder.ReadRecentActivityEvidenceAsync(
            request.ProjectPath,
            maxActivityCount,
            cancellationToken).ConfigureAwait(false);

        var unverifiedItems = new List<string>();
        var trace = new List<FormationCollaborationEvent>();

        if (targetFormation is not null)
        {
            trace = FormationCollaborationTraceBuilder.BuildTrace(targetFormation);
            foreach (var task in targetFormation.Tasks)
            {
                foreach (var sub in task.Submissions)
                {
                    foreach (var p in sub.ChangedPaths) changedFiles.Add(p);
                    foreach (var u in sub.Unverified)
                    {
                        if (!unverifiedItems.Contains(u, StringComparer.Ordinal)) unverifiedItems.Add(u);
                    }
                    foreach (var a in sub.Artifacts)
                    {
                        if (!string.IsNullOrWhiteSpace(a.Path) && !activityEvidence.ArtifactPaths.Contains(a.Path, StringComparer.OrdinalIgnoreCase))
                        {
                            activityEvidence.ArtifactPaths.Add(a.Path);
                        }
                    }
                    foreach (var aid in sub.ActivityIds)
                    {
                        if (!string.IsNullOrWhiteSpace(aid) && !activityEvidence.ActivityIds.Contains(aid, StringComparer.Ordinal))
                        {
                            activityEvidence.ActivityIds.Add(aid);
                        }
                    }
                    foreach (var ap in sub.ArtifactPaths)
                    {
                        if (!string.IsNullOrWhiteSpace(ap) && !activityEvidence.ArtifactPaths.Contains(ap, StringComparer.OrdinalIgnoreCase))
                        {
                            activityEvidence.ArtifactPaths.Add(ap);
                        }
                    }
                }
            }
        }

        return new OperationResult<FormationReviewBundleData>
        {
            Status = OperationStatus.Completed,
            Data = new FormationReviewBundleData
            {
                FormationId = targetFormation?.Id,
                Objective = targetFormation?.Objective ?? string.Empty,
                FormationStatus = targetFormation?.Status ?? "None",
                GeneratedAtUtc = DateTimeOffset.UtcNow,
                ChangedFiles = changedFiles.OrderBy(p => p, StringComparer.Ordinal).ToList(),
                DiffSummary = diffSummary,
                CollaborationTrace = trace,
                ActiveLeases = leasesRes.Leases,
                ActivityIds = activityEvidence.ActivityIds,
                ArtifactPaths = activityEvidence.ArtifactPaths,
                UnityZeroErrorsVerified = activityEvidence.UnityZeroErrorsVerified,
                UnverifiedItems = unverifiedItems,
                Message = $"已生成交付审查包（变更文件={changedFiles.Count}，轨迹事件={trace.Count}，Activity={activityEvidence.ActivityIds.Count}）。"
            }
        };
    }
}
