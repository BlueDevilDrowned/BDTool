using System.Collections.Generic;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Projects;

namespace BDTool.Contracts.Unity
{
    /// <summary>检查活动场景；预算限制返回结果，而不是 Provider 获取的场景数据。</summary>
    public sealed class UnitySceneInspectionQuery
    {
        public const int DefaultMaxDepth = 8;
        public const int DefaultMaxObjects = 500;
        public const int MaximumMaxDepth = 32;
        public const int MaximumMaxObjects = 2000;

        public int MaxDepth { get; set; } = DefaultMaxDepth;
        public int MaxObjects { get; set; } = DefaultMaxObjects;
        public UnityObjectSelector? Target { get; set; }
    }

    /// <summary>按唯一层级路径或带进程和场景前置条件的实例 ID 定位对象；两种模式互斥。</summary>
    public sealed class UnityObjectSelector
    {
        public string? HierarchyPath { get; set; }
        public string? InstanceId { get; set; }
        public int? EditorProcessId { get; set; }
        public string? ScenePath { get; set; }
    }

    /// <summary>当前已加载场景中的只读引用，不是跨重启持久标识，也不是写入凭证。</summary>
    public sealed class UnityObjectReference
    {
        /// <summary>使用十进制文本保留 Unity 64 位 ID 的全部精度。</summary>
        public string InstanceId { get; set; } = string.Empty;
        public int EditorProcessId { get; set; }
        public string ScenePath { get; set; } = string.Empty;

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public string? GlobalObjectId { get; set; }
    }

    /// <summary>活动场景或目标对象子树的快照；空路径表示未保存的场景。</summary>
    public sealed class UnitySceneInspectionData
    {
        public string SceneName { get; set; } = string.Empty;
        public string ScenePath { get; set; } = string.Empty;
        public bool IsDirty { get; set; }
        public int ObjectCount { get; set; }
        public bool Truncated { get; set; }
        public List<UnityInspectedObject> Hierarchy { get; set; } = new List<UnityInspectedObject>();
    }

    /// <summary>只读对象摘要；ActiveSelf 不包含父级对象的激活影响。</summary>
    public sealed class UnityInspectedObject
    {
        public string Name { get; set; } = string.Empty;
        public string HierarchyPath { get; set; } = string.Empty;
        public bool ActiveSelf { get; set; }
        public List<string> Components { get; set; } = new List<string>();
        public UnityObjectReference? Reference { get; set; }

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public UnityTransformSummary? Transform { get; set; }

        public List<UnityInspectedObject> Children { get; set; } = new List<UnityInspectedObject>();
    }

    /// <summary>只读局部变换摘要。</summary>
    public sealed class UnityTransformSummary
    {
        public UnityVector3Data LocalPosition { get; set; } = new UnityVector3Data();
        public UnityVector3Data LocalEulerAngles { get; set; } = new UnityVector3Data();
        public UnityVector3Data LocalScale { get; set; } = new UnityVector3Data();
    }

    /// <summary>三维向量只读数据。</summary>
    public sealed class UnityVector3Data
    {
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
    }

    /// <summary>一次项目诊断汇总；场景和 Console 缺失时由步骤结果区分未请求与失败。</summary>
    public sealed class UnityProjectInspectionData
    {
        /// <summary>仅描述按步骤顺序读取的方式，不提供项目修订号，也不保证各项来自同一时点。</summary>
        public string ObservationMode => "sequential";

        public ProjectContextData? Context { get; set; }
        public UnitySceneInspectionData? Scene { get; set; }
        public ProjectConsoleStatusData? Console { get; set; }
        public List<UnityInspectionStep> Steps { get; set; } = new List<UnityInspectionStep>();
    }

    /// <summary>保留每个已请求步骤的稳定状态和错误，不以空结果代替失败。</summary>
    public sealed class UnityInspectionStep
    {
        public string Name { get; set; } = string.Empty;
        public OperationStatus Status { get; set; }
        public List<KernelError> Errors { get; set; } = new List<KernelError>();
    }
}
