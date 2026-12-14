using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BDTool.Composition;
using BDTool.Contracts;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Workbench;
using BDTool.Core.Workbench;
using BDTool.Orchestration.Workbench;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class Stage42SubagentSeatsAndScopeTests : IDisposable
{
    private readonly string _projectDir;
    private readonly string _dataDir;
    private readonly string _storageDir;

    public Stage42SubagentSeatsAndScopeTests()
    {
        var root = Path.Combine(Path.GetTempPath(), "bdtool-stage42-tests", Guid.NewGuid().ToString("n"));
        _projectDir = Path.Combine(root, "project");
        _dataDir = Path.Combine(root, "data");
        _storageDir = Path.Combine(_dataDir, "workbench");
        Directory.CreateDirectory(_projectDir);
        Directory.CreateDirectory(_dataDir);
    }

    public void Dispose()
    {
        var root = Directory.GetParent(_projectDir)?.FullName;
        if (root is not null && Directory.Exists(root))
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Stage42_OpenCodeCallerWithZeroDirectSeats_AutoSpawnsDirectWorker_AndMapsFormationMember()
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            DataRoot = _dataDir,
            EditorProvider = "akio",
            CatalogPath = RepoPaths.CatalogFile
        });
        var profiles = new FileModelProfileStore(_dataDir);
        var defaultProfile = profiles.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "DefaultDirect",
            ModelId = "gpt-4.1-mini",
            BaseUrl = "https://mock.local/v1",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            ApiKey = "mock"
        });
        var motorProfile = profiles.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "MotorDirect",
            ModelId = "motor-coder",
            BaseUrl = "https://mock.local/v1",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            ApiKey = "mock"
        });
        var defaultAggModel = WorkbenchLoopbackGateway.BuildAggregatedModelKey(defaultProfile.Id, defaultProfile.ModelId);
        var motorAggModel = WorkbenchLoopbackGateway.BuildAggregatedModelKey(motorProfile.Id, motorProfile.ModelId);

        // Create an active formation on disk with member "executor-motor" (no Workbench formation group seats).
        var createRes = await runtime.Formation.CreateFormationAsync(new CreateFormationRequest
        {
            FormationId = "fmt-stage42-motor",
            Objective = "Implement motor editor",
            RequestId = "req-fmt-create"
        }, CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, createRes.Status);
        var addSeatRes = await runtime.Formation.AddSeatAsync(new AddSeatRequest
        {
            FormationId = "fmt-stage42-motor",
            SeatId = "executor-motor",
            Role = SeatRoles.Executor,
            DisplayName = "Motor Executor",
            DispatchMode = DispatchModes.Native,
            Access = WorkspaceAccesses.Write,
            WritePaths = ["Assets/TF2"],
            Model = motorAggModel,
            Effort = "high",
            RequestId = "req-fmt-seat-motor"
        }, CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, addSeatRes.Status);

        File.WriteAllText(Path.Combine(_projectDir, "spec.md"), "# Motor Spec\n");

        var requestedModels = new List<string>();
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            var body = await req.Content!.ReadFromJsonAsync<JsonElement>(ct);
            requestedModels.Add(body.GetProperty("model").GetString() ?? string.Empty);
            return InspectionCompletion("""{"conclusion":"ok","evidence":["spec.md"],"unverified":[],"decisions":[]}""");
        });
        var service = new AgentWorkbenchService(
            profiles,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: new AgentSessionStore(),
            httpMessageHandler: handler);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var gateway = CreateTestGateway(runtime, profiles, service);
        await gateway.StartAsync();
        using var http = CreateClient(gateway);
        var ws = await CreateWorkspaceAsync(http, token);

        // Two opencode caller seats, ZERO direct-model seats in the workspace.
        using var parentResp = await http.PostAsJsonAsync("/api/v1/groups", new
        {
            workspaceId = ws,
            title = "opencode-coord",
            provider = "opencode",
            instanceId = "opencode",
            model = "opencode-native/claude-sonnet"
        }, token);
        parentResp.EnsureSuccessStatusCode();
        var opencodeCaller = (await parentResp.Content.ReadFromJsonAsync<JsonElement>(token))
            .GetProperty("seat").GetProperty("id").GetString()!;

        using var secondParentResp = await http.PostAsJsonAsync("/api/v1/groups", new
        {
            workspaceId = ws,
            title = "opencode-coord-2",
            provider = "opencode",
            instanceId = "opencode",
            model = "opencode-native/claude-sonnet"
        }, token);
        secondParentResp.EnsureSuccessStatusCode();
        var secondOpenCodeCaller = (await secondParentResp.Content.ReadFromJsonAsync<JsonElement>(token))
            .GetProperty("seat").GetProperty("id").GetString()!;

        var store = new WorkbenchWorkspaceStore(_storageDir);
        Assert.Equal(2, store.ListSeats().Count);
        Assert.DoesNotContain(store.ListSeats(), s => s.InstanceId == AgentWorkbenchService.DirectModelBackendId);

        var readCardObj = new
        {
            goal = "inspect spec",
            background = "stage42",
            readScope = "spec.md",
            writeScope = "none",
            acceptanceCriteria = "read spec",
            stopConditions = "none"
        };
        var readCardJson = JsonSerializer.Serialize(readCardObj);

        // Preflight with omitted seatId succeeds with selectedBackend="direct-model".
        using var preflightOmitted = await http.PostAsJsonAsync($"/api/v1/seats/{opencodeCaller}/subagents/preflight", new
        {
            taskCard = readCardObj
        }, token);
        preflightOmitted.EnsureSuccessStatusCode();
        var preflightOmittedJson = await preflightOmitted.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.True(preflightOmittedJson.GetProperty("supported").GetBoolean());
        Assert.Equal("direct-model", preflightOmittedJson.GetProperty("selectedBackend").GetString());

        // Preflight with formation member seatId="executor-motor" also succeeds.
        using var preflightMember = await http.PostAsJsonAsync($"/api/v1/seats/{opencodeCaller}/subagents/preflight", new
        {
            seatId = "executor-motor",
            taskCard = readCardObj
        }, token);
        preflightMember.EnsureSuccessStatusCode();
        var preflightMemberJson = await preflightMember.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.True(preflightMemberJson.GetProperty("supported").GetBoolean());
        Assert.Equal("direct-model", preflightMemberJson.GetProperty("selectedBackend").GetString());

        // Explicit invalid model must NOT silently fall back.
        using var preflightBadModel = await http.PostAsJsonAsync($"/api/v1/seats/{opencodeCaller}/subagents/preflight", new
        {
            model = "nonexistent-direct-model",
            taskCard = readCardObj
        }, token);
        preflightBadModel.EnsureSuccessStatusCode();
        var preflightBadModelJson = await preflightBadModel.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.False(preflightBadModelJson.GetProperty("supported").GetBoolean());
        Assert.Equal("model", preflightBadModelJson.GetProperty("missingCapability").GetString());

        // 1. Dispatch with omitted seatId auto-spawns a direct-model worker seat.
        var dispatchOmittedReq = new DirectLlmAgentRunner.SubagentToolRequest(
            "subagent__dispatch",
            "",
            "inspect spec",
            null,
            null,
            null,
            false,
            null,
            null,
            null,
            RequestId: "stage42-omitted",
            TaskCardJson: readCardJson);
        var omittedReceipt = JsonSerializer.Deserialize<JsonElement>(
            await gateway.HandleSubagentToolFromTurnAsync(opencodeCaller, dispatchOmittedReq, token));
        Assert.Equal("completed", omittedReceipt.GetProperty("status").GetString());
        var omittedSeatId = omittedReceipt.GetProperty("seatId").GetString()!;
        Assert.NotEqual(opencodeCaller, omittedSeatId);

        var reloadedStore = new WorkbenchWorkspaceStore(_storageDir);
        var omittedSeat = reloadedStore.FindSeat(omittedSeatId);
        Assert.NotNull(omittedSeat);
        Assert.Equal("dsh", omittedSeat!.Provider);
        Assert.Equal(AgentWorkbenchService.DirectModelBackendId, omittedSeat.InstanceId);
        Assert.Equal(opencodeCaller, omittedSeat.OwnerSeatId);
        Assert.Equal(defaultAggModel, omittedSeat.Model);

        // 2. Dispatch from secondOpenCodeCaller (which still sees zero direct seats due to OwnerSeatId isolation)
        // with formation member seatId="executor-motor" maps FormationSeatData (DisplayName, Model, Effort).
        var dispatchMotorReq = new DirectLlmAgentRunner.SubagentToolRequest(
            "subagent__dispatch",
            "executor-motor",
            "inspect motor spec",
            null,
            null,
            null,
            false,
            null,
            null,
            null,
            RequestId: "stage42-motor",
            TaskCardJson: readCardJson);
        var motorReceipt = JsonSerializer.Deserialize<JsonElement>(
            await gateway.HandleSubagentToolFromTurnAsync(secondOpenCodeCaller, dispatchMotorReq, token));
        Assert.Equal("completed", motorReceipt.GetProperty("status").GetString());
        var motorSeatId = motorReceipt.GetProperty("seatId").GetString()!;
        Assert.NotEqual(secondOpenCodeCaller, motorSeatId);

        var reloadedAfterMotor = new WorkbenchWorkspaceStore(_storageDir);
        var motorSeat = reloadedAfterMotor.FindSeat(motorSeatId);
        Assert.NotNull(motorSeat);
        Assert.Equal(AgentWorkbenchService.DirectModelBackendId, motorSeat!.InstanceId);
        Assert.Equal(secondOpenCodeCaller, motorSeat.OwnerSeatId);
        Assert.Equal("executor-motor", motorSeat.FormationMemberId);
        Assert.Equal("Motor Executor", motorSeat.Title);
        Assert.Equal(motorAggModel, motorSeat.Model);
        Assert.Equal("high", motorSeat.Thinking);

        Assert.Equal(["gpt-4.1-mini", "motor-coder"], requestedModels);
    }

    [Fact]
    public async Task Stage42_OpenCodeCaller_CreateSeatTool_CreatesOwnedDirectSeatAndListsIt()
    {
        var schemas = DirectLlmAgentRunner.GetSubagentBridgeToolSchemas();
        var createSchema = Assert.Single(schemas, s => s.Name == DirectLlmAgentRunner.CreateSeatTool);
        var createProps = createSchema.Schema["properties"]!.AsObject();
        Assert.NotNull(createProps["title"]);
        Assert.NotNull(createProps["model"]);
        Assert.NotNull(createProps["role"]);
        Assert.NotNull(createProps["permissionMode"]);
        Assert.NotNull(createProps["seatId"]);
        var listSchema = Assert.Single(schemas, s => s.Name == DirectLlmAgentRunner.ListSeatsTool);
        Assert.Contains("subagent__dispatch", listSchema.Description);
        Assert.Contains("subagent__create_seat", listSchema.Description);

        // Mock OpenCode ACP process that holds the parent turn open until marker file appears.
        var releaseFile = Path.Combine(_projectDir, "release-parent.flag");
        var mockScript = Path.Combine(_projectDir, "mock-oc-hold.mjs");
        var mockCmd = Path.Combine(_projectDir, "mock-oc-hold.cmd");
        var scriptBody = """
            import fs from 'node:fs';
            import readline from 'node:readline';
            if (process.argv.includes('models')) { console.log('test/model'); process.exit(0); }
            const releasePath = RELEASE_PATH_JSON;
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on('line', (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              if (msg.method === 'initialize') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { protocolVersion: 1 } }));
                return;
              }
              if (msg.method === 'session/new') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { sessionId: 'ses-oc-create-1' } }));
                return;
              }
              if (msg.method === 'session/set_model') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: {} }));
                return;
              }
              if (msg.method === 'session/prompt') {
                const timer = setInterval(() => {
                  if (fs.existsSync(releasePath)) {
                    clearInterval(timer);
                    console.log(JSON.stringify({
                      jsonrpc: '2.0',
                      method: 'session/update',
                      params: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'parent done' } }
                    }));
                    console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { stopReason: 'end_turn' } }));
                  }
                }, 40);
              }
            });
            """.Replace("RELEASE_PATH_JSON", JsonSerializer.Serialize(releaseFile), StringComparison.Ordinal);
        File.WriteAllText(mockScript, scriptBody);
        File.WriteAllText(mockCmd, $"@echo off\r\nnode \"{mockScript}\" %*\r\n");

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            DataRoot = _dataDir,
            EditorProvider = "akio",
            CatalogPath = RepoPaths.CatalogFile
        });
        var profiles = new FileModelProfileStore(_dataDir);
        var profile = profiles.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "DirectSeatProfile",
            ModelId = "worker-v1",
            BaseUrl = "https://mock.local/v1",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            ApiKey = "mock"
        });
        var expectedAggModel = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId);

        var service = new AgentWorkbenchService(
            profiles,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: new AgentSessionStore(),
            backendOptions: new WorkbenchBackendOptions { OpenCodeExecutablePath = mockCmd });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var gateway = CreateTestGateway(runtime, profiles, service);
        await gateway.StartAsync();
        using var http = CreateClient(gateway);
        var ws = await CreateWorkspaceAsync(http, token);

        using var seatResp = await http.PostAsJsonAsync("/api/v1/groups", new
        {
            workspaceId = ws,
            title = "OpenCode Parent",
            provider = "opencode",
            instanceId = "opencode",
            model = "test/model"
        }, token);
        seatResp.EnsureSuccessStatusCode();
        var opencodeSeat = (await seatResp.Content.ReadFromJsonAsync<JsonElement>(token))
            .GetProperty("seat").GetProperty("id").GetString()!;

        using var sendResp = await http.PostAsJsonAsync($"/api/v1/seats/{opencodeSeat}/messages", new
        {
            clientRequestId = "req-hold-parent",
            prompt = "hold active turn"
        }, token);
        sendResp.EnsureSuccessStatusCode();
        var parentTurnId = (await sendResp.Content.ReadFromJsonAsync<JsonElement>(token))
            .GetProperty("receipt").GetProperty("turnId").GetString()!;

        try
        {
            using var scope = DirectLlmAgentRunner.BeginSubagentBridgeScope((req, ct) =>
                gateway.HandleSubagentToolFromTurnAsync(opencodeSeat, req, ct, ws, parentTurnId));

            // Create seat via ExecuteScopedSubagentToolAsync -> HandleSubagentToolFromTurnAsync.
            var createResult = await DirectLlmAgentRunner.ExecuteScopedSubagentToolAsync(
                DirectLlmAgentRunner.CreateSeatTool,
                JsonSerializer.Serialize(new
                {
                    title = "Motor Worker",
                    role = "executor",
                    permissionMode = "auto",
                    seatId = "executor-motor"
                }),
                "call-create-seat",
                token);
            Assert.False(createResult.IsError, createResult.ResultJson);
            var created = JsonSerializer.Deserialize<JsonElement>(createResult.ResultJson);
            Assert.Equal("completed", created.GetProperty("status").GetString());
            var createdSeatId = created.GetProperty("seatId").GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(createdSeatId));
            Assert.Equal("direct-model", created.GetProperty("backend").GetString());
            Assert.Equal(expectedAggModel, created.GetProperty("model").GetString());
            Assert.Equal(opencodeSeat, created.GetProperty("ownerSeatId").GetString());
            Assert.Equal("executor-motor", created.GetProperty("formationMemberId").GetString());

            // Verify persisted seat fields.
            var persisted = new WorkbenchWorkspaceStore(_storageDir).FindSeat(createdSeatId);
            Assert.NotNull(persisted);
            Assert.Equal("dsh", persisted!.Provider);
            Assert.Equal("direct-model", persisted.InstanceId);
            Assert.Equal("Motor Worker", persisted.Title);
            Assert.Equal("auto", persisted.PermissionMode);
            Assert.Equal(opencodeSeat, persisted.OwnerSeatId);
            Assert.Equal("executor-motor", persisted.FormationMemberId);

            // List seats via subagent__list_seats includes the newly created seat.
            var listResult = await DirectLlmAgentRunner.ExecuteScopedSubagentToolAsync(
                DirectLlmAgentRunner.ListSeatsTool,
                "{}",
                "call-list-seats",
                token);
            Assert.False(listResult.IsError, listResult.ResultJson);
            var listed = JsonSerializer.Deserialize<JsonElement>(listResult.ResultJson);
            var singleSeat = Assert.Single(listed.GetProperty("seats").EnumerateArray());
            Assert.Equal(createdSeatId, singleSeat.GetProperty("seatId").GetString());
            Assert.Equal(opencodeSeat, singleSeat.GetProperty("ownerSeatId").GetString());

            // Invalid model is rejected without silently falling back.
            var badModelResult = await DirectLlmAgentRunner.ExecuteScopedSubagentToolAsync(
                DirectLlmAgentRunner.CreateSeatTool,
                JsonSerializer.Serialize(new { model = "missing-model" }),
                "call-bad-model",
                token);
            Assert.True(badModelResult.IsError);
        }
        finally
        {
            File.WriteAllText(releaseFile, "go");
            for (var i = 0; i < 60; i++)
            {
                var history = await http.GetFromJsonAsync<JsonElement>($"/api/v1/seats/{opencodeSeat}/history", token);
                if (!history.GetProperty("seat").GetProperty("running").GetBoolean())
                    break;
                await Task.Delay(50, token);
            }
        }
    }

    [Fact]
    public async Task Stage42_WriteScopeInUncreatedNestedSubdirectories_PassesPreflightAndCreatesFileViaWorkspaceApply()
    {
        const string targetPath = "Assets/TF2/Code/Movement/Motor/Editor/MotorSettingsEditor.cs";
        const string expectedContent = "namespace TF2.Movement.Motor.Editor\n{\n    public sealed class MotorSettingsEditor {}\n}\n";

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            DataRoot = _dataDir,
            EditorProvider = "akio",
            CatalogPath = RepoPaths.CatalogFile
        });
        var profiles = new FileModelProfileStore(_dataDir);
        var profile = profiles.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "NestedWriter",
            ModelId = "nested-writer",
            BaseUrl = "https://mock.local/v1",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            ApiKey = "mock"
        });

        var steps = new Queue<string>(["apply", "finish"]);
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            var body = await req.Content!.ReadFromJsonAsync<JsonElement>(ct);
            var step = steps.Dequeue();
            if (step == "apply")
            {
                var tools = body.GetProperty("tools").EnumerateArray()
                    .Select(t => t.GetProperty("function").GetProperty("name").GetString()).ToArray();
                Assert.Contains("workspace__apply", tools);
                return ToolCallSse("write-editor", "workspace__apply", JsonSerializer.Serialize(new
                {
                    relativePath = targetPath,
                    content = expectedContent,
                    expectedSha256 = "",
                    createIfMissing = true,
                    dryRun = false
                }));
            }

            var toolMsg = ReadLastToolMessage(body);
            var toolResult = JsonSerializer.Deserialize<JsonElement>(toolMsg);
            Assert.Equal("completed", toolResult.GetProperty("status").GetString());
            return InspectionCompletion("""{"conclusion":"created","evidence":["Assets/TF2/Code/Movement/Motor/Editor/MotorSettingsEditor.cs"],"unverified":[],"decisions":[]}""");
        });
        var service = new AgentWorkbenchService(
            profiles,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: new AgentSessionStore(),
            httpMessageHandler: handler);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var gateway = CreateTestGateway(runtime, profiles, service);
        await gateway.StartAsync();
        using var http = CreateClient(gateway);
        var ws = await CreateWorkspaceAsync(http, token);

        // OpenCode caller with permissionMode="full" and ZERO existing direct-model seats.
        using var parentResp = await http.PostAsJsonAsync("/api/v1/groups", new
        {
            workspaceId = ws,
            title = "opencode-writer-parent",
            provider = "opencode",
            instanceId = "opencode",
            model = "opencode-native/claude"
        }, token);
        parentResp.EnsureSuccessStatusCode();
        var caller = (await parentResp.Content.ReadFromJsonAsync<JsonElement>(token))
            .GetProperty("seat").GetProperty("id").GetString()!;
        (await http.PatchAsJsonAsync($"/api/v1/seats/{caller}", new { permissionMode = "full" }, token)).EnsureSuccessStatusCode();

        Assert.False(Directory.Exists(Path.Combine(_projectDir, "Assets")));

        var taskCardObj = new
        {
            goal = "create MotorSettingsEditor",
            background = "new nested editor directory",
            readScope = "none",
            writeScope = targetPath,
            acceptanceCriteria = "file created with editor class",
            stopConditions = "none"
        };

        // 1. Preflight passes and marks the nested path as creatable_write_target without creating directories.
        using var preflightResp = await http.PostAsJsonAsync($"/api/v1/seats/{caller}/subagents/preflight", new
        {
            taskCard = taskCardObj
        }, token);
        preflightResp.EnsureSuccessStatusCode();
        var preflight = await preflightResp.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.True(preflight.GetProperty("supported").GetBoolean());
        Assert.Equal("direct-model", preflight.GetProperty("selectedBackend").GetString());
        var diag = Assert.Single(preflight.GetProperty("pathDiagnostics").EnumerateArray());
        Assert.Equal(targetPath, diag.GetProperty("path").GetString());
        Assert.Equal("creatable_write_target", diag.GetProperty("status").GetString());
        Assert.False(Directory.Exists(Path.Combine(_projectDir, "Assets")));

        // 2. Dispatch auto-spawns a direct-model worker seat and creates the nested file via workspace.apply.
        var dispatchReq = new DirectLlmAgentRunner.SubagentToolRequest(
            "subagent__dispatch",
            "",
            "create MotorSettingsEditor.cs",
            null,
            null,
            null,
            false,
            null,
            null,
            null,
            RequestId: "stage42-nested-write",
            TaskCardJson: JsonSerializer.Serialize(taskCardObj));
        var receipt = JsonSerializer.Deserialize<JsonElement>(
            await gateway.HandleSubagentToolFromTurnAsync(caller, dispatchReq, token));
        Assert.Equal("completed", receipt.GetProperty("status").GetString());
        Assert.Empty(steps);

        var fullFilePath = Path.Combine(_projectDir, targetPath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(fullFilePath));
        Assert.Equal(expectedContent, File.ReadAllText(fullFilePath));

        // 3. Using the now-existing file as a parent directory is rejected by preflight.
        using var invalidParentResp = await http.PostAsJsonAsync($"/api/v1/seats/{caller}/subagents/preflight", new
        {
            taskCard = new
            {
                goal = "invalid parent",
                background = "file as dir",
                readScope = "none",
                writeScope = targetPath + "/child.cs",
                acceptanceCriteria = "rejected",
                stopConditions = "none"
            }
        }, token);
        invalidParentResp.EnsureSuccessStatusCode();
        var invalidParent = await invalidParentResp.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.False(invalidParent.GetProperty("supported").GetBoolean());
        var invalidDiag = Assert.Single(invalidParent.GetProperty("pathDiagnostics").EnumerateArray());
        Assert.Equal("missing_parent_directory", invalidDiag.GetProperty("status").GetString());
        Assert.Contains("父路径不是目录", invalidDiag.GetProperty("message").GetString());
    }

    private WorkbenchLoopbackGateway CreateTestGateway(BDToolRuntime runtime, FileModelProfileStore profiles, AgentWorkbenchService service)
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
            new WorkbenchGatewayOptions { Port = 0, DataRoot = _dataDir, StorageRoot = _storageDir, InitialProjectPath = _projectDir });
    }

    private static HttpClient CreateClient(WorkbenchLoopbackGateway gateway)
    {
        var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);
        return http;
    }

    private async Task<string> CreateWorkspaceAsync(HttpClient http, CancellationToken token)
    {
        using var resp = await http.PostAsJsonAsync("/api/v1/workspaces", new { rootPath = _projectDir, name = "Stage42" }, token);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("id").GetString()!;
    }

    private static HttpResponseMessage SseResponse(string sse) =>
        new(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };

    private static HttpResponseMessage InspectionCompletion(string text)
    {
        var response = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } });
        return SseResponse("data: " + response + "\n\ndata: [DONE]\n\n");
    }

    private static HttpResponseMessage ToolCallSse(string id, string name, string arguments)
    {
        var call = new { index = 0, id, function = new { name, arguments } };
        var delta = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { tool_calls = new[] { call } } } } });
        return SseResponse("data: " + delta + "\n\ndata: [DONE]\n\n");
    }

    private static string ReadLastToolMessage(JsonElement body) =>
        body.GetProperty("messages").EnumerateArray()
            .Last(m => m.GetProperty("role").GetString() == "tool")
            .GetProperty("content").GetString()!;

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
