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
    [Fact]
    public async Task Stage38_ActiveParentManagesOnlyOwnedSeats_AndLegacyRecoveryPreservesBorrowedSeat()
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions { ProjectPath = _projectDir, EditorProvider = "akio",
            DataRoot = _dataDir, CatalogPath = RepoPaths.CatalogFile });
        var profiles = new FileModelProfileStore(_dataDir);
        var profile = profiles.SaveProfile(new ModelProfileSaveRequest { DisplayName = "Seats", ProviderKind = ModelProviderKind.OpenAiCompatible,
            BaseUrl = "https://mock.local/v1", ModelId = "seat-worker", ApiKey = "mock" });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = deadline.Token;
        var releaseParents = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            if (body.Contains("HOLD_PARENT")) await releaseParents.Task.WaitAsync(ct);
            if (body.Contains("HOLD_WORKER")) await Task.Delay(Timeout.Infinite, ct);
            return InspectionCompletion("done");
        });
        var service = new AgentWorkbenchService(profiles, runtime.Catalog, runtime.Gateway, sessionStore: new AgentSessionStore(), httpMessageHandler: handler);
        string parent, other, borrowed, worker, cloned, workspace, borrowedJournal, aliasA, aliasB;
        using (var gateway = CreateTestGateway(runtime, profiles, service))
        {
            await gateway.StartAsync();
            using var http = new HttpClient { BaseAddress = gateway.BaseUri };
            http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);
            workspace = await CreateWorkspaceAsync(http);
            var model = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId);
            parent = await CreateGroupSeatAsync(http, workspace, "parent", model);
            other = await CreateGroupSeatAsync(http, workspace, "other", model);
            borrowed = await CreateGroupSeatAsync(http, workspace, "子智能体 (worker-test)", model);
            async Task<string> Start(string id)
            {
                using var response = await http.PostAsJsonAsync($"/api/v1/seats/{id}/messages", new { clientRequestId = "hold", prompt = "HOLD_PARENT" }, token);
                response.EnsureSuccessStatusCode();
                return (await response.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("receipt").GetProperty("turnId").GetString()!;
            }
            var turn = await Start(parent);
            var otherTurn = await Start(other);
            var request = new DirectLlmAgentRunner.SubagentToolRequest("subagent__dispatch", "", "HOLD_WORKER", null, null, null, true, null, null, null,
                FreshContext: true, RequestId: "owned");
            async Task<JsonElement> Call(DirectLlmAgentRunner.SubagentToolRequest r, bool foreign = false) =>
                JsonSerializer.Deserialize<JsonElement>(await gateway.HandleSubagentToolFromTurnAsync(foreign ? other : parent, r, token, workspace, foreign ? otherTurn : turn));
            var dispatched = await Call(request);
            worker = dispatched.GetProperty("seatId").GetString()!;
            var dispatchId = dispatched.GetProperty("dispatchId").GetString()!;
            var collapse = request with { ToolName = "subagent__collapse_seat", SeatId = worker };
            var list = request with { ToolName = "subagent__list_seats" };
            Assert.Empty((await Call(list, true)).GetProperty("seats").EnumerateArray());
            Assert.Equal(worker, Assert.Single((await Call(list)).GetProperty("seats").EnumerateArray()).GetProperty("seatId").GetString());
            await Assert.ThrowsAnyAsync<Exception>(() => gateway.HandleSubagentToolFromTurnAsync(parent, list, token, workspace, otherTurn));
            await Assert.ThrowsAnyAsync<Exception>(() => Call(collapse));
            Assert.Equal("failed", (await Call(request with { SeatId = worker }, true)).GetProperty("status").GetString());
            var cancel = request with { ToolName = "subagent__cancel", DispatchId = dispatchId };
            Assert.Equal("not_found", (await Call(cancel, true)).GetProperty("status").GetString());
            Assert.Equal("cancelled", (await Call(cancel)).GetProperty("status").GetString());
            Assert.True((await Call(collapse)).GetProperty("collapsed").GetBoolean());
            await Assert.ThrowsAnyAsync<Exception>(() => Call(collapse, true));
            Assert.Equal("cancelled", (await Call(cancel with { ToolName = "subagent__status" })).GetProperty("status").GetString());
            var explicitSeat = request with { SeatId = borrowed, Prompt = "complete", Async = false, RequestId = "borrowed", FreshContext = false };
            Assert.Equal("failed", (await Call(explicitSeat)).GetProperty("status").GetString());
            await Assert.ThrowsAnyAsync<Exception>(() => Call(collapse with { SeatId = borrowed }));
            using (DirectLlmAgentRunner.BeginSubagentBridgeScope((r, ct) => gateway.HandleSubagentToolFromTurnAsync(parent, r, ct, workspace, turn)))
            {
                var receipt = await DirectLlmAgentRunner.ExecuteScopedSubagentToolAsync("subagent__dispatch",
                    JsonSerializer.Serialize(new { seatId = borrowed, prompt = "complete", requestId = "clone" }), "clone-call", token);
                Assert.False(receipt.IsError);
                cloned = JsonSerializer.Deserialize<JsonElement>(receipt.ResultJson).GetProperty("seatId").GetString()!;
            }
            Assert.NotEqual(borrowed, cloned);
            var sol = explicitSeat with { SeatId = "Sol", FreshContext = true, RequestId = "sol" };
            var first = await Call(sol);
            aliasA = first.GetProperty("seatId").GetString()!;
            aliasB = (await Call(sol, true)).GetProperty("seatId").GetString()!;
            Assert.NotEqual(aliasA, aliasB);
            var live = new WorkbenchWorkspaceStore(_storageDir);
            Assert.Equal(live.FindSeat(other)!.GroupId, live.FindSeat(aliasB)!.GroupId);
            Assert.Equal(other, live.FindSeat(aliasB)!.OwnerSeatId);
            Assert.Equal("failed", (await Call(sol with { RequestId = "invalid-id", SeatId = "ses-missing" })).GetProperty("status").GetString());
            var resume = explicitSeat with { TaskId = first.GetProperty("taskId").GetString(), SeatId = aliasA };
            Assert.Equal(aliasA, (await Call(resume)).GetProperty("seatId").GetString());
            Assert.Equal("not_found", (await Call(resume with { SeatId = borrowed })).GetProperty("status").GetString());
            Assert.Equal("not_found", (await Call(resume, true)).GetProperty("status").GetString());
            borrowedJournal = first.GetProperty("dispatchId").GetString()!;
            releaseParents.SetResult();
            await WaitForSeatTurnCompletionAsync(http, parent);
            await WaitForSeatTurnCompletionAsync(http, other);
        }

        // Simulate pre-1.9 topology. The borrowed and cloned executions share a title and template.
        var path = Path.Combine(_storageDir, "topology.json");
        var topology = JsonNode.Parse(await File.ReadAllTextAsync(path, token))!;
        foreach (var seat in topology["seats"]!.AsArray()) seat!.AsObject().Remove("ownerSeatId");
        var borrowedSeat = topology["seats"]!.AsArray().Single(s => (string?)s!["id"] == borrowed)!;
        // A legacy user seat also refers to this worker's external session; neither seat can claim exclusive ownership.
        borrowedSeat["externalSessionId"] = aliasB;
        var journalDirectory = Path.Combine(_storageDir, "subagent-dispatches");
        var journal = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(journalDirectory, borrowedJournal + ".json"), token))!;
        journal["record"]!["dispatchId"] = "disp-legacy-other-parent";
        journal["record"]!["callerSeatId"] = other;
        journal["record"]!["fingerprint"] = "unverified-legacy-reuse";
        await File.WriteAllTextAsync(Path.Combine(journalDirectory, "disp-legacy-other-parent.json"), journal.ToJsonString(), token);
        await File.WriteAllTextAsync(path, topology.ToJsonString(), token);
        using var recovered = CreateTestGateway(runtime, profiles, service);
        await recovered.StartAsync();
        using var client = new HttpClient { BaseAddress = recovered.BaseUri };
        client.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, recovered.SessionToken);
        var roster = await client.GetFromJsonAsync<JsonElement>($"/api/v1/seats/{parent}/owned-seats", token);
        var seats = roster.GetProperty("seats").EnumerateArray().ToDictionary(s => s.GetProperty("seatId").GetString()!);
        Assert.Equal(2, seats.Count);
        Assert.True(seats[worker].GetProperty("collapsed").GetBoolean());
        Assert.False(seats[cloned].GetProperty("collapsed").GetBoolean());
        var store = new WorkbenchWorkspaceStore(_storageDir);
        Assert.Null(store.FindSeat(borrowed)!.OwnerSeatId);
        Assert.False(store.FindSeat(borrowed)!.Archived);
        Assert.Equal(parent, store.FindSeat(worker)!.OwnerSeatId);
        async Task<JsonElement[]> Search(string text, string? active)
        {
            var uri = "/api/v1/search?q=" + Uri.EscapeDataString(text) + (active is null ? "" : "&activeSeatId=" + Uri.EscapeDataString(active));
            var response = await client.GetFromJsonAsync<JsonElement>(uri, token);
            return response.GetProperty("results").EnumerateArray().ToArray();
        }
        var workerTitle = store.FindSeat(worker)!.Title;
        var secondDirectory = Directory.CreateDirectory(Path.Combine(_projectDir, "second-workspace"));
        using var workspaceResponse = await client.PostAsJsonAsync("/api/v1/workspaces", new { rootPath = secondDirectory.FullName, name = "Other workspace" }, token);
        workspaceResponse.EnsureSuccessStatusCode();
        var secondWorkspace = (await workspaceResponse.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("id").GetString()!;
        var foreignParent = await CreateGroupSeatAsync(client, secondWorkspace, "foreign parent", store.FindSeat(parent)!.Model);
        foreach (var query in new[] { workerTitle, "HOLD_WORKER" })
        {
            Assert.Contains(await Search(query, parent), hit => hit.GetProperty("seatId").GetString() == worker);
            foreach (var active in new string?[] { null, other, foreignParent, worker, "unknown-seat" })
                Assert.DoesNotContain(await Search(query, active), hit => hit.GetProperty("seatId").GetString() == worker);
        }
        Assert.Contains(await Search(store.FindSeat(borrowed)!.Title, null), hit => hit.GetProperty("seatId").GetString() == borrowed);
        Assert.Null(store.FindSeat(aliasA)!.OwnerSeatId);
        Assert.Null(store.FindSeat(aliasB)!.OwnerSeatId);
        Assert.Equal(3, recovered.ListSubagentAttempts(workspace, parent).Length);
    }
}
