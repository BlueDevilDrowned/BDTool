using System;

namespace BDTool.UnityCore
{
    /// <summary>
    /// 受限 Prefab 组件字段 patch 的可核对结果。首版只覆盖根对象唯一
    /// <see cref="UnityEngine.BoxCollider.isTrigger"/>。
    /// </summary>
    /// <remarks>
    /// 预览和已满足的请求不会加载临时内容、不会写文件，因此 newSha256 等于
    /// previousSha256、observedIsTrigger 等于 previousIsTrigger，且 saved 与 verified
    /// 都为 false。真实写入只有在同一导入根、同一组件持久 ID、目标值与新文件指纹
    /// 全部回读成功后才返回；进入保存流程后无法证明结果时服务抛出
    /// <see cref="UnityCoreException"/>，不返回部分成功。
    /// </remarks>
    [Serializable]
    public sealed class PrefabComponentModifyResult
    {
        public string AssetPath { get; set; } = string.Empty;

        public PrefabComponentModifyResultIdentity RootIdentity { get; set; } =
            new PrefabComponentModifyResultIdentity();

        /// <summary>与 RootIdentity.AssetGuid 相同的展平副本，便于直接消费；两者始终同源赋值。</summary>
        public string AssetGuid { get; set; } = string.Empty;

        /// <summary>与 RootIdentity.LocalFileId 相同的展平副本，便于直接消费；两者始终同源赋值。</summary>
        public string RootLocalFileId { get; set; } = string.Empty;

        public string ComponentLocalFileId { get; set; } = string.Empty;

        public string PreviousSha256 { get; set; } = string.Empty;

        public string NewSha256 { get; set; } = string.Empty;

        public bool PreviousIsTrigger { get; set; }

        public bool DesiredIsTrigger { get; set; }

        public bool ObservedIsTrigger { get; set; }

        public bool WouldChange { get; set; }

        public bool DryRun { get; set; }

        public bool Saved { get; set; }

        /// <summary>仅表示真实保存后已通过根/组件持久 ID、实际值与新 SHA 的完整回读。</summary>
        public bool Verified { get; set; }
    }

    /// <summary>
    /// 本次修改绑定的已导入主资产根标识；GUID 为小写，本地 ID 为规范十进制字符串。
    /// </summary>
    [Serializable]
    public sealed class PrefabComponentModifyResultIdentity
    {
        public string AssetGuid { get; set; } = string.Empty;

        public string LocalFileId { get; set; } = string.Empty;
    }
}
