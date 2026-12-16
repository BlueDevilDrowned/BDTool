using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Activity;
using BDTool.Composition;
using BDTool.Contracts.Providers;
using BDTool.Core.Settings;
using BDTool.Core.Unity;
using BDTool.Core.Workspace;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace BDTool.Mcp;

/// <summary>MCP initialize 阶段发布的实例指纹。</summary>
internal sealed record McpInstanceFingerprint(
    string ProjectPath,
    string EditorProvider,
    string AppVersion,
    string? UnityVersion,
    int? EditorPid);

/// <summary>供进程内测试注入运行时、实例指纹与心跳间隔的可选参数。</summary>
internal sealed class McpServerHostTestOptions
{
    public BDToolRuntime? Runtime { get; init; }
    public McpInstanceFingerprint? InstanceFingerprint { get; init; }
    public TimeSpan? ProgressHeartbeatInterval { get; init; }
    public string? PersonalServerInstructionsOverride { get; init; }
    public string? ReplyLanguageOverride { get; init; }
    public string? WorkbenchStorageRoot { get; init; }
    public bool? SupportsReceiptReadback { get; init; }
}

/// <summary>stdio MCP 宿主：每个进程独立装配受限 Activity 回读表，不发布历史枚举或操作别名。</summary>
internal static class McpServerHost
{
    private const string CandidateKey = "BDTool.SessionActivity.Candidate";

