using System;
using System.Collections.Generic;

namespace BDTool.Contracts.Formation
{
    /// <summary>
    /// 编队持久化根。状态文件由唯一写入者原子替换；RequestReceipts 用于幂等重放。
    /// </summary>
    public sealed class FormationData
    {
        public int SchemaVersion { get; set; } = 1;
        public string Id { get; set; } = string.Empty;
        public string Objective { get; set; } = string.Empty;
        public string Status { get; set; } = FormationStatuses.InProgress;
        public int RequirementVersion { get; set; } = 1;
        public string CreationMode { get; set; } = DispatchModes.Manual;
        public string BlockedReason { get; set; } = string.Empty;
        public FormationBudgetData Budget { get; set; } = new FormationBudgetData();
        public List<FormationSeatData> Seats { get; set; } = new List<FormationSeatData>();
        public List<FormationTaskData> Tasks { get; set; } = new List<FormationTaskData>();
        public List<FormationArtifactData> Artifacts { get; set; } = new List<FormationArtifactData>();
        public List<FormationSessionAuthorizationData> SessionAuthorizations { get; set; } =
            new List<FormationSessionAuthorizationData>();
        public Dictionary<string, FormationRequestReceiptData> RequestReceipts { get; set; } =
            new Dictionary<string, FormationRequestReceiptData>(StringComparer.Ordinal);
        public List<string> BaselineDirtyPaths { get; set; } = new List<string>();
        public Dictionary<string, string> BaselineDirtyHashes { get; set; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public List<FormationHandoffItem> Handoffs { get; set; } = new List<FormationHandoffItem>();
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
    }

    /// <summary>M7 默认预算。下级只能继承或收窄。</summary>
    public sealed class FormationBudgetData
    {
        public int SubagentMax { get; set; } = 2;
        public int SessionMax { get; set; }
        public int CrossAgentMax { get; set; }
        public int TreeSessionMax { get; set; } = 3;
        public int MaxDepth { get; set; } = 2;
        public int TimeoutMinutes { get; set; } = 60;
        public int ReviewRetryMax { get; set; } = 2;
    }

    /// <summary>编队席位。仅宿主真实返回的身份可写入 AgentId/SessionId。</summary>
    public sealed class FormationSeatData
    {
        public string Id { get; set; } = string.Empty;
        public string Role { get; set; } = SeatRoles.Executor;
        public string DisplayName { get; set; } = string.Empty;
        public string DispatchMode { get; set; } = DispatchModes.Manual;
        public string AgentId { get; set; } = string.Empty;
        public string SessionId { get; set; } = string.Empty;
        public string AgentProfile { get; set; } = string.Empty;
        public string Model { get; set; } = string.Empty;
        public string Effort { get; set; } = string.Empty;
        public FormationWorkspaceData Workspace { get; set; } = new FormationWorkspaceData();
        public int SubagentMax { get; set; }
        public string ActiveTaskId { get; set; } = string.Empty;
    }

    /// <summary>项目内访问范围；WritePaths 统一保存为 POSIX 项目相对路径。</summary>
    public sealed class FormationWorkspaceData
    {
        public string Access { get; set; } = WorkspaceAccesses.Read;
        public List<string> WritePaths { get; set; } = new List<string>();
    }

    /// <summary>可人工推进的工作单元及其完整 Attempt/Submission/Review 历史。</summary>
    public sealed class FormationTaskData
    {
        public string Id { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Objective { get; set; } = string.Empty;
        public string Instructions { get; set; } = string.Empty;
        public string Acceptance { get; set; } = string.Empty;
        public string ExecutorSeatId { get; set; } = string.Empty;
        public string ReviewerSeatId { get; set; } = string.Empty;
        public FormationWorkspaceData Workspace { get; set; } = new FormationWorkspaceData();
        public string State { get; set; } = FormationTaskStates.Ready;
        public string? StateBeforeTimeout { get; set; }
        public List<string> DependsOn { get; set; } = new List<string>();
        public List<FormationTaskCheckpointData> Checkpoints { get; set; } = new List<FormationTaskCheckpointData>();
        public int ReviewRetryMax { get; set; } = 2;
        public int ReviewFailureCount { get; set; }
        public List<FormationAttemptData> Attempts { get; set; } = new List<FormationAttemptData>();
        public List<FormationSubmissionData> Submissions { get; set; } =
            new List<FormationSubmissionData>();
        public List<FormationReviewData> Reviews { get; set; } = new List<FormationReviewData>();
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
    }

