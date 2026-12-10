using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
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
    [Fact]
    public async Task Stage34_ReviewEvidence_PreservesAttemptHistoryAndRechecksFilesAfterRestart()
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions { ProjectPath = _projectDir, DataRoot = _dataDir,
            EditorProvider = "akio", CatalogPath = RepoPaths.CatalogFile });
        var profiles = new FileModelProfileStore(_dataDir);
        var profile = profiles.SaveProfile(new ModelProfileSaveRequest { DisplayName = "Review", ModelId = "selected-model",
            BaseUrl = "https://mock.local/v1", ProviderKind = ModelProviderKind.OpenAiCompatible, ApiKey = "mock" });
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new AgentWorkbenchService(profiles, runtime.Catalog, runtime.Gateway, sessionStore: new AgentSessionStore(),
            httpMessageHandler: new StubHttpMessageHandler(async (_, ct) => { await finish.Task.WaitAsync(ct); return InspectionCompletion("""{"conclusion":"original report","unverified":["unit values"]}"""); }));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var path = Path.Combine(_projectDir, "input.txt");
        File.WriteAllText(path, "abc");
        var sha = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
        string detail, caller;
        object payload;
        JsonElement receipt;
        using (var gateway = CreateTestGateway(runtime, profiles, service))
        {
            await gateway.StartAsync();
            using var http = new HttpClient { BaseAddress = gateway.BaseUri };
            http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);
            var model = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId);
            caller = await CreateGroupSeatAsync(http, await CreateWorkspaceAsync(http), "reviewer", model);
            const string card = """{"goal":"inspect input","background":"review","readScope":"input.txt","writeScope":"none","acceptanceCriteria":"length","stopConditions":"missing"}""";
            var request = new DirectLlmAgentRunner.SubagentToolRequest("subagent__dispatch", "", "inspect input", null, null, null, true,
                null, null, null, RequestId: "review-worker", TaskCardJson: card);
            var dispatch = JsonSerializer.Deserialize<JsonElement>(await gateway.HandleSubagentToolFromTurnAsync(caller, request, token));
            var taskId = dispatch.GetProperty("taskId").GetString();
            var attemptId = dispatch.GetProperty("attemptId").GetString();
            var suffix = "/subagents/dispatch:" + dispatch.GetProperty("dispatchId").GetString();
            detail = $"/api/v1/seats/{caller}" + suffix;
            object Evidence(string file = "input.txt", string method = "byte count", string? attempt = null) => new
            {
                taskId, attemptId = attempt ?? attemptId, requestId = "r1", action = "reviewEvidence", method,
                files = new[] { new { path = file, sha256 = sha } }, measuredValues = new[] { "length=3" }, decision = "verified", conclusion = "passed"
            };
            payload = Evidence();
            var url = detail + "/messages";
            (await http.PostAsJsonAsync(url, new { action = "progress", taskId, attemptId, progressNow = "checking", checkResults = new[] { "executor check" }, unverifiedItems = new[] { "executor gap" } }, token)).EnsureSuccessStatusCode();
            finish.SetResult();
            while ((await http.GetFromJsonAsync<JsonElement>(detail, token)).GetProperty("card").GetProperty("executionStatus").GetString() != "completed")
                await Task.Delay(25, token);
            (await http.PostAsJsonAsync(url, new { action = "review", taskId, attemptId, acceptanceStatus = "partial", checkResults = new[] { "initial check" } }, token)).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync(url, Evidence("../input.txt"), token)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync(url, Evidence(method: new string('x', 1025)), token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await http.PostAsJsonAsync(url, Evidence("other.txt"), token)).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await http.PostAsJsonAsync(url, Evidence(attempt: "another"), token)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsJsonAsync("/api/v1/seats/" + dispatch.GetProperty("seatId").GetString() + suffix + "/messages", payload, token)).StatusCode);
            var original = (await http.GetFromJsonAsync<JsonElement>(detail, token)).GetProperty("card").GetProperty("unverifiedHistory");
            var reportItem = original.EnumerateArray().Single(item => item.GetProperty("source").GetString() == "executorReport");
            var linkedPayload = JsonSerializer.SerializeToNode(payload)!;
            linkedPayload["resolvedUnverifiedItemIds"] = new JsonArray(reportItem.GetProperty("id").GetString());
            payload = linkedPayload;
            var writes = await Task.WhenAll(http.PostAsJsonAsync(url, payload, token), http.PostAsJsonAsync(url, payload, token));
            foreach (var write in writes) write.EnsureSuccessStatusCode();
            receipt = (await writes[0].Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("reviewEvidence");
            Assert.Equal("match", receipt.GetProperty("files")[0].GetProperty("fingerprintStatus").GetString());
            Assert.Equal(caller, receipt.GetProperty("reviewerSeatId").GetString());
            Assert.Equal(HttpStatusCode.Conflict, (await http.PostAsJsonAsync(url, Evidence(method: "different"), token)).StatusCode);
        }
        using var restored = CreateTestGateway(runtime, profiles, service);
        await restored.StartAsync();
        using var reader = new HttpClient { BaseAddress = restored.BaseUri };
        reader.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, restored.SessionToken);
        File.WriteAllText(path, "xyz");
        var list = await reader.GetFromJsonAsync<JsonElement>($"/api/v1/seats/{caller}/subagents", token);
        var snapshot = Assert.Single(list.GetProperty("cards").EnumerateArray(), c => c.GetProperty("source").GetString() == "dispatch");
        Assert.Equal("recorded", snapshot.GetProperty("fingerprintBasis").GetString());
        Assert.Equal("original report", snapshot.GetProperty("executorConclusion").GetString());
        Assert.Contains(snapshot.GetProperty("unverifiedItems").EnumerateArray(), item => item.GetString() == "unit values");
        Assert.Equal("match", snapshot.GetProperty("evidenceStatus").GetString());
        Assert.Equal("linked", snapshot.GetProperty("unverifiedHistory")[1].GetProperty("status").GetString());
        var replay = await reader.PostAsJsonAsync(detail + "/messages", payload, token);
        replay.EnsureSuccessStatusCode();
        Assert.Equal(receipt.GetRawText(), (await replay.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("reviewEvidence").GetRawText());
        var view = (await reader.GetFromJsonAsync<JsonElement>(detail, token)).GetProperty("card");
        Assert.Single(view.GetProperty("reviewEvidence").EnumerateArray());
        Assert.Equal("changed", view.GetProperty("evidenceStatus").GetString());
        Assert.Equal("stale", view.GetProperty("unverifiedHistory")[1].GetProperty("status").GetString());
        Assert.Equal("open", view.GetProperty("unverifiedHistory")[0].GetProperty("status").GetString());
        Assert.Equal("current", view.GetProperty("fingerprintBasis").GetString());
        Assert.Equal("pending", view.GetProperty("reviewStatus").GetString());
        Assert.Equal("passed", view.GetProperty("reviewEvidence")[0].GetProperty("conclusion").GetString());
        Assert.Equal("partial", view.GetProperty("acceptanceStatus").GetString());
        Assert.Equal("completed", view.GetProperty("executionStatus").GetString());
        Assert.Equal(caller, view.GetProperty("nextResponsibleSeatId").GetString());
        Assert.Equal(new[] { "executor check", "initial check" }, view.GetProperty("checkResults").EnumerateArray().Select(v => v.GetString()));
        Assert.Equal("executor gap", view.GetProperty("unverifiedItems")[0].GetString());
        Assert.Contains("original report", view.GetProperty("outputPreview").GetString());
        var update = JsonSerializer.SerializeToNode(payload)!;
        update.AsObject().Remove("resolvedUnverifiedItemIds");
        update["requestId"] = "r2";
        var post = detail + "/messages";
        Assert.Equal(HttpStatusCode.Conflict, (await reader.PostAsJsonAsync(post, update, token)).StatusCode);
        File.Delete(path);
        Assert.Equal(HttpStatusCode.Conflict, (await reader.PostAsJsonAsync(post, update, token)).StatusCode);
        var missing = (await reader.GetFromJsonAsync<JsonElement>(detail, token)).GetProperty("card");
        Assert.Equal("unknown", missing.GetProperty("evidenceStatus").GetString());
        Assert.False(missing.GetProperty("reviewEvidence")[0].GetProperty("files")[0].TryGetProperty("currentSha256", out _));
        Assert.Equal("pending", missing.GetProperty("reviewStatus").GetString());
        File.WriteAllText(path, "xyz");
        update["files"]![0]!["sha256"] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
        update.AsObject().Remove("conclusion");
        (await reader.PostAsJsonAsync(post, update, token)).EnsureSuccessStatusCode();
        var measured = (await reader.GetFromJsonAsync<JsonElement>(detail, token)).GetProperty("card");
        Assert.Equal("match", measured.GetProperty("evidenceStatus").GetString());
        Assert.Equal("stale", measured.GetProperty("unverifiedHistory")[1].GetProperty("status").GetString());
        Assert.Equal("pending", measured.GetProperty("reviewStatus").GetString());
        update["conclusion"] = "passed";
        update["requestId"] = "r3";
        (await reader.PostAsJsonAsync(post, update, token)).EnsureSuccessStatusCode();
        Assert.Equal("passed", (await reader.GetFromJsonAsync<JsonElement>(detail, token)).GetProperty("card").GetProperty("reviewStatus").GetString());
        update["measuredValues"] = new JsonArray(Enumerable.Range(0, 16).Select(_ => (JsonNode?)new string('\u0001', 1024)).ToArray());
        update["requestId"] = "large";
        Assert.Equal(HttpStatusCode.Conflict, (await reader.PostAsJsonAsync(post, update, token)).StatusCode);
        update["measuredValues"] = new JsonArray("length=3");
        for (var n = 4; n <= 32; n++)
        {
            update["requestId"] = "r" + n;
            (await reader.PostAsJsonAsync(post, update, token)).EnsureSuccessStatusCode();
        }
        update["requestId"] = "overflow";
        Assert.Equal(HttpStatusCode.Conflict, (await reader.PostAsJsonAsync(post, update, token)).StatusCode);
        (await reader.PostAsJsonAsync(post, payload, token)).EnsureSuccessStatusCode();
    }

    [Fact]
    public void Stage34_FormalReview_RejectionRemainsAuthoritativeAfterSupplementalPass()
    {
        var entry = new WorkbenchReviewEvidenceDto("task", "attempt", "r", "reviewer", "checked", [new("file", "hash", "hash", "match")],
            ["length=3"], "verified", "passed", DateTimeOffset.UtcNow);
        var active = WorkbenchLoopbackGateway.SelectSupplementalConclusion("formation", entry.CreatedAt.AddSeconds(-1), entry);
        Assert.Equal("rejected", WorkbenchLoopbackGateway.EffectiveReviewStatus("rejected", active, [entry]));
    }
}
