using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using BDTool.Contracts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Unity;
using BDTool.Core.Workspace;

namespace BDTool.Core.Unity;

/// <summary>
/// 离线 C# 编译诊断服务：
/// 1. editor-log：跨平台定位并解析 Unity Editor.log 最新编译段的 C# 报错与警告；
/// 2. dotnet：当项目根目录存在 .sln 或 Assembly-CSharp*.csproj 时，以只读超限方式运行 dotnet build --no-restore 采集编译器诊断。
/// </summary>
public sealed class UnityOfflineCompileDiagnosticService : IUnityOfflineCompileDiagnosticService
{
    private const int DefaultMaxDiagnostics = 50;
    private const int MaxDiagnosticsLimit = 500;
    private const int MaxTailLines = 4000;
    private const long MaxTailReadBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan BuildTimeout = TimeSpan.FromSeconds(30);

    private static readonly Regex DiagnosticWithLocationRegex = new(
        @"^(?<file>.+?)\((?<line>\d+)(?:,(?<col>\d+)(?:,\d+,\d+)?)?\)\s*:\s*(?<severity>error|warning|错误|警告)\s+(?<code>[A-Za-z]+\d+)\s*:\s*(?<msg>.+?)(?:\s+\[[^\]]+\.csproj\])?\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex DiagnosticWithoutLocationRegex = new(
        @"^(?:(?<file>[^:]+?)\s*:\s*)?(?<severity>error|warning|错误|警告)\s+(?<code>[A-Za-z]+\d+)\s*:\s*(?<msg>.+?)(?:\s+\[[^\]]+\.csproj\])?\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex WorkerPrefixRegex = new(
        @"^\[Worker\d+\]\s+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private readonly string _dotnetExecutable;

    public UnityOfflineCompileDiagnosticService(string? dotnetExecutable = null)
    {
        _dotnetExecutable = string.IsNullOrWhiteSpace(dotnetExecutable) ? "dotnet" : dotnetExecutable.Trim();
    }

    public async Task<OperationResult<UnityCompileDiagnoseData>> DiagnoseAsync(
        UnityCompileDiagnoseRequest request,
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
            return Fail(ErrorCodes.ProjectNotFound, "项目目录不存在：" + projectRoot, projectRoot);
        }

        var mode = string.IsNullOrWhiteSpace(request.Mode)
            ? "auto"
            : request.Mode.Trim().ToLowerInvariant();
        if (mode is not ("auto" or "editor-log" or "dotnet"))
        {
            return Fail(ErrorCodes.InvalidArgument, "mode 仅支持 auto、editor-log 或 dotnet。", projectRoot);
        }

        var maxDiagnostics = request.MaxDiagnostics <= 0
            ? DefaultMaxDiagnostics
            : Math.Min(request.MaxDiagnostics, MaxDiagnosticsLimit);

        string resolvedLogPath;
        try
        {
            resolvedLogPath = ResolveEditorLogPath(request.EditorLogPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Fail(ErrorCodes.InvalidArgument, "editorLogPath 非法：" + ex.Message, projectRoot);
        }

        if (mode == "editor-log")
        {
            if (string.IsNullOrWhiteSpace(resolvedLogPath) || !File.Exists(resolvedLogPath))
            {
                return Fail(
                    ErrorCodes.PreconditionFailed,
                    "未找到 Unity Editor.log：" + (string.IsNullOrWhiteSpace(resolvedLogPath) ? "(空路径)" : resolvedLogPath),
                    projectRoot,
                    resolvedLogPath);
            }

            return await DiagnoseFromEditorLogAsync(projectRoot, resolvedLogPath, maxDiagnostics, cancellationToken)
                .ConfigureAwait(false);
        }

        if (mode == "dotnet")
        {
            var target = FindDotnetBuildTarget(projectRoot);
            if (target is null)
            {
                return Fail(
                    ErrorCodes.PreconditionFailed,
                    "项目根目录未找到 .sln 或 Assembly-CSharp*.csproj，无法执行离线 dotnet 编译诊断。",
                    projectRoot,
                    resolvedLogPath);
            }

            return await DiagnoseFromDotnetBuildAsync(projectRoot, target, maxDiagnostics, cancellationToken)
                .ConfigureAwait(false);
        }

        // auto: 优先读取 Editor.log；若缺失则回退至本地 .sln / Assembly-CSharp*.csproj。
        if (!string.IsNullOrWhiteSpace(resolvedLogPath) && File.Exists(resolvedLogPath))
        {
            return await DiagnoseFromEditorLogAsync(projectRoot, resolvedLogPath, maxDiagnostics, cancellationToken)
                .ConfigureAwait(false);
        }

        var fallbackTarget = FindDotnetBuildTarget(projectRoot);
        if (fallbackTarget is not null)
        {
            return await DiagnoseFromDotnetBuildAsync(projectRoot, fallbackTarget, maxDiagnostics, cancellationToken)
                .ConfigureAwait(false);
        }

        return new OperationResult<UnityCompileDiagnoseData>
        {
            Status = OperationStatus.Completed,
            Data = new UnityCompileDiagnoseData
            {
                ProjectPath = projectRoot,
                ModeUsed = "none",
                HasErrors = false,
                ErrorCount = 0,
                WarningCount = 0,
                EditorLogPath = resolvedLogPath,
                Summary = "未检测到 Unity Editor.log，且项目根目录不存在 .sln 或 Assembly-CSharp*.csproj。"
            }
        };
    }

    public static string ResolveDefaultEditorLogPath()
    {
        if (OperatingSystem.IsWindows())
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return string.IsNullOrWhiteSpace(localAppData)
                ? string.Empty
                : Path.Combine(localAppData, "Unity", "Editor", "Editor.log");
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(userProfile))
        {
            return string.Empty;
        }

        if (OperatingSystem.IsMacOS())
        {
            return Path.Combine(userProfile, "Library", "Logs", "Unity", "Editor.log");
        }

        return Path.Combine(userProfile, ".config", "unity3d", "Editor.log");
    }

