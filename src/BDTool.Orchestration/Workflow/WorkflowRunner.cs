using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using BDTool.Contracts.Unity;
using BDTool.Core.Unity;
using BDTool.Core.Workspace;
using BDTool.Orchestration.Workbench;

namespace BDTool.Orchestration.Workflow;

/// <summary>
/// 确定性工作流状态机运行器：
/// 1) 自动推进前置依赖（dependsOn）全部完成的步骤；
/// 2) Execute 结束后自动执行零 LLM GateStep（采集 Git Diff、文件 SHA-256 及配置的校验），
///    Gate 失败直接退回 Execute 不进 Review；
/// 3) Gate 通过后打包客观产物进只读 Review，驳回带意见自动重试，达 maxRetries 转 PausedForHuman；
/// 4) 支持能力前置路由（CodeWrite 选具备 workspace.apply 的席位或 Worktree；UnityEditorWrite 获取 EditorExclusive 锁）、
///    严格 1 层扇出、单步 Checkpoint 幂等重试 RetryStepAsync、ApproveStepAsync 与 MergeStepAsync。
/// </summary>
public sealed class WorkflowRunner
{
    public const int StrictMaxFanOutDepth = 1;
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly FileWorkflowStore _store;
    private readonly WorkflowWorktreeManager _worktrees;
    private readonly IWorkflowStepExecutor _stepExecutor;
    private readonly IWorkflowGateEvaluator? _gateEvaluator;
    private readonly IEditorWriteMutex _editorWriteMutex;
    private readonly Func<string, IReadOnlyList<WorkflowSeatCandidate>>? _seatProvider;
    private readonly Action<string, object>? _eventPublisher;
    private readonly Action<WorkflowRun>? _runUpdatedCallback;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _runGates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeRunTokens = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RunSignal> _runSignals = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _recoveryGate = new(1, 1);
    private volatile bool _recovered;

    public WorkflowRunner(
        FileWorkflowStore store,
        WorkflowWorktreeManager worktrees,
        IWorkflowStepExecutor stepExecutor,
        IWorkflowGateEvaluator? gateEvaluator = null,
        IEditorWriteMutex? editorWriteMutex = null,
        Func<string, IReadOnlyList<WorkflowSeatCandidate>>? seatProvider = null,
        Action<string, object>? eventPublisher = null,
        Action<WorkflowRun>? runUpdatedCallback = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _worktrees = worktrees ?? throw new ArgumentNullException(nameof(worktrees));
        _stepExecutor = stepExecutor ?? throw new ArgumentNullException(nameof(stepExecutor));
        _gateEvaluator = gateEvaluator;
        _editorWriteMutex = editorWriteMutex ?? new FileEditorWriteMutex();
        _seatProvider = seatProvider;
        _eventPublisher = eventPublisher;
        _runUpdatedCallback = runUpdatedCallback;
    }

    public IReadOnlyList<WorkflowDefinition> ListCatalog() => WorkflowCatalog.ListAll();

    public async Task<WorkflowRun?> GetRunAsync(string runId, CancellationToken cancellationToken = default)
    {
        await EnsureRecoveredAsync(cancellationToken).ConfigureAwait(false);
        return await _store.GetAsync(runId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<WorkflowRun>> ListRunsAsync(
        string? workspaceId = null,
        string? seatId = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureRecoveredAsync(cancellationToken).ConfigureAwait(false);
        return await _store.ListAsync(workspaceId, seatId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 扫描持久化存储中遗留的 Running 状态（例如 Workbench 重启或异常中断未清理的僵尸任务），
    /// 将其及执行中步骤收敛为 PausedForHuman 可续接状态。
    /// </summary>
    public async Task<int> RecoverInterruptedRunsAsync(CancellationToken cancellationToken = default)
    {
        var runs = await _store.ListAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        var recoveredCount = 0;
        var now = DateTimeOffset.UtcNow;
        const string recoveryMessage = "宿主机重启或运行中断，工作流已从磁盘恢复为可续接状态（可调用 workflow__retry 重试当前步骤）。";

        foreach (var candidate in runs)
        {
            if (candidate.Status != WorkflowRunStatuses.Running || _activeRunTokens.ContainsKey(candidate.RunId))
            {
                continue;
            }

            var gate = _runGates.GetOrAdd(candidate.RunId, static _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_activeRunTokens.ContainsKey(candidate.RunId))
                {
                    continue;
                }

                var current = await _store.GetAsync(candidate.RunId, cancellationToken).ConfigureAwait(false);
                if (current is null || current.Status != WorkflowRunStatuses.Running)
                {
                    continue;
                }

                var hasRunningStep = current.Steps.Any(s => s.Status == WorkflowStepStatuses.Running);
                var fallbackStepId = !hasRunningStep
                    ? (current.CurrentStepId ?? current.Steps.FirstOrDefault(s => s.Status == WorkflowStepStatuses.Ready)?.StepId)
                    : null;

                var updated = await _store.MutateSyncAsync(candidate.RunId, r =>
                {
                    if (r.Status != WorkflowRunStatuses.Running)
                    {
                        return r;
                    }

                    string? pausedStepId = null;
                    var updatedSteps = r.Steps.Select(s =>
                    {
                        var shouldPause = s.Status == WorkflowStepStatuses.Running
                            || (!hasRunningStep && string.Equals(s.StepId, fallbackStepId, StringComparison.Ordinal) && s.Status != WorkflowStepStatuses.Passed);
                        if (!shouldPause)
                        {
                            return s;
                        }

                        pausedStepId ??= s.StepId;
                        var updatedAttempts = s.Attempts.Select(a =>
                            a.Status == WorkflowAttemptStatuses.Running
                                ? a with
                                {
                                    Status = WorkflowAttemptStatuses.Failed,
                                    ErrorMessage = a.ErrorMessage ?? "宿主机重启或运行中断",
                                    CompletedAtUtc = now
                                }
                                : a).ToList();

                        return s with
                        {
                            Status = WorkflowStepStatuses.PausedForHuman,
                            LastFeedback = recoveryMessage,
                            Attempts = updatedAttempts,
                            CompletedAtUtc = now
                        };
                    }).ToList();

                    return r with
                    {
                        Status = WorkflowRunStatuses.PausedForHuman,
                        CurrentStepId = pausedStepId ?? r.CurrentStepId,
                        BlockedReason = recoveryMessage,
                        Steps = updatedSteps,
                        UpdatedAtUtc = now
                    };
                }, cancellationToken).ConfigureAwait(false);

                recoveredCount++;
                PublishWorkflowUpdated(updated);
            }
            finally
            {
                gate.Release();
            }
        }

        _recovered = true;
        return recoveredCount;
    }

    public async Task<(WorkflowRun? Run, bool TimedOut, bool StepNotFound)> WaitForRunAsync(
        string runId,
        TimeSpan timeout,
        string? waitForStepId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(runId))
        {
            throw new ArgumentException("runId 不能为空。", nameof(runId));
        }

        await EnsureRecoveredAsync(cancellationToken).ConfigureAwait(false);
        var normalizedRunId = runId.Trim();
        var normalizedStepId = string.IsNullOrWhiteSpace(waitForStepId) ? null : waitForStepId.Trim();
        var deadline = DateTimeOffset.UtcNow + timeout;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var signal = _runSignals.GetOrAdd(normalizedRunId, static _ => new RunSignal());
            var observedVersion = signal.Version;

            var run = await _store.GetAsync(normalizedRunId, cancellationToken).ConfigureAwait(false);
            if (run is null)
            {
                return (null, false, false);
            }

            if (IsWaitConditionMet(run, normalizedStepId, out var stepNotFound))
            {
                return (run, false, stepNotFound);
            }

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                return (run, true, false);
            }

            var slice = remaining < TimeSpan.FromMilliseconds(500) ? remaining : TimeSpan.FromMilliseconds(500);
            await signal.WaitAsync(observedVersion, slice, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task EnsureRecoveredAsync(CancellationToken cancellationToken)
    {
        if (_recovered)
        {
            return;
        }

        await _recoveryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_recovered)
            {
                return;
            }

            await RecoverInterruptedRunsAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _recoveryGate.Release();
        }
    }

    internal static bool IsWaitConditionMet(WorkflowRun run, string? waitForStepId, out bool stepNotFound)
    {
        stepNotFound = false;
        if (!string.IsNullOrWhiteSpace(waitForStepId))
        {
            var targetStep = run.Steps.FirstOrDefault(s => string.Equals(s.StepId, waitForStepId, StringComparison.Ordinal));
            if (targetStep is null)
            {
                stepNotFound = true;
                return true;
            }

            if (targetStep.Status is WorkflowStepStatuses.Passed
                or WorkflowStepStatuses.Failed
                or WorkflowStepStatuses.WaitingApproval
                or WorkflowStepStatuses.PausedForHuman
                or WorkflowStepStatuses.Cancelled
                or WorkflowStepStatuses.Skipped)
            {
                return true;
            }
        }

        return run.Status is WorkflowRunStatuses.Completed
            or WorkflowRunStatuses.Failed
            or WorkflowRunStatuses.Cancelled
            or WorkflowRunStatuses.PausedForHuman;
    }

    public async Task<WorkflowRun> CreateRunAsync(
        WorkflowCreateRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Objective))
        {
            throw new ArgumentException("objective 不能为空。", nameof(request.Objective));
        }

        var definition = WorkflowCatalog.FindById(request.WorkflowId)
            ?? throw new KeyNotFoundException($"未找到工作流模板：{request.WorkflowId}");
        WorkflowCatalog.ValidateDefinition(definition);
        var normalizedStepModels = NormalizeAndValidateStepModels(definition, request.StepModels);

        if (!string.IsNullOrWhiteSpace(request.RequestId))
        {
            var existingRuns = await _store.ListAsync(request.WorkspaceId, null, cancellationToken).ConfigureAwait(false);
            var replay = existingRuns.FirstOrDefault(r => r.RequestReceipts.ContainsKey($"create:{request.RequestId.Trim()}"));
            if (replay is not null)
            {
                return replay;
            }
        }

        var now = DateTimeOffset.UtcNow;
        var runId = "wf-" + Guid.NewGuid().ToString("N")[..12];
        var steps = definition.Steps.Select(def =>
        {
            string? initialModel = null;
            if (normalizedStepModels is not null && IsLlmStepType(def.StepType))
            {
                if (!normalizedStepModels.TryGetValue(def.StepId, out initialModel))
                {
                    normalizedStepModels.TryGetValue(def.StepType, out initialModel);
                }
            }

            return new StepNode
            {
                StepId = def.StepId,
                Title = def.Title,
                StepType = def.StepType,
                DependsOn = [.. def.DependsOn],
                CapabilityIntent = def.CapabilityIntent,
                IsolationMode = def.IsolationMode,
                MaxRetries = def.MaxRetries,
                AllowFanOut = def.AllowFanOut,
                RolePresetId = def.RolePresetId,
                Description = def.Description,
                GateSpec = def.GateSpec,
                AssignedModel = initialModel,
                Status = def.DependsOn.Count == 0 ? WorkflowStepStatuses.Ready : WorkflowStepStatuses.Pending
            };
        }).ToList();

