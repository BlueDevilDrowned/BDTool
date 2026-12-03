using System.Globalization;
using System.Text;
using System.Text.Json;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;

namespace BDTool.Provider.Akio;

/// <summary>
/// `unity.prefab.create`、`unity.prefab.instantiate`、`unity.prefab.apply-instance` 与
/// `unity.prefab.revert-instance` 的 Akio 协议适配。负责白名单输入校验、上游工具载荷构造与解析、
/// `{ "error": "..." }` / `code` 检查以及 camelCase Contracts DTO 序列化。
/// </summary>
internal static class AkioPrefabAuthoringProtocol
{
    internal const string CreateToolName = "create_prefab";
    internal const string InstantiateToolName = "instantiate_prefab";
    internal const string GetOverridesToolName = "get_prefab_overrides";
    internal const string ManageOverridesToolName = "manage_prefab_overrides";

    internal const string HandlerReportedDetailKey = AkioGameObjectAuthoringProtocol.HandlerReportedDetailKey;

    private const int Sha256HexLength = 64;

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    internal abstract record PrefabAuthoringRequest(
        string OperationId,
        bool InputDryRun,
        bool EffectiveDryRun);

    internal sealed record CreateRequest(
        UnityObjectSelector SourceTarget,
        string PrefabPath,
        bool Overwrite,
        string? ExpectedSha256,
        bool InputDryRun,
        bool EffectiveDryRun)
        : PrefabAuthoringRequest(CapabilityIds.UnityPrefabCreate, InputDryRun, EffectiveDryRun);

    internal sealed record InstantiateRequest(
        string PrefabPath,
        string? Name,
        string? ParentPath,
        bool InputDryRun,
        bool EffectiveDryRun)
        : PrefabAuthoringRequest(CapabilityIds.UnityPrefabInstantiate, InputDryRun, EffectiveDryRun);

    internal sealed record ApplyInstanceRequest(
        UnityObjectSelector Target,
        string? ExpectedSha256,
        bool InputDryRun,
        bool EffectiveDryRun)
        : PrefabAuthoringRequest(CapabilityIds.UnityPrefabApplyInstance, InputDryRun, EffectiveDryRun);

    internal sealed record RevertInstanceRequest(
        UnityObjectSelector Target,
        bool InputDryRun,
        bool EffectiveDryRun)
        : PrefabAuthoringRequest(CapabilityIds.UnityPrefabRevertInstance, InputDryRun, EffectiveDryRun);

    internal sealed record CreatePrefabToolResult(
        string PrefabPath,
        string Guid);

    internal sealed record InstantiatePrefabToolResult(
        string GameObjectPath,
        string PrefabPath,
        string Name,
        string? Parent,
        string InstanceId);

    internal sealed record PrefabOverridesSnapshot(
        string GameObjectPath,
        string PrefabPath,
        IReadOnlyList<string> ApplyTargets,
        int NonDefaultPropertyCount,
        int AddedComponentCount,
        int RemovedComponentCount)
    {
        internal bool HasNonDefaultOverrides =>
            NonDefaultPropertyCount > 0 || AddedComponentCount > 0 || RemovedComponentCount > 0;
    }

    internal sealed record ManageOverridesToolResult(
        string Action,
        string Scope,
        string GameObjectPath,
        string? AssetPath);

    internal static CreateRequest ParseCreateRequest(EditorOperationRequest request, string inputJson)
    {
        ArgumentNullException.ThrowIfNull(request);

        var fields = ParseObjectFields(
            inputJson,
            CapabilityIds.UnityPrefabCreate,
            IsCreateField);

        var sourceTarget = GetRequiredSelector(fields, "sourceTarget", CapabilityIds.UnityPrefabCreate);
        var prefabPath = GetRequiredPrefabPath(fields, "prefabPath", CapabilityIds.UnityPrefabCreate);
        var overwrite = GetOptionalBoolean(fields, "overwrite", defaultValue: false, CapabilityIds.UnityPrefabCreate, "overwrite_invalid");
        var expectedSha256 = GetOptionalSha256(fields, "expectedSha256", CapabilityIds.UnityPrefabCreate);
        var inputDryRun = GetRequiredBoolean(fields, "dryRun", CapabilityIds.UnityPrefabCreate, "dry_run_invalid");

        return new CreateRequest(
            sourceTarget,
            prefabPath,
            overwrite,
            expectedSha256,
            inputDryRun,
            inputDryRun || request.DryRun);
    }

