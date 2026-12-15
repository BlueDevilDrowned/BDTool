using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace BDTool.Contracts.Workbench
{
    /// <summary>内建工作台支持的 AI 后端驱动类型。</summary>
    public enum AgentBackendKind
    {
        DirectModelProfile = 0,
        CodexAppServer = 1,
        ClaudeStreamJson = 2,
        AcpStdio = 3,
        OpenCodeAcp = 4
    }

    /// <summary>AI 调用 BDTool 工具时的写操作权限门禁。</summary>
    public enum AgentPermissionMode
    {
        ReadOnly = 0,
        ConfirmWrites = 1,
        AutoApprove = 2
    }

    /// <summary>可用 AI 后端描述。</summary>
    public sealed class AgentBackendDescriptor
    {
        public string Id { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public AgentBackendKind Kind { get; set; }
        public bool Available { get; set; }
        public string ExecutablePath { get; set; } = string.Empty;
        public string StatusNote { get; set; } = string.Empty;
    }

    /// <summary>单次工具调用的结构化证据记录。</summary>
    public sealed class AgentToolCallRecord
    {
        public string CallId { get; set; } = string.Empty;
        public string ToolName { get; set; } = string.Empty;
        public string ArgumentsJson { get; set; } = "{}";
        public string Status { get; set; } = "running";
        public string ResultSummary { get; set; } = string.Empty;
        public string ActivityId { get; set; } = string.Empty;
        public string ErrorCode { get; set; } = string.Empty;
        public bool IsMutating { get; set; }
    }

    /// <summary>随消息或会话附带的图片、文件或文件夹上下文。</summary>
    public sealed class AgentAttachmentInput
    {
        public string Kind { get; set; } = "file";
        public string AttachmentId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string MimeType { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public string Source { get; set; } = "upload";
        public long SizeBytes { get; set; }
        public int FileCount { get; set; }
        public int LineCount { get; set; }
        public bool IsText { get; set; }
        public bool Truncated { get; set; }
        public string PreviewText { get; set; } = string.Empty;
    }

    /// <summary>单轮对话的上下文占用分类明细项。</summary>
    public sealed class AgentContextUsageDetail
    {
        public string Group { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public int Tokens { get; set; }
    }

    /// <summary>单轮对话的上下文与 Token 用量统计。</summary>
    public sealed class AgentContextUsage
    {
        // Provider-reported counts for this update only; context estimates never populate these.
        public int? ReportedInputTokens { get; set; }
        public int? ReportedOutputTokens { get; set; }
        public int? ReportedTotalTokens { get; set; }
        public int UsedTokens { get; set; }
        public int InputTokens { get; set; }
        public int OutputTokens { get; set; }
        public int? WindowTokens { get; set; }
        public double? UsedPercentage { get; set; }
        public double? CostUsd { get; set; }
        public string ContextLimitSource { get; set; } = string.Empty;
        public bool SupportsNativeCompaction { get; set; }
        public string Provider { get; set; } = string.Empty;
        public string ModelId { get; set; } = string.Empty;
        public List<AgentContextUsageDetail> Details { get; set; } = new List<AgentContextUsageDetail>();
    }

    /// <summary>对话线程内的单条消息。</summary>
    public sealed class AgentMessageRecord
    {
        public string? TurnId { get; set; }
        public AgentTurnEvidence? TurnEvidence { get; set; }
        public string MessageId { get; set; } = string.Empty;
        public string Role { get; set; } = "user";
        public string Content { get; set; } = string.Empty;
        public string ReasoningContent { get; set; } = string.Empty;
        public DateTimeOffset TimestampUtc { get; set; }
        public string ProfileId { get; set; } = string.Empty;
        public string BackendId { get; set; } = string.Empty;
        public string ModelId { get; set; } = string.Empty;
        public List<AgentToolCallRecord> ToolCalls { get; set; } = new List<AgentToolCallRecord>();
        public List<AgentAttachmentInput> Attachments { get; set; } = new List<AgentAttachmentInput>();
        public string ErrorMessage { get; set; } = string.Empty;
        public AgentContextUsage? Usage { get; set; }
    }

    /// <summary>绑定到一次执行的上报数据。缺失字段保持 null；多轮调用只累加实际收到的计数。</summary>
    public sealed class AgentTurnEvidence
    {
        public string? FailureCode { get; set; }
        public int? UpstreamHttpStatus { get; set; }
        public string? UpstreamStage { get; set; }
        public string? ActualModel { get; set; }
        public long? ReportedInputTokens { get; set; }
        public long? ReportedOutputTokens { get; set; }
        public long? ReportedTotalTokens { get; set; }
        public double? ReportedCostUsd { get; set; }
        // Null on old records, whose subtotal may omit unreported calls.
        public bool? AllCallsReportedCost { get; set; }
        public DateTimeOffset StartedAtUtc { get; set; }
        public DateTimeOffset? CompletedAtUtc { get; set; }
    }

    /// <summary>按项目或自由工作区隔离持久化的 AI 对话线程。</summary>
    public sealed class AgentSessionRecord
    {
        public string SessionId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string ProjectPath { get; set; } = string.Empty;
        public string BackendId { get; set; } = "direct-model";
        public string ProfileId { get; set; } = string.Empty;
        public AgentPermissionMode PermissionMode { get; set; } = AgentPermissionMode.ConfirmWrites;
        public DateTimeOffset CreatedAtUtc { get; set; }
        public DateTimeOffset UpdatedAtUtc { get; set; }
        public string ExternalThreadId { get; set; } = string.Empty;
#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
#endif
        public bool IsInternal { get; set; }
        public List<string> LinkedPaths { get; set; } = new List<string>();
        public List<AgentMessageRecord> Messages { get; set; } = new List<AgentMessageRecord>();
    }

    /// <summary>流式对话事件类型。</summary>
    public enum AgentStreamEventKind
    {
        Status = 0,
        TextDelta = 1,
        ReasoningDelta = 2,
        ToolCallStarted = 3,
        ToolCallFinished = 4,
        ApprovalRequested = 5,
        SessionUpdated = 6,
        Completed = 7,
        Failed = 8,
        ContextUsageUpdated = 9
    }

    /// <summary>工作台流式增量事件。</summary>
    public sealed class AgentStreamEvent
    {
        public string SessionId { get; set; } = string.Empty;
        public string TurnId { get; set; } = string.Empty;
        public AgentStreamEventKind Kind { get; set; }
        public string Text { get; set; } = string.Empty;
        public AgentToolCallRecord? ToolCall { get; set; }
        public string ApprovalRequestId { get; set; } = string.Empty;
        public string ApprovalPrompt { get; set; } = string.Empty;
        public AgentSessionRecord? Session { get; set; }
        public string ErrorMessage { get; set; } = string.Empty;
        public AgentContextUsage? Usage { get; set; }
    }

    /// <summary>发起单轮对话的请求。</summary>
    public sealed class AgentTurnRequest
    {
        /// <summary>宿主已分配的轮次编号。未提供时由运行器分配。</summary>
        public string? TurnId { get; set; }
        public bool UseOpenCodeClientProfile { get; set; }
        public string SessionId { get; set; } = string.Empty;
        public string ProjectPath { get; set; } = string.Empty;
        public string Prompt { get; set; } = string.Empty;
        public string BackendId { get; set; } = string.Empty;
        public string ProfileId { get; set; } = string.Empty;
        public string ModelId { get; set; } = string.Empty;
        public AgentPermissionMode PermissionMode { get; set; } = AgentPermissionMode.ConfirmWrites;
        public List<string> ReferencedAssets { get; set; } = new List<string>();
        public List<AgentAttachmentInput> Attachments { get; set; } = new List<AgentAttachmentInput>();
        public List<string> LinkedPaths { get; set; } = new List<string>();
        public bool IsGeneralWorkspace { get; set; }
        public string ActiveProviderId { get; set; } = "akio";
        public bool UnityPluginEnabled { get; set; } = true;
        public bool FormationPluginEnabled { get; set; } = true;
        public bool WorkflowPluginEnabled { get; set; } = true;
        public string ToolExposeMode { get; set; } = "adaptive";
        public bool IncludeProjectRules { get; set; } = true;
        public bool EnableSkillTool { get; set; } = true;
        public int MaxParallelReadTools { get; set; } = 4;
        public bool EnableExternalMcpTools { get; set; } = false;
        public string RolePresetId { get; set; } = string.Empty;
        public string PersonalServerInstructions { get; set; } = string.Empty;
        public string ReplyLanguage { get; set; } = "zh-CN";
        public string WorkbenchStorageRoot { get; set; } = string.Empty;
        public List<ToolPermissionRule> PermissionRules { get; set; } = new List<ToolPermissionRule>();

        /// <summary>运行器在多轮工具循环间隙拉取用户中途引导消息的回调（非持久化）。</summary>
        [JsonIgnore]
        public Func<IReadOnlyList<string>>? DrainSteeringMessages { get; init; }
    }

    /// <summary>内建多后端 AI 对话工作台服务。</summary>
    public interface IAgentWorkbenchService
    {
        IReadOnlyList<AgentBackendDescriptor> ListBackends();

        IReadOnlyList<AgentSessionRecord> ListSessions(string projectPath);

        AgentSessionRecord CreateSession(
            string projectPath,
            string? title,
            string? backendId,
            string? profileId,
            AgentPermissionMode permissionMode = AgentPermissionMode.ConfirmWrites);

        AgentSessionRecord? GetSession(string projectPath, string sessionId);

        bool DeleteSession(string projectPath, string sessionId);

        Task<AgentSessionRecord> RunTurnAsync(
            AgentTurnRequest request,
            Action<AgentStreamEvent> onEvent,
            Func<AgentToolCallRecord, CancellationToken, Task<bool>>? approveMutatingToolAsync,
            CancellationToken cancellationToken);
    }
}
