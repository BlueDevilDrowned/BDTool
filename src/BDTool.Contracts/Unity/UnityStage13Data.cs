using System.Collections.Generic;

namespace BDTool.Contracts.Unity
{
    /// <summary>unity.component.add-generic 通用组件添加返回数据。</summary>
    public sealed class UnityGenericComponentAddData
    {
        public string TargetKind { get; set; } = string.Empty;
        public string AssetOrScenePath { get; set; } = string.Empty;
        public string ObjectPath { get; set; } = string.Empty;
        public string ObjectName { get; set; } = string.Empty;
        public string ComponentType { get; set; } = string.Empty;
        public string ComponentShortName { get; set; } = string.Empty;
        public int ComponentIndex { get; set; }
        public string? GlobalObjectId { get; set; }
        public string? InstanceId { get; set; }
        public bool DryRun { get; set; }
        public bool Added { get; set; }
        public bool Verified { get; set; }
        public string? PreviousSha256 { get; set; }
        public string? NewSha256 { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    /// <summary>unity.serialized.write 通用序列化字段与引用写入返回数据。</summary>
    public sealed class UnitySerializedWriteData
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
        public string? PreviousSha256 { get; set; }
        public string? NewSha256 { get; set; }
        public List<UnitySerializedPatchItemResult> Results { get; set; } = new List<UnitySerializedPatchItemResult>();
        public string Message { get; set; } = string.Empty;
    }

    /// <summary>单条 SerializedProperty 补丁的应用/预览结果。</summary>
    public sealed class UnitySerializedPatchItemResult
    {
        public string PropertyPath { get; set; } = string.Empty;
        public string ValueKind { get; set; } = string.Empty;
        public bool Applied { get; set; }
        public string? PreviousValue { get; set; }
        public string? NewValue { get; set; }
        public string? ResolvedReferencePath { get; set; }
    }

    /// <summary>unity.material.manage 材质与管线状态返回数据。</summary>
    public sealed class UnityMaterialManageData
    {
        public string Action { get; set; } = string.Empty;
        public string AssetPath { get; set; } = string.Empty;
        public string ShaderName { get; set; } = string.Empty;
        public string? RenderPipelineName { get; set; }
        public bool DryRun { get; set; }
        public bool Saved { get; set; }
        public bool Verified { get; set; }
        public string? PreviousSha256 { get; set; }
        public string? NewSha256 { get; set; }
        public List<string> EnabledKeywords { get; set; } = new List<string>();
        public List<UnityMaterialPropertyEntry> Properties { get; set; } = new List<UnityMaterialPropertyEntry>();
        public string Message { get; set; } = string.Empty;
    }

    /// <summary>Material Shader 属性条目。</summary>
    public sealed class UnityMaterialPropertyEntry
    {
        public string Name { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string PropertyType { get; set; } = string.Empty;
        public string ValueText { get; set; } = string.Empty;
        public string? TextureAssetPath { get; set; }
    }

    /// <summary>unity.scriptableobject.manage 数据资产创建/检视/修改返回数据。</summary>
    public sealed class UnityScriptableObjectManageData
    {
        public string Action { get; set; } = string.Empty;
        public string AssetPath { get; set; } = string.Empty;
        public string TypeName { get; set; } = string.Empty;
        public string FullTypeName { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool Saved { get; set; }
        public bool Verified { get; set; }
        public string? PreviousSha256 { get; set; }
        public string? NewSha256 { get; set; }
        public List<UnitySerializedPropertyEntry> Properties { get; set; } = new List<UnitySerializedPropertyEntry>();
        public List<UnitySerializedPatchItemResult> PatchResults { get; set; } = new List<UnitySerializedPatchItemResult>();
        public string Message { get; set; } = string.Empty;
    }

    /// <summary>unity.ui.manage UGUI 组件管理返回数据。</summary>
    public sealed class UnityUiManageData
    {
        public string Action { get; set; } = string.Empty;
        public string TargetKind { get; set; } = string.Empty;
        public string AssetOrScenePath { get; set; } = string.Empty;
        public string ObjectPath { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool Saved { get; set; }
        public bool Verified { get; set; }
        public string? PreviousSha256 { get; set; }
        public string? NewSha256 { get; set; }
        public string? CanvasRenderMode { get; set; }
        public string? RectAnchorMin { get; set; }
        public string? RectAnchorMax { get; set; }
        public string? RectAnchoredPosition { get; set; }
        public string? RectSizeDelta { get; set; }
        public string? TextValue { get; set; }
        public float? FontSize { get; set; }
        public string? ColorHex { get; set; }
        public string? SpriteAssetPath { get; set; }
        public List<UnityUiPersistentListener> PersistentListeners { get; set; } = new List<UnityUiPersistentListener>();
        public string Message { get; set; } = string.Empty;
    }

    /// <summary>Button.onClick 等 UnityEvent 持久化绑定摘要。</summary>
    public sealed class UnityUiPersistentListener
    {
        public string EventName { get; set; } = string.Empty;
        public string TargetObjectName { get; set; } = string.Empty;
        public string TargetTypeName { get; set; } = string.Empty;
        public string MethodName { get; set; } = string.Empty;
        public string Mode { get; set; } = string.Empty;
    }

    /// <summary>unity.asset.importer 资产导入设置读写返回数据。</summary>
    public sealed class UnityAssetImporterData
    {
        public string Action { get; set; } = string.Empty;
        public string AssetPath { get; set; } = string.Empty;
        public string ImporterType { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool Saved { get; set; }
        public bool Verified { get; set; }
        public string? PreviousSha256 { get; set; }
        public string? NewSha256 { get; set; }
        public Dictionary<string, string> Settings { get; set; } = new Dictionary<string, string>();
        public string Message { get; set; } = string.Empty;
    }

    /// <summary>unity.asset.usages 资产反向引用查找结果。</summary>
    public sealed class UnityAssetUsagesData
    {
        public string AssetPath { get; set; } = string.Empty;
        public string AssetGuid { get; set; } = string.Empty;
        public int TotalReferencers { get; set; }
        public bool Truncated { get; set; }
        public List<UnityAssetUsageEntry> Usages { get; set; } = new List<UnityAssetUsageEntry>();
        public string Message { get; set; } = string.Empty;
    }

    /// <summary>引用目标资产的单个资产或场景条目。</summary>
    public sealed class UnityAssetUsageEntry
    {
        public string ReferencerPath { get; set; } = string.Empty;
        public string AssetType { get; set; } = string.Empty;
        public bool IsScene { get; set; }
        public bool IsPrefab { get; set; }
    }

    /// <summary>unity.asset.refactor 安全重命名/移动/删除资产结果。</summary>
    public sealed class UnityAssetRefactorData
    {
        public string Action { get; set; } = string.Empty;
        public string AssetPath { get; set; } = string.Empty;
        public string? DestinationPath { get; set; }
        public string? NewName { get; set; }
        public bool DryRun { get; set; }
        public bool Executed { get; set; }
        public bool Verified { get; set; }
        public string? PreviousSha256 { get; set; }
        public string? NewSha256 { get; set; }
        public int ImpactedReferencersCount { get; set; }
        public List<string> ImpactedReferencers { get; set; } = new List<string>();
        public string Message { get; set; } = string.Empty;
    }
}