    internal static InstantiateRequest ParseInstantiateRequest(EditorOperationRequest request, string inputJson)
    {
        ArgumentNullException.ThrowIfNull(request);

        var fields = ParseObjectFields(
            inputJson,
            CapabilityIds.UnityPrefabInstantiate,
            IsInstantiateField);

        var prefabPath = GetRequiredPrefabPath(fields, "prefabPath", CapabilityIds.UnityPrefabInstantiate);
        var name = GetOptionalObjectName(fields, "name", CapabilityIds.UnityPrefabInstantiate);
        var parentPath = GetOptionalHierarchyPath(
            fields,
            "parentPath",
            CapabilityIds.UnityPrefabInstantiate,
            "parent_path_invalid");
        var inputDryRun = GetRequiredBoolean(fields, "dryRun", CapabilityIds.UnityPrefabInstantiate, "dry_run_invalid");

        return new InstantiateRequest(
            prefabPath,
            name,
            parentPath,
            inputDryRun,
            inputDryRun || request.DryRun);
    }

    internal static ApplyInstanceRequest ParseApplyInstanceRequest(EditorOperationRequest request, string inputJson)
    {
        ArgumentNullException.ThrowIfNull(request);

        var fields = ParseObjectFields(
            inputJson,
            CapabilityIds.UnityPrefabApplyInstance,
            IsApplyInstanceField);

        var target = GetRequiredSelector(fields, "target", CapabilityIds.UnityPrefabApplyInstance);
        var expectedSha256 = GetOptionalSha256(fields, "expectedSha256", CapabilityIds.UnityPrefabApplyInstance);
        var inputDryRun = GetRequiredBoolean(fields, "dryRun", CapabilityIds.UnityPrefabApplyInstance, "dry_run_invalid");

        return new ApplyInstanceRequest(
            target,
            expectedSha256,
            inputDryRun,
            inputDryRun || request.DryRun);
    }

    internal static RevertInstanceRequest ParseRevertInstanceRequest(EditorOperationRequest request, string inputJson)
    {
        ArgumentNullException.ThrowIfNull(request);

        var fields = ParseObjectFields(
            inputJson,
            CapabilityIds.UnityPrefabRevertInstance,
            IsRevertInstanceField);

        var target = GetRequiredSelector(fields, "target", CapabilityIds.UnityPrefabRevertInstance);
        var inputDryRun = GetRequiredBoolean(fields, "dryRun", CapabilityIds.UnityPrefabRevertInstance, "dry_run_invalid");

        return new RevertInstanceRequest(
            target,
            inputDryRun,
            inputDryRun || request.DryRun);
    }

    internal static string CreateCreatePrefabToolInput(CreateRequest request, string gameObjectPath) =>
        JsonSerializer.Serialize(new
        {
            prefabPath = request.PrefabPath,
            gameObjectPath,
            overwrite = request.Overwrite
        });

    internal static string CreateInstantiatePrefabToolInput(InstantiateRequest request)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("prefabPath", request.PrefabPath);
            if (request.Name is not null)
            {
                writer.WriteString("name", request.Name);
            }

