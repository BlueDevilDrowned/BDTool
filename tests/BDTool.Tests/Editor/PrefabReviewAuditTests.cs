using System.Reflection;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Provider.Local.PrefabReview;
using BDTool.Tests.Formation;
using BDTool.Tests.Workspace;

namespace BDTool.Tests.Editor;

/// <summary>只在 E 盘唯一夹具中模拟 runner 的磁盘报告。成功用例不代表实际执行过 Unity。</summary>
public sealed class PrefabReviewAuditTests : IDisposable
{
    private const string Artifact = "isolated-only.diff", Asset = "Assets/private-source.prefab";
    private static readonly byte[] Difference = "--- a/target.prefab\n+++ b/target.prefab\n@@ -1 +0,0 @@\n-private sentinel\n"u8.ToArray();
    private readonly FormationTestProject _case;
    private readonly string _project, _owned;

    /// <summary>两个已存在的普通兄弟目录；不读取任何真实工程或用户配置。</summary>
    public PrefabReviewAuditTests()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("审计夹具需要 Windows E 盘。");
        _case = new FormationTestProject();
        _project = Directory.CreateDirectory(Path.Combine(_case.ProjectPath, "source")).FullName;
        _owned = Directory.CreateDirectory(Path.Combine(_case.ProjectPath, "owned")).FullName;
    }
    public void Dispose() => _case.Dispose();

    /// <summary>分区与卷绑定键对应，三层均保护 DACL；只发布经过核对的原始 diff 和固定字段。</summary>
    [Fact]
    public void VerifiedCopy_PublishesBoundBytesAndMinimalMetadataOnce()
    {
        var audit = Begin();
        Assert.Matches("^[0-9a-f]{32}$", audit.AuditId);
        Assert.Equal(Path.Combine(_owned, "review-audit", ProjectHash(_project), audit.AuditId), audit.DirectoryPath);
        var other = PrefabReviewAudit.Begin(_project.ToUpperInvariant(), _owned);
        Assert.NotEqual(audit.AuditId, other.AuditId);
        Assert.Equal(Path.GetDirectoryName(audit.DirectoryPath), Path.GetDirectoryName(other.DirectoryPath));
        if (OperatingSystem.IsWindows())
        {
            var dir = new DirectoryInfo(audit.DirectoryPath);
            for (int i = 0; i < 3; i++, dir = dir.Parent!)
                Assert.True(dir.GetAccessControl(AccessControlSections.Access).AreAccessRulesProtected);
        }
        Assert.Equal(new[] { "started.json" }, Files(audit));
        var run = Fixture(_project);
        audit.Finish("confirm", "verified-copy", run);
        Assert.Equal(new[] { "finished.json", Artifact, "started.json" }, Files(audit));
        Assert.Equal(Difference, File.ReadAllBytes(Path.Combine(audit.DirectoryPath, Artifact)));
        var result = Finished(audit);
        Assert.Equal(new[] { "auditId", "candidateSha256", "diffLength", "diffSha256", "outcome", "phase", "runId" },
            result.Select(p => p.Key).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(audit.AuditId, (string?)result["auditId"]);
        Assert.Equal("verified-copy", (string?)result["outcome"]);
        Assert.Equal(Path.GetFileName(run.RunDirectory), (string?)result["runId"]);
        Assert.Equal(run.CandidateSha256, (string?)result["candidateSha256"]);
        Assert.Equal(Sha(Difference), (string?)result["diffSha256"]);
        Assert.Equal(Difference.Length, (int)result["diffLength"]!);
        Assert.Throws<InvalidOperationException>(() => audit.Finish("confirm", "failed"));
    }

    /// <summary>非产物终态不能带回 run、路径或异常；成功终态和 uncertain 均不可用在别的阶段。</summary>
    [Theory]
    [InlineData("preview", "previewed")]
    [InlineData("confirm", "uncertain")]
    [InlineData("unknown", "rejected")]
    [InlineData("confirm", "canceled")]
    [InlineData("confirm", "timed-out")]
    [InlineData("confirm", "failed")]
    public void Finish_ValidatesBeforeRecordingNonArtifactOutcome(string phase, string outcome)
    {
        var audit = Begin();
        var run = Fixture(_project);
        foreach (var (p, o) in new[] { ("bad", outcome), (phase, "bad"), ("preview", "uncertain"), ("confirm", "previewed"), ("confirm", "verified-copy") })
            Assert.Throws<InvalidDataException>(() => audit.Finish(p, o));
        Assert.Throws<InvalidDataException>(() => audit.Finish("preview", "verified-copy", run));
        Assert.Throws<InvalidDataException>(() => audit.Finish(phase, outcome, run));
        Assert.Equal(new[] { "started.json" }, Files(audit));
        audit.Finish(phase, outcome);
        Assert.Equal(new[] { "finished.json", "started.json" }, Files(audit));
        var result = Finished(audit);
        Assert.Equal(new[] { "auditId", "outcome", "phase" }, result.Select(p => p.Key).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(outcome, (string?)result["outcome"]);
        Assert.Equal(phase, (string?)result["phase"]);
    }

    /// <summary>一次只改一个条件。跨工程用例保留完整合法报告、正确摘要和同一 owned，仅工程绑定不同。</summary>
    [Theory]
    [InlineData("other-project")]
    [InlineData("outside")]
    [InlineData("tampered-diff")]
    [InlineData("status")]
    [InlineData("source-written")]
    [InlineData("asset")]
    [InlineData("directory")]
    [InlineData("candidate")]
    [InlineData("pids")]
    [InlineData("large-result")]
    [InlineData("large-diff")]
    public void VerifiedCopy_RejectsUnboundReportWithoutPublishing(string defect)
    {
        var audit = Begin();
        string source = defect == "other-project" ? Directory.CreateDirectory(Path.Combine(_case.ProjectPath, "other")).FullName : _project;
        var run = Fixture(source, defect == "outside" ? _case.ProjectPath : _owned);
        string evidence = Path.Combine(run.RunDirectory, "evidence"), path = Path.Combine(evidence, "result.json");
        var report = JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
        switch (defect)
        {
            case "tampered-diff": File.AppendAllText(Path.Combine(evidence, Artifact), "!"); break;
            case "status": report["status"] = "failed"; break;
            case "source-written": report["sourceWritten"] = true; break;
            case "asset": report["result"]!["AssetPath"] = "Assets/other.prefab"; break;
            case "directory": report["result"]!["RunDirectory"] = _owned; break;
            case "candidate": report["result"]!["CandidateSha256"] = new string('0', 64); break;
            case "pids": report["result"]!["ApplyPid"] = run.WarmPid; break;
            case "large-diff":
                var large = new byte[16385];
                File.WriteAllBytes(Path.Combine(evidence, Artifact), large);
                report["diffSha256"] = Sha(large);
                break;
        }
        // 这三种反例保留原签发报告的字节，不靠修改报告本身造成拒绝。
        if (defect is not ("tampered-diff" or "other-project" or "outside"))
            File.WriteAllText(path, report.ToJsonString() + (defect == "large-result" ? new string(' ', 16384) : ""));
        Assert.Throws<InvalidDataException>(() => audit.Finish("confirm", "verified-copy", run));
        Assert.Equal(new[] { "started.json" }, Files(audit));
        audit.Finish("confirm", "rejected");
        Assert.Equal(new[] { "finished.json", "started.json" }, Files(audit));
    }

    /// <summary>证据目录链接即使指向刚生成的正确报告和 diff 也不能用。</summary>
    [Fact]
    public void VerifiedCopy_RejectsReparseEvidenceDirectory()
    {
        var audit = Begin();
        var run = Fixture(_project);
        string link = Path.Combine(run.RunDirectory, "evidence"), moved = Path.Combine(run.RunDirectory, "moved");
        Directory.Move(link, moved);
        Assert.True(WorkspaceReparsePoints.TryCreateDirectoryLink(link, moved));
        try
        {
            Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint));
            Assert.Throws<InvalidDataException>(() => audit.Finish("confirm", "verified-copy", run));
            Assert.Equal(new[] { "started.json" }, Files(audit));
        }
        finally { Directory.Delete(link, recursive: false); }
    }

    /// <summary>同一实例的多个终结请求不能发布不同终态，输家也不能覆盖赢家。</summary>
    [Fact]
    public async Task ConcurrentFinish_HasOneWinner()
    {
        var audit = Begin();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string?> Attempt(string outcome)
        {
            await gate.Task.ConfigureAwait(false);
            try { audit.Finish("confirm", outcome); return outcome; }
            catch (InvalidOperationException) { return null; }
        }
        var tasks = new[] { "rejected", "uncertain", "failed", "canceled" }.Select(Attempt).ToArray();
        gate.SetResult();
        string? winner = Assert.Single(await Task.WhenAll(tasks), x => x != null);
        Assert.Equal(winner, (string?)Finished(audit)["outcome"]);
        Assert.Equal(new[] { "finished.json", "started.json" }, Files(audit));
    }

    /// <summary>重叠的根、预建继承 ACL 或已有终态均不得被修复或覆盖。</summary>
    [Fact]
    public void Audit_RejectsOverlappingRootsInsecureDirectoryAndExistingTerminal()
    {
        Assert.Throws<InvalidDataException>(() => PrefabReviewAudit.Begin(_project, _project));
        var insecure = Directory.CreateDirectory(Path.Combine(_owned, "review-audit"));
        Assert.Throws<UnauthorizedAccessException>(() => Begin());
        Assert.Empty(insecure.EnumerateFileSystemInfos());
        insecure.Delete();
        var audit = Begin();
        string path = Path.Combine(audit.DirectoryPath, "finished.json");
        File.WriteAllText(path, "existing");
        Assert.Throws<IOException>(() => audit.Finish("confirm", "verified-copy", Fixture(_project)));
        Assert.Equal("existing", File.ReadAllText(path));
        Assert.False(File.Exists(Path.Combine(audit.DirectoryPath, Artifact)));
    }

    /// <summary>按 runner 的实际 JSON 大小写造证据；使用绑定键独立计算报告中的工程摘要。</summary>
    private PrefabRemovalRun Fixture(string project, string? root = null)
    {
        var run = new PrefabRemovalRun(Path.Combine(root ?? _owned, Guid.NewGuid().ToString("N")), Asset, Sha([1]), 10, 20, 30);
        string evidence = Directory.CreateDirectory(Path.Combine(run.RunDirectory, "evidence")).FullName;
        File.WriteAllBytes(Path.Combine(evidence, Artifact), Difference);
        File.WriteAllBytes(Path.Combine(evidence, "result.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            status = "verified-copy", result = run, sourceWritten = false,
            projectBindingSha256 = ProjectHash(project), diffSha256 = Sha(Difference)
        }));
        return run;
    }

    private static string ProjectHash(string project)
    {
        var method = typeof(PrefabReviewSource).GetMethod("ProjectBindingKey", BindingFlags.NonPublic | BindingFlags.Static)!;
        return Sha(Encoding.UTF8.GetBytes(((string)method.Invoke(null, [project])!).ToUpperInvariant()));
    }

    private PrefabReviewAudit Begin() => PrefabReviewAudit.Begin(_project, _owned);
    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static JsonObject Finished(PrefabReviewAudit audit) => JsonNode.Parse(File.ReadAllBytes(Path.Combine(audit.DirectoryPath, "finished.json")))!.AsObject();
    private static string?[] Files(PrefabReviewAudit audit) => Directory.EnumerateFileSystemEntries(audit.DirectoryPath)
        .Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
}