    public static async Task RunAsync(McpCommandLineOptions command, CancellationToken cancellationToken)
    {
        var compositionOptions = new BDToolCompositionOptions
        {
            ProjectPath = command.ProjectPath,
            CatalogPath = command.CatalogPath,
            EditorProvider = command.EditorProvider
        };
        McpActivityCapture? capture = null;
        var supported = FileActivityStore.SupportsReceiptReadback(command.ProjectPath);
        var runtime = supported
            ? BDToolComposition.CreateForMcp(compositionOptions, out capture)
            : BDToolComposition.Create(compositionOptions);
        var session = new McpSessionActivities();
        var holderId = ResolveHolderId(command);
        var invoker = CreateInvoker(command, runtime, capture, holderId, testOptions: null);
        var resources = new McpResources(runtime.Catalog, invoker, session);
        var subagents = ShouldDisableWorkbenchTools(command)
            ? null
            : McpWorkbenchSubagents.FromEnvironment(runtime.ProjectPath);
        using var hostDispatchScope = PushHostDispatchCapabilitiesIfEnabled(subagents);
        var fingerprint = await ProbeInstanceFingerprintAsync(
                runtime,
                command.EditorProvider,
                compositionOptions.AppVersion,
                instanceOverride: null,
                cancellationToken)
            .ConfigureAwait(false);
        var instanceMeta = BuildInstanceMetaNode(fingerprint);
        var serverInstructions = BuildServerInstructions(
            runtime.ProjectPath,
            subagents?.HasSubagentTools ?? false,
            subagents?.HasWorkflowTools ?? false,
            command.ToolSearch,
            workbenchStorageRoot: null,
            personalInstructionsOverride: null);

        var builder = Host.CreateApplicationBuilder(Array.Empty<string>());
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
        var mcpBuilder = builder.Services
            .AddMcpServer(options => ConfigureServerOptionsCore(
                options,
                compositionOptions.AppVersion,
                serverInstructions,
                instanceMeta))
            .WithStdioServerTransport();

        ConfigureHandlersAndFilters(
            mcpBuilder,
            command,
            runtime,
            invoker,
            resources,
            session,
            subagents,
            supported,
            instanceMeta);

        using var host = builder.Build();
        await host.RunAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static async Task RunWithTransportAsync(
        McpCommandLineOptions command,
        ITransport transport,
        McpServerHostTestOptions? testOptions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(transport);

        var compositionOptions = new BDToolCompositionOptions
        {
            ProjectPath = command.ProjectPath,
            CatalogPath = command.CatalogPath,
            EditorProvider = command.EditorProvider
        };
        McpActivityCapture? capture = null;
        var supported = testOptions?.SupportsReceiptReadback
            ?? FileActivityStore.SupportsReceiptReadback(command.ProjectPath);
        var runtime = testOptions?.Runtime
            ?? (supported
                ? BDToolComposition.CreateForMcp(compositionOptions, out capture)
                : BDToolComposition.Create(compositionOptions));
        var session = new McpSessionActivities();
        var holderId = ResolveHolderId(command);
        var invoker = CreateInvoker(command, runtime, capture, holderId, testOptions);
        var resources = new McpResources(runtime.Catalog, invoker, session);
        var subagents = ShouldDisableWorkbenchTools(command)
            ? null
            : McpWorkbenchSubagents.FromEnvironment(runtime.ProjectPath, testOptions?.WorkbenchStorageRoot);
        using var hostDispatchScope = PushHostDispatchCapabilitiesIfEnabled(subagents);
        var fingerprint = await ProbeInstanceFingerprintAsync(
                runtime,
                command.EditorProvider,
                compositionOptions.AppVersion,
                testOptions?.InstanceFingerprint,
                cancellationToken)
            .ConfigureAwait(false);
        var instanceMeta = BuildInstanceMetaNode(fingerprint);
        var serverInstructions = BuildServerInstructions(
            runtime.ProjectPath,
            subagents?.HasSubagentTools ?? false,
            subagents?.HasWorkflowTools ?? false,
            command.ToolSearch,
            testOptions?.WorkbenchStorageRoot,
            testOptions?.PersonalServerInstructionsOverride,
            testOptions?.ReplyLanguageOverride);

        var serverOptions = new McpServerOptions();
        ConfigureServerOptionsCore(
            serverOptions,
            compositionOptions.AppVersion,
            serverInstructions,
            instanceMeta);
        ConfigureDirectHandlersAndFilters(
            serverOptions,
            command,
            runtime,
            invoker,
            resources,
            session,
            subagents,
            supported,
            instanceMeta);

        await using var server = McpServer.Create(transport, serverOptions);
        await server.RunAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<McpInstanceFingerprint> ProbeInstanceFingerprintAsync(
        BDToolRuntime runtime,
        string editorProvider,
        string appVersion,
        McpInstanceFingerprint? instanceOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (instanceOverride is not null)
        {
            return instanceOverride;
        }

        var projectPath = runtime.ProjectPath;
        var effectiveProvider = string.IsNullOrWhiteSpace(editorProvider)
            ? "auto"
            : editorProvider.Trim().ToLowerInvariant();
        string? unityVersion = null;
        int? editorPid = null;

        try
        {
            var snapshot = await runtime.Gateway.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            if (snapshot is not null)
            {
                if (string.Equals(effectiveProvider, "auto", StringComparison.OrdinalIgnoreCase))
                {
                    var activeEditor = snapshot.Providers.FirstOrDefault(p =>
                        !string.Equals(p.Kind, ProviderKinds.Workspace, StringComparison.OrdinalIgnoreCase));
                    if (activeEditor is not null && !string.IsNullOrWhiteSpace(activeEditor.Id))
                    {
                        effectiveProvider = activeEditor.Id;
                    }
                }

                if (snapshot.Editor is { } editorStatus
                    && (string.IsNullOrWhiteSpace(editorStatus.ProjectPath)
                        || PathsEqual(projectPath, editorStatus.ProjectPath)))
                {
                    if (!string.IsNullOrWhiteSpace(editorStatus.UnityVersion))
                    {
                        unityVersion = editorStatus.UnityVersion.Trim();
                    }

                    if (editorStatus.ProcessId is > 0)
                    {
                        editorPid = editorStatus.ProcessId;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Gateway 快照不支持或尚未初始化时继续降级探测本地工程信息。
        }

        if (string.IsNullOrWhiteSpace(unityVersion) && !string.IsNullOrWhiteSpace(projectPath))
        {
            var detectedVersion = UnityEnvironmentService.ReadProjectUnityVersion(projectPath);
            if (!string.IsNullOrWhiteSpace(detectedVersion))
            {
                unityVersion = detectedVersion;
            }
        }

        if (editorPid is null && !string.IsNullOrWhiteSpace(projectPath))
        {
            try
            {
                Contracts.Unity.RunningUnityEditorInfo? matchedEditor = null;
                if (runtime.UnityEnvironment is not null && runtime.UnityEnvironment is not UnityEnvironmentService)
                {
                    var discoverResult = await runtime.UnityEnvironment
                        .DiscoverAsync(projectPath, includeHubProjects: false, cancellationToken)
                        .ConfigureAwait(false);
                    matchedEditor = discoverResult.Data?.RunningEditors?
                        .FirstOrDefault(r => PathsEqual(projectPath, r.ProjectPath));
                }
                else
                {
                    matchedEditor = UnityEnvironmentService.FindRunningEditorForProject(projectPath, cancellationToken);
                }

                if (matchedEditor is not null)
                {
                    if (matchedEditor.ProcessId > 0)
                    {
                        editorPid = matchedEditor.ProcessId;
                    }

                    if (string.IsNullOrWhiteSpace(unityVersion)
                        && !string.IsNullOrWhiteSpace(matchedEditor.UnityVersion))
                    {
                        unityVersion = matchedEditor.UnityVersion;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
            }
        }

        return new McpInstanceFingerprint(
            projectPath,
            effectiveProvider,
            appVersion,
            unityVersion,
            editorPid);
    }

    internal static JsonObject BuildInstanceMetaNode(McpInstanceFingerprint fingerprint) => new()
    {
        ["projectPath"] = fingerprint.ProjectPath,
        ["editorProvider"] = fingerprint.EditorProvider,
        ["appVersion"] = fingerprint.AppVersion,
        ["unityVersion"] = fingerprint.UnityVersion is null ? null : JsonValue.Create(fingerprint.UnityVersion),
        ["editorPid"] = fingerprint.EditorPid is null ? null : JsonValue.Create(fingerprint.EditorPid.Value)
    };

    private static bool ShouldDisableWorkbenchTools(McpCommandLineOptions command) =>
        command.DisableWorkbenchTools
        || McpCommandLine.IsTruthyFlagValue(Environment.GetEnvironmentVariable(McpCommandLine.DisableWorkbenchToolsEnvVar));

    private static IDisposable? PushHostDispatchCapabilitiesIfEnabled(McpWorkbenchSubagents? subagents)
    {
        if (subagents is { HasSubagentTools: true }
            && !string.Equals(Environment.GetEnvironmentVariable("BDTOOL_HOST_SUBAGENTS"), "0", StringComparison.Ordinal))
        {
            return FormationWorkspaceScopeGuard.PushHostDispatchCapabilities(
                canDispatchDirectly: true,
                canBindFormationTasks: true,
                canAutoSchedule: false);
        }

        return null;
    }

    internal static string BuildServerInstructions(
        string projectPath,
        bool hasSubagents,
        string? workbenchStorageRoot,
        bool toolSearch = false,
        string? personalInstructionsOverride = null,
        string? replyLanguageOverride = null) =>
        BuildServerInstructions(
            projectPath,
            hasSubagentTools: hasSubagents,
            hasWorkflowTools: hasSubagents,
            toolSearch: toolSearch,
            workbenchStorageRoot: workbenchStorageRoot,
            personalInstructionsOverride: personalInstructionsOverride,
            replyLanguageOverride: replyLanguageOverride);

    internal static string BuildServerInstructions(
        string projectPath,
        bool hasSubagentTools,
        bool hasWorkflowTools,
        bool toolSearch = false,
        string? workbenchStorageRoot = null,
        string? personalInstructionsOverride = null,
        string? replyLanguageOverride = null)
    {
        string baseInstructions;
        if (hasSubagentTools && hasWorkflowTools)
        {
            baseInstructions = "Use subagent__dispatch/status/wait/cancel for Workbench-managed delegated tasks and workflow__catalog/list/status/start/wait/retry/cancel for durable workflows. Other tools use catalog operation IDs.";
        }
        else if (hasSubagentTools)
        {
            baseInstructions = "Use subagent__dispatch/status/wait/cancel for Workbench-managed delegated tasks. Other tools use catalog operation IDs.";
        }
        else if (hasWorkflowTools)
        {
            baseInstructions = toolSearch
                ? "BDTool tool-search mode is active. Use workflow__catalog/list/status to inspect project workflows (and workflow__start/wait/retry/cancel when a live Workbench turn channel is active), operations.find and operations.describe to discover catalog operations, operations.invoke or operations.batch to execute them, and project.context to inspect project state."
                : "Use workflow__catalog/list/status to inspect project workflows (and workflow__start/wait/retry/cancel when a live Workbench turn channel is active). Other tools use catalog operation IDs.";
        }
        else if (toolSearch)
        {
            baseInstructions = "BDTool tool-search mode is active. Use operations.find and operations.describe to discover catalog operations, operations.invoke or operations.batch to execute them, and project.context to inspect project state.";
        }
        else
        {
            baseInstructions = "BDTool exposes only catalog operations. Use operation IDs as tool names and pass the catalog input schema directly.";
        }

        var team = FileServerInstructionsStore.TryReadTeamInstructions(projectPath);
        var personal = personalInstructionsOverride is not null
            ? (string.IsNullOrWhiteSpace(personalInstructionsOverride) ? null : personalInstructionsOverride.Trim())
            : FileServerInstructionsStore.TryReadPersonalInstructions(workbenchStorageRoot);
        var custom = FileServerInstructionsStore.Merge(team, personal);

        var effectiveReplyLanguage = !string.IsNullOrWhiteSpace(replyLanguageOverride)
            ? replyLanguageOverride
            : (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BDTOOL_REPLY_LANGUAGE"))
                ? Environment.GetEnvironmentVariable("BDTOOL_REPLY_LANGUAGE")
                : FileServerInstructionsStore.TryReadPersonalReplyLanguage(workbenchStorageRoot));
        var languageDirective = ReplyLanguagePolicy.BuildDirective(effectiveReplyLanguage);

        var sections = new List<string>(3) { baseInstructions };
        if (!string.IsNullOrWhiteSpace(custom))
        {
            sections.Add(custom);
        }

        if (!string.IsNullOrWhiteSpace(languageDirective))
        {
            sections.Add(languageDirective);
        }

        return string.Join("\n\n", sections);
    }

    private static string ResolveHolderId(McpCommandLineOptions command) =>
        string.IsNullOrWhiteSpace(command.HolderId)
            ? Environment.GetEnvironmentVariable("BDTOOL_HOLDER_ID") ?? string.Empty
            : command.HolderId;

    private static McpOperationInvoker CreateInvoker(
        McpCommandLineOptions command,
        BDToolRuntime runtime,
        McpActivityCapture? capture,
        string holderId,
        McpServerHostTestOptions? testOptions) =>
        new(
            runtime.Gateway,
            runtime.ProjectPath,
            capture,
            runtime.Catalog,
            command.Profile,
            command.Domains,
            holderId,
            command.ToolSearch,
            command.DumpMedia,
            testOptions?.ProgressHeartbeatInterval);

    private static void ConfigureServerOptionsCore(
        McpServerOptions options,
        string appVersion,
        string serverInstructions,
        JsonObject instanceMeta)
    {
        options.ServerInfo = new Implementation { Name = "BDTool", Version = appVersion };
        options.ServerInstructions = serverInstructions;
        options.Capabilities ??= new ServerCapabilities();
        options.Capabilities.Experimental ??= new Dictionary<string, object>(StringComparer.Ordinal);
        using var doc = JsonDocument.Parse(instanceMeta.ToJsonString());
        options.Capabilities.Experimental["bdtool/instance"] = doc.RootElement.Clone();
    }

    private static void ConfigureHandlersAndFilters(
        IMcpServerBuilder mcpBuilder,
        McpCommandLineOptions command,
        BDToolRuntime runtime,
        McpOperationInvoker invoker,
        McpResources resources,
        McpSessionActivities session,
        McpWorkbenchSubagents? subagents,
        bool supported,
        JsonObject instanceMeta)
    {
        mcpBuilder
            .WithMessageFilters(filters => filters.AddOutgoingFilter(CreateOutgoingFilter(session, instanceMeta)))
            .WithListToolsHandler((_, _) => HandleListTools(command, runtime, subagents))
            .WithCallToolHandler((request, token) => HandleCallToolAsync(request, token, invoker, subagents))
            .WithListResourcesHandler((_, _) => ValueTask.FromResult(McpResources.List()))
            .WithListResourceTemplatesHandler((_, _) => ValueTask.FromResult(BuildResourceTemplates(supported)))
            .WithReadResourceHandler((request, token) => HandleReadResourceAsync(request, token, resources));
    }

    private static void ConfigureDirectHandlersAndFilters(
        McpServerOptions options,
        McpCommandLineOptions command,
        BDToolRuntime runtime,
        McpOperationInvoker invoker,
        McpResources resources,
        McpSessionActivities session,
        McpWorkbenchSubagents? subagents,
        bool supported,
        JsonObject instanceMeta)
    {
        options.Filters.Message.OutgoingFilters.Add(CreateOutgoingFilter(session, instanceMeta));
        options.Handlers.ListToolsHandler = (_, _) => HandleListTools(command, runtime, subagents);
        options.Handlers.CallToolHandler = (request, token) => HandleCallToolAsync(request, token, invoker, subagents);
        options.Handlers.ListResourcesHandler = (_, _) => ValueTask.FromResult(McpResources.List());
        options.Handlers.ListResourceTemplatesHandler = (_, _) => ValueTask.FromResult(BuildResourceTemplates(supported));
        options.Handlers.ReadResourceHandler = (request, token) => HandleReadResourceAsync(request, token, resources);
    }

    private static McpMessageFilter CreateOutgoingFilter(McpSessionActivities session, JsonObject instanceMeta) =>
        next => async (message, token) =>
        {
            if (message.JsonRpcMessage is JsonRpcResponse { Result: JsonObject initResult } &&
                initResult.ContainsKey("protocolVersion") &&
                initResult.ContainsKey("serverInfo") &&
                initResult.ContainsKey("capabilities"))
            {
                var meta = initResult["_meta"] as JsonObject ?? new JsonObject();
                meta["bdtool/instance"] = instanceMeta.DeepClone();
                initResult["_meta"] = meta;
                await next(message, token).ConfigureAwait(false);
                return;
            }

            // 凭据只随本次服务端请求上下文流转，线上元数据本身不能构造或认领候选票。
            if (message.JsonRpcMessage is JsonRpcResponse { Result: JsonObject result } &&
                message.Items.Remove(CandidateKey, out var candidate) && candidate is McpSessionActivities.Candidate ticket &&
                result["_meta"] is JsonObject callMeta && callMeta["bdtool/invocationId"] is JsonValue value &&
                value.TryGetValue<string>(out var id) && id == ticket.Id)
            {
                var isConnected = message.Services?.GetService<ITransport>() is StdioServerTransport stdio
                    ? (Func<bool>)(() => stdio.IsConnected)
                    : () => true;
                await session.SendAsync(ticket, () => next(message, token), token, isConnected).ConfigureAwait(false);
                return;
            }

            await next(message, token).ConfigureAwait(false);
        };

    private static ValueTask<ListToolsResult> HandleListTools(
        McpCommandLineOptions command,
        BDToolRuntime runtime,
        McpWorkbenchSubagents? subagents)
    {
        var catalog = McpToolCatalog.CreateList(runtime.Catalog, command.Profile, command.Domains, command.ToolSearch);
        return ValueTask.FromResult(subagents?.IncludeTools(catalog) ?? catalog);
    }

    private static async ValueTask<CallToolResult> HandleCallToolAsync(
        RequestContext<CallToolRequestParams> request,
        CancellationToken token,
        McpOperationInvoker invoker,
        McpWorkbenchSubagents? subagents)
    {
        var parameters = request.Params ?? throw new ArgumentException("MCP 工具调用缺少参数。");
        Func<ProgressToken, ProgressNotificationValue, CancellationToken, Task>? onProgress = request.Server is null
            ? null
            : (progressToken, value, ct) => request.Server.NotifyProgressAsync(progressToken, value, cancellationToken: ct);
        if (subagents?.Handles(parameters.Name) == true)
        {
            return await subagents.InvokeAsync(parameters, token, onProgress).ConfigureAwait(false);
        }

        return await invoker.InvokeAsync(
                parameters,
                token,
                candidate => request.Items[CandidateKey] = candidate,
                onProgress)
            .ConfigureAwait(false);
    }

    // 仅公布 URI 形状，不枚举任何调用编号；两种资源共用原有的受限读取门禁。
    private static ListResourceTemplatesResult BuildResourceTemplates(bool supported) => new()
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
    };

    private static ValueTask<ReadResourceResult> HandleReadResourceAsync(
        RequestContext<ReadResourceRequestParams> request,
        CancellationToken token,
        McpResources resources)
    {
        var uri = request.Params?.Uri ?? throw new ArgumentException("MCP Resource 请求缺少 URI。");
        return new ValueTask<ReadResourceResult>(resources.ReadAsync(uri, token));
    }

    private static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(left.Trim())),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(right.Trim())),
                comparison);
        }
        catch
        {
            return false;
        }
    }
}
