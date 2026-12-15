using System.Text.Json.Serialization;
using BDTool.Orchestration.Workbench;

namespace BDTool.Orchestration.Workflow;

/// <summary>工作流步骤类型常量。</summary>
public static class WorkflowStepTypes
{
    public const string Plan = "plan";
    public const string Explore = "explore";
    public const string Execute = "execute";
    public const string Gate = "gate";
    public const string Review = "review";
    public const string Approve = "approve";
    public const string Merge = "merge";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Plan, Explore, Execute, Gate, Review, Approve, Merge
    };
}

/// <summary>步骤能力意图常量。</summary>
public static class WorkflowCapabilityIntents
{
    public const string ReadOnly = "ReadOnly";
    public const string CodeWrite = "CodeWrite";
    public const string UnityEditorWrite = "UnityEditorWrite";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        ReadOnly, CodeWrite, UnityEditorWrite
    };
}

/// <summary>步骤隔离模式常量。</summary>
public static class WorkflowIsolationModes
{
    public const string SharedReadOnly = "SharedReadOnly";
    public const string GitWorktree = "GitWorktree";
    public const string EditorExclusive = "EditorExclusive";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        SharedReadOnly, GitWorktree, EditorExclusive
    };
}

/// <summary>工作流运行态常量。</summary>
public static class WorkflowRunStatuses
{
    public const string Pending = "Pending";
    public const string Running = "Running";
    public const string PausedForHuman = "PausedForHuman";
    public const string Completed = "Completed";
    public const string Failed = "Failed";
    public const string Cancelled = "Cancelled";
}

/// <summary>工作流步骤运行态常量。</summary>
public static class WorkflowStepStatuses
{
    public const string Pending = "Pending";
    public const string Ready = "Ready";
    public const string Running = "Running";
    public const string WaitingApproval = "WaitingApproval";
    public const string Passed = "Passed";
    public const string Failed = "Failed";
    public const string PausedForHuman = "PausedForHuman";
    public const string Cancelled = "Cancelled";
    public const string Skipped = "Skipped";
}

/// <summary>步骤尝试状态常量。</summary>
public static class WorkflowAttemptStatuses
{
    public const string Running = "Running";
    public const string Completed = "Completed";
    public const string Failed = "Failed";
    public const string Rejected = "Rejected";
    public const string Cancelled = "Cancelled";
}

