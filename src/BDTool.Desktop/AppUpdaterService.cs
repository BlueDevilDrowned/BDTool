using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using Velopack;
using Velopack.Sources;

namespace BDTool.Desktop;

/// <summary>
/// Stage 19 客户端本体持续更新服务（Velopack + GitHub Releases）：
/// 负责检查客户端新版本、回传下载进度并在应用重启前优雅释放工作台网关。
/// </summary>
internal sealed class AppUpdaterService : IDisposable
{
    private const string DefaultGitHubRepoUrl = "https://github.com/BlueDevilDrowned/BDTool";

    private readonly Action<string> _postWebMessageJson;
    private readonly Func<Task> _prepareForRestartAsync;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private UpdateManager? _manager;
    private UpdateInfo? _pendingUpdate;
    private int _lastReportedProgress = -1;

    public AppUpdaterService(Action<string> postWebMessageJson, Func<Task> prepareForRestartAsync)
    {
        _postWebMessageJson = postWebMessageJson ?? throw new ArgumentNullException(nameof(postWebMessageJson));
        _prepareForRestartAsync = prepareForRestartAsync ?? throw new ArgumentNullException(nameof(prepareForRestartAsync));
    }

    public string CurrentVersion => ResolveCurrentVersion();

    public async Task HandleActionAsync(string? action)
    {
        switch (action)
        {
            case "check":
                await CheckAsync(_lifetime.Token).ConfigureAwait(false);
                break;

            case "apply":
                await ApplyAsync(_lifetime.Token).ConfigureAwait(false);
                break;
        }
    }

    private async Task CheckAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var manager = TryEnsureManager(out var overrideConfigured);
            var currentVersion = ResolveCurrentVersion(manager);
            if (manager is null || (!manager.IsInstalled && !overrideConfigured))
            {
                PostUpdateState("unavailable");
                PostUpdateStatus(currentVersion, "uninstalled", message: "当前为未打包运行态，安装发布版后可自动接收客户端更新。");
                return;
            }

            PostUpdateStatus(currentVersion, "checking");
            var update = await manager.CheckForUpdatesAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            _pendingUpdate = update;

            if (update is null)
            {
                PostUpdateState("unavailable");
                PostUpdateStatus(currentVersion, "upToDate", latestVersion: currentVersion, message: $"当前已是最新版本 v{currentVersion}");
                return;
            }

