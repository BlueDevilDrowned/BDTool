using System.Collections.Concurrent;
using System.Text.Json;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Plugins;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Unity;
using BDTool.Core.Unity;
using BDTool.Orchestration.Workbench;

namespace BDTool.Orchestration.Plugins.BuiltIn;

/// <summary>
/// Unity 工程与操作插件（bdtool.unity）：
/// 封装 Unity Editor 发现/启动、Akio/Official Provider 切换、UPM 包管理、71 项 Catalog 操作与 Activity/Artifacts 审计。
/// </summary>
public sealed class UnityWorkbenchPlugin : IWorkbenchPlugin, IDisposable
{
    public const string PluginId = "bdtool.unity";
    private static readonly TimeSpan MonitorInterval = TimeSpan.FromSeconds(4);

    private readonly object _monitorGate = new();
    private readonly ConcurrentDictionary<string, byte> _watchedWorkspaces = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LiveUnitySnapshot> _lastLiveSnapshots = new(StringComparer.Ordinal);
    private CancellationTokenSource? _monitorCts;
    private Task? _monitorTask;
    private bool _disposed;

    private sealed record LiveUnitySnapshot(
        string EditorState,
        int Errors,
        int Warnings,
        int Logs,
        bool? Compiling,
        bool? CompilationFailed,
        string DialogKey);

    public PluginManifest Manifest { get; } = new()
    {
        Id = PluginId,
        Name = "Unity 工程与操作套件",
        Version = "1.0.0",
        Description = "Unity 编辑器自动发现与启动、Akio/Official 双轨 Provider 切换、UPM 插件管理、全量 Catalog 工程操作执行与 Activity/产物审计。",
        Author = "BDTool",
        Category = PluginCategories.Engine,
        CoreRequired = false,
        DefaultEnabled = true,
        Icon = "cpu",
        Permissions = new List<string> { "workspace.read", "workspace.write", "unity.editor", "operations.execute", "ui.slot" },
        Slots = new List<string> { "header.pills", "inspector.tabs", "contextMenu.contributions", "composer.quickActions" },
        SourceKind = PluginSourceKinds.BuiltIn
    };

    public async Task<PluginRouteResult?> TryHandleAsync(PluginHttpContext ctx, CancellationToken cancellationToken)
    {
        var method = ctx.Method;
        var host = ctx.Host;
        var query = ctx.Query;

        if (ctx.SubParts is ["artifacts", "by-path", "content"] && method == "GET")
        {
            await ServeArtifactByPathAsync(ctx, query["relativePath"], query["workspaceId"], cancellationToken).ConfigureAwait(false);
            return new PluginRouteResult(200, null, ResponseAlreadyWritten: true);
        }

        if (ctx.SubParts is ["artifacts", var artifactId, "content"] && method == "GET")
        {
            await ServeArtifactContentAsync(ctx, artifactId, query["workspaceId"], cancellationToken).ConfigureAwait(false);
            return new PluginRouteResult(200, null, ResponseAlreadyWritten: true);
        }

        switch (ctx.SubParts)
        {
            case ["unity", "status"] when method == "GET":
                EnsureLiveMonitor(host, query["workspaceId"]);
                return new PluginRouteResult(200, await ReadUnityStatusAsync(host, query["workspaceId"], cancellationToken).ConfigureAwait(false));

            case ["unity", "console"] when method == "GET":
                EnsureLiveMonitor(host, query["workspaceId"]);
                return new PluginRouteResult(200, await ReadUnityConsoleAsync(
                    host,
                    query["workspaceId"],
                    query["level"],
                    int.TryParse(query["tail"], out var tailCount) ? tailCount : 20,
                    cancellationToken).ConfigureAwait(false));

            case ["unity", "launch"] when method == "POST":
                var launchBody = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                return new PluginRouteResult(200, await LaunchUnityAsync(
                    ctx,
                    PluginHttpContext.OptionalText(launchBody, "workspaceId"),
                    PluginHttpContext.OptionalText(launchBody, "editorPath"),
                    PluginHttpContext.OptionalBool(launchBody, "dryRun") ?? false,
                    cancellationToken).ConfigureAwait(false));

            case ["unity", "setup-plugins"] when method == "POST":
                var setupBody = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                return new PluginRouteResult(200, await SetupUnityPluginsAsync(ctx, setupBody, cancellationToken).ConfigureAwait(false));

            case ["unity", "packages", "install"] when method == "POST":
                var pkgInstallBody = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                return new PluginRouteResult(200, await InstallUnityPackageAsync(ctx, pkgInstallBody, cancellationToken).ConfigureAwait(false));

            case ["unity", "packages", "remove"] when method == "POST":
                var pkgRemoveBody = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                return new PluginRouteResult(200, await RemoveUnityPackageAsync(ctx, pkgRemoveBody, cancellationToken).ConfigureAwait(false));

            case ["unity", "settings"] when method == "POST":
                var settingsBody = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                return new PluginRouteResult(200, await ExecuteUnitySettingsAsync(ctx, settingsBody, cancellationToken).ConfigureAwait(false));

            case ["unity", "bootstrap"] when method == "POST":
                var bootstrapBody = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                return new PluginRouteResult(200, await ExecuteProjectBootstrapAsync(ctx, bootstrapBody, cancellationToken).ConfigureAwait(false));

            case ["provider"] when method == "POST":
                var provBody = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                var wsIdForProv = PluginHttpContext.OptionalText(provBody, "workspaceId")
                    ?? host.WorkspaceStore.ListWorkspaces().FirstOrDefault()?.Id
                    ?? string.Empty;
                var nextProvider = ctx.RequiredText(provBody, "providerId").Trim().ToLowerInvariant();
                if (nextProvider is not ("akio" or "official"))
                {
                    throw ctx.BadRequest("providerId 只能为 akio 或 official");
                }

                if (!string.IsNullOrWhiteSpace(wsIdForProv))
                {
                    host.SetWorkspaceProvider(wsIdForProv, nextProvider);
                }

                return new PluginRouteResult(200, await ReadUnityStatusAsync(host, wsIdForProv, cancellationToken).ConfigureAwait(false));

            case ["operations"] when method == "GET":
                return new PluginRouteResult(200, await ListOperationsAsync(host, query["workspaceId"], cancellationToken).ConfigureAwait(false));

            case ["operations", "execute"] when method == "POST":
                var execBody = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                return new PluginRouteResult(200, await ExecuteCatalogOperationAsync(ctx, execBody, cancellationToken).ConfigureAwait(false));

            case ["activity"] when method == "GET":
                return new PluginRouteResult(200, await QueryActivityAsync(
                    host,
                    query["workspaceId"],
                    query["activityId"],
                    int.TryParse(query["limit"], out var lim) ? lim : 40,
                    cancellationToken).ConfigureAwait(false));

            case ["artifacts"] when method == "GET":
                return new PluginRouteResult(200, await QueryArtifactsAsync(
                    host,
                    query["workspaceId"],
                    int.TryParse(query["limit"], out var alim) ? alim : 80,
                    cancellationToken).ConfigureAwait(false));

            default:
                return null;
        }
    }