            if (request.ParentPath is not null)
            {
                writer.WriteString("parent", request.ParentPath);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    internal static string CreateGetOverridesToolInput(string gameObjectPath) =>
        JsonSerializer.Serialize(new { gameObjectPath });

    internal static string CreateApplyAllOverridesToolInput(string gameObjectPath, string assetPath) =>
        JsonSerializer.Serialize(new
        {
            gameObjectPath,
            action = "apply",
            scope = "all",
            assetPath
        });

    internal static string CreateRevertAllOverridesToolInput(string gameObjectPath) =>
        JsonSerializer.Serialize(new
        {
            gameObjectPath,
            action = "revert",
            scope = "all"
        });

    internal static CreatePrefabToolResult ParseCreatePrefabToolResult(
        UnityCliProcessResult processResult,
        string stage)
    {
        using var document = ParseToolDataDocument(
            processResult,
            stage,
            CreateToolName,
            out var data);

        RequireSuccessTrue(data, stage, "create_prefab_not_confirmed");
        var prefabPath = GetRequiredNonEmptyStringField(data, "prefabPath", stage, "invalid_create_prefab_path");
        var guid = GetOptionalStringField(data, "guid", stage, "invalid_create_prefab_guid");

        return new CreatePrefabToolResult(prefabPath, guid);
    }

    internal static InstantiatePrefabToolResult ParseInstantiatePrefabToolResult(
        UnityCliProcessResult processResult,
        string stage)
    {
        using var document = ParseToolDataDocument(
            processResult,
            stage,
            InstantiateToolName,
            out var data);

        RequireSuccessTrue(data, stage, "instantiate_prefab_not_confirmed");
        var gameObjectPath = GetRequiredNonEmptyStringField(data, "gameObjectPath", stage, "invalid_instantiate_gameobject_path");
        var prefabPath = GetRequiredNonEmptyStringField(data, "prefabPath", stage, "invalid_instantiate_prefab_path");
        var name = GetRequiredNonEmptyStringField(data, "name", stage, "invalid_instantiate_name");
        var parent = GetOptionalNullableStringField(data, "parent", stage, "invalid_instantiate_parent");
        var instanceId = TryGetOptionalInstanceId(data);

        return new InstantiatePrefabToolResult(gameObjectPath, prefabPath, name, parent, instanceId);
    }

    internal static PrefabOverridesSnapshot ParseGetPrefabOverridesResult(
        UnityCliProcessResult processResult,
        string stage)
    {
        using var document = ParseToolDataDocument(
            processResult,
            stage,
            GetOverridesToolName,
            out var data);

        RequireSuccessTrue(data, stage, "get_prefab_overrides_not_confirmed");
        var gameObjectPath = GetRequiredNonEmptyStringField(data, "gameObjectPath", stage, "invalid_overrides_gameobject_path");
        var prefabPath = GetOptionalNullableStringField(data, "prefabPath", stage, "invalid_overrides_prefab_path");
        if (string.IsNullOrWhiteSpace(prefabPath))
        {
            throw new EditorException(
                ErrorCodes.PreconditionFailed,
                "目标 Prefab 实例缺少有效的源 Prefab 资产路径。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["stage"] = stage,
                    ["toolName"] = GetOverridesToolName,
                    ["reason"] = "missing_source_prefab_path",
                    [HandlerReportedDetailKey] = "true"
                });
        }

        var applyTargets = GetOptionalStringArray(data, "applyTargets", stage, "invalid_overrides_apply_targets");

        var nonDefaultPropertyCount = 0;
        if (data.TryGetProperty("properties", out var propertiesElement)
            && propertiesElement.ValueKind != JsonValueKind.Null)
        {
            if (propertiesElement.ValueKind != JsonValueKind.Array)
            {
                throw AkioCliProtocol.CreateProtocolFailure(stage, "invalid_overrides_properties");
            }

            foreach (var item in propertiesElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    throw AkioCliProtocol.CreateProtocolFailure(stage, "invalid_overrides_property_item");
                }

                var isDefault = item.TryGetProperty("isDefaultOverride", out var defaultElement)
                    && defaultElement.ValueKind == JsonValueKind.True;
                if (!isDefault)
                {
                    nonDefaultPropertyCount++;
                }
            }
        }

        var addedComponentCount = GetOptionalArrayCount(data, "addedComponents", stage, "invalid_overrides_added_components");
        var removedComponentCount = GetOptionalArrayCount(data, "removedComponents", stage, "invalid_overrides_removed_components");

