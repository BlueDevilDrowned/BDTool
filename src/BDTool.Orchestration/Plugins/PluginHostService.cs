using System.Text.Json;
using BDTool.Contracts.Plugins;
using BDTool.Core.Plugins;
using BDTool.Orchestration.Plugins.BuiltIn;

namespace BDTool.Orchestration.Plugins;

/// <summary>
/// 工作台微内核插件宿主服务：
/// 负责内置插件与外部清单插件的统一注册、启停状态管理、健康检查与路由分发。
/// </summary>
public sealed class PluginHostService
{
    private readonly IPluginRegistryStore _store;
    private readonly ExternalPluginUpdateService _pluginUpdater = new();
    private readonly IReadOnlyList<IWorkbenchPlugin> _builtInPlugins;
    private readonly Dictionary<string, IWorkbenchPlugin> _pluginMap;

    public PluginHostService(IPluginRegistryStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _builtInPlugins = new IWorkbenchPlugin[]
        {
            new ModelHubPlugin(),
            new UnityWorkbenchPlugin(),
            new FormationPlugin(),
            new WorkflowPlugin(),
            new GitDiffPlugin(),
            new TerminalPlugin(),
            new EcosystemPlugin()
        };
        _pluginMap = _builtInPlugins.ToDictionary(p => p.Manifest.Id, p => p, StringComparer.Ordinal);
        _store.RegisterBuiltInManifests(_builtInPlugins.Select(p => p.Manifest));
    }

    public IPluginRegistryStore Store => _store;

    public async Task<PluginRegistrySnapshot> GetEnrichedSnapshotAsync(
        IPluginHostContext host,
        string? workspaceId,
        CancellationToken cancellationToken)
    {
        var rootPath = !string.IsNullOrWhiteSpace(workspaceId)
            ? host.WorkspaceStore.FindWorkspace(workspaceId)?.RootPath
            : host.WorkspaceStore.ListWorkspaces().FirstOrDefault()?.RootPath;
        var snapshot = _store.GetSnapshot(workspaceId, rootPath);

        var healthTasks = new List<Task>();
        foreach (var info in snapshot.Plugins)
        {
            if (!info.Enabled)
            {
                info.Health = new PluginHealthStatus
                {
                    Healthy = true,
                    Message = "已停用",
                    CheckedAtUtc = DateTimeOffset.UtcNow
                };
                continue;
            }

            if (_pluginMap.TryGetValue(info.Manifest.Id, out var plugin))
            {
                healthTasks.Add(CheckPluginHealthWithTimeoutAsync(info, plugin, host, workspaceId, cancellationToken));
            }
            else if (info.Manifest.SourceKind == PluginSourceKinds.External)
            {
                var exists = !string.IsNullOrWhiteSpace(info.Manifest.RootPath) && Directory.Exists(info.Manifest.RootPath);
                info.Health = new PluginHealthStatus
                {
                    Healthy = exists,
                    Message = exists ? "外部清单已加载" : "插件目录不存在",
                    CheckedAtUtc = DateTimeOffset.UtcNow
                };
            }
        }

        if (healthTasks.Count > 0)
        {
            await Task.WhenAll(healthTasks).ConfigureAwait(false);
        }

        return snapshot;
    }

    private static async Task CheckPluginHealthWithTimeoutAsync(
        PluginRuntimeInfo info,
        IWorkbenchPlugin plugin,
        IPluginHostContext host,
        string? workspaceId,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var checkTask = plugin.CheckHealthAsync(host, workspaceId, timeoutCts.Token);
            var completed = await Task.WhenAny(checkTask, Task.Delay(TimeSpan.FromSeconds(3), cancellationToken)).ConfigureAwait(false);
            if (completed == checkTask)
            {
                info.Health = await checkTask.ConfigureAwait(false);
            }
            else
            {
                info.Health = new PluginHealthStatus
                {
                    Healthy = false,
                    Message = "健康检查超时（3s）",
                    CheckedAtUtc = DateTimeOffset.UtcNow
                };
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            info.Health = new PluginHealthStatus
            {
                Healthy = false,
                Message = "健康检查超时（3s）",
                CheckedAtUtc = DateTimeOffset.UtcNow
            };
        }
        catch (Exception ex)
        {
            info.Health = new PluginHealthStatus
            {
                Healthy = false,
                Message = ex.Message,
                CheckedAtUtc = DateTimeOffset.UtcNow
            };
        }
    }

