using System.Diagnostics;
using System.Text.Json;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;

namespace BDTool.Provider.Official;

/// <summary>
/// Stage 6 &amp; Stage 7 公开操作在 Official Pipeline Provider 上的协议适配：
/// <c>unity.project.settings</c>、<c>unity.script.recompile</c>、<c>unity.script.attach</c>、
/// <c>unity.asset.find</c> 与 <c>unity.gameobject.component-remove</c>。
/// </summary>
internal static class OfficialStage67Protocol
{
    private const int RecompilePollMs = 500;
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    public static void ValidateProjectSettingsInput(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("ProjectSettings 输入必须是 JSON 对象。");
        }
    }

    public static void ValidateScriptRecompileInput(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("ScriptRecompile 输入必须是 JSON 对象。");
        }
    }

    public static void ValidateScriptAttachInput(JsonElement root)
    {
        if (!root.TryGetProperty("target", out var t) || t.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(t.GetString()))
        {
            throw new ArgumentException("script.attach 需要 target。");
        }
    }

    public static void ValidateAssetFindInput(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("asset.find 输入必须是 JSON 对象。");
        }
    }

    public static void ValidateComponentRemoveInput(JsonElement root)
    {
        if (!root.TryGetProperty("target", out var t) || t.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(t.GetString())
            || !root.TryGetProperty("componentType", out var c) || c.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(c.GetString()))
        {
            throw new ArgumentException("component-remove 需要 target 与 componentType。");
        }
    }

    public static async Task<string> ExecuteProjectSettingsAsync(
        IOfficialPipelineClient client,
        JsonElement input,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var req = DeserializeProjectSettingsRequest(input);
        var action = (req.Action ?? "get").Trim().ToLowerInvariant();

        if (action == "get")
        {
            var data = await ReadAllOnlineSettingsAsync(client, projectPath, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            data.Action = "get";
            data.Message = "已通过 Official Pipeline 读取项目配置。";
            return JsonSerializer.Serialize(data, SerializerOptions);
        }

        if (action == "set_player")
        {
            if (req.HasApplicationIdentifier || req.HasScriptingDefineSymbols || req.HasRunInBackground)
            {
                throw new OfficialPipelineException(
                    ErrorCodes.CapabilityUnsupported,
                    "Official Pipeline 暂不支持写入 applicationIdentifier、scriptingDefineSymbols 或 runInBackground。");
            }

            var settingsObj = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (req.HasCompanyName) settingsObj["company-name"] = req.CompanyName;
            if (req.HasProductName) settingsObj["product-name"] = req.ProductName;
            if (req.HasBundleVersion) settingsObj["bundle-version"] = req.BundleVersion;

            var p = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["settings"] = settingsObj,
                ["confirm"] = !req.DryRun,
                ["dry-run"] = req.DryRun
            };
            await client.ExecuteAsync(projectPath, "settings.player set", p, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            var data = await ReadAllOnlineSettingsAsync(client, projectPath, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            data.Action = "set_player";
            data.DryRun = req.DryRun;
            data.Changed = !req.DryRun;
            var verified = !req.DryRun
                && (!req.HasCompanyName || string.Equals(data.CompanyName, req.CompanyName, StringComparison.Ordinal))
                && (!req.HasProductName || string.Equals(data.ProductName, req.ProductName, StringComparison.Ordinal))
                && (!req.HasBundleVersion || string.Equals(data.BundleVersion, req.BundleVersion, StringComparison.Ordinal));
            data.Verified = verified;
            if (!req.DryRun) data.ChangedAssets.Add("ProjectSettings/ProjectSettings.asset");
            data.Message = req.DryRun
                ? "Official Dry-run 预览完成。"
                : (verified ? "已通过 Official Pipeline 更新 PlayerSettings 并回读。" : "Official Pipeline 更新 PlayerSettings 后回读校验未完全匹配。");
            return JsonSerializer.Serialize(data, SerializerOptions);
        }

        if (action is "add_tag" or "add_layer")
        {
            var settingsObj = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (action == "add_tag")
            {
                settingsObj["add-tags"] = new[] { req.TagName };
            }
            else
            {
                if (req.LayerIndex >= 0 && (req.LayerIndex < 8 || req.LayerIndex > 31))
                {
                    throw new OfficialPipelineException(
                        ErrorCodes.InvalidArgument,
                        "layerIndex 必须在 8 到 31 之间。");
                }

                var idx = req.LayerIndex >= 8
                    ? req.LayerIndex
                    : await ResolveFreeLayerIndexAsync(client, projectPath, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
                settingsObj["set-layers"] = new[] { new { index = idx, name = req.LayerName } };
            }

            var p = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["settings"] = settingsObj,
                ["confirm"] = !req.DryRun,
                ["dry-run"] = req.DryRun
            };
            await client.ExecuteAsync(projectPath, "settings.tags_layers set", p, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            var data = await ReadAllOnlineSettingsAsync(client, projectPath, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            data.Action = action;
            data.DryRun = req.DryRun;
            data.Changed = !req.DryRun;
            var verified = !req.DryRun && (action == "add_tag"
                ? data.Tags.Contains(req.TagName, StringComparer.Ordinal)
                : data.Layers.Contains(req.LayerName, StringComparer.Ordinal));
            data.Verified = verified;
            if (!req.DryRun) data.ChangedAssets.Add("ProjectSettings/TagManager.asset");
            data.Message = req.DryRun
                ? "Official Dry-run 预览完成。"
                : (verified ? "已通过 Official Pipeline 更新 Tags/Layers 并回读。" : "Official Pipeline 更新 Tags/Layers 后回读未找到目标项。");
            return JsonSerializer.Serialize(data, SerializerOptions);
        }

        if (action == "set_build_scenes")
        {
            if (!req.HasBuildScenes)
            {
                throw new OfficialPipelineException(ErrorCodes.InvalidArgument, "set_build_scenes 需要提供 buildScenes 数组。");
            }

            foreach (var scene in req.BuildScenes)
            {
                var normalized = scene.Path.Replace('\\', '/').Trim();
                if (!normalized.StartsWith("Assets/", StringComparison.Ordinal)
                    || !normalized.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)
                    || normalized.Contains("..", StringComparison.Ordinal))
                {
                    throw new OfficialPipelineException(ErrorCodes.InvalidArgument, "Build 场景路径必须是 Assets/ 下的 .unity 文件：" + scene.Path);
                }

                scene.Path = normalized;
            }

            if (req.DryRun)
            {
                var preview = await ReadAllOnlineSettingsAsync(client, projectPath, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
                preview.Action = "set_build_scenes";
                preview.DryRun = true;
                preview.Changed = false;
                preview.Verified = false;
                preview.BuildScenes = req.BuildScenes;
                preview.Message = $"Official Dry-run 预览：将把 Build 场景列表更新为 {req.BuildScenes.Count} 项。";
                return JsonSerializer.Serialize(preview, SerializerOptions);
            }

            var current = await ReadAllOnlineSettingsAsync(client, projectPath, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            foreach (var existing in current.BuildScenes)
            {
                if (!string.IsNullOrWhiteSpace(existing.Path))
                {
                    await client.ExecuteAsync(
                        projectPath,
                        "scene remove_from_build",
                        new Dictionary<string, object?>(StringComparer.Ordinal) { ["path"] = existing.Path },
                        timeoutMilliseconds,
                        cancellationToken).ConfigureAwait(false);
                }
            }

            foreach (var scene in req.BuildScenes)
            {
                await client.ExecuteAsync(
                    projectPath,
                    "scene add_to_build",
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["path"] = scene.Path,
                        ["enabled"] = scene.Enabled
                    },
                    timeoutMilliseconds,
                    cancellationToken).ConfigureAwait(false);
            }

            var after = await ReadAllOnlineSettingsAsync(client, projectPath, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            after.Action = "set_build_scenes";
            after.DryRun = false;
            after.Changed = true;
            after.Verified = after.BuildScenes.Count == req.BuildScenes.Count
                && after.BuildScenes.Zip(req.BuildScenes).All(pair =>
                    string.Equals(pair.First.Path.Replace('\\', '/'), pair.Second.Path, StringComparison.OrdinalIgnoreCase)
                    && pair.First.Enabled == pair.Second.Enabled);
            after.ChangedAssets.Add("ProjectSettings/EditorBuildSettings.asset");
            after.Message = after.Verified
                ? "已通过 Official Pipeline 更新 Build 场景列表并回读校验通过。"
                : "已调用 Official Pipeline 更新 Build 场景列表，但回读未匹配期望列表。";
            return JsonSerializer.Serialize(after, SerializerOptions);
        }

        throw new OfficialPipelineException(ErrorCodes.CapabilityUnsupported, $"Official Provider 暂不支持 action={action}。");
    }

    private static async Task<int> ResolveFreeLayerIndexAsync(
        IOfficialPipelineClient client,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var (data, rawLayerSlots) = await ReadAllOnlineSettingsWithSlotsAsync(client, projectPath, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);

        var isIndexedSlotArray = rawLayerSlots.Count >= 32 || rawLayerSlots.Any(string.IsNullOrWhiteSpace);
        if (isIndexedSlotArray)
        {
            for (var i = 8; i <= 31; i++)
            {
                if (i >= rawLayerSlots.Count || string.IsNullOrWhiteSpace(rawLayerSlots[i]))
                {
                    return i;
                }
            }

            throw new OfficialPipelineException(ErrorCodes.PreconditionFailed, "TagManager 没有空闲的 User Layer 槽位（8-31）。");
        }

        if (rawLayerSlots.Count == 0)
        {
            return 8;
        }

        var builtInLayers = new HashSet<string>(StringComparer.Ordinal)
        {
            "Default",
            "TransparentFX",
            "Ignore Raycast",
            "Water",
            "UI"
        };
        var userLayerCount = data.Layers.Count(l => !builtInLayers.Contains(l));
        var candidate = 8 + userLayerCount;
        if (candidate <= 31)
        {
            return candidate;
        }

        throw new OfficialPipelineException(ErrorCodes.PreconditionFailed, "TagManager 没有空闲的 User Layer 槽位（8-31）。");
    }

    private static async Task<UnityProjectSettingsData> ReadAllOnlineSettingsAsync(
        IOfficialPipelineClient client,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var (data, _) = await ReadAllOnlineSettingsWithSlotsAsync(client, projectPath, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        return data;
    }

    private static async Task<(UnityProjectSettingsData Data, List<string?> RawLayerSlots)> ReadAllOnlineSettingsWithSlotsAsync(
        IOfficialPipelineClient client,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var playerRes = await client.ExecuteAsync(projectPath, "settings.player get", new Dictionary<string, object?>(), timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        var buildRes = await client.ExecuteAsync(projectPath, "build get_settings", new Dictionary<string, object?>(), timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        var tlRes = await client.ExecuteAsync(projectPath, "settings.tags_layers get", new Dictionary<string, object?>(), timeoutMilliseconds, cancellationToken).ConfigureAwait(false);

        var data = new UnityProjectSettingsData
        {
            ProjectPath = projectPath,
            Source = "editor:official",
            Verified = true
        };
        var rawLayerSlots = new List<string?>();

        if (playerRes.TryGetProperty("values", out var pv) && pv.ValueKind == JsonValueKind.Object)
        {
            data.CompanyName = ReadString(pv, "companyName") ?? ReadString(pv, "company-name") ?? string.Empty;
            data.ProductName = ReadString(pv, "productName") ?? ReadString(pv, "product-name") ?? string.Empty;
            data.BundleVersion = ReadString(pv, "bundleVersion") ?? ReadString(pv, "bundle-version") ?? string.Empty;
        }

        if (buildRes.TryGetProperty("scenes", out var scEl) && scEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in scEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    data.BuildScenes.Add(new UnityBuildSceneEntry { Path = item.GetString() ?? string.Empty, Enabled = true });
                }
                else if (item.ValueKind == JsonValueKind.Object)
                {
                    data.BuildScenes.Add(new UnityBuildSceneEntry
                    {
                        Path = ReadString(item, "path") ?? string.Empty,
                        Enabled = !item.TryGetProperty("enabled", out var en) || en.ValueKind != JsonValueKind.False
                    });
                }
            }
        }

        if (tlRes.TryGetProperty("values", out var tv) && tv.ValueKind == JsonValueKind.Object)
        {
            if (tv.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in tagsEl.EnumerateArray())
                {
                    if (t.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(t.GetString()))
                        data.Tags.Add(t.GetString()!);
                }
            }

            if (tv.TryGetProperty("layers", out var layersEl) && layersEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var l in layersEl.EnumerateArray())
                {
                    var layerValue = l.ValueKind == JsonValueKind.String ? l.GetString() : null;
                    rawLayerSlots.Add(layerValue);
                    if (!string.IsNullOrWhiteSpace(layerValue))
                        data.Layers.Add(layerValue!);
                }
            }
        }

        return (data, rawLayerSlots);
    }

    public static async Task<string> ExecuteScriptRecompileAsync(
        IOfficialPipelineClient client,
        JsonElement input,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var focus = input.TryGetProperty("focus", out var fEl) && fEl.ValueKind == JsonValueKind.True;
        var timeoutSec = input.TryGetProperty("timeoutSeconds", out var tEl) && tEl.TryGetInt32(out var t) ? t : 120;
        var sw = Stopwatch.StartNew();

        try
        {
            await client.ExecuteAsync(
                projectPath,
                "script recompile",
                new Dictionary<string, object?>(StringComparer.Ordinal) { ["focus"] = focus },
                timeoutMilliseconds,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OfficialPipelineException ex) when (ex.Code is ErrorCodes.EditorDisconnected or ErrorCodes.EditorNotReady)
        {
            // Domain reload may tear down the HTTP connection immediately.
        }

        var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(timeoutSec, 5, 600));
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(RecompilePollMs, cancellationToken).ConfigureAwait(false);
            try
            {
                var statusRes = await client.ExecuteAsync(
                    projectPath,
                    "script recompile_status",
                    new Dictionary<string, object?>(),
                    timeoutMilliseconds,
                    cancellationToken).ConfigureAwait(false);
                var status = (ReadString(statusRes, "status") ?? string.Empty).ToLowerInvariant();
                if (status is "triggered" or "compiling" or "in_progress" or "pending")
                {
                    continue;
                }

                var failed = statusRes.TryGetProperty("failed", out var failEl) && failEl.ValueKind == JsonValueKind.True;
                var compFailed = statusRes.TryGetProperty("compilationFailed", out var cfEl) && cfEl.ValueKind == JsonValueKind.True;
                var errors = ReadStringArray(statusRes, "errors");
                var compiled = !failed && !compFailed && status is "completed" or "up_to_date" or "";

                if (status == "completed" && !failed && !compFailed)
                {
                    await WaitForDomainReloadSettleAsync(client, projectPath, timeoutMilliseconds, deadline, cancellationToken).ConfigureAwait(false);
                }

                return JsonSerializer.Serialize(new UnityScriptRecompileData
                {
                    Status = string.IsNullOrEmpty(status) ? (compiled ? "completed" : "failed") : status,
                    Compiled = compiled,
                    Failed = failed || compFailed,
                    CompilationFailed = compFailed,
                    DurationMs = sw.ElapsedMilliseconds,
                    Errors = errors,
                    Message = compiled ? "Unity 脚本编译完成。" : "Unity 脚本编译失败。"
                }, SerializerOptions);
            }
            catch (OfficialPipelineException ex) when (ex.Code is ErrorCodes.EditorDisconnected or ErrorCodes.EditorNotFound or ErrorCodes.EditorNotReady)
            {
                // Domain reload in progress; keep polling until deadline.
            }
        }

        throw new OfficialPipelineException(ErrorCodes.Timeout, "等待 Unity 脚本编译超时。");
    }

    private static async Task WaitForDomainReloadSettleAsync(
        IOfficialPipelineClient client,
        string projectPath,
        int timeoutMilliseconds,
        DateTimeOffset deadline,
        CancellationToken cancellationToken)
    {
        // Unity fires compilationFinished slightly before tearing down the AppDomain for Domain Reload;
        // pause briefly and confirm /api/editor_status + script recompile_status respond stably as ready.
        await Task.Delay(750, cancellationToken).ConfigureAwait(false);
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var snap = await client.GetStatusAsync(projectPath, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
                if (string.Equals(snap.State, "ready", StringComparison.OrdinalIgnoreCase)
                    && snap.IsCompiling != true
                    && snap.IsDomainReloading != true)
                {
                    await client.ExecuteAsync(
                        projectPath,
                        "script recompile_status",
                        new Dictionary<string, object?>(),
                        timeoutMilliseconds,
                        cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
            catch (OfficialPipelineException ex) when (
                ex.Code is ErrorCodes.EditorDisconnected or ErrorCodes.EditorNotFound or ErrorCodes.EditorNotReady
                || (ex.Code == ErrorCodes.ExecutionFailed
                    && ex.Details.TryGetValue("stage", out var stage)
                    && string.Equals(stage, "editor.status", StringComparison.Ordinal)))
            {
                // Domain reload tearing down or restarting listener; continue waiting until ready.
            }

            await Task.Delay(RecompilePollMs, cancellationToken).ConfigureAwait(false);
        }

        throw new OfficialPipelineException(ErrorCodes.Timeout, "等待 Unity Domain Reload 恢复超时。");
    }

    public static async Task<string> ExecuteScriptAttachAsync(
        IOfficialPipelineClient client,
        JsonElement input,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var target = ReadString(input, "target") ?? string.Empty;
        var scriptPath = ReadString(input, "scriptPath") ?? string.Empty;
        var typeName = ReadString(input, "typeName") ?? string.Empty;
        var dryRun = input.TryGetProperty("dryRun", out var dr) && dr.ValueKind == JsonValueKind.True;

        var resolvedTarget = await ResolveSceneTargetAsync(client, projectPath, target, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        if (dryRun)
        {
            return JsonSerializer.Serialize(new UnityScriptAttachData
            {
                Target = target,
                ScriptPath = scriptPath,
                TypeName = typeName,
                ComponentName = !string.IsNullOrWhiteSpace(typeName) ? typeName : Path.GetFileNameWithoutExtension(scriptPath),
                DryRun = true,
                Attached = false,
                Verified = false,
                Message = $"Dry-run 预览：目标 {target} 存在，待挂载 {(string.IsNullOrWhiteSpace(typeName) ? scriptPath : typeName)}。"
            }, SerializerOptions);
        }

        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["target"] = resolvedTarget
        };
        if (!string.IsNullOrWhiteSpace(scriptPath)) parameters["script"] = scriptPath;
        if (!string.IsNullOrWhiteSpace(typeName)) parameters["type"] = typeName;

        var res = await client.ExecuteAsync(projectPath, "script attach", parameters, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        var compName = ReadString(res, "type") ?? ReadString(res, "name") ?? (!string.IsNullOrWhiteSpace(typeName) ? typeName : Path.GetFileNameWithoutExtension(scriptPath));
        return JsonSerializer.Serialize(new UnityScriptAttachData
        {
            Target = target,
            ScriptPath = scriptPath,
            TypeName = typeName,
            ComponentName = compName,
            DryRun = false,
            Attached = true,
            Verified = true,
            Message = $"已将 {compName} 挂载到 {target}。"
        }, SerializerOptions);
    }

    public static async Task<string> ExecuteAssetFindAsync(
        IOfficialPipelineClient client,
        JsonElement input,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var query = ReadString(input, "query") ?? string.Empty;
        var assetType = ReadString(input, "assetType") ?? string.Empty;
        var folder = ReadString(input, "folder") ?? "Assets";
        var limit = input.TryGetProperty("limit", out var lEl) && lEl.TryGetInt32(out var l) ? l : 50;

        var mappedType = assetType.Trim().ToLowerInvariant() switch
        {
            "script" => "MonoScript",
            "prefab" => "GameObject",
            "scene" => "SceneAsset",
            "animator" => "AnimatorController",
            _ => assetType.Trim()
        };

        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["search-in"] = folder,
            ["limit"] = limit
        };
        if (!string.IsNullOrWhiteSpace(query)) parameters["name"] = query;
        if (!string.IsNullOrWhiteSpace(mappedType)) parameters["type"] = mappedType;
        if (string.IsNullOrWhiteSpace(query) && string.IsNullOrWhiteSpace(mappedType))
        {
            parameters["type"] = "Object";
        }

        var res = await client.ExecuteAsync(projectPath, "asset find", parameters, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        var data = new UnityAssetFindData
        {
            Source = "editor:official",
            Query = query,
            AssetType = assetType,
            Folder = folder
        };

        if (res.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in assetsEl.EnumerateArray())
            {
                var path = ReadString(item, "assetPath") ?? ReadString(item, "path") ?? string.Empty;
                data.Items.Add(new UnityAssetFindItem
                {
                    AssetPath = path,
                    Name = Path.GetFileNameWithoutExtension(path),
                    AssetType = ReadString(item, "type") ?? string.Empty,
                    Guid = ReadString(item, "guid") ?? string.Empty
                });
            }
        }

        data.TotalCount = data.Items.Count;
        return JsonSerializer.Serialize(data, SerializerOptions);
    }

    public static async Task<string> ExecuteComponentRemoveAsync(
        IOfficialPipelineClient client,
        JsonElement input,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var target = ReadString(input, "target") ?? string.Empty;
        var componentType = ReadString(input, "componentType") ?? string.Empty;
        var dryRun = input.TryGetProperty("dryRun", out var dr) && dr.ValueKind == JsonValueKind.True;

        var resolvedTarget = await ResolveSceneTargetAsync(client, projectPath, target, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        if (dryRun)
        {
            return JsonSerializer.Serialize(new UnityComponentRemoveData
            {
                Target = target,
                ComponentType = componentType,
                DryRun = true,
                Removed = false,
                Verified = false,
                Message = $"Dry-run 预览：目标 {target} 存在，待移除组件 {componentType}。"
            }, SerializerOptions);
        }

        await client.ExecuteAsync(
            projectPath,
            "component remove",
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["target"] = resolvedTarget,
                ["type"] = componentType
            },
            timeoutMilliseconds,
            cancellationToken).ConfigureAwait(false);

        var afterHierarchy = await client.ExecuteAsync(
            projectPath,
            "scene get_hierarchy",
            new Dictionary<string, object?>(StringComparer.Ordinal),
            timeoutMilliseconds,
            cancellationToken).ConfigureAwait(false);

        var remainingComponents = new List<string>();
        var verified = false;
        if ((TryFindNode(afterHierarchy, resolvedTarget, string.Empty, out var node, out _)
             || TryFindNode(afterHierarchy, target, string.Empty, out node, out _))
            && node.TryGetProperty("components", out var compEl)
            && compEl.ValueKind == JsonValueKind.Array)
        {
            remainingComponents = ReadStringArray(node, "components");
            verified = !remainingComponents.Any(c => MatchesComponentType(c, componentType));
        }

        return JsonSerializer.Serialize(new UnityComponentRemoveData
        {
            Target = target,
            ComponentType = componentType,
            DryRun = false,
            Removed = true,
            Verified = verified,
            RemainingComponents = remainingComponents,
            Message = verified
                ? $"已从 {target} 移除组件 {componentType}。"
                : $"已请求从 {target} 移除组件 {componentType}，但回读未确认组件已移除。"
        }, SerializerOptions);
    }

    private static async Task<string> ResolveSceneTargetAsync(
        IOfficialPipelineClient client,
        string projectPath,
        string target,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var hierarchy = await client.ExecuteAsync(
            projectPath,
            "scene get_hierarchy",
            new Dictionary<string, object?>(StringComparer.Ordinal),
            timeoutMilliseconds,
            cancellationToken).ConfigureAwait(false);

        if (TryFindNodeGlobalId(hierarchy, target, string.Empty, out var globalId))
        {
            return globalId;
        }

        throw new OfficialPipelineException(ErrorCodes.NotFound, "场景中未找到目标 GameObject：" + target);
    }

    private static bool TryFindNodeGlobalId(JsonElement element, string targetPath, string prefix, out string globalId) =>
        TryFindNode(element, targetPath, prefix, out _, out globalId);

    private static bool TryFindNode(JsonElement element, string targetPath, string prefix, out JsonElement matchedNode, out string globalId)
    {
        matchedNode = default;
        globalId = string.Empty;
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var rootKey in new[] { "roots", "gameObjects", "rootObjects" })
            {
                if (element.TryGetProperty(rootKey, out var roots) && roots.ValueKind == JsonValueKind.Array)
                {
                    foreach (var child in roots.EnumerateArray())
                    {
                        if (TryFindNode(child, targetPath, string.Empty, out matchedNode, out globalId)) return true;
                    }

                    return false;
                }
            }

            var name = ReadString(element, "name") ?? string.Empty;
            var currentPath = string.IsNullOrEmpty(prefix) ? name : prefix + "/" + name;
            var hierarchyPath = ReadString(element, "hierarchyPath");
            var path = ReadString(element, "path");
            var nodeGlobalId = ReadString(element, "globalId");
            var instanceId = ReadIdString(element, "instanceId");

            var trimmedTarget = targetPath.Trim();
            var targetNoSlash = trimmedTarget.TrimStart('/');
            var allowBareNameMatch = !trimmedTarget.Contains('/', StringComparison.Ordinal);

            var isMatch =
                (!string.IsNullOrWhiteSpace(hierarchyPath)
                    && (string.Equals(hierarchyPath, trimmedTarget, StringComparison.Ordinal)
                        || string.Equals(hierarchyPath.TrimStart('/'), targetNoSlash, StringComparison.Ordinal)))
                || (!string.IsNullOrWhiteSpace(path)
                    && (string.Equals(path, trimmedTarget, StringComparison.Ordinal)
                        || string.Equals(path.TrimStart('/'), targetNoSlash, StringComparison.Ordinal)))
                || (!string.IsNullOrEmpty(currentPath) && string.Equals(currentPath, targetNoSlash, StringComparison.Ordinal))
                || (allowBareNameMatch && !string.IsNullOrEmpty(name) && string.Equals(name, trimmedTarget, StringComparison.Ordinal))
                || (!string.IsNullOrWhiteSpace(nodeGlobalId) && string.Equals(nodeGlobalId, trimmedTarget, StringComparison.Ordinal))
                || (!string.IsNullOrWhiteSpace(instanceId)
                    && (string.Equals(instanceId, trimmedTarget, StringComparison.Ordinal)
                        || string.Equals("instanceId:" + instanceId, trimmedTarget, StringComparison.Ordinal)));

            if (isMatch)
            {
                matchedNode = element;
                globalId = ResolveNodeIdentifier(nodeGlobalId, hierarchyPath, path, instanceId, currentPath);
                return true;
            }

            if (element.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
            {
                foreach (var child in children.EnumerateArray())
                {
                    if (TryFindNode(child, targetPath, currentPath, out matchedNode, out globalId)) return true;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (TryFindNode(item, targetPath, prefix, out matchedNode, out globalId)) return true;
            }
        }

        return false;
    }

    private static string ResolveNodeIdentifier(
        string? globalId,
        string? hierarchyPath,
        string? path,
        string? instanceId,
        string currentPath)
    {
        if (!string.IsNullOrWhiteSpace(globalId))
        {
            return globalId;
        }

        if (!string.IsNullOrWhiteSpace(hierarchyPath))
        {
            return hierarchyPath.StartsWith('/') ? hierarchyPath : "/" + hierarchyPath;
        }

        if (!string.IsNullOrWhiteSpace(path))
        {
            return path.StartsWith('/') ? path : "/" + path;
        }

        if (!string.IsNullOrWhiteSpace(instanceId))
        {
            return instanceId;
        }

        return string.IsNullOrEmpty(currentPath)
            ? string.Empty
            : (currentPath.StartsWith('/') ? currentPath : "/" + currentPath);
    }

    private static bool MatchesComponentType(string actual, string requested)
    {
        if (string.Equals(actual, requested, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var reqDot = requested.LastIndexOf('.');
        var actDot = actual.LastIndexOf('.');
        if (reqDot >= 0 && actDot >= 0)
        {
            return false;
        }

        var reqShort = reqDot >= 0 ? requested[(reqDot + 1)..] : requested;
        var actShort = actDot >= 0 ? actual[(actDot + 1)..] : actual;
        return string.Equals(actShort, reqShort, StringComparison.OrdinalIgnoreCase);
    }

    private static string? ReadIdString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var val))
        {
            return null;
        }

        return val.ValueKind switch
        {
            JsonValueKind.String => val.GetString(),
            JsonValueKind.Number => val.GetRawText(),
            _ => null
        };
    }

    private static List<string> ReadStringArray(JsonElement element, string name)
    {
        var list = new List<string>();
        if (element.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                {
                    list.Add(item.GetString()!);
                }
            }
        }

        return list;
    }

    private static UnityProjectSettingsUpdateRequest DeserializeProjectSettingsRequest(JsonElement root)
    {
        var req = JsonSerializer.Deserialize<UnityProjectSettingsUpdateRequest>(root.GetRawText(), SerializerOptions)
                  ?? new UnityProjectSettingsUpdateRequest();
        if (root.ValueKind != JsonValueKind.Object)
        {
            return req;
        }

        if (!root.TryGetProperty("hasCompanyName", out _) && root.TryGetProperty("companyName", out _)) req.HasCompanyName = true;
        if (!root.TryGetProperty("hasProductName", out _) && root.TryGetProperty("productName", out _)) req.HasProductName = true;
        if (!root.TryGetProperty("hasBundleVersion", out _) && root.TryGetProperty("bundleVersion", out _)) req.HasBundleVersion = true;
        if (!root.TryGetProperty("hasApplicationIdentifier", out _) && root.TryGetProperty("applicationIdentifier", out _)) req.HasApplicationIdentifier = true;
        if (!root.TryGetProperty("hasScriptingDefineSymbols", out _) && root.TryGetProperty("scriptingDefineSymbols", out _)) req.HasScriptingDefineSymbols = true;
        if (!root.TryGetProperty("hasRunInBackground", out _) && root.TryGetProperty("runInBackground", out _)) req.HasRunInBackground = true;
        if (!root.TryGetProperty("hasBuildScenes", out _) && root.TryGetProperty("buildScenes", out _)) req.HasBuildScenes = true;
        return req;
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString()
            : null;
}
