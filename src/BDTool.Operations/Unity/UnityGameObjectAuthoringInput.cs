using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Unity;
using BDTool.Core.Workspace;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Unity;

internal sealed record UnityGameObjectCreateInput(
    string? Name,
    string? Primitive,
    string? ParentPath,
    double[]? Position,
    double[]? Rotation,
    double[]? Scale,
    string? Tag,
    int? Layer,
    bool Active,
    bool DryRun);

internal sealed record UnityGameObjectModifyInput(
    UnityObjectSelector Target,
    string? Name,
    string? ParentPath,
    double[]? Position,
    double[]? Rotation,
    double[]? Scale,
    bool? Active,
    string? Tag,
    int? Layer,
    bool DryRun);

internal sealed record UnityGameObjectDeleteInput(
    UnityObjectSelector Target,
    bool DryRun);

/// <summary>
/// unity.gameobject.create / modify / delete 的严格输入解析与校验。
/// 拒绝未知字段、重复字段、类型不匹配、非有限数值、非法层级路径与非法选择器。
/// </summary>
internal static class UnityGameObjectAuthoringInput
{
    private const int MinLayer = 0;
    private const int MaxLayer = 31;

    private static readonly string[] s_createProperties =
    [
        "name",
        "primitive",
        "parentPath",
        "position",
        "rotation",
        "scale",
        "tag",
        "layer",
        "active",
        "dryRun"
    ];

    private static readonly string[] s_modifyProperties =
    [
        "target",
        "name",
        "parentPath",
        "position",
        "rotation",
        "scale",
        "active",
        "tag",
        "layer",
        "dryRun"
    ];

    private static readonly string[] s_deleteProperties =
    [
        "target",
        "dryRun"
    ];

    private static readonly string[] s_targetProperties =
    [
        "hierarchyPath",
        "instanceId",
        "editorProcessId",
        "scenePath"
    ];

    private static readonly HashSet<string> s_allowedPrimitives = new(StringComparer.Ordinal)
    {
        "cube",
        "sphere",
        "capsule",
        "cylinder",
        "plane",
        "quad"
    };

    public static UnityGameObjectCreateInput ParseCreate(string? inputJson)
    {
        using var document = OperationInputParser.ParseObject(inputJson, s_createProperties);
        var root = document.RootElement;

        var name = ReadOptionalName(root);
        var primitive = ReadOptionalPrimitive(root);
        var parentPath = ReadOptionalParentPath(root, allowEmpty: false);
        var position = ReadOptionalVector3(root, "position");
        var rotation = ReadOptionalVector3(root, "rotation");
        var scale = ReadOptionalVector3(root, "scale");
        var tag = ReadOptionalTag(root);
        var layer = ReadOptionalLayer(root);
        var active = OperationInputParser.GetBoolean(root, "active", defaultValue: true);
        var dryRun = UnityPrefabPatchInput.RequireBoolean(root, "dryRun");

        return new UnityGameObjectCreateInput(
            name,
            primitive,
            parentPath,
            position,
            rotation,
            scale,
            tag,
            layer,
            active,
            dryRun);
    }

    public static UnityGameObjectModifyInput ParseModify(string? inputJson)
    {
        using var document = OperationInputParser.ParseObject(inputJson, s_modifyProperties);
        var root = document.RootElement;

        var target = ReadRequiredTarget(root);
        var name = ReadOptionalName(root);
        var parentPath = ReadOptionalParentPath(root, allowEmpty: true);
        var position = ReadOptionalVector3(root, "position");
        var rotation = ReadOptionalVector3(root, "rotation");
        var scale = ReadOptionalVector3(root, "scale");
        var active = ReadOptionalBoolean(root, "active");
        var tag = ReadOptionalTag(root);
        var layer = ReadOptionalLayer(root);
        var dryRun = UnityPrefabPatchInput.RequireBoolean(root, "dryRun");

        if (name is null
            && parentPath is null
            && position is null
            && rotation is null
            && scale is null
            && active is null
            && tag is null
            && layer is null)
        {
            throw new OperationInputException(
                "unity.gameobject.modify 至少需要提供一个修改字段（name、parentPath、position、rotation、scale、active、tag 或 layer）。");
        }

        return new UnityGameObjectModifyInput(
            target,
            name,
            parentPath,
            position,
            rotation,
            scale,
            active,
            tag,
            layer,
            dryRun);
    }