            var targetVersion = update.TargetFullRelease.Version.ToString();
            PostUpdateState("available", targetVersion);
            PostUpdateStatus(
                currentVersion,
                "available",
                latestVersion: targetVersion,
                releaseNotes: update.TargetFullRelease.NotesMarkdown);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("App update check failed: {0}", ex.Message);
            PostUpdateState("unavailable");
            PostUpdateStatus(CurrentVersion, "error", error: ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ApplyAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? knownVersion = _pendingUpdate?.TargetFullRelease.Version.ToString();
        try
        {
            var manager = TryEnsureManager(out var overrideConfigured);
            var currentVersion = ResolveCurrentVersion(manager);
            if (manager is null || (!manager.IsInstalled && !overrideConfigured))
            {
                PostUpdateState("unavailable");
                PostUpdateStatus(currentVersion, "uninstalled", message: "当前为未打包运行态，无法执行原地重启更新。");
                return;
            }

            var update = _pendingUpdate ?? await manager.CheckForUpdatesAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            if (update is null)
            {
                _pendingUpdate = null;
                PostUpdateState("unavailable");
                PostUpdateStatus(currentVersion, "upToDate", latestVersion: currentVersion, message: $"当前已是最新版本 v{currentVersion}");
                return;
            }

            _pendingUpdate = update;
            knownVersion = update.TargetFullRelease.Version.ToString();
            _lastReportedProgress = 0;
            PostUpdateState("downloading", knownVersion, progress: 0);
            PostUpdateStatus(currentVersion, "downloading", latestVersion: knownVersion, progress: 0);

            await manager.DownloadUpdatesAsync(
                update,
                progress =>
                {
                    var clamped = Math.Clamp(progress, 0, 100);
                    if (clamped != _lastReportedProgress)
                    {
                        _lastReportedProgress = clamped;
                        PostUpdateState("downloading", knownVersion, progress: clamped);
                        PostUpdateStatus(currentVersion, "downloading", latestVersion: knownVersion, progress: clamped);
                    }
                },
                cancellationToken).ConfigureAwait(false);

            PostUpdateState("restarting", knownVersion);
            PostUpdateStatus(currentVersion, "restarting", latestVersion: knownVersion, progress: 100);

            await _prepareForRestartAsync().ConfigureAwait(false);
            manager.ApplyUpdatesAndRestart(update.TargetFullRelease);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("App update apply failed: {0}", ex.Message);
            if (!string.IsNullOrWhiteSpace(knownVersion))
            {
                PostUpdateState("available", knownVersion, error: ex.Message);
            }
            else
            {
                PostUpdateState("unavailable");
            }

            PostUpdateStatus(CurrentVersion, "error", latestVersion: knownVersion, error: ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    private UpdateManager? TryEnsureManager(out bool overrideConfigured)
    {
        var customSource = Environment.GetEnvironmentVariable("BDTOOL_UPDATE_SOURCE");
        overrideConfigured = !string.IsNullOrWhiteSpace(customSource);
        if (_manager is not null)
        {
            return _manager;
        }

        try
        {
            IUpdateSource source;
            if (overrideConfigured)
            {
                var trimmed = customSource!.Trim();
                source = Directory.Exists(trimmed)
                    ? new SimpleFileSource(new DirectoryInfo(trimmed))
                    : new GithubSource(trimmed, null, prerelease: false);
            }
            else
            {
                var repoUrl = Environment.GetEnvironmentVariable("BDTOOL_UPDATE_REPO");
                source = new GithubSource(
                    string.IsNullOrWhiteSpace(repoUrl) ? DefaultGitHubRepoUrl : repoUrl.Trim(),
                    accessToken: null,
                    prerelease: false);
            }

            _manager = new UpdateManager(source);
            return _manager;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("Velopack UpdateManager init failed: {0}", ex.Message);
            return null;
        }
    }

    private static string ResolveCurrentVersion(UpdateManager? manager = null)
    {
        if (manager?.IsInstalled == true && manager.CurrentVersion is not null)
        {
            return manager.CurrentVersion.ToString();
        }

        var assembly = typeof(AppUpdaterService).Assembly;
        var infoAttr = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoAttr))
        {
            var plusIndex = infoAttr.IndexOf('+');
            return plusIndex > 0 ? infoAttr[..plusIndex] : infoAttr;
        }

        return assembly.GetName().Version?.ToString(3) ?? "1.3.0";
    }

    private void PostUpdateState(string phase, string? version = null, int? progress = null, string? error = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["type"] = "appUpdate",
            ["phase"] = phase
        };
        if (version is not null) payload["version"] = version;
        if (progress is not null) payload["progress"] = progress;
        if (!string.IsNullOrWhiteSpace(error)) payload["error"] = error;
        _postWebMessageJson(JsonSerializer.Serialize(payload));
    }

    private void PostUpdateStatus(
        string currentVersion,
        string status,
        string? latestVersion = null,
        int? progress = null,
        string? releaseNotes = null,
        string? message = null,
        string? error = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["type"] = "appUpdateStatus",
            ["currentVersion"] = currentVersion,
            ["status"] = status
        };
        if (latestVersion is not null) payload["latestVersion"] = latestVersion;
        if (progress is not null) payload["progress"] = progress;
        if (!string.IsNullOrWhiteSpace(releaseNotes)) payload["releaseNotes"] = releaseNotes;
        if (!string.IsNullOrWhiteSpace(message)) payload["message"] = message;
        if (!string.IsNullOrWhiteSpace(error)) payload["error"] = error;
        _postWebMessageJson(JsonSerializer.Serialize(payload));
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
        _gate.Dispose();
    }
}
