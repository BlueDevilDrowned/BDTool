using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using BDTool.Provider.Local.PrefabReview;
using BDTool.Tests.Formation;
using BDTool.Tests.Workspace;

namespace BDTool.Tests.Editor;

/// <summary>验证来源快照的身份、时效与暂存隔离；所有可写输入都是 E 盘唯一夹具内的副本。</summary>
public sealed class PrefabReviewSourceTests : IDisposable
{
    private const string Asset = "Assets/Models/target.prefab";
    private readonly FormationTestProject _case;
    private readonly byte[] _prefab;
    private readonly byte[] _meta;
    private string Project => Path.Combine(_case.ProjectPath, "source");
    private string Target => Path.Combine(Project, Asset);

    /// <summary>仅读取检出内冻结的两件套，不依赖当前目录、系统临时目录或真实 Unity 工程。</summary>
    public PrefabReviewSourceTests()
    {
        Assert.True(Path.IsPathFullyQualified(@"E:\AI\BDTools\M7TestArea"));
        var fixture = FixturePrefab();
        _prefab = File.ReadAllBytes(fixture);
        _meta = File.ReadAllBytes(fixture + ".meta");
        _case = new FormationTestProject();
        WritePair(Target);
    }

    private static string FixturePrefab([CallerFilePath] string testFile = "") =>
        Path.GetFullPath("../../../tools/prefab-review/fixture/target.prefab", Path.GetDirectoryName(testFile)!);

    /// <summary>只清理本用例的 E 盘子目录，重用已有夹具的路径边界检查。</summary>
    public void Dispose() => _case.Dispose();

    /// <summary>外部独立计算小写摘要；任何一路不同都不得确认，两路正确才成功。</summary>
    [Fact]
    public void Read_ExposesReadOnlyIdentityAndRequiresBothHashes()
    {
        var source = PrefabReviewSource.Read(Project, Asset);
        var prefabSha = Sha(_prefab);
        var metaSha = Sha(_meta);
        Assert.Equal(Asset, source.AssetPath);
        Assert.Equal(prefabSha, source.PrefabSha256);
        Assert.Equal(metaSha, source.MetaSha256);
        foreach (var name in new[] { nameof(source.AssetPath), nameof(source.PrefabSha256), nameof(source.MetaSha256) })
            Assert.False(source.GetType().GetProperty(name)!.SetMethod?.IsPublic == true);

        source.RequireUnchanged(prefabSha, metaSha);
        Assert.NotEqual(prefabSha, metaSha);
        Assert.Throws<InvalidDataException>(() => source.RequireUnchanged(metaSha, metaSha));
        Assert.Throws<InvalidDataException>(() => source.RequireUnchanged(prefabSha, prefabSha));
        Assert.Throws<InvalidDataException>(() => source.RequireUnchanged(metaSha, prefabSha));
    }

    /// <summary>源文件发生真实变化后，旧快照仍暂存旧字节；新快照独立计算摘要，拒绝旧确认。</summary>
    [Theory]
    [InlineData(false)] // 只改 meta，Prefab SHA 完全不变。
    [InlineData(true)]  // 两份均改，排除 Stage 仅缓存其中一份。
    public void Stage_UsesCapturedPairWhileRereadRejectsStaleHashes(bool changePrefab)
    {
        var old = PrefabReviewSource.Read(Project, Asset);
        // 只变换换行，保留真实 Prefab 和默认 PrefabImporter 的内容与形态。
        var newMeta = ToggleNewlines(_meta);
        var newPrefab = changePrefab ? ToggleNewlines(_prefab) : _prefab;
        File.WriteAllBytes(Target + ".meta", newMeta);
        if (changePrefab) File.WriteAllBytes(Target, newPrefab);

        var owned = Directory.CreateDirectory(Path.Combine(_case.ProjectPath, "owned")).FullName;
        var run = old.Stage(owned);
        Assert.Equal(_prefab, File.ReadAllBytes(Path.Combine(run, "incoming", "target.prefab")));
        Assert.Equal(_meta, File.ReadAllBytes(Path.Combine(run, "incoming", "target.prefab.meta")));
        Assert.Equal(newPrefab, File.ReadAllBytes(Target));
        Assert.Equal(newMeta, File.ReadAllBytes(Target + ".meta"));

        var current = PrefabReviewSource.Read(Project, Asset);
        Assert.Equal(Sha(newPrefab), current.PrefabSha256);
        Assert.Equal(Sha(newMeta), current.MetaSha256);
        Assert.Equal(changePrefab, old.PrefabSha256 != current.PrefabSha256);
        Assert.NotEqual(old.MetaSha256, current.MetaSha256);
        current.RequireUnchanged(Sha(newPrefab), Sha(newMeta));
        Assert.Throws<InvalidDataException>(() => current.RequireUnchanged(old.PrefabSha256, old.MetaSha256));
    }

