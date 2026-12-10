using System.Text.Json;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using BDTool.Composition;
using BDTool.Contracts.Workbench;
using BDTool.Core.Workbench;
using BDTool.Orchestration.Workbench;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed partial class Stage28FormationBindingAndParallelTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stage34_DispatchedDirectWorkerReadsTwoAuthorizedFbxFiles(bool fromWebForm)
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions { ProjectPath = _projectDir, DataRoot = _dataDir, CatalogPath = RepoPaths.CatalogFile });
        var profiles = new FileModelProfileStore(_dataDir);
        var profile = profiles.SaveProfile(new ModelProfileSaveRequest { DisplayName = "FBX", ModelId = "worker",
            BaseUrl = "https://mock.local/v1", ProviderKind = ModelProviderKind.OpenAiCompatible, ApiKey = "mock" });
        var files = new[] { "one.fbx", "two.fbx" };
        var hashes = new List<string>();
        for (int i = 0; i < files.Length; i++)
        {
            var data = Stage34FbxCapabilityTests.Fixture(i != 0, originalValue: 5 + i);
            File.WriteAllBytes(Path.Combine(_projectDir, files[i]), data);
            hashes.Add(Convert.ToHexStringLower(SHA256.HashData(data)));
        }
        var bodies = new List<string>();
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            bodies.Add(await req.Content!.ReadAsStringAsync(ct));
            if (bodies.Count > 2) return InspectionCompletion("done");
            var call = new { index = 0, id = "call" + bodies.Count, function = new { name = FbxGlobalSettings.Tool,
                arguments = JsonSerializer.Serialize(new { path = files[bodies.Count - 1] }) } };
            var delta = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { tool_calls = new[] { call } } } } });
            return SseResponse("data: " + delta + "\n\ndata: [DONE]\n\n");
        });
        var service = new AgentWorkbenchService(profiles, runtime.Catalog, runtime.Gateway, sessionStore: new AgentSessionStore(), httpMessageHandler: handler);
        using var gateway = CreateTestGateway(runtime, profiles, service);
        await gateway.StartAsync();
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);
        var caller = await CreateGroupSeatAsync(http, await CreateWorkspaceAsync(http), "parent", WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId));
        var card = JsonSerializer.Serialize(new { goal = "compare", background = "samples", readScope = string.Join('\n', files), writeScope = "none",
            acceptanceCriteria = "both values", stopConditions = "missing", requiredCapabilities = new[] { FbxGlobalSettings.Capability } });
        var request = new DirectLlmAgentRunner.SubagentToolRequest("subagent__dispatch", "", "compare", null, null, null, false,
            null, null, null, RequestId: "two-fbx", TaskCardJson: card);
        JsonElement result;
        if (fromWebForm)
        {
            var route = $"/api/v1/seats/{caller}/subagents";
            var list = await http.GetFromJsonAsync<JsonElement>(route);
            Assert.True(list.GetProperty("canDispatch").GetBoolean());
            var form = new { requestId = "two-fbx", prompt = "compare", taskCard = JsonSerializer.Deserialize<JsonElement>(card),
                model = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId) };
            using var noToken = new HttpClient { BaseAddress = gateway.BaseUri };
            Assert.Equal(HttpStatusCode.Unauthorized, (await noToken.PostAsJsonAsync(route, form)).StatusCode);
            using var first = await http.PostAsJsonAsync(route, form);
            first.EnsureSuccessStatusCode();
            var accepted = await first.Content.ReadFromJsonAsync<JsonElement>();
            var dispatchId = accepted.GetProperty("dispatchId").GetString();
            Assert.Equal("running", accepted.GetProperty("status").GetString());
            using var replay = await http.PostAsJsonAsync(route, form);
            replay.EnsureSuccessStatusCode();
            Assert.Equal(dispatchId, (await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("dispatchId").GetString());
            var wait = request with { ToolName = "subagent__wait", DispatchId = dispatchId };
            result = JsonSerializer.Deserialize<JsonElement>(await gateway.HandleSubagentToolFromTurnAsync(caller, wait, default)).GetProperty("results")[0];
        }
        else result = JsonSerializer.Deserialize<JsonElement>(await gateway.HandleSubagentToolFromTurnAsync(caller, request, default));
        Assert.Equal("completed", result.GetProperty("status").GetString());
        Assert.Equal(3, bodies.Count);
        var tools = JsonSerializer.Deserialize<JsonElement>(bodies[0]).GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("function").GetProperty("name").GetString()).ToArray();
        Assert.Contains(FbxGlobalSettings.Tool, tools);
        Assert.DoesNotContain("workspace__apply", tools);
        Assert.Contains(hashes[0], bodies[1]);
        Assert.Contains(hashes[1], bodies[2]);
    }

    [Fact]
    public async Task Stage34_RejectsUnknownOrUnavailableCapabilityBeforeWorkerCreation()
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions { ProjectPath = _projectDir, DataRoot = _dataDir, CatalogPath = RepoPaths.CatalogFile });
        var profiles = new FileModelProfileStore(_dataDir);
        var profile = profiles.SaveProfile(new ModelProfileSaveRequest { DisplayName = "Admission", ModelId = "worker",
            BaseUrl = "https://mock.local/v1", ProviderKind = ModelProviderKind.OpenAiCompatible, ApiKey = "mock" });
        int calls = 0;
        var service = new AgentWorkbenchService(profiles, runtime.Catalog, runtime.Gateway, sessionStore: new AgentSessionStore(),
            httpMessageHandler: new StubHttpMessageHandler((_, _) => { Interlocked.Increment(ref calls); return Task.FromResult(InspectionCompletion("unexpected")); }));
        using var gateway = CreateTestGateway(runtime, profiles, service);
        await gateway.StartAsync();
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);
        var ws = await CreateWorkspaceAsync(http);
        var caller = await CreateGroupSeatAsync(http, ws, "parent", WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId));
        var store = new WorkbenchWorkspaceStore(_storageDir);
        var originalSeats = store.ListSeats().Count;
        foreach (var capability in new[] { "workspace.apply", "unregistered", FbxGlobalSettings.Capability })
        {
            var card = JsonSerializer.Serialize(new { goal = "inspect", background = "sample", readScope = "none", writeScope = "none",
                acceptanceCriteria = "evidence", stopConditions = "unavailable", requiredCapabilities = new[] { capability } });
            var request = new DirectLlmAgentRunner.SubagentToolRequest("subagent__dispatch", "", "inspect", null, null, null, false,
                null, null, null, RequestId: capability, TaskCardJson: card);
            var receipt = JsonSerializer.Deserialize<JsonElement>(await gateway.HandleSubagentToolFromTurnAsync(caller, request, default));
            Assert.Equal("TASK_CAPABILITY_UNSUPPORTED", receipt.GetProperty("errorCode").GetString());
            Assert.Contains(capability, receipt.GetProperty("error").GetString());
            using var refused = await http.PostAsJsonAsync($"/api/v1/seats/{caller}/subagents", new { requestId = capability, prompt = "inspect",
                taskCard = JsonSerializer.Deserialize<JsonElement>(card) });
            refused.EnsureSuccessStatusCode();
            Assert.Equal("TASK_CAPABILITY_UNSUPPORTED", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());
        }
        var route = $"/api/v1/seats/{caller}/subagents";
        var invalid = new { requestId = "unscoped", prompt = "inspect", taskCardJson = "{}", permissionMode = "auto" };
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync(route, invalid)).StatusCode);
        var outside = new { requestId = "outside", prompt = "inspect", taskCard = new { goal = "inspect", background = "sample",
            readScope = "../outside.fbx", writeScope = "none", acceptanceCriteria = "verify", stopConditions = "missing" } };
        using var deniedPath = await http.PostAsJsonAsync(route, outside);
        Assert.Equal("failed", (await deniedPath.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
        (await http.PatchAsJsonAsync($"/api/v1/seats/{caller}", new { archived = true })).EnsureSuccessStatusCode();
        Assert.False((await http.GetFromJsonAsync<JsonElement>(route)).GetProperty("canDispatch").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await http.PostAsJsonAsync(route, outside)).StatusCode);
        Assert.Equal(0, calls);
        Assert.Equal(originalSeats, store.ListSeats().Count);
        Assert.Empty(gateway.ListSubagentAttempts(ws));
    }
}
