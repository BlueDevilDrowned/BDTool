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

internal sealed record UnityPrefabCreateInput(
    UnityObjectSelector SourceTarget,
    string PrefabPath,
    bool Overwrite,
    string? ExpectedSha256,
    bool DryRun);

internal sealed record UnityPrefabInstantiateInput(
    string PrefabPath,
    string? Name,
    string? ParentPath,
    bool DryRun);

internal sealed record UnityPrefabApplyInstanceInput(
    UnityObjectSelector Target,
    string? ExpectedSha256,
    bool DryRun);

internal sealed record UnityPrefabRevertInstanceInput(
    UnityObjectSelector Target,
    bool DryRun);

/// <summary>
/// unity.prefab.create / instantiate / apply-instance / revert-instance 的严格输入解析与校验。
/// 拒绝未知字段、重复字段、类型不匹配、非法资产路径、非法 SHA-256 与非法选择器。
/// </summary>
internal static class UnityPrefabAuthoringInput
{
    private const int Sha256HexLength = 64;

    private static readonly string[] s_createProperties =
    [
        "sourceTarget",
        "prefabPath",
        "overwrite",
        "expectedSha256",
        "dryRun"
    ];

    private static readonly string[] s_instantiateProperties =
    [
        "prefabPath",
        "name",
        "parentPath",
        "dryRun"
    ];

    private static readonly string[] s_applyInstanceProperties =
    [
        "target",
        "expectedSha256",
        "dryRun"
    ];

    private static readonly string[] s_revertInstanceProperties =
    [
        "target",
        "dryRun"
    ];

    private static readonly string[] s_selectorProperties =
    [
        "hierarchyPath",
        "instanceId",
        "editorProcessId",
        "scenePath"
    ];

    public static UnityPrefabCreateInput ParseCreate(string? inputJson)
    {
        using var document = OperationInputParser.ParseObject(inputJson, s_createProperties);
        var root = document.RootElement;

        var sourceTarget = ReadRequiredSelector(root, "sourceTarget");
        var prefabPath = ReadRequiredPrefabPath(root, "prefabPath");
        var overwrite = OperationInputParser.GetBoolean(root, "overwrite", defaultValue: false);
        var expectedSha256 = ReadOptionalSha256(root, "expectedSha256");
        var dryRun = UnityPrefabPatchInput.RequireBoolean(root, "dryRun");

        return new UnityPrefabCreateInput(
            sourceTarget,
            prefabPath,
            overwrite,
            expectedSha256,
            dryRun);
    }

    public static UnityPrefabInstantiateInput ParseInstantiate(string? inputJson)
    {
        using var document = OperationInputParser.ParseObject(inputJson, s_instantiateProperties);
        var root = document.RootElement;

        var prefabPath = ReadRequiredPrefabPath(root, "prefabPath");
        var name = ReadOptionalName(root);
        var parentPath = ReadOptionalParentPath(root);
        var dryRun = UnityPrefabPatchInput.RequireBoolean(root, "dryRun");

        return new UnityPrefabInstantiateInput(
            prefabPath,
            name,
            parentPath,
            dryRun);
    }

    public static UnityPrefabApplyInstanceInput ParseApplyInstance(string? inputJson)
    {
        using var document = OperationInputParser.ParseObject(inputJson, s_applyInstanceProperties);
        var root = document.RootElement;

        var target = ReadRequiredSelector(root, "target");
        var expectedSha256 = ReadOptionalSha256(root, "expectedSha256");
        var dryRun = UnityPrefabPatchInput.RequireBoolean(root, "dryRun");

        return new UnityPrefabApplyInstanceInput(
            target,
            expectedSha256,
            dryRun);
    }

    public static UnityPrefabRevertInstanceInput ParseRevertInstance(string? inputJson)
    {
        using var document = OperationInputParser.ParseObject(inputJson, s_revertInstanceProperties);
        var root = document.RootElement;

        var target = ReadRequiredSelector(root, "target");
        var dryRun = UnityPrefabPatchInput.RequireBoolean(root, "dryRun");

        return new UnityPrefabRevertInstanceInput(target, dryRun);
    }

    public static string BuildCreateEditorInput(UnityPrefabCreateInput input, bool dryRun)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            WriteSelector(writer, "sourceTarget", input.SourceTarget);
            writer.WriteString("prefabPath", input.PrefabPath);
            writer.WriteBoolean("overwrite", input.Overwrite);
            if (input.ExpectedSha256 is not null)
            {
                writer.WriteString("expectedSha256", input.ExpectedSha256);
            }

            writer.WriteBoolean("dryRun", dryRun);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public static string BuildInstantiateEditorInput(UnityPrefabInstantiateInput input, bool dryRun)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("prefabPath", input.PrefabPath);
            if (input.Name is not null)
            {
                writer.WriteString("name", input.Name);
            }

            if (input.ParentPath is not null)
            {
                writer.WriteString("parentPath", input.ParentPath);
            }

