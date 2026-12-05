using System.Collections.Generic;

namespace BDTool.Contracts.Unity
{
    /// <summary>unity.addressables.build 返回数据。</summary>
    public sealed class UnityAddressablesBuildData
    {
        public string Action { get; set; } = string.Empty;
        public bool Installed { get; set; }
        public string? AssetPath { get; set; }
        public string? GroupName { get; set; }
        public string? Address { get; set; }
        public string? BuildTarget { get; set; }
        public bool DryRun { get; set; }
        public bool Executed { get; set; }
        public bool Verified { get; set; }
        public string? OutputPath { get; set; }
        public double DurationSeconds { get; set; }
        public List<UnityAddressableGroupSummary> Groups { get; set; } = new List<UnityAddressableGroupSummary>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class UnityAddressableGroupSummary
    {
        public string Name { get; set; } = string.Empty;
        public int EntryCount { get; set; }
        public bool ReadOnly { get; set; }
    }

    /// <summary>unity.input.manage 返回数据。</summary>
    public sealed class UnityInputManageData
    {
        public string Action { get; set; } = string.Empty;
        public string AssetPath { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool Saved { get; set; }
        public bool Verified { get; set; }
        public string? PreviousSha256 { get; set; }
        public string? NewSha256 { get; set; }
        public string? GeneratedScriptPath { get; set; }
        public List<UnityInputActionMapSummary> ActionMaps { get; set; } = new List<UnityInputActionMapSummary>();
        public List<string> ControlSchemes { get; set; } = new List<string>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class UnityInputActionMapSummary
    {
        public string Name { get; set; } = string.Empty;
        public int ActionsCount { get; set; }
        public int BindingsCount { get; set; }
        public List<UnityInputActionSummary> Actions { get; set; } = new List<UnityInputActionSummary>();
    }

    public sealed class UnityInputActionSummary
    {
        public string Name { get; set; } = string.Empty;
        public string ActionType { get; set; } = string.Empty;
        public List<string> Bindings { get; set; } = new List<string>();
    }

    /// <summary>unity.timeline.manage 返回数据。</summary>
    public sealed class UnityTimelineManageData
    {
        public string Action { get; set; } = string.Empty;
        public string AssetPath { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool Saved { get; set; }
        public bool Verified { get; set; }
        public string? PreviousSha256 { get; set; }
        public string? NewSha256 { get; set; }
        public double DurationSeconds { get; set; }
        public int TrackCount { get; set; }
        public List<UnityTimelineTrackSummary> Tracks { get; set; } = new List<UnityTimelineTrackSummary>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class UnityTimelineTrackSummary
    {
        public string Name { get; set; } = string.Empty;
        public string TrackType { get; set; } = string.Empty;
        public int ClipCount { get; set; }
        public bool Muted { get; set; }
    }

    /// <summary>unity.vfx.manage 返回数据。</summary>
    public sealed class UnityVfxManageData
    {
        public string Action { get; set; } = string.Empty;
        public string? AssetPath { get; set; }
        public string? ObjectPath { get; set; }
        public bool DryRun { get; set; }
        public bool Saved { get; set; }
        public bool Verified { get; set; }
        public string? PreviousSha256 { get; set; }
        public string? NewSha256 { get; set; }
        public List<UnityVfxParameterSummary> Parameters { get; set; } = new List<UnityVfxParameterSummary>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class UnityVfxParameterSummary
    {
        public string Name { get; set; } = string.Empty;
        public string ParameterType { get; set; } = string.Empty;
        public string ValueText { get; set; } = string.Empty;
    }

    /// <summary>unity.scene.modify 批量场景变换与烘焙返回数据。</summary>
    public sealed class UnitySceneModifyData
    {
        public string Action { get; set; } = string.Empty;
        public string ScenePath { get; set; } = string.Empty;
        public bool IsDirty { get; set; }
        public bool Saved { get; set; }
        public bool DryRun { get; set; }
        public bool Verified { get; set; }
        public string? PreviousSha256 { get; set; }
        public string? NewSha256 { get; set; }
        public int ModifiedObjectsCount { get; set; }
        public List<UnitySceneObjectTransformResult> ModifiedObjects { get; set; } = new List<UnitySceneObjectTransformResult>();
        public string? BakeStatus { get; set; }
        public bool BakeRunning { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    public sealed class UnitySceneObjectTransformResult
    {
        public string ObjectPath { get; set; } = string.Empty;
        public string ParentPath { get; set; } = string.Empty;
        public string LocalPosition { get; set; } = string.Empty;
        public string LocalRotationEuler { get; set; } = string.Empty;
        public string LocalScale { get; set; } = string.Empty;
    }
}
