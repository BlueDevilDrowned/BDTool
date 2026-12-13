using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Orchestration.Workbench;
using ModelContextProtocol.Protocol;

namespace BDTool.Mcp;

internal sealed class McpWorkbenchSubagents(int port, byte[] key, string project, bool includeWorkflowTools)
{
    private static readonly IReadOnlyList<Tool> SubagentTools = DirectLlmAgentRunner.GetSubagentBridgeToolSchemas()
        .Select(t => new Tool { Name = t.Name, Description = t.Description, InputSchema = JsonSerializer.SerializeToElement(t.Schema) }).ToList();
    private static readonly IReadOnlyList<Tool> WorkflowTools = DirectLlmAgentRunner.GetWorkflowToolSchemas()
        .Select(t => new Tool { Name = t.Name, Description = t.Description, InputSchema = JsonSerializer.SerializeToElement(t.Schema) }).ToList();
    private IReadOnlyList<Tool> Tools { get; } = includeWorkflowTools ? [.. SubagentTools, .. WorkflowTools] : SubagentTools;

    internal static McpWorkbenchSubagents? FromEnvironment(string project)
    {
        var file = Environment.GetEnvironmentVariable(WorkbenchSubagentChannel.KeyFileVariable);
        if (string.IsNullOrEmpty(file) || !int.TryParse(Environment.GetEnvironmentVariable(WorkbenchSubagentChannel.PortVariable), out var port)
            || port is <= 0 or > 65535) return null;
        var includeWorkflowTools = string.Equals(
            Environment.GetEnvironmentVariable(WorkbenchSubagentChannel.WorkflowToolsVariable),
            "1",
            StringComparison.Ordinal);
        try
        {
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (input.Length != 32) return null;
            var key = new byte[32];
            input.ReadExactly(key);
            return new(port, key, project, includeWorkflowTools);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    internal ListToolsResult IncludeTools(ListToolsResult catalog) => new() { Tools = [.. catalog.Tools, .. Tools] };
    internal bool Handles(string name) => Tools.Any(t => t.Name == name);

    internal async Task<CallToolResult> InvokeAsync(CallToolRequestParams parameters, CancellationToken token)
    {
        var receipt = new WorkbenchSubagentChannel.Reply(true,
            "{\"status\":\"rejected\",\"error\":\"OpenCode must supply ai.opencode/sessionID in MCP request metadata.\"}");
        var session = parameters.Meta?["ai.opencode/sessionID"] is JsonValue id && id.TryGetValue<string>(out var declared) ? declared : null;
        if (session is not null || parameters.Arguments?.ContainsKey(WorkbenchSubagentChannel.ProofArgument) == true)
        {
            try
            {
                receipt = await WorkbenchSubagentChannel.InvokeAsync(port, key, project, session ?? string.Empty, parameters.Name,
                    JsonSerializer.SerializeToElement(parameters.Arguments), token);
            }
            catch (Exception e) when (e is IOException or SocketException)
            {
                receipt = new(true, "{\"status\":\"rejected\",\"error\":\"Workbench turn channel unavailable.\"}");
            }
        }
        return new CallToolResult { IsError = receipt.IsError, Content = [new TextContentBlock { Text = receipt.Json }] };
    }
}
