using System.Globalization;
using System.IO;
using System.Windows;
using BDTool.Composition;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Capabilities;
using BDTool.Desktop.VisualCapture;
using BDTool.Presentation.Modules;
using BDTool.Presentation.Navigation;
using BDTool.Presentation.ViewModels;

namespace BDTool.Desktop;

/// <summary>Desktop 组合入口。WPF 只绑定 Presentation，不直接访问 Provider。</summary>
public partial class App : System.Windows.Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var projectPath = ResolveProjectPath(e.Args, out var explicitlyBound);
        ShellViewModel shell;
        try
        {
            var runtime = BDToolComposition.Create(new BDToolCompositionOptions
            {
                ProjectPath = projectPath,
                EditorProvider = Environment.GetEnvironmentVariable("BDTOOL_EDITOR_PROVIDER") ?? "akio"
            });
            var capabilities = runtime.Capabilities
                .GetAsync(CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            // 审计查询只绑定用户明确选定的现有项目；工作目录只供旧 Shell 启动兼容。
            var bound = explicitlyBound && Directory.Exists(runtime.ProjectPath);
            var query = bound ? runtime.ActivityQuery : null;
            var ids = runtime.Catalog.GetAll().Select(operation => operation.Id).ToHashSet(StringComparer.Ordinal);
            ShellViewModel? createdShell = null;
            var ports = new DesktopModulePorts
            {
                ProjectPath = runtime.ProjectPath,
                ExplicitlyBound = bound,
                Gateway = runtime.Gateway,
                Catalog = runtime.Catalog,
                CapabilityRegistry = runtime.CapabilityRegistry,
                ArtifactCatalog = runtime.ArtifactCatalog,
                FormationService = runtime.Formation,
                CodexStatusQuery = runtime.CodexStatus,
                SettingsStore = runtime.Settings,
                JobStore = runtime.JobStore,
                TraceStore = runtime.TraceStore,
                OnThemeChanged = ApplyTheme,
                OnActivityRecorded = (id, op, status, detail) =>
                    Dispatcher.BeginInvoke(() => createdShell?.RecordUiSessionActivity(id, op, status, detail))
            };
            createdShell = CreateShell(capabilities, runtime.ProjectPath, string.Empty, query, ids, ports);
            shell = createdShell;

            if (bound)
            {
                try
                {
                    var savedSettings = runtime.Settings.ReadAsync(CancellationToken.None).GetAwaiter().GetResult();
                    ApplyTheme(savedSettings.Data.Theme);
                }
                catch
                {
                    // 设置读取失败时保留默认 Dark 主题。
                }
            }
        }
        catch (Exception exception)
        {
            shell = CreateShell(
                new CapabilitySnapshot(),
                Path.GetFullPath(projectPath),
                exception.Message);
        }

        var overrideTheme = Environment.GetEnvironmentVariable("BDTOOL_CAPTURE_THEME");
        if (!string.IsNullOrWhiteSpace(overrideTheme))
        {
            ApplyTheme(overrideTheme);
        }

        var captureModule = Environment.GetEnvironmentVariable("BDTOOL_CAPTURE_MODULE");
        if (!string.IsNullOrWhiteSpace(captureModule))
        {
            var match = shell.NavigationItems.FirstOrDefault(n => string.Equals(n.Id, captureModule, StringComparison.OrdinalIgnoreCase));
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
                _ = refreshable.RefreshAsync().ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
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

    private static ShellViewModel CreateShell(
        CapabilitySnapshot capabilities,
        string projectPath,
        string error,
        IActivityQuery? activityQuery = null,
        IReadOnlySet<string>? operationIds = null,
        DesktopModulePorts? ports = null)
    {
        var unity = capabilities.Capabilities.TryGetValue("editor.status", out var ready) && ready
            ? "Editor 已连接"
            : "Editor 未连接";
        var provider = string.IsNullOrWhiteSpace(capabilities.ProviderId)
            ? "Provider 未就绪"
            : capabilities.ProviderId;
        return new ShellViewModel(
            new ModuleRegistry(StandardModules.Create(activityQuery, operationIds, ports)),
            capabilities,
            projectPath,
            unity,
            provider,
            error);
    }

    private static string ResolveProjectPath(IReadOnlyList<string> args, out bool explicitlyBound)
    {
        var configured = !string.IsNullOrWhiteSpace(
                Environment.GetEnvironmentVariable("BDTOOL_PROJECT_PATH"))
            ? Environment.GetEnvironmentVariable("BDTOOL_PROJECT_PATH")
            : args.FirstOrDefault();
        explicitlyBound = !string.IsNullOrWhiteSpace(configured);
        return Path.GetFullPath(string.IsNullOrWhiteSpace(configured)
            ? Directory.GetCurrentDirectory()
            : configured);
    }
}