/// <summary>工作流目录定义。</summary>
public sealed record WorkflowDefinition
{
    public required string WorkflowId { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = string.Empty;
    public string Category { get; init; } = "general";
    public string Version { get; init; } = "1.0.0";
    public int MaxFanOutDepth { get; init; } = 1;
    public required IReadOnlyList<WorkflowStepDefinition> Steps { get; init; }
}

/// <summary>工作流步骤定义。</summary>
public sealed record WorkflowStepDefinition
{
    public required string StepId { get; init; }
    public required string Title { get; init; }
    public required string StepType { get; init; }
    public List<string> DependsOn { get; init; } = [];
    public string CapabilityIntent { get; init; } = WorkflowCapabilityIntents.ReadOnly;
    public string IsolationMode { get; init; } = WorkflowIsolationModes.SharedReadOnly;
    public int MaxRetries { get; init; } = 2;
    public bool AllowFanOut { get; init; }
    public string? RolePresetId { get; init; }
    public string Description { get; init; } = string.Empty;
    public WorkflowGateSpec? GateSpec { get; init; }
}

/// <summary>零 LLM Gate 确定性校验配置。</summary>
public sealed record WorkflowGateSpec
{
    public bool RequireChangesOrTargets { get; init; }
    public bool ComputeFileHashes { get; init; } = true;
    public bool CollectGitDiff { get; init; } = true;
    public List<string> RequiredPaths { get; init; } = [];
    public List<string> ForbiddenPatterns { get; init; } = [];
    public List<string> CheckCommands { get; init; } = [];
}

/// <summary>工作流运行实例（持久化根对象）。</summary>
public sealed record WorkflowRun
{
    public int SchemaVersion { get; init; } = 1;
    public required string RunId { get; init; }
    public required string WorkflowId { get; init; }
    public required string WorkflowName { get; init; }
    public required string WorkspaceId { get; init; }
    public required string ProjectPath { get; init; }
    public string? SeatId { get; init; }
    public string? Model { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? StepModels { get; init; }
    public required string Objective { get; init; }
    public string Status { get; init; } = WorkflowRunStatuses.Pending;
    public string? BlockedReason { get; init; }
    public string? CurrentStepId { get; init; }
    public bool AutoMerge { get; init; }
    public List<string> TargetFiles { get; init; } = [];
    public List<WorkflowGateCheckSpecOverride> CustomGateChecks { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? BaselineDirtyHashes { get; init; }
    public List<StepNode> Steps { get; init; } = [];
    public Dictionary<string, WorkflowRequestReceipt> RequestReceipts { get; init; } = new(StringComparer.Ordinal);
    public DateTimeOffset CreatedAtUtc { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }
    public DateTimeOffset? CompletedAtUtc { get; init; }
}

/// <summary>步骤运行期间最近一次工具调用记录。</summary>
public sealed record WorkflowRecentOperation(
    string ToolName,
    string Status,
    DateTimeOffset TimestampUtc,
    int? DurationMs = null);

/// <summary>步骤执行期间的实时进度心跳上报。</summary>
public sealed record WorkflowStepActivityUpdate(
    DateTimeOffset LastActivityAtUtc,
    string? CurrentAction,
    string? LastToolCall,
    int ToolCallCount,
    IReadOnlyList<WorkflowRecentOperation>? RecentOperations = null,
    IReadOnlyList<string>? ModifiedFiles = null);

/// <summary>工作流无损暂停并交还主对话的结果。</summary>
public sealed record WorkflowHandoffResult(
    WorkflowRun Run,
    string? PausedStepId,
    IReadOnlyList<string> ModifiedFiles,
    IReadOnlyList<WorkflowRecentOperation> RecentOperations,
    Dictionary<string, string> UpstreamSummaries,
    string? PartialOutput);

/// <summary>运行时步骤节点状态。</summary>
public sealed record StepNode
{
    public required string StepId { get; init; }
    public required string Title { get; init; }
    public required string StepType { get; init; }
    public List<string> DependsOn { get; init; } = [];
    public string CapabilityIntent { get; init; } = WorkflowCapabilityIntents.ReadOnly;
    public string IsolationMode { get; init; } = WorkflowIsolationModes.SharedReadOnly;
    public int MaxRetries { get; init; } = 2;
    public bool AllowFanOut { get; init; }
    public string? RolePresetId { get; init; }
    public string Description { get; init; } = string.Empty;
    public WorkflowGateSpec? GateSpec { get; init; }
    public string Status { get; init; } = WorkflowStepStatuses.Pending;
    public string? AssignedSeatId { get; init; }
    public string? ExecutionSessionId { get; init; }
    public string? AssignedModel { get; init; }
    public string? WorktreePath { get; init; }
    public string? WorktreeBranch { get; init; }
    public string? WorktreeBaseCommit { get; init; }
    public string? WorktreeDegradedReason { get; init; }
    public string? MergedCommitSha { get; init; }
    public int RetryCount { get; init; }
    public int ReviewRejectionCount { get; init; }
    public string? LastFeedback { get; init; }
    public string? ActiveAttemptId { get; init; }
    public StepCheckpoint? LatestCheckpoint { get; init; }
    public List<StepAttempt> Attempts { get; init; } = [];
    public List<WorkflowFanOutBranch> FanOutBranches { get; init; } = [];
    public DateTimeOffset? StartedAtUtc { get; init; }
    public DateTimeOffset? CompletedAtUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? LastActivityAtUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CurrentAction { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LastToolCall { get; init; }
    public int ToolCallCount { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<WorkflowRecentOperation>? RecentOperations { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ModifiedFiles { get; init; }
}

/// <summary>单步执行尝试记录。</summary>
public sealed record StepAttempt
{
    public required string AttemptId { get; init; }
    public int AttemptNumber { get; init; }
    public required string StepId { get; init; }
    public string? SeatId { get; init; }
    public string? ExecutionSessionId { get; init; }
    public string? Model { get; init; }
    public required string RequestId { get; init; }
    public string TriggerKind { get; init; } = "auto";
    public string Status { get; init; } = WorkflowAttemptStatuses.Running;
    public string? Summary { get; init; }
    public string? ErrorMessage { get; init; }
    public WorkbenchHttpLayerDto? HttpLayer { get; init; }
    public WorkbenchStreamLayerDto? StreamLayer { get; init; }
    public WorkbenchContentLayerDto? ContentLayer { get; init; }
    public StepCheckpoint? Checkpoint { get; init; }
    public DateTimeOffset StartedAtUtc { get; init; }
    public DateTimeOffset? CompletedAtUtc { get; init; }
}

/// <summary>单步检查点：保存输入快照、幂等键、产物/diff/sha256 及三层错误证据。</summary>
public sealed record StepCheckpoint
{
    public required string CheckpointId { get; init; }
    public required string StepId { get; init; }
    public required string AttemptId { get; init; }
    public required string IdempotencyKey { get; init; }
    public required WorkflowStepInputSnapshot InputSnapshot { get; init; }
    public List<WorkflowArtifactEntry> Artifacts { get; init; } = [];
    public string? DiffText { get; init; }
    public List<WorkflowChangedFile> ChangedFiles { get; init; } = [];
    public string? Sha256 { get; init; }
    public Dictionary<string, string> FileHashes { get; init; } = new(StringComparer.Ordinal);
    public bool? GatePassed { get; init; }
    public List<WorkflowGateCheckResult> GateChecks { get; init; } = [];
    public string? ReviewDecision { get; init; }
    public string? ReviewFeedback { get; init; }
    public string? ApprovalStatus { get; init; }
    public string? ApprovalFeedback { get; init; }
    public string? MergedCommitSha { get; init; }
    public WorkbenchHttpLayerDto? HttpLayer { get; init; }
    public WorkbenchStreamLayerDto? StreamLayer { get; init; }
    public WorkbenchContentLayerDto? ContentLayer { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; }
}

/// <summary>步骤输入快照（用于单步 Checkpoint 幂等重试与 Review 客观输入）。</summary>
public sealed record WorkflowStepInputSnapshot
{
    public required string Objective { get; init; }
    public string EffectiveWorkingDirectory { get; init; } = string.Empty;
    public string? Feedback { get; init; }
    public string? Model { get; init; }
    public List<string> TargetFiles { get; init; } = [];
    public Dictionary<string, string> DependencySummaries { get; init; } = new(StringComparer.Ordinal);
    public List<WorkflowArtifactEntry> PackedArtifacts { get; init; } = [];
    public int FanOutDepth { get; init; }
}

/// <summary>客观产物条目。</summary>
public sealed record WorkflowArtifactEntry(
    string Kind,
    string Path,
    string Sha256,
    long SizeBytes = 0,
    string? Summary = null);

/// <summary>工作区或 Worktree 变更文件信息。</summary>
public sealed record WorkflowChangedFile(
    string Path,
    string Status,
    string Sha256,
    int Additions = 0,
    int Deletions = 0,
    bool Untracked = false);

/// <summary>Gate 确定性单项检查结果。</summary>
public sealed record WorkflowGateCheckResult(
    string Name,
    bool Passed,
    string Message,
    string? Detail = null);

/// <summary>自定义 Gate 检查覆盖配置。</summary>
public sealed record WorkflowGateCheckSpecOverride(
    string Name,
    string Command);

/// <summary>1 层扇出分支任务规格。</summary>
public sealed record WorkflowFanOutTaskSpec(
    string BranchId,
    string Title,
    string Objective,
    List<string>? TargetFiles = null,
    int RequestedDepth = 1);

/// <summary>1 层扇出子分支执行状态。</summary>
public sealed record WorkflowFanOutBranch
{
    public required string BranchId { get; init; }
    public required string Title { get; init; }
    public required string Objective { get; init; }
    public int Depth { get; init; } = 1;
    public string Status { get; init; } = WorkflowStepStatuses.Pending;
    public string? WorktreePath { get; init; }
    public string? WorktreeBranch { get; init; }
    public string? WorktreeBaseCommit { get; init; }
    public string? WorktreeDegradedReason { get; init; }
    public string? Summary { get; init; }
    public string? ErrorMessage { get; init; }
    public List<WorkflowChangedFile> ChangedFiles { get; init; } = [];
    public string? DiffText { get; init; }
}

/// <summary>幂等请求回执。</summary>
public sealed record WorkflowRequestReceipt(
    string RequestId,
    string Action,
    string? StepId,
    string? Model,
    bool? Approved,
    DateTimeOffset RecordedAtUtc);

/// <summary>能力前置路由候选席位描述。</summary>
public sealed record WorkflowSeatCandidate(
    string SeatId,
    string Title,
    string WorkspaceId,
    string BackendId,
    string PermissionMode,
    string? Model,
    IReadOnlySet<string> Capabilities,
    bool Archived = false,
    bool Running = false,
    string? RolePresetId = null);

/// <summary>步骤 Diff 查询返回 DTO。</summary>
public sealed record WorkflowStepDiffResult(
    string DiffText,
    List<WorkflowChangedFile> ChangedFiles,
    string? StepId = null,
    string? WorktreePath = null,
    bool IsGitRepository = true,
    string? DegradedMessage = null);

/// <summary>创建工作流运行实例请求。</summary>
public sealed record WorkflowCreateRequest
{
    public required string WorkflowId { get; init; }
    public required string WorkspaceId { get; init; }
    public required string ProjectPath { get; init; }
    public string? SeatId { get; init; }
    public string? Model { get; init; }
    public IReadOnlyDictionary<string, string>? StepModels { get; init; }
    public required string Objective { get; init; }
    public bool AutoStart { get; init; } = true;
    public bool AutoMerge { get; init; }
    public string? RequestId { get; init; }
    public List<string>? TargetFiles { get; init; }
    public List<WorkflowGateCheckSpecOverride>? GateChecks { get; init; }
}

/// <summary>步骤执行上下文请求。</summary>
public sealed record WorkflowStepExecutionRequest
{
    public required WorkflowRun Run { get; init; }
    public required StepNode Step { get; init; }
    public required StepAttempt Attempt { get; init; }
    public required string EffectiveWorkingDirectory { get; init; }
    public required WorkflowStepInputSnapshot InputSnapshot { get; init; }
    public WorkflowSeatCandidate? TargetSeat { get; init; }
    public bool IsReadOnly { get; init; }
    public int FanOutDepth { get; init; }
    public WorkflowFanOutBranch? FanOutBranch { get; init; }
    public IReadOnlyList<WorkflowArtifactEntry> PackedArtifacts { get; init; } = [];

    /// <summary>执行器创建隔离执行会话后立即回调，用于持久化 ExecutionSessionId 与 UpdatedAtUtc。</summary>
    [JsonIgnore]
    public Func<string, CancellationToken, Task>? ReportExecutionSessionAsync { get; init; }

    /// <summary>执行器在步骤执行期间上报实时进度心跳、最近工具操作与已修改文件列表。</summary>
    [JsonIgnore]
    public Func<WorkflowStepActivityUpdate, CancellationToken, Task>? ReportStepActivityAsync { get; init; }
}

/// <summary>步骤执行结果。</summary>
public sealed record WorkflowStepExecutionResult
{
    public bool Succeeded { get; init; }
    public string? Summary { get; init; }
    public string? OutputText { get; init; }
    public string? ErrorMessage { get; init; }
    public WorkbenchHttpLayerDto? HttpLayer { get; init; }
    public WorkbenchStreamLayerDto? StreamLayer { get; init; }
    public WorkbenchContentLayerDto? ContentLayer { get; init; }
    public List<string> ChangedPaths { get; init; } = [];
    public List<WorkflowArtifactEntry> Artifacts { get; init; } = [];
    public string? ReviewDecision { get; init; }
    public string? ReviewFeedback { get; init; }
    public List<WorkflowFanOutTaskSpec> FanOutTasks { get; init; } = [];
}

/// <summary>工作流步骤执行器接口（用于接入真实工作台席位/LLM 或测试替身）。</summary>
public interface IWorkflowStepExecutor
{
    Task<WorkflowStepExecutionResult> ExecuteStepAsync(
        WorkflowStepExecutionRequest request,
        CancellationToken cancellationToken);
}

/// <summary>零 LLM Gate 附加确定性检查接口。</summary>
public interface IWorkflowGateEvaluator
{
    Task<IReadOnlyList<WorkflowGateCheckResult>> EvaluateAsync(
        WorkflowRun run,
        StepNode gateStep,
        StepNode? executeStep,
        string effectiveWorkingDirectory,
        CancellationToken cancellationToken);
}

/// <summary>工作流精简步骤摘要（用于 compact=true 视图，避免返回冗余快照与历史详情）。</summary>
public sealed record WorkflowCompactStepSummary(
    string StepId,
    string Title,
    string StepType,
    string Status,
    string? AssignedSeatId,
    string? ExecutionSessionId,
    string? AssignedModel,
    int AttemptCount,
    string? ConclusionSummary,
    IReadOnlyList<string> ArtifactPaths,
    string? ErrorSummary,
    int TotalArtifactCount = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? LastActivityAtUtc = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CurrentAction = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LastToolCall = null,
    int ToolCallCount = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<WorkflowRecentOperation>? RecentOperations = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? ModifiedFiles = null);

/// <summary>工作流精简运行摘要（用于 compact=true 视图）。</summary>
public sealed record WorkflowCompactRunSummary(
    string RunId,
    string WorkflowId,
    string WorkflowName,
    string Status,
    string? CurrentStepId,
    string? BlockedReason,
    string? DispatcherSeatId,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    IReadOnlyList<WorkflowCompactStepSummary> Steps);

/// <summary>将完整 WorkflowRun 投影为低载荷 compact 摘要的工具类。</summary>
public static class WorkflowCompactProjector
{
    public const int MaxCompactArtifactPaths = 20;
    private const int MaxSummaryLength = 320;

    public static WorkflowCompactRunSummary ProjectRun(WorkflowRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        var steps = run.Steps.Select(ProjectStep).ToList();
        return new WorkflowCompactRunSummary(
            RunId: run.RunId,
            WorkflowId: run.WorkflowId,
            WorkflowName: run.WorkflowName,
            Status: run.Status,
            CurrentStepId: run.CurrentStepId,
            BlockedReason: Truncate(run.BlockedReason, MaxSummaryLength),
            DispatcherSeatId: run.SeatId,
            UpdatedAtUtc: run.UpdatedAtUtc,
            CompletedAtUtc: run.CompletedAtUtc,
            Steps: steps);
    }

    public static WorkflowCompactStepSummary ProjectStep(StepNode step)
    {
        ArgumentNullException.ThrowIfNull(step);
        var lastAttempt = step.Attempts.LastOrDefault();
        var conclusion = lastAttempt?.Summary
            ?? step.LatestCheckpoint?.ReviewFeedback
            ?? step.LatestCheckpoint?.ApprovalStatus;
        var error = lastAttempt?.ErrorMessage ?? step.LastFeedback;

        var artifactPaths = new List<string>(MaxCompactArtifactPaths);
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        if (step.LatestCheckpoint is { } cp)
        {
            void TryAddPath(string? path)
            {
                if (!string.IsNullOrWhiteSpace(path) && seenPaths.Add(path) && artifactPaths.Count < MaxCompactArtifactPaths)
                {
                    artifactPaths.Add(path);
                }
            }

            foreach (var artifact in cp.Artifacts)
            {
                if (!string.Equals(artifact.Kind, "file-sha256", StringComparison.Ordinal))
                {
                    TryAddPath(artifact.Path);
                }
            }

            foreach (var artifact in cp.Artifacts)
            {
                if (string.Equals(artifact.Kind, "file-sha256", StringComparison.Ordinal))
                {
                    TryAddPath(artifact.Path);
                }
            }

            foreach (var changed in cp.ChangedFiles)
            {
                TryAddPath(changed.Path);
            }
        }

        return new WorkflowCompactStepSummary(
            StepId: step.StepId,
            Title: step.Title,
            StepType: step.StepType,
            Status: step.Status,
            AssignedSeatId: step.AssignedSeatId,
            ExecutionSessionId: step.ExecutionSessionId ?? lastAttempt?.ExecutionSessionId,
            AssignedModel: step.AssignedModel,
            AttemptCount: step.Attempts.Count,
            ConclusionSummary: Truncate(conclusion, MaxSummaryLength),
            ArtifactPaths: artifactPaths,
            ErrorSummary: Truncate(error, MaxSummaryLength),
            TotalArtifactCount: seenPaths.Count,
            LastActivityAtUtc: step.LastActivityAtUtc,
            CurrentAction: Truncate(step.CurrentAction, 160),
            LastToolCall: step.LastToolCall,
            ToolCallCount: step.ToolCallCount,
            RecentOperations: step.RecentOperations,
            ModifiedFiles: step.ModifiedFiles);
    }

    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength] + "...";
    }
}
