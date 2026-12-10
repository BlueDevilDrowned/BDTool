using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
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
    public async Task Stage33_InspectionHttpAndSocket_ConstraintStopsOriginalWorkerAndSurvivesRestart()
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions { ProjectPath = _projectDir, DataRoot = _dataDir,
            EditorProvider = "akio", CatalogPath = RepoPaths.CatalogFile });
        var profiles = new FileModelProfileStore(_dataDir);
        var profile = profiles.SaveProfile(new ModelProfileSaveRequest { DisplayName = "Inspection", ModelId = "selected-model",
            BaseUrl = "https://mock.local/v1", ProviderKind = ModelProviderKind.OpenAiCompatible, ApiKey = "mock" });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var parentCalls = 0;
        string? expectedMarker = null;
        var service = new AgentWorkbenchService(profiles, runtime.Catalog, runtime.Gateway, sessionStore: new AgentSessionStore(),
            httpMessageHandler: new StubHttpMessageHandler(async (requestMessage, token) =>
            {
                var workerInput = await requestMessage.Content!.ReadAsStringAsync(token);
                using var payload = JsonDocument.Parse(workerInput);
                var content = payload.RootElement.GetProperty("messages").EnumerateArray()
                    .Last(m => m.GetProperty("role").GetString() == "user").GetProperty("content");
                var prompt = content.ValueKind == JsonValueKind.String ? content.GetString()! : string.Join("\n", content.EnumerateArray()
                    .Where(p => p.TryGetProperty("text", out _)).Select(p => p.GetProperty("text").GetString()));
                if (prompt.Contains("已登记的子任务等待结束", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref parentCalls);
                    // Even an exact marker from the parent must not acknowledge the worker's constraint.
                    return InspectionCompletion(expectedMarker!);
                }
                var call = Interlocked.Increment(ref calls);
                if (call > 1)
                {
                    Assert.Contains(call == 2 ? expectedMarker! : "inspect missing guid", prompt);
                    return InspectionCompletion(call == 2 ? expectedMarker! : "verified");
                }
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
                return SseResponse("data: [DONE]\n\n");
            }));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        string detail, taskId, attemptId, caller;
        var token = timeout.Token;
        using (var gateway = CreateTestGateway(runtime, profiles, service))
        {
            await gateway.StartAsync();
            using var http = new HttpClient { BaseAddress = gateway.BaseUri };
            http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);
            caller = await CreateGroupSeatAsync(http, await CreateWorkspaceAsync(http), "parent", WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId));
            Directory.CreateDirectory(Path.Combine(_projectDir, "Assets"));
            File.WriteAllText(Path.Combine(_projectDir, "Assets", "input.txt"), "guid fixture");
            const string cardJson = """{"goal":"verify guid","background":"asset audit","readScope":"Assets/input.txt","writeScope":"none","acceptanceCriteria":"unique","stopConditions":"missing","suggestedModel":"candidate"}""";
            var request = new DirectLlmAgentRunner.SubagentToolRequest("subagent__dispatch", "", "inspect", null, null, null, true,
                null, null, null, RequestId: "inspection-worker", TaskCardJson: cardJson);
            var dispatch = JsonSerializer.Deserialize<JsonElement>(await gateway.HandleSubagentToolFromTurnAsync(caller, request, token));
            Assert.Equal("running", dispatch.GetProperty("status").GetString());
            await entered.Task.WaitAsync(token);
            var listUrl = $"/api/v1/seats/{caller}/subagents";
            var list = await http.GetFromJsonAsync<JsonElement>(listUrl, token);
            var card = Assert.Single(list.GetProperty("cards").EnumerateArray(), c => c.GetProperty("source").GetString() == "dispatch");
            var store = ((BDTool.Orchestration.Plugins.IPluginHostContext)gateway).WorkspaceStore;
            var otherParent = store.SaveSeat(store.FindSeat(caller)! with { Id = "another-parent", ExternalSessionId = "another-session" });
            var foreignList = $"/api/v1/seats/{otherParent.Id}/subagents";
            Assert.Empty((await http.GetFromJsonAsync<JsonElement>(foreignList, token)).GetProperty("cards").EnumerateArray());
            var worker = card.GetProperty("seatId").GetString()!;
            var inbox = $"/api/v1/seats/{worker}/inbox";
            var before = await http.GetStringAsync(inbox, token);
            foreach (var key in new[] { card.GetProperty("id").GetString(), worker, "formation:" + worker })
            {
                Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"{foreignList}/{key}", token)).StatusCode);
                var refused = await http.PostAsJsonAsync($"{foreignList}/{key}/messages", new {
                    clientRequestId = "foreign-queue", prompt = "unauthorized follow-up", enqueueWhenBusy = true }, token);
                Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
            }
            Assert.Equal(before, await http.GetStringAsync(inbox, token));
            detail = listUrl + "/" + card.GetProperty("id").GetString();
            taskId = dispatch.GetProperty("taskId").GetString()!;
            attemptId = dispatch.GetProperty("attemptId").GetString()!;
            expectedMarker = $"[constraint-ack:{dispatch.GetProperty("dispatchId").GetString()}:1]";
            Assert.Equal("verify guid", card.GetProperty("taskCard").GetProperty("objective").GetString());
            Assert.Equal("Assets/input.txt", card.GetProperty("taskCard").GetProperty("readScope")[0].GetString());
            Assert.False(card.TryGetProperty("actualModel", out _));
            Assert.False(card.TryGetProperty("costUsd", out _));
            using var socket = new ClientWebSocket();
            await socket.ConnectAsync(new UriBuilder(gateway.BaseUri) { Scheme = "ws", Path = "/ws/v1", Query = "token=" + gateway.SessionToken }.Uri, token);
            await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "subscribe", seatId = caller }).AsMemory(), WebSocketMessageType.Text, true, token);
            Assert.Equal("seat.snapshot", (await ReadInspectionFrame(socket, token)).GetProperty("type").GetString());
            (await http.PostAsJsonAsync(detail + "/messages", new { taskId, attemptId, action = "progress", progressNow = "mapped",
                evidenceRefs = new[] { "evidence:a" }, checkpointRef = "cp-1" }, token)).EnsureSuccessStatusCode();
            var update = (await ReadInspectionFrame(socket, token)).GetProperty("event");
            Assert.Equal("dispatch.updated", update.GetProperty("eventType").GetString());
            Assert.Equal(card.GetProperty("id").GetString(), update.GetProperty("payload").GetProperty("cardId").GetString());
            (await http.PostAsJsonAsync(detail + "/messages", new { taskId, attemptId, action = "notificationPreference", notificationPreference = "blockedOnly" }, token)).EnsureSuccessStatusCode();
            Assert.Equal("dispatch.updated", (await ReadInspectionFrame(socket, token)).GetProperty("event").GetProperty("eventType").GetString());
            var blocked = new { taskId, attemptId, action = "progress", progressNow = "waiting", blockerReason = "missing input" };
            for (var retry = 0; retry < 2; retry++)
            {
                (await http.PostAsJsonAsync(detail + "/messages", blocked, token)).EnsureSuccessStatusCode();
                JsonElement frame;
                JsonElement updateEvent;
                do
                {
                    frame = await ReadInspectionFrame(socket, token);
                } while (!frame.TryGetProperty("event", out updateEvent) ||
                         updateEvent.GetProperty("eventType").GetString() != "dispatch.updated" ||
                         updateEvent.GetProperty("payload").GetProperty("attemptId").GetString() != attemptId);
                var payload = updateEvent.GetProperty("payload");
                Assert.Equal(retry == 0, payload.TryGetProperty("notificationId", out _));
            }
            var constraint = new { taskId, attemptId, action = "constraint", baseVersion = "0", prompt = "pause before writes" };
            (await http.PostAsJsonAsync(detail + "/messages", constraint, token)).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.Conflict, (await http.PostAsJsonAsync(detail + "/messages", constraint, token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await http.PostAsJsonAsync(detail + "/messages", new { taskId, attemptId, action = "constraintReceipt", constraintVersion = "1", receipt = "acknowledged" }, token)).StatusCode);
            while ((await http.GetFromJsonAsync<JsonElement>(detail, token)).GetProperty("card").GetProperty("executionStatus").GetString() != "cancelled")
                await Task.Delay(25, token);
        }
        using var restored = CreateTestGateway(runtime, profiles, service);
        await restored.StartAsync();
        using var reader = new HttpClient { BaseAddress = restored.BaseUri };
        reader.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, restored.SessionToken);
        var view = await reader.GetFromJsonAsync<JsonElement>(detail, token);
        var saved = view.GetProperty("card");
        Assert.Equal("pending", saved.GetProperty("constraintReceipt").GetString());
        Assert.Equal("1", saved.GetProperty("constraintVersion").GetString());
        Assert.Equal("pause before writes", saved.GetProperty("latestConstraint").GetString());
        Assert.Equal("blockedOnly", saved.GetProperty("notificationPreference").GetString());
        Assert.Equal("cp-1", saved.GetProperty("checkpointRef").GetString());
        Assert.Equal("evidence:a", saved.GetProperty("evidenceRefs")[0].GetString());
        Assert.All(view.GetProperty("items").EnumerateArray(), i => Assert.Equal(saved.GetProperty("turnId").GetString(), i.GetProperty("turnId").GetString()));
        Assert.Equal(HttpStatusCode.Conflict, (await reader.PostAsJsonAsync(detail + "/messages", new { taskId, attemptId, action = "progress", progressNow = "stale" }, token)).StatusCode);
        Assert.Equal(1, calls);
        var resume = new { taskId, attemptId, action = "resume" };
        using var resumed = await reader.PostAsJsonAsync(detail + "/messages", resume, token);
        resumed.EnsureSuccessStatusCode();
        var continuation = await resumed.Content.ReadFromJsonAsync<JsonElement>(token);
        var continuedId = continuation.GetProperty("attemptId").GetString();
        Assert.Equal(taskId, continuation.GetProperty("taskId").GetString());
        Assert.NotEqual(attemptId, continuedId);
        var continuedUrl = $"/api/v1/seats/{caller}/subagents/dispatch:" + continuation.GetProperty("dispatchId").GetString();
        await WaitForSeatTurnCompletionAsync(reader, continuation.GetProperty("seatId").GetString()!);
        while ((await reader.GetFromJsonAsync<JsonElement>(continuedUrl, token)).GetProperty("card").GetProperty("executionStatus").GetString() != "completed")
            await Task.Delay(25, token);
        var original = (await reader.GetFromJsonAsync<JsonElement>(detail, token)).GetProperty("card");
        var continuedCard = (await reader.GetFromJsonAsync<JsonElement>(continuedUrl, token)).GetProperty("card");
        Assert.Equal("actual-backend", continuedCard.GetProperty("actualModel").GetString());
        Assert.Equal("acknowledged", original.GetProperty("constraintReceipt").GetString());
        Assert.Equal(continuedId, original.GetProperty("nextAttemptId").GetString());
        Assert.False(original.GetProperty("canResume").GetBoolean());
        Assert.Contains(continuedId!, original.GetProperty("nextAction").GetString());
        Assert.False(original.TryGetProperty("nextResponsibleSeatId", out _));
        var evidenceUrl = continuedUrl + "/messages";
        var sha = Convert.ToHexStringLower(SHA256.HashData("guid fixture"u8));
        object Evidence(string requestId, string decision = "verified") => new
        {
            action = "reviewEvidence", taskId, attemptId = continuedId, requestId, method = "read fixture", decision, conclusion = "passed",
            measuredValues = new[] { "text=guid fixture" }, files = new[] { new { path = "Assets/input.txt", sha256 = sha } }
        };
        var recorded = await reader.PostAsJsonAsync(evidenceUrl, Evidence("before-return"), token);
        recorded.EnsureSuccessStatusCode();
        var recordedEntry = (await recorded.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("reviewEvidence");
        async Task AssertEvidenceClosed(string newRequest)
        {
            Assert.Equal(HttpStatusCode.Conflict, (await reader.PostAsJsonAsync(evidenceUrl, Evidence(newRequest), token)).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await reader.PostAsJsonAsync(evidenceUrl, Evidence("before-return", "different"), token)).StatusCode);
            var replay = await reader.PostAsJsonAsync(evidenceUrl, Evidence("before-return"), token);
            replay.EnsureSuccessStatusCode();
            var replayReceipt = await replay.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.Equal(recordedEntry.GetRawText(), replayReceipt.GetProperty("reviewEvidence").GetRawText());
            var card = (await reader.GetFromJsonAsync<JsonElement>(continuedUrl, token)).GetProperty("card");
            Assert.Equal(card.GetProperty("nextAction").GetString(), replayReceipt.GetProperty("nextAction").GetString());
            Assert.Single(card.GetProperty("reviewEvidence").EnumerateArray());
        }
        var gaps = new { taskId, attemptId = continuedId, action = "return", missingItems = new[] { "inspect missing guid" } };
        for (var i = 0; i < 2; i++)
        {
            using var response = await reader.PostAsJsonAsync(continuedUrl + "/messages", gaps, token);
            response.EnsureSuccessStatusCode();
            var returned = await response.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.Equal(caller, returned.GetProperty("nextResponsibleSeatId").GetString());
            Assert.Contains("resume", returned.GetProperty("nextAction").GetString());
            Assert.True(returned.GetProperty("canResume").GetBoolean());
        }
        await AssertEvidenceClosed("after-return");
        Assert.True((await reader.GetFromJsonAsync<JsonElement>(continuedUrl, token)).GetProperty("card").GetProperty("canResume").GetBoolean());
        var rework = new { taskId, attemptId = continuedId, action = "resume" };
        var attempts = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            using var response = await reader.PostAsJsonAsync(continuedUrl + "/messages", rework, token);
            response.EnsureSuccessStatusCode();
            var receipt = await response.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.Equal(taskId, receipt.GetProperty("taskId").GetString());
            Assert.NotEqual(continuedId, receipt.GetProperty("attemptId").GetString());
            attempts.Add(receipt.GetProperty("attemptId").GetString()!);
        }
        Assert.Single(attempts.Distinct());
        await AssertEvidenceClosed("after-resume");
        await WaitForSeatTurnCompletionAsync(reader, continuation.GetProperty("seatId").GetString()!);
        Assert.Equal(3, calls);
        Assert.Equal(1, parentCalls);
    }

    private static HttpResponseMessage InspectionCompletion(string text)
    {
        var response = JsonSerializer.Serialize(new { model = "actual-backend", choices = new[] { new { delta = new { content = text } } } });
        return SseResponse("data: " + response + "\n\ndata: [DONE]\n\n");
    }

    private static async Task<JsonElement> ReadInspectionFrame(ClientWebSocket socket, CancellationToken token)
    {
        using var message = new MemoryStream();
        var buffer = new byte[4096];
        ValueWebSocketReceiveResult part;
        do
        {
            part = await socket.ReceiveAsync(buffer.AsMemory(), token);
            Assert.Equal(WebSocketMessageType.Text, part.MessageType);
            message.Write(buffer, 0, part.Count);
        } while (!part.EndOfMessage);
        return JsonSerializer.Deserialize<JsonElement>(message.ToArray());
    }
}
