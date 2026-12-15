using System.ComponentModel;
using System.Diagnostics;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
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
    private const int MaxUntrackedAssetScripts = 100;
    private const int MaxTailLines = 8000;
    private const long MaxTailReadBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan BuildTimeout = TimeSpan.FromSeconds(90);
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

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

            var logOnlyRes = await DiagnoseFromEditorLogAsync(projectRoot, resolvedLogPath, maxDiagnostics, cancellationToken)
                .ConfigureAwait(false);
            FinalizeResult(logOnlyRes, request.LiveCompilationFailed);
            return logOnlyRes;
        }

        if (mode == "dotnet")
        {
            var target = FindDotnetBuildTarget(projectRoot);
            if (target is null)
            {
                return Fail(
                    ErrorCodes.PreconditionFailed,
                    "项目根目录未找到 .sln 或 .csproj，无法执行离线 dotnet 编译诊断。",
                    projectRoot,
                    resolvedLogPath);
            }

            var dotnetOnlyRes = await DiagnoseFromDotnetBuildAsync(projectRoot, target, maxDiagnostics, cancellationToken)
                .ConfigureAwait(false);
            FinalizeResult(dotnetOnlyRes, request.LiveCompilationFailed);
            return dotnetOnlyRes;
        }

        // auto: 优先对齐实时 console-status / console-get；
        // 当 Editor 报告 compilationFailed=true 但 Editor.log 匹配为 0 时自动回退到 dotnet 诊断。
        var liveFailed = request.LiveCompilationFailed;
        var liveDiagnostics = request.LiveConsoleDiagnostics;

        if (liveFailed == false && (liveDiagnostics is null || liveDiagnostics.Count == 0))
        {
            var cleanRes = new OperationResult<UnityCompileDiagnoseData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityCompileDiagnoseData
                {
                    ProjectPath = projectRoot,
                    ModeUsed = "console",
                    HasErrors = false,
                    EditorCompilationFailed = false,
                    ErrorCount = 0,
                    WarningCount = 0,
                    EditorLogPath = resolvedLogPath,
                    Summary = "实时 Console 状态报告编译正常（compilationFailed=false）。"
                }
            };
            FinalizeResult(cleanRes, false);
            return cleanRes;
        }

        OperationResult<UnityCompileDiagnoseData>? logRes = null;
        var hasLogFile = !string.IsNullOrWhiteSpace(resolvedLogPath) && File.Exists(resolvedLogPath);
        if (hasLogFile)
        {
            logRes = await DiagnoseFromEditorLogAsync(projectRoot, resolvedLogPath, maxDiagnostics, cancellationToken)
                .ConfigureAwait(false);
            if (logRes.Status == OperationStatus.Completed && logRes.Data is not null && logRes.Data.ErrorCount > 0)
            {
                FinalizeResult(logRes, liveFailed);
                return logRes;
            }
        }

        // 当 liveFailed != false（true 或未知 null）且 Editor.log 未匹配到错误时，
        // 只要存在 .sln/.csproj 构建目标就总是回退到 dotnet 诊断，避免陈旧或跨项目 Editor.log 掩盖编译错误。
        var fallbackTarget = FindDotnetBuildTarget(projectRoot);
        if (fallbackTarget is not null)
        {
            var dotnetFallbackRes = await DiagnoseFromDotnetBuildAsync(projectRoot, fallbackTarget, maxDiagnostics, cancellationToken)
                .ConfigureAwait(false);
            if (dotnetFallbackRes.Status == OperationStatus.Completed && dotnetFallbackRes.Data is not null)
            {
                if (dotnetFallbackRes.Data.ErrorCount > 0)
                {
                    if (liveFailed == true)
                    {
                        dotnetFallbackRes.Data.Summary =
                            "Editor 报告 compilationFailed=true 且 Editor.log 未匹配到错误，已自动回退 dotnet 诊断："
                            + dotnetFallbackRes.Data.Summary;
                    }
                    else
                    {
                        dotnetFallbackRes.Data.Summary =
                            "Editor.log 未匹配到错误且无法确认实时编译正常，已自动回退 dotnet 诊断："
                            + dotnetFallbackRes.Data.Summary;
                    }

                    FinalizeResult(dotnetFallbackRes, liveFailed);
                    return dotnetFallbackRes;
                }

                if (liveFailed == true && liveDiagnostics is { Count: > 0 })
                {
                    var consoleRes = BuildConsoleDiagnosticsResult(projectRoot, resolvedLogPath, liveDiagnostics, maxDiagnostics);
                    FinalizeResult(consoleRes, true);
                    return consoleRes;
                }

                if (liveFailed == true)
                {
                    dotnetFallbackRes.Data.HasErrors = true;
                    dotnetFallbackRes.Data.Summary =
                        "Editor 报告 compilationFailed=true，但 Editor.log 与离线 dotnet 均未捕获到具体错误明细。";
                }

                FinalizeResult(dotnetFallbackRes, liveFailed);
                return dotnetFallbackRes;
            }

            if (liveFailed != true)
            {
                if (logRes is { Status: OperationStatus.Completed, Data: not null })
                {
                    FinalizeResult(logRes, liveFailed);
                    return logRes;
                }

                FinalizeResult(dotnetFallbackRes, liveFailed);
                return dotnetFallbackRes;
            }
        }
        else if (logRes is not null && liveFailed != true)
        {
            FinalizeResult(logRes, liveFailed);
            return logRes;
        }

        if (liveFailed == true)
        {
            if (liveDiagnostics is { Count: > 0 })
            {
                var consoleRes = BuildConsoleDiagnosticsResult(projectRoot, resolvedLogPath, liveDiagnostics, maxDiagnostics);
                FinalizeResult(consoleRes, true);
                return consoleRes;
            }

            var statusOnlyRes = new OperationResult<UnityCompileDiagnoseData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityCompileDiagnoseData
                {
                    ProjectPath = projectRoot,
                    ModeUsed = "console-status",
                    HasErrors = true,
                    EditorCompilationFailed = true,
                    ErrorCount = 0,
                    WarningCount = 0,
                    EditorLogPath = resolvedLogPath,
                    Summary = "Editor 报告 compilationFailed=true，但未找到可用的 Editor.log 错误明细或本地 .sln/.csproj。"
                }
            };
            FinalizeResult(statusOnlyRes, true);
            return statusOnlyRes;
        }

        var noneRes = new OperationResult<UnityCompileDiagnoseData>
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
        FinalizeResult(noneRes, liveFailed);
        return noneRes;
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

        var blockStart = FindLatestCompilationBlockStart(lines, projectRoot);
        var parsed = ParseDiagnosticsDetailed(lines.Skip(blockStart), projectRoot, "editor-log", maxDiagnostics);

        var summary = parsed.ErrorCount > 0
            ? $"从 Editor.log 检测到 {parsed.ErrorCount} 个编译错误、{parsed.WarningCount} 个警告（返回 {parsed.Items.Count} 条明细）。"
            : $"从 Editor.log 未检测到编译错误（警告={parsed.WarningCount}）。";

        return new OperationResult<UnityCompileDiagnoseData>
        {
            Status = OperationStatus.Completed,
            Data = new UnityCompileDiagnoseData
            {
                ProjectPath = projectRoot,
                ModeUsed = "editor-log",
                HasErrors = parsed.ErrorCount > 0,
                ErrorCount = parsed.ErrorCount,
                WarningCount = parsed.WarningCount,
                AssetsErrorCount = parsed.AssetsErrorCount,
                PackagesErrorCount = parsed.PackagesErrorCount,
                OtherErrorCount = parsed.OtherErrorCount,
                ErrorCountsByScope = CreateScopeCountMap(parsed.AssetsErrorCount, parsed.PackagesErrorCount, parsed.OtherErrorCount),
                EditorLogPath = logPath,
                Diagnostics = parsed.Items,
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
        var allTargetCsprojs = ResolveTargetCsprojs(projectRoot, targetPath);
        var untrackedInfo = DiscoverUntrackedAssetScripts(projectRoot, allTargetCsprojs);

        if (!targetPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            var single = await DiagnoseSingleDotnetTargetAsync(
                    projectRoot,
                    targetPath,
                    maxDiagnostics,
                    untrackedInfo,
                    cancellationToken)
                .ConfigureAwait(false);
            ApplyUntrackedAssetScriptsMetadata(single.Result, untrackedInfo);
            return single.Result;
        }

        var csprojTargets = allTargetCsprojs;
        if (csprojTargets.Count <= 1)
        {
            var single = await DiagnoseSingleDotnetTargetAsync(
                    projectRoot,
                    targetPath,
                    maxDiagnostics,
                    untrackedInfo,
                    cancellationToken)
                .ConfigureAwait(false);
            ApplyUntrackedAssetScriptsMetadata(single.Result, untrackedInfo);
            return single.Result;
        }

        var first = await DiagnoseSingleDotnetTargetAsync(
                projectRoot,
                csprojTargets[0],
                maxDiagnostics,
                untrackedInfo,
                cancellationToken)
            .ConfigureAwait(false);
        if (first.UsedCscFallback
            || first.Result.Status != OperationStatus.Completed
            || first.Result.Data is null)
        {
            ApplyUntrackedAssetScriptsMetadata(first.Result, untrackedInfo);
            return first.Result;
        }

        var aggregatedErrors = new List<UnityCompileDiagnosticItem>();
        var aggregatedWarnings = new List<UnityCompileDiagnosticItem>();
        var seenDiagKeys = new HashSet<string>(StringComparer.Ordinal);
        var totalErrors = 0;
        var totalWarnings = 0;
        var totalAssetsErrors = 0;
        var totalPackagesErrors = 0;
        var totalOtherErrors = 0;
        var lastNonZeroExitCode = first.Result.Data.ExitCode is > 0 or < 0 ? first.Result.Data.ExitCode : null;
        var commandsRan = new List<string>();

        void MergeOutcome(UnityCompileDiagnoseData data)
        {
            if (!string.IsNullOrWhiteSpace(data.BuildCommandRan))
            {
                commandsRan.Add(data.BuildCommandRan);
            }

            if (data.ExitCode is not null and not 0)
            {
                lastNonZeroExitCode = data.ExitCode;
            }

            var addedAssetsErrs = 0;
            var addedPackagesErrs = 0;
            var addedOtherErrs = 0;
            foreach (var item in data.Diagnostics)
            {
                var key = $"{item.Severity}|{item.Code}|{item.File}|{item.Line}|{item.Column}|{item.Message}";
                if (!seenDiagKeys.Add(key))
                {
                    continue;
                }

                if (string.Equals(item.Severity, "error", StringComparison.OrdinalIgnoreCase))
                {
                    totalErrors++;
                    var category = string.IsNullOrWhiteSpace(item.Category) ? ClassifyDiagnosticScope(item.File) : item.Category;
                    switch (category)
                    {
                        case "Assets":
                            totalAssetsErrors++;
                            addedAssetsErrs++;
                            break;
                        case "Packages":
                            totalPackagesErrors++;
                            addedPackagesErrs++;
                            break;
                        default:
                            totalOtherErrors++;
                            addedOtherErrs++;
                            break;
                    }

                    aggregatedErrors.Add(item);
                }
                else if (string.Equals(item.Severity, "warning", StringComparison.OrdinalIgnoreCase))
                {
                    totalWarnings++;
                    if (aggregatedWarnings.Count < maxDiagnostics)
                    {
                        aggregatedWarnings.Add(item);
                    }
                }
            }

            var parsedErrs = data.Diagnostics.Count(d => string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase));
            if (data.ErrorCount > parsedErrs)
            {
                totalErrors += data.ErrorCount - parsedErrs;
                var extraAssets = Math.Max(0, data.AssetsErrorCount - data.Diagnostics.Count(d => string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase) && string.Equals(d.Category, "Assets", StringComparison.OrdinalIgnoreCase)));
                var extraPackages = Math.Max(0, data.PackagesErrorCount - data.Diagnostics.Count(d => string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase) && string.Equals(d.Category, "Packages", StringComparison.OrdinalIgnoreCase)));
                var extraOther = Math.Max(0, data.OtherErrorCount - data.Diagnostics.Count(d => string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase) && !string.Equals(d.Category, "Assets", StringComparison.OrdinalIgnoreCase) && !string.Equals(d.Category, "Packages", StringComparison.OrdinalIgnoreCase)));
                totalAssetsErrors += extraAssets;
                totalPackagesErrors += extraPackages;
                totalOtherErrors += extraOther;
            }

            var parsedWarns = data.Diagnostics.Count(d => string.Equals(d.Severity, "warning", StringComparison.OrdinalIgnoreCase));
            if (data.WarningCount > parsedWarns)
            {
                totalWarnings += data.WarningCount - parsedWarns;
            }
        }

        MergeOutcome(first.Result.Data);

        for (var i = 1; i < csprojTargets.Count; i++)
        {
            var next = await DiagnoseSingleDotnetTargetAsync(
                    projectRoot,
                    csprojTargets[i],
                    maxDiagnostics,
                    untrackedInfo,
                    cancellationToken)
                .ConfigureAwait(false);
            if (next.Result.Status != OperationStatus.Completed || next.Result.Data is null)
            {
                continue;
            }

            MergeOutcome(next.Result.Data);
        }

        var aggregatedDiagnostics = AssemblePrioritizedDiagnostics(aggregatedErrors, aggregatedWarnings, maxDiagnostics);
        var exitCode = lastNonZeroExitCode ?? 0;
        var hasErrors = totalErrors > 0 || exitCode != 0;
        var summary = totalErrors > 0
            ? $"离线 dotnet build（多工程 {csprojTargets.Count} 个 .csproj）检测到 {totalErrors} 个编译错误、{totalWarnings} 个警告（退出码={exitCode}，返回 {aggregatedDiagnostics.Count} 条明细）。"
            : exitCode == 0
                ? $"离线 dotnet build（多工程 {csprojTargets.Count} 个 .csproj）编译通过（警告={totalWarnings}）。"
                : $"离线 dotnet build（多工程 {csprojTargets.Count} 个 .csproj）退出码={exitCode}，未解析到标准 CS 诊断（警告={totalWarnings}）。";

        var multiResult = new OperationResult<UnityCompileDiagnoseData>
        {
            Status = OperationStatus.Completed,
            Data = new UnityCompileDiagnoseData
            {
                ProjectPath = projectRoot,
                ModeUsed = "dotnet",
                HasErrors = hasErrors,
                ErrorCount = totalErrors,
                WarningCount = totalWarnings,
                AssetsErrorCount = totalAssetsErrors,
                PackagesErrorCount = totalPackagesErrors,
                OtherErrorCount = totalOtherErrors,
                ErrorCountsByScope = CreateScopeCountMap(totalAssetsErrors, totalPackagesErrors, totalOtherErrors),
                BuildCommandRan = string.Join(" ; ", commandsRan),
                ExitCode = exitCode,
                Diagnostics = aggregatedDiagnostics,
                Summary = summary
            }
        };
        ApplyUntrackedAssetScriptsMetadata(multiResult, untrackedInfo);
        return multiResult;
    }

    private sealed record SingleDotnetTargetOutcome(
        OperationResult<UnityCompileDiagnoseData> Result,
        bool UsedCscFallback);

    private async Task<SingleDotnetTargetOutcome> DiagnoseSingleDotnetTargetAsync(
        string projectRoot,
        string targetPath,
        int maxDiagnostics,
        UntrackedAssetScriptsInfo untrackedInfo,
        CancellationToken cancellationToken)
    {
        var targetFileName = Path.GetFileName(targetPath);
        var commandDisplay = $"dotnet build \"{targetFileName}\" --no-restore --nologo -v q";

        string? tempTargetsPath = null;
        if (untrackedInfo.MappedByCsproj.Count > 0)
        {
            tempTargetsPath = Path.Combine(
                Path.GetTempPath(),
                $"bdtool-untracked-{Guid.NewGuid():N}.targets");
            var targetsXml = BuildUntrackedTargetsXml(untrackedInfo.MappedByCsproj);
            await File.WriteAllTextAsync(tempTargetsPath, targetsXml, Encoding.UTF8, cancellationToken)
                .ConfigureAwait(false);
        }

        try
        {
            List<string> CreateBuildArguments()
            {
                var args = new List<string> { "build", targetPath, "--no-restore", "--nologo", "-v", "q" };
                if (!string.IsNullOrWhiteSpace(tempTargetsPath))
                {
                    args.Add("-p:CustomAfterMicrosoftCommonTargets=" + tempTargetsPath);
                }

                return args;
            }

            var firstRun = await RunDotnetCommandAsync(
                projectRoot,
                CreateBuildArguments(),
                cancellationToken).ConfigureAwait(false);
            if (firstRun.ErrorResult is not null)
            {
                if (firstRun.ErrorResult.Data is not null)
                {
                    firstRun.ErrorResult.Data.BuildCommandRan = commandDisplay;
                }

                return new SingleDotnetTargetOutcome(firstRun.ErrorResult, false);
            }

            var combinedText = firstRun.Stdout + "\n" + firstRun.Stderr;
            var combinedLines = SplitLines(firstRun.Stdout).Concat(SplitLines(firstRun.Stderr)).ToList();
            var parsed = ParseDiagnosticsDetailed(combinedLines, projectRoot, "dotnet", maxDiagnostics);
            var diagnostics = parsed.Items;
            var errorCount = parsed.ErrorCount;
            var warningCount = parsed.WarningCount;
            var exitCode = firstRun.ExitCode;

            // Unity 生成的 .csproj 默认缺少 Temp/obj/*/project.assets.json；
            // 注意 NETSDK1004 本身会被 ParseDiagnostics 计入 errorCount，因此只要存在 NETSDK1004 或仅有恢复类错误，就必须走 restore + csc 兜底。
            var hasOnlyRestoreOrMsbuildErrors = diagnostics.Count > 0
                && diagnostics.All(d =>
                    d.Code.StartsWith("NETSDK", StringComparison.OrdinalIgnoreCase)
                    || d.Code.StartsWith("MSB", StringComparison.OrdinalIgnoreCase)
                    || d.Code.StartsWith("NU", StringComparison.OrdinalIgnoreCase));
            var needsRestoreFallback = exitCode != 0
                && (combinedText.Contains("NETSDK1004", StringComparison.OrdinalIgnoreCase)
                    || errorCount == 0
                    || hasOnlyRestoreOrMsbuildErrors);

            if (needsRestoreFallback)
            {
                var restoreRun = await RunDotnetCommandAsync(
                    projectRoot,
                    ["restore", targetPath, "--nologo", "-v", "q", "--ignore-failed-sources"],
                    cancellationToken).ConfigureAwait(false);

                if (restoreRun.ExitCode == 0)
                {
                    var retryRun = await RunDotnetCommandAsync(
                        projectRoot,
                        CreateBuildArguments(),
                        cancellationToken).ConfigureAwait(false);
                    if (retryRun.ErrorResult is null)
                    {
                        commandDisplay = $"dotnet restore --ignore-failed-sources && dotnet build \"{targetFileName}\" --no-restore --nologo -v q";
                        exitCode = retryRun.ExitCode;
                        combinedLines = SplitLines(retryRun.Stdout).Concat(SplitLines(retryRun.Stderr)).ToList();
                        parsed = ParseDiagnosticsDetailed(combinedLines, projectRoot, "dotnet", maxDiagnostics);
                        diagnostics = parsed.Items;
                        errorCount = parsed.ErrorCount;
                        warningCount = parsed.WarningCount;
                    }
                }

                var stillNeedsCscFallback = exitCode != 0
                    && (errorCount == 0
                        || diagnostics.All(d =>
                            d.Code.StartsWith("NETSDK", StringComparison.OrdinalIgnoreCase)
                            || d.Code.StartsWith("MSB", StringComparison.OrdinalIgnoreCase)
                            || d.Code.StartsWith("NU", StringComparison.OrdinalIgnoreCase)));
                if (stillNeedsCscFallback)
                {
                    var cscFallback = await TryDiagnoseViaDirectCscAsync(
                            projectRoot,
                            targetPath,
                            maxDiagnostics,
                            untrackedInfo,
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (cscFallback is not null)
                    {
                        return new SingleDotnetTargetOutcome(cscFallback, true);
                    }
                }
            }

            var hasErrors = errorCount > 0 || exitCode != 0;
            var summary = errorCount > 0
                ? $"离线 dotnet build 检测到 {errorCount} 个编译错误、{warningCount} 个警告（退出码={exitCode}，返回 {diagnostics.Count} 条明细）。"
                : exitCode == 0
                    ? $"离线 dotnet build 编译通过（警告={warningCount}）。"
                    : $"离线 dotnet build 退出码={exitCode}，未解析到标准 CS 诊断（警告={warningCount}）。";

            return new SingleDotnetTargetOutcome(
                new OperationResult<UnityCompileDiagnoseData>
                {
                    Status = OperationStatus.Completed,
                    Data = new UnityCompileDiagnoseData
                    {
                        ProjectPath = projectRoot,
                        ModeUsed = "dotnet",
                        HasErrors = hasErrors,
                        ErrorCount = errorCount,
                        WarningCount = warningCount,
                        AssetsErrorCount = parsed.AssetsErrorCount,
                        PackagesErrorCount = parsed.PackagesErrorCount,
                        OtherErrorCount = parsed.OtherErrorCount,
                        ErrorCountsByScope = CreateScopeCountMap(parsed.AssetsErrorCount, parsed.PackagesErrorCount, parsed.OtherErrorCount),
                        BuildCommandRan = commandDisplay,
                        ExitCode = exitCode,
                        Diagnostics = diagnostics,
                        Summary = summary
                    }
                },
                false);
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(tempTargetsPath))
            {
                try
                {
                    File.Delete(tempTargetsPath);
                }
                catch
                {
                    // ignore best-effort temp targets cleanup errors
                }
            }
        }
    }

    private sealed record DotnetRunOutcome(int ExitCode, string Stdout, string Stderr, OperationResult<UnityCompileDiagnoseData>? ErrorResult);

    private async Task<DotnetRunOutcome> RunDotnetCommandAsync(
        string projectRoot,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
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
        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        startInfo.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en-US";
        startInfo.Environment["VSLANG"] = "1033";

        Process? process;
        try
        {
            process = Process.Start(startInfo);
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException or InvalidOperationException)
        {
            return new DotnetRunOutcome(-1, string.Empty, string.Empty,
                Fail(ErrorCodes.PreconditionFailed, "无法启动 dotnet CLI：" + ex.Message, projectRoot));
        }

        if (process is null)
        {
            return new DotnetRunOutcome(-1, string.Empty, string.Empty,
                Fail(ErrorCodes.ExecutionFailed, "启动 dotnet CLI 进程失败。", projectRoot));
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
                return new DotnetRunOutcome(
                    process.ExitCode,
                    await stdoutTask.ConfigureAwait(false),
                    await stderrTask.ConfigureAwait(false),
                    null);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                TryKillProcess(process);
                return new DotnetRunOutcome(-1, string.Empty, string.Empty,
                    Fail(ErrorCodes.Timeout, $"离线 dotnet build 执行超时（超过 {(int)BuildTimeout.TotalSeconds}s）。", projectRoot));
            }
            catch (OperationCanceledException)
            {
                TryKillProcess(process);
                throw;
            }
        }
    }

    private async Task<OperationResult<UnityCompileDiagnoseData>?> TryDiagnoseViaDirectCscAsync(
        string projectRoot,
        string targetPath,
        int maxDiagnostics,
        UntrackedAssetScriptsInfo untrackedInfo,
        CancellationToken cancellationToken)
    {
        var rootProjects = ResolveTargetCsprojs(projectRoot, targetPath);
        if (rootProjects.Count == 0)
        {
            return null;
        }

        var cscDllPath = FindDotnetSdkCscDll();
        if (cscDllPath is null)
        {
            return null;
        }

        var orderedProjects = new List<string>();
        var seenOrdered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rootProj in rootProjects)
        {
            foreach (var p in ResolveProjectGraph(projectRoot, rootProj))
            {
                if (seenOrdered.Add(p))
                {
                    orderedProjects.Add(p);
                }
            }
        }

        if (orderedProjects.Count == 0)
        {
            return null;
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "bdtool-csc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var builtProjectOutputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var aggregatedErrors = new List<UnityCompileDiagnosticItem>();
            var aggregatedWarnings = new List<UnityCompileDiagnosticItem>();
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            var totalErrors = 0;
            var totalWarnings = 0;
            var totalAssetsErrors = 0;
            var totalPackagesErrors = 0;
            var totalOtherErrors = 0;
            var lastExitCode = 0;
            string? lastRspName = null;

            foreach (var csprojPath in orderedProjects)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var outcome = await CompileSingleCsprojWithCscAsync(
                    projectRoot,
                    csprojPath,
                    cscDllPath,
                    tempDir,
                    builtProjectOutputs,
                    untrackedInfo,
                    maxDiagnostics,
                    cancellationToken).ConfigureAwait(false);
                if (outcome is null)
                {
                    continue;
                }

                lastRspName = outcome.RspFileName;
                if (outcome.ExitCode != 0)
                {
                    lastExitCode = outcome.ExitCode;
                }

                foreach (var item in outcome.Diagnostics)
                {
                    var key = $"{item.Severity}|{item.Code}|{item.File}|{item.Line}|{item.Column}|{item.Message}";
                    if (!seenKeys.Add(key))
                    {
                        continue;
                    }

                    if (string.Equals(item.Severity, "error", StringComparison.OrdinalIgnoreCase))
                    {
                        totalErrors++;
                        var cat = string.IsNullOrWhiteSpace(item.Category) ? ClassifyDiagnosticScope(item.File) : item.Category;
                        switch (cat)
                        {
                            case "Assets":
                                totalAssetsErrors++;
                                break;
                            case "Packages":
                                totalPackagesErrors++;
                                break;
                            default:
                                totalOtherErrors++;
                                break;
                        }

                        aggregatedErrors.Add(item);
                    }
                    else
                    {
                        totalWarnings++;
                        if (aggregatedWarnings.Count < maxDiagnostics)
                        {
                            aggregatedWarnings.Add(item);
                        }
                    }
                }

                var parsedErrs = outcome.Diagnostics.Count(d => string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase));
                if (outcome.ErrorCount > parsedErrs)
                {
                    totalErrors += outcome.ErrorCount - parsedErrs;
                    totalAssetsErrors += Math.Max(0, outcome.AssetsErrorCount - outcome.Diagnostics.Count(d => string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase) && string.Equals(d.Category, "Assets", StringComparison.OrdinalIgnoreCase)));
                    totalPackagesErrors += Math.Max(0, outcome.PackagesErrorCount - outcome.Diagnostics.Count(d => string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase) && string.Equals(d.Category, "Packages", StringComparison.OrdinalIgnoreCase)));
                    totalOtherErrors += Math.Max(0, outcome.OtherErrorCount - outcome.Diagnostics.Count(d => string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase) && !string.Equals(d.Category, "Assets", StringComparison.OrdinalIgnoreCase) && !string.Equals(d.Category, "Packages", StringComparison.OrdinalIgnoreCase)));
                }

                var parsedWarns = outcome.Diagnostics.Count(d => string.Equals(d.Severity, "warning", StringComparison.OrdinalIgnoreCase));
                if (outcome.WarningCount > parsedWarns)
                {
                    totalWarnings += outcome.WarningCount - parsedWarns;
                }
            }

            if (lastRspName is null)
            {
                return null;
            }

            if (totalErrors == 0 && lastExitCode != 0)
            {
                return null;
            }

            var aggregatedDiagnostics = AssemblePrioritizedDiagnostics(aggregatedErrors, aggregatedWarnings, maxDiagnostics);
            return new OperationResult<UnityCompileDiagnoseData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityCompileDiagnoseData
                {
                    ProjectPath = projectRoot,
                    ModeUsed = "dotnet-csc",
                    HasErrors = totalErrors > 0 || lastExitCode != 0,
                    ErrorCount = totalErrors,
                    WarningCount = totalWarnings,
                    AssetsErrorCount = totalAssetsErrors,
                    PackagesErrorCount = totalPackagesErrors,
                    OtherErrorCount = totalOtherErrors,
                    ErrorCountsByScope = CreateScopeCountMap(totalAssetsErrors, totalPackagesErrors, totalOtherErrors),
                    BuildCommandRan = $"dotnet \"{Path.GetFileName(cscDllPath)}\" @{lastRspName}",
                    ExitCode = lastExitCode,
                    Diagnostics = aggregatedDiagnostics,
                    Summary = totalErrors > 0
                        ? $"离线 csc 兜底检测到 {totalErrors} 个编译错误、{totalWarnings} 个警告（返回 {aggregatedDiagnostics.Count} 条明细）。"
                        : $"离线 csc 兜底编译通过（警告={totalWarnings}）。"
                }
            };
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed record SingleCscOutcome(
        string RspFileName,
        int ExitCode,
        int ErrorCount,
        int WarningCount,
        int AssetsErrorCount,
        int PackagesErrorCount,
        int OtherErrorCount,
        List<UnityCompileDiagnosticItem> Diagnostics);

    private async Task<SingleCscOutcome?> CompileSingleCsprojWithCscAsync(
        string projectRoot,
        string csprojPath,
        string cscDllPath,
        string tempDir,
        Dictionary<string, string> builtProjectOutputs,
        UntrackedAssetScriptsInfo untrackedInfo,
        int maxDiagnostics,
        CancellationToken cancellationToken)
    {
        XDocument csproj;
        try
        {
            csproj = XDocument.Parse(await File.ReadAllTextAsync(csprojPath, cancellationToken).ConfigureAwait(false));
        }
        catch
        {
            return null;
        }

        var csprojDir = Path.GetDirectoryName(csprojPath) ?? projectRoot;
        var compileFiles = ResolveCompileFiles(csproj, csprojDir, projectRoot);
        var normalizedCsprojPath = Path.GetFullPath(csprojPath);
        if (untrackedInfo.MappedByCsproj.TryGetValue(normalizedCsprojPath, out var injectedFiles) && injectedFiles.Count > 0)
        {
            var existingSet = new HashSet<string>(compileFiles, PathComparer);
            foreach (var injected in injectedFiles)
            {
                if (existingSet.Add(injected))
                {
                    compileFiles.Add(injected);
                }
            }

            compileFiles.Sort(PathComparer);
        }

        if (compileFiles.Count == 0)
        {
            return null;
        }

        var references = new List<string>();
        var seenFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddReference(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return;
            }

            var fileName = Path.GetFileName(path);
            if (seenFileNames.Add(fileName))
            {
                references.Add(path);
            }
        }

        foreach (var refEl in csproj.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
        {
            var inc = refEl.Attribute("Include")?.Value;
            if (string.IsNullOrWhiteSpace(inc))
            {
                continue;
            }

            var refCsproj = Path.GetFullPath(Path.Combine(csprojDir, inc.Replace('\\', Path.DirectorySeparatorChar)));
            if (builtProjectOutputs.TryGetValue(refCsproj, out var builtDll))
            {
                AddReference(builtDll);
            }
        }

        foreach (var refEl in csproj.Descendants().Where(e => e.Name.LocalName == "Reference"))
        {
            var hint = refEl.Elements().FirstOrDefault(c => c.Name.LocalName == "HintPath")?.Value;
            if (string.IsNullOrWhiteSpace(hint))
            {
                continue;
            }

            var resolved = Path.IsPathRooted(hint)
                ? hint
                : Path.GetFullPath(Path.Combine(csprojDir, hint.Replace('\\', Path.DirectorySeparatorChar)));
            AddReference(resolved);
        }

        foreach (var baseRef in FindNetStandardFallbackRefs(references))
        {
            AddReference(baseRef);
        }

        var defineConstants = csproj.Descendants()
            .Where(e => e.Name.LocalName == "DefineConstants")
            .Select(e => e.Value)
            .FirstOrDefault() ?? string.Empty;

        var allowUnsafe = csproj.Descendants()
            .Where(e => e.Name.LocalName == "AllowUnsafeBlocks")
            .Any(e => string.Equals(e.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase));

        var langVersion = csproj.Descendants()
            .Where(e => e.Name.LocalName == "LangVersion")
            .Select(e => e.Value.Trim())
            .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v) && !v.StartsWith('$'));

        var nullableMode = csproj.Descendants()
            .Where(e => e.Name.LocalName == "Nullable")
            .Select(e => e.Value.Trim().ToLowerInvariant())
            .FirstOrDefault(v => v is "enable" or "warnings" or "annotations");

        var projectFileName = Path.GetFileNameWithoutExtension(csprojPath);
        var asmName = !string.IsNullOrWhiteSpace(projectFileName)
            ? projectFileName
            : csproj.Descendants()
                .Where(e => e.Name.LocalName == "AssemblyName")
                .Select(e => e.Value.Trim())
                .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))
                ?? "Assembly-CSharp";
        var safeAsmName = string.Concat(asmName.Select(ch => char.IsLetterOrDigit(ch) || ch is '_' or '.' or '-' ? ch : '_'));
        var rspName = $"{safeAsmName}.rsp";
        var rspPath = Path.Combine(tempDir, rspName);
        var outDll = Path.Combine(tempDir, $"{safeAsmName}.dll");

        var rspLines = new List<string>
        {
            "-nologo",
            "-noconfig",
            "-nostdlib+",
            "-t:library",
            $"-out:\"{outDll}\""
        };
        if (allowUnsafe)
        {
            rspLines.Add("-unsafe+");
        }

        if (!string.IsNullOrWhiteSpace(langVersion))
        {
            rspLines.Add($"-langversion:{langVersion}");
        }

        if (!string.IsNullOrWhiteSpace(nullableMode))
        {
            rspLines.Add("-nullable+");
        }

        foreach (var def in defineConstants.Split([';', ',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!def.StartsWith('$'))
            {
                rspLines.Add($"-define:{def}");
            }
        }

        foreach (var r in references)
        {
            rspLines.Add($"-r:\"{r}\"");
        }

        foreach (var f in compileFiles)
        {
            rspLines.Add($"\"{f}\"");
        }

        await File.WriteAllLinesAsync(rspPath, rspLines, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        var cscRun = await RunDotnetCommandAsync(
            projectRoot,
            [cscDllPath, $"@{rspPath}"],
            cancellationToken).ConfigureAwait(false);
        if (cscRun.ErrorResult is not null)
        {
            return null;
        }

        if (cscRun.ExitCode == 0 && File.Exists(outDll))
        {
            builtProjectOutputs[Path.GetFullPath(csprojPath)] = outDll;
        }

        var cscLines = SplitLines(cscRun.Stdout).Concat(SplitLines(cscRun.Stderr));
        var parsed = ParseDiagnosticsDetailed(cscLines, projectRoot, "csc-fallback", maxDiagnostics);
        return new SingleCscOutcome(
            rspName,
            cscRun.ExitCode,
            parsed.ErrorCount,
            parsed.WarningCount,
            parsed.AssetsErrorCount,
            parsed.PackagesErrorCount,
            parsed.OtherErrorCount,
            parsed.Items);
    }

    private static List<string> ResolveProjectGraph(string projectRoot, string rootCsproj)
    {
        var ordered = new List<string>();
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Visit(string csprojPath)
        {
            var full = Path.GetFullPath(csprojPath);
            if (visited.Contains(full) || visiting.Contains(full) || !File.Exists(full))
            {
                return;
            }

            visiting.Add(full);
            try
            {
                var doc = XDocument.Load(full);
                var dir = Path.GetDirectoryName(full) ?? projectRoot;
                foreach (var refEl in doc.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
                {
                    var inc = refEl.Attribute("Include")?.Value;
                    if (string.IsNullOrWhiteSpace(inc))
                    {
                        continue;
                    }

                    var target = Path.GetFullPath(Path.Combine(dir, inc.Replace('\\', Path.DirectorySeparatorChar)));
                    Visit(target);
                }
            }
            catch
            {
            }

            visiting.Remove(full);
            visited.Add(full);
            ordered.Add(full);
        }

        Visit(rootCsproj);
        return ordered;
    }

    private static List<string> ResolveCompileFiles(XDocument csproj, string csprojDir, string projectRoot)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var explicitIncludes = csproj.Descendants()
            .Where(e => e.Name.LocalName == "Compile")
            .Select(e => e.Attribute("Include")?.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .ToList();

        foreach (var raw in explicitIncludes)
        {
            var spec = raw!.Replace('\\', Path.DirectorySeparatorChar);
            if (spec.Contains('*') || spec.Contains('?'))
            {
                foreach (var matched in ExpandSimpleWildcard(csprojDir, spec))
                {
                    files.Add(matched);
                }
            }
            else
            {
                var abs = Path.GetFullPath(Path.Combine(csprojDir, spec));
                if (!File.Exists(abs) && !string.Equals(csprojDir, projectRoot, StringComparison.OrdinalIgnoreCase))
                {
                    abs = Path.GetFullPath(Path.Combine(projectRoot, spec));
                }

                if (File.Exists(abs))
                {
                    files.Add(abs);
                }
            }
        }

        var isSdkStyle = csproj.Root?.Attribute("Sdk") is not null;
        var enableDefaultItems = !csproj.Descendants()
            .Where(e => e.Name.LocalName == "EnableDefaultCompileItems")
            .Any(e => string.Equals(e.Value.Trim(), "false", StringComparison.OrdinalIgnoreCase));

        if (explicitIncludes.Count == 0 && isSdkStyle && enableDefaultItems && Directory.Exists(csprojDir))
        {
            foreach (var cs in Directory.EnumerateFiles(csprojDir, "*.cs", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(csprojDir, cs);
                if (!rel.StartsWith("obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    && !rel.StartsWith("bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    files.Add(Path.GetFullPath(cs));
                }
            }
        }

        foreach (var rem in csproj.Descendants()
                     .Where(e => e.Name.LocalName == "Compile")
                     .Select(e => e.Attribute("Remove")?.Value)
                     .Where(v => !string.IsNullOrWhiteSpace(v)))
        {
            var abs = Path.GetFullPath(Path.Combine(csprojDir, rem!.Replace('\\', Path.DirectorySeparatorChar)));
            files.Remove(abs);
        }

        return files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IEnumerable<string> ExpandSimpleWildcard(string baseDir, string pattern)
    {
        if (!Directory.Exists(baseDir))
        {
            yield break;
        }

        var normalized = pattern.Replace('\\', '/');
        if (normalized.EndsWith("/**/*.cs", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "**/*.cs", StringComparison.OrdinalIgnoreCase))
        {
            var prefix = normalized.EndsWith("/**/*.cs", StringComparison.OrdinalIgnoreCase)
                ? normalized[..^"/**/*.cs".Length]
                : string.Empty;
            var root = string.IsNullOrWhiteSpace(prefix) ? baseDir : Path.Combine(baseDir, prefix.Replace('/', Path.DirectorySeparatorChar));
            if (Directory.Exists(root))
            {
                foreach (var f in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
                {
                    yield return Path.GetFullPath(f);
                }
            }
        }
    }

    private static List<string> ResolveTargetCsprojs(string projectRoot, string targetPath)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddIfExists(string candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return;
            }

            try
            {
                var full = Path.GetFullPath(candidate);
                if (File.Exists(full) && seen.Add(full))
                {
                    results.Add(full);
                }
            }
            catch
            {
            }
        }

        if (targetPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            AddIfExists(targetPath);
            // 当项目根目录不存在 .sln/.slnx 时，一并纳入同级 .csproj（如 .asmdef 与 *-Editor.csproj）
        }
        else if (targetPath.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) && File.Exists(targetPath))
        {
            try
            {
                var slnxDir = Path.GetDirectoryName(targetPath) ?? projectRoot;
                var doc = XDocument.Load(targetPath);
                foreach (var projEl in doc.Descendants()
                             .Where(e => string.Equals(e.Name.LocalName, "Project", StringComparison.OrdinalIgnoreCase)))
                {
                    var pathAttr = projEl.Attributes()
                        .FirstOrDefault(a => string.Equals(a.Name.LocalName, "Path", StringComparison.OrdinalIgnoreCase))
                        ?.Value;
                    if (string.IsNullOrWhiteSpace(pathAttr))
                    {
                        continue;
                    }

                    var rel = pathAttr.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                    AddIfExists(Path.IsPathRooted(rel) ? rel : Path.Combine(slnxDir, rel));
                }
            }
            catch
            {
            }
        }
        else if (targetPath.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) && File.Exists(targetPath))
        {
            try
            {
                var slnDir = Path.GetDirectoryName(targetPath) ?? projectRoot;
                foreach (var line in File.ReadLines(targetPath))
                {
                    if (!line.StartsWith("Project(", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var parts = line.Split('"');
                    for (var i = 0; i < parts.Length; i++)
                    {
                        if (parts[i].EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                        {
                            var rel = parts[i].Replace('\\', Path.DirectorySeparatorChar);
                            AddIfExists(Path.IsPathRooted(rel) ? rel : Path.Combine(slnDir, rel));
                            break;
                        }
                    }
                }
            }
            catch
            {
            }
        }

        AddIfExists(Path.Combine(projectRoot, "Assembly-CSharp.csproj"));
        try
        {
            foreach (var p in Directory.EnumerateFiles(projectRoot, "*.csproj", SearchOption.TopDirectoryOnly)
                         .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                AddIfExists(p);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return results;
    }

    private sealed record UntrackedAssetScriptsInfo(
        List<string> AllUntrackedRelativePaths,
        Dictionary<string, List<string>> MappedByCsproj,
        List<string> UnmappedRelativePaths,
        int MappedScriptCount)
    {
        public static readonly UntrackedAssetScriptsInfo Empty = new(
            new List<string>(),
            new Dictionary<string, List<string>>(PathComparer),
            new List<string>(),
            0);

        public int MappedCount => MappedScriptCount;
    }

    private static UntrackedAssetScriptsInfo DiscoverUntrackedAssetScripts(
        string projectRoot,
        IReadOnlyList<string> targetCsprojs)
    {
        if (targetCsprojs.Count == 0)
        {
            return UntrackedAssetScriptsInfo.Empty;
        }

        var assetsDir = Path.Combine(projectRoot, "Assets");
        if (!Directory.Exists(assetsDir))
        {
            return UntrackedAssetScriptsInfo.Empty;
        }

        var fullAssetsDir = Path.GetFullPath(assetsDir);
        var allCsprojs = new List<string>();
        var seenCsprojs = new HashSet<string>(PathComparer);
        foreach (var rootProj in targetCsprojs)
        {
            foreach (var p in ResolveProjectGraph(projectRoot, rootProj))
            {
                var fullProj = Path.GetFullPath(p);
                if (seenCsprojs.Add(fullProj))
                {
                    allCsprojs.Add(fullProj);
                }
            }
        }

        if (allCsprojs.Count == 0)
        {
            return UntrackedAssetScriptsInfo.Empty;
        }

        var csprojByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var trackedByCsproj = new Dictionary<string, HashSet<string>>(PathComparer);
        var trackedAny = new HashSet<string>(PathComparer);
        foreach (var csprojPath in allCsprojs)
        {
            var projectName = Path.GetFileNameWithoutExtension(csprojPath);
            if (!string.IsNullOrWhiteSpace(projectName))
            {
                csprojByName.TryAdd(projectName, csprojPath);
            }

            var trackedSet = new HashSet<string>(PathComparer);
            trackedByCsproj[csprojPath] = trackedSet;
            try
            {
                var doc = XDocument.Load(csprojPath);
                var csprojDir = Path.GetDirectoryName(csprojPath) ?? projectRoot;
                foreach (var compileFile in ResolveCompileFiles(doc, csprojDir, projectRoot))
                {
                    var fullCompileFile = Path.GetFullPath(compileFile);
                    trackedSet.Add(fullCompileFile);
                    trackedAny.Add(fullCompileFile);
                }
            }
            catch
            {
                // Ignore malformed csproj while computing tracked scripts
            }
        }

        var allUntrackedRelativePaths = new List<string>();
        var mappedByCsproj = new Dictionary<string, List<string>>(PathComparer);
        var unmappedRelativePaths = new List<string>();
        var mappedUniqueScripts = new HashSet<string>(PathComparer);
        var dirMarkerCache = new Dictionary<string, (bool FoundMarker, string? AssemblyName, bool IsEditorOnly)>(PathComparer);

        var dirStack = new Stack<string>();
        dirStack.Push(fullAssetsDir);

        while (dirStack.Count > 0)
        {
            var currentDir = dirStack.Pop();

            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(currentDir, "*", SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                subDirs = Array.Empty<string>();
            }

            foreach (var subDir in subDirs)
            {
                var dirName = Path.GetFileName(subDir);
                if (string.IsNullOrEmpty(dirName)
                    || dirName.StartsWith('.')
                    || dirName.EndsWith('~'))
                {
                    continue;
                }

                if (IsReparsePoint(subDir))
                {
                    continue;
                }

                dirStack.Push(subDir);
            }

            IEnumerable<string> csFiles;
            try
            {
                csFiles = Directory.EnumerateFiles(currentDir, "*.cs", SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var csFile in csFiles)
            {
                string fullCsPath;
                try
                {
                    fullCsPath = Path.GetFullPath(csFile);
                }
                catch
                {
                    continue;
                }

                var (owningAssembly, isEditorOnly) = ResolveOwningAssembly(fullCsPath, fullAssetsDir, dirMarkerCache);
                var candidateTargets = new List<string>(2);
                if (!string.IsNullOrWhiteSpace(owningAssembly))
                {
                    if (csprojByName.TryGetValue(owningAssembly, out var primaryCsproj))
                    {
                        candidateTargets.Add(primaryCsproj);
                    }

                    if (!isEditorOnly
                        && !owningAssembly.EndsWith(".Player", StringComparison.OrdinalIgnoreCase)
                        && csprojByName.TryGetValue(owningAssembly + ".Player", out var playerCsproj)
                        && !candidateTargets.Contains(playerCsproj, PathComparer))
                    {
                        candidateTargets.Add(playerCsproj);
                    }
                }

                if (candidateTargets.Count == 0)
                {
                    if (trackedAny.Contains(fullCsPath))
                    {
                        continue;
                    }

                    var unmappedRelPath = Path.GetRelativePath(projectRoot, fullCsPath).Replace('\\', '/');
                    allUntrackedRelativePaths.Add(unmappedRelPath);
                    unmappedRelativePaths.Add(unmappedRelPath);
                    continue;
                }

                var missingTargets = new List<string>(candidateTargets.Count);
                foreach (var targetCsproj in candidateTargets)
                {
                    if (!trackedByCsproj.TryGetValue(targetCsproj, out var trackedSet) || !trackedSet.Contains(fullCsPath))
                    {
                        missingTargets.Add(targetCsproj);
                    }
                }

                if (missingTargets.Count == 0)
                {
                    continue;
                }

                var relPath = Path.GetRelativePath(projectRoot, fullCsPath).Replace('\\', '/');
                allUntrackedRelativePaths.Add(relPath);
                mappedUniqueScripts.Add(fullCsPath);

                foreach (var targetCsproj in missingTargets)
                {
                    if (!mappedByCsproj.TryGetValue(targetCsproj, out var list))
                    {
                        list = new List<string>();
                        mappedByCsproj[targetCsproj] = list;
                    }

                    list.Add(fullCsPath);
                }
            }
        }

        allUntrackedRelativePaths.Sort(StringComparer.Ordinal);
        unmappedRelativePaths.Sort(StringComparer.Ordinal);
        foreach (var list in mappedByCsproj.Values)
        {
            list.Sort(PathComparer);
        }

        return new UntrackedAssetScriptsInfo(
            allUntrackedRelativePaths,
            mappedByCsproj,
            unmappedRelativePaths,
            mappedUniqueScripts.Count);
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return true;
        }
    }

    private static (string? AssemblyName, bool IsEditorOnly) ResolveOwningAssembly(
        string fullCsPath,
        string fullAssetsDir,
        Dictionary<string, (bool FoundMarker, string? AssemblyName, bool IsEditorOnly)> dirMarkerCache)
    {
        var relFromAssets = Path.GetRelativePath(fullAssetsDir, fullCsPath).Replace('\\', '/');
        var parts = relFromAssets.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var dirSegments = parts.Length > 1 ? parts[..^1] : Array.Empty<string>();
        var hasEditorSegment = dirSegments.Any(s => string.Equals(s, "Editor", StringComparison.OrdinalIgnoreCase));

        var curDir = Path.GetDirectoryName(fullCsPath);
        while (!string.IsNullOrWhiteSpace(curDir) && IsSameOrSubDirectory(curDir, fullAssetsDir))
        {
            var normalizedDir = Path.GetFullPath(curDir);
            if (!dirMarkerCache.TryGetValue(normalizedDir, out var marker))
            {
                marker = FindDirectoryAssemblyMarker(normalizedDir);
                dirMarkerCache[normalizedDir] = marker;
            }

            if (marker.FoundMarker)
            {
                return (marker.AssemblyName, marker.IsEditorOnly || hasEditorSegment);
            }

            if (string.Equals(
                    normalizedDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    fullAssetsDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    PathComparison))
            {
                break;
            }

            curDir = Path.GetDirectoryName(normalizedDir);
        }

        var hasFirstPassSegment = dirSegments.Any(s =>
            string.Equals(s, "Plugins", StringComparison.OrdinalIgnoreCase)
            || string.Equals(s, "Standard Assets", StringComparison.OrdinalIgnoreCase));
        var underFirstPassRoot = dirSegments.Length > 0
            && (string.Equals(dirSegments[0], "Plugins", StringComparison.OrdinalIgnoreCase)
                || string.Equals(dirSegments[0], "Standard Assets", StringComparison.OrdinalIgnoreCase));

        if (hasEditorSegment && hasFirstPassSegment)
        {
            return ("Assembly-CSharp-Editor-firstpass", true);
        }

        if (hasEditorSegment)
        {
            return ("Assembly-CSharp-Editor", true);
        }

        if (underFirstPassRoot)
        {
            return ("Assembly-CSharp-firstpass", false);
        }

        return ("Assembly-CSharp", false);
    }

    private static (bool FoundMarker, string? AssemblyName, bool IsEditorOnly) FindDirectoryAssemblyMarker(string directory)
    {
        try
        {
            var asmdef = Directory.EnumerateFiles(directory, "*.asmdef", SearchOption.TopDirectoryOnly)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(asmdef))
            {
                var name = ReadJsonStringProperty(asmdef, "name");
                if (string.IsNullOrWhiteSpace(name))
                {
                    name = Path.GetFileNameWithoutExtension(asmdef);
                }

                var isEditorOnly = IsAsmdefEditorOnly(asmdef);
                return (true, name, isEditorOnly);
            }

            var asmref = Directory.EnumerateFiles(directory, "*.asmref", SearchOption.TopDirectoryOnly)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(asmref))
            {
                var reference = ReadJsonStringProperty(asmref, "reference");
                if (!string.IsNullOrWhiteSpace(reference)
                    && !reference.StartsWith("GUID:", StringComparison.OrdinalIgnoreCase))
                {
                    return (true, reference, false);
                }

                return (true, null, false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return (false, null, false);
    }

    private static bool IsAsmdefEditorOnly(string asmdefPath)
    {
        try
        {
            var json = File.ReadAllText(asmdefPath);
            using var doc = JsonDocument.Parse(
                json,
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                });
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("includePlatforms", out var includePlatforms)
                && includePlatforms.ValueKind == JsonValueKind.Array)
            {
                var platforms = includePlatforms.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString()?.Trim())
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .ToList();
                return platforms.Count > 0
                    && platforms.All(p => string.Equals(p, "Editor", StringComparison.OrdinalIgnoreCase));
            }
        }
        catch
        {
        }

        return false;
    }

    private static string? ReadJsonStringProperty(string filePath, string propertyName)
    {
        try
        {
            var json = File.ReadAllText(filePath);
            using var doc = JsonDocument.Parse(
                json,
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                });
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(propertyName, out var prop)
                && prop.ValueKind == JsonValueKind.String)
            {
                var value = prop.GetString()?.Trim();
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }
        }
        catch
        {
        }

        return null;
    }

    private static bool IsSameOrSubDirectory(string candidateDir, string rootDir)
    {
        var fullCandidate = Path.GetFullPath(candidateDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(fullCandidate, fullRoot, PathComparison))
        {
            return true;
        }

        return fullCandidate.StartsWith(fullRoot + Path.DirectorySeparatorChar, PathComparison);
    }

    private static string BuildUntrackedTargetsXml(Dictionary<string, List<string>> mappedByCsproj)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<Project>");
        foreach (var (csprojPath, files) in mappedByCsproj.OrderBy(kv => kv.Key, PathComparer))
        {
            if (files.Count == 0)
            {
                continue;
            }

            var projectName = SecurityElement.Escape(Path.GetFileNameWithoutExtension(csprojPath));
            sb.Append("  <ItemGroup Condition=\"'$(MSBuildProjectName)' == '")
              .Append(projectName)
              .AppendLine("'\">");
            foreach (var file in files)
            {
                var escapedFile = SecurityElement.Escape(file);
                sb.Append("    <Compile Include=\"")
                  .Append(escapedFile)
                  .AppendLine("\" />");
            }

            sb.AppendLine("  </ItemGroup>");
        }

        sb.AppendLine("</Project>");
        return sb.ToString();
    }

    private static void ApplyUntrackedAssetScriptsMetadata(
        OperationResult<UnityCompileDiagnoseData> result,
        UntrackedAssetScriptsInfo untrackedInfo)
    {
        if (result.Status != OperationStatus.Completed
            || result.Data is null
            || untrackedInfo.AllUntrackedRelativePaths.Count == 0)
        {
            return;
        }

        result.Data.UntrackedAssetScripts = untrackedInfo.AllUntrackedRelativePaths
            .Take(MaxUntrackedAssetScripts)
            .ToList();

        var mappedCount = untrackedInfo.MappedCount;
        var unmappedCount = untrackedInfo.UnmappedRelativePaths.Count;

        string note;
        if (mappedCount > 0 && unmappedCount == 0)
        {
            note = $"（离线编译已临时注入 {mappedCount} 个未写入 .csproj 的新增 Assets 脚本；请稍后在 Unity Editor 中刷新工程文件）";
        }
        else if (mappedCount > 0 && unmappedCount > 0)
        {
            note = $"（离线编译已临时注入 {mappedCount} 个未写入 .csproj 的新增 Assets 脚本；请稍后在 Unity Editor 中刷新工程文件；另有 {unmappedCount} 个新增脚本因对应 .csproj 尚未由 Unity 生成而无法离线编入（可能导致 CS0246 假阴性））";
        }
        else
        {
            note = $"（检测到 {unmappedCount} 个新增脚本因对应 .csproj 尚未由 Unity 生成而无法离线编入（可能导致 CS0246 假阴性）；请稍后在 Unity Editor 中刷新工程文件）";
        }

        result.Data.Summary = string.IsNullOrEmpty(result.Data.Summary)
            ? note
            : result.Data.Summary + note;
    }

    private static string? FindDotnetSdkCscDll()
    {
        try
        {
            var dotnetRoot = Path.GetDirectoryName(typeof(object).Assembly.Location);
            // typeof(object) is under shared/Microsoft.NETCore.App/<ver>; walk up to dotnet root.
            var dir = dotnetRoot is null ? null : new DirectoryInfo(dotnetRoot);
            while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "sdk")))
            {
                dir = dir.Parent;
            }

            if (dir is null)
            {
                return null;
            }

            var sdkRoot = Path.Combine(dir.FullName, "sdk");
            return Directory.EnumerateDirectories(sdkRoot)
                .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                .Select(d => Path.Combine(d, "Roslyn", "bincore", "csc.dll"))
                .FirstOrDefault(File.Exists);
        }
        catch
        {
            return null;
        }
    }

    private static IEnumerable<string> FindNetStandardFallbackRefs(IReadOnlyList<string> existingRefs)
    {
        if (existingRefs.Any(r => string.Equals(Path.GetFileName(r), "netstandard.dll", StringComparison.OrdinalIgnoreCase)))
        {
            yield break;
        }

        var managedSample = existingRefs.FirstOrDefault(r =>
            string.Equals(Path.GetFileName(r), "UnityEngine.CoreModule.dll", StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.GetFileName(r), "UnityEngine.dll", StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(managedSample))
        {
            var managedRoot = Path.GetDirectoryName(managedSample);
            var dataDir = managedRoot is null ? null : Path.GetDirectoryName(managedRoot);
            if (!string.IsNullOrWhiteSpace(dataDir))
            {
                var netStdDir = Path.Combine(dataDir, "NetStandard", "ref", "2.1.0");
                if (Directory.Exists(netStdDir))
                {
                    foreach (var dll in Directory.EnumerateFiles(netStdDir, "*.dll", SearchOption.TopDirectoryOnly))
                    {
                        yield return dll;
                    }

                    yield break;
                }
            }
        }

        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location);
        if (!string.IsNullOrWhiteSpace(runtimeDir))
        {
            foreach (var name in new[] { "System.Private.CoreLib.dll", "System.Runtime.dll", "netstandard.dll", "mscorlib.dll" })
            {
                var candidate = Path.Combine(runtimeDir, name);
                if (File.Exists(candidate))
                {
                    yield return candidate;
                }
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

            var slnxFiles = Directory.EnumerateFiles(projectRoot, "*.slnx", SearchOption.TopDirectoryOnly)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (slnxFiles.Count > 0)
            {
                var preferred = slnxFiles.FirstOrDefault(p =>
                    string.Equals(Path.GetFileNameWithoutExtension(p), projectName, StringComparison.OrdinalIgnoreCase));
                return preferred ?? slnxFiles[0];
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

            return Directory.EnumerateFiles(projectRoot, "*.csproj", SearchOption.TopDirectoryOnly)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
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

    private static int FindLatestCompilationBlockStart(IReadOnlyList<string> lines, string projectRoot)
    {
        var engineStart = 0;
        var blockBoundaries = new List<int> { 0 };
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.Contains("Initialize engine version", StringComparison.Ordinal))
            {
                engineStart = i;
                blockBoundaries.Clear();
                blockBoundaries.Add(i);
            }
            else if (line.Contains("Refresh: detecting if any assets", StringComparison.Ordinal)
                || line.Contains("Begin MonoManager ReloadAssembly", StringComparison.Ordinal)
                || line.Contains("Recompiling all scripts", StringComparison.OrdinalIgnoreCase)
                || line.Contains("[ScriptCompilation]", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Finished script compilation", StringComparison.OrdinalIgnoreCase))
            {
                if (blockBoundaries[^1] != i)
                {
                    blockBoundaries.Add(i);
                }
            }
        }

        // 从最近区块向前回溯：若最新区块包含诊断则直接返回；
        // 若最新区块是成功完成编译/域重载且无报错则停止并返回（不误报历史错误）；
        // 若只是编译失败后的普通 Refresh 无报错，则继续回溯到刚才报错的编译块。
        for (var b = blockBoundaries.Count - 1; b >= 0; b--)
        {
            var start = blockBoundaries[b];
            var end = b + 1 < blockBoundaries.Count ? blockBoundaries[b + 1] : lines.Count;
            if (start < engineStart)
            {
                break;
            }

            var slice = lines.Skip(start).Take(end - start);
            var parsed = ParseDiagnostics(slice, projectRoot, "editor-log", 1, out var errCount, out var warnCount);
            if (errCount > 0 || warnCount > 0 || parsed.Count > 0)
            {
                return start;
            }

            var hasSuccessfulCompileMarker = false;
            for (var i = start; i < end; i++)
            {
                if (lines[i].Contains("Begin MonoManager ReloadAssembly", StringComparison.Ordinal)
                    || lines[i].Contains("Finished script compilation", StringComparison.OrdinalIgnoreCase))
                {
                    hasSuccessfulCompileMarker = true;
                    break;
                }
            }

            if (hasSuccessfulCompileMarker)
            {
                return start;
            }
        }

        return blockBoundaries[^1];
    }

    private sealed record ParsedDiagnosticsResult(
        List<UnityCompileDiagnosticItem> Items,
        int ErrorCount,
        int WarningCount,
        int AssetsErrorCount,
        int PackagesErrorCount,
        int OtherErrorCount);

    private static Dictionary<string, int> CreateScopeCountMap(int assetsErrors, int packagesErrors, int otherErrors) =>
        new(StringComparer.Ordinal)
        {
            ["Assets"] = assetsErrors,
            ["Packages"] = packagesErrors,
            ["Other"] = otherErrors
        };

    private static List<UnityCompileDiagnosticItem> AssemblePrioritizedDiagnostics(
        List<UnityCompileDiagnosticItem> errors,
        List<UnityCompileDiagnosticItem> warnings,
        int maxDiagnostics)
    {
        var result = new List<UnityCompileDiagnosticItem>(Math.Min(maxDiagnostics, errors.Count + warnings.Count));
        if (maxDiagnostics <= 0)
        {
            return result;
        }

        if (errors.Count <= maxDiagnostics)
        {
            result.AddRange(errors);
        }
        else
        {
            foreach (var item in errors)
            {
                if (string.Equals(item.Category, "Assets", StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(item);
                    if (result.Count >= maxDiagnostics)
                    {
                        return result;
                    }
                }
            }

            foreach (var item in errors)
            {
                if (!string.Equals(item.Category, "Assets", StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(item);
                    if (result.Count >= maxDiagnostics)
                    {
                        return result;
                    }
                }
            }
        }

        var remaining = maxDiagnostics - result.Count;
        if (remaining > 0 && warnings.Count > 0)
        {
            result.AddRange(warnings.Take(remaining));
        }

        return result;
    }

    private static List<UnityCompileDiagnosticItem> ParseDiagnostics(
        IEnumerable<string> lines,
        string projectRoot,
        string source,
        int maxDiagnostics,
        out int errorCount,
        out int warningCount)
    {
        var parsed = ParseDiagnosticsDetailed(lines, projectRoot, source, maxDiagnostics);
        errorCount = parsed.ErrorCount;
        warningCount = parsed.WarningCount;
        return parsed.Items;
    }

    private static ParsedDiagnosticsResult ParseDiagnosticsDetailed(
        IEnumerable<string> lines,
        string projectRoot,
        string source,
        int maxDiagnostics)
    {
        var errorCount = 0;
        var warningCount = 0;
        var assetsErrorCount = 0;
        var packagesErrorCount = 0;
        var otherErrorCount = 0;

        var errorItems = new List<UnityCompileDiagnosticItem>();
        var warningItems = new List<UnityCompileDiagnosticItem>();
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
                        Source = source,
                        Category = ClassifyDiagnosticScope(file)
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
                            Source = source,
                            Category = ClassifyDiagnosticScope(file)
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
                switch (item.Category)
                {
                    case "Assets":
                        assetsErrorCount++;
                        break;
                    case "Packages":
                        packagesErrorCount++;
                        break;
                    default:
                        otherErrorCount++;
                        break;
                }

                errorItems.Add(item);
            }
            else
            {
                warningCount++;
                if (warningItems.Count < maxDiagnostics)
                {
                    warningItems.Add(item);
                }
            }
        }

        var items = AssemblePrioritizedDiagnostics(errorItems, warningItems, maxDiagnostics);
        return new ParsedDiagnosticsResult(items, errorCount, warningCount, assetsErrorCount, packagesErrorCount, otherErrorCount);
    }

    public static string ClassifyDiagnosticScope(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return "Other";
        }

        var normalized = filePath.Trim().Replace('\\', '/');
        if (normalized.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "Assets", StringComparison.OrdinalIgnoreCase))
        {
            return "Assets";
        }

        if (normalized.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("Library/PackageCache/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "Packages", StringComparison.OrdinalIgnoreCase))
        {
            return "Packages";
        }

        return "Other";
    }

    private static OperationResult<UnityCompileDiagnoseData> BuildConsoleDiagnosticsResult(
        string projectRoot,
        string resolvedLogPath,
        IReadOnlyList<UnityCompileDiagnosticItem> liveDiagnostics,
        int maxDiagnostics)
    {
        var errorItems = new List<UnityCompileDiagnosticItem>();
        var warningItems = new List<UnityCompileDiagnosticItem>();
        var errorCount = 0;
        var warningCount = 0;
        var assetsErrors = 0;
        var packagesErrors = 0;
        var otherErrors = 0;

        foreach (var raw in liveDiagnostics)
        {
            var category = string.IsNullOrWhiteSpace(raw.Category)
                ? ClassifyDiagnosticScope(raw.File)
                : raw.Category;
            var item = new UnityCompileDiagnosticItem
            {
                Severity = string.IsNullOrWhiteSpace(raw.Severity) ? "error" : raw.Severity,
                Code = raw.Code ?? string.Empty,
                File = NormalizeDiagnosticFilePath(raw.File ?? string.Empty, projectRoot),
                Line = raw.Line,
                Column = raw.Column,
                Message = raw.Message ?? string.Empty,
                Source = string.IsNullOrWhiteSpace(raw.Source) ? "console-get" : raw.Source,
                Category = category
            };

            if (string.Equals(item.Severity, "error", StringComparison.OrdinalIgnoreCase))
            {
                errorCount++;
                switch (category)
                {
                    case "Assets":
                        assetsErrors++;
                        break;
                    case "Packages":
                        packagesErrors++;
                        break;
                    default:
                        otherErrors++;
                        break;
                }

                errorItems.Add(item);
            }
            else
            {
                warningCount++;
                if (warningItems.Count < maxDiagnostics)
                {
                    warningItems.Add(item);
                }
            }
        }

        var items = AssemblePrioritizedDiagnostics(errorItems, warningItems, maxDiagnostics);
        return new OperationResult<UnityCompileDiagnoseData>
        {
            Status = OperationStatus.Completed,
            Data = new UnityCompileDiagnoseData
            {
                ProjectPath = projectRoot,
                ModeUsed = "console-get",
                HasErrors = errorCount > 0,
                EditorCompilationFailed = true,
                ErrorCount = errorCount,
                WarningCount = warningCount,
                AssetsErrorCount = assetsErrors,
                PackagesErrorCount = packagesErrors,
                OtherErrorCount = otherErrors,
                ErrorCountsByScope = CreateScopeCountMap(assetsErrors, packagesErrors, otherErrors),
                EditorLogPath = resolvedLogPath,
                Diagnostics = items,
                Summary = $"从实时 Console 读取到 {errorCount} 个编译错误、{warningCount} 个警告。"
            }
        };
    }

    private static void FinalizeResult(OperationResult<UnityCompileDiagnoseData> result, bool? liveCompilationFailed)
    {
        if (result.Data is null)
        {
            return;
        }

        if (liveCompilationFailed.HasValue && result.Data.EditorCompilationFailed is null)
        {
            result.Data.EditorCompilationFailed = liveCompilationFailed.Value;
        }

        foreach (var item in result.Data.Diagnostics)
        {
            if (string.IsNullOrWhiteSpace(item.Category))
            {
                item.Category = ClassifyDiagnosticScope(item.File);
            }
        }

        var hasPrecomputedScopeCounts = result.Data.ErrorCountsByScope is { Count: > 0 }
            && result.Data.ErrorCountsByScope.ContainsKey("Assets")
            && result.Data.ErrorCountsByScope.ContainsKey("Packages")
            && result.Data.ErrorCountsByScope.ContainsKey("Other");

        int assetsErrors;
        int packagesErrors;
        int otherErrors;
        if (hasPrecomputedScopeCounts)
        {
            assetsErrors = result.Data.AssetsErrorCount;
            packagesErrors = result.Data.PackagesErrorCount;
            otherErrors = result.Data.OtherErrorCount;
        }
        else
        {
            assetsErrors = 0;
            packagesErrors = 0;
            otherErrors = 0;
            foreach (var item in result.Data.Diagnostics)
            {
                if (string.Equals(item.Severity, "error", StringComparison.OrdinalIgnoreCase))
                {
                    switch (item.Category)
                    {
                        case "Assets":
                            assetsErrors++;
                            break;
                        case "Packages":
                            packagesErrors++;
                            break;
                        default:
                            otherErrors++;
                            break;
                    }
                }
            }

            result.Data.AssetsErrorCount = assetsErrors;
            result.Data.PackagesErrorCount = packagesErrors;
            result.Data.OtherErrorCount = otherErrors;
            result.Data.ErrorCountsByScope = CreateScopeCountMap(assetsErrors, packagesErrors, otherErrors);
        }

        if (result.Data.ErrorCount > 0 && !result.Data.Summary.Contains("Assets/=", StringComparison.Ordinal))
        {
            result.Data.Summary = $"{result.Data.Summary}（Assets/={assetsErrors}, Packages/={packagesErrors}, Other={otherErrors}）";
        }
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