    /// <summary>非法拼法指向实际存在的成对文件，避免把“文件未找到”误认作路径边界生效。</summary>
    [Theory]
    [InlineData("absolute")]
    [InlineData("Packages/target.prefab")]
    [InlineData("Assets/Models/target.asset")]
    [InlineData("Assets/Models/../Models/target.prefab")]
    [InlineData("Assets/../../outside/target.prefab")]
    public void Read_RejectsInvalidAssetPathEvenWhenFilesExist(string spelling)
    {
        var path = spelling == "absolute" ? Target : spelling;
        WritePair(Path.GetFullPath(path, Project));
        Assert.Throws<InvalidDataException>(() => PrefabReviewSource.Read(Project, path));
    }

    /// <summary>测试目录链接指向本用例内的有效两件套；无符号链接权限时由既有帮助方法尝试 junction。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Read_RejectsReparsePointInAssetsOrProjectRoot(bool linkProject)
    {
        var link = linkProject ? Path.Combine(_case.ProjectPath, "alias") : Path.Combine(Project, "Assets", "alias");
        var destination = linkProject ? Project : Path.Combine(_case.ProjectPath, "outside");
        if (!linkProject) WritePair(Path.Combine(destination, "target.prefab"));
        Assert.True(WorkspaceReparsePoints.TryCreateDirectoryLink(link, destination), "夹具未能创建目录链接或 junction，不能证明此边界。");
        try
        {
            Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint));
            Assert.Throws<InvalidDataException>(() => PrefabReviewSource.Read(
                linkProject ? link : Project, linkProject ? Asset : "Assets/alias/target.prefab"));
        }
        finally { Directory.Delete(link, recursive: false); }
    }

    /// <summary>仅改变其中一个文件；4097 专测来源读取上限，不借用主机暂存层的 Prefab 上限。</summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 4097)]
    [InlineData(true, 4097)]
    [InlineData(false, -1)]
    [InlineData(true, -1)]
    public void Read_RejectsEmptyOversizedOrMissingMember(bool meta, int length)
    {
        var member = meta ? Target + ".meta" : Target;
        if (length < 0)
        {
            File.Delete(member);
            var error = Record.Exception(() => { PrefabReviewSource.Read(Project, Asset); });
            Assert.True(error is InvalidDataException or FileNotFoundException, $"缺失成员未获预期拒绝：{error}");
        }
        else
        {
            File.WriteAllBytes(member, new byte[length]);
            Assert.Throws<InvalidDataException>(() => PrefabReviewSource.Read(Project, Asset));
        }
    }

    /// <summary>三种目录重叠均在创建运行目录前拒绝；比较整个用例树，连空目录和原文件变化也能发现。</summary>
    [Theory]
    [InlineData("same")]
    [InlineData("nested")]
    [InlineData("ancestor")]
    public void Stage_RejectsOverlappingRootWithoutCreatingArtifacts(string relation)
    {
        var source = PrefabReviewSource.Read(Project, Asset);
        var owned = relation switch
        {
            "same" => Project,
            "nested" => Directory.CreateDirectory(Path.Combine(Project, "review")).FullName,
            "ancestor" => _case.ProjectPath,
            _ => throw new ArgumentOutOfRangeException(nameof(relation))
        };
        var before = Inventory();
        Assert.Throws<InvalidDataException>(() => source.Stage(owned));
        Assert.Equal(before, Inventory());
    }

    // 布置或盘点的都是本用例副本，不枚举真实工程或者公共的测试区根。
    private void WritePair(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, _prefab);
        File.WriteAllBytes(path + ".meta", _meta);
    }

    private string[] Inventory() => Directory.EnumerateFileSystemEntries(_case.ProjectPath, "*", SearchOption.AllDirectories)
        .Select(path => Path.GetRelativePath(_case.ProjectPath, path) + ":" +
                        (Directory.Exists(path) ? "dir" : Sha(File.ReadAllBytes(path))))
        .Order(StringComparer.Ordinal).ToArray();

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static byte[] ToggleNewlines(byte[] bytes)
    {
        var text = System.Text.Encoding.UTF8.GetString(bytes);
        return System.Text.Encoding.UTF8.GetBytes(text.Contains("\r\n", StringComparison.Ordinal)
            ? text.Replace("\r\n", "\n") : text.Replace("\n", "\r\n"));
    }
}
