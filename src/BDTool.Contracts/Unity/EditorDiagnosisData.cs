using System.Collections.Generic;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Projects;

namespace BDTool.Contracts.Unity
{
    /// <summary>一次 Editor 诊断；状态和最后一次 Console 采样不能用于推断整体健康或恢复。</summary>
    public sealed class EditorDiagnosisData
    {
        public EditorConnectionObservation Connection { get; set; } = new EditorConnectionObservation();

        /// <summary>未取得有效采样时为 null，区别于明确读取到的零计数。</summary>
        public ProjectConsoleStatusData? Console { get; set; }

        public List<EditorDiagnosisStep> Steps { get; set; } = new List<EditorDiagnosisStep>();
    }

    /// <summary>只公开白名单状态和目标比较结果，不公开 Provider 原话或报告的路径。</summary>
    public sealed class EditorConnectionObservation
    {
        public string State { get; set; } = "unknown";
        public bool Connected { get; set; }

        /// <summary>无法比较目标身份或不适用时为 null，不等价于明确的错绑。</summary>
        public bool? ProjectMatches { get; set; }
    }

    /// <summary>分别表达选中端口、尝试读取及取得观察或采样，不能用 ProviderId 证明执行。</summary>
    public sealed class EditorDiagnosisStep
    {
        public string Name { get; set; } = string.Empty;
        public string? ProviderId { get; set; }
        public bool Attempted { get; set; }
        public bool ResultObtained { get; set; }
        public OperationStatus Status { get; set; } = OperationStatus.Failed;
        public List<KernelError> Errors { get; set; } = new List<KernelError>();
    }
}
