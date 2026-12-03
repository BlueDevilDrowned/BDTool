namespace BDTool.Contracts.Unity
{
    /// <summary>unity.gameobject.create 的稳定预览或创建回读结果。</summary>
    public sealed class UnityGameObjectCreateData
    {
        public string SceneName { get; set; } = string.Empty;
        public string ScenePath { get; set; } = string.Empty;
        public string InstanceId { get; set; } = string.Empty;
        public string HierarchyPath { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string? Primitive { get; set; }
        public string? ParentPath { get; set; }
        public bool ActiveSelf { get; set; }
        public string Tag { get; set; } = string.Empty;
        public int Layer { get; set; }
        public bool DryRun { get; set; }
        public bool Created { get; set; }
        public bool Verified { get; set; }
    }

    /// <summary>unity.gameobject.modify 的稳定预览或修改回读结果。</summary>
    public sealed class UnityGameObjectModifyData
    {
        public string SceneName { get; set; } = string.Empty;
        public string ScenePath { get; set; } = string.Empty;
        public string InstanceId { get; set; } = string.Empty;
        public string HierarchyPath { get; set; } = string.Empty;
        public string PreviousHierarchyPath { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public bool ActiveSelf { get; set; }
        public string Tag { get; set; } = string.Empty;
        public int Layer { get; set; }
        public bool Modified { get; set; }
        public bool DryRun { get; set; }
        public bool WouldChange { get; set; }
        public bool Verified { get; set; }
    }

    /// <summary>unity.gameobject.delete 的稳定预览或删除回读结果。</summary>
    public sealed class UnityGameObjectDeleteData
    {
        public string SceneName { get; set; } = string.Empty;
        public string ScenePath { get; set; } = string.Empty;
        public string InstanceId { get; set; } = string.Empty;
        public string HierarchyPath { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool WouldDelete { get; set; }
        public bool Deleted { get; set; }
        public bool Verified { get; set; }
    }
}
