using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Workspace;
using BDTool.Core.IO;

namespace BDTool.Core.Workspace;

/// <summary>
/// Stage 18 多 Agent 文件写租约持久化服务（.bdtool/leases/leases.json）。
/// 使用 KeyedFileLock + AtomicFile 串行读写并自动清理过期租约，检测路径前缀重叠冲突。
/// </summary>
public sealed class FileWorkspaceLeaseService : IWorkspaceLeaseService
{
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public async Task<WorkspaceLeaseData> ExecuteAsync(
        WorkspaceLeaseRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var projectRoot = PathPolicy.NormalizeProjectRoot(request.ProjectPath);
        if (!Directory.Exists(projectRoot))
        {
            throw new WorkspaceException(
                BDTool.Contracts.Errors.ErrorCodes.ProjectNotFound,
                "项目目录不存在：" + projectRoot);
        }

        var action = (request.Action ?? "list").Trim().ToLowerInvariant();
        if (action is not ("acquire" or "release" or "renew" or "list" or "check"))
        {
            throw new WorkspaceException(
                BDTool.Contracts.Errors.ErrorCodes.InvalidArgument,
                "不支持的 workspace.lease action：" + request.Action);
        }

        string? normalizedPath = null;
        if (action is "acquire" or "release" or "renew" or "check")
        {
            if (string.IsNullOrWhiteSpace(request.RelativePath))
            {
                throw new WorkspaceException(
                    BDTool.Contracts.Errors.ErrorCodes.InvalidArgument,
                    action + " 必须提供 relativePath。");
            }
            normalizedPath = PathPolicy.NormalizeRelativePath(request.RelativePath);
        }

        if (action is "acquire" or "release" or "renew" && string.IsNullOrWhiteSpace(request.HolderId))
        {
            throw new WorkspaceException(
                BDTool.Contracts.Errors.ErrorCodes.InvalidArgument,
                action + " 必须提供 holderId。");
        }

        var holderId = request.HolderId?.Trim();
        var ttlSeconds = Math.Clamp(request.TtlSeconds <= 0 ? 600 : request.TtlSeconds, 60, 86400);
        var leaseFile = Path.Combine(projectRoot, ".bdtool", "leases", "leases.json");
        PathPolicy.EnsureNoReparsePoint(projectRoot, leaseFile);

        using var fileLock = await KeyedFileLock.AcquireAsync(leaseFile, cancellationToken).ConfigureAwait(false);
        using var writerLock = !request.DryRun && action is ("acquire" or "renew" or "release")
            ? await AcquireWriterLockAsync(projectRoot, leaseFile, cancellationToken).ConfigureAwait(false) : null;
        var now = DateTimeOffset.UtcNow;
        var entries = await ReadAndPruneAsync(leaseFile, now, cancellationToken).ConfigureAwait(false);

        if (action == "list")
        {
            return new WorkspaceLeaseData
            {
                Action = "list",
                DryRun = request.DryRun,
                Leases = entries,
                Message = $"当前共有 {entries.Count} 条活跃文件写租约。"
            };
        }

        var overlapping = entries
            .Where(e => PathsOverlap(e.RelativePath, normalizedPath!))
            .ToList();

        if (action == "check")
        {
            var conflict = overlapping.FirstOrDefault(e =>
                string.IsNullOrWhiteSpace(holderId) ||
                !string.Equals(e.HolderId, holderId, StringComparison.Ordinal) || IsOtherClaim(e, request));
            return new WorkspaceLeaseData
            {
                Action = "check",
                RelativePath = normalizedPath,
                HolderId = holderId,
                DryRun = request.DryRun,
                ConflictDetected = conflict is not null,
                ActiveLease = conflict ?? overlapping.FirstOrDefault(),
                Leases = entries,
                Message = conflict is not null
                    ? $"路径 {normalizedPath} 已被 {conflict.HolderId} 租约占用（过期：{conflict.ExpiresAtUtc:O}）。"
                    : $"路径 {normalizedPath} 当前无他人写租约冲突。"
            };
        }

        if (action == "release")
        {
            var toRemove = entries.Where(e =>
                string.Equals(e.RelativePath, normalizedPath, PathPolicy.PathComparison) &&
                string.Equals(e.HolderId, holderId, StringComparison.Ordinal) && !IsOtherClaim(e, request)).ToList();
            if (toRemove.Count == 0)
            {
                return new WorkspaceLeaseData
                {
                    Action = "release",
                    RelativePath = normalizedPath,
                    HolderId = holderId,
                    DryRun = request.DryRun,
                    Released = false,
                    Leases = entries,
                    Message = $"未找到 {holderId} 持有的 {normalizedPath} 租约。"
                };
            }

            if (!request.DryRun)
            {
                entries.RemoveAll(e => toRemove.Contains(e));
                await WriteAsync(leaseFile, entries, cancellationToken).ConfigureAwait(false);
            }

            return new WorkspaceLeaseData
            {
                Action = "release",
                RelativePath = normalizedPath,
                HolderId = holderId,
                DryRun = request.DryRun,
                Released = !request.DryRun,
                Leases = entries,
                Message = request.DryRun
                    ? $"dry-run：将释放 {holderId} 对 {normalizedPath} 的租约。"
                    : $"已释放 {holderId} 对 {normalizedPath} 的租约。"
            };
        }

        // acquire 或 renew
        var foreignConflict = overlapping.FirstOrDefault(e =>
            !string.Equals(e.HolderId, holderId, StringComparison.Ordinal) || IsOtherClaim(e, request));
        if (foreignConflict is not null)
        {
            throw new WorkspaceException(
                BDTool.Contracts.Errors.ErrorCodes.PreconditionFailed,
                $"路径 {normalizedPath} 已被其他持有者锁定：{foreignConflict.HolderId}（锁定路径：{foreignConflict.RelativePath}" +
                (string.IsNullOrWhiteSpace(foreignConflict.WorktreePath) ? string.Empty : $"，worktree：{foreignConflict.WorktreePath}") +
                $"，过期时间：{foreignConflict.ExpiresAtUtc:O}）。");
        }

        var existingSelf = entries.FirstOrDefault(e =>
            string.Equals(e.RelativePath, normalizedPath, PathPolicy.PathComparison) &&
            string.Equals(e.HolderId, holderId, StringComparison.Ordinal));

        if (action == "acquire" && request.ClaimId is not null && existingSelf is not null)
            throw new WorkspaceException(BDTool.Contracts.Errors.ErrorCodes.PreconditionFailed,
                $"任务已认领写租约 {normalizedPath}，请回查原认领。");

        if (action == "renew" && existingSelf is null)
        {
            throw new WorkspaceException(
                BDTool.Contracts.Errors.ErrorCodes.NotFound,
                $"未找到 {holderId} 在 {normalizedPath} 上的活跃租约，无法续期。");
        }

        var lease = existingSelf is not null
            ? new WorkspaceLeaseEntry
            {
                LeaseId = existingSelf.LeaseId,
                ClaimId = existingSelf.ClaimId,
                RelativePath = existingSelf.RelativePath,
                HolderId = existingSelf.HolderId,
                WorktreePath = string.IsNullOrWhiteSpace(request.WorktreePath) ? existingSelf.WorktreePath : request.WorktreePath.Trim(),
                Reason = string.IsNullOrWhiteSpace(request.Reason) ? existingSelf.Reason : request.Reason.Trim(),
                AcquiredAtUtc = existingSelf.AcquiredAtUtc,
                ExpiresAtUtc = now.AddSeconds(ttlSeconds)
            }
            : new WorkspaceLeaseEntry
            {
                LeaseId = "lease-" + Guid.NewGuid().ToString("N")[..10],
                ClaimId = request.ClaimId,
                RelativePath = normalizedPath!,
                HolderId = holderId!,
                WorktreePath = string.IsNullOrWhiteSpace(request.WorktreePath) ? null : request.WorktreePath.Trim(),
                Reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim(),
                AcquiredAtUtc = now,
                ExpiresAtUtc = now.AddSeconds(ttlSeconds)
            };

        if (!request.DryRun)
        {
            if (existingSelf is not null)
            {
                entries.Remove(existingSelf);
            }
            entries.Add(lease);
            await WriteAsync(leaseFile, entries, cancellationToken).ConfigureAwait(false);
        }

        return new WorkspaceLeaseData
        {
            Action = action,
            RelativePath = normalizedPath,
            HolderId = holderId,
            DryRun = request.DryRun,
            Acquired = !request.DryRun,
            ConflictDetected = false,
            ActiveLease = lease,
            Leases = entries,
            Message = request.DryRun
                ? $"dry-run：{holderId} 可获得 {normalizedPath} 写租约（TTL={ttlSeconds}s）。"
                : $"已为 {holderId} 授出 {normalizedPath} 写租约（{lease.LeaseId}，TTL={ttlSeconds}s）。"
        };
    }

