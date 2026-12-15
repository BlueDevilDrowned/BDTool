using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Contracts.Workbench;
using BDTool.Core;
using BDTool.Core.Settings;
using BDTool.Core.Workspace;

namespace BDTool.Orchestration.Workbench;

/// <summary>
/// Direct LLM API 运行器：支持 OpenAI Chat Completions、OpenAI Responses、Anthropic Messages
/// 与 Google Gemini 的 SSE 流式解析和多轮 Tool-Calling 循环（经 GatewayToolBridge 接入 BDTool）。
/// </summary>
public sealed partial class DirectLlmAgentRunner
{
    private const int DefaultMaxToolRounds = 64;
    private static readonly TimeSpan RequestHeaderTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan StreamIdleTimeout = TimeSpan.FromMinutes(5);
    internal const string ListSeatsTool = "subagent__list_seats";
    internal const string CollapseSeatTool = "subagent__collapse_seat";
    internal const string CreateSeatTool = "subagent__create_seat";
    internal static bool IsSeatTool(string name) => name is ListSeatsTool or CollapseSeatTool or CreateSeatTool;
    private const string SubagentDispatchToolName = "subagent__dispatch";
    private const string SubagentStatusToolName = "subagent__status";
    private const string SubagentWaitToolName = "subagent__wait";
    private const string SubagentCancelToolName = "subagent__cancel";
    private const string ToolLimitSummaryInstruction =
        "Tool call round limit reached. Without calling any more tools, provide a concise, accurate final summary of what you observed, completed, and any remaining work.";

    internal sealed record SubagentToolRequest(
        string ToolName,
        string SeatId,
        string Prompt,
        string? Role,
        string? FormationId,
        string? TaskId,
        bool Async,
        string? DispatchId,
        IReadOnlyList<string>? DispatchIds,
        int? TimeoutSeconds,
        string? RequestId = null,
        bool NotifyOnCompletion = false,
        string? CallId = null,
        string? Model = null,
        bool FreshContext = true,
        string? TaskCardJson = null,
        JsonElement? ReviewArguments = null,
        JsonElement? HandoffArguments = null,
        string? Title = null,
        string? PermissionMode = null);

    private static readonly AsyncLocal<Func<string, string, string?, CancellationToken, Task<string>>?> s_ambientSubagentDispatcher = new();
    private static readonly AsyncLocal<Func<SubagentToolRequest, CancellationToken, Task<string>>?> s_ambientSubagentBridge = new();

    private readonly IModelProfileStore _profileStore;
    private readonly GatewayToolBridge _toolBridge;
    private readonly HttpClient _httpClient;
    private readonly int _maxToolRounds;
    private readonly Func<string, string, string?, CancellationToken, Task<string>>? _dispatchSubagentAsync;
    private readonly ExternalMcpStdioBridge? _externalMcpBridge;

    public DirectLlmAgentRunner(
        IModelProfileStore profileStore,
        GatewayToolBridge toolBridge,
        HttpMessageHandler? httpMessageHandler = null,
        int maxToolRounds = DefaultMaxToolRounds,
        Func<string, string, string?, CancellationToken, Task<string>>? dispatchSubagentAsync = null,
        ExternalMcpStdioBridge? externalMcpBridge = null)
    {
        _profileStore = profileStore ?? throw new ArgumentNullException(nameof(profileStore));
        _toolBridge = toolBridge ?? throw new ArgumentNullException(nameof(toolBridge));
        _maxToolRounds = Math.Clamp(maxToolRounds, 1, 200);
        _dispatchSubagentAsync = dispatchSubagentAsync;
        _externalMcpBridge = externalMcpBridge;

        _httpClient = httpMessageHandler is not null
            ? new HttpClient(httpMessageHandler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan }
            : new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    }

    internal static IDisposable BeginSubagentScope(Func<string, string, string?, CancellationToken, Task<string>> dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        var previous = s_ambientSubagentDispatcher.Value;
        s_ambientSubagentDispatcher.Value = dispatcher;
        return new SubagentScope(previous);
    }

    internal static IDisposable BeginSubagentBridgeScope(Func<SubagentToolRequest, CancellationToken, Task<string>> bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        var previous = s_ambientSubagentBridge.Value;
        s_ambientSubagentBridge.Value = bridge;
        return new SubagentBridgeScope(previous);
    }

    private Func<string, string, string?, CancellationToken, Task<string>>? ResolveSubagentDispatcher() =>
        _dispatchSubagentAsync ?? s_ambientSubagentDispatcher.Value;

    private bool HasSubagentSupport() =>
        s_ambientSubagentBridge.Value is not null || ResolveSubagentDispatcher() is not null;

    private static bool IsSubagentTool(string toolName) =>
        toolName is SubagentDispatchToolName
            or SubagentStatusToolName
            or SubagentWaitToolName
            or SubagentCancelToolName or ReviewEvidenceTool or InspectReviewTool or FinalizeReviewTool || IsHandoffTool(toolName) || IsSeatTool(toolName);

