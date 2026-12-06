using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using BDTool.Composition;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Workbench;
using BDTool.Core.Workbench;
using BDTool.Orchestration.Workbench;
using BDTool.Presentation.Modules;
using BDTool.Presentation.Navigation;
using BDTool.Presentation.States;
using BDTool.Presentation.ViewModels;
using BDTool.Tests.Support;

namespace BDTool.Tests;

/// <summary>
/// Stage 9 测试：CC-Switch 模型/加密密钥管理、Direct LLM SSE + Gateway Tool Calling、
/// Codex/Claude/ACP CLI 适配器与 Desktop Workbench/Models ViewModel 联调。
/// </summary>
public sealed class Stage9WorkbenchAndModelSwitchTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _storeDir;
    private readonly string _projectDir;

    public Stage9WorkbenchAndModelSwitchTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "bdtool-stage9-tests-" + Guid.NewGuid().ToString("N"));
        _storeDir = Path.Combine(_tempRoot, "store");
        _projectDir = Path.Combine(_tempRoot, "UnityProject");
        Directory.CreateDirectory(_storeDir);
        Directory.CreateDirectory(Path.Combine(_projectDir, "Assets"));
        Directory.CreateDirectory(Path.Combine(_projectDir, "ProjectSettings"));
        Directory.CreateDirectory(Path.Combine(_projectDir, "Packages"));
        File.WriteAllText(Path.Combine(_projectDir, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.6.0f1\n");
        File.WriteAllText(Path.Combine(_projectDir, "Packages", "manifest.json"), "{\"dependencies\":{}}\n");
        File.WriteAllText(Path.Combine(_projectDir, "Assets", "Stage9Note.txt"), "hello-stage9-unity");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void SecretProtector_RoundTripsAndMasksWithoutPlaintextLeak()
    {
        const string secret = "sk-test-secret-1234567890-abcdef";
        var protectedPayload = SecretProtector.Protect(secret);

        Assert.False(string.IsNullOrWhiteSpace(protectedPayload));
        Assert.DoesNotContain(secret, protectedPayload, StringComparison.Ordinal);
        Assert.Equal(secret, SecretProtector.Unprotect(protectedPayload));
        Assert.Equal("sk-te...ef", SecretProtector.MaskApiKey(secret));
        Assert.Equal("****", SecretProtector.MaskApiKey("short"));

        var corrupted = protectedPayload[..^4] + "AAAA";
        var ex = Assert.ThrowsAny<Exception>(() => SecretProtector.Unprotect(corrupted));
        Assert.DoesNotContain(secret, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FileModelProfileStore_ManagesProfilesProbesAndSyncsCliWithBackups()
    {
        var handler = new StubHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("/v1/models", StringComparison.Ordinal) && req.Headers.Authorization?.Parameter == "sk-openai-123456")
            {
                return JsonResponse("""{"data":[{"id":"gpt-5.2"},{"id":"gpt-5-mini"}]}""");
            }

            if (url.EndsWith("/v1/models", StringComparison.Ordinal) && req.Headers.Contains("x-api-key"))
            {
                return JsonResponse("""{"data":[{"id":"claude-sonnet-4-5"}]}""");
            }

            if (url.Contains("/v1beta/models?key=gem-key-999999", StringComparison.Ordinal))
            {
                return JsonResponse("""{"models":[{"name":"models/gemini-2.5-pro"}]}""");
            }

            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        });

        var store = new FileModelProfileStore(_storeDir, handler);

        var openAi = store.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "OpenAI Main",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            BaseUrl = "https://api.openai.com/v1",
            ModelId = "gpt-5.2",
            ApiKey = "sk-openai-123456"
        });
        Assert.True(openAi.IsActive);
        Assert.True(openAi.HasApiKey);

        var claude = store.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Claude API",
            ProviderKind = ModelProviderKind.Anthropic,
            BaseUrl = "https://api.anthropic.com",
            ModelId = "claude-sonnet-4-5",
            ApiKey = "sk-ant-987654321"
        });

        var gemini = store.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Gemini API",
            ProviderKind = ModelProviderKind.Gemini,
            BaseUrl = "https://generativelanguage.googleapis.com",
            ModelId = "gemini-2.5-pro",
            ApiKey = "gem-key-999999"
        });

        // Verify zero plaintext keys written on disk
        var profilesJson = File.ReadAllText(Path.Combine(_storeDir, "model-profiles.json"));
        var keysJson = File.ReadAllText(Path.Combine(_storeDir, "model-keys.json"));
        Assert.DoesNotContain("sk-openai-123456", profilesJson, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-openai-123456", keysJson, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-ant-987654321", keysJson, StringComparison.Ordinal);

        // Save without ApiKey preserves original key; Save with "" clears key
        store.SaveProfile(new ModelProfileSaveRequest
        {
            Id = openAi.Id,
            DisplayName = "OpenAI Updated",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            BaseUrl = "https://api.openai.com/v1",
            ModelId = "gpt-5.2",
            ApiKey = null
        });
        Assert.Equal("sk-openai-123456", store.ResolveDecryptedApiKey(openAi.Id));

        // Probe HTTP endpoints
        var probeOpenAi = await store.ProbeProfileAsync(openAi.Id, CancellationToken.None);
        Assert.True(probeOpenAi.Reachable);
        Assert.Contains("gpt-5.2", probeOpenAi.DiscoveredModels);

        var probeClaude = await store.ProbeProfileAsync(claude.Id, CancellationToken.None);
        Assert.True(probeClaude.Reachable);
        Assert.Contains("claude-sonnet-4-5", probeClaude.DiscoveredModels);

        var probeGemini = await store.ProbeProfileAsync(gemini.Id, CancellationToken.None);
        Assert.True(probeGemini.Reachable);
        Assert.Contains("gemini-2.5-pro", probeGemini.DiscoveredModels);

        // Sync to project .codex/config.toml preserves existing mcp_servers.bdtool & creates backup
        var codexDir = Path.Combine(_projectDir, ".codex");
        Directory.CreateDirectory(codexDir);
        var tomlPath = Path.Combine(codexDir, "config.toml");
        File.WriteAllText(tomlPath, "[mcp_servers.bdtool]\ncommand = \"dotnet\"\n");

        var syncRes = store.SyncToCliHost(openAi.Id, "project-codex", _projectDir);
        Assert.True(syncRes.Succeeded);
        Assert.True(File.Exists(syncRes.BackedUpPath));
        var updatedToml = File.ReadAllText(tomlPath);
        Assert.Contains("[mcp_servers.bdtool]", updatedToml, StringComparison.Ordinal);
        Assert.Contains("gpt-5.2", updatedToml, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-openai-123456", updatedToml, StringComparison.Ordinal);

        // SetActive & Delete
        var activated = store.SetActiveProfile(claude.Id);
        Assert.True(activated.IsActive);
        Assert.Equal(claude.Id, store.GetActiveProfile()?.Id);
        Assert.True(store.DeleteProfile(claude.Id));
        Assert.NotEqual(claude.Id, store.GetActiveProfile()?.Id);
    }

    [Fact]
    public async Task AgentWorkbench_DirectLlmToolCalling_ExecutesThroughGatewayWithPermissionGates()
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            EditorProvider = "akio"
        });

        var store = new FileModelProfileStore(_storeDir);
        var openAiProfile = store.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Mock OpenAI",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            BaseUrl = "https://mock.local/v1",
            ModelId = "gpt-5.2",
            ApiKey = "sk-mock-secret-key-999"
        });

        var callCount = 0;
        var handler = new StubHttpMessageHandler(req =>
        {
            callCount++;
            if (callCount == 1)
            {
                // Round 1: ask Gateway to read Assets/Stage9Note.txt
                var sse = string.Join("\n\n", new[]
                {
                    "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"function\":{\"name\":\"workspace__read\",\"arguments\":\"{\\\"relativePath\\\":\\\"Assets/Stage9Note.txt\\\"}\"}}]}}]}",
                    "data: [DONE]"
                }) + "\n\n";
                return SseResponse(sse);
            }

            // Round 2: verify tool result was fed back and return final assistant message
            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            Assert.Contains("hello-stage9-unity", body, StringComparison.Ordinal);
            var finalSse = string.Join("\n\n", new[]
            {
                "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"已读取文件。\",\"content\":\"文件内容是 hello-stage9-unity。\"}}]}",
                "data: [DONE]"
            }) + "\n\n";
            return SseResponse(finalSse);
        });

        var workbench = new AgentWorkbenchService(
            store,
            runtime.Catalog,
            runtime.Gateway,
            httpMessageHandler: handler);

        // Verify all 71 implemented operations are projected in GatewayToolBridge
        var bridge = new GatewayToolBridge(runtime.Catalog, runtime.Gateway);
        var defs = bridge.GetToolDefinitions();
        Assert.Equal(runtime.Catalog.GetAll().Count(d => d.Implemented), defs.Count);
        Assert.Contains(defs, d => d.OperationId == "unity.script.create");
        Assert.Contains(defs, d => d.OperationId == "unity.package.install");

        var events = new List<AgentStreamEvent>();
        var session = workbench.CreateSession(_projectDir, null, AgentWorkbenchService.DirectModelBackendId, openAiProfile.Id, AgentPermissionMode.ConfirmWrites);
        var result = await workbench.RunTurnAsync(
            new AgentTurnRequest
            {
                SessionId = session.SessionId,
                ProjectPath = _projectDir,
                Prompt = "读取 Assets/Stage9Note.txt 并告诉我内容",
                BackendId = AgentWorkbenchService.DirectModelBackendId,
                ProfileId = openAiProfile.Id,
                PermissionMode = AgentPermissionMode.ConfirmWrites
            },
            ev => events.Add(ev),
            (_, _) => Task.FromResult(true),
            CancellationToken.None);

        var assistant = Assert.Single(result.Messages, m => m.Role == "assistant");
        Assert.Equal("文件内容是 hello-stage9-unity。", assistant.Content);
        Assert.Equal("已读取文件。", assistant.ReasoningContent);
        var toolCall = Assert.Single(assistant.ToolCalls);
        Assert.Equal("workspace__read", toolCall.ToolName);
        Assert.Equal("completed", toolCall.Status);
        Assert.False(string.IsNullOrWhiteSpace(toolCall.ActivityId));

        // Verify Activity was actually recorded in project store
        var activityRecord = await runtime.ActivityQuery.GetAsync(toolCall.ActivityId, CancellationToken.None);
        Assert.NotNull(activityRecord);
        Assert.Equal("workspace.read", activityRecord.OperationId);

        // Verify ReadOnly blocks mutating tool (without dryRun:true)
        var denied = await bridge.ExecuteToolAsync(
            "workspace__apply",
            """{"path":"Assets/New.txt","content":"abc"}""",
            "c2",
            _projectDir,
            AgentPermissionMode.ReadOnly,
            "agent",
            session.SessionId,
            "trace1",
            null,
            CancellationToken.None);
        Assert.True(denied.IsError);
        Assert.Equal("PERMISSION_DENIED", denied.ToolCall.ErrorCode);
    }

    [Fact]
    public async Task AgentWorkbench_AnthropicAndGeminiAdapters_StreamAndCallTools()
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            EditorProvider = "akio"
        });

        var store = new FileModelProfileStore(_storeDir);
        var claude = store.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Mock Claude",
            ProviderKind = ModelProviderKind.Anthropic,
            BaseUrl = "https://mock.anthropic.local",
            ModelId = "claude-sonnet-4-5",
            ApiKey = "sk-ant-test-key"
        });
        var gemini = store.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Mock Gemini",
            ProviderKind = ModelProviderKind.Gemini,
            BaseUrl = "https://mock.gemini.local",
            ModelId = "gemini-2.5-pro",
            ApiKey = "gem-test-key"
        });

        var claudeRound = 0;
        var handler = new StubHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/v1/messages", StringComparison.Ordinal))
            {
                claudeRound++;
                if (claudeRound == 1)
                {
                    return SseResponse(
                        "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"tool_use\",\"id\":\"tu_1\",\"name\":\"workspace__read\",\"input\":{}}}\n\n" +
                        "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{\\\"relativePath\\\":\\\"Assets/Stage9Note.txt\\\"}\"}}\n\n" +
                        "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");
                }

                return SseResponse(
                    "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"Claude 完成读取。\"}}\n\n" +
                    "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");
            }

            if (url.Contains(":streamGenerateContent", StringComparison.Ordinal))
            {
                return SseResponse(
                    "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"Gemini 流式回复完成。\"}]}}]}\n\n");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var workbench = new AgentWorkbenchService(store, runtime.Catalog, runtime.Gateway, httpMessageHandler: handler);

        var claudeRes = await workbench.RunTurnAsync(
            new AgentTurnRequest
            {
                ProjectPath = _projectDir,
                Prompt = "用 Claude 读取",
                BackendId = AgentWorkbenchService.DirectModelBackendId,
                ProfileId = claude.Id
            },
            _ => { },
            null,
            CancellationToken.None);
        var claudeAssistant = Assert.Single(claudeRes.Messages, m => m.Role == "assistant");
        Assert.Equal("Claude 完成读取。", claudeAssistant.Content);
        Assert.Single(claudeAssistant.ToolCalls);

        var geminiRes = await workbench.RunTurnAsync(
            new AgentTurnRequest
            {
                ProjectPath = _projectDir,
                Prompt = "用 Gemini 回答",
                BackendId = AgentWorkbenchService.DirectModelBackendId,
                ProfileId = gemini.Id
            },
            _ => { },
            null,
            CancellationToken.None);
        var geminiAssistant = Assert.Single(geminiRes.Messages, m => m.Role == "assistant");
        Assert.Equal("Gemini 流式回复完成。", geminiAssistant.Content);
    }

    [Fact]
    public async Task CliAdapters_CodexAndAcp_WorkWithMockStdioProcesses()
    {
        var mockCodexCmd = Path.Combine(_tempRoot, "mock-codex.cmd");
        var mockCodexPs1 = Path.Combine(_tempRoot, "mock-codex.ps1");
        File.WriteAllText(mockCodexPs1, """
            $in = [Console]::In
            while ($null -ne ($line = $in.ReadLine())) {
                if ([string]::IsNullOrWhiteSpace($line)) { continue }
                $msg = $line | ConvertFrom-Json
                if ($msg.method -eq 'initialize') {
                    Write-Output (@{jsonrpc='2.0'; id=$msg.id; result=@{}} | ConvertTo-Json -Compress)
                } elseif ($msg.method -eq 'thread/start') {
                    Write-Output (@{jsonrpc='2.0'; id=$msg.id; result=@{thread=@{id='thr_mock_1'}}} | ConvertTo-Json -Compress)
                } elseif ($msg.method -eq 'turn/start') {
                    Write-Output (@{jsonrpc='2.0'; id=$msg.id; result=@{turn=@{id='turn_mock_1'}}} | ConvertTo-Json -Compress)
                    Write-Output (@{jsonrpc='2.0'; method='item/agentMessage/delta'; params=@{delta='Codex Mock OK'}} | ConvertTo-Json -Compress)
                    Write-Output (@{jsonrpc='2.0'; method='turn/completed'; params=@{turn=@{id='turn_mock_1'; status='completed'}}} | ConvertTo-Json -Compress)
                    break
                }
            }
            """);
        File.WriteAllText(mockCodexCmd, $"@echo off\r\npowershell -NoLogo -NoProfile -ExecutionPolicy Bypass -File \"{mockCodexPs1}\" %*\r\n");

        var mockAcpCmd = Path.Combine(_tempRoot, "mock-acp.cmd");
        var mockAcpPs1 = Path.Combine(_tempRoot, "mock-acp.ps1");
        File.WriteAllText(mockAcpPs1, """
            $line = [Console]::In.ReadLine()
            Write-Output '{"type":"text_delta","text":"ACP Mock OK"}'
            Write-Output '{"type":"result","status":"completed"}'
            """);
        File.WriteAllText(mockAcpCmd, $"@echo off\r\npowershell -NoLogo -NoProfile -ExecutionPolicy Bypass -File \"{mockAcpPs1}\"\r\n");

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            EditorProvider = "akio"
        });
        var store = new FileModelProfileStore(_storeDir);
        var acpProfile = store.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Mock ACP",
            ProviderKind = ModelProviderKind.AcpCli,
            CustomCliCommand = mockAcpCmd
        });

        var workbench = new AgentWorkbenchService(
            store,
            runtime.Catalog,
            runtime.Gateway,
            backendOptions: new WorkbenchBackendOptions
            {
                CodexExecutablePath = mockCodexCmd,
                CustomCliCommandOverride = mockAcpCmd
            });

        var backends = workbench.ListBackends();
        Assert.True(backends.Single(b => b.Id == AgentWorkbenchService.CodexBackendId).Available);
        Assert.True(backends.Single(b => b.Id == AgentWorkbenchService.AcpCustomBackendId).Available);

        var codexRes = await workbench.RunTurnAsync(
            new AgentTurnRequest
            {
                ProjectPath = _projectDir,
                Prompt = "Hello codex",
                BackendId = AgentWorkbenchService.CodexBackendId
            },
            _ => { },
            null,
            CancellationToken.None);
        Assert.Equal("thr_mock_1", codexRes.ExternalThreadId);
        Assert.Equal("Codex Mock OK", codexRes.Messages.Last().Content);

        var acpRes = await workbench.RunTurnAsync(
            new AgentTurnRequest
            {
                ProjectPath = _projectDir,
                Prompt = "Hello acp",
                BackendId = AgentWorkbenchService.AcpCustomBackendId,
                ProfileId = acpProfile.Id
            },
            _ => { },
            null,
            CancellationToken.None);
        Assert.Equal("ACP Mock OK", acpRes.Messages.Last().Content);
    }

    [Fact]
    public async Task Presentation_WorkbenchAndModelProfilesViewModels_IntegrateWithShell()
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            EditorProvider = "akio"
        });
        var store = new FileModelProfileStore(_storeDir);
        var workbench = new AgentWorkbenchService(store, runtime.Catalog, runtime.Gateway);

        ShellViewModel? shell = null;
        var ports = new DesktopModulePorts
        {
            ProjectPath = _projectDir,
            ExplicitlyBound = true,
            ActiveProviderId = "akio",
            Gateway = runtime.Gateway,
            Catalog = runtime.Catalog,
            CapabilityRegistry = runtime.CapabilityRegistry,
            ModelProfiles = store,
            AgentWorkbench = workbench,
            OnNavigateToModule = (modId, actId) => shell?.NavigateToModule(modId, actId)
        };

        var caps = await runtime.Capabilities.GetAsync(CancellationToken.None);
        shell = new ShellViewModel(
            new ModuleRegistry(StandardModules.Create(runtime.ActivityQuery, new HashSet<string>(), ports, includeWorkbench: true)),
            caps,
            _projectDir,
            "未运行",
            "akio",
            string.Empty,
            ports);

        Assert.Equal(10, shell.NavigationItems.Count);
        Assert.Equal("workbench", shell.SelectedNavigation?.Id);
        Assert.IsType<WorkbenchPageViewModel>(shell.CurrentPage);

        // Toggle inspector & activity drawer
        Assert.True(shell.IsInspectorOpen);
        shell.ToggleInspectorCommand.Execute(null);
        Assert.False(shell.IsInspectorOpen);

        Assert.True(shell.IsActivityDrawerOpen);
        shell.ToggleActivityDrawerCommand.Execute(null);
        Assert.False(shell.IsActivityDrawerOpen);

        // ModelProfilesPageViewModel CRUD
        var modelsVm = new ModelProfilesPageViewModel(ports);
        modelsVm.NewProfileCommand.Execute(null);
        modelsVm.EditDisplayName = "UI Saved Model";
        modelsVm.EditBaseUrl = "https://api.deepseek.com/v1";
        modelsVm.EditModelId = "deepseek-chat";
        modelsVm.EditApiKey = "sk-deepseek-ui-key";
        modelsVm.SaveProfileCommand.Execute(null);
        Assert.Single(modelsVm.Profiles);
        Assert.Equal(StatusSemantic.Success, modelsVm.StatusSemantic);
        Assert.Equal("sk-de...ey", modelsVm.Profiles[0].MaskedApiKey);
    }

    [Fact]
    public async Task DirectLlm_ToolLimitTriggersFinalSummaryPass_And_EmptyOrInterruptedStreamFailsExplicitly()
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            EditorProvider = "akio"
        });

        var store = new FileModelProfileStore(_storeDir);
        var openAiProfile = store.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Mock OpenAI",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            BaseUrl = "https://mock.local/v1",
            ModelId = "gpt-5.2",
            ApiKey = "sk-mock-secret"
        });
        var geminiProfile = store.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Mock Gemini",
            ProviderKind = ModelProviderKind.Gemini,
            BaseUrl = "https://mock.gemini.local",
            ModelId = "gemini-2.5-pro",
            ApiKey = "gem-mock-secret"
        });

        // 1. OpenAI reaches maxToolRounds=2 -> 3rd request omits tools and produces final summary
        var openAiCalls = 0;
        var summaryHandler = new StubHttpMessageHandler(req =>
        {
            openAiCalls++;
            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            if (openAiCalls <= 2)
            {
                Assert.Contains("\"tools\"", body, StringComparison.Ordinal);
                return SseResponse(
                    $"data: {{\"choices\":[{{\"delta\":{{\"tool_calls\":[{{\"index\":0,\"id\":\"call_{openAiCalls}\",\"function\":{{\"name\":\"workspace__read\",\"arguments\":\"{{\\\"relativePath\\\":\\\"Assets/Stage9Note.txt\\\"}}\"}}}}]}}}}]}}\n\n" +
                    "data: [DONE]\n\n");
            }

            Assert.DoesNotContain("\"tools\"", body, StringComparison.Ordinal);
            return SseResponse(
                "data: {\"choices\":[{\"delta\":{\"content\":\"已完成读取并总结。\"}}]}\n\n" +
                "data: [DONE]\n\n");
        });

        var runner = new DirectLlmAgentRunner(
            store,
            new GatewayToolBridge(runtime.Catalog, runtime.Gateway),
            httpMessageHandler: summaryHandler,
            maxToolRounds: 2);
        var session = new AgentSessionRecord { SessionId = "ses-max-rounds", ProjectPath = _projectDir, ProfileId = openAiProfile.Id };
        var assistantMsg = new AgentMessageRecord { MessageId = "msg-1", Role = "assistant" };
        await runner.RunTurnAsync(
            session,
            new AgentTurnRequest { SessionId = session.SessionId, ProjectPath = _projectDir, Prompt = "检查文件" },
            openAiProfile,
            assistantMsg,
            "turn-max",
            _ => { },
            null,
            CancellationToken.None);

        Assert.Equal(3, openAiCalls);
        Assert.Equal("已完成读取并总结。", assistantMsg.Content);
        Assert.Equal(2, assistantMsg.ToolCalls.Count);

        // 2. OpenAI stream truncated before [DONE] with no text -> must throw instead of silently completing
        var truncatedRunner = new DirectLlmAgentRunner(
            store,
            new GatewayToolBridge(runtime.Catalog, runtime.Gateway),
            httpMessageHandler: new StubHttpMessageHandler(_ => SseResponse("data: {\"choices\":[{\"delta\":{}}]}\n\n")),
            maxToolRounds: 2);
        var ex1 = await Assert.ThrowsAsync<InvalidOperationException>(() => truncatedRunner.RunTurnAsync(
            session,
            new AgentTurnRequest { SessionId = session.SessionId, ProjectPath = _projectDir, Prompt = "hi" },
            openAiProfile,
            new AgentMessageRecord { MessageId = "msg-2", Role = "assistant" },
            "turn-trunc",
            _ => { },
            null,
            CancellationToken.None));
        Assert.Contains("流式响应提前中断", ex1.Message, StringComparison.Ordinal);

        // 3. Gemini finishReason=MALFORMED_FUNCTION_CALL with no reply -> must throw with reason
        var geminiErrRunner = new DirectLlmAgentRunner(
            store,
            new GatewayToolBridge(runtime.Catalog, runtime.Gateway),
            httpMessageHandler: new StubHttpMessageHandler(_ => SseResponse(
                "data: {\"candidates\":[{\"finishReason\":\"MALFORMED_FUNCTION_CALL\",\"content\":{\"parts\":[]}}]}\n\n")),
            maxToolRounds: 2);
        var ex2 = await Assert.ThrowsAsync<InvalidOperationException>(() => geminiErrRunner.RunTurnAsync(
            session,
            new AgentTurnRequest { SessionId = session.SessionId, ProjectPath = _projectDir, Prompt = "hi" },
            geminiProfile,
            new AgentMessageRecord { MessageId = "msg-3", Role = "assistant" },
            "turn-gem-err",
            _ => { },
            null,
            CancellationToken.None));
        Assert.Contains("MALFORMED_FUNCTION_CALL", ex2.Message, StringComparison.Ordinal);
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static HttpResponseMessage SseResponse(string sse) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        };

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_handler(request));
    }
}