    public async Task<PluginHealthStatus> CheckHealthAsync(IPluginHostContext host, string? workspaceId, CancellationToken cancellationToken)
    {
        var services = host.ResolveWorkspaceServices(workspaceId);
        var hasUnityProject = Directory.Exists(Path.Combine(services.ProjectPath, "ProjectSettings"));
        var blockingDialogs = await DetectWorkspaceBlockingDialogsAsync(services, cancellationToken).ConfigureAwait(false);
        if (blockingDialogs.Count > 0)
        {
            var first = blockingDialogs[0];
            return new PluginHealthStatus
            {
                Healthy = false,
                Message = $"检测到 Unity 阻塞弹窗/无响应（PID={first.ProcessId}, {first.Kind}）：{first.Hint}",
                CheckedAtUtc = DateTimeOffset.UtcNow
            };
        }

        return new PluginHealthStatus
        {
            Healthy = true,
            Message = hasUnityProject ? $"已关联 Unity 工程 ({services.ActiveProviderId})" : "当前目录未检测到 ProjectSettings（按需可用）",
            CheckedAtUtc = DateTimeOffset.UtcNow
        };
    }

    private async Task<object> ReadUnityStatusAsync(IPluginHostContext host, string? workspaceId, CancellationToken cancellationToken)
    {
        var services = host.ResolveWorkspaceServices(workspaceId);
        var snapshot = await services.Gateway.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var discover = services.UnityEnvironment is not null
            ? (await services.UnityEnvironment.DiscoverAsync(services.ProjectPath, includeHubProjects: true, cancellationToken).ConfigureAwait(false)).Data
            : new UnityEditorDiscoverData { CurrentProjectPath = services.ProjectPath };
        var blockingDialogs = DetectWorkspaceBlockingDialogs(services.ProjectPath, discover);
        var blockingDialogWarnings = blockingDialogs
            .Select(d => $"[PID={d.ProcessId}] {d.Kind}: {d.Hint}")
            .ToList();
        var packages = services.UnityPackages is not null && Directory.Exists(Path.Combine(services.ProjectPath, "Packages"))
            ? (await services.UnityPackages.ListAsync(services.ProjectPath, cancellationToken).ConfigureAwait(false)).Data
            : new UnityPackageListData { ProjectPath = services.ProjectPath };
        var settings = services.UnityProjectSettings is not null && Directory.Exists(Path.Combine(services.ProjectPath, "ProjectSettings"))
            ? (await services.UnityProjectSettings.ExecuteAsync(new UnityProjectSettingsUpdateRequest
            {
                ProjectPath = services.ProjectPath,
                Action = "get",
                DryRun = true
            }, cancellationToken).ConfigureAwait(false)).Data
            : null;
        var codex = await services.CodexStatus.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        ProjectConsoleStatusData? consoleStatus = null;
        if (string.Equals(snapshot.Editor?.State, "ready", StringComparison.OrdinalIgnoreCase))
        {
            consoleStatus = await TryReadConsoleStatusAsync(services, cancellationToken).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(workspaceId))
        {
            _lastLiveSnapshots[workspaceId] = BuildLiveSnapshot(snapshot.Editor?.State, consoleStatus, blockingDialogs);
        }

        return new
        {
            projectPath = services.ProjectPath,
            activeProviderId = services.ActiveProviderId,
            snapshot,
            discover,
            packages,
            projectSettings = settings,
            codexStatus = codex.Data,
            consoleStatus,
            blockingDialogs,
            blockingDialogWarnings
        };
    }

