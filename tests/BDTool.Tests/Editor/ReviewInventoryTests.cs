using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BDTool.Provider.Local.PrefabReview;
using BDTool.Tests.Formation;
using BDTool.Tests.Workspace;

namespace BDTool.Tests.Editor;

/// <summary>在 E 盘唯一运行内验证阶段差异。只反射 internal 契约，不给产品增设路径入口，不启动 Editor。</summary>
public sealed class ReviewInventoryTests : IDisposable
{
    private const string Lock = "Packages/packages-lock.json", Target = "Assets/target.prefab";
    private const string Builtin = """{"dependencies":{"com.unity.modules.physics":{"version":"1.0.0","depth":0,"source":"builtin","dependencies":{}}}}""";
    private static readonly Type Inventory = typeof(PrefabReviewProject).Assembly.GetType("BDTool.Provider.Local.PrefabReview.ReviewInventory", true)!;
    private readonly FormationTestProject _case;
    private readonly string _run;

    /// <summary>直接调用生产暂存器展开八份内嵌资源；只用合成字节，清单测试不依赖 Prefab 解析。</summary>
    public ReviewInventoryTests()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("此夹具使用 E 盘 Windows 专用根。");
        _case = new FormationTestProject();
        byte[] prefab = [1];
        var meta = Encoding.ASCII.GetBytes("fileFormatVersion: 2\nguid: 1234567890abcdef1234567890abcdef\nPrefabImporter:\n  externalObjects: {}\n  userData:\n  assetBundleName:\n  assetBundleVariant:\n");
        _run = PrefabReviewProject.Stage(_case.ProjectPath, prefab, meta, Sha(prefab), Sha(meta));
    }

    public void Dispose() => _case.Dispose();

    /// <summary>正常顺序先验模板，再验预热，以固定摘要核对两项新增；证明独立捕获可比较且证据不覆盖。</summary>
    [Fact]
    public void FourPhases_AcceptOnlyExpectedDeltaAndWriteExclusiveEvidence()
    {
        var warm = ValidWarm();
        byte[] candidate = [2], meta = [3];
        File.WriteAllBytes(PathInProject(Target), candidate);
        File.WriteAllBytes(PathInProject(Target + ".meta"), meta);
        var applied = Capture("applied");
        Call(applied, "RequireApplied", warm, Sha(candidate), Sha(meta));
        Call(Capture("readback"), "RequireSame", applied);
        string evidence = Path.Combine(_run, "evidence");
        Assert.Equal(4, Directory.GetFiles(evidence, "*-manifest.json").Length);
        string manifest = Path.Combine(evidence, "applied-manifest.json");
        byte[] before = File.ReadAllBytes(manifest);
        using var json = JsonDocument.Parse(before);
        Assert.Equal(Sha(candidate), json.RootElement.GetProperty(Target).GetString());
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("Assets/Editor").ValueKind);
        Assert.Throws<IOException>(() => Capture("applied"));
        Assert.Equal(before, File.ReadAllBytes(manifest));
    }

    /// <summary>八份路径数量正确也不能替代资源摘要校验；额外的空目录同样阻止首次启动。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RequireStaged_RejectsTamperedResourceOrExtraDirectory(bool extraDirectory)
    {
        if (extraDirectory) Directory.CreateDirectory(PathInProject("Assets/Empty"));
        else File.AppendAllText(PathInProject("Assets/Editor/ReviewBatch.cs"), " ");
        var staged = Capture("staged");
        Assert.Throws<InvalidDataException>(() => Call(staged, "RequireStaged"));
    }

    /// <summary>每例只改变一种预热条件；空目录和未导入的目标也不能混入已预热的 Assets/Packages。</summary>
    [Theory]
    [InlineData("version")]
    [InlineData("nested-dependency")]
    [InlineData("external-source")]
    [InlineData("extra-asset")]
    [InlineData("extra-package")]
    [InlineData("target")]
    public void RequireWarm_RejectsUntrustedChanges(string change)
    {
        var staged = Capture("staged");
        string lockText = Builtin;
        switch (change)
        {
            case "version": File.AppendAllText(PathInProject("ProjectSettings/ProjectVersion.txt"), "\n"); break;
            case "nested-dependency": lockText = Builtin.Replace("{}", "{\"external\":\"1.0.0\"}"); break;
            case "external-source": lockText = Builtin.Replace("builtin", "registry"); break;
            case "extra-asset": File.WriteAllText(PathInProject("Assets/Editor/Unknown.cs"), "// extra"); break;
            case "extra-package": Directory.CreateDirectory(PathInProject("Packages/Embedded")); break;
            case "target": File.WriteAllBytes(PathInProject(Target), [2]); break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }
        File.WriteAllText(PathInProject(Lock), lockText);
        var warm = Capture("warm");
        Assert.Throws<InvalidDataException>(() => Call(warm, "RequireWarm", staged, _run));
    }

    /// <summary>除两个预期新增外，同数量的文件变动、删除、空目录增加及单独错误摘要都必须被拒绝。</summary>
    [Theory]
    [InlineData("candidate")]
    [InlineData("meta")]
    [InlineData("modified")]
    [InlineData("removed")]
    [InlineData("extra-directory")]
    public void RequireApplied_RejectsUnexpectedDelta(string change)
    {
        var warm = ValidWarm();
        byte[] candidate = [2], meta = [3];
        File.WriteAllBytes(PathInProject(Target), candidate);
        File.WriteAllBytes(PathInProject(Target + ".meta"), meta);
        if (change == "modified") File.AppendAllText(PathInProject(Lock), " ");
        if (change == "removed") File.Delete(PathInProject(Lock));
        if (change == "extra-directory") Directory.CreateDirectory(PathInProject("ProjectSettings/new"));
        var applied = Capture("applied");
        Assert.Throws<InvalidDataException>(() => Call(applied, "RequireApplied", warm,
            Sha(change == "candidate" ? meta : candidate), Sha(change == "meta" ? candidate : meta)));
    }

    /// <summary>内容相同、数量相同，但目录换名，独立回读不能接受。</summary>
    [Fact]
    public void RequireSame_RejectsRenamedEmptyDirectory()
    {
        Directory.CreateDirectory(PathInProject("ProjectSettings/old"));
        var before = Capture("applied");
        Directory.Move(PathInProject("ProjectSettings/old"), PathInProject("ProjectSettings/new"));
        var after = Capture("readback");
        Assert.Throws<InvalidDataException>(() => Call(after, "RequireSame", before));
    }

    /// <summary>拒绝实际目录重解析点，不跟随它；不接受标签路径或对超限文件签发清单。</summary>
    [Theory]
    [InlineData("link")]
    [InlineData("size")]
    [InlineData("label")]
    public void Capture_RejectsUnsafeInputsBeforeWritingManifest(string kind)
    {
        string link = PathInProject("Assets/alias");
        if (kind == "link") Assert.True(WorkspaceReparsePoints.TryCreateDirectoryLink(link, Path.Combine(_run, "incoming")));
        try
        {
            if (kind == "size")
            {
                using var file = File.Create(PathInProject("Assets/large"));
                file.SetLength(4 * 1024 * 1024 + 1);
            }
            var label = kind == "label" ? "../outside" : "staged";
            Assert.Throws<InvalidDataException>(() => Capture(label));
            Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_run, "evidence")));
            Assert.False(File.Exists(Path.Combine(_run, "outside-manifest.json")));
        }
        finally { if (kind == "link") Directory.Delete(link, recursive: false); }
    }

    /// <summary>预热模拟只添加已知脚本 meta 和单个内置锁包，不需要本机 Editor。</summary>
    private object ValidWarm()
    {
        var staged = Capture("staged");
        Call(staged, "RequireStaged");
        File.WriteAllText(PathInProject("Assets/Editor/ReviewBatch.cs.meta"), "generated");
        File.WriteAllText(PathInProject(Lock), Builtin);
        var warm = Capture("warm");
        Call(warm, "RequireWarm", staged, _run);
        return warm;
    }

    private string PathInProject(string relative) => Path.Combine(_run, "UnityProject", relative);
    private object Capture(string label) => Call(null, "Capture", _run, label)!;
    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    // 不包装生产异常，确保反例断言的是门禁本身而不是反射失败。
    private static object? Call(object? receiver, string method, params object[] args) => Inventory
        .GetMethod(method, BindingFlags.NonPublic | (receiver == null ? BindingFlags.Static : BindingFlags.Instance))!
        .Invoke(receiver, BindingFlags.DoNotWrapExceptions, null, args, null);
}
