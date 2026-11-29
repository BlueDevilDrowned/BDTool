namespace BDTool.Provider.Local.PrefabReview;

/// <summary>主机从自身程序集准备全新审查工程。调用方仅提供受绑定的快照，没有模板路径或现成工程入口。</summary>
public static class PrefabReviewProject
{
    // 固定目标名也是发布契约。绝不从资源名、来源工程或目录扫描推导输出路径。
    private static readonly string[] Template =
    [
        "Assets/Editor/ReviewBatch.cs", "Assets/Editor/ReviewPrefabAdmission.cs",
        "Assets/Editor/UnityCoreException.cs", "Assets/Editor/PrefabPatchInputValidation.cs",
        "Assets/Editor/PrefabRootPatchDiskGuard.cs", "Assets/Editor/PrefabComponentAddDiskGuard.cs",
        "Packages/manifest.json", "ProjectSettings/ProjectVersion.txt"
    ];

    /// <summary>在可信的主机专用根暂存两份输入并展开内置工具。只返回新运行；失败保留现场，不启动 Unity。</summary>
    public static string Stage(string ownedRoot, byte[] prefab, byte[] meta,
        string expectedPrefabSha256, string expectedMetaSha256)
    {
        var assembly = typeof(PrefabReviewProject).Assembly;
        string run = PrefabReviewInput.Stage(ownedRoot, prefab, meta, expectedPrefabSha256, expectedMetaSha256);
        foreach (string relative in Template)
        {
            string key = "BDTool.Review." + relative.Replace('/', '.');
            using Stream source = assembly.GetManifestResourceStream(key)
                ?? throw new InvalidDataException($"主机缺少内置模板资源：{key}");
            string destination = Path.Combine(run, "UnityProject", relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            source.CopyTo(target);
        }
        Directory.CreateDirectory(Path.Combine(run, "evidence"));
        return run;
    }
}
