using System;

namespace BDTool.UnityCore
{
    /// <summary>
    /// 受限 Prefab 根对象 activeSelf patch 的可核对结果。
    /// </summary>
    /// <remarks>
    /// 预览和已满足的请求不会写入文件，因此其 newSha256 等于 previousSha256、
    /// observedActiveSelf 等于 previousActiveSelf，且 saved 与 verified 都为 false。
    /// 真实写入只有在同一导入根标识、目标值和新文件指纹均回读成功后才返回；
    /// 保存后无法证明结果时服务抛出 <see cref="UnityCoreException"/>，不返回部分成功。
    /// </remarks>
    [Serializable]
    public sealed class PrefabRootPatchResult
    {
        public string AssetPath { get; set; } = string.Empty;

        public PrefabRootPatchResultIdentity RootIdentity { get; set; } = new PrefabRootPatchResultIdentity();

        public string PreviousSha256 { get; set; } = string.Empty;

        public string NewSha256 { get; set; } = string.Empty;

        public bool PreviousActiveSelf { get; set; }

        public bool DesiredActiveSelf { get; set; }

        public bool ObservedActiveSelf { get; set; }

        public bool WouldChange { get; set; }

        public bool DryRun { get; set; }

        public bool Saved { get; set; }

        /// <summary>仅表示真实保存后已通过导入根标识、实际值与新 SHA 的完整回读。</summary>
        public bool Verified { get; set; }
    }

    /// <summary>
    /// 本次 patch 绑定的已导入主资产根标识；GUID 为小写，本地 ID 为规范十进制字符串。
    /// </summary>
    [Serializable]
    public sealed class PrefabRootPatchResultIdentity
    {
        public string AssetGuid { get; set; } = string.Empty;

        public string LocalFileId { get; set; } = string.Empty;
    }
}
