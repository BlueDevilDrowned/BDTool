using System.Security.Cryptography;
using System.Text.Json;
using BDTool.Core.Workspace;

namespace BDTool.Provider.Local.PrefabReview;

/// <summary>在 Editor 退出期间盘点专用工程。信任主机独占运行根；遍历不是对并发写入者的文件系统事务。</summary>
internal sealed class ReviewInventory
{
    private const string LockPath = "Packages/packages-lock.json", Target = "Assets/target.prefab";
    private const int MaxItems = 512, MaxFile = 4 * 1024 * 1024, MaxTotal = 32 * 1024 * 1024;
    private static readonly string[] Roots = ["Assets", "Packages", "ProjectSettings"];
    private static readonly string[] TemplateFiles = [
        "Assets/Editor/ReviewBatch.cs", "Assets/Editor/ReviewPrefabAdmission.cs", "Assets/Editor/UnityCoreException.cs",
        "Assets/Editor/PrefabPatchInputValidation.cs", "Assets/Editor/PrefabRootPatchDiskGuard.cs",
        "Assets/Editor/PrefabComponentAddDiskGuard.cs", "Packages/manifest.json", "ProjectSettings/ProjectVersion.txt"
    ];
    private static readonly string[] TemplateDirs = [.. Roots, "Assets/Editor"];
    private readonly string _run;
    // null 表示目录（包括空目录），文件则只存小写 SHA。锁包语义必须验证本次哈希所用的同一份字节。
    private readonly SortedDictionary<string, string?> _items = new(StringComparer.Ordinal);
    private byte[]? _packageLock;
    private bool _otherTopLevel;

    private ReviewInventory(string run) => _run = run;

