using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Composition;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Workbench;
using BDTool.Contracts.Workspace;
using BDTool.Core.Workbench;
using BDTool.Core.Workspace;
using BDTool.Mcp;
using BDTool.Orchestration.Plugins;
using BDTool.Orchestration.Plugins.BuiltIn;
using BDTool.Orchestration.Workbench;
using BDTool.Orchestration.Workflow;
using BDTool.Provider.Local;
using BDTool.Tests.Support;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ActivityContext = BDTool.Contracts.Gateway.ActivityContext;

namespace BDTool.Tests;

public sealed class Stage41Priority3ParityTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _projectDir;
    private readonly string _dataDir;
    private readonly string _storageDir;

    public Stage41Priority3ParityTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "BDTool_Stage41P3_" + Guid.NewGuid().ToString("N")[..8]);
        _projectDir = Path.Combine(_rootDir, "project");
        _dataDir = Path.Combine(_rootDir, "data");
        _storageDir = Path.Combine(_rootDir, "storage");
        Directory.CreateDirectory(_projectDir);
        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(_storageDir);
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
    public async Task WorkspaceSearchAndList_SupportTrailingSlashesAndSingleFileRelativePath()
    {
        var scriptsDir = Path.Combine(_projectDir, "Assets", "Scripts");
        Directory.CreateDirectory(scriptsDir);
        var fooPath = Path.Combine(scriptsDir, "Foo.cs");
        var barPath = Path.Combine(scriptsDir, "Bar.cs");
        File.WriteAllText(fooPath, "public class Foo { public int TargetToken = 1; }\n");
        File.WriteAllText(barPath, "public class Bar { public int TargetToken = 2; }\n");

        var kernel = new LocalWorkspaceKernel(_projectDir);

        // 1. Trailing forward slash & backslash
        var slashSearch = await kernel.SearchAsync(new WorkspaceSearchRequest
        {
            ProjectPath = _projectDir,
            RelativePath = "Assets/",
            Query = "TargetToken"
        }, CancellationToken.None);
        Assert.Equal(2, slashSearch.Matches.Count);

        var backslashSearch = await kernel.SearchAsync(new WorkspaceSearchRequest
        {
            ProjectPath = _projectDir,
            RelativePath = "Assets\\Scripts\\",
            Query = "TargetToken"
        }, CancellationToken.None);
        Assert.Equal(2, backslashSearch.Matches.Count);

        // 2. Single file relativePath
        var singleFileSearch = await kernel.SearchAsync(new WorkspaceSearchRequest
        {
            ProjectPath = _projectDir,
            RelativePath = "Assets/Scripts/Foo.cs",
            Query = "TargetToken"
        }, CancellationToken.None);
        var match = Assert.Single(singleFileSearch.Matches);
        Assert.Equal("Assets/Scripts/Foo.cs", match.RelativePath);
        Assert.Equal(1, match.LineNumber);

        // 3. Missing file still reports NOT_FOUND
        var ex = await Assert.ThrowsAsync<WorkspaceException>(() => kernel.SearchAsync(new WorkspaceSearchRequest
        {
            ProjectPath = _projectDir,
            RelativePath = "Assets/Scripts/DoesNotExist.cs",
            Query = "TargetToken"
        }, CancellationToken.None));
        Assert.Equal("NOT_FOUND", ex.Code);

        // 4. workspace.list with trailing slash
        var listRes = await kernel.ListAsync(new WorkspaceListRequest
        {
            ProjectPath = _projectDir,
            RelativePath = "Assets/Scripts/"
        }, CancellationToken.None);
        Assert.Equal(2, listRes.Entries.Count);
    }

    [Fact]
    public async Task OpenCodeWorkflowStep_WithAggModelOverride_InjectsProfileAndRejectsIncompatibleProfile()
    {
        var mockScript = Path.Combine(_rootDir, "mock-opencode-p3.mjs");
        var mockCmd = Path.Combine(_rootDir, "mock-opencode-p3.cmd");
        var capturedConfigFile = Path.Combine(_rootDir, "captured-opencode-config.json");
        File.WriteAllText(mockScript, $$"""
            import fs from 'node:fs';
            import readline from 'node:readline';
            const cfg = process.env.OPENCODE_CONFIG_CONTENT || '';
            if (cfg) fs.writeFileSync({{JsonSerializer.Serialize(capturedConfigFile)}}, cfg, 'utf8');
            let configuredModel = '';
            try {
              const parsed = JSON.parse(cfg || '{}');
              configuredModel = parsed.model || '';
            } catch {}
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            let currentModel = configuredModel || 'opencode/default';
            rl.on('line', (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              if (msg.method === 'initialize') {
                process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { protocolVersion: 1 } }) + '\n');
                return;
              }
              if (msg.method === 'session/new') {
                process.stdout.write(JSON.stringify({
                  jsonrpc: '2.0',
                  id: msg.id,
                  result: { sessionId: 'ses-oc-p3', configOptions: [{ id: 'model', category: 'model', currentValue: currentModel }] }
                }) + '\n');
                return;
              }
              if (msg.method === 'session/set_config_option' || msg.method === 'session/set_model') {
                const requested = msg.params.value || msg.params.modelId || '';
                if (!requested.includes('/')) {
                  process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: msg.id, error: { code: -32602, message: 'Invalid params: model not found' } }) + '\n');
                  return;
                }
                currentModel = requested;
                process.stdout.write(JSON.stringify({
                  jsonrpc: '2.0',
                  id: msg.id,
                  result: { configOptions: [{ id: 'model', category: 'model', currentValue: currentModel }] }
                }) + '\n');
                return;
              }
              if (msg.method === 'session/prompt') {
                process.stdout.write(JSON.stringify({
                  jsonrpc: '2.0',
                  method: 'session/update',
                  params: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: `OK via ${currentModel}` } }
                }) + '\n');
                process.stdout.write(JSON.stringify({
                  jsonrpc: '2.0',
                  id: msg.id,
                  result: { stopReason: 'end_turn' }
                }) + '\n');
              }
            });
            """);
        File.WriteAllText(mockCmd, $"@echo off\r\nnode \"{mockScript}\" %*\r\n");

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            DataRoot = _dataDir,
            EditorProvider = "akio",
            CatalogPath = RepoPaths.CatalogFile
        });
        var profiles = new FileModelProfileStore(_dataDir);
        var httpProfile = profiles.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Dog HTTP",
            ModelId = "gemini-4-hydrogen",
            EnabledModels = ["gemini-4-hydrogen"],
            BaseUrl = "https://mock.local/v1",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            ApiKey = "mock-key",
            SetActive = true
        });
        var codexProfile = profiles.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Codex CLI",
            ModelId = "gpt-5-codex",
            EnabledModels = ["gpt-5-codex"],
            ProviderKind = ModelProviderKind.CodexCli
        });

        var aggHttpModel = WorkbenchLoopbackGateway.BuildAggregatedModelKey(httpProfile.Id, "gemini-4-hydrogen");
        var aggCodexModel = WorkbenchLoopbackGateway.BuildAggregatedModelKey(codexProfile.Id, "gpt-5-codex");

        var workbenchService = new AgentWorkbenchService(
            profiles,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: new AgentSessionStore(),
            backendOptions: new WorkbenchBackendOptions { OpenCodeExecutablePath = mockCmd });

        using var gateway = CreateTestGateway(runtime, profiles, workbenchService);
        await gateway.StartAsync();
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

        var bootDoc = JsonDocument.Parse(await http.GetStringAsync("/api/v1/bootstrap"));
        var wsId = bootDoc.RootElement.GetProperty("workspaces")[0].GetProperty("id").GetString()!;

        // OpenCode seat WITHOUT model pre-selected
        using var seatResp = await http.PostAsJsonAsync("/api/v1/groups", new
        {
            workspaceId = wsId,
            title = "OpenCode Default",
            provider = "opencode",
            instanceId = "opencode"
        });
        seatResp.EnsureSuccessStatusCode();
        var ocSeatId = (await seatResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("seat").GetProperty("id").GetString()!;

        // 1. Passing agg::<httpProfileId>::gemini-4-hydrogen via workflow run Model injects OPENCODE_CONFIG_CONTENT cleanly
        using var okResp = await http.PostAsJsonAsync("/api/v1/workflows", new
        {
            workflowId = WorkflowCatalog.ReadonlyExploreApproveId,
            workspaceId = wsId,
            seatId = ocSeatId,
            model = aggHttpModel,
            objective = "Verify agg:: HTTP profile routing on OpenCode workflow step",
            autoStart = true
        });
        Assert.Equal(HttpStatusCode.Created, okResp.StatusCode);
        var okRun = (await okResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("run");
        Assert.Equal("PausedForHuman", okRun.GetProperty("status").GetString());
        Assert.Equal("approve", okRun.GetProperty("currentStepId").GetString());

        Assert.True(File.Exists(capturedConfigFile));
        var injectedConfig = JsonNode.Parse(File.ReadAllText(capturedConfigFile))!;
        var injectedModel = injectedConfig["model"]!.GetValue<string>();
        Assert.StartsWith("bdtool-", injectedModel, StringComparison.Ordinal);
        Assert.EndsWith("/gemini-4-hydrogen", injectedModel, StringComparison.Ordinal);

        // 2. Passing incompatible CodexCli agg:: model to OpenCode seat fails deterministically at preflight (not bare model not found)
        using var badResp = await http.PostAsJsonAsync("/api/v1/workflows", new
        {
            workflowId = WorkflowCatalog.ReadonlyExploreApproveId,
            workspaceId = wsId,
            seatId = ocSeatId,
            model = aggCodexModel,
            objective = "Verify incompatible CodexCli profile fails cleanly on OpenCode seat",
            autoStart = true
        });
        Assert.Equal(HttpStatusCode.Created, badResp.StatusCode);
        var badRun = (await badResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("run");
        Assert.Equal("Failed", badRun.GetProperty("status").GetString());
        Assert.Contains("不支持路由非 HTTP 模型配置", badRun.GetProperty("blockedReason").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenCodeWorkflowAndTurn_StepModelsRoutesAggHttp_RejectsBareUnresolvedAndInvalidCliModels()
    {
        var mockScript = Path.Combine(_rootDir, "mock-opencode-s42.mjs");
        var mockCmd = Path.Combine(_rootDir, "mock-opencode-s42.cmd");
        var logFile = Path.Combine(_rootDir, "opencode-s42-models.log");
        File.WriteAllText(mockScript, $$"""
            import fs from 'node:fs';
            import readline from 'node:readline';
            const cfg = process.env.OPENCODE_CONFIG_CONTENT || '';
            let configuredModel = '';
            let configuredBaseUrl = '';
            try {
              const parsed = JSON.parse(cfg || '{}');
              configuredModel = parsed.model || '';
              const providerKey = configuredModel.includes('/') ? configuredModel.split('/')[0] : '';
              configuredBaseUrl = (providerKey && parsed.provider && parsed.provider[providerKey] && parsed.provider[providerKey].options && parsed.provider[providerKey].options.baseURL) || '';
            } catch {}
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            let currentModel = configuredModel || 'opencode/default';
            rl.on('line', (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              if (msg.method === 'initialize') {
                process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { protocolVersion: 1 } }) + '\n');
                return;
              }
              if (msg.method === 'session/new') {
                process.stdout.write(JSON.stringify({
                  jsonrpc: '2.0',
                  id: msg.id,
                  result: { sessionId: 'ses-oc-s42', configOptions: [{ id: 'model', category: 'model', currentValue: currentModel }] }
                }) + '\n');
                return;
              }
              if (msg.method === 'session/set_config_option' || msg.method === 'session/set_model') {
                const requested = msg.params.value || msg.params.modelId || '';
                if (!requested.includes('/')) {
                  process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: msg.id, error: { code: -32602, message: 'Invalid params: model not found' } }) + '\n');
                  return;
                }
                currentModel = requested;
                process.stdout.write(JSON.stringify({
                  jsonrpc: '2.0',
                  id: msg.id,
                  result: { configOptions: [{ id: 'model', category: 'model', currentValue: currentModel }] }
                }) + '\n');
                return;
              }
              if (msg.method === 'session/prompt') {
                fs.appendFileSync({{JsonSerializer.Serialize(logFile)}}, `${currentModel}|${configuredBaseUrl}\n`, 'utf8');
                const promptText = JSON.stringify(msg.params || {});
                const reply = promptText.includes('StepType: review')
                  ? '{"decision":"passed","feedback":"looks good"}'
                  : `OK via ${currentModel}`;
                process.stdout.write(JSON.stringify({
                  jsonrpc: '2.0',
                  method: 'session/update',
                  params: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: reply } }
                }) + '\n');
                process.stdout.write(JSON.stringify({
                  jsonrpc: '2.0',
                  id: msg.id,
                  result: { stopReason: 'end_turn' }
                }) + '\n');
              }
            });
            """);
        File.WriteAllText(mockCmd, $"@echo off\r\nnode \"{mockScript}\" %*\r\n");

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            DataRoot = _dataDir,
            EditorProvider = "akio",
            CatalogPath = RepoPaths.CatalogFile
        });
        var profiles = new FileModelProfileStore(_dataDir);
        var profileA = profiles.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "HTTP Alpha",
            ModelId = "claude-sonnet-4",
            EnabledModels = ["claude-sonnet-4", "shared-model"],
            BaseUrl = "https://alpha.local/v1",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            ApiKey = "key-a",
            SetActive = true
        });
        var profileB = profiles.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "HTTP Beta",
            ModelId = "gpt-5.2",
            EnabledModels = ["gpt-5.2", "shared-model"],
            BaseUrl = "https://beta.local/v1",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            ApiKey = "key-b"
        });
        var invalidCliProfile = profiles.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Broken OpenCode CLI",
            ModelId = "bare-cli-model",
            EnabledModels = ["bare-cli-model"],
            ProviderKind = ModelProviderKind.OpenCodeCli
        });

        var aggA = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profileA.Id, "claude-sonnet-4");
        var aggB = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profileB.Id, "gpt-5.2");
        var aggBadCli = WorkbenchLoopbackGateway.BuildAggregatedModelKey(invalidCliProfile.Id, "bare-cli-model");

        var workbenchService = new AgentWorkbenchService(
            profiles,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: new AgentSessionStore(),
            backendOptions: new WorkbenchBackendOptions { OpenCodeExecutablePath = mockCmd });

        using var gateway = CreateTestGateway(runtime, profiles, workbenchService);
        await gateway.StartAsync();
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

        var bootDoc = JsonDocument.Parse(await http.GetStringAsync("/api/v1/bootstrap"));
        var wsId = bootDoc.RootElement.GetProperty("workspaces")[0].GetProperty("id").GetString()!;

        using var seatResp = await http.PostAsJsonAsync("/api/v1/groups", new
        {
            workspaceId = wsId,
            title = "OpenCode StepModels Seat",
            provider = "opencode",
            instanceId = "opencode",
            permissionMode = "auto"
        });
        seatResp.EnsureSuccessStatusCode();
        var ocSeatId = (await seatResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("seat").GetProperty("id").GetString()!;

        // 1. Per-step stepModels routes plan -> aggA, execute -> aggB, review -> aggA via OpenCode HTTP profile injection
        using var okResp = await http.PostAsJsonAsync("/api/v1/workflows", new
        {
            workflowId = WorkflowCatalog.PlanExecuteGateReviewId,
            workspaceId = wsId,
            seatId = ocSeatId,
            stepModels = new Dictionary<string, string>
            {
                ["plan"] = aggA,
                ["execute"] = aggB,
                ["review"] = aggA
            },
            objective = "Verify OpenCode stepModels routing across plan/execute/review",
            autoStart = true
        });
        Assert.Equal(HttpStatusCode.Created, okResp.StatusCode);
        var okRun = (await okResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("run");
        Assert.Equal("Completed", okRun.GetProperty("status").GetString());

        var executedModels = File.ReadAllLines(logFile).Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();
        Assert.Equal(3, executedModels.Length);
        Assert.Contains("/claude-sonnet-4|https://alpha.local/v1", executedModels[0], StringComparison.Ordinal);
        Assert.Contains("/gpt-5.2|https://beta.local/v1", executedModels[1], StringComparison.Ordinal);
        Assert.Contains("/claude-sonnet-4|https://alpha.local/v1", executedModels[2], StringComparison.Ordinal);

        // 2. Unresolved bare model name ("gemini-4-hydrogen") is rejected at workflow preflight (not passed raw to OpenCode)
        using var bareWfResp = await http.PostAsJsonAsync("/api/v1/workflows", new
        {
            workflowId = WorkflowCatalog.ReadonlyExploreApproveId,
            workspaceId = wsId,
            seatId = ocSeatId,
            model = "gemini-4-hydrogen",
            objective = "Verify unresolved bare model is rejected at preflight",
            autoStart = true
        });
        Assert.Equal(HttpStatusCode.Created, bareWfResp.StatusCode);
        var bareWfRun = (await bareWfResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("run");
        Assert.Equal("Failed", bareWfRun.GetProperty("status").GetString());
        Assert.Contains("未匹配到已启用的客户端配置", bareWfRun.GetProperty("blockedReason").GetString(), StringComparison.Ordinal);
        Assert.Equal(3, File.ReadAllLines(logFile).Count(l => !string.IsNullOrWhiteSpace(l)));

        // 3. Bare model matched to OpenCodeCli profile (non-agg::) fails provider/model validation
        using var badCliWfResp = await http.PostAsJsonAsync("/api/v1/workflows", new
        {
            workflowId = WorkflowCatalog.ReadonlyExploreApproveId,
            workspaceId = wsId,
            seatId = ocSeatId,
            model = "bare-cli-model",
            objective = "Verify OpenCodeCli non-agg bare model is rejected",
            autoStart = true
        });
        Assert.Equal(HttpStatusCode.Created, badCliWfResp.StatusCode);
        var badCliWfRun = (await badCliWfResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("run");
        Assert.Equal("Failed", badCliWfRun.GetProperty("status").GetString());
        Assert.Contains("provider/model 格式", badCliWfRun.GetProperty("blockedReason").GetString(), StringComparison.Ordinal);

        // 4. Direct OpenCode seat turn rejects unresolved bare model & invalid OpenCodeCli agg:: model with 400 BadRequest
        using var bareTurnResp = await http.PostAsJsonAsync($"/api/v1/seats/{ocSeatId}/messages", new
        {
            clientRequestId = "oc-bare-reject-1",
            prompt = "hi",
            model = "gemini-4-hydrogen"
        });
        Assert.Equal(HttpStatusCode.BadRequest, bareTurnResp.StatusCode);
        var bareTurnBody = await bareTurnResp.Content.ReadAsStringAsync();
        Assert.Contains("provider/model", bareTurnBody, StringComparison.Ordinal);

        using var badCliTurnResp = await http.PostAsJsonAsync($"/api/v1/seats/{ocSeatId}/messages", new
        {
            clientRequestId = "oc-bad-cli-reject-1",
            prompt = "hi",
            model = aggBadCli
        });
        Assert.Equal(HttpStatusCode.BadRequest, badCliTurnResp.StatusCode);
        var badCliTurnBody = await badCliTurnResp.Content.ReadAsStringAsync();
        Assert.Contains("provider/model", badCliTurnBody, StringComparison.Ordinal);

        // 5. Explicit profileId is prioritized over earlier profiles when resolving a shared bare model
        using var explicitProfileResp = await http.PostAsJsonAsync($"/api/v1/seats/{ocSeatId}/messages", new
        {
            clientRequestId = "oc-explicit-profile-1",
            prompt = "hello",
            profileId = profileB.Id,
            model = "shared-model"
        });
        Assert.Equal(HttpStatusCode.Accepted, explicitProfileResp.StatusCode);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var lines = File.ReadAllLines(logFile).Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();
            if (lines.Length >= 4)
            {
                break;
            }
            await Task.Delay(50);
        }

        var finalModels = File.ReadAllLines(logFile).Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();
        Assert.Equal(4, finalModels.Length);
        Assert.Contains("/shared-model|https://beta.local/v1", finalModels[3], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProjectContextAndTaskCardPrompt_ClarifyToolBoundariesAndFallbackGuidance()
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            DataRoot = _dataDir,
            CatalogPath = RepoPaths.CatalogFile,
            EditorProvider = "akio"
        });

        var res = await runtime.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = "project.context",
            ProjectPath = _projectDir,
            InputJson = "{}"
        }, new ActivityContext { ActivityId = "act-p3", TraceId = "tr-p3", Source = "test" }, CancellationToken.None);

        var data = Assert.IsType<OperationResult<ProjectContextData>>(res).Data;
        Assert.NotNull(data.Collaboration);
        Assert.False(data.Collaboration!.HostSubagentDispatchSupported);
        Assert.Contains("single-coordinator-sequential", data.Collaboration.Guidance, StringComparison.Ordinal);
        Assert.Contains("subagent__*", data.Collaboration.Guidance, StringComparison.Ordinal);
        Assert.Contains("workflow__*", data.Collaboration.Guidance, StringComparison.Ordinal);
        Assert.DoesNotContain(".bdtool/state/workflows/", data.Collaboration.Guidance, StringComparison.Ordinal);

        // Once a workflow run exists under <project>/.bdtool/state/workflows/, Guidance notes the local state path.
        var projectWorkflowDir = FileWorkflowStore.GetProjectWorkflowsDirectory(_projectDir);
        Directory.CreateDirectory(projectWorkflowDir);
        File.WriteAllText(Path.Combine(projectWorkflowDir, "wf-probe.json"), "{}");
        var resWithRun = await runtime.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = "project.context",
            ProjectPath = _projectDir,
            InputJson = "{}"
        }, new ActivityContext { ActivityId = "act-p3b", TraceId = "tr-p3b", Source = "test" }, CancellationToken.None);
        var dataWithRun = Assert.IsType<OperationResult<ProjectContextData>>(resWithRun).Data;
        Assert.Contains(".bdtool/state/workflows/", dataWithRun.Collaboration!.Guidance, StringComparison.Ordinal);

        var cardPrompt = DirectLlmAgentRunner.BuildTaskCardPrompt("Edit file", "{\"goal\":\"x\"}");
        Assert.Contains("workspace__apply", cardPrompt, StringComparison.Ordinal);
        Assert.Contains("workspace.patch-batch is coordinator-only", cardPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AppDataOnlyWorkflowRuns_AreDiscoveredByOfflineMcp_AndMirroredToProjectState()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var appDataWorkbenchDir = Path.Combine(_dataDir, "workbench");
        var appDataWorkflowsDir = Path.Combine(appDataWorkbenchDir, "workflows");
        Directory.CreateDirectory(appDataWorkflowsDir);

        var now = DateTimeOffset.UtcNow;
        var legacyRun = new WorkflowRun
        {
            SchemaVersion = 1,
            RunId = "wf-legacy-appdata-01",
            WorkflowId = WorkflowCatalog.ReadonlyExploreApproveId,
            WorkflowName = "Readonly Explore + Approve",
            WorkspaceId = "ws-legacy",
            ProjectPath = _projectDir,
            SeatId = "seat-legacy",
            Objective = "Pre-1.11.3 AppData-only workflow run",
            Status = WorkflowRunStatuses.PausedForHuman,
            CurrentStepId = "approve",
            CreatedAtUtc = now.AddMinutes(-5),
            UpdatedAtUtc = now.AddMinutes(-1),
            Steps =
            [
                new StepNode
                {
                    StepId = "approve",
                    Title = "Approve",
                    StepType = WorkflowStepTypes.Approve,
                    Status = WorkflowStepStatuses.WaitingApproval
                }
            ]
        };
        await File.WriteAllTextAsync(
            Path.Combine(appDataWorkflowsDir, legacyRun.RunId + ".json"),
            JsonSerializer.Serialize(legacyRun, WorkbenchJson.Options),
            cts.Token);

        var projectMirrorPath = FileWorkflowStore.GetProjectRunFilePath(_projectDir, legacyRun.RunId);
        Assert.False(File.Exists(projectMirrorPath));
        Assert.False(FileWorkflowStore.HasProjectWorkflowRuns(_projectDir));
        Assert.True(FileWorkflowStore.HasAnyWorkflowRunsForProject(_projectDir, appDataWorkbenchDir));

        // 1. Direct McpWorkbenchSubagents discovery + offline workflow__list / workflow__status
        var subagents = McpWorkbenchSubagents.FromEnvironment(_projectDir, appDataWorkbenchDir);
        Assert.NotNull(subagents);
        Assert.False(subagents!.HasSubagentTools);
        Assert.True(subagents.HasWorkflowTools);

        var listResult = await subagents.InvokeAsync(
            new CallToolRequestParams { Name = DirectLlmAgentRunner.WorkflowListToolName },
            cts.Token);
        Assert.NotEqual(true, listResult.IsError);
        var listNode = JsonNode.Parse(Assert.IsType<TextContentBlock>(Assert.Single(listResult.Content)).Text)!;
        Assert.Equal("offline_disk_fallback", listNode["channelState"]!.GetValue<string>());
        Assert.Contains(legacyRun.RunId, listNode["runs"]!.ToJsonString(), StringComparison.Ordinal);

        var statusResult = await subagents.InvokeAsync(
            new CallToolRequestParams
            {
                Name = DirectLlmAgentRunner.WorkflowStatusToolName,
                Arguments = new Dictionary<string, JsonElement>
                {
                    ["runId"] = JsonSerializer.SerializeToElement(legacyRun.RunId)
                }
            },
            cts.Token);
        Assert.NotEqual(true, statusResult.IsError);
        var statusNode = JsonNode.Parse(Assert.IsType<TextContentBlock>(Assert.Single(statusResult.Content)).Text)!;
        Assert.Equal("offline_disk_fallback", statusNode["channelState"]!.GetValue<string>());
        Assert.Equal(legacyRun.RunId, statusNode["run"]!["runId"]!.GetValue<string>());

        // 2. Standalone bdtool-mcp (without BDTOOL_WORKBENCH_STORAGE, falling back via BDTOOL_DATA_DIR -> workbench)
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            Arguments = [Path.Combine(AppContext.BaseDirectory, "bdtool-mcp.dll"), "--project", _projectDir],
            WorkingDirectory = _projectDir,
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["BDTOOL_DATA_DIR"] = _dataDir,
                ["BDTOOL_WORKBENCH_STORAGE"] = ""
            }
        });
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: cts.Token);
        var tools = (await client.ListToolsAsync(cancellationToken: cts.Token)).Select(t => t.Name).ToList();
        Assert.Contains("workflow__list", tools);
        Assert.Contains("workflow__status", tools);
        Assert.DoesNotContain("subagent__dispatch", tools);

        var mcpList = await client.CallToolAsync("workflow__list", new Dictionary<string, object?>(), cancellationToken: cts.Token);
        Assert.NotEqual(true, mcpList.IsError);
        var mcpListNode = JsonNode.Parse(Assert.IsType<TextContentBlock>(Assert.Single(mcpList.Content)).Text)!;
        Assert.Contains(legacyRun.RunId, mcpListNode["runs"]!.ToJsonString(), StringComparison.Ordinal);

        // 3. MirrorMissingProjectRuns mirrors AppData-only run into <project>/.bdtool/state/workflows/ idempotently
        var store = new FileWorkflowStore(appDataWorkbenchDir, () => [_projectDir]);
        var mirroredCount = store.MirrorMissingProjectRuns();
        Assert.Equal(1, mirroredCount);
        Assert.True(File.Exists(projectMirrorPath));
        Assert.Equal(0, store.MirrorMissingProjectRuns());

        // Newer AppData run updates older project mirror
        var newerRun = legacyRun with { UpdatedAtUtc = now, Objective = "Updated AppData objective" };
        await File.WriteAllTextAsync(
            Path.Combine(appDataWorkflowsDir, legacyRun.RunId + ".json"),
            JsonSerializer.Serialize(newerRun, WorkbenchJson.Options),
            cts.Token);
        Assert.Equal(1, store.MirrorMissingProjectRuns());
        var reloadedMirror = await FileWorkflowStore.GetFromDirectoryAsync(
            FileWorkflowStore.GetProjectWorkflowsDirectory(_projectDir),
            legacyRun.RunId,
            cts.Token);
        Assert.NotNull(reloadedMirror);
        Assert.Equal("Updated AppData objective", reloadedMirror!.Objective);
    }

    [Fact]
    public async Task ServerInstructionsAndSubagentToolFlags_DistinguishSubagentVsWorkflowCapabilities()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // 1. BuildServerInstructions distinguishes HasSubagentTools vs HasWorkflowTools
        var offlineWorkflowOnlyInstructions = McpServerHost.BuildServerInstructions(
            _projectDir,
            hasSubagentTools: false,
            hasWorkflowTools: true);
        Assert.Contains("workflow__catalog/list/status", offlineWorkflowOnlyInstructions, StringComparison.Ordinal);
        Assert.DoesNotContain("subagent__dispatch", offlineWorkflowOnlyInstructions, StringComparison.Ordinal);

        var offlineWorkflowToolSearchInstructions = McpServerHost.BuildServerInstructions(
            _projectDir,
            hasSubagentTools: false,
            hasWorkflowTools: true,
            toolSearch: true);
        Assert.Contains("workflow__catalog/list/status", offlineWorkflowToolSearchInstructions, StringComparison.Ordinal);
        Assert.Contains("operations.find", offlineWorkflowToolSearchInstructions, StringComparison.Ordinal);
        Assert.DoesNotContain("subagent__dispatch", offlineWorkflowToolSearchInstructions, StringComparison.Ordinal);

        var subagentOnlyInstructions = McpServerHost.BuildServerInstructions(
            _projectDir,
            hasSubagentTools: true,
            hasWorkflowTools: false);
        Assert.Contains("subagent__dispatch", subagentOnlyInstructions, StringComparison.Ordinal);

        var bothInstructions = McpServerHost.BuildServerInstructions(
            _projectDir,
            hasSubagentTools: true,
            hasWorkflowTools: true);
        Assert.Contains("subagent__dispatch", bothInstructions, StringComparison.Ordinal);
        Assert.Contains("workflow__", bothInstructions, StringComparison.Ordinal);

        // 2. OpenCodeAcpAdapter.BuildMcpServersNode emits BDTOOL_SUBAGENT_TOOLS=0 when HasScopedSubagentBridge is false
        await using var channel = new WorkbenchSubagentChannel(_projectDir, cts.Token, workflowToolsEnabled: true);
        var noBridgeServers = OpenCodeAcpAdapter.BuildMcpServersNode("bdtool-mcp.dll", _projectDir, "akio", channel);
        var envArray = noBridgeServers[0]!["env"]!.AsArray();
        var envMap = envArray
            .Select(n => (Name: n!["name"]!.GetValue<string>(), Value: n["value"]!.GetValue<string>()))
            .ToDictionary(x => x.Name, x => x.Value, StringComparer.Ordinal);
        Assert.Equal("0", envMap["BDTOOL_SUBAGENT_TOOLS"]);
        Assert.Equal("1", envMap[WorkbenchSubagentChannel.WorkflowToolsVariable]);
        Assert.False(envMap.ContainsKey("BDTOOL_HOST_SUBAGENTS"));

        // 3. End-to-end stdio bdtool-mcp with BDTOOL_SUBAGENT_TOOLS=0 + BDTOOL_WORKFLOW_TOOLS=1 does not advertise subagent__dispatch
        var workflowOnlyTransport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            Arguments = [Path.Combine(AppContext.BaseDirectory, "bdtool-mcp.dll"), "--project", _projectDir],
            WorkingDirectory = _projectDir,
            EnvironmentVariables = new Dictionary<string, string?>
            {
                [WorkbenchSubagentChannel.PortVariable] = channel.Port.ToString(),
                [WorkbenchSubagentChannel.KeyFileVariable] = channel.KeyFile,
                [WorkbenchSubagentChannel.WorkflowToolsVariable] = "1",
                ["BDTOOL_SUBAGENT_TOOLS"] = "0"
            }
        });
        await using var workflowOnlyClient = await McpClient.CreateAsync(workflowOnlyTransport, cancellationToken: cts.Token);
        var workflowOnlyTools = (await workflowOnlyClient.ListToolsAsync(cancellationToken: cts.Token)).Select(t => t.Name).ToList();
        Assert.Contains("workflow__start", workflowOnlyTools);
        Assert.DoesNotContain("subagent__dispatch", workflowOnlyTools);
        Assert.Contains("workflow__catalog/list/status", workflowOnlyClient.ServerInstructions ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("subagent__dispatch", workflowOnlyClient.ServerInstructions ?? string.Empty, StringComparison.Ordinal);

        // 4. Live subagent channel synchronizes FormationWorkspaceScopeGuard host dispatch capabilities in McpServerHost
        var liveSubagentTransport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            Arguments = [Path.Combine(AppContext.BaseDirectory, "bdtool-mcp.dll"), "--project", _projectDir],
            WorkingDirectory = _projectDir,
            EnvironmentVariables = new Dictionary<string, string?>
            {
                [WorkbenchSubagentChannel.PortVariable] = channel.Port.ToString(),
                [WorkbenchSubagentChannel.KeyFileVariable] = channel.KeyFile,
                [WorkbenchSubagentChannel.WorkflowToolsVariable] = "1",
                ["BDTOOL_SUBAGENT_TOOLS"] = "1"
            }
        });
        await using var liveSubagentClient = await McpClient.CreateAsync(liveSubagentTransport, cancellationToken: cts.Token);
        var liveTools = (await liveSubagentClient.ListToolsAsync(cancellationToken: cts.Token)).Select(t => t.Name).ToList();
        Assert.Contains("subagent__dispatch", liveTools);
        Assert.Contains("workflow__start", liveTools);

        var ctxResult = await liveSubagentClient.CallToolAsync("project.context", new Dictionary<string, object?>(), cancellationToken: cts.Token);
        Assert.NotEqual(true, ctxResult.IsError);
        var ctxJson = JsonNode.Parse(Assert.IsType<TextContentBlock>(Assert.Single(ctxResult.Content)).Text)!;
        Assert.True(ctxJson["data"]!["collaboration"]!["hostSubagentDispatchSupported"]!.GetValue<bool>());
    }

    private WorkbenchLoopbackGateway CreateTestGateway(
        BDToolRuntime runtime,
        FileModelProfileStore profiles,
        AgentWorkbenchService service)
    {
        WorkbenchWorkspaceServices ServicesFactory(string projectPath, string? providerId) => new()
        {
            ProjectPath = projectPath,
            ActiveProviderId = providerId ?? "akio",
            Gateway = runtime.Gateway,
            Catalog = runtime.Catalog,
            CapabilityRegistry = runtime.CapabilityRegistry,
            Capabilities = runtime.Capabilities,
            ActivityQuery = runtime.ActivityQuery,
            ArtifactCatalog = runtime.ArtifactCatalog,
            CodexStatus = runtime.CodexStatus,
            Settings = runtime.Settings,
            Formation = runtime.Formation,
            AgentWorkbench = service
        };

        return new WorkbenchLoopbackGateway(
            profiles,
            service,
            ServicesFactory,
            new WorkbenchGatewayOptions
            {
                Port = 0,
                DataRoot = _dataDir,
                StorageRoot = _storageDir,
                InitialProjectPath = _projectDir
            });
    }
}
