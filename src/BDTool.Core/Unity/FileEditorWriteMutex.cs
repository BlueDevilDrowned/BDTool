using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Unity;
using BDTool.Core.IO;
using BDTool.Core.Workspace;

namespace BDTool.Core.Unity;

/// <summary>
/// 基于进程内 SemaphoreSlim 与跨进程独占锁文件（.bdtool/locks/editor-write.lock）的
/// Unity Editor 写操作互斥锁。
/// 锁文件使用 FileShare.None 由操作系统维护生命周期，进程异常退出或崩溃后会自动释放；
/// 同级 .bdtool/locks/editor-write.info 记录持有者元数据供诊断排查。
/// </summary>
public sealed class FileEditorWriteMutex : IEditorWriteMutex
{
    private static readonly TimeSpan DefaultAcquireTimeout = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan DefaultRetryInterval = TimeSpan.FromMilliseconds(20);

    private static readonly StringComparer s_pathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _inProcessLocks = new(s_pathComparer);
    private readonly TimeSpan _acquireTimeout;
    private readonly TimeSpan _retryInterval;

    public FileEditorWriteMutex(TimeSpan? acquireTimeout = null, TimeSpan? retryInterval = null)
    {
        var timeout = acquireTimeout ?? DefaultAcquireTimeout;
        var interval = retryInterval ?? DefaultRetryInterval;
        _acquireTimeout = timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout;
        _retryInterval = interval < TimeSpan.FromMilliseconds(5) ? TimeSpan.FromMilliseconds(5) : interval;
    }

    public async Task<IEditorWriteLockLease?> TryAcquireAsync(
        string projectPath,
        string operationId,
        string? holderId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(operationId))
        {
            throw new ArgumentException("操作标识不能为空。", nameof(operationId));
        }

        cancellationToken.ThrowIfCancellationRequested();

        var normalizedRoot = PathPolicy.NormalizeProjectRoot(projectPath);
        var effectiveOperationId = operationId.Trim();
        var effectiveHolderId = string.IsNullOrWhiteSpace(holderId)
            ? $"pid-{Environment.ProcessId}"
            : holderId.Trim();

        var semaphore = _inProcessLocks.GetOrAdd(normalizedRoot, static _ => new SemaphoreSlim(1, 1));
        var startTimestamp = Stopwatch.GetTimestamp();

        if (!await semaphore.WaitAsync(_acquireTimeout, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        FileStream? lockStream = null;
        try
        {
            var locksDir = Path.Combine(normalizedRoot, ".bdtool", "locks");
            Directory.CreateDirectory(locksDir);

            var lockPath = Path.Combine(locksDir, "editor-write.lock");
            var infoPath = Path.Combine(locksDir, "editor-write.info");

            lockStream = await TryOpenExclusiveLockAsync(lockPath, startTimestamp, cancellationToken)
                .ConfigureAwait(false);
            if (lockStream is null)
            {
                semaphore.Release();
                return null;
            }

            var metadata = new EditorWriteLockMetadata(
                effectiveOperationId,
                effectiveHolderId,
                DateTimeOffset.UtcNow,
                Environment.ProcessId);
            var json = JsonSerializer.Serialize(metadata, s_jsonOptions);
            await AtomicFile.WriteUtf8Async(infoPath, json, overwrite: true, cancellationToken)
                .ConfigureAwait(false);

            return new FileEditorWriteLockLease(
                lockStream,
                infoPath,
                semaphore,
                effectiveOperationId,
                effectiveHolderId);
        }
        catch
        {
            if (lockStream is not null)
            {
                try
                {
                    await lockStream.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                    // 清理失败不掩盖原始异常。
                }
            }

            semaphore.Release();
            throw;
        }
    }

    private async Task<FileStream?> TryOpenExclusiveLockAsync(
        string lockPath,
        long startTimestamp,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                return new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None);
            }
            catch (IOException)
            {
                var elapsed = Stopwatch.GetElapsedTime(startTimestamp);
                var remaining = _acquireTimeout - elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    return null;
                }

                var delay = remaining < _retryInterval ? remaining : _retryInterval;
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private sealed record EditorWriteLockMetadata(
        string OperationId,
        string HolderId,
        DateTimeOffset AcquiredAtUtc,
        int Pid);

    private sealed class FileEditorWriteLockLease(
        FileStream lockStream,
        string infoPath,
        SemaphoreSlim semaphore,
        string operationId,
        string holderId) : IEditorWriteLockLease
    {
        private int _disposed;

        public string OperationId { get; } = operationId;
        public string HolderId { get; } = holderId;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                TryDeleteInfoFile();
                lockStream.Dispose();
            }
            finally
            {
                semaphore.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                TryDeleteInfoFile();
                await lockStream.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                semaphore.Release();
            }
        }

        private void TryDeleteInfoFile()
        {
            try
            {
                if (File.Exists(infoPath))
                {
                    File.Delete(infoPath);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
