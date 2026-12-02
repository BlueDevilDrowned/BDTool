using System.Collections.Generic;

namespace BDTool.Contracts.Unity
{
    /// <summary>
    /// unity.prefab.inspect 的规范化输入。预算由 Handler 在提交 Provider 前校验，
    /// 其中 maxComponentSlots 是整次结果共享的槽位预算，0 表示不读取组件。
    /// </summary>
    public sealed class UnityPrefabInspectionQuery
    {
        public const int DefaultMaxDepth = 8;
        public const int DefaultMaxObjects = 500;
        public const int DefaultMaxComponentSlots = 1500;
        public const int MaximumMaxDepth = 32;
        public const int MaximumMaxObjects = 2000;
        public const int MaximumMaxComponentSlots = 5000;

        public string AssetPath { get; set; } = string.Empty;
        public int MaxDepth { get; set; } = DefaultMaxDepth;
        public int MaxObjects { get; set; } = DefaultMaxObjects;
        public int MaxComponentSlots { get; set; } = DefaultMaxComponentSlots;

        /// <summary>
        /// 仅显式 opt-in 时为 true。null 表示调用方未请求，Runner 的 null 省略序列化
        /// 会让旧 Provider wire 保持完全不变；false 也会在输入层归一化为 null。
        /// </summary>
        public bool? IncludeRootBoxColliderState { get; set; }
    }

    /// <summary>
    /// 单个磁盘 Prefab 文件的只读快照。SHA 只证明文件内容，不代表导入缓存、
    /// 依赖资产或 Editor 内未保存状态一致。
    /// </summary>
    public sealed class UnityPrefabInspectionData
    {
        public string AssetPath { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        public string UnityVersion { get; set; } = string.Empty;
        public UnityPrefabRootIdentity? RootIdentity { get; set; }

        // netstandard2.1 的 Contracts 目标不引用 System.Text.Json；公共结果序列化器运行在
        // net10.0，因此只在该目标上附加省略 null 的条件，避免旧 inspect 结果多出空字段。
#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public UnityPrefabRootBoxCollider? RootBoxCollider { get; set; }

        public List<UnityPrefabNode> Nodes { get; set; } = new List<UnityPrefabNode>();
        public bool HierarchyTruncated { get; set; }
        public bool ComponentsTruncated { get; set; }
    }

    /// <summary>
    /// 根对象唯一 BoxCollider 的导入态只读观察。本地 ID 必须是规范十进制文本；
    /// 该对象只用于衔接后续修改请求，不表示写权限或 CAS 凭据。
    /// </summary>
    public sealed class UnityPrefabRootBoxCollider
    {
        public string ComponentLocalFileId { get; set; } = string.Empty;
        public bool IsTrigger { get; set; }
    }

    /// <summary>
    /// 先序遍历中的一个 Prefab 节点。Index 仅用于解释本次返回，不是写入引用；
    /// ParentIndex 的 null 表示根节点；公共结果序列化器保留 null 字段，
    /// 避免调用方必须把“字段缺失”和“根节点”混为同一语义。
    /// </summary>
    public sealed class UnityPrefabNode
    {
        public int Index { get; set; }

        public int? ParentIndex { get; set; }

        public string Name { get; set; } = string.Empty;
        public bool ActiveSelf { get; set; }
        public List<UnityPrefabComponent> Components { get; set; } = new List<UnityPrefabComponent>();
    }

    /// <summary>
    /// 对象中的一个组件槽位。缺失脚本保留槽位但无法安全推断类型，因此类型和
    /// 程序集字段为 null；正常组件必须同时提供两个非空标识。
    /// </summary>
    public sealed class UnityPrefabComponent
    {
        public int SlotIndex { get; set; }
        public bool MissingScript { get; set; }
        public string? TypeFullName { get; set; }
        public string? AssemblyName { get; set; }
    }
}
