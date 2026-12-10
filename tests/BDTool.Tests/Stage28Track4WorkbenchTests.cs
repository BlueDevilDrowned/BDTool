using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Composition;
using BDTool.Contracts.Workbench;
using BDTool.Core.Workbench;
using BDTool.Orchestration.Workbench;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class Stage28Track4WorkbenchTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _dataDir;
    private readonly string _storageDir;
    private readonly string _webDir;
    private readonly string _projectDir;
    private readonly string _secondaryDir;
    private readonly string _linkedDir;

    public Stage28Track4WorkbenchTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "BDTool_Stage28_T4_" + Guid.NewGuid().ToString("N")[..8]);
        _dataDir = Path.Combine(_rootDir, "data");
        _storageDir = Path.Combine(_rootDir, "storage");
        _webDir = Path.Combine(_rootDir, "web");
        _projectDir = Path.Combine(_rootDir, "PrimaryProject");
        _secondaryDir = Path.Combine(_rootDir, "SecondaryAssets");
        _linkedDir = Path.Combine(_rootDir, "LinkedExternal");

        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(_storageDir);
        Directory.CreateDirectory(_webDir);
        Directory.CreateDirectory(Path.Combine(_projectDir, "Assets", "Scripts"));
        Directory.CreateDirectory(Path.Combine(_projectDir, "ProjectSettings"));
        Directory.CreateDirectory(_secondaryDir);
        Directory.CreateDirectory(_linkedDir);

        File.WriteAllText(Path.Combine(_webDir, "index.html"), "<!doctype html><html><body>ok</body></html>");
        File.WriteAllText(Path.Combine(_projectDir, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.6.0f1\n");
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
    public async Task GatewayToolBridge_TruncatedOutput_SavesFullJsonToToolOutputsAndReturnsFullOutputPath()
    {
        var largeContent = string.Join("\n", Enumerable.Range(1, 120).Select(i => $"// Line {i:D3}: STAGE28_TRUNCATE_MARKER_{i}"));
        var relScript = "Assets/Scripts/LargeScript.cs";
        await File.WriteAllTextAsync(Path.Combine(_projectDir, relScript), largeContent);

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            EditorProvider = "akio",
            DataRoot = _dataDir,
            CatalogPath = RepoPaths.CatalogFile
        });

        var bridge = new GatewayToolBridge(runtime.Catalog, runtime.Gateway, maxResultChars: 700);
        var execResult = await bridge.ExecuteToolAsync(
            "workspace__read",
            JsonSerializer.Serialize(new { relativePath = relScript }),
            "call/trunc:01",
            _projectDir,
            AgentPermissionMode.AutoApprove,
            "agent-test",
            "ses-test",
            "trace-test",
            approveMutatingToolAsync: null,
            CancellationToken.None);

        Assert.False(execResult.IsError);
        Assert.Equal("completed", execResult.ToolCall.Status);

        using var envelopeDoc = JsonDocument.Parse(execResult.ResultJson);
        var root = envelopeDoc.RootElement;
        Assert.True(root.GetProperty("truncated").GetBoolean());

        var fullOutputPath = root.GetProperty("fullOutputPath").GetString();
        Assert.False(string.IsNullOrWhiteSpace(fullOutputPath));
        Assert.StartsWith(".bdtool/state/tool-outputs/", fullOutputPath!, StringComparison.Ordinal);
        Assert.EndsWith(".json", fullOutputPath!, StringComparison.Ordinal);
        Assert.DoesNotContain("/", Path.GetFileName(fullOutputPath!));

        var note = root.GetProperty("note").GetString();
        Assert.Contains("fullOutputPath", note, StringComparison.Ordinal);
        Assert.Contains("workspace.read", note, StringComparison.Ordinal);

        var fullDiskPath = Path.Combine(_projectDir, fullOutputPath!.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(fullDiskPath));

        var persistedText = await File.ReadAllTextAsync(fullDiskPath);
        using var persistedDoc = JsonDocument.Parse(persistedText);
        Assert.Equal("completed", persistedDoc.RootElement.GetProperty("status").GetString());
        var persistedContent = persistedDoc.RootElement.GetProperty("data").GetProperty("content").GetString();
        Assert.Contains("STAGE28_TRUNCATE_MARKER_120", persistedContent, StringComparison.Ordinal);

        // Verify workspace__read can also read the persisted output file inside the workspace
        var readBack = await bridge.ExecuteToolAsync(
            "workspace__read",
            JsonSerializer.Serialize(new { relativePath = fullOutputPath }),
            "call_readback",
            _projectDir,
            AgentPermissionMode.AutoApprove,
            "agent-test",
            "ses-test",
            "trace-test",
            approveMutatingToolAsync: null,
            CancellationToken.None);

        Assert.False(readBack.IsError);
        Assert.Equal("completed", readBack.ToolCall.Status);
    }

    [Fact]
    public async Task DirectLlmAgentRunner_SubagentDispatch_ExposesToolOnlyWhenWiredAndInvokesDispatcher()
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            EditorProvider = "akio",
            DataRoot = _dataDir,
            CatalogPath = RepoPaths.CatalogFile
        });

        var profileStore = new FileModelProfileStore(_dataDir);
        var profile = profileStore.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "OpenAI Subagent Test",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            BaseUrl = "https://mock.local/v1",
            ModelId = "gpt-5.2",
            ApiKey = "sk-subagent-test"
        });

        // 1. Without dispatcher wired -> subagent__dispatch MUST NOT be exposed
        List<string> unwiredTools = [];
        var unwiredRunner = new DirectLlmAgentRunner(
            profileStore,
            new GatewayToolBridge(runtime.Catalog, runtime.Gateway),
            httpMessageHandler: new StubHttpMessageHandler(req =>
            {
                var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                using var doc = JsonDocument.Parse(body);
                unwiredTools = doc.RootElement.GetProperty("tools")
                    .EnumerateArray()
                    .Select(t => t.GetProperty("function").GetProperty("name").GetString()!)
                    .ToList();
                return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"no subagent\"}}]}\n\ndata: [DONE]\n\n");
            }));

        var unknownModel = new AgentMessageRecord { MessageId = "msg-1", Role = "assistant" };
        await unwiredRunner.RunTurnAsync(
            new AgentSessionRecord { SessionId = "ses-unwired", ProjectPath = _projectDir, ProfileId = profile.Id },
            new AgentTurnRequest { SessionId = "ses-unwired", ProjectPath = _projectDir, Prompt = "hi", ProfileId = profile.Id },
            profile,
            unknownModel,
            "turn-1",
            _ => { },
            null,
            CancellationToken.None);

        Assert.DoesNotContain("subagent__dispatch", unwiredTools);
        Assert.Empty(unknownModel.ModelId);
        Assert.Null(unknownModel.Usage!.ReportedInputTokens);
        Assert.Null(unknownModel.Usage.CostUsd);

        // 2. With dispatcher wired -> subagent__dispatch is exposed and invoked
        string? dispatchedSeat = null;
        string? dispatchedPrompt = null;
        string? dispatchedRole = null;
        var round = 0;

        var wiredRunner = new DirectLlmAgentRunner(
            profileStore,
            new GatewayToolBridge(runtime.Catalog, runtime.Gateway),
            httpMessageHandler: new StubHttpMessageHandler(req =>
            {
                round++;
                var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                if (round == 1)
                {
                    using var doc = JsonDocument.Parse(body);
                    var tools = doc.RootElement.GetProperty("tools")
                        .EnumerateArray()
                        .Select(t => t.GetProperty("function").GetProperty("name").GetString()!)
                        .ToList();
                    Assert.Contains("subagent__dispatch", tools);

                    var args = JsonSerializer.Serialize(new
                    {
                        seatId = "exec-1",
                        prompt = "Check lighting setup",
                        role = "executor"
                    });
                    return ToolCallSse("call_sub_1", "subagent__dispatch", args);
                }

                Assert.Contains("Lighting verified OK", body, StringComparison.Ordinal);
                return SseResponse("data: {\"model\":\"reported-revision\",\"usage\":{\"prompt_tokens\":9,\"completion_tokens\":0,\"cost_usd\":0.01},\"choices\":[{\"delta\":{\"content\":\"子智能体已完成检查：Lighting verified OK\"}}]}\n\ndata: [DONE]\n\n");
            }),
            dispatchSubagentAsync: (seatId, prompt, role, _) =>
            {
                dispatchedSeat = seatId;
                dispatchedPrompt = prompt;
                dispatchedRole = role;
                return Task.FromResult(JsonSerializer.Serialize(new
                {
                    status = "completed",
                    seatId = "seat-real-exec-1",
                    sessionId = "seat-real-exec-1",
                    output = "Lighting verified OK"
                }));
            });

        var events = new List<AgentStreamEvent>();
        var assistantMsg = new AgentMessageRecord { MessageId = "msg-2", Role = "assistant" };
        await wiredRunner.RunTurnAsync(
            new AgentSessionRecord { SessionId = "ses-wired", ProjectPath = _projectDir, ProfileId = profile.Id },
            new AgentTurnRequest { SessionId = "ses-wired", ProjectPath = _projectDir, Prompt = "delegate check", ProfileId = profile.Id },
            profile,
            assistantMsg,
            "turn-2",
            events.Add,
            null,
            CancellationToken.None);

        Assert.Equal("exec-1", dispatchedSeat);
        Assert.Equal("Check lighting setup", dispatchedPrompt);
        Assert.Equal("reported-revision", assistantMsg.ModelId);
        Assert.Equal(9, assistantMsg.Usage!.ReportedInputTokens);
        Assert.Equal(0, assistantMsg.Usage.ReportedOutputTokens);
        Assert.Equal(0.01, assistantMsg.Usage.CostUsd);
        Assert.Equal("executor", dispatchedRole);
        Assert.Equal("子智能体已完成检查：Lighting verified OK", assistantMsg.Content);
        Assert.Contains(events, e => e.Kind == AgentStreamEventKind.ToolCallStarted && e.ToolCall?.ToolName == "subagent__dispatch");
        Assert.Contains(events, e => e.Kind == AgentStreamEventKind.ToolCallFinished && e.ToolCall?.ToolName == "subagent__dispatch" && e.ToolCall.Status == "completed");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkbenchLoopbackGateway_MultiSeatSubagentDispatch_ExecutesIsolatedTargetSeatTurn(bool restricted)
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            EditorProvider = "akio",
            DataRoot = _dataDir,
            CatalogPath = RepoPaths.CatalogFile
        });

        var profileStore = new FileModelProfileStore(_dataDir);
        var coordinatorProfile = profileStore.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Coordinator Model",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            BaseUrl = "https://mock.local/v1",
            ModelId = "model-coordinator",
            ApiKey = "sk-coord"
        });
        var reviewerProfile = profileStore.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Reviewer Model",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            BaseUrl = "https://mock.local/v1",
            ModelId = "model-reviewer",
            ApiKey = "sk-rev"
        });

        var coordRound = 0;
        var reviewerCalled = 0;
        var assetDir = Directory.CreateDirectory(Path.Combine(_projectDir, "Assets")).FullName;
        var outside = Path.Combine(_secondaryDir, "outside.txt");
        File.WriteAllText(Path.Combine(assetDir, "A.cs"), "ALLOWED_CONTENT");
        File.WriteAllText(Path.Combine(assetDir, "B.cs"), "SIBLING_CONTENT");
        File.WriteAllText(outside, "EXTERNAL_CONTENT");
        string? revSeatId = null;
        string? workerSeatId = null;
        var stubHandler = new StubHttpMessageHandler(req =>
        {
            var bodyText = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(bodyText);
            var model = doc.RootElement.GetProperty("model").GetString();

            if (string.Equals(model, "model-reviewer", StringComparison.Ordinal))
            {
                reviewerCalled++;
                if (restricted)
                {
                    var tools = doc.RootElement.GetProperty("tools").EnumerateArray().ToArray();
                    var toolNames = tools.Select(tool => tool.GetProperty("function").GetProperty("name").GetString()).ToArray();
                    Assert.Contains("context__read", toolNames);
                    Assert.All(toolNames, name => Assert.Contains(name, new[] { "context__read", "workspace__fingerprint" }));
                    Assert.DoesNotContain("SIBLING_CONTENT", bodyText);
                    Assert.DoesNotContain("EXTERNAL_CONTENT", bodyText);
                    if (reviewerCalled == 1) return ToolCallSse("r1", "context__read", """{"path":"Assets/A.cs"}""");
                    var lastTool = doc.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString()!;
                    if (reviewerCalled == 2)
                    {
                        Assert.Contains("ALLOWED_CONTENT", lastTool);
                        return ToolCallSse("r2", "context__read", """{"path":"Assets/B.cs"}""");
                    }
                    if (reviewerCalled == 3)
                    {
                        Assert.Contains("TASK_SCOPE_DENIED", lastTool);
                        return ToolCallSse("w1", "workspace__write_file", JsonSerializer.Serialize(new { path = outside, content = "changed" }));
                    }
                    if (reviewerCalled == 4)
                    {
                        Assert.Contains("TASK_SCOPE_DENIED", lastTool);
                        return ToolCallSse("w2", "operations__invoke", """{"operationId":"workspace.write","relativePath":"Assets/B.cs"}""");
                    }
                    Assert.Contains("TASK_SCOPE_DENIED", lastTool);
                }
                return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"审核通过：Player.cs 无风险。\"}}]}\n\ndata: [DONE]\n\n");
            }

            coordRound++;
            if (coordRound == 1)
            {
                var args = JsonSerializer.SerializeToNode(new
                {
                    seatId = revSeatId,
                    prompt = "请审核 Player.cs 是否存在问题",
                    role = "reviewer"
                })!;
                if (restricted) args["taskCard"] = JsonSerializer.SerializeToNode(new { goal = "inspect", background = "test", readScope = "Assets/A.cs", writeScope = "none", acceptanceCriteria = "read A", stopConditions = "missing file" });
                return ToolCallSse("call_dispatch_rev", "subagent__dispatch", args.ToJsonString());
            }

            var toolMsgContent = doc.RootElement.GetProperty("messages").EnumerateArray()
                .Last(m => m.GetProperty("role").GetString() == "tool")
                .GetProperty("content").GetString()!;
            using var toolResultDoc = JsonDocument.Parse(toolMsgContent);
            Assert.Equal("completed", toolResultDoc.RootElement.GetProperty("status").GetString());
            workerSeatId = toolResultDoc.RootElement.GetProperty("seatId").GetString();
            Assert.False(string.IsNullOrEmpty(workerSeatId));
            Assert.NotEqual(revSeatId, workerSeatId);
            Assert.Contains("审核通过：Player.cs 无风险。", toolResultDoc.RootElement.GetProperty("output").GetString(), StringComparison.Ordinal);
            return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"统筹结论：已由审核席位确认无风险。\"}}]}\n\ndata: [DONE]\n\n");
        });

        var sessionStore = new AgentSessionStore();
        var agentWorkbench = new AgentWorkbenchService(
            profileStore,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: sessionStore,
            httpMessageHandler: stubHandler);

        using var gateway = new WorkbenchLoopbackGateway(
            profileStore,
            agentWorkbench,
            (projectPath, providerId) => new WorkbenchWorkspaceServices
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
                AgentWorkbench = agentWorkbench
            },
            new WorkbenchGatewayOptions
            {
                DataRoot = _dataDir,
                StorageRoot = _storageDir,
                StaticWebRoot = _webDir
            });
        await gateway.StartAsync();

        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

        var wsRes = await http.PostAsync("/api/v1/workspaces", JsonBody(new { rootPath = _projectDir, name = "MultiSeatProj" }));
        Assert.Equal(HttpStatusCode.Created, wsRes.StatusCode);
        using var wsDoc = JsonDocument.Parse(await wsRes.Content.ReadAsStringAsync());
        var wsId = wsDoc.RootElement.GetProperty("id").GetString()!;

        // Create coordinator seat
        var createCoordRes = await http.PostAsync("/api/v1/groups", JsonBody(new
        {
            workspaceId = wsId,
            title = "统筹席位",
            provider = "dsh",
            instanceId = AgentWorkbenchService.DirectModelBackendId,
            model = WorkbenchLoopbackGateway.BuildAggregatedModelKey(coordinatorProfile.Id, "model-coordinator")
        }));
        Assert.Equal(HttpStatusCode.Created, createCoordRes.StatusCode);
        using var coordDoc = JsonDocument.Parse(await createCoordRes.Content.ReadAsStringAsync());
        var coordSeatId = coordDoc.RootElement.GetProperty("seat").GetProperty("id").GetString()!;

        // Create an isolated reviewer seat with its own model-reviewer profile
        var revSeatRes = await http.PostAsync("/api/v1/groups", JsonBody(new
        {
            workspaceId = wsId,
            title = "审核席位",
            provider = "dsh",
            instanceId = AgentWorkbenchService.DirectModelBackendId,
            model = WorkbenchLoopbackGateway.BuildAggregatedModelKey(reviewerProfile.Id, "model-reviewer")
        }));
        Assert.Equal(HttpStatusCode.Created, revSeatRes.StatusCode);
        using var revDoc = JsonDocument.Parse(await revSeatRes.Content.ReadAsStringAsync());
        revSeatId = revDoc.RootElement.GetProperty("seat").GetProperty("id").GetString()!;

        var msgRes = await http.PostAsync($"/api/v1/seats/{Uri.EscapeDataString(coordSeatId)}/messages", JsonBody(new
        {
            clientRequestId = "req-coord-1",
            prompt = "请派发子智能体审核代码"
        }));
        Assert.Equal(HttpStatusCode.Accepted, msgRes.StatusCode);

        // Wait for coordinator turn completion (bounded)
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        JsonDocument? historyDoc = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            historyDoc?.Dispose();
            historyDoc = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/seats/{Uri.EscapeDataString(coordSeatId)}/history"));
            var running = historyDoc.RootElement.GetProperty("seat").GetProperty("running").GetBoolean();
            var receipts = historyDoc.RootElement.GetProperty("receipts").EnumerateArray().ToList();
            if (!running && receipts.Any(r => r.GetProperty("state").GetString() == "completed"))
            {
                break;
            }
            await Task.Delay(50);
        }

        Assert.NotNull(historyDoc);
        using (historyDoc)
        {
            var items = historyDoc!.RootElement.GetProperty("items").EnumerateArray().ToList();
            var toolItem = items.FirstOrDefault(i =>
                i.GetProperty("kind").GetString() == "toolCall"
                && i.GetProperty("text").GetString() == "subagent__dispatch");
            Assert.NotEqual(JsonValueKind.Undefined, toolItem.ValueKind);
            Assert.True(string.Equals("completed", toolItem.GetProperty("status").GetString(), StringComparison.Ordinal),
                toolItem.TryGetProperty("error", out var error) ? error.ToString() : toolItem.GetRawText());

            var assistantItem = items.LastOrDefault(i => i.GetProperty("kind").GetString() == "assistantMessage");
            Assert.NotEqual(JsonValueKind.Undefined, assistantItem.ValueKind);
            Assert.Contains("统筹结论", assistantItem.GetProperty("text").GetString(), StringComparison.Ordinal);
        }

        Assert.Equal(restricted ? 5 : 1, reviewerCalled);
        Assert.Equal("SIBLING_CONTENT", File.ReadAllText(Path.Combine(assetDir, "B.cs")));
        Assert.Equal("EXTERNAL_CONTENT", File.ReadAllText(outside));
        Assert.Equal(2, coordRound);

        using var templateHistory = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/seats/{Uri.EscapeDataString(revSeatId)}/history"));
        Assert.DoesNotContain(templateHistory.RootElement.GetProperty("items").EnumerateArray(), item => item.GetProperty("kind").GetString() == "userMessage");
        using var revHistoryDoc = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/seats/{Uri.EscapeDataString(workerSeatId!)}/history"));
        var revItems = revHistoryDoc.RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.Contains(revItems, i => i.GetProperty("kind").GetString() == "userMessage" && i.GetProperty("text").GetString()!.StartsWith("请审核 Player.cs 是否存在问题", StringComparison.Ordinal));
        Assert.Contains(revItems, i => i.GetProperty("kind").GetString() == "assistantMessage" && i.GetProperty("text").GetString() == "审核通过：Player.cs 无风险。");
    }

    [Fact]
    public async Task WorkbenchWorkspace_UpdateRootPathsAndLinkSeatContext_SyncsExternalReadRoots()
    {
        using var gateway = BDToolComposition.CreateWorkbenchGateway(new WorkbenchGatewayOptions
        {
            DataRoot = _dataDir,
            StorageRoot = _storageDir,
            StaticWebRoot = _webDir
        });
        await gateway.StartAsync();

        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

        var createWsRes = await http.PostAsync("/api/v1/workspaces", JsonBody(new
        {
            rootPath = _projectDir,
            name = "PrimaryProj"
        }));
        Assert.Equal(HttpStatusCode.Created, createWsRes.StatusCode);
        using var wsDoc = JsonDocument.Parse(await createWsRes.Content.ReadAsStringAsync());
        var wsId = wsDoc.RootElement.GetProperty("id").GetString()!;

        // Update workspace with secondary root path -> syncs external-read-roots.json
        var patchRes = await http.PatchAsync($"/api/v1/workspaces/{Uri.EscapeDataString(wsId)}", JsonBody(new
        {
            name = "PrimaryProjUpdated",
            rootPaths = new[] { _projectDir, _secondaryDir }
        }));
        Assert.Equal(HttpStatusCode.OK, patchRes.StatusCode);
        using var patchedDoc = JsonDocument.Parse(await patchRes.Content.ReadAsStringAsync());
        var returnedRoots = patchedDoc.RootElement.GetProperty("rootPaths")
            .EnumerateArray()
            .Select(e => e.GetString()!)
            .ToList();
        Assert.Equal(2, returnedRoots.Count);

        var rootsFile = Path.Combine(_projectDir, ".bdtool", "state", "external-read-roots.json");
        Assert.True(File.Exists(rootsFile));
        var fileTextAfterPatch = await File.ReadAllTextAsync(rootsFile);
        Assert.Contains(Path.GetFileName(_secondaryDir), fileTextAfterPatch, StringComparison.OrdinalIgnoreCase);

        // Create seat and link an external folder -> syncs linked folder as well
        var groupRes = await http.PostAsync("/api/v1/groups", JsonBody(new
        {
            workspaceId = wsId,
            title = "主对话",
            provider = "dsh",
            instanceId = AgentWorkbenchService.DirectModelBackendId
        }));
        Assert.Equal(HttpStatusCode.Created, groupRes.StatusCode);
        using var groupDoc = JsonDocument.Parse(await groupRes.Content.ReadAsStringAsync());
        var seatId = groupDoc.RootElement.GetProperty("seat").GetProperty("id").GetString()!;

        var linkRes = await http.PostAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/contexts/link", JsonBody(new
        {
            paths = new[] { _linkedDir },
            bindToSeat = true
        }));
        Assert.Equal(HttpStatusCode.Created, linkRes.StatusCode);

        var fileTextAfterLink = await File.ReadAllTextAsync(rootsFile);
        Assert.Contains(Path.GetFileName(_secondaryDir), fileTextAfterLink, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(Path.GetFileName(_linkedDir), fileTextAfterLink, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WorkbenchOutputs_PreviewServeAndReveal_EnforcesWorkspaceRootsAndReturnsRealContent()
    {
        var scriptPath = Path.Combine(_projectDir, "Assets", "Scripts", "Player.cs");
        await File.WriteAllTextAsync(scriptPath, "using UnityEngine;\npublic class Player\n{\n}\n");

        var imageBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D };
        var imagePath = Path.Combine(_linkedDir, "shot.png");
        await File.WriteAllBytesAsync(imagePath, imageBytes);

        var outsideDir = Path.Combine(_rootDir, "OutsideSecret");
        Directory.CreateDirectory(outsideDir);
        var outsideFile = Path.Combine(outsideDir, "secret.txt");
        await File.WriteAllTextAsync(outsideFile, "TOP_SECRET");

        string? revealedPath = null;
        using var gateway = BDToolComposition.CreateWorkbenchGateway(new WorkbenchGatewayOptions
        {
            DataRoot = _dataDir,
            StorageRoot = _storageDir,
            StaticWebRoot = _webDir,
            OpenDirectory = path => revealedPath = path
        });
        await gateway.StartAsync();

        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

        var createWsRes = await http.PostAsync("/api/v1/workspaces", JsonBody(new
        {
            rootPath = _projectDir,
            name = "PreviewProj"
        }));
        Assert.Equal(HttpStatusCode.Created, createWsRes.StatusCode);
        using var wsDoc = JsonDocument.Parse(await createWsRes.Content.ReadAsStringAsync());
        var wsId = wsDoc.RootElement.GetProperty("id").GetString()!;

        var groupRes = await http.PostAsync("/api/v1/groups", JsonBody(new
        {
            workspaceId = wsId,
            title = "预览测试",
            provider = "dsh",
            instanceId = AgentWorkbenchService.DirectModelBackendId
        }));
        Assert.Equal(HttpStatusCode.Created, groupRes.StatusCode);
        using var groupDoc = JsonDocument.Parse(await groupRes.Content.ReadAsStringAsync());
        var seatId = groupDoc.RootElement.GetProperty("seat").GetProperty("id").GetString()!;

        // Link _linkedDir so shot.png is authorized via linked context / external read roots
        var linkRes = await http.PostAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/contexts/link", JsonBody(new
        {
            paths = new[] { _linkedDir },
            bindToSeat = true
        }));
        Assert.Equal(HttpStatusCode.Created, linkRes.StatusCode);

        // 1) Relative text preview with #L2-L3 suffix
        var textPreviewRes = await http.PostAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/outputs/preview", JsonBody(new
        {
            path = "Assets/Scripts/Player.cs#L2-L3"
        }));
        Assert.Equal(HttpStatusCode.OK, textPreviewRes.StatusCode);
        using var textDoc = JsonDocument.Parse(await textPreviewRes.Content.ReadAsStringAsync());
        Assert.Equal("text", textDoc.RootElement.GetProperty("kind").GetString());
        Assert.Equal("cs", textDoc.RootElement.GetProperty("language").GetString());
        Assert.Contains("public class Player", textDoc.RootElement.GetProperty("content").GetString(), StringComparison.Ordinal);
        Assert.False(textDoc.RootElement.GetProperty("truncated").GetBoolean());
        Assert.Equal(Path.GetFullPath(scriptPath), textDoc.RootElement.GetProperty("path").GetString());

        // 2) Image preview returns /outputs/{token}, and GET /outputs/{token} streams real bytes
        var imgPreviewRes = await http.PostAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/outputs/preview", JsonBody(new
        {
            path = imagePath
        }));
        Assert.Equal(HttpStatusCode.OK, imgPreviewRes.StatusCode);
        using var imgDoc = JsonDocument.Parse(await imgPreviewRes.Content.ReadAsStringAsync());
        Assert.Equal("image", imgDoc.RootElement.GetProperty("kind").GetString());
        var outputUrl = imgDoc.RootElement.GetProperty("url").GetString()!;
        Assert.StartsWith("/outputs/", outputUrl, StringComparison.Ordinal);

        using var unauthClient = new HttpClient { BaseAddress = gateway.BaseUri };
        var streamRes = await unauthClient.GetAsync(outputUrl);
        Assert.Equal(HttpStatusCode.OK, streamRes.StatusCode);
        Assert.Equal("image/png", streamRes.Content.Headers.ContentType?.MediaType);
        Assert.True(streamRes.Headers.TryGetValues("X-Content-Type-Options", out var nosniff) && nosniff.Contains("nosniff"));
        var streamedBytes = await streamRes.Content.ReadAsByteArrayAsync();
        Assert.Equal(imageBytes, streamedBytes);

        // 3) Unauthorized outside path & traversal are rejected with 403
        var outsideRes = await http.PostAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/outputs/preview", JsonBody(new
        {
            path = outsideFile
        }));
        Assert.Equal(HttpStatusCode.Forbidden, outsideRes.StatusCode);

        var traversalRes = await http.PostAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/outputs/preview", JsonBody(new
        {
            path = "../OutsideSecret/secret.txt"
        }));
        Assert.Equal(HttpStatusCode.Forbidden, traversalRes.StatusCode);

        // 4) Reveal endpoint resolves and invokes OpenDirectory with 204 No Content
        var revealRes = await http.PostAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/outputs/reveal", JsonBody(new
        {
            path = "Assets/Scripts/Player.cs:2"
        }));
        Assert.Equal(HttpStatusCode.NoContent, revealRes.StatusCode);
        Assert.Equal(Path.GetFullPath(scriptPath), revealedPath);
    }

    private static StringContent JsonBody(object payload) =>
        new(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

    private static HttpResponseMessage SseResponse(string sse) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        };

    private static HttpResponseMessage ToolCallSse(string callId, string toolName, string argumentsJson)
    {
        var chunk = new JsonObject
        {
            ["choices"] = new JsonArray
            {
                new JsonObject
                {
                    ["delta"] = new JsonObject
                    {
                        ["tool_calls"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["index"] = 0,
                                ["id"] = callId,
                                ["function"] = new JsonObject
                                {
                                    ["name"] = toolName,
                                    ["arguments"] = argumentsJson
                                }
                            }
                        }
                    }
                }
            }
        };

        return SseResponse($"data: {chunk.ToJsonString()}\n\ndata: [DONE]\n\n");
    }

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
