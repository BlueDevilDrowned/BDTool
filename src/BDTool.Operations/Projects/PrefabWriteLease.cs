using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;

namespace BDTool.Operations.Projects;

/// <summary>单个规范化 Prefab 路径的进程内独占租约；不协调其他进程。</summary>
internal sealed class PrefabWriteLease : IDisposable
{
    private static readonly ConcurrentDictionary<string, byte> s_held = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private string? _key;

    private PrefabWriteLease(string key) => _key = key;

    /// <summary>以同一个规范化文件路径覆盖真实写和预览；冲突立即返回而不排队。</summary>
    public static PrefabWriteLease? TryAcquire(string projectRoot, string assetPath)
    {
        var key = Path.Join(projectRoot, assetPath.Replace('/', Path.DirectorySeparatorChar));
        return s_held.TryAdd(key, 0) ? new PrefabWriteLease(key) : null;
    }

    /// <summary>只释放一次，避免重复 Dispose 移除后续调用已经取得的租约。</summary>
    public void Dispose()
    {
        var key = Interlocked.Exchange(ref _key, null);
        if (key is not null)
        {
            s_held.TryRemove(key, out _);
        }
    }
}
