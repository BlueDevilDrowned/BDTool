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
/// 支持单目标检视、nonDefaultOnly / 多关键词 propertyFilter 过滤，以及 targets[]/paths[]/componentTypes[] 批量检视。
/// </summary>
public sealed class UnityComponentInspectHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityComponentInspect;
    private const int MaxBatchItems = 50;

    private static readonly string[] s_allowedProperties =
    [
        "scenePath",
        "prefabPath",
        "objectPath",
        "globalObjectId",
        "instanceId",
        "editorProcessId",
        "componentType",
        "componentTypes",
        "componentIndex",
        "propertyFilter",
        "nonDefaultOnly",
        "maxDepth",
        "includeArrayElements",
        "maxArrayElements",
        "maxProperties",
        "compact",
        "targets",
        "paths",
        "continueOnError"
    ];

    private static readonly string[] s_targetItemAllowedProperties =
    [
        "scenePath",
        "prefabPath",
        "objectPath",
        "globalObjectId",
        "instanceId",
        "editorProcessId",
        "componentType",
        "componentTypes",
        "componentIndex"
    ];

    private static readonly HashSet<string> s_boilerplatePropertyNames = new(StringComparer.Ordinal)
    {
        "m_ObjectHideFlags",
        "m_CorrespondingSourceObject",
        "m_PrefabInstance",
        "m_PrefabAsset",
        "m_GameObject"
    };

    private static readonly HashSet<string> s_defaultValueTexts = new(StringComparer.OrdinalIgnoreCase)
    {
        "",
        "null",
        "0",
        "false",
        "(0, 0)",
        "(0, 0, 0)",
        "(0, 0, 0, 0)",
        "(0, 0, 0, 1)",
        "rgba(0, 0, 0, 0)",
        "Array[0]",
        "Nothing"
    };

    private static readonly JsonSerializerOptions s_jsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal sealed record ParsedInspectRequest(
        bool IsBatch,
        bool NonDefaultOnly,
        bool Compact,
        IReadOnlyList<string> PropertyFilters,
        int RequestedMaxProperties,
        bool ContinueOnError,
        IReadOnlyList<UnityComponentInspectQuery> Queries);

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        ParsedInspectRequest parsed;
        try
        {
            parsed = ParseRequest(request.InputJson);
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<UnityComponentInspectData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        if (!parsed.IsBatch)
        {
            var singleResult = await ExecuteSingleQueryAsync(
                parsed.Queries[0],
                parsed.NonDefaultOnly,
                parsed.Compact,
                parsed.PropertyFilters,
                parsed.RequestedMaxProperties,
                request,
                context,
                cancellationToken).ConfigureAwait(false);
            return singleResult;
        }

        var singleIpcBatchResult = await TryExecuteBatchSingleIpcAsync(
            parsed,
            request,
            context,
            cancellationToken).ConfigureAwait(false);
        if (singleIpcBatchResult is not null)
        {
            return singleIpcBatchResult;
        }

        var batchItems = new List<UnityComponentInspectBatchItem>(parsed.Queries.Count);
        string? firstSuccessAssetPath = null;
        KernelError? firstError = null;
        var succeeded = 0;
        var failed = 0;
        var totalProps = 0;

        foreach (var query in parsed.Queries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var itemResult = await ExecuteSingleQueryAsync(
                query,
                parsed.NonDefaultOnly,
                parsed.Compact,
                parsed.PropertyFilters,
                parsed.RequestedMaxProperties,
                request,
                context,
                cancellationToken).ConfigureAwait(false);

            if (itemResult.Status == OperationStatus.Completed)
            {
                succeeded++;
                if (string.IsNullOrEmpty(firstSuccessAssetPath) && !string.IsNullOrEmpty(itemResult.Data.AssetOrScenePath))
                {
                    firstSuccessAssetPath = itemResult.Data.AssetOrScenePath;
                }
                totalProps += itemResult.Data.Properties.Count;
                batchItems.Add(new UnityComponentInspectBatchItem
                {
                    Ok = true,
                    TargetKind = itemResult.Data.TargetKind,
                    AssetOrScenePath = itemResult.Data.AssetOrScenePath,
                    ObjectPath = itemResult.Data.ObjectPath,
                    ObjectName = itemResult.Data.ObjectName,
                    ComponentType = itemResult.Data.ComponentType,
                    ComponentShortName = itemResult.Data.ComponentShortName,
                    ComponentIndex = itemResult.Data.ComponentIndex,
                    GlobalObjectId = itemResult.Data.GlobalObjectId,
                    InstanceId = itemResult.Data.InstanceId,
                    PropertyCount = itemResult.Data.Properties.Count,
                    Truncated = itemResult.Data.Truncated,
                    Properties = itemResult.Data.Properties
                });
            }
            else
            {
                failed++;
                var err = itemResult.Errors.Count > 0
                    ? itemResult.Errors[0]
                    : new KernelError
                    {
                        Code = ErrorCodes.ExecutionFailed,
                        Stage = "editor",
                        Message = "组件检查失败。"
                    };
                firstError ??= err;
                batchItems.Add(new UnityComponentInspectBatchItem
                {
                    Ok = false,
                    TargetKind = !string.IsNullOrWhiteSpace(query.PrefabPath) ? "prefab" : "scene",
                    AssetOrScenePath = query.PrefabPath ?? query.ScenePath ?? string.Empty,
                    ObjectPath = query.ObjectPath ?? string.Empty,
                    ComponentType = query.ComponentType ?? string.Empty,
                    ComponentIndex = query.ComponentIndex ?? 0,
                    GlobalObjectId = query.GlobalObjectId,
                    InstanceId = query.InstanceId,
                    ErrorCode = err.Code,
                    ErrorMessage = err.Message
                });

                if (!parsed.ContinueOnError)
                {
                    break;
                }
            }
        }

        return BuildBatchOperationResult(
            batchItems,
            succeeded,
            failed,
            totalProps,
            firstSuccessAssetPath,
            firstError,
            parsed.Compact);
    }

    private static async Task<OperationResult<UnityComponentInspectData>?> TryExecuteBatchSingleIpcAsync(
        ParsedInspectRequest parsed,
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        var batchPayload = JsonSerializer.Serialize(new
        {
            queries = parsed.Queries,
            continueOnError = parsed.ContinueOnError
        }, s_jsonOptions);

        var (editorResult, failure) = await SubmitAndWaitEditorAsync(
            batchPayload,
            request,
            context,
            cancellationToken).ConfigureAwait(false);

        if (failure is not null)
        {
            var errCode = failure.Errors.Count > 0 ? failure.Errors[0].Code : null;
            if (errCode is ErrorCodes.CapabilityUnsupported or ErrorCodes.NotFound or ErrorCodes.InvalidArgument)
            {
                return null;
            }

            return failure;
        }

        if (editorResult!.Status != OperationStatus.Completed)
        {
            if (editorResult.Status == OperationStatus.Failed
                && editorResult.Errors.Exists(e => e.Code is ErrorCodes.CapabilityUnsupported or ErrorCodes.NotFound or ErrorCodes.InvalidArgument))
            {
                return null;
            }

            return new OperationResult<UnityComponentInspectData>
            {
                Status = editorResult.Status,
                Errors = editorResult.Errors,
                Data = new UnityComponentInspectData()
            };
        }

        UnityComponentInspectData? data;
        try
        {
            data = JsonSerializer.Deserialize<UnityComponentInspectData>(editorResult.OutputJson, s_jsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }

        if (data is null
            || !string.Equals(data.TargetKind, "batch", StringComparison.Ordinal)
            || data.BatchItems is null)
        {
            return null;
        }

        string? firstSuccessAssetPath = null;
        KernelError? firstError = null;
        var succeeded = 0;
        var failed = 0;
        var totalProps = 0;

        foreach (var item in data.BatchItems)
        {
            item.Properties ??= new List<UnitySerializedPropertyEntry>();
            if (item.Ok)
            {
                var (filtered, truncated) = FilterPropertyEntries(
                    item.Properties,
                    parsed.PropertyFilters,
                    parsed.NonDefaultOnly,
                    parsed.RequestedMaxProperties);
                item.Properties = filtered;
                item.PropertyCount = filtered.Count;
                if (truncated)
                {
                    item.Truncated = true;
                }

                succeeded++;
                totalProps += filtered.Count;
                if (string.IsNullOrEmpty(firstSuccessAssetPath) && !string.IsNullOrEmpty(item.AssetOrScenePath))
                {
                    firstSuccessAssetPath = item.AssetOrScenePath;
                }
            }
            else
            {
                failed++;
                firstError ??= new KernelError
                {
                    Code = string.IsNullOrWhiteSpace(item.ErrorCode) ? ErrorCodes.ExecutionFailed : item.ErrorCode,
                    Stage = "editor",
                    Message = string.IsNullOrWhiteSpace(item.ErrorMessage) ? "组件检查失败。" : item.ErrorMessage
                };
            }
        }

        return BuildBatchOperationResult(
            data.BatchItems,
            succeeded,
            failed,
            totalProps,
            firstSuccessAssetPath ?? data.AssetOrScenePath,
            firstError,
            parsed.Compact);
    }

    private static OperationResult<UnityComponentInspectData> BuildBatchOperationResult(
        List<UnityComponentInspectBatchItem> batchItems,
        int succeeded,
        int failed,
        int totalProps,
        string? firstSuccessAssetPath,
        KernelError? firstError,
        bool compact)
    {
        var warnings = new List<KernelWarning>();
        if (failed > 0 && succeeded > 0)
        {
            warnings.Add(new KernelWarning
            {
                Code = "BATCH_PARTIAL_FAILURE",
                Message = $"批量组件检查共 {batchItems.Count} 项：成功 {succeeded} 项，失败 {failed} 项。"
            });
        }

        var topAssetPath = firstSuccessAssetPath ?? string.Empty;
        var batchData = new UnityComponentInspectData
        {
            TargetKind = "batch",
            AssetOrScenePath = topAssetPath,
            ObjectPath = "batch",
            ObjectName = "batch",
            ComponentType = "batch",
            ComponentShortName = "batch",
            PropertyCount = totalProps,
            Compact = compact ? true : null,
            BatchCount = batchItems.Count,
            SucceededCount = succeeded,
            FailedCount = failed,
            BatchItems = batchItems
        };

        if (compact)
        {
            ApplyCompactBatchProjection(batchData);
        }

        if (succeeded == 0)
        {
            var result = new OperationResult<UnityComponentInspectData>
            {
                Status = OperationStatus.Failed,
                Data = batchData,
                Warnings = warnings
            };
            if (firstError is not null)
            {
                result.Errors.Add(firstError);
            }
            return result;
        }

        return new OperationResult<UnityComponentInspectData>
        {
            Status = OperationStatus.Completed,
            Data = batchData,
            Warnings = warnings
        };
    }

    private static async Task<OperationResult<UnityComponentInspectData>> ExecuteSingleQueryAsync(
        UnityComponentInspectQuery query,
        bool nonDefaultOnly,
        bool compact,
        IReadOnlyList<string> propertyFilters,
        int requestedMaxProperties,
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        var inputJson = JsonSerializer.Serialize(query, s_jsonOptions);
        var (result, failure) = await SubmitAndWaitEditorAsync(
            inputJson,
            request,
            context,
            cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        if (result!.Status != OperationStatus.Completed)
        {
            return new OperationResult<UnityComponentInspectData>
            {
                Status = result.Status,
                Errors = result.Errors,
                Data = new UnityComponentInspectData()
            };
        }

        try
        {
            var data = JsonSerializer.Deserialize<UnityComponentInspectData>(result.OutputJson, s_jsonOptions)
                ?? throw new JsonException("Editor 返回的组件检查结果为空。");
            if (string.IsNullOrWhiteSpace(data.ComponentType) || data.Properties is null)
            {
                throw new JsonException("Editor 返回的组件检查结果缺少必要字段。");
            }

            ApplyPropertyFilters(data, propertyFilters, nonDefaultOnly, requestedMaxProperties);
            if (compact)
            {
                ApplyCompactSingleProjection(data);
            }

            return new OperationResult<UnityComponentInspectData>
            {
                Status = OperationStatus.Completed,
                Data = data
            };
        }
        catch (JsonException)
        {
            return OperationResults.Failure<UnityComponentInspectData>(
                ErrorCodes.ExecutionFailed,
                "editor",
                "Editor 返回的组件检查结果格式无效。");
        }
    }

    private static async Task<(EditorOperationResult? Result, OperationResult<UnityComponentInspectData>? Failure)> SubmitAndWaitEditorAsync(
        string inputJson,
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        var timeoutSeconds = request.TimeoutSeconds > 0 ? request.TimeoutSeconds : 30;
        OperationHandle? handle = null;
        try
        {
            handle = await context.Editor.SubmitAsync(
                new EditorOperationRequest
                {
                    ProjectPath = request.ProjectPath,
                    OperationId = StableOperationId,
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

                return (result, null);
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
            return (null, OperationResults.Failure<UnityComponentInspectData>(
                exception.Code,
                "editor",
                exception.Message,
                status,
                exception.Details));
        }
        catch (NotSupportedException)
        {
            return (null, OperationResults.Failure<UnityComponentInspectData>(
                ErrorCodes.CapabilityUnsupported,
                "capability",
                "当前运行环境未装配 Editor Provider。"));
        }
    }

    internal static UnityComponentInspectQuery ParseQuery(string? inputJson)
    {
        var parsed = ParseRequest(inputJson);
        if (parsed.IsBatch)
        {
            throw new OperationInputException("ParseQuery 仅支持单目标输入。");
        }

        return parsed.Queries[0];
    }

    internal static ParsedInspectRequest ParseRequest(string? inputJson)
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
        var componentTypes = ReadStringArray(root, "componentTypes");
        int? componentIndex = root.TryGetProperty("componentIndex", out _)
            ? OperationInputParser.GetInt32(root, "componentIndex", -1)
            : null;
        var propertyFilters = ReadPropertyFilters(root);
        var nonDefaultOnly = OperationInputParser.GetBoolean(root, "nonDefaultOnly", false);
        var compact = OperationInputParser.GetBoolean(root, "compact", false);
        var continueOnError = OperationInputParser.GetBoolean(root, "continueOnError", true);

        if (componentType is not null && componentTypes is not null)
        {
            throw new OperationInputException("componentType 与 componentTypes 不能同时指定。");
        }

        if (componentType is not null && string.IsNullOrWhiteSpace(componentType))
        {
            throw new OperationInputException("字段 componentType 不能为空白字符串。");
        }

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

        var hasMaxProperties = root.TryGetProperty("maxProperties", out var mpEl) && mpEl.ValueKind != JsonValueKind.Null;
        var defaultMaxProperties = compact ? 50 : UnityComponentInspectQuery.DefaultMaxProperties;
        var maxProperties = OperationInputParser.GetInt32(root, "maxProperties", defaultMaxProperties);
        if (maxProperties is < 1 or > UnityComponentInspectQuery.MaximumMaxProperties)
        {
            throw new OperationInputException($"字段 maxProperties 必须在 1 到 {UnityComponentInspectQuery.MaximumMaxProperties} 之间。");
        }

        var hasTargets = root.TryGetProperty("targets", out var targetsEl) && targetsEl.ValueKind != JsonValueKind.Null;
        var hasPaths = root.TryGetProperty("paths", out var pathsEl) && pathsEl.ValueKind != JsonValueKind.Null;
        if (hasTargets && hasPaths)
        {
            throw new OperationInputException("targets 与 paths 不能同时指定。");
        }

        var editorPropertyFilter = propertyFilters.Count == 1 ? propertyFilters[0] : null;
        var editorMaxProperties = (nonDefaultOnly || propertyFilters.Count > 1)
            ? UnityComponentInspectQuery.MaximumMaxProperties
            : maxProperties;

        var isBatch = hasTargets || hasPaths || componentTypes is not null;
        var queries = new List<UnityComponentInspectQuery>();

        if (!hasTargets && !hasPaths)
        {
            if (componentTypes is not null)
            {
                if (componentTypes.Count == 0)
                {
                    throw new OperationInputException("字段 componentTypes 不能为空数组。");
                }

                foreach (var ct in componentTypes)
                {
                    queries.Add(BuildValidatedSingleQuery(
                        scenePath,
                        prefabPath,
                        objectPath,
                        globalObjectId,
                        instanceId,
                        editorProcessId,
                        ct,
                        componentIndex,
                        editorPropertyFilter,
                        maxDepth,
                        includeArrayElements,
                        maxArrayElements,
                        editorMaxProperties));
                }
            }
            else
            {
                queries.Add(BuildValidatedSingleQuery(
                    scenePath,
                    prefabPath,
                    objectPath,
                    globalObjectId,
                    instanceId,
                    editorProcessId,
                    componentType,
                    componentIndex,
                    editorPropertyFilter,
                    maxDepth,
                    includeArrayElements,
                    maxArrayElements,
                    editorMaxProperties));
            }
        }
        else
        {
            if (objectPath is not null || globalObjectId is not null || instanceId is not null || editorProcessId.HasValue)
            {
                throw new OperationInputException("批量 targets/paths 模式不能同时指定顶层 objectPath、globalObjectId、instanceId 或 editorProcessId。");
            }

            var arrayEl = hasTargets ? targetsEl : pathsEl;
            if (arrayEl.ValueKind != JsonValueKind.Array || arrayEl.GetArrayLength() == 0)
            {
                throw new OperationInputException(hasTargets ? "字段 targets 必须是非空数组。" : "字段 paths 必须是非空数组。");
            }

            foreach (var item in arrayEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var itemPath = item.GetString();
                    if (string.IsNullOrWhiteSpace(itemPath))
                    {
                        throw new OperationInputException("批量路径数组元素不能为空白字符串。");
                    }

                    ExpandComponentQueries(
                        queries,
                        scenePath,
                        prefabPath,
                        itemPath,
                        globalObjectId: null,
                        instanceId: null,
                        editorProcessId: null,
                        componentType,
                        componentTypes,
                        componentIndex,
                        editorPropertyFilter,
                        maxDepth,
                        includeArrayElements,
                        maxArrayElements,
                        editorMaxProperties);
                }
                else if (hasTargets && item.ValueKind == JsonValueKind.Object)
                {
                    EnsureAllowedObjectProperties(item, s_targetItemAllowedProperties);
                    var itemPrefab = OperationInputParser.GetString(item, "prefabPath")?.Replace('\\', '/') ?? prefabPath;
                    var itemScene = OperationInputParser.GetString(item, "scenePath")?.Replace('\\', '/') ?? scenePath;
                    var itemObject = OperationInputParser.GetString(item, "objectPath");
                    var itemGlobalId = OperationInputParser.GetString(item, "globalObjectId");
                    var itemInstanceId = OperationInputParser.GetString(item, "instanceId");
                    int? itemPid = item.TryGetProperty("editorProcessId", out _)
                        ? OperationInputParser.GetInt32(item, "editorProcessId", 0)
                        : null;
                    var itemCompType = OperationInputParser.GetString(item, "componentType");
                    var itemCompTypes = ReadStringArray(item, "componentTypes");
                    if (itemCompType is not null && itemCompTypes is not null)
                    {
                        throw new OperationInputException("target 项中 componentType 与 componentTypes 不能同时指定。");
                    }

                    if (itemCompType is null && itemCompTypes is null)
                    {
                        itemCompType = componentType;
                        itemCompTypes = componentTypes;
                    }

                    int? itemCompIndex = item.TryGetProperty("componentIndex", out _)
                        ? OperationInputParser.GetInt32(item, "componentIndex", -1)
                        : componentIndex;

                    ExpandComponentQueries(
                        queries,
                        itemScene,
                        itemPrefab,
                        itemObject,
                        itemGlobalId,
                        itemInstanceId,
                        itemPid,
                        itemCompType,
                        itemCompTypes,
                        itemCompIndex,
                        editorPropertyFilter,
                        maxDepth,
                        includeArrayElements,
                        maxArrayElements,
                        editorMaxProperties);
                }
                else
                {
                    throw new OperationInputException(hasTargets
                        ? "targets 数组元素必须是对象或对象路径字符串。"
                        : "paths 数组元素必须是字符串。");
                }
            }
        }

        if (queries.Count > MaxBatchItems)
        {
            throw new OperationInputException($"批量检查单次最多支持 {MaxBatchItems} 个目标/组件组合（当前 {queries.Count}）。");
        }

        return new ParsedInspectRequest(isBatch, nonDefaultOnly, compact, propertyFilters, maxProperties, continueOnError, queries);
    }

    private static void ExpandComponentQueries(
        List<UnityComponentInspectQuery> destination,
        string? scenePath,
        string? prefabPath,
        string? objectPath,
        string? globalObjectId,
        string? instanceId,
        int? editorProcessId,
        string? componentType,
        IReadOnlyList<string>? componentTypes,
        int? componentIndex,
        string? propertyFilter,
        int maxDepth,
        bool includeArrayElements,
        int maxArrayElements,
        int maxProperties)
    {
        if (componentTypes is not null)
        {
            if (componentTypes.Count == 0)
            {
                throw new OperationInputException("字段 componentTypes 不能为空数组。");
            }

            foreach (var ct in componentTypes)
            {
                destination.Add(BuildValidatedSingleQuery(
                    scenePath,
                    prefabPath,
                    objectPath,
                    globalObjectId,
                    instanceId,
                    editorProcessId,
                    ct,
                    componentIndex,
                    propertyFilter,
                    maxDepth,
                    includeArrayElements,
                    maxArrayElements,
                    maxProperties));
            }
        }
        else
        {
            destination.Add(BuildValidatedSingleQuery(
                scenePath,
                prefabPath,
                objectPath,
                globalObjectId,
                instanceId,
                editorProcessId,
                componentType,
                componentIndex,
                propertyFilter,
                maxDepth,
                includeArrayElements,
                maxArrayElements,
                maxProperties));
        }
    }

    private static UnityComponentInspectQuery BuildValidatedSingleQuery(
        string? scenePath,
        string? prefabPath,
        string? objectPath,
        string? globalObjectId,
        string? instanceId,
        int? editorProcessId,
        string? componentType,
        int? componentIndex,
        string? propertyFilter,
        int maxDepth,
        bool includeArrayElements,
        int maxArrayElements,
        int maxProperties)
    {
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

    private static IReadOnlyList<string> ReadPropertyFilters(JsonElement root)
    {
        if (!root.TryGetProperty("propertyFilter", out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return Array.Empty<string>();
        }

        if (el.ValueKind == JsonValueKind.String)
        {
            var value = el.GetString()?.Trim();
            return string.IsNullOrEmpty(value) ? Array.Empty<string>() : [value];
        }

        if (el.ValueKind == JsonValueKind.Array)
        {
            var list = new List<string>();
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                {
                    throw new OperationInputException("propertyFilter 数组元素必须是非空字符串。");
                }
                list.Add(item.GetString()!.Trim());
            }
            if (list.Count > MaxBatchItems)
            {
                throw new OperationInputException($"propertyFilter 最多支持 {MaxBatchItems} 个过滤词。");
            }
            return list;
        }

        throw new OperationInputException("字段 propertyFilter 必须是字符串或字符串数组。");
    }

    private static IReadOnlyList<string>? ReadStringArray(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (el.ValueKind != JsonValueKind.Array)
        {
            throw new OperationInputException($"字段 {propertyName} 必须是字符串数组。");
        }

        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                throw new OperationInputException($"字段 {propertyName} 的元素必须是非空字符串。");
            }
            list.Add(item.GetString()!.Trim());
        }
        return list;
    }

    private static void ApplyCompactSingleProjection(UnityComponentInspectData data)
    {
        data.Compact = true;
        SlimPropertyEntries(data.Properties);
    }

    private static void ApplyCompactBatchProjection(UnityComponentInspectData batchData)
    {
        batchData.Compact = true;
        if (batchData.BatchItems is null)
        {
            return;
        }

        foreach (var item in batchData.BatchItems)
        {
            if (string.Equals(item.AssetOrScenePath, batchData.AssetOrScenePath, StringComparison.OrdinalIgnoreCase))
            {
                item.AssetOrScenePath = string.Empty;
                item.TargetKind = string.Empty;
            }

            if (!string.IsNullOrWhiteSpace(item.ObjectPath))
            {
                item.GlobalObjectId = null;
            }

            SlimPropertyEntries(item.Properties);
        }
    }

    private static void SlimPropertyEntries(List<UnitySerializedPropertyEntry> entries)
    {
        foreach (var entry in entries)
        {
            entry.DisplayName = null;
            entry.Name = null;
            entry.PropertyType = null;
        }
    }

    private static void ApplyPropertyFilters(
        UnityComponentInspectData data,
        IReadOnlyList<string> filters,
        bool nonDefaultOnly,
        int maxProperties)
    {
        var (filtered, truncated) = FilterPropertyEntries(data.Properties, filters, nonDefaultOnly, maxProperties);
        data.Properties = filtered;
        data.PropertyCount = filtered.Count;
        if (truncated)
        {
            data.Truncated = true;
        }
    }

    private static (List<UnitySerializedPropertyEntry> Properties, bool Truncated) FilterPropertyEntries(
        List<UnitySerializedPropertyEntry> source,
        IReadOnlyList<string> filters,
        bool nonDefaultOnly,
        int maxProperties)
    {
        if (filters.Count == 0 && !nonDefaultOnly && source.Count <= maxProperties)
        {
            return (source, false);
        }

        var filtered = new List<UnitySerializedPropertyEntry>(source.Count);
        var truncated = false;
        foreach (var entry in source)
        {
            if (filters.Count > 0 && !MatchesAnyFilter(entry, filters))
            {
                continue;
            }

            if (nonDefaultOnly && IsDefaultOrBoilerplateProperty(entry))
            {
                continue;
            }

            if (filtered.Count >= maxProperties)
            {
                truncated = true;
                break;
            }

            filtered.Add(entry);
        }

        return (filtered, truncated);
    }

    private static bool MatchesAnyFilter(UnitySerializedPropertyEntry entry, IReadOnlyList<string> filters)
    {
        for (var i = 0; i < filters.Count; i++)
        {
            var filter = filters[i];
            if ((entry.PropertyPath is not null && entry.PropertyPath.Contains(filter, StringComparison.OrdinalIgnoreCase))
                || (entry.Name is not null && entry.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsDefaultOrBoilerplateProperty(UnitySerializedPropertyEntry entry)
    {
        if ((!string.IsNullOrEmpty(entry.Name) && s_boilerplatePropertyNames.Contains(entry.Name))
            || s_boilerplatePropertyNames.Contains(entry.PropertyPath))
        {
            return true;
        }

        if (entry.ObjectReference is not null)
        {
            return false;
        }

        if (entry.IsArray)
        {
            return entry.ArraySize.GetValueOrDefault(0) == 0;
        }

        var value = entry.ValueText?.Trim();
        return value is null || s_defaultValueTexts.Contains(value);
    }

    private static void EnsureAllowedObjectProperties(JsonElement element, string[] allowedProperties)
    {
        var allowed = new HashSet<string>(allowedProperties, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in element.EnumerateObject())
        {
            if (!allowed.Contains(prop.Name))
            {
                throw new OperationInputException($"targets 元素包含未知字段：{prop.Name}");
            }

            if (!seen.Add(prop.Name))
            {
                throw new OperationInputException($"targets 元素包含重复字段：{prop.Name}");
            }
        }
    }
}
