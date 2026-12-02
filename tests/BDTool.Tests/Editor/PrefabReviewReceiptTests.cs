using System.Runtime.CompilerServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Provider.Local.PrefabReview;
using BDTool.Tests.Formation;

namespace BDTool.Tests.Editor;

/// <summary>在 E 盘单用例副本上验证 Preview/Confirm；仅损坏记录和账本权限用例依赖内部布局。</summary>
public sealed class PrefabReviewReceiptTests : IDisposable
{
    private const string Asset = "Assets/Models/target.prefab";
    private const string AssetGuid = "2c74643b8be559f409388f08da147582";
    private const string RootId = "2866520659692507341";
    private const string TransformId = "6267642279656454199";
    private const string ColliderId = "3607925450391752611";
    // ADR 0024 的隔离 Apply/ReadBack 独立证据：1489 字节来源对应 917 字节候选。
    private const string CandidateSha = "020a241b4bf51764ee27b1b0c0ce8289a86e54884a14401b5b253aaefc2bddf1";

    private readonly FormationTestProject _case;
    private readonly TestClock _clock = new();
    private readonly byte[] _prefab, _meta;
    private string Project => Path.Combine(_case.ProjectPath, "source");
    private string Owned => Path.Combine(_case.ProjectPath, "owned");
    private string Target => Path.Combine(Project, Asset);

    /// <summary>按 SourceTests 的约定定位仓库内只读 fixture，所有写入只针对本用例的新目录。</summary>
    public PrefabReviewReceiptTests()
    {
        Assert.True(Path.IsPathFullyQualified(@"E:\AI\BDTools\M7TestArea"));
        string fixture = FixturePrefab();
        _prefab = File.ReadAllBytes(fixture);
        _meta = File.ReadAllBytes(fixture + ".meta");
        _case = new FormationTestProject();
        WritePair(Project);
        Directory.CreateDirectory(Owned);
    }

    public void Dispose() => _case.Dispose();

    /// <summary>签发不改变来源树；新建 store 仍能确认，返回的是原始双文件快照而不是删除后的候选。</summary>
    [Fact]
    public void PreviewAndConfirm_BindFrozenPairWithoutWritingSource()
    {
        var before = Inventory(Project);
        var preview = Store().Preview(Asset, AssetGuid, RootId, TransformId, ColliderId);
        Assert.False(string.IsNullOrWhiteSpace(preview.ReceiptId));
        Assert.Equal(CandidateSha, preview.CandidateSha256);
        Assert.False(string.IsNullOrWhiteSpace(preview.Summary));
        Assert.Equal(_clock.GetUtcNow().AddMinutes(10), preview.ExpiresAt);
        Assert.Equal(before, Inventory(Project));

        AssertFrozenSource(Store().Confirm(preview.ReceiptId));
        Assert.Equal(before, Inventory(Project));
    }

    /// <summary>错误 GUID 和三种持久 ID 均形如合法值，不能仅靠格式校验放行。</summary>
    [Theory]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", RootId, TransformId, ColliderId)]
    [InlineData(AssetGuid, "1", TransformId, ColliderId)]
    [InlineData(AssetGuid, RootId, "1", ColliderId)]
    [InlineData(AssetGuid, RootId, TransformId, "1")]
    public void Preview_RejectsWrongIdentity(string guid, string root, string transform, string collider)
    {
        var store = Store();
        var before = Inventory(Project);
        Assert.ThrowsAny<Exception>(() => { store.Preview(Asset, guid, root, transform, collider); });
        Assert.Equal(before, Inventory(Project));
    }

    /// <summary>三种相交专用根都不可签发；不规定在构造还是 Preview 时拒绝。</summary>
    [Theory]
    [InlineData("same")]
    [InlineData("child")]
    [InlineData("parent")]
    public void Preview_RejectsOverlappingRoots(string relation)
    {
        string root = relation switch
        {
            "same" => Project,
            "child" => Directory.CreateDirectory(Path.Combine(Project, "review")).FullName,
            "parent" => _case.ProjectPath,
            _ => throw new ArgumentOutOfRangeException(nameof(relation))
        };
        var before = Inventory(_case.ProjectPath);
        Assert.ThrowsAny<Exception>(() =>
        {
            new PrefabReviewReceipts(Project, root, _clock).Preview(Asset, AssetGuid, RootId, TransformId, ColliderId);
        });
        Assert.Equal(before, Inventory(_case.ProjectPath));
    }

