using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BDTool.Composition;
using BDTool.Contracts.Workbench;
using BDTool.Core.Workbench;
using BDTool.Orchestration.Workbench;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed partial class Stage28FormationBindingAndParallelTests
{
    [Theory]
    [InlineData(ModelProviderKind.OpenAiCompatible, "http503", true)]
    [InlineData(ModelProviderKind.OpenAiCompatible, "http500Text", false)]
    [InlineData(ModelProviderKind.OpenAiCompatible, "afterTransient", false)]
    [InlineData(ModelProviderKind.OpenAiCompatible, "chat", true)]
    [InlineData(ModelProviderKind.OpenAiCompatible, "chatCompletionUsage", false)]
    [InlineData(ModelProviderKind.OpenAiCompatible, "chatCost", false)]
    [InlineData(ModelProviderKind.OpenAiCompatible, "chatZeroUsage", true)]
    [InlineData(ModelProviderKind.OpenAiCompatible, "partialTool", false)]
    [InlineData(ModelProviderKind.OpenAiCompatible, "toolError", false)]
    [InlineData(ModelProviderKind.OpenAiCompatible, "text", false)]
    [InlineData(ModelProviderKind.OpenAiCompatible, "otherError", false)]
    [InlineData(ModelProviderKind.OpenAiResponses, "responses", true)]
    [InlineData(ModelProviderKind.OpenAiResponses, "responsesTopUsage", false)]
    [InlineData(ModelProviderKind.OpenAiResponses, "responsesNestedUsage", false)]
    [InlineData(ModelProviderKind.OpenAiResponses, "flatError", true)]
    [InlineData(ModelProviderKind.OpenAiResponses, "partialOutput", false)]
    [InlineData(ModelProviderKind.Anthropic, "anthropic", true)]
    [InlineData(ModelProviderKind.Anthropic, "anthropicStartUsage", false)]
    [InlineData(ModelProviderKind.Anthropic, "anthropicErrorUsage", false)]
    [InlineData(ModelProviderKind.Anthropic, "http529Usage", false)]
    [InlineData(ModelProviderKind.Anthropic, "http529", true)]
    [InlineData(ModelProviderKind.Anthropic, "thinking", false)]
    public async Task Stage37_OnlyFirstProviderOverloadWithoutOutputMarksReceiptAndJournal(ModelProviderKind kind, string channel, bool eligible)
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions { ProjectPath = _projectDir, DataRoot = _dataDir,
            EditorProvider = "akio", CatalogPath = RepoPaths.CatalogFile });
        var profiles = new FileModelProfileStore(_dataDir);
        var profile = profiles.SaveProfile(new ModelProfileSaveRequest { DisplayName = "Overload fixture", ModelId = "worker",
            BaseUrl = "https://mock.local/v1", ProviderKind = kind, ApiKey = "mock" });
        const string code = "provider_overloaded_before_output";
        const string error = "data: {\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\"}}\n\n";
        var requests = 0;
        var service = new AgentWorkbenchService(profiles, runtime.Catalog, runtime.Gateway, sessionStore: new AgentSessionStore(),
            httpMessageHandler: new StubHttpMessageHandler((_, _) =>
            {
                requests++;
                var response = channel switch
                {
                    "http503" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = JsonContent.Create(new { error = new { code = "model_overloaded" } }) },
                    "http500Text" => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("model_overloaded") },
                    "http529" => new HttpResponseMessage((HttpStatusCode)529),
                    "http529Usage" => new HttpResponseMessage((HttpStatusCode)529) { Content = JsonContent.Create(new { usage = new { input_tokens = 2 } }) },
                    "afterTransient" when requests == 1 => new HttpResponseMessage(HttpStatusCode.BadGateway),
                    "afterTransient" or "chat" or "anthropic" => SseResponse(error),
                    "chatCompletionUsage" => SseResponse("data: {\"choices\":[],\"usage\":{\"completion_tokens\":1}}\n\n" + error),
                    "chatCost" => SseResponse("data: {\"choices\":[],\"usage\":{\"cost_usd\":0.0001}}\n\n" + error),
                    "chatZeroUsage" => SseResponse("data: {\"choices\":[],\"usage\":{\"completion_tokens\":0,\"cost_usd\":0}}\n\n" + error),
                    "partialTool" => SseResponse("data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0}]}}]}\n\n" + error),
                    "toolError" when requests == 1 => SseResponse("data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call-1\",\"function\":{\"name\":\"provider_overloaded_before_output\",\"arguments\":\"{}\"}}]}}]}\n\ndata: [DONE]\n\n"),
                    "toolError" => SseResponse(error),
                    "text" => InspectionCompletion(error + code),
                    "otherError" => SseResponse("data: {\"error\":{\"code\":\"invalid_request_error\",\"message\":\"provider_overloaded_before_output\"}}\n\n"),
                    "responses" => SseResponse("data: {\"type\":\"response.failed\",\"response\":{\"output\":[],\"error\":{\"code\":\"server_is_overloaded\"}}}\n\n"),
                    "flatError" => SseResponse("data: {\"type\":\"error\",\"code\":\"model_overloaded\"}\n\n"),
                    "responsesTopUsage" => SseResponse("data: {\"type\":\"error\",\"code\":\"model_overloaded\",\"usage\":{\"total_tokens\":5}}\n\n"),
                    "responsesNestedUsage" => SseResponse("data: {\"type\":\"response.failed\",\"response\":{\"error\":{\"code\":\"model_overloaded\"},\"usage\":{\"output_tokens_details\":{\"reasoning_tokens\":1}}}}\n\n"),
                    "anthropicStartUsage" => SseResponse("data: {\"type\":\"message_start\",\"message\":{\"content\":[],\"usage\":{\"cache_read_input_tokens\":10}}}\n\n" + error),
                    "anthropicErrorUsage" => SseResponse("data: {\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\"},\"usage\":{\"output_tokens\":1}}\n\n"),
                    "partialOutput" => SseResponse("data: {\"type\":\"response.failed\",\"response\":{\"output\":[{\"type\":\"function_call\"}],\"error\":{\"code\":\"server_is_overloaded\"}}}\n\n"),
                    "thinking" => SseResponse("data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"partial\"}}\n\n" + error),
                    _ => throw new ArgumentOutOfRangeException(nameof(channel))
                };
                return Task.FromResult(response);
            }));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        string workspace;
        void AssertCode(JsonElement element) => Assert.Equal(eligible ? code : null,
            element.TryGetProperty("failureCode", out var field) ? field.GetString() : null);
        using (var gateway = CreateTestGateway(runtime, profiles, service))
        {
            await gateway.StartAsync();
            using var http = new HttpClient { BaseAddress = gateway.BaseUri };
            http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);
            workspace = await CreateWorkspaceAsync(http);
            var caller = await CreateGroupSeatAsync(http, workspace, "parent", WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId));
            File.WriteAllText(Path.Combine(_projectDir, "input.txt"), "fixture");
            var request = new DirectLlmAgentRunner.SubagentToolRequest("subagent__dispatch", "", "inspect", null, null, null, false,
                null, null, null, RequestId: "provider-boundary", FreshContext: true,
                TaskCardJson: """{"goal":"inspect","background":"fixture","readScope":"input.txt","writeScope":"none","acceptanceCriteria":"inspect","stopConditions":"missing"}""");
            var result = JsonSerializer.Deserialize<JsonElement>(await gateway.HandleSubagentToolFromTurnAsync(caller, request, token));
            Assert.Equal(channel == "text" ? "completed" : "failed", result.GetProperty("status").GetString());
            AssertCode(result);
            if (channel == "otherError") Assert.Equal(code, result.GetProperty("error").GetString());
            var history = await http.GetFromJsonAsync<JsonElement>($"/api/v1/seats/{result.GetProperty("seatId").GetString()}/history", token);
            AssertCode(Assert.Single(history.GetProperty("receipts").EnumerateArray(), r => r.GetProperty("turnId").GetString() == result.GetProperty("turnId").GetString()));
            if (!eligible && channel != "text")
            {
                var args = JsonSerializer.SerializeToElement(new { dispatchIds = new[] { result.GetProperty("dispatchId").GetString() },
                    nextBatch = new[] { new { requestId = "follow", taskCard = JsonSerializer.Deserialize<JsonElement>(request.TaskCardJson!) } } });
                var first = gateway.RegisterBatchHandoff(caller, args).GetProperty("firstBatch")[0];
                Assert.Equal(channel switch { "http503" => 503, "http500Text" => 500, "http529" or "http529Usage" => 529, _ => 200 }, first.GetProperty("upstreamHttpStatus").GetInt32());
                Assert.Equal(channel switch { "http500Text" => "http_error", "otherError" => "stream_error", "afterTransient" => "overload_after_prior_request",
                    _ => "overload_output_possible" }, first.GetProperty("upstreamStage").GetString());
                Assert.False(first.GetProperty("retryable").GetBoolean());
                Assert.False(string.IsNullOrWhiteSpace(first.GetProperty("recoveryAction").GetString()));
                Assert.False(string.IsNullOrWhiteSpace(first.GetProperty("noRetryReason").GetString()));
            }
        }
        using var restored = CreateTestGateway(runtime, profiles, service);
        await restored.StartAsync();
        AssertCode(Assert.Single(restored.ListSubagentAttempts(workspace)));
        Assert.Equal(channel is "afterTransient" or "toolError" ? 2 : 1, requests);
    }
}
