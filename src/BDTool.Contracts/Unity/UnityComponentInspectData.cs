using System.Collections.Generic;

namespace BDTool.Contracts.Unity
{
    /// <summary>
    /// 只读检视场景或 Prefab 对象上指定组件的序列化字段与引用目标请求。
    /// </summary>
    public sealed class UnityComponentInspectQuery
    {
        public const int DefaultMaxDepth = 4;
        public const int MaximumMaxDepth = 12;
        public const int DefaultMaxArrayElements = 32;
        public const int MaximumMaxArrayElements = 256;
        public const int DefaultMaxProperties = 200;
        public const int MaximumMaxProperties = 1000;

        public string? ScenePath { get; set; }
        public string? PrefabPath { get; set; }
        public string? ObjectPath { get; set; }
        public string? GlobalObjectId { get; set; }
        public string? InstanceId { get; set; }
        public int? EditorProcessId { get; set; }
        public string? ComponentType { get; set; }
        public int? ComponentIndex { get; set; }
        public string? PropertyFilter { get; set; }
        public int MaxDepth { get; set; } = DefaultMaxDepth;
        public bool IncludeArrayElements { get; set; } = true;
        public int MaxArrayElements { get; set; } = DefaultMaxArrayElements;
        public int MaxProperties { get; set; } = DefaultMaxProperties;
    }

    /// <summary>
    /// 组件序列化字段只读检视结果。
    /// </summary>
    public sealed class UnityComponentInspectData
    {
        public string TargetKind { get; set; } = string.Empty;
        public string AssetOrScenePath { get; set; } = string.Empty;
        public string ObjectPath { get; set; } = string.Empty;
        public string ObjectName { get; set; } = string.Empty;
        public string ComponentType { get; set; } = string.Empty;
        public string ComponentShortName { get; set; } = string.Empty;
        public int ComponentIndex { get; set; }
#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public string? GlobalObjectId { get; set; }

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public string? InstanceId { get; set; }

        public int PropertyCount { get; set; }
        public bool Truncated { get; set; }
        public List<UnitySerializedPropertyEntry> Properties { get; set; } = new List<UnitySerializedPropertyEntry>();

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public bool? Compact { get; set; }

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public int? BatchCount { get; set; }

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public int? SucceededCount { get; set; }

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public int? FailedCount { get; set; }

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public List<UnityComponentInspectBatchItem>? BatchItems { get; set; }
    }

    /// <summary>
    /// 批量组件检查中的单项结果。
    /// </summary>
    public sealed class UnityComponentInspectBatchItem
    {
        public bool Ok { get; set; }
        public string TargetKind { get; set; } = string.Empty;
        public string AssetOrScenePath { get; set; } = string.Empty;
        public string ObjectPath { get; set; } = string.Empty;
        public string ObjectName { get; set; } = string.Empty;
        public string ComponentType { get; set; } = string.Empty;
        public string ComponentShortName { get; set; } = string.Empty;
        public int ComponentIndex { get; set; }

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public string? GlobalObjectId { get; set; }

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public string? InstanceId { get; set; }

        public int PropertyCount { get; set; }
        public bool Truncated { get; set; }
        public List<UnitySerializedPropertyEntry> Properties { get; set; } = new List<UnitySerializedPropertyEntry>();

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public string? ErrorCode { get; set; }

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public string? ErrorMessage { get; set; }
    }

    /// <summary>
    /// 单个 SerializedProperty 的只读投影。
    /// </summary>
    public sealed class UnitySerializedPropertyEntry
    {
        public string PropertyPath { get; set; } = string.Empty;

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public string? Name { get; set; } = string.Empty;

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public string? DisplayName { get; set; } = string.Empty;

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public string? PropertyType { get; set; } = string.Empty;

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
#endif
        public int Depth { get; set; }

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
#endif
        public bool IsArray { get; set; }

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public int? ArraySize { get; set; }

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public string? ValueText { get; set; }

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public string? EnumName { get; set; }

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public int? EnumIndex { get; set; }

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public UnitySerializedObjectRef? ObjectReference { get; set; }

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
#endif
        public bool ChildrenTruncated { get; set; }
    }

    /// <summary>
    /// SerializedProperty.objectReferenceValue 的只读引用详情。
    /// </summary>
    public sealed class UnitySerializedObjectRef
    {
        public string Name { get; set; } = string.Empty;
        public string TypeName { get; set; } = string.Empty;

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public string? AssetPath { get; set; }

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public string? Guid { get; set; }

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public long? LocalFileId { get; set; }

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public string? InstanceId { get; set; }

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public string? GlobalObjectId { get; set; }

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
#endif
        public bool IsMissingReference { get; set; }
    }
}
