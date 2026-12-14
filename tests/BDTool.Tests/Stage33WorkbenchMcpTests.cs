using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Composition;
using BDTool.Contracts.Workbench;
using BDTool.Core.Workbench;
using BDTool.Orchestration.Workbench;
using BDTool.Tests.Support;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BDTool.Tests;

public sealed partial class Stage28FormationBindingAndParallelTests
{
    [Theory]
    [InlineData("subagent__status")]
    [InlineData("subagent__review_evidence")]
    [InlineData("subagent__list_seats")]
    [InlineData("subagent__create_seat")]
    [InlineData("subagent__collapse_seat")]
    public async Task Stage33WorkbenchMcp_SignedCallsAreBoundToTheTurnProjectToolAndNonce(string tool)
    {
        const string parent = "ses_fixture";
        var calls = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var scope = DirectLlmAgentRunner.BeginSubagentBridgeScope((request, _) =>
        {
            Interlocked.Increment(ref calls);
            if (tool is "subagent__collapse_seat" or "subagent__create_seat") Assert.Equal("fixture-seat", request.SeatId);
            else if (tool != "subagent__list_seats") Assert.Equal("fixture-dispatch", request.DispatchId);
            return Task.FromResult("{\"status\":\"running\"}");
        });
        await using var channel = new WorkbenchSubagentChannel(_projectDir, timeout.Token);
        channel.BindSession(parent);
        // Read only this fixture's fresh, delete-on-close credential, with compatible sharing on Windows.
        using var credential = new FileStream(channel.KeyFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var key = new byte[32];
        credential.ReadExactly(key);
        var signingKey = HMACSHA256.HashData(key, "bdtool-opencode-hook-v1"u8);
        var args = tool switch {
            "subagent__list_seats" => new JsonObject(),
            "subagent__create_seat" => new JsonObject { ["seatId"] = "fixture-seat", ["role"] = "implementer" },
            "subagent__collapse_seat" => new JsonObject { ["seatId"] = "fixture-seat" },
            _ => new JsonObject { ["dispatchId"] = "fixture-dispatch" }
        };
        if (tool == "subagent__review_evidence")
        {
            args["taskId"] = "task";
            args["attemptId"] = "attempt";
            args["requestId"] = "review";
            args["method"] = "read file";
            args["decision"] = "check complete";
            args["measuredValues"] = new JsonArray("value=1");
            args["files"] = new JsonArray(new JsonObject { ["path"] = "fixture.txt", ["sha256"] = new string('0', 64) });
        }

        JsonElement Ticket(string session = parent, string? name = null, string? nonce = "fresh", bool corrupt = false)
        {
            var body = new JsonObject { ["session"] = session, ["name"] = name ?? tool, ["args"] = args.DeepClone() };
            if (nonce is not null) body["nonce"] = nonce;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(body);
            var mac = HMACSHA256.HashData(signingKey, bytes);
            if (corrupt) mac[0] ^= 1;
            return JsonSerializer.SerializeToElement(new JsonObject
            {
                [WorkbenchSubagentChannel.ProofArgument] = Convert.ToBase64String(bytes) + "." + Convert.ToHexString(mac)
            });
        }

        Task<WorkbenchSubagentChannel.Reply> Call(JsonElement arguments, string metadata = "", string? project = null) =>
            WorkbenchSubagentChannel.InvokeAsync(channel.Port, key, project ?? _projectDir, metadata, tool, arguments, timeout.Token);

        async Task Rejected(string scenario, JsonElement arguments, string metadata = "", string? project = null)
        {
            var before = Volatile.Read(ref calls);
            var reply = await Call(arguments, metadata, project);
            Assert.True(reply.IsError, scenario);
            Assert.Equal("rejected", JsonNode.Parse(reply.Json)!["status"]!.GetValue<string>());
            Assert.Equal(before, Volatile.Read(ref calls));
        }

        var unsigned = JsonSerializer.SerializeToElement(args);
        var valid = Ticket();
        await Rejected("no identity", unsigned);
        await Rejected("missing nonce", Ticket(nonce: null));
        await Rejected("empty nonce", Ticket(nonce: ""));
        await Rejected("invalid MAC despite matching metadata", Ticket(corrupt: true), parent);
        await Rejected("foreign signed session", Ticket(session: "ses_other"));
        await Rejected("signed tool mismatch", Ticket(name: "subagent__wait"));
        await Rejected("conflicting metadata", valid, "ses_other");
        await Rejected("foreign project", valid, project: Path.Combine(_projectDir, "other"));

        Assert.False((await Call(valid)).IsError);
        Assert.Equal(1, Volatile.Read(ref calls));
        await Rejected("reused nonce", valid);
        if (DirectLlmAgentRunner.IsSeatTool(tool)) await Rejected("seat management requires signed parent", unsigned, parent);
        else
        {
            Assert.False((await Call(unsigned, parent)).IsError);
            Assert.Equal(2, Volatile.Read(ref calls));
        }
    }

    [Fact]
    public async Task Stage33WorkbenchMcp_StdioRoutesOnlyParentCallsAndCancelsWorker()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir, EditorProvider = "akio", DataRoot = _dataDir, CatalogPath = RepoPaths.CatalogFile
        });
        var profiles = new FileModelProfileStore(_dataDir);
        var profile = profiles.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Transport", ProviderKind = ModelProviderKind.OpenAiCompatible,
            BaseUrl = "https://mock.local/v1", ModelId = "transport-worker", ApiKey = "mock"
        });
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHttpMessageHandler(async (_, ct) =>
        {
            if (stopped.Task.IsCompleted) return InspectionCompletion("""{"unverified":["independent measurement","character scale"]}""");
            started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally { stopped.TrySetResult(); }
            throw new InvalidOperationException();
        });
        var service = new AgentWorkbenchService(profiles, runtime.Catalog, runtime.Gateway,
            sessionStore: new AgentSessionStore(), httpMessageHandler: handler);
        using var gateway = CreateTestGateway(runtime, profiles, service);
        await gateway.StartAsync();
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);
        var workspace = await CreateWorkspaceAsync(http);
        var model = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId);
        var parent = await CreateGroupSeatAsync(http, workspace, "parent", model);
        var other = await CreateGroupSeatAsync(http, workspace, "other", model);
        using var scope = DirectLlmAgentRunner.BeginSubagentBridgeScope((request, ct) => gateway.HandleSubagentToolFromTurnAsync(parent, request, ct));
        await using var channel = new WorkbenchSubagentChannel(_projectDir, token);
        channel.BindSession("ses_parent");
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            Arguments = [Path.Combine(AppContext.BaseDirectory, "bdtool-mcp.dll"), "--project", _projectDir],
            WorkingDirectory = _projectDir,
            EnvironmentVariables = new Dictionary<string, string?>
            {
                [WorkbenchSubagentChannel.PortVariable] = channel.Port.ToString(),
                [WorkbenchSubagentChannel.KeyFileVariable] = channel.KeyFile
            }
        });
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: token);
        var tools = (await client.ListToolsAsync(cancellationToken: token)).Where(t => t.Name.StartsWith("subagent__", StringComparison.Ordinal)).ToList();
        Assert.Equal(13, tools.Count);
        Assert.Contains(tools, t => t.Name == "subagent__create_seat");
        var finalSchema = tools.Single(t => t.Name == "subagent__finalize_review").JsonSchema;
        Assert.Equal(new[] { "dispatchId", "taskId", "attemptId", "requestId", "expectedReviewRevision", "acceptanceStatus", "checkResults" },
            finalSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
        var reviewSchema = tools.Single(t => t.Name == "subagent__review_evidence").JsonSchema;
        Assert.False(reviewSchema.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal("array", reviewSchema.GetProperty("properties").GetProperty("resolvedUnverifiedItemIds").GetProperty("type").GetString());
        Assert.Equal(new[] { "dispatchId", "taskId", "attemptId", "requestId", "method", "decision", "files", "measuredValues" },
            reviewSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
        Assert.False(reviewSchema.GetProperty("properties").GetProperty("files").GetProperty("items").GetProperty("additionalProperties").GetBoolean());
        var receipt = await Call("dispatch", new { prompt = "test", requestId = "stdio", @async = true });
        var id = receipt["dispatchId"]!.GetValue<string>();
        await started.Task.WaitAsync(token);
        Assert.Equal("rejected", (await Call("status", new { dispatchId = id }, null))["status"]!.GetValue<string>());
        Assert.Equal("rejected", (await Call("status", new { dispatchId = id }, "ses_native_child"))["status"]!.GetValue<string>());
        var foreign = await gateway.HandleSubagentToolFromTurnAsync(other, new("subagent__status", "", "", null, null, null, false, id, null, null), token);
        Assert.Equal("not_found", JsonNode.Parse(foreign)!["status"]!.GetValue<string>());
        Assert.Equal("running", (await Call("status", new { dispatchId = id }))["status"]!.GetValue<string>());
        var waiting = Call("wait", new { dispatchId = id, timeoutSeconds = 15 });
        Assert.Equal("cancelled", (await Call("cancel", new { dispatchId = id }))["status"]!.GetValue<string>());
        await stopped.Task.WaitAsync(token);
        var waited = await waiting;
        Assert.Equal("completed", waited["status"]!.GetValue<string>());
        Assert.Equal("cancelled", waited["results"]![0]!["status"]!.GetValue<string>());
        Assert.Single(gateway.ListSubagentAttempts(workspace));

        const string path = "review-fixture.txt";
        File.WriteAllText(Path.Combine(_projectDir, path), "4");
        var completed = await Call("dispatch", new { seatId = other, prompt = "report unverified field", requestId = "reviewable", @async = true });
        Assert.NotEqual(other, completed["seatId"]!.GetValue<string>());
        var dispatchId = completed["dispatchId"]!.GetValue<string>();
        await Call("wait", new { dispatchId });
        var taskId = completed["taskId"]!.GetValue<string>();
        var attemptId = completed["attemptId"]!.GetValue<string>();
        var identity = new { dispatchId, taskId, attemptId };
        var submission = JsonSerializer.SerializeToNode(new { dispatchId, taskId, attemptId, requestId = "measurement", method = "read fixture",
            files = new[] { new { path, sha256 = Convert.ToHexString(SHA256.HashData("4"u8)) } }, measuredValues = new[] { "fixture=4" },
            decision = "confirmed field", conclusion = "partial" })!.AsObject();
        Assert.Equal("rejected", (await Call("review_evidence", submission, "ses_native_child"))["status"]!.GetValue<string>());
        var forged = submission.DeepClone().AsObject();
        forged["reviewerSeatId"] = other;
        Assert.Equal("failed", (await Call("review_evidence", forged))["status"]!.GetValue<string>());
        var stale = submission.DeepClone().AsObject();
        stale["attemptId"] = "stale";
        Assert.Equal("failed", (await Call("review_evidence", stale))["status"]!.GetValue<string>());
        var before = await Call("inspect_review", identity);
        Assert.Empty(before["reviewEvidence"]!.AsArray());
        var unitItem = before["unverifiedHistory"]!.AsArray().Single(item => (string?)item!["text"] == "independent measurement")!;
        Assert.Equal("executorReport", (string?)unitItem["source"]);
        Assert.Equal("open", (string?)unitItem["status"]);
        var unknownItem = submission.DeepClone();
        unknownItem["resolvedUnverifiedItemIds"] = new JsonArray(new string('0', 64));
        Assert.Equal("failed", (string?)(await Call("review_evidence", unknownItem))["status"]);
        submission["resolvedUnverifiedItemIds"] = new JsonArray((string?)unitItem["id"]);
        for (var retry = 0; retry < 2; retry++)
        {
            var recorded = await Call("review_evidence", submission);
            Assert.Equal("recorded", recorded["status"]!.GetValue<string>());
            Assert.Equal("independent", recorded["acceptanceMode"]!.GetValue<string>());
            Assert.Equal(parent, recorded["nextResponsibleSeatId"]!.GetValue<string>());
            Assert.Null(recorded["reviewEvidence"]);
        }
        var inspected = await Call("inspect_review", identity);
        Assert.Equal("pending", inspected["acceptanceStatus"]!.GetValue<string>());
        Assert.Equal("partial", inspected["reviewStatus"]!.GetValue<string>());
        Assert.Equal("current", inspected["fingerprintBasis"]!.GetValue<string>());
        Assert.Empty(inspected["checkResults"]!.AsArray());
        Assert.Equal(2, inspected["unverifiedItems"]!.AsArray().Count);
        var history = inspected["unverifiedHistory"]!.AsArray();
        Assert.Equal("resolved", (string?)history[0]!["status"]);
        Assert.Equal("measurement", (string?)Assert.Single(history[0]!["reviewRequestIds"]!.AsArray()));
        Assert.Equal("open", (string?)history[1]!["status"]);
        submission.Remove("resolvedUnverifiedItemIds");
        Assert.Equal("failed", (string?)(await Call("review_evidence", submission))["status"]);
        Assert.Equal("match", inspected["evidenceStatus"]!.GetValue<string>());
        var entry = Assert.Single(inspected["reviewEvidence"]!.AsArray());
        Assert.Equal(parent, entry!["reviewerSeatId"]!.GetValue<string>());
        Assert.Equal("fixture=4", entry["measuredValues"]![0]!.GetValue<string>());
        var worker = await Call("status", new { dispatchId });
        Assert.Equal(new[] { "independent measurement", "character scale" }, worker["unverified"]!.AsArray().Select(item => (string?)item));
        File.WriteAllText(Path.Combine(_projectDir, path), "5");
        Assert.Equal("stale", (string?)(await Call("inspect_review", identity))["unverifiedHistory"]![0]!["status"]);
        Assert.Null(worker["reviewEvidence"]);
        Assert.Equal("failed", (await Call("inspect_review", new { dispatchId, attemptId, taskId = "other" }))["status"]!.GetValue<string>());

        var final = new { dispatchId, taskId, attemptId, requestId = "final-a", expectedReviewRevision = (string?)inspected["reviewRevision"],
            acceptanceStatus = "passed", checkResults = new[] { "confirmed fixture=4" } };
        Assert.Equal("rejected", (await Call("finalize_review", final, "ses_native_child"))["status"]!.GetValue<string>());
        Assert.Equal("failed", (await Call("finalize_review", final))["status"]!.GetValue<string>());
        File.WriteAllText(Path.Combine(_projectDir, path), "4");
        Assert.Equal("passed", (await Call("finalize_review", final))["acceptanceStatus"]!.GetValue<string>());
        File.Delete(Path.Combine(_projectDir, path));
        var invalidated = await Call("inspect_review", identity);
        Assert.Equal("pending", invalidated["reviewStatus"]!.GetValue<string>());
        Assert.Contains("重新实测", invalidated["nextAction"]!.GetValue<string>());
        File.WriteAllText(Path.Combine(_projectDir, path), "5");
        submission["requestId"] = "fixture-b";
        submission["files"]![0]!["sha256"] = Convert.ToHexString(SHA256.HashData("5"u8));
        submission["conclusion"] = "passed";
        var measuredB = await Call("review_evidence", submission);
        Assert.Equal("passed", (string?)measuredB["acceptanceStatus"]);
        Assert.False((bool)measuredB["finalAcceptanceCurrent"]!);
        Assert.Equal("passed", (string?)measuredB["reviewStatus"]);
        Assert.Equal("pending", (string?)measuredB["currentAcceptanceStatus"]);
        Assert.Contains("finalize_review", (string?)measuredB["nextAction"]);
        var staleRequest = JsonSerializer.SerializeToNode(final)!;
        staleRequest["requestId"] = "late-a";
        Assert.Equal("failed", (string?)(await Call("finalize_review", staleRequest))["status"]);
        var fresh = JsonSerializer.SerializeToNode(final)!;
        fresh["expectedReviewRevision"] = (string?)measuredB["reviewRevision"];
        fresh["requestId"] = "decision-b";
        fresh["acceptanceStatus"] = "rejected";
        var rejected = await Call("finalize_review", fresh);
        Assert.Contains("return", (string?)rejected["nextAction"]);
        Assert.Equal(parent, (string?)rejected["nextResponsibleSeatId"]);
        var replayed = await Call("finalize_review", final);
        Assert.Equal((string?)rejected["reviewRevision"], (string?)replayed["reviewRevision"]);
        Assert.Equal("rejected", (string?)replayed["acceptanceStatus"]);
        fresh["acceptanceStatus"] = "passed";
        Assert.Equal("failed", (string?)(await Call("finalize_review", fresh))["status"]);
        submission["requestId"] = "reject-b";
        submission["conclusion"] = "rejected";
        var supplementalRejection = await Call("review_evidence", submission);
        Assert.Contains("补证", (string?)supplementalRejection["acceptanceReason"]);
        Assert.Contains("return", (string?)supplementalRejection["nextAction"]);
        Assert.Equal(parent, (string?)supplementalRejection["nextResponsibleSeatId"]);
        fresh["expectedReviewRevision"] = (string?)supplementalRejection["reviewRevision"];
        fresh["requestId"] = "final-b";
        var concurrent = fresh.DeepClone();
        concurrent["requestId"] = "concurrent-b";
        var decisions = await Task.WhenAll(Call("finalize_review", fresh), Call("finalize_review", concurrent));
        var approved = Assert.Single(decisions, reply => (string?)reply["status"] == "recorded");
        Assert.Single(decisions, reply => (string?)reply["status"] == "failed");
        Assert.Equal("passed", (string?)approved["currentAcceptanceStatus"]);
        Assert.True((bool)approved["finalAcceptanceCurrent"]!);
        Assert.Null(approved["nextResponsibleSeatId"]);

        async Task<JsonNode> Call(string name, object args, string? session = "ses_parent")
        {
            var reply = await client.CallToolAsync(new CallToolRequestParams
            {
                Name = "subagent__" + name,
                Arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(args)),
                Meta = session is null ? null : new JsonObject { ["ai.opencode/sessionID"] = session }
            }, token);
            return JsonNode.Parse(Assert.IsType<TextContentBlock>(Assert.Single(reply.Content)).Text)!;
        }
    }
}
