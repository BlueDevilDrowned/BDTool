using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>仅验证全新隔离工程的原生导入索引；没有编辑器启动钩子或产品入口。</summary>
public static class P1DependencyProbe
{
    private const string ProjectPattern =
        @"\AE:/AI/BDTools/M7TestArea/p1-dependency-index/[0-9a-f]{32}/UnityProject\z";
    private const string FixtureName = "P1DependencyFixture";
    private const string FixturePath = "Assets/" + FixtureName;
    private const string RootPrefab = FixturePath + "/Root.prefab";
    private const string MiddlePrefab = FixturePath + "/Middle.prefab";
    private const string EndPrefab = FixturePath + "/End.prefab";
    private const string Leaf = FixturePath + "/IndependentLeaf.txt";
    private const string DiskOnly = FixturePath + "/DiskOnly.txt";

    /// <summary>由 -executeMethod 显式调用；任何断言失败直接抛出，让 batchmode 非零退出。</summary>
    public static void Run()
    {
        string project = ValidateTarget();
        AssertGiCache(project);
        RequireVacant(project, FixturePath);
        string folderGuid = AssetDatabase.CreateFolder("Assets", FixtureName);
        Require(!string.IsNullOrEmpty(folderGuid) && AssetDatabase.GUIDToAssetPath(folderGuid) == FixturePath,
            "Unity did not create the exact fixture folder");
        AssertPlainDirectory(Path.Combine(project, FixturePath));

        CreatePrefabChain(project);
        RequireVacant(project, Leaf);
        WriteNewText(Path.Combine(project, Leaf));
        AssetDatabase.ImportAsset(Leaf, ImportAssetOptions.ForceSynchronousImport);
        Require(AssetDatabase.LoadAssetAtPath<TextAsset>(Leaf) != null, "fixture leaf did not import as TextAsset");

        AssertDependencies(RootPrefab, false, MiddlePrefab);
        AssertDependencies(MiddlePrefab, false, EndPrefab);
        AssertDependencies(EndPrefab, false);
        AssertDependencies(Leaf, false);
        bool rawSelf = AssertDependencies(RootPrefab, true, EndPrefab, MiddlePrefab);
        rawSelf &= AssertDependencies(MiddlePrefab, true, EndPrefab);
        rawSelf &= AssertDependencies(EndPrefab, true);
        rawSelf &= AssertDependencies(Leaf, true);
        Require(rawSelf, "at least one raw recursive result omitted its own imported input");

        AssertDiskOnly(project);
        Debug.Log("P1_DEPENDENCY_PASS direct=Root>Middle>End transitive=Root>End+Middle " +
            "rawSelf=" + (rawSelf ? "present" : "absent") +
            " projectedSelf=excluded reverse=excluded leaf=empty unimported=disk-only gi=verified");
    }

    /// <summary>先用精确路径匹配排除其他工程，再从盘根逐级检查，避免访问联接后面的路径。</summary>
    private static string ValidateTarget()
    {
        Require(Application.isBatchMode, "requires Unity batchmode");
        Require(Application.unityVersion == "6000.6.0f1", "requires Unity 6000.6.0f1");
        string[] args = Environment.GetCommandLineArgs();
        Require(ArgumentValue(args, "-executeMethod") == "P1DependencyProbe.Run", "requires explicit -executeMethod");
        string project = ArgumentValue(args, "-projectPath").Replace('\\', '/');
        Require(Regex.IsMatch(project, ProjectPattern, RegexOptions.CultureInvariant),
            "-projectPath does not match the isolated run-id path");
        Require(string.Equals(Application.dataPath.Replace('\\', '/'), project + "/Assets", StringComparison.Ordinal),
            "Application.dataPath is not bound to -projectPath");

        var chain = new Stack<string>();
        for (var dir = new DirectoryInfo(Path.Combine(project, "Assets", "Editor")); dir != null; dir = dir.Parent)
            chain.Push(dir.FullName);
        foreach (string path in chain)
            AssertPlainDirectory(path);
        return project;
    }

