using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Operations;

/// <summary>
/// operations.invoke：按 operationId 动态分发执行单个目录操作，
/// 通过 IOperationSubExecutor 走完整应用网关（权限/能力/审计/写门禁），并防止元操作递归死循环。
/// </summary>
public sealed class OperationsInvokeHandler : IOperationHandler
{
    public const string StableOperationId = "operations.invoke";

    private readonly IOperationCatalog _catalog;
    private readonly IOperationSubExecutor _executor;

    public OperationsInvokeHandler(IOperationCatalog catalog, IOperationSubExecutor executor)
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
            return OperationResults.Failure<OperationsInvokeData>(
                ErrorCodes.InvalidArgument,
                "input",
                $"operations.invoke 递归调用深度超过限制（max={OperationInvocationHelper.MaxDepth}）。");
        }

        string operationId;
        string argumentsJson;
        bool dryRun;
        try
        {
            using var input = OperationInputParser.ParseObject(
                request.InputJson,
                "operationId",
                "arguments",
                "dryRun");
            var root = input.RootElement;
            operationId = OperationInputParser.RequireString(root, "operationId").Trim();
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", false);
            argumentsJson = ReadArgumentsObjectJson(root);
        }
        catch (OperationInputException exception)
        {
            return OperationResults.InputFailure<OperationsInvokeData>(
                exception,
                _catalog.Find(StableOperationId));
        }

        if (OperationInvocationHelper.IsMetaOperation(operationId))
        {
            return OperationResults.Failure<OperationsInvokeData>(
                ErrorCodes.InvalidArgument,
                "input",
                $"不允许通过 operations.invoke 递归调用元操作 {operationId}。");
        }

        var descriptor = _catalog.Find(operationId);
        if (descriptor is null)
        {
            var notFound = OperationResults.Failure<OperationsInvokeData>(
                ErrorCodes.NotFound,
                "catalog",
                $"操作目录中不存在：{operationId}。",
                details: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["operationId"] = operationId
                });
            notFound.Next = new NextAction
            {
                Command = $"bdtool run operations.find --input-json '{{\"query\":\"{operationId}\"}}'",
                Description = "请先通过 operations.find 搜索可用操作 ID。"
            };
            return notFound;
        }

        if (!descriptor.Implemented
            || !string.Equals(descriptor.Availability, OperationAvailability.Available, StringComparison.Ordinal))
        {
            return OperationResults.Failure<OperationsInvokeData>(
                ErrorCodes.CapabilityUnsupported,
                "catalog",
                $"操作 {operationId} 尚未实现或当前不可用（availability={descriptor.Availability}）。");
        }

        var subRequest = new OperationRequest
        {
            OperationId = descriptor.Id,
            ProjectPath = request.ProjectPath,
            InputJson = argumentsJson,
            DryRun = dryRun || request.DryRun,
            TimeoutSeconds = request.TimeoutSeconds > 0 ? request.TimeoutSeconds : descriptor.TimeoutSeconds,
            WriteScope = request.WriteScope is null
                ? new List<string>()
                : new List<string>(request.WriteScope),
            ExpectedFingerprint = request.ExpectedFingerprint
        };

        OperationResult subResult;
        using (OperationInvocationHelper.EnterScope())
        {
            subResult = await _executor.ExecuteAsync(subRequest, cancellationToken).ConfigureAwait(false);
        }

        var resultJson = OperationInvocationHelper.SerializeResult(subResult);
        var envelope = new OperationResult<OperationsInvokeData>
        {
            Status = subResult.Status,
            Data = new OperationsInvokeData
            {
                OperationId = descriptor.Id,
                ExecutedStatus = OperationInvocationHelper.FormatStatus(subResult.Status),
                ResultJson = resultJson,
                Succeeded = subResult.Status == OperationStatus.Completed
            },
            Proof = subResult.Proof ?? new ProofData(),
            Next = subResult.Next
        };
        envelope.ChangedAssets.AddRange(subResult.ChangedAssets);
        envelope.Warnings.AddRange(subResult.Warnings);
        envelope.Errors.AddRange(subResult.Errors);
        envelope.Artifacts.AddRange(subResult.Artifacts);
        envelope.Needs.AddRange(subResult.Needs);
        return envelope;
    }

    private static string ReadArgumentsObjectJson(JsonElement root)
    {
        if (!root.TryGetProperty("arguments", out var argsEl) || argsEl.ValueKind == JsonValueKind.Null)
        {
            return "{}";
        }

        if (argsEl.ValueKind != JsonValueKind.Object)
        {
            throw new OperationInputException(
                "字段 arguments 必须是 JSON 对象。",
                new OperationFieldRequirement
                {
                    Path = "/arguments/arguments",
                    Rule = "type",
                    ExpectedType = "object"
                });
        }

        return argsEl.GetRawText();
    }
}

internal static class OperationInvocationHelper
{
    public const int MaxDepth = 2;

    private static readonly AsyncLocal<int> s_depth = new();

    private static readonly JsonSerializerOptions s_resultJsonOptions = CreateResultJsonOptions();

    public static int CurrentDepth => s_depth.Value;

    public static IDisposable EnterScope()
    {
        var previous = s_depth.Value;
        s_depth.Value = previous + 1;
        return new DepthScope(previous);
    }

    public static bool IsMetaOperation(string? operationId)
    {
        return string.Equals(operationId, OperationsInvokeHandler.StableOperationId, StringComparison.Ordinal)
            || string.Equals(operationId, OperationsBatchHandler.StableOperationId, StringComparison.Ordinal);
    }

    public static string FormatStatus(OperationStatus status) =>
        status.ToString().ToLowerInvariant();

    public static string SerializeResult(OperationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var node = JsonSerializer.SerializeToNode(result, result.GetType(), s_resultJsonOptions) as JsonObject
            ?? new JsonObject();
        if (!node.TryGetPropertyValue("data", out var data) || data is null)
        {
            node["data"] = new JsonObject();
        }

        return node.ToJsonString(s_resultJsonOptions);
    }

    private static JsonSerializerOptions CreateResultJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = false,
            MaxDepth = 128,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }

    private sealed class DepthScope : IDisposable
    {
        private readonly int _previous;

        public DepthScope(int previous)
        {
            _previous = previous;
        }

        public void Dispose()
        {
            s_depth.Value = _previous;
        }
    }
}