    public async Task<List<WorkspaceLeaseEntry>> ListActiveAsync(
        string projectPath,
        CancellationToken cancellationToken)
    {
        var projectRoot = PathPolicy.NormalizeProjectRoot(projectPath);
        var leaseFile = Path.Combine(projectRoot, ".bdtool", "leases", "leases.json");
        if (!File.Exists(leaseFile))
        {
            return new List<WorkspaceLeaseEntry>();
        }

        using var fileLock = await KeyedFileLock.AcquireAsync(leaseFile, cancellationToken).ConfigureAwait(false);
        return await ReadAndPruneAsync(leaseFile, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsOtherClaim(WorkspaceLeaseEntry entry, WorkspaceLeaseRequest request) =>
        request.ClaimId is not null && !string.Equals(entry.ClaimId, request.ClaimId, StringComparison.Ordinal);

    private static async Task<FileStream> AcquireWriterLockAsync(string root, string leaseFile, CancellationToken cancellationToken)
    {
        var path = leaseFile + ".lock";
        PathPolicy.EnsureNoReparsePoint(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        for (var retry = 0; ; retry++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (retry < 100) { await Task.Delay(25, cancellationToken).ConfigureAwait(false); }
        }
    }

    private static bool PathsOverlap(string a, string b)
    {
        var cmp = PathPolicy.PathComparison;
        if (string.Equals(a, b, cmp))
        {
            return true;
        }

        if (a.StartsWith(b + "/", cmp) || b.StartsWith(a + "/", cmp))
        {
            return true;
        }

        return IsMetaSiblingOf(a, b, cmp) || IsMetaSiblingOf(b, a, cmp);
    }

    private static bool IsMetaSiblingOf(string candidateMeta, string target, StringComparison cmp) =>
        target.Length > 0
        && candidateMeta.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)
        && string.Equals(candidateMeta, target + ".meta", cmp);

    private static async Task<List<WorkspaceLeaseEntry>> ReadAndPruneAsync(
        string leaseFile,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(leaseFile))
        {
            return new List<WorkspaceLeaseEntry>();
        }

        var json = await File.ReadAllTextAsync(leaseFile, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json))
        {
            return new List<WorkspaceLeaseEntry>();
        }

        var list = JsonSerializer.Deserialize<List<WorkspaceLeaseEntry>>(json, s_jsonOptions) ?? new List<WorkspaceLeaseEntry>();
        return list.Where(e => e.ExpiresAtUtc > now).OrderBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static Task WriteAsync(string leaseFile, List<WorkspaceLeaseEntry> entries, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(entries, s_jsonOptions);
        return AtomicFile.WriteUtf8Async(leaseFile, json, overwrite: true, cancellationToken);
    }
}
