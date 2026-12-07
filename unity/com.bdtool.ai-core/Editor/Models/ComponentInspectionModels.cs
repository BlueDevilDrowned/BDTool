using System.Collections.Generic;

namespace BDTool.UnityCore
{
    public sealed class ComponentInspectionRequest
    {
        public string ScenePath { get; set; }
        public string PrefabPath { get; set; }
        public string ObjectPath { get; set; }
        public string GlobalObjectId { get; set; }
        public string InstanceId { get; set; }
        public int? EditorProcessId { get; set; }
        public string ComponentType { get; set; }
        public int? ComponentIndex { get; set; }
        public string PropertyFilter { get; set; }
        public int MaxDepth { get; set; } = 4;
        public bool IncludeArrayElements { get; set; } = true;
        public int MaxArrayElements { get; set; } = 32;
        public int MaxProperties { get; set; } = 200;
    }

    public sealed class ComponentInspectionResult
    {
        public string TargetKind { get; set; } = string.Empty;
        public string AssetOrScenePath { get; set; } = string.Empty;
        public string ObjectPath { get; set; } = string.Empty;
        public string ObjectName { get; set; } = string.Empty;
        public string ComponentType { get; set; } = string.Empty;
        public string ComponentShortName { get; set; } = string.Empty;
        public int ComponentIndex { get; set; }
        public string GlobalObjectId { get; set; }
        public string InstanceId { get; set; }
        public int PropertyCount { get; set; }
        public bool Truncated { get; set; }
        public List<SerializedPropertyEntryModel> Properties { get; set; } = new List<SerializedPropertyEntryModel>();
    }

    public sealed class SerializedPropertyEntryModel
    {
        public string PropertyPath { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string PropertyType { get; set; } = string.Empty;
        public int Depth { get; set; }
        public bool IsArray { get; set; }
        public int? ArraySize { get; set; }
        public string ValueText { get; set; }
        public string EnumName { get; set; }
        public int? EnumIndex { get; set; }
        public SerializedObjectRefModel ObjectReference { get; set; }
        public bool ChildrenTruncated { get; set; }
    }

    public sealed class SerializedObjectRefModel
    {
        public string Name { get; set; } = string.Empty;
        public string TypeName { get; set; } = string.Empty;
        public string AssetPath { get; set; }
        public string Guid { get; set; }
        public long? LocalFileId { get; set; }
        public string InstanceId { get; set; }
        public string GlobalObjectId { get; set; }
        public bool IsMissingReference { get; set; }
    }

    public sealed class ComponentBatchInspectionRequest
    {
        public List<ComponentInspectionRequest> Queries { get; set; } = new List<ComponentInspectionRequest>();
        public bool ContinueOnError { get; set; } = true;
    }

    public sealed class ComponentBatchInspectionItemResult
    {
        public bool Ok { get; set; }
        public string TargetKind { get; set; } = string.Empty;
        public string AssetOrScenePath { get; set; } = string.Empty;
        public string ObjectPath { get; set; } = string.Empty;
        public string ObjectName { get; set; } = string.Empty;
        public string ComponentType { get; set; } = string.Empty;
        public string ComponentShortName { get; set; } = string.Empty;
        public int ComponentIndex { get; set; }
        public string GlobalObjectId { get; set; }
        public string InstanceId { get; set; }
        public int PropertyCount { get; set; }
        public bool Truncated { get; set; }
        public List<SerializedPropertyEntryModel> Properties { get; set; } = new List<SerializedPropertyEntryModel>();
        public string ErrorCode { get; set; }
        public string ErrorMessage { get; set; }
    }

    public sealed class ComponentBatchInspectionResult
    {
        public int BatchCount { get; set; }
        public int SucceededCount { get; set; }
        public int FailedCount { get; set; }
        public List<ComponentBatchInspectionItemResult> Items { get; set; } = new List<ComponentBatchInspectionItemResult>();
    }
}
