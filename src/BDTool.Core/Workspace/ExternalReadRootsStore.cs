using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Errors;
using BDTool.Core.IO;
using BDTool.Core.Projects;

namespace BDTool.Core.Workspace;

/// <summary>
/// 外部只读目录授权存储（.bdtool/state/external-read-roots.json）。
/// 用于 workspace / unity.asset.import-external 等只读外部资产导入的白名单校验，
/// 并由 Workbench 设置页同步维护。
/// </summary>
public static class ExternalReadRootsStore
{
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private sealed class ExternalReadRootsDocument
    {
        public int SchemaVersion { get; set; } = 1;
        public List<string> Roots { get; set; } = new();
    }

    public static string GetStoreFilePath(string projectPath)
    {
        var projectRoot = PathPolicy.NormalizeProjectRoot(projectPath);
        return Path.Combine(ProjectLayout.GetStateRoot(projectRoot), "state", "external-read-roots.json");
    }

    public static IReadOnlyList<string> LoadAuthorizedRoots(string projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath))
        {
            return Array.Empty<string>();
        }

        string projectRoot;
        try
        {
            projectRoot = PathPolicy.NormalizeProjectRoot(projectPath);
        }
        catch (PathPolicyException)
        {
            return Array.Empty<string>();
        }

        if (!Directory.Exists(projectRoot))
        {
            return Array.Empty<string>();
        }

        var storeFile = GetStoreFilePath(projectRoot);
        if (!File.Exists(storeFile))
        {
            return Array.Empty<string>();
        }

        try
        {
            PathPolicy.EnsureNoReparsePoint(projectRoot, storeFile);
            var json = File.ReadAllText(storeFile);
            if (string.IsNullOrWhiteSpace(json))
            {
                return Array.Empty<string>();
            }

            using var doc = JsonDocument.Parse(json);
            IEnumerable<string?> rawRoots;
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                rawRoots = doc.RootElement.EnumerateArray()
                    .Where(el => el.ValueKind == JsonValueKind.String)
                    .Select(el => el.GetString());
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("roots", out var rootsEl)
                && rootsEl.ValueKind == JsonValueKind.Array)
            {
                rawRoots = rootsEl.EnumerateArray()
                    .Where(el => el.ValueKind == JsonValueKind.String)
                    .Select(el => el.GetString());
            }
            else
            {
                return Array.Empty<string>();
            }

            return NormalizeRoots(rawRoots, throwOnInvalid: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or PathPolicyException)
        {
            return Array.Empty<string>();
        }
    }

    public static void SetAuthorizedRoots(string projectPath, IEnumerable<string> roots)
    {
        ArgumentNullException.ThrowIfNull(roots);
        Task.Run(() => SetAuthorizedRootsAsync(projectPath, roots, CancellationToken.None))
            .GetAwaiter()
            .GetResult();
    }

    public static async Task SetAuthorizedRootsAsync(
        string projectPath,
        IEnumerable<string> roots,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(roots);
        cancellationToken.ThrowIfCancellationRequested();

        var projectRoot = PathPolicy.NormalizeProjectRoot(projectPath);
        if (!Directory.Exists(projectRoot))
        {
            throw new WorkspaceException(ErrorCodes.ProjectNotFound, "项目目录不存在：" + projectRoot);
        }

        var normalized = NormalizeRoots(roots, throwOnInvalid: true);
        var storeFile = GetStoreFilePath(projectRoot);
        PathPolicy.EnsureNoReparsePoint(projectRoot, storeFile);

        using var fileLock = await KeyedFileLock.AcquireAsync(storeFile, cancellationToken).ConfigureAwait(false);
        var payload = new ExternalReadRootsDocument
        {
            SchemaVersion = 1,
            Roots = normalized
        };
        var json = JsonSerializer.Serialize(payload, s_jsonOptions);
        await AtomicFile.WriteUtf8Async(storeFile, json, overwrite: true, cancellationToken).ConfigureAwait(false);
    }

    public static bool IsPathUnderAuthorizedRoot(
        string projectPath,
        string candidatePath,
        out string? matchedRoot)
    {
        matchedRoot = null;
        if (string.IsNullOrWhiteSpace(projectPath)
            || string.IsNullOrWhiteSpace(candidatePath)
            || candidatePath.IndexOf('\0') >= 0
            || !Path.IsPathRooted(candidatePath))
        {
            return false;
        }

        string normalizedCandidate;
        try
        {
            normalizedCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidatePath.Trim()));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        var roots = LoadAuthorizedRoots(projectPath);
        foreach (var root in roots)
        {
            if (PathPolicy.IsReparsePoint(root))
            {
                continue;
            }

            if (string.Equals(normalizedCandidate, root, PathPolicy.PathComparison))
            {
                matchedRoot = root;
                return true;
            }

            var rootPrefix = root.EndsWith(Path.DirectorySeparatorChar)
                ? root
                : root + Path.DirectorySeparatorChar;
            if (!normalizedCandidate.StartsWith(rootPrefix, PathPolicy.PathComparison))
            {
                continue;
            }

            try
            {
                PathPolicy.EnsureNoReparsePoint(root, normalizedCandidate);
                matchedRoot = root;
                return true;
            }
            catch (PathPolicyException)
            {
                return false;
            }
        }

        return false;
    }

    private static List<string> NormalizeRoots(IEnumerable<string?> rawRoots, bool throwOnInvalid)
    {
        var comparer = StringComparer.FromComparison(PathPolicy.PathComparison);
        var seen = new HashSet<string>(comparer);
        var list = new List<string>();
        foreach (var raw in rawRoots)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var trimmed = raw.Trim();
            if (trimmed.IndexOf('\0') >= 0 || !Path.IsPathRooted(trimmed))
            {
                if (throwOnInvalid)
                {
                    throw new PathPolicyException(
                        PathPolicyViolation.InvalidPath,
                        "授权外部目录必须是合法绝对路径：" + trimmed);
                }

                continue;
            }

            string full;
            try
            {
                full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                if (throwOnInvalid)
                {
                    throw new PathPolicyException(
                        PathPolicyViolation.InvalidPath,
                        "授权外部目录路径无效：" + trimmed);
                }

                continue;
            }

            if (seen.Add(full))
            {
                list.Add(full);
            }
        }

        return list;
    }
}