    /// <summary>变更一份文件但保留形态与目标身份，排除因坏 GUID、坏格式或目标不存在而拒绝。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Confirm_RejectsSingleStaleMember(bool changeMeta)
    {
        string id = Issue();
        string path = changeMeta ? Target + ".meta" : Target;
        var original = changeMeta ? _meta : _prefab;
        // 冻结样本是 LF；只改为同样允许的 CRLF，不改变 GUID、三个持久 ID 或组件字段。
        byte[] changed = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(original).ReplaceLineEndings("\r\n"));
        Assert.NotEqual(Sha(original), Sha(changed));
        File.WriteAllBytes(path, changed);
        var before = Inventory(Project);
        var store = Store();
        Assert.ThrowsAny<Exception>(() => { store.Confirm(id); });
        Assert.Equal(before, Inventory(Project));
        Assert.Equal(changeMeta ? _prefab : changed, File.ReadAllBytes(Target));
        Assert.Equal(changeMeta ? changed : _meta, File.ReadAllBytes(Target + ".meta"));
    }

    /// <summary>两个工程使用相同 ownedRoot、相同资产路径和相同字节；唯一变化的是绑定工程。</summary>
    [Fact]
    public void Confirm_RejectsDifferentProjectWithIdenticalInputs()
    {
        string other = Path.Combine(_case.ProjectPath, "other");
        WritePair(other);
        string id = Issue();
        var otherStore = new PrefabReviewReceipts(other, Owned, _clock);
        Assert.ThrowsAny<Exception>(() => { otherStore.Confirm(id); });
    }

    /// <summary>固定时钟检验十分钟窗口两侧，不休眠；每个样例独立签发，不受已消费状态影响。</summary>
    [Theory]
    [InlineData(599, true)]
    [InlineData(600, false)]
    [InlineData(601, false)]
    public void Confirm_UsesTenMinuteWindow(int seconds, bool valid)
    {
        string id = Issue();
        _clock.Advance(TimeSpan.FromSeconds(seconds));
        var store = Store();
        if (valid) AssertFrozenSource(store.Confirm(id));
        else Assert.ThrowsAny<Exception>(() => { store.Confirm(id); });
    }

    /// <summary>同一张票不能通过重新创建 store 再次消费。</summary>
    [Fact]
    public void Confirm_RejectsReplayAcrossInstances()
    {
        string id = Issue();
        AssertFrozenSource(Store().Confirm(id));
        var second = Store();
        Assert.ThrowsAny<Exception>(() => { second.Confirm(id); });
    }

    /// <summary>独立 store 的调用全部就绪后统一放行；必须有一个成功返回正确快照，其余必须抛错。</summary>
    [Fact]
    public async Task Confirm_ConcurrentStoresHaveExactlyOneWinner()
    {
        string id = Issue();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = Enumerable.Range(0, 8).Select(_ => Attempt(Store())).ToArray();
        start.SetResult();
        var outcomes = await Task.WhenAll(attempts);
        var winner = Assert.Single(outcomes, o => o.Error is null);
        AssertFrozenSource(Assert.IsType<PrefabReviewSource>(winner.Source));
        Assert.All(outcomes.Where(o => o.Error is not null), o => Assert.Null(o.Source));

        async Task<(PrefabReviewSource? Source, Exception? Error)> Attempt(PrefabReviewReceipts store)
        {
            await start.Task.ConfigureAwait(false);
            try { return (store.Confirm(id), null); }
            catch (Exception ex) { return (null, ex); }
        }
    }

    /// <summary>非法资产路径实际能指向完整的两件套，不能把“文件不存在”当成路径校验。</summary>
    [Theory]
    [InlineData("absolute")]
    [InlineData("Assets/Models/../Models/target.prefab")]
    [InlineData(@"Assets\Models\target.prefab")]
    public void Preview_RejectsPathAliases(string spelling)
    {
        string path = spelling == "absolute" ? Target : spelling;
        var store = Store();
        var before = Inventory(Project);
        Assert.ThrowsAny<Exception>(() => { store.Preview(path, AssetGuid, RootId, TransformId, ColliderId); });
        Assert.Equal(before, Inventory(Project));
    }

    /// <summary>票据 ID 是不透明标识，不是可规范化的路径。拒绝别名后原始有效 ID 仍可使用。</summary>
    [Theory]
    [InlineData("empty")]
    [InlineData("relative")]
    [InlineData("parent")]
    [InlineData("absolute")]
    public void Confirm_RejectsInvalidReceiptId(string spelling)
    {
        string id = Issue();
        string invalid = spelling switch
        {
            "empty" => string.Empty,
            "relative" => "./" + id,
            "parent" => "../" + id,
            "absolute" => Path.Combine(Owned, id),
            _ => throw new ArgumentOutOfRangeException(nameof(spelling))
        };
        var store = Store();
        Assert.ThrowsAny<Exception>(() => { store.Confirm(invalid); });
        AssertFrozenSource(store.Confirm(id));
    }

    /// <summary>每次从一张有效票据制造一种缺陷；拒绝必须发生在发布同 ID 的已消费记录之前。</summary>
    [Theory]
    [InlineData("truncated")]
    [InlineData("oversized")]
    [InlineData("candidate-nonhex")]
    [InlineData("candidate-mismatch")]
    [InlineData("version")]
    [InlineData("template")]
    public void Confirm_RejectsDamagedRecordWithoutMarkingUsed(string defect)
    {
        string id = Issue();
        string ledger = Path.Combine(Owned, "removal-receipts-v1");
        string ready = Assert.Single(Directory.EnumerateFiles(ledger, "*.ready"));
        string used = Path.Combine(ledger, id + ".used");
        Assert.Equal(Path.Combine(ledger, id + ".ready"), ready);
        Assert.False(File.Exists(used));

        string original = File.ReadAllText(ready);
        var record = JsonNode.Parse(original)!.AsObject();
        Assert.Equal(CandidateSha, record["Candidate"]!.GetValue<string>());
        string changed;
        switch (defect)
        {
            case "truncated":
                Assert.EndsWith("}", original.TrimEnd());
                changed = original.TrimEnd()[..^1];
                break;
            case "oversized":
                // JSON 允许尾随空白：内容仍完整，只让 UTF-8 长度越过 16 KiB 上限一个字节。
                const int overLimit = 16 * 1024 + 1;
                changed = original + new string(' ', overLimit - Encoding.UTF8.GetByteCount(original));
                Assert.Equal(overLimit, Encoding.UTF8.GetByteCount(changed));
                break;
            case "candidate-nonhex":
            case "candidate-mismatch":
                record["Candidate"] = new string(defect == "candidate-nonhex" ? 'z' : '0', 64);
                changed = record.ToJsonString();
                break;
            case "version":
                record["Version"] = record["Version"]!.GetValue<string>() + "-changed";
                changed = record.ToJsonString();
                break;
            case "template":
                string fingerprint = record["Template"]!.GetValue<string>();
                record["Template"] = (fingerprint[0] == '0' ? '1' : '0') + fingerprint[1..];
                changed = record.ToJsonString();
                break;
            default: throw new ArgumentOutOfRangeException(nameof(defect));
        }

        File.WriteAllBytes(ready, Encoding.UTF8.GetBytes(changed));
        var store = Store();
        var error = Record.Exception(() => { store.Confirm(id); });
        Assert.True(error is InvalidDataException || (defect == "truncated" && error is JsonException),
            $"{defect} 应因无效记录被拒绝，实际：{error?.ToString() ?? "未抛异常"}");
        Assert.False(File.Exists(used));
    }

    /// <summary>普通预建目录仍开启 ACL 继承；签发应拒绝使用它，不应写票据或替用户更改权限。</summary>
    [Fact]
    public void Preview_RejectsExistingLedgerWithInheritedAcl()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("此用例验证 Windows ACL。");
        var ledger = Directory.CreateDirectory(Path.Combine(Owned, "removal-receipts-v1"));
        Assert.False(ledger.GetAccessControl(AccessControlSections.Access).AreAccessRulesProtected);

        var store = Store();
        Assert.Throws<UnauthorizedAccessException>(() => { store.Preview(Asset, AssetGuid, RootId, TransformId, ColliderId); });
        Assert.Empty(ledger.EnumerateFileSystemInfos());
        Assert.False(ledger.GetAccessControl(AccessControlSections.Access).AreAccessRulesProtected);
    }

    private PrefabReviewReceipts Store() => new(Project, Owned, _clock);
    private string Issue() => Store().Preview(Asset, AssetGuid, RootId, TransformId, ColliderId).ReceiptId;

    /// <summary>用 fixture 的原始字节独立计算两项 SHA，不使用票据本身作为预期值。</summary>
    private void AssertFrozenSource(PrefabReviewSource source)
    {
        Assert.Equal(Asset, source.AssetPath);
        Assert.Equal(Sha(_prefab), source.PrefabSha256);
        Assert.Equal(Sha(_meta), source.MetaSha256);
    }

    private static string FixturePrefab([CallerFilePath] string testFile = "") =>
        Path.GetFullPath("../../../tools/prefab-review/fixture/target.prefab", Path.GetDirectoryName(testFile)!);

    /// <summary>只复制冻结输入；每个项目均在本用例的专用目录内。</summary>
    private void WritePair(string project)
    {
        string path = Path.Combine(project, Asset);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, _prefab);
        File.WriteAllBytes(path + ".meta", _meta);
    }

    /// <summary>比较目录项与文件字节，既能发现改写，也能发现来源树里新增的空目录。</summary>
    private static string[] Inventory(string root) => Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
        .Select(path => Path.GetRelativePath(root, path) + ":" + (Directory.Exists(path) ? "dir" : Sha(File.ReadAllBytes(path))))
        .Order(StringComparer.Ordinal).ToArray();

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>由测试显式推进 UTC 时间，避免 TTL 用例受机器时间或调度影响。</summary>
    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 29, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }
}
