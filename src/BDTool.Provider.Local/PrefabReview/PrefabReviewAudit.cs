using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BDTool.Core.Workspace;

namespace BDTool.Provider.Local.PrefabReview;

/// <summary>每次调用单独审计。信任主机控制且保持稳定的本机根和 runner；私有 ACL 不防同账户或管理员伪造证据。</summary>
public sealed class PrefabReviewAudit
{
    private const string Diff = "isolated-only.diff", Finished = "finished.json";
    private readonly string _owned, _projectHash;
    private readonly object _gate = new();
    private bool _publishing;
    public string AuditId { get; }
    public string DirectoryPath { get; }

    private PrefabReviewAudit(string owned, string hash, string id, string directory) =>
        (_owned, _projectHash, AuditId, DirectoryPath) = (owned, hash, id, directory);

    /// <summary>使用卷 GUID 绑定键，不按调用方拼写区分工程；runner 应用同一算法写 result.json。</summary>
    internal static string ProjectHash(string projectRoot) => Sha(Encoding.UTF8.GetBytes(
        PrefabReviewSource.ProjectBindingKey(projectRoot).ToUpperInvariant()));

    /// <summary>先验证两根互不包含；三个审计子目录都须为当前账户独占的普通目录，不修复原有不安全 ACL。</summary>
    public static PrefabReviewAudit Begin(string projectRoot, string ownedRoot)
    {
        string owned = PrefabReviewSource.CheckedReviewRoot(projectRoot, ownedRoot);
        string hash = ProjectHash(projectRoot);
        string parent = ReviewReceiptDirectory.Open(Path.Combine(owned, "review-audit"), true);
        string partition = ReviewReceiptDirectory.Open(Path.Combine(parent, hash), true);
        string id = Guid.NewGuid().ToString("N"), directory = Path.Combine(partition, id);
        if (Path.Exists(directory)) throw new IOException("审计标识已占用。");
        ReviewReceiptDirectory.Open(directory, true);
        var audit = new PrefabReviewAudit(owned, hash, id, directory);
        string pending = audit.Prepare("started.json", JsonSerializer.SerializeToUtf8Bytes(new { auditId = id, status = "started" }));
        File.Move(pending, Path.Combine(directory, "started.json"), overwrite: false);
        return audit;
    }

    /// <summary>验证失败尚可记录拒绝；开始写入后不重投。仅最终 finished.json 是终结标志，pending 或单独 diff 都不是成功。</summary>
    public void Finish(string phase, string outcome, PrefabRemovalRun? verifiedRun = null)
    {
        lock (_gate)
        {
            if (_publishing) throw new InvalidOperationException("此调用已经开始发布终态。");
            if (phase is not ("unknown" or "preview" or "confirm") ||
                outcome is not ("previewed" or "verified-copy" or "rejected" or "canceled" or "timed-out" or "failed" or "uncertain") ||
                (outcome == "previewed" && phase != "preview") ||
                ((outcome is "verified-copy" or "uncertain") && phase != "confirm") ||
                ((outcome == "verified-copy") != (verifiedRun != null))) throw new InvalidDataException("非法审计阶段、终态或运行组合。");

            PrefabReviewSource.CheckedProjectRoot(_owned);
            string parent = ReviewReceiptDirectory.Open(Path.Combine(_owned, "review-audit"), false);
            ReviewReceiptDirectory.Open(Path.Combine(parent, _projectHash), false);
            ReviewReceiptDirectory.Open(DirectoryPath, false);
            string final = Path.Combine(DirectoryPath, Finished), artifact = Path.Combine(DirectoryPath, Diff);
            if (Path.Exists(final) || Path.Exists(artifact)) throw new IOException("审计终态或产物已存在。");

            byte[]? diff = null;
            byte[] report;
            if (verifiedRun is null)
                report = JsonSerializer.SerializeToUtf8Bytes(new { auditId = AuditId, phase, outcome });
            else
            {
                var verified = ReadVerified(verifiedRun);
                diff = verified.Bytes;
                report = JsonSerializer.SerializeToUtf8Bytes(new { auditId = AuditId, phase, outcome, runId = verified.Id,
                    candidateSha256 = verifiedRun.CandidateSha256, diffSha256 = verified.Sha, diffLength = diff.Length });
            }

            _publishing = true;
            string pending = Prepare(Finished, report);
            if (diff != null) File.Move(Prepare(Diff, diff), artifact, overwrite: false);
            try { File.Move(pending, final, overwrite: false); }
            catch
            {
                // 本次已成功新建的产物才可撤回；不可回收已有终态或覆盖。崩溃时消费者仍须以 finished 为准。
                if (diff != null) File.Delete(artifact);
                throw;
            }
        }
    }

