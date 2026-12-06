using System;
using System.Threading;
using System.Threading.Tasks;

namespace BDTool.Contracts.Unity
{
    /// <summary>
    /// Unity Editor 写操作互斥租约句柄。
    /// 释放时同步或异步解除进程内信号量与跨进程文件锁。
    /// </summary>
    public interface IEditorWriteLockLease : IAsyncDisposable, IDisposable
    {
        string OperationId { get; }
        string HolderId { get; }
    }

    /// <summary>
    /// Unity Editor 写操作互斥锁：确保同一项目在同一时刻只有一个写操作驱动 Editor，
    /// 避免多 Agent 或多 bdtool-mcp 进程并发修改场景、Prefab 或资产状态产生冲突。
    /// </summary>
    public interface IEditorWriteMutex
    {
        Task<IEditorWriteLockLease?> TryAcquireAsync(
            string projectPath,
            string operationId,
            string? holderId,
            CancellationToken cancellationToken);
    }
}
