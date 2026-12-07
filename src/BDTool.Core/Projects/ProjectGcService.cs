using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Core.IO;
using BDTool.Core.Workspace;

namespace BDTool.Core.Projects;

/// <summary>
/// Stage 22 项目本地 <c>.bdtool/</c> 状态维护服务：
/// 1. 清理超过保留天数的 artifacts、backups、jobs；
/// 2. 归档空转超过 1 小时的僵尸 InProgress Formation；
/// 3. 将超过大小阈值的非活跃 Agent Session 迁移归档至 <c>.bdtool/archives/agent-sessions/</c>。
/// 所有操作均严格限定在 <c>&lt;projectRoot&gt;/.bdtool/</c> 且支持 <c>DryRun</c> 无副作用预览。
/// </summary>
public sealed class ProjectGcService : IProjectGcService
{
    private static readonly TimeSpan ZombieFormationThreshold = TimeSpan.FromHours(1);
    private static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        WriteIndented = true
    };

    public async Task<OperationResult<ProjectGcData>> RunAsync(
        ProjectGcRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        string projectRoot;
        try
        {
            projectRoot = PathPolicy.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (PathPolicyException ex)
        {
            return Fail(ErrorCodes.InvalidArgument, ex.Message);
        }

        if (!Directory.Exists(projectRoot))
        {
            return Fail(ErrorCodes.ProjectNotFound, "项目目录不存在：" + projectRoot);
        }

        if (PathPolicy.IsReparsePoint(projectRoot))
        {
            return Fail(ErrorCodes.InvalidArgument, "项目根目录不能是 reparse point。");
        }

        if (request.ArtifactRetentionDays < 0
            || request.BackupRetentionDays < 0
            || request.JobRetentionDays < 0
            || request.MaxAgentSessionBytes <= 0)
        {
            return Fail(ErrorCodes.InvalidArgument, "保留天数必须 >= 0，且 maxAgentSessionBytes 必须 > 0。");
        }

        var data = new ProjectGcData
        {
            DryRun = request.DryRun
        };

        string bdtoolRoot;
        try
        {
            bdtoolRoot = PathPolicy.ResolveRelativePath(projectRoot, ".bdtool");
            PathPolicy.EnsureNoReparsePoint(projectRoot, bdtoolRoot);
        }
        catch (PathPolicyException ex)
        {
            return Fail(ErrorCodes.InvalidArgument, ex.Message);
        }

        if (!Directory.Exists(bdtoolRoot))
        {
            data.Summary = FormatSummary(data);
            return new OperationResult<ProjectGcData>
            {
                Status = OperationStatus.Completed,
                Data = data
            };
        }

        var now = DateTimeOffset.UtcNow;
        var errors = new List<KernelError>();

        // 1. 清理过期 artifacts
        var artifactsDir = PathPolicy.ResolveRelativePath(projectRoot, ".bdtool/artifacts");
        var artifactCutoff = now - TimeSpan.FromDays(request.ArtifactRetentionDays);
        CleanExpiredFiles(
            projectRoot,
            artifactsDir,
            artifactCutoff,
            request.DryRun,
            pruneEmptySubdirs: true,
            data,
            errors,
            () => data.ArtifactsRemoved++,
            cancellationToken);

        // 2. 清理过期 backups
        var backupsDir = PathPolicy.ResolveRelativePath(projectRoot, ".bdtool/backups");
        var backupCutoff = now - TimeSpan.FromDays(request.BackupRetentionDays);
        CleanExpiredFiles(
            projectRoot,
            backupsDir,
            backupCutoff,
            request.DryRun,
            pruneEmptySubdirs: true,
            data,
            errors,
            () => data.BackupsRemoved++,
            cancellationToken);

        // 3. 清理过期 jobs 与历史非异步噪音 job
        var jobsDir = PathPolicy.ResolveRelativePath(projectRoot, ".bdtool/state/jobs");
        var jobCutoff = now - TimeSpan.FromDays(request.JobRetentionDays);
        CleanExpiredFiles(
            projectRoot,
            jobsDir,
            jobCutoff,
            request.DryRun,
            pruneEmptySubdirs: false,
            data,
            errors,
            () => data.JobsRemoved++,
            cancellationToken);
        await CleanNonAsyncNoiseJobsAsync(projectRoot, jobsDir, request.DryRun, data, errors, cancellationToken)
            .ConfigureAwait(false);

        // 4. 归档空转僵尸 Formation
        if (request.ArchiveZombieFormations)
        {
            await ArchiveZombieFormationsAsync(projectRoot, now, request.DryRun, data, errors, cancellationToken)
                .ConfigureAwait(false);
        }

        // 5. 归档超大 Agent Sessions
        ArchiveOversizedAgentSessions(
            projectRoot,
            now,
            request.MaxAgentSessionBytes,
            request.DryRun,
            data,
            errors,
            cancellationToken);

        data.Summary = FormatSummary(data);

        var hasAnyMutations = data.ArtifactsRemoved > 0
            || data.BackupsRemoved > 0
            || data.JobsRemoved > 0
            || data.ZombieFormationsArchived > 0
            || data.SessionsArchived > 0;

        var result = new OperationResult<ProjectGcData>
        {
            Status = errors.Count == 0
                ? OperationStatus.Completed
                : (hasAnyMutations ? OperationStatus.Partial : OperationStatus.Failed),
            Data = data
        };
        result.Errors.AddRange(errors);
        return result;
    }

    private static void CleanExpiredFiles(
        string projectRoot,
        string rootDir,
        DateTimeOffset cutoffUtc,
        bool dryRun,
        bool pruneEmptySubdirs,
        ProjectGcData data,
        List<KernelError> errors,
        Action incrementCounter,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(rootDir) || PathPolicy.IsReparsePoint(rootDir))
        {
            return;
        }

        foreach (var file in EnumerateFilesSafely(rootDir, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lastWriteUtc = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero);
            if (lastWriteUtc >= cutoffUtc)
            {
                continue;
            }

            var length = file.Length;
            var relPath = ToRelativePosixPath(projectRoot, file.FullName);

            if (!dryRun)
            {
                try
                {
                    PathPolicy.EnsureNoReparsePoint(projectRoot, file.FullName);
                    file.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PathPolicyException)
                {
                    errors.Add(new KernelError
                    {
                        Code = ErrorCodes.ExecutionFailed,
                        Stage = "project.gc",
                        Message = $"删除过期文件失败 ({relPath})：{ex.Message}",
                        Retryable = false
                    });
                    continue;
                }
            }

            incrementCounter();
            data.BytesReclaimed += length;
            data.RemovedPaths.Add(relPath);
        }

        if (!dryRun && pruneEmptySubdirs)
        {
            PruneEmptySubdirectories(rootDir);
        }
    }

    private static async Task CleanNonAsyncNoiseJobsAsync(
        string projectRoot,
        string jobsDir,
        bool dryRun,
        ProjectGcData data,
        List<KernelError> errors,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(jobsDir) || PathPolicy.IsReparsePoint(jobsDir))
        {
            return;
        }

        var alreadyRemoved = new HashSet<string>(data.RemovedPaths, StringComparer.OrdinalIgnoreCase);
        foreach (var file in EnumerateFilesSafely(jobsDir, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.Equals(file.Extension, ".json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var relPath = ToRelativePosixPath(projectRoot, file.FullName);
            if (alreadyRemoved.Contains(relPath))
            {
                continue;
            }

            try
            {
                PathPolicy.EnsureNoReparsePoint(projectRoot, file.FullName);
                var json = await ReadSharedTextAsync(file.FullName, cancellationToken).ConfigureAwait(false);
                var node = JsonNode.Parse(json) as JsonObject;
                if (node is null)
                {
                    continue;
                }

                var operationId = node["operationId"]?.GetValue<string>() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(operationId) || BDTool.Contracts.Jobs.JobRecordingRules.IsJobBearingOperationId(operationId))
                {
                    continue;
                }

                // 仅清理已进入终态的非异步/只读噪音 Job；排队或运行中的任务绝不误删。
                var statusRaw = node["status"]?.ToString() ?? string.Empty;
                var isActive = string.Equals(statusRaw, "queued", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(statusRaw, "running", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(statusRaw, "0", StringComparison.Ordinal)
                    || string.Equals(statusRaw, "1", StringComparison.Ordinal);
                if (isActive)
                {
                    continue;
                }

                var length = file.Length;
                if (!dryRun)
                {
                    file.Delete();
                }

                data.JobsRemoved++;
                data.BytesReclaimed += length;
                data.RemovedPaths.Add(relPath);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PathPolicyException or JsonException)
            {
                errors.Add(new KernelError
                {
                    Code = ErrorCodes.ExecutionFailed,
                    Stage = "project.gc",
                    Message = $"清理历史非异步 Job 失败 ({relPath})：{ex.Message}",
                    Retryable = false
                });
            }
        }
    }

    private static async Task ArchiveZombieFormationsAsync(
        string projectRoot,
        DateTimeOffset now,
        bool dryRun,
        ProjectGcData data,
        List<KernelError> errors,
        CancellationToken cancellationToken)
    {
        var formationsDir = PathPolicy.ResolveRelativePath(projectRoot, ".bdtool/state/formations");
        if (!Directory.Exists(formationsDir) || PathPolicy.IsReparsePoint(formationsDir))
        {
            return;
        }

        string[] files;
        try
        {
            files = Directory.GetFiles(formationsDir, "*.json", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        var cutoff = now - ZombieFormationThreshold;

        foreach (var filePath in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            FileInfo info;
            try
            {
                info = new FileInfo(filePath);
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                PathPolicy.EnsureNoReparsePoint(projectRoot, filePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PathPolicyException)
            {
                continue;
            }

            try
            {
                var json = await ReadSharedTextAsync(filePath, cancellationToken).ConfigureAwait(false);
                var node = JsonNode.Parse(json) as JsonObject;
                if (node is null)
                {
                    continue;
                }

                var status = node["status"]?.GetValue<string>() ?? string.Empty;
                var isTimedOut = string.Equals(status, FormationStatuses.TimedOut, StringComparison.OrdinalIgnoreCase);
                var isInProgress = string.Equals(status, FormationStatuses.InProgress, StringComparison.OrdinalIgnoreCase);
                if (!isTimedOut && !isInProgress)
                {
                    continue;
                }

                var tasksCount = (node["tasks"] as JsonArray)?.Count ?? 0;
                var seatsCount = (node["seats"] as JsonArray)?.Count ?? 0;
                if (isInProgress && (tasksCount > 0 || seatsCount > 0))
                {
                    continue;
                }

                var fileLastWrite = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
                var effectiveUpdatedAt = fileLastWrite;
                if (TryReadTimestamp(node, "updatedAt", out var jsonUpdatedAt) && jsonUpdatedAt != default)
                {
                    if (jsonUpdatedAt < effectiveUpdatedAt)
                    {
                        effectiveUpdatedAt = jsonUpdatedAt;
                    }
                }
                else if (TryReadTimestamp(node, "createdAt", out var jsonCreatedAt)
                    && jsonCreatedAt != default
                    && jsonCreatedAt < effectiveUpdatedAt)
                {
                    effectiveUpdatedAt = jsonCreatedAt;
                }

                if (effectiveUpdatedAt >= cutoff)
                {
                    continue;
                }

                var formationId = node["id"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(formationId))
                {
                    formationId = Path.GetFileNameWithoutExtension(filePath);
                }

                if (!dryRun)
                {
                    node["status"] = FormationStatuses.Archived;
                    node["updatedAt"] = now;
                    var updatedJson = node.ToJsonString(IndentedJsonOptions);
                    await AtomicFile.WriteUtf8Async(filePath, updatedJson, overwrite: true, cancellationToken)
                        .ConfigureAwait(false);
                }

                data.ZombieFormationsArchived++;
                data.ArchivedFormationIds.Add(formationId);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                var relPath = ToRelativePosixPath(projectRoot, filePath);
                errors.Add(new KernelError
                {
                    Code = ErrorCodes.ExecutionFailed,
                    Stage = "project.gc",
                    Message = $"处理僵尸 Formation 失败 ({relPath})：{ex.Message}",
                    Retryable = false
                });
            }
        }
    }

    private static void ArchiveOversizedAgentSessions(
        string projectRoot,
        DateTimeOffset now,
        long maxAgentSessionBytes,
        bool dryRun,
        ProjectGcData data,
        List<KernelError> errors,
        CancellationToken cancellationToken)
    {
        var sessionsDir = PathPolicy.ResolveRelativePath(projectRoot, ".bdtool/state/agent-sessions");
        if (!Directory.Exists(sessionsDir) || PathPolicy.IsReparsePoint(sessionsDir))
        {
            return;
        }

        string[] files;
        try
        {
            files = Directory.GetFiles(sessionsDir, "*.json", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        var archiveDir = PathPolicy.ResolveRelativePath(projectRoot, ".bdtool/archives/agent-sessions");

        foreach (var filePath in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            FileInfo info;
            try
            {
                info = new FileInfo(filePath);
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                PathPolicy.EnsureNoReparsePoint(projectRoot, filePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PathPolicyException)
            {
                continue;
            }

            if (info.Length <= maxAgentSessionBytes)
            {
                continue;
            }

            var length = info.Length;
            var relPath = ToRelativePosixPath(projectRoot, filePath);

            if (!dryRun)
            {
                try
                {
                    PathPolicy.EnsureNoReparsePoint(projectRoot, archiveDir);
                    if (File.Exists(archiveDir) && !Directory.Exists(archiveDir))
                    {
                        throw new PathPolicyException(PathPolicyViolation.InvalidPath, "归档目录被文件占据。");
                    }

                    Directory.CreateDirectory(archiveDir);
                    PathPolicy.EnsureNoReparsePoint(projectRoot, archiveDir);

                    var destPath = ResolveUniqueArchiveDestination(archiveDir, info.Name, now);
                    PathPolicy.EnsureNoReparsePoint(projectRoot, destPath);
                    File.Move(filePath, destPath, overwrite: false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PathPolicyException)
                {
                    errors.Add(new KernelError
                    {
                        Code = ErrorCodes.ExecutionFailed,
                        Stage = "project.gc",
                        Message = $"归档超大 Agent 会话失败 ({relPath})：{ex.Message}",
                        Retryable = false
                    });
                    continue;
                }
            }

            data.SessionsArchived++;
            data.BytesReclaimed += length;
            data.RemovedPaths.Add(relPath);
        }
    }

    private static string ResolveUniqueArchiveDestination(string archiveDir, string fileName, DateTimeOffset now)
    {
        var candidate = Path.Combine(archiveDir, fileName);
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        var timestamp = now.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
        candidate = Path.Combine(archiveDir, $"{stem}.{timestamp}{ext}");
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        return Path.Combine(archiveDir, $"{stem}.{timestamp}.{Guid.NewGuid():N}{ext}");
    }

    private static bool TryReadTimestamp(JsonObject obj, string propertyName, out DateTimeOffset timestamp)
    {
        timestamp = default;
        var node = obj[propertyName];
        if (node is null)
        {
            return false;
        }

        try
        {
            var raw = node.GetValue<string>();
            return DateTimeOffset.TryParse(
                raw,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out timestamp);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            return false;
        }
    }

    private static async Task<string> ReadSharedTextAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    private static IEnumerable<FileInfo> EnumerateFilesSafely(string rootDir, CancellationToken cancellationToken)
    {
        var pending = new Stack<string>();
        pending.Push(rootDir);

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var currentDir = pending.Pop();
            if (PathPolicy.IsReparsePoint(currentDir))
            {
                continue;
            }

            string[] subDirs;
            try
            {
                subDirs = Directory.GetDirectories(currentDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var subDir in subDirs)
            {
                if (!PathPolicy.IsReparsePoint(subDir))
                {
                    pending.Push(subDir);
                }
            }

            string[] files;
            try
            {
                files = Directory.GetFiles(currentDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files)
            {
                FileInfo info;
                try
                {
                    info = new FileInfo(file);
                    if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                yield return info;
            }
        }
    }

    private static void PruneEmptySubdirectories(string rootDir)
    {
        if (!Directory.Exists(rootDir) || PathPolicy.IsReparsePoint(rootDir))
        {
            return;
        }

        string[] children;
        try
        {
            children = Directory.GetDirectories(rootDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var child in children)
        {
            if (PathPolicy.IsReparsePoint(child))
            {
                continue;
            }

            PruneEmptySubdirectories(child);
            try
            {
                if (Directory.GetFileSystemEntries(child).Length == 0)
                {
                    Directory.Delete(child, recursive: false);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static string ToRelativePosixPath(string projectRoot, string absolutePath)
    {
        return Path.GetRelativePath(projectRoot, absolutePath).Replace('\\', '/');
    }

    private static string FormatSummary(ProjectGcData data)
    {
        var prefix = data.DryRun ? "[Dry-Run] " : string.Empty;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{prefix}Artifacts={data.ArtifactsRemoved}, Backups={data.BackupsRemoved}, Jobs={data.JobsRemoved}, ZombieFormations={data.ZombieFormationsArchived}, SessionsArchived={data.SessionsArchived}, BytesReclaimed={data.BytesReclaimed}");
    }

    private static OperationResult<ProjectGcData> Fail(string code, string message)
    {
        var result = new OperationResult<ProjectGcData>
        {
            Status = OperationStatus.Failed,
            Data = new ProjectGcData { Summary = message }
        };
        result.Errors.Add(new KernelError
        {
            Code = code,
            Stage = "project.gc",
            Message = message,
            Retryable = false
        });
        return result;
    }
}