    /// <summary>只从 owned 的固定直接子目录取证；不把 public record 自身当作凭证，也不按报告中提供的路径找文件。</summary>
    private (string Id, byte[] Bytes, string Sha) ReadVerified(PrefabRemovalRun run)
    {
        string? id = Path.GetFileName(run.RunDirectory);
        if (id is not { Length: 32 } || !id.All(char.IsAsciiHexDigitLower) ||
            !string.Equals(Path.Combine(_owned, id), run.RunDirectory, StringComparison.OrdinalIgnoreCase) ||
            run.CandidateSha256 is not { Length: 64 } || !run.CandidateSha256.All(char.IsAsciiHexDigitLower) ||
            run.WarmPid <= 0 || run.ApplyPid <= 0 || run.ReadBackPid <= 0 || string.IsNullOrEmpty(run.AssetPath) ||
            !run.AssetPath.StartsWith("Assets/", StringComparison.Ordinal) || !run.AssetPath.EndsWith(".prefab", StringComparison.Ordinal) ||
            run.AssetPath.Contains('~') || Path.GetFileName(run.AssetPath).Length <= 7)
            throw new InvalidDataException("运行标识、源资产或候选身份无效。");
        try
        {
            if (PathPolicy.NormalizeRelativePath(run.AssetPath) != run.AssetPath) throw new InvalidDataException("源资产路径不是规范拼写。");
        }
        catch (PathPolicyException ex) { throw new InvalidDataException("源资产路径无效。", ex); }

        string evidence = PrefabReviewSource.CheckedProjectRoot(Path.Combine(_owned, id, "evidence"));
        if (Path.Exists(Path.Combine(evidence, "failure.json"))) throw new InvalidDataException("运行同时存在失败证据。");
        byte[] report = ReadBounded(Path.Combine(evidence, "result.json"), 16384);
        byte[] diff = ReadBounded(Path.Combine(evidence, Diff), 16384);
        string digest = Sha(diff);
        try
        {
            using var doc = JsonDocument.Parse(report, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 8 });
            var root = doc.RootElement;
            // 嵌套 record 按值比较所有字段；实参已拒绝 null、空路径和非正 PID，不会与缺失字段的默认值相等。
            if (root.GetProperty("status").GetString() != "verified-copy" || root.GetProperty("sourceWritten").ValueKind != JsonValueKind.False ||
                root.GetProperty("projectBindingSha256").GetString() != _projectHash || root.GetProperty("diffSha256").GetString() != digest ||
                root.GetProperty("result").Deserialize<PrefabRemovalRun>() != run)
                throw new InvalidDataException("验证报告与本工程、运行或差异字节不符。");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        { throw new InvalidDataException("缺少有效的验证结果字段。", ex); }
        return (id, diff, digest);
    }

    /// <summary>稳定可信目录下只读固定普通文件；锁住可写共享，并按一次观测长度精确读取。</summary>
    private static byte[] ReadBounded(string path, int limit)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new InvalidDataException("审计证据不是普通文件。");
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long length = file.Length;
        if (length <= 0 || length > limit) throw new InvalidDataException("审计证据长度无效。");
        byte[] bytes = new byte[(int)length];
        file.ReadExactly(bytes);
        if (file.ReadByte() != -1) throw new InvalidDataException("审计证据读取时增长。");
        return bytes;
    }

    /// <summary>同目录排他新建、刷盘后关闭；调用方以不覆盖的重命名发布。</summary>
    private string Prepare(string name, byte[] bytes)
    {
        string pending = Path.Combine(DirectoryPath, name + ".pending");
        using var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(bytes);
        file.Flush(true);
        return pending;
    }

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
