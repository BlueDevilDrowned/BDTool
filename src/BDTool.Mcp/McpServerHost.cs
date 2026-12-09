using System.Text.Json.Nodes;
using BDTool.Composition;
using BDTool.Activity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace BDTool.Mcp;

/// <summary>stdio MCP 宿主：每个进程独立装配受限 Activity 回读表，不发布历史枚举或操作别名。</summary>
internal static class McpServerHost
{
    private const string CandidateKey = "BDTool.SessionActivity.Candidate";

    public static async Task RunAsync(McpCommandLineOptions command, CancellationToken cancellationToken)
    {
        var options = new BDToolCompositionOptions
        {
            ProjectPath = command.ProjectPath,
            CatalogPath = command.CatalogPath,
            EditorProvider = command.EditorProvider
        };
        McpActivityCapture? capture = null;
        var supported = FileActivityStore.SupportsReceiptReadback(command.ProjectPath);
        var runtime = supported ? BDToolComposition.CreateForMcp(options, out capture) : BDToolComposition.Create(options);
        var session = new McpSessionActivities();
        var holderId = string.IsNullOrWhiteSpace(command.HolderId)
            ? Environment.GetEnvironmentVariable("BDTOOL_HOLDER_ID")
            : command.HolderId;
        var invoker = new McpOperationInvoker(
            runtime.Gateway,
            runtime.ProjectPath,
            capture,
            runtime.Catalog,
            command.Profile,
            command.Domains,
            holderId);
        var resources = new McpResources(runtime.Catalog, invoker, session);
        var subagents = McpWorkbenchSubagents.FromEnvironment(runtime.ProjectPath);

        var builder = Host.CreateApplicationBuilder(Array.Empty<string>());
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation { Name = "BDTool", Version = new BDToolCompositionOptions().AppVersion };
                options.ServerInstructions = subagents is null
                    ? "BDTool exposes only catalog operations. Use operation IDs as tool names and pass the catalog input schema directly."
                    : "Use subagent__dispatch/status/wait/cancel for Workbench-managed delegated tasks. Other tools use catalog operation IDs.";
            })
            .WithStdioServerTransport()
            .WithMessageFilters(filters => filters.AddOutgoingFilter(next => async (message, token) =>
            {
                // 凭据只随本次服务端请求上下文流转，线上元数据本身不能构造或认领候选票。
                if (message.JsonRpcMessage is JsonRpcResponse { Result: JsonObject result } &&
                    message.Items.Remove(CandidateKey, out var candidate) && candidate is McpSessionActivities.Candidate ticket &&
                    result["_meta"] is JsonObject meta && meta["bdtool/invocationId"] is JsonValue value &&
                    value.TryGetValue<string>(out var id) && id == ticket.Id)
                {
                    var transport = message.Services?.GetService<ITransport>() as StdioServerTransport;
                    await session.SendAsync(ticket, () => next(message, token), token,
                        () => transport?.IsConnected == true).ConfigureAwait(false);
                }
                else
                {
                    await next(message, token).ConfigureAwait(false);
                }
            }))
            .WithListToolsHandler((_, _) =>
            {
                var catalog = McpToolCatalog.CreateList(runtime.Catalog, command.Profile, command.Domains);
                return ValueTask.FromResult(subagents?.IncludeTools(catalog) ?? catalog);
            })
            .WithCallToolHandler(async (request, token) =>
            {
                var parameters = request.Params ?? throw new ArgumentException("MCP 工具调用缺少参数。");
                if (subagents?.Handles(parameters.Name) == true) return await subagents.InvokeAsync(parameters, token);
                return await invoker.InvokeAsync(parameters, token, candidate => request.Items[CandidateKey] = candidate).ConfigureAwait(false);
            })
            .WithListResourcesHandler((_, _) => ValueTask.FromResult(McpResources.List()))
            // 仅公布 URI 形状，不枚举任何调用编号；两种资源共用原有的受限读取门禁。
            .WithListResourceTemplatesHandler((_, _) => ValueTask.FromResult(new ListResourceTemplatesResult
            {
                ResourceTemplates = !supported ? [] : new List<ResourceTemplate>
                {
                    new()
                    {
                        Name = "BDTool activity receipt",
                        UriTemplate = McpSessionActivities.Prefix + "{invocationId}",
                        Description = "当前 stdio 会话已回包工具调用的受限 Activity 摘要。",
                        MimeType = "application/json"
                    },
                    new()
                    {
                        Name = "BDTool activity attachment declarations",
                        UriTemplate = McpSessionActivities.Prefix + "{invocationId}" + McpSessionActivities.AttachmentsSuffix,
                        Description = "当前 stdio 会话已回包工具调用所记录的附件声明；不读取附件正文。",
                        MimeType = "application/json"
                    }
                }
            }))
            .WithReadResourceHandler((request, token) =>
            {
                var uri = request.Params?.Uri ?? throw new ArgumentException("MCP Resource 请求缺少 URI。");
                return new ValueTask<ReadResourceResult>(resources.ReadAsync(uri, token));
            });

        using var host = builder.Build();
        await host.RunAsync(cancellationToken).ConfigureAwait(false);
    }
}
