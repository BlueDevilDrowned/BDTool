using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Capabilities;

/// <summary>把能力描述投影为列表摘要，避免 list 默认返回全部证据和限制。</summary>
internal static class CapabilityViewMapper
{
    public static CapabilitySummary ToSummary(CapabilityDescriptor descriptor) => new()
    {
        Id = descriptor.Id,
        DisplayName = descriptor.DisplayName,
        Domain = descriptor.Domain,
        Task = descriptor.Task,
        Effect = descriptor.Effect,
        Risk = descriptor.Risk,
        Status = descriptor.Status
    };
}

/// <summary>
/// capabilities.list：只读查询当前注册表。可按 domain、task、providerId 和 status 筛选。
/// </summary>
public sealed class CapabilitiesListHandler : IOperationHandler
{
    public const string StableOperationId = "capabilities.list";

    private readonly ICapabilityRegistry _registry;

    public CapabilitiesListHandler(ICapabilityRegistry registry)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
    }

    public string OperationId => StableOperationId;

    public Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            using var input = OperationInputParser.ParseObject(
                request.InputJson,
                "domain",
                "task",
                "providerId",
                "status",
                "compact",
                "includePlanned");
            var query = new CapabilityQuery
            {
                Domain = OperationInputParser.GetString(input.RootElement, "domain") ?? string.Empty,
                Task = OperationInputParser.GetString(input.RootElement, "task") ?? string.Empty,
                ProviderId = OperationInputParser.GetString(input.RootElement, "providerId") ?? string.Empty,
                Status = OperationInputParser.GetString(input.RootElement, "status") ?? string.Empty
            };
            var compact = OperationInputParser.GetBoolean(input.RootElement, "compact", false);
            var includePlanned = OperationInputParser.GetBoolean(input.RootElement, "includePlanned", !compact);

            if (!string.IsNullOrWhiteSpace(query.Status)
                && !CapabilityStatuses.IsKnown(query.Status))
            {
                return Task.FromResult<OperationResult>(OperationResults.Failure<CapabilityListData>(
                    ErrorCodes.InvalidArgument,
                    "input",
                    "字段 status 不是受支持的能力状态。"));
            }

            var data = new CapabilityListData();
            foreach (var descriptor in _registry.List(query))
            {
                if (!includePlanned
                    && string.IsNullOrWhiteSpace(query.Status)
                    && string.Equals(descriptor.Status, CapabilityStatuses.Planned, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var summary = CapabilityViewMapper.ToSummary(descriptor);
                if (compact)
                {
                    summary.DisplayName = string.Empty;
                    summary.Task = string.Empty;
                }
                data.Capabilities.Add(summary);
            }

            return Task.FromResult<OperationResult>(new OperationResult<CapabilityListData>
            {
                Status = OperationStatus.Completed,
                Data = data
            });
        }
        catch (OperationInputException exception)
        {
            return Task.FromResult<OperationResult>(OperationResults.Failure<CapabilityListData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message));
        }
    }
}

/// <summary>capabilities.describe：返回一个能力的完整公共描述和 Provider 绑定证据。</summary>
public sealed class CapabilitiesDescribeHandler : IOperationHandler
{
    public const string StableOperationId = "capabilities.describe";

    private readonly ICapabilityRegistry _registry;

    public CapabilitiesDescribeHandler(ICapabilityRegistry registry)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
    }

    public string OperationId => StableOperationId;

    public Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        string capabilityId;
        try
        {
            using var input = OperationInputParser.ParseObject(request.InputJson, "capabilityId");
            capabilityId = OperationInputParser.RequireString(input.RootElement, "capabilityId");
        }
        catch (OperationInputException exception)
        {
            return Task.FromResult<OperationResult>(OperationResults.Failure<CapabilityDescribeData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message));
        }

        var descriptor = _registry.Describe(capabilityId);
        if (descriptor is null)
        {
            return Task.FromResult<OperationResult>(OperationResults.Failure<CapabilityDescribeData>(
                ErrorCodes.NotFound,
                "capability",
                "能力注册表中不存在：" + capabilityId + "。",
                details: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["capabilityId"] = capabilityId
                }));
        }

        return Task.FromResult<OperationResult>(new OperationResult<CapabilityDescribeData>
        {
            Status = OperationStatus.Completed,
            Data = new CapabilityDescribeData { Capability = descriptor }
        });
    }
}
