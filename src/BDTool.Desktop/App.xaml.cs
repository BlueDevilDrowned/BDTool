using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using BDTool.Composition;
using BDTool.Core;
using BDTool.Orchestration.Workbench;
using Microsoft.Win32;
using Velopack;

namespace BDTool.Desktop;

/// <summary>Desktop 组合入口。托管 WebView2 工作台与本地回环网关。</summary>
public partial class App : System.Windows.Application
{
    private WorkbenchLoopbackGateway? _gateway;

    protected override void OnStartup(StartupEventArgs e)
    {
        VelopackApp.Build().SetArgs(e.Args).Run();
        base.OnStartup(e);
        _ = StartWorkbenchAsync(e);
    }

    private async Task StartWorkbenchAsync(StartupEventArgs e)
    {
        try
        {
            await StartWorkbenchCoreAsync(e);
        }
        catch (Exception ex)
        {
            Trace.TraceError("Desktop startup failed: {0}", ex);
            System.Windows.MessageBox.Show(
                $"BDTool Studio 启动失败：{ex.Message}",
                "BDTool Studio",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private async Task StartWorkbenchCoreAsync(StartupEventArgs e)
    {

        var projectPath = ResolveProjectPath(e.Args, out var explicitlyBound);
        var providerId = ResolveProviderId(e.Args);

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
                    var discover = await probeRuntime.UnityEnvironment
                        .DiscoverAsync(projectPath, includeHubProjects: false, CancellationToken.None)
                        .ConfigureAwait(true);
                    if (discover.Data.RunningEditors.Count > 0)
                    {
                        projectPath = discover.Data.RunningEditors[0].ProjectPath;
                    }
                }
            }
            catch
            {
                // 自动关联探测失败时保留默认目录启动。
            }
        }

        var dataRoot = BDToolDataPaths.ResolveDefaultDataDirectory(Environment.GetEnvironmentVariable(BDToolDataPaths.DataDirectoryEnvVar));
        _gateway = BDToolComposition.CreateWorkbenchGateway(new WorkbenchGatewayOptions
        {
            InitialProjectPath = projectPath,
            InitialProviderId = providerId,
            DataRoot = dataRoot,
            StorageRoot = Environment.GetEnvironmentVariable(BDToolDataPaths.WorkbenchStorageEnvVar),
            StaticWebRoot = ResolveStaticWebRoot(),
            PickFolderAsync = _ => Dispatcher.InvokeAsync(() =>
            {
                var dialog = new OpenFolderDialog
                {
                    Title = "选择项目或要连接的文件夹",
                    Multiselect = false
                };
                return dialog.ShowDialog(MainWindow) == true ? dialog.FolderName : null;
            }).Task,
            PickFilesAsync = _ => Dispatcher.InvokeAsync<IReadOnlyList<string>?>(() =>
            {
                var dialog = new OpenFileDialog
                {
                    Title = "选择要连接到对话的文件或图片",
                    Multiselect = true,
                    CheckFileExists = true,
                    Filter = "所有文件 (*.*)|*.*|图片 (*.png;*.jpg;*.jpeg;*.webp;*.gif)|*.png;*.jpg;*.jpeg;*.webp;*.gif|代码与文档 (*.cs;*.ts;*.tsx;*.js;*.json;*.md;*.txt;*.yaml;*.yml;*.shader;*.xml;*.log)|*.cs;*.ts;*.tsx;*.js;*.json;*.md;*.txt;*.yaml;*.yml;*.shader;*.xml;*.log"
                };
                return dialog.ShowDialog(MainWindow) == true ? dialog.FileNames : null;
            }).Task,
            OnThemeChanged = theme => Dispatcher.BeginInvoke(() => ApplyTheme(theme)),
            OpenDirectory = path =>
            {
                try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
            },
            RequestRestartAsync = () => Dispatcher.InvokeAsync(() =>
            {
                var exePath = Environment.ProcessPath;
                _gateway?.Dispose();
                _gateway = null;
                if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
                {
                    Process.Start(new ProcessStartInfo(exePath) { UseShellExecute = true });
                }
                Shutdown(0);
            }).Task
        });

        var overrideTheme = Environment.GetEnvironmentVariable("BDTOOL_CAPTURE_THEME");
        ApplyTheme(!string.IsNullOrWhiteSpace(overrideTheme) ? overrideTheme : _gateway.ReadTheme());

        var window = new MainWindow(_gateway, ApplyTheme, PrepareForUpdateRestartAsync);
        MainWindow = window;

        var capturePath = Environment.GetEnvironmentVariable("BDTOOL_CAPTURE_PATH");
        if (!string.IsNullOrWhiteSpace(capturePath))
        {
            window.Width = ParseEnvInt("BDTOOL_CAPTURE_WIDTH", 1440);
            window.Height = ParseEnvInt("BDTOOL_CAPTURE_HEIGHT", 900);
            window.Left = -32000;
            window.Top = -32000;
            window.ShowInTaskbar = false;
            window.Show();
            try
            {
                await window.InitializeAndCaptureAsync(
                    capturePath,
                    overrideTheme,
                    Environment.GetEnvironmentVariable("BDTOOL_CAPTURE_SCRIPT"));
            }
            finally
            {
                Shutdown();
            }
            return;
        }

        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _gateway?.Dispose();
        _gateway = null;
        base.OnExit(e);
    }

    private Task PrepareForUpdateRestartAsync() =>
        Dispatcher.InvokeAsync(() =>
        {
            _gateway?.Dispose();
            _gateway = null;
        }).Task;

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

    private static string ResolveStaticWebRoot()
    {
        var explicitRoot = Environment.GetEnvironmentVariable("BDTOOL_WEB_ROOT");
        if (!string.IsNullOrWhiteSpace(explicitRoot) && Directory.Exists(explicitRoot))
        {
            return Path.GetFullPath(explicitRoot);
        }

        var outputWeb = Path.Combine(AppContext.BaseDirectory, "web");
        if (Directory.Exists(outputWeb))
        {
            return outputWeb;
        }

        var repoWebDist = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "BDTool.Web", "dist"));
        return Directory.Exists(repoWebDist) ? repoWebDist : outputWeb;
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

        return "akio";
    }

    private static string ResolveProjectPath(IReadOnlyList<string> args, out bool explicitlyBound)
    {
        explicitlyBound = false;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, "--project", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
            {
                explicitlyBound = true;
                return Path.GetFullPath(args[i + 1]);
            }

            if (arg.StartsWith("--project=", StringComparison.OrdinalIgnoreCase))
            {
                explicitlyBound = true;
                return Path.GetFullPath(arg["--project=".Length..]);
            }
        }

        return Directory.GetCurrentDirectory();
    }
}
