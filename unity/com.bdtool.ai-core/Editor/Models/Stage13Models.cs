using System.Collections.Generic;

namespace BDTool.UnityCore
{
    public sealed class GenericComponentAddRequest
    {
        public string ScenePath { get; set; }
        public string PrefabPath { get; set; }
        public string ObjectPath { get; set; }
        public string GlobalObjectId { get; set; }
        public string InstanceId { get; set; }
        public int? EditorProcessId { get; set; }
        public string ComponentType { get; set; }
        public bool DryRun { get; set; } = true;
    }

    public sealed class GenericComponentAddResult
    {
        public string TargetKind { get; set; } = string.Empty;
        public string AssetOrScenePath { get; set; } = string.Empty;
        public string ObjectPath { get; set; } = string.Empty;
        public string ObjectName { get; set; } = string.Empty;
        public string ComponentType { get; set; } = string.Empty;
        public string ComponentShortName { get; set; } = string.Empty;
        public int ComponentIndex { get; set; }
        public string GlobalObjectId { get; set; }
        public string InstanceId { get; set; }
        public bool DryRun { get; set; }
        public bool Added { get; set; }
        public bool Verified { get; set; }
        public string PreviousSha256 { get; set; }
        public string NewSha256 { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    public sealed class ObjectReferenceTargetModel
    {
        public string AssetPath { get; set; }
        public string ObjectType { get; set; }
        public string SceneObjectPath { get; set; }
        public string ComponentType { get; set; }
        public int? ComponentIndex { get; set; }
        public bool Clear { get; set; }
    }

    public sealed class SerializedPatchEntryModel
    {
        public string PropertyPath { get; set; }
        public string ValueKind { get; set; } = "auto";
        public string Value { get; set; }
        public int? ArrayIndex { get; set; }
        public int? ArraySize { get; set; }
        public ObjectReferenceTargetModel ObjectReferenceTarget { get; set; }
    }

    public sealed class SerializedWriteRequest
    {
        public string ScenePath { get; set; }
        public string PrefabPath { get; set; }
        public string AssetPath { get; set; }
        public string ObjectPath { get; set; }
        public string GlobalObjectId { get; set; }
        public string InstanceId { get; set; }
        public int? EditorProcessId { get; set; }
        public string ComponentType { get; set; }
        public int? ComponentIndex { get; set; }
        public List<SerializedPatchEntryModel> Patches { get; set; } = new List<SerializedPatchEntryModel>();
        public bool DryRun { get; set; } = true;
    }

    public sealed class SerializedPatchItemResultModel
    {
        public string PropertyPath { get; set; } = string.Empty;
        public string ValueKind { get; set; } = string.Empty;
        public bool Applied { get; set; }
        public string PreviousValue { get; set; }
        public string NewValue { get; set; }
        public string ResolvedReferencePath { get; set; }
    }

    public sealed class SerializedWriteResult
    {
        public string TargetKind { get; set; } = string.Empty;
        public string AssetOrScenePath { get; set; } = string.Empty;
        public string ObjectPath { get; set; } = string.Empty;
        public string ComponentType { get; set; } = string.Empty;
        public string ComponentShortName { get; set; } = string.Empty;
        public int ComponentIndex { get; set; }
        public bool DryRun { get; set; }
        public bool Saved { get; set; }
        public bool Verified { get; set; }
        public int AppliedCount { get; set; }
        public string PreviousSha256 { get; set; }
        public string NewSha256 { get; set; }
        public List<SerializedPatchItemResultModel> Results { get; set; } = new List<SerializedPatchItemResultModel>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class MaterialPropertyPatchModel
    {
        public string Name { get; set; }
        public string PropertyType { get; set; }
        public string Value { get; set; }
        public string TextureAssetPath { get; set; }
    }

    public sealed class MaterialManageRequest
    {
        public string Action { get; set; } = "inspect";
        public string AssetPath { get; set; }
        public string ShaderName { get; set; }
        public bool Overwrite { get; set; }
        public bool DryRun { get; set; } = true;
        public List<MaterialPropertyPatchModel> Properties { get; set; } = new List<MaterialPropertyPatchModel>();
        public List<string> EnableKeywords { get; set; } = new List<string>();
        public List<string> DisableKeywords { get; set; } = new List<string>();
    }

    public sealed class MaterialPropertyEntryModel
    {
        public string Name { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string PropertyType { get; set; } = string.Empty;
        public string ValueText { get; set; } = string.Empty;
        public string TextureAssetPath { get; set; }
    }

    public sealed class MaterialManageResult
    {
        public string Action { get; set; } = string.Empty;
        public string AssetPath { get; set; } = string.Empty;
        public string ShaderName { get; set; } = string.Empty;
        public string RenderPipelineName { get; set; }
        public bool DryRun { get; set; }
        public bool Saved { get; set; }
        public bool Verified { get; set; }
        public string PreviousSha256 { get; set; }
        public string NewSha256 { get; set; }
        public List<string> EnabledKeywords { get; set; } = new List<string>();
        public List<MaterialPropertyEntryModel> Properties { get; set; } = new List<MaterialPropertyEntryModel>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class ScriptableObjectManageRequest
    {
        public string Action { get; set; } = "inspect";
        public string AssetPath { get; set; }
        public string TypeName { get; set; }
        public bool Overwrite { get; set; }
        public bool DryRun { get; set; } = true;
        public List<SerializedPatchEntryModel> Patches { get; set; } = new List<SerializedPatchEntryModel>();
    }

    public sealed class ScriptableObjectManageResult
    {
        public string Action { get; set; } = string.Empty;
        public string AssetPath { get; set; } = string.Empty;
        public string TypeName { get; set; } = string.Empty;
        public string FullTypeName { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool Saved { get; set; }
        public bool Verified { get; set; }
        public string PreviousSha256 { get; set; }
        public string NewSha256 { get; set; }
        public List<SerializedPropertyEntryModel> Properties { get; set; } = new List<SerializedPropertyEntryModel>();
        public List<SerializedPatchItemResultModel> PatchResults { get; set; } = new List<SerializedPatchItemResultModel>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class UiManageRequest
    {
        public string Action { get; set; } = "inspect";
        public string ScenePath { get; set; }
        public string PrefabPath { get; set; }
        public string ObjectPath { get; set; }
        public string ParentPath { get; set; }
        public string CanvasName { get; set; } = "Canvas";
        public string RenderMode { get; set; } = "ScreenSpaceOverlay";
        public string ScaleMode { get; set; } = "ScaleWithScreenSize";
        public string ReferenceResolution { get; set; } = "1920,1080";
        public float? MatchWidthOrHeight { get; set; }
        public string AnchorPreset { get; set; }
        public string AnchorMin { get; set; }
        public string AnchorMax { get; set; }
        public string Pivot { get; set; }
        public string AnchoredPosition { get; set; }
        public string SizeDelta { get; set; }
        public string OffsetMin { get; set; }
        public string OffsetMax { get; set; }
        public string Text { get; set; }
        public float? FontSize { get; set; }
        public string Color { get; set; }
        public string SpriteAssetPath { get; set; }
        public bool? RaycastTarget { get; set; }
        public bool DryRun { get; set; } = true;
    }

    public sealed class UiPersistentListenerModel
    {
        public string EventName { get; set; } = string.Empty;
        public string TargetObjectName { get; set; } = string.Empty;
        public string TargetTypeName { get; set; } = string.Empty;
        public string MethodName { get; set; } = string.Empty;
        public string Mode { get; set; } = string.Empty;
    }

    public sealed class UiManageResult
    {
        public string Action { get; set; } = string.Empty;
        public string TargetKind { get; set; } = string.Empty;
        public string AssetOrScenePath { get; set; } = string.Empty;
        public string ObjectPath { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool Saved { get; set; }
        public bool Verified { get; set; }
        public string PreviousSha256 { get; set; }
        public string NewSha256 { get; set; }
        public string CanvasRenderMode { get; set; }
        public string RectAnchorMin { get; set; }
        public string RectAnchorMax { get; set; }
        public string RectAnchoredPosition { get; set; }
        public string RectSizeDelta { get; set; }
        public string TextValue { get; set; }
        public float? FontSize { get; set; }
        public string ColorHex { get; set; }
        public string SpriteAssetPath { get; set; }
        public List<UiPersistentListenerModel> PersistentListeners { get; set; } = new List<UiPersistentListenerModel>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class AnimatorBlendChildModel
    {
        public string ClipAssetPath { get; set; }
        public float Threshold { get; set; }
        public float PositionX { get; set; }
        public float PositionY { get; set; }
    }

    public sealed class AnimatorControllerManageRequest
    {
        public string Action { get; set; } = "inspect";
        public string AssetPath { get; set; }
        public bool Overwrite { get; set; }
        public bool DryRun { get; set; } = true;
        public int LayerIndex { get; set; }
        public string LayerName { get; set; }
        public float? LayerWeight { get; set; }
        public string ParameterName { get; set; }
        public string ParameterType { get; set; }
        public string StateName { get; set; }
        public string ClipAssetPath { get; set; }
        public string SourceState { get; set; }
        public string DestinationState { get; set; }
        public bool IsAnyState { get; set; }
        public bool IsExit { get; set; }
        public bool? HasExitTime { get; set; }
        public float? ExitTime { get; set; }
        public float? TransitionDuration { get; set; }
        public int? TransitionIndex { get; set; }
        public string ConditionMode { get; set; }
        public float? ConditionThreshold { get; set; }
        public string BlendTreeName { get; set; }
        public string BlendType { get; set; } = "Simple1D";
        public string BlendParameter { get; set; }
        public string BlendParameterY { get; set; }
        public List<AnimatorBlendChildModel> BlendChildren { get; set; } = new List<AnimatorBlendChildModel>();
    }

    public sealed class AnimatorParameterSummaryModel
    {
        public string Name { get; set; } = string.Empty;
        public string Type { get; set; } = string.Empty;
        public string DefaultValue { get; set; } = string.Empty;
    }

    public sealed class AnimatorStateSummaryModel
    {
        public string Name { get; set; } = string.Empty;
        public string LayerName { get; set; } = string.Empty;
        public int LayerIndex { get; set; }
        public bool IsDefault { get; set; }
        public bool IsBlendTree { get; set; }
        public string MotionAssetPath { get; set; }
        public string MotionName { get; set; }
        public int TransitionsCount { get; set; }
    }

    public sealed class AnimatorTransitionSummaryModel
    {
        public string LayerName { get; set; } = string.Empty;
        public int LayerIndex { get; set; }
        public string SourceState { get; set; } = string.Empty;
        public string DestinationState { get; set; } = string.Empty;
        public bool IsAnyState { get; set; }
        public bool IsExit { get; set; }
        public bool HasExitTime { get; set; }
        public float ExitTime { get; set; }
        public float Duration { get; set; }
        public int ConditionsCount { get; set; }
    }

    public sealed class AnimatorControllerManageResult
    {
        public string AssetPath { get; set; } = string.Empty;
        public string Action { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool Saved { get; set; }
        public bool Verified { get; set; }
        public string PreviousSha256 { get; set; }
        public string NewSha256 { get; set; }
        public string ParameterName { get; set; }
        public string ParameterType { get; set; }
        public string StateName { get; set; }
        public int LayerIndex { get; set; }
        public int ParametersCount { get; set; }
        public int StatesCount { get; set; }
        public int LayersCount { get; set; }
        public int TransitionsCount { get; set; }
        public List<string> Layers { get; set; } = new List<string>();
        public List<AnimatorParameterSummaryModel> Parameters { get; set; } = new List<AnimatorParameterSummaryModel>();
        public List<AnimatorStateSummaryModel> States { get; set; } = new List<AnimatorStateSummaryModel>();
        public List<AnimatorTransitionSummaryModel> Transitions { get; set; } = new List<AnimatorTransitionSummaryModel>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class AssetImporterRequest
    {
        public string Action { get; set; } = "inspect";
        public string AssetPath { get; set; }
        public bool DryRun { get; set; } = true;
        public Dictionary<string, string> Settings { get; set; } = new Dictionary<string, string>();
    }

    public sealed class AssetImporterResult
    {
        public string Action { get; set; } = string.Empty;
        public string AssetPath { get; set; } = string.Empty;
        public string ImporterType { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool Saved { get; set; }
        public bool Verified { get; set; }
        public string PreviousSha256 { get; set; }
        public string NewSha256 { get; set; }
        public Dictionary<string, string> Settings { get; set; } = new Dictionary<string, string>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class AssetUsagesRequest
    {
        public string AssetPath { get; set; }
        public int Limit { get; set; } = 100;
        public bool IncludeScenes { get; set; } = true;
    }

    public sealed class AssetUsageEntryModel
    {
        public string ReferencerPath { get; set; } = string.Empty;
        public string AssetType { get; set; } = string.Empty;
        public bool IsScene { get; set; }
        public bool IsPrefab { get; set; }
    }

    public sealed class AssetUsagesResult
    {
        public string AssetPath { get; set; } = string.Empty;
        public string AssetGuid { get; set; } = string.Empty;
        public int TotalReferencers { get; set; }
        public bool Truncated { get; set; }
        public List<AssetUsageEntryModel> Usages { get; set; } = new List<AssetUsageEntryModel>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class AssetRefactorRequest
    {
        public string Action { get; set; }
        public string AssetPath { get; set; }
        public string DestinationPath { get; set; }
        public string NewName { get; set; }
        public bool AllowDeleteWithUsages { get; set; }
        public bool DryRun { get; set; } = true;
    }

    public sealed class AssetRefactorResult
    {
        public string Action { get; set; } = string.Empty;
        public string AssetPath { get; set; } = string.Empty;
        public string DestinationPath { get; set; }
        public string NewName { get; set; }
        public bool DryRun { get; set; }
        public bool Executed { get; set; }
        public bool Verified { get; set; }
        public string PreviousSha256 { get; set; }
        public string NewSha256 { get; set; }
        public int ImpactedReferencersCount { get; set; }
        public List<string> ImpactedReferencers { get; set; } = new List<string>();
        public string Message { get; set; } = string.Empty;
    }
}