            writer.WriteBoolean("dryRun", dryRun);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public static string BuildApplyInstanceEditorInput(UnityPrefabApplyInstanceInput input, bool dryRun)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            WriteSelector(writer, "target", input.Target);
            if (input.ExpectedSha256 is not null)
            {
                writer.WriteString("expectedSha256", input.ExpectedSha256);
            }

            writer.WriteBoolean("dryRun", dryRun);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public static string BuildRevertInstanceEditorInput(UnityPrefabRevertInstanceInput input, bool dryRun)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            WriteSelector(writer, "target", input.Target);
            writer.WriteBoolean("dryRun", dryRun);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public static string NormalizePrefabPath(string value, string propertyName)
    {
        if (!string.Equals(value, value.Trim(), StringComparison.Ordinal))
        {
            throw new OperationInputException($"字段 {propertyName} 不能包含首尾空白字符。");
        }

        EnsureNoControlChars(value, propertyName);

        string normalized;
        try
        {
            normalized = PathPolicy.NormalizeRelativePath(value);
        }
        catch (PathPolicyException exception)
        {
            throw new OperationInputException(exception.Message, exception);
        }

        if (!normalized.StartsWith("Assets/", StringComparison.Ordinal)
            || !normalized.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
        {
            throw new OperationInputException(
                $"字段 {propertyName} 必须是 Assets/ 目录内以 .prefab 结尾的相对路径。");
        }

        var fileNameLength = normalized.Length - normalized.LastIndexOf('/') - 1;
        if (fileNameLength <= ".prefab".Length)
        {
            throw new OperationInputException(
                $"字段 {propertyName} 的 Prefab 文件名不能为空（不能只使用 .prefab）。");
        }

        return normalized;
    }

    private static string ReadRequiredPrefabPath(JsonElement root, string propertyName)
    {
        var value = OperationInputParser.RequireString(root, propertyName);
        return NormalizePrefabPath(value, propertyName);
    }

    private static string? ReadOptionalSha256(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            throw new OperationInputException($"字段 {propertyName} 必须是 64 位十六进制字符串或 null。");
        }

        var value = element.GetString() ?? string.Empty;
        if (value.Length != Sha256HexLength || !IsHex(value))
        {
            throw new OperationInputException($"字段 {propertyName} 必须是 64 位十六进制字符串。");
        }

        return value.ToLowerInvariant();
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

    private static string? ReadOptionalParentPath(JsonElement root)
    {
        var value = OperationInputParser.GetString(root, "parentPath");
        if (value is null)
        {
            return null;
        }

        return ValidateHierarchyPath(value, "parentPath");
    }

    private static UnityObjectSelector ReadRequiredSelector(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value))
        {
            throw new OperationInputException($"字段 {propertyName} 不能缺失。");
        }

        if (value.ValueKind == JsonValueKind.Null)
        {
            throw new OperationInputException($"字段 {propertyName} 不能为 null。");
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new OperationInputException($"字段 {propertyName} 必须是对象。");
        }

        EnsureUniqueProperties(value, s_selectorProperties, propertyName);
        var hierarchyPath = ReadSelectorNullableString(value, propertyName, "hierarchyPath");
        var instanceId = ReadSelectorNullableString(value, propertyName, "instanceId");
        var editorProcessId = ReadSelectorEditorProcessId(value, propertyName);
        var scenePath = ReadSelectorNullableString(value, propertyName, "scenePath");

        if (scenePath is not null)
        {
            EnsureNoControlChars(scenePath, $"{propertyName}.scenePath");
            if (scenePath.Length > 0 && string.IsNullOrWhiteSpace(scenePath))
            {
                throw new OperationInputException(
                    $"字段 {propertyName}.scenePath 不能是非空纯空白字符串；未保存场景使用空字符串。");
            }
        }

        var hasPath = hierarchyPath is not null;
        var hasInstance = instanceId is not null;
        if (hasPath && hasInstance)
        {
            throw new OperationInputException(
                $"{propertyName} 不能同时指定 hierarchyPath 与 instanceId。");
        }

        if (!hasPath && !hasInstance)
        {
            throw new OperationInputException(
                $"{propertyName} 必须指定 hierarchyPath，或同时指定 instanceId、editorProcessId 与 scenePath。");
        }

        if (hasPath)
        {
            hierarchyPath = ValidateHierarchyPath(hierarchyPath!, $"{propertyName}.hierarchyPath");
            if (editorProcessId is not null)
            {
                throw new OperationInputException(
                    $"路径选择器不能同时指定 {propertyName}.editorProcessId。");
            }
        }
        else
        {
            if (editorProcessId is null)
            {
                throw new OperationInputException(
                    $"实例 ID 选择器必须指定正整数 {propertyName}.editorProcessId。");
            }

            if (scenePath is null)
            {
                throw new OperationInputException(
                    $"实例 ID 选择器必须指定 {propertyName}.scenePath；未保存场景使用空字符串。");
            }

            if (!UnityInspectionInput.IsValidInstanceId(instanceId!))
            {
                throw new OperationInputException(
                    $"字段 {propertyName}.instanceId 必须是非零十进制字符串，不能有前导零，且必须在 Int64 或 UInt64 范围内。");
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
        JsonElement root,
        string selectorName,
        string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Null)
        {
            throw new OperationInputException($"字段 {selectorName}.{propertyName} 不能为 null。");
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw new OperationInputException($"字段 {selectorName}.{propertyName} 必须是字符串。");
        }

        return value.GetString() ?? string.Empty;
    }

