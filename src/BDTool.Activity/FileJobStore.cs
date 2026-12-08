using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Jobs;
using BDTool.Contracts.Operations;
using BDTool.Core.IO;
using BDTool.Core.Projects;
using BDTool.Core.Unity;

namespace BDTool.Activity;

/// <summary>
/// 持久化 Job 存储的本地文件实现。记录位于 &lt;project&gt;/.bdtool/state/jobs/&lt;jobId&gt;.json，
/// 使用同目录临时文件原子替换写入，并严格校验 JobId 与符号链接边界。
/// </summary>
public sealed class FileJobStore : IJobStore, IJobReconciler
{
    private const int MaxJobIdLength = 128;
    private const string DeliveryUnknownErrorCode = "DELIVERY_UNKNOWN";
    private static readonly TimeSpan DefaultStaleFallbackAge = TimeSpan.FromMinutes(10);

    private static readonly JsonSerializerOptions s_jsonOptions = CreateJsonOptions();

    private readonly string _projectPath;
    private readonly string _jobsRoot;

    public FileJobStore(string projectPath)
    {
        _projectPath = ProjectLayout.ResolveProjectRoot(projectPath);
        _jobsRoot = Path.GetFullPath(ProjectLayout.GetJobsRoot(_projectPath));
    }

    /// <summary>校验 JobId 是否仅包含安全字符（字母、数字、下划线、连字符）。</summary>
    public static bool IsValidJobId(string? jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId) || jobId.Length > MaxJobIdLength)
        {
            return false;
        }

        foreach (var ch in jobId)
        {
            var allowed = ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '-';
            if (!allowed)
            {
                return false;
            }
        }

        return true;
    }

    public async Task UpsertAsync(JobRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!IsValidJobId(record.JobId))
        {
            throw new ArgumentException($"JobId 非法：{record.JobId}", nameof(record));
        }

        var path = ResolveJobPath(record.JobId);
        EnsureParentDirectoryIsSafe(path);
        var json = JsonSerializer.Serialize(record, s_jsonOptions);
        await AtomicFile.WriteUtf8Async(path, json, overwrite: true, cancellationToken).ConfigureAwait(false);
    }

    public async Task<JobRecord?> TryGetAsync(string jobId, CancellationToken cancellationToken)
    {
        if (!IsValidJobId(jobId))
        {
            throw new ArgumentException($"JobId 非法：{jobId}", nameof(jobId));
        }

        var path = ResolveJobPath(jobId);
        if (!File.Exists(path))
        {
            return null;
        }

        EnsureFileIsNotReparsePoint(path);
        var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<JobRecord>(json, s_jsonOptions);
    }

    public Task<JobPage> QueryAsync(JobQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return Task.Run(() => QueryCore(query, cancellationToken), cancellationToken);
    }

    private JobPage QueryCore(JobQuery query, CancellationToken cancellationToken)
    {
        var offset = Math.Max(0, query.Offset);
        var limit = query.Limit <= 0
            ? JobQuery.DefaultLimit
            : Math.Min(query.Limit, JobQuery.MaxLimit);

        if (!Directory.Exists(_jobsRoot))
        {
            return new JobPage
            {
                Jobs = new List<JobRecord>(),
                Total = 0,
                Offset = offset,
                Limit = limit
            };
        }

        var rootInfo = new DirectoryInfo(_jobsRoot);
        if ((rootInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return new JobPage
            {
                Jobs = new List<JobRecord>(),
                Total = 0,
                Offset = offset,
                Limit = limit
            };
        }

        var items = new List<JobRecord>();
        foreach (var file in Directory.EnumerateFiles(_jobsRoot, "*.json", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                var json = File.ReadAllText(file);
                var record = JsonSerializer.Deserialize<JobRecord>(json, s_jsonOptions);
                if (record is null || string.IsNullOrWhiteSpace(record.JobId))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(query.OperationId)
                    && !string.Equals(record.OperationId, query.OperationId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (query.Status.HasValue && record.Status != query.Status.Value)
                {
                    continue;
                }

                if (!query.IncludeNoise && IsNoiseRecord(record))
                {
                    continue;
                }

                items.Add(record);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                // 单条损坏或并发替换中的记录不拖垮列表查询。
            }
        }

        var ordered = items
            .OrderByDescending(item => item.UpdatedAtUtc)
            .ThenByDescending(item => item.CreatedAtUtc)
            .ThenBy(item => item.JobId, StringComparer.Ordinal)
            .ToList();

        var page = ordered.Skip(offset).Take(limit).ToList();
        return new JobPage
        {
            Jobs = page,
            Total = ordered.Count,
            Offset = offset,
            Limit = limit
        };
    }

    public Task<int> ReconcileStaleJobsAsync(CancellationToken cancellationToken)
    {
        return ReconcileStaleJobsAsync(DefaultStaleFallbackAge, cancellationToken);
    }

    public async Task<int> ReconcileStaleJobsAsync(TimeSpan staleFallbackAge, CancellationToken cancellationToken)
    {
        if (staleFallbackAge < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(staleFallbackAge), "过期阈值不能为负数。");
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (!Directory.Exists(_jobsRoot))
        {
            return 0;
        }

        var rootInfo = new DirectoryInfo(_jobsRoot);
        if ((rootInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return 0;
        }

        var now = DateTimeOffset.UtcNow;
        var reconciledCount = 0;

        foreach (var file in Directory.EnumerateFiles(_jobsRoot, "*.json", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();

            JobRecord? record;
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                var json = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
                record = JsonSerializer.Deserialize<JobRecord>(json, s_jsonOptions);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                continue;
            }

            if (record is null || !IsValidJobId(record.JobId))
            {
                continue;
            }

            if (record.Reconciled || record.Status is not (OperationStatus.Queued or OperationStatus.Running))
            {
                continue;
            }

            if (!TryGetStaleReason(record, now, staleFallbackAge, out var reconcileNote))
            {
                continue;
            }

            record.Status = OperationStatus.Uncertain;
            record.CanCancel = false;
            record.CompletedAtUtc ??= now;
            record.ErrorCode = DeliveryUnknownErrorCode;
            if (string.IsNullOrWhiteSpace(record.ErrorMessage))
            {
                record.ErrorMessage = reconcileNote;
            }

            record.Reconciled = true;
            record.ReconcileNote = reconcileNote;
            record.UpdatedAtUtc = now;
            record.Revision = record.Revision < 1 ? 2 : record.Revision + 1;

            await UpsertAsync(record, cancellationToken).ConfigureAwait(false);
            reconciledCount++;
        }

        return reconciledCount;
    }

    private static bool TryGetStaleReason(
        JobRecord record,
        DateTimeOffset now,
        TimeSpan staleFallbackAge,
        out string reconcileNote)
    {
        if (record.HostProcessId is int hostPid)
        {
            if (!UnityEnvironmentService.IsProcessAlive(hostPid)
                || !UnityEnvironmentService.VerifyProcessEpoch(hostPid, record.HostProcessStartTimeUtc))
            {
                reconcileNote = $"宿主进程 (PID {hostPid}) 已退出或进程纪元不匹配，任务状态无法确认（DELIVERY_UNKNOWN）。";
                return true;
            }

            reconcileNote = string.Empty;
            return false;
        }

        if (now - record.UpdatedAtUtc >= staleFallbackAge)
        {
            reconcileNote = $"任务缺少宿主进程信息且超过 {staleFallbackAge.TotalMinutes:F1} 分钟未更新，已收敛为 uncertain（DELIVERY_UNKNOWN）。";
            return true;
        }

        reconcileNote = string.Empty;
        return false;
    }

    private string ResolveJobPath(string jobId)
    {
        var full = Path.GetFullPath(Path.Combine(_jobsRoot, jobId + ".json"));
        var prefix = _jobsRoot.EndsWith(Path.DirectorySeparatorChar)
            ? _jobsRoot
            : _jobsRoot + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"JobId 越出目录边界：{jobId}", nameof(jobId));
        }

        return full;
    }

    private void EnsureParentDirectoryIsSafe(string filePath)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (string.IsNullOrEmpty(directory))
        {
            throw new InvalidOperationException("Job 目录路径无效。");
        }

        if (Directory.Exists(directory))
        {
            var info = new DirectoryInfo(directory);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException("Job 目录不能是符号链接或联接点。");
            }
        }
    }

    private static void EnsureFileIsNotReparsePoint(string filePath)
    {
        var info = new FileInfo(filePath);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException("Job 文件不能是符号链接或联接点。");
        }
    }

    private static readonly HashSet<string> s_preExecutionErrorCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        ErrorCodes.InvalidArgument,
        ErrorCodes.PreconditionFailed,
        "LEASE_REQUIRED",
        "PERMISSION_DENIED",
        ErrorCodes.CapabilityUnsupported,
        ErrorCodes.NotFound
    };

    private static bool IsNoiseRecord(JobRecord record)
    {
        var isTerminal = record.Status is not (OperationStatus.Queued or OperationStatus.Running);
        if (!isTerminal)
        {
            return false;
        }

        if (!JobRecordingRules.IsJobBearingOperationId(record.OperationId))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(record.ErrorCode)
            && s_preExecutionErrorCodes.Contains(record.ErrorCode.Trim());
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }
}