    public static UnityGameObjectDeleteInput ParseDelete(string? inputJson)
    {
        using var document = OperationInputParser.ParseObject(inputJson, s_deleteProperties);
        var root = document.RootElement;

        var target = ReadRequiredTarget(root);
        var dryRun = UnityPrefabPatchInput.RequireBoolean(root, "dryRun");

        return new UnityGameObjectDeleteInput(target, dryRun);
    }

    public static string BuildCreateEditorInput(UnityGameObjectCreateInput input, bool dryRun)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            if (input.Name is not null)
            {
                writer.WriteString("name", input.Name);
            }

            if (input.Primitive is not null)
            {
                writer.WriteString("primitive", input.Primitive);
            }

            if (input.ParentPath is not null)
            {
                writer.WriteString("parentPath", input.ParentPath);
            }

            if (input.Position is not null)
            {
                WriteVector3(writer, "position", input.Position);
            }

            if (input.Rotation is not null)
            {
                WriteVector3(writer, "rotation", input.Rotation);
            }

            if (input.Scale is not null)
            {
                WriteVector3(writer, "scale", input.Scale);
            }

            if (input.Tag is not null)
            {
                writer.WriteString("tag", input.Tag);
            }

            if (input.Layer.HasValue)
            {
                writer.WriteNumber("layer", input.Layer.Value);
            }

            writer.WriteBoolean("active", input.Active);
            writer.WriteBoolean("dryRun", dryRun);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public static string BuildModifyEditorInput(UnityGameObjectModifyInput input, bool dryRun)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            WriteTarget(writer, input.Target);
            if (input.Name is not null)
            {
                writer.WriteString("name", input.Name);
            }

            if (input.ParentPath is not null)
            {
                writer.WriteString("parentPath", input.ParentPath);
            }

            if (input.Position is not null)
            {
                WriteVector3(writer, "position", input.Position);
            }

            if (input.Rotation is not null)
            {
                WriteVector3(writer, "rotation", input.Rotation);
            }

            if (input.Scale is not null)
            {
                WriteVector3(writer, "scale", input.Scale);
            }

            if (input.Active.HasValue)
            {
                writer.WriteBoolean("active", input.Active.Value);
            }

            if (input.Tag is not null)
            {
                writer.WriteString("tag", input.Tag);
            }

            if (input.Layer.HasValue)
            {
                writer.WriteNumber("layer", input.Layer.Value);
            }

            writer.WriteBoolean("dryRun", dryRun);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public static string BuildDeleteEditorInput(UnityGameObjectDeleteInput input, bool dryRun)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            WriteTarget(writer, input.Target);
            writer.WriteBoolean("dryRun", dryRun);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static string? ReadOptionalName(JsonElement root)
    {
        var value = OperationInputParser.GetString(root, "name");
        if (value is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            throw new OperationInputException("字段 name 不能为空白。");
        }

        if (value.Contains('/', StringComparison.Ordinal))
        {
            throw new OperationInputException("字段 name 不能包含 / 字符。");
        }

        EnsureNoControlChars(value, "name");
        return value;
    }

    private static string? ReadOptionalPrimitive(JsonElement root)
    {
        var value = OperationInputParser.GetString(root, "primitive");
        if (value is null)
        {
            return null;
        }

        if (!s_allowedPrimitives.Contains(value))
        {
            throw new OperationInputException(
                "字段 primitive 必须是 cube、sphere、capsule、cylinder、plane 或 quad 之一。");
        }

        return value;
    }

    private static string? ReadOptionalParentPath(JsonElement root, bool allowEmpty)
    {
        var value = OperationInputParser.GetString(root, "parentPath");
        if (value is null)
        {
            return null;
        }

        if (allowEmpty && value.Length == 0)
        {
            return string.Empty;
        }

        return ValidateHierarchyPath(value, "parentPath");
    }