    /// <summary>只读取当前 Editor 的 GI 缓存路径；不以启动参数代替实测，也不刷新或清理缓存。</summary>
    private static void AssertGiCache(string project)
    {
        MethodInfo getter = typeof(Lightmapping).GetMethod("get_diskCachePath",
            BindingFlags.Static | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
        Require(getter != null && getter.IsSpecialName && getter.ReturnType == typeof(string),
            "GI cache path getter unavailable or has an unexpected signature");
        string observed = (string)getter.Invoke(null, null);
        Require(!string.IsNullOrWhiteSpace(observed), "Editor did not report its GI cache path");

        // 只接受 E 盘绝对路径；不折叠可能跨越联接的 ..，也不访问 getter 返回的未知目录。
        string path = observed.Replace('\\', '/');
        Require(path.StartsWith("E:/", StringComparison.OrdinalIgnoreCase) &&
            !path.Split('/').Any(part => part == ".." || part == "."), "unexpected GI cache path form");
        string actual = Path.GetFullPath(path).Replace('\\', '/').TrimEnd('/');
        string expected = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(project), "gi")).Replace('\\', '/');
        Require(string.Equals(actual, expected, StringComparison.Ordinal), "GI cache is not the current run's gi directory");
        AssertPlainDirectory(expected);
    }

    /// <summary>同一参数只接受一次，避免重复选项对项目或入口产生歧义。</summary>
    private static string ArgumentValue(string[] args, string flag)
    {
        int index = -1;
        for (int i = 1; i < args.Length; i++)
        {
            if (!string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                continue;
            Require(index < 0, "duplicate option: " + flag);
            index = i;
        }
        Require(index >= 0 && index + 1 < args.Length, "missing option value: " + flag);
        return args[index + 1];
    }

    /// <summary>新增目录和每一级父目录都必须为普通目录。</summary>
    private static void AssertPlainDirectory(string path)
    {
        FileAttributes kind = File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint);
        Require(kind == FileAttributes.Directory, "expected a plain directory: " + path);
    }

    /// <summary>即使存在的是残留 .meta 或断开的联接，也不允许覆盖。</summary>
    private static void RequireVacant(string project, string assetPath)
    {
        foreach (string relative in new[] { assetPath, assetPath + ".meta" })
        {
            try
            {
                File.GetAttributes(Path.Combine(project, relative));
            }
            catch (FileNotFoundException)
            {
                continue;
            }
            throw new InvalidOperationException("P1 dependency probe refused to overwrite " + relative);
        }
    }

    /// <summary>在临时预览场景构造普通父对象与嵌套实例，不保存任何场景文件。</summary>
    private static void CreatePrefabChain(string project)
    {
        Scene preview = EditorSceneManager.NewPreviewScene();
        try
        {
            GameObject end = SavePrefab(project, preview, EndPrefab, null);
            GameObject middle = SavePrefab(project, preview, MiddlePrefab, end);
            SavePrefab(project, preview, RootPrefab, middle);
        }
        finally
        {
            EditorSceneManager.ClosePreviewScene(preview);
        }
    }

    /// <summary>保留嵌套实例的资产链接，使每个 prefab 只显式引用下一跳。</summary>
    private static GameObject SavePrefab(string project, Scene preview, string assetPath, GameObject childPrefab)
    {
        RequireVacant(project, assetPath);
        var parent = new GameObject(Path.GetFileNameWithoutExtension(assetPath));
        SceneManager.MoveGameObjectToScene(parent, preview);
        if (childPrefab != null)
        {
            var child = PrefabUtility.InstantiatePrefab(childPrefab, preview) as GameObject;
            Require(child != null, "failed to instantiate nested prefab: " + assetPath);
            child.transform.SetParent(parent.transform, false);
        }
        GameObject saved = PrefabUtility.SaveAsPrefabAsset(parent, assetPath, out bool success);
        Require(success && saved != null, "failed to save and import prefab: " + assetPath);
        return saved;
    }

    /// <summary>读取真实原生数组，记录自身，再按决策投影；精确集合同时检查多跳和反向边。</summary>
    private static bool AssertDependencies(string assetPath, bool recursive, params string[] expected)
    {
        Require(AssetDatabase.LoadMainAssetAtPath(assetPath) != null &&
            !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(assetPath)), "not indexed: " + assetPath);
        string[] raw = AssetDatabase.GetDependencies(assetPath, recursive);
        bool rawSelf = raw.Contains(assetPath, StringComparer.Ordinal);
        string[] projected = raw.Where(path => !string.Equals(path, assetPath, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        Require(projected.SequenceEqual(expected, StringComparer.Ordinal),
            $"unexpected {(recursive ? "transitive" : "direct")} dependencies for {assetPath}: " +
            $"expected [{string.Join(", ", expected)}], got [{string.Join(", ", projected)}]");
        return rawSelf;
    }

    /// <summary>在已导入叶子的查询之后只写一个文件；用索引成员资格区分磁盘文件和合法空页。</summary>
    private static void AssertDiskOnly(string project)
    {
        RequireVacant(project, DiskOnly);
        string diskPath = Path.Combine(project, DiskOnly);
        AssetDatabase.DisallowAutoRefresh();
        try
        {
            WriteNewText(diskPath);
            Require(File.Exists(diskPath) &&
                string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(DiskOnly)) &&
                AssetDatabase.LoadMainAssetAtPath(DiskOnly) == null && !File.Exists(diskPath + ".meta"),
                "disk-only asset was missing or appeared in the imported index");
        }
        finally
        {
            AssetDatabase.AllowAutoRefresh();
        }
    }

    /// <summary>原子地新建文本文件，避免任何写入覆盖已有资产。</summary>
    private static void WriteNewText(string path)
    {
        using (var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write)))
            writer.WriteLine("P1 synthetic text asset");
    }

    /// <summary>统一失败标识，不吞掉会导致非零退出的异常。</summary>
    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException("P1 dependency probe failed: " + message);
    }
}
