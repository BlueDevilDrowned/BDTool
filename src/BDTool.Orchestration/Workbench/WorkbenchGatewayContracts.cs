using System.Text.Json;
using System.Text.Json.Serialization;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Codex;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Plugins;
using BDTool.Contracts.Settings;
using BDTool.Contracts.Unity;
using BDTool.Contracts.Workbench;
using BDTool.Contracts.Workspace;

namespace BDTool.Orchestration.Workbench;

/// <summary>Workbench HTTP/WS 协议 JSON 序列化配置。</summary>
public static class WorkbenchJson
{
    public const string ProtocolVersion = "1";
    public const string TokenHeader = "X-Workbench-Token";

    public static readonly JsonSerializerOptions Options = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }

    public static JsonElement ToElement(object? value) =>
        JsonSerializer.SerializeToElement(value, Options);
}

/// <summary>每个工作区对应的 BDTool 运行时端口集合（不反向依赖 Composition/Provider）。</summary>
public sealed class WorkbenchWorkspaceServices
{
    public required string ProjectPath { get; init; }
    public string ActiveProviderId { get; init; } = "akio";
    public required IApplicationGateway Gateway { get; init; }
    public required IOperationCatalog Catalog { get; init; }
    public required ICapabilityRegistry CapabilityRegistry { get; init; }
    public required ICapabilityInspector Capabilities { get; init; }
    public required IActivityQuery ActivityQuery { get; init; }
    public required IArtifactCatalog ArtifactCatalog { get; init; }
    public required ICodexStatusQuery CodexStatus { get; init; }
    public ICodexMcpRegistration? CodexMcpRegistration { get; init; }
    public required IProjectSettingsStore Settings { get; init; }
    public required IFormationService Formation { get; init; }
    public IUnityEnvironmentService? UnityEnvironment { get; init; }
    public IUnityPackageManagerService? UnityPackages { get; init; }
    public IUnityProjectSettingsLocalService? UnityProjectSettings { get; init; }
    public IProjectBootstrapService? BootstrapService { get; init; }
    public IAgentWorkbenchService? AgentWorkbench { get; init; }
}

/// <summary>启动 Loopback 网关时的宿主集成选项。</summary>
public sealed class WorkbenchGatewayOptions
{
    public int Port { get; init; }
    public string? DataRoot { get; init; }
    public string? StorageRoot { get; init; }
    public string? StaticWebRoot { get; init; }
    public Func<string, (byte[] Content, string ContentType)?>? StaticAssetResolver { get; init; }
    public IEnumerable<string>? AllowedOrigins { get; init; }
    public Func<CancellationToken, Task<string?>>? PickFolderAsync { get; init; }
    public Func<CancellationToken, Task<IReadOnlyList<string>?>>? PickFilesAsync { get; init; }
    public Action<string>? OnThemeChanged { get; init; }
    public Action<string>? OpenDirectory { get; init; }
    public Func<Task>? RequestRestartAsync { get; init; }
    public string? InitialProjectPath { get; init; }
    public string InitialProviderId { get; init; } = "akio";
    public IPluginRegistryStore? PluginStore { get; init; }
}

#region Wire DTOs (aligned with workbench.v1.ts & workbench.ecosystem.ts)

public sealed record WorkbenchWorkspaceDto(
    string Id,
    string Name,
    string RootPath,
    bool IsGitRepository,
    string? DefaultBranch,
    bool Pinned,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    bool IsGeneral = false);

