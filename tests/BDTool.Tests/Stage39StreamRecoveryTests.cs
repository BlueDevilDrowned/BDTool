using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Composition;
using BDTool.Contracts.Workbench;
using BDTool.Core.Workbench;
using BDTool.Orchestration.Workbench;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class Stage39StreamRecoveryTests : IDisposable
{
    private readonly string _projectDir;
    private readonly string _dataDir;
    private readonly string _storageDir;

    public Stage39StreamRecoveryTests()
    {
        var root = Path.Combine(Path.GetTempPath(), "bdtool-stage39-tests", Guid.NewGuid().ToString("n"));
        _projectDir = Path.Combine(root, "project");
        _dataDir = Path.Combine(root, "data");
        _storageDir = Path.Combine(_dataDir, "workbench");
        Directory.CreateDirectory(_projectDir);
        Directory.CreateDirectory(_dataDir);
    }

    public void Dispose()
    {
        var root = Directory.GetParent(_projectDir)?.FullName;
        if (root is not null && Directory.Exists(root))
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData(ModelProviderKind.Anthropic, "anthropicEmptyError", false, false, "stream_error_before_output", "stream_error_without_overload")]
    [InlineData(ModelProviderKind.Anthropic, "anthropicDraftThenError", true, true, "stream_error_after_output", "stream_error_after_output")]
    [InlineData(ModelProviderKind.OpenAiCompatible, "validateRoundTruncated", false, false, "stream_error_before_output", "stream_error_without_overload")]
    [InlineData(ModelProviderKind.OpenAiCompatible, "streamIoBeforeOutput", false, false, "stream_error_before_output", "stream_error_without_overload")]
    [InlineData(ModelProviderKind.OpenAiCompatible, "streamIoAfterDraft", true, true, "stream_error_after_output", "stream_error_after_output")]
    [InlineData(ModelProviderKind.OpenAiResponses, "responsesTruncatedAfterCreated", false, false, "stream_error_before_output", "stream_error_without_overload")]
    [InlineData(ModelProviderKind.Gemini, "geminiErrorBeforeOutput", false, false, "stream_error_before_output", "stream_error_without_overload")]
    [InlineData(ModelProviderKind.Gemini, "geminiErrorAfterDraft", true, true, "stream_error_after_output", "stream_error_after_output")]
    public async Task Stage39_ThreeLayerEvidence_DistinguishesBeforeAndAfterOutputStreamFailures(
        ModelProviderKind kind,
        string scenario,
        bool expectedPreOutput,
        bool expectedDraft,
        string expectedStreamStage,
        string expectedNoRetryReason)
    {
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
            DisplayName = "StreamFixture",
            ModelId = "worker",
            BaseUrl = "https://mock.local/v1",
            ProviderKind = kind,
            ApiKey = "mock"
        });
        var calls = 0;
        var service = new AgentWorkbenchService(
            profiles,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: new AgentSessionStore(),
            httpMessageHandler: new StubHttpMessageHandler((_, _) =>
            {
                Interlocked.Increment(ref calls);
                HttpResponseMessage response = scenario switch
                {
                    "anthropicEmptyError" => SseResponse("data: {\"type\":\"error\"}\n\n"),
                    "anthropicDraftThenError" => SseResponse(
                        "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"partial draft\"}}\n\n" +
                        "data: {\"type\":\"error\"}\n\n"),
                    "validateRoundTruncated" => SseResponse("data: {\"choices\":[{\"delta\":{}}]}\n\n"),
                    "streamIoBeforeOutput" => ThrowingSseResponse(string.Empty),
                    "streamIoAfterDraft" => ThrowingSseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"partial draft\"}}]}\n\n"),
                    "responsesTruncatedAfterCreated" => SseResponse(
                        "data: {\"type\":\"response.created\",\"response\":{\"id\":\"r1\"}}\n\n" +
                        "data: {\"type\":\"response.in_progress\",\"response\":{\"id\":\"r1\"}}\n\n"),
                    "geminiErrorBeforeOutput" => SseResponse("data: {\"error\":{\"message\":\"gemini stream cut\"}}\n\n"),
                    "geminiErrorAfterDraft" => SseResponse(
                        "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"gemini draft\"}]}}]}\n\n" +
                        "data: {\"error\":{\"message\":\"gemini stream cut\"}}\n\n"),
                    _ => throw new ArgumentOutOfRangeException(nameof(scenario))
                };
                return Task.FromResult(response);
            }));

        File.WriteAllText(Path.Combine(_projectDir, "input.txt"), "fixture");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var gateway = CreateTestGateway(runtime, profiles, service);
        await gateway.StartAsync();
        using var http = CreateClient(gateway);
        var ws = await CreateWorkspaceAsync(http, token);
        var caller = await CreateGroupSeatAsync(http, ws, "parent", WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId), token);
        var card = new { goal = "inspect", background = "fixture", readScope = "input.txt", writeScope = "none", acceptanceCriteria = "inspect", stopConditions = "missing" };
        var request = new DirectLlmAgentRunner.SubagentToolRequest(
            "subagent__dispatch", "", "inspect", null, null, null, false, null, null, null,
            RequestId: "stream-cut", FreshContext: true, TaskCardJson: JsonSerializer.Serialize(card));

        var failed = JsonSerializer.Deserialize<JsonElement>(await gateway.HandleSubagentToolFromTurnAsync(caller, request, token));
        Assert.Equal("failed", failed.GetProperty("status").GetString());
        Assert.False(failed.TryGetProperty("failureCode", out var fc) && fc.ValueKind != JsonValueKind.Null);

        var dispatchId = failed.GetProperty("dispatchId").GetString()!;
        var handoffArgs = JsonSerializer.SerializeToElement(new
        {
            dispatchIds = new[] { dispatchId },
            nextBatch = new[] { new { requestId = "follow", taskCard = card } }
        });
        var view = gateway.RegisterBatchHandoff(caller, handoffArgs);
        while (view.GetProperty("state").GetString() is not ("paused" or "completed"))
        {
            await Task.Delay(20, token);
            view = gateway.GetBatchHandoff(caller, view.GetProperty("handoffId").GetString()!);
        }

        Assert.Equal("paused", view.GetProperty("state").GetString());
        Assert.Equal("first", view.GetProperty("phase").GetString());
        var first = view.GetProperty("firstBatch")[0];
        Assert.Equal("stream_error", first.GetProperty("upstreamStage").GetString());
        Assert.Equal(200, first.GetProperty("upstreamHttpStatus").GetInt32());
        Assert.False(first.GetProperty("retryable").GetBoolean());
        Assert.Equal(expectedNoRetryReason, first.GetProperty("noRetryReason").GetString());
        Assert.False(string.IsNullOrWhiteSpace(first.GetProperty("recoveryAction").GetString()));

        var httpLayer = first.GetProperty("httpLayer");
        Assert.Equal(200, httpLayer.GetProperty("status").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(httpLayer.GetProperty("statusLabel").GetString()));

        var streamLayer = first.GetProperty("streamLayer");
        Assert.Equal(expectedStreamStage, streamLayer.GetProperty("stage").GetString());
        Assert.False(string.IsNullOrWhiteSpace(streamLayer.GetProperty("stageLabel").GetString()));

        var contentLayer = first.GetProperty("contentLayer");
        Assert.Equal(expectedPreOutput, contentLayer.GetProperty("hasPreOutput").GetBoolean());
        Assert.Equal(expectedDraft, contentLayer.GetProperty("hasDraft").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(contentLayer.GetProperty("statusLabel").GetString()));

        Assert.True(first.GetProperty("manualRetryEligible").GetBoolean());
        Assert.True(!first.TryGetProperty("manualRetryBlockedReason", out var blocked) || blocked.ValueKind == JsonValueKind.Null);
        Assert.True(!first.TryGetProperty("manualRetryRequestId", out var mReq) || mReq.ValueKind == JsonValueKind.Null);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Stage39_ManualRetry_IsIdempotent_WakesParent_AndBlocksNextBatchUntilParentPasses()
    {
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
            DisplayName = "ManualRetry",
            ModelId = "worker-model",
            BaseUrl = "https://mock.local/v1",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            ApiKey = "mock"
        });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        var releaseReplacement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacementStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parentStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishParent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int workerCalls = 0, parentCalls = 0, nextBatchCalls = 0;

        var service = new AgentWorkbenchService(
            profiles,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: new AgentSessionStore(),
            httpMessageHandler: new StubHttpMessageHandler(async (req, ct) =>
            {
                var body = await req.Content!.ReadAsStringAsync(ct);
                if (body.Contains("handoff-", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref parentCalls);
                    parentStarted.TrySetResult();
                    await finishParent.Task.WaitAsync(ct);
                    return InspectionCompletion("""{"conclusion":"parent approved"}""");
                }
                if (body.Contains("FOLLOW_UP_TASK", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref nextBatchCalls);
                    return InspectionCompletion("""{"conclusion":"next batch done"}""");
                }
                var callNum = Interlocked.Increment(ref workerCalls);
                if (callNum == 1)
                    return SseResponse("data: {\"choices\":[{\"delta\":{}}]}\n\n");
                replacementStarted.TrySetResult();
                await releaseReplacement.Task.WaitAsync(ct);
                return InspectionCompletion("""{"conclusion":"manual replacement ok"}""");
            }));

        File.WriteAllText(Path.Combine(_projectDir, "input.txt"), "authorized");
        var firstCard = new { goal = "inspect-first", background = "audit", readScope = "input.txt", writeScope = "none", acceptanceCriteria = "ok", stopConditions = "none" };
        var nextCard = new { goal = "FOLLOW_UP_TASK", background = "audit", readScope = "input.txt", writeScope = "none", acceptanceCriteria = "ok", stopConditions = "none" };

        string caller, ws, handoffId, originalDispatchId, replacementDispatchId, replacementAttemptId, parentTurnId;
        using (var gateway = CreateTestGateway(runtime, profiles, service))
        {
            await gateway.StartAsync();
            using var http = CreateClient(gateway);
            ws = await CreateWorkspaceAsync(http, token);
            caller = await CreateGroupSeatAsync(http, ws, "reviewer", WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId), token);

            var req = new DirectLlmAgentRunner.SubagentToolRequest(
                "subagent__dispatch", "", "inspect-first", null, null, null, false, null, null, null,
                RequestId: "first-1", FreshContext: true, TaskCardJson: JsonSerializer.Serialize(firstCard));
            var failed = JsonSerializer.Deserialize<JsonElement>(await gateway.HandleSubagentToolFromTurnAsync(caller, req, token));
            originalDispatchId = failed.GetProperty("dispatchId").GetString()!;

            var registered = gateway.RegisterBatchHandoff(caller, JsonSerializer.SerializeToElement(new
            {
                logicalWorkId = "logical-recover-1",
                dispatchIds = new[] { originalDispatchId },
                nextBatch = new[] { new { requestId = "next-1", taskCard = nextCard } }
            }));
            handoffId = registered.GetProperty("handoffId").GetString()!;
            parentTurnId = registered.GetProperty("parentTurnId").GetString()!;

            while (gateway.GetBatchHandoff(caller, handoffId).GetProperty("state").GetString() != "paused")
                await Task.Delay(20, token);

            Assert.Equal(0, parentCalls);
            Assert.Equal(0, nextBatchCalls);

            // Trigger manual retry
            using var retryResp = await http.PostAsJsonAsync(
                $"/api/v1/seats/{caller}/handoffs/{handoffId}/manual-retry",
                new { confirmed = true, dispatchId = originalDispatchId, requestId = "manual-req-1" }, token);
            retryResp.EnsureSuccessStatusCode();
            var retryJson = await retryResp.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.True(retryJson.GetProperty("manual").GetBoolean());
            Assert.False(retryJson.GetProperty("idempotentReplay").GetBoolean());
            Assert.Equal("manual-req-1", retryJson.GetProperty("requestId").GetString());
            replacementDispatchId = retryJson.GetProperty("dispatchId").GetString()!;
            replacementAttemptId = retryJson.GetProperty("attemptId").GetString()!;
            Assert.NotEqual(originalDispatchId, replacementDispatchId);
            Assert.Equal("first", retryJson.GetProperty("handoff").GetProperty("phase").GetString());
            Assert.Equal("waiting", retryJson.GetProperty("handoff").GetProperty("state").GetString());
            var fb = retryJson.GetProperty("handoff").GetProperty("firstBatch")[0];
            Assert.Equal("manual-req-1", fb.GetProperty("manualRetryRequestId").GetString());
            Assert.False(fb.GetProperty("manualRetryEligible").GetBoolean());

            await replacementStarted.Task.WaitAsync(token);

            // Idempotent replay while running -> must not re-invoke model
            using var replayRunning = await http.PostAsJsonAsync(
                $"/api/v1/seats/{caller}/handoffs/{handoffId}/manual-retry",
                new { confirmed = true, dispatchId = originalDispatchId, requestId = "manual-req-1" }, token);
            replayRunning.EnsureSuccessStatusCode();
            var replayRunningJson = await replayRunning.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.True(replayRunningJson.GetProperty("idempotentReplay").GetBoolean());
            Assert.Equal(replacementDispatchId, replayRunningJson.GetProperty("dispatchId").GetString());
            Assert.Equal(2, workerCalls);

            // Different requestId while running -> rejected (409)
            using var dupReq = await http.PostAsJsonAsync(
                $"/api/v1/seats/{caller}/handoffs/{handoffId}/manual-retry",
                new { confirmed = true, dispatchId = originalDispatchId, requestId = "manual-req-other" }, token);
            Assert.Equal(HttpStatusCode.Conflict, dupReq.StatusCode);

            // Release replacement worker -> handoff moves to parent and wakes parent reviewer; nextBatch stays blocked
            releaseReplacement.SetResult();
            await parentStarted.Task.WaitAsync(token);
            Assert.Equal(0, nextBatchCalls);

            var parentPhaseView = gateway.GetBatchHandoff(caller, handoffId);
            Assert.Equal("parent", parentPhaseView.GetProperty("phase").GetString());

            // Original card's nextAttemptId points to manual replacement attempt
            var subagents = await http.GetFromJsonAsync<WorkbenchSeatSubagentsResponseDto>($"/api/v1/seats/{caller}/subagents", WorkbenchJson.Options, token);
            var origCard = Assert.Single(subagents!.Cards, c => c.DispatchId == originalDispatchId);
            Assert.Equal(replacementAttemptId, origCard.NextAttemptId);
            Assert.Equal(200, origCard.HttpLayer?.Status);
            Assert.Equal("stream_error_before_output", origCard.StreamLayer?.Stage);
            Assert.True(origCard.ContentLayer?.Empty);
            Assert.True(origCard.ContentEmpty);

            // Without parent approval, finishing parent pauses nextBatch
            var replacementCard = Assert.Single(subagents.Cards, c => c.DispatchId == replacementDispatchId);
            (await http.PostAsJsonAsync(
                $"/api/v1/seats/{caller}/subagents/dispatch:{replacementDispatchId}/messages",
                new
                {
                    action = "review",
                    taskId = replacementCard.TaskId,
                    attemptId = replacementCard.AttemptId,
                    acceptanceStatus = "passed",
                    checkResults = new[] { "verified manual retry output" }
                }, token)).EnsureSuccessStatusCode();
            gateway.ReviewBatchHandoff(caller, parentTurnId, handoffId);
            finishParent.SetResult();

            while (gateway.GetBatchHandoff(caller, handoffId).GetProperty("state").GetString() is not ("completed" or "paused"))
                await Task.Delay(20, token);
            Assert.Equal("completed", gateway.GetBatchHandoff(caller, handoffId).GetProperty("state").GetString());
            Assert.Equal(1, nextBatchCalls);
        }

        // Verify persisted Manual flag in handoff journal and idempotent replay after gateway restart
        var handoffJournalPath = Path.Combine(_storageDir, "subagent-dispatches", handoffId + ".json");
        var handoffJson = JsonNode.Parse(await File.ReadAllTextAsync(handoffJournalPath, token))!;
        Assert.True(handoffJson["retries"]![0]!["manual"]!.GetValue<bool>());
        Assert.Equal("manual-req-1", handoffJson["retries"]![0]!["requestId"]!.GetValue<string>());

        using var restored = CreateTestGateway(runtime, profiles, service);
        await restored.StartAsync();
        using var restoredHttp = CreateClient(restored);
        using var replayAfterRestart = await restoredHttp.PostAsJsonAsync(
            $"/api/v1/seats/{caller}/handoffs/{handoffId}/manual-retry",
            new { confirmed = true, dispatchId = originalDispatchId, requestId = "manual-req-1" }, token);
        replayAfterRestart.EnsureSuccessStatusCode();
        var replayAfterJson = await replayAfterRestart.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.True(replayAfterJson.GetProperty("idempotentReplay").GetBoolean());
        Assert.Equal(replacementDispatchId, replayAfterJson.GetProperty("dispatchId").GetString());
        Assert.Equal(2, workerCalls);
    }

    [Theory]
    [InlineData("unconfirmed")]
    [InlineData("wrongSeat")]
    [InlineData("notPaused")]
    [InlineData("wrongPhase")]
    [InlineData("recoveryOwner")]
    [InlineData("activeSiblingLogicalWork")]
    [InlineData("originalCompleted")]
    [InlineData("targetSeatBusy")]
    [InlineData("secondManualRetryBlocked")]
    [InlineData("modelSilentDrift")]
    [InlineData("explicitModelOverrideSucceeds")]
    [InlineData("permissionRevoked")]
    public async Task Stage39_ManualRetry_EnforcesStrictGates(string scenario)
    {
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
            DisplayName = "GateFixture",
            ModelId = "initial-model",
            BaseUrl = "https://mock.local/v1",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            ApiKey = "mock"
        });
        var overrideProfile = profiles.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "OverrideFixture",
            ModelId = "override-model",
            BaseUrl = "https://mock.local/v1",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            ApiKey = "mock"
        });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        var holdTarget = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var targetBusyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdSibling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int workerCalls = 0;

        var service = new AgentWorkbenchService(
            profiles,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: new AgentSessionStore(),
            httpMessageHandler: new StubHttpMessageHandler(async (req, ct) =>
            {
                var body = await req.Content!.ReadAsStringAsync(ct);
                if (body.Contains("HOLD_TARGET", StringComparison.Ordinal))
                {
                    targetBusyStarted.TrySetResult();
                    await holdTarget.Task.WaitAsync(ct);
                    return InspectionCompletion("held");
                }
                if (body.Contains("HOLD_SIBLING", StringComparison.Ordinal))
                {
                    await holdSibling.Task.WaitAsync(ct);
                    return InspectionCompletion("sibling");
                }
                if (body.Contains("PASS_FIRST", StringComparison.Ordinal))
                {
                    return InspectionCompletion("passed");
                }
                if (body.Contains("override-model", StringComparison.Ordinal))
                {
                    return InspectionCompletion("override ok");
                }
                Interlocked.Increment(ref workerCalls);
                return SseResponse("data: {\"choices\":[{\"delta\":{}}]}\n\n");
            }));

        File.WriteAllText(Path.Combine(_projectDir, "input.txt"), "authorized");
        var card = new { goal = "inspect", background = "audit", readScope = "input.txt", writeScope = "none", acceptanceCriteria = "ok", stopConditions = "none" };

        var gateway = CreateTestGateway(runtime, profiles, service);
        var disposePrimary = new Stack<IDisposable>();
        disposePrimary.Push(gateway);
        await gateway.StartAsync();
        var http = CreateClient(gateway);
        disposePrimary.Push(http);
        try
        {
        var ws = await CreateWorkspaceAsync(http, token);
        var caller = await CreateGroupSeatAsync(http, ws, "reviewer", WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId), token);
        var otherSeat = await CreateGroupSeatAsync(http, ws, "other-reviewer", WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId), token);
        var explicitWorker = await CreateGroupSeatAsync(http, ws, "worker-seat", WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId), token);

        var useProfileAlias = scenario is "modelSilentDrift" or "explicitModelOverrideSucceeds";
        var failedReq = new DirectLlmAgentRunner.SubagentToolRequest(
            "subagent__dispatch", explicitWorker, "FAIL_FIRST", null, null, null, false, null, null, null,
            RequestId: "orig-fail", FreshContext: true, TaskCardJson: JsonSerializer.Serialize(card),
            Model: useProfileAlias ? profile.Id : null);
        var failed = JsonSerializer.Deserialize<JsonElement>(await gateway.HandleSubagentToolFromTurnAsync(caller, failedReq, token));
        var failedId = failed.GetProperty("dispatchId").GetString()!;
        var failedTargetSeat = failed.GetProperty("seatId").GetString()!;

        string targetDispatchId = failedId;
        var dispatchIds = new List<string> { failedId };

        if (scenario == "originalCompleted")
        {
            var passed = JsonSerializer.Deserialize<JsonElement>(await gateway.HandleSubagentToolFromTurnAsync(caller,
                failedReq with { SeatId = "", RequestId = "orig-pass", Prompt = "PASS_FIRST", FreshContext = true }, token));
            targetDispatchId = passed.GetProperty("dispatchId").GetString()!;
            dispatchIds.Add(targetDispatchId);
        }

        string? logicalId = scenario is "recoveryOwner" or "activeSiblingLogicalWork" ? "shared-logical-1" : null;
        string? primaryHandoffId = null;

        if (scenario == "activeSiblingLogicalWork")
        {
            var holdWorker = await CreateGroupSeatAsync(http, ws, "hold-worker", WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId), token);
            var siblingDispatch = JsonSerializer.Deserialize<JsonElement>(await gateway.HandleSubagentToolFromTurnAsync(caller,
                failedReq with { SeatId = holdWorker, RequestId = "sib-hold", Prompt = "HOLD_SIBLING", Async = true, FreshContext = true }, token));
            var sibHandoff = gateway.RegisterBatchHandoff(caller, JsonSerializer.SerializeToElement(new
            {
                logicalWorkId = logicalId,
                dispatchIds = new[] { siblingDispatch.GetProperty("dispatchId").GetString()! },
                nextBatch = new[] { new { requestId = "sib-next", taskCard = card } }
            }));
            Assert.Equal("waiting", sibHandoff.GetProperty("state").GetString());
            // Register target handoff on another reviewer seat so RecoveryOwnerHandoffId stays null, but LogicalWorkId collides in active state
            caller = otherSeat;
            var failedOther = JsonSerializer.Deserialize<JsonElement>(await gateway.HandleSubagentToolFromTurnAsync(caller,
                failedReq with { SeatId = "", RequestId = "other-fail", FreshContext = true }, token));
            targetDispatchId = failedOther.GetProperty("dispatchId").GetString()!;
            dispatchIds = [targetDispatchId];
        }
        else if (scenario == "recoveryOwner")
        {
            var ownerDispatch = JsonSerializer.Deserialize<JsonElement>(await gateway.HandleSubagentToolFromTurnAsync(caller,
                failedReq with { SeatId = "", RequestId = "owner-fail", FreshContext = true }, token));
            var ownerHandoff = gateway.RegisterBatchHandoff(caller, JsonSerializer.SerializeToElement(new
            {
                logicalWorkId = logicalId,
                dispatchIds = new[] { ownerDispatch.GetProperty("dispatchId").GetString()! },
                nextBatch = new[] { new { requestId = "owner-next", taskCard = card } }
            }));
            primaryHandoffId = ownerHandoff.GetProperty("handoffId").GetString()!;
        }

        var view = gateway.RegisterBatchHandoff(caller, JsonSerializer.SerializeToElement(new
        {
            logicalWorkId = logicalId,
            dispatchIds,
            nextBatch = new[] { new { requestId = "follow", taskCard = card } }
        }));
        var handoffId = view.GetProperty("handoffId").GetString()!;

        if (scenario == "notPaused")
        {
            var holdWorker = await CreateGroupSeatAsync(http, ws, "hold-batch", WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId), token);
            var running = JsonSerializer.Deserialize<JsonElement>(await gateway.HandleSubagentToolFromTurnAsync(caller,
                failedReq with { SeatId = holdWorker, RequestId = "run-sib", Prompt = "HOLD_SIBLING", Async = true, FreshContext = true }, token));
            targetDispatchId = running.GetProperty("dispatchId").GetString()!;
            var waitBatch = gateway.RegisterBatchHandoff(caller, JsonSerializer.SerializeToElement(new
            {
                dispatchIds = new[] { targetDispatchId },
                nextBatch = new[] { new { requestId = "follow-wait", taskCard = card } }
            }));
            handoffId = waitBatch.GetProperty("handoffId").GetString()!;
            Assert.Equal("waiting", gateway.GetBatchHandoff(caller, handoffId).GetProperty("state").GetString());
        }
        else
        {
            while (gateway.GetBatchHandoff(caller, handoffId).GetProperty("state").GetString() != "paused")
                await Task.Delay(20, token);
        }

        if (scenario == "wrongPhase")
        {
            while (disposePrimary.Count > 0) disposePrimary.Pop().Dispose();
            // Rewrite phase to "parent" on disk and reload gateway to test gate cleanly
            var path = Path.Combine(_storageDir, "subagent-dispatches", handoffId + ".json");
            var node = JsonNode.Parse(await File.ReadAllTextAsync(path, token))!;
            node["phase"] = "parent";
            await File.WriteAllTextAsync(path, node.ToJsonString(), token);
        }

        using var activeGateway = scenario == "wrongPhase" ? CreateTestGateway(runtime, profiles, service) : null;
        if (activeGateway is not null) await activeGateway.StartAsync();
        var effectiveGateway = activeGateway ?? gateway;
        using var activeHttp = activeGateway is not null ? CreateClient(activeGateway) : null;
        var client = activeHttp ?? http;

        if (scenario == "targetSeatBusy")
        {
            _ = client.PostAsJsonAsync($"/api/v1/seats/{failedTargetSeat}/messages", new { clientRequestId = "busy-turn", prompt = "HOLD_TARGET" }, token);
            await targetBusyStarted.Task.WaitAsync(token);
        }

        if (scenario is "modelSilentDrift" or "explicitModelOverrideSucceeds")
        {
            profiles.SaveProfile(new ModelProfileSaveRequest
            {
                Id = profile.Id,
                DisplayName = profile.DisplayName,
                ModelId = "drifted-model",
                BaseUrl = profile.BaseUrl,
                ProviderKind = profile.ProviderKind,
                ApiKey = "mock"
            });
        }

        if (scenario == "permissionRevoked")
        {
            var denyRule = new[]
            {
                new ToolPermissionRule
                {
                    OperationPattern = "context__read",
                    ResourcePattern = "input.txt",
                    Decision = PermissionDecisionKind.Deny
                }
            };
            (await client.PutAsJsonAsync("/api/v1/permissions/rules", new { rules = denyRule }, token)).EnsureSuccessStatusCode();
        }

        if (scenario == "secondManualRetryBlocked")
        {
            using var firstManual = await client.PostAsJsonAsync(
                $"/api/v1/seats/{caller}/handoffs/{handoffId}/manual-retry",
                new { confirmed = true, dispatchId = targetDispatchId, requestId = "m1" }, token);
            firstManual.EnsureSuccessStatusCode();
            while (effectiveGateway.GetBatchHandoff(caller, handoffId).GetProperty("state").GetString() != "paused")
                await Task.Delay(20, token);
        }

        var urlSeat = scenario == "wrongSeat" ? otherSeat : caller;
        object payload = scenario switch
        {
            "unconfirmed" => new { confirmed = false, dispatchId = targetDispatchId, requestId = "m-req" },
            "explicitModelOverrideSucceeds" => new
            {
                confirmed = true,
                dispatchId = targetDispatchId,
                requestId = "m-req",
                model = WorkbenchLoopbackGateway.BuildAggregatedModelKey(overrideProfile.Id, overrideProfile.ModelId)
            },
            _ => new { confirmed = true, dispatchId = targetDispatchId, requestId = "m-req" }
        };

        using var resp = await client.PostAsJsonAsync($"/api/v1/seats/{urlSeat}/handoffs/{handoffId}/manual-retry", payload, token);

        if (scenario == "explicitModelOverrideSucceeds")
        {
            resp.EnsureSuccessStatusCode();
            var ok = await resp.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.True(ok.GetProperty("manual").GetBoolean());
            Assert.Equal(WorkbenchLoopbackGateway.BuildAggregatedModelKey(overrideProfile.Id, overrideProfile.ModelId), ok.GetProperty("model").GetString());
            while (effectiveGateway.GetBatchHandoff(caller, handoffId).GetProperty("phase").GetString() == "first")
                await Task.Delay(20, token);
            Assert.Equal("parent", effectiveGateway.GetBatchHandoff(caller, handoffId).GetProperty("phase").GetString());
        }
        else
        {
            var expectedStatus = scenario switch
            {
                "unconfirmed" => HttpStatusCode.BadRequest,
                "wrongSeat" => HttpStatusCode.NotFound,
                _ => HttpStatusCode.Conflict
            };
            Assert.Equal(expectedStatus, resp.StatusCode);

            if (scenario is not ("unconfirmed" or "wrongSeat"))
            {
                var handoffView = effectiveGateway.GetBatchHandoff(caller, handoffId);
                var item = handoffView.GetProperty("firstBatch").EnumerateArray().Single(e => e.GetProperty("dispatchId").GetString() == targetDispatchId);
                Assert.False(item.GetProperty("manualRetryEligible").GetBoolean());
                var blockedReason = item.GetProperty("manualRetryBlockedReason").GetString();
                Assert.False(string.IsNullOrWhiteSpace(blockedReason));
                if (scenario == "recoveryOwner")
                {
                    Assert.Equal("logical_work_already_registered", blockedReason);
                    Assert.NotNull(primaryHandoffId);
                }
                if (scenario == "activeSiblingLogicalWork") Assert.Equal("logical_work_active_chain", blockedReason);
                if (scenario == "modelSilentDrift") Assert.Equal("model_drift_detected", blockedReason);
                if (scenario == "permissionRevoked") Assert.Equal("permission_or_scope_denied", blockedReason);
                if (scenario == "targetSeatBusy") Assert.Equal("target_seat_busy", blockedReason);
                if (scenario == "secondManualRetryBlocked") Assert.Equal("manual_retry_already_used", blockedReason);
            }
        }

        holdTarget.TrySetResult();
        holdSibling.TrySetResult();
        }
        finally
        {
            while (disposePrimary.Count > 0) disposePrimary.Pop().Dispose();
        }
    }

    [Fact]
    public async Task Stage39_SubagentPreflight_DiagnosesPathsAndCapabilities_WithZeroSideEffects()
    {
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
            DisplayName = "Preflight",
            ModelId = "worker",
            BaseUrl = "https://mock.local/v1",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            ApiKey = "mock"
        });
        var llmCalls = 0;
        var service = new AgentWorkbenchService(
            profiles,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: new AgentSessionStore(),
            httpMessageHandler: new StubHttpMessageHandler((_, _) =>
            {
                Interlocked.Increment(ref llmCalls);
                return Task.FromResult(InspectionCompletion("unexpected"));
            }));

        File.WriteAllText(Path.Combine(_projectDir, "existing.txt"), "ok");
        File.WriteAllText(Path.Combine(_projectDir, "denied.txt"), "secret");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var gateway = CreateTestGateway(runtime, profiles, service);
        await gateway.StartAsync();
        using var http = CreateClient(gateway);
        var ws = await CreateWorkspaceAsync(http, token);
        var model = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId);

        using var parentResp = await http.PostAsJsonAsync("/api/v1/groups", new { workspaceId = ws, title = "opencode-parent", provider = "opencode", instanceId = "opencode", model }, token);
        parentResp.EnsureSuccessStatusCode();
        var opencodeParent = (await parentResp.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("seat").GetProperty("id").GetString()!;
        var directFull = await CreateGroupSeatAsync(http, ws, "direct-full", model, token);
        var directReadOnly = await CreateGroupSeatAsync(http, ws, "direct-ro", model, token);
        (await http.PatchAsJsonAsync($"/api/v1/seats/{opencodeParent}", new { permissionMode = "full" }, token)).EnsureSuccessStatusCode();
        (await http.PatchAsJsonAsync($"/api/v1/seats/{directFull}", new { permissionMode = "full" }, token)).EnsureSuccessStatusCode();
        (await http.PatchAsJsonAsync($"/api/v1/seats/{directReadOnly}", new { permissionMode = "ask" }, token)).EnsureSuccessStatusCode();

        var denyRules = new[]
        {
            new ToolPermissionRule
            {
                OperationPattern = "context__read",
                ResourcePattern = "denied.txt",
                Decision = PermissionDecisionKind.Deny
            }
        };
        (await http.PutAsJsonAsync("/api/v1/permissions/rules", new { rules = denyRules }, token)).EnsureSuccessStatusCode();

        var store = new WorkbenchWorkspaceStore(_storageDir);
        var initialSeatsCount = store.ListSeats().Count;
        var initialFiles = Directory.GetFiles(_projectDir, "*", SearchOption.AllDirectories).Order().ToArray();

        // 1. All 5 path diagnostic categories in a single preflight call
        using var combinedResp = await http.PostAsJsonAsync($"/api/v1/seats/{directFull}/subagents/preflight", new
        {
            taskCard = new
            {
                goal = "preflight-all",
                background = "check",
                readScope = "existing.txt\nmissing_input.txt\nconflict.txt\ndenied.txt",
                writeScope = "conflict.txt\ncreatable.txt\nmissing_dir/new.txt\nexisting.txt/new.txt",
                acceptanceCriteria = "all diagnosed",
                stopConditions = "none"
            }
        }, token);
        combinedResp.EnsureSuccessStatusCode();
        var combined = await combinedResp.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.False(combined.GetProperty("supported").GetBoolean());
        Assert.Equal("direct-model", combined.GetProperty("selectedBackend").GetString());
        var byPath = combined.GetProperty("pathDiagnostics").EnumerateArray().ToDictionary(e => e.GetProperty("path").GetString()!);
        Assert.Equal("ok", byPath["existing.txt"].GetProperty("status").GetString());
        Assert.Equal("missing_input", byPath["missing_input.txt"].GetProperty("status").GetString());
        Assert.Contains("读取输入缺失", byPath["missing_input.txt"].GetProperty("message").GetString());
        Assert.Equal("read_write_conflict", byPath["conflict.txt"].GetProperty("status").GetString());
        Assert.Equal("read_write", byPath["conflict.txt"].GetProperty("mode").GetString());
        Assert.Contains("同路径读写冲突", byPath["conflict.txt"].GetProperty("message").GetString());
        Assert.Equal("creatable_write_target", byPath["creatable.txt"].GetProperty("status").GetString());
        Assert.Contains("可创建写目标", byPath["creatable.txt"].GetProperty("message").GetString());
        Assert.Equal("creatable_write_target", byPath["missing_dir/new.txt"].GetProperty("status").GetString());
        Assert.Contains("可创建写目标", byPath["missing_dir/new.txt"].GetProperty("message").GetString());
        Assert.Equal("missing_parent_directory", byPath["existing.txt/new.txt"].GetProperty("status").GetString());
        Assert.Contains("父路径不是目录", byPath["existing.txt/new.txt"].GetProperty("message").GetString());
        Assert.Equal("denied_by_rule", byPath["denied.txt"].GetProperty("status").GetString());
        Assert.Contains("规则拒绝", byPath["denied.txt"].GetProperty("message").GetString());

        // 1b. Unsafe/hidden paths are rejected by rule without throwing 500 or touching filesystem
        using var unsafeResp = await http.PostAsJsonAsync($"/api/v1/seats/{directFull}/subagents/preflight", new
        {
            taskCard = new
            {
                goal = "preflight-unsafe",
                background = "check",
                readScope = "../outside.txt\n.hidden.txt",
                writeScope = "none",
                acceptanceCriteria = "rejected",
                stopConditions = "none"
            }
        }, token);
        unsafeResp.EnsureSuccessStatusCode();
        var unsafeJson = await unsafeResp.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.False(unsafeJson.GetProperty("supported").GetBoolean());
        var unsafeByPath = unsafeJson.GetProperty("pathDiagnostics").EnumerateArray().ToDictionary(e => e.GetProperty("path").GetString()!);
        Assert.Equal("denied_by_rule", unsafeByPath["../outside.txt"].GetProperty("status").GetString());
        Assert.Equal("denied_by_rule", unsafeByPath[".hidden.txt"].GetProperty("status").GetString());

        // 2. Backend mismatch (explicit opencode seat with writeScope)
        using var backendResp = await http.PostAsJsonAsync($"/api/v1/seats/{opencodeParent}/subagents/preflight", new
        {
            seatId = opencodeParent,
            taskCard = new
            {
                goal = "write",
                background = "check",
                readScope = "existing.txt",
                writeScope = "creatable.txt",
                acceptanceCriteria = "ok",
                stopConditions = "none"
            }
        }, token);
        backendResp.EnsureSuccessStatusCode();
        var backendJson = await backendResp.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.False(backendJson.GetProperty("supported").GetBoolean());
        Assert.Equal("opencode", backendJson.GetProperty("selectedBackend").GetString());
        Assert.Equal(opencodeParent, backendJson.GetProperty("targetSeatId").GetString());
        Assert.Equal("workspace.apply", backendJson.GetProperty("missingCapability").GetString());

        // 3. Read-only direct seat cannot satisfy workspace.apply
        using var roResp = await http.PostAsJsonAsync($"/api/v1/seats/{directFull}/subagents/preflight", new
        {
            seatId = directReadOnly,
            taskCard = new
            {
                goal = "write",
                background = "check",
                readScope = "none",
                writeScope = "creatable.txt",
                acceptanceCriteria = "ok",
                stopConditions = "none"
            }
        }, token);
        roResp.EnsureSuccessStatusCode();
        var roJson = await roResp.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.False(roJson.GetProperty("supported").GetBoolean());
        Assert.Equal("direct-model", roJson.GetProperty("selectedBackend").GetString());
        Assert.Equal(directReadOnly, roJson.GetProperty("targetSeatId").GetString());
        Assert.Equal("workspace.apply", roJson.GetProperty("missingCapability").GetString());

        // 4. Unknown capability
        using var capResp = await http.PostAsJsonAsync($"/api/v1/seats/{directFull}/subagents/preflight", new
        {
            taskCard = new
            {
                goal = "cap",
                background = "check",
                readScope = "existing.txt",
                writeScope = "none",
                acceptanceCriteria = "ok",
                stopConditions = "none",
                requiredCapabilities = new[] { "unregistered.cap" }
            }
        }, token);
        capResp.EnsureSuccessStatusCode();
        var capJson = await capResp.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.False(capJson.GetProperty("supported").GetBoolean());
        Assert.Equal("unregistered.cap", capJson.GetProperty("missingCapability").GetString());

        // 5. Valid preflight returns supported=true with creatable write target
        using var okResp = await http.PostAsJsonAsync($"/api/v1/seats/{directFull}/subagents/preflight", new
        {
            taskCard = new
            {
                goal = "valid",
                background = "check",
                readScope = "existing.txt",
                writeScope = "creatable.txt",
                acceptanceCriteria = "ok",
                stopConditions = "none"
            }
        }, token);
        okResp.EnsureSuccessStatusCode();
        var okJson = await okResp.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.True(okJson.GetProperty("supported").GetBoolean());
        Assert.Equal("direct-model", okJson.GetProperty("selectedBackend").GetString());
        Assert.True(!okJson.TryGetProperty("missingCapability", out var mc) || mc.ValueKind == JsonValueKind.Null);

        // Verify zero side effects: no files created, no seats created, no leases, no dispatches, no LLM calls
        Assert.Equal(0, llmCalls);
        Assert.Equal(initialSeatsCount, store.ListSeats().Count);
        Assert.Equal(initialFiles, Directory.GetFiles(_projectDir, "*", SearchOption.AllDirectories).Order().ToArray());
        Assert.Empty(gateway.ListSubagentAttempts(ws));
        var leaseDir = Path.Combine(_projectDir, ".bdtool", "leases");
        Assert.False(Directory.Exists(leaseDir) && Directory.GetFiles(leaseDir).Length > 0);
    }

    [Theory]
    [InlineData("whitespaceZeroExit", 0, "\n", null, "提前结束")]
    [InlineData("partialCrash", 1, "partial preamble", null, "exited with code 1")]
    [InlineData("cancelledStopReason", 0, "", "cancelled", "stopReason=cancelled")]
    public async Task Stage39_OpenCodeAcpAdapter_PrematureExitOrEmptyStop_FailsVisiblyInsteadOfSilentCompletion(
        string scenario,
        int exitCode,
        string chunkText,
        string? stopReason,
        string expectedErrorSubstring)
    {
        var mockScript = Path.Combine(_projectDir, $"mock-oc-{scenario}.mjs");
        var mockCmd = Path.Combine(_projectDir, $"mock-oc-{scenario}.cmd");
        var scriptBody = """
            import readline from 'node:readline';
            if (process.argv.includes('models')) { console.log('test/model'); process.exit(0); }
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on('line', (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              if (msg.method === 'initialize') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { protocolVersion: 1 } }));
                return;
              }
              if (msg.method === 'session/new') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { sessionId: 'ses-oc-fail-1' } }));
                return;
              }
              if (msg.method === 'session/set_model') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: {} }));
                return;
              }
              if (msg.method === 'session/prompt') {
                const chunk = CHUNK_JSON;
                if (chunk) {
                  console.log(JSON.stringify({
                    jsonrpc: '2.0',
                    method: 'session/update',
                    params: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: chunk } }
                  }));
                }
                const stopReason = STOP_REASON_JSON;
                if (stopReason !== null) {
                  console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { stopReason } }));
                } else {
                  console.error('opencode simulated crash tail');
                  process.exit(EXIT_CODE);
                }
              }
            });
            """
            .Replace("CHUNK_JSON", JsonSerializer.Serialize(chunkText), StringComparison.Ordinal)
            .Replace("STOP_REASON_JSON", stopReason is null ? "null" : JsonSerializer.Serialize(stopReason), StringComparison.Ordinal)
            .Replace("EXIT_CODE", exitCode.ToString(), StringComparison.Ordinal);
        File.WriteAllText(mockScript, scriptBody);
        File.WriteAllText(mockCmd, $"@echo off\r\nnode \"{mockScript}\" %*\r\n");

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            DataRoot = _dataDir,
            EditorProvider = "akio",
            CatalogPath = RepoPaths.CatalogFile
        });
        var profiles = new FileModelProfileStore(_dataDir);
        var service = new AgentWorkbenchService(
            profiles,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: new AgentSessionStore(),
            backendOptions: new WorkbenchBackendOptions { OpenCodeExecutablePath = mockCmd });
        using var gateway = CreateTestGateway(runtime, profiles, service);
        await gateway.StartAsync();
        using var http = CreateClient(gateway);
        var token = CancellationToken.None;
        var ws = await CreateWorkspaceAsync(http, token);
        using var seatResp = await http.PostAsJsonAsync("/api/v1/groups",
            new { workspaceId = ws, title = "OC Fail", provider = "opencode", instanceId = "opencode", model = "test/model" }, token);
        seatResp.EnsureSuccessStatusCode();
        var seatId = (await seatResp.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("seat").GetProperty("id").GetString()!;

        using var sendResp = await http.PostAsJsonAsync($"/api/v1/seats/{seatId}/messages",
            new { clientRequestId = "req-oc-" + scenario, prompt = "run long task" }, token);
        sendResp.EnsureSuccessStatusCode();

        JsonElement history = default;
        for (var i = 0; i < 60; i++)
        {
            history = await http.GetFromJsonAsync<JsonElement>($"/api/v1/seats/{seatId}/history", token);
            if (!history.GetProperty("seat").GetProperty("running").GetBoolean()
                && history.GetProperty("receipts").EnumerateArray().Any(r => r.GetProperty("state").GetString() is "failed" or "completed" or "cancelled"))
            {
                break;
            }
            await Task.Delay(50, token);
        }

        var receipt = history.GetProperty("receipts").EnumerateArray().Single(r => r.GetProperty("clientRequestId").GetString() == "req-oc-" + scenario);
        Assert.Equal("failed", receipt.GetProperty("state").GetString());
        Assert.Contains(expectedErrorSubstring, receipt.GetProperty("errorMessage").GetString() ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains(history.GetProperty("items").EnumerateArray(), item =>
            item.GetProperty("kind").GetString() == "systemNotice"
            && item.GetProperty("status").GetString() == "failed"
            && (item.GetProperty("text").GetString() ?? string.Empty).Contains(expectedErrorSubstring, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Stage39_DirectLlm_InternalTaskCanceled_ReportsFailureInsteadOfCancelled()
    {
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
            DisplayName = "TimeoutFixture",
            ModelId = "worker",
            BaseUrl = "https://mock.local/v1",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            ApiKey = "mock"
        });
        var service = new AgentWorkbenchService(
            profiles,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: new AgentSessionStore(),
            httpMessageHandler: new StubHttpMessageHandler((_, _) => throw new TaskCanceledException("Simulated upstream request timeout.")));
        using var gateway = CreateTestGateway(runtime, profiles, service);
        await gateway.StartAsync();
        using var http = CreateClient(gateway);
        var token = CancellationToken.None;
        var ws = await CreateWorkspaceAsync(http, token);
        var seatId = await CreateGroupSeatAsync(http, ws, "DirectTimeout", $"agg::{profile.Id}::worker", token);

        using var sendResp = await http.PostAsJsonAsync($"/api/v1/seats/{seatId}/messages",
            new { clientRequestId = "req-direct-timeout", prompt = "long task" }, token);
        sendResp.EnsureSuccessStatusCode();

        JsonElement history = default;
        for (var i = 0; i < 60; i++)
        {
            history = await http.GetFromJsonAsync<JsonElement>($"/api/v1/seats/{seatId}/history", token);
            if (!history.GetProperty("seat").GetProperty("running").GetBoolean()
                && history.GetProperty("receipts").EnumerateArray().Any(r => r.GetProperty("state").GetString() is "failed" or "completed" or "cancelled"))
            {
                break;
            }
            await Task.Delay(50, token);
        }

        var receipt = history.GetProperty("receipts").EnumerateArray().Single(r => r.GetProperty("clientRequestId").GetString() == "req-direct-timeout");
        Assert.Equal("failed", receipt.GetProperty("state").GetString());
        Assert.Contains("Simulated upstream request timeout.", receipt.GetProperty("errorMessage").GetString() ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains(history.GetProperty("items").EnumerateArray(), item =>
            item.GetProperty("kind").GetString() == "systemNotice"
            && item.GetProperty("status").GetString() == "failed");
    }

    [Theory]
    [InlineData(ModelProviderKind.Anthropic)]
    [InlineData(ModelProviderKind.Gemini)]
    public async Task Stage39_DirectLlm_MaxToolRounds_MergesSummaryInstructionWithoutConsecutiveUserTurns(ModelProviderKind kind)
    {
        var notePath = Path.Combine(_projectDir, "note.txt");
        File.WriteAllText(notePath, "verified-content");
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
            DisplayName = "LimitFixture",
            ModelId = "worker",
            BaseUrl = "https://mock.local/v1",
            ProviderKind = kind,
            ApiKey = "mock"
        });
        var capturedPayloads = new List<string>();
        var callIndex = 0;
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            capturedPayloads.Add(body);
            var idx = Interlocked.Increment(ref callIndex);
            if (kind == ModelProviderKind.Anthropic)
            {
                if (idx == 1)
                {
                    return SseResponse(
                        "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":10}}}\n\n" +
                        "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"tool_use\",\"id\":\"toolu_1\",\"name\":\"workspace__read\"}}\n\n" +
                        "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{\\\"relativePath\\\":\\\"note.txt\\\"}\"}}\n\n" +
                        "event: content_block_stop\ndata: {\"type\":\"content_block_stop\",\"index\":0}\n\n" +
                        "event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"tool_use\"},\"usage\":{\"output_tokens\":5}}\n\n" +
                        "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");
                }
                return SseResponse(
                    "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":20}}}\n\n" +
                    "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n" +
                    "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"总结完成。\"}}\n\n" +
                    "event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":5}}\n\n" +
                    "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");
            }

            if (idx == 1)
            {
                return SseResponse("data: {\"candidates\":[{\"content\":{\"parts\":[{\"functionCall\":{\"name\":\"workspace__read\",\"args\":{\"relativePath\":\"note.txt\"}}}]},\"finishReason\":\"STOP\"}]}\n\n");
            }
            return SseResponse("data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"总结完成。\"}]},\"finishReason\":\"STOP\"}]}\n\n");
        });

        var runner = new DirectLlmAgentRunner(
            profiles,
            new GatewayToolBridge(runtime.Catalog, runtime.Gateway),
            httpMessageHandler: handler,
            maxToolRounds: 1);
        var session = new AgentSessionRecord { SessionId = "ses-limit", ProjectPath = _projectDir, ProfileId = profile.Id };
        var assistantMsg = new AgentMessageRecord { MessageId = "msg-limit", Role = "assistant" };
        await runner.RunTurnAsync(
            session,
            new AgentTurnRequest { SessionId = session.SessionId, ProjectPath = _projectDir, Prompt = "读取 note.txt" },
            profile,
            assistantMsg,
            "turn-limit",
            _ => { },
            null,
            CancellationToken.None);

        Assert.Equal("总结完成。", assistantMsg.Content);
        Assert.Equal(2, capturedPayloads.Count);
        using var secondDoc = JsonDocument.Parse(capturedPayloads[1]);
        var arrayProp = kind == ModelProviderKind.Anthropic ? "messages" : "contents";
        var roles = secondDoc.RootElement.GetProperty(arrayProp).EnumerateArray()
            .Select(item => item.GetProperty("role").GetString()!)
            .ToList();
        for (var i = 1; i < roles.Count; i++)
        {
            Assert.NotEqual(roles[i - 1], roles[i]);
        }
    }

    [Fact]
    public void Stage39_CompactMessagesInLoop_CompactsSingleTurnToolChains()
    {
        var chatMessages = new JsonArray
        {
            new JsonObject { ["role"] = "system", ["content"] = "sys" },
            new JsonObject { ["role"] = "user", ["content"] = "initial goal" }
        };
        for (var i = 0; i < 6; i++)
        {
            chatMessages.Add(new JsonObject
            {
                ["role"] = "assistant",
                ["content"] = null,
                ["tool_calls"] = new JsonArray { new JsonObject { ["id"] = $"call_{i}", ["type"] = "function" } }
            });
            chatMessages.Add(new JsonObject
            {
                ["role"] = "tool",
                ["tool_call_id"] = $"call_{i}",
                ["content"] = $"result_{i}"
            });
        }

        Assert.True(DirectLlmAgentRunner.CompactMessagesInLoop(chatMessages, "openai_chat"));
        Assert.True(chatMessages.Count < 14);
        Assert.Equal("user", chatMessages[1]!["role"]!.GetValue<string>());
        Assert.Equal("assistant", chatMessages[2]!["role"]!.GetValue<string>());

        var responsesItems = new JsonArray
        {
            new JsonObject { ["role"] = "user", ["content"] = "initial goal" }
        };
        for (var i = 0; i < 6; i++)
        {
            responsesItems.Add(new JsonObject { ["type"] = "function_call", ["call_id"] = $"fc_{i}", ["name"] = "workspace__read" });
            responsesItems.Add(new JsonObject { ["type"] = "function_call_output", ["call_id"] = $"fc_{i}", ["output"] = $"out_{i}" });
        }

        Assert.True(DirectLlmAgentRunner.CompactMessagesInLoop(responsesItems, "openai_responses"));
        Assert.True(responsesItems.Count < 13);
        Assert.Equal("user", responsesItems[0]!["role"]!.GetValue<string>());
        Assert.Equal("function_call", responsesItems[1]!["type"]!.GetValue<string>());
    }

    private WorkbenchLoopbackGateway CreateTestGateway(BDToolRuntime runtime, FileModelProfileStore profiles, AgentWorkbenchService service)
    {
        WorkbenchWorkspaceServices ServicesFactory(string projectPath, string? providerId) => new()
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
            AgentWorkbench = service
        };
        return new WorkbenchLoopbackGateway(
            profiles,
            service,
            ServicesFactory,
            new WorkbenchGatewayOptions { Port = 0, DataRoot = _dataDir, StorageRoot = _storageDir, InitialProjectPath = _projectDir });
    }

    private static HttpClient CreateClient(WorkbenchLoopbackGateway gateway)
    {
        var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);
        return http;
    }

    private async Task<string> CreateWorkspaceAsync(HttpClient http, CancellationToken token)
    {
        using var resp = await http.PostAsJsonAsync("/api/v1/workspaces", new { rootPath = _projectDir, name = "Stage39" }, token);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("id").GetString()!;
    }

    private static async Task<string> CreateGroupSeatAsync(HttpClient http, string workspaceId, string title, string model, CancellationToken token)
    {
        using var resp = await http.PostAsJsonAsync("/api/v1/groups",
            new { workspaceId, title, provider = "direct", instanceId = "direct-model", model }, token);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("seat").GetProperty("id").GetString()!;
    }

    private static HttpResponseMessage SseResponse(string sse) =>
        new(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };

    private static HttpResponseMessage InspectionCompletion(string text)
    {
        var response = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } });
        return SseResponse("data: " + response + "\n\ndata: [DONE]\n\n");
    }

    private static HttpResponseMessage ThrowingSseResponse(string prefix) =>
        new(HttpStatusCode.OK) { Content = new StreamContent(new FaultingStream(Encoding.UTF8.GetBytes(prefix))) };

    private sealed class FaultingStream(byte[] prefix) : Stream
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

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset < prefix.Length)
            {
                var toCopy = Math.Min(buffer.Length, prefix.Length - _offset);
                prefix.AsMemory(_offset, toCopy).CopyTo(buffer);
                _offset += toCopy;
                return ValueTask.FromResult(toCopy);
            }
            throw new IOException("Simulated mid-stream socket disconnect.");
        }
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