    /// <summary>任务断点检查点，用于单轮工具预算中断后的无损续接。</summary>
    public sealed class FormationTaskCheckpointData
    {
        public string Id { get; set; } = string.Empty;
        public string Step { get; set; } = string.Empty;
        public string Status { get; set; } = "completed";
        public string Summary { get; set; } = string.Empty;
        public List<string> Files { get; set; } = new List<string>();
        public string ActivityId { get; set; } = string.Empty;
        public string ActorId { get; set; } = string.Empty;
        public DateTimeOffset RecordedAt { get; set; }
    }

    /// <summary>一次派发请求。Dispatching 仅表示申请已创建，不表示 Agent 已运行。</summary>
    public sealed class FormationAttemptData
    {
        public string Id { get; set; } = string.Empty;
        public string RequestId { get; set; } = string.Empty;
        public string Kind { get; set; } = "Execute";
        public string DispatchMode { get; set; } = DispatchModes.Manual;
        public string AgentId { get; set; } = string.Empty;
        public string SessionId { get; set; } = string.Empty;
        public string State { get; set; } = AttemptStates.Dispatching;
        public string InitialState { get; set; } = string.Empty;
        public List<FormationFileFingerprint> InputFingerprints { get; set; } = new();
        public string? StartRequestId { get; set; }
        public string DispatchId { get; set; } = string.Empty;
        public string ActorKind { get; set; } = FormationActorKinds.Human;
        public string ActorId { get; set; } = string.Empty;
        public DateTimeOffset StartedAt { get; set; }
        public DateTimeOffset? BoundAt { get; set; }
        public string BindingEvidence { get; set; } = string.Empty;
        public FormationHostAttestationData? BindingAttestation { get; set; }
        public string SessionAuthorizationId { get; set; } = string.Empty;
        public int EffectiveSubagentMax { get; set; }
        public int EffectiveMaxDepth { get; set; }
        public DateTimeOffset? CancellationRequestedAt { get; set; }
        public string CancellationEvidence { get; set; } = string.Empty;
        public DateTimeOffset? CompletedAt { get; set; }
        public string FailureCode { get; set; } = string.Empty;
    }

    /// <summary>执行者提交的结果摘要、变更范围和未验证项。</summary>
    public sealed class FormationSubmissionData
    {
        public string Id { get; set; } = string.Empty;
        public string AttemptId { get; set; } = string.Empty;
        public string RequestId { get; set; } = string.Empty;
        public string ActorKind { get; set; } = FormationActorKinds.Human;
        public string ActorId { get; set; } = string.Empty;
        public string AttributedAgentId { get; set; } = string.Empty;
        public FormationHostResultReferenceData? HostResult { get; set; }
        public string Summary { get; set; } = string.Empty;
        public List<string> ChangedPaths { get; set; } = new List<string>();
        public List<string> ActivityIds { get; set; } = new List<string>();
        public List<string> TestJobIds { get; set; } = new List<string>();
        public List<string> ArtifactPaths { get; set; } = new List<string>();
        public List<FormationArtifactData> Artifacts { get; set; } = new List<FormationArtifactData>();
        public List<FormationFileFingerprint> FileFingerprints { get; set; } =
            new List<FormationFileFingerprint>();
        public List<string> Unverified { get; set; } = new List<string>();
        public DateTimeOffset CreatedAt { get; set; }
    }

    /// <summary>Reviewer 的结构化审核，失败审核必须保留并要求新轮次返工。</summary>
    public sealed class FormationReviewData
    {
        public string Id { get; set; } = string.Empty;
        public string SubmissionId { get; set; } = string.Empty;
        public string RequestId { get; set; } = string.Empty;
        public string ActorKind { get; set; } = FormationActorKinds.Human;
        public string ActorId { get; set; } = string.Empty;
        public string ReviewerSeatId { get; set; } = string.Empty;
        public bool Passed { get; set; }
        public FormationEvidenceVerificationData? EvidenceVerification { get; set; }
        public List<FormationReviewIssueData> Issues { get; set; } =
            new List<FormationReviewIssueData>();
        public List<string> MissingEvidence { get; set; } = new List<string>();
        public string Feedback { get; set; } = string.Empty;
        public string ReworkInstruction { get; set; } = string.Empty;
        public DateTimeOffset CreatedAt { get; set; }
    }

    public sealed class FormationReviewIssueData
    {
        public string Severity { get; set; } = ReviewSeverities.Error;
        public string Message { get; set; } = string.Empty;
        public string Evidence { get; set; } = string.Empty;
    }

    /// <summary>提交或编队级证据引用；不在这里读取文件内容。</summary>
    public sealed class FormationArtifactData
    {
        public string Kind { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
    }

