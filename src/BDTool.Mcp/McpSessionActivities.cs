using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using BDTool.Activity;
using BDTool.Contracts.Activity;
using ModelContextProtocol;

namespace BDTool.Mcp;

/// <summary>每个 stdio 宿主独有的 Activity 回读登记表；不枚举历史，也不跨连接共享授权。</summary>
internal sealed class McpSessionActivities
{
    internal const string Prefix = "bdtool://activity/";
    internal const string AttachmentsSuffix = "/attachments";
    private const int ActivityIdLength = 32;
    private const int Capacity = 128;
    private readonly object _gate = new();
    private readonly Dictionary<string, Candidate> _active = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource<bool>> _sending = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private static readonly JsonSerializerOptions s_json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    /// <summary>服务端私有候选票；两条受限回调整体晋升、淘汰，不放进协议或业务信封。</summary>
    internal sealed record Candidate(
        string Id,
        Func<CancellationToken, Task<ActivityReceiptSummary>> ReadSummary,
        Func<CancellationToken, Task<ActivityAttachmentDeclarations>> ReadAttachments);

    /// <summary>回包成功后才晋升为可读票，按晋升顺序淘汰；在途槽满只放弃本次签票，不阻断回包或挤占旧票。</summary>
    internal async Task SendAsync(Candidate ticket,
        Func<Task> send, CancellationToken cancellationToken, Func<bool>? stillConnected = null)
    {
        var id = ticket.Id;
        TaskCompletionSource<bool>? sending = null;
        lock (_gate)
        {
            if (_sending.Count < Capacity && !_sending.ContainsKey(id) && !_active.ContainsKey(id))
                _sending.Add(id, sending = new(TaskCreationOptions.RunContinuationsAsynchronously));
        }

        bool sent = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await send().ConfigureAwait(false);
            // 已断开的 SDK 传输可以不写帧而正常返回；单次 stdio 连接不会重连。
            sent = !cancellationToken.IsCancellationRequested && (stillConnected?.Invoke() ?? true);
        }
        finally
        {
            if (sending is not null)
            {
                lock (_gate)
                {
                    _sending.Remove(id);
                    if (sent)
                    {
                        if (_active.Count == Capacity) _active.Remove(_order.Dequeue());
                        _active.Add(id, ticket);
                        _order.Enqueue(id);
                    }
                    sending.SetResult(sent);
                }
            }
        }
    }

    /// <summary>严格按 URI 选择投影。只对当前连接的已知在途票限时等待，不在锁内做 I/O。</summary>
    internal async Task<string> ReadAsync(string uri, CancellationToken cancellationToken)
    {
        if (!TryParseUri(uri, out var id, out var attachments)) throw Missing();
        Candidate? ticket;
        Task<bool>? pending;
        lock (_gate)
        {
            _active.TryGetValue(id, out ticket);
            pending = _sending.GetValueOrDefault(id)?.Task;
        }
        if (pending is not null)
        {
            try
            {
                if (!await pending.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false)) throw Missing();
            }
            catch (TimeoutException) { throw Missing(); }
            lock (_gate) _active.TryGetValue(id, out ticket);
        }
        // 已在锁内取得的票允许完成；淘汰后的新请求不能取得任一回调。
        if (ticket is null) throw Missing();
        try
        {
            // 两条投影各自验证原件：读取一种资源不要求另一种投影合法。
            return attachments
                ? JsonSerializer.Serialize(await ticket.ReadAttachments(cancellationToken).ConfigureAwait(false), s_json)
                : JsonSerializer.Serialize(await ticket.ReadSummary(cancellationToken).ConfigureAwait(false), s_json);
        }
        catch (OperationCanceledException) { throw; }
        catch (FileNotFoundException) { throw Missing(); }
        catch (DirectoryNotFoundException) { throw Missing(); }
        catch (Exception) { throw new McpProtocolException("资源不可用。", McpErrorCode.InternalError); }
    }

    /// <summary>只接受原始的小写 GUID N 和两个精确路径；不做 URI 解码、大小写或路径归一化。</summary>
    private static bool TryParseUri(string uri, out string id, out bool attachments)
    {
        id = string.Empty;
        attachments = false;
        var summaryLength = Prefix.Length + ActivityIdLength;
        if (uri is null || uri.Length < summaryLength || !uri.StartsWith(Prefix, StringComparison.Ordinal)) return false;

        var suffix = uri.AsSpan(summaryLength);
        if (!suffix.IsEmpty)
        {
            attachments = suffix.SequenceEqual(AttachmentsSuffix.AsSpan());
            if (!attachments) return false;
        }

        var idText = uri.AsSpan(Prefix.Length, ActivityIdLength);
        foreach (var character in idText)
        {
            if (!char.IsAsciiHexDigitLower(character)) return false;
        }

        id = idText.ToString();
        return true;
    }

    internal static McpProtocolException Missing() => new("资源不可用。", McpErrorCode.InvalidParams);
}
