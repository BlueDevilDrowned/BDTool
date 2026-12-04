using System.Globalization;
using System.IO;
using System.Windows;
using BDTool.Composition;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Unity;
using BDTool.Core;
using BDTool.Desktop.VisualCapture;
using BDTool.Presentation.Modules;
using BDTool.Presentation.Navigation;
using BDTool.Presentation.ViewModels;
using Microsoft.Win32;

namespace BDTool.Desktop;

/// <summary>Desktop 组合入口。WPF 只绑定 Presentation，不直接访问 Provider。</summary>
public partial class App : System.Windows.Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var projectPath = ResolveProjectPath(e.Args, out var explicitlyBound);
        var providerId = ResolveProviderId(e.Args);

        // 启动时若未显式传入项目路径，优先自动关联已打开的 Unity Editor 项目。
        if (!explicitlyBound)
        {
            try
            {
                var probeRuntime = BDToolComposition.Create(new BDToolCompositionOptions
                {
                    ProjectPath = projectPath,
                    EditorProvider = providerId
                });
                if (probeRuntime.UnityEnvironment is not null)
                {
                    var discover = probeRuntime.UnityEnvironment
                        .DiscoverAsync(projectPath, includeHubProjects: false, CancellationToken.None)
                        .GetAwaiter()
                        .GetResult();
                    if (discover.Data.RunningEditors.Count > 0)
                    {
                        projectPath = discover.Data.RunningEditors[0].ProjectPath;
                        explicitlyBound = true;
                    }
                }
            }
            catch
            {
                // 自动关联探测失败时保留默认目录启动。
            }
        }

        ShellViewModel shell = null!;
        shell = BuildInitialShell(projectPath, providerId, explicitlyBound, () => shell);

        var overrideTheme = Environment.GetEnvironmentVariable("BDTOOL_CAPTURE_THEME");
        if (!string.IsNullOrWhiteSpace(overrideTheme))
        {
            ApplyTheme(overrideTheme);
        }

        var captureModule = Environment.GetEnvironmentVariable("BDTOOL_CAPTURE_MODULE");
        if (!string.IsNullOrWhiteSpace(captureModule))
        {
            var match = shell.NavigationItems.FirstOrDefault(n =>
                string.Equals(n.Id, captureModule, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                shell.SelectedNavigation = match;
            }
        }

        var window = new MainWindow
        {
            DataContext = shell
        };
        MainWindow = window;
        var capturePath = Environment.GetEnvironmentVariable("BDTOOL_CAPTURE_PATH");
        if (!string.IsNullOrWhiteSpace(capturePath))
        {
            if (shell.CurrentPage is IRefreshablePage refreshable)
            {
                var frame = new System.Windows.Threading.DispatcherFrame();
                _ = refreshable.RefreshAsync().ContinueWith(
                    _ => Dispatcher.BeginInvoke(new Action(() => frame.Continue = false)),
                    TaskScheduler.Default);
                System.Windows.Threading.Dispatcher.PushFrame(frame);
            }

            if (!string.IsNullOrWhiteSpace(overrideTheme))
            {
                ApplyTheme(overrideTheme);
            }

            var width = ParseEnvInt("BDTOOL_CAPTURE_WIDTH", 1440);
            var height = ParseEnvInt("BDTOOL_CAPTURE_HEIGHT", 900);
            var dpi = ParseEnvInt("BDTOOL_CAPTURE_DPI", 96);
            WindowScreenshotRenderer.Capture(
                window,
                capturePath,
                width: width,
                height: height,
                dpi: dpi);
            Shutdown();
            return;
        }

        window.Show();
    }

    private ShellViewModel BuildInitialShell(
        string projectPath,
        string providerId,
        bool explicitlyBound,
        Func<ShellViewModel?> getShell)
    {
        try
        {
            var (runtime, capabilities, ports, unityStatus, providerStatus) = CreateRuntimeContext(
                projectPath,
                providerId,
                explicitlyBound,
                getShell);
            var bound = explicitlyBound && Directory.Exists(runtime.ProjectPath);
            var query = bound ? runtime.ActivityQuery : null;
            var ids = runtime.Catalog.GetAll().Select(operation => operation.Id).ToHashSet(StringComparer.Ordinal);
            var shell = new ShellViewModel(
                new ModuleRegistry(StandardModules.Create(query, ids, ports, includeWorkbench: true)),
                capabilities,
                runtime.ProjectPath,
                unityStatus,
                providerStatus,
                string.Empty,
                ports);

            if (bound)
            {
                TryApplySavedTheme(runtime);
            }

            return shell;
        }
        catch (Exception exception)
        {
            return new ShellViewModel(
                new ModuleRegistry(StandardModules.Create()),
                new CapabilitySnapshot(),
                Path.GetFullPath(projectPath),
                "Editor 未连接",
                providerId,
                exception.Message);
        }
    }

    private (
        BDToolRuntime Runtime,
        CapabilitySnapshot Capabilities,
        DesktopModulePorts Ports,
        string UnityStatus,
        string ProviderStatus)
        CreateRuntimeContext(
            string projectPath,
            string providerId,
            bool explicitlyBound,
            Func<ShellViewModel?> getShell)
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = projectPath,
            EditorProvider = providerId
        });
        var capabilities = runtime.Capabilities
            .GetAsync(CancellationToken.None)
            .GetAwaiter()
            .GetResult();
        var bound = explicitlyBound && Directory.Exists(runtime.ProjectPath);
        var unityStatus = ResolveUnityStatusText(runtime, capabilities);
        var providerStatus = string.IsNullOrWhiteSpace(capabilities.ProviderId)
            ? providerId
            : capabilities.ProviderId;

        var ports = new DesktopModulePorts
        {
            ProjectPath = runtime.ProjectPath,
            ExplicitlyBound = bound,
            ActiveProviderId = providerId,
            Gateway = runtime.Gateway,
            Catalog = runtime.Catalog,
            CapabilityRegistry = runtime.CapabilityRegistry,
            ArtifactCatalog = runtime.ArtifactCatalog,
            FormationService = runtime.Formation,
            CodexStatusQuery = runtime.CodexStatus,
            SettingsStore = runtime.Settings,
            JobStore = runtime.JobStore,
            TraceStore = runtime.TraceStore,
            UnityEnvironment = runtime.UnityEnvironment,
            UnityPackages = runtime.UnityPackages,
            ModelProfiles = runtime.ModelProfiles,
            AgentWorkbench = runtime.AgentWorkbench,
            OnThemeChanged = ApplyTheme,
            OnActivityRecorded = (id, op, status, detail) =>
                Dispatcher.BeginInvoke(() => getShell()?.RecordUiSessionActivity(id, op, status, detail)),
            OnNavigateToModule = (moduleId, activityId) =>
                Dispatcher.BeginInvoke(() => getShell()?.NavigateToModule(moduleId, activityId)),
            OnBrowseProjectFolderAsync = () =>
            {
                var dialog = new OpenFolderDialog
                {
                    Title = "选择 Unity 项目根目录",
                    Multiselect = false
                };
                return Task.FromResult(dialog.ShowDialog(MainWindow) == true ? dialog.FolderName : null);
            },
            OnSwitchProjectAsync = (nextPath, nextProvider) => SwitchShellRuntimeAsync(getShell(), nextPath, nextProvider),
            OnCodexActionAsync = action => ExecuteCodexActionAsync(runtime.ProjectPath, action)
        };

        return (runtime, capabilities, ports, unityStatus, providerStatus);
    }

    private Task SwitchShellRuntimeAsync(ShellViewModel? shell, string nextPath, string nextProvider)
    {
        if (shell is null)
        {
            return Task.CompletedTask;
        }

        var normalizedPath = Path.GetFullPath(nextPath);
        var normalizedProvider = string.IsNullOrWhiteSpace(nextProvider) ? "akio" : nextProvider.Trim().ToLowerInvariant();
        var (runtime, capabilities, ports, unityStatus, providerStatus) = CreateRuntimeContext(
            normalizedPath,
            normalizedProvider,
            explicitlyBound: true,
            () => shell);

        var bound = Directory.Exists(runtime.ProjectPath);
        var query = bound ? runtime.ActivityQuery : null;
        var ids = runtime.Catalog.GetAll().Select(operation => operation.Id).ToHashSet(StringComparer.Ordinal);
        if (bound)
        {
            TryApplySavedTheme(runtime);
        }

        shell.RebindRuntime(
            new ModuleRegistry(StandardModules.Create(query, ids, ports, includeWorkbench: true)),
            capabilities,
            runtime.ProjectPath,
            unityStatus,
            providerStatus,
            ports);
        return Task.CompletedTask;
    }

    private static async Task<string> ExecuteCodexActionAsync(string projectPath, string action)
    {
        switch (action)
        {
            case "skills":
            {
                var res = BDToolComposition.InstallProjectSkills(projectPath, null, BDToolIdentity.Version);
                return res.Status == OperationStatus.Completed
                    ? $"Skills 安装成功（共 {res.Data.Skills.Count} 项）"
                    : res.Errors.FirstOrDefault()?.Message ?? "Skills 安装失败";
            }
            case "agents":
            {
                var res = BDToolComposition.InstallProjectAgentProfiles(projectPath, null, BDToolIdentity.Version);
                return res.Status == OperationStatus.Completed
                    ? $"Agent Profiles 安装成功（共 {res.Data.Profiles.Count} 项）"
                    : res.Errors.FirstOrDefault()?.Message ?? "Agent Profiles 安装失败";
            }
            case "codex-mcp":
            {
                var res = await BDToolComposition.ApplyProjectCodexMcpAsync(projectPath, CancellationToken.None);
                return res.Status == OperationStatus.Completed
                    ? (res.Data.HasChanges ? "已更新 .codex/config.toml MCP 注册" : ".codex/config.toml 已是最新")
                    : res.Errors.FirstOrDefault()?.Message ?? "写入 .codex/config.toml 失败";
            }
            case "mcp-json":
            {
                var res = await BDToolComposition.ApplyProjectMcpJsonAsync(projectPath, CancellationToken.None);
                return res.Status == OperationStatus.Completed
                    ? (res.Data.HasChanges ? "已更新 .mcp.json MCP 注册" : ".mcp.json 已是最新")
                    : res.Errors.FirstOrDefault()?.Message ?? "写入 .mcp.json 失败";
            }
            default:
                return "未知 Codex 操作：" + action;
        }
    }

    private static string ResolveUnityStatusText(BDToolRuntime runtime, CapabilitySnapshot capabilities)
    {
        try
        {
            if (runtime.UnityEnvironment is not null)
            {
                var discover = runtime.UnityEnvironment
                    .DiscoverAsync(runtime.ProjectPath, includeHubProjects: false, CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();
                var running = discover.Data.RunningEditors.FirstOrDefault(r =>
                    string.Equals(r.ProjectPath, runtime.ProjectPath.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));
                if (running is not null)
                {
                    return $"已运行 PID {running.ProcessId} ({running.UnityVersion})";
                }

                if (!string.IsNullOrWhiteSpace(discover.Data.CurrentProjectUnityVersion))
                {
                    return $"未运行 ({discover.Data.CurrentProjectUnityVersion})";
                }
            }
        }
        catch
        {
            // fallback to static capability check
        }

        return capabilities.Capabilities.TryGetValue("editor.status", out var ready) && ready
            ? "Provider 就绪（Editor 未运行）"
            : "Editor 未连接";
    }

    private void TryApplySavedTheme(BDToolRuntime runtime)
    {
        try
        {
            var savedSettings = runtime.Settings.ReadAsync(CancellationToken.None).GetAwaiter().GetResult();
            if (savedSettings.Data.Exists)
            {
                ApplyTheme(savedSettings.Data.Theme);
            }
        }
        catch
        {
            // 设置读取失败时保留当前主题。
        }
    }

    private void ApplyTheme(string theme)
    {
        var source = string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase)
            ? new Uri("Themes/Light.xaml", UriKind.Relative)
            : new Uri("Themes/Dark.xaml", UriKind.Relative);
        var merged = Resources.MergedDictionaries;
        if (merged.Count > 0)
        {
            merged[0] = new ResourceDictionary { Source = source };
        }
    }

    private static int ParseEnvInt(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var val) && val > 0
            ? val
            : fallback;

    private static string ResolveProviderId(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, "--provider", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
            {
                return args[i + 1];
            }

            if (arg.StartsWith("--provider=", StringComparison.OrdinalIgnoreCase))
            {
                return arg["--provider=".Length..];
            }
        }

        return Environment.GetEnvironmentVariable("BDTOOL_EDITOR_PROVIDER") ?? "akio";
    }

    private static string ResolveProjectPath(IReadOnlyList<string> args, out bool explicitlyBound)
    {
        var configured = Environment.GetEnvironmentVariable("BDTOOL_PROJECT_PATH");
        if (string.IsNullOrWhiteSpace(configured))
        {
            for (var i = 0; i < args.Count; i++)
            {
                var arg = args[i];
                if (string.Equals(arg, "--project", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
                {
                    configured = args[i + 1];
                    break;
                }

                if (arg.StartsWith("--project=", StringComparison.OrdinalIgnoreCase))
                {
                    configured = arg["--project=".Length..];
                    break;
                }

                if (string.Equals(arg, "--provider", StringComparison.OrdinalIgnoreCase))
                {
                    i++;
                    continue;
                }

                if (!arg.StartsWith("-", StringComparison.Ordinal))
                {
                    configured = arg;
                    break;
                }
            }
        }

        explicitlyBound = !string.IsNullOrWhiteSpace(configured);
        return Path.GetFullPath(string.IsNullOrWhiteSpace(configured)
            ? Directory.GetCurrentDirectory()
            : configured);
    }
}
