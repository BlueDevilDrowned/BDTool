using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using BDTool.Activity;
using ModelContextProtocol;

namespace BDTool.Mcp;

/// <summary>每个 stdio 宿主独有的 Activity 回读登记表；不枚举历史，也不跨连接共享授权。</summary>
internal sealed class McpSessionActivities
{
    internal const string Prefix = "bdtool://activity/";
    private const int Capacity = 128;
    private readonly object _gate = new();
    private readonly Dictionary<string, Func<CancellationToken, Task<ActivityReceiptSummary>>> _active = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource<bool>> _sending = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private static readonly JsonSerializerOptions s_json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    /// <summary>服务端请求私有候选票；不放进协议、全局查询表或业务信封。</summary>
    internal sealed record Candidate(string Id, Func<CancellationToken, Task<ActivityReceiptSummary>> Read);

    /// <summary>回包成功后才晋升为可读票，按晋升顺序淘汰；在途槽满只放弃本次签票，不阻断回包或挤占旧票。</summary>
    internal async Task SendAsync(string id, Func<CancellationToken, Task<ActivityReceiptSummary>> read,
        Func<Task> send, CancellationToken cancellationToken, Func<bool>? stillConnected = null)
    {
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
                        _active.Add(id, read);
                        _order.Enqueue(id);
                    }
                    sending.SetResult(sent);
                }
            }
        }
    }

    /// <summary>读到响应的客户端可能跑在发送 continuation 前。只对已知在途票限时等待；不在锁内做 I/O。</summary>
    internal async Task<string> ReadAsync(string uri, CancellationToken cancellationToken)
    {
        if (!TryGetId(uri, out var id)) throw Missing();
        Func<CancellationToken, Task<ActivityReceiptSummary>>? read;
        Task<bool>? pending;
        lock (_gate)
        {
            _active.TryGetValue(id, out read);
            pending = _sending.GetValueOrDefault(id)?.Task;
        }
        if (pending is not null)
        {
            try
            {
                if (!await pending.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false)) throw Missing();
            }
            catch (TimeoutException) { throw Missing(); }
            lock (_gate) _active.TryGetValue(id, out read);
        }
        // 已在锁内取得的读引用允许完成；淘汰后的新请求不能再取得它。
        if (read is null) throw Missing();
        try
        {
            var summary = await read(cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Serialize(summary, s_json);
        }
        catch (OperationCanceledException) { throw; }
        catch (FileNotFoundException) { throw Missing(); }
        catch (DirectoryNotFoundException) { throw Missing(); }
        catch (Exception) { throw new McpProtocolException("资源不可用。", McpErrorCode.InternalError); }
    }

    private static bool TryGetId(string uri, out string id)
    {
        id = string.Empty;
        if (uri is null || uri.Length != Prefix.Length + 32 || !uri.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        var suffix = uri[Prefix.Length..];
        if (!Guid.TryParseExact(suffix, "N", out var guid) || !string.Equals(suffix, guid.ToString("N"), StringComparison.Ordinal)) return false;
        id = suffix;
        return true;
    }

    internal static McpProtocolException Missing() => new("资源不可用。", McpErrorCode.InvalidParams);
}
