using System.Collections.Generic;

namespace BDTool.UnityCore
{
    public sealed class AddressablesBuildRequest
    {
        public string Action { get; set; } = "status";
        public string AssetPath { get; set; }
        public string GroupName { get; set; }
        public string Address { get; set; }
        public bool CleanBuild { get; set; }
        public bool DryRun { get; set; } = true;
    }

    public sealed class AddressableGroupSummaryModel
    {
        public string Name { get; set; } = string.Empty;
        public int EntryCount { get; set; }
        public bool ReadOnly { get; set; }
    }

    public sealed class AddressablesBuildResult
    {
        public string Action { get; set; } = string.Empty;
        public bool Installed { get; set; }
        public string AssetPath { get; set; }
        public string GroupName { get; set; }
        public string Address { get; set; }
        public string BuildTarget { get; set; }
        public bool DryRun { get; set; }
        public bool Executed { get; set; }
        public bool Verified { get; set; }
        public string OutputPath { get; set; }
        public double DurationSeconds { get; set; }
        public List<AddressableGroupSummaryModel> Groups { get; set; } = new List<AddressableGroupSummaryModel>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class InputManageRequest
    {
        public string Action { get; set; } = "inspect";
        public string AssetPath { get; set; }
        public bool Overwrite { get; set; }
        public string MapName { get; set; }
        public string ActionName { get; set; }
        public string ActionType { get; set; } = "Button";
        public string ExpectedControlType { get; set; }
        public string BindingPath { get; set; }
        public string Interactions { get; set; }
        public string Processors { get; set; }
        public string Groups { get; set; }
        public string SchemeName { get; set; }
        public List<string> DevicePaths { get; set; } = new List<string>();
        public string GeneratedScriptPath { get; set; }
        public bool DryRun { get; set; } = true;
    }

    public sealed class InputActionSummaryModel
    {
        public string Name { get; set; } = string.Empty;
        public string ActionType { get; set; } = string.Empty;
        public List<string> Bindings { get; set; } = new List<string>();
    }

    public sealed class InputActionMapSummaryModel
    {
        public string Name { get; set; } = string.Empty;
        public int ActionsCount { get; set; }
        public int BindingsCount { get; set; }
        public List<InputActionSummaryModel> Actions { get; set; } = new List<InputActionSummaryModel>();
    }

    public sealed class InputManageResult
    {
        public string Action { get; set; } = string.Empty;
        public string AssetPath { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool Saved { get; set; }
        public bool Verified { get; set; }
        public string PreviousSha256 { get; set; }
        public string NewSha256 { get; set; }
        public string GeneratedScriptPath { get; set; }
        public List<InputActionMapSummaryModel> ActionMaps { get; set; } = new List<InputActionMapSummaryModel>();
        public List<string> ControlSchemes { get; set; } = new List<string>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class TimelineManageRequest
    {
        public string Action { get; set; } = "inspect";
        public string AssetPath { get; set; }
        public bool Overwrite { get; set; }
        public string TrackType { get; set; } = "ActivationTrack";
        public string TrackName { get; set; }
        public string ClipName { get; set; }
        public double? Start { get; set; }
        public double? Duration { get; set; }
        public bool DryRun { get; set; } = true;
    }

    public sealed class TimelineTrackSummaryModel
    {
        public string Name { get; set; } = string.Empty;
        public string TrackType { get; set; } = string.Empty;
        public int ClipCount { get; set; }
        public bool Muted { get; set; }
    }

    public sealed class TimelineManageResult
    {
        public string Action { get; set; } = string.Empty;
        public string AssetPath { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool Saved { get; set; }
        public bool Verified { get; set; }
        public string PreviousSha256 { get; set; }
        public string NewSha256 { get; set; }
        public double DurationSeconds { get; set; }
        public int TrackCount { get; set; }
        public List<TimelineTrackSummaryModel> Tracks { get; set; } = new List<TimelineTrackSummaryModel>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class VfxParameterPatchModel
    {
        public string Name { get; set; }
        public string ParameterType { get; set; }
        public string Value { get; set; }
        public string TextureAssetPath { get; set; }
    }

    public sealed class VfxManageRequest
    {
        public string Action { get; set; } = "inspect_asset";
        public string AssetPath { get; set; }
        public string ScenePath { get; set; }
        public string ObjectPath { get; set; }
        public List<VfxParameterPatchModel> Parameters { get; set; } = new List<VfxParameterPatchModel>();
        public bool DryRun { get; set; } = true;
    }

    public sealed class VfxParameterSummaryModel
    {
        public string Name { get; set; } = string.Empty;
        public string ParameterType { get; set; } = string.Empty;
        public string ValueText { get; set; } = string.Empty;
    }

    public sealed class VfxManageResult
    {
        public string Action { get; set; } = string.Empty;
        public string AssetPath { get; set; }
        public string ObjectPath { get; set; }
        public bool DryRun { get; set; }
        public bool Saved { get; set; }
        public bool Verified { get; set; }
        public string PreviousSha256 { get; set; }
        public string NewSha256 { get; set; }
        public List<VfxParameterSummaryModel> Parameters { get; set; } = new List<VfxParameterSummaryModel>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class SceneTransformEntryModel
    {
        public string ObjectPath { get; set; }
        public string LocalPosition { get; set; }
        public string LocalRotationEuler { get; set; }
        public string LocalScale { get; set; }
        public string ParentPath { get; set; }
    }

    public sealed class SceneModifyRequest
    {
        public string Action { get; set; } = "validate_dirty";
        public string ScenePath { get; set; }
        public List<string> Targets { get; set; } = new List<string>();
        public List<SceneTransformEntryModel> Transforms { get; set; } = new List<SceneTransformEntryModel>();
        public string ParentPath { get; set; }
        public string Axis { get; set; } = "x";
        public string AlignMode { get; set; } = "first";
        public bool SaveScene { get; set; }
        public bool RequireCleanBeforeSave { get; set; }
        public bool DryRun { get; set; } = true;
    }

    public sealed class SceneObjectTransformResultModel
    {
        public string ObjectPath { get; set; } = string.Empty;
        public string ParentPath { get; set; } = string.Empty;
        public string LocalPosition { get; set; } = string.Empty;
        public string LocalRotationEuler { get; set; } = string.Empty;
        public string LocalScale { get; set; } = string.Empty;
    }

    public sealed class SceneModifyResult
    {
        public string Action { get; set; } = string.Empty;
        public string ScenePath { get; set; } = string.Empty;
        public bool IsDirty { get; set; }
        public bool Saved { get; set; }
        public bool DryRun { get; set; }
        public bool Verified { get; set; }
        public string PreviousSha256 { get; set; }
        public string NewSha256 { get; set; }
        public int ModifiedObjectsCount { get; set; }
        public List<SceneObjectTransformResultModel> ModifiedObjects { get; set; } = new List<SceneObjectTransformResultModel>();
        public string BakeStatus { get; set; }
        public bool BakeRunning { get; set; }
        public string Message { get; set; } = string.Empty;
    }
}
