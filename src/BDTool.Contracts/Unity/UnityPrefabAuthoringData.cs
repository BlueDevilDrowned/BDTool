namespace BDTool.Contracts.Unity
{
    /// <summary>unity.prefab.create 的稳定预览或创建回读结果。</summary>
    public sealed class UnityPrefabCreateData
    {
        public string SceneName { get; set; } = string.Empty;
        public string ScenePath { get; set; } = string.Empty;
        public string SourceHierarchyPath { get; set; } = string.Empty;
        public string PrefabPath { get; set; } = string.Empty;
        public string InstanceId { get; set; } = string.Empty;
        public bool Overwrite { get; set; }
        public string? PreviousSha256 { get; set; }
        public string? NewSha256 { get; set; }
        public bool DryRun { get; set; }
        public bool Created { get; set; }
        public bool Verified { get; set; }
    }

    /// <summary>unity.prefab.instantiate 的稳定预览或实例化回读结果。</summary>
    public sealed class UnityPrefabInstantiateData
    {
        public string SceneName { get; set; } = string.Empty;
        public string ScenePath { get; set; } = string.Empty;
        public string PrefabPath { get; set; } = string.Empty;
        public string InstanceId { get; set; } = string.Empty;
        public string HierarchyPath { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string? ParentPath { get; set; }
        public bool DryRun { get; set; }
        public bool Instantiated { get; set; }
        public bool Verified { get; set; }
    }

    /// <summary>unity.prefab.apply-instance 的稳定预览或覆盖写回结果。</summary>
    public sealed class UnityPrefabApplyInstanceData
    {
        public string SceneName { get; set; } = string.Empty;
        public string ScenePath { get; set; } = string.Empty;
        public string HierarchyPath { get; set; } = string.Empty;
        public string SourcePrefabPath { get; set; } = string.Empty;
        public string? PreviousSha256 { get; set; }
        public string? NewSha256 { get; set; }
        public bool DryRun { get; set; }
        public bool Applied { get; set; }
        public bool Verified { get; set; }
    }

    /// <summary>unity.prefab.revert-instance 的稳定预览或实例回退结果。</summary>
    public sealed class UnityPrefabRevertInstanceData
    {
        public string SceneName { get; set; } = string.Empty;
        public string ScenePath { get; set; } = string.Empty;
        public string HierarchyPath { get; set; } = string.Empty;
        public string SourcePrefabPath { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool Reverted { get; set; }
        public bool Verified { get; set; }
    }
}
