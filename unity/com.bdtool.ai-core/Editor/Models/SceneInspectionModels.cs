using System.Collections.Generic;

namespace BDTool.UnityCore
{
    public sealed class SceneInspectionResult
    {
        public string SceneName { get; set; } = string.Empty;
        public string ScenePath { get; set; } = string.Empty;
        public bool IsDirty { get; set; }
        public int ObjectCount { get; set; }
        public bool Truncated { get; set; }
        public List<SceneInspectionNode> Hierarchy { get; set; } = new List<SceneInspectionNode>();
    }

    public sealed class SceneInspectionNode
    {
        public string Name { get; set; } = string.Empty;
        public string HierarchyPath { get; set; } = string.Empty;
        public bool ActiveSelf { get; set; }
        public List<string> Components { get; set; } = new List<string>();
        public SceneObjectReference Reference { get; set; }
        public SceneTransformSummary Transform { get; set; }
        public List<SceneInspectionNode> Children { get; set; } = new List<SceneInspectionNode>();
    }

    public sealed class SceneObjectReference
    {
        public string InstanceId { get; set; } = string.Empty;
        public int EditorProcessId { get; set; }
        public string ScenePath { get; set; } = string.Empty;
        public string GlobalObjectId { get; set; } = string.Empty;
    }

    public sealed class SceneTransformSummary
    {
        public SceneVector3 LocalPosition { get; set; } = new SceneVector3();
        public SceneVector3 LocalEulerAngles { get; set; } = new SceneVector3();
        public SceneVector3 LocalScale { get; set; } = new SceneVector3();
    }

    public sealed class SceneVector3
    {
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
    }
}