    /// <summary>固定四个证据名，完整采集成功后才排他创建清单；不递归进入 Library 等非持久目录。</summary>
    internal static ReviewInventory Capture(string run, string label)
    {
        if (label is not ("staged" or "warm" or "applied" or "readback")) throw new InvalidDataException("未知清单阶段。");
        var snapshot = new ReviewInventory(PrefabReviewSource.CheckedProjectRoot(run));
        string project = PrefabReviewSource.CheckedProjectRoot(Path.Combine(snapshot._run, "UnityProject"));
        string evidence = PrefabReviewSource.CheckedProjectRoot(Path.Combine(snapshot._run, "evidence"));
        int top = 0, total = 0;
        foreach (string path in Directory.EnumerateFileSystemEntries(project))
        {
            if (++top > MaxItems) throw new InvalidDataException("工程顶层项过多。");
            string name = Path.GetFileName(path);
            if (Roots.Contains(name, StringComparer.Ordinal)) snapshot.Visit(path, name, 1, ref total);
            else snapshot._otherTopLevel = true;
        }
        foreach (string root in Roots) snapshot.RequireItem(root, null);
        using var manifest = new FileStream(Path.Combine(evidence, label + "-manifest.json"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(manifest, snapshot._items);
        return snapshot;
    }

    /// <summary>先检查属性再递归或打开，逐层枚举不忽略隐藏项和访问失败；长度、总量、路径与深度均有上限。</summary>
    private void Visit(string path, string relative, int depth, ref int total)
    {
        if (_items.Count >= MaxItems || depth > 16 || relative.Length > 512) throw new InvalidDataException("清单超过路径或项数上限。");
        PathPolicy.NormalizeRelativePath(relative);
        var attrs = File.GetAttributes(path);
        if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) throw new InvalidDataException($"非普通清单项：{relative}");
        if (attrs.HasFlag(FileAttributes.Directory))
        {
            _items.Add(relative, null);
            foreach (string child in Directory.EnumerateFileSystemEntries(path))
                Visit(child, relative + "/" + Path.GetFileName(child), depth + 1, ref total);
            return;
        }
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long length = stream.Length;
        if (length > MaxFile || total + length > MaxTotal || (relative == LockPath && length > 16384))
            throw new InvalidDataException($"清单字节数超限：{relative}");
        var bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException($"读取时长度改变：{relative}");
        total += bytes.Length;
        _items.Add(relative, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        if (relative == LockPath) _packageLock = bytes;
    }

    /// <summary>首次启动之前逐路径对照主机内嵌资源，拒绝多余文件、目录和大小写别名。</summary>
    internal void RequireStaged()
    {
        if (_otherTopLevel || _items.Count != TemplateFiles.Length + TemplateDirs.Length)
            throw new InvalidDataException("暂存工程路径集合不符。");
        foreach (string dir in TemplateDirs) RequireItem(dir, null);
        foreach (string file in TemplateFiles)
        {
            using var embedded = typeof(PrefabReviewProject).Assembly.GetManifestResourceStream("BDTool.Review." + file.Replace('/', '.'))
                ?? throw new InvalidDataException($"模板资源不存在：{file}");
            RequireItem(file, Convert.ToHexStringLower(SHA256.HashData(embedded)));
        }
    }

    /// <summary>重用启动前基线；六个脚本和版本、包清单逐字节不变。锁包只接受一个无依赖的内建物理模块。</summary>
    internal void RequireWarm(ReviewInventory staged, string run)
    {
        RequireRun(staged);
        if (!string.Equals(_run, PrefabReviewSource.CheckedProjectRoot(run), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("预热运行根不符。");
        staged.RequireStaged();
        foreach (var (path, sha) in staged._items) RequireItem(path, sha);
        foreach (var (path, sha) in _items)
        {
            if (staged._items.ContainsKey(path) || path == LockPath) continue;
            // Assets 只允许已知 Editor 目录及其脚本的伴生 meta；Packages 不接受任何额外路径。
            if (sha != null && path.StartsWith("Assets/", StringComparison.Ordinal) && path.EndsWith(".meta", StringComparison.Ordinal)
                && staged._items.ContainsKey(path[..^5])) continue;
            if (path.StartsWith("ProjectSettings/", StringComparison.Ordinal)) continue;
            throw new InvalidDataException($"意外的预热持久项：{path}");
        }
        if (_packageLock == null) throw new InvalidDataException("缺少预热锁包文件。");
        const string builtin = """{"dependencies":{"com.unity.modules.physics":{"version":"1.0.0","depth":0,"source":"builtin","dependencies":{}}}}""";
        using var expected = JsonDocument.Parse(builtin);
        using var actual = JsonDocument.Parse(_packageLock, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 8 });
        if (!JsonElement.DeepEquals(actual.RootElement, expected.RootElement)) throw new InvalidDataException("预热锁包不是唯一无依赖内建 physics@1.0.0。");
    }

    /// <summary>只允许新增指定摘要的两份普通文件，之前所有文件及空目录均须仍在原处。</summary>
    internal void RequireApplied(ReviewInventory warm, string candidateSha, string metaSha)
    {
        RequireRun(warm);
        if (warm._items.ContainsKey(Target) || warm._items.ContainsKey(Target + ".meta") || _items.Count != warm._items.Count + 2)
            throw new InvalidDataException("应用阶段不是只新增目标两件套。");
        foreach (var (path, sha) in warm._items) RequireItem(path, sha);
        RequireFileHash(Target, candidateSha);
        RequireFileHash(Target + ".meta", metaSha);
    }

    /// <summary>独立进程退出后的完整持久项必须与期望快照相同，不以新生成的清单文件作为信任来源。</summary>
    internal void RequireSame(ReviewInventory expected)
    {
        RequireRun(expected);
        if (_items.Count != expected._items.Count) throw new InvalidDataException("回读持久项数量变化。");
        foreach (var (path, sha) in expected._items) RequireItem(path, sha);
    }

    private void RequireRun(ReviewInventory other)
    {
        if (!string.Equals(_run, other._run, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("不能跨运行比较持久清单。");
    }

    private void RequireFileHash(string path, string sha)
    {
        if (sha is not { Length: 64 } || !sha.All(char.IsAsciiHexDigit)) throw new InvalidDataException($"预期摘要无效：{path}");
        RequireItem(path, sha.ToLowerInvariant());
    }

    private void RequireItem(string path, string? expected)
    {
        if (!_items.TryGetValue(path, out string? actual) || actual != expected) throw new InvalidDataException($"清单路径、类型或摘要不符：{path}");
    }
}
