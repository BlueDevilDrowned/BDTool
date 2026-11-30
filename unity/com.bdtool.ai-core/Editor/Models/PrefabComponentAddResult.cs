using System;

namespace BDTool.UnityCore
{
    /// <summary>
    /// M11.6 向普通 Prefab 根添加默认 BoxCollider 的可核对结果。
    /// </summary>
    /// <remarks>
    /// 预览不加载临时内容、不保存、不导入，因此 newSha256 等于 previousSha256，
    /// componentLocalFileId 为 null，saved 与 verified 都为 false。真实写入只有在同一根、
    /// 同一 Transform、唯一新 BoxCollider 的持久标识、磁盘文档互证以及逐字节重建全部成立后
    /// 才返回；进入写入阶段后无法证明结果时服务抛出 WriteFailed，不返回部分成功。
    /// </remarks>
    [Serializable]
    public sealed class PrefabComponentAddResult
    {
        public string AssetPath { get; set; } = string.Empty;

        public string AssetGuid { get; set; } = string.Empty;

        public string RootLocalFileId { get; set; } = string.Empty;

        public string TransformLocalFileId { get; set; } = string.Empty;

        public string ComponentKind { get; set; } = string.Empty;

        public string PreviousSha256 { get; set; } = string.Empty;

        public string NewSha256 { get; set; } = string.Empty;

        public string MetaSha256 { get; set; } = string.Empty;

        public bool WouldChange { get; set; }

        public bool DryRun { get; set; }

        public bool Saved { get; set; }

        public bool Verified { get; set; }

        /// <summary>预览时为 null；真实写入验证成功后为唯一新组件的持久本地 ID。</summary>
        public string ComponentLocalFileId { get; set; }
    }
}
