using System.Security.Cryptography;
using System.Text;
using BDTool.Provider.Local.PrefabReview;
using BDTool.Tests.Formation;

namespace BDTool.Tests.Editor;

/// <summary>相对根反例临时改变进程工作目录，不能与其他测试集合并行。</summary>
[CollectionDefinition(nameof(PrefabReviewInputCollection), DisableParallelization = true)]
public sealed class PrefabReviewInputCollection { }

/// <summary>只验主机暂存边界：两份输入的字节、所有权、运行隔离和拒绝后的目录状态。</summary>
[Collection(nameof(PrefabReviewInputCollection))]
public sealed class PrefabReviewInputTests : IDisposable
{
    private const string AssetGuid = "0123456789abcdef0123456789abcdef";
    private readonly FormationTestProject _fixture;
    private string OwnedRoot => _fixture.ProjectPath;

    /// <summary>复用 E 盘唯一目录夹具；不支持盘符的主机不得回退到当前目录或临时目录。</summary>
    public PrefabReviewInputTests()
    {
        Assert.True(Path.IsPathFullyQualified(@"E:\AI\BDTools\M7TestArea"));
        _fixture = new FormationTestProject();
    }

    /// <summary>沿用夹具的路径边界检查，只清理本次用例的子目录。</summary>
    public void Dispose() => _fixture.Dispose();

    /// <summary>四种默认 meta 表示都应原样落盘；调用后改写调用方数组不应改变快照。</summary>
    [Theory]
    [InlineData("\n", "")]
    [InlineData("\n", " ")]
    [InlineData("\r\n", "")]
    [InlineData("\r\n", " ")]
    public void Stage_PreservesExactBytesAndCallerOwnership(string newline, string emptySuffix)
    {
        var prefab = PrefabBytes();
        var meta = MetaBytes(newline, emptySuffix);
        var expectedPrefab = prefab.ToArray();
        var expectedMeta = meta.ToArray();

        var run = PrefabReviewInput.Stage(OwnedRoot, prefab, meta, Sha(prefab), Sha(meta));

        Assert.Equal(expectedPrefab, prefab);
        Assert.Equal(expectedMeta, meta);
        Array.Fill(prefab, (byte)0);
        Array.Fill(meta, (byte)0);
        AssertRun(run, expectedPrefab, expectedMeta);
    }