public sealed record WorkbenchThreadGroupDto(
    string Id,
    string WorkspaceId,
    string Kind,
    string Title,
    string? FormationRunId,
    bool Archived,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record WorkbenchSeatSessionDto(
    string Id,
    string GroupId,
    string WorkspaceId,
    string Provider,
    string InstanceId,
    string? ExternalSessionId,
    string Title,
    string Model,
    string Thinking,
    string Owner,
    string? FormationMemberId,
    string PermissionMode,
    bool Running,
    string? ActiveTurnId,
    string? WorkingDirectory,
    bool Archived,
    bool NativeFormationSeat,
    long LastSeq,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    List<WorkbenchContextAttachmentDto>? LinkedContexts = null,
    string? RolePresetId = null,
    string? OwnerSeatId = null,
    bool Collapsed = false);

public sealed record WorkbenchProviderCapabilitiesDto(
    string StreamMode,
    bool SupportsTools,
    bool SupportsApprovals,
    bool SupportsCancel,
    bool SupportsModelSelection,
    bool SupportsThinking,
    bool SupportsExternalHistory,
    string HistoryScope,
    bool SupportsLaunchDesktop,
    bool SupportsRename = true,
    bool SupportsArchive = true,
    bool SupportsDelete = true,
    bool SupportsImages = false,
    bool SupportsSteer = false,
    bool SupportsPermissionMode = true,
    bool SupportsContextUsage = false,
    bool SupportsNativeCompaction = false,
    string SteerMode = "none");

public sealed record WorkbenchAgentTargetDto(
    string Key,
    string Provider,
    string InstanceId,
    string DisplayName,
    string Availability,
    string DefaultModel,
    List<string> ModelList,
    List<string> ThinkingList,
    WorkbenchProviderCapabilitiesDto Capabilities,
    string StatusDetail,
    string? DefaultThinking = null,
    Dictionary<string, List<string>>? ModelThinkingDict = null,
    string? Badge = null,
    string? AvatarUrl = null);

public sealed record WorkbenchPreferencesDto(
    string Theme,
    int SidebarWidth,
    int InspectorWidth,
    bool TypewriterStreaming,
    string FollowUpMode,
    string DefaultPermissionMode,
    string FontFamily,
    string MonoFontFamily,
    int FontSize,
    Dictionary<string, string> Shortcuts,
    string WindowResolution = "1440x900",
    bool SoundEnabled = true,
    bool CompletionSound = true,
    bool AttentionSound = true,
    int SoundVolume = 70,
    bool DesktopNotifications = true,
    string FormationPolicy = "ask",
    string ServerInstructions = "",
    string ReplyLanguage = "zh-CN");

public sealed record WorkbenchBootstrapResponseDto(
    string ProtocolVersion,
    List<WorkbenchWorkspaceDto> Workspaces,
    List<WorkbenchThreadGroupDto> Groups,
    List<WorkbenchSeatSessionDto> Seats,
    List<WorkbenchAgentTargetDto> Targets,
    string Theme,
    WorkbenchPreferencesDto Preferences);

public sealed record WorkbenchToolDetailDto(
    string CallId,
    string Name,
    string InputJson,
    string OutputText,
    bool IsError,
    string? ActivityId = null);

public sealed record WorkbenchApprovalDetailDto(
    string ApprovalId,
    string ToolName,
    string Description,
    string CommandOrPath,
    bool Resolved,
    string? Decision = null);

public sealed record WorkbenchImageAttachmentDto(
    string AttachmentId,
    string FileName,
    string MimeType,
    long SizeBytes,
    string Url);

public sealed record WorkbenchContextAttachmentDto(
    string ContextId,
    string Kind,
    string Name,
    string Source,
    string Path,
    string MimeType,
    long SizeBytes,
    int FileCount,
    int LineCount,
    bool IsText,
    bool Truncated,
    string PreviewText,
    string Url);

public sealed record WorkbenchOutputPreviewDto(
    string Path,
    string Url,
    string? Kind = null,
    string? Content = null,
    string? Language = null,
    int? LineCount = null,
    bool? Truncated = null,
    long? SizeBytes = null,
    string? MimeType = null);

public sealed record WorkbenchTranscriptItemDto(
    string ItemId,
    string SeatId,
    string TurnId,
    string Kind,
    string Status,
    string Text,
    WorkbenchToolDetailDto? Tool,
    WorkbenchApprovalDetailDto? Approval,
    long Seq,
    DateTimeOffset UpdatedAt,
    List<WorkbenchImageAttachmentDto>? Attachments = null,
    List<WorkbenchContextAttachmentDto>? ContextAttachments = null,
    object? FormationProposal = null);

public sealed record WorkbenchCommandReceiptDto(
    string ClientRequestId,
    string SeatId,
    string? TurnId,
    string State,
    string ErrorMessage,
    long Seq,
    DateTimeOffset UpdatedAt,
    string? FailureCode = null,
    int? UpstreamHttpStatus = null,
    string? UpstreamStage = null);

public sealed record WorkbenchHistoryResponseDto(
    WorkbenchSeatSessionDto Seat,
    List<WorkbenchTranscriptItemDto> Items,
    List<WorkbenchCommandReceiptDto> Receipts,
    long WatermarkSeq,
    bool DeliveryUnknownPending,
    WorkbenchPlanDto? Plan = null,
    WorkbenchContextUsageDto? ContextUsage = null);

public sealed record WorkbenchPlanStepDto(string Id, string Text, string Status);

public sealed record WorkbenchPlanDto(string TurnId, List<WorkbenchPlanStepDto> Steps);

public sealed record WorkbenchContextUsageDetailDto(
    string Group,
    string Name,
    long Tokens);

public sealed record WorkbenchContextUsageDto(
    long TotalTokens,
    long InputTokens,
    long OutputTokens,
    long? ContextWindow = null,
    double? UsedPercentage = null,
    long? UsedTokens = null,
    long? WindowTokens = null,
    List<WorkbenchContextUsageDetailDto>? Details = null,
    double? CostUsd = null,
    string? ContextLimitSource = null,
    bool SupportsNativeCompaction = false)
{
    public long? UsedTokens { get; init; } = UsedTokens ?? TotalTokens;
    public long? WindowTokens { get; init; } = WindowTokens ?? ContextWindow;
}

public sealed record WorkbenchEventEnvelopeDto(
    string Version,
    string EventId,
    string SeatId,
    string TurnId,
    string ItemId,
    long Seq,
    string EventType,
    DateTimeOffset Timestamp,
    JsonElement Payload);

public sealed record WorkbenchGitFileStatusDto(
    string Path,
    string IndexStatus,
    string WorktreeStatus,
    bool Untracked,
    bool Binary,
    int Additions,
    int Deletions);

public sealed record WorkbenchGitSnapshotDto(
    string WorkspaceId,
    string RootPath,
    bool IsGitRepository,
    string Branch,
    string HeadSha,
    bool UnbornHead,
    List<WorkbenchGitFileStatusDto> Files);

public sealed record WorkbenchGitDiffResultDto(
    string Path,
    bool Staged,
    bool Binary,
    bool Untracked,
    string DiffText);

public sealed record WorkbenchGitBranchDto(
    string Name,
    string FullName,
    string TipSha,
    bool IsCurrent,
    bool IsRemote,
    string? Upstream,
    string? TrackSummary);

public sealed record WorkbenchGitRefTagDto(
    string Name,
    string Kind);

public sealed record WorkbenchGitCommitDto(
    string Sha,
    string ShortSha,
    List<string> ParentShas,
    string AuthorName,
    string AuthorEmail,
    DateTimeOffset AuthoredAt,
    string Subject,
    List<WorkbenchGitRefTagDto> Refs);

public sealed record WorkbenchGitGraphDto(
    string WorkspaceId,
    bool IsGitRepository,
    string CurrentBranch,
    string HeadSha,
    bool UnbornHead,
    List<WorkbenchGitBranchDto> Branches,
    List<WorkbenchGitCommitDto> Commits);

public sealed record WorkbenchGitCommitFileDto(
    string Path,
    string Status,
    int Additions,
    int Deletions,
    bool Binary);

public sealed record WorkbenchGitCommitDetailDto(
    string Sha,
    string ShortSha,
    List<string> ParentShas,
    string AuthorName,
    string AuthorEmail,
    DateTimeOffset AuthoredAt,
    string Subject,
    string Body,
    List<WorkbenchGitCommitFileDto> Files,
    string DiffText);

public sealed record WorkbenchTerminalInfoDto(
    string TerminalId,
    string WorkspaceId,
    string Cwd,
    int Columns,
    int Rows,
    bool Running,
    int? ExitCode);

public sealed record WorkbenchActivityItemDto(
    string Id,
    string Source,
    string State,
    string Title,
    string AgentName,
    string Provider,
    string InstanceId,
    string? SeatId,
    string? WorkspaceId,
    string Stage,
    string Detail,
    DateTimeOffset StartedAt,
    DateTimeOffset UpdatedAt);

public sealed record WorkbenchActivitySnapshotDto(
    int RunningSeatCount,
    int RunningSubagentCount,
    int AttentionCount,
    int ActiveFormationCount,
    List<WorkbenchActivityItemDto> Items);

public sealed record WorkbenchSeatSubagentCardDto(
    string Id,
    string Source,
    string State,
    string Title,
    string AgentName,
    string? Provider,
    string? AvatarUrl,
    string Stage,
    string Detail,
    string? OutputPreview,
    string? ChildSessionId,
    string? ProgressNow,
    string? SeatId,
    DateTimeOffset StartedAt,
    DateTimeOffset UpdatedAt,
    string? Role = null,
    string? TaskId = null,
    string? TaskTitle = null,
    string? TaskState = null,
    List<string>? HeldLeases = null,
    List<string>? ChangedPaths = null,
    string? InstanceId = null,
    string? Model = null,
    string? Thinking = null,
    string? PermissionMode = null,
    string? WorkingDirectory = null,
    int MessageCount = 0,
    int ToolCallCount = 0,
    int AttentionCount = 0,
    string? TaskDescription = null,
    string? LastError = null)
{
    public string? DispatchId { get; init; }
    public string? AttemptId { get; init; }
    public string? PreviousAttemptId { get; init; }
    public string? NextAttemptId { get; init; }
    public string? TurnId { get; init; }
    public string? CallerSeatId { get; init; }
    public string? ParentTaskId { get; init; }
    public string? FormationId { get; init; }
    public WorkbenchDispatchTaskCardDto? TaskCard { get; init; }
    public string? SuggestedModel { get; init; }
    public string? RequestedModel { get; init; }
    public string? ActualModel { get; init; }
    public double? CostUsd { get; init; }
    public long? InputTokens { get; init; }
    public long? OutputTokens { get; init; }
    public long? TotalTokens { get; init; }
    public long? DurationMs { get; init; }
    public string? ExecutionStatus { get; init; }
    public string? AcceptanceStatus { get; init; }
    public string? AcceptanceMode { get; init; }
    public string? AcceptanceReason { get; init; }
    public string? NextAction { get; init; }
    internal string? ReviewerSeatId { get; init; }
    internal bool NeedsFormationSubmission { get; init; }
    internal bool AwaitingResume { get; init; }
    public bool CanResume => AwaitingResume && NextAttemptId is null && ExecutionStatus is "completed" or "cancelled";
    internal DateTimeOffset? FinalReviewTime { get; init; }
    internal string? ApprovedInputVersion { get; init; }
    public bool? FinalAcceptanceCurrent { get; init; }
    public string? CurrentAcceptanceStatus { get; init; }
    public string? ReviewRevision { get; init; }
    public List<WorkbenchReviewEvidenceDto>? ReviewEvidence { get; init; }
    public string? EvidenceStatus { get; init; }
    public string? ExecutorConclusion { get; init; }
    public string? FingerprintBasis { get; init; }
    public string? ReviewStatus { get; init; }
    internal string? ActiveReviewEvidenceRequestId { get; init; }
    public string? NextResponsibleSeatId { get; init; }
    public bool? NeedsIntervention { get; init; }
    public string? BlockerReason { get; init; }
    public string? NextStep { get; init; }
    public List<string>? EvidenceRefs { get; init; }
    public string? CheckpointRef { get; init; }
    public List<string>? CheckResults { get; init; }
    public List<string>? UnverifiedItems { get; init; }
    public List<WorkbenchUnverifiedItemDto>? UnverifiedHistory { get; init; }
    public string? LatestConstraint { get; init; }
    public string? ConstraintVersion { get; init; }
    public string? ConstraintReceipt { get; init; }
    public string? NotificationPreference { get; init; }
    public WorkbenchHttpLayerDto? HttpLayer { get; init; }
    public WorkbenchStreamLayerDto? StreamLayer { get; init; }
    public WorkbenchContentLayerDto? ContentLayer { get; init; }
    public bool? ContentEmpty { get; init; }
}

public sealed record WorkbenchHttpLayerDto(int? Status, string StatusLabel);

public sealed record WorkbenchStreamLayerDto(string? Stage, string StageLabel);

public sealed record WorkbenchContentLayerDto(bool HasPreOutput, bool HasDraft, bool Empty, string StatusLabel);

public sealed record WorkbenchDispatchTaskCardDto(string? Objective, string? Background, List<string> ReadScope,
    List<string> WriteScope, List<string> AcceptanceCriteria, List<string> StopConditions, List<string>? RequiredCapabilities = null);

public sealed record WorkbenchReviewEvidenceFileDto(string Path, string Sha256, string? CurrentSha256 = null, string? FingerprintStatus = null);

public sealed record WorkbenchUnverifiedItemDto(string Id, string Text, string Source, string Status, List<string> ReviewRequestIds);

public sealed record WorkbenchReviewEvidenceDto(string TaskId, string AttemptId, string RequestId, string ReviewerSeatId,
    string Method, List<WorkbenchReviewEvidenceFileDto> Files, List<string> MeasuredValues, string Decision, string? Conclusion, DateTimeOffset CreatedAt,
    List<string>? ResolvedUnverifiedItemIds = null);

public sealed record WorkbenchBackgroundWaitDto(string WaitId, string CallerSeatId, string[] DispatchIds, string State, string? ParentReceiptState);

public sealed record WorkbenchSeatSubagentsResponseDto(
    string SeatId,
    int RunningCount,
    int TotalCount,
    List<WorkbenchSeatSubagentCardDto> Cards,
    DateTimeOffset UpdatedAt,
    string? FormationRunId = null,
    string? FormationObjective = null,
    string? FormationStatus = null,
    List<FormationCollaborationEvent>? CollaborationTrace = null,
    List<WorkspaceLeaseEntry>? ActiveLeases = null,
    FormationReviewBundleData? ReviewBundle = null,
    bool CanDispatch = false,
    WorkbenchBackgroundWaitDto[]? BackgroundWaits = null);

public sealed record WorkbenchSubagentContextResponseDto(
    WorkbenchSeatSubagentCardDto Card,
    List<WorkbenchTranscriptItemDto> Items,
    string? Summary,
    string SourceLabel,
    DateTimeOffset UpdatedAt);

public sealed record WorkbenchPermissionRulesResponseDto(
    List<ToolPermissionRule> Rules);

public sealed record WorkbenchInboxResponseDto(
    List<WorkbenchSessionInboxItem> Items);

public sealed record WorkbenchShadowPatchesResponseDto(
    List<WorkbenchShadowPatchRecord> Patches);

#endregion
