using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BDTool.Composition;
using BDTool.Contracts.Workbench;
using BDTool.Core.Workbench;
using BDTool.Orchestration.Workbench;

namespace BDTool.Tests;

public sealed class Stage32EndToEndTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _projectDir;
    private readonly string _dataDir;
    private readonly string _storageDir;
    private readonly string _webDir;

    public Stage32EndToEndTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "BDTool_Stage32E2E_" + Guid.NewGuid().ToString("N")[..8]);
        _projectDir = Path.Combine(_rootDir, "unity-project");
        _dataDir = Path.Combine(_rootDir, "data");
        _storageDir = Path.Combine(_rootDir, "storage");
        _webDir = Path.Combine(_rootDir, "web");

        Directory.CreateDirectory(Path.Combine(_projectDir, "Assets", "Scripts"));
        File.WriteAllText(
            Path.Combine(_projectDir, "Assets", "Scripts", "Player.cs"),
            "public class Player { public int Hp = 100; }\n");
        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(_storageDir);
        Directory.CreateDirectory(_webDir);
        File.WriteAllText(Path.Combine(_webDir, "index.html"), "<!doctype html><html><body>ok</body></html>");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_rootDir))
            {
                Directory.Delete(_rootDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task ProbeProfile_ExtractsProviderContextLimits_And_AnthropicPromptCaching_WorksEndToEnd()
    {
        var capturedRequests = new List<string>();
        await using var server = StartMockHttpServer((path, body) =>
        {
            if (path.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            {
                return (200, "application/json", """
                {
                  "data": [
                    { "id": "claude-sonnet-custom", "context_length": 256000 },
                    { "id": "relay-top-provider", "top_provider": { "context_length": 192000 } }
                  ]
                }
                """);
            }

            capturedRequests.Add(body);
            return (200, "text/event-stream",
                """event: message_start""" + "\n" +
                """data: {"type":"message_start","message":{"usage":{"input_tokens":180}}}""" + "\n\n" +
                """event: content_block_delta""" + "\n" +
                """data: {"type":"content_block_delta","delta":{"type":"text_delta","text":"已启用缓存断点并识别厂商上下文上限。"}}""" + "\n\n" +
                """event: message_delta""" + "\n" +
                """data: {"type":"message_delta","usage":{"output_tokens":32}}""" + "\n\n" +
                """event: message_stop""" + "\n" +
                """data: {"type":"message_stop"}""" + "\n\n");
        });

        var profileStore = new FileModelProfileStore(_dataDir);
        var profile = profileStore.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Stage32 Anthropic",
            ProviderKind = ModelProviderKind.Anthropic,
            BaseUrl = server.BaseUrl,
            ModelId = "claude-sonnet-custom",
            ApiKey = "sk-stage32-anthropic"
        });

        var probe = await profileStore.ProbeProfileAsync(profile.Id, CancellationToken.None);
        Assert.True(probe.Reachable);
        Assert.Equal(256_000, probe.DiscoveredModelContextLimits["claude-sonnet-custom"]);
        Assert.Equal(192_000, probe.DiscoveredModelContextLimits["relay-top-provider"]);

        var persisted = Assert.Single(profileStore.ListProfiles(), p => p.Id == profile.Id);
        Assert.Equal(256_000, persisted.ModelContextLimits["claude-sonnet-custom"]);
        profileStore.SetActiveProfile(profile.Id);

        using var gateway = BDToolComposition.CreateWorkbenchGateway(new WorkbenchGatewayOptions
        {
            InitialProjectPath = _projectDir,
            DataRoot = _dataDir,
            StorageRoot = _storageDir,
            StaticWebRoot = _webDir
        });
        await gateway.StartAsync();

        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

        // ModelHub PUT /models preserves and updates modelContextLimits
        using var updateModelsResp = await http.PutAsync(
            $"/api/v1/bdtool/profiles/{Uri.EscapeDataString(profile.Id)}/models",
            JsonContent(new
            {
                enabledModels = new[] { "claude-sonnet-custom" },
                discoveredModels = new[] { "claude-sonnet-custom", "relay-top-provider" },
                modelContextLimits = new Dictionary<string, int>
                {
                    ["claude-sonnet-custom"] = 300_000
                }
            }));
        updateModelsResp.EnsureSuccessStatusCode();

        using var bootResp = await http.GetAsync("/api/v1/bootstrap");
        bootResp.EnsureSuccessStatusCode();
        using var bootDoc = JsonDocument.Parse(await bootResp.Content.ReadAsStringAsync());
        var wsId = bootDoc.RootElement.GetProperty("workspaces")[0].GetProperty("id").GetString()!;

        using var seatResp = await http.PostAsync(
            "/api/v1/groups",
            JsonContent(new
            {
                workspaceId = wsId,
                kind = "single",
                title = "Anthropic Cache Check",
                provider = "dsh",
                instanceId = "direct-model",
                model = $"agg::{profile.Id}::claude-sonnet-custom"
            }));
        seatResp.EnsureSuccessStatusCode();
        using var seatDoc = JsonDocument.Parse(await seatResp.Content.ReadAsStringAsync());
        var seatId = seatDoc.RootElement.GetProperty("seat").GetProperty("id").GetString()!;

        using var sendResp = await http.PostAsync(
            $"/api/v1/seats/{seatId}/messages",
            JsonContent(new
            {
                clientRequestId = "s32-anth-1",
                prompt = "请检查 Player.cs",
                model = $"agg::{profile.Id}::claude-sonnet-custom"
            }));
        sendResp.EnsureSuccessStatusCode();

        await WaitUntilAsync(async () =>
        {
            using var hResp = await http.GetAsync($"/api/v1/seats/{seatId}/history");
            using var hDoc = JsonDocument.Parse(await hResp.Content.ReadAsStringAsync());
            return !hDoc.RootElement.GetProperty("seat").GetProperty("running").GetBoolean()
                && hDoc.RootElement.GetProperty("items").GetArrayLength() >= 2;
        });

        Assert.Single(capturedRequests);
        using var sentDoc = JsonDocument.Parse(capturedRequests[0]);
        var sysArray = sentDoc.RootElement.GetProperty("system");
        Assert.Equal(JsonValueKind.Array, sysArray.ValueKind);
        Assert.Equal("ephemeral", sysArray[0].GetProperty("cache_control").GetProperty("type").GetString());
        var toolsArray = sentDoc.RootElement.GetProperty("tools");
        Assert.True(toolsArray.GetArrayLength() > 0);
        Assert.Equal("ephemeral", toolsArray[toolsArray.GetArrayLength() - 1].GetProperty("cache_control").GetProperty("type").GetString());

        using var usageResp = await http.GetAsync($"/api/v1/seats/{seatId}/context-usage");
        usageResp.EnsureSuccessStatusCode();
        using var usageDoc = JsonDocument.Parse(await usageResp.Content.ReadAsStringAsync());
        var usageEl = usageDoc.RootElement.GetProperty("usage");
        Assert.Equal(300_000, usageEl.GetProperty("windowTokens").GetInt64());
        Assert.Equal("provider", usageEl.GetProperty("contextLimitSource").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenCodeAcpAdapter_And_Gateway_HandlePriorityTarget_Usage_ChildTool_And_NativeCompaction(bool useClientProfile)
    {
        var mockScript = Path.Combine(_rootDir, "mock-opencode.mjs");
        var mockCmd = Path.Combine(_rootDir, "mock-opencode.cmd");
        File.WriteAllText(mockScript, """
            import readline from 'node:readline';
            if (process.argv.includes('models')) {
              console.log('test/model');
              process.exit(0);
            }
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            const runtimeConfig = JSON.parse(process.env.OPENCODE_CONFIG_CONTENT || '{}');
            const clientProvider = Object.entries(runtimeConfig.provider || {}).find(([id]) => id.startsWith('bdtool-'));
            let expectedModel = 'test/model';
            if (clientProvider) {
              const [id, profile] = clientProvider;
              if (profile.options.baseURL !== 'http://127.0.0.1:43871/v1' || profile.options.apiKey !== '{env:BDTOOL_PROFILE_API_KEY}' ||
                  process.env.BDTOOL_PROFILE_API_KEY !== 'fixture-client-key' || !profile.models['client-model']) throw Error('wrong client provider');
              expectedModel = `${id}/client-model`;
            }
            let selectedModel;
            let turnCount = 0;
            rl.on('line', (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
               if (msg.method === 'initialize') {
                if (msg.params.protocolVersion !== 1 || JSON.stringify(msg.params.clientCapabilities) !== '{}') {
                  console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, error: { code: -32602, message: 'Invalid params' } }));
                  return;
                }
                process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { protocolVersion: 1, agentCapabilities: { loadSession: true } } }) + '\n');
                return;
              }
              if (msg.method === 'session/new') {
                process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { sessionId: 'ses_oc_real_1' } }) + '\n');
                return;
              }
              if (msg.method === 'session/resume') {
                process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { sessionId: msg.params.sessionId || 'ses_oc_real_1' } }) + '\n');
                return;
              }
              if (msg.method === 'session/set_model') {
                selectedModel = msg.params.modelId;
                const response = selectedModel === expectedModel ? { result: {} } : { error: { code: -32602, message: 'Unavailable model' } };
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, ...response }));
                return;
              }
              if (msg.method === 'session/prompt') {
                turnCount++;
                const promptText = (msg.params?.prompt?.[0]?.text || '');
                if (promptText.trim() === '/compact') {
                  process.stdout.write(JSON.stringify({
                    jsonrpc: '2.0',
                    method: 'session/update',
                    params: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'OpenCode 原生摘要：已完成测试压缩' } }
                  }) + '\n');
                  process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { stopReason: 'end_turn' } }) + '\n');
                  return;
                }
                if (selectedModel !== expectedModel) throw Error('prompt before model selection');
                process.stdout.write(JSON.stringify({
                  jsonrpc: '2.0',
                  method: 'session/update',
                  params: {
                    sessionUpdate: 'tool_call',
                    toolCallId: 'call_oc_1',
                    title: 'Explore codebase',
                    kind: 'read',
                    status: 'in_progress',
                    _meta: { 'opencode/child-session': { id: 'ses_child_1', title: 'Explore' } }
                  }
                }) + '\n');
                process.stdout.write(JSON.stringify({
                  jsonrpc: '2.0',
                  method: 'session/update',
                  params: {
                    sessionUpdate: 'tool_call_update',
                    toolCallId: 'call_oc_1',
                    status: 'completed',
                    content: [{ type: 'content', content: { type: 'text', text: 'Player.cs checked' } }]
                  }
                }) + '\n');
                process.stdout.write(JSON.stringify({
                  jsonrpc: '2.0',
                  method: 'session/update',
                  params: {
                    sessionUpdate: 'usage_update',
                    used: 4200,
                    size: 200000,
                    cost: { amount: 0.018, currency: 'USD' }
                  }
                }) + '\n');
                process.stdout.write(JSON.stringify({
                  jsonrpc: '2.0',
                  method: 'session/update',
                  params: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'OpenCode 执行完成。' } }
                }) + '\n');
                process.stdout.write(JSON.stringify({
                  jsonrpc: '2.0',
                  id: msg.id,
                  result: { stopReason: 'end_turn', usage: { inputTokens: 3500, outputTokens: 700, totalTokens: 4200 } }
                }) + '\n');
              }
            });
            """);
        File.WriteAllText(mockCmd, $"@echo off\r\nnode \"{mockScript}\" %*\r\n");

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            EditorProvider = "akio",
            DataRoot = _dataDir
        });
        var profileStore = runtime.ModelProfiles ?? new FileModelProfileStore(_dataDir);
        var client = profileStore.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Client", BaseUrl = "http://127.0.0.1:43871", ApiKey = "fixture-client-key",
            ModelId = "client-model", EnabledModels = ["client-model"], SetActive = true
        });
        var clientSelection = $"agg::{client.Id}::client-model";
        var workbench = new AgentWorkbenchService(
            profileStore,
            runtime.Catalog,
            runtime.Gateway,
            backendOptions: new WorkbenchBackendOptions
            {
                OpenCodeExecutablePath = mockCmd
            });

        using var gateway = new WorkbenchLoopbackGateway(
            profileStore,
            workbench,
            (projectPath, providerId) => new WorkbenchWorkspaceServices
            {
                ProjectPath = projectPath,
                ActiveProviderId = string.IsNullOrWhiteSpace(providerId) ? "akio" : providerId,
                Gateway = runtime.Gateway,
                Catalog = runtime.Catalog,
                CapabilityRegistry = runtime.CapabilityRegistry,
                Capabilities = runtime.Capabilities,
                ActivityQuery = runtime.ActivityQuery,
                ArtifactCatalog = runtime.ArtifactCatalog,
                CodexStatus = runtime.CodexStatus,
                CodexMcpRegistration = runtime.CodexMcpRegistration,
                Settings = runtime.Settings,
                Formation = runtime.Formation,
                UnityEnvironment = runtime.UnityEnvironment,
                UnityPackages = runtime.UnityPackages,
                UnityProjectSettings = runtime.UnityProjectSettings,
                BootstrapService = runtime.BootstrapService,
                AgentWorkbench = workbench
            },
            new WorkbenchGatewayOptions
            {
                InitialProjectPath = _projectDir,
                DataRoot = _dataDir,
                StorageRoot = _storageDir,
                StaticWebRoot = _webDir
            });
        await gateway.StartAsync();

        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

        using var targetsResp = await http.GetAsync("/api/v1/targets");
        targetsResp.EnsureSuccessStatusCode();
        using var targetsDoc = JsonDocument.Parse(await targetsResp.Content.ReadAsStringAsync());
        var firstTarget = targetsDoc.RootElement[0];
        Assert.Equal("opencode", firstTarget.GetProperty("provider").GetString());
        Assert.Equal("OC", firstTarget.GetProperty("badge").GetString());
        Assert.True(firstTarget.GetProperty("capabilities").GetProperty("supportsModelSelection").GetBoolean());
        Assert.Contains(firstTarget.GetProperty("modelList").EnumerateArray(), model => model.GetString() == "test/model");
        Assert.Contains(firstTarget.GetProperty("modelList").EnumerateArray(), model => model.GetString() == clientSelection);
        Assert.True(firstTarget.GetProperty("capabilities").GetProperty("supportsContextUsage").GetBoolean());
        Assert.True(firstTarget.GetProperty("capabilities").GetProperty("supportsNativeCompaction").GetBoolean());

        using var bootResp = await http.GetAsync("/api/v1/bootstrap");
        bootResp.EnsureSuccessStatusCode();
        using var bootDoc = JsonDocument.Parse(await bootResp.Content.ReadAsStringAsync());
        var wsId = bootDoc.RootElement.GetProperty("workspaces")[0].GetProperty("id").GetString()!;

        using var seatResp = await http.PostAsync(
            "/api/v1/groups",
            JsonContent(new
            {
                workspaceId = wsId,
                kind = "single",
                title = "OpenCode Seat",
                provider = "opencode",
                instanceId = "opencode",
                model = useClientProfile ? clientSelection : "test/model"
            }));
        seatResp.EnsureSuccessStatusCode();
        using var seatDoc = JsonDocument.Parse(await seatResp.Content.ReadAsStringAsync());
        var seatId = seatDoc.RootElement.GetProperty("seat").GetProperty("id").GetString()!;

        using var sendResp = await http.PostAsync(
            $"/api/v1/seats/{seatId}/messages",
            JsonContent(new
            {
                clientRequestId = "s32-oc-1",
                prompt = "请分析 Player.cs"
            }));
        sendResp.EnsureSuccessStatusCode();

        await WaitUntilAsync(async () =>
        {
            using var hResp = await http.GetAsync($"/api/v1/seats/{seatId}/history");
            using var hDoc = JsonDocument.Parse(await hResp.Content.ReadAsStringAsync());
            return !hDoc.RootElement.GetProperty("seat").GetProperty("running").GetBoolean()
                && hDoc.RootElement.GetProperty("items").GetArrayLength() >= 3;
        });

        using var histResp = await http.GetAsync($"/api/v1/seats/{seatId}/history");
        using var histDoc = JsonDocument.Parse(await histResp.Content.ReadAsStringAsync());
        var items = histDoc.RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.Contains(items, i => i.GetProperty("kind").GetString() == "toolCall"
            && (i.GetProperty("tool").GetProperty("name").GetString() ?? "").Contains("Explore", StringComparison.Ordinal));
        Assert.Contains(items, i => i.GetProperty("kind").GetString() == "assistantMessage"
            && (i.GetProperty("text").GetString() ?? "").Contains("OpenCode 执行完成", StringComparison.Ordinal));

        using var usageResp = await http.GetAsync($"/api/v1/seats/{seatId}/context-usage");
        usageResp.EnsureSuccessStatusCode();
        using var usageDoc = JsonDocument.Parse(await usageResp.Content.ReadAsStringAsync());
        var usageEl = usageDoc.RootElement.GetProperty("usage");
        Assert.Equal(4200, usageEl.GetProperty("usedTokens").GetInt64());
        Assert.Equal(200_000, usageEl.GetProperty("windowTokens").GetInt64());
        Assert.Equal(0.018, usageEl.GetProperty("costUsd").GetDouble(), 4);
        Assert.Equal("opencode", usageEl.GetProperty("contextLimitSource").GetString());
        Assert.True(usageEl.GetProperty("supportsNativeCompaction").GetBoolean());

        using var compactResp = await http.PostAsync($"/api/v1/seats/{seatId}/compact", JsonContent(new { }));
        compactResp.EnsureSuccessStatusCode();
        using var compactDoc = JsonDocument.Parse(await compactResp.Content.ReadAsStringAsync());
        Assert.True(compactDoc.RootElement.GetProperty("nativeCompacted").GetBoolean());
        Assert.Contains("OpenCode 原生摘要", compactDoc.RootElement.GetProperty("summary").GetString() ?? string.Empty, StringComparison.Ordinal);

        using var rejected = await http.PostAsync($"/api/v1/seats/{seatId}/messages", JsonContent(new
        {
            clientRequestId = "s32-oc-rejected", prompt = "Rejected selection", model = "test/unavailable"
        }));
        rejected.EnsureSuccessStatusCode();
        await WaitUntilAsync(async () =>
        {
            using var history = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/seats/{seatId}/history"));
            return history.RootElement.GetProperty("items").EnumerateArray().Any(item =>
                item.GetProperty("text").GetString()?.Contains("Unavailable model", StringComparison.Ordinal) == true);
        });
    }

    [Fact]
    public async Task ClaudeStreamJsonAdapter_ParsesResultUsageCostAndContextWindow()
    {
        var mockScript = Path.Combine(_rootDir, "mock-claude.mjs");
        var mockCmd = Path.Combine(_rootDir, "mock-claude.cmd");
        File.WriteAllText(mockScript, """
            process.stdout.write(JSON.stringify({
              type: 'assistant',
              message: { content: [{ type: 'text', text: 'Claude 响应完成' }] }
            }) + '\n');
            process.stdout.write(JSON.stringify({
              type: 'result',
              session_id: 'claude_ses_1',
              is_error: false,
              result: 'Claude 响应完成',
              total_cost_usd: 0.025,
              usage: {
                input_tokens: 1000,
                cache_read_input_tokens: 400,
                cache_creation_input_tokens: 100,
                output_tokens: 250
              },
              modelUsage: {
                'claude-sonnet-4-5': { contextWindow: 200000 }
              }
            }) + '\n');
            """);
        File.WriteAllText(mockCmd, $"@echo off\r\nnode \"{mockScript}\" %*\r\n");

        var adapter = new ClaudeStreamJsonAdapter(mockCmd);
        var events = new List<AgentStreamEvent>();
        var session = new AgentSessionRecord { SessionId = "s-claude", ProjectPath = _projectDir, BackendId = "claude" };
        var assistant = new AgentMessageRecord { MessageId = "m-1", Role = "assistant" };

        await adapter.RunTurnAsync(
            session,
            new AgentTurnRequest { ProjectPath = _projectDir, Prompt = "hi" },
            profile: null,
            apiKey: null,
            assistant,
            "turn-1",
            e => events.Add(e),
            CancellationToken.None);

        var usageEvent = Assert.Single(events, e => e.Kind == AgentStreamEventKind.ContextUsageUpdated);
        Assert.NotNull(usageEvent.Usage);
        Assert.Equal(1750, usageEvent.Usage!.UsedTokens);
        Assert.Equal(200_000, usageEvent.Usage.WindowTokens);
        Assert.Equal(0.025, usageEvent.Usage.CostUsd!.Value, 4);
        Assert.Equal("claude", usageEvent.Usage.ContextLimitSource);
    }

    [Fact]
    public async Task FormationPropose_AskApproveReject_And_AutoPolicy_WorkEndToEnd()
    {
        var step = 0;
        await using var llmServer = StartMockHttpServer((_, reqBody) =>
        {
            using var reqDoc = JsonDocument.Parse(reqBody);
            var messages = reqDoc.RootElement.GetProperty("messages");
            var lastRole = messages[messages.GetArrayLength() - 1].GetProperty("role").GetString();
            if (lastRole == "tool")
            {
                return (200, "text/event-stream",
                    """data: {"choices":[{"delta":{"content":"编队方案已提交。"}}]}""" + "\n\n" +
                    """data: {"choices":[{"finish_reason":"stop"}]}""" + "\n\n" +
                    "data: [DONE]\n\n");
            }

            step++;
            var toolArgs = JsonSerializer.Serialize(new
            {
                objective = $"Stage32 协作任务 #{step}",
                summary = "由 AI 自主拆分执行与代码审查",
                seats = new[]
                {
                    new { role = "coordinator", roleConstraint = "unity-architect", model = "", writePaths = Array.Empty<string>() },
                    new { role = "executor", roleConstraint = "general-assistant", model = "", writePaths = new[] { "Assets/Scripts" } },
                    new { role = "reviewer", roleConstraint = "code-reviewer", model = "", writePaths = Array.Empty<string>() }
                },
                tasks = new[]
                {
                    new { title = "修改 Player 脚本", seatRole = "executor", description = "更新血量逻辑", writePaths = new[] { "Assets/Scripts" } },
                    new { title = "审查改动", seatRole = "reviewer", description = "只读审查", writePaths = Array.Empty<string>() }
                }
            });
            var ssePayload = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new
                    {
                        delta = new
                        {
                            tool_calls = new[]
                            {
                                new
                                {
                                    index = 0,
                                    id = $"call_prop_{step}",
                                    type = "function",
                                    function = new { name = "formation__propose", arguments = toolArgs }
                                }
                            }
                        }
                    }
                }
            });
            return (200, "text/event-stream",
                $"data: {ssePayload}\n\n" +
                """data: {"choices":[{"finish_reason":"tool_calls"}]}""" + "\n\n" +
                "data: [DONE]\n\n");
        });

        var profileStore = new FileModelProfileStore(_dataDir);
        var profile = profileStore.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Stage32 Proposal OpenAI",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            BaseUrl = llmServer.BaseUrl,
            ModelId = "gpt-5.2",
            ApiKey = "sk-stage32-prop"
        });
        profileStore.SetActiveProfile(profile.Id);

        using var gateway = BDToolComposition.CreateWorkbenchGateway(new WorkbenchGatewayOptions
        {
            InitialProjectPath = _projectDir,
            DataRoot = _dataDir,
            StorageRoot = _storageDir,
            StaticWebRoot = _webDir
        });
        await gateway.StartAsync();

        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

        using var bootResp = await http.GetAsync("/api/v1/bootstrap");
        bootResp.EnsureSuccessStatusCode();
        using var bootDoc = JsonDocument.Parse(await bootResp.Content.ReadAsStringAsync());
        Assert.Equal("ask", bootDoc.RootElement.GetProperty("preferences").GetProperty("formationPolicy").GetString());
        var wsId = bootDoc.RootElement.GetProperty("workspaces")[0].GetProperty("id").GetString()!;

        using var seatResp = await http.PostAsync(
            "/api/v1/groups",
            JsonContent(new { workspaceId = wsId, kind = "single", title = "Proposal Seat", provider = "dsh", instanceId = "direct-model" }));
        seatResp.EnsureSuccessStatusCode();
        using var seatDoc = JsonDocument.Parse(await seatResp.Content.ReadAsStringAsync());
        var seatId = seatDoc.RootElement.GetProperty("seat").GetProperty("id").GetString()!;

        // 1) ask mode: proposal item is emitted and waiting for decision
        using var send1 = await http.PostAsync(
            $"/api/v1/seats/{seatId}/messages",
            JsonContent(new { clientRequestId = "s32-prop-1", prompt = "请拆分编队完成改造" }));
        send1.EnsureSuccessStatusCode();

        JsonElement? proposalItem = null;
        await WaitUntilAsync(async () =>
        {
            using var hResp = await http.GetAsync($"/api/v1/seats/{seatId}/history");
            using var hDoc = JsonDocument.Parse(await hResp.Content.ReadAsStringAsync());
            var running = hDoc.RootElement.GetProperty("seat").GetProperty("running").GetBoolean();
            var found = hDoc.RootElement.GetProperty("items").EnumerateArray()
                .FirstOrDefault(i => i.GetProperty("kind").GetString() == "formationProposal");
            if (!running && found.ValueKind == JsonValueKind.Object)
            {
                proposalItem = found.Clone();
                return true;
            }
            return false;
        });

        Assert.NotNull(proposalItem);
        var fp = proposalItem!.Value.GetProperty("formationProposal");
        Assert.Equal("Stage32 协作任务 #1", fp.GetProperty("objective").GetString());
        var members = fp.GetProperty("members").EnumerateArray().ToList();
        Assert.Equal(3, members.Count);
        Assert.Equal("code-reviewer", members[2].GetProperty("rolePresetId").GetString());
        Assert.False(string.IsNullOrWhiteSpace(members[1].GetProperty("task").GetString()));
        var proposalId = fp.GetProperty("proposalId").GetString()!;

        // 2) approve proposal -> creates formation & seats with RolePresetId
        using var approveResp = await http.PostAsync(
            $"/api/v1/seats/{seatId}/formation-proposals/{proposalId}",
            JsonContent(new { decision = "approve" }));
        approveResp.EnsureSuccessStatusCode();
        using var approveDoc = JsonDocument.Parse(await approveResp.Content.ReadAsStringAsync());
        Assert.Equal("approve", approveDoc.RootElement.GetProperty("decision").GetString());
        Assert.False(string.IsNullOrWhiteSpace(approveDoc.RootElement.GetProperty("formationRunId").GetString()));

        using var bootAfterApprove = await http.GetAsync("/api/v1/bootstrap");
        using var bootAfterDoc = JsonDocument.Parse(await bootAfterApprove.Content.ReadAsStringAsync());
        Assert.Contains(bootAfterDoc.RootElement.GetProperty("seats").EnumerateArray(),
            s => s.GetProperty("rolePresetId").GetString() == "code-reviewer");

        // 3) switch formationPolicy -> auto and verify automatic formation creation
        using var prefResp = await http.PutAsync("/api/v1/preferences", JsonContent(new { formationPolicy = "auto" }));
        prefResp.EnsureSuccessStatusCode();
        using var prefDoc = JsonDocument.Parse(await prefResp.Content.ReadAsStringAsync());
        Assert.Equal("auto", prefDoc.RootElement.GetProperty("formationPolicy").GetString());

        using var send2 = await http.PostAsync(
            $"/api/v1/seats/{seatId}/messages",
            JsonContent(new { clientRequestId = "s32-prop-2", prompt = "请自动拉编队执行第二个任务" }));
        send2.EnsureSuccessStatusCode();

        await WaitUntilAsync(async () =>
        {
            using var hResp = await http.GetAsync($"/api/v1/seats/{seatId}/history");
            using var hDoc = JsonDocument.Parse(await hResp.Content.ReadAsStringAsync());
            return hDoc.RootElement.GetProperty("items").EnumerateArray()
                .Any(i => i.GetProperty("kind").GetString() == "systemNotice"
                    && (i.GetProperty("text").GetString() ?? "").Contains("已按编队策略（auto）自动创建编队", StringComparison.Ordinal));
        });
    }

    [Fact]
    public async Task ActivityEndpoint_ReturnsHumanSummary_ForRecordedOperations()
    {
        using var gateway = BDToolComposition.CreateWorkbenchGateway(new WorkbenchGatewayOptions
        {
            InitialProjectPath = _projectDir,
            DataRoot = _dataDir,
            StorageRoot = _storageDir,
            StaticWebRoot = _webDir
        });
        await gateway.StartAsync();

        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

        using var bootResp = await http.GetAsync("/api/v1/bootstrap");
        using var bootDoc = JsonDocument.Parse(await bootResp.Content.ReadAsStringAsync());
        var wsId = bootDoc.RootElement.GetProperty("workspaces")[0].GetProperty("id").GetString()!;

        using var execResp = await http.PostAsync(
            "/api/v1/bdtool/operations/execute",
            JsonContent(new
            {
                workspaceId = wsId,
                operationId = "workspace.read",
                inputJson = """{"relativePath":"Assets/Scripts/Player.cs"}""",
                dryRun = false
            }));
        execResp.EnsureSuccessStatusCode();

        using var actResp = await http.GetAsync($"/api/v1/bdtool/activity?workspaceId={Uri.EscapeDataString(wsId)}&limit=10");
        actResp.EnsureSuccessStatusCode();
        using var actDoc = JsonDocument.Parse(await actResp.Content.ReadAsStringAsync());
        var summary = actDoc.RootElement.GetProperty("summaries")[0];
        var humanSummary = summary.GetProperty("humanSummary").GetString();
        Assert.False(string.IsNullOrWhiteSpace(humanSummary));
        Assert.Contains("workspace.read", humanSummary!, StringComparison.Ordinal);
        Assert.DoesNotContain("{", humanSummary!, StringComparison.Ordinal);
    }

    private static StringContent JsonContent(object value) =>
        new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate, int timeoutMs = 15_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (await predicate())
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException("Timed out waiting for condition in Stage32EndToEndTests.");
    }

    private static MockHttpServer StartMockHttpServer(Func<string, string, (int StatusCode, string ContentType, string Body)> handler)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        return new MockHttpServer(listener, $"http://127.0.0.1:{port}/v1", handler);
    }

    private sealed class MockHttpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly Func<string, string, (int StatusCode, string ContentType, string Body)> _handler;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public string BaseUrl { get; }

        public MockHttpServer(
            TcpListener listener,
            string baseUrl,
            Func<string, string, (int StatusCode, string ContentType, string Body)> handler)
        {
            _listener = listener;
            BaseUrl = baseUrl;
            _handler = handler;
            _loop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient? client = null;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    _ = Task.Run(() => HandleClientAsync(client));
                }
                catch
                {
                    client?.Dispose();
                    if (_cts.IsCancellationRequested) break;
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            await using (var stream = client.GetStream())
            {
                var buffer = new byte[8192];
                var requestBytes = new MemoryStream();
                int headerEnd = -1;
                while (headerEnd < 0)
                {
                    var read = await stream.ReadAsync(buffer);
                    if (read <= 0) return;
                    requestBytes.Write(buffer, 0, read);
                    var raw = Encoding.UTF8.GetString(requestBytes.ToArray());
                    headerEnd = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                }

                var rawText = Encoding.UTF8.GetString(requestBytes.ToArray());
                var headerSection = rawText[..headerEnd];
                var firstLine = headerSection.Split("\r\n")[0];
                var path = firstLine.Split(' ').Length > 1 ? firstLine.Split(' ')[1] : "/";
                var contentLength = 0;
                foreach (var line in headerSection.Split("\r\n"))
                {
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                        && int.TryParse(line["Content-Length:".Length..].Trim(), out var len))
                    {
                        contentLength = len;
                    }
                }

                var bodyOffset = Encoding.UTF8.GetByteCount(rawText[..(headerEnd + 4)]);
                while (requestBytes.Length - bodyOffset < contentLength)
                {
                    var read = await stream.ReadAsync(buffer);
                    if (read <= 0) break;
                    requestBytes.Write(buffer, 0, read);
                }

                var allBytes = requestBytes.ToArray();
                var bodyText = Encoding.UTF8.GetString(allBytes, bodyOffset, Math.Min(contentLength, allBytes.Length - bodyOffset));
                var (statusCode, contentType, respBody) = _handler(path, bodyText);
                var bodyBytes = Encoding.UTF8.GetBytes(respBody);
                var statusText = statusCode == 200 ? "OK" : "Error";
                var headers = $"HTTP/1.1 {statusCode} {statusText}\r\nContent-Type: {contentType}; charset=utf-8\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
                var headerBytes = Encoding.ASCII.GetBytes(headers);
                await stream.WriteAsync(headerBytes);
                await stream.WriteAsync(bodyBytes);
                await stream.FlushAsync();
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _loop; } catch { }
            _cts.Dispose();
        }
    }
}
