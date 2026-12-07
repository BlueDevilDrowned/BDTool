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

namespace BDTool.Activity;

/// <summary>
/// 持久化 Job 存储的本地文件实现。记录位于 &lt;project&gt;/.bdtool/state/jobs/&lt;jobId&gt;.json，
/// 使用同目录临时文件原子替换写入，并严格校验 JobId 与符号链接边界。
/// </summary>
public sealed class FileJobStore : IJobStore
{
    private const int MaxJobIdLength = 128;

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
