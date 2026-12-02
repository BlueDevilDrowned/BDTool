using BDTool.Activity;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Operations;

namespace BDTool.Composition;

/// <summary>
/// 单宿主、单项目的审计写入装饰器。只捕获本次分派实际提交的凭据，
/// 不提供按 ID 查询；是否向客户端签发会话读票由 MCP 宿主决定。
/// </summary>
public sealed class McpActivityCapture : IActivitySink
{
    private readonly FileActivityStore _store;
    private readonly AsyncLocal<CaptureSlot?> _current = new();

    /// <summary>由组合根绑定网关和读取回调所用的同一存储实例。</summary>
    internal McpActivityCapture(FileActivityStore store) => _store = store;

    /// <summary>
    /// 每次只分派一次；匹配记录以受限模式落盘后，才为同一原始写入凭据绑定两条回读。
    /// 回读不重分派业务、不缓存投影，每次都由存储重新验证 Activity 原件。
    /// </summary>
    public async Task<(OperationResult Result, ReceiptReaders? Readers)> CaptureAsync(
        string activityId,
        string operationId,
        Func<Task<OperationResult>> dispatch)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(activityId);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ArgumentNullException.ThrowIfNull(dispatch);

        var previous = _current.Value;
        var slot = new CaptureSlot(activityId, operationId);
        _current.Value = slot;
        OperationResult result;
        ActivityWriteReceipt? receipt;
        try
        {
            result = await dispatch().ConfigureAwait(false);
        }
        finally
        {
            // 关闭共享槽，防止继承了 ExecutionContext 的迟到工作为已经结束的调用发布凭据。
            receipt = slot.Close();
            _current.Value = previous;
        }

        return (result, receipt is not null ? CreateReaders(_store, receipt) : null);
    }

    /// <summary>
    /// 非期望记录走普通审计；匹配记录无论 Completed、Partial 还是 Failed 都只尝试一次受限写入。
    /// 写失败仍由原网关处理，成功写入后的凭据由槽发布。
    /// </summary>
    async Task IActivitySink.RecordAsync(ActivityRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        var slot = _current.Value;
        if (slot is null || !slot.TryClaim(record))
        {
            await _store.RecordAsync(record, cancellationToken).ConfigureAwait(false);
            return;
        }

        var receipt = await _store.RecordWithOptionalReceiptAsync(record, cancellationToken).ConfigureAwait(false);
        slot.Publish(receipt);
    }

    /// <summary>两种投影独立读取，但始终绑定到同一次 Activity 写入和同一存储实例。</summary>
    public sealed record ReceiptReaders(
        Func<CancellationToken, Task<ActivityReceiptSummary>> ReadSummary,
        Func<CancellationToken, Task<ActivityAttachmentDeclarations>> ReadAttachments);

    /// <summary>只闭包捕获原始凭据与存储，不捕获业务结果，也不打开附件正文。</summary>
    private static ReceiptReaders CreateReaders(FileActivityStore store, ActivityWriteReceipt receipt) => new(
        token => store.ReadReceiptAsync(receipt, token),
        token => store.ReadReceiptAttachmentsAsync(receipt, token));

    /// <summary>槽对象随异步上下文流动，子任务共享同一个认领和关闭状态。</summary>
    private sealed class CaptureSlot(string activityId, string operationId)
    {
        private readonly object _gate = new();
        private bool _claimed;
        private bool _closed;
        private ActivityWriteReceipt? _receipt;

        /// <summary>精确匹配本次 MCP 记录；重复匹配不能退回普通覆盖写。</summary>
        public bool TryClaim(ActivityRecord record)
        {
            if (!string.Equals(record.ActivityId, activityId, StringComparison.Ordinal)
                || !string.Equals(record.OperationId, operationId, StringComparison.Ordinal)
                || !string.Equals(record.Source, ActivitySources.Mcp, StringComparison.Ordinal))
            {
                return false;
            }

            lock (_gate)
            {
                if (_claimed)
                    throw new InvalidDataException("本次 MCP 调用已尝试写入匹配的 Activity，不能重复写入。");
                if (_closed)
                    return false;

                _claimed = true;
                return true;
            }
        }

        /// <summary>只允许在仍活跃的分派中发布实际提交的凭据。</summary>
        public void Publish(ActivityWriteReceipt? receipt)
        {
            lock (_gate)
            {
                if (!_closed)
                    _receipt = receipt;
            }
        }

        /// <summary>结束调用并取走凭据，避免被仍持有异步槽的后台工作保留。</summary>
        public ActivityWriteReceipt? Close()
        {
            lock (_gate)
            {
                _closed = true;
                var receipt = _receipt;
                _receipt = null;
                return receipt;
            }
        }
    }
}
