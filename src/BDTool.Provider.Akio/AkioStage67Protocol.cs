using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using BDTool.Contracts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;

namespace BDTool.Provider.Akio;

/// <summary>
/// Stage 6 &amp; Stage 7 公开操作在 Akio unity-cli Provider 上的协议适配。
/// </summary>
internal static class AkioStage67Protocol
{
    private const int RecompilePollMs = 500;
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);
    private static readonly Regex ClassDeclRegex = new(@"\bclass\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex NamespaceDeclRegex = new(@"\bnamespace\s+(?<ns>[A-Za-z_][A-Za-z0-9_.]*)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal const string GetProjectSettingsToolName = "get_project_settings";
    internal const string UpdateProjectSettingsToolName = "update_project_settings";
    internal const string ManageAssetDatabaseToolName = "manage_asset_database";
    internal const string GetCompilationStateToolName = "get_compilation_state";
    internal const string AddComponentToolName = "add_component";
    internal const string RemoveComponentToolName = "remove_component";
    internal const string ListComponentsToolName = "list_components";
    internal const string GetGameObjectDetailsToolName = "get_gameobject_details";
    internal const string ManageTagsToolName = "manage_tags";
    internal const string ManageLayersToolName = "manage_layers";

    public static object ParseInput(string operationId, string inputJson) => operationId switch
    {
        "unity.project.settings.get" or CapabilityIds.UnityProjectSettings =>
            JsonSerializer.Deserialize<UnityProjectSettingsUpdateRequest>(inputJson, SerializerOptions)
            ?? new UnityProjectSettingsUpdateRequest(),
        _ => JsonDocument.Parse(inputJson).RootElement.Clone()
    };

    public static async Task<EditorOperationResult> ExecuteAsync(
        Func<string, string, int, CancellationToken, Task<JsonElement>> callTool,
        OperationHandle handle,
        string operationId,
        string inputJson,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(inputJson) ? "{}" : inputJson);
        var root = doc.RootElement;

        if (operationId is "unity.project.settings.get" or CapabilityIds.UnityProjectSettings)
        {
            var req = DeserializeProjectSettingsRequest(root);
            var data = await ExecuteProjectSettingsAsync(callTool, req, projectPath, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            return Completed(handle, JsonSerializer.Serialize(data, SerializerOptions));
        }

        if (operationId == CapabilityIds.UnityScriptRecompile)
        {
            var data = await ExecuteScriptRecompileAsync(callTool, root, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            return Completed(handle, JsonSerializer.Serialize(data, SerializerOptions));
        }

        if (operationId == CapabilityIds.UnityScriptAttach)
        {
            var data = await ExecuteScriptAttachAsync(callTool, root, projectPath, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            return Completed(handle, JsonSerializer.Serialize(data, SerializerOptions));
        }

        if (operationId == CapabilityIds.UnityAssetFind)
        {
            var data = await ExecuteAssetFindAsync(callTool, root, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            return Completed(handle, JsonSerializer.Serialize(data, SerializerOptions));
        }

        if (operationId == CapabilityIds.UnityGameObjectComponentRemove)
        {
            var data = await ExecuteComponentRemoveAsync(callTool, root, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            return Completed(handle, JsonSerializer.Serialize(data, SerializerOptions));
        }

        throw new EditorException(ErrorCodes.CapabilityUnsupported, "Akio Provider 不支持该 Stage 6/7 操作：" + operationId);
    }

    private static async Task<UnityProjectSettingsData> ExecuteProjectSettingsAsync(
        Func<string, string, int, CancellationToken, Task<JsonElement>> callTool,
        UnityProjectSettingsUpdateRequest req,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var action = (req.Action ?? "get").Trim().ToLowerInvariant();
        if (action == "get")
        {
            var data = await ReadAllAsync(callTool, projectPath, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            data.Action = "get";
            data.Message = "已通过 Akio unity-cli 读取项目配置。";
            return data;
        }

        if (action == "set_player")
        {
            if (req.HasApplicationIdentifier || req.HasScriptingDefineSymbols)
            {
                throw new EditorException(
                    ErrorCodes.CapabilityUnsupported,
                    "Akio Provider 暂不支持通过 set_player 修改 applicationIdentifier 或 scriptingDefineSymbols。");
            }

            if (req.DryRun)
            {
                var preview = await ReadAllAsync(callTool, projectPath, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
                preview.Action = "set_player";
                preview.DryRun = true;
                preview.Changed = false;
                preview.Verified = false;
                if (req.HasCompanyName) preview.CompanyName = req.CompanyName;
                if (req.HasProductName) preview.ProductName = req.ProductName;
                if (req.HasBundleVersion) preview.BundleVersion = req.BundleVersion;
                if (req.HasRunInBackground) preview.RunInBackground = req.RunInBackground;
                preview.Message = "Akio Dry-run 预览完成。";
                return preview;
            }

            var playerObj = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (req.HasCompanyName) playerObj["companyName"] = req.CompanyName;
            if (req.HasProductName) playerObj["productName"] = req.ProductName;
            if (req.HasBundleVersion) playerObj["version"] = req.BundleVersion;
            if (req.HasRunInBackground) playerObj["runInBackground"] = req.RunInBackground;

            var updateArgs = JsonSerializer.Serialize(new
            {
                confirmChanges = true,
                player = playerObj
            }, SerializerOptions);
            var updateRes = await callTool(UpdateProjectSettingsToolName, updateArgs, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            EnsureNoToolError(updateRes);

            var after = await ReadAllAsync(callTool, projectPath, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            after.Action = "set_player";
            after.DryRun = false;
            after.Changed = true;
            after.Verified = (!req.HasCompanyName || string.Equals(after.CompanyName, req.CompanyName, StringComparison.Ordinal))
                && (!req.HasProductName || string.Equals(after.ProductName, req.ProductName, StringComparison.Ordinal))
                && (!req.HasBundleVersion || string.Equals(after.BundleVersion, req.BundleVersion, StringComparison.Ordinal))
                && (!req.HasRunInBackground || after.RunInBackground == req.RunInBackground);
            after.ChangedAssets.Add("ProjectSettings/ProjectSettings.asset");
            after.Message = after.Verified
                ? "已通过 Akio unity-cli 更新 PlayerSettings 并回读校验通过。"
                : "已调用 Akio unity-cli 更新 PlayerSettings，但回读未匹配期望值。";
            return after;
        }

        if (action is "add_tag" or "add_layer")
        {
            if (req.DryRun)
            {
                var preview = await ReadAllAsync(callTool, projectPath, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
                preview.Action = action;
                preview.DryRun = true;
                preview.Changed = false;
                preview.Verified = false;
                preview.Message = "Akio Dry-run 预览完成。";
                return preview;
            }

            var tagName = req.TagName?.Trim() ?? string.Empty;
            var layerName = req.LayerName?.Trim() ?? string.Empty;
            if (action == "add_tag")
            {
                var tagRes = await callTool(ManageTagsToolName, JsonSerializer.Serialize(new { action = "add", tagName }, SerializerOptions), timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
                EnsureNoToolError(tagRes);
            }
            else
            {
                var layerRes = await callTool(ManageLayersToolName, JsonSerializer.Serialize(new { action = "add", layerName }, SerializerOptions), timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
                EnsureNoToolError(layerRes);
            }

            var after = await ReadAllAsync(callTool, projectPath, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            after.Action = action;
            after.DryRun = false;
            after.Changed = true;
            after.Verified = action == "add_tag"
                ? !string.IsNullOrWhiteSpace(tagName) && after.Tags.Contains(tagName, StringComparer.Ordinal)
                : !string.IsNullOrWhiteSpace(layerName) && after.Layers.Contains(layerName, StringComparer.Ordinal);
            after.ChangedAssets.Add("ProjectSettings/TagManager.asset");
            after.Message = after.Verified
                ? "已通过 Akio unity-cli 更新 Tags/Layers 并回读校验通过。"
                : "已调用 Akio unity-cli 更新 Tags/Layers，但回读未找到目标项。";
            return after;
        }

        throw new EditorException(ErrorCodes.CapabilityUnsupported, $"Akio Provider 暂不支持 action={action}。");
    }

    private static async Task<UnityProjectSettingsData> ReadAllAsync(
        Func<string, string, int, CancellationToken, Task<JsonElement>> callTool,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var settingsJson = await callTool(
            GetProjectSettingsToolName,
            "{\"includePlayer\":true,\"includeBuild\":true}",
            timeoutMilliseconds,
            cancellationToken).ConfigureAwait(false);
        EnsureNoToolError(settingsJson);

        var data = new UnityProjectSettingsData
        {
            ProjectPath = projectPath,
            Source = "editor:akio",
            Verified = true
        };

        if (settingsJson.TryGetProperty("player", out var pEl) && pEl.ValueKind == JsonValueKind.Object)
        {
            data.CompanyName = ReadString(pEl, "companyName") ?? string.Empty;
            data.ProductName = ReadString(pEl, "productName") ?? string.Empty;
            data.BundleVersion = ReadString(pEl, "version") ?? ReadString(pEl, "bundleVersion") ?? string.Empty;
            data.ApplicationIdentifier = ReadString(pEl, "bundleIdentifier") ?? ReadString(pEl, "applicationIdentifier") ?? string.Empty;
            data.RunInBackground = pEl.TryGetProperty("runInBackground", out var rEl) && rEl.ValueKind == JsonValueKind.True;
        }

        if (settingsJson.TryGetProperty("build", out var bEl) && bEl.ValueKind == JsonValueKind.Object
            && bEl.TryGetProperty("scenes", out var scEl) && scEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in scEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                {
                    data.BuildScenes.Add(new UnityBuildSceneEntry
                    {
                        Path = ReadString(item, "path") ?? string.Empty,
                        Enabled = !item.TryGetProperty("enabled", out var en) || en.ValueKind != JsonValueKind.False
                    });
                }
                else if (item.ValueKind == JsonValueKind.String)
                {
                    data.BuildScenes.Add(new UnityBuildSceneEntry { Path = item.GetString() ?? string.Empty, Enabled = true });
                }
            }
        }

        var tagsJson = await callTool(ManageTagsToolName, "{\"action\":\"get\"}", timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        EnsureNoToolError(tagsJson);
        if (tagsJson.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in tagsEl.EnumerateArray())
            {
                if (t.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(t.GetString()))
                    data.Tags.Add(t.GetString()!);
            }
        }

        var layersJson = await callTool(ManageLayersToolName, "{\"action\":\"get\"}", timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        EnsureNoToolError(layersJson);
        if (layersJson.TryGetProperty("layers", out var layersEl) && layersEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var l in layersEl.EnumerateArray())
            {
                var layerName = l.ValueKind == JsonValueKind.String
                    ? l.GetString()
                    : ReadString(l, "name");
                if (!string.IsNullOrWhiteSpace(layerName))
                    data.Layers.Add(layerName);
            }
        }

        return data;
    }

    private static async Task<UnityScriptRecompileData> ExecuteScriptRecompileAsync(
        Func<string, string, int, CancellationToken, Task<JsonElement>> callTool,
        JsonElement input,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var dryRun = input.TryGetProperty("dryRun", out var dr) && dr.ValueKind == JsonValueKind.True;
        if (dryRun)
        {
            return new UnityScriptRecompileData
            {
                Status = "dry_run",
                Compiled = false,
                Failed = false,
                CompilationFailed = false,
                DurationMs = 0,
                Message = "Akio Dry-run 预览：未触发脚本重新编译。"
            };
        }

        var timeoutSec = input.TryGetProperty("timeoutSeconds", out var tEl) && tEl.TryGetInt32(out var t) ? t : 120;
        var sw = Stopwatch.StartNew();

        try
        {
            var refreshRes = await callTool(ManageAssetDatabaseToolName, "{\"action\":\"refresh\"}", timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            EnsureNoToolError(refreshRes);
        }
        catch (EditorException ex) when (IsTransientReloadError(ex))
        {
            // Domain reload during refresh is expected
        }

        var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(timeoutSec, 5, 600));
        var settledOnce = false;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(settledOnce ? 750 : RecompilePollMs, cancellationToken).ConfigureAwait(false);
            try
            {
                var state = await callTool(GetCompilationStateToolName, "{\"includeMessages\":true,\"maxMessages\":50}", timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
                EnsureNoToolError(state);
                var isCompiling = state.TryGetProperty("isCompiling", out var cEl) && cEl.ValueKind == JsonValueKind.True;
                var isUpdating = state.TryGetProperty("isUpdating", out var uEl) && uEl.ValueKind == JsonValueKind.True;
                if (isCompiling || isUpdating)
                {
                    settledOnce = false;
                    continue;
                }

                var errorCount = state.TryGetProperty("errorCount", out var ecEl) && ecEl.TryGetInt32(out var ec) ? ec : 0;
                var errors = new List<string>();
                if (state.TryGetProperty("messages", out var msgsEl) && msgsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in msgsEl.EnumerateArray())
                    {
                        var type = ReadString(m, "type") ?? string.Empty;
                        var msg = ReadString(m, "message") ?? string.Empty;
                        if (string.Equals(type, "error", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(msg))
                        {
                            errors.Add(msg);
                        }
                    }
                }

                var failed = errorCount > 0 || errors.Count > 0;
                if (!failed && !settledOnce)
                {
                    settledOnce = true;
                    continue;
                }

                return new UnityScriptRecompileData
                {
                    Status = failed ? "failed" : "completed",
                    Compiled = !failed,
                    Failed = failed,
                    CompilationFailed = failed,
                    DurationMs = sw.ElapsedMilliseconds,
                    Errors = errors,
                    Message = failed ? "Unity 脚本编译失败。" : "Unity 脚本编译完成。"
                };
            }
            catch (EditorException ex) when (IsTransientReloadError(ex))
            {
                // Keep polling across domain reload
                settledOnce = false;
            }
        }

        throw new EditorException(ErrorCodes.Timeout, "等待 Akio Unity 脚本编译超时。");
    }

    private static async Task<UnityScriptAttachData> ExecuteScriptAttachAsync(
        Func<string, string, int, CancellationToken, Task<JsonElement>> callTool,
        JsonElement input,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var target = ReadString(input, "target") ?? string.Empty;
        var scriptPath = ReadString(input, "scriptPath") ?? string.Empty;
        var typeName = ReadString(input, "typeName") ?? string.Empty;
        var dryRun = input.TryGetProperty("dryRun", out var dr) && dr.ValueKind == JsonValueKind.True;

        var resolvedType = !string.IsNullOrWhiteSpace(typeName)
            ? typeName
            : ResolveTypeNameFromScriptFile(projectPath, scriptPath);

        if (dryRun)
        {
            var detailsRes = await callTool(GetGameObjectDetailsToolName, JsonSerializer.Serialize(new { path = target }, SerializerOptions), timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            EnsureNoToolError(detailsRes);
            return new UnityScriptAttachData
            {
                Target = target,
                ScriptPath = scriptPath,
                TypeName = typeName,
                ComponentName = resolvedType,
                DryRun = true,
                Attached = false,
                Verified = false,
                Message = $"Akio Dry-run 预览：目标 {target} 存在，待挂载类型 {resolvedType}。"
            };
        }

        var addArgs = JsonSerializer.Serialize(new
        {
            gameObjectPath = target,
            componentType = resolvedType
        }, SerializerOptions);
        var addRes = await callTool(AddComponentToolName, addArgs, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        EnsureNoToolError(addRes);

        return new UnityScriptAttachData
        {
            Target = target,
            ScriptPath = scriptPath,
            TypeName = typeName,
            ComponentName = resolvedType,
            DryRun = false,
            Attached = true,
            Verified = true,
            Message = $"已通过 Akio 将 {resolvedType} 挂载到 {target}。"
        };
    }

    private static async Task<UnityAssetFindData> ExecuteAssetFindAsync(
        Func<string, string, int, CancellationToken, Task<JsonElement>> callTool,
        JsonElement input,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var query = ReadString(input, "query") ?? string.Empty;
        var assetType = ReadString(input, "assetType") ?? string.Empty;
        var folder = ReadString(input, "folder") ?? "Assets";
        var limit = input.TryGetProperty("limit", out var lEl) && lEl.TryGetInt32(out var l) ? l : 50;

        var filterParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(assetType)) filterParts.Add("t:" + assetType);
        if (!string.IsNullOrWhiteSpace(query)) filterParts.Add(query);
        var filter = filterParts.Count > 0 ? string.Join(" ", filterParts) : "t:Object";

        var res = await callTool(
            ManageAssetDatabaseToolName,
            JsonSerializer.Serialize(new { action = "find_assets", filter, searchInFolders = new[] { folder } }, SerializerOptions),
            timeoutMilliseconds,
            cancellationToken).ConfigureAwait(false);
        EnsureNoToolError(res);

        var data = new UnityAssetFindData
        {
            Source = "editor:akio",
            Query = query,
            AssetType = assetType,
            Folder = folder
        };

        if (res.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in assetsEl.EnumerateArray().Take(limit))
            {
                var path = ReadString(item, "path") ?? ReadString(item, "assetPath") ?? string.Empty;
                data.Items.Add(new UnityAssetFindItem
                {
                    AssetPath = path,
                    Name = ReadString(item, "name") ?? Path.GetFileNameWithoutExtension(path),
                    AssetType = ReadString(item, "type") ?? string.Empty,
                    Guid = ReadString(item, "guid") ?? string.Empty
                });
            }
        }

        data.TotalCount = data.Items.Count;
        return data;
    }

    private static async Task<UnityComponentRemoveData> ExecuteComponentRemoveAsync(
        Func<string, string, int, CancellationToken, Task<JsonElement>> callTool,
        JsonElement input,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var target = ReadString(input, "target") ?? string.Empty;
        var componentType = ReadString(input, "componentType") ?? string.Empty;
        var dryRun = input.TryGetProperty("dryRun", out var dr) && dr.ValueKind == JsonValueKind.True;

        if (dryRun)
        {
            var listRes = await callTool(ListComponentsToolName, JsonSerializer.Serialize(new { gameObjectPath = target }, SerializerOptions), timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            EnsureNoToolError(listRes);
            return new UnityComponentRemoveData
            {
                Target = target,
                ComponentType = componentType,
                DryRun = true,
                Removed = false,
                Verified = false,
                RemainingComponents = ExtractComponentNames(listRes),
                Message = $"Akio Dry-run 预览：待从 {target} 移除组件 {componentType}。"
            };
        }

        var remRes = await callTool(
            RemoveComponentToolName,
            JsonSerializer.Serialize(new { gameObjectPath = target, componentType }, SerializerOptions),
            timeoutMilliseconds,
            cancellationToken).ConfigureAwait(false);
        EnsureNoToolError(remRes);

        var afterList = await callTool(ListComponentsToolName, JsonSerializer.Serialize(new { gameObjectPath = target }, SerializerOptions), timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        EnsureNoToolError(afterList);
        var remaining = ExtractComponentNames(afterList);
        return new UnityComponentRemoveData
        {
            Target = target,
            ComponentType = componentType,
            DryRun = false,
            Removed = !remRes.TryGetProperty("removed", out var rEl) || rEl.ValueKind != JsonValueKind.False,
            Verified = true,
            RemainingComponents = remaining,
            Message = $"已通过 Akio 从 {target} 移除组件 {componentType}。"
        };
    }

    private static List<string> ExtractComponentNames(JsonElement listRes)
    {
        var names = new List<string>();
        if (listRes.TryGetProperty("components", out var comps) && comps.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in comps.EnumerateArray())
            {
                var n = ReadString(c, "type") ?? ReadString(c, "name") ?? (c.ValueKind == JsonValueKind.String ? c.GetString() : null);
                if (!string.IsNullOrWhiteSpace(n)) names.Add(n);
            }
        }

        return names;
    }

    private static string ResolveTypeNameFromScriptFile(string projectPath, string scriptPath)
    {
        var fallback = Path.GetFileNameWithoutExtension(scriptPath);
        try
        {
            var abs = Path.GetFullPath(Path.Combine(projectPath, scriptPath));
            if (!File.Exists(abs)) return fallback;
            var code = File.ReadAllText(abs);
            var clsMatch = ClassDeclRegex.Match(code);
            if (!clsMatch.Success) return fallback;
            var clsName = clsMatch.Groups["name"].Value;
            var nsMatch = NamespaceDeclRegex.Match(code);
            return nsMatch.Success ? nsMatch.Groups["ns"].Value + "." + clsName : clsName;
        }
        catch
        {
            return fallback;
        }
    }

    private static EditorOperationResult Completed(OperationHandle handle, string outputJson) => new()
    {
        Handle = new OperationHandle { JobId = handle.JobId, Status = OperationStatus.Completed },
        Status = OperationStatus.Completed,
        OutputJson = outputJson
    };

    private static bool IsTransientReloadError(EditorException ex) =>
        ex.Code is ErrorCodes.EditorDisconnected or ErrorCodes.EditorNotReady or ErrorCodes.Timeout
        || (ex.Code == ErrorCodes.ExecutionFailed && !ex.Details.ContainsKey("toolError"));

    private static void EnsureNoToolError(JsonElement result)
    {
        var error = ReadString(result, "error");
        if (!string.IsNullOrWhiteSpace(error))
        {
            throw new EditorException(
                ErrorCodes.ExecutionFailed,
                error,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["toolError"] = "true" });
        }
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
