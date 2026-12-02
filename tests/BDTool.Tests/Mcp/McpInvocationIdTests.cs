using System.Text.Json;
using BDTool.Application.Serialization;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using BDTool.Mcp;
using BDTool.Operations.Catalog;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace BDTool.Tests.Mcp;

/// <summary>在进程内核对工具结果的关联 ID 边界，不启动 MCP 宿主或 Unity。</summary>
public sealed class McpInvocationIdTests
{
    /// <summary>同一工具的两次请求分别分配 ID，且每个请求只分派一次。</summary>
    [Fact]
    public async Task SameToolCalls_UseDistinctGatewayIdsWithoutChangingBusinessEnvelope()
    {
        var result = new OperationResult<string> { Status = OperationStatus.Completed, Data = "sample" };
        var expectedEnvelope = OperationResultJsonSerializer.Serialize(result);
        var gateway = new RecordingGateway(result);
        var invoker = new McpOperationInvoker(gateway, "test-project");
        var parameters = new CallToolRequestParams { Name = "workspace.read" };

        var first = await invoker.InvokeAsync(parameters, CancellationToken.None);
        var second = await invoker.InvokeAsync(parameters, CancellationToken.None);

        Assert.Equal(2, gateway.Calls.Count);
        Assert.All(gateway.Calls, call => Assert.Equal("workspace.read", call.Request.OperationId));
        Assert.NotEqual(AssertInvocationId(first, gateway.Calls[0].Activity),
            AssertInvocationId(second, gateway.Calls[1].Activity));
        AssertBusinessEnvelope(first, expectedEnvelope, isError: false);
        AssertBusinessEnvelope(second, expectedEnvelope, isError: false);
    }

    /// <summary>即使入站元数据放入合法形状的 ID，也不能指定服务端编号或被回显。</summary>
    [Fact]
    public async Task InboundMetadata_CannotSelectOrPopulateResponseMetadata()
    {
        using var frame = JsonDocument.Parse("""
            {"jsonrpc":"2.0","method":"tools/call","id":"11111111111111111111111111111111","params":{
              "name":"workspace.read","arguments":{"relativePath":"Assets/sample.txt"},"_meta":{
                "bdtool/invocationId":"22222222222222222222222222222222","privateCanary":"not-for-response"
              }
            }}
            """);
        // 与宿主边界相同，仅把工具 params 传入 invoker；不在这里模拟 JSON-RPC 分派。
        var parameters = frame.RootElement.GetProperty("params")
            .Deserialize<CallToolRequestParams>(McpJsonUtilities.DefaultOptions)!;
        Assert.Equal("22222222222222222222222222222222", parameters.Meta?["bdtool/invocationId"]?.GetValue<string>());
        var result = new OperationResult { Status = OperationStatus.Completed };
        var expectedEnvelope = OperationResultJsonSerializer.Serialize(result);
        var gateway = new RecordingGateway(result);
        var invoker = new McpOperationInvoker(gateway, "test-project");

        var response = await invoker.InvokeAsync(parameters, CancellationToken.None);

        var (request, activity) = Assert.Single(gateway.Calls);
        var id = AssertInvocationId(response, activity);
        Assert.NotEqual(frame.RootElement.GetProperty("id").GetString(), id);
        Assert.NotEqual("22222222222222222222222222222222", id);
        Assert.Equal("""{"relativePath":"Assets/sample.txt"}""", request.InputJson);
        AssertBusinessEnvelope(response, expectedEnvelope, isError: false);
    }

    /// <summary>收到终态业务错误时同样回传关联 ID，不改变错误信封或 isError。</summary>
    [Theory]
    [InlineData(OperationStatus.Failed, ErrorCodes.NotFound)]
    [InlineData(OperationStatus.Unsupported, ErrorCodes.CapabilityUnsupported)]
    [InlineData(OperationStatus.Cancelled, ErrorCodes.Cancelled)]
    public async Task BusinessErrors_KeepGatewayIdAndOriginalError(OperationStatus status, string code)
    {
        var result = new OperationResult { Status = status, Errors = [new KernelError { Code = code }] };
        var expectedEnvelope = OperationResultJsonSerializer.Serialize(result);
        var gateway = new RecordingGateway(result);
        var invoker = new McpOperationInvoker(gateway, "test-project");

        var response = await invoker.InvokeAsync(new CallToolRequestParams { Name = "workspace.read" },
            CancellationToken.None);

        AssertInvocationId(response, Assert.Single(gateway.Calls).Activity);
        AssertBusinessEnvelope(response, expectedEnvelope, isError: true);
    }