        var receipts = new Dictionary<string, WorkflowRequestReceipt>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(request.RequestId))
        {
            var reqId = request.RequestId.Trim();
            receipts[$"create:{reqId}"] = new WorkflowRequestReceipt(reqId, "create", null, null, null, now);
        }

        var projectPath = Path.GetFullPath(request.ProjectPath);
        var baselineDirtyHashes = await _worktrees.CaptureDirtyBaselineAsync(projectPath, cancellationToken).ConfigureAwait(false);

        var run = new WorkflowRun
        {
            SchemaVersion = 1,
            RunId = runId,
            WorkflowId = definition.WorkflowId,
            WorkflowName = definition.Name,
            WorkspaceId = request.WorkspaceId,
            ProjectPath = projectPath,
            SeatId = string.IsNullOrWhiteSpace(request.SeatId) ? null : request.SeatId.Trim(),
            Model = string.IsNullOrWhiteSpace(request.Model) ? null : request.Model.Trim(),
            StepModels = normalizedStepModels,
            Objective = request.Objective.Trim(),
            Status = WorkflowRunStatuses.Pending,
            CurrentStepId = steps.FirstOrDefault()?.StepId,
            AutoMerge = request.AutoMerge,
            TargetFiles = request.TargetFiles?.Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f.Trim()).ToList() ?? [],
            CustomGateChecks = request.GateChecks?.ToList() ?? [],
            BaselineDirtyHashes = baselineDirtyHashes.Count > 0 ? baselineDirtyHashes : null,
            Steps = steps,
            RequestReceipts = receipts,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        await _store.SaveAsync(run, cancellationToken).ConfigureAwait(false);
        PublishWorkflowUpdated(run);

        if (request.AutoStart)
        {
            return await StartRunAsync(runId, cancellationToken).ConfigureAwait(false);
        }

        return run;
    }

    private static bool IsLlmStepType(string stepType) =>
        stepType is WorkflowStepTypes.Plan
            or WorkflowStepTypes.Explore
            or WorkflowStepTypes.Execute
            or WorkflowStepTypes.Review;

    private static bool IsDeterministicStepType(string stepType) =>
        stepType is WorkflowStepTypes.Gate
            or WorkflowStepTypes.Approve
            or WorkflowStepTypes.Merge;

    private static IReadOnlyDictionary<string, string>? NormalizeAndValidateStepModels(
        WorkflowDefinition definition,
        IReadOnlyDictionary<string, string>? stepModels)
    {
        if (stepModels is null)
        {
            return null;
        }

        var normalized = new Dictionary<string, string>(StringComparer.Ordinal);
        var stepById = definition.Steps.ToDictionary(s => s.StepId, StringComparer.Ordinal);

        foreach (var (rawKey, rawValue) in stepModels)
        {
            if (string.IsNullOrWhiteSpace(rawKey))
            {
                throw new ArgumentException("stepModels 的键不能为空或空白字符串。", nameof(stepModels));
            }

            if (string.IsNullOrWhiteSpace(rawValue))
            {
                throw new ArgumentException($"stepModels['{rawKey.Trim()}'] 的模型值不能为空或空白字符串。", nameof(stepModels));
            }

            var key = rawKey.Trim();
            var value = rawValue.Trim();

            if (stepById.TryGetValue(key, out var matchedStep))
            {
                if (!IsLlmStepType(matchedStep.StepType))
                {
                    throw new ArgumentException(
                        $"stepModels 不支持为确定性非 LLM 步骤 '{key}'（类型：{matchedStep.StepType}）配置模型覆盖。",
                        nameof(stepModels));
                }
            }
            else if (IsDeterministicStepType(key.ToLowerInvariant()))
            {
                throw new ArgumentException(
                    $"stepModels 不支持为确定性非 LLM 步骤类型 '{key}' 配置模型覆盖。",
                    nameof(stepModels));
            }
            else if (!IsLlmStepType(key))
            {
                throw new ArgumentException(
                    $"stepModels 包含未知的步骤或步骤类型 '{key}'（仅允许当前工作流的 LLM 步骤 ID 或 plan/explore/execute/review）。",
                    nameof(stepModels));
            }

            if (!normalized.TryAdd(key, value))
            {
                throw new ArgumentException($"stepModels 包含重复的步骤键 '{key}'。", nameof(stepModels));
            }
        }

        return normalized.Count > 0 ? normalized : null;
    }

    public async Task<WorkflowRun> StartRunAsync(string runId, CancellationToken cancellationToken = default)
    {
        await EnsureRecoveredAsync(cancellationToken).ConfigureAwait(false);
        var gate = _runGates.GetOrAdd(runId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _activeRunTokens[runId] = runCts;
        try
        {
            var run = await _store.GetAsync(runId, runCts.Token).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"工作流运行实例不存在：{runId}");

            if (run.Status is WorkflowRunStatuses.Completed or WorkflowRunStatuses.Cancelled)
            {
                return run;
            }

            if (run.Status == WorkflowRunStatuses.PausedForHuman)
            {
                return run;
            }

            run = await _store.MutateSyncAsync(runId, r => r with
            {
                Status = WorkflowRunStatuses.Running,
                BlockedReason = null,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            }, runCts.Token).ConfigureAwait(false);
            PublishWorkflowUpdated(run);

            return await AdvanceLoopAsync(runId, runCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _activeRunTokens.TryRemove(runId, out _);
            gate.Release();
        }
    }

    public async Task<WorkflowRun> RetryStepAsync(
        string runId,
        string stepId,
        bool confirmed,
        string requestId,
        string? model = null,
        CancellationToken cancellationToken = default)
    {
        if (!confirmed)
        {
            throw new ArgumentException("单步重试需要显式确认 confirmed: true。", nameof(confirmed));
        }

        if (string.IsNullOrWhiteSpace(requestId))
        {
            throw new ArgumentException("requestId 不能为空。", nameof(requestId));
        }

        var normalizedReqId = requestId.Trim();
        var normalizedModel = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
        var receiptKey = $"retry:{stepId}:{normalizedReqId}";

        await EnsureRecoveredAsync(cancellationToken).ConfigureAwait(false);
        var gate = _runGates.GetOrAdd(runId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _activeRunTokens[runId] = runCts;
        try
        {
            var run = await _store.GetAsync(runId, runCts.Token).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"工作流运行实例不存在：{runId}");
            var step = FindStepOrThrow(run, stepId);

            // Idempotent replay check against RequestReceipts & StepCheckpoint
            if (run.RequestReceipts.TryGetValue(receiptKey, out var priorReceipt))
            {
                if (normalizedModel is not null && !string.Equals(normalizedModel, priorReceipt.Model, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("同一重试请求标识不能更换模型。");
                }

                return run;
            }

            if (step.LatestCheckpoint is { } existingCp
                && string.Equals(existingCp.IdempotencyKey, normalizedReqId, StringComparison.Ordinal))
            {
                if (normalizedModel is not null && !string.Equals(normalizedModel, existingCp.InputSnapshot.Model, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("同一重试请求标识不能更换模型。");
                }

                return run;
            }

            if (run.Status == WorkflowRunStatuses.Cancelled)
            {
                throw new InvalidOperationException("工作流已取消，不能重试步骤。");
            }

            if (step.Status == WorkflowStepStatuses.Running)
            {
                throw new InvalidOperationException($"步骤 {stepId} 正在执行中。");
            }

            if (step.Status is not (WorkflowStepStatuses.Failed or WorkflowStepStatuses.PausedForHuman))
            {
                throw new InvalidOperationException($"仅 Failed 或 PausedForHuman 状态的步骤允许手动重试（当前状态：{step.Status}）。");
            }

            // Record receipt & prepare step for retry from its checkpoint snapshot
            var now = DateTimeOffset.UtcNow;
            var retryModel = normalizedModel ?? step.LatestCheckpoint?.InputSnapshot.Model ?? step.AssignedModel;
            run = await _store.MutateSyncAsync(runId, r =>
            {
                var target = FindStepOrThrow(r, stepId);
                var updatedReceipts = new Dictionary<string, WorkflowRequestReceipt>(r.RequestReceipts, StringComparer.Ordinal)
                {
                    [receiptKey] = new WorkflowRequestReceipt(normalizedReqId, "retry", stepId, retryModel, null, now)
                };
                var updatedSteps = r.Steps.Select(s =>
                {
                    if (!string.Equals(s.StepId, stepId, StringComparison.Ordinal))
                    {
                        return s;
                    }

                    return s with
                    {
                        Status = WorkflowStepStatuses.Ready,
                        AssignedModel = retryModel,
                        ReviewRejectionCount = s.StepType == WorkflowStepTypes.Review ? 0 : s.ReviewRejectionCount
                    };
                }).ToList();

                return r with
                {
                    Status = WorkflowRunStatuses.Running,
                    BlockedReason = null,
                    CurrentStepId = stepId,
                    Steps = updatedSteps,
                    RequestReceipts = updatedReceipts,
                    UpdatedAtUtc = now
                };
            }, runCts.Token).ConfigureAwait(false);

            run = await ExecuteSingleStepAsync(run, stepId, normalizedReqId, "manual_retry", retryModel, runCts.Token).ConfigureAwait(false);

            if (run.Status == WorkflowRunStatuses.Running)
            {
                run = await AdvanceLoopAsync(runId, runCts.Token).ConfigureAwait(false);
            }

            return run;
        }
        finally
        {
            _activeRunTokens.TryRemove(runId, out _);
            gate.Release();
        }
    }

    public async Task<WorkflowRun> ApproveStepAsync(
        string runId,
        string stepId,
        bool approved,
        string? feedback,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(requestId))
        {
            throw new ArgumentException("requestId 不能为空。", nameof(requestId));
        }

        var normalizedReqId = requestId.Trim();
        var normalizedFeedback = string.IsNullOrWhiteSpace(feedback) ? null : feedback.Trim();
        var receiptKey = $"approve:{stepId}:{normalizedReqId}";

        await EnsureRecoveredAsync(cancellationToken).ConfigureAwait(false);
        var gate = _runGates.GetOrAdd(runId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var run = await _store.GetAsync(runId, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"工作流运行实例不存在：{runId}");
            var step = FindStepOrThrow(run, stepId);

            if (run.RequestReceipts.TryGetValue(receiptKey, out var prior))
            {
                if (prior.Approved != approved)
                {
                    throw new InvalidOperationException("同一审批请求标识不能提交不同的审批结论。");
                }

                return run;
            }

            if (run.Status == WorkflowRunStatuses.Cancelled)
            {
                throw new InvalidOperationException("工作流已取消，无法审批。");
            }

            if (step.StepType != WorkflowStepTypes.Approve
                && step.Status is not (WorkflowStepStatuses.WaitingApproval or WorkflowStepStatuses.PausedForHuman))
            {
                throw new InvalidOperationException($"步骤 {stepId} 当前不处于等待人工审批状态（当前：{step.Status}）。");
            }

            if (step.Status is not (WorkflowStepStatuses.WaitingApproval or WorkflowStepStatuses.PausedForHuman or WorkflowStepStatuses.Ready))
            {
                throw new InvalidOperationException($"步骤 {stepId} 当前状态 {step.Status} 不可执行审批。");
            }

            var now = DateTimeOffset.UtcNow;
            var attemptId = "att-" + Guid.NewGuid().ToString("N")[..10];
            var inputSnapshot = BuildInputSnapshot(run, step, overrideModel: step.AssignedModel);
            var checkpoint = new StepCheckpoint
            {
                CheckpointId = "cp-" + Guid.NewGuid().ToString("N")[..10],
                StepId = stepId,
                AttemptId = attemptId,
                IdempotencyKey = normalizedReqId,
                InputSnapshot = inputSnapshot,
                ApprovalStatus = approved ? "approved" : "rejected",
                ApprovalFeedback = normalizedFeedback,
                Sha256 = WorkflowWorktreeManager.ComputeTextSha256($"{stepId}:{approved}:{normalizedFeedback}:{normalizedReqId}"),
                CreatedAtUtc = now
            };
            var attempt = new StepAttempt
            {
                AttemptId = attemptId,
                AttemptNumber = step.Attempts.Count + 1,
                StepId = stepId,
                SeatId = step.AssignedSeatId ?? run.SeatId,
                RequestId = normalizedReqId,
                TriggerKind = "approval_resume",
                Status = approved ? WorkflowAttemptStatuses.Completed : WorkflowAttemptStatuses.Rejected,
                Summary = approved
                    ? (normalizedFeedback ?? "人工审批通过")
                    : (normalizedFeedback ?? "人工审批驳回"),
                ErrorMessage = approved ? null : (normalizedFeedback ?? "人工审批未通过"),
                Checkpoint = checkpoint,
                StartedAtUtc = now,
                CompletedAtUtc = now
            };

            run = await _store.MutateSyncAsync(runId, r =>
            {
                var updatedReceipts = new Dictionary<string, WorkflowRequestReceipt>(r.RequestReceipts, StringComparer.Ordinal)
                {
                    [receiptKey] = new WorkflowRequestReceipt(normalizedReqId, "approve", stepId, null, approved, now)
                };
                var updatedSteps = r.Steps.Select(s =>
                {
                    if (!string.Equals(s.StepId, stepId, StringComparison.Ordinal))
                    {
                        return s;
                    }

                    return s with
                    {
                        Status = approved ? WorkflowStepStatuses.Passed : WorkflowStepStatuses.PausedForHuman,
                        LastFeedback = normalizedFeedback ?? s.LastFeedback,
                        ActiveAttemptId = attemptId,
                        LatestCheckpoint = checkpoint,
                        Attempts = [.. s.Attempts, attempt],
                        StartedAtUtc = s.StartedAtUtc ?? now,
                        CompletedAtUtc = now
                    };
                }).ToList();

                return r with
                {
                    Status = approved ? WorkflowRunStatuses.Running : WorkflowRunStatuses.PausedForHuman,
                    BlockedReason = approved ? null : (normalizedFeedback ?? "人工审批未通过"),
                    Steps = updatedSteps,
                    RequestReceipts = updatedReceipts,
                    UpdatedAtUtc = now
                };
            }, cancellationToken).ConfigureAwait(false);

            PublishWorkflowUpdated(run);
            if (approved)
            {
                return await AdvanceLoopAsync(runId, cancellationToken).ConfigureAwait(false);
            }

            return run;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<WorkflowRun> MergeStepAsync(
        string runId,
        string stepId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(requestId))
        {
            throw new ArgumentException("requestId 不能为空。", nameof(requestId));
        }

        var normalizedReqId = requestId.Trim();
        var receiptKey = $"merge:{stepId}:{normalizedReqId}";

        await EnsureRecoveredAsync(cancellationToken).ConfigureAwait(false);
        var gate = _runGates.GetOrAdd(runId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var run = await _store.GetAsync(runId, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"工作流运行实例不存在：{runId}");
            var step = FindStepOrThrow(run, stepId);

            if (run.RequestReceipts.ContainsKey(receiptKey))
            {
                return run;
            }

            if (step.StepType != WorkflowStepTypes.Merge)
            {
                throw new ArgumentException($"步骤 {stepId} 不是 merge 类型步骤。");
            }

            if (run.Status == WorkflowRunStatuses.Cancelled)
            {
                throw new InvalidOperationException("工作流已取消，无法合入。");
            }

            if (!AreDependenciesPassed(run, step))
            {
                throw new InvalidOperationException($"步骤 {stepId} 的前置依赖尚未全部通过，禁止合入。");
            }

            if (step.Status == WorkflowStepStatuses.Passed)
            {
                throw new InvalidOperationException($"步骤 {stepId} 已完成合入。");
            }

            return await ExecuteMergeCoreAsync(run, step, normalizedReqId, receiptKey, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<WorkflowRun> CancelRunAsync(
        string runId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureRecoveredAsync(cancellationToken).ConfigureAwait(false);
        if (_activeRunTokens.TryGetValue(runId, out var runningCts))
        {
            try { runningCts.Cancel(); } catch { }
        }

        var gate = _runGates.GetOrAdd(runId, static _ => new SemaphoreSlim(1, 1));
        var gateAcquired = false;
        using (var gateTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            gateTimeoutCts.CancelAfter(TimeSpan.FromMilliseconds(2000));
            try
            {
                await gate.WaitAsync(gateTimeoutCts.Token).ConfigureAwait(false);
                gateAcquired = true;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (_activeRunTokens.TryGetValue(runId, out var stuckCts))
                {
                    try { stuckCts.Cancel(); } catch { }
                }
            }
        }

        try
        {
            var run = await _store.GetAsync(runId, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"工作流运行实例不存在：{runId}");

            if (run.Status is WorkflowRunStatuses.Completed or WorkflowRunStatuses.Cancelled)
            {
                return run;
            }

            if (gateAcquired)
            {
                foreach (var step in run.Steps)
                {
                    await CleanupStepWorktreesAsync(run.ProjectPath, step, cancellationToken).ConfigureAwait(false);
                }
            }

            var now = DateTimeOffset.UtcNow;
            var cancelReason = string.IsNullOrWhiteSpace(reason) ? "用户已取消工作流" : reason.Trim();
            run = await _store.MutateSyncAsync(runId, r =>
            {
                if (r.Status is WorkflowRunStatuses.Completed or WorkflowRunStatuses.Cancelled)
                {
                    return r;
                }

                var updatedSteps = r.Steps.Select(s =>
                    s.Status is WorkflowStepStatuses.Passed or WorkflowStepStatuses.Cancelled or WorkflowStepStatuses.Skipped
                        ? s
                        : s with { Status = WorkflowStepStatuses.Cancelled, CompletedAtUtc = now }).ToList();
                return r with
                {
                    Status = WorkflowRunStatuses.Cancelled,
                    BlockedReason = cancelReason,
                    Steps = updatedSteps,
                    UpdatedAtUtc = now,
                    CompletedAtUtc = now
                };
            }, cancellationToken).ConfigureAwait(false);

            PublishWorkflowUpdated(run);
            return run;
        }
        finally
        {
            if (gateAcquired)
            {
                gate.Release();
            }
        }
    }

    /// <summary>
    /// 无损暂停并交还主对话接管：取消运行中的步骤 CTS 并等待最多 2000ms，
    /// 将工作流与运行中步骤状态平滑转为 PausedForHuman（不清理 Worktree、不丢弃检查点与进度），
    /// 并返回结构化交接包（已改文件、最近工具操作、上游总结、局部输出）。
    /// </summary>
    public async Task<WorkflowHandoffResult> HandoffRunAsync(
        string runId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureRecoveredAsync(cancellationToken).ConfigureAwait(false);
        if (_activeRunTokens.TryGetValue(runId, out var runningCts))
        {
            try { runningCts.Cancel(); } catch { }
        }

        var gate = _runGates.GetOrAdd(runId, static _ => new SemaphoreSlim(1, 1));
        var gateAcquired = false;
        using (var gateTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            gateTimeoutCts.CancelAfter(TimeSpan.FromMilliseconds(2000));
            try
            {
                await gate.WaitAsync(gateTimeoutCts.Token).ConfigureAwait(false);
                gateAcquired = true;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (_activeRunTokens.TryGetValue(runId, out var stuckCts))
                {
                    try { stuckCts.Cancel(); } catch { }
                }
            }
        }

        try
        {
            var run = await _store.GetAsync(runId, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"工作流运行实例不存在：{runId}");

            var handoffReason = string.IsNullOrWhiteSpace(reason) ? "已交还主对话接管" : reason.Trim();
            string? pausedStepId = null;

            if (run.Status is not (WorkflowRunStatuses.Completed or WorkflowRunStatuses.Cancelled))
            {
                var now = DateTimeOffset.UtcNow;
                run = await _store.MutateSyncAsync(runId, r =>
                {
                    if (r.Status is WorkflowRunStatuses.Completed or WorkflowRunStatuses.Cancelled)
                    {
                        return r;
                    }

                    string? detectedPausedStepId = null;
                    var updatedSteps = r.Steps.Select(s =>
                    {
                        if (s.Status != WorkflowStepStatuses.Running)
                        {
                            return s;
                        }

                        detectedPausedStepId ??= s.StepId;
                        var updatedAttempts = s.Attempts.Select(a =>
                            a.Status == WorkflowAttemptStatuses.Running
                                ? a with
                                {
                                    Status = WorkflowAttemptStatuses.Cancelled,
                                    ErrorMessage = a.ErrorMessage ?? handoffReason,
                                    CompletedAtUtc = now
                                }
                                : a).ToList();

                        return s with
                        {
                            Status = WorkflowStepStatuses.PausedForHuman,
                            LastFeedback = handoffReason,
                            CurrentAction = handoffReason,
                            Attempts = updatedAttempts,
                            CompletedAtUtc = now
                        };
                    }).ToList();

                    pausedStepId = detectedPausedStepId ?? r.CurrentStepId;
                    return r with
                    {
                        Status = WorkflowRunStatuses.PausedForHuman,
                        CurrentStepId = pausedStepId,
                        BlockedReason = handoffReason,
                        Steps = updatedSteps,
                        UpdatedAtUtc = now
                    };
                }, cancellationToken).ConfigureAwait(false);

                PublishWorkflowUpdated(run);
            }
            else
            {
                pausedStepId = run.CurrentStepId;
            }

            var pausedStep = !string.IsNullOrWhiteSpace(pausedStepId)
                ? run.Steps.FirstOrDefault(s => string.Equals(s.StepId, pausedStepId, StringComparison.Ordinal))
                : run.Steps.FirstOrDefault(s => s.Status == WorkflowStepStatuses.PausedForHuman);
            pausedStepId ??= pausedStep?.StepId;

            var modifiedFiles = new List<string>();
            var seenModified = new HashSet<string>(PathComparer);
            void AddModified(IEnumerable<string>? paths)
            {
                if (paths is null) return;
                foreach (var p in paths)
                {
                    if (!string.IsNullOrWhiteSpace(p) && seenModified.Add(p))
                    {
                        modifiedFiles.Add(p);
                    }
                }
            }

            AddModified(pausedStep?.ModifiedFiles);
            AddModified(pausedStep?.LatestCheckpoint?.ChangedFiles.Select(cf => cf.Path));
            foreach (var s in run.Steps)
            {
                if (string.Equals(s.StepId, pausedStep?.StepId, StringComparison.Ordinal))
                {
                    continue;
                }

                AddModified(s.ModifiedFiles);
                AddModified(s.LatestCheckpoint?.ChangedFiles.Select(cf => cf.Path));
            }

            var recentOps = pausedStep?.RecentOperations?.ToList() ?? [];
            var upstreamSummaries = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var s in run.Steps)
            {
                if (s.Status == WorkflowStepStatuses.Passed)
                {
                    var summary = s.Attempts.LastOrDefault()?.Summary
                        ?? s.LatestCheckpoint?.ReviewFeedback
                        ?? s.LatestCheckpoint?.Artifacts.FirstOrDefault(a => string.Equals(a.Kind, "step-output", StringComparison.Ordinal))?.Summary;
                    if (!string.IsNullOrWhiteSpace(summary))
                    {
                        upstreamSummaries[s.StepId] = summary;
                    }
                }
            }

            var partialOutput = pausedStep?.Attempts.LastOrDefault()?.Summary
                ?? pausedStep?.LatestCheckpoint?.Artifacts.FirstOrDefault(a => string.Equals(a.Kind, "step-output", StringComparison.Ordinal))?.Summary
                ?? pausedStep?.CurrentAction;

            return new WorkflowHandoffResult(
                Run: run,
                PausedStepId: pausedStepId,
                ModifiedFiles: modifiedFiles,
                RecentOperations: recentOps,
                UpstreamSummaries: upstreamSummaries,
                PartialOutput: partialOutput);
        }
        finally
        {
            if (gateAcquired)
            {
                gate.Release();
            }
        }
    }

    public async Task<WorkflowStepDiffResult> GetStepDiffAsync(
        string runId,
        string stepId,
        CancellationToken cancellationToken = default)
    {
        var run = await _store.GetAsync(runId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"工作流运行实例不存在：{runId}");
        var step = FindStepOrThrow(run, stepId);

        // Prefer live worktree diff on this step or its upstream GitWorktree execute step if worktree still exists
        var sourceStep = ResolveDiffSourceStep(run, step);
        if (sourceStep.FanOutBranches.Count > 0)
        {
            var liveBranches = sourceStep.FanOutBranches
                .Where(b => !string.IsNullOrWhiteSpace(b.WorktreePath) && Directory.Exists(b.WorktreePath))
                .ToList();
            if (liveBranches.Count > 0)
            {
                var combinedDiff = new StringBuilder();
                var combinedFiles = new List<WorkflowChangedFile>();
                foreach (var branch in liveBranches)
                {
                    var branchDiff = await _worktrees.GetDiffAsync(
                        branch.WorktreePath!,
                        branch.WorktreeBaseCommit,
                        isGitRepository: true,
                        cancellationToken).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(branchDiff.DiffText))
                    {
                        combinedDiff.AppendLine($"# Branch: {branch.BranchId} ({branch.WorktreeBranch})");
                        combinedDiff.AppendLine(branchDiff.DiffText);
                    }
                    combinedFiles.AddRange(branchDiff.ChangedFiles);
                }

                return new WorkflowStepDiffResult(
                    combinedDiff.ToString(),
                    combinedFiles,
                    sourceStep.StepId,
                    liveBranches[0].WorktreePath,
                    IsGitRepository: true);
            }
        }

        if (!string.IsNullOrWhiteSpace(sourceStep.WorktreePath) && Directory.Exists(sourceStep.WorktreePath))
        {
            var liveDiff = await _worktrees.GetDiffAsync(
                sourceStep.WorktreePath,
                sourceStep.WorktreeBaseCommit,
                isGitRepository: true,
                cancellationToken).ConfigureAwait(false);
            return new WorkflowStepDiffResult(
                liveDiff.DiffText,
                liveDiff.ChangedFiles,
                sourceStep.StepId,
                sourceStep.WorktreePath,
                liveDiff.IsGitRepository,
                liveDiff.DegradedMessage);
        }

        if (step.LatestCheckpoint is { } stepCp && (stepCp.DiffText is not null || stepCp.ChangedFiles.Count > 0))
        {
            return new WorkflowStepDiffResult(
                stepCp.DiffText ?? string.Empty,
                stepCp.ChangedFiles,
                step.StepId,
                sourceStep.WorktreePath,
                string.IsNullOrWhiteSpace(sourceStep.WorktreeDegradedReason),
                sourceStep.WorktreeDegradedReason);
        }

        if (sourceStep.LatestCheckpoint is { } srcCp && (srcCp.DiffText is not null || srcCp.ChangedFiles.Count > 0))
        {
            return new WorkflowStepDiffResult(
                srcCp.DiffText ?? string.Empty,
                srcCp.ChangedFiles,
                sourceStep.StepId,
                sourceStep.WorktreePath,
                string.IsNullOrWhiteSpace(sourceStep.WorktreeDegradedReason),
                sourceStep.WorktreeDegradedReason);
        }

        var probe = await _worktrees.ProbeGitAsync(run.ProjectPath, cancellationToken).ConfigureAwait(false);
        if (!probe.IsGitRepository)
        {
            return new WorkflowStepDiffResult(
                string.Empty,
                [],
                step.StepId,
                null,
                IsGitRepository: false,
                DegradedMessage: probe.DegradedMessage);
        }

        var workspaceDiff = await _worktrees.GetDiffAsync(run.ProjectPath, probe.HeadSha, true, cancellationToken).ConfigureAwait(false);
        return new WorkflowStepDiffResult(
            workspaceDiff.DiffText,
            workspaceDiff.ChangedFiles,
            step.StepId,
            run.ProjectPath,
            workspaceDiff.IsGitRepository,
            workspaceDiff.DegradedMessage);
    }

    private async Task<WorkflowRun> AdvanceLoopAsync(string runId, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var run = await _store.GetAsync(runId, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"工作流运行实例不存在：{runId}");

            if (run.Status is not WorkflowRunStatuses.Running)
            {
                return run;
            }

            // Promote any Pending steps whose dependencies have all Passed
            run = await PromoteReadyStepsAsync(run, cancellationToken).ConfigureAwait(false);

            var nextStep = run.Steps.FirstOrDefault(s => s.Status == WorkflowStepStatuses.Ready);
            if (nextStep is null)
            {
                // If any step is WaitingApproval or PausedForHuman, pause the run
                var pausedStep = run.Steps.FirstOrDefault(s =>
                    s.Status is WorkflowStepStatuses.WaitingApproval or WorkflowStepStatuses.PausedForHuman);
                if (pausedStep is not null)
                {
                    run = await _store.MutateSyncAsync(runId, r => r with
                    {
                        Status = WorkflowRunStatuses.PausedForHuman,
                        CurrentStepId = pausedStep.StepId,
                        BlockedReason = r.BlockedReason ?? $"等待步骤 {pausedStep.Title} 人工处理",
                        UpdatedAtUtc = DateTimeOffset.UtcNow
                    }, cancellationToken).ConfigureAwait(false);
                    PublishWorkflowUpdated(run);
                    return run;
                }

                // If all steps are terminal Passed/Skipped, complete the run!
                if (run.Steps.All(s => s.Status is WorkflowStepStatuses.Passed or WorkflowStepStatuses.Skipped))
                {
                    var now = DateTimeOffset.UtcNow;
                    run = await _store.MutateSyncAsync(runId, r => r with
                    {
                        Status = WorkflowRunStatuses.Completed,
                        CurrentStepId = null,
                        BlockedReason = null,
                        UpdatedAtUtc = now,
                        CompletedAtUtc = now
                    }, cancellationToken).ConfigureAwait(false);
                    PublishWorkflowUpdated(run);
                    return run;
                }

                var failedStep = run.Steps.FirstOrDefault(s => s.Status == WorkflowStepStatuses.Failed);
                run = await _store.MutateSyncAsync(runId, r => r with
                {
                    Status = WorkflowRunStatuses.Failed,
                    CurrentStepId = failedStep?.StepId,
                    BlockedReason = r.BlockedReason ?? failedStep?.LatestCheckpoint?.InputSnapshot.Feedback ?? "工作流无法继续推进",
                    UpdatedAtUtc = DateTimeOffset.UtcNow
                }, cancellationToken).ConfigureAwait(false);
                PublishWorkflowUpdated(run);
                return run;
            }

            var attemptReqId = $"auto-{nextStep.StepId}-{nextStep.Attempts.Count + 1}-{Guid.NewGuid().ToString("N")[..6]}";
            run = await ExecuteSingleStepAsync(run, nextStep.StepId, attemptReqId, "auto", nextStep.AssignedModel, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<WorkflowRun> PromoteReadyStepsAsync(WorkflowRun run, CancellationToken cancellationToken)
    {
        var changed = false;
        var updatedSteps = new List<StepNode>(run.Steps.Count);
        foreach (var step in run.Steps)
        {
            if (step.Status == WorkflowStepStatuses.Pending && AreDependenciesPassed(run, step))
            {
                changed = true;
                updatedSteps.Add(step with { Status = WorkflowStepStatuses.Ready });
            }
            else
            {
                updatedSteps.Add(step);
            }
        }

        if (!changed)
        {
            return run;
        }

        return await _store.MutateSyncAsync(run.RunId, r => r with
        {
            Steps = updatedSteps,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<WorkflowRun> ExecuteSingleStepAsync(
        WorkflowRun run,
        string stepId,
        string requestId,
        string triggerKind,
        string? overrideModel,
        CancellationToken cancellationToken)
    {
        var step = FindStepOrThrow(run, stepId);

        if (step.StepType == WorkflowStepTypes.Approve)
        {
            var now = DateTimeOffset.UtcNow;
            var cp = new StepCheckpoint
            {
                CheckpointId = "cp-" + Guid.NewGuid().ToString("N")[..10],
                StepId = stepId,
                AttemptId = "att-wait",
                IdempotencyKey = requestId,
                InputSnapshot = BuildInputSnapshot(run, step, overrideModel),
                ApprovalStatus = "pending",
                CreatedAtUtc = now
            };
            run = await _store.MutateSyncAsync(run.RunId, r => r with
            {
                Status = WorkflowRunStatuses.PausedForHuman,
                CurrentStepId = stepId,
                BlockedReason = $"步骤「{step.Title}」等待人工拍板确认",
                Steps = r.Steps.Select(s => s.StepId == stepId
                    ? s with { Status = WorkflowStepStatuses.WaitingApproval, LatestCheckpoint = cp, StartedAtUtc = s.StartedAtUtc ?? now }
                    : s).ToList(),
                UpdatedAtUtc = now
            }, cancellationToken).ConfigureAwait(false);
            PublishWorkflowUpdated(run);
            return run;
        }

        if (step.StepType == WorkflowStepTypes.Merge)
        {
            if (!run.AutoMerge)
            {
                var now = DateTimeOffset.UtcNow;
                var cp = new StepCheckpoint
                {
                    CheckpointId = "cp-" + Guid.NewGuid().ToString("N")[..10],
                    StepId = stepId,
                    AttemptId = "att-wait-merge",
                    IdempotencyKey = requestId,
                    InputSnapshot = BuildInputSnapshot(run, step, overrideModel),
                    ApprovalStatus = "pending_merge",
                    CreatedAtUtc = now
                };
                run = await _store.MutateSyncAsync(run.RunId, r => r with
                {
                    Status = WorkflowRunStatuses.PausedForHuman,
                    CurrentStepId = stepId,
                    BlockedReason = "已通过 Gate 与 Review，等待受控合入（Merge）",
                    Steps = r.Steps.Select(s => s.StepId == stepId
                        ? s with { Status = WorkflowStepStatuses.WaitingApproval, LatestCheckpoint = cp, StartedAtUtc = s.StartedAtUtc ?? now }
                        : s).ToList(),
                    UpdatedAtUtc = now
                }, cancellationToken).ConfigureAwait(false);
                PublishWorkflowUpdated(run);
                return run;
            }

            return await ExecuteMergeCoreAsync(run, step, requestId, $"merge:{stepId}:{requestId}", cancellationToken).ConfigureAwait(false);
        }

        if (step.StepType == WorkflowStepTypes.Gate)
        {
            return await ExecuteDeterministicGateAsync(run, step, requestId, triggerKind, cancellationToken).ConfigureAwait(false);
        }

        return await ExecuteAgentOrActionStepAsync(run, step, requestId, triggerKind, overrideModel, cancellationToken).ConfigureAwait(false);
    }

    private async Task<WorkflowRun> ExecuteAgentOrActionStepAsync(
        WorkflowRun run,
        StepNode step,
        string requestId,
        string triggerKind,
        string? overrideModel,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var attemptId = "att-" + Guid.NewGuid().ToString("N")[..10];
        var seats = _seatProvider?.Invoke(run.WorkspaceId) ?? [];
        var probe = await _worktrees.ProbeGitAsync(run.ProjectPath, cancellationToken).ConfigureAwait(false);

        // Capability Pre-Routing
        var routing = RouteStepCapability(run, step, seats, probe.IsGitRepository);
        if (!routing.Allowed)
        {
            var blockedSnapshot = BuildInputSnapshot(run, step, overrideModel);
            var blockedCheckpoint = new StepCheckpoint
            {
                CheckpointId = "cp-" + Guid.NewGuid().ToString("N")[..10],
                StepId = step.StepId,
                AttemptId = attemptId,
                IdempotencyKey = requestId,
                InputSnapshot = blockedSnapshot,
                HttpLayer = new WorkbenchHttpLayerDto(null, "前置能力路由拦截"),
                StreamLayer = new WorkbenchStreamLayerDto("capability_routing_blocked", routing.Reason ?? "能力不匹配"),
                ContentLayer = new WorkbenchContentLayerDto(false, false, true, "未满足能力前置要求，未执行"),
                CreatedAtUtc = now
            };
            var blockedAttempt = new StepAttempt
            {
                AttemptId = attemptId,
                AttemptNumber = step.Attempts.Count + 1,
                StepId = step.StepId,
                RequestId = requestId,
                TriggerKind = triggerKind,
                Status = WorkflowAttemptStatuses.Failed,
                ErrorMessage = routing.Reason,
                HttpLayer = blockedCheckpoint.HttpLayer,
                StreamLayer = blockedCheckpoint.StreamLayer,
                ContentLayer = blockedCheckpoint.ContentLayer,
                Checkpoint = blockedCheckpoint,
                StartedAtUtc = now,
                CompletedAtUtc = now
            };

            run = await _store.MutateSyncAsync(run.RunId, r => r with
            {
                Status = WorkflowRunStatuses.PausedForHuman,
                CurrentStepId = step.StepId,
                BlockedReason = routing.Reason,
                Steps = r.Steps.Select(s => s.StepId == step.StepId
                    ? s with
                    {
                        Status = WorkflowStepStatuses.PausedForHuman,
                        ActiveAttemptId = attemptId,
                        LatestCheckpoint = blockedCheckpoint,
                        Attempts = [.. s.Attempts, blockedAttempt],
                        StartedAtUtc = s.StartedAtUtc ?? now,
                        CompletedAtUtc = now
                    }
                    : s).ToList(),
                UpdatedAtUtc = now
            }, cancellationToken).ConfigureAwait(false);
            PublishWorkflowUpdated(run);
            return run;
        }

        var selectedSeat = routing.SelectedSeat;
        var effectiveModel = overrideModel ?? step.AssignedModel ?? run.Model ?? selectedSeat?.Model;
        var assignedSeatId = selectedSeat?.SeatId ?? step.AssignedSeatId ?? run.SeatId;
        var initialAttempt = new StepAttempt
        {
            AttemptId = attemptId,
            AttemptNumber = step.Attempts.Count + 1,
            StepId = step.StepId,
            SeatId = assignedSeatId,
            Model = effectiveModel,
            RequestId = requestId,
            TriggerKind = triggerKind,
            Status = WorkflowAttemptStatuses.Running,
            StartedAtUtc = now
        };

        // Mark step as Running and persist initial StepAttempt immediately before execution
        run = await _store.MutateSyncAsync(run.RunId, r => r with
        {
            CurrentStepId = step.StepId,
            Steps = r.Steps.Select(s => s.StepId == step.StepId
                ? s with
                {
                    Status = WorkflowStepStatuses.Running,
                    AssignedSeatId = assignedSeatId,
                    ExecutionSessionId = null,
                    AssignedModel = effectiveModel,
                    ActiveAttemptId = attemptId,
                    Attempts = UpsertStepAttempt(s.Attempts, initialAttempt),
                    StartedAtUtc = s.StartedAtUtc ?? now,
                    LastActivityAtUtc = now,
                    CurrentAction = $"正在执行 {step.Title}",
                    LastToolCall = null,
                    ToolCallCount = 0,
                    RecentOperations = null,
                    ModifiedFiles = null
                }
                : s).ToList(),
            UpdatedAtUtc = now
        }, cancellationToken).ConfigureAwait(false);
        PublishWorkflowUpdated(run);
        step = FindStepOrThrow(run, step.StepId);

        // Acquire EditorExclusive mutex when required
        IEditorWriteLockLease? editorLease = null;
        if (string.Equals(step.IsolationMode, WorkflowIsolationModes.EditorExclusive, StringComparison.Ordinal))
        {
            editorLease = await _editorWriteMutex.TryAcquireAsync(
                run.ProjectPath,
                $"workflow.{run.RunId}.{step.StepId}",
                selectedSeat?.SeatId ?? run.RunId,
                cancellationToken).ConfigureAwait(false);
            if (editorLease is null)
            {
                return await RecordStepFailureAsync(
                    run,
                    step,
                    attemptId,
                    requestId,
                    triggerKind,
                    effectiveModel,
                    selectedSeat?.SeatId,
                    BuildInputSnapshot(run, step, effectiveModel),
                    "EditorExclusive 互斥锁正被其他操作占用，无法并发修改 Unity 工程。",
                    new WorkbenchHttpLayerDto(null, "本地锁竞争"),
                    new WorkbenchStreamLayerDto("editor_lock_busy", "EditorExclusive 写锁被占用"),
                    new WorkbenchContentLayerDto(false, false, true, "未获得写锁，未发起修改"),
                    pauseForHuman: true,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        try
        {
            // Check if this step should run 1-layer fan-out branches
            var fanOutSpecs = ExtractUpstreamFanOutTasks(run, step);
            if (fanOutSpecs.Count > 0)
            {
                return await ExecuteFanOutStepAsync(
                    run,
                    step,
                    attemptId,
                    requestId,
                    triggerKind,
                    effectiveModel,
                    selectedSeat,
                    fanOutSpecs,
                    cancellationToken).ConfigureAwait(false);
            }

            // Single branch execution (with optional GitWorktree isolation)
            var effectiveDir = run.ProjectPath;
            string? worktreePath = step.WorktreePath;
            string? worktreeBranch = step.WorktreeBranch;
            string? worktreeBaseCommit = step.WorktreeBaseCommit;
            string? worktreeDegradedReason = step.WorktreeDegradedReason;

            if (string.Equals(step.IsolationMode, WorkflowIsolationModes.GitWorktree, StringComparison.Ordinal))
            {
                if (!string.IsNullOrWhiteSpace(worktreePath) && Directory.Exists(worktreePath))
                {
                    effectiveDir = worktreePath;
                }
                else
                {
                    var alloc = await _worktrees.CreateWorktreeAsync(run.ProjectPath, run.RunId, step.StepId, null, cancellationToken).ConfigureAwait(false);
                    effectiveDir = alloc.EffectiveWorkingDirectory;
                    worktreePath = alloc.WorktreePath;
                    worktreeBranch = alloc.WorktreeBranch;
                    worktreeBaseCommit = alloc.BaseCommitSha;
                    worktreeDegradedReason = alloc.DegradedMessage;
                }
            }

            var inputSnapshot = BuildInputSnapshot(run, step, effectiveModel, effectiveDir);
            var execRequest = new WorkflowStepExecutionRequest
            {
                Run = run,
                Step = step,
                Attempt = new StepAttempt
                {
                    AttemptId = attemptId,
                    AttemptNumber = step.Attempts.Count + 1,
                    StepId = step.StepId,
                    SeatId = selectedSeat?.SeatId ?? run.SeatId,
                    Model = effectiveModel,
                    RequestId = requestId,
                    TriggerKind = triggerKind,
                    StartedAtUtc = now
                },
                EffectiveWorkingDirectory = effectiveDir,
                InputSnapshot = inputSnapshot,
                TargetSeat = selectedSeat,
                IsReadOnly = string.Equals(step.CapabilityIntent, WorkflowCapabilityIntents.ReadOnly, StringComparison.Ordinal),
                FanOutDepth = 0,
                PackedArtifacts = inputSnapshot.PackedArtifacts,
                ReportExecutionSessionAsync = (execSessionId, ct) => BindStepExecutionSessionAsync(run.RunId, step.StepId, attemptId, execSessionId, ct),
                ReportStepActivityAsync = (activity, ct) => ReportStepActivityAsync(run.RunId, step.StepId, attemptId, activity, ct)
            };

            WorkflowStepExecutionResult execResult;
            try
            {
                execResult = await _stepExecutor.ExecuteStepAsync(execRequest, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return await RecordStepFailureAsync(
                    run,
                    step,
                    attemptId,
                    requestId,
                    triggerKind,
                    effectiveModel,
                    selectedSeat?.SeatId,
                    inputSnapshot,
                    ex.Message,
                    new WorkbenchHttpLayerDto(null, "执行器异常"),
                    new WorkbenchStreamLayerDto("executor_exception", ex.GetType().Name),
                    new WorkbenchContentLayerDto(false, false, true, "步骤执行抛出异常"),
                    pauseForHuman: false,
                    cancellationToken,
                    worktreePath,
                    worktreeBranch,
                    worktreeBaseCommit,
                    worktreeDegradedReason).ConfigureAwait(false);
            }
            finally
            {
                if (editorLease is not null)
                {
                    await editorLease.DisposeAsync().ConfigureAwait(false);
                    editorLease = null;
                }
            }

            // Enforce strict 1-layer fan-out on plan/split step output
            if (execResult.FanOutTasks.Any(t => t.RequestedDepth > StrictMaxFanOutDepth))
            {
                return await RecordStepFailureAsync(
                    run,
                    step,
                    attemptId,
                    requestId,
                    triggerKind,
                    effectiveModel,
                    selectedSeat?.SeatId,
                    inputSnapshot,
                    $"工作流仅支持严格 {StrictMaxFanOutDepth} 层扇出（maxFanOutDepth={StrictMaxFanOutDepth}），禁止嵌套扇出。",
                    new WorkbenchHttpLayerDto(null, "扇出深度超限"),
                    new WorkbenchStreamLayerDto("fanout_depth_exceeded", "禁止嵌套扇出"),
                    new WorkbenchContentLayerDto(true, true, false, "拆分结果请求了超过 1 层的嵌套扇出"),
                    pauseForHuman: true,
                    cancellationToken).ConfigureAwait(false);
            }

            if (!execResult.Succeeded)
            {
                return await RecordStepFailureAsync(
                    run,
                    step,
                    attemptId,
                    requestId,
                    triggerKind,
                    effectiveModel,
                    selectedSeat?.SeatId,
                    inputSnapshot,
                    execResult.ErrorMessage ?? "步骤执行失败",
                    execResult.HttpLayer ?? new WorkbenchHttpLayerDto(null, "未记录 HTTP 状态"),
                    execResult.StreamLayer ?? new WorkbenchStreamLayerDto("execution_failed", "步骤执行失败"),
                    execResult.ContentLayer ?? new WorkbenchContentLayerDto(false, !string.IsNullOrWhiteSpace(execResult.OutputText), string.IsNullOrWhiteSpace(execResult.OutputText), execResult.ErrorMessage ?? "执行失败"),
                    pauseForHuman: execResult.StreamLayer?.Stage is "stream_error_before_output" or "stream_error" or "overload_before_output",
                    cancellationToken,
                    worktreePath,
                    worktreeBranch,
                    worktreeBaseCommit,
                    worktreeDegradedReason).ConfigureAwait(false);
            }

            // Capture diff/hashes after execute/plan/review (Tier 1: TargetFiles -> Tier 2: step-modified -> Tier 3: remaining non-baseline diff)
            var latestRunSnapshot = await _store.GetAsync(run.RunId, cancellationToken).ConfigureAwait(false) ?? run;
            var latestStepSnapshot = latestRunSnapshot.Steps.FirstOrDefault(s => string.Equals(s.StepId, step.StepId, StringComparison.Ordinal)) ?? step;
            var stepExplicitModifiedPaths = MergeUniquePaths(latestStepSnapshot.ModifiedFiles, execResult.ChangedPaths, effectiveDir, maxItems: 20);
            var prioritizedPaths = MergeUniquePaths(run.TargetFiles, stepExplicitModifiedPaths, effectiveDir, maxItems: 100);

            var diffText = string.Empty;
            var rawDiffFiles = new List<WorkflowChangedFile>();
            if (!string.IsNullOrWhiteSpace(worktreePath) && Directory.Exists(worktreePath))
            {
                var wtDiff = await _worktrees.GetDiffAsync(worktreePath, worktreeBaseCommit, true, cancellationToken, prioritizedPaths: prioritizedPaths).ConfigureAwait(false);
                diffText = wtDiff.DiffText;
                rawDiffFiles = wtDiff.ChangedFiles;
            }
            else if (step.StepType == WorkflowStepTypes.Execute)
            {
                var wsProbe = await _worktrees.ProbeGitAsync(effectiveDir, cancellationToken).ConfigureAwait(false);
                if (wsProbe.IsGitRepository)
                {
                    var wsDiff = await _worktrees.GetDiffAsync(effectiveDir, wsProbe.HeadSha, true, cancellationToken, prioritizedPaths: prioritizedPaths).ConfigureAwait(false);
                    diffText = wsDiff.DiffText;
                    var protectedPaths = BuildProtectedPathSet(effectiveDir, run.TargetFiles, stepExplicitModifiedPaths);
                    rawDiffFiles = FilterBaselineDirtyFiles(wsDiff.ChangedFiles, run.BaselineDirtyHashes, protectedPaths);
                }
            }

            var (changedFiles, fileHashes) = await AssembleOrderedChangedFilesAsync(
                effectiveDir,
                run.TargetFiles,
                stepExplicitModifiedPaths,
                rawDiffFiles,
                defaultTargetStatus: "M",
                cancellationToken).ConfigureAwait(false);

            var artifacts = execResult.Artifacts.ToList();
            if (execResult.FanOutTasks.Count > 0)
            {
                var fanOutJson = JsonSerializer.Serialize(execResult.FanOutTasks, WorkbenchJson.Options);
                artifacts.Add(new WorkflowArtifactEntry(
                    "fanout-plan",
                    $"workflow/{step.StepId}/fanout.json",
                    WorkflowWorktreeManager.ComputeTextSha256(fanOutJson),
                    Encoding.UTF8.GetByteCount(fanOutJson),
                    fanOutJson));
            }

            if (!string.IsNullOrWhiteSpace(execResult.OutputText))
            {
                artifacts.Add(new WorkflowArtifactEntry(
                    "step-output",
                    $"workflow/{step.StepId}/output.txt",
                    WorkflowWorktreeManager.ComputeTextSha256(execResult.OutputText),
                    Encoding.UTF8.GetByteCount(execResult.OutputText),
                    execResult.Summary ?? execResult.OutputText));
            }

            var completedAt = DateTimeOffset.UtcNow;
            var primarySha = !string.IsNullOrWhiteSpace(diffText)
                ? WorkflowWorktreeManager.ComputeTextSha256(diffText)
                : WorkflowWorktreeManager.ComputeTextSha256(execResult.Summary ?? execResult.OutputText ?? step.StepId);

            // Handle Review rejection logic
            if (step.StepType == WorkflowStepTypes.Review
                && string.Equals(execResult.ReviewDecision, "rejected", StringComparison.OrdinalIgnoreCase))
            {
                var feedback = !string.IsNullOrWhiteSpace(execResult.ReviewFeedback)
                    ? execResult.ReviewFeedback.Trim()
                    : (execResult.Summary ?? "审查未通过，请根据意见返工。");
                var nextRejectionCount = step.ReviewRejectionCount + 1;

                var rejectCheckpoint = new StepCheckpoint
                {
                    CheckpointId = "cp-" + Guid.NewGuid().ToString("N")[..10],
                    StepId = step.StepId,
                    AttemptId = attemptId,
                    IdempotencyKey = requestId,
                    InputSnapshot = inputSnapshot,
                    Artifacts = artifacts,
                    DiffText = diffText,
                    ChangedFiles = changedFiles,
                    Sha256 = primarySha,
                    FileHashes = fileHashes,
                    ReviewDecision = "rejected",
                    ReviewFeedback = feedback,
                    HttpLayer = execResult.HttpLayer ?? new WorkbenchHttpLayerDto(200, "HTTP 200 OK"),
                    StreamLayer = execResult.StreamLayer ?? new WorkbenchStreamLayerDto("completed", "正常完成"),
                    ContentLayer = execResult.ContentLayer ?? new WorkbenchContentLayerDto(true, true, false, "已生成审查结论（驳回）"),
                    CreatedAtUtc = completedAt
                };
                var rejectAttempt = new StepAttempt
                {
                    AttemptId = attemptId,
                    AttemptNumber = step.Attempts.Count + 1,
                    StepId = step.StepId,
                    SeatId = selectedSeat?.SeatId ?? run.SeatId,
                    Model = effectiveModel,
                    RequestId = requestId,
                    TriggerKind = triggerKind,
                    Status = WorkflowAttemptStatuses.Rejected,
                    Summary = execResult.Summary ?? feedback,
                    ErrorMessage = feedback,
                    HttpLayer = rejectCheckpoint.HttpLayer,
                    StreamLayer = rejectCheckpoint.StreamLayer,
                    ContentLayer = rejectCheckpoint.ContentLayer,
                    Checkpoint = rejectCheckpoint,
                    StartedAtUtc = now,
                    CompletedAtUtc = completedAt
                };

                var canAutoRework = nextRejectionCount <= step.MaxRetries;
                var upstreamExecute = FindUpstreamExecuteStep(run, step);
                var upstreamGate = FindUpstreamGateStep(run, step);

                run = await _store.MutateSyncAsync(run.RunId, r =>
                {
                    var updatedSteps = r.Steps.Select(s =>
                    {
                        if (string.Equals(s.StepId, step.StepId, StringComparison.Ordinal))
                        {
                            return s with
                            {
                                Status = canAutoRework ? WorkflowStepStatuses.Pending : WorkflowStepStatuses.PausedForHuman,
                                ReviewRejectionCount = nextRejectionCount,
                                LastFeedback = feedback,
                                ActiveAttemptId = attemptId,
                                LatestCheckpoint = rejectCheckpoint,
                                Attempts = UpsertStepAttempt(s.Attempts, rejectAttempt),
                                CompletedAtUtc = completedAt
                            };
                        }

                        if (canAutoRework && upstreamExecute is not null && string.Equals(s.StepId, upstreamExecute.StepId, StringComparison.Ordinal))
                        {
                            return s with
                            {
                                Status = WorkflowStepStatuses.Ready,
                                RetryCount = s.RetryCount + 1,
                                LastFeedback = $"Review 驳回返工意见（第 {nextRejectionCount} 次）：{feedback}"
                            };
                        }

                        if (canAutoRework && upstreamGate is not null && string.Equals(s.StepId, upstreamGate.StepId, StringComparison.Ordinal))
                        {
                            return s with { Status = WorkflowStepStatuses.Pending };
                        }

                        return s;
                    }).ToList();

                    return r with
                    {
                        Status = canAutoRework ? WorkflowRunStatuses.Running : WorkflowRunStatuses.PausedForHuman,
                        CurrentStepId = canAutoRework ? (upstreamExecute?.StepId ?? step.StepId) : step.StepId,
                        BlockedReason = canAutoRework
                            ? null
                            : $"Review 驳回次数已达上限（maxRetries={step.MaxRetries}）：{feedback}",
                        Steps = updatedSteps,
                        UpdatedAtUtc = completedAt
                    };
                }, cancellationToken).ConfigureAwait(false);

                PublishWorkflowUpdated(run);
                return run;
            }

            // Normal step completion (Passed)
            var checkpoint = new StepCheckpoint
            {
                CheckpointId = "cp-" + Guid.NewGuid().ToString("N")[..10],
                StepId = step.StepId,
                AttemptId = attemptId,
                IdempotencyKey = requestId,
                InputSnapshot = inputSnapshot,
                Artifacts = artifacts,
                DiffText = diffText,
                ChangedFiles = changedFiles,
                Sha256 = primarySha,
                FileHashes = fileHashes,
                ReviewDecision = step.StepType == WorkflowStepTypes.Review ? (execResult.ReviewDecision ?? "passed") : null,
                ReviewFeedback = step.StepType == WorkflowStepTypes.Review ? execResult.ReviewFeedback : null,
                HttpLayer = execResult.HttpLayer ?? new WorkbenchHttpLayerDto(200, "HTTP 200 OK"),
                StreamLayer = execResult.StreamLayer ?? new WorkbenchStreamLayerDto("completed", "正常完成"),
                ContentLayer = execResult.ContentLayer ?? new WorkbenchContentLayerDto(true, true, false, "已完成输出"),
                CreatedAtUtc = completedAt
            };
            var attempt = new StepAttempt
            {
                AttemptId = attemptId,
                AttemptNumber = step.Attempts.Count + 1,
                StepId = step.StepId,
                SeatId = selectedSeat?.SeatId ?? run.SeatId,
                Model = effectiveModel,
                RequestId = requestId,
                TriggerKind = triggerKind,
                Status = WorkflowAttemptStatuses.Completed,
                Summary = execResult.Summary ?? execResult.OutputText ?? "已完成",
                HttpLayer = checkpoint.HttpLayer,
                StreamLayer = checkpoint.StreamLayer,
                ContentLayer = checkpoint.ContentLayer,
                Checkpoint = checkpoint,
                StartedAtUtc = now,
                CompletedAtUtc = completedAt
            };

            run = await _store.MutateSyncAsync(run.RunId, r => r with
            {
                Steps = r.Steps.Select(s => string.Equals(s.StepId, step.StepId, StringComparison.Ordinal)
                    ? s with
                    {
                        Status = WorkflowStepStatuses.Passed,
                        AssignedSeatId = selectedSeat?.SeatId ?? s.AssignedSeatId,
                        AssignedModel = effectiveModel,
                        WorktreePath = worktreePath ?? s.WorktreePath,
                        WorktreeBranch = worktreeBranch ?? s.WorktreeBranch,
                        WorktreeBaseCommit = worktreeBaseCommit ?? s.WorktreeBaseCommit,
                        WorktreeDegradedReason = worktreeDegradedReason ?? s.WorktreeDegradedReason,
                        ActiveAttemptId = attemptId,
                        LatestCheckpoint = checkpoint,
                        Attempts = UpsertStepAttempt(s.Attempts, attempt),
                        CompletedAtUtc = completedAt,
                        LastActivityAtUtc = completedAt,
                        CurrentAction = null,
                        ModifiedFiles = stepExplicitModifiedPaths.Count > 0 ? stepExplicitModifiedPaths : s.ModifiedFiles
                    }
                    : s).ToList(),
                UpdatedAtUtc = completedAt
            }, cancellationToken).ConfigureAwait(false);

            PublishWorkflowUpdated(run);
            return run;
        }
        finally
        {
            if (editorLease is not null)
            {
                await editorLease.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<WorkflowRun> ExecuteFanOutStepAsync(
        WorkflowRun run,
        StepNode step,
        string attemptId,
        string requestId,
        string triggerKind,
        string? effectiveModel,
        WorkflowSeatCandidate? selectedSeat,
        IReadOnlyList<WorkflowFanOutTaskSpec> fanOutSpecs,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var inputSnapshot = BuildInputSnapshot(run, step, effectiveModel, run.ProjectPath);

        if (!step.AllowFanOut || fanOutSpecs.Any(f => f.RequestedDepth > StrictMaxFanOutDepth))
        {
            return await RecordStepFailureAsync(
                run,
                step,
                attemptId,
                requestId,
                triggerKind,
                effectiveModel,
                selectedSeat?.SeatId,
                inputSnapshot,
                $"工作流仅支持严格 {StrictMaxFanOutDepth} 层扇出（maxFanOutDepth={StrictMaxFanOutDepth}），禁止未授权或嵌套扇出。",
                new WorkbenchHttpLayerDto(null, "扇出约束拦截"),
                new WorkbenchStreamLayerDto("fanout_depth_exceeded", "禁止嵌套扇出"),
                new WorkbenchContentLayerDto(false, false, true, "扇出配置违反严格 1 层限制"),
                pauseForHuman: true,
                cancellationToken).ConfigureAwait(false);
        }

        // Allocate isolated worktrees for each 1-layer branch and execute in parallel
        var branchTasks = fanOutSpecs.Select(async (spec, index) =>
        {
            var alloc = string.Equals(step.IsolationMode, WorkflowIsolationModes.GitWorktree, StringComparison.Ordinal)
                ? await _worktrees.CreateWorktreeAsync(run.ProjectPath, run.RunId, step.StepId, spec.BranchId, cancellationToken).ConfigureAwait(false)
                : new WorktreeAllocationResult(false, true, run.ProjectPath, null, null, null, null);

            var branchState = new WorkflowFanOutBranch
            {
                BranchId = spec.BranchId,
                Title = spec.Title,
                Objective = spec.Objective,
                Depth = 1,
                Status = WorkflowStepStatuses.Running,
                WorktreePath = alloc.WorktreePath,
                WorktreeBranch = alloc.WorktreeBranch,
                WorktreeBaseCommit = alloc.BaseCommitSha,
                WorktreeDegradedReason = alloc.DegradedMessage
            };

            var branchSnapshot = inputSnapshot with
            {
                Objective = spec.Objective,
                EffectiveWorkingDirectory = alloc.EffectiveWorkingDirectory,
                TargetFiles = spec.TargetFiles?.ToList() ?? inputSnapshot.TargetFiles,
                FanOutDepth = 1
            };

            var req = new WorkflowStepExecutionRequest
            {
                Run = run,
                Step = step,
                Attempt = new StepAttempt
                {
                    AttemptId = $"{attemptId}-b{index + 1}",
                    AttemptNumber = step.Attempts.Count + 1,
                    StepId = step.StepId,
                    SeatId = selectedSeat?.SeatId ?? run.SeatId,
                    Model = effectiveModel,
                    RequestId = $"{requestId}:{spec.BranchId}",
                    TriggerKind = triggerKind,
                    StartedAtUtc = now
                },
                EffectiveWorkingDirectory = alloc.EffectiveWorkingDirectory,
                InputSnapshot = branchSnapshot,
                TargetSeat = selectedSeat,
                IsReadOnly = false,
                FanOutDepth = 1,
                FanOutBranch = branchState,
                ReportStepActivityAsync = (activity, ct) => ReportStepActivityAsync(run.RunId, step.StepId, attemptId, activity, ct)
            };

            WorkflowStepExecutionResult res;
            try
            {
                res = await _stepExecutor.ExecuteStepAsync(req, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return branchState with
                {
                    Status = WorkflowStepStatuses.Failed,
                    ErrorMessage = $"分支执行异常：{ex.Message}"
                };
            }

            if (res.FanOutTasks.Count > 0)
            {
                return branchState with
                {
                    Status = WorkflowStepStatuses.Failed,
                    ErrorMessage = $"分支 {spec.BranchId} 试图发起第 2 层嵌套扇出，已被严格 1 层扇出守卫拦截。"
                };
            }

            if (!res.Succeeded)
            {
                return branchState with
                {
                    Status = WorkflowStepStatuses.Failed,
                    Summary = res.Summary,
                    ErrorMessage = res.ErrorMessage ?? "分支执行失败"
                };
            }

            var diff = !string.IsNullOrWhiteSpace(alloc.WorktreePath)
                ? await _worktrees.GetDiffAsync(alloc.WorktreePath, alloc.BaseCommitSha, true, cancellationToken).ConfigureAwait(false)
                : new WorktreeDiffResult(string.Empty, [], false, alloc.DegradedMessage);

            return branchState with
            {
                Status = WorkflowStepStatuses.Passed,
                Summary = res.Summary ?? res.OutputText ?? "分支完成",
                ChangedFiles = diff.ChangedFiles,
                DiffText = diff.DiffText
            };
        }).ToArray();

        var branches = (await Task.WhenAll(branchTasks).ConfigureAwait(false)).ToList();
        var failedBranch = branches.FirstOrDefault(b => b.Status != WorkflowStepStatuses.Passed);
        if (failedBranch is not null)
        {
            var isNestedViolation = failedBranch.ErrorMessage?.Contains("嵌套扇出", StringComparison.Ordinal) == true;
            return await RecordStepFailureAsync(
                run,
                step,
                attemptId,
                requestId,
                triggerKind,
                effectiveModel,
                selectedSeat?.SeatId,
                inputSnapshot,
                failedBranch.ErrorMessage ?? "并行分支执行失败",
                new WorkbenchHttpLayerDto(null, isNestedViolation ? "扇出深度拦截" : "分支执行失败"),
                new WorkbenchStreamLayerDto(isNestedViolation ? "fanout_depth_exceeded" : "branch_failed", failedBranch.ErrorMessage ?? "失败"),
                new WorkbenchContentLayerDto(false, false, true, failedBranch.ErrorMessage ?? "分支失败"),
                pauseForHuman: isNestedViolation,
                cancellationToken,
                fanOutBranches: branches).ConfigureAwait(false);
        }

        var combinedDiff = new StringBuilder();
        var combinedFiles = new List<WorkflowChangedFile>();
        var fileHashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var b in branches)
        {
            if (!string.IsNullOrEmpty(b.DiffText))
            {
                combinedDiff.AppendLine($"# Branch: {b.BranchId} ({b.WorktreeBranch})");
                combinedDiff.AppendLine(b.DiffText);
            }

            foreach (var cf in b.ChangedFiles)
            {
                combinedFiles.Add(cf);
                fileHashes[cf.Path] = cf.Sha256;
            }
        }

        var completedAt = DateTimeOffset.UtcNow;
        var diffString = combinedDiff.ToString();
        var checkpoint = new StepCheckpoint
        {
            CheckpointId = "cp-" + Guid.NewGuid().ToString("N")[..10],
            StepId = step.StepId,
            AttemptId = attemptId,
            IdempotencyKey = requestId,
            InputSnapshot = inputSnapshot,
            Artifacts =
            [
                new WorkflowArtifactEntry(
                    "fanout-summary",
                    $"workflow/{step.StepId}/branches.json",
                    WorkflowWorktreeManager.ComputeTextSha256(string.Join("|", branches.Select(b => $"{b.BranchId}:{b.Status}"))),
                    Summary: $"已完成 {branches.Count} 个 1 层并行分支")
            ],
            DiffText = diffString,
            ChangedFiles = combinedFiles,
            Sha256 = WorkflowWorktreeManager.ComputeTextSha256(diffString),
            FileHashes = fileHashes,
            HttpLayer = new WorkbenchHttpLayerDto(200, "HTTP 200 OK"),
            StreamLayer = new WorkbenchStreamLayerDto("completed", "并行分支完成"),
            ContentLayer = new WorkbenchContentLayerDto(true, true, false, $"已完成 {branches.Count} 个隔离分支"),
            CreatedAtUtc = completedAt
        };
        var attempt = new StepAttempt
        {
            AttemptId = attemptId,
            AttemptNumber = step.Attempts.Count + 1,
            StepId = step.StepId,
            SeatId = selectedSeat?.SeatId ?? run.SeatId,
            Model = effectiveModel,
            RequestId = requestId,
            TriggerKind = triggerKind,
            Status = WorkflowAttemptStatuses.Completed,
            Summary = $"已完成 {branches.Count} 个 1 层 Worktree 并行分支",
            HttpLayer = checkpoint.HttpLayer,
            StreamLayer = checkpoint.StreamLayer,
            ContentLayer = checkpoint.ContentLayer,
            Checkpoint = checkpoint,
            StartedAtUtc = now,
            CompletedAtUtc = completedAt
        };

        run = await _store.MutateSyncAsync(run.RunId, r => r with
        {
            Steps = r.Steps.Select(s => string.Equals(s.StepId, step.StepId, StringComparison.Ordinal)
                ? s with
                {
                    Status = WorkflowStepStatuses.Passed,
                    AssignedSeatId = selectedSeat?.SeatId ?? s.AssignedSeatId,
                    AssignedModel = effectiveModel,
                    FanOutBranches = branches,
                    WorktreeDegradedReason = branches.FirstOrDefault(b => !string.IsNullOrWhiteSpace(b.WorktreeDegradedReason))?.WorktreeDegradedReason,
                    ActiveAttemptId = attemptId,
                    LatestCheckpoint = checkpoint,
                    Attempts = UpsertStepAttempt(s.Attempts, attempt),
                    CompletedAtUtc = completedAt
                }
                : s).ToList(),
            UpdatedAtUtc = completedAt
        }, cancellationToken).ConfigureAwait(false);

        PublishWorkflowUpdated(run);
        return run;
    }

    /// <summary>
    /// 零 LLM 确定性 GateStep：采集 Git Diff、文件 SHA-256 及配置的检查；
    /// 失败直接退回 Execute 不进 Review（若达 Execute maxRetries 则转 PausedForHuman）；
    /// 通过后打包客观产物供下游只读 Review 使用。
    /// </summary>
    private async Task<WorkflowRun> ExecuteDeterministicGateAsync(
        WorkflowRun run,
        StepNode gateStep,
        string requestId,
        string triggerKind,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var attemptId = "att-" + Guid.NewGuid().ToString("N")[..10];
        var executeStep = FindUpstreamExecuteStep(run, gateStep);
        var inputSnapshot = BuildInputSnapshot(run, gateStep, null);

        var initialAttempt = new StepAttempt
        {
            AttemptId = attemptId,
            AttemptNumber = gateStep.Attempts.Count + 1,
            StepId = gateStep.StepId,
            SeatId = gateStep.AssignedSeatId ?? run.SeatId,
            RequestId = requestId,
            TriggerKind = triggerKind,
            Status = WorkflowAttemptStatuses.Running,
            StartedAtUtc = now
        };
        run = await _store.MutateSyncAsync(run.RunId, r => r with
        {
            CurrentStepId = gateStep.StepId,
            Steps = r.Steps.Select(s => string.Equals(s.StepId, gateStep.StepId, StringComparison.Ordinal)
                ? s with
                {
                    Status = WorkflowStepStatuses.Running,
                    ActiveAttemptId = attemptId,
                    Attempts = UpsertStepAttempt(s.Attempts, initialAttempt),
                    StartedAtUtc = s.StartedAtUtc ?? now,
                    LastActivityAtUtc = now,
                    CurrentAction = $"正在执行 {gateStep.Title}",
                    LastToolCall = null,
                    ToolCallCount = 0,
                    RecentOperations = null,
                    ModifiedFiles = null
                }
                : s).ToList(),
            UpdatedAtUtc = now
        }, cancellationToken).ConfigureAwait(false);
        PublishWorkflowUpdated(run);
        gateStep = FindStepOrThrow(run, gateStep.StepId);

        var checks = new List<WorkflowGateCheckResult>();
        var rawDiffFiles = new List<WorkflowChangedFile>();
        var diffBuilder = new StringBuilder();
        var effectiveDir = executeStep?.WorktreePath is { Length: > 0 } wt && Directory.Exists(wt) ? wt : run.ProjectPath;
        var executeModifiedPaths = MergeUniquePaths(executeStep?.ModifiedFiles, null, effectiveDir, maxItems: 50);
        var prioritizedPaths = MergeUniquePaths(run.TargetFiles, executeModifiedPaths, effectiveDir, maxItems: 100);
        var protectedPaths = BuildProtectedPathSet(effectiveDir, run.TargetFiles, executeModifiedPaths);

        // 1. Collect Git Diff & SHA-256 across worktree branches or single worktree/workspace
        var isWorktreeScoped = false;
        if (executeStep?.FanOutBranches is { Count: > 0 } branches)
        {
            isWorktreeScoped = true;
            foreach (var b in branches)
            {
                if (!string.IsNullOrWhiteSpace(b.WorktreePath) && Directory.Exists(b.WorktreePath))
                {
                    var bDiff = await _worktrees.GetDiffAsync(b.WorktreePath, b.WorktreeBaseCommit, true, cancellationToken, prioritizedPaths: prioritizedPaths).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(bDiff.DiffText))
                    {
                        diffBuilder.AppendLine($"# Branch: {b.BranchId}");
                        diffBuilder.AppendLine(bDiff.DiffText);
                    }
                    rawDiffFiles.AddRange(bDiff.ChangedFiles);
                }
                else
                {
                    rawDiffFiles.AddRange(b.ChangedFiles);
                    if (!string.IsNullOrEmpty(b.DiffText))
                    {
                        diffBuilder.AppendLine(b.DiffText);
                    }
                }
            }

            checks.Add(new WorkflowGateCheckResult("git-diff-capture", true, $"已采集 {branches.Count} 个分支的 Diff 与变更清单（共 {rawDiffFiles.Count} 个文件）"));
        }
        else if (!string.IsNullOrWhiteSpace(executeStep?.WorktreePath) && Directory.Exists(executeStep.WorktreePath))
        {
            isWorktreeScoped = true;
            var wtDiff = await _worktrees.GetDiffAsync(executeStep.WorktreePath, executeStep.WorktreeBaseCommit, true, cancellationToken, prioritizedPaths: prioritizedPaths).ConfigureAwait(false);
            diffBuilder.Append(wtDiff.DiffText);
            rawDiffFiles.AddRange(wtDiff.ChangedFiles);
            checks.Add(new WorkflowGateCheckResult("git-diff-capture", true, $"已采集隔离 Worktree Diff（{rawDiffFiles.Count} 个变更文件）"));
        }
        else
        {
            var probe = await _worktrees.ProbeGitAsync(effectiveDir, cancellationToken).ConfigureAwait(false);
            if (probe.IsGitRepository)
            {
                var wsDiff = await _worktrees.GetDiffAsync(effectiveDir, probe.HeadSha, true, cancellationToken, prioritizedPaths: prioritizedPaths).ConfigureAwait(false);
                diffBuilder.Append(wsDiff.DiffText);
                rawDiffFiles.AddRange(FilterBaselineDirtyFiles(wsDiff.ChangedFiles, run.BaselineDirtyHashes, protectedPaths));
                checks.Add(new WorkflowGateCheckResult("git-diff-capture", true, $"已采集工作区 Git Diff（{rawDiffFiles.Count} 个变更文件）"));
            }
            else
            {
                checks.Add(new WorkflowGateCheckResult("git-diff-capture", true, probe.DegradedMessage ?? "非 Git 目录，已降级为文件 SHA-256 校验"));
            }
        }

        // Merge executeStep's recorded genuine non-baseline changed files (do NOT re-inject unchanged baseline dirt)
        if (executeStep?.LatestCheckpoint is { } execCp)
        {
            var filteredExecFiles = isWorktreeScoped
                ? execCp.ChangedFiles
                : FilterBaselineDirtyFiles(execCp.ChangedFiles, run.BaselineDirtyHashes, protectedPaths);
            foreach (var cf in filteredExecFiles)
            {
                if (!rawDiffFiles.Any(existing => string.Equals(existing.Path, cf.Path, PathComparison)))
                {
                    rawDiffFiles.Add(cf);
                }
            }
        }

        foreach (var targetRel in run.TargetFiles)
        {
            if (!TryResolveSafeWorkspaceFile(effectiveDir, targetRel, out _, out _))
            {
                checks.Add(new WorkflowGateCheckResult($"target-path:{targetRel}", false, $"目标路径非法或越界：{targetRel}"));
            }
        }

        var (changedFiles, fileHashes) = await AssembleOrderedChangedFilesAsync(
            effectiveDir,
            run.TargetFiles,
            executeModifiedPaths,
            rawDiffFiles,
            defaultTargetStatus: "T",
            cancellationToken).ConfigureAwait(false);

        var missingHashes = fileHashes.Where(kv => string.IsNullOrWhiteSpace(kv.Value)).Select(kv => kv.Key).ToList();
        checks.Add(new WorkflowGateCheckResult(
            "file-sha256-integrity",
            missingHashes.Count == 0,
            missingHashes.Count == 0
                ? $"已完成 {fileHashes.Count} 个文件的 SHA-256 指纹采集与完整性校验"
                : $"缺少文件 SHA-256：{string.Join(", ", missingHashes)}"));

        var spec = gateStep.GateSpec ?? new WorkflowGateSpec();
        if (spec.RequireChangesOrTargets && changedFiles.Count == 0 && fileHashes.Count == 0)
        {
            checks.Add(new WorkflowGateCheckResult("require-changes", false, "未检测到任何代码变更或目标产物"));
        }

        foreach (var requiredPath in spec.RequiredPaths)
        {
            if (!TryResolveSafeWorkspaceFile(effectiveDir, requiredPath, out _, out var abs))
            {
                checks.Add(new WorkflowGateCheckResult($"required-path:{requiredPath}", false, $"必需产物路径非法或越界：{requiredPath}"));
                continue;
            }

            var exists = File.Exists(abs);
            checks.Add(new WorkflowGateCheckResult(
                $"required-path:{requiredPath}",
                exists,
                exists ? $"必需产物存在：{requiredPath}" : $"缺少必需产物：{requiredPath}"));
        }

        var diffText = diffBuilder.ToString();
        foreach (var pattern in spec.ForbiddenPatterns)
        {
            if (!string.IsNullOrEmpty(pattern) && diffText.Contains(pattern, StringComparison.Ordinal))
            {
                checks.Add(new WorkflowGateCheckResult(
                    $"forbidden-pattern:{pattern}",
                    false,
                    $"Diff 中检测到禁用模式：{pattern}"));
            }
        }

        // Built-in deterministic checks (no arbitrary shell execution)
        var configuredChecks = spec.CheckCommands
            .Select(c => new WorkflowGateCheckSpecOverride(c, c))
            .Concat(run.CustomGateChecks)
            .ToList();

        foreach (var check in configuredChecks)
        {
            checks.Add(EvaluateBuiltInDeterministicCheck(check.Name, check.Command, changedFiles, fileHashes, diffText));
        }

        // Custom injected deterministic evaluator (zero LLM)
        if (_gateEvaluator is not null)
        {
            var customResults = await _gateEvaluator.EvaluateAsync(run, gateStep, executeStep, effectiveDir, cancellationToken).ConfigureAwait(false);
            checks.AddRange(customResults);
        }

        var gatePassed = checks.All(c => c.Passed);
        var bundleJson = JsonSerializer.Serialize(new
        {
            gateStepId = gateStep.StepId,
            executeStepId = executeStep?.StepId,
            passed = gatePassed,
            changedFiles,
            fileHashes,
            checks
        }, WorkbenchJson.Options);
        var diffSha = WorkflowWorktreeManager.ComputeTextSha256(diffText);
        var bundleSha = WorkflowWorktreeManager.ComputeTextSha256(bundleJson);

        const int maxGateFileSha256Artifacts = 20;
        var artifacts = new List<WorkflowArtifactEntry>
        {
            new("gate-evidence-bundle", $"workflow/{gateStep.StepId}/gate-bundle.json", bundleSha, Encoding.UTF8.GetByteCount(bundleJson), bundleJson),
            new("git-diff", $"workflow/{gateStep.StepId}/changes.diff", diffSha, Encoding.UTF8.GetByteCount(diffText),
                diffText.Length > 4000 ? diffText[..4000] + "\n...[truncated]" : diffText)
        };
        foreach (var kv in fileHashes.Take(maxGateFileSha256Artifacts))
        {
            artifacts.Add(new WorkflowArtifactEntry("file-sha256", kv.Key, kv.Value));
        }

        var completedAt = DateTimeOffset.UtcNow;
        var checkpoint = new StepCheckpoint
        {
            CheckpointId = "cp-" + Guid.NewGuid().ToString("N")[..10],
            StepId = gateStep.StepId,
            AttemptId = attemptId,
            IdempotencyKey = requestId,
            InputSnapshot = inputSnapshot,
            Artifacts = artifacts,
            DiffText = diffText,
            ChangedFiles = changedFiles,
            Sha256 = bundleSha,
            FileHashes = fileHashes,
            GatePassed = gatePassed,
            GateChecks = checks,
            HttpLayer = new WorkbenchHttpLayerDto(null, "零 LLM 确定性门禁"),
            StreamLayer = new WorkbenchStreamLayerDto(gatePassed ? "gate_passed" : "gate_failed", gatePassed ? "门禁通过" : "门禁拦截"),
            ContentLayer = new WorkbenchContentLayerDto(true, true, false, $"校验 {checks.Count} 项，通过 {checks.Count(c => c.Passed)} 项"),
            CreatedAtUtc = completedAt
        };

        var failureSummary = string.Join("；", checks.Where(c => !c.Passed).Select(c => $"{c.Name}: {c.Message}"));
        var attempt = new StepAttempt
        {
            AttemptId = attemptId,
            AttemptNumber = gateStep.Attempts.Count + 1,
            StepId = gateStep.StepId,
            RequestId = requestId,
            TriggerKind = triggerKind,
            Status = gatePassed ? WorkflowAttemptStatuses.Completed : WorkflowAttemptStatuses.Failed,
            Summary = gatePassed ? $"确定性 Gate 通过（{checks.Count} 项检查）" : $"确定性 Gate 拦截：{failureSummary}",
            ErrorMessage = gatePassed ? null : failureSummary,
            HttpLayer = checkpoint.HttpLayer,
            StreamLayer = checkpoint.StreamLayer,
            ContentLayer = checkpoint.ContentLayer,
            Checkpoint = checkpoint,
            StartedAtUtc = now,
            CompletedAtUtc = completedAt
        };

        if (!gatePassed)
        {
            // Gate failed -> bounce directly back to Execute without entering Review!
            var canReworkExecute = executeStep is not null && executeStep.RetryCount < executeStep.MaxRetries;
            run = await _store.MutateSyncAsync(run.RunId, r =>
            {
                var updatedSteps = r.Steps.Select(s =>
                {
                    if (string.Equals(s.StepId, gateStep.StepId, StringComparison.Ordinal))
                    {
                        return s with
                        {
                            Status = canReworkExecute ? WorkflowStepStatuses.Pending : WorkflowStepStatuses.PausedForHuman,
                            LastFeedback = failureSummary,
                            ActiveAttemptId = attemptId,
                            LatestCheckpoint = checkpoint,
                            Attempts = UpsertStepAttempt(s.Attempts, attempt),
                            StartedAtUtc = s.StartedAtUtc ?? now,
                            CompletedAtUtc = completedAt
                        };
                    }

                    if (canReworkExecute && executeStep is not null && string.Equals(s.StepId, executeStep.StepId, StringComparison.Ordinal))
                    {
                        return s with
                        {
                            Status = WorkflowStepStatuses.Ready,
                            RetryCount = s.RetryCount + 1,
                            LastFeedback = $"Gate 拦截退回（不进 Review）：{failureSummary}"
                        };
                    }

                    return s;
                }).ToList();

                return r with
                {
                    Status = canReworkExecute ? WorkflowRunStatuses.Running : WorkflowRunStatuses.PausedForHuman,
                    CurrentStepId = canReworkExecute ? executeStep!.StepId : gateStep.StepId,
                    BlockedReason = canReworkExecute ? null : $"Gate 门禁未通过且已达 Execute 最大重试次数：{failureSummary}",
                    Steps = updatedSteps,
                    UpdatedAtUtc = completedAt
                };
            }, cancellationToken).ConfigureAwait(false);

            PublishWorkflowUpdated(run);
            return run;
        }

        // Gate passed -> mark Gate Passed so downstream Review receives packed objective artifacts
        run = await _store.MutateSyncAsync(run.RunId, r => r with
        {
            Steps = r.Steps.Select(s => string.Equals(s.StepId, gateStep.StepId, StringComparison.Ordinal)
                ? s with
                {
                    Status = WorkflowStepStatuses.Passed,
                    ActiveAttemptId = attemptId,
                    LatestCheckpoint = checkpoint,
                    Attempts = UpsertStepAttempt(s.Attempts, attempt),
                    StartedAtUtc = s.StartedAtUtc ?? now,
                    CompletedAtUtc = completedAt,
                    LastActivityAtUtc = completedAt,
                    CurrentAction = null
                }
                : s).ToList(),
            UpdatedAtUtc = completedAt
        }, cancellationToken).ConfigureAwait(false);

        PublishWorkflowUpdated(run);
        return run;
    }

    private async Task<WorkflowRun> ExecuteMergeCoreAsync(
        WorkflowRun run,
        StepNode mergeStep,
        string requestId,
        string receiptKey,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var attemptId = "att-" + Guid.NewGuid().ToString("N")[..10];
        var executeStep = FindUpstreamExecuteStep(run, mergeStep);
        var inputSnapshot = BuildInputSnapshot(run, mergeStep, null);

        var mergeResults = new List<WorktreeMergeResult>();
        if (executeStep?.FanOutBranches is { Count: > 0 } branches)
        {
            foreach (var b in branches)
            {
                var res = await _worktrees.MergeAsync(
                    run.ProjectPath,
                    b.WorktreePath,
                    b.WorktreeBranch,
                    b.WorktreeBaseCommit,
                    run.RunId,
                    $"{mergeStep.StepId}-{b.BranchId}",
                    cancellationToken).ConfigureAwait(false);
                mergeResults.Add(res);
                if (!res.Merged)
                {
                    break;
                }
            }
        }
        else
        {
            var res = await _worktrees.MergeAsync(
                run.ProjectPath,
                executeStep?.WorktreePath,
                executeStep?.WorktreeBranch,
                executeStep?.WorktreeBaseCommit,
                run.RunId,
                mergeStep.StepId,
                cancellationToken).ConfigureAwait(false);
            mergeResults.Add(res);
        }

        var failed = mergeResults.FirstOrDefault(r => !r.Merged);
        var completedAt = DateTimeOffset.UtcNow;
        if (failed is not null)
        {
            var cp = new StepCheckpoint
            {
                CheckpointId = "cp-" + Guid.NewGuid().ToString("N")[..10],
                StepId = mergeStep.StepId,
                AttemptId = attemptId,
                IdempotencyKey = requestId,
                InputSnapshot = inputSnapshot,
                DiffText = failed.DiffText,
                ChangedFiles = failed.ChangedFiles ?? [],
                HttpLayer = new WorkbenchHttpLayerDto(null, "Git 受控合入失败"),
                StreamLayer = new WorkbenchStreamLayerDto(failed.HasConflicts ? "merge_conflict" : "merge_failed", failed.ErrorMessage ?? "合入冲突"),
                ContentLayer = new WorkbenchContentLayerDto(true, false, true, failed.ErrorMessage ?? "合入失败"),
                CreatedAtUtc = completedAt
            };
            var att = new StepAttempt
            {
                AttemptId = attemptId,
                AttemptNumber = mergeStep.Attempts.Count + 1,
                StepId = mergeStep.StepId,
                RequestId = requestId,
                TriggerKind = "merge",
                Status = WorkflowAttemptStatuses.Failed,
                ErrorMessage = failed.ErrorMessage,
                HttpLayer = cp.HttpLayer,
                StreamLayer = cp.StreamLayer,
                ContentLayer = cp.ContentLayer,
                Checkpoint = cp,
                StartedAtUtc = now,
                CompletedAtUtc = completedAt
            };

            run = await _store.MutateSyncAsync(run.RunId, r => r with
            {
                Status = WorkflowRunStatuses.PausedForHuman,
                CurrentStepId = mergeStep.StepId,
                BlockedReason = failed.ErrorMessage,
                Steps = r.Steps.Select(s => string.Equals(s.StepId, mergeStep.StepId, StringComparison.Ordinal)
                    ? s with
                    {
                        Status = WorkflowStepStatuses.PausedForHuman,
                        ActiveAttemptId = attemptId,
                        LatestCheckpoint = cp,
                        Attempts = [.. s.Attempts, att],
                        StartedAtUtc = s.StartedAtUtc ?? now,
                        CompletedAtUtc = completedAt
                    }
                    : s).ToList(),
                UpdatedAtUtc = completedAt
            }, cancellationToken).ConfigureAwait(false);

            PublishWorkflowUpdated(run);
            return run;
        }

        var lastSha = mergeResults.LastOrDefault(m => !string.IsNullOrWhiteSpace(m.MergedCommitSha))?.MergedCommitSha;
        var allFiles = mergeResults.Where(m => m.ChangedFiles is not null).SelectMany(m => m.ChangedFiles!).ToList();
        var mergedDiff = string.Join("\n", mergeResults.Where(m => !string.IsNullOrWhiteSpace(m.DiffText)).Select(m => m.DiffText));
        var summaryMsg = string.Join("；", mergeResults.Where(m => !string.IsNullOrWhiteSpace(m.Message)).Select(m => m.Message));
        var mergeSha = WorkflowWorktreeManager.ComputeTextSha256($"{lastSha}:{mergedDiff}:{requestId}");

        var okCp = new StepCheckpoint
        {
            CheckpointId = "cp-" + Guid.NewGuid().ToString("N")[..10],
            StepId = mergeStep.StepId,
            AttemptId = attemptId,
            IdempotencyKey = requestId,
            InputSnapshot = inputSnapshot,
            DiffText = mergedDiff,
            ChangedFiles = allFiles,
            Sha256 = mergeSha,
            MergedCommitSha = lastSha,
            ApprovalStatus = "merged",
            HttpLayer = new WorkbenchHttpLayerDto(200, "受控合入成功"),
            StreamLayer = new WorkbenchStreamLayerDto("merged", "已合入并清理 Worktree"),
            ContentLayer = new WorkbenchContentLayerDto(true, true, false, summaryMsg),
            CreatedAtUtc = completedAt
        };
        var okAtt = new StepAttempt
        {
            AttemptId = attemptId,
            AttemptNumber = mergeStep.Attempts.Count + 1,
            StepId = mergeStep.StepId,
            RequestId = requestId,
            TriggerKind = "merge",
            Status = WorkflowAttemptStatuses.Completed,
            Summary = summaryMsg,
            HttpLayer = okCp.HttpLayer,
            StreamLayer = okCp.StreamLayer,
            ContentLayer = okCp.ContentLayer,
            Checkpoint = okCp,
            StartedAtUtc = now,
            CompletedAtUtc = completedAt
        };

        run = await _store.MutateSyncAsync(run.RunId, r =>
        {
            var updatedReceipts = new Dictionary<string, WorkflowRequestReceipt>(r.RequestReceipts, StringComparer.Ordinal)
            {
                [receiptKey] = new WorkflowRequestReceipt(requestId, "merge", mergeStep.StepId, null, true, completedAt)
            };
            var updatedSteps = r.Steps.Select(s => string.Equals(s.StepId, mergeStep.StepId, StringComparison.Ordinal)
                ? s with
                {
                    Status = WorkflowStepStatuses.Passed,
                    MergedCommitSha = lastSha,
                    ActiveAttemptId = attemptId,
                    LatestCheckpoint = okCp,
                    Attempts = [.. s.Attempts, okAtt],
                    StartedAtUtc = s.StartedAtUtc ?? now,
                    CompletedAtUtc = completedAt
                }
                : s).ToList();

            var allDone = updatedSteps.All(s => s.Status is WorkflowStepStatuses.Passed or WorkflowStepStatuses.Skipped);
            return r with
            {
                Status = allDone ? WorkflowRunStatuses.Completed : WorkflowRunStatuses.Running,
                CurrentStepId = allDone ? null : mergeStep.StepId,
                BlockedReason = null,
                Steps = updatedSteps,
                RequestReceipts = updatedReceipts,
                UpdatedAtUtc = completedAt,
                CompletedAtUtc = allDone ? completedAt : r.CompletedAtUtc
            };
        }, cancellationToken).ConfigureAwait(false);

        PublishWorkflowUpdated(run);
        return run;
    }

    private async Task<WorkflowRun> RecordStepFailureAsync(
        WorkflowRun run,
        StepNode step,
        string attemptId,
        string requestId,
        string triggerKind,
        string? effectiveModel,
        string? seatId,
        WorkflowStepInputSnapshot inputSnapshot,
        string errorMessage,
        WorkbenchHttpLayerDto httpLayer,
        WorkbenchStreamLayerDto streamLayer,
        WorkbenchContentLayerDto contentLayer,
        bool pauseForHuman,
        CancellationToken cancellationToken,
        string? worktreePath = null,
        string? worktreeBranch = null,
        string? worktreeBaseCommit = null,
        string? worktreeDegradedReason = null,
        List<WorkflowFanOutBranch>? fanOutBranches = null)
    {
        var completedAt = DateTimeOffset.UtcNow;
        var checkpoint = new StepCheckpoint
        {
            CheckpointId = "cp-" + Guid.NewGuid().ToString("N")[..10],
            StepId = step.StepId,
            AttemptId = attemptId,
            IdempotencyKey = requestId,
            InputSnapshot = inputSnapshot,
            Sha256 = WorkflowWorktreeManager.ComputeTextSha256($"{step.StepId}:{errorMessage}:{requestId}"),
            HttpLayer = httpLayer,
            StreamLayer = streamLayer,
            ContentLayer = contentLayer,
            CreatedAtUtc = completedAt
        };
        var attempt = new StepAttempt
        {
            AttemptId = attemptId,
            AttemptNumber = step.Attempts.Count + 1,
            StepId = step.StepId,
            SeatId = seatId ?? run.SeatId,
            Model = effectiveModel,
            RequestId = requestId,
            TriggerKind = triggerKind,
            Status = WorkflowAttemptStatuses.Failed,
            ErrorMessage = errorMessage,
            HttpLayer = httpLayer,
            StreamLayer = streamLayer,
            ContentLayer = contentLayer,
            Checkpoint = checkpoint,
            StartedAtUtc = DateTimeOffset.UtcNow,
            CompletedAtUtc = completedAt
        };

        var targetStepStatus = pauseForHuman ? WorkflowStepStatuses.PausedForHuman : WorkflowStepStatuses.Failed;
        var targetRunStatus = pauseForHuman ? WorkflowRunStatuses.PausedForHuman : WorkflowRunStatuses.Failed;

        run = await _store.MutateSyncAsync(run.RunId, r => r with
        {
            Status = targetRunStatus,
            CurrentStepId = step.StepId,
            BlockedReason = errorMessage,
            Steps = r.Steps.Select(s => string.Equals(s.StepId, step.StepId, StringComparison.Ordinal)
                ? s with
                {
                    Status = targetStepStatus,
                    WorktreePath = worktreePath ?? s.WorktreePath,
                    WorktreeBranch = worktreeBranch ?? s.WorktreeBranch,
                    WorktreeBaseCommit = worktreeBaseCommit ?? s.WorktreeBaseCommit,
                    WorktreeDegradedReason = worktreeDegradedReason ?? s.WorktreeDegradedReason,
                    FanOutBranches = fanOutBranches ?? s.FanOutBranches,
                    ActiveAttemptId = attemptId,
                    LatestCheckpoint = checkpoint,
                    Attempts = UpsertStepAttempt(s.Attempts, attempt),
                    CompletedAtUtc = completedAt
                }
                : s).ToList(),
            UpdatedAtUtc = completedAt
        }, cancellationToken).ConfigureAwait(false);

        PublishWorkflowUpdated(run);
        return run;
    }

    internal static (bool Allowed, WorkflowSeatCandidate? SelectedSeat, string? Reason) RouteStepCapability(
        WorkflowRun run,
        StepNode step,
        IReadOnlyList<WorkflowSeatCandidate> seats,
        bool isGitRepository)
    {
        var activeSeats = seats.Where(s => !s.Archived).ToList();
        var preferredSeat = !string.IsNullOrWhiteSpace(run.SeatId)
            ? activeSeats.FirstOrDefault(s => string.Equals(s.SeatId, run.SeatId, StringComparison.Ordinal))
            : null;

        if (string.Equals(step.CapabilityIntent, WorkflowCapabilityIntents.ReadOnly, StringComparison.Ordinal))
        {
            if (step.StepType == WorkflowStepTypes.Review)
            {
                var reviewer = activeSeats.FirstOrDefault(s =>
                    string.Equals(s.RolePresetId, "code-reviewer", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(s.RolePresetId, "unity-architect", StringComparison.OrdinalIgnoreCase))
                    ?? preferredSeat
                    ?? activeSeats.FirstOrDefault();
                return (true, reviewer, null);
            }

            return (true, preferredSeat ?? activeSeats.FirstOrDefault(), null);
        }

        if (string.Equals(step.CapabilityIntent, WorkflowCapabilityIntents.CodeWrite, StringComparison.Ordinal))
        {
            var writableSeat = preferredSeat is not null && preferredSeat.Capabilities.Contains("workspace.apply")
                ? preferredSeat
                : activeSeats.FirstOrDefault(s => s.Capabilities.Contains("workspace.apply"));

            if (writableSeat is not null)
            {
                return (true, writableSeat, null);
            }

            if (string.Equals(step.IsolationMode, WorkflowIsolationModes.GitWorktree, StringComparison.Ordinal) && isGitRepository)
            {
                return (true, preferredSeat ?? activeSeats.FirstOrDefault(), null);
            }

            // When no seat registry is supplied (e.g. headless runner), allow only if no seats were supplied at all;
            // if seats WERE supplied and none support workspace.apply, deterministically reject!
            if (activeSeats.Count == 0)
            {
                return (true, null, null);
            }

            return (false, null, $"能力前置路由失败：步骤「{step.Title}」需要 workspace.apply 能力或 GitWorktree 隔离，当前可用席位均不具备写权限。");
        }

        if (string.Equals(step.CapabilityIntent, WorkflowCapabilityIntents.UnityEditorWrite, StringComparison.Ordinal))
        {
            var editorSeat = preferredSeat is not null
                && (preferredSeat.Capabilities.Contains("unity.editor.write") || preferredSeat.Capabilities.Contains("workspace.apply"))
                ? preferredSeat
                : activeSeats.FirstOrDefault(s => s.Capabilities.Contains("unity.editor.write") || s.Capabilities.Contains("workspace.apply"));

            if (editorSeat is not null || activeSeats.Count == 0)
            {
                return (true, editorSeat, null);
            }

            return (false, null, $"能力前置路由失败：步骤「{step.Title}」需要 UnityEditorWrite 写能力，当前席位均不可写。");
        }

        return (true, preferredSeat ?? activeSeats.FirstOrDefault(), null);
    }

    private static WorkflowStepInputSnapshot BuildInputSnapshot(
        WorkflowRun run,
        StepNode step,
        string? overrideModel,
        string? effectiveWorkingDirectory = null)
    {
        var depSummaries = new Dictionary<string, string>(StringComparer.Ordinal);
        var packedArtifacts = new List<WorkflowArtifactEntry>();

        foreach (var depId in step.DependsOn)
        {
            var depStep = run.Steps.FirstOrDefault(s => string.Equals(s.StepId, depId, StringComparison.Ordinal));
            if (depStep is null)
            {
                continue;
            }

            var lastAttempt = depStep.Attempts.LastOrDefault();
            if (!string.IsNullOrWhiteSpace(lastAttempt?.Summary))
            {
                depSummaries[depId] = lastAttempt.Summary!;
            }

            if (depStep.LatestCheckpoint is { } cp)
            {
                packedArtifacts.AddRange(cp.Artifacts);
            }
        }

        return new WorkflowStepInputSnapshot
        {
            Objective = run.Objective,
            EffectiveWorkingDirectory = effectiveWorkingDirectory ?? run.ProjectPath,
            Feedback = step.LastFeedback,
            Model = overrideModel ?? step.AssignedModel,
            TargetFiles = [.. run.TargetFiles],
            DependencySummaries = depSummaries,
            PackedArtifacts = packedArtifacts,
            FanOutDepth = 0
        };
    }

    private static List<WorkflowFanOutTaskSpec> ExtractUpstreamFanOutTasks(WorkflowRun run, StepNode step)
    {
        var specs = new List<WorkflowFanOutTaskSpec>();
        foreach (var depId in step.DependsOn)
        {
            var dep = run.Steps.FirstOrDefault(s => string.Equals(s.StepId, depId, StringComparison.Ordinal));
            var fanOutArtifact = dep?.LatestCheckpoint?.Artifacts.FirstOrDefault(a => string.Equals(a.Kind, "fanout-plan", StringComparison.Ordinal));
            if (fanOutArtifact?.Summary is { Length: > 0 } json)
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<List<WorkflowFanOutTaskSpec>>(json, WorkbenchJson.Options);
                    if (parsed is { Count: > 0 })
                    {
                        specs.AddRange(parsed);
                    }
                }
                catch
                {
                }
            }
        }

        return specs;
    }

    private static StepNode FindStepOrThrow(WorkflowRun run, string stepId) =>
        run.Steps.FirstOrDefault(s => string.Equals(s.StepId, stepId, StringComparison.Ordinal))
        ?? throw new KeyNotFoundException($"工作流 {run.RunId} 中不存在步骤：{stepId}");

    private static bool AreDependenciesPassed(WorkflowRun run, StepNode step) =>
        step.DependsOn.All(depId =>
            run.Steps.FirstOrDefault(s => string.Equals(s.StepId, depId, StringComparison.Ordinal))?.Status == WorkflowStepStatuses.Passed);

    private static StepNode? FindUpstreamExecuteStep(WorkflowRun run, StepNode step)
    {
        foreach (var depId in step.DependsOn)
        {
            var dep = run.Steps.FirstOrDefault(s => string.Equals(s.StepId, depId, StringComparison.Ordinal));
            if (dep is null)
            {
                continue;
            }

            if (dep.StepType == WorkflowStepTypes.Execute)
            {
                return dep;
            }

            var nested = FindUpstreamExecuteStep(run, dep);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private static StepNode? FindUpstreamGateStep(WorkflowRun run, StepNode step)
    {
        foreach (var depId in step.DependsOn)
        {
            var dep = run.Steps.FirstOrDefault(s => string.Equals(s.StepId, depId, StringComparison.Ordinal));
            if (dep?.StepType == WorkflowStepTypes.Gate)
            {
                return dep;
            }
        }

        return null;
    }

    private static StepNode ResolveDiffSourceStep(WorkflowRun run, StepNode step)
    {
        if (!string.IsNullOrWhiteSpace(step.WorktreePath) || step.FanOutBranches.Count > 0)
        {
            return step;
        }

        return FindUpstreamExecuteStep(run, step) ?? step;
    }

    private async Task CleanupStepWorktreesAsync(string repoRoot, StepNode step, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(step.WorktreePath) || !string.IsNullOrWhiteSpace(step.WorktreeBranch))
        {
            await _worktrees.CleanupAsync(repoRoot, step.WorktreePath, step.WorktreeBranch, cancellationToken).ConfigureAwait(false);
        }

        foreach (var branch in step.FanOutBranches)
        {
            if (!string.IsNullOrWhiteSpace(branch.WorktreePath) || !string.IsNullOrWhiteSpace(branch.WorktreeBranch))
            {
                await _worktrees.CleanupAsync(repoRoot, branch.WorktreePath, branch.WorktreeBranch, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static bool TryResolveSafeWorkspaceFile(
        string workspaceRoot,
        string relativePath,
        out string normalizedRelative,
        out string absolutePath)
    {
        normalizedRelative = string.Empty;
        absolutePath = string.Empty;
        try
        {
            var root = PathPolicy.NormalizeProjectRoot(workspaceRoot);
            normalizedRelative = PathPolicy.NormalizeRelativePath(relativePath);
            absolutePath = PathPolicy.ResolveRelativePath(root, normalizedRelative);
            PathPolicy.EnsureNoReparsePoint(root, absolutePath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static HashSet<string> BuildProtectedPathSet(
        string effectiveDir,
        IEnumerable<string> targetFiles,
        IEnumerable<string>? explicitChangedPaths = null)
    {
        var protectedPaths = new HashSet<string>(PathComparer);
        var candidates = explicitChangedPaths is null
            ? targetFiles
            : targetFiles.Concat(explicitChangedPaths);
        foreach (var rel in candidates)
        {
            if (string.IsNullOrWhiteSpace(rel))
            {
                continue;
            }

            if (TryResolveSafeWorkspaceFile(effectiveDir, rel, out var normalizedRel, out _))
            {
                protectedPaths.Add(normalizedRel);
            }
            else
            {
                protectedPaths.Add(rel.Trim().Replace('\\', '/'));
            }
        }

        return protectedPaths;
    }

    private static List<string> MergeUniquePaths(
        IEnumerable<string>? primary,
        IEnumerable<string>? secondary,
        string effectiveDir,
        int maxItems)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(PathComparer);
        void AddRange(IEnumerable<string>? source)
        {
            if (source is null) return;
            foreach (var raw in source)
            {
                if (result.Count >= maxItems) return;
                if (string.IsNullOrWhiteSpace(raw)) continue;
                var normalized = TryResolveSafeWorkspaceFile(effectiveDir, raw, out var safeRel, out _)
                    ? safeRel
                    : raw.Trim().Replace('\\', '/').TrimStart('/');
                if (!string.IsNullOrWhiteSpace(normalized) && seen.Add(normalized))
                {
                    result.Add(normalized);
                }
            }
        }

        AddRange(primary);
        AddRange(secondary);
        return result;
    }

    private static async Task<(List<WorkflowChangedFile> ChangedFiles, Dictionary<string, string> FileHashes)> AssembleOrderedChangedFilesAsync(
        string effectiveDir,
        IReadOnlyList<string> targetFiles,
        IReadOnlyList<string> stepModifiedPaths,
        IReadOnlyList<WorkflowChangedFile> diffFiles,
        string defaultTargetStatus,
        CancellationToken cancellationToken)
    {
        var diffByPath = new Dictionary<string, WorkflowChangedFile>(PathComparer);
        foreach (var cf in diffFiles)
        {
            var key = cf.Path.Replace('\\', '/');
            diffByPath.TryAdd(key, cf with { Path = key });
        }

        var orderedFiles = new List<WorkflowChangedFile>();
        var fileHashes = new Dictionary<string, string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(PathComparer);

        async Task TryAppendPriorityPathAsync(string rawRel, string fallbackStatus)
        {
            if (string.IsNullOrWhiteSpace(rawRel))
            {
                return;
            }

            var hasSafe = TryResolveSafeWorkspaceFile(effectiveDir, rawRel, out var normalizedRel, out var abs);
            var key = hasSafe ? normalizedRel : rawRel.Trim().Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrWhiteSpace(key) || !seen.Add(key))
            {
                return;
            }

            if (diffByPath.TryGetValue(key, out var existing))
            {
                orderedFiles.Add(existing);
                fileHashes[existing.Path] = existing.Sha256;
                return;
            }

            if (hasSafe && File.Exists(abs))
            {
                var sha = await WorkflowWorktreeManager.ComputeSha256Async(abs, cancellationToken).ConfigureAwait(false);
                var entry = new WorkflowChangedFile(normalizedRel, fallbackStatus, sha);
                orderedFiles.Add(entry);
                fileHashes[normalizedRel] = sha;
            }
        }

        // Tier 1: run.TargetFiles
        foreach (var targetRel in targetFiles)
        {
            await TryAppendPriorityPathAsync(targetRel, defaultTargetStatus).ConfigureAwait(false);
        }

        // Tier 2: explicit step-modified paths
        foreach (var modRel in stepModifiedPaths)
        {
            await TryAppendPriorityPathAsync(modRel, "M").ConfigureAwait(false);
        }

        // Tier 3: remaining genuine non-baseline diff files
        foreach (var cf in diffFiles)
        {
            var key = cf.Path.Replace('\\', '/');
            if (!seen.Add(key))
            {
                continue;
            }

            var normalized = cf with { Path = key };
            orderedFiles.Add(normalized);
            fileHashes[key] = normalized.Sha256;
        }

        return (orderedFiles, fileHashes);
    }

    private static List<WorkflowChangedFile> FilterBaselineDirtyFiles(
        IEnumerable<WorkflowChangedFile> diffFiles,
        IReadOnlyDictionary<string, string>? baselineDirtyHashes,
        IReadOnlySet<string> protectedPaths)
    {
        if (baselineDirtyHashes is not { Count: > 0 })
        {
            return diffFiles.ToList();
        }

        IReadOnlyDictionary<string, string> baselineLookup = baselineDirtyHashes;
        if (OperatingSystem.IsWindows())
        {
            var ci = new Dictionary<string, string>(baselineDirtyHashes.Count, PathComparer);
            foreach (var kv in baselineDirtyHashes)
            {
                ci[kv.Key.Replace('\\', '/')] = kv.Value;
            }

            baselineLookup = ci;
        }

        var filtered = new List<WorkflowChangedFile>();
        foreach (var cf in diffFiles)
        {
            var normalizedPath = cf.Path.Replace('\\', '/');
            if (!protectedPaths.Contains(normalizedPath)
                && baselineLookup.TryGetValue(normalizedPath, out var baselineHash))
            {
                var currentHash = string.Equals(cf.Status, "D", StringComparison.Ordinal)
                    || string.Equals(cf.Sha256, "(deleted)", StringComparison.Ordinal)
                        ? string.Empty
                        : (cf.Sha256 ?? string.Empty);
                if (string.Equals(currentHash, baselineHash, StringComparison.Ordinal))
                {
                    continue;
                }
            }

            filtered.Add(cf);
        }

        return filtered;
    }

    private static WorkflowGateCheckResult EvaluateBuiltInDeterministicCheck(
        string name,
        string checkId,
        IReadOnlyList<WorkflowChangedFile> changedFiles,
        IReadOnlyDictionary<string, string> fileHashes,
        string diffText)
    {
        switch (checkId.Trim().ToLowerInvariant())
        {
            case "require-changes":
                var hasChanges = changedFiles.Count > 0 || fileHashes.Count > 0;
                return new WorkflowGateCheckResult(name, hasChanges, hasChanges ? "已检测到受控变更产物" : "未检测到任何变更或目标产物");

            case "no-conflict-markers":
                var hasConflict = diffText.Contains("<<<<<<<", StringComparison.Ordinal)
                    || diffText.Contains("=======", StringComparison.Ordinal)
                    || diffText.Contains(">>>>>>>", StringComparison.Ordinal);
                return new WorkflowGateCheckResult(name, !hasConflict, hasConflict ? "Diff 中检测到未解决合并冲突标记" : "未检测到合并冲突标记");

            case "file-sha256-integrity":
                var ok = fileHashes.Values.All(v => !string.IsNullOrWhiteSpace(v));
                return new WorkflowGateCheckResult(name, ok, ok ? $"已完成 {fileHashes.Count} 个文件的 SHA-256 校验" : "存在缺失 SHA-256 的文件");

            default:
                return new WorkflowGateCheckResult(name, false, $"已拦截未在内置白名单中的 Gate 检查项：{checkId}");
        }
    }

    private async Task BindStepExecutionSessionAsync(
        string runId,
        string stepId,
        string attemptId,
        string executionSessionId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(executionSessionId))
        {
            return;
        }

        var normalizedSessionId = executionSessionId.Trim();
        var now = DateTimeOffset.UtcNow;
        var updated = await _store.MutateSyncAsync(runId, r => r with
        {
            Steps = r.Steps.Select(s =>
            {
                if (!string.Equals(s.StepId, stepId, StringComparison.Ordinal))
                {
                    return s;
                }

                var updatedAttempts = s.Attempts.Select(a =>
                    string.Equals(a.AttemptId, attemptId, StringComparison.Ordinal)
                        ? a with { ExecutionSessionId = normalizedSessionId }
                        : a).ToList();

                return s with
                {
                    ExecutionSessionId = normalizedSessionId,
                    Attempts = updatedAttempts
                };
            }).ToList(),
            UpdatedAtUtc = now
        }, cancellationToken).ConfigureAwait(false);

        PublishWorkflowUpdated(updated);
    }

    private async Task ReportStepActivityAsync(
        string runId,
        string stepId,
        string attemptId,
        WorkflowStepActivityUpdate activity,
        CancellationToken cancellationToken)
    {
        if (activity is null)
        {
            return;
        }

        var mutated = false;
        var updated = await _store.MutateSyncAsync(runId, r =>
        {
            var target = r.Steps.FirstOrDefault(s => string.Equals(s.StepId, stepId, StringComparison.Ordinal));
            if (target is null
                || target.Status != WorkflowStepStatuses.Running
                || !string.Equals(target.ActiveAttemptId, attemptId, StringComparison.Ordinal))
            {
                return r;
            }

            mutated = true;
            var recentOps = activity.RecentOperations is { Count: > 0 }
                ? activity.RecentOperations.TakeLast(5).ToList()
                : target.RecentOperations;

            IReadOnlyList<string>? modifiedFiles = target.ModifiedFiles;
            if (activity.ModifiedFiles is { Count: > 0 })
            {
                var merged = new List<string>();
                var seen = new HashSet<string>(PathComparer);
                if (target.ModifiedFiles is { Count: > 0 })
                {
                    foreach (var p in target.ModifiedFiles)
                    {
                        if (!string.IsNullOrWhiteSpace(p) && seen.Add(p) && merged.Count < 20)
                        {
                            merged.Add(p);
                        }
                    }
                }

                foreach (var p in activity.ModifiedFiles)
                {
                    if (!string.IsNullOrWhiteSpace(p) && seen.Add(p) && merged.Count < 20)
                    {
                        merged.Add(p);
                    }
                }

                modifiedFiles = merged.Count > 0 ? merged : null;
            }

            var updatedSteps = r.Steps.Select(s => string.Equals(s.StepId, stepId, StringComparison.Ordinal)
                ? s with
                {
                    LastActivityAtUtc = activity.LastActivityAtUtc,
                    CurrentAction = string.IsNullOrWhiteSpace(activity.CurrentAction) ? s.CurrentAction : activity.CurrentAction,
                    LastToolCall = string.IsNullOrWhiteSpace(activity.LastToolCall) ? s.LastToolCall : activity.LastToolCall,
                    ToolCallCount = Math.Max(s.ToolCallCount, activity.ToolCallCount),
                    RecentOperations = recentOps,
                    ModifiedFiles = modifiedFiles
                }
                : s).ToList();

            return r with
            {
                Steps = updatedSteps,
                UpdatedAtUtc = activity.LastActivityAtUtc
            };
        }, cancellationToken).ConfigureAwait(false);

        if (mutated)
        {
            PublishWorkflowUpdated(updated);
        }
    }

    private static List<StepAttempt> UpsertStepAttempt(IReadOnlyList<StepAttempt> existing, StepAttempt attempt)
    {
        var list = new List<StepAttempt>(existing.Count + 1);
        var replaced = false;
        foreach (var item in existing)
        {
            if (string.Equals(item.AttemptId, attempt.AttemptId, StringComparison.Ordinal))
            {
                list.Add(attempt with
                {
                    AttemptNumber = item.AttemptNumber,
                    ExecutionSessionId = attempt.ExecutionSessionId ?? item.ExecutionSessionId,
                    StartedAtUtc = item.StartedAtUtc
                });
                replaced = true;
            }
            else
            {
                list.Add(item);
            }
        }

        if (!replaced)
        {
            list.Add(attempt with { AttemptNumber = existing.Count + 1 });
        }

        return list;
    }

    private void PublishWorkflowUpdated(WorkflowRun run)
    {
        if (_runSignals.TryGetValue(run.RunId, out var signal))
        {
            signal.Pulse();
        }

        try
        {
            _runUpdatedCallback?.Invoke(run);
        }
        catch
        {
        }

        PublishEvent("workflow.updated", new { run });
    }

    private void PublishEvent(string type, object payload)
    {
        try
        {
            _eventPublisher?.Invoke(type, payload);
        }
        catch
        {
        }
    }

    private sealed class RunSignal
    {
        private readonly object _gate = new();
        private TaskCompletionSource<bool> _tcs = CreatePending();
        private long _version;

        public long Version => Volatile.Read(ref _version);

        public void Pulse()
        {
            TaskCompletionSource<bool> toComplete;
            lock (_gate)
            {
                Volatile.Write(ref _version, _version + 1);
                toComplete = _tcs;
                _tcs = CreatePending();
            }

            toComplete.TrySetResult(true);
        }

        public async Task WaitAsync(long expectedVersion, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Task waitTask;
            lock (_gate)
            {
                if (Volatile.Read(ref _version) != expectedVersion)
                {
                    return;
                }

                waitTask = _tcs.Task;
            }

            try
            {
                await waitTask.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
        }

        private static TaskCompletionSource<bool> CreatePending() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
