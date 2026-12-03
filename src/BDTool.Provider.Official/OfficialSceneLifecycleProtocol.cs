using System.Text.Json;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Unity;

namespace BDTool.Provider.Official;

/// <summary>
/// 将公开的 <c>unity.scene.open</c> 与 <c>unity.scene.save</c> 操作映射为官方 Pipeline 的
/// <c>scene list_open</c>、<c>scene open</c> 和 <c>scene save</c> 命令，并在 Provider 边界
/// 完成路径约束、脏状态门禁及写后回读校验。
/// </summary>
internal static class OfficialSceneLifecycleProtocol
{
    private const string AssetsPrefix = "Assets/";
    private const string SceneExtension = ".unity";

    private static readonly char[] InvalidFileNameCharacters = { '<', '>', ':', '"', '/', '\\', '|', '?', '*' };

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³",
        "CONIN$", "CONOUT$", "CLOCK$"
    };

    private static readonly string[] OpenInputProperties =
    {
        "scenePath",
        "additive",
        "allowDiscardUnsaved",
        "dryRun"
    };

    private static readonly string[] SaveInputProperties =
    {
        "scenePath",
        "dryRun"
    };

    public static void ValidateOpenInput(JsonElement root) => _ = ReadOpenInput(root);

    public static void ValidateSaveInput(JsonElement root) => _ = ReadSaveInput(root);

    public static async Task<string> OpenAsync(
        IOfficialPipelineClient client,
        EditorOperationRequest request,
        JsonElement input,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(request);

        var parsed = ReadOpenInput(input);
        var effectiveDryRun = parsed.DryRun || request.DryRun;

        var preRead = await client.ExecuteAsync(
                projectPath,
                "scene list_open",
                new Dictionary<string, object?>(StringComparer.Ordinal),
                timeoutMilliseconds,
                cancellationToken)
            .ConfigureAwait(false);
        var beforeScenes = ReadOpenScenes(preRead, afterWrite: false);

        var activeScene = beforeScenes.FirstOrDefault(static scene => scene.IsActive);
        var targetBefore = FindSceneByPath(beforeScenes, parsed.ScenePath);

        var activeScenePathBefore = activeScene?.Path ?? string.Empty;
        var activeSceneDirtyBefore = activeScene?.IsDirty ?? false;
        var isTargetLoadedBefore = targetBefore is { IsLoaded: true };
        var isTargetActiveBefore = targetBefore is { IsLoaded: true, IsActive: true };
        var targetDirtyBefore = targetBefore?.IsDirty ?? false;

        if (!parsed.Additive && activeSceneDirtyBefore && !parsed.AllowDiscardUnsaved)
        {
            throw new OfficialPipelineException(
                ErrorCodes.PreconditionFailed,
                "当前活动场景存在未保存更改，且未允许丢弃未保存更改。");
        }

        var wouldChange = !isTargetLoadedBefore || (!parsed.Additive && !isTargetActiveBefore);
        if (effectiveDryRun)
        {
            var preview = new UnitySceneOpenData
            {
                ScenePath = parsed.ScenePath,
                SceneName = targetBefore is not null && !string.IsNullOrWhiteSpace(targetBefore.Name)
                    ? targetBefore.Name
                    : Path.GetFileNameWithoutExtension(parsed.ScenePath),
                Additive = parsed.Additive,
                IsLoaded = isTargetLoadedBefore,
                IsDirty = targetDirtyBefore,
                DryRun = true,
                WouldChange = wouldChange,
                ActiveScenePathBefore = activeScenePathBefore,
                ActiveSceneDirtyBefore = activeSceneDirtyBefore,
                Verified = false
            };
            return JsonSerializer.Serialize(preview, JsonSerializerOptions.Web);
        }

        await client.ExecuteAsync(
                projectPath,
                "scene open",
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["path"] = parsed.ScenePath,
                    ["additive"] = parsed.Additive
                },
                timeoutMilliseconds,
                cancellationToken)
            .ConfigureAwait(false);

        var postRead = await client.ExecuteAsync(
                projectPath,
                "scene list_open",
                new Dictionary<string, object?>(StringComparer.Ordinal),
                timeoutMilliseconds,
                cancellationToken)
            .ConfigureAwait(false);
        var afterScenes = ReadOpenScenes(postRead, afterWrite: true);
        var openedScene = FindSceneByPath(afterScenes, parsed.ScenePath);
        if (openedScene is null
            || !openedScene.IsLoaded
            || (!parsed.Additive && !openedScene.IsActive))
        {
            throw new OfficialPipelineException(
                ErrorCodes.ExecutionUncertain,
                "打开场景后未能通过 scene list_open 确认目标场景处于预期打开状态。");
        }

        var data = new UnitySceneOpenData
        {
            ScenePath = !string.IsNullOrWhiteSpace(openedScene.Path)
                ? openedScene.Path
                : parsed.ScenePath,
            SceneName = !string.IsNullOrWhiteSpace(openedScene.Name)
                ? openedScene.Name
                : Path.GetFileNameWithoutExtension(parsed.ScenePath),
            Additive = parsed.Additive,
            IsLoaded = openedScene.IsLoaded,
            IsDirty = openedScene.IsDirty,
            DryRun = false,
            WouldChange = wouldChange,
            ActiveScenePathBefore = activeScenePathBefore,
            ActiveSceneDirtyBefore = activeSceneDirtyBefore,
            Verified = true
        };
        return JsonSerializer.Serialize(data, JsonSerializerOptions.Web);
    }

    public static async Task<string> SaveAsync(
        IOfficialPipelineClient client,
        EditorOperationRequest request,
        JsonElement input,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(request);

        var parsed = ReadSaveInput(input);
        var effectiveDryRun = parsed.DryRun || request.DryRun;

        var preRead = await client.ExecuteAsync(
                projectPath,
                "scene list_open",
                new Dictionary<string, object?>(StringComparer.Ordinal),
                timeoutMilliseconds,
                cancellationToken)
            .ConfigureAwait(false);
        var beforeScenes = ReadOpenScenes(preRead, afterWrite: false);

        var target = parsed.ScenePath is not null
            ? FindSceneByPath(beforeScenes, parsed.ScenePath)
            : beforeScenes.FirstOrDefault(static scene => scene.IsActive);

        if (target is null || !target.IsLoaded)
        {
            throw new OfficialPipelineException(
                ErrorCodes.PreconditionFailed,
                "目标场景未打开。");
        }

        if (string.IsNullOrWhiteSpace(target.Path))
        {
            throw new OfficialPipelineException(
                ErrorCodes.PreconditionFailed,
                "未命名场景不能直接保存。");
        }

        var targetName = !string.IsNullOrWhiteSpace(target.Name)
            ? target.Name
            : Path.GetFileNameWithoutExtension(target.Path);
        var wasDirty = target.IsDirty;

        if (effectiveDryRun)
        {
            var preview = new UnitySceneSaveData
            {
                ScenePath = target.Path,
                SceneName = targetName,
                WasDirty = wasDirty,
                IsDirtyAfter = wasDirty,
                DryRun = true,
                Saved = false,
                Verified = false
            };
            return JsonSerializer.Serialize(preview, JsonSerializerOptions.Web);
        }

        await client.ExecuteAsync(
                projectPath,
                "scene save",
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["path"] = target.Path
                },
                timeoutMilliseconds,
                cancellationToken)
            .ConfigureAwait(false);

        var postRead = await client.ExecuteAsync(
                projectPath,
                "scene list_open",
                new Dictionary<string, object?>(StringComparer.Ordinal),
                timeoutMilliseconds,
                cancellationToken)
            .ConfigureAwait(false);
        var afterScenes = ReadOpenScenes(postRead, afterWrite: true);
        var afterTarget = FindSceneByPath(afterScenes, target.Path);
        if (afterTarget is null || !afterTarget.IsLoaded || afterTarget.IsDirty)
        {
            throw new OfficialPipelineException(
                ErrorCodes.ExecutionUncertain,
                "保存场景后未能确认目标场景已落盘且不再处于 dirty 状态。");
        }

        var data = new UnitySceneSaveData
        {
            ScenePath = !string.IsNullOrWhiteSpace(afterTarget.Path)
                ? afterTarget.Path
                : target.Path,
            SceneName = !string.IsNullOrWhiteSpace(afterTarget.Name)
                ? afterTarget.Name
                : targetName,
            WasDirty = wasDirty,
            IsDirtyAfter = false,
            DryRun = false,
            Saved = true,
            Verified = true
        };
        return JsonSerializer.Serialize(data, JsonSerializerOptions.Web);
    }

    private static OpenSceneInput ReadOpenInput(JsonElement root)
    {
        EnsureObjectWithKnownProperties(root, "场景打开输入", OpenInputProperties);
        var scenePath = NormalizeScenePath(RequireString(root, "scenePath"), "scenePath");
        var additive = ReadOptionalBoolean(root, "additive", defaultValue: false);
        var allowDiscardUnsaved = ReadOptionalBoolean(root, "allowDiscardUnsaved", defaultValue: false);
        var dryRun = RequireBoolean(root, "dryRun");
        return new OpenSceneInput(scenePath, additive, allowDiscardUnsaved, dryRun);
    }

    private static SaveSceneInput ReadSaveInput(JsonElement root)
    {
        EnsureObjectWithKnownProperties(root, "场景保存输入", SaveInputProperties);
        string? scenePath = null;
        if (root.TryGetProperty("scenePath", out var pathElement)
            && pathElement.ValueKind != JsonValueKind.Null)
        {
            if (pathElement.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(pathElement.GetString()))
            {
                throw new JsonException("字段 scenePath 必须是非空字符串或 null。");
            }

            scenePath = NormalizeScenePath(pathElement.GetString()!, "scenePath");
        }

        var dryRun = RequireBoolean(root, "dryRun");
        return new SaveSceneInput(scenePath, dryRun);
    }

    private static List<OpenSceneInfo> ReadOpenScenes(JsonElement payload, bool afterWrite)
    {
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("scenes", out var scenesElement)
            || scenesElement.ValueKind != JsonValueKind.Array)
        {
            throw Upstream("scene list_open 响应缺少有效的 scenes 数组。", afterWrite);
        }

        var scenes = new List<OpenSceneInfo>(scenesElement.GetArrayLength());
        foreach (var item in scenesElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw Upstream("scene list_open 的 scenes 条目必须是对象。", afterWrite);
            }

            scenes.Add(new OpenSceneInfo(
                ReadUpstreamString(item, "name", afterWrite),
                ReadUpstreamString(item, "path", afterWrite),
                ReadUpstreamBoolean(item, "isLoaded", afterWrite),
                ReadUpstreamBoolean(item, "isDirty", afterWrite),
                ReadUpstreamBoolean(item, "isActive", afterWrite)));
        }

        return scenes;
    }

    private static OpenSceneInfo? FindSceneByPath(IReadOnlyList<OpenSceneInfo> scenes, string scenePath)
    {
        OpenSceneInfo? fallback = null;
        foreach (var scene in scenes)
        {
            if (!PathsEqual(scene.Path, scenePath))
            {
                continue;
            }

            if (scene.IsLoaded)
            {
                return scene;
            }

            fallback ??= scene;
        }

        return fallback;
    }

    private static bool PathsEqual(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left)
        && !string.IsNullOrWhiteSpace(right)
        && string.Equals(
            left.Replace('\\', '/'),
            right.Replace('\\', '/'),
            StringComparison.OrdinalIgnoreCase);

    private static string NormalizeScenePath(string rawPath, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            throw new JsonException("字段 " + propertyName + " 不能为空。");
        }

        foreach (var character in rawPath)
        {
            if (char.IsControl(character))
            {
                throw new JsonException("字段 " + propertyName + " 不能包含控制字符。");
            }
        }

        if (rawPath.IndexOf(':') >= 0
            || Path.IsPathRooted(rawPath)
            || rawPath[0] == '/'
            || rawPath[0] == '\\')
        {
            throw new JsonException("字段 " + propertyName + " 必须是项目相对路径，不能是绝对路径或盘符路径。");
        }

        var segments = rawPath.Replace('\\', '/').Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0)
            {
                throw new JsonException("字段 " + propertyName + " 不能包含空路径段。");
            }

            if (segment is "." or "..")
            {
                throw new JsonException("字段 " + propertyName + " 不能包含 . 或 .. 路径段。");
            }

            if (segment.EndsWith(' ') || segment.EndsWith('.'))
            {
                throw new JsonException("字段 " + propertyName + " 路径段不能以空格或点结尾。");
            }

            foreach (var character in segment)
            {
                if (character < 32 || Array.IndexOf(InvalidFileNameCharacters, character) >= 0)
                {
                    throw new JsonException("字段 " + propertyName + " 包含不允许的文件名字符。");
                }
            }

            var baseName = segment.Split('.')[0].TrimEnd(' ', '.');
            if (ReservedDeviceNames.Contains(baseName))
            {
                throw new JsonException("字段 " + propertyName + " 使用了保留设备名。");
            }
        }

        var normalized = string.Join("/", segments);
        if (!normalized.StartsWith(AssetsPrefix, StringComparison.Ordinal)
            || !normalized.EndsWith(SceneExtension, StringComparison.OrdinalIgnoreCase))
        {
            throw new JsonException("字段 " + propertyName + " 必须是 Assets/ 目录内以 .unity 结尾的相对路径。");
        }

        var fileNameLength = normalized.Length - normalized.LastIndexOf('/') - 1;
        if (fileNameLength == SceneExtension.Length)
        {
            throw new JsonException("字段 " + propertyName + " 的场景文件名不能为空。");
        }

        return normalized;
    }

    private static void EnsureObjectWithKnownProperties(
        JsonElement obj,
        string scope,
        string[] allowed)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException(scope + "必须是 JSON 对象。");
        }

        var allowedNames = new HashSet<string>(allowed, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in obj.EnumerateObject())
        {
            if (!allowedNames.Contains(property.Name))
            {
                throw new JsonException(scope + "包含未知字段：" + property.Name + "。");
            }

            if (!seen.Add(property.Name))
            {
                throw new JsonException(scope + "包含重复字段：" + property.Name + "。");
            }
        }
    }

    private static string RequireString(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value)
            || value.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(value.GetString()))
        {
            throw new JsonException("字段 " + propertyName + " 必须是非空字符串。");
        }

        return value.GetString()!;
    }

    private static bool RequireBoolean(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value)
            || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new JsonException("字段 " + propertyName + " 必须是布尔值。");
        }

        return value.GetBoolean();
    }

    private static bool ReadOptionalBoolean(JsonElement root, string propertyName, bool defaultValue)
    {
        if (!root.TryGetProperty(propertyName, out var value))
        {
            return defaultValue;
        }

        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new JsonException("字段 " + propertyName + " 必须是布尔值。");
        }

        return value.GetBoolean();
    }

    private static string ReadUpstreamString(JsonElement item, string propertyName, bool afterWrite)
    {
        if (!item.TryGetProperty(propertyName, out var value)
            || value.ValueKind != JsonValueKind.String)
        {
            throw Upstream("scene list_open 条目缺少字符串字段 " + propertyName + "。", afterWrite);
        }

        return value.GetString() ?? string.Empty;
    }

    private static bool ReadUpstreamBoolean(JsonElement item, string propertyName, bool afterWrite)
    {
        if (!item.TryGetProperty(propertyName, out var value)
            || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw Upstream("scene list_open 条目缺少布尔字段 " + propertyName + "。", afterWrite);
        }

        return value.GetBoolean();
    }

    private static OfficialPipelineException Upstream(string message, bool afterWrite) =>
        new(
            afterWrite ? ErrorCodes.ExecutionUncertain : ErrorCodes.ExecutionFailed,
            "官方场景响应不完整或不可信：" + message);

    private sealed record OpenSceneInput(
        string ScenePath,
        bool Additive,
        bool AllowDiscardUnsaved,
        bool DryRun);

    private sealed record SaveSceneInput(
        string? ScenePath,
        bool DryRun);

    private sealed record OpenSceneInfo(
        string Name,
        string Path,
        bool IsLoaded,
        bool IsDirty,
        bool IsActive);
}