    /// <summary>待消费的席位交接项（执行/审核/返工）。</summary>
    public sealed class FormationHandoffItem
    {
        public string Id { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
        public string TaskId { get; set; } = string.Empty;
        public string TaskTitle { get; set; } = string.Empty;
        public string FromSeatId { get; set; } = string.Empty;
        public string TargetSeatId { get; set; } = string.Empty;
        public string SubmissionId { get; set; } = string.Empty;
        public string ReviewId { get; set; } = string.Empty;
        public string ReworkInstruction { get; set; } = string.Empty;
        public bool Consumed { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset? ConsumedAt { get; set; }
    }

    /// <summary>提交时采集的文件内容指纹，用于基线排除与真实变更归因。</summary>
    public sealed class FormationFileFingerprint
    {
        public string Path { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        public DateTimeOffset CapturedAt { get; set; }
    }

    /// <summary>Coordinator 对宿主返回事实的声明；BDTool 记录但不宣称独立验证。</summary>
    public sealed class FormationHostAttestationData
    {
        public string HostId { get; set; } = string.Empty;
        public string ToolCallId { get; set; } = string.Empty;
        public DateTimeOffset CapturedAt { get; set; }
        public string RawResultSha256 { get; set; } = string.Empty;
        public string Evidence { get; set; } = string.Empty;
    }

    /// <summary>一次 Session 创建的显式用户授权及其可审计范围。</summary>
    public sealed class FormationSessionAuthorizationData
    {
        public string Id { get; set; } = string.Empty;
        public string RequestId { get; set; } = string.Empty;
        public string AuthorizedBy { get; set; } = string.Empty;
        public DateTimeOffset GrantedAt { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; }
        public string Scope { get; set; } = string.Empty;
        public string SourceQuote { get; set; } = string.Empty;
    }

    /// <summary>Coordinator 从宿主读取结果时记录的来源引用。</summary>
    public sealed class FormationHostResultReferenceData
    {
        public string HostId { get; set; } = string.Empty;
        public string ThreadId { get; set; } = string.Empty;
        public string TurnId { get; set; } = string.Empty;
        public string MessageId { get; set; } = string.Empty;
        public DateTimeOffset CollectedAt { get; set; }
        public string ContentSha256 { get; set; } = string.Empty;
        public string AttestedBy { get; set; } = string.Empty;
    }

    /// <summary>持久化幂等回执，防止同一 requestId 被重复执行。</summary>
    public sealed class FormationRequestReceiptData
    {
        public string RequestId { get; set; } = string.Empty;
        public string Command { get; set; } = string.Empty;
        public string EntityId { get; set; } = string.Empty;
        public string PayloadSha256 { get; set; } = string.Empty;
        public DateTimeOffset RecordedAt { get; set; }
    }

    /// <summary>一次成功 mutation 的结果；Replayed 表示 requestId 命中已有回执。</summary>
    public sealed class FormationCommandData
    {
        public string RequestId { get; set; } = string.Empty;
        public FormationData Formation { get; set; } = new FormationData();
        public FormationSpawnRequestData? SpawnRequest { get; set; }
        public bool Replayed { get; set; }
    }

    /// <summary>
    /// 交给 Codex Coordinator 的派发包。应用不执行 spawn；Coordinator 必须调用宿主工具后
    /// 把真实 AgentId 或 SessionId 回填，不能把 canSpawn 当作已经运行。
    /// </summary>
    public sealed class FormationSpawnRequestData
    {
        public bool CanSpawn { get; set; }
        public bool LeafOnly { get; set; } = true;
        public bool UserAuthorizationRequired { get; set; }
        public string SessionAuthorizationId { get; set; } = string.Empty;
        public string DispatchMode { get; set; } = DispatchModes.Native;
        public string FormationId { get; set; } = string.Empty;
        public string TaskId { get; set; } = string.Empty;
        public string AttemptId { get; set; } = string.Empty;
        public string RequestId { get; set; } = string.Empty;
        public int RequirementVersion { get; set; }
        public string AgentProfile { get; set; } = string.Empty;
        public string Model { get; set; } = string.Empty;
        public string Effort { get; set; } = string.Empty;
        public string Prompt { get; set; } = string.Empty;
        public FormationWorkspaceData Workspace { get; set; } = new FormationWorkspaceData();
        public string Acceptance { get; set; } = string.Empty;
        public int MaxSubagents { get; set; }
        public int MaxDepth { get; set; } = 1;
        public int TimeoutMinutes { get; set; }
    }

    public sealed class FormationSummary
    {
        public string Id { get; set; } = string.Empty;
        public string Objective { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public int RequirementVersion { get; set; }
        public int SeatCount { get; set; }
        public int TaskCount { get; set; }
        public int PassedTaskCount { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
    }

    public sealed class FormationListData
    {
        public List<FormationSummary> Formations { get; set; } = new List<FormationSummary>();
    }
}
