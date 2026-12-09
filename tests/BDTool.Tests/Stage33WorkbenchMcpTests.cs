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
    [Fact]
    public async Task Stage33WorkbenchMcp_SignedCallsAreBoundToTheTurnProjectToolAndNonce()
    {
        const string parent = "ses_fixture", status = "subagent__status";
        var calls = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var scope = DirectLlmAgentRunner.BeginSubagentBridgeScope((request, _) =>
        {
            Interlocked.Increment(ref calls);
            Assert.Equal("fixture-dispatch", request.DispatchId);
            return Task.FromResult("{\"status\":\"running\"}");
        });
        await using var channel = new WorkbenchSubagentChannel(_projectDir, timeout.Token);
        channel.BindSession(parent);
        // Read only this fixture's fresh, delete-on-close credential, with compatible sharing on Windows.
        using var credential = new FileStream(channel.KeyFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var key = new byte[32];
        credential.ReadExactly(key);
        var signingKey = HMACSHA256.HashData(key, "bdtool-opencode-hook-v1"u8);
        var args = new JsonObject { ["dispatchId"] = "fixture-dispatch" };

        JsonElement Ticket(string session = parent, string name = status, string? nonce = "fresh", bool corrupt = false)
        {
            var body = new JsonObject { ["session"] = session, ["name"] = name, ["args"] = args.DeepClone() };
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
            WorkbenchSubagentChannel.InvokeAsync(channel.Port, key, project ?? _projectDir, metadata, status, arguments, timeout.Token);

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
        Assert.False((await Call(unsigned, parent)).IsError);
        Assert.Equal(2, Volatile.Read(ref calls));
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
        Assert.Equal(4, (await client.ListToolsAsync(cancellationToken: token)).Count(t => t.Name.StartsWith("subagent__", StringComparison.Ordinal)));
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
