using System.Collections.Generic;

namespace BDTool.Contracts.Unity
{
    /// <summary>unity.runtime.interact PlayMode 交互模拟返回数据。</summary>
    public sealed class UnityRuntimeInteractData
    {
        public string Action { get; set; } = string.Empty;
        public bool IsPlaying { get; set; }
        public bool DryRun { get; set; }
        public bool Executed { get; set; }
        public bool Verified { get; set; }
        public string? InputBackend { get; set; }
        public string? ObjectPath { get; set; }
        public string? ComponentType { get; set; }
        public string? MethodName { get; set; }
        public string? ReturnValueText { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    /// <summary>unity.editor.menu Editor [MenuItem] 枚举与安全执行返回数据。</summary>
    public sealed class UnityEditorMenuData
    {
        public string Action { get; set; } = string.Empty;
        public string? MenuPath { get; set; }
        public bool DryRun { get; set; }
        public bool Executed { get; set; }
        public bool Verified { get; set; }
        public string RiskLevel { get; set; } = "safe";
        public int ConsoleNewErrors { get; set; }
        public List<string> ChangedAssets { get; set; } = new List<string>();
        public List<UnityEditorMenuItemSummary> Items { get; set; } = new List<UnityEditorMenuItemSummary>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class UnityEditorMenuItemSummary
    {
        public string MenuPath { get; set; } = string.Empty;
        public string DeclaringType { get; set; } = string.Empty;
        public string MethodName { get; set; } = string.Empty;
        public string AssemblyName { get; set; } = string.Empty;
        public int Priority { get; set; }
        public string RiskLevel { get; set; } = "safe";
        public bool HasValidator { get; set; }
    }
}
