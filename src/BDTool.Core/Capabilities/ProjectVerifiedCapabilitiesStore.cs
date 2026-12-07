using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Core.IO;
using BDTool.Core.Workspace;

namespace BDTool.Core.Capabilities;

public sealed class VerifiedCapabilityRecord
{
    public string ProviderId { get; set; } = string.Empty;
    public string CapabilityId { get; set; } = string.Empty;
    public string OperationId { get; set; } = string.Empty;
    public string ActivityId { get; set; } = string.Empty;
    public string VerifiedAtUtc { get; set; } = string.Empty;
}

/// <summary>
/// Stage 26 运行时能力核验持久化存储（.bdtool/state/verified-capabilities.json）。
/// 记录当前项目上真实成功执行过的 Editor/Runtime 能力证据，使 capabilities.list / describe
/// 可从 unverified 自动晋升为 available。
/// </summary>
public static class ProjectVerifiedCapabilitiesStore
{
    public const string RelativeFilePath = ".bdtool/state/verified-capabilities.json";

    private static readonly JsonSerializerOptions s_jsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private sealed class VerifiedCapabilitiesDocument
    {
        public int SchemaVersion { get; set; } = 1;
        public Dictionary<string, VerifiedCapabilityRecord> Entries { get; set; } = new(StringComparer.Ordinal);
    }

    public static string BuildKey(string providerId, string capabilityId) =>
        (providerId ?? string.Empty).Trim() + ":" + (capabilityId ?? string.Empty).Trim();

    public static long GetVersionStamp(string? projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath) || !Directory.Exists(projectPath))
        {
            return 0;
        }

        try
        {
            var root = PathPolicy.NormalizeProjectRoot(projectPath);
            var filePath = PathPolicy.ResolveRelativePath(root, RelativeFilePath);
            if (!File.Exists(filePath) || PathPolicy.IsReparsePoint(filePath))
            {
                return 0;
            }

            var info = new FileInfo(filePath);
            return HashCode.Combine(info.LastWriteTimeUtc.Ticks, info.Length);
        }
        catch
        {
            return 0;
        }
    }

    public static IReadOnlyDictionary<string, VerifiedCapabilityRecord> LoadSnapshot(string? projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath) || !Directory.Exists(projectPath))
        {
            return new Dictionary<string, VerifiedCapabilityRecord>(StringComparer.Ordinal);
        }

        try
        {
            var root = PathPolicy.NormalizeProjectRoot(projectPath);
            var filePath = PathPolicy.ResolveRelativePath(root, RelativeFilePath);
            if (!File.Exists(filePath))
            {
                return new Dictionary<string, VerifiedCapabilityRecord>(StringComparer.Ordinal);
            }

            PathPolicy.EnsureNoReparsePoint(root, filePath);
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var doc = JsonSerializer.Deserialize<VerifiedCapabilitiesDocument>(stream, s_jsonOptions);
            return doc?.Entries is null
                ? new Dictionary<string, VerifiedCapabilityRecord>(StringComparer.Ordinal)
                : new Dictionary<string, VerifiedCapabilityRecord>(doc.Entries, StringComparer.Ordinal);
        }
        catch
        {
            return new Dictionary<string, VerifiedCapabilityRecord>(StringComparer.Ordinal);
        }
    }

    public static async Task TryRecordVerifiedAsync(
        string projectPath,
        string providerId,
        IEnumerable<string> capabilityIds,
        string operationId,
        string activityId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(projectPath)
            || !Directory.Exists(projectPath)
            || string.IsNullOrWhiteSpace(providerId))
        {
            return;
        }

        try
        {
            var root = PathPolicy.NormalizeProjectRoot(projectPath);
            var filePath = PathPolicy.ResolveRelativePath(root, RelativeFilePath);
            var parentDir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            PathPolicy.EnsureNoReparsePoint(root, filePath);
            using var fileLock = await KeyedFileLock.AcquireAsync(filePath, cancellationToken).ConfigureAwait(false);

            var doc = new VerifiedCapabilitiesDocument();
            if (File.Exists(filePath))
            {
                PathPolicy.EnsureNoReparsePoint(root, filePath);
                var existingJson = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
                var existing = JsonSerializer.Deserialize<VerifiedCapabilitiesDocument>(existingJson, s_jsonOptions);
                if (existing?.Entries is not null)
                {
                    doc.Entries = new Dictionary<string, VerifiedCapabilityRecord>(existing.Entries, StringComparer.Ordinal);
                }
            }

            var now = DateTimeOffset.UtcNow.ToString("O");
            var changed = false;
            foreach (var capId in capabilityIds)
            {
                if (string.IsNullOrWhiteSpace(capId))
                {
                    continue;
                }

                var key = BuildKey(providerId, capId);
                if (!doc.Entries.TryGetValue(key, out var existingEntry)
                    || !string.Equals(existingEntry.OperationId, operationId, StringComparison.Ordinal))
                {
                    doc.Entries[key] = new VerifiedCapabilityRecord
                    {
                        ProviderId = providerId.Trim(),
                        CapabilityId = capId.Trim(),
                        OperationId = operationId ?? string.Empty,
                        ActivityId = activityId ?? string.Empty,
                        VerifiedAtUtc = now
                    };
                    changed = true;
                }
            }

            if (changed)
            {
                var updatedJson = JsonSerializer.Serialize(doc, s_jsonOptions);
                await AtomicFile.WriteUtf8Async(filePath, updatedJson, overwrite: true, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch
        {
            // 能力核验记录仅用于动态晋升视图，不阻塞业务调用。
        }
    }
}