    public async Task<PluginRouteResult?> TryHandleManagementOrPluginRouteAsync(
        PluginHttpContext ctx,
        string[] parts,
        CancellationToken cancellationToken)
    {
        var method = ctx.Method;
        var host = ctx.Host;

        switch (parts)
        {
            // 1. 插件专区管理路由 (/api/v1/plugins/*)
            case ["plugins"] when method == "GET":
                return new PluginRouteResult(200, await GetEnrichedSnapshotAsync(host, ctx.Query["workspaceId"], cancellationToken).ConfigureAwait(false));

            case ["plugins", "external", "import"] when method == "POST":
                var importBody = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                var dir = ctx.RequiredText(importBody, "directoryPath");
                var imported = _store.ImportExternalPlugin(dir);
                BroadcastPluginsUpdated(host, ctx.Query["workspaceId"]);
                return new PluginRouteResult(200, new
                {
                    plugin = imported,
                    snapshot = await GetEnrichedSnapshotAsync(host, null, cancellationToken).ConfigureAwait(false)
                });

            case ["plugins", "external", var extId] when method == "DELETE":
                var removed = _store.RemoveExternalPlugin(extId);
                BroadcastPluginsUpdated(host, null);
                return new PluginRouteResult(200, new
                {
                    removed,
                    snapshot = await GetEnrichedSnapshotAsync(host, null, cancellationToken).ConfigureAwait(false)
                });

            case ["plugins", "updates", "check"] when method == "POST":
                string? checkPluginId = null;
                var checkWsId = ctx.Query["workspaceId"];
                if (ctx.Http.Request.HasEntityBody)
                {
                    var checkBody = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                    checkPluginId = PluginHttpContext.OptionalText(checkBody, "pluginId");
                    checkWsId ??= PluginHttpContext.OptionalText(checkBody, "workspaceId");
                }
                var currentSnap = await GetEnrichedSnapshotAsync(host, checkWsId, cancellationToken).ConfigureAwait(false);
                var updateSnapshot = await _pluginUpdater.CheckUpdatesAsync(currentSnap, checkPluginId, cancellationToken).ConfigureAwait(false);
                return new PluginRouteResult(200, updateSnapshot);

            case ["plugins", var updatePluginId, "update"] when method == "POST":
                var updateWsId = ctx.Query["workspaceId"];
                if (ctx.Http.Request.HasEntityBody)
                {
                    var updBody = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                    updateWsId ??= PluginHttpContext.OptionalText(updBody, "workspaceId");
                }
                var snapBefore = await GetEnrichedSnapshotAsync(host, updateWsId, cancellationToken).ConfigureAwait(false);
                var targetInfo = snapBefore.Plugins.FirstOrDefault(p => string.Equals(p.Manifest.Id, updatePluginId, StringComparison.Ordinal))
                    ?? throw ctx.NotFound("插件不存在：" + updatePluginId);
                try
                {
                    var (updatedPlugin, updateResult) = await _pluginUpdater.ApplyUpdateAsync(_store, targetInfo, cancellationToken).ConfigureAwait(false);
                    BroadcastPluginsUpdated(host, updateWsId);
                    return new PluginRouteResult(200, new
                    {
                        plugin = updatedPlugin,
                        updateResult,
                        snapshot = await GetEnrichedSnapshotAsync(host, updateWsId, cancellationToken).ConfigureAwait(false)
                    });
                }
                catch (InvalidOperationException ex)
                {
                    throw ctx.BadRequest(ex.Message);
                }
                catch (InvalidDataException ex)
                {
                    throw ctx.BadRequest(ex.Message);
                }

            case ["plugins", var pluginId, "enabled"] when method == "PUT":
                var toggleBody = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                var enabled = PluginHttpContext.OptionalBool(toggleBody, "enabled")
                    ?? throw ctx.BadRequest("enabled 必须是布尔值");
                var wsId = PluginHttpContext.OptionalText(toggleBody, "workspaceId");
                var updatedToggle = _store.SetPluginEnabled(pluginId, enabled, wsId);
                BroadcastPluginsUpdated(host, wsId);
                if (string.Equals(pluginId, ModelHubPlugin.PluginId, StringComparison.Ordinal))
                {
                    host.BroadcastTargetsUpdated();
                }
                return new PluginRouteResult(200, new
                {
                    plugin = updatedToggle,
                    snapshot = await GetEnrichedSnapshotAsync(host, wsId, cancellationToken).ConfigureAwait(false)
                });

            case ["plugins", var pluginId, "override"] when method == "DELETE":
                var overrideWsId = ctx.Query["workspaceId"];
                if (string.IsNullOrWhiteSpace(overrideWsId))
                {
                    throw ctx.BadRequest("workspaceId 不能为空");
                }
                var cleared = _store.ClearWorkspaceOverride(pluginId, overrideWsId);
                BroadcastPluginsUpdated(host, overrideWsId);
                return new PluginRouteResult(200, new
                {
                    plugin = cleared,
                    snapshot = await GetEnrichedSnapshotAsync(host, overrideWsId, cancellationToken).ConfigureAwait(false)
                });

            case ["plugins", var pluginId, "settings"] when method == "PUT":
                var settingsBody = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                var settingsEl = PluginHttpContext.Field(settingsBody, "settings");
                if (settingsEl.ValueKind != JsonValueKind.Object)
                {
                    throw ctx.BadRequest("settings 必须是对象");
                }
                var dict = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var prop in settingsEl.EnumerateObject())
                {
                    dict[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                        ? prop.Value.GetString() ?? string.Empty
                        : prop.Value.GetRawText();
                }
                var updatedSettings = _store.UpdatePluginSettings(pluginId, dict);
                BroadcastPluginsUpdated(host, null);
                return new PluginRouteResult(200, new
                {
                    plugin = updatedSettings,
                    snapshot = await GetEnrichedSnapshotAsync(host, null, cancellationToken).ConfigureAwait(false)
                });

            // 外部插件静态 UI 沙箱资源 (/api/v1/plugins/{id}/ui/{*asset})
            case ["plugins", var uiPluginId, "ui", .. var assetSegments] when method == "GET":
                await ServeExternalPluginUiAssetAsync(ctx, uiPluginId, assetSegments, cancellationToken).ConfigureAwait(false);
                return new PluginRouteResult(200, null, ResponseAlreadyWritten: true);

            // 标准插件子路由 (/api/v1/plugins/{pluginId}/...)
            case ["plugins", var targetPluginId, .. var subParts]:
                if (!_pluginMap.TryGetValue(targetPluginId, out var plugin))
                {
                    return null;
                }
                if (!_store.IsPluginEnabled(targetPluginId, ctx.Query["workspaceId"]))
                {
                    throw ctx.Conflict($"插件「{plugin.Manifest.Name}」当前已停用，请在插件专区启用后再试。");
                }
                var subCtx = CloneWithSubParts(ctx, subParts);
                return await plugin.TryHandleAsync(subCtx, cancellationToken).ConfigureAwait(false);

            // 2. 向后兼容路由映射（将 /api/v1/bdtool/*, /api/v1/formations*, /api/v1/settings/* 路由到对应内置插件）
            case ["bdtool", "profiles", ..]:
            case ["bdtool", "models", ..]:
                return await _pluginMap[ModelHubPlugin.PluginId]
                    .TryHandleAsync(CloneWithSubParts(ctx, parts[1..]), cancellationToken).ConfigureAwait(false);

            case ["bdtool", ..]:
                return await _pluginMap[UnityWorkbenchPlugin.PluginId]
                    .TryHandleAsync(CloneWithSubParts(ctx, parts[1..]), cancellationToken).ConfigureAwait(false);

            case ["formations", ..]:
                return await _pluginMap[FormationPlugin.PluginId]
                    .TryHandleAsync(CloneWithSubParts(ctx, parts), cancellationToken).ConfigureAwait(false);

            case ["settings", var section, ..] when section is "ecosystem" or "rules" or "skills" or "agents":
                return await _pluginMap[EcosystemPlugin.PluginId]
                    .TryHandleAsync(CloneWithSubParts(ctx, parts[1..]), cancellationToken).ConfigureAwait(false);

            default:
                return null;
        }
    }

