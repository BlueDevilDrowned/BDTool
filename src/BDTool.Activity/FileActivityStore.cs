using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Artifacts;
using BDTool.Core.IO;
using BDTool.Core.Operations;
using BDTool.Core.Projects;

namespace BDTool.Activity;

/// <summary>
/// Activity 的本地文件实现。历史查询保持原有完整记录；凭据和 Desktop 投影均用句柄限长读取原件。
/// </summary>
public sealed class FileActivityStore : IActivitySink, IActivityQuery, IActivityDiagnosticsQuery, IActivityStream, IActivityAttachmentLookup
{
    /// <summary>WatchAsync 未提供有效间隔时使用的默认轮询间隔。</summary>
    public const int DefaultPollIntervalMilliseconds = 1000;

    /// <summary>允许的最小轮询间隔，避免跟随模式忙等。</summary>
    public const int MinPollIntervalMilliseconds = 50;

    /// <summary>允许的最大轮询间隔。</summary>
    public const int MaxPollIntervalMilliseconds = 60_000;

    /// <summary>单次查询最多返回的摘要数量，避免手工构造的 Limit 造成无界内存占用。</summary>
    public const int MaxQueryLimit = 100_000;

    private static readonly JsonSerializerOptions s_jsonOptions = CreateJsonOptions();
    private static readonly Dictionary<string, OperationStatus> s_lookupStatuses = Enum.GetValues<OperationStatus>()
        .ToDictionary(status => JsonNamingPolicy.CamelCase.ConvertName(status.ToString()), StringComparer.Ordinal);

    private readonly string _projectPath;

    /// <summary>只读探测已指定项目的卷是否支持受限回读；不为未绑定项目推断当前工作目录。</summary>
    public static bool SupportsReceiptReadback(string projectPath) => ActivityReceiptFile.SupportsProject(projectPath);

    /// <summary>使用项目根创建存储；所有路径都由 ProjectLayout 推导。</summary>
    public FileActivityStore(string projectPath)
    {
        _projectPath = ProjectLayout.ResolveProjectRoot(projectPath);
    }

