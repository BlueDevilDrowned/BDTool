using System.Net;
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
    [InlineData("recover")]
    [InlineData("exhaust")]
    [InlineData("claimed")]
    [InlineData("revoked")]
    [InlineData("legacyPaused")]
    [InlineData("unknown")]
    [InlineData("output")]
    [InlineData("modelChanged")]
    [InlineData("logicalDuplicate")]
    [InlineData("independent")]
    public async Task Stage37_FirstRetry_UsesOneDurableAttempt(string scenario)
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions { ProjectPath = _projectDir, DataRoot = _dataDir,
            EditorProvider = "akio", CatalogPath = RepoPaths.CatalogFile });
        var profiles = new FileModelProfileStore(_dataDir);
        var profile = profiles.SaveProfile(new ModelProfileSaveRequest { DisplayName = "Retry", ModelId = "batch",
            BaseUrl = "https://mock.local/v1", ProviderKind = ModelProviderKind.OpenAiCompatible, ApiKey = "mock" });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        var finishParent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int workers = 0, parents = 0;
        var service = new AgentWorkbenchService(profiles, runtime.Catalog, runtime.Gateway, sessionStore: new AgentSessionStore(),
            httpMessageHandler: new StubHttpMessageHandler(async (request, ct) =>
            {
                var body = await request.Content!.ReadAsStringAsync(ct);
                if (body.Contains("handoff-", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref parents);
                    await finishParent.Task.WaitAsync(ct);
                }
                else if (!body.Contains("sibling-task", StringComparison.Ordinal) && (Interlocked.Increment(ref workers) == 1 || scenario is "exhaust" or "logicalDuplicate" or "independent"))
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = JsonContent.Create(new { error = new { type = "overloaded_error" } }) };
                return InspectionCompletion("done");
            }));
        File.WriteAllText(Path.Combine(_projectDir, "input.txt"), "authorized");
        var card = new { goal = "inspect", background = "audit", readScope = "input.txt", writeScope = "none", acceptanceCriteria = "inspect", stopConditions = "missing" };
        string caller, ws, handoff, original;
        string? overlapping = null;
        using (var gateway = CreateTestGateway(runtime, profiles, service))
        {
            await gateway.StartAsync();
            using var http = new HttpClient { BaseAddress = gateway.BaseUri };
            http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);
            ws = await CreateWorkspaceAsync(http);
            caller = await CreateGroupSeatAsync(http, ws, "reviewer", WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId));
            var req = new DirectLlmAgentRunner.SubagentToolRequest("subagent__dispatch", "", "inspect", null, null, null, false, null, null, null,
                RequestId: "first", FreshContext: true, TaskCardJson: JsonSerializer.Serialize(card), Model: scenario == "modelChanged" ? profile.Id : null);
            var failed = JsonSerializer.Deserialize<JsonElement>(await gateway.HandleSubagentToolFromTurnAsync(caller, req, token));
            original = failed.GetProperty("dispatchId").GetString()!;
            string? sibling = null;
            if (scenario == "exhaust")
            {
                var completed = JsonSerializer.Deserialize<JsonElement>(await gateway.HandleSubagentToolFromTurnAsync(caller,
                    req with { RequestId = "other", Prompt = "sibling-task" }, token));
                sibling = completed.GetProperty("dispatchId").GetString();
            }
            var key = scenario == "logicalDuplicate" ? "operation-1" : null;
            var view = gateway.RegisterBatchHandoff(caller, JsonSerializer.SerializeToElement(new { logicalWorkId = key, dispatchIds = new[] { original }, nextBatch = new[] { new { requestId = "follow", taskCard = card } } }));
            handoff = view.GetProperty("handoffId").GetString()!;
            Assert.True(view.GetProperty("firstBatch")[0].GetProperty("retryStage").GetString() == "backoff", view.GetRawText());
            Assert.True(view.GetProperty("firstBatch")[0].GetProperty("nextRetryAt").GetDateTimeOffset() > DateTimeOffset.UtcNow);
            if (scenario is "logicalDuplicate" or "independent")
            {
                var second = JsonSerializer.Deserialize<JsonElement>(await gateway.HandleSubagentToolFromTurnAsync(caller, req with { RequestId = "distinct" }, token));
                var args = JsonSerializer.SerializeToElement(new { logicalWorkId = key, dispatchIds = new[] { second.GetProperty("dispatchId").GetString() }, nextBatch = new[] { new { requestId = "distinct-follow", taskCard = card } } });
                var other = gateway.RegisterBatchHandoff(caller, args);
                overlapping = other.GetProperty("handoffId").GetString();
                Assert.Equal(scenario == "logicalDuplicate" ? "none" : "backoff", other.GetProperty("firstBatch")[0].GetProperty("retryStage").GetString());
                if (key != null) Assert.Equal(handoff, other.GetProperty("recoveryOwnerHandoffId").GetString());
                Assert.Equal(overlapping, gateway.RegisterBatchHandoff(caller, args).GetProperty("handoffId").GetString());
            }
            if (sibling != null)
            {
                var second = gateway.RegisterBatchHandoff(caller, JsonSerializer.SerializeToElement(new { dispatchIds = new[] { original, sibling }, nextBatch = new[] { new { requestId = "follow-other", taskCard = card } } }));
                overlapping = second.GetProperty("handoffId").GetString();
            }
        }
        if (scenario == "claimed")
        {
            var path = Path.Combine(_storageDir, "subagent-dispatches", handoff + ".json");
            var journal = JsonNode.Parse(File.ReadAllText(path))!;
            journal["retries"]![0]!["claimed"] = true;
            File.WriteAllText(path, journal.ToJsonString());
        }
        if (scenario == "legacyPaused")
        {
            var path = Path.Combine(_storageDir, "subagent-dispatches", handoff + ".json");
            var journal = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            journal.Remove("retries");
            journal["state"] = "paused";
            File.WriteAllText(path, journal.ToJsonString());
        }
        if (scenario is "output" or "unknown")
        {
            var path = Path.Combine(_storageDir, "subagent-dispatches", original + ".json");
            var journal = JsonNode.Parse(File.ReadAllText(path))!;
            if (scenario == "output") journal["output"] = "partial report";
            else
            {
                journal["state"] = "unknown";
                var seat = journal["record"]!["targetSeatId"]!.GetValue<string>();
                var store = new WorkbenchWorkspaceStore(_storageDir);
                store.SaveReceipt(store.FindReceipt(seat, original)! with { State = "accepted" });
            }
            File.WriteAllText(path, journal.ToJsonString());
        }
        if (scenario == "revoked") new WorkbenchWorkspaceStore(_storageDir).SavePermissionRules([
            new ToolPermissionRule { OperationPattern = "context__read", ResourcePattern = "input.txt", Decision = PermissionDecisionKind.Deny }]);
        if (scenario == "modelChanged") profiles.SaveProfile(new ModelProfileSaveRequest { Id = profile.Id, DisplayName = "Retry", ModelId = "new-default",
            EnabledModels = ["batch", "new-default"], BaseUrl = "https://mock.local/v1", ProviderKind = ModelProviderKind.OpenAiCompatible });
        using (var gateway = CreateTestGateway(runtime, profiles, service))
        {
            await gateway.StartAsync();
            using var http = new HttpClient { BaseAddress = gateway.BaseUri };
            http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);
            JsonElement View() => gateway.GetBatchHandoff(caller, handoff);
            if (scenario == "recover")
            {
                while (Volatile.Read(ref parents) == 0 && View().GetProperty("state").GetString() != "paused") await Task.Delay(20, token);
                var view = View();
                Assert.True(parents == 1, view.GetRawText());
                var first = view.GetProperty("firstBatch")[0];
                var effective = first.GetProperty("effectiveDispatchId").GetString();
                Assert.NotEqual(original, effective);
                var parent = view.GetProperty("parentReceipt").GetProperty("turnId").GetString()!;
                Assert.ThrowsAny<Exception>(() => gateway.ReviewBatchHandoff(caller, parent, handoff));
                var attempt = gateway.ListSubagentAttempts(ws).Single(a => a.GetProperty("dispatchId").GetString() == effective);
                using var reviewed = await http.PostAsJsonAsync($"/api/v1/seats/{caller}/subagents/dispatch:{effective}/messages", new { action = "review",
                    taskId = attempt.GetProperty("taskId"), attemptId = attempt.GetProperty("attemptId"), acceptanceStatus = "passed", checkResults = new[] { "checked" } }, token);
                reviewed.EnsureSuccessStatusCode();
                gateway.ReviewBatchHandoff(caller, parent, handoff);
                finishParent.SetResult();
            }
            while (View().GetProperty("state").GetString() is not ("paused" or "completed")) await Task.Delay(20, token);
            if (scenario == "independent")
                while (gateway.GetBatchHandoff(caller, overlapping!).GetProperty("state").GetString() != "paused") await Task.Delay(20, token);
            Assert.Equal(scenario == "recover" ? "completed" : "paused", View().GetProperty("state").GetString());
            if (scenario == "modelChanged") Assert.Contains("模型", View().GetProperty("reason").GetString());
            if (scenario == "revoked") Assert.Contains("context__read", View().GetProperty("reason").GetString());
            Assert.False(View().GetProperty("firstBatch")[0].TryGetProperty("nextRetryAt", out var due) && due.ValueKind != JsonValueKind.Null);
        }
        using var restored = CreateTestGateway(runtime, profiles, service);
        await restored.StartAsync();
        Assert.Equal(scenario switch { "recover" or "logicalDuplicate" => 3, "independent" => 4, "exhaust" => 2, _ => 1 }, workers);
        Assert.Equal(scenario == "recover" ? 1 : 0, parents);
        if (scenario == "logicalDuplicate")
        {
            var other = restored.GetBatchHandoff(caller, overlapping!);
            Assert.Equal("paused", other.GetProperty("state").GetString());
            var first = other.GetProperty("firstBatch")[0];
            Assert.Equal("logical_work_already_registered", first.GetProperty("noRetryReason").GetString());
            Assert.Contains(handoff, first.GetProperty("recoveryAction").GetString());
        }
        if (scenario == "exhaust")
        {
            Assert.Equal("budget_exhausted", restored.GetBatchHandoff(caller, handoff).GetProperty("firstBatch")[0].GetProperty("noRetryReason").GetString());
            var other = restored.GetBatchHandoff(caller, overlapping!);
            Assert.Equal("paused", other.GetProperty("state").GetString());
            var shared = other.GetProperty("firstBatch").EnumerateArray().Single(item => item.GetProperty("dispatchId").GetString() == original);
            Assert.Equal(restored.GetBatchHandoff(caller, handoff).GetProperty("firstBatch")[0].GetProperty("effectiveAttemptId").GetString(), shared.GetProperty("effectiveAttemptId").GetString());
        }
        Assert.Equal(scenario == "unknown" ? "unknown" : "failed", restored.ListSubagentAttempts(ws).Single(r => r.GetProperty("dispatchId").GetString() == original).GetProperty("status").GetString());
        if (scenario is "recover" or "exhaust" or "legacyPaused")
        {
            using var http = new HttpClient { BaseAddress = restored.BaseUri };
            http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, restored.SessionToken);
            var list = await http.GetFromJsonAsync<WorkbenchSeatSubagentsResponseDto>($"/api/v1/seats/{caller}/subagents", WorkbenchJson.Options, token);
            var first = restored.GetBatchHandoff(caller, handoff).GetProperty("firstBatch")[0];
            var replacement = scenario == "legacyPaused" ? null : first.GetProperty("effectiveAttemptId").GetString();
            async Task CheckFailureCard(string id, string? nextAttempt)
            {
                var recorded = Assert.Single(list!.Cards, card => card.DispatchId == id);
                var current = (await restored.ReadSubagentContextAsync(caller, recorded.Id, token)).Card;
                foreach (var card in new[] { recorded, current })
                {
                    Assert.Equal("failed", card.ExecutionStatus);
                    Assert.Null(card.AcceptanceStatus);
                    Assert.Null(card.ReviewStatus);
                    Assert.Null(card.CurrentAcceptanceStatus);
                    Assert.Null(card.FinalAcceptanceCurrent);
                    Assert.Equal(nextAttempt, card.NextAttemptId);
                    Assert.False(card.CanResume);
                    Assert.Equal(nextAttempt is null, card.NeedsIntervention);
                    Assert.Equal(nextAttempt is null ? 1 : 0, card.AttentionCount);
                    Assert.Equal(nextAttempt is null ? caller : null, card.NextResponsibleSeatId);
                    if (nextAttempt != null)
                    {
                        Assert.Equal("failed", card.State);
                        Assert.Contains(nextAttempt, card.NextAction);
                    }
                }
            }
            await CheckFailureCard(original, replacement);
            if (scenario == "exhaust") await CheckFailureCard(first.GetProperty("effectiveDispatchId").GetString()!, null);
        }
    }
}
