using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Core;
using BDTool.Orchestration.Workbench;
using BDTool.Orchestration.Workflow;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace BDTool.Mcp;

internal sealed class McpWorkbenchSubagents(
    int port,
    byte[] key,
    string project,
    bool includeWorkflowTools,
    bool offlineWorkflowOnly = false,
    bool includeSubagentTools = true,
    string? workbenchStorageRoot = null)
{
    private const string OfflineChannelState = "offline_disk_fallback";
    internal const string SubagentToolsVariable = "BDTOOL_SUBAGENT_TOOLS";

    private static readonly IReadOnlyList<Tool> SubagentTools = DirectLlmAgentRunner.GetSubagentBridgeToolSchemas()
        .Select(t => new Tool { Name = t.Name, Description = t.Description, InputSchema = JsonSerializer.SerializeToElement(t.Schema) }).ToList();
    private static readonly IReadOnlyList<Tool> WorkflowTools = DirectLlmAgentRunner.GetWorkflowToolSchemas()
        .Select(t => new Tool { Name = t.Name, Description = t.Description, InputSchema = JsonSerializer.SerializeToElement(t.Schema) }).ToList();

    internal bool HasSubagentTools { get; } = !offlineWorkflowOnly && includeSubagentTools;
    internal bool HasWorkflowTools { get; } = offlineWorkflowOnly || includeWorkflowTools;

    private IReadOnlyList<Tool> Tools { get; } = BuildTools(
        includeSubagentTools: !offlineWorkflowOnly && includeSubagentTools,
        includeWorkflowTools: offlineWorkflowOnly || includeWorkflowTools);

    private static IReadOnlyList<Tool> BuildTools(bool includeSubagentTools, bool includeWorkflowTools) =>
        (includeSubagentTools, includeWorkflowTools) switch
        {
            (true, true) => [.. SubagentTools, .. WorkflowTools],
            (true, false) => SubagentTools,
            (false, true) => WorkflowTools,
            _ => []
        };

    internal static McpWorkbenchSubagents? FromEnvironment(string? projectPath, string? workbenchStorageRoot = null)
    {
        if (string.IsNullOrWhiteSpace(projectPath))
        {
            return null;
        }

        var includeWorkflowTools = string.Equals(
            Environment.GetEnvironmentVariable(WorkbenchSubagentChannel.WorkflowToolsVariable),
            "1",
            StringComparison.Ordinal);
        var includeSubagentTools = !string.Equals(
            Environment.GetEnvironmentVariable(SubagentToolsVariable),
            "0",
            StringComparison.Ordinal);

        var file = Environment.GetEnvironmentVariable(WorkbenchSubagentChannel.KeyFileVariable);
        if (!string.IsNullOrEmpty(file)
            && int.TryParse(Environment.GetEnvironmentVariable(WorkbenchSubagentChannel.PortVariable), out var port)
            && port is > 0 and <= 65535)
        {
            try
            {
                using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (input.Length == 32)
                {
                    var key = new byte[32];
                    input.ReadExactly(key);
                    if (includeSubagentTools || includeWorkflowTools)
                    {
                        return new(
                            port,
                            key,
                            projectPath,
                            includeWorkflowTools,
                            offlineWorkflowOnly: false,
                            includeSubagentTools: includeSubagentTools,
                            workbenchStorageRoot: workbenchStorageRoot);
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }

        if (includeWorkflowTools || FileWorkflowStore.HasAnyWorkflowRunsForProject(projectPath, workbenchStorageRoot))
        {
            return new(
                0,
                [],
                projectPath,
                includeWorkflowTools: true,
                offlineWorkflowOnly: true,
                includeSubagentTools: false,
                workbenchStorageRoot: workbenchStorageRoot);
        }

        return null;
    }

    internal ListToolsResult IncludeTools(ListToolsResult catalog) => new() { Tools = [.. catalog.Tools, .. Tools] };
    internal bool Handles(string name) => Tools.Any(t => t.Name == name);

    internal async Task<CallToolResult> InvokeAsync(
        CallToolRequestParams parameters,
        CancellationToken token,
        Func<ProgressToken, ProgressNotificationValue, CancellationToken, Task>? onProgress = null)
    {
        if (offlineWorkflowOnly)
        {
            var offlineReply = await HandleOfflineWorkflowFallbackAsync(parameters.Name, parameters.Arguments, token)
                .ConfigureAwait(false);
            return new CallToolResult { IsError = offlineReply.IsError, Content = [new TextContentBlock { Text = offlineReply.Json }] };
        }

        var receipt = new WorkbenchSubagentChannel.Reply(true,
            "{\"status\":\"rejected\",\"error\":\"OpenCode must supply ai.opencode/sessionID in MCP request metadata.\"}");
        var session = parameters.Meta?["ai.opencode/sessionID"] is JsonValue id && id.TryGetValue<string>(out var declared) ? declared : null;
        var canAttemptChannel = session is not null
            || parameters.Arguments?.ContainsKey(WorkbenchSubagentChannel.ProofArgument) == true
            || IsReadOnlyWorkflowTool(parameters.Name);

        if (canAttemptChannel)
        {
            var progressToken = McpOperationInvoker.ResolveProgressToken(parameters);
            using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task? heartbeatTask = null;
            if (progressToken is { } activeToken && onProgress is not null)
            {
                heartbeatTask = McpOperationInvoker.RunProgressHeartbeatAsync(
                    activeToken,
                    parameters.Name,
                    McpOperationInvoker.DefaultProgressHeartbeatInterval,
                    onProgress,
                    heartbeatCts.Token);
            }

            try
            {
                receipt = await WorkbenchSubagentChannel.InvokeAsync(port, key, project, session ?? string.Empty, parameters.Name,
                    JsonSerializer.SerializeToElement(parameters.Arguments), token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or SocketException)
            {
                if (DirectLlmAgentRunner.IsWorkflowTool(parameters.Name))
                {
                    receipt = await HandleOfflineWorkflowFallbackAsync(parameters.Name, parameters.Arguments, token)
                        .ConfigureAwait(false);
                }
                else
                {
                    receipt = new(true, "{\"status\":\"rejected\",\"error\":\"Workbench turn channel unavailable.\"}");
                }
            }
            finally
            {
                if (heartbeatTask is not null)
                {
                    try
                    {
                        await heartbeatCts.CancelAsync().ConfigureAwait(false);
                        await heartbeatTask.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
            }
        }

        return new CallToolResult { IsError = receipt.IsError, Content = [new TextContentBlock { Text = receipt.Json }] };
    }

    private static bool IsReadOnlyWorkflowTool(string name) =>
        name is DirectLlmAgentRunner.WorkflowCatalogToolName
            or DirectLlmAgentRunner.WorkflowListToolName
            or DirectLlmAgentRunner.WorkflowStatusToolName;

    private async Task<WorkbenchSubagentChannel.Reply> HandleOfflineWorkflowFallbackAsync(
        string toolName,
        IDictionary<string, JsonElement>? arguments,
        CancellationToken cancellationToken)
    {
        switch (toolName)
        {
            case DirectLlmAgentRunner.WorkflowCatalogToolName:
                return new(false, JsonSerializer.Serialize(new
                {
                    status = "completed",
                    channelState = OfflineChannelState,
                    workflows = WorkflowCatalog.ListAll()
                }, WorkbenchJson.Options));

            case DirectLlmAgentRunner.WorkflowListToolName:
            {
                var seatId = TryGetStringArg(arguments, "seatId");
                var compact = TryGetBoolArg(arguments, "compact", defaultValue: true);
                var runs = await LoadProjectRunsFromDiskAsync(seatId, cancellationToken).ConfigureAwait(false);
                var guidance = BuildOfflineGuidance(runs);
                return new(false, JsonSerializer.Serialize(new
                {
                    status = "completed",
                    channelState = OfflineChannelState,
                    compact,
                    runs = compact ? (object)runs.Select(WorkflowCompactProjector.ProjectRun).ToList() : runs,
                    recoveryGuidance = guidance
                }, WorkbenchJson.Options));
            }

            case DirectLlmAgentRunner.WorkflowStatusToolName:
            {
                var runId = TryGetStringArg(arguments, "runId");
                if (string.IsNullOrWhiteSpace(runId))
                {
                    return new(true, JsonSerializer.Serialize(new
                    {
                        status = "failed",
                        channelState = OfflineChannelState,
                        error = "runId 不能为空"
                    }, WorkbenchJson.Options));
                }

                var compact = TryGetBoolArg(arguments, "compact", defaultValue: true);
                var run = await LoadProjectRunFromDiskAsync(runId, cancellationToken).ConfigureAwait(false);
                if (run is null)
                {
                    return new(true, JsonSerializer.Serialize(new
                    {
                        status = "not_found",
                        channelState = OfflineChannelState,
                        error = $"未在本地工作流状态目录找到运行实例：{runId}"
                    }, WorkbenchJson.Options));
                }

                return new(false, JsonSerializer.Serialize(new
                {
                    status = "completed",
                    channelState = OfflineChannelState,
                    compact,
                    run = compact ? (object)WorkflowCompactProjector.ProjectRun(run) : run,
                    recoveryGuidance = BuildOfflineGuidance([run])
                }, WorkbenchJson.Options));
            }

            default:
                return new(true, JsonSerializer.Serialize(new
                {
                    status = "unavailable",
                    channelState = OfflineChannelState,
                    error = "Workbench turn channel unavailable.",
                    recoveryGuidance = "工作台回环通道已断开，只读工具 workflow__catalog / workflow__list / workflow__status 可从项目 .bdtool/state/workflows/ 读取离线状态；如需启动、等待、重试或取消工作流，请重新建立工作台会话后继续。"
                }, WorkbenchJson.Options));
        }
    }

    private async Task<IReadOnlyList<WorkflowRun>> LoadProjectRunsFromDiskAsync(string? seatId, CancellationToken cancellationToken)
    {
        var merged = new Dictionary<string, WorkflowRun>(StringComparer.Ordinal);
        var projectDir = FileWorkflowStore.GetProjectWorkflowsDirectory(project);
        foreach (var run in await FileWorkflowStore.ListFromDirectoryAsync(projectDir, workspaceId: null, seatId: seatId, cancellationToken).ConfigureAwait(false))
        {
            merged[run.RunId] = run;
        }

        var resolvedStorageRoot = BDToolDataPaths.ResolveWorkbenchDirectory(workbenchStorageRoot);
        if (!string.IsNullOrWhiteSpace(resolvedStorageRoot))
        {
            var normalizedProject = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var storageWorkflowsDir = Path.Combine(Path.GetFullPath(resolvedStorageRoot), "workflows");
            if (!string.Equals(
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(storageWorkflowsDir)),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectDir)),
                    comparison))
            {
                foreach (var run in await FileWorkflowStore.ListFromDirectoryAsync(storageWorkflowsDir, workspaceId: null, seatId: seatId, cancellationToken).ConfigureAwait(false))
                {
                    var runProject = string.IsNullOrWhiteSpace(run.ProjectPath)
                        ? string.Empty
                        : Path.TrimEndingDirectorySeparator(Path.GetFullPath(run.ProjectPath));
                    if (!string.Equals(runProject, normalizedProject, comparison))
                    {
                        continue;
                    }

                    if (!merged.TryGetValue(run.RunId, out var existing)
                        || run.UpdatedAtUtc > existing.UpdatedAtUtc
                        || (run.UpdatedAtUtc == existing.UpdatedAtUtc && run.CreatedAtUtc > existing.CreatedAtUtc))
                    {
                        merged[run.RunId] = run;
                    }
                }
            }
        }

        return merged.Values
            .OrderByDescending(r => r.UpdatedAtUtc)
            .ThenByDescending(r => r.CreatedAtUtc)
            .ToList();
    }

    private async Task<WorkflowRun?> LoadProjectRunFromDiskAsync(string runId, CancellationToken cancellationToken)
    {
        var runs = await LoadProjectRunsFromDiskAsync(seatId: null, cancellationToken).ConfigureAwait(false);
        return runs.FirstOrDefault(r => string.Equals(r.RunId, runId.Trim(), StringComparison.Ordinal));
    }

    private static string BuildOfflineGuidance(IReadOnlyList<WorkflowRun> runs)
    {
        var hasResumable = runs.Any(r => r.Status is WorkflowRunStatuses.PausedForHuman or WorkflowRunStatuses.Running);
        return hasResumable
            ? "当前为离线磁盘只读回退视图（.bdtool/state/workflows/）。存在处于 PausedForHuman 或中断 Running 状态的工作流，工作台恢复连接后可自动收敛为可续接状态并调用 workflow__retry 或审批继续。"
            : "当前为离线磁盘只读回退视图（.bdtool/state/workflows/）。只读查询正常，变更操作需在工作台会话连接后执行。";
    }

    private static string? TryGetStringArg(IDictionary<string, JsonElement>? arguments, string key)
    {
        if (arguments is null || !arguments.TryGetValue(key, out var val) || val.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var str = val.GetString();
        return string.IsNullOrWhiteSpace(str) ? null : str.Trim();
    }

    private static bool TryGetBoolArg(IDictionary<string, JsonElement>? arguments, string key, bool defaultValue)
    {
        if (arguments is null || !arguments.TryGetValue(key, out var val))
        {
            return defaultValue;
        }

        return val.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => defaultValue
        };
    }
}
