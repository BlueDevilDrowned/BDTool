namespace BDTool.Contracts.Unity
{
    /// <summary>最小 Prefab 组件添加的预览或写后证据；持久组件 ID 只在验证保存后存在。</summary>
    public sealed class UnityComponentAddData
    {
        public string AssetPath { get; set; } = string.Empty;
        public UnityPrefabRootIdentity RootIdentity { get; set; } = new UnityPrefabRootIdentity();
        public string TransformLocalFileId { get; set; } = string.Empty;
        public string ComponentKind { get; set; } = string.Empty;
        public string PreviousSha256 { get; set; } = string.Empty;
        public string NewSha256 { get; set; } = string.Empty;
        public string MetaSha256 { get; set; } = string.Empty;
        public bool WouldChange { get; set; }
        public bool DryRun { get; set; }
        public bool Saved { get; set; }
        public bool Verified { get; set; }

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public string? ComponentLocalFileId { get; set; }
    }
}