    private static string ResolveEditorLogPath(string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            return Path.GetFullPath(overridePath.Trim());
        }

        return ResolveDefaultEditorLogPath();
    }

    private async Task<OperationResult<UnityCompileDiagnoseData>> DiagnoseFromEditorLogAsync(
        string projectRoot,
        string logPath,
        int maxDiagnostics,
        CancellationToken cancellationToken)
    {
        List<string> lines;
        try
        {
            lines = await ReadTailLinesAsync(logPath, MaxTailLines, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail(ErrorCodes.ExecutionFailed, "读取 Unity Editor.log 失败：" + ex.Message, projectRoot, logPath);
        }

        var blockStart = FindLatestCompilationBlockStart(lines);
        var diagnostics = ParseDiagnostics(lines.Skip(blockStart), projectRoot, "editor-log", maxDiagnostics, out var errorCount, out var warningCount);

        var summary = errorCount > 0
            ? $"从 Editor.log 检测到 {errorCount} 个编译错误、{warningCount} 个警告（返回 {diagnostics.Count} 条明细）。"
            : $"从 Editor.log 未检测到编译错误（警告={warningCount}）。";

        return new OperationResult<UnityCompileDiagnoseData>
        {
            Status = OperationStatus.Completed,
            Data = new UnityCompileDiagnoseData
            {
                ProjectPath = projectRoot,
                ModeUsed = "editor-log",
                HasErrors = errorCount > 0,
                ErrorCount = errorCount,
                WarningCount = warningCount,
                EditorLogPath = logPath,
                Diagnostics = diagnostics,
                Summary = summary
            }
        };
    }

    private async Task<OperationResult<UnityCompileDiagnoseData>> DiagnoseFromDotnetBuildAsync(
        string projectRoot,
        string targetPath,
        int maxDiagnostics,
        CancellationToken cancellationToken)
    {
        var targetFileName = Path.GetFileName(targetPath);
        var commandDisplay = $"dotnet build \"{targetFileName}\" --no-restore --nologo -v q";

        var startInfo = new ProcessStartInfo
        {
            FileName = _dotnetExecutable,
            WorkingDirectory = projectRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("build");
        startInfo.ArgumentList.Add(targetPath);
        startInfo.ArgumentList.Add("--no-restore");
        startInfo.ArgumentList.Add("--nologo");
        startInfo.ArgumentList.Add("-v");
        startInfo.ArgumentList.Add("q");
        startInfo.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en-US";
        startInfo.Environment["VSLANG"] = "1033";

        Process? process;
        try
        {
            process = Process.Start(startInfo);
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException or InvalidOperationException)
        {
            return Fail(ErrorCodes.PreconditionFailed, "无法启动 dotnet CLI：" + ex.Message, projectRoot, buildCommandRan: commandDisplay);
        }

        if (process is null)
        {
            return Fail(ErrorCodes.ExecutionFailed, "启动 dotnet build 进程失败。", projectRoot, buildCommandRan: commandDisplay);
        }

        using (process)
        using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeoutCts.CancelAfter(BuildTimeout);
            try
            {
                var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
                var waitTask = process.WaitForExitAsync(timeoutCts.Token);

                await Task.WhenAll(stdoutTask, stderrTask, waitTask).ConfigureAwait(false);

                var combinedLines = SplitLines(await stdoutTask.ConfigureAwait(false))
                    .Concat(SplitLines(await stderrTask.ConfigureAwait(false)));
                var diagnostics = ParseDiagnostics(combinedLines, projectRoot, "dotnet", maxDiagnostics, out var errorCount, out var warningCount);
                var exitCode = process.ExitCode;
                var hasErrors = errorCount > 0 || exitCode != 0;

                var summary = errorCount > 0
                    ? $"离线 dotnet build 检测到 {errorCount} 个编译错误、{warningCount} 个警告（退出码={exitCode}，返回 {diagnostics.Count} 条明细）。"
                    : exitCode == 0
                        ? $"离线 dotnet build 编译通过（警告={warningCount}）。"
                        : $"离线 dotnet build 退出码={exitCode}，未解析到标准 CS 诊断（警告={warningCount}）。";

                return new OperationResult<UnityCompileDiagnoseData>
                {
                    Status = OperationStatus.Completed,
                    Data = new UnityCompileDiagnoseData
                    {
                        ProjectPath = projectRoot,
                        ModeUsed = "dotnet",
                        HasErrors = hasErrors,
                        ErrorCount = errorCount,
                        WarningCount = warningCount,
                        BuildCommandRan = commandDisplay,
                        ExitCode = exitCode,
                        Diagnostics = diagnostics,
                        Summary = summary
                    }
                };
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                TryKillProcess(process);
                return Fail(
                    ErrorCodes.Timeout,
                    $"离线 dotnet build 执行超时（超过 {(int)BuildTimeout.TotalSeconds}s）。",
                    projectRoot,
                    buildCommandRan: commandDisplay);
            }
            catch (OperationCanceledException)
            {
                TryKillProcess(process);
                throw;
            }
        }
    }

    private static string? FindDotnetBuildTarget(string projectRoot)
    {
        try
        {
            var projectName = Path.GetFileName(projectRoot);
            var slnFiles = Directory.EnumerateFiles(projectRoot, "*.sln", SearchOption.TopDirectoryOnly)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (slnFiles.Count > 0)
            {
                var preferred = slnFiles.FirstOrDefault(p =>
                    string.Equals(Path.GetFileNameWithoutExtension(p), projectName, StringComparison.OrdinalIgnoreCase));
                return preferred ?? slnFiles[0];
            }

            var csprojFiles = Directory.EnumerateFiles(projectRoot, "Assembly-CSharp*.csproj", SearchOption.TopDirectoryOnly)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (csprojFiles.Count > 0)
            {
                var primary = csprojFiles.FirstOrDefault(p =>
                    string.Equals(Path.GetFileName(p), "Assembly-CSharp.csproj", StringComparison.OrdinalIgnoreCase));
                return primary ?? csprojFiles[0];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return null;
    }

    private static async Task<List<string>> ReadTailLinesAsync(
        string filePath,
        int maxLines,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 16 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        var seeked = false;
        if (stream.Length > MaxTailReadBytes)
        {
            stream.Seek(-MaxTailReadBytes, SeekOrigin.End);
            seeked = true;
        }

        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        if (seeked)
        {
            // 跳过从字节中间截断的首行残片。
            await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        }

        var queue = new Queue<string>(Math.Min(maxLines, 256));
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (queue.Count == maxLines)
            {
                queue.Dequeue();
            }

            queue.Enqueue(line);
        }

        return new List<string>(queue);
    }

    private static int FindLatestCompilationBlockStart(IReadOnlyList<string> lines)
    {
        var blockStart = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.Contains("Initialize engine version", StringComparison.Ordinal)
                || line.Contains("Refresh: detecting if any assets", StringComparison.Ordinal)
                || line.Contains("Begin MonoManager ReloadAssembly", StringComparison.Ordinal)
                || line.Contains("Recompiling all scripts", StringComparison.OrdinalIgnoreCase))
            {
                blockStart = i;
            }
        }

        return blockStart;
    }

    private static List<UnityCompileDiagnosticItem> ParseDiagnostics(
        IEnumerable<string> lines,
        string projectRoot,
        string source,
        int maxDiagnostics,
        out int errorCount,
        out int warningCount)
    {
        errorCount = 0;
        warningCount = 0;

        var items = new List<UnityCompileDiagnosticItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var rawLine in lines)
        {
            if (string.IsNullOrWhiteSpace(rawLine))
            {
                continue;
            }

            var line = rawLine.Trim();
            line = WorkerPrefixRegex.Replace(line, string.Empty);

            UnityCompileDiagnosticItem? item = null;
            try
            {
                var locMatch = DiagnosticWithLocationRegex.Match(line);
                if (locMatch.Success)
                {
                    var severity = NormalizeSeverity(locMatch.Groups["severity"].Value);
                    var code = locMatch.Groups["code"].Value.ToUpperInvariant();
                    var file = NormalizeDiagnosticFilePath(locMatch.Groups["file"].Value.Trim(), projectRoot);
                    _ = int.TryParse(locMatch.Groups["line"].Value, out var lineNumber);
                    _ = int.TryParse(locMatch.Groups["col"].Value, out var colNumber);
                    var message = locMatch.Groups["msg"].Value.Trim();

                    item = new UnityCompileDiagnosticItem
                    {
                        Severity = severity,
                        Code = code,
                        File = file,
                        Line = lineNumber,
                        Column = colNumber,
                        Message = message,
                        Source = source
                    };
                }
                else
                {
                    var noLocMatch = DiagnosticWithoutLocationRegex.Match(line);
                    if (noLocMatch.Success)
                    {
                        var severity = NormalizeSeverity(noLocMatch.Groups["severity"].Value);
                        var code = noLocMatch.Groups["code"].Value.ToUpperInvariant();
                        var file = noLocMatch.Groups["file"].Success
                            ? NormalizeDiagnosticFilePath(noLocMatch.Groups["file"].Value.Trim(), projectRoot)
                            : string.Empty;
                        var message = noLocMatch.Groups["msg"].Value.Trim();

                        item = new UnityCompileDiagnosticItem
                        {
                            Severity = severity,
                            Code = code,
                            File = file,
                            Line = 0,
                            Column = 0,
                            Message = message,
                            Source = source
                        };
                    }
                }
            }
            catch (RegexMatchTimeoutException)
            {
                continue;
            }

            if (item is null)
            {
                continue;
            }

            var dedupKey = $"{item.Severity}|{item.Code}|{item.File}|{item.Line}|{item.Column}|{item.Message}";
            if (!seen.Add(dedupKey))
            {
                continue;
            }

            if (item.Severity == "error")
            {
                errorCount++;
            }
            else
            {
                warningCount++;
            }

            if (items.Count < maxDiagnostics)
            {
                items.Add(item);
            }
        }

        return items;
    }

    private static string NormalizeSeverity(string raw) =>
        raw.Equals("error", StringComparison.OrdinalIgnoreCase) || raw == "错误"
            ? "error"
            : "warning";

    private static string NormalizeDiagnosticFilePath(string rawFile, string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(rawFile))
        {
            return string.Empty;
        }

        var trimmed = rawFile.Trim();
        try
        {
            if (Path.IsPathRooted(trimmed))
            {
                var full = Path.GetFullPath(trimmed);
                if (PathPolicy.IsWithinProjectRoot(projectRoot, full))
                {
                    return Path.GetRelativePath(projectRoot, full).Replace('\\', '/');
                }
            }
        }
        catch
        {
            // keep original path if normalization fails
        }

        return trimmed.Replace('\\', '/');
    }

    private static IEnumerable<string> SplitLines(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            yield break;
        }

        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            yield return line;
        }
    }

    private static void TryKillProcess(Process process)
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
            // ignore best-effort process cleanup errors
        }
    }

    private static OperationResult<UnityCompileDiagnoseData> Fail(
        string code,
        string message,
        string projectPath = "",
        string editorLogPath = "",
        string buildCommandRan = "")
    {
        var result = new OperationResult<UnityCompileDiagnoseData>
        {
            Status = OperationStatus.Failed,
            Data = new UnityCompileDiagnoseData
            {
                ProjectPath = projectPath,
                EditorLogPath = editorLogPath,
                BuildCommandRan = buildCommandRan,
                Summary = message
            }
        };
        result.Errors.Add(new KernelError
        {
            Code = code,
            Stage = "unity.compile.diagnose",
            Message = message,
            Retryable = false
        });
        return result;
    }
}
