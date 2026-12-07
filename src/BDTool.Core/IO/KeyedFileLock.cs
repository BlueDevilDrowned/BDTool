using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace BDTool.Core.IO;

/// <summary>
/// 进程内按规范化文件全路径串行互斥锁。
/// 消除 CAS 指纹校验与原子替换（Move/Delete）之间的并发竞态窗口。
/// </summary>
public static class KeyedFileLock
{
    private static readonly StringComparer s_comparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private static readonly object s_gate = new();
    private static readonly Dictionary<string, LockEntry> s_entries = new(s_comparer);

    public static async Task<IDisposable> AcquireAsync(string path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("锁定路径不能为空。", nameof(path));
        }

        var key = NormalizeKey(path);
        LockEntry entry;
        lock (s_gate)
        {
            if (!s_entries.TryGetValue(key, out entry!))
            {
                entry = new LockEntry(key);
                s_entries[key] = entry;
            }

            entry.RefCount++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new Releaser(entry);
        }
        catch
        {
            ReleaseReference(entry);
            throw;
        }
    }

    public static async Task<IDisposable> AcquireOrderedPairAsync(
        string firstPath,
        string secondPath,
        CancellationToken cancellationToken)
    {
        var k1 = NormalizeKey(firstPath);
        var k2 = NormalizeKey(secondPath);
        if (s_comparer.Equals(k1, k2))
        {
            return await AcquireAsync(k1, cancellationToken).ConfigureAwait(false);
        }

        var ordered = s_comparer.Compare(k1, k2) <= 0 ? (k1, k2) : (k2, k1);
        var firstLock = await AcquireAsync(ordered.Item1, cancellationToken).ConfigureAwait(false);
        try
        {
            var secondLock = await AcquireAsync(ordered.Item2, cancellationToken).ConfigureAwait(false);
            return new CompositeReleaser(firstLock, secondLock);
        }
        catch
        {
            firstLock.Dispose();
            throw;
        }
    }

    public static async Task<IDisposable> AcquireOrderedManyAsync(
        IEnumerable<string> paths,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var orderedKeys = paths
            .Select(NormalizeKey)
            .Distinct(s_comparer)
            .OrderBy(k => k, s_comparer)
            .ToArray();

        var acquired = new List<IDisposable>(orderedKeys.Length);
        try
        {
            foreach (var key in orderedKeys)
            {
                acquired.Add(await AcquireAsync(key, cancellationToken).ConfigureAwait(false));
            }

            return new MultiReleaser(acquired);
        }
        catch
        {
            for (var i = acquired.Count - 1; i >= 0; i--)
            {
                try { acquired[i].Dispose(); } catch { }
            }

            throw;
        }
    }

    private static string NormalizeKey(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static void ReleaseReference(LockEntry entry)
    {
        lock (s_gate)
        {
            entry.RefCount--;
            if (entry.RefCount <= 0)
            {
                s_entries.Remove(entry.Key);
                entry.Semaphore.Dispose();
            }
        }
    }

    private sealed class LockEntry(string key)
    {
        public string Key { get; } = key;
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount { get; set; }
    }

    private sealed class Releaser(LockEntry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                entry.Semaphore.Release();
                ReleaseReference(entry);
            }
        }
    }

    private sealed class CompositeReleaser(IDisposable first, IDisposable second) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try
                {
                    second.Dispose();
                }
                finally
                {
                    first.Dispose();
                }
            }
        }
    }

    private sealed class MultiReleaser(List<IDisposable> locks) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                for (var i = locks.Count - 1; i >= 0; i--)
                {
                    try { locks[i].Dispose(); } catch { }
                }
            }
        }
    }
}