    private static double[]? ReadOptionalVector3(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var element))
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            throw new OperationInputException($"字段 {propertyName} 必须是长度为 3 的数值数组。");
        }

        if (element.GetArrayLength() != 3)
        {
            throw new OperationInputException($"字段 {propertyName} 必须恰好包含 3 个数值元素。");
        }

        var result = new double[3];
        var index = 0;
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number
                || !item.TryGetDouble(out var number)
                || !double.IsFinite(number))
            {
                throw new OperationInputException(
                    $"字段 {propertyName}[{index}] 必须是有限数值。");
            }

            result[index] = number;
            index++;
        }

        return result;
    }

    private static string? ReadOptionalTag(JsonElement root)
    {
        var value = OperationInputParser.GetString(root, "tag");
        if (value is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            throw new OperationInputException("字段 tag 不能为空白。");
        }

        EnsureNoControlChars(value, "tag");
        return value;
    }

    private static int? ReadOptionalLayer(JsonElement root)
    {
        if (!root.TryGetProperty("layer", out var element))
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Number
            || !element.TryGetInt32(out var layer)
            || layer < MinLayer
            || layer > MaxLayer)
        {
            throw new OperationInputException(
                $"字段 layer 必须是 {MinLayer} 到 {MaxLayer} 之间的 32 位整数。");
        }

        return layer;
    }

    private static bool? ReadOptionalBoolean(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var element))
        {
            return null;
        }

        return element.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new OperationInputException($"字段 {propertyName} 必须是布尔值。")
        };
    }

    private static UnityObjectSelector ReadRequiredTarget(JsonElement root)
    {
        if (!root.TryGetProperty("target", out var value))
        {
            throw new OperationInputException("字段 target 不能缺失。");
        }

        if (value.ValueKind == JsonValueKind.Null)
        {
            throw new OperationInputException("字段 target 不能为 null。");
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new OperationInputException("字段 target 必须是对象。");
        }

        EnsureUniqueProperties(value, s_targetProperties, "target");
        var hierarchyPath = ReadTargetNullableString(value, "hierarchyPath");
        var instanceId = ReadTargetNullableString(value, "instanceId");
        var editorProcessId = ReadTargetEditorProcessId(value);
        var scenePath = ReadTargetNullableString(value, "scenePath");

        if (scenePath is not null)
        {
            EnsureNoControlChars(scenePath, "target.scenePath");
            if (scenePath.Length > 0 && string.IsNullOrWhiteSpace(scenePath))
            {
                throw new OperationInputException(
                    "字段 target.scenePath 不能是非空纯空白字符串；未保存场景使用空字符串。");
            }
        }

        var hasPath = hierarchyPath is not null;
        var hasInstance = instanceId is not null;
        if (hasPath && hasInstance)
        {
            throw new OperationInputException(
                "target 不能同时指定 hierarchyPath 与 instanceId。");
        }

        if (!hasPath && !hasInstance)
        {
            throw new OperationInputException(
                "target 必须指定 hierarchyPath，或同时指定 instanceId、editorProcessId 与 scenePath。");
        }

        if (hasPath)
        {
            hierarchyPath = ValidateHierarchyPath(hierarchyPath!, "target.hierarchyPath");
            if (editorProcessId is not null)
            {
                throw new OperationInputException(
                    "路径选择器不能同时指定 target.editorProcessId。");
            }
        }
        else
        {
            if (editorProcessId is null)
            {
                throw new OperationInputException(
                    "实例 ID 选择器必须指定正整数 target.editorProcessId。");
            }

            if (scenePath is null)
            {
                throw new OperationInputException(
                    "实例 ID 选择器必须指定 target.scenePath；未保存场景使用空字符串。");
            }

            if (!UnityInspectionInput.IsValidInstanceId(instanceId!))
            {
                throw new OperationInputException(
                    "字段 target.instanceId 必须是非零十进制字符串，不能有前导零，且必须在 Int64 或 UInt64 范围内。");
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

    private static string? ReadTargetNullableString(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Null)
        {
            throw new OperationInputException($"字段 target.{propertyName} 不能为 null。");
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw new OperationInputException($"字段 target.{propertyName} 必须是字符串。");
        }

        return value.GetString() ?? string.Empty;
    }

    private static int? ReadTargetEditorProcessId(JsonElement root)
    {
        if (!root.TryGetProperty("editorProcessId", out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Null)
        {
            throw new OperationInputException("字段 target.editorProcessId 不能为 null。");
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var processId) || processId <= 0)
        {
            throw new OperationInputException("字段 target.editorProcessId 必须是正整数。");
        }

        return processId;
    }

    private static void EnsureUniqueProperties(
        JsonElement element,
        IReadOnlyCollection<string> allowedProperties,
        string fieldName)
    {
        var allowed = new HashSet<string>(allowedProperties, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!allowed.Contains(property.Name))
            {
                throw new OperationInputException(
                    $"字段 {fieldName} 包含未知字段：{property.Name}");
            }

            if (!seen.Add(property.Name))
            {
                throw new OperationInputException(
                    $"字段 {fieldName} 包含重复字段：{property.Name}");
            }
        }
    }

    private static string ValidateHierarchyPath(string value, string propertyName)
    {
        EnsureNoControlChars(value, propertyName);
        if (value.Length <= 1 || value[0] != '/')
        {
            throw new OperationInputException(
                $"字段 {propertyName} 必须以 / 开头并包含至少一个非空层级段。");
        }

        var segments = value.Substring(1).Split('/');
        foreach (var segment in segments)
        {
            if (string.IsNullOrWhiteSpace(segment))
            {
                throw new OperationInputException(
                    $"字段 {propertyName} 不能包含空层级段或纯空白层级段。");
            }
        }

        return value;
    }

    private static void EnsureNoControlChars(string value, string propertyName)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if (char.IsControl(value[index]))
            {
                throw new OperationInputException($"字段 {propertyName} 不能包含控制字符。");
            }
        }
    }

    private static void WriteVector3(Utf8JsonWriter writer, string propertyName, double[] vector)
    {
        writer.WriteStartArray(propertyName);
        for (var index = 0; index < vector.Length; index++)
        {
            writer.WriteNumberValue(vector[index]);
        }

        writer.WriteEndArray();
    }

    private static void WriteTarget(Utf8JsonWriter writer, UnityObjectSelector target)
    {
        writer.WriteStartObject("target");
        if (target.HierarchyPath is not null)
        {
            writer.WriteString("hierarchyPath", target.HierarchyPath);
        }

        if (target.InstanceId is not null)
        {
            writer.WriteString("instanceId", target.InstanceId);
        }

        if (target.EditorProcessId.HasValue)
        {
            writer.WriteNumber("editorProcessId", target.EditorProcessId.Value);
        }

        if (target.ScenePath is not null)
        {
            writer.WriteString("scenePath", target.ScenePath);
        }

        writer.WriteEndObject();
    }
}

