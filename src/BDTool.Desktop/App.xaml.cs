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
                ProjectPath = projectPath
            });
            var capabilities = runtime.Capabilities
                .GetAsync(CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            // 审计查询只绑定用户明确选定的现有项目；工作目录只供旧 Shell 启动兼容。
            var query = explicitlyBound && Directory.Exists(runtime.ProjectPath) ? runtime.ActivityQuery : null;
            var ids = runtime.Catalog.GetAll().Select(operation => operation.Id).ToHashSet(StringComparer.Ordinal);
            shell = CreateShell(capabilities, runtime.ProjectPath, string.Empty, query, ids);
        }
        catch (Exception exception)
        {
            shell = CreateShell(
                new CapabilitySnapshot(),
                Path.GetFullPath(projectPath),
                exception.Message);
        }

        var window = new MainWindow
        {
            DataContext = shell
        };
        MainWindow = window;
        var capturePath = Environment.GetEnvironmentVariable("BDTOOL_CAPTURE_PATH");
        if (!string.IsNullOrWhiteSpace(capturePath))
        {
            WindowScreenshotRenderer.Capture(
                window,
                capturePath,
                width: 1440,
                height: 900);
            Shutdown();
            return;
        }

        window.Show();
    }

    private static ShellViewModel CreateShell(
        CapabilitySnapshot capabilities,
        string projectPath,
        string error,
        IActivityQuery? activityQuery = null,
        IReadOnlySet<string>? operationIds = null)
    {
        var unity = capabilities.Capabilities.TryGetValue("editor.status", out var ready) && ready
            ? "Editor 已连接"
            : "Editor 未连接";
        var provider = string.IsNullOrWhiteSpace(capabilities.ProviderId)
            ? "Provider 未就绪"
            : capabilities.ProviderId;
        return new ShellViewModel(
            new ModuleRegistry(StandardModules.Create(activityQuery, operationIds)),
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