    private sealed class SubagentScope(Func<string, string, string?, CancellationToken, Task<string>>? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            s_ambientSubagentDispatcher.Value = previous;
        }
    }

    private sealed class SubagentBridgeScope(Func<SubagentToolRequest, CancellationToken, Task<string>>? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            s_ambientSubagentBridge.Value = previous;
        }
    }

    public async Task RunTurnAsync(
        AgentSessionRecord session,
        AgentTurnRequest request,
        ModelProfile profile,
        AgentMessageRecord assistantMessage,
        string turnId,
        Action<AgentStreamEvent> onEvent,
        Func<AgentToolCallRecord, CancellationToken, Task<bool>>? approveMutatingToolAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(assistantMessage);
        ArgumentNullException.ThrowIfNull(onEvent);

        var apiKey = _profileStore.ResolveDecryptedApiKey(profile.Id);
        var modelId = !string.IsNullOrWhiteSpace(request.ModelId)
            ? request.ModelId.Trim()
            : (string.IsNullOrWhiteSpace(profile.ModelId)
                ? GetDefaultModelId(profile.ProviderKind)
                : profile.ModelId.Trim());
        assistantMessage.ModelId = string.Empty;

        var restricted = DispatchReadScope.Current.Value is not null;
        if (restricted)
        {
            // Never expose a shared seat's old messages, attachment previews, MCP discovery, or project rules.
            session = new AgentSessionRecord { SessionId = session.SessionId, ProjectPath = request.ProjectPath };
            if (request.Attachments.Count != 0 || request.LinkedPaths.Count != 0)
                throw new InvalidOperationException("TASK_SCOPE_DENIED: 受限派发不接受附加上下文。");
        }
        var systemPrompt = restricted
            ? BuildRestrictedSystemPrompt(profile, request)
            : BuildSystemPrompt(profile, request, HasSubagentSupport());
        var permissionMode = request.PermissionMode;
        var traceId = string.IsNullOrWhiteSpace(turnId) ? Guid.NewGuid().ToString("N") : turnId;
        var ambientActor = FormationWorkspaceScopeGuard.GetCurrentActorScope();
        var agentId = !string.IsNullOrWhiteSpace(ambientActor.AgentId)
            ? ambientActor.AgentId
            : (string.IsNullOrWhiteSpace(profile.Id) ? "direct-model" : profile.Id);

        ExternalMcpStdioBridge? ownedMcpBridge = null;
        ExternalMcpStdioBridge? activeMcpBridge = null;
        IReadOnlyList<ExternalMcpToolDescriptor> mcpTools = Array.Empty<ExternalMcpToolDescriptor>();
        if (!restricted && request.EnableExternalMcpTools)
        {
            if (_externalMcpBridge is not null)
            {
                activeMcpBridge = _externalMcpBridge;
            }
            else
            {
                ownedMcpBridge = new ExternalMcpStdioBridge();
                activeMcpBridge = ownedMcpBridge;
            }

            try
            {
                mcpTools = await activeMcpBridge.DiscoverToolsAsync(request.ProjectPath, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                ownedMcpBridge?.Dispose();
                throw;
            }
            catch
            {
                mcpTools = Array.Empty<ExternalMcpToolDescriptor>();
            }
        }

        try
        {
            switch (profile.ProviderKind)
            {
                case ModelProviderKind.OpenAiCompatible:
                    await RunOpenAiCompatibleLoopAsync(
                        session, request, profile, apiKey, modelId, systemPrompt,
                        assistantMessage, turnId, traceId, agentId, permissionMode,
                        activeMcpBridge, mcpTools,
                        onEvent, approveMutatingToolAsync, cancellationToken).ConfigureAwait(false);
                    break;

                case ModelProviderKind.OpenAiResponses:
                    await RunOpenAiResponsesLoopAsync(
                        session, request, profile, apiKey, modelId, systemPrompt,
                        assistantMessage, turnId, traceId, agentId, permissionMode,
                        activeMcpBridge, mcpTools,
                        onEvent, approveMutatingToolAsync, cancellationToken).ConfigureAwait(false);
                    break;

                case ModelProviderKind.Anthropic:
                    await RunAnthropicLoopAsync(
                        session, request, profile, apiKey, modelId, systemPrompt,
                        assistantMessage, turnId, traceId, agentId, permissionMode,
                        activeMcpBridge, mcpTools,
                        onEvent, approveMutatingToolAsync, cancellationToken).ConfigureAwait(false);
                    break;

                case ModelProviderKind.Gemini:
                    await RunGeminiLoopAsync(
                        session, request, profile, apiKey, modelId, systemPrompt,
                        assistantMessage, turnId, traceId, agentId, permissionMode,
                        activeMcpBridge, mcpTools,
                        onEvent, approveMutatingToolAsync, cancellationToken).ConfigureAwait(false);
                    break;

                default:
                    throw new NotSupportedException(
                        $"ProviderKind '{profile.ProviderKind}' is not a direct LLM API provider.");
            }

            if (string.IsNullOrWhiteSpace(assistantMessage.Content))
            {
                throw new InvalidOperationException("模型未返回有效的文本回复（可能由于流式响应提前中断、安全过滤或工具轮次超限）。");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("Turn cancelled.", ex, cancellationToken);
        }
        catch (ProviderOverload ex)
        {
            if (assistantMessage.TurnEvidence is { } evidence)
            {
                evidence.UpstreamStage = ex.Stage;
                evidence.UpstreamHttpStatus = ex.Status;
                if (ex.Stage == "overload_before_output") evidence.FailureCode = OverloadedBeforeOutput;
            }
            throw new InvalidOperationException(ex.Message);
        }
        catch (Exception ex)
        {
            if (ex is ProviderHttpFailure { StatusCode: { } status } && assistantMessage.TurnEvidence is { } evidence)
            {
                evidence.UpstreamStage = "http_error";
                evidence.UpstreamHttpStatus = (int)status;
            }
            if (ex is ProviderStreamFailure stream && assistantMessage.TurnEvidence is { } streamEvidence)
            {
                streamEvidence.UpstreamStage = stream.Stage;
                streamEvidence.UpstreamHttpStatus = stream.Status;
            }
            var sanitized = RedactSecret(ex.Message, apiKey);
            throw new InvalidOperationException(sanitized);
        }
        finally
        {
            ownedMcpBridge?.Dispose();
        }
    }

    private async Task RunOpenAiCompatibleLoopAsync(
        AgentSessionRecord session,
        AgentTurnRequest request,
        ModelProfile profile,
        string? apiKey,
        string modelId,
        string systemPrompt,
        AgentMessageRecord assistantMessage,
        string turnId,
        string traceId,
        string agentId,
        AgentPermissionMode permissionMode,
        ExternalMcpStdioBridge? mcpBridge,
        IReadOnlyList<ExternalMcpToolDescriptor> mcpTools,
        Action<AgentStreamEvent> onEvent,
        Func<AgentToolCallRecord, CancellationToken, Task<bool>>? approveMutatingToolAsync,
        CancellationToken cancellationToken)
    {
        var endpoint = BuildOpenAiCompatibleEndpoint(profile.BaseUrl);
        var tools = _toolBridge.BuildOpenAiChatTools(CreateToolBridgeContext(request));
        AppendContextToolsForOpenAiChat(tools, session, request);
        AppendSkillToolsForOpenAiChat(tools, request);
        AppendStagePatchToolForOpenAiChat(tools, request);
        AppendFormationProposeToolForOpenAiChat(tools, request);
        AppendWorkflowToolsForOpenAiChat(tools, request);
        AppendSubagentToolsForOpenAiChat(tools);
        AppendExternalMcpToolsForOpenAiChat(tools, mcpTools);
        RestrictDispatchTools(tools);
        var messages = BuildOpenAiMessages(session, request, systemPrompt);
        var systemPromptTokens = EstimateTokenCount(systemPrompt);
        var progress = new ProviderProgress(profile.ProviderKind);
        var compactionState = new MidLoopCompactionState();

        for (var round = 0; round <= _maxToolRounds; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var allowTools = round < _maxToolRounds;
            if (!allowTools)
            {
                AppendToolLimitSummaryMessage(messages, "openai_chat");
            }

            var toolsSchemaTokens = 0;
            JsonObject BuildPayload(JsonArray currentMessages)
            {
                var p = new JsonObject
                {
                    ["model"] = modelId,
                    ["messages"] = currentMessages.DeepClone(),
                    ["stream"] = true,
                    ["stream_options"] = new JsonObject
                    {
                        ["include_usage"] = true
                    }
                };
                if (allowTools && tools.Count > 0)
                {
                    var toolsClone = tools.DeepClone();
                    toolsSchemaTokens = EstimateTokenCount(toolsClone.ToJsonString());
                    p["tools"] = toolsClone;
                }
                else
                {
                    toolsSchemaTokens = 0;
                }

                return p;
            }

            var roundText = new StringBuilder();
            var roundReasoning = new StringBuilder();
            var pendingCalls = new SortedDictionary<int, PendingToolCall>();
            var sawDone = false;
            string? finishReason = null;
            double? reportedCostUsd = null;
            int? roundInputTokens = null, roundOutputTokens = null, roundTotalTokens = null;

            await ExecuteRoundWithContextRecoveryAsync(
                session, profile, modelId, turnId, messages, "openai_chat",
                systemPromptTokens, allowTools && tools.Count > 0 ? EstimateTokenCount(tools.ToJsonString()) : 0,
                skipSystemRoleInEstimate: true, compactionState, onEvent, BuildPayload,
                resetRoundState: () =>
                {
                    roundText.Clear();
                    roundReasoning.Clear();
                    pendingCalls.Clear();
                    sawDone = false;
                    finishReason = null;
                    reportedCostUsd = null;
                    roundInputTokens = roundOutputTokens = roundTotalTokens = null;
                },
                sendAndReadAsync: async payload =>
                {
                    using var response = await SendAsync(
                        () =>
                        {
                            var req = CreateJsonPostRequest(endpoint, payload, profile.ExtraHeadersJson);
                            if (!string.IsNullOrWhiteSpace(apiKey))
                            {
                                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                            }

                            return req;
                        },
                        apiKey,
                        cancellationToken, progress).ConfigureAwait(false);
                    await ReadSseStreamAsync(
                        response,
                        (eventName, data) =>
                        {
                            if (string.Equals(data, "[DONE]", StringComparison.Ordinal))
                            {
                                sawDone = true;
                                return;
                            }

                            using var doc = JsonDocument.Parse(data);
                            var root = doc.RootElement;
                            progress.Observe(root, eventName);
                            ReadReportedModel(root, "model", assistantMessage);
                            if (root.TryGetProperty("error", out var errProp))
                            {
                                throw progress.StreamFailure(ExtractErrorMessage(errProp));
                            }

                            if (root.TryGetProperty("usage", out var usageProp) && usageProp.ValueKind == JsonValueKind.Object)
                            {
                                if (usageProp.TryGetProperty("cost_usd", out var cost) && cost.ValueKind == JsonValueKind.Number
                                    && cost.TryGetDouble(out var usd) && double.IsFinite(usd) && usd >= 0)
                                    reportedCostUsd = usd;
                                if (TryReadInt32(usageProp, "prompt_tokens", out var pt) || TryReadInt32(usageProp, "input_tokens", out pt))
                                {
                                    roundInputTokens = pt;
                                }

                                if (TryReadInt32(usageProp, "completion_tokens", out var ct) || TryReadInt32(usageProp, "output_tokens", out ct))
                                {
                                    roundOutputTokens = ct;
                                }

                                if (TryReadInt32(usageProp, "total_tokens", out var tt))
                                {
                                    roundTotalTokens = tt;
                                }
                            }

                            if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                            {
                                return;
                            }

                            var choice = choices[0];
                            if (TryGetString(choice, "finish_reason", out var fr))
                            {
                                finishReason = fr;
                            }

                            if (!choice.TryGetProperty("delta", out var delta))
                            {
                                return;
                            }

                            if (TryGetString(delta, "reasoning_content", out var reasoningDelta)
                                || TryGetString(delta, "reasoning", out reasoningDelta))
                            {
                                roundReasoning.Append(reasoningDelta);
                                assistantMessage.ReasoningContent += reasoningDelta;
                                EmitDelta(onEvent, session.SessionId, turnId, AgentStreamEventKind.ReasoningDelta, reasoningDelta);
                            }

                            if (TryGetString(delta, "content", out var textDelta))
                            {
                                roundText.Append(textDelta);
                                assistantMessage.Content += textDelta;
                                EmitDelta(onEvent, session.SessionId, turnId, AgentStreamEventKind.TextDelta, textDelta);
                            }

                            if (delta.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var tc in toolCalls.EnumerateArray())
                                {
                                    var idx = tc.TryGetProperty("index", out var idxProp) && idxProp.TryGetInt32(out var parsedIdx)
                                        ? parsedIdx
                                        : 0;
                                    if (!pendingCalls.TryGetValue(idx, out var pending))
                                    {
                                        pending = new PendingToolCall();
                                        pendingCalls[idx] = pending;
                                    }

                                    if (TryGetString(tc, "id", out var id))
                                    {
                                        pending.CallId = id;
                                    }

                                    if (tc.TryGetProperty("function", out var fn))
                                    {
                                        if (TryGetString(fn, "name", out var name))
                                        {
                                            pending.ToolName += name;
                                        }

                                        if (TryGetString(fn, "arguments", out var argsFrag))
                                        {
                                            pending.Arguments.Append(argsFrag);
                                        }
                                    }
                                }
                            }
                        },
                        cancellationToken,
                        progress).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);

            var estimatedMessagesTokens = EstimateMessagesTokens(messages, skipSystemRole: true);
            var estimatedOutputTokens = EstimateTokenCount(roundText.ToString())
                + EstimateTokenCount(roundReasoning.ToString())
                + EstimatePendingToolCallsTokens(pendingCalls.Values);
            RecordAndEmitContextUsage(
                session, profile, modelId, turnId, assistantMessage, onEvent,
                roundInputTokens, roundOutputTokens, roundTotalTokens,
                systemPromptTokens, toolsSchemaTokens, estimatedMessagesTokens, estimatedOutputTokens, reportedCostUsd);

            if (!allowTools || pendingCalls.Count == 0)
            {
                ValidateRoundOutcome(
                    roundText.Length > 0,
                    hasToolCalls: false,
                    sawStreamEnd: sawDone,
                    stopReason: finishReason,
                    providerLabel: "OpenAI",
                    progress: progress);
                if (allowTools && TryInjectSteeringMessages(
                    request,
                    session,
                    messages,
                    "openai_chat",
                    onEvent,
                    () =>
                    {
                        if (roundText.Length > 0)
                        {
                            messages.Add(new JsonObject
                            {
                                ["role"] = "assistant",
                                ["content"] = roundText.ToString()
                            });
                        }
                    }))
                {
                    continue;
                }
                break;
            }

            if (string.Equals(finishReason, "length", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("模型输出在工具调用中途因长度上限被截断（finish_reason=length）。");
            }

            var assistantToolCallsJson = new JsonArray();
            var toolResults = new List<(string CallId, string Content)>();
            var pendingCallList = new List<(string CallId, string ToolName, string ArgsJson)>();

            foreach (var pending in pendingCalls.Values)
            {
                var callId = string.IsNullOrWhiteSpace(pending.CallId)
                    ? "call_" + Guid.NewGuid().ToString("N")[..12]
                    : pending.CallId;
                var argsJson = pending.Arguments.Length > 0 ? pending.Arguments.ToString() : "{}";

                assistantToolCallsJson.Add(new JsonObject
                {
                    ["id"] = callId,
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = pending.ToolName,
                        ["arguments"] = argsJson
                    }
                });

                pendingCallList.Add((callId, pending.ToolName, argsJson));
            }

            var batchResults = await ExecuteToolBatchAsync(
                session, request, turnId, traceId, agentId, permissionMode,
                pendingCallList, assistantMessage, mcpBridge,
                onEvent, approveMutatingToolAsync, cancellationToken).ConfigureAwait(false);

            foreach (var execResult in batchResults)
            {
                toolResults.Add((execResult.ToolCall.CallId, execResult.ResultJson));
            }

            var assistantMsgNode = new JsonObject
            {
                ["role"] = "assistant",
                ["content"] = roundText.Length > 0 ? roundText.ToString() : null,
                ["tool_calls"] = assistantToolCallsJson
            };
            messages.Add(assistantMsgNode);

            foreach (var (callId, resultContent) in toolResults)
            {
                messages.Add(new JsonObject
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = callId,
                    ["content"] = resultContent
                });
            }

            TryInjectSteeringMessages(request, session, messages, "openai_chat", onEvent);
        }
    }

    private async Task RunOpenAiResponsesLoopAsync(
        AgentSessionRecord session,
        AgentTurnRequest request,
        ModelProfile profile,
        string? apiKey,
        string modelId,
        string systemPrompt,
        AgentMessageRecord assistantMessage,
        string turnId,
        string traceId,
        string agentId,
        AgentPermissionMode permissionMode,
        ExternalMcpStdioBridge? mcpBridge,
        IReadOnlyList<ExternalMcpToolDescriptor> mcpTools,
        Action<AgentStreamEvent> onEvent,
        Func<AgentToolCallRecord, CancellationToken, Task<bool>>? approveMutatingToolAsync,
        CancellationToken cancellationToken)
    {
        var endpoint = BuildOpenAiResponsesEndpoint(profile.BaseUrl);
        var tools = _toolBridge.BuildOpenAiResponsesTools(CreateToolBridgeContext(request));
        AppendContextToolsForOpenAiResponses(tools, session, request);
        AppendSkillToolsForOpenAiResponses(tools, request);
        AppendStagePatchToolForOpenAiResponses(tools, request);
        AppendFormationProposeToolForOpenAiResponses(tools, request);
        AppendWorkflowToolsForOpenAiResponses(tools, request);
        AppendSubagentToolsForOpenAiResponses(tools);
        AppendExternalMcpToolsForOpenAiResponses(tools, mcpTools);
        var progress = new ProviderProgress(profile.ProviderKind);
        RestrictDispatchTools(tools);
        var inputItems = BuildOpenAiResponsesInput(session, request);
        var systemPromptTokens = EstimateTokenCount(systemPrompt);
        var compactionState = new MidLoopCompactionState();

        for (var round = 0; round <= _maxToolRounds; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var allowTools = round < _maxToolRounds;
            if (!allowTools)
            {
                AppendToolLimitSummaryMessage(inputItems, "openai_responses");
            }

            var toolsSchemaTokens = 0;
            JsonObject BuildPayload(JsonArray currentItems)
            {
                var p = new JsonObject
                {
                    ["model"] = modelId,
                    ["instructions"] = systemPrompt,
                    ["input"] = currentItems.DeepClone(),
                    ["stream"] = true
                };
                if (allowTools && tools.Count > 0)
                {
                    var toolsClone = tools.DeepClone();
                    toolsSchemaTokens = EstimateTokenCount(toolsClone.ToJsonString());
                    p["tools"] = toolsClone;
                }
                else
                {
                    toolsSchemaTokens = 0;
                }

                return p;
            }

            var pendingByKey = new Dictionary<string, PendingToolCall>(StringComparer.Ordinal);
            var orderedPending = new List<PendingToolCall>();
            var roundText = new StringBuilder();
            var roundReasoning = new StringBuilder();
            var sawCompleted = false;
            string? stopReason = null;
            int? roundInputTokens = null, roundOutputTokens = null, roundTotalTokens = null;

            await ExecuteRoundWithContextRecoveryAsync(
                session, profile, modelId, turnId, inputItems, "openai_responses",
                systemPromptTokens, allowTools && tools.Count > 0 ? EstimateTokenCount(tools.ToJsonString()) : 0,
                skipSystemRoleInEstimate: false, compactionState, onEvent, BuildPayload,
                resetRoundState: () =>
                {
                    pendingByKey.Clear();
                    orderedPending.Clear();
                    roundText.Clear();
                    roundReasoning.Clear();
                    sawCompleted = false;
                    stopReason = null;
                    roundInputTokens = roundOutputTokens = roundTotalTokens = null;
                },
                sendAndReadAsync: async payload =>
                {
                    using var response = await SendAsync(
                        () =>
                        {
                            var req = CreateJsonPostRequest(endpoint, payload, profile.ExtraHeadersJson);
                            if (!string.IsNullOrWhiteSpace(apiKey))
                            {
                                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                            }

                            return req;
                        },
                        apiKey,
                        cancellationToken, progress).ConfigureAwait(false);
                    await ReadSseStreamAsync(
                        response,
                        (eventName, data) =>
                        {
                            if (string.Equals(data, "[DONE]", StringComparison.Ordinal))
                            {
                                sawCompleted = true;
                                return;
                            }

                            using var doc = JsonDocument.Parse(data);
                            var root = doc.RootElement;
                            progress.Observe(root, eventName);
                            var type = TryGetString(root, "type", out var t) ? t : eventName;

                            if (root.TryGetProperty("response", out var envelope))
                                ReadReportedModel(envelope, "model", assistantMessage);

                            switch (type)
                            {
                                case "response.output_text.delta":
                                    if (TryGetString(root, "delta", out var textDelta))
                                    {
                                        roundText.Append(textDelta);
                                        assistantMessage.Content += textDelta;
                                        EmitDelta(onEvent, session.SessionId, turnId, AgentStreamEventKind.TextDelta, textDelta);
                                    }

                                    break;

                                case "response.reasoning_summary_text.delta":
                                case "response.reasoning.delta":
                                    if (TryGetString(root, "delta", out var reasoningDelta))
                                    {
                                        roundReasoning.Append(reasoningDelta);
                                        assistantMessage.ReasoningContent += reasoningDelta;
                                        EmitDelta(onEvent, session.SessionId, turnId, AgentStreamEventKind.ReasoningDelta, reasoningDelta);
                                    }

                                    break;

                                case "response.output_item.added":
                                    if (root.TryGetProperty("item", out var addedItem)
                                        && TryGetString(addedItem, "type", out var itemType)
                                        && string.Equals(itemType, "function_call", StringComparison.Ordinal))
                                    {
                                        var itemId = TryGetString(addedItem, "id", out var idVal) ? idVal : Guid.NewGuid().ToString("N");
                                        var callId = TryGetString(addedItem, "call_id", out var cidVal) ? cidVal : itemId;
                                        var name = TryGetString(addedItem, "name", out var nVal) ? nVal : string.Empty;
                                        var pending = GetOrCreatePending(pendingByKey, orderedPending, itemId);
                                        pending.CallId = callId;
                                        pending.ToolName = name;
                                    }

                                    break;

                                case "response.function_call_arguments.delta":
                                    {
                                        var key = TryGetString(root, "item_id", out var iid)
                                            ? iid
                                            : (root.TryGetProperty("output_index", out var oidx) ? oidx.ToString() : "0");
                                        var pending = GetOrCreatePending(pendingByKey, orderedPending, key);
                                        if (TryGetString(root, "delta", out var argDelta))
                                        {
                                            pending.Arguments.Append(argDelta);
                                        }

                                        break;
                                    }

                                case "response.function_call_arguments.done":
                                    {
                                        var key = TryGetString(root, "item_id", out var iid)
                                            ? iid
                                            : (root.TryGetProperty("output_index", out var oidx) ? oidx.ToString() : "0");
                                        var pending = GetOrCreatePending(pendingByKey, orderedPending, key);
                                        if (TryGetString(root, "name", out var fnName) && string.IsNullOrWhiteSpace(pending.ToolName))
                                        {
                                            pending.ToolName = fnName;
                                        }

                                        if (TryGetString(root, "call_id", out var cid) && string.IsNullOrWhiteSpace(pending.CallId))
                                        {
                                            pending.CallId = cid;
                                        }

                                        if (TryGetString(root, "arguments", out var fullArgs) && !string.IsNullOrWhiteSpace(fullArgs))
                                        {
                                            pending.Arguments.Clear();
                                            pending.Arguments.Append(fullArgs);
                                        }

                                        break;
                                    }

                                case "response.output_item.done":
                                    if (root.TryGetProperty("item", out var doneItem)
                                        && TryGetString(doneItem, "type", out var doneType)
                                        && string.Equals(doneType, "function_call", StringComparison.Ordinal))
                                    {
                                        var itemId = TryGetString(doneItem, "id", out var idVal) ? idVal : Guid.NewGuid().ToString("N");
                                        var pending = GetOrCreatePending(pendingByKey, orderedPending, itemId);
                                        if (TryGetString(doneItem, "call_id", out var cid))
                                        {
                                            pending.CallId = cid;
                                        }

                                        if (TryGetString(doneItem, "name", out var name))
                                        {
                                            pending.ToolName = name;
                                        }

                                        if (TryGetString(doneItem, "arguments", out var args) && !string.IsNullOrWhiteSpace(args))
                                        {
                                            pending.Arguments.Clear();
                                            pending.Arguments.Append(args);
                                        }
                                    }

                                    break;

                                case "response.completed":
                                    sawCompleted = true;
                                    if (root.TryGetProperty("response", out var completedResp))
                                    {
                                        if (TryGetString(completedResp, "status", out var respStatus)
                                            && !string.Equals(respStatus, "completed", StringComparison.OrdinalIgnoreCase))
                                        {
                                            stopReason = respStatus;
                                        }

                                        if (completedResp.TryGetProperty("usage", out var respUsage) && respUsage.ValueKind == JsonValueKind.Object)
                                        {
                                            if (TryReadInt32(respUsage, "input_tokens", out var it) || TryReadInt32(respUsage, "prompt_tokens", out it))
                                            {
                                                roundInputTokens = it;
                                            }

                                            if (TryReadInt32(respUsage, "output_tokens", out var ot) || TryReadInt32(respUsage, "completion_tokens", out ot))
                                            {
                                                roundOutputTokens = ot;
                                            }

                                            if (TryReadInt32(respUsage, "total_tokens", out var tt))
                                            {
                                                roundTotalTokens = tt;
                                            }
                                        }
                                    }

                                    if (root.TryGetProperty("usage", out var topUsage) && topUsage.ValueKind == JsonValueKind.Object)
                                    {
                                        if (TryReadInt32(topUsage, "input_tokens", out var it) || TryReadInt32(topUsage, "prompt_tokens", out it))
                                        {
                                            roundInputTokens = it;
                                        }

                                        if (TryReadInt32(topUsage, "output_tokens", out var ot) || TryReadInt32(topUsage, "completion_tokens", out ot))
                                        {
                                            roundOutputTokens = ot;
                                        }

                                        if (TryReadInt32(topUsage, "total_tokens", out var tt))
                                        {
                                            roundTotalTokens = tt;
                                        }
                                    }

                                    break;

                                case "response.incomplete":
                                    stopReason = "incomplete";
                                    if (root.TryGetProperty("response", out var incResp))
                                    {
                                        if (incResp.TryGetProperty("incomplete_details", out var incDetails)
                                            && TryGetString(incDetails, "reason", out var incReason))
                                        {
                                            stopReason = incReason;
                                        }

                                        if (incResp.TryGetProperty("usage", out var incUsage) && incUsage.ValueKind == JsonValueKind.Object)
                                        {
                                            if (TryReadInt32(incUsage, "input_tokens", out var it) || TryReadInt32(incUsage, "prompt_tokens", out it))
                                            {
                                                roundInputTokens = it;
                                            }

                                            if (TryReadInt32(incUsage, "output_tokens", out var ot) || TryReadInt32(incUsage, "completion_tokens", out ot))
                                            {
                                                roundOutputTokens = ot;
                                            }

                                            if (TryReadInt32(incUsage, "total_tokens", out var tt))
                                            {
                                                roundTotalTokens = tt;
                                            }
                                        }
                                    }

                                    break;

                                case "response.failed":
                                case "error":
                                    if (root.TryGetProperty("error", out var err))
                                    {
                                        throw progress.StreamFailure(ExtractErrorMessage(err));
                                    }

                                    if (root.TryGetProperty("response", out var resp)
                                        && resp.TryGetProperty("error", out var respErr)
                                        && respErr.ValueKind != JsonValueKind.Null)
                                    {
                                        throw progress.StreamFailure(ExtractErrorMessage(respErr));
                                    }

                                    throw progress.StreamFailure("OpenAI Responses streaming error.");
                            }
                        },
                        cancellationToken,
                        progress).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);

            var estimatedMessagesTokens = EstimateMessagesTokens(inputItems, skipSystemRole: false);
            var estimatedOutputTokens = EstimateTokenCount(roundText.ToString())
                + EstimateTokenCount(roundReasoning.ToString())
                + EstimatePendingToolCallsTokens(orderedPending);
            RecordAndEmitContextUsage(
                session, profile, modelId, turnId, assistantMessage, onEvent,
                roundInputTokens, roundOutputTokens, roundTotalTokens,
                systemPromptTokens, toolsSchemaTokens, estimatedMessagesTokens, estimatedOutputTokens);

            if (!allowTools || orderedPending.Count == 0)
            {
                ValidateRoundOutcome(
                    roundText.Length > 0,
                    hasToolCalls: false,
                    sawStreamEnd: sawCompleted,
                    stopReason: stopReason,
                    providerLabel: "OpenAI Responses",
                    progress: progress);
                if (allowTools && TryInjectSteeringMessages(
                    request,
                    session,
                    inputItems,
                    "openai_responses",
                    onEvent,
                    () =>
                    {
                        if (roundText.Length > 0)
                        {
                            inputItems.Add(new JsonObject
                            {
                                ["role"] = "assistant",
                                ["content"] = roundText.ToString()
                            });
                        }
                    }))
                {
                    continue;
                }
                break;
            }

            var pendingCallList = new List<(string CallId, string ToolName, string ArgsJson)>();
            foreach (var pending in orderedPending)
            {
                var callId = string.IsNullOrWhiteSpace(pending.CallId)
                    ? "call_" + Guid.NewGuid().ToString("N")[..12]
                    : pending.CallId;
                var argsJson = pending.Arguments.Length > 0 ? pending.Arguments.ToString() : "{}";

                inputItems.Add(new JsonObject
                {
                    ["type"] = "function_call",
                    ["call_id"] = callId,
                    ["name"] = pending.ToolName,
                    ["arguments"] = argsJson
                });

                pendingCallList.Add((callId, pending.ToolName, argsJson));
            }

            var batchResults = await ExecuteToolBatchAsync(
                session, request, turnId, traceId, agentId, permissionMode,
                pendingCallList, assistantMessage, mcpBridge,
                onEvent, approveMutatingToolAsync, cancellationToken).ConfigureAwait(false);

            foreach (var execResult in batchResults)
            {
                inputItems.Add(new JsonObject
                {
                    ["type"] = "function_call_output",
                    ["call_id"] = execResult.ToolCall.CallId,
                    ["output"] = execResult.ResultJson
                });
            }

            TryInjectSteeringMessages(request, session, inputItems, "openai_responses", onEvent);
        }
    }

    private async Task RunAnthropicLoopAsync(
        AgentSessionRecord session,
        AgentTurnRequest request,
        ModelProfile profile,
        string? apiKey,
        string modelId,
        string systemPrompt,
        AgentMessageRecord assistantMessage,
        string turnId,
        string traceId,
        string agentId,
        AgentPermissionMode permissionMode,
        ExternalMcpStdioBridge? mcpBridge,
        IReadOnlyList<ExternalMcpToolDescriptor> mcpTools,
        Action<AgentStreamEvent> onEvent,
        Func<AgentToolCallRecord, CancellationToken, Task<bool>>? approveMutatingToolAsync,
        CancellationToken cancellationToken)
    {
        var endpoint = BuildAnthropicEndpoint(profile.BaseUrl);
        var tools = _toolBridge.BuildAnthropicTools(CreateToolBridgeContext(request));
        AppendContextToolsForAnthropic(tools, session, request);
        AppendSkillToolsForAnthropic(tools, request);
        AppendStagePatchToolForAnthropic(tools, request);
        AppendFormationProposeToolForAnthropic(tools, request);
        AppendWorkflowToolsForAnthropic(tools, request);
        AppendSubagentToolsForAnthropic(tools);
        AppendExternalMcpToolsForAnthropic(tools, mcpTools);
        var progress = new ProviderProgress(profile.ProviderKind);
        RestrictDispatchTools(tools);
        var messages = BuildAnthropicMessages(session, request);
        var systemPromptTokens = EstimateTokenCount(systemPrompt);
        var compactionState = new MidLoopCompactionState();

        for (var round = 0; round <= _maxToolRounds; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var allowTools = round < _maxToolRounds;
            if (!allowTools)
            {
                AppendToolLimitSummaryMessage(messages, "anthropic");
            }

            var toolsSchemaTokens = 0;
            JsonObject BuildPayload(JsonArray currentMessages)
            {
                var p = new JsonObject
                {
                    ["model"] = modelId,
                    ["max_tokens"] = 4096,
                    ["system"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = systemPrompt,
                            ["cache_control"] = new JsonObject
                            {
                                ["type"] = "ephemeral"
                            }
                        }
                    },
                    ["messages"] = currentMessages.DeepClone(),
                    ["stream"] = true
                };
                if (allowTools && tools.Count > 0)
                {
                    var toolsClone = (JsonArray)tools.DeepClone();
                    if (toolsClone.Count > 0 && toolsClone[^1] is JsonObject lastTool)
                    {
                        lastTool["cache_control"] = new JsonObject
                        {
                            ["type"] = "ephemeral"
                        };
                    }

                    toolsSchemaTokens = EstimateTokenCount(toolsClone.ToJsonString());
                    p["tools"] = toolsClone;
                }
                else
                {
                    toolsSchemaTokens = 0;
                }

                return p;
            }

            var roundText = new StringBuilder();
            var roundReasoning = new StringBuilder();
            var pendingCalls = new SortedDictionary<int, PendingToolCall>();
            var sawMessageStop = false;
            string? stopReason = null;
            int? roundInputTokens = null, roundOutputTokens = null;

            await ExecuteRoundWithContextRecoveryAsync(
                session, profile, modelId, turnId, messages, "anthropic",
                systemPromptTokens, allowTools && tools.Count > 0 ? EstimateTokenCount(tools.ToJsonString()) : 0,
                skipSystemRoleInEstimate: false, compactionState, onEvent, BuildPayload,
                resetRoundState: () =>
                {
                    roundText.Clear();
                    roundReasoning.Clear();
                    pendingCalls.Clear();
                    sawMessageStop = false;
                    stopReason = null;
                    roundInputTokens = roundOutputTokens = null;
                },
                sendAndReadAsync: async payload =>
                {
                    using var response = await SendAsync(
                        () =>
                        {
                            var req = CreateJsonPostRequest(endpoint, payload, profile.ExtraHeadersJson);
                            if (!string.IsNullOrWhiteSpace(apiKey))
                            {
                                req.Headers.TryAddWithoutValidation("x-api-key", apiKey);
                            }

                            req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                            return req;
                        },
                        apiKey,
                        cancellationToken, progress).ConfigureAwait(false);
                    await ReadSseStreamAsync(
                        response,
                        (eventName, data) =>
                        {
                            using var doc = JsonDocument.Parse(data);
                            var root = doc.RootElement;
                            progress.Observe(root, eventName);
                            var type = TryGetString(root, "type", out var t) ? t : eventName;

                            switch (type)
                            {
                                case "message_start":
                                    if (root.TryGetProperty("message", out var messageEnvelope))
                                        ReadReportedModel(messageEnvelope, "model", assistantMessage);
                                    if (root.TryGetProperty("message", out var startMsg)
                                        && startMsg.TryGetProperty("usage", out var startUsage)
                                        && startUsage.ValueKind == JsonValueKind.Object)
                                    {
                                        var baseInput = TryReadInt32(startUsage, "input_tokens", out var inp) ? inp : 0;
                                        var cacheCreate = TryReadInt32(startUsage, "cache_creation_input_tokens", out var cc) ? cc : 0;
                                        var cacheRead = TryReadInt32(startUsage, "cache_read_input_tokens", out var cr) ? cr : 0;
                                        var totalInp = baseInput + cacheCreate + cacheRead;
                                        if (totalInp > 0 || TryReadInt32(startUsage, "input_tokens", out _))
                                        {
                                            roundInputTokens = totalInp;
                                        }

                                        if (TryReadInt32(startUsage, "output_tokens", out var startOut))
                                        {
                                            roundOutputTokens = startOut;
                                        }
                                    }

                                    break;

                                case "content_block_start":
                                    if (root.TryGetProperty("content_block", out var block)
                                        && TryGetString(block, "type", out var blockType)
                                        && string.Equals(blockType, "tool_use", StringComparison.Ordinal))
                                    {
                                        var idx = root.TryGetProperty("index", out var idxProp) && idxProp.TryGetInt32(out var parsedIdx)
                                            ? parsedIdx
                                            : pendingCalls.Count;
                                        var pending = new PendingToolCall
                                        {
                                            CallId = TryGetString(block, "id", out var id) ? id : string.Empty,
                                            ToolName = TryGetString(block, "name", out var name) ? name : string.Empty
                                        };
                                        if (block.TryGetProperty("input", out var inputProp)
                                            && inputProp.ValueKind == JsonValueKind.Object
                                            && inputProp.EnumerateObject().Any())
                                        {
                                            pending.Arguments.Append(inputProp.GetRawText());
                                        }

                                        pendingCalls[idx] = pending;
                                    }

                                    break;

                                case "content_block_delta":
                                    if (!root.TryGetProperty("delta", out var delta))
                                    {
                                        break;
                                    }

                                    var deltaType = TryGetString(delta, "type", out var dt) ? dt : string.Empty;
                                    switch (deltaType)
                                    {
                                        case "text_delta":
                                            if (TryGetString(delta, "text", out var text))
                                            {
                                                roundText.Append(text);
                                                assistantMessage.Content += text;
                                                EmitDelta(onEvent, session.SessionId, turnId, AgentStreamEventKind.TextDelta, text);
                                            }

                                            break;

                                        case "thinking_delta":
                                            if (TryGetString(delta, "thinking", out var thinking))
                                            {
                                                roundReasoning.Append(thinking);
                                                assistantMessage.ReasoningContent += thinking;
                                                EmitDelta(onEvent, session.SessionId, turnId, AgentStreamEventKind.ReasoningDelta, thinking);
                                            }

                                            break;

                                        case "input_json_delta":
                                            if (TryGetString(delta, "partial_json", out var partialJson))
                                            {
                                                var idx = root.TryGetProperty("index", out var idxProp) && idxProp.TryGetInt32(out var parsedIdx)
                                                    ? parsedIdx
                                                    : 0;
                                                if (pendingCalls.TryGetValue(idx, out var pending))
                                                {
                                                    pending.Arguments.Append(partialJson);
                                                }
                                            }

                                            break;
                                    }

                                    break;

                                case "message_delta":
                                    if (root.TryGetProperty("delta", out var msgDelta)
                                        && TryGetString(msgDelta, "stop_reason", out var sr))
                                    {
                                        stopReason = sr;
                                    }

                                    if (root.TryGetProperty("usage", out var deltaUsage) && deltaUsage.ValueKind == JsonValueKind.Object)
                                    {
                                        if (TryReadInt32(deltaUsage, "input_tokens", out var deltaIn) && deltaIn > 0)
                                        {
                                            roundInputTokens = deltaIn;
                                        }

                                        if (TryReadInt32(deltaUsage, "output_tokens", out var deltaOut))
                                        {
                                            roundOutputTokens = deltaOut;
                                        }
                                    }

                                    break;

                                case "message_stop":
                                    sawMessageStop = true;
                                    break;

                                case "error":
                                    if (root.TryGetProperty("error", out var err))
                                    {
                                        throw progress.StreamFailure(ExtractErrorMessage(err));
                                    }

                                    throw progress.StreamFailure("Anthropic streaming error.");
                            }
                        },
                        cancellationToken,
                        progress).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);

            var estimatedMessagesTokens = EstimateMessagesTokens(messages, skipSystemRole: false);
            var estimatedOutputTokens = EstimateTokenCount(roundText.ToString())
                + EstimateTokenCount(roundReasoning.ToString())
                + EstimatePendingToolCallsTokens(pendingCalls.Values);
            RecordAndEmitContextUsage(
                session, profile, modelId, turnId, assistantMessage, onEvent,
                roundInputTokens, roundOutputTokens, null,
                systemPromptTokens, toolsSchemaTokens, estimatedMessagesTokens, estimatedOutputTokens);

            if (!allowTools || pendingCalls.Count == 0)
            {
                ValidateRoundOutcome(
                    roundText.Length > 0,
                    hasToolCalls: false,
                    sawStreamEnd: sawMessageStop,
                    stopReason: stopReason,
                    providerLabel: "Anthropic",
                    progress: progress);
                if (allowTools && TryInjectSteeringMessages(
                    request,
                    session,
                    messages,
                    "anthropic",
                    onEvent,
                    () =>
                    {
                        if (roundText.Length > 0)
                        {
                            messages.Add(new JsonObject
                            {
                                ["role"] = "assistant",
                                ["content"] = new JsonArray
                                {
                                    new JsonObject
                                    {
                                        ["type"] = "text",
                                        ["text"] = roundText.ToString()
                                    }
                                }
                            });
                        }
                    }))
                {
                    continue;
                }
                break;
            }

            var assistantContentBlocks = new JsonArray();
            if (roundText.Length > 0)
            {
                assistantContentBlocks.Add(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = roundText.ToString()
                });
            }

            var toolResultBlocks = new JsonArray();
            var pendingCallList = new List<(string CallId, string ToolName, string ArgsJson)>();
            foreach (var pending in pendingCalls.Values)
            {
                var callId = string.IsNullOrWhiteSpace(pending.CallId)
                    ? "toolu_" + Guid.NewGuid().ToString("N")[..12]
                    : pending.CallId;
                var argsJson = pending.Arguments.Length > 0 ? pending.Arguments.ToString() : "{}";
                var parsedInput = ParseJsonObjectOrEmpty(argsJson);

                assistantContentBlocks.Add(new JsonObject
                {
                    ["type"] = "tool_use",
                    ["id"] = callId,
                    ["name"] = pending.ToolName,
                    ["input"] = parsedInput
                });

                pendingCallList.Add((callId, pending.ToolName, argsJson));
            }

            var batchResults = await ExecuteToolBatchAsync(
                session, request, turnId, traceId, agentId, permissionMode,
                pendingCallList, assistantMessage, mcpBridge,
                onEvent, approveMutatingToolAsync, cancellationToken).ConfigureAwait(false);

            foreach (var execResult in batchResults)
            {
                toolResultBlocks.Add(new JsonObject
                {
                    ["type"] = "tool_result",
                    ["tool_use_id"] = execResult.ToolCall.CallId,
                    ["content"] = execResult.ResultJson,
                    ["is_error"] = execResult.IsError
                });
            }

            messages.Add(new JsonObject
            {
                ["role"] = "assistant",
                ["content"] = assistantContentBlocks
            });
            messages.Add(new JsonObject
            {
                ["role"] = "user",
                ["content"] = toolResultBlocks
            });

            TryInjectSteeringMessages(request, session, messages, "anthropic", onEvent);
        }
    }

    private async Task RunGeminiLoopAsync(
        AgentSessionRecord session,
        AgentTurnRequest request,
        ModelProfile profile,
        string? apiKey,
        string modelId,
        string systemPrompt,
        AgentMessageRecord assistantMessage,
        string turnId,
        string traceId,
        string agentId,
        AgentPermissionMode permissionMode,
        ExternalMcpStdioBridge? mcpBridge,
        IReadOnlyList<ExternalMcpToolDescriptor> mcpTools,
        Action<AgentStreamEvent> onEvent,
        Func<AgentToolCallRecord, CancellationToken, Task<bool>>? approveMutatingToolAsync,
        CancellationToken cancellationToken)
    {
        var endpoint = BuildGeminiEndpoint(profile.BaseUrl, modelId);
        var declarations = _toolBridge.BuildGeminiFunctionDeclarations(CreateToolBridgeContext(request));
        AppendContextToolsForGemini(declarations, session, request);
        AppendSkillToolsForGemini(declarations, request);
        AppendStagePatchToolForGemini(declarations, request);
        AppendFormationProposeToolForGemini(declarations, request);
        AppendWorkflowToolsForGemini(declarations, request);
        AppendSubagentToolsForGemini(declarations);
        AppendExternalMcpToolsForGemini(declarations, mcpTools);
        RestrictDispatchTools(declarations);
        var contents = BuildGeminiContents(session, request);
        var systemPromptTokens = EstimateTokenCount(systemPrompt);
        var progress = new ProviderProgress(profile.ProviderKind);
        var compactionState = new MidLoopCompactionState();

        for (var round = 0; round <= _maxToolRounds; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var allowTools = round < _maxToolRounds;
            if (!allowTools)
            {
                AppendToolLimitSummaryMessage(contents, "gemini");
            }

            var toolsSchemaTokens = 0;
            JsonObject BuildPayload(JsonArray currentContents)
            {
                var p = new JsonObject
                {
                    ["systemInstruction"] = new JsonObject
                    {
                        ["parts"] = new JsonArray
                        {
                            new JsonObject { ["text"] = systemPrompt }
                        }
                    },
                    ["contents"] = currentContents.DeepClone()
                };

                if (allowTools && declarations.Count > 0)
                {
                    var declarationsClone = declarations.DeepClone();
                    toolsSchemaTokens = EstimateTokenCount(declarationsClone.ToJsonString());
                    p["tools"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["functionDeclarations"] = declarationsClone
                        }
                    };
                }
                else
                {
                    toolsSchemaTokens = 0;
                }

                return p;
            }

            var modelTurnParts = new JsonArray();
            var functionCalls = new List<(string CallId, string Name, string ArgsJson)>();
            var roundText = new StringBuilder();
            var roundReasoning = new StringBuilder();
            var sawDone = false;
            string? finishReason = null;
            int? roundInputTokens = null, roundOutputTokens = null, roundTotalTokens = null;

            await ExecuteRoundWithContextRecoveryAsync(
                session, profile, modelId, turnId, contents, "gemini",
                systemPromptTokens, allowTools && declarations.Count > 0 ? EstimateTokenCount(declarations.ToJsonString()) : 0,
                skipSystemRoleInEstimate: false, compactionState, onEvent, BuildPayload,
                resetRoundState: () =>
                {
                    modelTurnParts.Clear();
                    functionCalls.Clear();
                    roundText.Clear();
                    roundReasoning.Clear();
                    sawDone = false;
                    finishReason = null;
                    roundInputTokens = roundOutputTokens = roundTotalTokens = null;
                },
                sendAndReadAsync: async payload =>
                {
                    using var response = await SendAsync(
                        () =>
                        {
                            var req = CreateJsonPostRequest(endpoint, payload, profile.ExtraHeadersJson);
                            if (!string.IsNullOrWhiteSpace(apiKey))
                            {
                                req.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);
                            }

                            return req;
                        },
                        apiKey,
                        cancellationToken,
                        progress).ConfigureAwait(false);
                    await ReadSseStreamAsync(
                        response,
                        (eventName, data) =>
                        {
                            if (string.Equals(data, "[DONE]", StringComparison.Ordinal))
                            {
                                sawDone = true;
                                return;
                            }

                            using var doc = JsonDocument.Parse(data);
                            var root = doc.RootElement;
                            progress.Observe(root, eventName);
                            if (root.TryGetProperty("error", out var err))
                            {
                                throw progress.StreamFailure(ExtractErrorMessage(err));
                            }

                            ReadReportedModel(root, "modelVersion", assistantMessage);
                            if (root.TryGetProperty("promptFeedback", out var feedback)
                                && TryGetString(feedback, "blockReason", out var blockReason))
                            {
                                throw new InvalidOperationException($"Gemini 请求被拦截（blockReason={blockReason}）。");
                            }

                            if (root.TryGetProperty("usageMetadata", out var usageMeta) && usageMeta.ValueKind == JsonValueKind.Object)
                            {
                                if (TryReadInt32(usageMeta, "promptTokenCount", out var pt))
                                {
                                    roundInputTokens = pt;
                                }

                                var hasCandidates = TryReadInt32(usageMeta, "candidatesTokenCount", out var candTokens);
                                var hasThoughts = TryReadInt32(usageMeta, "thoughtsTokenCount", out var thoughtTokens);
                                if (hasCandidates || hasThoughts)
                                {
                                    roundOutputTokens = candTokens + thoughtTokens;
                                }

                                if (TryReadInt32(usageMeta, "totalTokenCount", out var tt))
                                {
                                    roundTotalTokens = tt;
                                }
                            }

                            if (!root.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() == 0)
                            {
                                return;
                            }

                            var candidate = candidates[0];
                            if (TryGetString(candidate, "finishReason", out var fr))
                            {
                                finishReason = fr;
                            }

                            if (!candidate.TryGetProperty("content", out var content)
                                || !content.TryGetProperty("parts", out var parts)
                                || parts.ValueKind != JsonValueKind.Array)
                            {
                                return;
                            }

                            foreach (var part in parts.EnumerateArray())
                            {
                                var isThought = part.TryGetProperty("thought", out var thoughtProp)
                                    && thoughtProp.ValueKind == JsonValueKind.True;

                                if (TryGetString(part, "text", out var text))
                                {
                                    if (isThought)
                                    {
                                        roundReasoning.Append(text);
                                        assistantMessage.ReasoningContent += text;
                                        EmitDelta(onEvent, session.SessionId, turnId, AgentStreamEventKind.ReasoningDelta, text);
                                    }
                                    else
                                    {
                                        roundText.Append(text);
                                        assistantMessage.Content += text;
                                        EmitDelta(onEvent, session.SessionId, turnId, AgentStreamEventKind.TextDelta, text);
                                    }
                                }

                                if (part.TryGetProperty("functionCall", out var fnCall) && fnCall.ValueKind == JsonValueKind.Object)
                                {
                                    var partNode = JsonNode.Parse(part.GetRawText());
                                    if (partNode is not null)
                                    {
                                        modelTurnParts.Add(partNode);
                                    }

                                    var name = TryGetString(fnCall, "name", out var fnName) ? fnName : string.Empty;
                                    var argsJson = fnCall.TryGetProperty("args", out var argsProp)
                                        ? argsProp.GetRawText()
                                        : "{}";
                                    var callId = "gem_" + Guid.NewGuid().ToString("N")[..12];
                                    functionCalls.Add((callId, name, argsJson));
                                }
                            }
                        },
                        cancellationToken,
                        progress).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);

            var estimatedMessagesTokens = EstimateMessagesTokens(contents, skipSystemRole: false);
            var estimatedOutputTokens = EstimateTokenCount(roundText.ToString())
                + EstimateTokenCount(roundReasoning.ToString())
                + EstimateGeminiToolCallsTokens(functionCalls);
            RecordAndEmitContextUsage(
                session, profile, modelId, turnId, assistantMessage, onEvent,
                roundInputTokens, roundOutputTokens, roundTotalTokens,
                systemPromptTokens, toolsSchemaTokens, estimatedMessagesTokens, estimatedOutputTokens);

            if (!allowTools || functionCalls.Count == 0)
            {
                ValidateRoundOutcome(
                    roundText.Length > 0,
                    hasToolCalls: false,
                    sawStreamEnd: sawDone || string.Equals(finishReason, "STOP", StringComparison.OrdinalIgnoreCase),
                    stopReason: finishReason,
                    providerLabel: "Gemini",
                    progress: progress);
                if (allowTools && TryInjectSteeringMessages(
                    request,
                    session,
                    contents,
                    "gemini",
                    onEvent,
                    () =>
                    {
                        if (roundText.Length > 0)
                        {
                            contents.Add(new JsonObject
                            {
                                ["role"] = "model",
                                ["parts"] = new JsonArray
                                {
                                    new JsonObject { ["text"] = roundText.ToString() }
                                }
                            });
                        }
                    }))
                {
                    continue;
                }
                break;
            }

            var userResponseParts = new JsonArray();
            var batchResults = await ExecuteToolBatchAsync(
                session, request, turnId, traceId, agentId, permissionMode,
                functionCalls, assistantMessage, mcpBridge,
                onEvent, approveMutatingToolAsync, cancellationToken).ConfigureAwait(false);

            for (var idx = 0; idx < functionCalls.Count; idx++)
            {
                var name = functionCalls[idx].Name;
                var execResult = batchResults[idx];

                JsonNode responseContent;
                try
                {
                    responseContent = JsonNode.Parse(execResult.ResultJson) ?? JsonValue.Create(execResult.ResultJson)!;
                }
                catch (JsonException)
                {
                    responseContent = JsonValue.Create(execResult.ResultJson)!;
                }

                userResponseParts.Add(new JsonObject
                {
                    ["functionResponse"] = new JsonObject
                    {
                        ["name"] = name,
                        ["response"] = new JsonObject
                        {
                            ["result"] = responseContent
                        }
                    }
                });
            }

            contents.Add(new JsonObject
            {
                ["role"] = "model",
                ["parts"] = modelTurnParts
            });
            contents.Add(new JsonObject
            {
                ["role"] = "user",
                ["parts"] = userResponseParts
            });

            TryInjectSteeringMessages(request, session, contents, "gemini", onEvent);
        }
    }

    private async Task<GatewayToolExecutionResult> ExecuteToolWithEventsAsync(
        AgentSessionRecord session,
        AgentTurnRequest request,
        string turnId,
        string traceId,
        string agentId,
        string projectPath,
        AgentPermissionMode permissionMode,
        string toolName,
        string argumentsJson,
        string callId,
        AgentMessageRecord assistantMessage,
        ExternalMcpStdioBridge? mcpBridge,
        Action<AgentStreamEvent> onEvent,
        Func<AgentToolCallRecord, CancellationToken, Task<bool>>? approveMutatingToolAsync,
        CancellationToken cancellationToken)
    {
        var isMutating = ResolveIsToolMutating(toolName, mcpBridge);
        var startedRecord = new AgentToolCallRecord
        {
            CallId = callId,
            ToolName = toolName,
            ArgumentsJson = string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson,
            Status = "running",
            IsMutating = isMutating
        };

        onEvent(new AgentStreamEvent
        {
            SessionId = session.SessionId,
            TurnId = turnId,
            Kind = AgentStreamEventKind.ToolCallStarted,
            ToolCall = startedRecord
        });

        if (isMutating
            && DispatchReadScope.Current.Value is null // Workspace-wide checkpoints exceed a file-scoped task.
            && permissionMode != AgentPermissionMode.ReadOnly
            && s_ambientBeforeMutatingTool.Value is { } beforeMutatingAsync)
        {
            await beforeMutatingAsync(startedRecord, cancellationToken).ConfigureAwait(false);
        }

        var result = await ExecuteToolCoreAsync(
            session, request, traceId, agentId, projectPath, permissionMode,
            toolName, argumentsJson, callId, mcpBridge, approveMutatingToolAsync, cancellationToken).ConfigureAwait(false);

        assistantMessage.ToolCalls.Add(result.ToolCall);
        onEvent(new AgentStreamEvent
        {
            SessionId = session.SessionId,
            TurnId = turnId,
            Kind = AgentStreamEventKind.ToolCallFinished,
            ToolCall = result.ToolCall
        });

        return result;
    }

    private async Task<GatewayToolExecutionResult> ExecuteToolCoreAsync(
        AgentSessionRecord session,
        AgentTurnRequest request,
        string traceId,
        string agentId,
        string projectPath,
        AgentPermissionMode permissionMode,
        string toolName,
        string argumentsJson,
        string callId,
        ExternalMcpStdioBridge? mcpBridge,
        Func<AgentToolCallRecord, CancellationToken, Task<bool>>? approveMutatingToolAsync,
        CancellationToken cancellationToken)
    {
        if (DispatchReadScope.Current.Value is { } scope && !scope.AllowsTool(toolName))
            return new GatewayToolExecutionResult
            {
                IsError = true,
                ToolCall = new AgentToolCallRecord { CallId = callId, ToolName = toolName, Status = "rejected", ErrorCode = "TASK_SCOPE_DENIED", ResultSummary = "任务卡未授权该工具。" },
                ResultJson = """{"status":"rejected","errorCode":"TASK_SCOPE_DENIED"}"""
            };
        var rulesSnapshot = SnapshotPermissionRules(request);

        if (IsScopedContextTool(toolName))
        {
            var normalizedArgs = string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson;
            var ruleDecision = ToolPermissionRuleEngine.Evaluate(rulesSnapshot, toolName, toolName, normalizedArgs);
            if (DispatchReadScope.Current.Value is { } readScope)
                ruleDecision = readScope.HandoffCallDecision(toolName, normalizedArgs, ruleDecision);
            if (ruleDecision == PermissionDecisionKind.Deny)
            {
                var denied = new AgentToolCallRecord
                {
                    CallId = callId,
                    ToolName = toolName,
                    ArgumentsJson = normalizedArgs,
                    Status = "rejected",
                    ErrorCode = "PERMISSION_DENIED",
                    ResultSummary = $"Context tool '{toolName}' rejected by permission rule.",
                    IsMutating = false
                };
                return new GatewayToolExecutionResult
                {
                    ToolCall = denied,
                    IsError = true,
                    ResultJson = JsonSerializer.Serialize(new { status = "rejected", errorCode = "PERMISSION_DENIED", error = denied.ResultSummary })
                };
            }

            if (ruleDecision == PermissionDecisionKind.Ask)
            {
                var pending = new AgentToolCallRecord
                {
                    CallId = callId,
                    ToolName = toolName,
                    ArgumentsJson = normalizedArgs,
                    Status = "running",
                    IsMutating = false
                };
                var approved = approveMutatingToolAsync is not null
                    && await approveMutatingToolAsync(pending, cancellationToken).ConfigureAwait(false);
                if (!approved || DispatchReadScope.Current.Value?.HandoffCallDecision(toolName, normalizedArgs, null) == PermissionDecisionKind.Deny)
                {
                    pending.Status = "rejected";
                    pending.ErrorCode = "USER_REJECTED";
                    pending.ResultSummary = "Context tool call was not approved.";
                    return new GatewayToolExecutionResult
                    {
                        ToolCall = pending,
                        IsError = true,
                        ResultJson = JsonSerializer.Serialize(new { status = "rejected", errorCode = "USER_REJECTED", error = pending.ResultSummary })
                    };
                }
            }

            return ExecuteScopedContextTool(session, request, toolName, argumentsJson, callId, cancellationToken);
        }

        if (IsScopedSkillTool(toolName))
        {
            return await ExecuteSkillToolAsync(
                request, toolName, argumentsJson, callId, rulesSnapshot, approveMutatingToolAsync, cancellationToken).ConfigureAwait(false);
        }

        if (IsStagePatchTool(toolName))
        {
            return await ExecuteStagePatchToolAsync(
                request, argumentsJson, callId, rulesSnapshot, approveMutatingToolAsync, cancellationToken).ConfigureAwait(false);
        }

        if (IsFormationProposeTool(toolName))
        {
            return await ExecuteFormationProposeToolAsync(
                session, request, argumentsJson, callId, rulesSnapshot, approveMutatingToolAsync, cancellationToken).ConfigureAwait(false);
        }

        if (IsWorkflowTool(toolName))
        {
            return await ExecuteWorkflowToolAsync(
                request, toolName, argumentsJson, callId, rulesSnapshot, approveMutatingToolAsync, cancellationToken).ConfigureAwait(false);
        }

        if (IsSubagentTool(toolName))
        {
            return await ExecuteSubagentToolAsync(toolName, argumentsJson, callId, cancellationToken).ConfigureAwait(false);
        }

        if (mcpBridge is not null && mcpBridge.TryGetTool(toolName, out _))
        {
            return await mcpBridge.InvokeToolAsync(
                toolName,
                argumentsJson,
                callId,
                projectPath,
                permissionMode,
                rulesSnapshot,
                approveMutatingToolAsync,
                cancellationToken).ConfigureAwait(false);
        }

        return await _toolBridge.ExecuteToolAsync(
            toolName,
            argumentsJson,
            callId,
            projectPath,
            permissionMode,
            agentId,
            FormationWorkspaceScopeGuard.GetCurrentActorScope().SessionId ?? session.SessionId,
            traceId,
            approveMutatingToolAsync,
            rulesSnapshot,
            cancellationToken).ConfigureAwait(false);
    }

    private static ToolBridgeContext CreateToolBridgeContext(AgentTurnRequest request)
    {
        var isUnityProject = !string.IsNullOrWhiteSpace(request.ProjectPath)
            && Directory.Exists(Path.Combine(request.ProjectPath, "Assets"))
            && Directory.Exists(Path.Combine(request.ProjectPath, "ProjectSettings"));
        return new ToolBridgeContext(
            IsGeneralWorkspace: request.IsGeneralWorkspace,
            IsUnityProject: isUnityProject,
            UnityPluginEnabled: request.UnityPluginEnabled,
            FormationPluginEnabled: request.FormationPluginEnabled,
            ToolExposeMode: string.IsNullOrWhiteSpace(request.ToolExposeMode) ? "adaptive" : request.ToolExposeMode,
            ReadOnly: request.PermissionMode == AgentPermissionMode.ReadOnly);
    }

    private static int? InferContextWindowTokens(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return 128_000;
        }

        var normalized = modelId.Trim();
        var slashIdx = normalized.LastIndexOf('/');
        if (slashIdx >= 0 && slashIdx < normalized.Length - 1)
        {
            normalized = normalized[(slashIdx + 1)..];
        }

        if (normalized.StartsWith("claude", StringComparison.OrdinalIgnoreCase))
        {
            return 200_000;
        }

        if (normalized.StartsWith("gemini", StringComparison.OrdinalIgnoreCase))
        {
            return 1_000_000;
        }

        if (normalized.StartsWith("gpt-5", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("o3", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("o4", StringComparison.OrdinalIgnoreCase))
        {
            return 200_000;
        }

        if (normalized.StartsWith("gpt-4", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("deepseek", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("qwen", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("glm", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("kimi", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("minimax", StringComparison.OrdinalIgnoreCase))
        {
            return 128_000;
        }

        return 128_000;
    }

    private sealed class MidLoopCompactionState
    {
        public bool HasCompacted { get; set; }
    }

    private static async Task ExecuteRoundWithContextRecoveryAsync(
        AgentSessionRecord session,
        ModelProfile profile,
        string modelId,
        string turnId,
        JsonArray messages,
        string providerFormat,
        int systemPromptTokens,
        int toolsSchemaTokens,
        bool skipSystemRoleInEstimate,
        MidLoopCompactionState compactionState,
        Action<AgentStreamEvent> onEvent,
        Func<JsonArray, JsonObject> buildPayload,
        Action resetRoundState,
        Func<JsonObject, Task> sendAndReadAsync,
        CancellationToken cancellationToken)
    {
        PruneHistoricalToolOutputs(messages, providerFormat);

        if (!compactionState.HasCompacted)
        {
            var (windowTokens, _) = ResolveContextWindowTokens(profile, modelId);
            var estMessages = EstimateMessagesTokens(messages, skipSystemRole: skipSystemRoleInEstimate);
            var estTotal = systemPromptTokens + toolsSchemaTokens + estMessages;
            if (windowTokens > 0 && estTotal >= windowTokens * 0.95)
            {
                if (CompactMessagesInLoop(messages, providerFormat))
                {
                    compactionState.HasCompacted = true;
                    onEvent(new AgentStreamEvent
                    {
                        SessionId = session.SessionId,
                        TurnId = turnId,
                        Kind = AgentStreamEventKind.Status,
                        Text = "上下文占用接近上限（>= 95%），已自动压缩早期消息并继续。"
                    });
                }
            }
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            resetRoundState();
            var payload = buildPayload(messages);
            try
            {
                await sendAndReadAsync(payload).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt == 0 && !compactionState.HasCompacted && IsContextLengthExceededException(ex))
            {
                if (!CompactMessagesInLoop(messages, providerFormat))
                {
                    throw;
                }

                compactionState.HasCompacted = true;
                onEvent(new AgentStreamEvent
                {
                    SessionId = session.SessionId,
                    TurnId = turnId,
                    Kind = AgentStreamEventKind.Status,
                    Text = "触发上下文长度上限恢复，已压缩早期消息并重试当前轮次。"
                });
            }
        }
    }

    private static void RecordAndEmitContextUsage(
        AgentSessionRecord session,
        ModelProfile profile,
        string modelId,
        string turnId,
        AgentMessageRecord assistantMessage,
        Action<AgentStreamEvent> onEvent,
        int? inputTokens,
        int? outputTokens,
        int? totalTokens,
        int systemPromptTokens = 0,
        int toolsSchemaTokens = 0,
        int estimatedMessagesTokens = 0,
        int estimatedOutputTokens = 0,
        double? reportedCostUsd = null)
    {
        var usage = BuildAgentContextUsage(
            profile.ProviderKind.ToString(),
            modelId,
            inputTokens ?? 0,
            outputTokens ?? 0,
            totalTokens ?? 0,
            systemPromptTokens,
            toolsSchemaTokens,
            estimatedMessagesTokens,
            estimatedOutputTokens,
            profile);

        usage.ModelId = assistantMessage.ModelId;
        usage.CostUsd = reportedCostUsd;
        usage.ReportedInputTokens = inputTokens;
        usage.ReportedOutputTokens = outputTokens;
        usage.ReportedTotalTokens = totalTokens;
        assistantMessage.Usage = usage;
        onEvent(new AgentStreamEvent
        {
            SessionId = session.SessionId,
            TurnId = turnId,
            Kind = AgentStreamEventKind.ContextUsageUpdated,
            Usage = usage
        });
    }

    private static bool TryReadInt32(JsonElement element, string propertyName, out int value)
    {
        value = 0;
        return element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(propertyName, out var prop)
            && prop.ValueKind == JsonValueKind.Number
            && prop.TryGetInt32(out value);
    }

    private async Task<HttpResponseMessage> SendAsync(
        Func<HttpRequestMessage> requestFactory,
        string? apiKey,
        CancellationToken cancellationToken,
        ProviderProgress? progress = null)
    {
        const int maxAttempts = 3;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            using var httpRequest = requestFactory();
            if (progress is not null) progress.Requests++;
            using var headerTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            headerTimeoutCts.CancelAfter(RequestHeaderTimeout);
            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(
                    httpRequest,
                    HttpCompletionOption.ResponseHeadersRead,
                    headerTimeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && headerTimeoutCts.IsCancellationRequested)
            {
                var message = $"模型服务响应超时（等待响应头超过 {RequestHeaderTimeout.TotalSeconds:0}s）。";
                throw progress is not null
                    ? progress.StreamFailure(message, ex)
                    : new TimeoutException(message, ex);
            }

            if (progress != null) progress.Status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                return response;
            }

            var statusCode = (int)response.StatusCode;
            using var failedResponse = response;
            string body = string.Empty;
            try
            {
                body = await response.Content.ReadAsStringAsync(headerTimeoutCts.Token).ConfigureAwait(false);
                if (progress is not null && statusCode is 429 or >= 500 and < 600)
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        progress.ObserveUsage(doc.RootElement);
                        if (doc.RootElement.TryGetProperty("error", out var error)) progress.CheckError(error);
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or HttpRequestException) { }
            progress?.CheckStatus(statusCode);
            if (attempt < maxAttempts - 1 && statusCode is 429 or 502 or 503)
            {
                var delay = ResolveRetryDelay(response, attempt);
                response.Dispose();
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }

                continue;
            }

            var snippet = RedactSecret(body.Length > 600 ? body[..600] : body, apiKey);
            throw new ProviderHttpFailure($"LLM API returned HTTP {statusCode}: {snippet}", response.StatusCode);
        }

        throw new InvalidOperationException("Unreachable retry loop exit.");
    }

    private static TimeSpan ResolveRetryDelay(HttpResponseMessage response, int attempt)
    {
        var maxDelay = TimeSpan.FromSeconds(5);
        TimeSpan delay;
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
        {
            delay = delta;
        }
        else if (retryAfter?.Date is { } date)
        {
            var computed = date - DateTimeOffset.UtcNow;
            delay = computed > TimeSpan.Zero ? computed : TimeSpan.FromMilliseconds(500 * (1 << attempt));
        }
        else
        {
            delay = TimeSpan.FromMilliseconds(500 * (1 << attempt));
        }

        if (delay > maxDelay)
        {
            return maxDelay;
        }

        return delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
    }

    private static async Task ReadSseStreamAsync(
        HttpResponseMessage response,
        Action<string, string> onEventData,
        CancellationToken cancellationToken,
        ProviderProgress? progress = null)
    {
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idleCts.CancelAfter(StreamIdleTimeout);
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(idleCts.Token).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            var currentEvent = string.Empty;
            var dataLines = new List<string>();

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                idleCts.CancelAfter(StreamIdleTimeout);
                var line = await reader.ReadLineAsync(idleCts.Token).ConfigureAwait(false);
                if (line is null)
                {
                    FlushEvent(currentEvent, dataLines, onEventData);
                    break;
                }

                if (line.Length == 0)
                {
                    FlushEvent(currentEvent, dataLines, onEventData);
                    currentEvent = string.Empty;
                    dataLines.Clear();
                    continue;
                }

                if (line.StartsWith(":", StringComparison.Ordinal))
                {
                    continue;
                }

                if (line.StartsWith("event:", StringComparison.OrdinalIgnoreCase))
                {
                    currentEvent = line[6..].Trim();
                }
                else if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    var payload = line[5..];
                    if (payload.StartsWith(" ", StringComparison.Ordinal))
                    {
                        payload = payload[1..];
                    }

                    dataLines.Add(payload);
                }
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && idleCts.IsCancellationRequested)
        {
            var message = $"模型流式响应空闲超时（超过 {StreamIdleTimeout.TotalSeconds:0}s 未收到新数据）。";
            throw progress is not null
                ? progress.StreamFailure(message, ex)
                : new TimeoutException(message, ex);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException && progress?.Status is not null && !cancellationToken.IsCancellationRequested)
        {
            throw progress.StreamFailure(ex.Message, ex);
        }
    }

    private static void FlushEvent(
        string eventName,
        List<string> dataLines,
        Action<string, string> onEventData)
    {
        if (dataLines.Count == 0)
        {
            return;
        }

        var combined = string.Join("\n", dataLines).Trim();
        if (combined.Length > 0)
        {
            onEventData(eventName, combined);
        }
    }

    private static HttpRequestMessage CreateJsonPostRequest(
        string endpoint,
        JsonObject body,
        string? extraHeadersJson)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };

        if (!string.IsNullOrWhiteSpace(extraHeadersJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(extraHeadersJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (string.IsNullOrWhiteSpace(prop.Name)
                            || string.Equals(prop.Name, "Content-Type", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var value = prop.Value.ValueKind == JsonValueKind.String
                            ? prop.Value.GetString()
                            : prop.Value.ToString();
                        if (!string.IsNullOrEmpty(value))
                        {
                            request.Headers.TryAddWithoutValidation(prop.Name, value);
                        }
                    }
                }
            }
            catch (JsonException)
            {
            }
        }

        return request;
    }

    internal static string BuildSystemPrompt(ModelProfile profile, AgentTurnRequest request, bool hasSubagentDispatcher = false)
    {
        var sb = new StringBuilder();
        var isUnityProject = !string.IsNullOrWhiteSpace(request.ProjectPath)
            && Directory.Exists(Path.Combine(request.ProjectPath, "Assets"))
            && Directory.Exists(Path.Combine(request.ProjectPath, "ProjectSettings"));

        if (request.IsGeneralWorkspace)
        {
            sb.AppendLine("You are the BDTool Studio AI assistant operating in a flexible, workspace-free general conversation.");
            sb.AppendLine("You can directly analyze attached images, inspect uploaded or linked files and folders, and use context__list / context__read / context__search tools to explore any connected paths.");
        }
        else if (isUnityProject)
        {
            sb.Append("You are the BDTool Unity AI assistant operating within the project at: ");
            sb.Append(request.ProjectPath);
            sb.AppendLine(". Use the available BDTool tools to inspect and modify the project accurately, and report verified results.");
        }
        else
        {
            sb.Append("You are the BDTool Studio AI assistant operating with working directory: ");
            sb.Append(request.ProjectPath);
            sb.AppendLine(". You can inspect files, folders, code, and attached images accurately using the available tools and report verified results.");
        }

        if (!string.IsNullOrWhiteSpace(profile.SystemPrompt))
        {
            sb.AppendLine();
            sb.AppendLine(profile.SystemPrompt.Trim());
        }

        if (request.FormationPluginEnabled)
        {
            sb.AppendLine();
            sb.AppendLine("Subagent Role Constraint Guidance (RolePresetCatalog):");
            sb.AppendLine("You are coordinating a multi-agent workspace where the Formation plugin is active. Do NOT treat role presets as your own personal chat persona; instead use them as subagent role constraints when calling formation__propose(roleConstraint) or subagent__dispatch(role):");
            foreach (var preset in RolePresetCatalog.ListAll())
            {
                sb.Append("- ").Append(preset.Id).Append(" (").Append(preset.Label).Append("): ").AppendLine(preset.Description);
            }
            sb.AppendLine("When a task benefits from multiple specialized or parallel agents, call formation__propose(objective, summary, seats, tasks) to propose a structured formation plan.");
        }
        else if (!string.IsNullOrWhiteSpace(request.RolePresetId)
            && RolePresetCatalog.FindById(request.RolePresetId) is { } rolePreset)
        {
            sb.AppendLine();
            sb.AppendLine(rolePreset.SystemPromptAppendix);
        }

        if (request.ReferencedAssets.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Referenced project assets:");
            foreach (var asset in request.ReferencedAssets.Where(a => !string.IsNullOrWhiteSpace(a)))
            {
                sb.Append("- ").AppendLine(asset.Trim());
            }
        }

        if (request.LinkedPaths.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Connected external files/folders in this conversation (inspectable with context__list / context__read / context__search):");
            foreach (var linked in request.LinkedPaths.Where(p => !string.IsNullOrWhiteSpace(p)))
            {
                sb.Append("- ").AppendLine(linked.Trim());
            }
        }

        if (hasSubagentDispatcher)
        {
            sb.AppendLine();
            sb.AppendLine("Workbench multi-seat subagent dispatch is active: you may call subagent__dispatch(prompt, seatId?, role?, formationId?, taskId?, async?) to delegate an isolated subtask turn to a formation/group seat or workspace worker (set async=true for parallel execution and monitor with subagent__status, subagent__wait, subagent__cancel).");
            if (s_ambientSubagentBridge.Value is not null)
            {
                sb.AppendLine("For a new delegation send taskCard and only necessary facts; explicitly separate read/write scope. Reserve freshContext=false for continuation of the same task. Recommend a model in the card; honor the operator's selected model override. Use deterministic checks where possible and independent review for consequential writes or conflicting evidence. Execution completion does not imply acceptance.");
                sb.AppendLine("For an authorized multi-batch task, a batch boundary is a checkpoint. Dispatch the next independent work before reporting progress, or register a durable handoff for the next read-only batch and confirm its receipt. If only waiting for results, register subagent__wait with notifyOnCompletion=true. Do not report a plan as running. On recovery, inspect existing dispatch and handoff IDs before retrying. Stop when the objective is met, a human decision is required, or no authorized work can proceed.");
            }
        }

        if (request.WorkflowPluginEnabled && HasScopedWorkflowSupport)
        {
            sb.AppendLine();
            sb.AppendLine("Execution ownership & deterministic workflows (bdtool.workflow): By default, drive interactive/context-heavy engineering tasks (e.g. performance tuning, iterative debugging, profiling/benchmark loops) directly from this main conversation using workspace/unity tools and subagent__dispatch for parallel subtasks or independent review. Use deterministic workflow__* pipelines only when an explicit multi-step state machine is needed: call workflow__catalog to inspect templates (execute-gate-review, plan-execute-gate-review, unity-safe-change, readonly-explore-approve, parallel-code-worktree — prefer execute-gate-review when a concrete plan already exists to skip redundant planning), workflow__start(workflowId, objective) to launch a run, workflow__wait(runId, notifyOnCompletion=true) for event-driven wakeup instead of blind polling, workflow__handoff(runId, reason?) to non-destructively pause a running workflow and take over with its modified files and progress, and workflow__status / workflow__list / workflow__retry / workflow__cancel to monitor or manage runs. Human approval and merge gates are confirmed by the user in the UI.");
        }

        if (string.Equals(request.ToolExposeMode, "adaptive", StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine();
            sb.AppendLine("Adaptive tool exposure is active: use operations__find to search additional catalog tools on demand and operations__invoke or operations__batch to run them.");
        }

        if (request.EnableSkillTool)
        {
            sb.AppendLine();
            sb.AppendLine("Skills can be discovered and read on demand via skill__list and skill__read (SKILL.md and skill reference files).");
        }

        if (request.IncludeProjectRules)
        {
            var personalRulesPath = Path.Combine(BDToolDataPaths.ResolveDefaultDataDirectory(), "personal-rules.md");
            var personalRules = TryReadCappedText(personalRulesPath, 3000);
            if (!string.IsNullOrWhiteSpace(personalRules))
            {
                sb.AppendLine();
                sb.AppendLine("Personal Rules (personal-rules.md):");
                sb.AppendLine(personalRules);
            }

            if (!request.IsGeneralWorkspace
                && !string.IsNullOrWhiteSpace(request.ProjectPath)
                && Directory.Exists(request.ProjectPath))
            {
                var agentsMdPath = Path.Combine(request.ProjectPath, "AGENTS.md");
                var projectRules = TryReadCappedText(agentsMdPath, 6000);
                if (!string.IsNullOrWhiteSpace(projectRules))
                {
                    sb.AppendLine();
                    sb.AppendLine("Project Rules (AGENTS.md):");
                    sb.AppendLine(projectRules);
                }

                var skills = TryScanProjectSkills(request.ProjectPath, maxSkills: 12);
                if (skills.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("Available Project Skills:");
                    foreach (var (skillName, skillDesc) in skills)
                    {
                        sb.Append("- ").Append(skillName);
                        if (!string.IsNullOrWhiteSpace(skillDesc))
                        {
                            sb.Append(": ").Append(skillDesc);
                        }

                        sb.AppendLine();
                    }
                }
            }

            var teamServerInstructions = !request.IsGeneralWorkspace
                ? FileServerInstructionsStore.TryReadTeamInstructions(request.ProjectPath)
                : null;
            var personalServerInstructions = !string.IsNullOrWhiteSpace(request.PersonalServerInstructions)
                ? request.PersonalServerInstructions
                : FileServerInstructionsStore.TryReadPersonalInstructions(
                    string.IsNullOrWhiteSpace(request.WorkbenchStorageRoot) ? null : request.WorkbenchStorageRoot);
            var mergedServerInstructions = FileServerInstructionsStore.Merge(teamServerInstructions, personalServerInstructions);
            if (!string.IsNullOrWhiteSpace(mergedServerInstructions))
            {
                sb.AppendLine();
                sb.AppendLine("Server Instructions:");
                sb.AppendLine(mergedServerInstructions);
            }
        }

        var languageDirective = ReplyLanguagePolicy.BuildDirective(request.ReplyLanguage);
        if (!string.IsNullOrWhiteSpace(languageDirective))
        {
            sb.AppendLine();
            sb.AppendLine(languageDirective);
        }

        return sb.ToString().Trim();
    }

    internal static string BuildRestrictedSystemPrompt(ModelProfile profile, AgentTurnRequest request)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(profile.SystemPrompt))
        {
            sb.AppendLine(profile.SystemPrompt.Trim());
        }
        sb.Append("Use only the available tools. Read and fingerprint exact files in readScope. workspace__apply may write exact files in writeScope with permission and a lease. No nested delegation.");
        var languageDirective = ReplyLanguagePolicy.BuildDirective(request.ReplyLanguage);
        if (!string.IsNullOrWhiteSpace(languageDirective))
        {
            sb.AppendLine();
            sb.Append(languageDirective);
        }

        return sb.ToString().Trim();
    }

    private static string? TryReadCappedText(string path, int maxChars)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var content = File.ReadAllText(path, Encoding.UTF8).Trim();
            if (string.IsNullOrWhiteSpace(content))
            {
                return null;
            }

            return content.Length <= maxChars ? content : content[..maxChars];
        }
        catch
        {
            return null;
        }
    }

    private static List<(string Name, string Description)> TryScanProjectSkills(string projectPath, int maxSkills)
    {
        var result = new List<(string Name, string Description)>();
        try
        {
            var skillsRoot = Path.Combine(projectPath, ".agents", "skills");
            if (!Directory.Exists(skillsRoot))
            {
                return result;
            }

            foreach (var skillDir in Directory.EnumerateDirectories(skillsRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                if (result.Count >= maxSkills)
                {
                    break;
                }

                var skillMd = Path.Combine(skillDir, "SKILL.md");
                if (!File.Exists(skillMd))
                {
                    continue;
                }

                var dirName = Path.GetFileName(skillDir);
                var (name, desc) = ParseSkillFrontmatter(skillMd, dirName);
                result.Add((name, desc));
            }
        }
        catch
        {
        }

        return result;
    }

    private static (string Name, string Description) ParseSkillFrontmatter(string skillMdPath, string fallbackName)
    {
        var name = fallbackName;
        var description = string.Empty;
        try
        {
            var lines = File.ReadLines(skillMdPath, Encoding.UTF8).Take(60).ToList();
            var startIdx = -1;
            for (var i = 0; i < lines.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(lines[i]))
                {
                    continue;
                }

                if (lines[i].Trim() == "---")
                {
                    startIdx = i + 1;
                }

                break;
            }

            if (startIdx < 0)
            {
                return (name, description);
            }

            for (var i = startIdx; i < lines.Count; i++)
            {
                var line = lines[i];
                var trimmed = line.Trim();
                if (trimmed == "---")
                {
                    break;
                }

                var colonIdx = line.IndexOf(':');
                if (colonIdx <= 0)
                {
                    continue;
                }

                var key = line[..colonIdx].Trim().ToLowerInvariant();
                var val = line[(colonIdx + 1)..].Trim().Trim('"', '\'');
                if (key == "name" && !string.IsNullOrWhiteSpace(val))
                {
                    name = val;
                }
                else if (key == "description" && !string.IsNullOrWhiteSpace(val))
                {
                    description = val;
                }
            }
        }
        catch
        {
        }

        return (name, description);
    }

    private static JsonArray BuildOpenAiMessages(AgentSessionRecord session, AgentTurnRequest request, string systemPrompt)
    {
        var messages = new JsonArray
        {
            new JsonObject
            {
                ["role"] = "system",
                ["content"] = systemPrompt
            }
        };

        var history = CollectHistoryRecords(session, request);
        foreach (var (role, text, images) in history)
        {
            if (role == "user" && images.Count > 0)
            {
                var parts = new JsonArray
                {
                    new JsonObject { ["type"] = "text", ["text"] = text }
                };
                foreach (var img in images)
                {
                    if (TryReadImageBase64(img, out var mime, out var b64))
                    {
                        parts.Add(new JsonObject
                        {
                            ["type"] = "image_url",
                            ["image_url"] = new JsonObject
                            {
                                ["url"] = $"data:{mime};base64,{b64}"
                            }
                        });
                    }
                }
                messages.Add(new JsonObject
                {
                    ["role"] = role,
                    ["content"] = parts
                });
            }
            else
            {
                messages.Add(new JsonObject
                {
                    ["role"] = role,
                    ["content"] = text
                });
            }
        }

        return messages;
    }

    private static JsonArray BuildOpenAiResponsesInput(AgentSessionRecord session, AgentTurnRequest request)
    {
        var items = new JsonArray();
        foreach (var (role, text, images) in CollectHistoryRecords(session, request))
        {
            if (role == "user" && images.Count > 0)
            {
                var parts = new JsonArray
                {
                    new JsonObject { ["type"] = "input_text", ["text"] = text }
                };
                foreach (var img in images)
                {
                    if (TryReadImageBase64(img, out var mime, out var b64))
                    {
                        parts.Add(new JsonObject
                        {
                            ["type"] = "input_image",
                            ["image_url"] = $"data:{mime};base64,{b64}"
                        });
                    }
                }
                items.Add(new JsonObject
                {
                    ["role"] = role,
                    ["content"] = parts
                });
            }
            else
            {
                items.Add(new JsonObject
                {
                    ["role"] = role,
                    ["content"] = text
                });
            }
        }

        return items;
    }

    private static JsonArray BuildAnthropicMessages(AgentSessionRecord session, AgentTurnRequest request)
    {
        var messages = new JsonArray();
        foreach (var (role, text, images) in CollectHistoryRecords(session, request))
        {
            if (role == "user" && images.Count > 0)
            {
                var parts = new JsonArray();
                foreach (var img in images)
                {
                    if (TryReadImageBase64(img, out var mime, out var b64))
                    {
                        parts.Add(new JsonObject
                        {
                            ["type"] = "image",
                            ["source"] = new JsonObject
                            {
                                ["type"] = "base64",
                                ["media_type"] = mime,
                                ["data"] = b64
                            }
                        });
                    }
                }
                parts.Add(new JsonObject { ["type"] = "text", ["text"] = text });
                messages.Add(new JsonObject
                {
                    ["role"] = role,
                    ["content"] = parts
                });
            }
            else
            {
                messages.Add(new JsonObject
                {
                    ["role"] = role,
                    ["content"] = text
                });
            }
        }

        return messages;
    }

    private static JsonArray BuildGeminiContents(AgentSessionRecord session, AgentTurnRequest request)
    {
        var contents = new JsonArray();
        foreach (var (role, text, images) in CollectHistoryRecords(session, request))
        {
            var parts = new JsonArray
            {
                new JsonObject { ["text"] = text }
            };
            if (role == "user" && images.Count > 0)
            {
                foreach (var img in images)
                {
                    if (TryReadImageBase64(img, out var mime, out var b64))
                    {
                        parts.Add(new JsonObject
                        {
                            ["inlineData"] = new JsonObject
                            {
                                ["mimeType"] = mime,
                                ["data"] = b64
                            }
                        });
                    }
                }
            }
            contents.Add(new JsonObject
            {
                ["role"] = string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase) ? "model" : "user",
                ["parts"] = parts
            });
        }

        return contents;
    }

    private static List<(string Role, string Text, IReadOnlyList<AgentAttachmentInput> Images)> CollectHistoryRecords(
        AgentSessionRecord session,
        AgentTurnRequest request)
    {
        var list = new List<(string Role, string Text, IReadOnlyList<AgentAttachmentInput> Images)>();
        for (var i = 0; i < session.Messages.Count; i++)
        {
            var msg = session.Messages[i];
            var isLast = i == session.Messages.Count - 1;
            var msgAttachments = msg.Attachments is { Count: > 0 }
                ? msg.Attachments
                : (isLast && string.Equals(msg.Role, "user", StringComparison.OrdinalIgnoreCase) && string.Equals(msg.Content, request.Prompt, StringComparison.Ordinal)
                    ? request.Attachments
                    : Array.Empty<AgentAttachmentInput>() as IReadOnlyList<AgentAttachmentInput>);

            var role = string.Equals(msg.Role, "assistant", StringComparison.OrdinalIgnoreCase)
                ? "assistant"
                : "user";

            if (role == "assistant")
            {
                var isCancelled = string.Equals(msg.ErrorMessage, "Turn cancelled.", StringComparison.OrdinalIgnoreCase);
                if (string.IsNullOrWhiteSpace(msg.Content))
                {
                    if (!string.IsNullOrWhiteSpace(msg.ErrorMessage) || msg.ToolCalls.Count > 0)
                    {
                        var summaryParts = new List<string>();
                        if (msg.ToolCalls.Count > 0)
                        {
                            var toolNames = msg.ToolCalls
                                .Select(t => t.ToolName)
                                .Where(n => !string.IsNullOrWhiteSpace(n))
                                .Distinct(StringComparer.Ordinal)
                                .Take(6)
                                .ToList();
                            if (toolNames.Count > 0)
                            {
                                summaryParts.Add($"[已执行工具: {string.Join(", ", toolNames)}]");
                            }
                        }

                        summaryParts.Add(isCancelled ? "[上一轮输出已被用户中止]" : "[上一轮输出异常中断]");
                        list.Add(("assistant", string.Join(" ", summaryParts), Array.Empty<AgentAttachmentInput>()));
                    }
                    continue;
                }

                var assistantText = isCancelled
                    ? msg.Content + "\n[注：此回复在中途被用户中止]"
                    : msg.Content;
                list.Add(("assistant", assistantText, Array.Empty<AgentAttachmentInput>()));
                continue;
            }

            if (string.IsNullOrWhiteSpace(msg.Content) && msgAttachments.Count == 0)
            {
                continue;
            }

            var images = msgAttachments
                .Where(a => string.Equals(a.Kind, "image", StringComparison.OrdinalIgnoreCase))
                .ToList();
            var text = BuildUserTextWithAttachments(msg.Content, msgAttachments);
            list.Add(("user", text, images));
        }

        if (list.Count == 0
            || !string.Equals(list[^1].Role, "user", StringComparison.Ordinal)
            || !string.Equals(session.Messages.LastOrDefault()?.Content, request.Prompt, StringComparison.Ordinal))
        {
            var images = request.Attachments.Where(a => string.Equals(a.Kind, "image", StringComparison.OrdinalIgnoreCase)).ToList();
            list.Add(("user", BuildUserTextWithAttachments(request.Prompt, request.Attachments), images));
        }

        // Coalesce any adjacent "user" turns so Anthropic/Gemini never receive consecutive user roles.
        if (list.Count > 1)
        {
            var coalesced = new List<(string Role, string Text, IReadOnlyList<AgentAttachmentInput> Images)>(list.Count);
            foreach (var entry in list)
            {
                if (coalesced.Count > 0
                    && string.Equals(coalesced[^1].Role, "user", StringComparison.Ordinal)
                    && string.Equals(entry.Role, "user", StringComparison.Ordinal))
                {
                    var prev = coalesced[^1];
                    var mergedText = string.IsNullOrWhiteSpace(prev.Text)
                        ? entry.Text
                        : (string.IsNullOrWhiteSpace(entry.Text) ? prev.Text : prev.Text + "\n\n" + entry.Text);
                    var mergedImages = prev.Images.Count == 0
                        ? entry.Images
                        : (entry.Images.Count == 0
                            ? prev.Images
                            : prev.Images.Concat(entry.Images).ToList());
                    coalesced[^1] = ("user", mergedText, mergedImages);
                }
                else
                {
                    coalesced.Add(entry);
                }
            }

            list = coalesced;
        }

        const int maxRetainedImageTurns = 3;
        var seenImageTurns = 0;
        for (var i = list.Count - 1; i >= 0; i--)
        {
            var (role, text, images) = list[i];
            if (role != "user" || images.Count == 0)
            {
                continue;
            }

            seenImageTurns++;
            if (seenImageTurns <= maxRetainedImageTurns)
            {
                continue;
            }

            var sb = new StringBuilder(text);
            foreach (var img in images)
            {
                var imgName = !string.IsNullOrWhiteSpace(img.Name)
                    ? img.Name
                    : (!string.IsNullOrWhiteSpace(img.AttachmentId) ? img.AttachmentId : "image");
                if (sb.Length > 0)
                {
                    sb.AppendLine();
                }

                sb.Append($"[历史图片已省略: {imgName}]");
            }

            list[i] = (role, sb.ToString(), Array.Empty<AgentAttachmentInput>());
        }

        return list;
    }

    private static string BuildUserTextWithAttachments(string prompt, IReadOnlyList<AgentAttachmentInput> attachments)
    {
        var nonImage = attachments
            .Where(a => !string.Equals(a.Kind, "image", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var imageCount = attachments.Count - nonImage.Count;
        var baseText = string.IsNullOrWhiteSpace(prompt)
            ? (imageCount > 0 ? "请查看并分析附带的图片。" : "请查看并分析附带的文件或文件夹。")
            : prompt;

        if (nonImage.Count == 0)
        {
            return baseText;
        }

        var sb = new StringBuilder(baseText);
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("[Attached Files & Folders]");
        var remainingBudget = 48_000;
        foreach (var item in nonImage)
        {
            sb.Append("- ").Append(item.Kind == "folder" ? "[Folder] " : "[File] ").Append(item.Name);
            if (!string.IsNullOrWhiteSpace(item.Path))
            {
                sb.Append(" (path: ").Append(item.Path).Append(')');
            }
            if (item.Kind == "folder")
            {
                sb.Append($" [{item.FileCount} files, {item.SizeBytes} bytes]");
            }
            else if (item.LineCount > 0)
            {
                sb.Append($" [{item.LineCount} lines, {item.SizeBytes} bytes]");
            }
            else
            {
                sb.Append($" [{item.SizeBytes} bytes]");
            }
            sb.AppendLine();

            if (!string.IsNullOrWhiteSpace(item.PreviewText) && remainingBudget > 0)
            {
                var snippet = item.PreviewText.Length <= remainingBudget
                    ? item.PreviewText
                    : item.PreviewText[..remainingBudget] + "\n... (内容已截断，请使用 context__read 查看完整内容)";
                remainingBudget -= snippet.Length;
                sb.AppendLine("```");
                sb.AppendLine(snippet);
                sb.AppendLine("```");
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static bool TryReadImageBase64(AgentAttachmentInput image, out string mimeType, out string base64)
    {
        mimeType = string.IsNullOrWhiteSpace(image.MimeType) ? "image/png" : image.MimeType;
        base64 = string.Empty;
        if (string.IsNullOrWhiteSpace(image.Path) || !File.Exists(image.Path))
        {
            return false;
        }

        try
        {
            var bytes = File.ReadAllBytes(image.Path);
            if (bytes.Length == 0 || bytes.Length > 16 * 1024 * 1024)
            {
                return false;
            }
            base64 = Convert.ToBase64String(bytes);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool ShouldIncludeContextTools(AgentSessionRecord session, AgentTurnRequest request) =>
        DispatchReadScope.Current.Value is not null || request.IsGeneralWorkspace
        || request.LinkedPaths.Count > 0
        || session.LinkedPaths.Count > 0
        || request.Attachments.Any(a => a.Kind is "file" or "folder");

    private static bool IsScopedContextTool(string toolName) =>
        toolName is "context__list" or "context__read" or "context__search" or FbxGlobalSettings.Tool;

    private static IReadOnlyList<(string Name, string Description, JsonObject Schema)> GetContextToolSchemas() =>
    [
        .. ScopedFbxToolSchema(),
        (
            "context__list",
            "List files and subdirectories inside a connected folder or working directory.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Absolute path of a connected folder (optional; defaults to first connected folder or project root)." },
                    ["maxEntries"] = new JsonObject { ["type"] = "integer", ["description"] = "Maximum entries to return (default 120)." }
                },
                ["additionalProperties"] = false
            }
        ),
        (
            "context__read",
            "Read lines from an attached or connected file (or a file inside a connected folder).",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["path"] = new JsonObject { ["type"] = "string", ["description"] = "File path (absolute connected path, or relative to a connected folder)." },
                    ["startLine"] = new JsonObject { ["type"] = "integer", ["description"] = "1-based start line (default 1)." },
                    ["endLine"] = new JsonObject { ["type"] = "integer", ["description"] = "1-based end line inclusive (default startLine + 240)." }
                },
                ["required"] = new JsonArray { "path" },
                ["additionalProperties"] = false
            }
        ),
        (
            "context__search",
            "Search for text across attached or connected files and folders.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["query"] = new JsonObject { ["type"] = "string", ["description"] = "Text to search for (case-insensitive)." },
                    ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Optional connected root path to restrict search." },
                    ["maxResults"] = new JsonObject { ["type"] = "integer", ["description"] = "Maximum matching lines (default 40)." }
                },
                ["required"] = new JsonArray { "query" },
                ["additionalProperties"] = false
            }
        )
    ];

    private static IEnumerable<(string Name, string Description, JsonObject Schema)> ScopedFbxToolSchema()
    {
        if (DispatchReadScope.Current.Value?.AllowsTool(FbxGlobalSettings.Tool) == true)
            yield return (FbxGlobalSettings.Tool, "Read binary FBX GlobalSettings/Properties70 UnitScaleFactor, OriginalUnitScaleFactor and whole-file SHA256.",
                new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["path"] = new JsonObject { ["type"] = "string" } },
                    ["required"] = new JsonArray { "path" }, ["additionalProperties"] = false });
    }

    private static void AppendContextToolsForOpenAiChat(JsonArray tools, AgentSessionRecord session, AgentTurnRequest request)
    {
        if (!ShouldIncludeContextTools(session, request)) return;
        foreach (var (name, desc, schema) in GetContextToolSchemas())
        {
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = name,
                    ["description"] = desc,
                    ["parameters"] = schema
                }
            });
        }
    }

    private static void AppendContextToolsForOpenAiResponses(JsonArray tools, AgentSessionRecord session, AgentTurnRequest request)
    {
        if (!ShouldIncludeContextTools(session, request)) return;
        foreach (var (name, desc, schema) in GetContextToolSchemas())
        {
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["name"] = name,
                ["description"] = desc,
                ["parameters"] = schema
            });
        }
    }

    private static void AppendContextToolsForAnthropic(JsonArray tools, AgentSessionRecord session, AgentTurnRequest request)
    {
        if (!ShouldIncludeContextTools(session, request)) return;
        foreach (var (name, desc, schema) in GetContextToolSchemas())
        {
            tools.Add(new JsonObject
            {
                ["name"] = name,
                ["description"] = desc,
                ["input_schema"] = schema
            });
        }
    }

    private static void AppendContextToolsForGemini(JsonArray declarations, AgentSessionRecord session, AgentTurnRequest request)
    {
        if (!ShouldIncludeContextTools(session, request)) return;
        foreach (var (name, desc, schema) in GetContextToolSchemas())
        {
            declarations.Add(new JsonObject
            {
                ["name"] = name,
                ["description"] = desc,
                ["parameters"] = schema
            });
        }
    }

    private static (string Name, string Description, JsonObject Schema) GetSubagentDispatchToolSchema(bool includeAdditionalProperties = true, bool taskCards = false)
    {
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["seatId"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "Optional target formation/group seat ID or member ID (e.g. 'exec-1' or 'seat-...'). Omit to dispatch to a matching or new workspace worker seat."
                },
                ["prompt"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "Task prompt or instruction for the subagent turn."
                },
                ["role"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "Optional target role (e.g. 'executor', 'reviewer', 'outsider')."
                },
                ["formationId"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "Optional formation ID to bind this dispatch to an assigned formation task."
                },
                ["taskId"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "Optional formation task ID to bind runtime identity and transition to Running/ManualInProgress."
                },
                ["requestId"] = new JsonObject { ["type"] = "string", ["description"] = "Stable request key scoped to the caller seat. Reuse the same key to recover the original attempt." },
                ["async"] = new JsonObject
                {
                    ["type"] = "boolean",
                    ["description"] = "When true, starts the subagent turn in the background and returns immediately with a dispatchId receipt for parallel execution."
                }
            },
            ["required"] = new JsonArray { "prompt" }
        };
        if (taskCards)
            AddTaskCardSchema((JsonObject)schema["properties"]!, includeAdditionalProperties);
        if (includeAdditionalProperties)
        {
            schema["additionalProperties"] = false;
        }

        return (
            SubagentDispatchToolName,
            "Dispatch an isolated subtask turn to a workbench formation/group seat or workspace worker (set async=true for non-blocking parallel dispatch).",
            schema);
    }

    public static IReadOnlyList<(string Name, string Description, JsonObject Schema)> GetSubagentBridgeToolSchemas(bool includeAdditionalProperties = true)
    {
        JsonObject BuildStatusSchema()
        {
            var s = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["dispatchId"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Dispatch ID returned by subagent__dispatch."
                    }
                },
                ["required"] = new JsonArray { "dispatchId" }
            };
            if (includeAdditionalProperties) s["additionalProperties"] = false;
            return s;
        }

        JsonObject SeatSchema(bool collapse)
        {
            var properties = new JsonObject();
            var schema = new JsonObject { ["type"] = "object", ["properties"] = properties };
            if (collapse)
            {
                properties["seatId"] = new JsonObject { ["type"] = "string" };
                schema["required"] = new JsonArray("seatId");
            }
            if (includeAdditionalProperties) schema["additionalProperties"] = false;
            return schema;
        }

        JsonObject BuildCreateSeatSchema()
        {
            var s = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["title"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Optional display title for the created worker seat."
                    },
                    ["model"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Optional Direct HTTP model override (agg::profile::model or enabled model ID)."
                    },
                    ["role"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Optional worker role label (e.g. executor, reviewer)."
                    },
                    ["permissionMode"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("ask", "auto", "full"),
                        ["description"] = "Optional permission mode for the worker seat: \"ask\" (read-only), \"auto\" (scoped write), or \"full\" (auto-approve writes, narrowed by caller permissionMode)."
                    },
                    ["seatId"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Optional member label / formationMemberId for the worker seat."
                    }
                }
            };
            if (includeAdditionalProperties) s["additionalProperties"] = false;
            return s;
        }

        JsonObject BuildWaitSchema()
        {
            var s = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["dispatchId"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Single dispatch ID to wait on."
                    },
                    ["dispatchIds"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject { ["type"] = "string" },
                        ["description"] = "List of dispatch IDs to wait for concurrently."
                    },
                    ["notifyOnCompletion"] = new JsonObject { ["type"] = "boolean", ["description"] = "Register a background wait and resume the caller once when all requested attempts settle." },
                    ["timeoutSeconds"] = new JsonObject
                    {
                        ["type"] = "integer",
                        ["description"] = "Maximum seconds to wait (default 120, max 300)."
                    }
                }
            };
            if (includeAdditionalProperties) s["additionalProperties"] = false;
            return s;
        }

        JsonObject BuildCancelSchema()
        {
            var s = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["dispatchId"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Dispatch ID of the running subagent turn to cancel."
                    }
                },
                ["required"] = new JsonArray { "dispatchId" }
            };
            if (includeAdditionalProperties) s["additionalProperties"] = false;
            return s;
        }

        return
        [
            GetSubagentDispatchToolSchema(includeAdditionalProperties, taskCards: true),
            (ListSeatsTool, "List execution seats owned by this conversation and their dispatch IDs. Create a new seat using subagent__dispatch (with no seatId) or subagent__create_seat.", SeatSchema(false)),
            (CreateSeatTool, "Create a new isolated direct-model worker execution seat owned by this conversation in the current workspace.", BuildCreateSeatSchema()),
            (CollapseSeatTool, "Hide your terminal execution seat from current work without deleting tasks, review or history. Cancel by dispatchId and confirm terminal status first.", SeatSchema(true)),
            (SubagentStatusToolName, "Query the current status and output of a subagent dispatch by dispatchId.", BuildStatusSchema()),
            (SubagentWaitToolName, "Wait for one or more async subagent dispatches to complete.", BuildWaitSchema()),
            (SubagentCancelToolName, "Cancel an in-flight async subagent dispatch.", BuildCancelSchema()),
            (ReviewEvidenceTool, "Append your independent review of this attempt. Reuse requestId for retries. Supply only evidence you actually verified.", ReviewToolSchema(ReviewEvidenceTool, includeAdditionalProperties)),
            (InspectReviewTool, "Read the independent review evidence for this specific attempt when needed.", ReviewToolSchema(InspectReviewTool, includeAdditionalProperties)),
            (FinalizeReviewTool, "Record final acceptance of your completed independent dispatch with specific checks. Formation tasks require formal review.", ReviewToolSchema(FinalizeReviewTool, includeAdditionalProperties)),
            (RegisterHandoffTool, "Register a durable handoff for your current turn's bounded read-only dispatches and next task cards.", HandoffSchema(RegisterHandoffTool, includeAdditionalProperties)),
            (InspectHandoffTool, "Read a durable handoff belonging to your seat.", HandoffSchema(InspectHandoffTool, includeAdditionalProperties)),
            (ReviewHandoffTool, "Confirm the handoff from its designated parent review turn after checking each original attempt and recording final acceptance.", HandoffSchema(ReviewHandoffTool, includeAdditionalProperties))
        ];
    }

    private IReadOnlyList<(string Name, string Description, JsonObject Schema)> ResolveExposedSubagentSchemas(bool includeAdditionalProperties = true)
    {
        if (s_ambientSubagentBridge.Value is not null)
        {
            return GetSubagentBridgeToolSchemas(includeAdditionalProperties);
        }

        if (ResolveSubagentDispatcher() is not null)
        {
            return [GetSubagentDispatchToolSchema(includeAdditionalProperties)];
        }

        return [];
    }

    private void AppendSubagentToolsForOpenAiChat(JsonArray tools)
    {
        foreach (var (name, desc, schema) in ResolveExposedSubagentSchemas())
        {
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = name,
                    ["description"] = desc,
                    ["parameters"] = schema
                }
            });
        }
    }

    private void AppendSubagentToolsForOpenAiResponses(JsonArray tools)
    {
        foreach (var (name, desc, schema) in ResolveExposedSubagentSchemas())
        {
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["name"] = name,
                ["description"] = desc,
                ["parameters"] = schema
            });
        }
    }

    private void AppendSubagentToolsForAnthropic(JsonArray tools)
    {
        foreach (var (name, desc, schema) in ResolveExposedSubagentSchemas())
        {
            tools.Add(new JsonObject
            {
                ["name"] = name,
                ["description"] = desc,
                ["input_schema"] = schema
            });
        }
    }

    private void AppendSubagentToolsForGemini(JsonArray declarations)
    {
        foreach (var (name, desc, schema) in ResolveExposedSubagentSchemas(includeAdditionalProperties: false))
        {
            declarations.Add(new JsonObject
            {
                ["name"] = name,
                ["description"] = desc,
                ["parameters"] = schema
            });
        }
    }

    private async Task<GatewayToolExecutionResult> ExecuteSubagentToolAsync(
        string toolName,
        string argumentsJson,
        string callId,
        CancellationToken cancellationToken)
    {
        return await ExecuteScopedSubagentToolAsync(toolName, argumentsJson, callId, cancellationToken, ResolveSubagentDispatcher()).ConfigureAwait(false);
    }

    internal static bool HasScopedSubagentBridge => s_ambientSubagentBridge.Value is not null;

    internal static async Task<GatewayToolExecutionResult> ExecuteScopedSubagentToolAsync(string toolName, string argumentsJson, string callId,
        CancellationToken cancellationToken, Func<string, string, string?, CancellationToken, Task<string>>? legacyDispatcher = null)
    {
        var effectiveCallId = string.IsNullOrWhiteSpace(callId) ? Guid.NewGuid().ToString("N")[..12] : callId;
        var normalizedArgs = string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson;
        var record = new AgentToolCallRecord
        {
            CallId = effectiveCallId,
            ToolName = toolName,
            ArgumentsJson = normalizedArgs,
            Status = "running",
            IsMutating = toolName is ReviewEvidenceTool or FinalizeReviewTool
        };

        var bridge = s_ambientSubagentBridge.Value;
        if (bridge is null && legacyDispatcher is null)
        {
            record.Status = "failed";
            record.ErrorCode = "SUBAGENT_DISPATCH_UNSUPPORTED";
            record.ResultSummary = "Workbench subagent dispatcher is not configured.";
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = true,
                ResultJson = JsonSerializer.Serialize(new { status = "failed", error = record.ResultSummary })
            };
        }

        try
        {
            using var doc = JsonDocument.Parse(normalizedArgs);
            var root = doc.RootElement;
            var seatId = root.ValueKind == JsonValueKind.Object
                && (TryGetString(root, "seatId", out var s1) || TryGetString(root, "targetSeatId", out s1))
                ? s1
                : string.Empty;
            var prompt = root.ValueKind == JsonValueKind.Object
                && (TryGetString(root, "prompt", out var p1) || TryGetString(root, "instruction", out p1))
                ? p1
                : string.Empty;
            var role = root.ValueKind == JsonValueKind.Object && TryGetString(root, "role", out var r1)
                ? r1
                : null;
            var formationId = root.ValueKind == JsonValueKind.Object && TryGetString(root, "formationId", out var f1)
                ? f1
                : null;
            var taskId = root.ValueKind == JsonValueKind.Object && TryGetString(root, "taskId", out var t1)
                ? t1
                : null;
            var isAsync = root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("async", out var asyncEl)
                && asyncEl.ValueKind == JsonValueKind.True;
            var dispatchId = root.ValueKind == JsonValueKind.Object && TryGetString(root, "dispatchId", out var d1)
                ? d1
                : null;
            List<string>? dispatchIds = null;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("dispatchIds", out var idsEl)
                && idsEl.ValueKind == JsonValueKind.Array)
            {
                dispatchIds = new List<string>();
                foreach (var item in idsEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } idVal)
                    {
                        dispatchIds.Add(idVal.Trim());
                    }
                }
            }

            int? timeoutSeconds = root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("timeoutSeconds", out var timeoutEl)
                && timeoutEl.TryGetInt32(out var parsedTimeout)
                ? parsedTimeout
                : null;

            switch (toolName)
            {
                case SubagentDispatchToolName when string.IsNullOrWhiteSpace(prompt):
                    throw new ArgumentException("prompt 不能为空");
                case SubagentStatusToolName when string.IsNullOrWhiteSpace(dispatchId):
                    throw new ArgumentException("dispatchId 不能为空");
                case SubagentCancelToolName when string.IsNullOrWhiteSpace(dispatchId):
                    throw new ArgumentException("dispatchId 不能为空");
                case SubagentWaitToolName when string.IsNullOrWhiteSpace(dispatchId) && (dispatchIds is null || dispatchIds.Count == 0):
                    throw new ArgumentException("dispatchId 或 dispatchIds 不能为空");
            }

            string rawOutput;
            if (bridge is not null)
            {
                var card = ReadTaskCardJson(root);
                var req = new SubagentToolRequest(
                    toolName,
                    seatId,
                    card is null ? prompt : BuildTaskCardPrompt(prompt, card),
                    role,
                    formationId,
                    taskId,
                    isAsync,
                    dispatchId,
                    dispatchIds,
                    timeoutSeconds,
                    TryGetString(root, "requestId", out var requestKey) ? requestKey : null,
                    root.TryGetProperty("notifyOnCompletion", out var notify) && notify.ValueKind == JsonValueKind.True,
                    effectiveCallId,
                    Model: OptionalDispatchString(root, "model"),
                    FreshContext: !root.TryGetProperty("freshContext", out var freshContext) || freshContext.GetBoolean(),
                    TaskCardJson: card,
                    ReviewArguments: toolName is ReviewEvidenceTool or InspectReviewTool or FinalizeReviewTool ? ValidateReviewArguments(toolName, root) : null,
                    HandoffArguments: IsHandoffTool(toolName) ? ValidateHandoffArguments(toolName, root) : null,
                    Title: OptionalDispatchString(root, "title"),
                    PermissionMode: OptionalDispatchString(root, "permissionMode"));
                if (root.TryGetProperty("freshContext", out _) && !req.FreshContext && string.IsNullOrWhiteSpace(req.TaskId))
                    throw new ArgumentException("freshContext=false 必须明确要续办的 taskId。");
                rawOutput = await bridge(req, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                if (!string.Equals(toolName, SubagentDispatchToolName, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"当前宿主仅配置了基础 subagent__dispatch，不支持 {toolName}。");
                }

                if (isAsync)
                {
                    throw new InvalidOperationException("当前宿主未启用异步子智能体桥接（async=true 仅支持 Workbench Bridge）。");
                }

                if (root.TryGetProperty("model", out _) || root.TryGetProperty("freshContext", out _)
                    || root.TryGetProperty("taskCard", out _) || root.TryGetProperty("taskCardJson", out _))
                    throw new InvalidOperationException("当前宿主不支持结构化任务卡、模型选择或显式复用会话。");
                rawOutput = await legacyDispatcher!(seatId, prompt, role, cancellationToken).ConfigureAwait(false);
            }

            var receipt = CompactSubagentReceipt(rawOutput);
            var payload = IsSeatTool(toolName) || IsHandoffTool(toolName) || toolName is InspectReviewTool or ReviewEvidenceTool or FinalizeReviewTool ? rawOutput : receipt.ToJsonString();
            var isError = receipt["status"]?.ToString().ToLowerInvariant() is "failed" or "not_found" or "rejected";

            record.Status = isError ? "failed" : "completed";
            if (isError)
            {
                record.ErrorCode = "SUBAGENT_FAILED";
            }
            record.ResultSummary = ReceiptSummary(receipt);
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                ResultJson = payload,
                IsError = isError
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            record.Status = "cancelled";
            record.ErrorCode = "CANCELLED";
            record.ResultSummary = "Subagent dispatch cancelled.";
            throw;
        }
        catch (Exception ex)
        {
            record.Status = "failed";
            record.ErrorCode = "SUBAGENT_DISPATCH_FAILED";
            record.ResultSummary = ex.Message.Length > 500 ? ex.Message[..500] : ex.Message;
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = true,
                ResultJson = JsonSerializer.Serialize(new { status = "failed", error = record.ResultSummary })
            };
        }
    }

    private static GatewayToolExecutionResult ExecuteScopedContextTool(
        AgentSessionRecord session,
        AgentTurnRequest request,
        string toolName,
        string argumentsJson,
        string callId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var record = new AgentToolCallRecord
        {
            CallId = string.IsNullOrWhiteSpace(callId) ? Guid.NewGuid().ToString("N")[..12] : callId,
            ToolName = toolName,
            ArgumentsJson = string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson,
            Status = "running",
            IsMutating = false
        };

        var allowedRoots = CollectAllowedContextRoots(session, request);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var doc = JsonDocument.Parse(record.ArgumentsJson);
            var root = doc.RootElement;
            string payload;
            switch (toolName)
            {
                case FbxGlobalSettings.Tool:
                    var scope = DispatchReadScope.Current.Value;
                    if (scope is null || root.EnumerateObject().Count() != 1)
                        throw new UnauthorizedAccessException("TASK_SCOPE_DENIED: 每次只接受一个已授权的 FBX 文件路径。");
                    var fbx = scope.ReadFbxUnits(root.GetProperty("path").GetString() ?? "");
                    payload = JsonSerializer.Serialize(new { status = "completed", data = fbx }, WorkbenchJson.Options);
                    break;
                case "context__list":
                    {
                        var requested = root.TryGetProperty("path", out var pEl) && pEl.ValueKind == JsonValueKind.String ? pEl.GetString() : null;
                        var maxEntries = root.TryGetProperty("maxEntries", out var mEl) && mEl.TryGetInt32(out var mv) ? Math.Clamp(mv, 1, 500) : 120;
                        var targetDir = ResolveAllowedTarget(requested, allowedRoots, preferDirectory: true);
                        if (!Directory.Exists(targetDir))
                        {
                            throw new FileNotFoundException("目录不存在或不在已连接上下文范围内：" + targetDir);
                        }
                        var items = EnumerateScopedFiles(targetDir, maxEntries, cancellationToken).ToArray();
                        payload = JsonSerializer.Serialize(new { status = "completed", data = new { path = targetDir, count = items.Length, entries = items } });
                        break;
                    }

                case "context__read":
                    {
                        var requested = root.GetProperty("path").GetString() ?? string.Empty;
                        var startLine = root.TryGetProperty("startLine", out var sEl) && sEl.TryGetInt32(out var sv) ? Math.Max(1, sv) : 1;
                        var endLine = root.TryGetProperty("endLine", out var eEl) && eEl.TryGetInt32(out var ev) ? Math.Max(startLine, ev) : startLine + 239;
                        endLine = Math.Min(endLine, startLine + 499);
                        var targetFile = DispatchReadScope.Current.Value?.ResolveRead(requested)
                            ?? ResolveAllowedTarget(requested, allowedRoots, preferDirectory: false);
                        if (!File.Exists(targetFile))
                        {
                            throw new FileNotFoundException("文件不存在或不在已连接上下文范围内：" + targetFile);
                        }
                        cancellationToken.ThrowIfCancellationRequested();
                        var allLines = File.ReadAllLines(targetFile);
                        var startIdx = Math.Min(startLine - 1, allLines.Length);
                        var count = Math.Max(0, Math.Min(endLine, allLines.Length) - startIdx);
                        var slice = allLines.Skip(startIdx).Take(count)
                            .Select((line, idx) => $"{startIdx + idx + 1}: {line}");
                        payload = JsonSerializer.Serialize(new
                        {
                            status = "completed",
                            data = new
                            {
                                path = targetFile,
                                totalLines = allLines.Length,
                                startLine = startIdx + 1,
                                endLine = startIdx + count,
                                content = string.Join("\n", slice)
                            }
                        });
                        break;
                    }

                case "context__search":
                    {
                        var query = root.GetProperty("query").GetString() ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(query))
                        {
                            throw new ArgumentException("query 不能为空");
                        }
                        var requested = root.TryGetProperty("path", out var pEl) && pEl.ValueKind == JsonValueKind.String ? pEl.GetString() : null;
                        var maxResults = root.TryGetProperty("maxResults", out var mEl) && mEl.TryGetInt32(out var mv) ? Math.Clamp(mv, 1, 100) : 40;
                        var rootsToSearch = !string.IsNullOrWhiteSpace(requested)
                            ? [ResolveAllowedTarget(requested, allowedRoots, preferDirectory: true)]
                            : allowedRoots;
                        var hits = new List<object>();
                        foreach (var r in rootsToSearch)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (hits.Count >= maxResults) break;
                            var files = File.Exists(r)
                                ? [r]
                                : Directory.Exists(r) ? EnumerateScopedFiles(r, 400, cancellationToken).Select(rel => Path.Combine(r, rel)) : Array.Empty<string>();
                            foreach (var file in files)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                if (hits.Count >= maxResults) break;
                                try
                                {
                                    if (new FileInfo(file).Length > 1024 * 1024) continue;
                                    var lines = File.ReadAllLines(file);
                                    for (var i = 0; i < lines.Length && hits.Count < maxResults; i++)
                                    {
                                        if ((i & 63) == 0) cancellationToken.ThrowIfCancellationRequested();
                                        if (lines[i].Contains(query, StringComparison.OrdinalIgnoreCase))
                                        {
                                            hits.Add(new { path = file, line = i + 1, text = lines[i].Length > 240 ? lines[i][..240] : lines[i] });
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
                        }
                        payload = JsonSerializer.Serialize(new { status = "completed", data = new { query, count = hits.Count, matches = hits } });
                        break;
                    }

                default:
                    throw new InvalidOperationException("Unsupported context tool: " + toolName);
            }

            record.Status = "completed";
            record.ResultSummary = payload.Length > 500 ? payload[..500] : payload;
            return new GatewayToolExecutionResult { ToolCall = record, ResultJson = payload, IsError = false };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            record.Status = "failed";
            record.ErrorCode = "CONTEXT_TOOL_FAILED";
            record.ResultSummary = ex.Message;
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = true,
                ResultJson = JsonSerializer.Serialize(new { status = "failed", error = ex.Message })
            };
        }
    }

    private static List<string> CollectAllowedContextRoots(AgentSessionRecord session, AgentTurnRequest request)
    {
        var roots = new List<string>();
        var cmp = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        void Add(string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(p.Trim()));
            if (!roots.Contains(full, cmp)) roots.Add(full);
        }

        foreach (var att in request.Attachments) Add(att.Path);
        foreach (var lp in request.LinkedPaths) Add(lp);
        foreach (var lp in session.LinkedPaths) Add(lp);
        Add(request.ProjectPath);
        return roots;
    }

    private static string ResolveAllowedTarget(string? requested, List<string> allowedRoots, bool preferDirectory)
    {
        if (string.IsNullOrWhiteSpace(requested))
        {
            var fallback = preferDirectory
                ? allowedRoots.FirstOrDefault(Directory.Exists)
                : allowedRoots.FirstOrDefault(File.Exists);
            return fallback ?? allowedRoots.FirstOrDefault() ?? throw new FileNotFoundException("没有已连接的文件夹或文件上下文");
        }

        var trimmed = requested.Trim();
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        var candidates = new List<string>();
        if (Path.IsPathRooted(trimmed))
        {
            candidates.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed)));
        }
        else
        {
            foreach (var root in allowedRoots)
            {
                if (Directory.Exists(root))
                {
                    candidates.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(root, trimmed))));
                }
                else if (File.Exists(root) && string.Equals(Path.GetFileName(root), Path.GetFileName(trimmed), cmp))
                {
                    candidates.Add(root);
                }
            }
        }

        foreach (var candidate in candidates)
        {
            var permitted = allowedRoots.Any(root =>
            {
                if (string.Equals(candidate, root, comparison)) return true;
                var rootPrefix = root + Path.DirectorySeparatorChar;
                return Directory.Exists(root) && candidate.StartsWith(rootPrefix, comparison);
            });
            if (permitted && (File.Exists(candidate) || Directory.Exists(candidate)))
            {
                return candidate;
            }
        }

        throw new UnauthorizedAccessException("路径不在当前对话已连接的文件/文件夹或工作目录范围内：" + trimmed);
    }

    private static IEnumerable<string> EnumerateScopedFiles(string rootDir, int maxEntries, CancellationToken cancellationToken = default)
    {
        var ignored = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".git", ".svn", "node_modules", "Library", "Temp", "Logs", "obj", "bin", ".vs", ".idea"
        };
        var queue = new Queue<string>();
        queue.Enqueue(rootDir);
        var count = 0;
        while (queue.Count > 0 && count < maxEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = queue.Dequeue();
            IEnumerable<string> dirs;
            try { dirs = Directory.EnumerateDirectories(current).OrderBy(d => d, StringComparer.OrdinalIgnoreCase); }
            catch { continue; }
            foreach (var d in dirs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!ignored.Contains(Path.GetFileName(d))) queue.Enqueue(d);
            }
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(current).OrderBy(f => f, StringComparer.OrdinalIgnoreCase); }
            catch { continue; }
            foreach (var f in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (count >= maxEntries) yield break;
                count++;
                yield return Path.GetRelativePath(rootDir, f).Replace('\\', '/');
            }
        }
    }

    internal static string BuildOpenAiCompatibleEndpoint(string? baseUrl)
    {
        var trimmed = string.IsNullOrWhiteSpace(baseUrl)
            ? "https://api.openai.com"
            : baseUrl.Trim().TrimEnd('/');

        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed + "/chat/completions";
        }

        return trimmed + "/v1/chat/completions";
    }

    internal static string BuildOpenAiResponsesEndpoint(string? baseUrl)
    {
        var trimmed = string.IsNullOrWhiteSpace(baseUrl)
            ? "https://api.openai.com"
            : baseUrl.Trim().TrimEnd('/');

        if (trimmed.EndsWith("/responses", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed + "/responses";
        }

        return trimmed + "/v1/responses";
    }

    internal static string BuildAnthropicEndpoint(string? baseUrl)
    {
        var trimmed = string.IsNullOrWhiteSpace(baseUrl)
            ? "https://api.anthropic.com"
            : baseUrl.Trim().TrimEnd('/');

        if (trimmed.EndsWith("/messages", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed + "/messages";
        }

        return trimmed + "/v1/messages";
    }

    internal static string BuildGeminiEndpoint(string? baseUrl, string modelId)
    {
        var trimmed = string.IsNullOrWhiteSpace(baseUrl)
            ? "https://generativelanguage.googleapis.com"
            : baseUrl.Trim().TrimEnd('/');

        if (trimmed.Contains(":streamGenerateContent", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        var normalizedModel = modelId.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
            ? modelId["models/".Length..]
            : modelId;
        var escapedModel = Uri.EscapeDataString(normalizedModel);

        if (trimmed.EndsWith("/v1beta", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            return $"{trimmed}/models/{escapedModel}:streamGenerateContent?alt=sse";
        }

        return $"{trimmed}/v1beta/models/{escapedModel}:streamGenerateContent?alt=sse";
    }

    private static string GetDefaultModelId(ModelProviderKind kind) => kind switch
    {
        ModelProviderKind.OpenAiCompatible => "gpt-4.1",
        ModelProviderKind.OpenAiResponses => "gpt-4.1",
        ModelProviderKind.Anthropic => "claude-sonnet-4-20250514",
        ModelProviderKind.Gemini => "gemini-2.5-flash",
        _ => string.Empty
    };

    private static void EmitDelta(
        Action<AgentStreamEvent> onEvent,
        string sessionId,
        string turnId,
        AgentStreamEventKind kind,
        string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        onEvent(new AgentStreamEvent
        {
            SessionId = sessionId,
            TurnId = turnId,
            Kind = kind,
            Text = text
        });
    }

    private static void ValidateRoundOutcome(
        bool hasText,
        bool hasToolCalls,
        bool sawStreamEnd,
        string? stopReason,
        string providerLabel,
        ProviderProgress? progress = null)
    {
        if (hasText || hasToolCalls)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(stopReason))
        {
            throw new InvalidOperationException(
                $"{providerLabel} 未返回有效回复，响应因 {stopReason} 中止。");
        }

        if (!sawStreamEnd)
        {
            var message = $"{providerLabel} 流式响应提前中断（未收到结束标记且未返回内容）。";
            throw progress?.StreamFailure(message) ?? new InvalidOperationException(message);
        }

        throw new InvalidOperationException(
            $"{providerLabel} 返回了空响应（未包含正文或工具调用）。");
    }

    private static bool TryInjectSteeringMessages(
        AgentTurnRequest request,
        AgentSessionRecord session,
        JsonArray messages,
        string providerFormat,
        Action<AgentStreamEvent> onEvent,
        Action? appendAssistantBeforeSteer = null)
    {
        var drained = request.DrainSteeringMessages?.Invoke();
        if (drained is null || drained.Count == 0)
        {
            return false;
        }

        var valid = drained
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => m.Trim())
            .ToList();
        if (valid.Count == 0)
        {
            return false;
        }

        appendAssistantBeforeSteer?.Invoke();

        var now = DateTimeOffset.UtcNow;
        foreach (var msg in valid)
        {
            session.Messages.Add(new AgentMessageRecord
            {
                TurnId = request.TurnId,
                MessageId = "msg-" + Guid.NewGuid().ToString("N")[..12],
                Role = "user",
                Content = msg,
                TimestampUtc = now,
                BackendId = session.BackendId,
                ProfileId = session.ProfileId,
                ModelId = request.ModelId
            });
        }

        var combined = string.Join("\n\n", valid);
        AppendUserTextMessage(messages, providerFormat, combined);

        onEvent(new AgentStreamEvent
        {
            SessionId = session.SessionId,
            TurnId = request.TurnId ?? string.Empty,
            Kind = AgentStreamEventKind.Status,
            Text = $"已注入 {valid.Count} 条用户中途引导，继续执行下一轮。"
        });

        return true;
    }

    private static void AppendToolLimitSummaryMessage(JsonArray messages, string providerFormat) =>
        AppendUserTextMessage(messages, providerFormat, ToolLimitSummaryInstruction);

    private static void AppendUserTextMessage(JsonArray messages, string providerFormat, string text)
    {
        if (messages.Count > 0
            && messages[^1] is JsonObject lastObj
            && string.Equals(GetJsonString(lastObj, "role"), "user", StringComparison.OrdinalIgnoreCase))
        {
            if (providerFormat == "gemini"
                && lastObj.TryGetPropertyValue("parts", out var partsNode)
                && partsNode is JsonArray partsArr)
            {
                partsArr.Add(new JsonObject { ["text"] = text });
                return;
            }

            if (lastObj.TryGetPropertyValue("content", out var contentNode))
            {
                if (contentNode is JsonArray contentArr)
                {
                    contentArr.Add(new JsonObject
                    {
                        ["type"] = providerFormat == "openai_responses" ? "input_text" : "text",
                        ["text"] = text
                    });
                    return;
                }

                if (contentNode is JsonValue val && val.TryGetValue<string>(out var existingText))
                {
                    lastObj["content"] = string.IsNullOrWhiteSpace(existingText)
                        ? text
                        : existingText + "\n\n" + text;
                    return;
                }
            }
        }

        if (providerFormat == "gemini")
        {
            messages.Add(new JsonObject
            {
                ["role"] = "user",
                ["parts"] = new JsonArray { new JsonObject { ["text"] = text } }
            });
            return;
        }

        messages.Add(new JsonObject
        {
            ["role"] = "user",
            ["content"] = text
        });
    }

    private static PendingToolCall GetOrCreatePending(
        Dictionary<string, PendingToolCall> byKey,
        List<PendingToolCall> ordered,
        string key)
    {
        if (!byKey.TryGetValue(key, out var pending))
        {
            pending = new PendingToolCall();
            byKey[key] = pending;
            ordered.Add(pending);
        }

        return pending;
    }

    private static JsonObject ParseJsonObjectOrEmpty(string json)
    {
        try
        {
            return JsonNode.Parse(json) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            return new JsonObject();
        }
    }

    private static bool TryGetString(JsonElement element, string propertyName, out string value)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(propertyName, out var prop)
            && prop.ValueKind == JsonValueKind.String)
        {
            value = prop.GetString() ?? string.Empty;
            return value.Length > 0;
        }

        value = string.Empty;
        return false;
    }

    private static string ExtractErrorMessage(JsonElement errorElement)
    {
        if (errorElement.ValueKind == JsonValueKind.String)
        {
            return errorElement.GetString() ?? "Unknown LLM error.";
        }

        if (errorElement.ValueKind == JsonValueKind.Object && TryGetString(errorElement, "message", out var msg))
        {
            return msg;
        }

        return errorElement.GetRawText();
    }

    internal static string RedactSecret(string? text, string? secret)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(secret))
        {
            return text ?? string.Empty;
        }

        return text.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
    }

    private sealed class PendingToolCall
    {
        public string CallId { get; set; } = string.Empty;
        public string ToolName { get; set; } = string.Empty;
        public StringBuilder Arguments { get; } = new();
    }
}