/// <summary>
/// unity.gameobject.create / modify / delete 共用的 Editor Job 提交、轮询、取消/超时
/// 收敛为 EXECUTION_UNCERTAIN 及响应基本字段校验辅助。
/// </summary>
internal static class UnityGameObjectAuthoringRunner
{
    public static async Task<OperationResult> ExecuteAsync<TData>(
        OperationRequest request,
        IOperationContext context,
        string operationId,
        string editorInput,
        IReadOnlyList<string> writeScope,
        bool effectiveDryRun,
        IReadOnlyDictionary<string, string> baseDetails,
        Func<EditorOperationResult, OperationResult> mapCompleted,
        CancellationToken cancellationToken)
        where TData : new()
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return OperationResults.Failure<TData>(
                ErrorCodes.Cancelled,
                "workspace",
                $"{operationId} 已取消。",
                OperationStatus.Cancelled);
        }

        string projectRoot;
        try
        {
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (PathPolicyException exception)
        {
            return OperationResults.Failure<TData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        var timeoutSeconds = request.TimeoutSeconds > 0 ? request.TimeoutSeconds : 60;
        OperationHandle? handle = null;
        try
        {
            handle = await context.Editor.SubmitAsync(
                new EditorOperationRequest
                {
                    ProjectPath = projectRoot,
                    OperationId = operationId,
                    InputJson = editorInput,
                    WriteScope = new List<string>(writeScope),
                    ExpectedFingerprint = null,
                    TimeoutSeconds = timeoutSeconds,
                    DryRun = effectiveDryRun,
                    Mutating = true
                },
                cancellationToken).ConfigureAwait(false);

            var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = await context.Editor.GetResultAsync(handle, cancellationToken)
                    .ConfigureAwait(false);
                if (result.Status is not (OperationStatus.Queued or OperationStatus.Running))
                {
                    return result.Status == OperationStatus.Completed
                        ? mapCompleted(result)
                        : MapNonCompletedResult<TData>(operationId, result, effectiveDryRun, baseDetails);
                }

                if (DateTimeOffset.UtcNow >= deadline)
                {
                    await UnityPrefabPatchHandler.TryCancelAsync(context.Editor, handle).ConfigureAwait(false);
                    return Uncertain<TData>(
                        $"Editor {operationId} 请求超时，无法确认当前场景状态。",
                        CreateDetails(baseDetails, "timeout"));
                }

                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            if (handle is null)
            {
                return OperationResults.Failure<TData>(
                    ErrorCodes.Cancelled,
                    "editor",
                    $"{operationId} 在提交 Editor Job 前已取消。",
                    OperationStatus.Cancelled);
            }

            await UnityPrefabPatchHandler.TryCancelAsync(context.Editor, handle).ConfigureAwait(false);
            return Uncertain<TData>(
                $"Editor {operationId} 请求在提交后取消，无法确认当前场景状态。",
                CreateDetails(baseDetails, "cancelled"));
        }
        catch (EditorException exception) when (handle is null)
        {
            return UnitySceneLifecycleHelpers.MapPreSubmitEditorException<TData>(exception);
        }
        catch (NotSupportedException) when (handle is null)
        {
            return OperationResults.Failure<TData>(
                ErrorCodes.CapabilityUnsupported,
                "editor",
                $"当前运行时未装配支持 {operationId} 的 Editor Provider。",
                OperationStatus.Unsupported);
        }
        catch (Exception exception) when (handle is not null)
        {
            var details = CreateDetails(baseDetails, "submitted_error");
            details["exceptionType"] = exception.GetType().Name;
            if (exception is EditorException editorError)
            {
                details["originalCode"] = editorError.Code;
            }

            return Uncertain<TData>(
                $"Editor {operationId} 提交后发生异常，无法确认当前场景状态。",
                details);
        }
    }

    public static OperationResult<TData> Uncertain<TData>(
        string message,
        IReadOnlyDictionary<string, string>? details = null)
        where TData : new() =>
        OperationResults.Failure<TData>(
            ErrorCodes.ExecutionUncertain,
            "editor",
            message,
            OperationStatus.Uncertain,
            details);

    public static Dictionary<string, string> CreateDetails(
        IReadOnlyDictionary<string, string> baseDetails,
        string reason)
    {
        var details = new Dictionary<string, string>(baseDetails, StringComparer.Ordinal)
        {
            ["reason"] = reason
        };
        return details;
    }

    public static Dictionary<string, string> CreateTargetDetails(UnityObjectSelector target)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal);
        if (target.HierarchyPath is not null)
        {
            details["hierarchyPath"] = target.HierarchyPath;
        }

        if (target.InstanceId is not null)
        {
            details["instanceId"] = target.InstanceId;
        }

        if (target.ScenePath is not null)
        {
            details["scenePath"] = target.ScenePath;
        }

        return details;
    }

    public static bool TryReadRequiredInt32(
        JsonElement root,
        string name,
        out int value,
        out string error)
    {
        if (root.TryGetProperty(name, out var element)
            && element.ValueKind == JsonValueKind.Number
            && element.TryGetInt32(out value))
        {
            error = string.Empty;
            return true;
        }

        value = 0;
        error = $"缺少 32 位整数字段或类型错误：{name}。";
        return false;
    }

    private static OperationResult MapNonCompletedResult<TData>(
        string operationId,
        EditorOperationResult result,
        bool effectiveDryRun,
        IReadOnlyDictionary<string, string> baseDetails)
        where TData : new()
    {
        var first = result.Errors is { Count: > 0 } ? result.Errors[0] : null;
        var details = CreateDetails(baseDetails, "editor_" + result.Status.ToString().ToLowerInvariant());
        if (first is not null)
        {
            details["providerCode"] = first.Code;
            foreach (var pair in first.Details ?? new Dictionary<string, string>())
            {
                details[pair.Key] = pair.Value;
            }
        }

        if (result.Status == OperationStatus.Uncertain
            || first?.Code == ErrorCodes.ExecutionUncertain)
        {
            return Uncertain<TData>(
                first?.Message ?? $"Editor 无法确认 {operationId} 执行结果。",
                details);
        }

        if (result.Status == OperationStatus.Unsupported
            || first?.Code == ErrorCodes.CapabilityUnsupported)
        {
            return OperationResults.Failure<TData>(
                ErrorCodes.CapabilityUnsupported,
                "editor",
                first?.Message ?? $"当前 Editor Provider 不支持 {operationId}。",
                OperationStatus.Unsupported,
                details);
        }

        if (result.Status == OperationStatus.Cancelled)
        {
            return effectiveDryRun
                ? OperationResults.Failure<TData>(
                    ErrorCodes.Cancelled,
                    "editor",
                    first?.Message ?? $"{operationId} 预览已取消。",
                    OperationStatus.Cancelled,
                    details)
                : Uncertain<TData>(
                    first?.Message ?? $"Editor {operationId} 在执行阶段取消，无法确认当前场景状态。",
                    details);
        }

        return OperationResults.Failure<TData>(
            first?.Code is { Length: > 0 } code ? code : ErrorCodes.ExecutionFailed,
            "editor",
            first?.Message ?? $"Editor 无法完成 {operationId}。",
            OperationStatus.Failed,
            details);
    }
}
