using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Operations;

/// <summary>
/// operations.batch：顺序批量执行 1..16 个子操作。
/// 执行前先对全部条目做单遍契约预校验，任一条目不合法则收集全部 Needs 并立即整体拒绝，避免半写入。
/// </summary>
public sealed class OperationsBatchHandler : IOperationHandler
{
    public const string StableOperationId = "operations.batch";
    public const int MaxBatchItems = 16;

    private static readonly string[] s_itemAllowedFields = ["arguments", "dryRun", "operationId"];

    private readonly IOperationCatalog _catalog;
    private readonly IOperationSubExecutor _executor;

    public OperationsBatchHandler(IOperationCatalog catalog, IOperationSubExecutor executor)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
    }

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (OperationInvocationHelper.CurrentDepth >= OperationInvocationHelper.MaxDepth)
        {
            return OperationResults.Failure<OperationsBatchData>(
                ErrorCodes.InvalidArgument,
                "input",
                $"operations.batch 递归调用深度超过限制（max={OperationInvocationHelper.MaxDepth}）。");
        }

        bool stopOnError;
        bool batchDryRun;
        List<BatchItemPlan> plannedItems;
        var preValidationNeeds = new List<OperationFieldRequirement>();
        var preValidationErrors = new List<string>();
        int totalDeclaredItems;

        try
        {
            using var input = OperationInputParser.ParseObject(
                request.InputJson,
                "operations",
                "stopOnError",
                "dryRun");
            var root = input.RootElement;
            stopOnError = OperationInputParser.GetBoolean(root, "stopOnError", true);
            batchDryRun = OperationInputParser.GetBoolean(root, "dryRun", false);

            if (!root.TryGetProperty("operations", out var opsEl))
            {
                throw new OperationInputException(
                    "字段 operations 不能缺失。",
                    new OperationFieldRequirement
                    {
                        Path = "/arguments/operations",
                        Rule = "required",
                        ExpectedType = "array"
                    });
            }

            if (opsEl.ValueKind != JsonValueKind.Array)
            {
                throw new OperationInputException(
                    "字段 operations 必须是数组。",
                    new OperationFieldRequirement
                    {
                        Path = "/arguments/operations",
                        Rule = "type",
                        ExpectedType = "array"
                    });
            }

            totalDeclaredItems = opsEl.GetArrayLength();
            if (totalDeclaredItems < 1 || totalDeclaredItems > MaxBatchItems)
            {
                throw new OperationInputException(
                    $"字段 operations 元素数量必须在 1 到 {MaxBatchItems} 之间（当前 {totalDeclaredItems}）。",
                    new OperationFieldRequirement
                    {
                        Path = "/arguments/operations",
                        Rule = totalDeclaredItems < 1 ? "minItems" : "maxItems",
                        ExpectedType = "array"
                    });
            }

            plannedItems = new List<BatchItemPlan>(totalDeclaredItems);
            var index = 0;
            foreach (var itemEl in opsEl.EnumerateArray())
            {
                ValidateBatchItem(
                    itemEl,
                    index,
                    plannedItems,
                    preValidationNeeds,
                    preValidationErrors);
                index++;
            }
        }
        catch (OperationInputException exception)
        {
            return OperationResults.InputFailure<OperationsBatchData>(
                exception,
                _catalog.Find(StableOperationId));
        }

        if (preValidationNeeds.Count > 0 || preValidationErrors.Count > 0)
        {
            var failure = OperationResults.Failure<OperationsBatchData>(
                ErrorCodes.InvalidArgument,
                "input",
                preValidationErrors.Count > 0
                    ? string.Join("；", preValidationErrors)
                    : "批量操作预校验失败。");
            failure.Data.Total = totalDeclaredItems;
            failure.Data.StoppedOnError = stopOnError;
            failure.Needs.AddRange(preValidationNeeds);
            return failure;
        }

        var data = new OperationsBatchData
        {
            Total = plannedItems.Count
        };
        var batchResult = new OperationResult<OperationsBatchData>
        {
            Data = data
        };
        var changedAssetsSet = new HashSet<string>(StringComparer.Ordinal);
        var stoppedEarly = false;

        using (OperationInvocationHelper.EnterScope())
        {
            for (var i = 0; i < plannedItems.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var item = plannedItems[i];
                var subRequest = new OperationRequest
                {
                    OperationId = item.Descriptor.Id,
                    ProjectPath = request.ProjectPath,
                    InputJson = item.ArgumentsJson,
                    DryRun = batchDryRun || item.DryRun || request.DryRun,
                    TimeoutSeconds = request.TimeoutSeconds > 0
                        ? request.TimeoutSeconds
                        : item.Descriptor.TimeoutSeconds,
                    WriteScope = request.WriteScope is null
                        ? new List<string>()
                        : new List<string>(request.WriteScope),
                    ExpectedFingerprint = request.ExpectedFingerprint
                };

                var subResult = await _executor.ExecuteAsync(subRequest, cancellationToken).ConfigureAwait(false);
                var succeeded = subResult.Status == OperationStatus.Completed;
                var errorCode = subResult.Errors.Count > 0 ? subResult.Errors[0].Code : string.Empty;
                var errorMessage = subResult.Errors.Count > 0 ? subResult.Errors[0].Message : string.Empty;

                data.Results.Add(new OperationsBatchItemResult
                {
                    Index = i,
                    OperationId = item.Descriptor.Id,
                    Status = OperationInvocationHelper.FormatStatus(subResult.Status),
                    Succeeded = succeeded,
                    ResultJson = OperationInvocationHelper.SerializeResult(subResult),
                    ErrorCode = errorCode,
                    ErrorMessage = errorMessage,
                    ChangedAssets = new List<string>(subResult.ChangedAssets)
                });

                foreach (var asset in subResult.ChangedAssets)
                {
                    if (changedAssetsSet.Add(asset))
                    {
                        batchResult.ChangedAssets.Add(asset);
                    }
                }

                batchResult.Artifacts.AddRange(subResult.Artifacts);
                batchResult.Warnings.AddRange(subResult.Warnings);
                batchResult.Errors.AddRange(subResult.Errors);

                if (succeeded)
                {
                    data.SucceededCount++;
                }
                else
                {
                    data.FailedCount++;
                    if (stopOnError)
                    {
                        stoppedEarly = true;
                        break;
                    }
                }
            }
        }

        data.StoppedOnError = stoppedEarly;
        batchResult.Status = data.FailedCount == 0
            ? OperationStatus.Completed
            : data.SucceededCount > 0
                ? OperationStatus.Partial
                : OperationStatus.Failed;

        return batchResult;
    }

    private void ValidateBatchItem(
        JsonElement itemEl,
        int index,
        List<BatchItemPlan> plannedItems,
        List<OperationFieldRequirement> needs,
        List<string> errors)
    {
        if (itemEl.ValueKind != JsonValueKind.Object)
        {
            needs.Add(new OperationFieldRequirement
            {
                Path = $"/operations/{index}",
                Rule = "type",
                ExpectedType = "object"
            });
            errors.Add($"operations[{index}] 必须是 JSON 对象。");
            return;
        }

        foreach (var prop in itemEl.EnumerateObject())
        {
            if (Array.IndexOf(s_itemAllowedFields, prop.Name) < 0)
            {
                needs.Add(new OperationFieldRequirement
                {
                    Path = $"/operations/{index}/{prop.Name}",
                    Rule = "additionalProperties",
                    AllowedFields = new List<string>(s_itemAllowedFields)
                });
                errors.Add($"operations[{index}] 包含未知字段：{prop.Name}。");
            }
        }

        string? operationId = null;
        OperationDescriptor? descriptor = null;
        if (!itemEl.TryGetProperty("operationId", out var opIdEl))
        {
            needs.Add(new OperationFieldRequirement
            {
                Path = $"/operations/{index}/operationId",
                Rule = "required",
                ExpectedType = "string"
            });
            errors.Add($"operations[{index}].operationId 不能为空。");
        }
        else if (opIdEl.ValueKind != JsonValueKind.String)
        {
            needs.Add(new OperationFieldRequirement
            {
                Path = $"/operations/{index}/operationId",
                Rule = "type",
                ExpectedType = "string"
            });
            errors.Add($"operations[{index}].operationId 必须是字符串。");
        }
        else
        {
            operationId = opIdEl.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(operationId))
            {
                needs.Add(new OperationFieldRequirement
                {
                    Path = $"/operations/{index}/operationId",
                    Rule = "required",
                    ExpectedType = "string"
                });
                errors.Add($"operations[{index}].operationId 不能为空。");
            }
            else if (OperationInvocationHelper.IsMetaOperation(operationId))
            {
                needs.Add(new OperationFieldRequirement
                {
                    Path = $"/operations/{index}/operationId",
                    Rule = "recursionForbidden",
                    ExpectedType = "string"
                });
                errors.Add($"operations[{index}] 不允许递归调用元操作 {operationId}。");
            }
            else
            {
                descriptor = _catalog.Find(operationId);
                if (descriptor is null)
                {
                    needs.Add(new OperationFieldRequirement
                    {
                        Path = $"/operations/{index}/operationId",
                        Rule = "notFound",
                        ExpectedType = "string"
                    });
                    errors.Add($"operations[{index}] 操作不存在：{operationId}。");
                }
                else if (!descriptor.Implemented
                    || !string.Equals(descriptor.Availability, OperationAvailability.Available, StringComparison.Ordinal))
                {
                    needs.Add(new OperationFieldRequirement
                    {
                        Path = $"/operations/{index}/operationId",
                        Rule = "unavailable",
                        ExpectedType = "string"
                    });
                    errors.Add($"operations[{index}] 操作 {operationId} 尚未实现或不可用。");
                }
            }
        }

        var itemDryRun = false;
        if (itemEl.TryGetProperty("dryRun", out var dryRunEl) && dryRunEl.ValueKind != JsonValueKind.Null)
        {
            if (dryRunEl.ValueKind == JsonValueKind.True)
            {
                itemDryRun = true;
            }
            else if (dryRunEl.ValueKind == JsonValueKind.False)
            {
                itemDryRun = false;
            }
            else
            {
                needs.Add(new OperationFieldRequirement
                {
                    Path = $"/operations/{index}/dryRun",
                    Rule = "type",
                    ExpectedType = "boolean"
                });
                errors.Add($"operations[{index}].dryRun 必须是布尔值。");
            }
        }

        string argumentsJson = "{}";
        var hasValidArgumentsObject = false;
        JsonElement argumentsEl = default;
        if (!itemEl.TryGetProperty("arguments", out var rawArgsEl) || rawArgsEl.ValueKind == JsonValueKind.Null)
        {
            hasValidArgumentsObject = true;
        }
        else if (rawArgsEl.ValueKind != JsonValueKind.Object)
        {
            needs.Add(new OperationFieldRequirement
            {
                Path = $"/operations/{index}/arguments",
                Rule = "type",
                ExpectedType = "object"
            });
            errors.Add($"operations[{index}].arguments 必须是 JSON 对象。");
        }
        else
        {
            hasValidArgumentsObject = true;
            argumentsEl = rawArgsEl;
            argumentsJson = rawArgsEl.GetRawText();
        }

        if (descriptor is not null && hasValidArgumentsObject)
        {
            ValidateArgumentsAgainstSchema(
                descriptor,
                index,
                argumentsEl,
                needs,
                errors);
        }

        if (descriptor is not null && needs.Count == 0 && errors.Count == 0)
        {
            plannedItems.Add(new BatchItemPlan(descriptor, argumentsJson, itemDryRun));
        }
    }

    private static void ValidateArgumentsAgainstSchema(
        OperationDescriptor descriptor,
        int index,
        JsonElement argumentsEl,
        List<OperationFieldRequirement> needs,
        List<string> errors)
    {
        using var schemaDoc = JsonDocument.Parse(
            string.IsNullOrWhiteSpace(descriptor.InputSchemaJson) ? "{}" : descriptor.InputSchemaJson);
        var schemaRoot = schemaDoc.RootElement;
        if (schemaRoot.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var propertiesMap = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (schemaRoot.TryGetProperty("properties", out var propsEl) && propsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in propsEl.EnumerateObject())
            {
                propertiesMap[prop.Name] = prop.Value;
            }
        }

        var allowedFields = propertiesMap.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
        var isArgsObject = argumentsEl.ValueKind == JsonValueKind.Object;

        // 1. 校验必填字段
        if (schemaRoot.TryGetProperty("required", out var reqArray) && reqArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var reqItem in reqArray.EnumerateArray())
            {
                if (reqItem.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var reqName = reqItem.GetString();
                if (string.IsNullOrWhiteSpace(reqName))
                {
                    continue;
                }

                JsonElement reqVal = default;
                var present = isArgsObject && argumentsEl.TryGetProperty(reqName, out reqVal);
                if (!present || (reqVal.ValueKind == JsonValueKind.Null && !AllowsNull(propertiesMap, reqName)))
                {
                    var expectedType = GetPrimaryExpectedType(propertiesMap, reqName);
                    needs.Add(new OperationFieldRequirement
                    {
                        Path = $"/operations/{index}/arguments/{reqName}",
                        Rule = "required",
                        ExpectedType = expectedType
                    });
                    errors.Add($"operations[{index}].arguments.{reqName} 为必填字段。");
                }
            }
        }

        if (!isArgsObject)
        {
            return;
        }

        // 2. 校验 additionalProperties == false
        var additionalClosed = schemaRoot.TryGetProperty("additionalProperties", out var addEl)
            && addEl.ValueKind == JsonValueKind.False;

        foreach (var argProp in argumentsEl.EnumerateObject())
        {
            var propName = argProp.Name;
            if (!propertiesMap.TryGetValue(propName, out var propSchema))
            {
                if (additionalClosed)
                {
                    needs.Add(new OperationFieldRequirement
                    {
                        Path = $"/operations/{index}/arguments/{propName}",
                        Rule = "additionalProperties",
                        AllowedFields = allowedFields
                    });
                    errors.Add($"operations[{index}].arguments 包含未知字段：{propName}。");
                }

                continue;
            }

            // 3. 校验基础属性类型
            ValidatePropertyType(
                index,
                propName,
                argProp.Value,
                propSchema,
                needs,
                errors);
        }
    }

    private static void ValidatePropertyType(
        int index,
        string propName,
        JsonElement value,
        JsonElement propSchema,
        List<OperationFieldRequirement> needs,
        List<string> errors)
    {
        if (propSchema.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (!propSchema.TryGetProperty("type", out var typeEl))
        {
            return;
        }

        var allowedTypes = new List<string>();
        if (typeEl.ValueKind == JsonValueKind.String)
        {
            var t = typeEl.GetString();
            if (!string.IsNullOrWhiteSpace(t))
            {
                allowedTypes.Add(t);
            }
        }
        else if (typeEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in typeEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var t = item.GetString();
                    if (!string.IsNullOrWhiteSpace(t))
                    {
                        allowedTypes.Add(t);
                    }
                }
            }
        }

        if (allowedTypes.Count == 0)
        {
            return;
        }

        var matchesAny = false;
        foreach (var t in allowedTypes)
        {
            if (MatchesJsonSchemaType(value, t))
            {
                matchesAny = true;
                break;
            }
        }

        if (!matchesAny)
        {
            var expectedType = allowedTypes.FirstOrDefault(t => !string.Equals(t, "null", StringComparison.Ordinal))
                ?? allowedTypes[0];
            needs.Add(new OperationFieldRequirement
            {
                Path = $"/operations/{index}/arguments/{propName}",
                Rule = "type",
                ExpectedType = expectedType
            });
            errors.Add($"operations[{index}].arguments.{propName} 类型应为 {expectedType}。");
        }
    }

    private static bool MatchesJsonSchemaType(JsonElement value, string schemaType)
    {
        return schemaType switch
        {
            "string" => value.ValueKind == JsonValueKind.String,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
            "number" => value.ValueKind == JsonValueKind.Number,
            "array" => value.ValueKind == JsonValueKind.Array,
            "object" => value.ValueKind == JsonValueKind.Object,
            "null" => value.ValueKind == JsonValueKind.Null,
            _ => true
        };
    }

    private static bool AllowsNull(Dictionary<string, JsonElement> propertiesMap, string propName)
    {
        if (!propertiesMap.TryGetValue(propName, out var propSchema)
            || propSchema.ValueKind != JsonValueKind.Object
            || !propSchema.TryGetProperty("type", out var typeEl))
        {
            return false;
        }

        if (typeEl.ValueKind == JsonValueKind.String)
        {
            return string.Equals(typeEl.GetString(), "null", StringComparison.Ordinal);
        }

        if (typeEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in typeEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String
                    && string.Equals(item.GetString(), "null", StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string GetPrimaryExpectedType(Dictionary<string, JsonElement> propertiesMap, string propName)
    {
        if (!propertiesMap.TryGetValue(propName, out var propSchema)
            || propSchema.ValueKind != JsonValueKind.Object
            || !propSchema.TryGetProperty("type", out var typeEl))
        {
            return string.Empty;
        }

        if (typeEl.ValueKind == JsonValueKind.String)
        {
            return typeEl.GetString() ?? string.Empty;
        }

        if (typeEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in typeEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var t = item.GetString();
                    if (!string.IsNullOrWhiteSpace(t) && !string.Equals(t, "null", StringComparison.Ordinal))
                    {
                        return t;
                    }
                }
            }
        }

        return string.Empty;
    }

    private sealed record BatchItemPlan(OperationDescriptor Descriptor, string ArgumentsJson, bool DryRun);
}
