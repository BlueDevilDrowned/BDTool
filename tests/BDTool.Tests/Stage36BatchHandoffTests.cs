using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Composition;
using BDTool.Contracts.Workbench;
using BDTool.Core.Workbench;
using BDTool.Orchestration.Workbench;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed partial class Stage28FormationBindingAndParallelTests
{
    [Theory]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(true, "failed")]
    [InlineData(true, "unknown")]
    [InlineData(true, "orphan")]
    public async Task Stage36_DurableHandoff_RequiresCurrentReview_AndRecoversRemainingOnly(bool pass, string? interruptedItemState)
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions { ProjectPath = _projectDir, DataRoot = _dataDir,
            EditorProvider = "akio", CatalogPath = RepoPaths.CatalogFile });
        var profiles = new FileModelProfileStore(_dataDir);
        var profile = profiles.SaveProfile(new ModelProfileSaveRequest { DisplayName = "Batch", ModelId = "batch",
            BaseUrl = "https://mock.local/v1", ProviderKind = ModelProviderKind.OpenAiCompatible, ApiKey = "mock" });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parentStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishParent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishUnrelated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int workerCalls = 0, parentCalls = 0;
        var service = new AgentWorkbenchService(profiles, runtime.Catalog, runtime.Gateway, sessionStore: new AgentSessionStore(),
            httpMessageHandler: new StubHttpMessageHandler(async (request, ct) =>
            {
                var body = await request.Content!.ReadAsStringAsync(ct);
                if (body.Contains("hold unrelated turn", StringComparison.Ordinal))
                {
                    await finishUnrelated.Task.WaitAsync(ct);
                }
                else if (body.Contains("handoff-", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref parentCalls);
                    parentStarted.TrySetResult();
                    await finishParent.Task.WaitAsync(ct);
                }
                else { Interlocked.Increment(ref workerCalls); await release.Task.WaitAsync(ct); }
                return InspectionCompletion("""{"conclusion":"done"}""");
            }));
        File.WriteAllText(Path.Combine(_projectDir, "input.txt"), "authorized");
        File.WriteAllText(Path.Combine(_projectDir, "extra.txt"), "outside");
        var card = new { goal = "inspect", background = "audit", readScope = "input.txt", writeScope = "none", acceptanceCriteria = "inspect", stopConditions = "missing" };
        string caller, handoffId, ws;
        string? admitted = null;
        async Task<JsonElement> WaitForState(WorkbenchLoopbackGateway gateway, string id, string state)
        {
            while (true)
            {
                var view = gateway.GetBatchHandoff(caller, id);
                if (view.GetProperty("state").GetString() is "paused" or "completed")
                {
                    Assert.True(view.GetProperty("state").GetString() == state, view.GetRawText());
                    return view;
                }
                await Task.Delay(20, token);
            }
        }
        using (var gateway = CreateTestGateway(runtime, profiles, service))
        {
            await gateway.StartAsync();
            using var http = new HttpClient { BaseAddress = gateway.BaseUri };
            http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);
            ws = await CreateWorkspaceAsync(http);
            caller = await CreateGroupSeatAsync(http, ws, "reviewer", WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId));
            var receipts = new List<JsonElement>();
            foreach (var key in new[] { "first-a", "first-b" })
            {
                var req = new DirectLlmAgentRunner.SubagentToolRequest("subagent__dispatch", "", "inspect", null, null, null, true, null, null, null,
                    RequestId: key, FreshContext: true, TaskCardJson: JsonSerializer.Serialize(card));
                receipts.Add(JsonSerializer.Deserialize<JsonElement>(await gateway.HandleSubagentToolFromTurnAsync(caller, req, token)));
            }
            var ids = receipts.Select(r => r.GetProperty("dispatchId").GetString()).ToArray();
            JsonElement Register(object nextCard) => JsonSerializer.SerializeToElement(new { reviewerSeatId = caller, dispatchIds = ids,
                nextBatch = new[] { new { requestId = "next-a", taskCard = nextCard } } });
            Assert.ThrowsAny<Exception>(() => gateway.RegisterBatchHandoff(caller, Register(card with { readScope = "extra.txt" })));
            Assert.ThrowsAny<Exception>(() => gateway.RegisterBatchHandoff(caller, Register(card with { writeScope = "input.txt" })));
            Assert.ThrowsAny<Exception>(() => gateway.RegisterBatchHandoff("another", Register(card)));
            var plan = Register(card);
            var registrations = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => gateway.RegisterBatchHandoff(caller, plan))));
            handoffId = Assert.Single(registrations.Select(v => v.GetProperty("handoffId").GetString()!).Distinct());
            Assert.Single(gateway.ListBatchHandoffs(caller));
            Assert.All(registrations, v => Assert.Equal("waiting", v.GetProperty("state").GetString()));
            var reservedParent = Assert.Single(registrations.Select(v => v.GetProperty("parentTurnId").GetString()).Distinct());
            foreach (var route in new[] { "messages", "inbox" })
            {
                using var collision = await http.PostAsJsonAsync($"/api/v1/seats/{caller}/{route}",
                    new { clientRequestId = handoffId, prompt = "ordinary user message", enqueueWhenBusy = true }, token);
                Assert.Equal(System.Net.HttpStatusCode.Conflict, collision.StatusCode);
            }
            var oldWait = new DirectLlmAgentRunner.SubagentToolRequest("subagent__wait", "", "", null, null, null, false,
                null, ids.Select(id => id!).ToArray(), null, NotifyOnCompletion: true);
            var legacy = JsonSerializer.Deserialize<JsonElement>(await gateway.HandleSubagentToolFromTurnAsync(caller, oldWait, token));
            Assert.Equal("suppressed", legacy.GetProperty("status").GetString());
            release.SetResult();
            await parentStarted.Task.WaitAsync(token);
            Assert.Equal(2, gateway.ListSubagentAttempts(ws).Length);
            if (pass)
            {
                foreach (var r in receipts)
                    (await http.PostAsJsonAsync($"/api/v1/seats/{caller}/subagents/dispatch:{r.GetProperty("dispatchId").GetString()}/messages",
                        new { action = "review", taskId = r.GetProperty("taskId"), attemptId = r.GetProperty("attemptId"), acceptanceStatus = "passed", checkResults = new[] { "read evidence" } }, token)).EnsureSuccessStatusCode();
                var turnId = gateway.GetBatchHandoff(caller, handoffId).GetProperty("parentReceipt").GetProperty("turnId").GetString()!;
                Assert.Equal(reservedParent, turnId);
                gateway.ReviewBatchHandoff(caller, turnId, handoffId);
                using var queued = await http.PostAsJsonAsync($"/api/v1/seats/{caller}/messages",
                    new { clientRequestId = "unrelated", prompt = "hold unrelated turn", enqueueWhenBusy = true }, token);
                queued.EnsureSuccessStatusCode();
            }
            finishParent.SetResult();
            var final = await WaitForState(gateway, handoffId, pass ? "completed" : "paused");
            if (pass)
            {
                admitted = final.GetProperty("nextBatch")[0].GetProperty("dispatchId").GetString();
                var dispatch = JsonNode.Parse(File.ReadAllText(Path.Combine(_storageDir, "subagent-dispatches", admitted + ".json")))!;
                Assert.Equal(reservedParent, (string?)dispatch["record"]!["parentTurnId"]);
                finishUnrelated.SetResult();
                await WaitForSeatTurnCompletionAsync(http, caller);
            }
            Assert.Equal(pass ? 3 : 2, workerCalls);
        }
        var path = Path.Combine(_storageDir, "subagent-dispatches", handoffId + ".json");
        var journal = JsonNode.Parse(File.ReadAllText(path))!;
        if (pass)
        {
            // Simulate the durable prefix after the first admission; second intent has no worker/receipt yet.
            var items = journal["items"]!.AsArray();
            var pending = items[0]!.DeepClone();
            pending["requestId"] = "next-b";
            pending["admitted"] = false;
            items.Add(pending);
            if (interruptedItemState != null)
            {
                var dispatchPath = Path.Combine(_storageDir, "subagent-dispatches", admitted + ".json");
                if (interruptedItemState == "orphan")
                {
                    items[0]!["admitted"] = false;
                    File.Delete(dispatchPath);
                }
                else
                {
                    var entry = JsonNode.Parse(File.ReadAllText(dispatchPath))!;
                    var store = new WorkbenchWorkspaceStore(_storageDir);
                    var seat = entry["record"]!["targetSeatId"]!.GetValue<string>();
                    var original = store.FindReceipt(seat, admitted!)!;
                    store.SaveReceipt(original with { State = interruptedItemState == "failed" ? "failed" : "accepted" });
                    entry["state"] = "running";
                    File.WriteAllText(dispatchPath, entry.ToJsonString());
                }
            }
        }
        else
        {
            var store = new WorkbenchWorkspaceStore(_storageDir);
            var parent = store.FindReceipt(caller, handoffId)!;
            store.SaveReceipt(parent with { TurnId = "unrelated-turn", State = "completed" });
        }
        journal["state"] = "waiting";
        File.WriteAllText(path, journal.ToJsonString());
        using var restored = CreateTestGateway(runtime, profiles, service);
        await restored.StartAsync();
        var recovered = await WaitForState(restored, handoffId, pass && interruptedItemState == null ? "completed" : "paused");
        if (pass && interruptedItemState != "orphan") Assert.Equal(admitted, recovered.GetProperty("nextBatch")[0].GetProperty("dispatchId").GetString());
        else if (pass) Assert.Contains("已有席位回执", recovered.GetProperty("reason").GetString());
        else Assert.Contains("与预留回合不一致", recovered.GetProperty("reason").GetString());
        if (interruptedItemState != null)
        {
            Assert.Contains("next-a", recovered.GetProperty("reason").GetString());
            Assert.Equal(interruptedItemState == "orphan" ? "paused" : interruptedItemState, recovered.GetProperty("nextBatch")[0].GetProperty("status").GetString());
            Assert.Equal("completed", recovered.GetProperty("nextBatch")[1].GetProperty("status").GetString());
        }
        Assert.Equal(pass ? 4 : 2, workerCalls);
        Assert.Equal(1, parentCalls);
    }
}