    /// <summary>相同内容也须产生新运行；不同内容再次暂存后，两个旧运行仍独立可读。</summary>
    [Fact]
    public void Stage_RepeatedCallsNeverReuseOrOverwriteRuns()
    {
        var prefab = PrefabBytes();
        var meta = MetaBytes();
        var first = PrefabReviewInput.Stage(OwnedRoot, prefab, meta, Sha(prefab), Sha(meta));
        var second = PrefabReviewInput.Stage(OwnedRoot, prefab, meta, Sha(prefab), Sha(meta));
        var otherPrefab = PrefabBytes("另一个目标");
        var otherMeta = MetaBytes("\r\n", " ");
        var third = PrefabReviewInput.Stage(OwnedRoot, otherPrefab, otherMeta, Sha(otherPrefab), Sha(otherMeta));

        Assert.Equal(3, new[] { first, second, third }.Select(path =>
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        AssertRun(first, prefab, meta);
        AssertRun(second, prefab, meta);
        AssertRun(third, otherPrefab, otherMeta);
    }

    /// <summary>两个摘要各自覆盖格式非法及格式正确但内容不匹配，另一份摘要始终正确。</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void Stage_RejectsInvalidOrMismatchedShaBeforeStaging(bool badPrefab, bool malformed)
    {
        var prefab = PrefabBytes();
        var meta = MetaBytes();
        var badSha = malformed ? new string('g', 64) : Sha("different bytes"u8.ToArray());
        AssertRejected(prefab, meta, badPrefab ? badSha : Sha(prefab), badPrefab ? Sha(meta) : badSha);
    }

    /// <summary>分别改变两个输入的大小，并为实际传入的字节计算正确摘要。</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void Stage_RejectsEmptyOrOversizedInputBeforeStaging(bool badPrefab, bool oversized)
    {
        var prefab = badPrefab ? new byte[oversized ? 16 * 1024 * 1024 + 1 : 0] : PrefabBytes();
        var meta = badPrefab ? MetaBytes() : new byte[oversized ? 4096 + 1 : 0];
        AssertRejected(prefab, meta, Sha(prefab), Sha(meta));
    }

    /// <summary>只替换指定的 meta 字段，匹配其真实摘要，避免误由哈希校验拒绝。</summary>
    [Theory]
    [InlineData(AssetGuid, "00000000000000000000000000000000")]
    [InlineData(AssetGuid, "0123456789ABCDEF0123456789ABCDEF")]
    [InlineData(AssetGuid, "1234")]
    [InlineData("PrefabImporter:", "DefaultImporter:")]
    [InlineData("externalObjects: {}", "externalObjects: {unexpected: 1}")]
    [InlineData("userData:", "userData: payload")]
    [InlineData("assetBundleName:", "assetBundleName: demo")]
    [InlineData("assetBundleVariant:", "assetBundleVariant:  ")]
    [InlineData("assetBundleVariant:", "assetBundleVariant:\n  extra: value")]
    public void Stage_RejectsNonDefaultMetaBeforeStaging(string original, string replacement)
    {
        var prefab = PrefabBytes();
        var valid = Encoding.UTF8.GetString(MetaBytes());
        var changed = valid.Replace(original, replacement, StringComparison.Ordinal);
        Assert.NotEqual(valid, changed);
        var meta = Encoding.UTF8.GetBytes(changed);
        AssertRejected(prefab, meta, Sha(prefab), Sha(meta));
    }

    /// <summary>点路径确实指向已存在的专用根；除非检查绝对路径，否则没有其他拒绝原因。</summary>
    [Fact]
    public void Stage_RejectsRelativeRootBeforeStaging()
    {
        var previous = Directory.GetCurrentDirectory();
        try
        {
            Directory.SetCurrentDirectory(OwnedRoot);
            var prefab = PrefabBytes();
            var meta = MetaBytes();
            AssertRejected(prefab, meta, Sha(prefab), Sha(meta), ".");
        }
        finally
        {
            Directory.SetCurrentDirectory(previous);
        }
    }

    /// <summary>主机必须预建专用根。不存在时不得代建，也不限定环境错误必须是输入异常。</summary>
    [Fact]
    public void Stage_DoesNotCreateMissingHostRoot()
    {
        var missing = Path.Combine(OwnedRoot, "missing");
        var prefab = PrefabBytes();
        var meta = MetaBytes();
        var error = Record.Exception(() => { PrefabReviewInput.Stage(missing, prefab, meta, Sha(prefab), Sha(meta)); });
        Assert.True(error is InvalidDataException or IOException or UnauthorizedAccessException, error?.ToString());
        Assert.Empty(Directory.EnumerateFileSystemEntries(OwnedRoot));
    }

    /// <summary>输入错误必须是契约指定的异常，且预先存在的空目录不能留下运行目录或文件。</summary>
    private void AssertRejected(byte[] prefab, byte[] meta, string prefabSha, string metaSha, string? root = null)
    {
        Assert.Throws<InvalidDataException>(() => PrefabReviewInput.Stage(root ?? OwnedRoot, prefab, meta, prefabSha, metaSha));
        Assert.Empty(Directory.EnumerateFileSystemEntries(OwnedRoot));
    }

    /// <summary>先确认运行位于夹具内，再按层枚举所有条目；包括空 Assets 在内的多余项均不允许。</summary>
    private void AssertRun(string run, byte[] prefab, byte[] meta)
    {
        Assert.True(Path.IsPathFullyQualified(run));
        var rootPrefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(OwnedRoot)) + Path.DirectorySeparatorChar;
        Assert.StartsWith(rootPrefix, Path.TrimEndingDirectorySeparator(Path.GetFullPath(run)), StringComparison.OrdinalIgnoreCase);
        var incoming = Assert.Single(Directory.GetFileSystemEntries(run));
        Assert.Equal("incoming", Path.GetFileName(incoming));
        Assert.Equal(new[] { "target.prefab", "target.prefab.meta" }, Directory.GetFileSystemEntries(incoming)
            .Select(path => Path.GetFileName(path)).OrderBy(name => name, StringComparer.Ordinal).ToArray());
        Assert.Equal(prefab, File.ReadAllBytes(Path.Combine(incoming, "target.prefab")));
        Assert.Equal(meta, File.ReadAllBytes(Path.Combine(incoming, "target.prefab.meta")));
    }

    /// <summary>含中文的文本字节便于发现暂存中不必要的编码或换行转换。</summary>
    private static byte[] PrefabBytes(string name = "暂存目标") => Encoding.UTF8.GetBytes(
        "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1 &100\nGameObject:\n  m_Name: " + name + "\n");

    /// <summary>构造七行默认导入元数据，只在三个空标量冒号后加可选空格。</summary>
    private static byte[] MetaBytes(string newline = "\n", string emptySuffix = "") => Encoding.UTF8.GetBytes(
        string.Join(newline, "fileFormatVersion: 2", "guid: " + AssetGuid, "PrefabImporter:", "  externalObjects: {}",
            "  userData:" + emptySuffix, "  assetBundleName:" + emptySuffix, "  assetBundleVariant:" + emptySuffix) + newline);

    /// <summary>摘要从测试样本独立计算，不借用被测实现。</summary>
    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
