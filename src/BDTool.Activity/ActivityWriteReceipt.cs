using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using BDTool.Contracts;
using BDTool.Contracts.Activity;

namespace BDTool.Activity;

/// <summary>
/// 由单个 FileActivityStore 成功写入后签发的不可变凭据。只供可信宿主代码回读，
/// 不含 Activity 正文，也不代表任何 MCP 会话拥有读取权。
/// </summary>
public sealed class ActivityWriteReceipt
{
    /// <summary>受限签发与读取共用的文件大小上限。</summary>
    internal const int MaxBytes = 1024 * 1024;

    private readonly FileActivityStore _owner;
    private readonly byte[] _sha256;

    /// <summary>保存写入时的定位信息及哈希副本，不保留序列化正文或记录对象。</summary>
    internal ActivityWriteReceipt(
        FileActivityStore owner,
        string activityId,
        DateTimeOffset startedAt,
        string operationId,
        int byteLength,
        ReadOnlySpan<byte> sha256)
    {
        _owner = owner;
        ActivityId = activityId;
        StartedAt = startedAt;
        OperationId = operationId;
        ByteLength = byteLength;
        _sha256 = sha256.ToArray();
    }

    internal string ActivityId { get; }
    internal DateTimeOffset StartedAt { get; }
    internal string OperationId { get; }
    internal int ByteLength { get; }

    /// <summary>同项目路径上的另一个存储实例也不能使用这份凭据。</summary>
    internal bool BelongsTo(FileActivityStore store) => ReferenceEquals(_owner, store);

    /// <summary>比较实际读到的字节与提交前计算的哈希，不暴露凭据内部字节。</summary>
    internal bool MatchesHash(ReadOnlySpan<byte> payload)
    {
        Span<byte> actual = stackalloc byte[32];
        SHA256.HashData(payload, actual);
        return CryptographicOperations.FixedTimeEquals(actual, _sha256);
    }
}

/// <summary>从已验证的磁盘 Activity 投影的固定摘要，不含原文、路径、错误详情或附件。</summary>
public sealed class ActivityReceiptSummary
{
    private static readonly Dictionary<string, OperationStatus> s_receiptStatuses = Enum.GetValues<OperationStatus>()
        .ToDictionary(status => JsonNamingPolicy.CamelCase.ConvertName(status.ToString()), StringComparer.Ordinal);

    /// <summary>只保留受限回读契约允许公开的字段。</summary>
    private ActivityReceiptSummary(
        string activityId,
        string operationId,
        string source,
        OperationStatus status,
        int exitCode)
    {
        ActivityId = activityId;
        OperationId = operationId;
        Source = source;
        Status = status;
        ExitCode = exitCode;
    }

    public string ActivityId { get; }
    public string OperationId { get; }
    public string Source { get; }
    public OperationStatus Status { get; }
    public int ExitCode { get; }

    /// <summary>直接校验必需字段，不通过宽松历史反序列化补默认值，也不把 JSON 或字段原值带入错误。</summary>
    internal static ActivityReceiptSummary Parse(ReadOnlyMemory<byte> payload, ActivityWriteReceipt receipt)
    {
        try
        {
            using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryGetReceiptString(root, "activityId", out var activityId) || activityId != receipt.ActivityId
                || !TryGetReceiptString(root, "traceId", out var traceId) || traceId != activityId
                || !root.TryGetProperty("startedAt", out var startedAt) || startedAt.ValueKind != JsonValueKind.String
                || !startedAt.TryGetDateTimeOffset(out var timestamp) || !timestamp.EqualsExact(receipt.StartedAt)
                || !TryGetReceiptString(root, "source", out var source) || source != ActivitySources.Mcp
                || !TryGetReceiptString(root, "operationId", out var operationId) || operationId != receipt.OperationId)
            {
                throw new InvalidDataException("磁盘 Activity 的身份字段无效或与凭据不符。");
            }

            if (!TryGetReceiptString(root, "status", out var statusText)
                || !s_receiptStatuses.TryGetValue(statusText, out var status)
                || !root.TryGetProperty("exitCode", out var exitCode) || exitCode.ValueKind != JsonValueKind.Number
                || !exitCode.TryGetInt32(out var exitCodeValue))
            {
                throw new InvalidDataException("磁盘 Activity 的状态或退出码无效。");
            }

            return new ActivityReceiptSummary(activityId, operationId, source, status, exitCodeValue);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("磁盘 Activity 不是符合要求的 JSON。");
        }
    }

    /// <summary>只接受精确名称的 JSON 字符串，不进行大小写、空值或类型转换。</summary>
    private static bool TryGetReceiptString(JsonElement root, string name, out string value)
    {
        if (root.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String)
        {
            value = property.GetString()!;
            return true;
        }

        value = string.Empty;
        return false;
    }
}
