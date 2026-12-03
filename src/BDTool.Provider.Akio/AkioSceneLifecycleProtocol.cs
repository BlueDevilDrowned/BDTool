using System.Text.Json;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;

namespace BDTool.Provider.Akio;

/// <summary>
/// `unity.scene.open` 与 `unity.scene.save` 的 Akio 协议适配。
/// 负责输入校验、场景只读预检与回读载荷解析、上游 `{ "error": "..." }` 检查，
/// 以及将最终结果序列化为稳定的 camelCase Contracts DTO。
/// </summary>
internal static class AkioSceneLifecycleProtocol
{
    internal const string GetSceneInfoToolName = "get_scene_info";
    internal const string LoadSceneToolName = "load_scene";
    internal const string SaveSceneToolName = "save_scene";

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    internal sealed record SceneOpenRequest(
        string ScenePath,
        bool Additive,
        bool AllowDiscardUnsaved,
        bool InputDryRun,
        bool EffectiveDryRun);

    internal sealed record SceneSaveRequest(
        string? ScenePath,
        bool InputDryRun,
        bool EffectiveDryRun);

    internal sealed record SceneInfoSnapshot(
        string ScenePath,
        string SceneName,
        bool IsLoaded,
        bool IsActive,
        bool IsDirty);

    internal static SceneOpenRequest ParseOpenRequest(EditorOperationRequest request, string inputJson)
    {
        ArgumentNullException.ThrowIfNull(request);

        var fields = ParseObjectFields(
            inputJson,
            CapabilityIds.UnitySceneOpen,
            IsOpenField);

        var scenePath = ValidateScenePath(
            GetRequiredString(fields, "scenePath", CapabilityIds.UnitySceneOpen, "scene_path_invalid"),
            CapabilityIds.UnitySceneOpen);
        var additive = GetOptionalBoolean(
            fields, "additive", false, CapabilityIds.UnitySceneOpen, "additive_invalid");
        var allowDiscardUnsaved = GetOptionalBoolean(
            fields, "allowDiscardUnsaved", false, CapabilityIds.UnitySceneOpen, "allow_discard_unsaved_invalid");
        var inputDryRun = GetRequiredBoolean(
            fields, "dryRun", CapabilityIds.UnitySceneOpen, "dry_run_invalid");

        return new SceneOpenRequest(
            scenePath,
            additive,
            allowDiscardUnsaved,
            inputDryRun,
            inputDryRun || request.DryRun);
    }

    internal static SceneSaveRequest ParseSaveRequest(EditorOperationRequest request, string inputJson)
    {
        ArgumentNullException.ThrowIfNull(request);

        var fields = ParseObjectFields(
            inputJson,
            CapabilityIds.UnitySceneSave,
            IsSaveField);

        string? scenePath = null;
        if (fields.TryGetValue("scenePath", out var scenePathElement)
            && scenePathElement.ValueKind != JsonValueKind.Null)
        {
            if (scenePathElement.ValueKind != JsonValueKind.String)
            {
                throw CreateInvalidInput(CapabilityIds.UnitySceneSave, "scene_path_invalid");
            }

            scenePath = ValidateScenePath(scenePathElement.GetString(), CapabilityIds.UnitySceneSave);
        }

        var inputDryRun = GetRequiredBoolean(
            fields, "dryRun", CapabilityIds.UnitySceneSave, "dry_run_invalid");

        return new SceneSaveRequest(
            scenePath,
            inputDryRun,
            inputDryRun || request.DryRun);
    }

    internal static string CreateGetActiveSceneInfoInput() => "{}";

    internal static string CreateGetSceneInfoByPathInput(string scenePath) =>
        JsonSerializer.Serialize(new { scenePath });

    internal static string CreateLoadSceneInput(string scenePath, bool additive) =>
        JsonSerializer.Serialize(new
        {
            scenePath,
            loadMode = additive ? "Additive" : "Single"
        });

    internal static string CreateSaveSceneInput(string activeScenePath) =>
        JsonSerializer.Serialize(new
        {
            scenePath = activeScenePath,
            saveAs = false
        });

    internal static bool ComputeWouldChange(
        bool additive,
        SceneInfoSnapshot activeBefore,
        SceneInfoSnapshot targetBefore) =>
        additive
            ? !targetBefore.IsLoaded
            : !targetBefore.IsLoaded || !targetBefore.IsActive || activeBefore.IsDirty;