public sealed class WorkspaceProcessExecutionRequest
{
    public string Command { get; set; } = string.Empty;
    public IReadOnlyList<string> Args { get; set; } = Array.Empty<string>();
    public string WorkingDirectory { get; set; } = string.Empty;
    public int TimeoutSeconds { get; set; } = 30;
}

public sealed class WorkspaceProcessExecutionResult
{
    public int? ExitCode { get; set; }
    public bool TimedOut { get; set; }
    public long DurationMs { get; set; }
    public string Stdout { get; set; } = string.Empty;
    public string Stderr { get; set; } = string.Empty;
}

/// <summary>
/// Core 层受控外部进程执行器：UseShellExecute=false + ArgumentList 参数化调用，
/// 避免 Operations 层直接引用 System.Diagnostics 破坏架构边界。
/// </summary>
public static class WorkspaceProcessRunner
{
    public static async Task<WorkspaceProcessExecutionResult> ExecuteAsync(
        WorkspaceProcessExecutionRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var startInfo = new ProcessStartInfo
        {
            FileName = request.Command,
            WorkingDirectory = request.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var arg in request.Args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        var sw = Stopwatch.StartNew();
        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                throw new WorkspaceException(
                    ErrorCodes.ExecutionFailed,
                    $"无法启动命令：{request.Command}");
            }
        }
        catch (Win32Exception ex)
        {
            throw new WorkspaceException(
                ErrorCodes.ExecutionFailed,
                $"启动命令 {request.Command} 失败：{ex.Message}",
                ex);
        }
        catch (InvalidOperationException ex)
        {
            throw new WorkspaceException(
                ErrorCodes.ExecutionFailed,
                $"启动命令 {request.Command} 失败：{ex.Message}",
                ex);
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(request.TimeoutSeconds, 1, 120)));

        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            timedOut = true;
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }

            throw;
        }

        string stdout;
        string stderr;
        try
        {
            stdout = await stdoutTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            stdout = string.Empty;
        }

        try
        {
            stderr = await stderrTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            stderr = string.Empty;
        }

        sw.Stop();
        return new WorkspaceProcessExecutionResult
        {
            ExitCode = timedOut ? null : process.ExitCode,
            TimedOut = timedOut,
            DurationMs = sw.ElapsedMilliseconds,
            Stdout = stdout,
            Stderr = stderr
        };
    }
}
