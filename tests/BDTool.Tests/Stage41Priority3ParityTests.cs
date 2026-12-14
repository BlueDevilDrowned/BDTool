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
using BDTool.Orchestration.Plugins;
using BDTool.Orchestration.Plugins.BuiltIn;
using BDTool.Orchestration.Workbench;
using BDTool.Orchestration.Workflow;
using BDTool.Provider.Local;
using BDTool.Tests.Support;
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
        Assert.Contains(".bdtool/state/workflows/", data.Collaboration.Guidance, StringComparison.Ordinal);

        var cardPrompt = DirectLlmAgentRunner.BuildTaskCardPrompt("Edit file", "{\"goal\":\"x\"}");
        Assert.Contains("workspace__apply", cardPrompt, StringComparison.Ordinal);
        Assert.Contains("workspace.patch-batch is coordinator-only", cardPrompt, StringComparison.Ordinal);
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
