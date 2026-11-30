namespace BDTool.Contracts.Unity
{
    /// <summary>单个根 BoxCollider 的持久身份、计划和实际写后证据；预览不是保存或验证成功。</summary>
    public sealed class UnityComponentModifyData
    {
        public string AssetPath { get; set; } = string.Empty;
        public UnityPrefabRootIdentity RootIdentity { get; set; } = new UnityPrefabRootIdentity();
        public string ComponentLocalFileId { get; set; } = string.Empty;
        public string PreviousSha256 { get; set; } = string.Empty;
        public string NewSha256 { get; set; } = string.Empty;
        public bool PreviousIsTrigger { get; set; }
        public bool DesiredIsTrigger { get; set; }
        public bool ObservedIsTrigger { get; set; }
        public bool WouldChange { get; set; }
        public bool DryRun { get; set; }
        public bool Saved { get; set; }
        public bool Verified { get; set; }
    }
}