    private async Task ServeExternalPluginUiAssetAsync(
        PluginHttpContext ctx,
        string pluginId,
        string[] assetSegments,
        CancellationToken cancellationToken)
    {
        var snapshot = _store.GetSnapshot(ctx.Query["workspaceId"]);
        var info = snapshot.Plugins.FirstOrDefault(p => string.Equals(p.Manifest.Id, pluginId, StringComparison.Ordinal))
            ?? throw ctx.NotFound("插件不存在");
        if (!info.Enabled)
        {
            throw ctx.Conflict("插件已停用");
        }
        if (info.Manifest.SourceKind != PluginSourceKinds.External || string.IsNullOrWhiteSpace(info.Manifest.RootPath))
        {
            throw ctx.NotFound("仅外部插件支持 UI 资源托管");
        }

        var relParts = (assetSegments.Length == 0 ? new[] { "index.html" } : assetSegments)
            .Select(Uri.UnescapeDataString)
            .ToArray();
        if (relParts.Any(s => string.IsNullOrWhiteSpace(s) || s is "." or ".." || s.Contains("..", StringComparison.Ordinal) || s.Contains('/') || s.Contains('\\') || s.Contains(':')))
        {
            throw ctx.BadRequest("插件资源路径无效");
        }

        var rootFull = Path.GetFullPath(info.Manifest.RootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var filePath = Path.GetFullPath(Path.Combine(new[] { rootFull }.Concat(relParts).ToArray()));
        if (!filePath.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
        {
            throw ctx.BadRequest("插件资源路径无效");
        }
        if (!File.Exists(filePath))
        {
            throw ctx.NotFound("插件 UI 文件不存在");
        }

        var bytes = await File.ReadAllBytesAsync(filePath, cancellationToken).ConfigureAwait(false);
        ctx.Http.Response.ContentType = Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".html" or ".htm" => "text/html; charset=utf-8",
            ".js" or ".mjs" => "application/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".json" => "application/json; charset=utf-8",
            ".svg" => "image/svg+xml",
            ".png" => "image/png",
            _ => "application/octet-stream"
        };
        ctx.Http.Response.ContentLength64 = bytes.Length;
        await ctx.Http.Response.OutputStream.WriteAsync(bytes.AsMemory(), cancellationToken).ConfigureAwait(false);
    }

    private static void BroadcastPluginsUpdated(IPluginHostContext host, string? workspaceId)
    {
        var snapshot = host.PluginStore.GetSnapshot(workspaceId);
        host.BroadcastEvent("plugins.updated", snapshot);
    }

    private static PluginHttpContext CloneWithSubParts(PluginHttpContext source, string[] subParts) => new()
    {
        Http = source.Http,
        Method = source.Method,
        SubParts = subParts,
        Query = source.Query,
        Host = source.Host,
        ReadBodyAsync = source.ReadBodyAsync,
        WriteJsonAsync = source.WriteJsonAsync,
        BadRequest = source.BadRequest,
        NotFound = source.NotFound,
        Conflict = source.Conflict
    };
}
