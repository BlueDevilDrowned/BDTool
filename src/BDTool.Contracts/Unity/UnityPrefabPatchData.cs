namespace BDTool.Contracts.Unity
{
    /// <summary>
    /// 当前导入资产根对象的持久标识；本地 ID 用十进制字符串表示，避免 JSON 客户端丢失 64 位精度。
    /// 该标识不能替代文件指纹，也不表示资产形态支持写入。
    /// </summary>
    public sealed class UnityPrefabRootIdentity
    {
        public string AssetGuid { get; set; } = string.Empty;
        public string LocalFileId { get; set; } = string.Empty;
    }

    /// <summary>
    /// 受限根 activeSelf patch 的联合证据。预览和已满足的操作不保存，也不声称完成了写后验证。
    /// </summary>
    public sealed class UnityPrefabPatchData
    {
        public string AssetPath { get; set; } = string.Empty;
        public UnityPrefabRootIdentity RootIdentity { get; set; } = new UnityPrefabRootIdentity();
        public string PreviousSha256 { get; set; } = string.Empty;
        public string NewSha256 { get; set; } = string.Empty;
        public bool PreviousActiveSelf { get; set; }
        public bool DesiredActiveSelf { get; set; }
        public bool ObservedActiveSelf { get; set; }
        public bool WouldChange { get; set; }
        public bool DryRun { get; set; }
        public bool Saved { get; set; }
        public bool Verified { get; set; }
    }
}
