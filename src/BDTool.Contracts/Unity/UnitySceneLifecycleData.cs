namespace BDTool.Contracts.Unity
{
    /// <summary>unity.scene.open 的稳定只读/写入结果；不透传 Provider 原始载荷。</summary>
    public sealed class UnitySceneOpenData
    {
        public string ScenePath { get; set; } = string.Empty;
        public string SceneName { get; set; } = string.Empty;
        public bool Additive { get; set; }
        public bool IsLoaded { get; set; }
        public bool IsDirty { get; set; }
        public bool DryRun { get; set; }
        public bool WouldChange { get; set; }
        public string ActiveScenePathBefore { get; set; } = string.Empty;
        public bool ActiveSceneDirtyBefore { get; set; }
        public bool Verified { get; set; }
    }

    /// <summary>unity.scene.save 的稳定预览/保存回读结果。</summary>
    public sealed class UnitySceneSaveData
    {
        public string ScenePath { get; set; } = string.Empty;
        public string SceneName { get; set; } = string.Empty;
        public bool WasDirty { get; set; }
        public bool IsDirtyAfter { get; set; }
        public bool DryRun { get; set; }
        public bool Saved { get; set; }
        public bool Verified { get; set; }
        public string? PreviousSha256 { get; set; }
        public string? NewSha256 { get; set; }
    }
}
