using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using BDTool.Composition;
using BDTool.Contracts.Workbench;
using BDTool.Core.Workbench;
using BDTool.Orchestration.Workbench;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed partial class Stage28FormationBindingAndParallelTests
{
    [Fact]
    public void Stage38_MissingInputDiagnosticsDistinguishEachDeclaredPath()
    {
        File.WriteAllText(Path.Combine(_projectDir, "existing.txt"), "not a dir");
        var message = Assert.Throws<InvalidOperationException>(() => new DispatchReadScope(_projectDir, "direct-model", """
            {"readScope":"input.md\nsame.md","writeScope":"same.md\nnew.md\nmissing/new.md\nexisting.txt/new.txt"}
            """)).Message;
        Assert.Contains("readScope input.md：读取输入缺失", message);
        Assert.Contains("readScope same.md：读取输入缺失", message);
        Assert.Contains("writeScope same.md：可创建写目标", message);
        Assert.Contains("writeScope new.md：可创建写目标", message);
        Assert.Contains("writeScope missing/new.md：可创建写目标", message);
        Assert.Contains("writeScope existing.txt/new.txt：父路径不是目录", message);
        Assert.False(File.Exists(Path.Combine(_projectDir, "same.md")));

        var nestedCreatable = new DispatchReadScope(_projectDir, "direct-model", """
            {"readScope":"none","writeScope":"missing/deep/new.md"}
            """);
        Assert.True(nestedCreatable.AllowsTool("workspace__apply"));
        Assert.Throws<InvalidOperationException>(() => new DispatchReadScope(_projectDir, "direct-model", """
            {"readScope":"none","writeScope":"existing.txt/new.txt"}
            """));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stage38_WorkerAppliesSingleFileThroughScopedGateway(bool existing)
    {
        const string target = "RECOVERY_WORKFLOW_TEST.md";
        const string output = "# Recovery workflow\nVerified.\n";
        var path = Path.Combine(_projectDir, target);
        if (existing) File.WriteAllText(path, "# Recovery workflow\nTODO\n");
        Dictionary<string, string> Snapshot() => Directory.EnumerateFiles(_projectDir, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(_projectDir, p)).Where(p => !p.StartsWith(".bdtool" + Path.DirectorySeparatorChar))
            .ToDictionary(p => p, p => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(_projectDir, p)))));

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions { ProjectPath = _projectDir, DataRoot = _dataDir, CatalogPath = RepoPaths.CatalogFile });
        var profiles = new FileModelProfileStore(_dataDir);
        var profile = profiles.SaveProfile(new ModelProfileSaveRequest { DisplayName = "Writer", ModelId = "scoped-writer",
            BaseUrl = "https://mock.local/v1", ProviderKind = ModelProviderKind.OpenAiCompatible, ApiKey = "mock" });
        string? fingerprint = null;
        var calls = new Queue<string>(existing ? ["context__read", "workspace__fingerprint", "workspace__apply", "outside", "finish"] : ["workspace__apply", "outside", "finish"]);
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            var body = await req.Content!.ReadFromJsonAsync<JsonElement>(ct);
            var step = calls.Dequeue();
            var tools = body.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("function").GetProperty("name").GetString()).ToArray();
            Assert.Contains("workspace__apply", tools);
            Assert.Equal(existing, tools.Contains("workspace__fingerprint"));
            Assert.Equal(existing, tools.Contains("context__read"));
            if (step == "context__read")
                return ToolCallSse("template", step, JsonSerializer.Serialize(new { path = target }));
            if (step == "workspace__fingerprint")
            {
                Assert.Contains("TODO", ReadLastToolMessage(body));
                return ToolCallSse("input", step, JsonSerializer.Serialize(new { relativePaths = new[] { target } }));
            }
            if (step == "workspace__apply")
            {
                if (existing) fingerprint = JsonSerializer.Deserialize<JsonElement>(ReadLastToolMessage(body))
                    .GetProperty("data").GetProperty("files")[0].GetProperty("sha256").GetString();
                return ToolCallSse("write", step, JsonSerializer.Serialize(new { relativePath = target, content = output, expectedSha256 = fingerprint ?? "", createIfMissing = !existing, dryRun = false }));
            }
            if (step == "outside")
            {
                var result = JsonSerializer.Deserialize<JsonElement>(ReadLastToolMessage(body));
                Assert.Equal("completed", result.GetProperty("status").GetString());
                return ToolCallSse("outside", "workspace__apply", """{"relativePath":"outside.md","content":"unexpected","createIfMissing":true,"dryRun":false}""");
            }
            Assert.Contains("TASK_SCOPE_DENIED", ReadLastToolMessage(body));
            return InspectionCompletion("done");
        });
        var service = new AgentWorkbenchService(profiles, runtime.Catalog, runtime.Gateway, sessionStore: new AgentSessionStore(), httpMessageHandler: handler);
        using var gateway = CreateTestGateway(runtime, profiles, service);
        await gateway.StartAsync();
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);
        var workspace = await CreateWorkspaceAsync(http);
        var model = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId);
        using var parent = await http.PostAsJsonAsync("/api/v1/groups", new { workspaceId = workspace, title = "parent", provider = "opencode", instanceId = "opencode", model });
        parent.EnsureSuccessStatusCode();
        var caller = (await parent.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("seat").GetProperty("id").GetString()!;
        var candidates = new[] { await CreateGroupSeatAsync(http, workspace, "first", model), await CreateGroupSeatAsync(http, workspace, "second", model) }.Order(StringComparer.Ordinal).ToArray();
        var readOnly = candidates[0];
        (await http.PatchAsJsonAsync($"/api/v1/seats/{caller}", new { permissionMode = "full" })).EnsureSuccessStatusCode();
        (await http.PatchAsJsonAsync($"/api/v1/seats/{readOnly}", new { permissionMode = "ask" })).EnsureSuccessStatusCode();
        (await http.PatchAsJsonAsync($"/api/v1/seats/{candidates[1]}", new { permissionMode = "ask" })).EnsureSuccessStatusCode();
        var card = JsonSerializer.Serialize(new { goal = "write", background = "workflow", readScope = existing ? target : "none", writeScope = target,
            acceptanceCriteria = "single-file diff", stopConditions = "missing input" });
        var request = new DirectLlmAgentRunner.SubagentToolRequest("subagent__dispatch", readOnly, "write", null, null, null, false,
            null, null, null, RequestId: "explicit", TaskCardJson: card);
        var refused = JsonSerializer.Deserialize<JsonElement>(await gateway.HandleSubagentToolFromTurnAsync(caller, request, default));
        Assert.Equal("direct-model", refused.GetProperty("selectedBackend").GetString());
        Assert.Equal("workspace.apply", refused.GetProperty("missingCapability").GetString());
        Assert.Contains("只读", refused.GetProperty("reason").GetString());
        var unavailable = JsonSerializer.Deserialize<JsonElement>(await gateway.HandleSubagentToolFromTurnAsync(caller, request with { SeatId = "", RequestId = "unavailable" }, default));
        Assert.Equal("direct-model", unavailable.GetProperty("selectedBackend").GetString());
        Assert.Equal("workspace.apply", unavailable.GetProperty("missingCapability").GetString());
        Assert.Contains("只读", unavailable.GetProperty("reason").GetString());
        (await http.PatchAsJsonAsync($"/api/v1/seats/{candidates[1]}", new { permissionMode = "full" })).EnsureSuccessStatusCode();
        var native = JsonSerializer.Deserialize<JsonElement>(await gateway.HandleSubagentToolFromTurnAsync(caller, request with { SeatId = caller, RequestId = "native" }, default));
        Assert.Equal("opencode", native.GetProperty("selectedBackend").GetString());
        Assert.Equal("workspace.apply", native.GetProperty("missingCapability").GetString());
        Assert.Equal(candidates[1], Assert.Single(native.GetProperty("availableSeatIds").EnumerateArray()).GetString());
        var before = Snapshot();
        var receipt = JsonSerializer.Deserialize<JsonElement>(await gateway.HandleSubagentToolFromTurnAsync(caller, request with { SeatId = "", RequestId = "auto" }, default));
        Assert.Equal("completed", receipt.GetProperty("status").GetString());
        Assert.NotEqual(caller, receipt.GetProperty("seatId").GetString());
        Assert.Empty(calls);
        if (existing) Assert.Equal(before[target], fingerprint);
        Assert.Equal(output, File.ReadAllText(path));
        var after = Snapshot();
        Assert.Equal(target, Assert.Single(before.Keys.Union(after.Keys), p => before.GetValueOrDefault(p) != after.GetValueOrDefault(p)));
    }
}
