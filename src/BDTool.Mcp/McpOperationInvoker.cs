using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Application.Serialization;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using ModelContextProtocol.Protocol;

namespace BDTool.Mcp;

/// <summary>
/// MCP 到 Application 的唯一工具调用边界。参数对象是操作输入本身，
/// 不是带命令或 Provider 类型的外壳；审计来源固定为 mcp。
/// </summary>
internal sealed class McpOperationInvoker
{
    private static readonly JsonSerializerOptions s_inputOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly IApplicationGateway _gateway;
    private readonly string _projectPath;

    public McpOperationInvoker(IApplicationGateway gateway, string projectPath)
    {
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _projectPath = projectPath ?? throw new ArgumentNullException(nameof(projectPath));
    }

    /// <summary>只在工具响应元数据中回传关联 ID；不采用入站元数据或 JSON-RPC 编号。</summary>
    public async ValueTask<CallToolResult> InvokeAsync(
        CallToolRequestParams parameters,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if (string.IsNullOrWhiteSpace(parameters.Name))
        {
            throw new ArgumentException("MCP 工具名不能为空。", nameof(parameters));
        }

        var inputJson = parameters.Arguments is null
            ? "{}"
            : JsonSerializer.Serialize(parameters.Arguments, s_inputOptions);
        var (result, invocationId) = await ExecuteWithActivityAsync(parameters.Name, inputJson, cancellationToken)
            .ConfigureAwait(false);
        var text = OperationResultJsonSerializer.Serialize(result);
        return new CallToolResult
        {
            Content = new List<ContentBlock>
            {
                new TextContentBlock { Text = text }
            },
            StructuredContent = OperationResultJsonSerializer.SerializeToElement(result),
            IsError = result.Status != OperationStatus.Completed,
            // ID 只关联这次调用，不保证 Activity 已落盘。
            Meta = new JsonObject { ["bdtool/invocationId"] = invocationId }
        };
    }

    /// <summary>资源仍只返回原业务结果，不暴露工具调用元数据。</summary>
    public async Task<OperationResult> ExecuteAsync(
        string operationId,
        string inputJson,
        CancellationToken cancellationToken)
    {
        var (result, _) = await ExecuteWithActivityAsync(operationId, inputJson, cancellationToken)
            .ConfigureAwait(false);
        return result;
    }

    /// <summary>每次只分派一次，返回本次传给 Gateway 的同一个 Activity ID。</summary>
    private async Task<(OperationResult Result, string InvocationId)> ExecuteWithActivityAsync(
        string operationId,
        string inputJson,
        CancellationToken cancellationToken)
    {
        var activityId = Guid.NewGuid().ToString("n");
        var request = new OperationRequest
        {
            OperationId = operationId,
            ProjectPath = _projectPath,
            InputJson = string.IsNullOrWhiteSpace(inputJson) ? "{}" : inputJson
        };
        var activity = new ActivityContext
        {
            ActivityId = activityId,
            TraceId = activityId,
            Source = ActivitySources.Mcp,
            Actor = new ActivityActor
            {
                Type = ActorTypes.Ai,
                AgentId = string.Empty,
                SessionId = string.Empty
            }
        };

        var result = await _gateway.ExecuteAsync(request, activity, cancellationToken).ConfigureAwait(false);
        return (result, activityId);
    }
}
