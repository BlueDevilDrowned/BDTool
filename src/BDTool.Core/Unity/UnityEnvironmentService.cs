using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using BDTool.Contracts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Unity;

namespace BDTool.Core.Unity;

/// <summary>
/// Unity Editor 阻塞弹窗或无响应窗口的只读诊断信息。
/// </summary>
public sealed record BlockingEditorDialogInfo(
    int ProcessId,
    string WindowTitle,
    string Kind,
    bool IsResponding,
    string Hint);

/// <summary>
/// 跨平台/Windows Unity 环境发现与关联服务：
/// 1. 探测本机已安装的 Unity.exe 版本；
/// 2. 识别当前正在运行的真实 Unity Editor（排除 Hub/Auth 辅助进程与 -adb2 导入子进程）及桥接端口；
/// 3. 读取 Unity Hub 最近项目元数据；
/// 4. 支持直接关联已运行实例，或按项目 UnityVersion 启动对应 Editor。
/// </summary>
public sealed class UnityEnvironmentService : IUnityEnvironmentService
{
    private static readonly TimeSpan PipelineHeartbeatWindow = TimeSpan.FromSeconds(60);

    public Task<OperationResult<UnityEditorDiscoverData>> DiscoverAsync(
        string currentProjectPath,
        bool includeHubProjects = true,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var normalizedCurrent = NormalizePathOrEmpty(currentProjectPath);
        var installed = DiscoverInstalledEditors();
        var running = DiscoverRunningEditors(cancellationToken);
        var hubProjects = includeHubProjects
            ? DiscoverHubProjects(running)
            : new List<HubUnityProjectInfo>();

        var currentUnityVersion = !string.IsNullOrWhiteSpace(normalizedCurrent)
            ? ReadProjectUnityVersion(normalizedCurrent)
            : string.Empty;

        string recommendedPath = string.Empty;
        string recommendedReason = string.Empty;
        if (running.Count > 0)
        {
            var matchedRunning = running.FirstOrDefault(r =>
                !string.IsNullOrWhiteSpace(normalizedCurrent)
                && string.Equals(r.ProjectPath, normalizedCurrent, StringComparison.OrdinalIgnoreCase));
            if (matchedRunning is not null)
            {
                recommendedPath = matchedRunning.ProjectPath;
                recommendedReason = $"当前项目正在 Unity Editor (PID {matchedRunning.ProcessId}) 中运行。";
            }
            else
            {
                recommendedPath = running[0].ProjectPath;
                recommendedReason = $"检测到正在运行的 Unity Editor (PID {running[0].ProcessId})，可直接一键关联。";
            }
        }
        else if (!string.IsNullOrWhiteSpace(currentUnityVersion))
        {
            recommendedPath = normalizedCurrent;
            recommendedReason = $"当前绑定路径为有效 Unity 项目（{currentUnityVersion}），Editor 尚未启动。";
        }
        else if (hubProjects.Count > 0)
        {
            recommendedPath = hubProjects[0].ProjectPath;
            recommendedReason = "未检测到运行中的 Unity Editor，可从 Unity Hub 最近项目选择并打开。";
        }

        var data = new UnityEditorDiscoverData
        {
            CurrentProjectPath = normalizedCurrent,
            CurrentProjectUnityVersion = currentUnityVersion,
            RecommendedProjectPath = recommendedPath,
            RecommendedReason = recommendedReason,
            InstalledEditors = installed,
            RunningEditors = running,
            HubProjects = hubProjects
        };

        return Task.FromResult(new OperationResult<UnityEditorDiscoverData>
        {
            Status = OperationStatus.Completed,
            Data = data
        });
    }

    public Task<OperationResult<UnityEditorLaunchData>> LaunchOrAssociateAsync(
        string projectPath,
        string preferredEditorPath = "",
        bool dryRun = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(projectPath))
        {
            return Task.FromResult(FailLaunch(ErrorCodes.InvalidArgument, "项目路径不能为空。"));
        }