    /// <summary>
    /// 写入或整文件替换一条 Activity。同一 ActivityId 只允许整体替换，
    /// 不允许追加；不同 ActivityId 写入不同文件，可以并发进行。
    /// </summary>
    public async Task RecordAsync(ActivityRecord record, CancellationToken cancellationToken)
    {
        await RecordCoreAsync(record, ReceiptMode.None, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 写入 MCP Activity，不覆盖同路径的既有记录；原子提交后才返回本实例的只读凭据。
    /// 写入沿用 AtomicFile 的可信项目根及父链前置条件；凭据不代表路径安全或会话授权。
    /// </summary>
    public async Task<ActivityWriteReceipt> RecordWithReceiptAsync(
        ActivityRecord record,
        CancellationToken cancellationToken)
    {
        return (await RecordCoreAsync(record, ReceiptMode.Required, cancellationToken).ConfigureAwait(false))!;
    }

    /// <summary>
    /// 适格时受限写入并签发凭据；仅签发条件或大小不满足时才按普通审计语义写入并返回空。
    /// 两者都只尝试一次写入；受限写入冲突及其他写入故障不降级、不覆盖。
    /// </summary>
    public Task<ActivityWriteReceipt?> RecordWithOptionalReceiptAsync(
        ActivityRecord record,
        CancellationToken cancellationToken) =>
        RecordCoreAsync(record, ReceiptMode.IfEligible, cancellationToken);

    /// <summary>区分兼容审计、严格凭据及允许保留兼容审计的可选凭据请求。</summary>
    private enum ReceiptMode { None, Required, IfEligible }

    /// <summary>用同一份序列化字节进行单次原子写入；只有实际受限写入才计算哈希。</summary>
    private async Task<ActivityWriteReceipt?> RecordCoreAsync(
        ActivityRecord record,
        ReceiptMode receiptMode,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);

        var activityId = record.ActivityId;
        if (!ActivityPaths.IsValidActivityId(activityId, out var error))
        {
            throw new ArgumentException(error, nameof(record));
        }

        var startedAt = record.StartedAt;
        if (startedAt == default)
        {
            throw new ArgumentException("StartedAt 必须是有效的开始时间。", nameof(record));
        }

        var operationId = record.OperationId;
        bool issueReceipt = receiptMode != ReceiptMode.None;
        if (issueReceipt && (!IsReceiptActivityId(activityId)
            || !string.Equals(record.TraceId, activityId, StringComparison.Ordinal)
            || !string.Equals(record.Source, ActivitySources.Mcp, StringComparison.Ordinal)
            || !OperationIdRules.IsValid(operationId, out _)))
        {
            if (receiptMode == ReceiptMode.Required)
                throw new ArgumentException("Activity 的 ID、追踪 ID、来源或操作 ID 不符合凭据写入约束。", nameof(record));

            issueReceipt = false;
        }

        // 宽松历史记录允许缺失退出码或未定义状态，但不能为不可投影的记录签发回读凭据。
        if (issueReceipt && (record.ExitCode is null || !Enum.IsDefined(record.Status)))
        {
            if (receiptMode == ReceiptMode.Required)
                throw new InvalidDataException("Activity 必须包含退出码和已定义的状态，才能签发凭据。");

            issueReceipt = false;
        }

        // AtomicFile 会补建父目录；若绑定项目根不存在，直接拒绝写入，
        // 防止审计动作创建一个并不存在的项目目录。
        if (!Directory.Exists(_projectPath))
        {
            throw new DirectoryNotFoundException("项目目录不存在，无法写入 Activity：" + _projectPath);
        }

        Normalize(record);

        var path = ActivityPaths.GetActivityFilePath(_projectPath, activityId, startedAt);
        var payload = JsonSerializer.SerializeToUtf8Bytes(record, s_jsonOptions);
        if (issueReceipt && payload.Length > ActivityWriteReceipt.MaxBytes)
        {
            if (receiptMode == ReceiptMode.Required)
                throw new InvalidDataException("Activity 超过 1 MiB 凭据写入上限。");

            // 直接用已序列化的字节兼容写入，不重试、不重新取样可变的记录对象。
            issueReceipt = false;
        }

        var sha256 = issueReceipt ? SHA256.HashData(payload) : null;
        if (!await AtomicFile.WriteAsync(path, payload, overwrite: !issueReceipt, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidDataException("同一 UTC 日期的 Activity ID 已存在，未覆盖或签发凭据。");
        }

        // 提交点之后不再检查取消：写入已经提交，凭据必须对应这次提交，而非下一次打开文件时的内容。
        return sha256 is null
            ? null
            : new ActivityWriteReceipt(this, activityId, startedAt, operationId, payload.Length, sha256);
    }

    /// <summary>只读凭据定位的单个文件；验证真实字节后返回固定的磁盘摘要，不扫描历史或附件。</summary>
    public async Task<ActivityReceiptSummary> ReadReceiptAsync(
        ActivityWriteReceipt receipt,
        CancellationToken cancellationToken)
    {
        var (_, summary) = await ReadValidatedReceiptAsync(receipt, cancellationToken).ConfigureAwait(false);
        return summary;
    }

    /// <summary>复核同一写入凭据的原件后投影附件声明，不打开附件，也不改变五字段摘要的校验。</summary>
    public async Task<ActivityAttachmentDeclarations> ReadReceiptAttachmentsAsync(
        ActivityWriteReceipt receipt,
        CancellationToken cancellationToken)
    {
        var (payload, _) = await ReadValidatedReceiptAsync(receipt, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var declarations = ActivityAttachmentProjection.Parse(payload, receipt.ActivityId);
        cancellationToken.ThrowIfCancellationRequested();
        return declarations;
    }

    /// <summary>每次回读只读取一次凭据定位的文件，共用长度、哈希和摘要身份校验。</summary>
    private async Task<(byte[] Payload, ActivityReceiptSummary Summary)> ReadValidatedReceiptAsync(
        ActivityWriteReceipt receipt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        cancellationToken.ThrowIfCancellationRequested();
        if (!receipt.BelongsTo(this) || receipt.ByteLength is <= 0 or > ActivityWriteReceipt.MaxBytes)
        {
            throw new InvalidDataException("Activity 凭据不属于本存储或长度无效。");
        }

        var path = ActivityPaths.GetActivityFilePath(_projectPath, receipt.ActivityId, receipt.StartedAt);
        var payload = await ActivityReceiptFile.ReadAsync(_projectPath, path, receipt.ByteLength, cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (payload.Length != receipt.ByteLength || !receipt.MatchesHash(payload))
        {
            throw new InvalidDataException("磁盘 Activity 字节与写入凭据不符。");
        }

        var summary = ActivityReceiptSummary.Parse(payload, receipt);
        cancellationToken.ThrowIfCancellationRequested();
        return (payload, summary);
    }

    /// <summary>受限凭据只签发给小写 GUID N；该格式也排除了 Windows 保留设备名。</summary>
    private static bool IsReceiptActivityId(string value) =>
        value.Length == 32 && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>查询摘要；损坏文件被跳过，不影响其余记录。</summary>
    public async Task<IReadOnlyList<ActivitySummary>> QueryAsync(ActivityQuery query, CancellationToken cancellationToken)
    {
        var result = await QueryWithDiagnosticsAsync(query, cancellationToken).ConfigureAwait(false);
        return result.Summaries;
    }

    /// <summary>
    /// 与 <see cref="QueryAsync"/> 相同，但额外返回无法解析的文件清单，
    /// 便于诊断数据损坏而不必把异常抛给调用方。
    /// </summary>
    public async Task<ActivityQueryDiagnosticsResult> QueryWithDiagnosticsAsync(
        ActivityQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);

        var records = new List<ActivityRecord>();
        var failures = new List<ActivityFileFailure>();

        foreach (var filePath in EnumerateActivityFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                records.Add(await ReadRecordAsync(filePath, cancellationToken).ConfigureAwait(false));
            }
            catch (Exception exception) when (IsReadFailure(exception))
            {
                failures.Add(new ActivityFileFailure(
                    filePath,
                    exception.GetType().Name + ": " + exception.Message));
            }
        }

        var summaries = records
            .Where(record => Matches(record, query))
            .OrderByDescending(record => record.StartedAt)
            .ThenByDescending(record => record.ActivityId, StringComparer.Ordinal)
            .Skip(Math.Max(0, query.Offset))
            .Take(ClampLimit(query.Limit))
            .Select(ToSummary)
            .ToArray();

        return new ActivityQueryDiagnosticsResult(summaries, failures);
    }

    /// <summary>
    /// 按 ActivityId 读取完整记录。跨日期目录定位，找不到时抛出
    /// <see cref="FileNotFoundException"/>，不返回伪造的空记录。
    /// </summary>
    public async Task<ActivityRecord> GetAsync(string activityId, CancellationToken cancellationToken)
    {
        if (!ActivityPaths.IsValidActivityId(activityId, out var error))
        {
            throw new ArgumentException(error, nameof(activityId));
        }

        var fileName = activityId + ActivityPaths.FileExtension;
        var root = ProjectLayout.GetActivityRoot(_projectPath);
        foreach (var directory in GetDirectoriesOrEmpty(root)
                     .OrderByDescending(path => Path.GetFileName(path), StringComparer.Ordinal))
        {
            var candidate = Path.Combine(directory, fileName);
            if (!File.Exists(candidate))
            {
                continue;
            }

            var record = await ReadRecordAsync(candidate, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(record.ActivityId, activityId, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    "Activity 文件 " + candidate + " 的 activityId 与文件名不一致。");
            }

            return record;
        }

        throw new FileNotFoundException("找不到 Activity 记录：" + activityId + "。", fileName);
    }

    /// <summary>为 Desktop 按明确关联号只读一次原件；损坏的附件声明不覆盖可用的摘要。</summary>
    public async Task<ActivityAttachmentLookup> GetWithAttachmentsAsync(
        string activityId,
        CancellationToken cancellationToken)
    {
        if (activityId is null || !IsReceiptActivityId(activityId))
            throw new ArgumentException("Activity 关联号必须是 32 位小写十六进制。", nameof(activityId));

        var (payload, day) = await ActivityReceiptFile.ReadByDateAsync(
            _projectPath, ProjectLayout.GetActivityRoot(_projectPath), activityId + ActivityPaths.FileExtension,
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var record = ParseLookupRecord(payload, activityId, day);
        ActivityAttachmentDeclarations? declarations;
        try
        {
            declarations = ActivityAttachmentProjection.Parse(payload, activityId);
        }
        catch (InvalidDataException)
        {
            declarations = null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new ActivityAttachmentLookup(record, declarations);
    }

    /// <summary>只取 Desktop 的摘要和定位字段，不反序列化附件、Actor、预览或错误内容。</summary>
    private static ActivityRecord ParseLookupRecord(ReadOnlyMemory<byte> payload, string activityId, DateOnly day)
    {
        try
        {
            // 附件区的重复属性由严格投影拒绝；这里仅拒绝摘要或定位字段自身的重复定义。
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw InvalidLookupRecord();

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (property.Name is ("activityId" or "traceId" or "startedAt" or "source" or "operationId" or "status" or "exitCode")
                    && !seen.Add(property.Name))
                {
                    throw InvalidLookupRecord();
                }
            }

            if (ReadLookupString(root, "activityId") != activityId || ReadLookupString(root, "traceId") != activityId
                || !root.TryGetProperty("startedAt", out var started) || started.ValueKind != JsonValueKind.String
                || !started.TryGetDateTimeOffset(out var startedAt) || startedAt == default
                || DateOnly.FromDateTime(startedAt.UtcDateTime) != day)
            {
                throw InvalidLookupRecord();
            }

            string? source = ReadLookupString(root, "source");
            string? operationId = ReadLookupString(root, "operationId");
            string? statusText = ReadLookupString(root, "status");
            if (source is not (ActivitySources.Cli or ActivitySources.Mcp) || operationId is null
                || !OperationIdRules.IsValid(operationId, out _) || statusText is null
                || !s_lookupStatuses.TryGetValue(statusText, out var status))
            {
                throw InvalidLookupRecord();
            }

            int? exitCode = null;
            if (root.TryGetProperty("exitCode", out var exit) && exit.ValueKind != JsonValueKind.Null)
            {
                if (exit.ValueKind != JsonValueKind.Number || !exit.TryGetInt32(out var value))
                    throw InvalidLookupRecord();
                exitCode = value;
            }

            return new ActivityRecord
            {
                ActivityId = activityId,
                TraceId = activityId,
                StartedAt = startedAt,
                Source = source,
                OperationId = operationId,
                Status = status,
                ExitCode = exitCode
            };
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            throw InvalidLookupRecord();
        }
    }

    /// <summary>按磁盘规范读取精确名称的字符串；不把错型转换成摘要默认值。</summary>
    private static string? ReadLookupString(JsonElement root, string propertyName) =>
        root.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static InvalidDataException InvalidLookupRecord() => new("磁盘 Activity 摘要或身份无效。");

    /// <summary>
    /// 轮询式实时跟随。按 ActivityId 去重，Follow=false 时读完当前快照即结束。
    /// 轮询间隔被限制在 <see cref="MinPollIntervalMilliseconds"/> 与
    /// <see cref="MaxPollIntervalMilliseconds"/> 之间。
    /// </summary>
    public async IAsyncEnumerable<ActivityRecord> WatchAsync(
        ActivityWatchRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var interval = ClampPollInterval(request.PollIntervalMilliseconds);
        // 只写终态时仍可能发生同 ID 的重写（例如测试、未来 Started 快照或修复记录）。
        // 去重键包含可由摘要稳定比较的终态字段，而不是永久丢弃同 ID。
        var observed = new Dictionary<string, string>(StringComparer.Ordinal);

        while (true)
        {
            var snapshot = await QueryAsync(
                new ActivityQuery { FromUtc = request.SinceUtc, Limit = MaxQueryLimit },
                cancellationToken).ConfigureAwait(false);

            // 查询按 StartedAt 倒序返回，跟随按时间正序推送更符合阅读顺序。
            foreach (var summary in snapshot.Reverse())
            {
                var signature = summary.Status
                    + "|" + summary.FinishedAt?.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + "|" + summary.ErrorCode;
                if (observed.TryGetValue(summary.ActivityId, out var previous)
                    && string.Equals(previous, signature, StringComparison.Ordinal))
                {
                    continue;
                }

                ActivityRecord record;
                try
                {
                    record = await GetAsync(summary.ActivityId, cancellationToken).ConfigureAwait(false);
                }
                catch (FileNotFoundException)
                {
                    // 查询与读取之间被清理掉的文件不构造替代记录。
                    continue;
                }

                observed[summary.ActivityId] = signature;
                yield return record;
            }

            if (!request.Follow)
            {
                yield break;
            }

            await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
        }
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = true
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }

    private static int ClampLimit(int limit)
    {
        if (limit <= 0)
        {
            return 0;
        }

        return Math.Min(limit, MaxQueryLimit);
    }

    private static int ClampPollInterval(int interval)
    {
        if (interval <= 0)
        {
            return DefaultPollIntervalMilliseconds;
        }

        return Math.Clamp(interval, MinPollIntervalMilliseconds, MaxPollIntervalMilliseconds);
    }

    /// <summary>只枚举 activity 根下的一层日期目录中的 *.json，不递归扫描。</summary>
    private IEnumerable<string> EnumerateActivityFiles()
    {
        var root = ProjectLayout.GetActivityRoot(_projectPath);
        foreach (var directory in GetDirectoriesOrEmpty(root))
        {
            foreach (var file in GetFilesOrEmpty(directory))
            {
                yield return file;
            }
        }
    }

    private static string[] GetDirectoriesOrEmpty(string root)
    {
        try
        {
            return Directory.Exists(root) ? Directory.GetDirectories(root) : Array.Empty<string>();
        }
        catch (Exception exception) when (IsReadFailure(exception))
        {
            return Array.Empty<string>();
        }
    }

    private static string[] GetFilesOrEmpty(string directory)
    {
        try
        {
            return Directory.GetFiles(directory, "*" + ActivityPaths.FileExtension, SearchOption.TopDirectoryOnly);
        }
        catch (Exception exception) when (IsReadFailure(exception))
        {
            return Array.Empty<string>();
        }
    }

    private static bool IsReadFailure(Exception exception) =>
        exception is JsonException
            or IOException
            or InvalidDataException
            or UnauthorizedAccessException
            or NotSupportedException;

    private static async Task<ActivityRecord> ReadRecordAsync(string filePath, CancellationToken cancellationToken)
    {
        byte[] bytes;
        await using (var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            bytes = new byte[stream.Length];
            await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        }

        ActivityRecord? record;
        try
        {
            record = JsonSerializer.Deserialize<ActivityRecord>(bytes, s_jsonOptions);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Activity 文件不是有效的 JSON：" + filePath, exception);
        }

        if (record is null)
        {
            throw new InvalidDataException("Activity 文件没有记录内容：" + filePath);
        }

        if (!ActivityPaths.IsValidActivityId(record.ActivityId, out var error))
        {
            throw new InvalidDataException("Activity 文件缺少有效 activityId（" + error + "）：" + filePath);
        }

        Normalize(record);
        return record;
    }

    /// <summary>把反序列化后可能为 null 的集合与嵌套对象修正为空实例，避免查询路径空引用。</summary>
    private static void Normalize(ActivityRecord record)
    {
        record.Actor ??= new ActivityActor();
        record.Actor.Type ??= string.Empty;
        record.Actor.AgentId ??= string.Empty;
        record.Actor.SessionId ??= string.Empty;
        record.Source ??= string.Empty;
        record.OperationId ??= string.Empty;
        record.ProviderId ??= string.Empty;
        record.JobId ??= string.Empty;
        record.Input ??= new ActivityPayload();
        record.Output ??= new ActivityPayload();
        record.Input.PreviewJson ??= "{}";
        record.Output.PreviewJson ??= "{}";
        record.Artifacts ??= new List<ArtifactReference>();
    }

    private static bool Matches(ActivityRecord record, ActivityQuery query)
    {
        if (query.FromUtc is { } from
            && record.StartedAt < from
            && (record.FinishedAt is null || record.FinishedAt < from))
        {
            return false;
        }

        if (query.ToUtc is { } to && record.StartedAt > to)
        {
            return false;
        }

        if (!MatchesText(query.Source, record.Source)
            || !MatchesText(query.ActorType, record.Actor.Type)
            || !MatchesText(query.AgentId, record.Actor.AgentId)
            || !MatchesText(query.OperationId, record.OperationId)
            || !MatchesText(query.ProviderId, record.ProviderId))
        {
            return false;
        }

        if (query.Status is { } status && record.Status != status)
        {
            return false;
        }

        if (query.ErrorsOnly && record.Error is null)
        {
            return false;
        }

        if (query.HasArtifactsOnly && !HasArtifacts(record))
        {
            return false;
        }

        return true;
    }

    private static bool MatchesText(string? filter, string value) =>
        string.IsNullOrWhiteSpace(filter)
        || string.Equals(filter, value, StringComparison.OrdinalIgnoreCase);

    // 输入/输出大内容转存后只挂在载荷上，不在顶层 Artifacts 列表里；
    // 若不计入，HasArtifactsOnly 查询会漏掉这类 Activity。
    private static bool HasArtifacts(ActivityRecord record) =>
        record.Artifacts.Count > 0
        || record.StdoutArtifact is not null
        || record.StderrArtifact is not null
        || record.Input?.Artifact is not null
        || record.Output?.Artifact is not null;

    private static ActivitySummary ToSummary(ActivityRecord record) =>
        new()
        {
            ActivityId = record.ActivityId,
            StartedAt = record.StartedAt,
            FinishedAt = record.FinishedAt,
            Source = record.Source,
            ActorType = record.Actor.Type,
            AgentId = record.Actor.AgentId,
            OperationId = record.OperationId,
            ProviderId = record.ProviderId,
            Status = record.Status,
            DurationMilliseconds = record.FinishedAt is { } finished
                ? (long)Math.Max(0, (finished - record.StartedAt).TotalMilliseconds)
                : null,
            JobId = record.JobId,
            ErrorCode = record.Error?.Code ?? string.Empty,
            HasArtifacts = HasArtifacts(record)
        };
}
