using System.Collections.Generic;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Providers;

namespace BDTool.Contracts.Projects
{
    /// <summary>
    /// M1 离线项目上下文。它只报告 Workspace 能观察到的事实；
    /// Editor、场景与选中对象在缺少真实 Editor Provider 时必须保持未连接。
    /// </summary>
    public sealed class ProjectContextData
    {
        public string ProjectPath { get; set; } = string.Empty;
        public bool ProjectExists { get; set; }

        /// <summary>从 ProjectVersion.txt 读取的 Unity 版本；无法读取时为 null。</summary>
        public string? UnityVersion { get; set; }

        public ProjectEditorContext Editor { get; set; } = new ProjectEditorContext();
        public List<ProviderDescriptor> Providers { get; set; } = new List<ProviderDescriptor>();
        public CapabilitySnapshot Capabilities { get; set; } = new CapabilitySnapshot();
        public ProjectActivityLimits ActivityLimits { get; set; } = new ProjectActivityLimits();
        public ProjectWorkflowGuidance? WorkflowGuidance { get; set; }
        public ProjectCollaborationContext? Collaboration { get; set; }
        public List<string> AuthorizedExternalRoots { get; set; } = new List<string>();
    }

    /// <summary>Stage 25 宿主多智能体派发能力与项目实时协作/并发锁态势。</summary>
    public sealed class ProjectCollaborationContext
    {
        public bool HostSubagentDispatchSupported { get; set; }
        public bool CanDispatchDirectly { get; set; }
        public bool CanBindFormationTasks { get; set; }
        public bool CanAutoSchedule { get; set; }
        public string FallbackMode { get; set; } = "single-coordinator-sequential";
        public int ActiveFormationCount { get; set; }
        public List<string> ActiveFormationIds { get; set; } = new List<string>();
        public int ActiveLeaseCount { get; set; }
        public bool EditorWriteLockActive { get; set; }
        public List<string> AvailableMcpProfiles { get; set; } = new List<string>();
        public List<FormationRecommendedHolderData> RecommendedHolders { get; set; } = new List<FormationRecommendedHolderData>();
        public string Guidance { get; set; } = string.Empty;
    }

    public sealed class FormationRecommendedHolderData
    {
        public string FormationId { get; set; } = string.Empty;
        public string? CoordinatorSeatId { get; set; }
        public List<FormationSeatHolderGuide> ExecutableSeats { get; set; } = new List<FormationSeatHolderGuide>();
    }

    public sealed class FormationSeatHolderGuide
    {
        public string SeatId { get; set; } = string.Empty;
        public string Role { get; set; } = string.Empty;
        public string Access { get; set; } = string.Empty;
        public string? ActiveTaskId { get; set; }
        public List<string> WritePaths { get; set; } = new List<string>();
    }

    /// <summary>Stage 17 标准 4 阶段 AI 协作工作流指引。</summary>
    public sealed class ProjectWorkflowGuidance
    {
        public string StandardVersion { get; set; } = "bdtool-workflow-v1";
        public List<WorkflowPhaseGuidance> Phases { get; set; } = new List<WorkflowPhaseGuidance>();
        public List<string> SafetyRules { get; set; } = new List<string>();
    }

    public sealed class WorkflowPhaseGuidance
    {
        public int Order { get; set; }
        public string Id { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Summary { get; set; } = string.Empty;
        public List<string> RecommendedOperations { get; set; } = new List<string>();
    }

    /// <summary>
    /// Editor 的可观察状态。只有在真实 Provider 报告 ready 时 Connected 才能为 true；
    /// ProviderId、进程号与 Unity 版本来自公开描述，不伪造场景内容。
    /// </summary>
    public sealed class ProjectEditorContext
    {
        public bool Connected { get; set; }
        public string Status { get; set; } = "not-connected";
        public string Message { get; set; } = string.Empty;
        public string ProviderId { get; set; } = string.Empty;
        public string? UnityVersion { get; set; }
        public int? ProcessId { get; set; }
    }

    /// <summary>项目上下文公开的 Activity 限制。</summary>
    public sealed class ProjectActivityLimits
    {
        public int LargeContentThresholdBytes { get; set; }
        public int RetentionDays { get; set; }
    }
}
