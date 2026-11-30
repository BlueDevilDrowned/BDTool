using System;
using System.Collections.Generic;

namespace BDTool.UnityCore
{
    /// <summary>
    /// 单个磁盘 Prefab 的只读检查结果。
    /// SHA-256 只对应检查时读取的这一个文件原始字节，不代表导入缓存、嵌套依赖或
    /// Editor 内未保存状态一致；节点与槽位索引仅用于解释本次响应，不是写入引用或 CAS。
    /// </summary>
    [Serializable]
    public sealed class PrefabInspectionResult
    {
        public string AssetPath { get; set; } = string.Empty;

        public string Sha256 { get; set; } = string.Empty;

        public string UnityVersion { get; set; } = string.Empty;

        /// <summary>仅当可从导入态主资产根读取时成对返回；标识不表示目标可写。</summary>
        public string RootAssetGuid { get; set; }

        public string RootLocalFileId { get; set; }

        /// <summary>
        /// 仅在显式 opt-in、根形态合格且唯一 BoxCollider 具有同资产持久标识时返回；
        /// 默认调用和不可验证形态保持 null。该值只是导入态只读观察，不是写权限或 CAS 凭据。
        /// </summary>
        public PrefabInspectionRootBoxCollider RootBoxCollider { get; set; }

        public List<PrefabInspectionNode> Nodes { get; set; } = new List<PrefabInspectionNode>();

        /// <summary>对象或深度预算截断了层级；此时结果不能视为已看到完整 Prefab。</summary>
        public bool HierarchyTruncated { get; set; }

        /// <summary>组件槽位预算截断了组件；显式 maxComponentSlots=0 不计作截断。</summary>
        public bool ComponentsTruncated { get; set; }
    }

    /// <summary>
    /// 先序遍历中的一个 Prefab 节点。ParentIndex 为 null 表示根节点；
    /// 节点按 Unity sibling 顺序返回，Index 等于返回数组中的位置。
    /// </summary>
    [Serializable]
    public sealed class PrefabInspectionNode
    {
        public int Index { get; set; }

        public int? ParentIndex { get; set; }

        public string Name { get; set; } = string.Empty;

        public bool ActiveSelf { get; set; }

        public List<PrefabInspectionComponent> Components { get; set; } = new List<PrefabInspectionComponent>();
    }

    /// <summary>
    /// 对象上的一个组件槽位。缺失脚本只保留槽位并标记 MissingScript，
    /// 不猜测类型；正常组件同时提供类型全名和程序集名，且不读取任何序列化值。
    /// </summary>
    [Serializable]
    public sealed class PrefabInspectionComponent
    {
        public int SlotIndex { get; set; }

        public bool MissingScript { get; set; }

        /// <summary>缺失脚本时为 null，接收方允许该字段省略或为 null。</summary>
        public string TypeFullName { get; set; }

        /// <summary>缺失脚本时为 null，接收方允许该字段省略或为 null。</summary>
        public string AssemblyName { get; set; }
    }

    /// <summary>
    /// 根对象唯一 BoxCollider 的导入态只读观察。ComponentLocalFileId 是同资产持久本地 ID
    /// 的规范十进制文本；该对象不表示目标可写，也不替代修改请求里的 CAS 与旧值核对。
    /// </summary>
    [Serializable]
    public sealed class PrefabInspectionRootBoxCollider
    {
        public string ComponentLocalFileId { get; set; } = string.Empty;

        public bool IsTrigger { get; set; }
    }
}
