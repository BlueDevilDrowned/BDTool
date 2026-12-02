using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BDTool.Provider.Local.PrefabReview;

/// <summary>给请求方的预览。只有 ReceiptId 可用于确认；摘要和说明只供人核对。</summary>
public sealed record PrefabRemovalPreview(string ReceiptId, string CandidateSha256, string Summary, DateTimeOffset ExpiresAt);

/// <summary>保留主机已经验证的身份和同一份快照，供后续隔离运行器消费。</summary>
internal sealed record PrefabRemovalClaim(PrefabReviewSource Source, string Guid, string RootId,
    string TransformId, string ColliderId, string CandidateSha256);

/// <summary>外部主机账本的限时一次性准入；既不创建执行工程，也不启动 Unity。</summary>
public sealed class PrefabReviewReceipts
{
    private const string Operation = "unity.component.remove/isolated-default-box/v1";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private static readonly JsonSerializerOptions Json = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };
    private readonly string _project, _owned;
    private readonly TimeProvider _clock;

    /// <summary>两个既有根由主机配置；ownedRoot 必须由可信主机维护，不能指向来源树。</summary>
    public PrefabReviewReceipts(string projectRoot, string ownedRoot, TimeProvider? clock = null)
    {
        _project = PrefabReviewSource.CheckedProjectRoot(projectRoot);
        _owned = PrefabReviewSource.CheckedReviewRoot(_project, ownedRoot);
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>只在完整字节和身份准入后签发；人看到的变化和记录里的候选来自同一快照。</summary>
    public PrefabRemovalPreview Preview(string assetPath, string guid, string rootId, string transformId, string colliderId)
    {
        var projectKey = PrefabReviewSource.ProjectBindingKey(_project);
        var source = PrefabReviewSource.Read(_project, assetPath);
        string candidate = source.CandidateSha256(guid, rootId, transformId, colliderId);
        var issued = _clock.GetUtcNow();
        string id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var entry = new Entry(Operation, PrefabReviewAdmission.TemplateFingerprint, id, projectKey, assetPath,
            guid, rootId, transformId, colliderId, source.PrefabSha256, source.MetaSha256, candidate, issued, issued + Lifetime);
        string directory = Ledger(create: true);
        string draft = Path.Combine(directory, id + ".draft");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(entry, Json);
        if (bytes.Length > MaxRecord) throw new InvalidDataException("预览记录超出长度上限。");
        using (var file = new FileStream(draft, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(bytes);
            file.Flush(flushToDisk: true);
        }
        File.Move(draft, Path.Combine(directory, id + ".ready"), overwrite: false);
        return new(id, candidate, $"{assetPath}：仅从隔离副本移除默认 BoxCollider（{colliderId}）及其根组件槽；保留根 {rootId}、Transform {transformId} 和 .meta，不回写来源。", entry.Expires);
    }

    /// <summary>只接受凭据；返回已复验的只读快照，不再从请求方取路径或摘要。</summary>
    public PrefabReviewSource Confirm(string receiptId) => Claim(receiptId).Source;

    /// <summary>固定名字的 CREATE_NEW 是唯一消费点；其后的任何故障均保留标记、不恢复投递资格。</summary>
    internal PrefabRemovalClaim Claim(string receiptId)
    {
        if (receiptId is not { Length: 64 } || receiptId.Any(c => !(c is >= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new InvalidDataException("预览凭据格式无效。");
        string directory = Ledger(create: false);
        string ready = Path.Combine(directory, receiptId + ".ready");
        var entry = ReadEntry(ready);
        if (entry.Id != receiptId || entry.Version != Operation || entry.Template != PrefabReviewAdmission.TemplateFingerprint ||
            !string.Equals(entry.ProjectKey, PrefabReviewSource.ProjectBindingKey(_project), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("凭据与项目、操作或模板不符。");
        CheckTime(entry);
        var source = PrefabReviewSource.Read(_project, entry.Asset);
        source.RequireUnchanged(entry.PrefabSha, entry.MetaSha);
        if (source.CandidateSha256(entry.Guid, entry.RootId, entry.TransformId, entry.ColliderId) != entry.Candidate)
            throw new InvalidDataException("确认时计算的候选与预览不符。");
        // Windows 并发移动同一源文件不能作为互斥证明；只竞争一个此前不存在的 marker。
        // 保留不可变预览供诊断，不删除或重命名成功者的标记；中途崩溃宁可烧票。
        using (var claimed = new FileStream(Path.Combine(directory, receiptId + ".used"), FileMode.CreateNew,
                   FileAccess.Write, FileShare.None, 1, FileOptions.WriteThrough))
        {
            claimed.WriteByte(1);
            claimed.Flush(flushToDisk: true);
        }
        CheckTime(entry);
        return new(source, entry.Guid, entry.RootId, entry.TransformId, entry.ColliderId, entry.Candidate);
    }

    /// <summary>拒绝未来、过期或寿命被延长的记录；等于截止时刻亦无效。</summary>
    private void CheckTime(Entry entry)
    {
        var now = _clock.GetUtcNow();
        if (entry.Expires - entry.Issued != Lifetime || now < entry.Issued || now >= entry.Expires)
            throw new InvalidDataException("预览凭据过期或签发时间无效。");
    }

    /// <summary>校验外部根后才按固定子目录查找账本；Confirm 不创建任何目录。</summary>
    private string Ledger(bool create)
    {
        string directory = Path.Combine(PrefabReviewSource.CheckedReviewRoot(_project, _owned), "removal-receipts-v1");
        return ReviewReceiptDirectory.Open(directory, create);
    }

    private const int MaxRecord = 16384;

    /// <summary>在主机私有目录读取有界普通文件；每个并发确认独立验证，随后竞争消费标记。</summary>
    private static Entry ReadEntry(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
            throw new InvalidDataException("凭据不是普通文件。");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length is <= 0 or > MaxRecord) throw new InvalidDataException("凭据长度无效。");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException("读取凭据时长度已变化。");
        return JsonSerializer.Deserialize<Entry>(bytes, Json) ?? throw new InvalidDataException("凭据为空。");
    }

    private sealed record Entry(string Version, string Template, string Id, string ProjectKey, string Asset,
        string Guid, string RootId, string TransformId, string ColliderId, string PrefabSha, string MetaSha,
        string Candidate, DateTimeOffset Issued, DateTimeOffset Expires);
}