    /// <summary>进入工具业务分派前的守卫仍然抛出异常，不构造带 ID 的业务结果。</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t")]
    public async Task MissingParamsOrBlankToolName_RejectsBeforeGateway(string? name)
    {
        var gateway = new RecordingGateway(new OperationResult());
        var invoker = new McpOperationInvoker(gateway, "test-project");
        Func<Task> invoke = async () => await invoker.InvokeAsync(
            name is null ? null! : new CallToolRequestParams { Name = name }, CancellationToken.None);

        if (name is null)
            await Assert.ThrowsAsync<ArgumentNullException>("parameters", invoke);
        else
            await Assert.ThrowsAsync<ArgumentException>("parameters", invoke);
        Assert.Empty(gateway.Calls);
    }

    /// <summary>资源可以继续使用 Gateway 审计，但不会变成工具响应或增加业务字段。</summary>
    [Fact]
    public async Task ProjectContextResource_KeepsOriginalResponse()
    {
        var result = new OperationResult<string> { Status = OperationStatus.Completed, Data = "context" };
        var gateway = new RecordingGateway(result);
        var resources = new McpResources(new OperationCatalog(1, []), new McpOperationInvoker(gateway, "test-project"));

        var response = await resources.ReadAsync(McpResources.ProjectContextUri, CancellationToken.None);

        Assert.Equal("project.context", Assert.Single(gateway.Calls).Request.OperationId);
        var content = Assert.IsType<TextResourceContents>(Assert.Single(response.Contents));
        Assert.Equal(OperationResultJsonSerializer.Serialize(result), content.Text);
        Assert.False(JsonSerializer.SerializeToElement(response, McpJsonUtilities.DefaultOptions).TryGetProperty("_meta", out _));
    }

    /// <summary>使用固定 SDK 的序列化选项检查实际 JSON 字段名及唯一元数据键。</summary>
    private static string AssertInvocationId(CallToolResult response, ActivityContext activity)
    {
        var wire = JsonSerializer.SerializeToElement(response, McpJsonUtilities.DefaultOptions);
        Assert.True(wire.TryGetProperty("_meta", out var meta), "工具响应缺少 _meta。");
        var entry = Assert.Single(meta.EnumerateObject());
        Assert.Equal("bdtool/invocationId", entry.Name);
        var id = Assert.IsType<string>(entry.Value.GetString());
        Assert.True(Guid.TryParseExact(id, "N", out var parsed));
        Assert.Equal(parsed.ToString("N"), id);
        Assert.Equal(activity.ActivityId, id);
        Assert.Equal(activity.TraceId, id);
        Assert.Equal(ActivitySources.Mcp, activity.Source);
        return id;
    }

    /// <summary>两份业务结果仍由原序列化器生成，关联 ID 不能混入其中。</summary>
    private static void AssertBusinessEnvelope(CallToolResult response, string expectedEnvelope, bool isError)
    {
        Assert.Equal(isError, response.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(response.Content));
        Assert.Equal(expectedEnvelope, text.Text);
        var structured = Assert.IsType<JsonElement>(response.StructuredContent);
        using var expected = JsonDocument.Parse(expectedEnvelope);
        Assert.True(JsonElement.DeepEquals(expected.RootElement, structured));
    }

    /// <summary>捕获分派次数和实际收到的 ActivityContext，不读取项目或写入审计。</summary>
    private sealed class RecordingGateway(OperationResult result) : IApplicationGateway
    {
        public List<(OperationRequest Request, ActivityContext Activity)> Calls { get; } = [];

        /// <inheritdoc />
        public Task<ApplicationSnapshot> GetSnapshotAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        /// <inheritdoc />
        public Task<OperationResult> ExecuteAsync(OperationRequest request, ActivityContext activity,
            CancellationToken cancellationToken)
        {
            Calls.Add((request, activity));
            return Task.FromResult(result);
        }
    }
}