    private void EnsureLiveMonitor(IPluginHostContext host, string? workspaceId)
    {
        if (_disposed || host is not WorkbenchLoopbackGateway gateway)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(workspaceId))
        {
            _watchedWorkspaces[workspaceId.Trim()] = 1;
        }
        else
        {
            foreach (var ws in host.WorkspaceStore.ListWorkspaces())
            {
                if (!ws.IsGeneral)
                {
                    _watchedWorkspaces[ws.Id] = 1;
                }
            }
        }

        if (gateway.LifetimeToken.IsCancellationRequested || !gateway.HasConnectedPeers)
        {
            return;
        }

        lock (_monitorGate)
        {
            if (_disposed || (_monitorTask is not null && !_monitorTask.IsCompleted))
            {
                return;
            }

            _monitorCts?.Dispose();
            _monitorCts = CancellationTokenSource.CreateLinkedTokenSource(gateway.LifetimeToken);
            var ct = _monitorCts.Token;
            _monitorTask = Task.Run(() => RunLiveMonitorLoopAsync(host, gateway, ct), CancellationToken.None);
        }
    }

    private async Task RunLiveMonitorLoopAsync(
        IPluginHostContext host,
        WorkbenchLoopbackGateway gateway,
        CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(MonitorInterval);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!gateway.HasConnectedPeers)
                {
                    continue;
                }

                var workspaceIds = _watchedWorkspaces.Keys.ToList();
                if (workspaceIds.Count == 0)
                {
                    foreach (var ws in host.WorkspaceStore.ListWorkspaces())
                    {
                        if (!ws.IsGeneral)
                        {
                            workspaceIds.Add(ws.Id);
                        }
                    }
                }

                foreach (var wsId in workspaceIds)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    try
                    {
                        if (!host.PluginStore.IsPluginEnabled(PluginId, wsId))
                        {
                            continue;
                        }

                        var ws = host.WorkspaceStore.FindWorkspace(wsId);
                        if (ws is null || ws.IsGeneral || !Directory.Exists(Path.Combine(ws.RootPath, "ProjectSettings")))
                        {
                            continue;
                        }

                        var services = host.ResolveWorkspaceServices(wsId);
                        var snapshot = await services.Gateway.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
                        var editorState = snapshot.Editor?.State ?? "disconnected";
                        if (!string.Equals(editorState, "ready", StringComparison.OrdinalIgnoreCase))
                        {
                            if (_lastLiveSnapshots.TryGetValue(wsId, out var prevOffline)
                                && !string.Equals(prevOffline.EditorState, editorState, StringComparison.OrdinalIgnoreCase))
                            {
                                var nextOffline = prevOffline with { EditorState = editorState };
                                _lastLiveSnapshots[wsId] = nextOffline;
                                host.BroadcastEvent("unity.status.updated", new
                                {
                                    workspaceId = wsId,
                                    projectPath = services.ProjectPath,
                                    editor = snapshot.Editor,
                                    consoleStatus = (ProjectConsoleStatusData?)null,
                                    blockingDialogs = Array.Empty<BlockingEditorDialogInfo>(),
                                    blockingDialogWarnings = Array.Empty<string>()
                                });
                            }

                            continue;
                        }

                        var consoleStatus = await TryReadConsoleStatusAsync(services, cancellationToken).ConfigureAwait(false);
                        var blockingDialogs = await DetectWorkspaceBlockingDialogsAsync(services, cancellationToken).ConfigureAwait(false);
                        var nextSnap = BuildLiveSnapshot(editorState, consoleStatus, blockingDialogs);

                        if (_lastLiveSnapshots.TryGetValue(wsId, out var previous) && previous == nextSnap)
                        {
                            continue;
                        }

                        var consoleChanged = previous is null
                            || previous.Errors != nextSnap.Errors
                            || previous.Warnings != nextSnap.Warnings
                            || previous.Compiling != nextSnap.Compiling
                            || previous.CompilationFailed != nextSnap.CompilationFailed;
                        var statusChanged = previous is null
                            || !string.Equals(previous.EditorState, nextSnap.EditorState, StringComparison.OrdinalIgnoreCase)
                            || !string.Equals(previous.DialogKey, nextSnap.DialogKey, StringComparison.Ordinal)
                            || consoleChanged;

                        _lastLiveSnapshots[wsId] = nextSnap;

                        if (statusChanged)
                        {
                            var warnings = blockingDialogs
                                .Select(d => $"[PID={d.ProcessId}] {d.Kind}: {d.Hint}")
                                .ToList();
                            host.BroadcastEvent("unity.status.updated", new
                            {
                                workspaceId = wsId,
                                projectPath = services.ProjectPath,
                                editor = snapshot.Editor,
                                consoleStatus,
                                blockingDialogs,
                                blockingDialogWarnings = warnings
                            });
                        }

                        if (consoleChanged)
                        {
                            var logs = await TryReadConsoleLogsAsync(services, "warn", 20, cancellationToken).ConfigureAwait(false);
                            host.BroadcastEvent("unity.console.updated", new
                            {
                                workspaceId = wsId,
                                projectPath = services.ProjectPath,
                                consoleStatus = consoleStatus ?? logs?.Counts,
                                entries = logs?.Entries ?? new List<ProjectConsoleLogEntry>(),
                                compiling = consoleStatus?.Compiling,
                                compilationFailed = consoleStatus?.CompilationFailed ?? logs?.CompilationFailed
                            });
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        // 单工作区监控异常不应中断其余工作区轮询。
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private static LiveUnitySnapshot BuildLiveSnapshot(
        string? editorState,
        ProjectConsoleStatusData? consoleStatus,
        IReadOnlyList<BlockingEditorDialogInfo> blockingDialogs)
    {
        var dialogKey = blockingDialogs.Count == 0
            ? string.Empty
            : string.Join("|", blockingDialogs.Select(d => $"{d.ProcessId}:{d.Kind}:{d.Hint}"));
        return new LiveUnitySnapshot(
            editorState ?? "disconnected",
            consoleStatus?.Errors ?? 0,
            consoleStatus?.Warnings ?? 0,
            consoleStatus?.Logs ?? 0,
            consoleStatus?.Compiling,
            consoleStatus?.CompilationFailed,
            dialogKey);
    }

    private static async Task<ProjectConsoleLogData?> TryReadConsoleLogsAsync(
        WorkbenchWorkspaceServices services,
        string level,
        int tail,
        CancellationToken cancellationToken)
    {
        try
        {
            var activity = new ActivityContext
            {
                ActivityId = Guid.NewGuid().ToString("N"),
                TraceId = Guid.NewGuid().ToString("N"),
                Source = ActivitySources.Desktop,
                Actor = new ActivityActor { Type = ActorTypes.Human, SessionId = "workbench" }
            };
            var logResult = await services.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = "project.console-get",
                ProjectPath = services.ProjectPath,
                InputJson = JsonSerializer.Serialize(new { tail = Math.Clamp(tail, 1, 100), level }),
                TimeoutSeconds = 20
            }, activity, cancellationToken).ConfigureAwait(false);

            return logResult is OperationResult<ProjectConsoleLogData> typed && logResult.Status == OperationStatus.Completed
                ? typed.Data
                : null;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        lock (_monitorGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            cts = _monitorCts;
            _monitorCts = null;
        }

        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
    }

    private static async Task<IReadOnlyList<BlockingEditorDialogInfo>> DetectWorkspaceBlockingDialogsAsync(
        WorkbenchWorkspaceServices services,
        CancellationToken cancellationToken)
    {
        if (services.UnityEnvironment is null || string.IsNullOrWhiteSpace(services.ProjectPath))
        {
            return Array.Empty<BlockingEditorDialogInfo>();
        }

        try
        {
            var discoverRes = await services.UnityEnvironment
                .DiscoverAsync(services.ProjectPath, includeHubProjects: false, cancellationToken)
                .ConfigureAwait(false);
            return DetectWorkspaceBlockingDialogs(services.ProjectPath, discoverRes.Data);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return Array.Empty<BlockingEditorDialogInfo>();
        }
    }

    private static IReadOnlyList<BlockingEditorDialogInfo> DetectWorkspaceBlockingDialogs(
        string? projectPath,
        UnityEditorDiscoverData? discover)
    {
        if (string.IsNullOrWhiteSpace(projectPath) || discover?.RunningEditors is not { Count: > 0 })
        {
            return Array.Empty<BlockingEditorDialogInfo>();
        }

        string normalizedProject;
        try
        {
            normalizedProject = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath));
        }
        catch
        {
            return Array.Empty<BlockingEditorDialogInfo>();
        }

        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var results = new List<BlockingEditorDialogInfo>();
        foreach (var editor in discover.RunningEditors)
        {
            if (editor.ProcessId <= 0 || string.IsNullOrWhiteSpace(editor.ProjectPath))
            {
                continue;
            }

            try
            {
                var editorProject = Path.TrimEndingDirectorySeparator(Path.GetFullPath(editor.ProjectPath));
                if (!string.Equals(editorProject, normalizedProject, cmp))
                {
                    continue;
                }

                var detected = UnityEnvironmentService.DetectBlockingEditorDialogs(editor.ProcessId);
                if (detected.Count > 0)
                {
                    results.AddRange(detected);
                }
            }
            catch
            {
            }
        }

        return results;
    }

    private static async Task<ProjectConsoleStatusData?> TryReadConsoleStatusAsync(
        WorkbenchWorkspaceServices services,
        CancellationToken cancellationToken)
    {
        try
        {
            var activity = new ActivityContext
            {
                ActivityId = Guid.NewGuid().ToString("N"),
                TraceId = Guid.NewGuid().ToString("N"),
                Source = ActivitySources.Desktop,
                Actor = new ActivityActor { Type = ActorTypes.Human, SessionId = "workbench" }
            };
            var result = await services.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = "project.console-status",
                ProjectPath = services.ProjectPath,
                InputJson = "{}",
                TimeoutSeconds = 20
            }, activity, cancellationToken).ConfigureAwait(false);

            return result is OperationResult<ProjectConsoleStatusData> typed && result.Status == OperationStatus.Completed
                ? typed.Data
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<object> ReadUnityConsoleAsync(
        IPluginHostContext host,
        string? workspaceId,
        string? level,
        int tail,
        CancellationToken cancellationToken)
    {
        var services = host.ResolveWorkspaceServices(workspaceId);
        var normalizedLevel = level?.Trim().ToLowerInvariant() is "log" or "warn" or "error"
            ? level.Trim().ToLowerInvariant()
            : "warn";
        var normalizedTail = Math.Clamp(tail, 1, 100);

        var status = await TryReadConsoleStatusAsync(services, cancellationToken).ConfigureAwait(false);
        ProjectConsoleLogData? logs = null;
        string? errorMessage = null;
        try
        {
            var activity = new ActivityContext
            {
                ActivityId = Guid.NewGuid().ToString("N"),
                TraceId = Guid.NewGuid().ToString("N"),
                Source = ActivitySources.Desktop,
                Actor = new ActivityActor { Type = ActorTypes.Human, SessionId = "workbench" }
            };
            var logResult = await services.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = "project.console-get",
                ProjectPath = services.ProjectPath,
                InputJson = JsonSerializer.Serialize(new { tail = normalizedTail, level = normalizedLevel }),
                TimeoutSeconds = 25
            }, activity, cancellationToken).ConfigureAwait(false);

            if (logResult is OperationResult<ProjectConsoleLogData> typed && logResult.Status == OperationStatus.Completed)
            {
                logs = typed.Data;
            }
            else
            {
                errorMessage = logResult.Errors.FirstOrDefault()?.Message ?? "无法读取 Unity Console 日志。";
            }
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
        }

        return new
        {
            available = status is not null || logs is not null,
            providerId = services.ActiveProviderId,
            consoleStatus = status ?? logs?.Counts,
            entries = logs?.Entries ?? new List<ProjectConsoleLogEntry>(),
            compilationFailed = status?.CompilationFailed ?? logs?.CompilationFailed,
            compiling = status?.Compiling,
            errorMessage
        };
    }

    private static async Task<object> LaunchUnityAsync(PluginHttpContext ctx, string? workspaceId, string? editorPath, bool dryRun, CancellationToken cancellationToken)
    {
        var services = ctx.Host.ResolveWorkspaceServices(workspaceId);
        if (services.UnityEnvironment is null)
        {
            throw ctx.Conflict("Unity 环境服务未就绪");
        }

        return await services.UnityEnvironment
            .LaunchOrAssociateAsync(services.ProjectPath, editorPath ?? string.Empty, dryRun, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<object> SetupUnityPluginsAsync(PluginHttpContext ctx, JsonElement body, CancellationToken cancellationToken)
    {
        var services = ctx.Host.ResolveWorkspaceServices(PluginHttpContext.OptionalText(body, "workspaceId"));
        if (services.UnityPackages is null) throw ctx.Conflict("Unity 包服务未就绪");
        return await services.UnityPackages.SetupPluginsAsync(new UnityPluginSetupRequest
        {
            ProjectPath = services.ProjectPath,
            Provider = PluginHttpContext.OptionalText(body, "provider") ?? "both",
            SourceMode = PluginHttpContext.OptionalText(body, "sourceMode") ?? "auto",
            IncludeTestFramework = PluginHttpContext.OptionalBool(body, "includeTestFramework") ?? true,
            DryRun = PluginHttpContext.OptionalBool(body, "dryRun") ?? false
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<object> InstallUnityPackageAsync(PluginHttpContext ctx, JsonElement body, CancellationToken cancellationToken)
    {
        var services = ctx.Host.ResolveWorkspaceServices(PluginHttpContext.OptionalText(body, "workspaceId"));
        if (services.UnityPackages is null) throw ctx.Conflict("Unity 包服务未就绪");
        return await services.UnityPackages.InstallAsync(new UnityPackageInstallRequest
        {
            ProjectPath = services.ProjectPath,
            PackageName = ctx.RequiredText(body, "packageName"),
            VersionOrReference = PluginHttpContext.OptionalText(body, "versionOrReference") ?? string.Empty,
            SourceMode = PluginHttpContext.OptionalText(body, "sourceMode") ?? "auto",
            DryRun = PluginHttpContext.OptionalBool(body, "dryRun") ?? false
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<object> RemoveUnityPackageAsync(PluginHttpContext ctx, JsonElement body, CancellationToken cancellationToken)
    {
        var services = ctx.Host.ResolveWorkspaceServices(PluginHttpContext.OptionalText(body, "workspaceId"));
        if (services.UnityPackages is null) throw ctx.Conflict("Unity 包服务未就绪");
        return await services.UnityPackages.RemoveAsync(new UnityPackageRemoveRequest
        {
            ProjectPath = services.ProjectPath,
            PackageName = ctx.RequiredText(body, "packageName"),
            DryRun = PluginHttpContext.OptionalBool(body, "dryRun") ?? false
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<object> ExecuteUnitySettingsAsync(PluginHttpContext ctx, JsonElement body, CancellationToken cancellationToken)
    {
        var services = ctx.Host.ResolveWorkspaceServices(PluginHttpContext.OptionalText(body, "workspaceId"));
        if (services.UnityProjectSettings is null) throw ctx.Conflict("Unity ProjectSettings 服务未就绪");
        var req = JsonSerializer.Deserialize<UnityProjectSettingsUpdateRequest>(body.GetRawText(), WorkbenchJson.Options)
            ?? new UnityProjectSettingsUpdateRequest();
        req.ProjectPath = services.ProjectPath;
        return await services.UnityProjectSettings.ExecuteAsync(req, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<object> ExecuteProjectBootstrapAsync(PluginHttpContext ctx, JsonElement body, CancellationToken cancellationToken)
    {
        var services = ctx.Host.ResolveWorkspaceServices(PluginHttpContext.OptionalText(body, "workspaceId"));
        if (services.BootstrapService is null) throw ctx.Conflict("项目初始化服务未就绪");
        return await services.BootstrapService.BootstrapAsync(new ProjectBootstrapRequest
        {
            ProjectPath = services.ProjectPath,
            Provider = PluginHttpContext.OptionalText(body, "provider") ?? services.ActiveProviderId,
            InstallPlugins = PluginHttpContext.OptionalBool(body, "installPlugins") ?? true,
            InstallSkills = PluginHttpContext.OptionalBool(body, "installSkills") ?? true,
            InstallAgents = PluginHttpContext.OptionalBool(body, "installAgents") ?? true,
            SetupCodexMcp = PluginHttpContext.OptionalBool(body, "setupCodexMcp") ?? true,
            SetupMcpJson = PluginHttpContext.OptionalBool(body, "setupMcpJson") ?? true,
            DryRun = PluginHttpContext.OptionalBool(body, "dryRun") ?? false
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<object> ListOperationsAsync(IPluginHostContext host, string? workspaceId, CancellationToken cancellationToken)
    {
        var services = host.ResolveWorkspaceServices(workspaceId);
        var snapshot = await services.Capabilities.GetAsync(cancellationToken).ConfigureAwait(false);
        var capDescriptors = services.CapabilityRegistry.List(new CapabilityQuery())
            .ToDictionary(c => c.Id, c => c, StringComparer.OrdinalIgnoreCase);

        var operations = services.Catalog.GetAll().Select(op =>
        {
            capDescriptors.TryGetValue(op.Id, out var capDesc);
            var supported = op.RequiredCapabilities.Count == 0
                || op.RequiredCapabilities.All(rc => snapshot.Capabilities.TryGetValue(rc, out var ok) && ok);
            var availability = !op.Implemented
                ? op.Availability
                : (supported ? CapabilityStatuses.Available : CapabilityStatuses.Unverified);
            var reason = !op.Implemented
                ? op.Notes
                : (supported ? string.Empty : $"缺少能力：{string.Join(", ", op.RequiredCapabilities.Where(rc => !snapshot.Capabilities.TryGetValue(rc, out var ok) || !ok))}");
            return new
            {
                id = op.Id,
                displayName = string.IsNullOrWhiteSpace(capDesc?.DisplayName) ? op.Id : capDesc.DisplayName,
                domain = string.IsNullOrWhiteSpace(capDesc?.Domain) ? op.Id.Split('.')[0] : capDesc.Domain,
                description = op.Description,
                effect = op.Effect,
                risk = capDesc?.Risk ?? CapabilityRiskLevels.R0,
                requiresEditor = op.Environment.Contains(OperationEnvironments.Editor, StringComparer.OrdinalIgnoreCase),
                supportsDryRun = capDesc?.SupportsDryRun ?? true,
                inputSchemaJson = op.InputSchemaJson,
                resultSchemaJson = op.ResultSchemaJson,
                availability,
                availabilityNote = reason
            };
        }).ToList();

        return new { activeProviderId = services.ActiveProviderId, operations };
    }

    private static async Task<object> ExecuteCatalogOperationAsync(PluginHttpContext ctx, JsonElement body, CancellationToken cancellationToken)
    {
        var services = ctx.Host.ResolveWorkspaceServices(PluginHttpContext.OptionalText(body, "workspaceId"));
        var operationId = ctx.RequiredText(body, "operationId");
        var inputJson = PluginHttpContext.OptionalText(body, "inputJson") ?? "{}";
        var dryRun = PluginHttpContext.OptionalBool(body, "dryRun") ?? false;
        var timeoutSeconds = Math.Clamp(PluginHttpContext.OptionalInt(body, "timeoutSeconds") ?? 60, 1, 600);
        var activityId = Guid.NewGuid().ToString("N");
        var activity = new ActivityContext
        {
            ActivityId = activityId,
            TraceId = Guid.NewGuid().ToString("N"),
            Source = ActivitySources.Desktop,
            Actor = new ActivityActor { Type = ActorTypes.Human, SessionId = "workbench" }
        };

        var result = await services.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = operationId,
            ProjectPath = services.ProjectPath,
            InputJson = inputJson,
            DryRun = dryRun,
            TimeoutSeconds = timeoutSeconds
        }, activity, cancellationToken).ConfigureAwait(false);

        return new { activityId, result };
    }

    private static async Task<object> QueryActivityAsync(IPluginHostContext host, string? workspaceId, string? activityId, int limit, CancellationToken cancellationToken)
    {
        var services = host.ResolveWorkspaceServices(workspaceId);
        ActivityRecord? detail = null;
        if (!string.IsNullOrWhiteSpace(activityId))
        {
            try
            {
                detail = await services.ActivityQuery.GetAsync(activityId.Trim(), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                detail = null;
            }
        }

        var rawSummaries = await services.ActivityQuery.QueryAsync(new ActivityQuery
        {
            Limit = Math.Clamp(limit, 1, 200)
        }, cancellationToken).ConfigureAwait(false);

        var summaries = new List<object>(rawSummaries.Count);
        foreach (var summary in rawSummaries)
        {
            ActivityRecord? record = null;
            if (detail is not null && string.Equals(detail.ActivityId, summary.ActivityId, StringComparison.Ordinal))
            {
                record = detail;
            }
            else if (rawSummaries.Count <= 40)
            {
                try
                {
                    record = await services.ActivityQuery.GetAsync(summary.ActivityId, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    record = null;
                }
            }

            summaries.Add(new
            {
                activityId = summary.ActivityId,
                startedAt = summary.StartedAt,
                finishedAt = summary.FinishedAt,
                source = summary.Source,
                actorType = summary.ActorType,
                agentId = summary.AgentId,
                operationId = summary.OperationId,
                providerId = summary.ProviderId,
                status = summary.Status,
                durationMilliseconds = summary.DurationMilliseconds,
                jobId = summary.JobId,
                errorCode = summary.ErrorCode,
                hasArtifacts = summary.HasArtifacts,
                humanSummary = BuildActivityHumanSummary(summary, record)
            });
        }

        return new { summaries, detail };
    }

    private static string BuildActivityHumanSummary(ActivitySummary summary, ActivityRecord? record)
    {
        var statusLabel = summary.Status switch
        {
            OperationStatus.Completed => "已完成",
            OperationStatus.Running => "执行中",
            OperationStatus.Queued => "排队中",
            OperationStatus.Partial => "部分完成",
            OperationStatus.Failed => "失败",
            OperationStatus.Cancelled => "已取消",
            OperationStatus.Unsupported => "不支持",
            OperationStatus.Uncertain => "结果待确认",
            _ => summary.Status.ToString()
        };

        var parts = new List<string>
        {
            string.IsNullOrWhiteSpace(summary.OperationId) ? "operation" : summary.OperationId,
            statusLabel
        };

        var target = ExtractConciseTarget(record?.Input?.PreviewJson);
        if (!string.IsNullOrWhiteSpace(target))
        {
            parts.Add(target);
        }

        var errorSummary = BuildConciseErrorSummary(summary.ErrorCode, record?.Error?.Message);
        if (!string.IsNullOrWhiteSpace(errorSummary))
        {
            parts.Add(errorSummary);
        }

        if (summary.DurationMilliseconds is { } ms and >= 0)
        {
            parts.Add($"{ms}ms");
        }

        if (summary.HasArtifacts)
        {
            parts.Add("含产物");
        }

        return string.Join(" · ", parts);
    }

    private static string? ExtractConciseTarget(string? previewJson)
    {
        if (string.IsNullOrWhiteSpace(previewJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(previewJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var key in new[]
            {
                "scenePath", "objectPath", "path", "relativePath", "scriptPath",
                "assetPath", "packageName", "formationId", "taskId", "query", "methodName", "targetRef"
            })
            {
                if (doc.RootElement.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String)
                {
                    var val = prop.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        var singleLine = val.ReplaceLineEndings(" ");
                        return singleLine.Length > 64 ? singleLine[..61] + "..." : singleLine;
                    }
                }
            }
        }
        catch
        {
        }

        return null;
    }

    private static string? BuildConciseErrorSummary(string? errorCode, string? errorMessage)
    {
        var code = string.IsNullOrWhiteSpace(errorCode) ? null : errorCode.Trim();
        string? msg = null;
        if (!string.IsNullOrWhiteSpace(errorMessage))
        {
            var trimmed = errorMessage.ReplaceLineEndings(" ").Trim();
            if (!trimmed.StartsWith('{') && !trimmed.StartsWith('['))
            {
                msg = trimmed.Length > 72 ? trimmed[..69] + "..." : trimmed;
            }
        }

        if (code is not null && msg is not null)
        {
            return $"{code}: {msg}";
        }

        return code ?? msg;
    }

    private static async Task<object> QueryArtifactsAsync(IPluginHostContext host, string? workspaceId, int limit, CancellationToken cancellationToken)
    {
        var services = host.ResolveWorkspaceServices(workspaceId);
        var page = await services.ArtifactCatalog.QueryAsync(new ArtifactQuery
        {
            Limit = Math.Clamp(limit, 1, 200)
        }, cancellationToken).ConfigureAwait(false);

        var items = page.Items.Select(item => new
        {
            artifactId = item.Reference.ArtifactId,
            fileName = item.Reference.FileName,
            relativePath = item.Reference.RelativePath,
            contentType = item.Reference.ContentType,
            sizeBytes = item.Reference.SizeBytes,
            lastModifiedUtc = item.LastModifiedUtc,
            contentUrl = $"/api/v1/bdtool/artifacts/{Uri.EscapeDataString(item.Reference.ArtifactId)}/content?workspaceId={Uri.EscapeDataString(workspaceId ?? string.Empty)}"
        }).ToList();

        return new { totalCount = page.TotalCount, items };
    }

    private static async Task ServeArtifactContentAsync(PluginHttpContext ctx, string artifactId, string? workspaceId, CancellationToken cancellationToken)
    {
        var (services, match) = await FindArtifactAsync(
            ctx,
            workspaceId,
            item => string.Equals(item.Reference.ArtifactId, artifactId, StringComparison.OrdinalIgnoreCase),
            cancellationToken).ConfigureAwait(false);

        if (match is null)
        {
            throw ctx.NotFound("产物不存在：" + artifactId);
        }

        await WriteArtifactBytesAsync(ctx, services!, match.Reference, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ServeArtifactByPathAsync(PluginHttpContext ctx, string? relativePath, string? workspaceId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw ctx.BadRequest("缺少 relativePath 参数");
        }

        var normalized = relativePath.Trim().Replace('\\', '/');
        var (services, match) = await FindArtifactAsync(
            ctx,
            workspaceId,
            item => string.Equals(item.Reference.RelativePath.Replace('\\', '/'), normalized, StringComparison.OrdinalIgnoreCase)
                || string.Equals(item.Reference.FileName, Path.GetFileName(normalized), StringComparison.OrdinalIgnoreCase) && normalized.EndsWith(item.Reference.FileName, StringComparison.OrdinalIgnoreCase),
            cancellationToken).ConfigureAwait(false);

        if (match is null)
        {
            throw ctx.NotFound("产物不存在：" + normalized);
        }

        await WriteArtifactBytesAsync(ctx, services!, match.Reference, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(WorkbenchWorkspaceServices? Services, ArtifactSummary? Match)> FindArtifactAsync(
        PluginHttpContext ctx,
        string? workspaceId,
        Func<ArtifactSummary, bool> predicate,
        CancellationToken cancellationToken)
    {
        var candidateWorkspaceIds = new List<string?>();
        if (!string.IsNullOrWhiteSpace(workspaceId))
        {
            candidateWorkspaceIds.Add(workspaceId);
        }
        else
        {
            candidateWorkspaceIds.Add(null);
            foreach (var ws in ctx.Host.WorkspaceStore.ListWorkspaces())
            {
                if (!candidateWorkspaceIds.Contains(ws.Id, StringComparer.Ordinal))
                {
                    candidateWorkspaceIds.Add(ws.Id);
                }
            }
        }

        foreach (var wsId in candidateWorkspaceIds)
        {
            WorkbenchWorkspaceServices services;
            try
            {
                services = ctx.Host.ResolveWorkspaceServices(wsId);
            }
            catch
            {
                continue;
            }

            var offset = 0;
            while (true)
            {
                var page = await services.ArtifactCatalog.QueryAsync(new ArtifactQuery
                {
                    Offset = offset,
                    Limit = ArtifactQuery.MaxLimit
                }, cancellationToken).ConfigureAwait(false);

                var match = page.Items.FirstOrDefault(predicate);
                if (match is not null)
                {
                    return (services, match);
                }

                offset += page.Items.Count;
                if (page.Items.Count == 0 || offset >= page.TotalCount)
                {
                    break;
                }
            }
        }

        return (null, null);
    }

    private static async Task WriteArtifactBytesAsync(
        PluginHttpContext ctx,
        WorkbenchWorkspaceServices services,
        ArtifactReference reference,
        CancellationToken cancellationToken)
    {
        var contentType = string.IsNullOrWhiteSpace(reference.ContentType)
            ? GetMimeType(reference.FileName)
            : reference.ContentType;

        byte[] bytes;
        const long maxFullImageBytes = 16L * 1024 * 1024;
        if (contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            && reference.SizeBytes <= maxFullImageBytes
            && services.ArtifactCatalog is IArtifactStore store)
        {
            var full = await store.ReadAsync(reference, cancellationToken).ConfigureAwait(false);
            bytes = full.Bytes;
        }
        else
        {
            var preview = await services.ArtifactCatalog.PreviewAsync(new ArtifactPreviewRequest
            {
                Reference = reference,
                MaxBytes = ArtifactPreviewLimits.MaxAllowedBytes
            }, cancellationToken).ConfigureAwait(false);
            bytes = preview.Bytes;
        }

        ctx.Http.Response.ContentType = contentType;
        ctx.Http.Response.ContentLength64 = bytes.Length;
        await ctx.Http.Response.OutputStream.WriteAsync(bytes.AsMemory(), cancellationToken).ConfigureAwait(false);
    }

    private static string GetMimeType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".svg" => "image/svg+xml",
        ".json" => "application/json; charset=utf-8",
        ".txt" or ".log" or ".md" => "text/plain; charset=utf-8",
        _ => "application/octet-stream"
    };
}