    internal static SceneInfoSnapshot ParseSceneInfo(UnityCliProcessResult processResult, string stage)
    {
        using var document = ParseToolDataDocument(
            processResult, stage, GetSceneInfoToolName, out var data);

        var scenePath = GetOptionalString(data, "scenePath", stage, "invalid_scene_info_scene_path");
        var sceneName = GetOptionalString(data, "sceneName", stage, "invalid_scene_info_scene_name");
        var isLoaded = GetRequiredBooleanField(data, "isLoaded", stage, "invalid_scene_info_is_loaded");
        var isActive = GetRequiredBooleanField(data, "isActive", stage, "invalid_scene_info_is_active");
        var isDirty = GetRequiredBooleanField(data, "isDirty", stage, "invalid_scene_info_is_dirty");

        return new SceneInfoSnapshot(scenePath, sceneName, isLoaded, isActive, isDirty);
    }

    internal static void ValidateLoadSceneResult(UnityCliProcessResult processResult, string stage)
    {
        using var document = ParseToolDataDocument(
            processResult, stage, LoadSceneToolName, out var data);

        if (data.TryGetProperty("isLoaded", out var isLoaded))
        {
            if (isLoaded.ValueKind != JsonValueKind.True)
            {
                throw new EditorException(
                    ErrorCodes.ExecutionUncertain,
                    "load_scene 未返回已加载确认，无法确认编辑器场景状态，禁止自动重试。",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["stage"] = stage,
                        ["toolName"] = LoadSceneToolName,
                        ["reason"] = "load_scene_not_loaded"
                    });
            }
        }
    }

    internal static void ValidateSaveSceneResult(UnityCliProcessResult processResult, string stage)
    {
        using var document = ParseToolDataDocument(
            processResult, stage, SaveSceneToolName, out var data);

        if (!data.TryGetProperty("saved", out var saved) || saved.ValueKind != JsonValueKind.True)
        {
            throw new EditorException(
                ErrorCodes.ExecutionUncertain,
                "save_scene 未返回 saved=true，无法确认场景保存结果，禁止自动重试。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["stage"] = stage,
                    ["toolName"] = SaveSceneToolName,
                    ["reason"] = "save_scene_not_confirmed"
                });
        }
    }

    internal static string SerializeOpenData(UnitySceneOpenData data) =>
        JsonSerializer.Serialize(data, SerializerOptions);

    internal static string SerializeSaveData(UnitySceneSaveData data) =>
        JsonSerializer.Serialize(data, SerializerOptions);

    private static JsonDocument ParseToolDataDocument(
        UnityCliProcessResult processResult,
        string stage,
        string toolName,
        out JsonElement data)
    {
        JsonDocument document;
        try
        {
            document = AkioCliProtocol.ParseSuccess(processResult, stage);
        }
        catch (EditorException exception) when (exception.Code == ErrorCodes.ExecutionFailed)
        {
            if (TryExtractNonEmptyDataError(processResult.Stdout, out var handlerError))
            {
                throw MapSceneHandlerError(handlerError, stage, toolName);
            }

            throw;
        }

        try
        {
            if (!document.RootElement.TryGetProperty("data", out var rawData)
                || rawData.ValueKind != JsonValueKind.Object)
            {
                throw AkioCliProtocol.CreateProtocolFailure(stage, processResult, "missing_tool_data");
            }

            if (rawData.TryGetProperty("error", out var errorElement)
                && errorElement.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(errorElement.GetString()))
            {
                throw MapSceneHandlerError(errorElement.GetString()!, stage, toolName);
            }

            data = rawData;
            return document;
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    private static bool TryExtractNonEmptyDataError(string? stdout, out string errorText)
    {
        errorText = string.Empty;
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return false;
        }

        var trimmed = stdout.Trim();
        if (trimmed.StartsWith('\uFEFF'))
        {
            trimmed = trimmed[1..].TrimStart();
        }

        try
        {
            using var document = JsonDocument.Parse(trimmed);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("error", out var error)
                || error.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var message = error.GetString();
            if (string.IsNullOrWhiteSpace(message))
            {
                return false;
            }

            errorText = message;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static EditorException MapSceneHandlerError(string errorText, string stage, string toolName)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["stage"] = stage,
            ["toolName"] = toolName
        };

        if (errorText.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            details["reason"] = "scene_not_found";
            return new EditorException(ErrorCodes.NotFound, "目标场景文件不存在。", details);
        }

        if (errorText.Contains("never been saved", StringComparison.OrdinalIgnoreCase)
            || errorText.Contains("No scene is currently loaded", StringComparison.OrdinalIgnoreCase))
        {
            details["reason"] = "scene_not_saved_or_loaded";
            return new EditorException(ErrorCodes.PreconditionFailed, "未命名场景不能直接保存。", details);
        }

        if (errorText.Contains("Invalid", StringComparison.OrdinalIgnoreCase)
            || errorText.Contains("must be", StringComparison.OrdinalIgnoreCase)
            || errorText.Contains("Provide either", StringComparison.OrdinalIgnoreCase)
            || errorText.Contains("is required", StringComparison.OrdinalIgnoreCase))
        {
            details["reason"] = "scene_tool_invalid_argument";
            return new EditorException(ErrorCodes.InvalidArgument, "场景工具参数无效。", details);
        }

        details["reason"] = "scene_tool_error";
        return new EditorException(ErrorCodes.ExecutionFailed, "场景工具执行失败。", details);
    }

    private static Dictionary<string, JsonElement> ParseObjectFields(
        string inputJson,
        string operationId,
        Func<string, bool> isAllowedField)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(inputJson);
        }
        catch (JsonException)
        {
            throw CreateInvalidInput(operationId, "invalid_json");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw CreateInvalidInput(operationId, "input_not_object");
            }

            var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (!isAllowedField(property.Name))
                {
                    throw CreateInvalidInput(operationId, "unexpected_field");
                }

                if (!fields.TryAdd(property.Name, property.Value.Clone()))
                {
                    throw CreateInvalidInput(operationId, "duplicate_field");
                }
            }

            return fields;
        }
    }

    private static string ValidateScenePath(string? value, string operationId)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw CreateInvalidInput(operationId, "scene_path_invalid");
        }

        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsControl(value[i]))
            {
                throw CreateInvalidInput(operationId, "scene_path_invalid");
            }
        }

        if (value.Contains('\\', StringComparison.Ordinal)
            || value.Contains(':', StringComparison.Ordinal)
            || Path.IsPathRooted(value)
            || !value.StartsWith("Assets/", StringComparison.Ordinal)
            || !value.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
        {
            throw CreateInvalidInput(operationId, "scene_path_invalid");
        }

        var segments = value.Split('/');
        foreach (var segment in segments)
        {
            if (string.IsNullOrEmpty(segment) || segment is "." or "..")
            {
                throw CreateInvalidInput(operationId, "scene_path_invalid");
            }
        }

        var fileName = segments[^1];
        if (fileName.Length <= ".unity".Length)
        {
            throw CreateInvalidInput(operationId, "scene_path_invalid");
        }

        return value;
    }

    private static bool IsOpenField(string name) =>
        name is "scenePath" or "additive" or "allowDiscardUnsaved" or "dryRun";

    private static bool IsSaveField(string name) =>
        name is "scenePath" or "dryRun";

    private static string GetRequiredString(
        IReadOnlyDictionary<string, JsonElement> fields,
        string name,
        string operationId,
        string reason)
    {
        if (!fields.TryGetValue(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            throw CreateInvalidInput(operationId, reason);
        }

        return value.GetString() ?? string.Empty;
    }

    private static bool GetRequiredBoolean(
        IReadOnlyDictionary<string, JsonElement> fields,
        string name,
        string operationId,
        string reason)
    {
        if (!fields.TryGetValue(name, out var value)
            || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw CreateInvalidInput(operationId, reason);
        }

        return value.GetBoolean();
    }

    private static bool GetOptionalBoolean(
        IReadOnlyDictionary<string, JsonElement> fields,
        string name,
        bool defaultValue,
        string operationId,
        string reason)
    {
        if (!fields.TryGetValue(name, out var value))
        {
            return defaultValue;
        }

        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw CreateInvalidInput(operationId, reason);
        }

        return value.GetBoolean();
    }

    private static string GetOptionalString(
        JsonElement element,
        string name,
        string stage,
        string reason)
    {
        if (!element.TryGetProperty(name, out var property)
            || property.ValueKind == JsonValueKind.Null)
        {
            return string.Empty;
        }

        if (property.ValueKind != JsonValueKind.String)
        {
            throw AkioCliProtocol.CreateProtocolFailure(stage, reason);
        }

        return property.GetString() ?? string.Empty;
    }

    private static bool GetRequiredBooleanField(
        JsonElement element,
        string name,
        string stage,
        string reason)
    {
        if (!element.TryGetProperty(name, out var property)
            || property.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw AkioCliProtocol.CreateProtocolFailure(stage, reason);
        }

        return property.GetBoolean();
    }

    private static EditorException CreateInvalidInput(string operationId, string reason) =>
        new(
            ErrorCodes.InvalidArgument,
            "场景操作输入不符合路径或参数约束。",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["stage"] = "input",
                ["reason"] = reason,
                ["operationId"] = operationId
            });
}
