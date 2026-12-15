using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Composition;
using BDTool.Contracts.Workbench;
using BDTool.Core.Workbench;
using BDTool.Orchestration.Workbench;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class Stage43SteeringAndResumeTests : IDisposable
{
    private readonly string _projectDir;
    private readonly string _dataDir;
    private readonly string _storageDir;

    public Stage43SteeringAndResumeTests()
    {
        var root = Path.Combine(Path.GetTempPath(), "bdtool-stage43-tests", Guid.NewGuid().ToString("n"));
        _projectDir = Path.Combine(root, "project");
        _dataDir = Path.Combine(root, "data");
        _storageDir = Path.Combine(_dataDir, "workbench");
        Directory.CreateDirectory(_projectDir);
        Directory.CreateDirectory(_dataDir);
        File.WriteAllText(Path.Combine(_projectDir, "Player.cs"), "public class Player { public int Hp = 100; }");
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
    public async Task Stage43_StartTurnBroadcast_And_AuthoritativeCancel_ForceReapsWedgedProvider_AndRecoversStaleRunningState()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;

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
            DisplayName = "WedgedModel",
            ModelId = "wedged-worker",
            BaseUrl = "https://mock.local/v1",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            ApiKey = "mock",
            EnabledModels = ["wedged-worker"],
            SetActive = true
        });

        var releaseWedged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wedgedStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stubWorkbench = new WedgedStubWorkbenchService(
            onRunTurnAsync: async (req, onEvent, ct) =>
            {
                if (req.Prompt.Contains("WEDGED", StringComparison.Ordinal))
                {
                    wedgedStarted.TrySetResult();
                    // Deliberately ignore ct to simulate a wedged tool/stream/provider.
                    await releaseWedged.Task.ConfigureAwait(false);
                }

                onEvent(new AgentStreamEvent
                {
                    SessionId = req.SessionId,
                    TurnId = req.TurnId ?? string.Empty,
                    Kind = AgentStreamEventKind.TextDelta,
                    Text = "Recovered reply"
                });
                return new AgentSessionRecord
                {
                    SessionId = req.SessionId,
                    ProjectPath = req.ProjectPath,
                    BackendId = AgentWorkbenchService.DirectModelBackendId,
                    Messages =
                    [
                        new AgentMessageRecord { Role = "user", Content = req.Prompt, TurnId = req.TurnId },
                        new AgentMessageRecord { Role = "assistant", Content = "Recovered reply", TurnId = req.TurnId }
                    ]
                };
            });

        using var gateway = CreateTestGateway(runtime, profiles, stubWorkbench);
        await gateway.StartAsync();
        using var http = CreateClient(gateway);

        // Verify bootstrap exposes granular SupportsSteer / SteerMode per backend.
        var bootstrap = await http.GetFromJsonAsync<JsonElement>("/api/v1/bootstrap", token);
        var targets = bootstrap.GetProperty("targets").EnumerateArray().ToList();
        foreach (var target in targets)
        {
            var instanceId = target.GetProperty("instanceId").GetString() ?? string.Empty;
            var caps = target.GetProperty("capabilities");
            if (instanceId == "direct-model")
            {
                Assert.True(caps.GetProperty("supportsSteer").GetBoolean(),
                    $"Expected supportsSteer=true for {instanceId}");
                Assert.Equal("native", caps.GetProperty("steerMode").GetString());
            }
            else if (instanceId is "opencode" or "codex-cli" or "claude-cli")
            {
                Assert.False(caps.GetProperty("supportsSteer").GetBoolean(),
                    $"Expected supportsSteer=false for {instanceId}");
                Assert.Equal("interrupt", caps.GetProperty("steerMode").GetString());
            }
        }

        var wsId = await CreateWorkspaceAsync(http, token);
        var modelKey = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId);
        var seatId = await CreateGroupSeatAsync(http, wsId, "CancelSeat", modelKey, token);

        // Connect WebSocket and subscribe to seatId before starting turn to verify initial seat.updated broadcast.
        using var ws = new ClientWebSocket();
        var wsUri = new UriBuilder(gateway.BaseUri) { Scheme = "ws", Path = "/ws/v1", Query = "token=" + gateway.SessionToken }.Uri;
        await ws.ConnectAsync(wsUri, token);
        var subPayload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type = "subscribe", seatId }));
        await ws.SendAsync(subPayload, WebSocketMessageType.Text, true, token);
        // Drain initial seat.snapshot frame so subscription is active before starting the turn.
        var snapshotBuf = new byte[32768];
        var snapshotRes = await ws.ReceiveAsync(snapshotBuf, token);
        Assert.True(snapshotRes.Count > 0);

        var observedEvents = new ConcurrentQueue<JsonElement>();
        using var wsReadCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var wsReadTask = Task.Run(async () =>
        {
            var buf = new byte[32768];
            try
            {
                while (!wsReadCts.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    using var ms = new MemoryStream();
                    WebSocketReceiveResult res;
                    do
                    {
                        res = await ws.ReceiveAsync(buf, wsReadCts.Token).ConfigureAwait(false);
                        if (res.MessageType == WebSocketMessageType.Close) return;
                        ms.Write(buf, 0, res.Count);
                    } while (!res.EndOfMessage);

                    var text = Encoding.UTF8.GetString(ms.ToArray());
                    using var doc = JsonDocument.Parse(text);
                    observedEvents.Enqueue(doc.RootElement.Clone());
                }
            }
            catch
            {
            }
        }, CancellationToken.None);

        // Start wedged turn
        using var startResp = await http.PostAsJsonAsync($"/api/v1/seats/{seatId}/messages", new
        {
            clientRequestId = "req-wedged-1",
            prompt = "WEDGED task"
        }, token);
        Assert.Equal(HttpStatusCode.Accepted, startResp.StatusCode);
        var startJson = await startResp.Content.ReadFromJsonAsync<JsonElement>(token);
        var startedTurnId = startJson.GetProperty("receipt").GetProperty("turnId").GetString()!;
        Assert.True(startJson.GetProperty("seat").GetProperty("running").GetBoolean());
        Assert.Equal(startedTurnId, startJson.GetProperty("seat").GetProperty("activeTurnId").GetString());

        await wedgedStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

        // Wait for initial seat.updated event over WS and assert running: true, activeTurnId == startedTurnId!
        var sawInitialRunningBroadcast = await WaitForConditionAsync(() =>
            observedEvents.Any(frame =>
                frame.TryGetProperty("event", out var ev)
                && ev.TryGetProperty("eventType", out var t) && t.GetString() == "seat.updated"
                && ev.TryGetProperty("payload", out var p)
                && p.TryGetProperty("running", out var r) && r.GetBoolean()
                && p.TryGetProperty("activeTurnId", out var at) && at.GetString() == startedTurnId),
            TimeSpan.FromSeconds(5), token);
        Assert.True(sawInitialRunningBroadcast, "Initial seat.updated broadcast must report running=true and activeTurnId=turnId.");

        // Authoritative force-cancel on wedged provider
        using var cancelResp = await http.PostAsJsonAsync($"/api/v1/seats/{seatId}/cancel", new { force = true }, token);
        Assert.Equal(HttpStatusCode.OK, cancelResp.StatusCode);
        var cancelJson = await cancelResp.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.True(cancelJson.GetProperty("cancelled").GetBoolean());
        Assert.True(cancelJson.GetProperty("forced").GetBoolean());
        Assert.False(cancelJson.GetProperty("seat").GetProperty("running").GetBoolean());
        Assert.True(!cancelJson.GetProperty("seat").TryGetProperty("activeTurnId", out var cancelActiveTurn)
            || cancelActiveTurn.ValueKind == JsonValueKind.Null);

        // Verify a new message can run cleanly immediately after force-reap!
        using var nextResp = await http.PostAsJsonAsync($"/api/v1/seats/{seatId}/messages", new
        {
            clientRequestId = "req-after-force-1",
            prompt = "Normal follow-up"
        }, token);
        Assert.Equal(HttpStatusCode.Accepted, nextResp.StatusCode);
        await WaitForSeatIdleAsync(http, seatId, token);

        // Release the wedged background task so it exits quietly and verify it does NOT corrupt seat state.
        releaseWedged.TrySetResult();
        await Task.Delay(100, token);
        var historyAfter = await http.GetFromJsonAsync<JsonElement>($"/api/v1/seats/{seatId}/history", token);
        Assert.False(historyAfter.GetProperty("seat").GetProperty("running").GetBoolean());
        Assert.Contains(historyAfter.GetProperty("items").EnumerateArray(),
            i => i.GetProperty("kind").GetString() == "assistantMessage"
                 && i.GetProperty("text").GetString() == "Recovered reply");

        wsReadCts.Cancel();
        try { await wsReadTask; } catch { }

        // Part C: Stale running state recovery (simulate crash/restart with seat.Running=true in store but no active turn)
        var staleSeatId = await CreateGroupSeatAsync(http, wsId, "StaleSeat", modelKey, token);
        var directStore = new WorkbenchWorkspaceStore(_storageDir);
        var staleSeat = directStore.FindSeat(staleSeatId)!;
        directStore.SaveSeat(staleSeat with { Running = true, ActiveTurnId = "turn-stale-99" });
        directStore.SaveReceipt(new WorkbenchCommandReceiptDto(
            "req-stale-99", staleSeatId, "turn-stale-99", "accepted", string.Empty, 1, DateTimeOffset.UtcNow));
        directStore.UpsertItem(new WorkbenchTranscriptItemDto(
            "turn-stale-99:assistant", staleSeatId, "turn-stale-99", "assistantMessage", "streaming",
            "partial stale text", null, null, 2, DateTimeOffset.UtcNow));

        // Call cancel with empty body
        using var staleCancelResp = await http.PostAsync($"/api/v1/seats/{staleSeatId}/cancel", content: null, token);
        Assert.Equal(HttpStatusCode.OK, staleCancelResp.StatusCode);
        var staleCancelJson = await staleCancelResp.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.True(staleCancelJson.GetProperty("cancelled").GetBoolean());
        Assert.False(staleCancelJson.GetProperty("forced").GetBoolean());
        Assert.False(staleCancelJson.GetProperty("seat").GetProperty("running").GetBoolean());
        Assert.True(!staleCancelJson.GetProperty("seat").TryGetProperty("activeTurnId", out var staleActiveTurn)
            || staleActiveTurn.ValueKind == JsonValueKind.Null);

        var staleHistory = await http.GetFromJsonAsync<JsonElement>($"/api/v1/seats/{staleSeatId}/history", token);
        var recoveredItem = staleHistory.GetProperty("items").EnumerateArray()
            .First(i => i.GetProperty("itemId").GetString() == "turn-stale-99:assistant");
        Assert.Equal("cancelled", recoveredItem.GetProperty("status").GetString());
        var recoveredReceipt = staleHistory.GetProperty("receipts").EnumerateArray()
            .First(r => r.GetProperty("clientRequestId").GetString() == "req-stale-99");
        Assert.Equal("cancelled", recoveredReceipt.GetProperty("state").GetString());
    }

    [Theory]
    [InlineData(ModelProviderKind.OpenAiCompatible)]
    [InlineData(ModelProviderKind.Anthropic)]
    public async Task Stage43_DirectModel_MidTurnSteer_InjectsGuidanceBetweenToolRounds_AndPersistsInSessionAndTranscript(
        ModelProviderKind providerKind)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;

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
            DisplayName = "SteerProvider",
            ModelId = "steer-model",
            BaseUrl = "https://mock.local/v1",
            ProviderKind = providerKind,
            ApiKey = "mock-key",
            EnabledModels = ["steer-model"],
            SetActive = true
        });

        var round1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRound1Finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var capturedBodies = new ConcurrentQueue<string>();
        var callCount = 0;

        var service = new AgentWorkbenchService(
            profiles,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: new AgentSessionStore(),
            httpMessageHandler: new StubHttpMessageHandler(async (req, ct) =>
            {
                var body = req.Content is not null ? await req.Content.ReadAsStringAsync(ct).ConfigureAwait(false) : string.Empty;
                capturedBodies.Enqueue(body);
                var currentCall = Interlocked.Increment(ref callCount);

                if (currentCall == 1)
                {
                    round1Started.TrySetResult();
                    await allowRound1Finish.Task.WaitAsync(ct).ConfigureAwait(false);
                    return providerKind == ModelProviderKind.OpenAiCompatible
                        ? SseResponse(
                            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_ctx_1\",\"type\":\"function\",\"function\":{\"name\":\"context__list\",\"arguments\":\"{}\"}}]}}]}\n\n" +
                            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n" +
                            "data: [DONE]\n\n")
                        : SseResponse(
                            "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"tool_use\",\"id\":\"toolu_ctx_1\",\"name\":\"context__list\",\"input\":{}}}\n\n" +
                            "event: content_block_stop\ndata: {\"type\":\"content_block_stop\",\"index\":0}\n\n" +
                            "event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"tool_use\"}}\n\n" +
                            "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");
                }

                return providerKind == ModelProviderKind.OpenAiCompatible
                    ? SseResponse(
                        "data: {\"choices\":[{\"delta\":{\"content\":\"已按中途引导优先检查 Player.cs\"}}]}\n\n" +
                        "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
                        "data: [DONE]\n\n")
                    : SseResponse(
                        "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"已按中途引导优先检查 Player.cs\"}}\n\n" +
                        "event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"}}\n\n" +
                        "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");
            }));

        using var gateway = CreateTestGateway(runtime, profiles, service);
        await gateway.StartAsync();
        using var http = CreateClient(gateway);

        var wsId = await CreateWorkspaceAsync(http, token);
        var modelKey = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId);
        var seatId = await CreateGroupSeatAsync(http, wsId, "DirectSteerSeat", modelKey, token);

        using var startResp = await http.PostAsJsonAsync($"/api/v1/seats/{seatId}/messages", new
        {
            clientRequestId = "req-direct-1",
            prompt = "先列出工程文件"
        }, token);
        Assert.Equal(HttpStatusCode.Accepted, startResp.StatusCode);
        var startJson = await startResp.Content.ReadFromJsonAsync<JsonElement>(token);
        var activeTurnId = startJson.GetProperty("receipt").GetProperty("turnId").GetString()!;

        await round1Started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

        // Wrong expectedTurnId should return 409 steer_turn_mismatch
        using var mismatchResp = await http.PostAsJsonAsync($"/api/v1/seats/{seatId}/steer", new
        {
            clientRequestId = "steer-mismatch",
            prompt = "不匹配",
            expectedTurnId = "turn-wrong"
        }, token);
        Assert.Equal(HttpStatusCode.Conflict, mismatchResp.StatusCode);
        var mismatchJson = await mismatchResp.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.Equal("steer_turn_mismatch", mismatchJson.GetProperty("code").GetString());

        // Send real mid-turn steering guidance
        using var steerResp = await http.PostAsJsonAsync($"/api/v1/seats/{seatId}/steer", new
        {
            clientRequestId = "steer-guid-1",
            prompt = "优先检查 Player.cs 的血量定义",
            expectedTurnId = activeTurnId
        }, token);
        Assert.Equal(HttpStatusCode.OK, steerResp.StatusCode);
        var steerJson = await steerResp.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.Equal("mid_turn_steer", steerJson.GetProperty("mode").GetString());
        Assert.Equal("completed", steerJson.GetProperty("receipt").GetProperty("state").GetString());

        // Release round 1 so tool executes and steering is injected before round 2
        allowRound1Finish.TrySetResult();

        await WaitForSeatIdleAsync(http, seatId, token);

        Assert.Equal(2, callCount);
        var bodies = capturedBodies.ToArray();
        Assert.Equal(2, bodies.Length);
        using (var doc = JsonDocument.Parse(bodies[1]))
        {
            var decodedText = ExtractAllMessageTexts(doc.RootElement.GetProperty("messages"));
            Assert.Contains("优先检查 Player.cs 的血量定义", decodedText, StringComparison.Ordinal);

            if (providerKind == ModelProviderKind.Anthropic)
            {
                var roles = doc.RootElement.GetProperty("messages").EnumerateArray()
                    .Select(m => m.GetProperty("role").GetString()!)
                    .ToList();
                for (var idx = 1; idx < roles.Count; idx++)
                {
                    Assert.NotEqual(roles[idx - 1], roles[idx]);
                }
            }
        }

        // Verify transcript and persisted session.Messages both contain the steering guidance,
        // and the post-steer assistant reply is a new segment item ({turnId}:assistant:1) chronologically AFTER user:steer-guid-1.
        var history = await http.GetFromJsonAsync<JsonElement>($"/api/v1/seats/{seatId}/history", token);
        var historyItems = history.GetProperty("items").EnumerateArray().ToList();
        var steerUserIdx = historyItems.FindIndex(i =>
            i.GetProperty("itemId").GetString() == "user:steer-guid-1"
            && i.GetProperty("text").GetString() == "优先检查 Player.cs 的血量定义");
        var postSteerAssistantIdx = historyItems.FindIndex(i =>
            i.GetProperty("itemId").GetString() == $"{activeTurnId}:assistant:1"
            && i.GetProperty("kind").GetString() == "assistantMessage"
            && (i.GetProperty("text").GetString() ?? "").Contains("已按中途引导优先检查 Player.cs", StringComparison.Ordinal));
        Assert.True(steerUserIdx >= 0, "Expected user:steer-guid-1 in transcript.");
        Assert.True(postSteerAssistantIdx > steerUserIdx,
            $"Expected post-steer assistant item '{activeTurnId}:assistant:1' chronologically after 'user:steer-guid-1' (steerIdx={steerUserIdx}, assistantIdx={postSteerAssistantIdx}).");

        var savedSession = new AgentSessionStore().Load(_projectDir, seatId);
        Assert.NotNull(savedSession);
        Assert.Contains(savedSession!.Messages,
            m => m.Role == "user" && m.Content.Contains("优先检查 Player.cs 的血量定义", StringComparison.Ordinal));

        // Steering an idle seat must return 409 seat_not_running
        using var idleSteerResp = await http.PostAsJsonAsync($"/api/v1/seats/{seatId}/steer", new
        {
            clientRequestId = "steer-after-idle",
            prompt = "太晚了"
        }, token);
        Assert.Equal(HttpStatusCode.Conflict, idleSteerResp.StatusCode);
        var idleSteerJson = await idleSteerResp.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.Equal("seat_not_running", idleSteerJson.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Stage43_DirectModel_MidTurnSteer_BeforeBreakWithoutTools_ContinuesToNextRound()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;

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
            DisplayName = "SteerNoTool",
            ModelId = "no-tool-model",
            BaseUrl = "https://mock.local/v1",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            ApiKey = "mock-key",
            EnabledModels = ["no-tool-model"],
            SetActive = true
        });

        var round1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRound1Finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var capturedBodies = new ConcurrentQueue<string>();
        var callCount = 0;

        var service = new AgentWorkbenchService(
            profiles,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: new AgentSessionStore(),
            httpMessageHandler: new StubHttpMessageHandler(async (req, ct) =>
            {
                var body = req.Content is not null ? await req.Content.ReadAsStringAsync(ct).ConfigureAwait(false) : string.Empty;
                capturedBodies.Enqueue(body);
                var currentCall = Interlocked.Increment(ref callCount);

                if (currentCall == 1)
                {
                    round1Started.TrySetResult();
                    await allowRound1Finish.Task.WaitAsync(ct).ConfigureAwait(false);
                    return SseResponse(
                        "data: {\"choices\":[{\"delta\":{\"content\":\"第一版回答。\"}}]}\n\n" +
                        "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
                        "data: [DONE]\n\n");
                }

                return SseResponse(
                    "data: {\"choices\":[{\"delta\":{\"content\":\"已补充英语总结。\"}}]}\n\n" +
                    "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
                    "data: [DONE]\n\n");
            }));

        using var gateway = CreateTestGateway(runtime, profiles, service);
        await gateway.StartAsync();
        using var http = CreateClient(gateway);

        var wsId = await CreateWorkspaceAsync(http, token);
        var modelKey = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId);
        var seatId = await CreateGroupSeatAsync(http, wsId, "NoToolSteerSeat", modelKey, token);

        using var startResp = await http.PostAsJsonAsync($"/api/v1/seats/{seatId}/messages", new
        {
            clientRequestId = "req-notool-1",
            prompt = "总结项目"
        }, token);
        Assert.Equal(HttpStatusCode.Accepted, startResp.StatusCode);

        await round1Started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

        using var steerResp = await http.PostAsJsonAsync($"/api/v1/seats/{seatId}/steer", new
        {
            clientRequestId = "steer-notool-1",
            prompt = "顺便补充一句英语总结"
        }, token);
        Assert.Equal(HttpStatusCode.OK, steerResp.StatusCode);

        allowRound1Finish.TrySetResult();
        await WaitForSeatIdleAsync(http, seatId, token);

        Assert.Equal(2, callCount);
        var bodies = capturedBodies.ToArray();
        using (var doc = JsonDocument.Parse(bodies[1]))
        {
            var decodedText = ExtractAllMessageTexts(doc.RootElement.GetProperty("messages"));
            Assert.Contains("第一版回答。", decodedText, StringComparison.Ordinal);
            Assert.Contains("顺便补充一句英语总结", decodedText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Stage44_DirectModel_MidTurnSteer_ClosesPreSteerAssistantAndRotatesPostSteerSegment()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;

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
            DisplayName = "SteerSegmentModel",
            ModelId = "segment-model",
            BaseUrl = "https://mock.local/v1",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            ApiKey = "mock-key",
            EnabledModels = ["segment-model"],
            SetActive = true
        });

        var releaseRound1Tail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;

        var service = new AgentWorkbenchService(
            profiles,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: new AgentSessionStore(),
            httpMessageHandler: new StubHttpMessageHandler((_, _) =>
            {
                var currentCall = Interlocked.Increment(ref callCount);
                if (currentCall == 1)
                {
                    return Task.FromResult(GatedSseResponse(
                        "data: {\"choices\":[{\"delta\":{\"content\":\"引导前的初步分析\"}}]}\n\n",
                        "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
                        "data: [DONE]\n\n",
                        releaseRound1Tail.Task));
                }

                return Task.FromResult(SseResponse(
                    "data: {\"choices\":[{\"delta\":{\"content\":\"引导后的新方向回复\"}}]}\n\n" +
                    "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
                    "data: [DONE]\n\n"));
            }));

        using var gateway = CreateTestGateway(runtime, profiles, service);
        await gateway.StartAsync();
        using var http = CreateClient(gateway);

        var wsId = await CreateWorkspaceAsync(http, token);
        var modelKey = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId);
        var seatId = await CreateGroupSeatAsync(http, wsId, "SegmentSteerSeat", modelKey, token);

        using var startResp = await http.PostAsJsonAsync($"/api/v1/seats/{seatId}/messages", new
        {
            clientRequestId = "req-seg-1",
            prompt = "先分析模块"
        }, token);
        Assert.Equal(HttpStatusCode.Accepted, startResp.StatusCode);
        var turnId = (await startResp.Content.ReadFromJsonAsync<JsonElement>(token))
            .GetProperty("receipt").GetProperty("turnId").GetString()!;

        // Wait until pre-steer assistant text is actively streaming in transcript
        var sawPreSteerStreaming = await WaitForConditionAsync(async () =>
        {
            var hist = await http.GetFromJsonAsync<JsonElement>($"/api/v1/seats/{seatId}/history", token);
            return hist.GetProperty("items").EnumerateArray().Any(i =>
                i.GetProperty("itemId").GetString() == $"{turnId}:assistant"
                && i.GetProperty("status").GetString() == "streaming"
                && (i.GetProperty("text").GetString() ?? "").Contains("引导前的初步分析", StringComparison.Ordinal));
        }, TimeSpan.FromSeconds(5), token);
        Assert.True(sawPreSteerStreaming, "Expected pre-steer streaming assistant item before steering.");

        // Inject mid-turn steering guidance
        using var steerResp = await http.PostAsJsonAsync($"/api/v1/seats/{seatId}/steer", new
        {
            clientRequestId = "steer-seg-1",
            prompt = "转向检查血量逻辑",
            expectedTurnId = turnId
        }, token);
        Assert.Equal(HttpStatusCode.OK, steerResp.StatusCode);

        // Immediately after /steer, pre-steer assistant item must be closed ("completed") above user:steer-seg-1
        var midHist = await http.GetFromJsonAsync<JsonElement>($"/api/v1/seats/{seatId}/history", token);
        var midPreAssistant = midHist.GetProperty("items").EnumerateArray()
            .First(i => i.GetProperty("itemId").GetString() == $"{turnId}:assistant");
        Assert.Equal("completed", midPreAssistant.GetProperty("status").GetString());

        releaseRound1Tail.TrySetResult();
        await WaitForSeatIdleAsync(http, seatId, token);

        var finalHist = await http.GetFromJsonAsync<JsonElement>($"/api/v1/seats/{seatId}/history", token);
        var items = finalHist.GetProperty("items").EnumerateArray().ToList();
        var preIdx = items.FindIndex(i => i.GetProperty("itemId").GetString() == $"{turnId}:assistant");
        var steerIdx = items.FindIndex(i => i.GetProperty("itemId").GetString() == "user:steer-seg-1");
        var postIdx = items.FindIndex(i => i.GetProperty("itemId").GetString() == $"{turnId}:assistant:1");

        Assert.True(preIdx >= 0 && steerIdx > preIdx && postIdx > steerIdx,
            $"Expected chronological order pre({preIdx}) < steer({steerIdx}) < post({postIdx}).");
        Assert.Equal("引导前的初步分析", items[preIdx].GetProperty("text").GetString());
        Assert.Equal("转向检查血量逻辑", items[steerIdx].GetProperty("text").GetString());
        Assert.Equal("引导后的新方向回复", items[postIdx].GetProperty("text").GetString());
    }

    [Fact]
    public async Task Stage43_OpenCode_InterruptSteer_CancelsRunningTurn_AndResumesSameExternalThreadId()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;

        var mockDir = Path.Combine(_dataDir, "mock-opencode");
        Directory.CreateDirectory(mockDir);
        var mockScript = Path.Combine(mockDir, "mock-opencode-steer.mjs");
        var mockCmd = Path.Combine(mockDir, "opencode.cmd");
        var prompt1Marker = Path.Combine(mockDir, "prompt1_started.txt");
        var logFile = Path.Combine(mockDir, "acp_log.txt");

        var scriptContent = $$"""
            import fs from 'node:fs';
            import readline from 'node:readline';

            const markerPath = {{JsonSerializer.Serialize(prompt1Marker)}};
            const logPath = {{JsonSerializer.Serialize(logFile)}};
            const log = (line) => fs.appendFileSync(logPath, line + '\n', 'utf8');

            const args = process.argv.slice(2);
            if (args[0] === '--version') {
              console.log('opencode 1.4.6-mock');
              process.exit(0);
            }
            if (args[0] === 'models') {
              console.log('test/model');
              process.exit(0);
            }

            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            let activeSessionId = '';
            let resumed = false;

            rl.on('line', (line) => {
              const trimmed = line.trim();
              if (!trimmed) return;
              let msg;
              try { msg = JSON.parse(trimmed); } catch { return; }

              if (msg.method === 'initialize') {
                process.stdout.write(JSON.stringify({
                  jsonrpc: '2.0',
                  id: msg.id,
                  result: { protocolVersion: 1, agentCapabilities: { loadSession: true } }
                }) + '\n');
                return;
              }
              if (msg.method === 'session/new') {
                activeSessionId = 'ses_oc_steer_43';
                log('new:' + activeSessionId);
                process.stdout.write(JSON.stringify({
                  jsonrpc: '2.0',
                  id: msg.id,
                  result: { sessionId: activeSessionId }
                }) + '\n');
                return;
              }
              if (msg.method === 'session/resume') {
                activeSessionId = msg.params?.sessionId || 'ses_oc_steer_43';
                resumed = true;
                log('resume:' + activeSessionId);
                process.stdout.write(JSON.stringify({
                  jsonrpc: '2.0',
                  id: msg.id,
                  result: { sessionId: activeSessionId }
                }) + '\n');
                return;
              }
              if (msg.method === 'session/set_model') {
                process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: {} }) + '\n');
                return;
              }
              if (msg.method === 'session/cancel') {
                log('cancel:' + activeSessionId);
                return;
              }
              if (msg.method === 'session/prompt') {
                const promptText = (msg.params?.prompt?.[0]?.text || '');
                log('prompt:' + (resumed ? 'resumed:' : 'initial:') + promptText);
                if (!resumed) {
                  process.stdout.write(JSON.stringify({
                    jsonrpc: '2.0',
                    method: 'session/update',
                    params: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: '长任务执行中...' } }
                  }) + '\n');
                  fs.writeFileSync(markerPath, 'started', 'utf8');
                  // Keep turn open until cancelled by host.
                  return;
                }
                process.stdout.write(JSON.stringify({
                  jsonrpc: '2.0',
                  method: 'session/update',
                  params: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: '已按引导继续：' + promptText } }
                }) + '\n');
                process.stdout.write(JSON.stringify({
                  jsonrpc: '2.0',
                  id: msg.id,
                  result: { stopReason: 'end_turn' }
                }) + '\n');
              }
            });
            """;
        File.WriteAllText(mockScript, scriptContent);
        File.WriteAllText(mockCmd, $"@echo off\r\nnode \"{mockScript}\" %*\r\n");

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            DataRoot = _dataDir,
            EditorProvider = "akio",
            CatalogPath = RepoPaths.CatalogFile
        });
        var profiles = new FileModelProfileStore(_dataDir);
        var workbench = new AgentWorkbenchService(
            profiles,
            runtime.Catalog,
            runtime.Gateway,
            backendOptions: new WorkbenchBackendOptions
            {
                OpenCodeExecutablePath = mockCmd
            });

        using var gateway = CreateTestGateway(runtime, profiles, workbench);
        await gateway.StartAsync();
        using var http = CreateClient(gateway);

        var wsId = await CreateWorkspaceAsync(http, token);
        using var createResp = await http.PostAsJsonAsync("/api/v1/groups", new
        {
            workspaceId = wsId,
            title = "OpenCode Steer Seat",
            provider = "opencode",
            instanceId = "opencode",
            model = "test/model"
        }, token);
        createResp.EnsureSuccessStatusCode();
        var seatId = (await createResp.Content.ReadFromJsonAsync<JsonElement>(token))
            .GetProperty("seat").GetProperty("id").GetString()!;

        using var msgResp = await http.PostAsJsonAsync($"/api/v1/seats/{seatId}/messages", new
        {
            clientRequestId = "oc-turn-1",
            prompt = "开始扫描整个工程"
        }, token);
        Assert.Equal(HttpStatusCode.Accepted, msgResp.StatusCode);

        // Wait until OpenCode ACP has started session/prompt #1 (and ExternalThreadId is assigned).
        var started = await WaitForConditionAsync(() => File.Exists(prompt1Marker), TimeSpan.FromSeconds(10), token);
        Assert.True(started, "Mock OpenCode did not reach session/prompt #1 in time.");

        // Calling /steer on OpenCode WITHOUT forceInterrupt: true must fail with 409 steer_not_supported without killing the active turn!
        using var rejectedSteerResp = await http.PostAsJsonAsync($"/api/v1/seats/{seatId}/steer", new
        {
            clientRequestId = "oc-steer-rejected",
            prompt = "不应意外中断"
        }, token);
        Assert.Equal(HttpStatusCode.Conflict, rejectedSteerResp.StatusCode);
        var rejectedJson = await rejectedSteerResp.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.Equal("steer_not_supported", rejectedJson.GetProperty("code").GetString());

        var histWhileRunning = await http.GetFromJsonAsync<JsonElement>($"/api/v1/seats/{seatId}/history", token);
        Assert.True(histWhileRunning.GetProperty("seat").GetProperty("running").GetBoolean(),
            "Rejected steer without forceInterrupt must not kill the active CLI turn.");

        // Issue explicit interrupt steer with forceInterrupt = true
        using var steerResp = await http.PostAsJsonAsync($"/api/v1/seats/{seatId}/steer", new
        {
            clientRequestId = "oc-steer-1",
            prompt = "改用方案 B 继续",
            forceInterrupt = true
        }, token);
        Assert.Equal(HttpStatusCode.OK, steerResp.StatusCode);
        var steerJson = await steerResp.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.Equal("interrupt_steer", steerJson.GetProperty("mode").GetString());
        Assert.Equal("completed", steerJson.GetProperty("receipt").GetProperty("state").GetString());

        // Wait until the resumed steer continuation turn finishes and outputs the steered reply
        JsonElement finalHist = default;
        var gotSteeredReply = await WaitForConditionAsync(async () =>
        {
            finalHist = await http.GetFromJsonAsync<JsonElement>($"/api/v1/seats/{seatId}/history", token);
            var isRunning = finalHist.GetProperty("seat").GetProperty("running").GetBoolean();
            var hasReply = finalHist.GetProperty("items").EnumerateArray().Any(i =>
                i.GetProperty("kind").GetString() == "assistantMessage"
                && (i.GetProperty("text").GetString() ?? "").Contains("已按引导继续：改用方案 B 继续", StringComparison.Ordinal));
            return !isRunning && hasReply;
        }, TimeSpan.FromSeconds(15), token);
        Assert.True(gotSteeredReply, "OpenCode interrupt-steer continuation did not complete with expected reply.");

        // Verify the continuation turn wrote userMessage with exact itemId == "user:oc-steer-1" (NOT "user:steer-cont-oc-steer-1")
        // and chronologically BEFORE the steered assistant reply!
        var finalItems = finalHist.GetProperty("items").EnumerateArray().ToList();
        var steeredUserIdx = finalItems.FindIndex(i =>
            i.GetProperty("itemId").GetString() == "user:oc-steer-1"
            && i.GetProperty("kind").GetString() == "userMessage"
            && i.GetProperty("text").GetString() == "改用方案 B 继续");
        var steeredReplyIdx = finalItems.FindIndex(i =>
            i.GetProperty("kind").GetString() == "assistantMessage"
            && (i.GetProperty("text").GetString() ?? "").Contains("已按引导继续：改用方案 B 继续", StringComparison.Ordinal));
        Assert.True(steeredUserIdx >= 0, "Expected exact userItemId 'user:oc-steer-1' in transcript.");
        Assert.DoesNotContain(finalItems, i => i.GetProperty("itemId").GetString() == "user:steer-cont-oc-steer-1");
        Assert.True(steeredReplyIdx > steeredUserIdx,
            $"Expected steered reply after user:oc-steer-1 (userIdx={steeredUserIdx}, replyIdx={steeredReplyIdx}).");

        // Verify the interrupted original turn receipt records the intentional steer reason
        var cancelledTurn1Receipt = finalHist.GetProperty("receipts").EnumerateArray()
            .FirstOrDefault(r => r.GetProperty("clientRequestId").GetString() == "oc-turn-1");
        Assert.Equal("cancelled", cancelledTurn1Receipt.GetProperty("state").GetString());
        Assert.Contains("已按引导请求中断", cancelledTurn1Receipt.GetProperty("errorMessage").GetString() ?? string.Empty, StringComparison.Ordinal);

        var logLines = File.ReadAllLines(logFile);
        Assert.Contains("new:ses_oc_steer_43", logLines);
        Assert.Contains("resume:ses_oc_steer_43", logLines);
        Assert.Contains(logLines, l => l.Contains("prompt:resumed:改用方案 B 继续", StringComparison.Ordinal));

        var savedSession = new AgentSessionStore().Load(_projectDir, seatId);
        Assert.NotNull(savedSession);
        Assert.Equal("ses_oc_steer_43", savedSession!.ExternalThreadId);
    }

    [Theory]
    [InlineData(ModelProviderKind.Anthropic)]
    [InlineData(ModelProviderKind.Gemini)]
    public async Task Stage43_Resume_AfterEarlyCancelledEmptyTurn_ReusesOriginalPrompt_AndPreventsConsecutiveUserTurns(
        ModelProviderKind providerKind)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;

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
            DisplayName = "ResumeEmptyProvider",
            ModelId = "resume-model",
            BaseUrl = "https://mock.local/v1",
            ProviderKind = providerKind,
            ApiKey = "mock-key",
            EnabledModels = ["resume-model"],
            SetActive = true
        });

        var req1Arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var capturedBodies = new ConcurrentQueue<string>();
        var calls = 0;

        var service = new AgentWorkbenchService(
            profiles,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: new AgentSessionStore(),
            httpMessageHandler: new StubHttpMessageHandler(async (req, ct) =>
            {
                var body = req.Content is not null ? await req.Content.ReadAsStringAsync(ct).ConfigureAwait(false) : string.Empty;
                capturedBodies.Enqueue(body);
                var current = Interlocked.Increment(ref calls);
                if (current == 1)
                {
                    req1Arrived.TrySetResult();
                    // Wait until cancelled before emitting any output.
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                }

                return providerKind == ModelProviderKind.Anthropic
                    ? SseResponse(
                        "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"背包排序重构完成\"}}\n\n" +
                        "event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"}}\n\n" +
                        "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n")
                    : SseResponse(
                        "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"背包排序重构完成\"}]},\"finishReason\":\"STOP\"}]}\n\n");
            }));

        using var gateway = CreateTestGateway(runtime, profiles, service);
        await gateway.StartAsync();
        using var http = CreateClient(gateway);

        var wsId = await CreateWorkspaceAsync(http, token);
        var modelKey = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId);
        var seatId = await CreateGroupSeatAsync(http, wsId, "ResumeEmptySeat", modelKey, token);

        using var startResp = await http.PostAsJsonAsync($"/api/v1/seats/{seatId}/messages", new
        {
            clientRequestId = "req-early-cancel",
            prompt = "重构背包排序逻辑"
        }, token);
        Assert.Equal(HttpStatusCode.Accepted, startResp.StatusCode);
        var turn1Id = (await startResp.Content.ReadFromJsonAsync<JsonElement>(token))
            .GetProperty("receipt").GetProperty("turnId").GetString()!;

        await req1Arrived.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

        using var cancelResp = await http.PostAsync($"/api/v1/seats/{seatId}/cancel", content: null, token);
        Assert.Equal(HttpStatusCode.OK, cancelResp.StatusCode);
        var cancelJson = await cancelResp.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.True(cancelJson.GetProperty("cancelled").GetBoolean());
        Assert.False(cancelJson.GetProperty("seat").GetProperty("running").GetBoolean());

        // Resume with empty body — should reuse original prompt because turn 1 produced zero text & zero tools.
        using var resumeResp = await http.PostAsync($"/api/v1/seats/{seatId}/resume", content: null, token);
        Assert.Equal(HttpStatusCode.Accepted, resumeResp.StatusCode);
        var resumeJson = await resumeResp.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.Equal(turn1Id, resumeJson.GetProperty("resumedFromTurnId").GetString());

        await WaitForSeatIdleAsync(http, seatId, token);

        Assert.Equal(2, calls);
        var bodies = capturedBodies.ToArray();
        using var doc = JsonDocument.Parse(bodies[1]);
        if (providerKind == ModelProviderKind.Anthropic)
        {
            var msgs = doc.RootElement.GetProperty("messages").EnumerateArray().ToList();
            var roles = msgs.Select(m => m.GetProperty("role").GetString()!).ToList();
            Assert.Equal(["user", "assistant", "user"], roles);
            Assert.Contains("[上一轮输出已被用户中止]", msgs[1].GetProperty("content").GetString()!, StringComparison.Ordinal);
            Assert.Equal("重构背包排序逻辑", msgs[2].GetProperty("content").GetString());
        }
        else
        {
            var contents = doc.RootElement.GetProperty("contents").EnumerateArray().ToList();
            var roles = contents.Select(c => c.GetProperty("role").GetString()!).ToList();
            Assert.Equal(["user", "model", "user"], roles);
            Assert.Contains("[上一轮输出已被用户中止]", contents[1].GetProperty("parts")[0].GetProperty("text").GetString()!, StringComparison.Ordinal);
            Assert.Equal("重构背包排序逻辑", contents[2].GetProperty("parts")[0].GetProperty("text").GetString());
        }

        var history = await http.GetFromJsonAsync<JsonElement>($"/api/v1/seats/{seatId}/history", token);
        Assert.Contains(history.GetProperty("items").EnumerateArray(),
            i => i.GetProperty("kind").GetString() == "assistantMessage"
                 && i.GetProperty("status").GetString() == "completed"
                 && (i.GetProperty("text").GetString() ?? "").Contains("背包排序重构完成", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Stage43_Resume_AfterPartialDraftCancel_UsesContinuationPrompt_AndMarksPartialHistory()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;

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
            DisplayName = "ResumePartialProvider",
            ModelId = "partial-model",
            BaseUrl = "https://mock.local/v1",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            ApiKey = "mock-key",
            EnabledModels = ["partial-model"],
            SetActive = true
        });

        var capturedBodies = new ConcurrentQueue<string>();
        var calls = 0;

        var service = new AgentWorkbenchService(
            profiles,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: new AgentSessionStore(),
            httpMessageHandler: new StubHttpMessageHandler(async (req, ct) =>
            {
                var body = req.Content is not null ? await req.Content.ReadAsStringAsync(ct).ConfigureAwait(false) : string.Empty;
                capturedBodies.Enqueue(body);
                var current = Interlocked.Increment(ref calls);
                if (current == 1)
                {
                    // Stream a partial draft chunk, then stay open until cancelled.
                    return HangingAfterFirstChunkSseResponse(
                        "data: {\"choices\":[{\"delta\":{\"content\":\"已完成第一步分析\"}}]}\n\n");
                }

                return SseResponse(
                    "data: {\"choices\":[{\"delta\":{\"content\":\"已完成第二步实现\"}}]}\n\n" +
                    "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
                    "data: [DONE]\n\n");
            }));

        using var gateway = CreateTestGateway(runtime, profiles, service);
        await gateway.StartAsync();
        using var http = CreateClient(gateway);

        var wsId = await CreateWorkspaceAsync(http, token);
        var modelKey = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId);
        var seatId = await CreateGroupSeatAsync(http, wsId, "ResumePartialSeat", modelKey, token);

        using var startResp = await http.PostAsJsonAsync($"/api/v1/seats/{seatId}/messages", new
        {
            clientRequestId = "req-partial-cancel",
            prompt = "完成两步重构"
        }, token);
        Assert.Equal(HttpStatusCode.Accepted, startResp.StatusCode);
        var turn1Id = (await startResp.Content.ReadFromJsonAsync<JsonElement>(token))
            .GetProperty("receipt").GetProperty("turnId").GetString()!;

        // Wait until partial draft text is visible in transcript
        var sawPartial = await WaitForConditionAsync(async () =>
        {
            var hist = await http.GetFromJsonAsync<JsonElement>($"/api/v1/seats/{seatId}/history", token);
            return hist.GetProperty("items").EnumerateArray().Any(i =>
                i.GetProperty("kind").GetString() == "assistantMessage"
                && (i.GetProperty("text").GetString() ?? "").Contains("已完成第一步分析", StringComparison.Ordinal));
        }, TimeSpan.FromSeconds(5), token);
        Assert.True(sawPartial, "Expected partial draft to appear before cancelling.");

        // Calling /resume while still running must fail with 409 Conflict
        using var conflictResume = await http.PostAsync($"/api/v1/seats/{seatId}/resume", content: null, token);
        Assert.Equal(HttpStatusCode.Conflict, conflictResume.StatusCode);

        // Cancel mid-stream
        using var cancelResp = await http.PostAsync($"/api/v1/seats/{seatId}/cancel", content: null, token);
        Assert.Equal(HttpStatusCode.OK, cancelResp.StatusCode);

        var histAfterCancel = await http.GetFromJsonAsync<JsonElement>($"/api/v1/seats/{seatId}/history", token);
        var turn1Receipt = histAfterCancel.GetProperty("receipts").EnumerateArray()
            .First(r => r.GetProperty("clientRequestId").GetString() == "req-partial-cancel");
        Assert.Equal("cancelled", turn1Receipt.GetProperty("state").GetString());

        // Resume with empty body -> should use standard continuation prompt
        using var resumeResp = await http.PostAsync($"/api/v1/seats/{seatId}/resume", content: null, token);
        Assert.Equal(HttpStatusCode.Accepted, resumeResp.StatusCode);
        var resumeJson = await resumeResp.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.Equal(turn1Id, resumeJson.GetProperty("resumedFromTurnId").GetString());

        await WaitForSeatIdleAsync(http, seatId, token);

        Assert.Equal(2, calls);
        var bodies = capturedBodies.ToArray();
        using var doc = JsonDocument.Parse(bodies[1]);
        var messages = doc.RootElement.GetProperty("messages").EnumerateArray().ToList();
        var prevAssistant = messages.Last(m => m.GetProperty("role").GetString() == "assistant").GetProperty("content").GetString()!;
        Assert.Contains("已完成第一步分析", prevAssistant, StringComparison.Ordinal);
        Assert.Contains("[注：此回复在中途被用户中止]", prevAssistant, StringComparison.Ordinal);

        var lastUser = messages.Last(m => m.GetProperty("role").GetString() == "user").GetProperty("content").GetString()!;
        Assert.Equal("继续上一轮被中止的任务：请基于已完成步骤和现有上下文继续推进，不要重复已完成的工作。", lastUser);

        var finalHistory = await http.GetFromJsonAsync<JsonElement>($"/api/v1/seats/{seatId}/history", token);
        Assert.Contains(finalHistory.GetProperty("items").EnumerateArray(),
            i => i.GetProperty("kind").GetString() == "assistantMessage"
                 && i.GetProperty("status").GetString() == "completed"
                 && (i.GetProperty("text").GetString() ?? "").Contains("已完成第二步实现", StringComparison.Ordinal));
    }

    private WorkbenchLoopbackGateway CreateTestGateway(
        BDToolRuntime runtime,
        IModelProfileStore profiles,
        IAgentWorkbenchService service)
    {
        return new WorkbenchLoopbackGateway(
            profiles,
            service,
            (projectPath, providerId) => new WorkbenchWorkspaceServices
            {
                ProjectPath = projectPath,
                ActiveProviderId = providerId ?? "akio",
                Catalog = runtime.Catalog,
                Gateway = runtime.Gateway,
                CapabilityRegistry = runtime.CapabilityRegistry,
                Capabilities = runtime.Capabilities,
                ActivityQuery = runtime.ActivityQuery,
                ArtifactCatalog = runtime.ArtifactCatalog,
                CodexStatus = runtime.CodexStatus,
                Settings = runtime.Settings,
                Formation = runtime.Formation,
                AgentWorkbench = service
            },
            new WorkbenchGatewayOptions
            {
                Port = 0,
                DataRoot = _dataDir,
                StorageRoot = _storageDir,
                InitialProjectPath = _projectDir,
                InitialProviderId = "akio"
            });
    }

    private static HttpClient CreateClient(WorkbenchLoopbackGateway gateway)
    {
        var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);
        return http;
    }

    private async Task<string> CreateWorkspaceAsync(HttpClient http, CancellationToken token)
    {
        using var resp = await http.PostAsJsonAsync("/api/v1/workspaces", new { rootPath = _projectDir, name = "Stage43Ws" }, token);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("id").GetString()!;
    }

    private static async Task<string> CreateGroupSeatAsync(HttpClient http, string workspaceId, string title, string model, CancellationToken token)
    {
        using var resp = await http.PostAsJsonAsync("/api/v1/groups", new
        {
            workspaceId,
            title,
            provider = "dsh",
            instanceId = AgentWorkbenchService.DirectModelBackendId,
            model
        }, token);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("seat").GetProperty("id").GetString()!;
    }

    private static async Task WaitForSeatIdleAsync(HttpClient http, string seatId, CancellationToken token)
    {
        var idle = await WaitForConditionAsync(async () =>
        {
            var hist = await http.GetFromJsonAsync<JsonElement>($"/api/v1/seats/{seatId}/history", token);
            return !hist.GetProperty("seat").GetProperty("running").GetBoolean();
        }, TimeSpan.FromSeconds(15), token);
        Assert.True(idle, $"Seat {seatId} did not return to idle in time.");
    }

    private static async Task<bool> WaitForConditionAsync(Func<bool> predicate, TimeSpan timeout, CancellationToken token)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline && !token.IsCancellationRequested)
        {
            if (predicate()) return true;
            await Task.Delay(25, token).ConfigureAwait(false);
        }

        return predicate();
    }

    private static async Task<bool> WaitForConditionAsync(Func<Task<bool>> predicate, TimeSpan timeout, CancellationToken token)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline && !token.IsCancellationRequested)
        {
            if (await predicate().ConfigureAwait(false)) return true;
            await Task.Delay(30, token).ConfigureAwait(false);
        }

        return await predicate().ConfigureAwait(false);
    }

    private static string ExtractAllMessageTexts(JsonElement messages)
    {
        var sb = new StringBuilder();
        foreach (var msg in messages.EnumerateArray())
        {
            if (!msg.TryGetProperty("content", out var content))
            {
                continue;
            }

            if (content.ValueKind == JsonValueKind.String)
            {
                sb.AppendLine(content.GetString());
            }
            else if (content.ValueKind == JsonValueKind.Array)
            {
                foreach (var block in content.EnumerateArray())
                {
                    if (block.TryGetProperty("text", out var textEl) && textEl.ValueKind == JsonValueKind.String)
                    {
                        sb.AppendLine(textEl.GetString());
                    }
                }
            }
        }

        return sb.ToString();
    }

    private static HttpResponseMessage SseResponse(string sseBody) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(sseBody, Encoding.UTF8, "text/event-stream")
    };

    private static HttpResponseMessage HangingAfterFirstChunkSseResponse(string firstChunk) => new(HttpStatusCode.OK)
    {
        Content = new StreamContent(new HangingAfterChunkStream(Encoding.UTF8.GetBytes(firstChunk)))
        {
            Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream") }
        }
    };

    private static HttpResponseMessage GatedSseResponse(string firstChunk, string secondChunk, Task releaseGate) => new(HttpStatusCode.OK)
    {
        Content = new StreamContent(new GatedTwoChunkStream(Encoding.UTF8.GetBytes(firstChunk), Encoding.UTF8.GetBytes(secondChunk), releaseGate))
        {
            Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream") }
        }
    };

    private sealed class GatedTwoChunkStream(byte[] firstChunk, byte[] secondChunk, Task releaseGate) : Stream
    {
        private int _stage;
        private int _offset;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_stage == 0)
            {
                if (_offset < firstChunk.Length)
                {
                    var toCopy = Math.Min(buffer.Length, firstChunk.Length - _offset);
                    firstChunk.AsMemory(_offset, toCopy).CopyTo(buffer);
                    _offset += toCopy;
                    return toCopy;
                }
                _stage = 1;
                _offset = 0;
                await releaseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            if (_stage == 1 && _offset < secondChunk.Length)
            {
                var toCopy = Math.Min(buffer.Length, secondChunk.Length - _offset);
                secondChunk.AsMemory(_offset, toCopy).CopyTo(buffer);
                _offset += toCopy;
                return toCopy;
            }

            return 0;
        }
    }

    private sealed class HangingAfterChunkStream(byte[] firstChunk) : Stream
    {
        private int _offset;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset < firstChunk.Length)
            {
                var toCopy = Math.Min(buffer.Length, firstChunk.Length - _offset);
                firstChunk.AsMemory(_offset, toCopy).CopyTo(buffer);
                _offset += toCopy;
                return toCopy;
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class WedgedStubWorkbenchService(
        Func<AgentTurnRequest, Action<AgentStreamEvent>, CancellationToken, Task<AgentSessionRecord>> onRunTurnAsync) : IAgentWorkbenchService
    {
        public IReadOnlyList<AgentBackendDescriptor> ListBackends() =>
        [
            new AgentBackendDescriptor { Id = AgentWorkbenchService.DirectModelBackendId, DisplayName = "Direct", Kind = AgentBackendKind.DirectModelProfile, Available = true },
            new AgentBackendDescriptor { Id = AgentWorkbenchService.OpenCodeBackendId, DisplayName = "OpenCode", Kind = AgentBackendKind.OpenCodeAcp, Available = true },
            new AgentBackendDescriptor { Id = AgentWorkbenchService.CodexBackendId, DisplayName = "Codex", Kind = AgentBackendKind.CodexAppServer, Available = true },
            new AgentBackendDescriptor { Id = AgentWorkbenchService.ClaudeBackendId, DisplayName = "Claude", Kind = AgentBackendKind.ClaudeStreamJson, Available = true }
        ];

        public IReadOnlyList<AgentSessionRecord> ListSessions(string projectPath) => [];
        public AgentSessionRecord CreateSession(string projectPath, string? title, string? backendId, string? profileId, AgentPermissionMode permissionMode = AgentPermissionMode.ConfirmWrites) =>
            new() { SessionId = Guid.NewGuid().ToString("N"), ProjectPath = projectPath };
        public AgentSessionRecord? GetSession(string projectPath, string sessionId) => null;
        public bool DeleteSession(string projectPath, string sessionId) => true;

        public Task<AgentSessionRecord> RunTurnAsync(
            AgentTurnRequest request,
            Action<AgentStreamEvent> onEvent,
            Func<AgentToolCallRecord, CancellationToken, Task<bool>>? approveMutatingToolAsync,
            CancellationToken cancellationToken) =>
            onRunTurnAsync(request, onEvent, cancellationToken);
    }
}
