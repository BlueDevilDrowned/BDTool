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
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BDTool.Tests;

public sealed partial class Stage28FormationBindingAndParallelTests
{
    [Fact]
    public async Task Stage36_ParentStdioRegistrationIsVisibleOverAuthenticatedReadOnlyHttp()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        File.WriteAllText(Path.Combine(_projectDir, "sample.txt"), "4");
        var card = new { goal = "read", background = "fixture", readScope = "sample.txt", writeScope = "none",
            acceptanceCriteria = "compare", stopConditions = "missing" };
        var registered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions { ProjectPath = _projectDir, DataRoot = _dataDir, CatalogPath = RepoPaths.CatalogFile });
        var profiles = new FileModelProfileStore(_dataDir);
        var profile = profiles.SaveProfile(new ModelProfileSaveRequest { DisplayName = "Transport", ModelId = "parent",
            BaseUrl = "https://mock.local/v1", ProviderKind = ModelProviderKind.OpenAiCompatible, ApiKey = "mock" });
        var invoked = 0;
        JsonNode? original = null;
        int reviewRound = 0;
        var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            if (Interlocked.Increment(ref invoked) != 1)
            {
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                var messages = body.GetProperty("messages").EnumerateArray();
                if (!messages.Any(m => m.GetProperty("role").GetString() == "user" && m.GetProperty("content").ToString().Contains("批次交接 handoff-")))
                    return InspectionCompletion("sample=4");
                var identity = new { dispatchId = (string?)original!["dispatchId"], taskId = (string?)original["taskId"], attemptId = (string?)original["attemptId"] };
                switch (Interlocked.Increment(ref reviewRound))
                {
                    case 1: return ToolCallSse("inspect", "subagent__inspect_review", JsonSerializer.Serialize(identity));
                    case 2:
                        var revision = JsonNode.Parse(ReadLastToolMessage(body))!["reviewRevision"];
                        return ToolCallSse("accept", "subagent__finalize_review", JsonSerializer.Serialize(new { identity.dispatchId, identity.taskId, identity.attemptId,
                            expectedReviewRevision = revision, requestId = "accepted", acceptanceStatus = "passed", checkResults = new[] { "sample=4" } }));
                    case 3: return ToolCallSse("confirm", "subagent__review_handoff", JsonSerializer.Serialize(new { handoffId = await registered.Task }));
                    default: return InspectionCompletion("reviewed");
                }
            }
            try
            {
                // Construct the real MCP transport inside the active model turn, exactly where the OpenCode adapter inherits the bridge.
                await using var channel = new WorkbenchSubagentChannel(_projectDir, ct);
                channel.BindSession("ses_parent");
                using var credential = new FileStream(channel.KeyFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var key = new byte[32];
                credential.ReadExactly(key);
                var signer = HMACSHA256.HashData(key, "bdtool-opencode-hook-v1"u8);
                var transport = new StdioClientTransport(new StdioClientTransportOptions
                {
                    Command = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
                    Arguments = [Path.Combine(AppContext.BaseDirectory, "bdtool-mcp.dll"), "--project", _projectDir], WorkingDirectory = _projectDir,
                    EnvironmentVariables = new Dictionary<string,string?> { [WorkbenchSubagentChannel.PortVariable] = channel.Port.ToString(), [WorkbenchSubagentChannel.KeyFileVariable] = channel.KeyFile }
                });
                await using var mcp = await McpClient.CreateAsync(transport, cancellationToken: ct);
                async Task<JsonNode> Call(string name, object args, string? session = "ses_parent", bool sign = true)
                {
                    name = "subagent__" + name;
                    if (sign)
                    {
                        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { session, name, nonce = Guid.NewGuid().ToString("N"), args });
                        args = new Dictionary<string,string> { [WorkbenchSubagentChannel.ProofArgument] = Convert.ToBase64String(bytes) + "." + Convert.ToHexString(HMACSHA256.HashData(signer, bytes)) };
                    }
                    var reply = await mcp.CallToolAsync(new CallToolRequestParams { Name = name,
                        Arguments = JsonSerializer.SerializeToElement(args).Deserialize<Dictionary<string, JsonElement>>(),
                        Meta = new JsonObject { ["ai.opencode/sessionID"] = "ses_parent" } }, ct);
                    return JsonNode.Parse(Assert.IsType<TextContentBlock>(Assert.Single(reply.Content)).Text)!;
                }
                var first = await Call("dispatch", new { requestId = "first", prompt = "read", taskCard = card, @async = true });
                original = first;
                var payload = new { dispatchIds = new[] { (string?)first["dispatchId"] }, nextBatch = new[] { new { requestId = "next", taskCard = card } } };
                Assert.Equal("rejected", (string?)(await Call("register_handoff", payload, sign: false))["status"]);
                Assert.Equal("rejected", (string?)(await Call("register_handoff", payload, "ses_child"))["status"]);
                var forged = JsonSerializer.SerializeToNode(payload)!.AsObject();
                forged["reviewerSeatId"] = "forged";
                Assert.Equal("failed", (string?)(await Call("register_handoff", forged))["status"]);
                var record = await Call("register_handoff", payload);
                Assert.True(record["handoffId"] != null, record.ToJsonString());
                var handoffId = (string)record["handoffId"]!;
                Assert.Equal(handoffId, (string?)(await Call("register_handoff", payload))["handoffId"]);
                var inspected = await Call("inspect_handoff", new { handoffId });
                Assert.Equal(handoffId, (string?)inspected["handoffId"]);
                Assert.Equal("unavailable", (string?)inspected["nextBatch"]![0]!["acceptanceBasis"]);
                Assert.Null(inspected["nextBatch"]![0]!["currentAcceptanceStatus"]);
                Assert.Equal("failed", (string?)(await Call("review_handoff", new { handoffId }))["status"]);
                registered.SetResult(handoffId);
                await finish.Task.WaitAsync(ct);
            }
            catch (Exception e) { registered.TrySetException(e); throw; }
            return InspectionCompletion("registered");
        });
        var service = new AgentWorkbenchService(profiles, runtime.Catalog, runtime.Gateway, sessionStore: new AgentSessionStore(), httpMessageHandler: handler);
        using var gateway = CreateTestGateway(runtime, profiles, service);
        await gateway.StartAsync();
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        using var anonymous = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);
        var ws = await CreateWorkspaceAsync(http);
        var model = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId);
        var parent = await CreateGroupSeatAsync(http, ws, "parent", model);
        var other = await CreateGroupSeatAsync(http, ws, "other", model);
        var route = $"/api/v1/seats/{parent}/handoffs";
        using var start = await http.PostAsJsonAsync($"/api/v1/seats/{parent}/messages", new { clientRequestId = "parent", prompt = "register" }, token);
        start.EnsureSuccessStatusCode();
        try
        {
            var id = await registered.Task.WaitAsync(token);
            var detail = route + "/" + id;
            var list = await http.GetFromJsonAsync<JsonElement>(route, token);
            Assert.Equal(id, Assert.Single(list.GetProperty("items").EnumerateArray()).GetProperty("handoffId").GetString());
            Assert.Equal(parent, (await http.GetFromJsonAsync<JsonElement>(detail, token)).GetProperty("reviewerSeatId").GetString());
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(detail, token)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/v1/seats/{other}/handoffs/{id}", token)).StatusCode);
            foreach (var url in new[] { route, detail, detail + "/review" })
                Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsJsonAsync(url, new { handoffId = id }, token)).StatusCode);
        }
        finally { finish.TrySetResult(); }
        var detailUrl = route + "/" + await registered.Task;
        while (true)
        {
            var detail = await http.GetFromJsonAsync<JsonElement>(detailUrl, token);
            var state = detail.GetProperty("state").GetString();
            Assert.True(state != "paused", detail.GetRawText());
            if (state == "completed")
            {
                Assert.NotNull(detail.GetProperty("nextBatch")[0].GetProperty("dispatchId").GetString());
                Assert.Equal(4, reviewRound);
                break;
            }
            await Task.Delay(25, token);
        }
    }
}