    private static int? ReadSelectorEditorProcessId(JsonElement root, string selectorName)
    {
        if (!root.TryGetProperty("editorProcessId", out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Null)
        {
            throw new OperationInputException($"字段 {selectorName}.editorProcessId 不能为 null。");
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var processId) || processId <= 0)
        {
            throw new OperationInputException($"字段 {selectorName}.editorProcessId 必须是正整数。");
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
                throw new OperationInputException($"字段 {fieldName} 包含未知字段：{property.Name}");
            }

            if (!seen.Add(property.Name))
            {
                throw new OperationInputException($"字段 {fieldName} 包含重复字段：{property.Name}");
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

    private static bool IsHex(string value)
    {
        foreach (var character in value)
        {
            if (character is not (>= '0' and <= '9')
                and not (>= 'a' and <= 'f')
                and not (>= 'A' and <= 'F'))
            {
                return false;
            }
        }

        return true;
    }

    private static void WriteSelector(
        Utf8JsonWriter writer,
        string propertyName,
        UnityObjectSelector selector)
    {
        writer.WriteStartObject(propertyName);
        if (selector.HierarchyPath is not null)
        {
            writer.WriteString("hierarchyPath", selector.HierarchyPath);
        }

        if (selector.InstanceId is not null)
        {
            writer.WriteString("instanceId", selector.InstanceId);
        }

        if (selector.EditorProcessId.HasValue)
        {
            writer.WriteNumber("editorProcessId", selector.EditorProcessId.Value);
        }

        if (selector.ScenePath is not null)
        {
            writer.WriteString("scenePath", selector.ScenePath);
        }

        writer.WriteEndObject();
    }
}

/// <summary>
/// 支持异步后置 Workspace 指纹校验与 ExpectedFingerprint 传递的 Prefab 操作提交辅助；
/// 复用了 <see cref="UnityGameObjectAuthoringRunner"/> 的错误映射与不确定性收敛语义。
/// </summary>
internal static class UnityPrefabAuthoringRunner
{
    public static async Task<OperationResult> ExecuteAsync<TData>(
        OperationRequest request,
        IOperationContext context,
        string projectRoot,
        string operationId,
        string editorInput,
        IReadOnlyList<string> writeScope,
        string? expectedFingerprint,
        bool effectiveDryRun,
        IReadOnlyDictionary<string, string> baseDetails,
        Func<EditorOperationResult, Task<OperationResult>> mapCompletedAsync,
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
                    ExpectedFingerprint = expectedFingerprint,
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
                        ? await mapCompletedAsync(result).ConfigureAwait(false)
                        : MapNonCompletedResult<TData>(operationId, result, effectiveDryRun, baseDetails);
                }

                if (DateTimeOffset.UtcNow >= deadline)
                {
                    await UnityPrefabPatchHandler.TryCancelAsync(context.Editor, handle).ConfigureAwait(false);
                    return UnityGameObjectAuthoringRunner.Uncertain<TData>(
                        $"Editor {operationId} 请求超时，无法确认当前状态。",
                        UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "timeout"));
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
            return UnityGameObjectAuthoringRunner.Uncertain<TData>(
                $"Editor {operationId} 请求在提交后取消，无法确认当前状态。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "cancelled"));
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
            var details = UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "submitted_error");
            details["exceptionType"] = exception.GetType().Name;
            if (exception is EditorException editorError)
            {
                details["originalCode"] = editorError.Code;
            }

            return UnityGameObjectAuthoringRunner.Uncertain<TData>(
                $"Editor {operationId} 提交后发生异常，无法确认当前状态。",
                details);
        }
    }

    private static OperationResult MapNonCompletedResult<TData>(
        string operationId,
        EditorOperationResult result,
        bool effectiveDryRun,
        IReadOnlyDictionary<string, string> baseDetails)
        where TData : new()
    {
        var first = result.Errors is { Count: > 0 } ? result.Errors[0] : null;
        var details = UnityGameObjectAuthoringRunner.CreateDetails(
            baseDetails,
            "editor_" + result.Status.ToString().ToLowerInvariant());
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
            return UnityGameObjectAuthoringRunner.Uncertain<TData>(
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
                : UnityGameObjectAuthoringRunner.Uncertain<TData>(
                    first?.Message ?? $"Editor {operationId} 在执行阶段取消，无法确认当前状态。",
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