        var normalizedProject = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath));
        if (!Directory.Exists(normalizedProject))
        {
            return Task.FromResult(FailLaunch(ErrorCodes.ProjectNotFound, "项目目录不存在：" + normalizedProject));
        }

        var running = DiscoverRunningEditors(cancellationToken);
        var existing = running.FirstOrDefault(r =>
            string.Equals(r.ProjectPath, normalizedProject, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            return Task.FromResult(new OperationResult<UnityEditorLaunchData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityEditorLaunchData
                {
                    ProjectPath = normalizedProject,
                    UnityVersion = existing.UnityVersion,
                    ExecutablePath = existing.ExecutablePath,
                    ProcessId = existing.ProcessId,
                    AlreadyRunning = true,
                    Launched = false,
                    DryRun = dryRun,
                    Message = $"Unity Editor 已在运行该项目（PID {existing.ProcessId}），已直接关联。"
                }
            });
        }

        var projectVersion = ReadProjectUnityVersion(normalizedProject);
        if (string.IsNullOrWhiteSpace(projectVersion)
            && !Directory.Exists(Path.Combine(normalizedProject, "Assets")))
        {
            return Task.FromResult(FailLaunch(
                ErrorCodes.PreconditionFailed,
                "目标目录缺少 Assets 与 ProjectSettings/ProjectVersion.txt，不是有效 Unity 项目。"));
        }

        var installed = DiscoverInstalledEditors();
        var executable = ResolveExecutableForProject(installed, projectVersion, preferredEditorPath);
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
        {
            return Task.FromResult(FailLaunch(
                ErrorCodes.EditorNotFound,
                string.IsNullOrWhiteSpace(projectVersion)
                    ? "未在本机找到可用的 Unity.exe 安装。"
                    : $"未在本机找到匹配版本 {projectVersion} 的 Unity.exe 安装。"));
        }

        if (dryRun)
        {
            return Task.FromResult(new OperationResult<UnityEditorLaunchData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityEditorLaunchData
                {
                    ProjectPath = normalizedProject,
                    UnityVersion = projectVersion,
                    ExecutablePath = executable,
                    ProcessId = 0,
                    AlreadyRunning = false,
                    Launched = false,
                    DryRun = true,
                    Message = $"Dry-run 预检通过：将使用 {executable} 打开项目。"
                }
            });
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = executable,
                WorkingDirectory = normalizedProject,
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add("-projectPath");
            startInfo.ArgumentList.Add(normalizedProject);

            var process = Process.Start(startInfo);
            if (process is null)
            {
                return Task.FromResult(FailLaunch(ErrorCodes.ExecutionFailed, "启动 Unity.exe 进程失败。"));
            }

            return Task.FromResult(new OperationResult<UnityEditorLaunchData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityEditorLaunchData
                {
                    ProjectPath = normalizedProject,
                    UnityVersion = projectVersion,
                    ExecutablePath = executable,
                    ProcessId = process.Id,
                    AlreadyRunning = false,
                    Launched = true,
                    DryRun = false,
                    Message = $"已启动 Unity Editor（PID {process.Id}），正在加载项目。"
                }
            });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return Task.FromResult(FailLaunch(ErrorCodes.ExecutionFailed, "启动 Unity Editor 失败：" + ex.Message));
        }
    }

    public static string ReadProjectUnityVersion(string projectPath)
    {
        try
        {
            var versionFile = Path.Combine(projectPath, "ProjectSettings", "ProjectVersion.txt");
            if (!File.Exists(versionFile))
            {
                return string.Empty;
            }

            foreach (var line in File.ReadLines(versionFile))
            {
                if (line.StartsWith("m_EditorVersion:", StringComparison.Ordinal))
                {
                    return line["m_EditorVersion:".Length..].Trim();
                }
            }
        }
        catch
        {
            // 只读探测容忍无权限或损坏文件。
        }

        return string.Empty;
    }

    public static List<string> DetectInstalledPlugins(string projectPath)
    {
        var plugins = new List<string>();
        try
        {
            var manifestPath = Path.Combine(projectPath, "Packages", "manifest.json");
            if (!File.Exists(manifestPath))
            {
                return plugins;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("dependencies", out var deps)
                || deps.ValueKind != JsonValueKind.Object)
            {
                return plugins;
            }

            foreach (var known in new[]
                     {
                         "com.unity.pipeline",
                         "com.akiojin.unity-cli-bridge",
                         "com.bdtool.ai-core",
                         "com.bdtool.ai-adapter-akio",
                         "com.unity.test-framework"
                     })
            {
                if (deps.TryGetProperty(known, out _))
                {
                    plugins.Add(known);
                }
            }
        }
        catch
        {
            // 非关键只读探测
        }

        return plugins;
    }

    internal static List<UnityInstallInfo> DiscoverInstalledEditors()
    {
        var found = new Dictionary<string, UnityInstallInfo>(StringComparer.OrdinalIgnoreCase);

        void TryAddEditor(string? exePath, string source, string? versionHint = null)
        {
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                return;
            }

            var full = Path.GetFullPath(exePath);
            if (IsHubOrAuthHelperPath(full))
            {
                return;
            }

            if (found.ContainsKey(full))
            {
                return;
            }

            var version = !string.IsNullOrWhiteSpace(versionHint)
                ? versionHint
                : InferVersionFromEditorPath(full);
            found[full] = new UnityInstallInfo
            {
                Version = version,
                ExecutablePath = full,
                Source = source
            };
        }

        TryAddEditor(Environment.GetEnvironmentVariable("BDTOOL_UNITY_EDITOR_PATH"), "env:BDTOOL_UNITY_EDITOR_PATH");
        TryAddEditor(Environment.GetEnvironmentVariable("UNITY_EDITOR_PATH"), "env:UNITY_EDITOR_PATH");

        var searchRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hubAppData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "UnityHub");
        AddHubInstallRoots(hubAppData, searchRoots);

        foreach (var candidateRoot in new[]
                 {
                     @"C:\Program Files\Unity\Hub\Editor",
                     @"C:\Program Files\Unity",
                     @"D:\UnityHub\Editor",
                     @"D:\Unity文件夹",
                     @"D:\Unity",
                     @"E:\UnityHub\Editor",
                     @"E:\Unity"
                 })
        {
            if (Directory.Exists(candidateRoot))
            {
                searchRoots.Add(candidateRoot);
            }
        }

        foreach (var root in searchRoots)
        {
            try
            {
                if (!Directory.Exists(root))
                {
                    continue;
                }

                var directExe = Path.Combine(root, "Editor", "Unity.exe");
                if (File.Exists(directExe))
                {
                    TryAddEditor(directExe, "disk");
                }

                foreach (var dir in Directory.EnumerateDirectories(root))
                {
                    var name = Path.GetFileName(dir);
                    var nested = Path.Combine(dir, "Editor", "Unity.exe");
                    TryAddEditor(nested, "hub-install-root", LooksLikeUnityVersion(name) ? name : null);
                }
            }
            catch
            {
                // 忽略不可访问目录
            }
        }

        return found.Values
            .OrderByDescending(e => e.Version, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static RunningUnityEditorInfo? FindRunningEditorForProject(
        string projectPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(projectPath))
        {
            return null;
        }

        var normalized = NormalizePathOrEmpty(projectPath);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        return DiscoverRunningEditors(cancellationToken)
            .FirstOrDefault(r => string.Equals(r.ProjectPath, normalized, StringComparison.OrdinalIgnoreCase));
    }

    internal static List<RunningUnityEditorInfo> DiscoverRunningEditors(CancellationToken cancellationToken)
    {
        var result = new Dictionary<int, RunningUnityEditorInfo>();
        var akioLocks = ReadLiveAkioLockfiles();

        if (OperatingSystem.IsWindows())
        {
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName("Unity");
            }
            catch
            {
                processes = Array.Empty<Process>();
            }

            foreach (var proc in processes)
            {
                using (proc)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string exePath;
                    try
                    {
                        exePath = proc.MainModule?.FileName ?? string.Empty;
                    }
                    catch
                    {
                        exePath = string.Empty;
                    }

                    if (IsHubOrAuthHelperPath(exePath))
                    {
                        continue;
                    }

                    var cmdLine = TryReadProcessCommandLine(proc.Id) ?? string.Empty;
                    var args = SplitCommandLineArguments(cmdLine);
                    if (args.Any(a => string.Equals(a, "-adb2", StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    var projectArg = ExtractProjectPathArgument(args);
                    if (string.IsNullOrWhiteSpace(projectArg) && akioLocks.TryGetValue(proc.Id, out var lockMatch))
                    {
                        projectArg = lockMatch.ProjectPath;
                    }

                    if (string.IsNullOrWhiteSpace(projectArg))
                    {
                        continue;
                    }

                    var normalizedProject = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectArg));
                    var version = ReadProjectUnityVersion(normalizedProject);
                    if (string.IsNullOrWhiteSpace(version))
                    {
                        version = InferVersionFromEditorPath(exePath);
                    }

                    var officialPort = TryReadOfficialPipelinePort(normalizedProject);
                    var akioPort = akioLocks.TryGetValue(proc.Id, out var akio) ? akio.Port : 0;
                    string? processStartTimeUtc = null;
                    try
                    {
                        processStartTimeUtc = proc.StartTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
                    }
                    catch
                    {
                        processStartTimeUtc = null;
                    }

                    result[proc.Id] = new RunningUnityEditorInfo
                    {
                        ProcessId = proc.Id,
                        ProjectPath = normalizedProject,
                        ProjectName = Path.GetFileName(normalizedProject),
                        UnityVersion = version,
                        ExecutablePath = exePath,
                        OfficialPipelineConnected = officialPort > 0,
                        OfficialPort = officialPort,
                        AkioBridgeConnected = akioPort > 0,
                        AkioPort = akioPort,
                        ProcessStartTimeUtc = processStartTimeUtc,
                        InstalledPlugins = Directory.Exists(normalizedProject)
                            ? DetectInstalledPlugins(normalizedProject)
                            : new List<string>()
                    };
                }
            }
        }

        // 补充尚未在进程列表中匹配到但锁文件指向存活 PID 的实例
        foreach (var kv in akioLocks)
        {
            if (result.ContainsKey(kv.Key) || string.IsNullOrWhiteSpace(kv.Value.ProjectPath))
            {
                continue;
            }

            var normalizedProject = Path.TrimEndingDirectorySeparator(Path.GetFullPath(kv.Value.ProjectPath));
            var officialPort = TryReadOfficialPipelinePort(normalizedProject);
            string? lockStartTimeUtc = null;
            try
            {
                using var lockProc = Process.GetProcessById(kv.Key);
                lockStartTimeUtc = lockProc.StartTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            }
            catch
            {
                lockStartTimeUtc = null;
            }

            result[kv.Key] = new RunningUnityEditorInfo
            {
                ProcessId = kv.Key,
                ProjectPath = normalizedProject,
                ProjectName = Path.GetFileName(normalizedProject),
                UnityVersion = !string.IsNullOrWhiteSpace(kv.Value.UnityVersion)
                    ? kv.Value.UnityVersion
                    : ReadProjectUnityVersion(normalizedProject),
                ExecutablePath = string.Empty,
                OfficialPipelineConnected = officialPort > 0,
                OfficialPort = officialPort,
                AkioBridgeConnected = kv.Value.Port > 0,
                AkioPort = kv.Value.Port,
                ProcessStartTimeUtc = lockStartTimeUtc,
                InstalledPlugins = Directory.Exists(normalizedProject)
                    ? DetectInstalledPlugins(normalizedProject)
                    : new List<string>()
            };
        }

        return result.Values
            .OrderBy(r => r.ProjectPath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// 校验目标 PID 是否仍对应同一进程纪元（防止进程退出后 PID 被新进程复用）。
    /// 当 expectedStartTimeUtc 为空时兼容返回 true；若进程已退出或启动时间相差超过 2 秒则返回 false。
    /// </summary>
    public static bool VerifyProcessEpoch(int processId, string? expectedStartTimeUtc)
    {
        if (processId <= 0)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(expectedStartTimeUtc))
        {
            return true;
        }

        if (!DateTimeOffset.TryParse(
                expectedStartTimeUtc,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var expectedUtc))
        {
            return false;
        }

        try
        {
            using var proc = Process.GetProcessById(processId);
            if (proc.HasExited)
            {
                return false;
            }

            var actualUtc = new DateTimeOffset(
                DateTime.SpecifyKind(proc.StartTime.ToUniversalTime(), DateTimeKind.Utc));
            return Math.Abs((actualUtc - expectedUtc).TotalSeconds) <= 2.0;
        }
        catch
        {
            return false;
        }
    }

    private static readonly (string Keyword, string Kind, string Hint)[] s_blockingDialogRules =
    [
        ("Enter Safe Mode", "SafeMode", "Unity Editor 检测到编译错误并停留在 Enter Safe Mode 对话框，需人工确认是否进入 Safe Mode 或修复编译错误。"),
        ("Safe Mode", "SafeMode", "Unity Editor 当前处于 Safe Mode 或等待确认 Safe Mode，请检查脚本编译错误并退出 Safe Mode。"),
        ("API Update Required", "ApiUpdate", "Unity Editor 弹出 API Update Required 阻塞弹窗，需人工确认 API 自动升级或取消。"),
        ("API Updater", "ApiUpdate", "Unity Editor 正在等待 API Updater 弹窗确认。"),
        ("Save Scene", "SavePrompt", "Unity Editor 弹出 Save Scene 未保存场景确认框，阻塞后续切换或退出操作。"),
        ("Hold On", "HoldOn", "Unity Editor 正在显示 Hold On 模态进度窗口，当前主线程被阻塞。"),
        ("Import", "ImportDialog", "Unity Editor 正在显示导入/资源弹窗（Import），请等待导入完成或确认弹窗。"),
        ("Error", "ErrorDialog", "Unity Editor 窗口标题包含 Error 错误提示，可能存在阻塞弹窗。")
    ];

    /// <summary>
    /// 只读探测正在运行的 Unity Editor 进程是否存在阻塞弹窗或无响应状态（不强杀、不发送合成输入）。
    /// </summary>
    public static IReadOnlyList<BlockingEditorDialogInfo> DetectBlockingEditorDialogs(int? processId = null)
    {
        if (processId is int targetPid)
        {
            if (targetPid <= 0)
            {
                return Array.Empty<BlockingEditorDialogInfo>();
            }

            try
            {
                using var proc = Process.GetProcessById(targetPid);
                var detected = TryInspectProcessWindow(proc);
                return detected is not null
                    ? new[] { detected }
                    : Array.Empty<BlockingEditorDialogInfo>();
            }
            catch
            {
                return Array.Empty<BlockingEditorDialogInfo>();
            }
        }

        if (!OperatingSystem.IsWindows())
        {
            return Array.Empty<BlockingEditorDialogInfo>();
        }

        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName("Unity");
        }
        catch
        {
            return Array.Empty<BlockingEditorDialogInfo>();
        }

        var results = new List<BlockingEditorDialogInfo>();
        foreach (var proc in processes)
        {
            using (proc)
            {
                string exePath;
                try
                {
                    exePath = proc.MainModule?.FileName ?? string.Empty;
                }
                catch
                {
                    exePath = string.Empty;
                }

                if (IsHubOrAuthHelperPath(exePath))
                {
                    continue;
                }

                var cmdLine = TryReadProcessCommandLine(proc.Id) ?? string.Empty;
                var args = SplitCommandLineArguments(cmdLine);
                if (args.Any(a => string.Equals(a, "-adb2", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var detected = TryInspectProcessWindow(proc);
                if (detected is not null)
                {
                    results.Add(detected);
                }
            }
        }

        return results;
    }

    /// <summary>
    /// 按窗口标题与响应状态分类是否为 Unity 阻塞弹窗或无响应状态（纯只读分类辅助方法）。
    /// </summary>
    public static BlockingEditorDialogInfo? ClassifyBlockingEditorWindow(
        int processId,
        string? windowTitle,
        bool isResponding)
    {
        var title = windowTitle?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(title))
        {
            foreach (var (keyword, kind, hint) in s_blockingDialogRules)
            {
                if (title.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                {
                    return new BlockingEditorDialogInfo(processId, title, kind, isResponding, hint);
                }
            }
        }

        if (!isResponding)
        {
            return new BlockingEditorDialogInfo(
                processId,
                title,
                "Unresponsive",
                false,
                "Unity Editor 主窗口当前无响应（Not Responding），可能卡死在同步加载、编译或模态对话框中。");
        }

        return null;
    }

    private static BlockingEditorDialogInfo? TryInspectProcessWindow(Process proc)
    {
        try
        {
            if (proc.HasExited)
            {
                return null;
            }

            var title = proc.MainWindowTitle ?? string.Empty;
            var responding = proc.Responding;
            return ClassifyBlockingEditorWindow(proc.Id, title, responding);
        }
        catch
        {
            return null;
        }
    }

    internal static List<HubUnityProjectInfo> DiscoverHubProjects(IReadOnlyList<RunningUnityEditorInfo> running)
    {
        var items = new List<HubUnityProjectInfo>();
        try
        {
            var hubProjectsFile = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "UnityHub",
                "projects-v1.json");
            if (!File.Exists(hubProjectsFile))
            {
                return items;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(hubProjectsFile));
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Object)
            {
                return items;
            }

            var runningByPath = running
                .GroupBy(r => r.ProjectPath, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            foreach (var prop in data.EnumerateObject())
            {
                var entry = prop.Value;
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var rawPath = entry.TryGetProperty("path", out var pathEl) && pathEl.ValueKind == JsonValueKind.String
                    ? pathEl.GetString()
                    : prop.Name;
                if (string.IsNullOrWhiteSpace(rawPath))
                {
                    continue;
                }

                string normalized;
                try
                {
                    normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawPath));
                }
                catch
                {
                    continue;
                }

                if (!Directory.Exists(normalized))
                {
                    continue;
                }

                var title = entry.TryGetProperty("title", out var titleEl) && titleEl.ValueKind == JsonValueKind.String
                    ? titleEl.GetString() ?? Path.GetFileName(normalized)
                    : Path.GetFileName(normalized);
                var version = entry.TryGetProperty("version", out var verEl) && verEl.ValueKind == JsonValueKind.String
                    ? verEl.GetString() ?? string.Empty
                    : string.Empty;
                var lastModText = string.Empty;
                if (entry.TryGetProperty("lastModified", out var lmEl))
                {
                    if (lmEl.ValueKind == JsonValueKind.Number && lmEl.TryGetInt64(out var ms))
                    {
                        lastModText = DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
                    }
                    else if (lmEl.ValueKind == JsonValueKind.String)
                    {
                        lastModText = lmEl.GetString() ?? string.Empty;
                    }
                }

                runningByPath.TryGetValue(normalized, out var match);
                items.Add(new HubUnityProjectInfo
                {
                    ProjectPath = normalized,
                    Title = title,
                    UnityVersion = version,
                    LastModifiedUtc = lastModText,
                    IsRunning = match is not null,
                    RunningPid = match?.ProcessId ?? 0,
                    InstalledPlugins = new List<string>()
                });
            }
        }
        catch
        {
            // Hub 文件缺失或损坏时返回空列表
        }

        return items
            .OrderByDescending(i => i.IsRunning)
            .ThenByDescending(i => i.LastModifiedUtc, StringComparer.Ordinal)
            .Take(25)
            .ToList();
    }

    private static void AddHubInstallRoots(string hubAppData, HashSet<string> roots)
    {
        foreach (var fileName in new[] { "secondaryInstallPath.json", "hubConfig.json" })
        {
            try
            {
                var path = Path.Combine(hubAppData, fileName);
                if (!File.Exists(path))
                {
                    continue;
                }

                var text = File.ReadAllText(path).Trim();
                if (text.StartsWith('"'))
                {
                    var scalar = JsonSerializer.Deserialize<string>(text);
                    if (!string.IsNullOrWhiteSpace(scalar) && Directory.Exists(scalar))
                    {
                        roots.Add(scalar);
                    }
                }
                else if (text.StartsWith('{'))
                {
                    using var doc = JsonDocument.Parse(text);
                    foreach (var key in new[] { "installPath", "secondaryInstallPath", "editorInstallPath" })
                    {
                        if (doc.RootElement.TryGetProperty(key, out var val)
                            && val.ValueKind == JsonValueKind.String)
                        {
                            var dir = val.GetString();
                            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                            {
                                roots.Add(dir);
                            }
                        }
                    }
                }
            }
            catch
            {
                // ignore malformed hub config
            }
        }
    }

    private static string ResolveExecutableForProject(
        IReadOnlyList<UnityInstallInfo> installed,
        string projectVersion,
        string preferredEditorPath)
    {
        if (!string.IsNullOrWhiteSpace(preferredEditorPath) && File.Exists(preferredEditorPath))
        {
            return Path.GetFullPath(preferredEditorPath);
        }

        if (!string.IsNullOrWhiteSpace(projectVersion))
        {
            var exact = installed.FirstOrDefault(e =>
                string.Equals(e.Version, projectVersion, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact.ExecutablePath;
            }

            var majorPrefix = projectVersion.Split('.').FirstOrDefault() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(majorPrefix))
            {
                var sameMajor = installed.FirstOrDefault(e =>
                    e.Version.StartsWith(majorPrefix + ".", StringComparison.OrdinalIgnoreCase));
                if (sameMajor is not null)
                {
                    return sameMajor.ExecutablePath;
                }
            }
        }

        return installed.FirstOrDefault()?.ExecutablePath ?? string.Empty;
    }

    private sealed record AkioLockInfo(int Pid, int Port, string ProjectPath, string UnityVersion);

    private static Dictionary<int, AkioLockInfo> ReadLiveAkioLockfiles()
    {
        var map = new Dictionary<int, AkioLockInfo>();
        try
        {
            var editorsDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".unity-cli",
                "editors");
            if (!Directory.Exists(editorsDir))
            {
                return map;
            }

            foreach (var file in Directory.EnumerateFiles(editorsDir, "*.json"))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file));
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    if (!root.TryGetProperty("pid", out var pidEl) || !pidEl.TryGetInt32(out var pid) || pid <= 0)
                    {
                        continue;
                    }

                    if (!IsProcessAlive(pid))
                    {
                        continue;
                    }

                    var port = root.TryGetProperty("port", out var portEl) && portEl.TryGetInt32(out var p) ? p : 0;
                    var proj = TryGetLockString(root, "projectPath", "project_path");
                    var ver = TryGetLockString(root, "unityVersion", "unity_version");
                    map[pid] = new AkioLockInfo(pid, port, proj, ver);
                }
                catch
                {
                    // skip stale or unreadable lockfile
                }
            }
        }
        catch
        {
            // ignore
        }

        return map;
    }

    private static string TryGetLockString(JsonElement root, string primaryKey, string fallbackKey)
    {
        if (root.TryGetProperty(primaryKey, out var el) && el.ValueKind == JsonValueKind.String)
        {
            return el.GetString() ?? string.Empty;
        }

        if (root.TryGetProperty(fallbackKey, out var fb) && fb.ValueKind == JsonValueKind.String)
        {
            return fb.GetString() ?? string.Empty;
        }

        return string.Empty;
    }

    private static int TryReadOfficialPipelinePort(string projectPath)
    {
        try
        {
            var portFile = Path.Combine(projectPath, "Library", "Pipeline", ".unity-pipeline-port");
            if (!File.Exists(portFile))
            {
                return 0;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(portFile));
            var root = doc.RootElement;
            if (!root.TryGetProperty("port", out var portEl) || !portEl.TryGetInt32(out var port) || port <= 0)
            {
                return 0;
            }

            if (root.TryGetProperty("lastHeartbeat", out var hbEl) && hbEl.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(hbEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var hb)
                && DateTimeOffset.UtcNow - hb > PipelineHeartbeatWindow)
            {
                return 0;
            }

            return port;
        }
        catch
        {
            return 0;
        }
    }

    public static bool IsProcessAlive(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsHubOrAuthHelperPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        return path.Contains("Unity Hub", StringComparison.OrdinalIgnoreCase)
               || path.Contains("UnityHub", StringComparison.OrdinalIgnoreCase)
               || path.EndsWith(@"\AppData\Local\Unity\bin\unity.exe", StringComparison.OrdinalIgnoreCase);
    }

    private static string InferVersionFromEditorPath(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return string.Empty;
        }

        try
        {
            var editorDir = Path.GetDirectoryName(exePath);
            var versionDir = editorDir is not null ? Path.GetDirectoryName(editorDir) : null;
            var folderName = versionDir is not null ? Path.GetFileName(versionDir) : string.Empty;
            if (LooksLikeUnityVersion(folderName))
            {
                return folderName;
            }

            var info = FileVersionInfo.GetVersionInfo(exePath);
            return info.ProductVersion ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool LooksLikeUnityVersion(string value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Length >= 5
        && char.IsDigit(value[0])
        && value.Contains('.', StringComparison.Ordinal);

    internal static string[] SplitCommandLineArguments(string commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return Array.Empty<string>();
        }

        var args = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < commandLine.Length; i++)
        {
            var ch = commandLine[i];
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (!inQuotes && char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    args.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(ch);
        }

        if (current.Length > 0)
        {
            args.Add(current.ToString());
        }

        return args.ToArray();
    }

    private static string ExtractProjectPathArgument(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "-projectPath", StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return string.Empty;
    }

    private static string NormalizePathOrEmpty(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch
        {
            return path.Trim();
        }
    }

    private static OperationResult<UnityEditorLaunchData> FailLaunch(string code, string message)
    {
        var result = new OperationResult<UnityEditorLaunchData>
        {
            Status = OperationStatus.Failed,
            Data = new UnityEditorLaunchData { Message = message }
        };
        result.Errors.Add(new KernelError
        {
            Code = code,
            Stage = "unity.editor.launch",
            Message = message,
            Retryable = false
        });
        return result;
    }

    private static string? TryReadProcessCommandLine(int pid)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            const int ProcessCommandLineInformation = 60;
            var status = NtQueryInformationProcess(handle, ProcessCommandLineInformation, IntPtr.Zero, 0, out var requiredBytes);
            if (requiredBytes <= 0)
            {
                return null;
            }

            var buffer = Marshal.AllocHGlobal(requiredBytes);
            try
            {
                status = NtQueryInformationProcess(handle, ProcessCommandLineInformation, buffer, requiredBytes, out _);
                if (status != 0)
                {
                    return null;
                }

                var unicode = Marshal.PtrToStructure<UnicodeString>(buffer);
                if (unicode.Buffer == IntPtr.Zero || unicode.Length == 0)
                {
                    return null;
                }

                return Marshal.PtrToStringUni(unicode.Buffer, unicode.Length / 2);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle,
        int processInformationClass,
        IntPtr processInformation,
        int processInformationLength,
        out int returnLength);
}
