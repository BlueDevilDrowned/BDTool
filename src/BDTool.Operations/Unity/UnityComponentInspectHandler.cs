using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Unity;

/// <summary>
/// unity.component.inspect：只读检视场景对象或 Prefab 资产上指定组件的序列化字段与引用目标。
/// </summary>
public sealed class UnityComponentInspectHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityComponentInspect;

    private static readonly string[] s_allowedProperties =
    [
        "scenePath",
        "prefabPath",
        "objectPath",
        "globalObjectId",
        "instanceId",
        "editorProcessId",
        "componentType",
        "componentIndex",
        "propertyFilter",
        "maxDepth",
        "includeArrayElements",
        "maxArrayElements",
        "maxProperties"
    ];

    private static readonly JsonSerializerOptions s_jsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        UnityComponentInspectQuery query;
        try
        {
            query = ParseQuery(request.InputJson);
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<UnityComponentInspectData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        var inputJson = JsonSerializer.Serialize(query, s_jsonOptions);
        var timeoutSeconds = request.TimeoutSeconds > 0 ? request.TimeoutSeconds : 30;
        OperationHandle? handle = null;
        try
        {
            handle = await context.Editor.SubmitAsync(
                new EditorOperationRequest
                {
                    ProjectPath = request.ProjectPath,
                    OperationId = OperationId,
                    InputJson = inputJson,
                    WriteScope = new List<string>(),
                    ExpectedFingerprint = null,
                    TimeoutSeconds = timeoutSeconds,
                    DryRun = false,
                    Mutating = false
                },
                cancellationToken).ConfigureAwait(false);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = await context.Editor.GetResultAsync(handle, cancellationToken).ConfigureAwait(false);
                if (result.Status is OperationStatus.Queued or OperationStatus.Running)
                {
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (result.Status != OperationStatus.Completed)
                {
                    return new OperationResult<UnityComponentInspectData>
                    {
                        Status = result.Status,
                        Errors = result.Errors,
                        Data = new UnityComponentInspectData()
                    };
                }

                var data = JsonSerializer.Deserialize<UnityComponentInspectData>(result.OutputJson, s_jsonOptions)
                    ?? throw new JsonException("Editor 返回的组件检查结果为空。");
                if (string.IsNullOrWhiteSpace(data.ComponentType) || data.Properties is null)
                {
                    throw new JsonException("Editor 返回的组件检查结果缺少必要字段。");
                }

                return new OperationResult<UnityComponentInspectData>
                {
                    Status = OperationStatus.Completed,
                    Data = data
                };
            }
        }
        catch (OperationCanceledException) when (handle is not null)
        {
            try
            {
                await context.Editor.CancelAsync(handle, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 清理失败不能覆盖调用方取消。
            }

            throw;
        }
        catch (EditorException exception)
        {
            var status = string.Equals(exception.Code, ErrorCodes.Cancelled, StringComparison.Ordinal)
                ? OperationStatus.Cancelled
                : OperationStatus.Failed;
            return OperationResults.Failure<UnityComponentInspectData>(
                exception.Code,
                "editor",
                exception.Message,
                status,
                exception.Details);
        }
        catch (NotSupportedException)
        {
            return OperationResults.Failure<UnityComponentInspectData>(
                ErrorCodes.CapabilityUnsupported,
                "capability",
                "当前运行环境未装配 Editor Provider。");
        }
        catch (JsonException)
        {
            return OperationResults.Failure<UnityComponentInspectData>(
                ErrorCodes.ExecutionFailed,
                "editor",
                "Editor 返回的组件检查结果格式无效。");
        }
    }

    internal static UnityComponentInspectQuery ParseQuery(string? inputJson)
    {
        using var document = OperationInputParser.ParseObject(inputJson, s_allowedProperties);
        var root = document.RootElement;

        var prefabPath = OperationInputParser.GetString(root, "prefabPath")?.Replace('\\', '/');
        var scenePath = OperationInputParser.GetString(root, "scenePath")?.Replace('\\', '/');
        var objectPath = OperationInputParser.GetString(root, "objectPath");
        var globalObjectId = OperationInputParser.GetString(root, "globalObjectId");
        var instanceId = OperationInputParser.GetString(root, "instanceId");
        int? editorProcessId = root.TryGetProperty("editorProcessId", out _)
            ? OperationInputParser.GetInt32(root, "editorProcessId", 0)
            : null;
        var componentType = OperationInputParser.GetString(root, "componentType");
        int? componentIndex = root.TryGetProperty("componentIndex", out _)
            ? OperationInputParser.GetInt32(root, "componentIndex", -1)
            : null;
        var propertyFilter = OperationInputParser.GetString(root, "propertyFilter");

        var maxDepth = OperationInputParser.GetInt32(root, "maxDepth", UnityComponentInspectQuery.DefaultMaxDepth);
        if (maxDepth is < 1 or > UnityComponentInspectQuery.MaximumMaxDepth)
        {
            throw new OperationInputException($"字段 maxDepth 必须在 1 到 {UnityComponentInspectQuery.MaximumMaxDepth} 之间。");
        }

        var includeArrayElements = OperationInputParser.GetBoolean(root, "includeArrayElements", true);
        var maxArrayElements = OperationInputParser.GetInt32(root, "maxArrayElements", UnityComponentInspectQuery.DefaultMaxArrayElements);
        if (maxArrayElements is < 0 or > UnityComponentInspectQuery.MaximumMaxArrayElements)
        {
            throw new OperationInputException($"字段 maxArrayElements 必须在 0 到 {UnityComponentInspectQuery.MaximumMaxArrayElements} 之间。");
        }

        var maxProperties = OperationInputParser.GetInt32(root, "maxProperties", UnityComponentInspectQuery.DefaultMaxProperties);
        if (maxProperties is < 1 or > UnityComponentInspectQuery.MaximumMaxProperties)
        {
            throw new OperationInputException($"字段 maxProperties 必须在 1 到 {UnityComponentInspectQuery.MaximumMaxProperties} 之间。");
        }

        if (componentType is not null && string.IsNullOrWhiteSpace(componentType))
        {
            throw new OperationInputException("字段 componentType 不能为空白字符串。");
        }

        if (componentIndex.HasValue && componentIndex.Value < 0)
        {
            throw new OperationInputException("字段 componentIndex 不能为负数。");
        }

        if (string.IsNullOrWhiteSpace(componentType) && !componentIndex.HasValue)
        {
            throw new OperationInputException("必须提供 componentType 或 componentIndex。");
        }

        if (prefabPath is not null)
        {
            if (!prefabPath.StartsWith("Assets/", StringComparison.Ordinal)
                || !prefabPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)
                || prefabPath.Contains("..", StringComparison.Ordinal))
            {
                throw new OperationInputException("字段 prefabPath 必须是 Assets/ 下的 .prefab 资产路径且不能包含 ..。");
            }

            if (scenePath is not null || globalObjectId is not null || instanceId is not null || editorProcessId.HasValue)
            {
                throw new OperationInputException("prefabPath 模式不能同时指定 scenePath、globalObjectId、instanceId 或 editorProcessId。");
            }
        }
        else
        {
            var selectorModes = 0;
            if (objectPath is not null) selectorModes++;
            if (globalObjectId is not null) selectorModes++;
            if (instanceId is not null) selectorModes++;

            if (selectorModes == 0)
            {
                throw new OperationInputException("场景模式必须提供 objectPath、globalObjectId 或 instanceId。");
            }

            if (selectorModes > 1)
            {
                throw new OperationInputException("objectPath、globalObjectId 与 instanceId 只能三选一。");
            }

            if (objectPath is not null && string.IsNullOrWhiteSpace(objectPath))
            {
                throw new OperationInputException("字段 objectPath 不能为空白字符串。");
            }

            if (globalObjectId is not null)
            {
                if (string.IsNullOrWhiteSpace(globalObjectId))
                {
                    throw new OperationInputException("字段 globalObjectId 不能为空白字符串。");
                }

                if (editorProcessId.HasValue)
                {
                    throw new OperationInputException("globalObjectId 模式不能携带 editorProcessId。");
                }
            }

            if (instanceId is not null)
            {
                if (!UnityInspectionInput.IsValidInstanceId(instanceId))
                {
                    throw new OperationInputException("字段 instanceId 必须是非零规范十进制整数字符串。");
                }

                if (!editorProcessId.HasValue || editorProcessId.Value <= 0)
                {
                    throw new OperationInputException("instanceId 模式必须提供正整数 editorProcessId。");
                }
            }
            else if (editorProcessId.HasValue)
            {
                throw new OperationInputException("未提供 instanceId 时不能单独提供 editorProcessId。");
            }
        }

        return new UnityComponentInspectQuery
        {
            ScenePath = scenePath,
            PrefabPath = prefabPath,
            ObjectPath = objectPath,
            GlobalObjectId = globalObjectId,
            InstanceId = instanceId,
            EditorProcessId = editorProcessId,
            ComponentType = componentType?.Trim(),
            ComponentIndex = componentIndex,
            PropertyFilter = propertyFilter,
            MaxDepth = maxDepth,
            IncludeArrayElements = includeArrayElements,
            MaxArrayElements = maxArrayElements,
            MaxProperties = maxProperties
        };
    }
}