        return new PrefabOverridesSnapshot(
            gameObjectPath,
            prefabPath,
            applyTargets,
            nonDefaultPropertyCount,
            addedComponentCount,
            removedComponentCount);
    }

    internal static ManageOverridesToolResult ParseManageOverridesToolResult(
        UnityCliProcessResult processResult,
        string stage)
    {
        using var document = ParseToolDataDocument(
            processResult,
            stage,
            ManageOverridesToolName,
            out var data);

        RequireSuccessTrue(data, stage, "manage_prefab_overrides_not_confirmed");
        var action = GetRequiredNonEmptyStringField(data, "action", stage, "invalid_manage_overrides_action");
        var scope = GetRequiredNonEmptyStringField(data, "scope", stage, "invalid_manage_overrides_scope");
        var gameObjectPath = GetRequiredNonEmptyStringField(data, "gameObjectPath", stage, "invalid_manage_overrides_gameobject_path");
        var assetPath = GetOptionalNullableStringField(data, "assetPath", stage, "invalid_manage_overrides_asset_path");

        return new ManageOverridesToolResult(action, scope, gameObjectPath, assetPath);
    }

    internal static string SerializeCreateData(UnityPrefabCreateData data) =>
        JsonSerializer.Serialize(data, SerializerOptions);

    internal static string SerializeInstantiateData(UnityPrefabInstantiateData data) =>
        JsonSerializer.Serialize(data, SerializerOptions);

    internal static string SerializeApplyInstanceData(UnityPrefabApplyInstanceData data) =>
        JsonSerializer.Serialize(data, SerializerOptions);

    internal static string SerializeRevertInstanceData(UnityPrefabRevertInstanceData data) =>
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
        catch (EditorException exception) when (exception.Code is ErrorCodes.ExecutionFailed or ErrorCodes.InvalidArgument or ErrorCodes.PreconditionFailed)
        {
            if (TryExtractDataError(processResult.Stdout, out var handlerError, out var handlerCode))
            {
                throw MapPrefabHandlerError(handlerError, handlerCode, stage, toolName);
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

            if (TryExtractDataErrorFromObject(rawData, out var handlerError, out var handlerCode))
            {
                throw MapPrefabHandlerError(handlerError, handlerCode, stage, toolName);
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

    private static bool TryExtractDataError(
        string? stdout,
        out string? errorText,
        out string? errorCode)
    {
        errorText = null;
        errorCode = null;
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
                || data.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            return TryExtractDataErrorFromObject(data, out errorText, out errorCode);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryExtractDataErrorFromObject(
        JsonElement data,
        out string? errorText,
        out string? errorCode)
    {
        errorText = null;
        errorCode = null;

        if (data.TryGetProperty("error", out var errorElement)
            && errorElement.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(errorElement.GetString()))
        {
            errorText = errorElement.GetString();
        }

        if (data.TryGetProperty("code", out var codeElement)
            && codeElement.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(codeElement.GetString()))
        {
            errorCode = codeElement.GetString();
        }

        var isSuccessFalse = data.TryGetProperty("success", out var successElement)
            && successElement.ValueKind == JsonValueKind.False;

        return errorText is not null || (isSuccessFalse && errorCode is not null);
    }

    private static EditorException MapPrefabHandlerError(
        string? errorText,
        string? errorCode,
        string stage,
        string toolName)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["stage"] = stage,
            ["toolName"] = toolName,
            [HandlerReportedDetailKey] = "true"
        };
        if (!string.IsNullOrWhiteSpace(errorCode))
        {
            details["upstreamCode"] = errorCode;
        }

        if (string.Equals(errorCode, "PLAY_MODE_BLOCKED", StringComparison.Ordinal)
            || ContainsIgnoreCase(errorText, "Play Mode")
            || ContainsIgnoreCase(errorText, "Edit Mode"))
        {
            details["reason"] = "editor_in_play_mode";
            return new EditorException(
                ErrorCodes.PreconditionFailed,
                "Play Mode 下不允许修改或应用 Prefab。",
                details);
        }

        if (string.Equals(errorCode, "NOT_PREFAB_INSTANCE", StringComparison.Ordinal)
            || string.Equals(errorCode, "NOT_PREFAB_INSTANCE_ROOT", StringComparison.Ordinal)
            || ContainsIgnoreCase(errorText, "not a Prefab instance")
            || ContainsIgnoreCase(errorText, "Prefab instance root"))
        {
            details["reason"] = "not_prefab_instance";
            return new EditorException(
                ErrorCodes.PreconditionFailed,
                "目标 GameObject 不是有效的 Prefab 实例根节点。",
                details);
        }

        if (string.Equals(errorCode, "INVALID_APPLY_TARGET", StringComparison.Ordinal)
            || ContainsIgnoreCase(errorText, "immutable")
            || ContainsIgnoreCase(errorText, "owning Variant")
            || ContainsIgnoreCase(errorText, "source Prefab"))
        {
            details["reason"] = "invalid_apply_target";
            return new EditorException(
                ErrorCodes.PreconditionFailed,
                "目标 Prefab 资产不可作为当前实例的写回目标。",
                details);
        }

        if (ContainsIgnoreCase(errorText, "already exists"))
        {
            details["reason"] = "prefab_already_exists";
            return new EditorException(
                ErrorCodes.PreconditionFailed,
                "目标 Prefab 资产已存在且未允许覆盖。",
                details);
        }

        if (ContainsIgnoreCase(errorText, "not found"))
        {
            details["reason"] = "prefab_or_target_not_found";
            return new EditorException(
                ErrorCodes.NotFound,
                "目标 Prefab 资产或场景 GameObject 不存在。",
                details);
        }

        if (string.Equals(errorCode, "INVALID_TARGET", StringComparison.Ordinal))
        {
            details["reason"] = "invalid_target";
            return new EditorException(
                ErrorCodes.PreconditionFailed,
                "目标 GameObject 无法唯一确定场景对象。",
                details);
        }

        if (string.Equals(errorCode, "INVALID_ARGUMENT", StringComparison.Ordinal)
            || ContainsIgnoreCase(errorText, "Invalid")
            || ContainsIgnoreCase(errorText, "required")
            || ContainsIgnoreCase(errorText, "must start with Assets/")
            || ContainsIgnoreCase(errorText, "must be"))
        {
            details["reason"] = "prefab_tool_invalid_argument";
            return new EditorException(
                ErrorCodes.InvalidArgument,
                "Prefab 工具参数无效。",
                details);
        }

        details["reason"] = "prefab_tool_error";
        return new EditorException(
            ErrorCodes.ExecutionFailed,
            "Prefab 工具执行失败。",
            details);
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

    private static UnityObjectSelector GetRequiredSelector(
        IReadOnlyDictionary<string, JsonElement> fields,
        string fieldName,
        string operationId)
    {
        if (!fields.TryGetValue(fieldName, out var selectorElement)
            || selectorElement.ValueKind != JsonValueKind.Object)
        {
            throw CreateInvalidInput(operationId, $"{fieldName}_invalid");
        }

        var selectorFields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in selectorElement.EnumerateObject())
        {
            if (!IsSelectorField(property.Name))
            {
                throw CreateInvalidInput(operationId, $"{fieldName}_unexpected_field");
            }

            if (!selectorFields.TryAdd(property.Name, property.Value.Clone()))
            {
                throw CreateInvalidInput(operationId, $"{fieldName}_duplicate_field");
            }
        }

        var hierarchyPath = ReadSelectorNullableString(selectorFields, "hierarchyPath", fieldName, operationId);
        var instanceId = ReadSelectorNullableString(selectorFields, "instanceId", fieldName, operationId);
        var editorProcessId = ReadSelectorProcessId(selectorFields, fieldName, operationId);
        var scenePath = ReadSelectorNullableString(selectorFields, "scenePath", fieldName, operationId);

        if (scenePath is not null)
        {
            if (HasControlCharacters(scenePath)
                || (scenePath.Length > 0 && string.IsNullOrWhiteSpace(scenePath)))
            {
                throw CreateInvalidInput(operationId, $"{fieldName}_scene_path_invalid");
            }
        }

        var hasPath = hierarchyPath is not null;
        var hasInstance = instanceId is not null;
        if (hasPath == hasInstance)
        {
            throw CreateInvalidInput(operationId, $"{fieldName}_mode_invalid");
        }

        if (hasPath)
        {
            ValidateHierarchyPath(hierarchyPath!, operationId, $"{fieldName}_hierarchy_path_invalid");
            if (editorProcessId is not null)
            {
                throw CreateInvalidInput(operationId, $"{fieldName}_mode_conflict");
            }
        }
        else
        {
            if (editorProcessId is null || scenePath is null || !IsValidInstanceId(instanceId!))
            {
                throw CreateInvalidInput(operationId, $"{fieldName}_instance_selector_invalid");
            }
        }

        return new UnityObjectSelector
        {
            HierarchyPath = hierarchyPath,
            InstanceId = instanceId,
            EditorProcessId = editorProcessId,
            ScenePath = scenePath
        };
    }

    private static string? ReadSelectorNullableString(
        IReadOnlyDictionary<string, JsonElement> fields,
        string propertyName,
        string selectorFieldName,
        string operationId)
    {
        if (!fields.TryGetValue(propertyName, out var value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw CreateInvalidInput(operationId, $"{selectorFieldName}_{propertyName}_invalid");
        }

        return value.GetString() ?? string.Empty;
    }

    private static int? ReadSelectorProcessId(
        IReadOnlyDictionary<string, JsonElement> fields,
        string selectorFieldName,
        string operationId)
    {
        if (!fields.TryGetValue("editorProcessId", out var value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt32(out var processId)
            || processId <= 0)
        {
            throw CreateInvalidInput(operationId, $"{selectorFieldName}_editor_process_id_invalid");
        }

        return processId;
    }

    private static string GetRequiredPrefabPath(
        IReadOnlyDictionary<string, JsonElement> fields,
        string fieldName,
        string operationId)
    {
        if (!fields.TryGetValue(fieldName, out var value)
            || value.ValueKind != JsonValueKind.String)
        {
            throw CreateInvalidInput(operationId, "prefab_path_invalid");
        }

        var path = value.GetString();
        if (string.IsNullOrWhiteSpace(path)
            || !string.Equals(path, path.Trim(), StringComparison.Ordinal)
            || HasControlCharacters(path)
            || path.Contains('\\', StringComparison.Ordinal)
            || path.Contains(':', StringComparison.Ordinal)
            || Path.IsPathRooted(path)
            || !path.StartsWith("Assets/", StringComparison.Ordinal)
            || !path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
        {
            throw CreateInvalidInput(operationId, "prefab_path_invalid");
        }

        var segments = path.Split('/');
        foreach (var segment in segments)
        {
            if (string.IsNullOrEmpty(segment) || segment is "." or "..")
            {
                throw CreateInvalidInput(operationId, "prefab_path_invalid");
            }
        }

        if (segments[^1].Length <= ".prefab".Length)
        {
            throw CreateInvalidInput(operationId, "prefab_path_invalid");
        }

        return path;
    }

    private static string? GetOptionalSha256(
        IReadOnlyDictionary<string, JsonElement> fields,
        string fieldName,
        string operationId)
    {
        if (!fields.TryGetValue(fieldName, out var value)
            || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw CreateInvalidInput(operationId, "expected_sha256_invalid");
        }

        var sha256 = value.GetString() ?? string.Empty;
        if (sha256.Length != Sha256HexLength || !IsHex(sha256))
        {
            throw CreateInvalidInput(operationId, "expected_sha256_invalid");
        }

        return sha256.ToLowerInvariant();
    }

    private static string? GetOptionalObjectName(
        IReadOnlyDictionary<string, JsonElement> fields,
        string fieldName,
        string operationId)
    {
        if (!fields.TryGetValue(fieldName, out var value)
            || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw CreateInvalidInput(operationId, "name_invalid");
        }

        var name = value.GetString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name)
            || name.Contains('/', StringComparison.Ordinal)
            || HasControlCharacters(name))
        {
            throw CreateInvalidInput(operationId, "name_invalid");
        }

        return name;
    }

    private static string? GetOptionalHierarchyPath(
        IReadOnlyDictionary<string, JsonElement> fields,
        string fieldName,
        string operationId,
        string reason)
    {
        if (!fields.TryGetValue(fieldName, out var value)
            || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw CreateInvalidInput(operationId, reason);
        }

        var path = value.GetString() ?? string.Empty;
        ValidateHierarchyPath(path, operationId, reason);
        return path;
    }

    private static void ValidateHierarchyPath(string value, string operationId, string reason)
    {
        if (value.Length <= 1
            || value[0] != '/'
            || HasControlCharacters(value))
        {
            throw CreateInvalidInput(operationId, reason);
        }

        var segments = value[1..].Split('/');
        foreach (var segment in segments)
        {
            if (string.IsNullOrEmpty(segment))
            {
                throw CreateInvalidInput(operationId, reason);
            }
        }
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

    private static void RequireSuccessTrue(JsonElement data, string stage, string reason)
    {
        if (!data.TryGetProperty("success", out var successElement)
            || successElement.ValueKind != JsonValueKind.True)
        {
            throw AkioCliProtocol.CreateProtocolFailure(stage, reason);
        }
    }

    private static string GetRequiredNonEmptyStringField(
        JsonElement element,
        string name,
        string stage,
        string reason)
    {
        if (!element.TryGetProperty(name, out var property)
            || property.ValueKind != JsonValueKind.String)
        {
            throw AkioCliProtocol.CreateProtocolFailure(stage, reason);
        }

        var value = property.GetString();
        if (string.IsNullOrWhiteSpace(value))
        {
            throw AkioCliProtocol.CreateProtocolFailure(stage, reason);
        }

        return value;
    }

    private static string GetOptionalStringField(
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

    private static string? GetOptionalNullableStringField(
        JsonElement element,
        string name,
        string stage,
        string reason)
    {
        if (!element.TryGetProperty(name, out var property)
            || property.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (property.ValueKind != JsonValueKind.String)
        {
            throw AkioCliProtocol.CreateProtocolFailure(stage, reason);
        }

        return property.GetString();
    }

    private static string TryGetOptionalInstanceId(JsonElement data)
    {
        if (!data.TryGetProperty("id", out var property))
        {
            return string.Empty;
        }

        if (property.ValueKind == JsonValueKind.Number
            && property.TryGetInt64(out var intId)
            && intId != 0)
        {
            return intId.ToString(CultureInfo.InvariantCulture);
        }

        if (property.ValueKind == JsonValueKind.String)
        {
            var str = property.GetString() ?? string.Empty;
            if (IsValidInstanceId(str))
            {
                return str;
            }
        }

        return string.Empty;
    }

    private static IReadOnlyList<string> GetOptionalStringArray(
        JsonElement element,
        string name,
        string stage,
        string reason)
    {
        if (!element.TryGetProperty(name, out var property)
            || property.ValueKind == JsonValueKind.Null)
        {
            return Array.Empty<string>();
        }

        if (property.ValueKind != JsonValueKind.Array)
        {
            throw AkioCliProtocol.CreateProtocolFailure(stage, reason);
        }

        var list = new List<string>();
        foreach (var item in property.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                throw AkioCliProtocol.CreateProtocolFailure(stage, reason);
            }

            list.Add(item.GetString() ?? string.Empty);
        }

        return list;
    }

    private static int GetOptionalArrayCount(
        JsonElement element,
        string name,
        string stage,
        string reason)
    {
        if (!element.TryGetProperty(name, out var property)
            || property.ValueKind == JsonValueKind.Null)
        {
            return 0;
        }

        if (property.ValueKind != JsonValueKind.Array)
        {
            throw AkioCliProtocol.CreateProtocolFailure(stage, reason);
        }

        return property.GetArrayLength();
    }

    private static bool IsCreateField(string name) =>
        name is "sourceTarget" or "prefabPath" or "overwrite" or "expectedSha256" or "dryRun";

    private static bool IsInstantiateField(string name) =>
        name is "prefabPath" or "name" or "parentPath" or "dryRun";

    private static bool IsApplyInstanceField(string name) =>
        name is "target" or "expectedSha256" or "dryRun";

    private static bool IsRevertInstanceField(string name) =>
        name is "target" or "dryRun";

    private static bool IsSelectorField(string name) =>
        name is "hierarchyPath" or "instanceId" or "editorProcessId" or "scenePath";

    private static bool ContainsIgnoreCase(string? source, string value) =>
        source is not null && source.Contains(value, StringComparison.OrdinalIgnoreCase);

    private static bool HasControlCharacters(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsControl(value[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsHex(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] is not ((>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F')))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidInstanceId(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        var start = value[0] == '-' ? 1 : 0;
        if (start == value.Length || value[start] is < '1' or > '9')
        {
            return false;
        }

        for (var index = start; index < value.Length; index++)
        {
            if (value[index] is < '0' or > '9')
            {
                return false;
            }
        }

        return start == 1
            ? long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)
            : ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _);
    }

    private static EditorException CreateInvalidInput(string operationId, string reason) =>
        new(
            ErrorCodes.InvalidArgument,
            "Prefab 操作输入不符合路径或参数约束。",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["stage"] = "input",
                ["reason"] = reason,
                ["operationId"] = operationId
            });
}
