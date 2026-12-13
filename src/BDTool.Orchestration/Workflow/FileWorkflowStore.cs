using System.Text;
using System.Text.Json;
using BDTool.Core.IO;
using BDTool.Orchestration.Workbench;

namespace BDTool.Orchestration.Workflow;

/// <summary>
/// 基于 AtomicFile + KeyedFileLock 的 WorkflowRun 持久化存储。
/// </summary>
public sealed class FileWorkflowStore
{
    private readonly string _workflowsDirectory;

    public FileWorkflowStore(string storageRoot)
    {
        if (string.IsNullOrWhiteSpace(storageRoot))
        {
            throw new ArgumentException("storageRoot 不能为空。", nameof(storageRoot));
        }

        var fullRoot = Path.GetFullPath(storageRoot);
        _workflowsDirectory = Path.Combine(fullRoot, "workflows");
        Directory.CreateDirectory(_workflowsDirectory);
    }

    public string WorkflowsDirectory => _workflowsDirectory;

    public string GetRunFilePath(string runId)
    {
        ValidateRunId(runId);
        return Path.Combine(_workflowsDirectory, runId + ".json");
    }

    public async Task<WorkflowRun?> GetAsync(string runId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(runId) || !IsSafeRunId(runId))
        {
            return null;
        }

        var path = Path.Combine(_workflowsDirectory, runId + ".json");
        if (!File.Exists(path))
        {
            return null;
        }

        var json = await ReadSharedTextAsync(path, cancellationToken).ConfigureAwait(false);
        return Deserialize(path, json);
    }

    public async Task<IReadOnlyList<WorkflowRun>> ListAsync(
        string? workspaceId = null,
        string? seatId = null,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(_workflowsDirectory))
        {
            return [];
        }

        var files = Directory.EnumerateFiles(_workflowsDirectory, "*.json", SearchOption.TopDirectoryOnly)
            .OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .ToArray();

        var runs = new List<WorkflowRun>(files.Length);
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(file))
            {
                continue;
            }

            try
            {
                var json = await ReadSharedTextAsync(file, cancellationToken).ConfigureAwait(false);
                var run = Deserialize(file, json);
                if (!string.IsNullOrWhiteSpace(workspaceId)
                    && !string.Equals(run.WorkspaceId, workspaceId.Trim(), StringComparison.Ordinal))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(seatId)
                    && !string.Equals(run.SeatId, seatId.Trim(), StringComparison.Ordinal)
                    && !run.Steps.Any(s => string.Equals(s.AssignedSeatId, seatId.Trim(), StringComparison.Ordinal)))
                {
                    continue;
                }

                runs.Add(run);
            }
            catch (FileNotFoundException)
            {
            }
        }

        return runs
            .OrderByDescending(r => r.UpdatedAtUtc)
            .ThenByDescending(r => r.CreatedAtUtc)
            .ToList();
    }

    public async Task SaveAsync(WorkflowRun run, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        var path = GetRunFilePath(run.RunId);
        using var fileLock = await KeyedFileLock.AcquireAsync(path, cancellationToken).ConfigureAwait(false);
        await WriteLockedAsync(path, run, cancellationToken).ConfigureAwait(false);
    }

    public async Task<WorkflowRun> MutateAsync(
        string runId,
        Func<WorkflowRun, Task<WorkflowRun>> mutator,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        var path = GetRunFilePath(runId);
        using var fileLock = await KeyedFileLock.AcquireAsync(path, cancellationToken).ConfigureAwait(false);
        if (!File.Exists(path))
        {
            throw new KeyNotFoundException($"工作流运行实例不存在：{runId}");
        }

        var json = await ReadSharedTextAsync(path, cancellationToken).ConfigureAwait(false);
        var current = Deserialize(path, json);
        var updated = await mutator(current).ConfigureAwait(false);
        await WriteLockedAsync(path, updated, cancellationToken).ConfigureAwait(false);
        return updated;
    }

    public async Task<WorkflowRun> MutateSyncAsync(
        string runId,
        Func<WorkflowRun, WorkflowRun> mutator,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        return await MutateAsync(
            runId,
            current => Task.FromResult(mutator(current)),
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteLockedAsync(string path, WorkflowRun run, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(run, WorkbenchJson.Options);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await AtomicFile.WriteUtf8Async(path, json, overwrite: true, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (attempt < 20 && ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(20, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task<string> ReadSharedTextAsync(string path, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 16384,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < 20 && ex is IOException or UnauthorizedAccessException && ex is not FileNotFoundException)
            {
                await Task.Delay(15, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static WorkflowRun Deserialize(string path, string json)
    {
        var run = JsonSerializer.Deserialize<WorkflowRun>(json, WorkbenchJson.Options)
            ?? throw new InvalidDataException($"工作流状态文件为空：{path}");
        if (run.SchemaVersion != 1)
        {
            throw new InvalidDataException($"不支持的工作流状态版本 {run.SchemaVersion}：{path}");
        }

        return run;
    }

    private static void ValidateRunId(string runId)
    {
        if (!IsSafeRunId(runId))
        {
            throw new ArgumentException($"无效的工作流 runId：{runId}", nameof(runId));
        }
    }

    private static bool IsSafeRunId(string runId)
    {
        if (string.IsNullOrWhiteSpace(runId) || runId.Length > 128)
        {
            return false;
        }

        foreach (var ch in runId)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }
}
