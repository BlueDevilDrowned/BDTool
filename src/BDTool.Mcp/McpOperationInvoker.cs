using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Application.Serialization;
using BDTool.Composition;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using ModelContextProtocol.Protocol;

namespace BDTool.Mcp;

/// <summary>
/// MCP 到 Application 的唯一工具调用边界。普通工具可由当前 stdio 会话获得受限回读票，
/// 但业务信封和 Catalog 不增加历史查询字段。
/// </summary>
internal sealed class McpOperationInvoker
{
    private static readonly JsonSerializerOptions s_inputOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly IApplicationGateway _gateway;
    private readonly string _projectPath;
    private readonly McpActivityCapture? _capture;
    private readonly IOperationCatalog? _catalog;

    public McpOperationInvoker(IApplicationGateway gateway, string projectPath,
        McpActivityCapture? capture = null, IOperationCatalog? catalog = null)
    {
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _projectPath = projectPath ?? throw new ArgumentNullException(nameof(projectPath));
        _capture = capture;
        _catalog = catalog;
    }

    /// <summary>只在工具响应元数据中回传服务端关联 ID；双回读候选票仅随服务端请求上下文流转。</summary>
    public async ValueTask<CallToolResult> InvokeAsync(CallToolRequestParams parameters, CancellationToken cancellationToken,
        Action<McpSessionActivities.Candidate>? onCandidate = null)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if (string.IsNullOrWhiteSpace(parameters.Name)) throw new ArgumentException("MCP 工具名不能为空。", nameof(parameters));
        var inputJson = parameters.Arguments is null ? "{}" : JsonSerializer.Serialize(parameters.Arguments, s_inputOptions);
        var invocationId = Guid.NewGuid().ToString("N");
        Task<OperationResult> Dispatch() => ExecuteWithActivityAsync(invocationId, parameters.Name, inputJson, cancellationToken);

        OperationResult result;
        McpActivityCapture.ReceiptReaders? readers = null;
        var descriptor = _catalog?.Find(parameters.Name);
        var canIssueReadback = _capture is not null && onCandidate is not null &&
            parameters.Name is not ("unity.component.remove" or "project.context") &&
            descriptor is not null && descriptor.Id == parameters.Name && McpToolCatalog.IsExposed(descriptor);
        if (canIssueReadback)
            (result, readers) = await _capture!.CaptureAsync(invocationId, parameters.Name, Dispatch).ConfigureAwait(false);
        else
            result = await Dispatch().ConfigureAwait(false);

        var response = new CallToolResult
        {
            Content = new List<ContentBlock> { new TextContentBlock { Text = OperationResultJsonSerializer.Serialize(result) } },
            StructuredContent = OperationResultJsonSerializer.SerializeToElement(result),
            IsError = result.Status != OperationStatus.Completed,
            Meta = new JsonObject { ["bdtool/invocationId"] = invocationId }
        };
        if (readers is not null) onCandidate!(new(invocationId, readers.ReadSummary, readers.ReadAttachments));
        return response;
    }

    /// <summary>固定资源调用仍只返回业务结果，不登记会话读票。</summary>
    public async Task<OperationResult> ExecuteAsync(string operationId, string inputJson, CancellationToken cancellationToken)
    {
        var activityId = Guid.NewGuid().ToString("N");
        return await ExecuteWithActivityAsync(activityId, operationId, inputJson, cancellationToken).ConfigureAwait(false);
    }

    private async Task<OperationResult> ExecuteWithActivityAsync(
        string activityId, string operationId, string inputJson, CancellationToken cancellationToken)
    {
        var descriptor = _catalog?.Find(operationId);
        var request = new OperationRequest
        {
            OperationId = operationId,
            ProjectPath = _projectPath,
            InputJson = string.IsNullOrWhiteSpace(inputJson) ? "{}" : inputJson,
            TimeoutSeconds = descriptor is { TimeoutSeconds: > 0 } ? descriptor.TimeoutSeconds : 60
        };
        var activity = new ActivityContext
        {
            ActivityId = activityId,
            TraceId = activityId,
            Source = ActivitySources.Mcp,
            Actor = new ActivityActor { Type = ActorTypes.Ai, AgentId = string.Empty, SessionId = string.Empty }
        };
        return await _gateway.ExecuteAsync(request, activity, cancellationToken).ConfigureAwait(false);
    }
}
