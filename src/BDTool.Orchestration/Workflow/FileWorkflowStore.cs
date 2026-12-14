using System.Text;
using System.Text.Json;
using BDTool.Core;
using BDTool.Core.IO;
using BDTool.Orchestration.Workbench;

namespace BDTool.Orchestration.Workflow;

/// <summary>
/// 基于 AtomicFile + KeyedFileLock 的 WorkflowRun 持久化存储。
/// </summary>
public sealed class FileWorkflowStore
{
    private readonly string _workflowsDirectory;
    private readonly Func<IReadOnlyList<string>>? _projectRootsProvider;

    public FileWorkflowStore(string storageRoot, Func<IReadOnlyList<string>>? projectRootsProvider = null)
    {
        if (string.IsNullOrWhiteSpace(storageRoot))
        {
            throw new ArgumentException("storageRoot 不能为空。", nameof(storageRoot));
        }

        var fullRoot = Path.GetFullPath(storageRoot);
        _workflowsDirectory = Path.Combine(fullRoot, "workflows");
        _projectRootsProvider = projectRootsProvider;
        Directory.CreateDirectory(_workflowsDirectory);
    }

    public string WorkflowsDirectory => _workflowsDirectory;

    public static string GetProjectWorkflowsDirectory(string projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath))
        {
            throw new ArgumentException("projectPath 不能为空。", nameof(projectPath));
        }

        return Path.Combine(Path.GetFullPath(projectPath), ".bdtool", "state", "workflows");
    }

    public static string GetProjectRunFilePath(string projectPath, string runId)
    {
        ValidateRunId(runId);
        return Path.Combine(GetProjectWorkflowsDirectory(projectPath), runId + ".json");
    }

    public static bool HasProjectWorkflowRuns(string projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath))
        {
            return false;
        }

        try
        {
            var dir = GetProjectWorkflowsDirectory(projectPath);
            return Directory.Exists(dir)
                && Directory.EnumerateFiles(dir, "*.json", SearchOption.TopDirectoryOnly).Any();
        }
        catch
        {
            return false;
        }
    }

    public static bool HasAnyWorkflowRunsForProject(string projectPath, string? storageRoot = null)
    {
        if (string.IsNullOrWhiteSpace(projectPath))
        {
            return false;
        }

        if (HasProjectWorkflowRuns(projectPath))
        {
            return true;
        }

        try
        {
            var workbenchDir = BDToolDataPaths.ResolveWorkbenchDirectory(storageRoot);
            var storageWorkflowsDir = Path.Combine(workbenchDir, "workflows");
            if (!Directory.Exists(storageWorkflowsDir))
            {
                return false;
            }

            var normalizedProject = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (var file in Directory.EnumerateFiles(storageWorkflowsDir, "*.json", SearchOption.TopDirectoryOnly))
            {
                var run = TryReadRunSync(file);
                if (run is null || string.IsNullOrWhiteSpace(run.ProjectPath))
                {
                    continue;
                }

                var runProject = Path.TrimEndingDirectorySeparator(Path.GetFullPath(run.ProjectPath));
                if (string.Equals(runProject, normalizedProject, comparison))
                {
                    return true;
                }
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    public int MirrorMissingProjectRuns() =>
        Task.Run(() => MirrorMissingProjectRunsAsync()).GetAwaiter().GetResult();

    public async Task<int> MirrorMissingProjectRunsAsync(CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(_workflowsDirectory))
        {
            return 0;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var knownRoots = new Dictionary<string, string>(comparer);
        if (_projectRootsProvider is not null)
        {
            try
            {
                foreach (var root in _projectRootsProvider())
                {
                    if (string.IsNullOrWhiteSpace(root))
                    {
                        continue;
                    }

                    try
                    {
                        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                        knownRoots.TryAdd(normalized, normalized);
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
        }

        var mirroredCount = 0;
        var files = Directory.EnumerateFiles(_workflowsDirectory, "*.json", SearchOption.TopDirectoryOnly)
            .OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .ToArray();

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(file))
            {
                continue;
            }

            WorkflowRun? run;
            try
            {
                var json = await ReadSharedTextAsync(file, cancellationToken).ConfigureAwait(false);
                run = Deserialize(file, json);
            }
            catch (Exception ex) when (ex is FileNotFoundException or IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                continue;
            }

            if (!IsSafeRunId(run.RunId) || string.IsNullOrWhiteSpace(run.ProjectPath))
            {
                continue;
            }

            string? targetProjectPath = null;
            try
            {
                var normalizedRunProject = Path.TrimEndingDirectorySeparator(Path.GetFullPath(run.ProjectPath));
                if (Directory.Exists(normalizedRunProject))
                {
                    targetProjectPath = normalizedRunProject;
                }
                else if (knownRoots.TryGetValue(normalizedRunProject, out var matchedRoot) && Directory.Exists(matchedRoot))
                {
                    targetProjectPath = matchedRoot;
                }
            }
            catch
            {
                continue;
            }

            if (targetProjectPath is null)
            {
                continue;
            }

            var mirrorPath = GetProjectRunFilePath(targetProjectPath, run.RunId);
            if (string.Equals(Path.GetFullPath(mirrorPath), Path.GetFullPath(file), comparison))
            {
                continue;
            }

            if (!await ShouldMirrorRunAsync(run, mirrorPath, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(mirrorPath)!);
            using var mirrorLock = await KeyedFileLock.AcquireAsync(mirrorPath, cancellationToken).ConfigureAwait(false);
            if (!await ShouldMirrorRunAsync(run, mirrorPath, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            await WriteLockedAsync(mirrorPath, run, cancellationToken).ConfigureAwait(false);
            mirroredCount++;
        }

        return mirroredCount;
    }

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

        var best = await GetFromDirectoryAsync(_workflowsDirectory, runId, cancellationToken).ConfigureAwait(false);
        foreach (var projectDir in EnumerateProjectWorkflowsDirectories())
        {
            var candidate = await GetFromDirectoryAsync(projectDir, runId, cancellationToken).ConfigureAwait(false);
            if (candidate is not null && (best is null || IsNewer(candidate, best)))
            {
                best = candidate;
            }
        }

        return best;
    }

    public static async Task<WorkflowRun?> GetFromDirectoryAsync(
        string workflowsDirectory,
        string runId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workflowsDirectory)
            || string.IsNullOrWhiteSpace(runId)
            || !IsSafeRunId(runId)
            || !Directory.Exists(workflowsDirectory))
        {
            return null;
        }

        var path = Path.Combine(workflowsDirectory, runId + ".json");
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
        await MirrorMissingProjectRunsAsync(cancellationToken).ConfigureAwait(false);

        var merged = new Dictionary<string, WorkflowRun>(StringComparer.Ordinal);
        foreach (var run in await ListFromDirectoryAsync(_workflowsDirectory, workspaceId, seatId, cancellationToken).ConfigureAwait(false))
        {
            merged[run.RunId] = run;
        }

        foreach (var projectDir in EnumerateProjectWorkflowsDirectories())
        {
            foreach (var run in await ListFromDirectoryAsync(projectDir, workspaceId, seatId, cancellationToken).ConfigureAwait(false))
            {
                if (!merged.TryGetValue(run.RunId, out var existing) || IsNewer(run, existing))
                {
                    merged[run.RunId] = run;
                }
            }
        }

        return merged.Values
            .OrderByDescending(r => r.UpdatedAtUtc)
            .ThenByDescending(r => r.CreatedAtUtc)
            .ToList();
    }

    public static async Task<IReadOnlyList<WorkflowRun>> ListFromDirectoryAsync(
        string workflowsDirectory,
        string? workspaceId = null,
        string? seatId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workflowsDirectory) || !Directory.Exists(workflowsDirectory))
        {
            return [];
        }

        var files = Directory.EnumerateFiles(workflowsDirectory, "*.json", SearchOption.TopDirectoryOnly)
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
        using (var fileLock = await KeyedFileLock.AcquireAsync(path, cancellationToken).ConfigureAwait(false))
        {
            await WriteLockedAsync(path, run, cancellationToken).ConfigureAwait(false);
        }

        await MirrorToProjectAsync(run, path, cancellationToken).ConfigureAwait(false);
    }

    public async Task<WorkflowRun> MutateAsync(
        string runId,
        Func<WorkflowRun, Task<WorkflowRun>> mutator,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        var path = GetRunFilePath(runId);
        WorkflowRun updated;
        using (var fileLock = await KeyedFileLock.AcquireAsync(path, cancellationToken).ConfigureAwait(false))
        {
            WorkflowRun? current = null;
            if (File.Exists(path))
            {
                var json = await ReadSharedTextAsync(path, cancellationToken).ConfigureAwait(false);
                current = Deserialize(path, json);
            }

            foreach (var projectDir in EnumerateProjectWorkflowsDirectories())
            {
                var candidate = await GetFromDirectoryAsync(projectDir, runId, cancellationToken).ConfigureAwait(false);
                if (candidate is not null && (current is null || IsNewer(candidate, current)))
                {
                    current = candidate;
                }
            }

            if (current is null)
            {
                throw new KeyNotFoundException($"工作流运行实例不存在：{runId}");
            }

            updated = await mutator(current).ConfigureAwait(false);
            await WriteLockedAsync(path, updated, cancellationToken).ConfigureAwait(false);
        }

        await MirrorToProjectAsync(updated, path, cancellationToken).ConfigureAwait(false);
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

    private IEnumerable<string> EnumerateProjectWorkflowsDirectories()
    {
        if (_projectRootsProvider is null)
        {
            yield break;
        }

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer)
        {
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(_workflowsDirectory))
        };

        IReadOnlyList<string> roots;
        try
        {
            roots = _projectRootsProvider();
        }
        catch
        {
            yield break;
        }

        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            string dir;
            try
            {
                dir = Path.TrimEndingDirectorySeparator(GetProjectWorkflowsDirectory(root));
            }
            catch
            {
                continue;
            }

            if (seen.Add(dir) && Directory.Exists(dir))
            {
                yield return dir;
            }
        }
    }

    private static async Task MirrorToProjectAsync(WorkflowRun run, string primaryPath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(run.ProjectPath) || !Directory.Exists(run.ProjectPath))
        {
            return;
        }

        var mirrorPath = GetProjectRunFilePath(run.ProjectPath, run.RunId);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(Path.GetFullPath(mirrorPath), Path.GetFullPath(primaryPath), comparison))
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(mirrorPath)!);
        using var mirrorLock = await KeyedFileLock.AcquireAsync(mirrorPath, cancellationToken).ConfigureAwait(false);
        await WriteLockedAsync(mirrorPath, run, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> ShouldMirrorRunAsync(
        WorkflowRun sourceRun,
        string mirrorPath,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(mirrorPath))
        {
            return true;
        }

        try
        {
            var json = await ReadSharedTextAsync(mirrorPath, cancellationToken).ConfigureAwait(false);
            var existing = Deserialize(mirrorPath, json);
            return IsNewer(sourceRun, existing);
        }
        catch (Exception ex) when (ex is FileNotFoundException or JsonException or InvalidDataException)
        {
            return true;
        }
    }

    private static WorkflowRun? TryReadRunSync(string path)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 16384,
                FileOptions.SequentialScan);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return Deserialize(path, reader.ReadToEnd());
        }
        catch
        {
            return null;
        }
    }

    private static bool IsNewer(WorkflowRun candidate, WorkflowRun current) =>
        candidate.UpdatedAtUtc > current.UpdatedAtUtc
        || (candidate.UpdatedAtUtc == current.UpdatedAtUtc && candidate.CreatedAtUtc > current.CreatedAtUtc);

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
