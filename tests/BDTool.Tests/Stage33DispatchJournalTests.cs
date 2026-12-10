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
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Stage33_ConcurrentRetryAndInterruptedJournal_DoNotReplayWorker(bool loseTerminalReceipt, bool longRunning)
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir, EditorProvider = "akio", DataRoot = _dataDir, CatalogPath = RepoPaths.CatalogFile
        });
        var profiles = new FileModelProfileStore(_dataDir);
        var profile = profiles.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Journal", ProviderKind = ModelProviderKind.OpenAiCompatible,
            BaseUrl = "https://mock.local/v1", ModelId = "journal-worker", ApiKey = "mock"
        });
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerCalls = 0;
        var parentCalls = 0;
        var marker = Path.Combine(_projectDir, "marker.txt");
        var handler = new StubHttpMessageHandler(async (request, token) =>
        {
            var body = await request.Content!.ReadAsStringAsync(token);
            if (body.Contains("UNIQUE_MARKER_TASK", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref workerCalls);
                await File.AppendAllTextAsync(marker, "X", token);
                await release.Task.WaitAsync(token);
            }
            else
            {
                Interlocked.Increment(ref parentCalls);
                notified.TrySetResult();
            }
            return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"done\"}}]}\n\ndata: [DONE]\n\n");
        });
        var service = new AgentWorkbenchService(profiles, runtime.Catalog, runtime.Gateway,
            sessionStore: new AgentSessionStore(), httpMessageHandler: handler);
        var dispatch = new DirectLlmAgentRunner.SubagentToolRequest("subagent__dispatch", "", "UNIQUE_MARKER_TASK", null,
            null, null, true, null, null, null, RequestId: "original");
        string caller, id, target;
        using (var gateway = CreateTestGateway(runtime, profiles, service))
        {
            await gateway.StartAsync();
            using var http = new HttpClient { BaseAddress = gateway.BaseUri };
            http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);
            var ws = await CreateWorkspaceAsync(http);
            caller = await CreateGroupSeatAsync(http, ws, "parent", WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId));
            var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ =>
                Task.Run(() => gateway.HandleSubagentToolFromTurnAsync(caller, dispatch, default))));
            id = Assert.Single(results.Select(s => JsonNode.Parse(s)!["dispatchId"]!.GetValue<string>()).Distinct());
            var attempt = Assert.Single(gateway.ListSubagentAttempts(ws));
            target = attempt.GetProperty("seatId").GetString()!;
            var wait = dispatch with { ToolName = "subagent__wait", DispatchId = id, NotifyOnCompletion = true };
            await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => gateway.HandleSubagentToolFromTurnAsync(caller, wait, default))));
            async Task<WorkbenchBackgroundWaitDto[]> ReadWaits(string seatId) =>
                (await http.GetFromJsonAsync<WorkbenchSeatSubagentsResponseDto>($"/api/v1/seats/{seatId}/subagents", WorkbenchJson.Options, CancellationToken.None))!.BackgroundWaits!;
            var pendingWake = Assert.Single(await ReadWaits(caller));
            Assert.Equal("waiting", pendingWake.State);
            Assert.Equal(id, Assert.Single(pendingWake.DispatchIds));
            Assert.Empty(await ReadWaits(target));
            if (longRunning)
            {
                var timeout = await gateway.HandleSubagentToolFromTurnAsync(caller, wait with { NotifyOnCompletion = false, TimeoutSeconds = 1 }, default);
                Assert.Equal("timeout", JsonNode.Parse(timeout)!["status"]!.GetValue<string>());
                await Task.Delay(TimeSpan.FromSeconds(181));
                var status = await gateway.HandleSubagentToolFromTurnAsync(caller, wait with { ToolName = "subagent__status" }, default);
                Assert.Equal("running", JsonNode.Parse(status)!["status"]!.GetValue<string>());
                var cancelled = await gateway.HandleSubagentToolFromTurnAsync(caller, wait with { ToolName = "subagent__cancel" }, default);
                Assert.Equal("cancelled", JsonNode.Parse(cancelled)!["status"]!.GetValue<string>());
            }
            release.TrySetResult();
            await notified.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await WaitForSeatTurnCompletionAsync(http, caller);
            var delivered = Assert.Single(await ReadWaits(caller));
            Assert.Equal(pendingWake.WaitId, delivered.WaitId);
            Assert.Equal("completed", delivered.ParentReceiptState);
        }

        // Crash window: worker side effect and terminal receipt exist, but its journal update did not land.
        var file = Path.Combine(_storageDir, "subagent-dispatches", id + ".json");
        var journal = JsonNode.Parse(await File.ReadAllTextAsync(file))!.AsObject();
        journal["state"] = "running";
        await File.WriteAllTextAsync(file, journal.ToJsonString());
        if (loseTerminalReceipt)
        {
            var store = new WorkbenchWorkspaceStore(_storageDir);
            var receipt = store.FindReceipt(target, id)!;
            store.SaveReceipt(receipt with { State = "accepted" });
        }
        using var restarted = CreateTestGateway(runtime, profiles, service);
        await restarted.StartAsync();
        var recovered = JsonNode.Parse(await restarted.HandleSubagentToolFromTurnAsync(caller, dispatch, default))!;
        Assert.Equal(id, recovered["dispatchId"]!.GetValue<string>());
        Assert.Equal(loseTerminalReceipt ? "unknown" : longRunning ? "cancelled" : "completed", recovered["status"]!.GetValue<string>());
        Assert.Equal("X", await File.ReadAllTextAsync(marker));
        Assert.Equal(1, workerCalls);
        Assert.Equal(1, parentCalls);
        if (!longRunning && !loseTerminalReceipt)
        {
            restarted.Dispose();
            await File.WriteAllTextAsync(file, "{\"record\":");
            using var quarantined = CreateTestGateway(runtime, profiles, service);
            await quarantined.StartAsync();
            var retry = JsonNode.Parse(await quarantined.HandleSubagentToolFromTurnAsync(caller, dispatch, default))!;
            Assert.Equal("unknown", retry["status"]!.GetValue<string>());
            Assert.Equal("{\"record\":", await File.ReadAllTextAsync(file));
            Assert.Equal(1, workerCalls);
        }
    }

    [Fact]
    public async Task Stage33_ShutdownDuringWorkerWrite_RecoversUnknownWithoutDispatchReplay()
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir, EditorProvider = "akio", DataRoot = _dataDir, CatalogPath = RepoPaths.CatalogFile
        });
        var profiles = new FileModelProfileStore(_dataDir);
        var profile = profiles.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Shutdown", ProviderKind = ModelProviderKind.OpenAiCompatible,
            BaseUrl = "https://mock.local/v1", ModelId = "shutdown-worker", ApiKey = "mock"
        });
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var marker = Path.Combine(_projectDir, "shutdown-marker.txt");
        var handler = new StubHttpMessageHandler(async (_, token) =>
        {
            await File.AppendAllTextAsync(marker, "X", token);
            written.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException();
        });
        var service = new AgentWorkbenchService(profiles, runtime.Catalog, runtime.Gateway,
            sessionStore: new AgentSessionStore(), httpMessageHandler: handler);
        var request = new DirectLlmAgentRunner.SubagentToolRequest("subagent__dispatch", "", "mark once", null, null,
            null, true, null, null, null, RequestId: "resume-after-shutdown");
        string caller, task;
        using (var gateway = CreateTestGateway(runtime, profiles, service))
        {
            await gateway.StartAsync();
            using var http = new HttpClient { BaseAddress = gateway.BaseUri };
            http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);
            var ws = await CreateWorkspaceAsync(http);
            caller = await CreateGroupSeatAsync(http, ws, "parent", WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId));
            var template = await CreateGroupSeatAsync(http, ws, "explicit target", WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId));
            request = request with { SeatId = template, FreshContext = true };
            var receipt = JsonNode.Parse(await gateway.HandleSubagentToolFromTurnAsync(caller, request, default))!;
            task = receipt["taskId"]!.GetValue<string>();
            Assert.NotEqual(template, receipt["seatId"]!.GetValue<string>());
            var status = JsonNode.Parse(await gateway.HandleSubagentToolFromTurnAsync(caller, request with
                { ToolName = "subagent__status", DispatchId = receipt["dispatchId"]!.GetValue<string>() }, default))!;
            Assert.Null(status["actualModel"]);
            Assert.NotNull(status["selectedModel"]);
            await written.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        using var reopened = CreateTestGateway(runtime, profiles, service);
        await reopened.StartAsync();
        var restored = JsonNode.Parse(await reopened.HandleSubagentToolFromTurnAsync(caller, request, default))!;
        Assert.Equal("unknown", restored["status"]!.GetValue<string>());
        Assert.Equal(task, restored["taskId"]!.GetValue<string>());
        Assert.Equal("X", await File.ReadAllTextAsync(marker));
    }
}
