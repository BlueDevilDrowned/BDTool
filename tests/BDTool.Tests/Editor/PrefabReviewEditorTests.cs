using System.Security.Cryptography;
using BDTool.Provider.Local.PrefabReview;
using BDTool.Tests.Formation;
using BDTool.Tests.Workspace;

namespace BDTool.Tests.Editor;

/// <summary>只验证 Editor 配置的拒绝路径；把本测试程序集当作普通 PE 文件，不查找或启动真实 Unity。</summary>
public sealed class PrefabReviewEditorTests : IDisposable
{
    private readonly FormationTestProject _case;
    private readonly string _source, _owned, _install, _exe, _sha;

    /// <summary>三个根默认互为兄弟；每个用例只在自己的 E 盘夹具中创建目录、文件与链接。</summary>
    public PrefabReviewEditorTests()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("此夹具验证 Windows Editor 配置。");
        _case = new FormationTestProject();
        _source = Directory.CreateDirectory(Path.Combine(_case.ProjectPath, "source")).FullName;
        _owned = Directory.CreateDirectory(Path.Combine(_case.ProjectPath, "owned")).FullName;
        _install = Directory.CreateDirectory(Path.Combine(_case.ProjectPath, "install", "Editor")).FullName;
        _exe = Path.Combine(_install, "Unity.exe");
        File.Copy(typeof(PrefabReviewEditorTests).Assembly.Location, _exe);
        _sha = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(_exe)));
    }

    public void Dispose() => _case.Dispose();

    /// <summary>字节、文件名和所有目录都不变：正确 SHA 仍无法冒充 Unity，合法但不符的 SHA 须单独拒绝。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Bind_RejectsNonUnityProductAndWrongPinnedDigest(bool correctDigest)
    {
        string sha = correctDigest ? _sha : (_sha[0] == '0' ? '1' : '0') + _sha[1..];
        var error = Assert.Throws<InvalidDataException>(() => PrefabReviewEditor.Bind(_source, _owned, _exe, sha));
        // 两条路径的异常类型相同；只匹配原因关键词，不要求整句诊断文案不变。
        Assert.Contains(correctDigest ? "产品" : "摘要", error.Message);
    }

    /// <summary>格式不合法的预置 SHA 不能退化为自动信任磁盘文件。</summary>
    [Theory]
    [InlineData("")]
    [InlineData("not-hex")]
    [InlineData("uppercase")]
    public void Bind_RejectsMalformedPinnedDigest(string input)
    {
        string sha = input switch { "uppercase" => new string('A', 64), "not-hex" => new string('z', 64), _ => input };
        RejectBeforeReading(_source, _owned, _exe, _exe, sha);
    }

    /// <summary>三对目录分别验证相同、包含及被包含；第三个根始终保持独立。</summary>
    [Theory]
    [InlineData("source", "source", "install")]
    [InlineData("source", "source/owned", "install")]
    [InlineData("owned/source", "owned", "install")]
    [InlineData("source", "owned", "source")]
    [InlineData("source", "owned", "source/install")]
    [InlineData("install/source", "owned", "install")]
    [InlineData("source", "owned", "owned")]
    [InlineData("source", "owned", "owned/install")]
    [InlineData("source", "install/owned", "install")]
    public void Bind_RejectsOverlappingRoots(string source, string owned, string installation)
    {
        string DirectoryAt(string relative) => Directory.CreateDirectory(Path.Combine(_case.ProjectPath, "matrix", relative)).FullName;
        string projectRoot = DirectoryAt(source), ownedRoot = DirectoryAt(owned);
        string exe = Path.Combine(DirectoryAt(installation), "Unity.exe");
        File.Copy(_exe, exe);
        RejectBeforeReading(projectRoot, ownedRoot, exe, exe, _sha);
    }

    /// <summary>拒绝相对、驱动器相对、设备路径、回退段及真实存在的错名文件，不依赖当前工作目录。</summary>
    [Theory]
    [InlineData("relative")]
    [InlineData("drive-relative")]
    [InlineData("unc")]
    [InlineData("device")]
    [InlineData("traversal")]
    [InlineData("wrong-name")]
    public void Bind_RejectsNoncanonicalExecutable(string kind)
    {
        string file = _exe;
        string supplied = kind switch
        {
            "relative" => @"Editor\Unity.exe",
            "drive-relative" => _exe[..2] + @"Editor\Unity.exe",
            "unc" => @"\\localhost\E$" + _exe[2..],
            "device" => @"\\?\" + _exe,
            "traversal" => Path.Combine(_install, "..", "Editor", "Unity.exe"),
            "wrong-name" => Path.Combine(_install, "Other.exe"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        if (kind == "wrong-name") { File.Copy(_exe, supplied); file = supplied; }
        RejectBeforeReading(_source, _owned, supplied, file, _sha);
    }

    /// <summary>即使拼写规范，名为 Unity.exe 的普通目录也不能当作可执行文件。</summary>
    [Fact]
    public void Bind_RejectsDirectoryNamedUnityExe()
    {
        string directory = Directory.CreateDirectory(Path.Combine(_install, "nested", "Unity.exe")).FullName;
        Assert.Throws<InvalidDataException>(() => PrefabReviewEditor.Bind(_source, _owned, directory, _sha));
    }

    /// <summary>分别验证祖先链接和名为 Unity.exe 的目录 junction 叶。当前主机无文件符号链接权限，后者不代表文件型链接已测。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Bind_RejectsReparseAncestorOrLeaf(bool leaf)
    {
        string link = Path.Combine(_case.ProjectPath, leaf ? "linked-editor/Unity.exe" : "alias");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        if (leaf)
        {
            // 在本用例的 linked-editor 下创建 junction；两个相对路径都固定在同一夹具内。
            using var junction = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe", Arguments = @"/d /c mklink /J Unity.exe ..\install\Editor",
                WorkingDirectory = Path.GetDirectoryName(link)!, UseShellExecute = false, CreateNoWindow = true
            });
            Assert.NotNull(junction);
            Assert.True(junction.WaitForExit(5000), "创建夹具 junction 超时。");
            Assert.Equal(0, junction.ExitCode);
        }
        else
        {
            Assert.True(WorkspaceReparsePoints.TryCreateDirectoryLink(link, Path.GetDirectoryName(_install)!));
        }
        try
        {
            Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint));
            string path = leaf ? link : Path.Combine(link, "Editor", "Unity.exe");
            if (leaf)
            {
                Assert.True(Directory.Exists(path));
                Assert.Throws<InvalidDataException>(() => PrefabReviewEditor.Bind(_source, _owned, path, _sha));
            }
            else
            {
                Assert.True(File.Exists(path));
                RejectBeforeReading(_source, _owned, path, _exe, _sha);
            }
        }
        finally
        {
            Directory.Delete(link, recursive: false);
        }
    }

    /// <summary>独占实际 PE 文件：若跳过配置门禁而打开文件，会得到共享冲突，不能靠后续产品身份检查误绿。</summary>
    private static void RejectBeforeReading(string source, string owned, string supplied, string file, string sha)
    {
        using var held = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Throws<InvalidDataException>(() => PrefabReviewEditor.Bind(source, owned, supplied, sha));
    }
}
