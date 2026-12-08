using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Composition;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Jobs;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Plugins;
using BDTool.Contracts.Workbench;
using BDTool.Core.Plugins;
using BDTool.Core.Unity;
using BDTool.Core.Workbench;
using BDTool.Orchestration.Plugins;
using BDTool.Orchestration.Workbench;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class Stage29PersonalWorkbenchAndGatewayTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _projectDir;
    private readonly string _nonUnityDir;
    private readonly string _dataDir;
    private readonly string _storageDir;
    private readonly string _webDir;

    public Stage29PersonalWorkbenchAndGatewayTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "BDTool_Stage29_" + Guid.NewGuid().ToString("N")[..8]);
        _projectDir = Path.Combine(_rootDir, "unity-project");
        _nonUnityDir = Path.Combine(_rootDir, "code-project");
        _dataDir = Path.Combine(_rootDir, "data");
        _storageDir = Path.Combine(_rootDir, "storage");
        _webDir = Path.Combine(_rootDir, "web");

        Directory.CreateDirectory(Path.Combine(_projectDir, "Assets", "Scripts"));
        Directory.CreateDirectory(Path.Combine(_projectDir, "ProjectSettings"));
        File.WriteAllText(Path.Combine(_projectDir, "Assets", "Scripts", "Stage29Sample.cs"), "public class Stage29Sample {}\n");
        File.WriteAllText(Path.Combine(_projectDir, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.6.0f1\n");
        File.WriteAllText(Path.Combine(_projectDir, "AGENTS.md"), "# Project Rule\nAlways verify scripts after edits.\n");

        Directory.CreateDirectory(Path.Combine(_projectDir, ".agents", "skills", "unity-audit"));
        File.WriteAllText(
            Path.Combine(_projectDir, ".agents", "skills", "unity-audit", "SKILL.md"),
            "---\nname: unity-audit\ndescription: Inspect Unity scenes and console safely.\n---\nBody\n");

        Directory.CreateDirectory(_nonUnityDir);
        File.WriteAllText(Path.Combine(_nonUnityDir, "README.md"), "Plain code workspace\n");

        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(_storageDir);
        Directory.CreateDirectory(_webDir);
        File.WriteAllText(Path.Combine(_webDir, "index.html"), "<!doctype html><html><body>ok</body></html>");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_rootDir))
            {
                Directory.Delete(_rootDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task OperationsFind_SupportsBilingualSynonyms_AndOnlyPrimaryIncludesSchema()
    {
        var runtime = CreateRuntime(_projectDir);

        var result = Assert.IsType<OperationResult<OperationsFindData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = "operations.find",
                ProjectPath = _projectDir,
                InputJson = """{"query":"场景","limit":4}"""
            }, NewActivity("s29-find"), CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.True(result.Data.TotalMatched >= 1);
        Assert.NotEmpty(result.Data.Matches);
        Assert.True(result.Data.Matches[0].IsPrimaryMatch);
        Assert.False(string.IsNullOrWhiteSpace(result.Data.Matches[0].InputSchemaJson));
        Assert.Contains("scene", result.Data.Matches[0].Id, StringComparison.OrdinalIgnoreCase);

        for (var i = 1; i < result.Data.Matches.Count; i++)
        {
            Assert.False(result.Data.Matches[i].IsPrimaryMatch);
            Assert.Null(result.Data.Matches[i].InputSchemaJson);
        }

        Assert.NotNull(result.Next);
        Assert.Contains("operations.invoke", result.Next!.Command, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OperationsInvoke_And_InputValidationNeeds_WorkThroughGateway()
    {
        var runtime = CreateRuntime(_projectDir);

        // 1. Unknown field produces structured Needs + AllowedFields + Next
        var invalidRes = await runtime.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = "operations.find",
            ProjectPath = _projectDir,
            InputJson = """{"query":"scene","bogusField":123}"""
        }, NewActivity("s29-needs"), CancellationToken.None);

        Assert.Equal(OperationStatus.Failed, invalidRes.Status);
        Assert.NotEmpty(invalidRes.Needs);
        Assert.Equal("/arguments/bogusField", invalidRes.Needs[0].Path);
        Assert.Equal("additionalProperties", invalidRes.Needs[0].Rule);
        Assert.Contains("query", invalidRes.Needs[0].AllowedFields);
        Assert.NotNull(invalidRes.Next);

        // 2. operations.invoke executes workspace.read via gateway
        var invokeRes = Assert.IsType<OperationResult<OperationsInvokeData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = "operations.invoke",
                ProjectPath = _projectDir,
                InputJson = """{"operationId":"workspace.read","arguments":{"relativePath":"Assets/Scripts/Stage29Sample.cs"}}"""
            }, NewActivity("s29-invoke"), CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, invokeRes.Status);
        Assert.True(invokeRes.Data.Succeeded);
        Assert.Equal("workspace.read", invokeRes.Data.OperationId);
        Assert.Contains("Stage29Sample", invokeRes.Data.ResultJson, StringComparison.Ordinal);

        // 3. Recursive meta-operation invocation is rejected
        var recRes = await runtime.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = "operations.invoke",
            ProjectPath = _projectDir,
            InputJson = """{"operationId":"operations.invoke","arguments":{}}"""
        }, NewActivity("s29-rec"), CancellationToken.None);

        Assert.Equal(OperationStatus.Failed, recRes.Status);
        Assert.Equal(ErrorCodes.InvalidArgument, recRes.Errors[0].Code);
    }

    [Fact]
    public async Task OperationsBatch_PrevalidatesEntireBatchAtomically_AndExecutesValidSequence()
    {
        var runtime = CreateRuntime(_projectDir);

        // 1. Item 0 is valid write-check / read, item 1 is missing required relativePath -> item 0 MUST NOT run
        var failBatch = Assert.IsType<OperationResult<OperationsBatchData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = "operations.batch",
                ProjectPath = _projectDir,
                InputJson = """
                {
                  "operations": [
                    { "operationId": "workspace.read", "arguments": { "relativePath": "Assets/Scripts/Stage29Sample.cs" } },
                    { "operationId": "workspace.read", "arguments": { "unknownArg": true } }
                  ]
                }
                """
            }, NewActivity("s29-batch-fail"), CancellationToken.None));

        Assert.Equal(OperationStatus.Failed, failBatch.Status);
        Assert.Empty(failBatch.Data.Results);
        Assert.Contains(failBatch.Needs, n => n.Path.StartsWith("/operations/1/", StringComparison.Ordinal));

        // 2. Valid heterogeneous batch runs sequentially
        var okBatch = Assert.IsType<OperationResult<OperationsBatchData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = "operations.batch",
                ProjectPath = _projectDir,
                InputJson = """
                {
                  "operations": [
                    { "operationId": "workspace.read", "arguments": { "relativePath": "Assets/Scripts/Stage29Sample.cs" } },
                    { "operationId": "workspace.search", "arguments": { "query": "Stage29Sample" } }
                  ]
                }
                """
            }, NewActivity("s29-batch-ok"), CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, okBatch.Status);
        Assert.Equal(2, okBatch.Data.Total);
        Assert.Equal(2, okBatch.Data.SucceededCount);
        Assert.Equal(0, okBatch.Data.FailedCount);
        Assert.Equal(2, okBatch.Data.Results.Count);
        Assert.All(okBatch.Data.Results, r => Assert.True(r.Succeeded));
    }

    [Fact]
    public async Task JobStatus_SupportsAfterRevisionLongPolling()
    {
        var runtime = CreateRuntime(_projectDir);
        var jobId = "job-s29-poll";
        await runtime.JobStore!.UpsertAsync(new JobRecord
        {
            JobId = jobId,
            OperationId = "unity.tests.run",
            ProjectPath = _projectDir,
            Status = OperationStatus.Running,
            Revision = 1,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        }, CancellationToken.None);

        var updater = Task.Run(async () =>
        {
            await Task.Delay(250);
            await runtime.JobStore!.UpsertAsync(new JobRecord
            {
                JobId = jobId,
                OperationId = "unity.tests.run",
                ProjectPath = _projectDir,
                Status = OperationStatus.Completed,
                Revision = 2,
                Summary = "done",
                CreatedAtUtc = DateTimeOffset.UtcNow,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                CompletedAtUtc = DateTimeOffset.UtcNow
            }, CancellationToken.None);
        });

        var statusRes = Assert.IsType<OperationResult<JobStatusData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = "job.status",
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new { jobId, afterRevision = 1, waitSeconds = 4 })
            }, NewActivity("s29-job"), CancellationToken.None));

        await updater;
        Assert.Equal(OperationStatus.Completed, statusRes.Status);
        Assert.True(statusRes.Data.IsTerminal);
        Assert.True(statusRes.Data.Changed);
        Assert.Equal(2, statusRes.Data.Revision);
    }

    [Fact]
    public void UnityEnvironmentService_VerifyProcessEpoch_ValidatesStartTime()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var startUtc = self.StartTime.ToUniversalTime().ToString("O");

        Assert.True(UnityEnvironmentService.VerifyProcessEpoch(self.Id, null));
        Assert.True(UnityEnvironmentService.VerifyProcessEpoch(self.Id, startUtc));
        Assert.False(UnityEnvironmentService.VerifyProcessEpoch(self.Id, DateTimeOffset.UtcNow.AddDays(-5).ToString("O")));
        Assert.False(UnityEnvironmentService.VerifyProcessEpoch(-1, startUtc));
    }

    [Fact]
    public void GatewayToolBridge_AdaptivePruning_ReducesToolSurfaceByWorkspaceAndPlugin()
    {
        var runtime = CreateRuntime(_projectDir);
        var bridge = new GatewayToolBridge(runtime.Catalog, runtime.Gateway);

        var full = bridge.GetToolDefinitions();
        Assert.True(full.Count >= 136);

        var generalTools = bridge.GetToolDefinitions(new ToolBridgeContext(
            IsGeneralWorkspace: true,
            IsUnityProject: false,
            UnityPluginEnabled: false,
            FormationPluginEnabled: false,
            ToolExposeMode: "adaptive"));
        Assert.Equal(4, generalTools.Count);
        Assert.DoesNotContain(generalTools, t => t.OperationId.StartsWith("unity.", StringComparison.Ordinal));
        Assert.DoesNotContain(generalTools, t => t.OperationId.StartsWith("formation.", StringComparison.Ordinal));

        var codeOnlyTools = bridge.GetToolDefinitions(new ToolBridgeContext(
            IsGeneralWorkspace: false,
            IsUnityProject: false,
            UnityPluginEnabled: true,
            FormationPluginEnabled: false,
            ToolExposeMode: "adaptive"));
        Assert.Contains(codeOnlyTools, t => t.OperationId == "workspace.read");
        Assert.Contains(codeOnlyTools, t => t.OperationId == "operations.find");
        Assert.DoesNotContain(codeOnlyTools, t => t.OperationId.StartsWith("unity.", StringComparison.Ordinal));
        Assert.DoesNotContain(codeOnlyTools, t => t.OperationId.StartsWith("formation.", StringComparison.Ordinal));

        var unityTools = bridge.GetToolDefinitions(new ToolBridgeContext(
            IsGeneralWorkspace: false,
            IsUnityProject: true,
            UnityPluginEnabled: true,
            FormationPluginEnabled: true,
            ToolExposeMode: "adaptive"));
        Assert.InRange(unityTools.Count, 18, 35);
        Assert.Contains(unityTools, t => t.OperationId == "unity.script.create");
        Assert.Contains(unityTools, t => t.OperationId == "operations.find");
    }

    [Fact]
    public async Task DirectLlmAgentRunner_InjectsRulesAndSkills_ExtractsSseUsage_Retries429_AndCapsHistoryImages()
    {
        var runtime = CreateRuntime(_projectDir);
        var profileStore = new FileModelProfileStore(_dataDir);
        var profile = profileStore.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Stage29 OpenAI Mock",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            BaseUrl = "https://mock.stage29.local/v1",
            ModelId = "gpt-5.2",
            ApiKey = "sk-stage29-test"
        });

        var imgPath = Path.Combine(_projectDir, "Assets", "shot.png");
        await File.WriteAllBytesAsync(imgPath, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        var session = new AgentSessionRecord
        {
            SessionId = "ses-s29-runner",
            ProjectPath = _projectDir,
            ProfileId = profile.Id
        };
        for (var i = 1; i <= 4; i++)
        {
            session.Messages.Add(new AgentMessageRecord
            {
                MessageId = $"u-{i}",
                Role = "user",
                Content = $"Turn {i}",
                Attachments =
                [
                    new AgentAttachmentInput
                    {
                        Kind = "image",
                        Name = $"shot-{i}.png",
                        MimeType = "image/png",
                        Path = imgPath
                    }
                ]
            });
            session.Messages.Add(new AgentMessageRecord
            {
                MessageId = $"a-{i}",
                Role = "assistant",
                Content = $"Ack {i}"
            });
        }

        var attemptCount = 0;
        string? capturedPayload = null;
        var handler = new StubHttpMessageHandler(req =>
        {
            attemptCount++;
            capturedPayload = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            if (attemptCount == 1)
            {
                return new HttpResponseMessage((HttpStatusCode)429)
                {
                    Content = new StringContent("{\"error\":\"rate limited\"}", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"choices\":[{\"delta\":{\"content\":\"已完成分析。\"}}]}\n\n" +
                    "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":120,\"completion_tokens\":30,\"total_tokens\":150}}\n\n" +
                    "data: [DONE]\n\n",
                    Encoding.UTF8,
                    "text/event-stream")
            };
        });

        var runner = new DirectLlmAgentRunner(
            profileStore,
            new GatewayToolBridge(runtime.Catalog, runtime.Gateway),
            httpMessageHandler: handler);

        var events = new List<AgentStreamEvent>();
        var assistantMsg = new AgentMessageRecord { MessageId = "msg-s29", Role = "assistant" };
        await runner.RunTurnAsync(
            session,
            new AgentTurnRequest
            {
                SessionId = session.SessionId,
                ProjectPath = _projectDir,
                Prompt = "当前轮次",
                ProfileId = profile.Id,
                Attachments =
                [
                    new AgentAttachmentInput
                    {
                        Kind = "image",
                        Name = "shot-5.png",
                        MimeType = "image/png",
                        Path = imgPath
                    }
                ]
            },
            profile,
            assistantMsg,
            "turn-s29",
            ev => events.Add(ev),
            null,
            CancellationToken.None);

        Assert.Equal(2, attemptCount);
        Assert.Equal("已完成分析。", assistantMsg.Content);
        Assert.NotNull(assistantMsg.Usage);
        Assert.Equal(150, assistantMsg.Usage!.UsedTokens);
        Assert.Equal(200_000, assistantMsg.Usage.WindowTokens);
        Assert.Contains(events, e => e.Kind == AgentStreamEventKind.ContextUsageUpdated && e.Usage?.UsedTokens == 150);

        Assert.NotNull(capturedPayload);
        using var payloadDoc = JsonDocument.Parse(capturedPayload!);
        var payloadMessages = payloadDoc.RootElement.GetProperty("messages").EnumerateArray().ToList();
        var systemText = payloadMessages[0].GetProperty("content").GetString() ?? string.Empty;
        Assert.Contains("Always verify scripts after edits.", systemText, StringComparison.Ordinal);
        Assert.Contains("unity-audit", systemText, StringComparison.Ordinal);

        // Only latest 3 image turns keep base64 image_url; turns 1 and 2 are downgraded to text placeholders
        Assert.Equal(JsonValueKind.String, payloadMessages[1].GetProperty("content").ValueKind);
        Assert.Contains("[历史图片已省略: shot-1.png]", payloadMessages[1].GetProperty("content").GetString()!, StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.String, payloadMessages[3].GetProperty("content").ValueKind);
        Assert.Contains("[历史图片已省略: shot-2.png]", payloadMessages[3].GetProperty("content").GetString()!, StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Array, payloadMessages[5].GetProperty("content").ValueKind);
        Assert.Equal(JsonValueKind.Array, payloadMessages[7].GetProperty("content").ValueKind);
        Assert.Equal(JsonValueKind.Array, payloadMessages[9].GetProperty("content").ValueKind);
    }

    [Fact]
    public async Task WorkbenchGateway_SupportsTargetsContextUsage_Search_And_Compact()
    {
        using var gateway = BDToolComposition.CreateWorkbenchGateway(new WorkbenchGatewayOptions
        {
            InitialProjectPath = _projectDir,
            DataRoot = _dataDir,
            StorageRoot = _storageDir,
            StaticWebRoot = _webDir
        });
        await gateway.StartAsync();

        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

        // 1. Direct target advertises supportsContextUsage=true
        using var targetsDoc = JsonDocument.Parse(await http.GetStringAsync("/api/v1/targets"));
        var direct = targetsDoc.RootElement.EnumerateArray()
            .Single(t => t.GetProperty("instanceId").GetString() == AgentWorkbenchService.DirectModelBackendId);
        Assert.True(direct.GetProperty("capabilities").GetProperty("supportsContextUsage").GetBoolean());

        // 2. Create seat and seed 5 messages into session + transcript via queue/store
        var createRes = await http.PostAsync("/api/v1/groups", JsonBody(new
        {
            kind = "single",
            title = "Stage29 检索测试会话",
            provider = "dsh",
            instanceId = AgentWorkbenchService.DirectModelBackendId
        }));
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        using var createdDoc = JsonDocument.Parse(await createRes.Content.ReadAsStringAsync());
        var seatId = createdDoc.RootElement.GetProperty("seat").GetProperty("id").GetString()!;

        for (var i = 1; i <= 5; i++)
        {
            var msgRes = await http.PostAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/messages", JsonBody(new
            {
                clientRequestId = $"req-s29-{i}",
                prompt = $"Stage29Keyword 搜索条目 {i}"
            }));
            Assert.Equal(HttpStatusCode.Accepted, msgRes.StatusCode);

            // Wait until background turn finishes (fails fast because no model profile is configured)
            for (var wait = 0; wait < 40; wait++)
            {
                using var txDoc = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/history"));
                if (!txDoc.RootElement.GetProperty("seat").GetProperty("running").GetBoolean())
                {
                    break;
                }

                await Task.Delay(50);
            }
        }

        // 3. Cross-session search endpoint
        using var searchDoc = JsonDocument.Parse(await http.GetStringAsync("/api/v1/search?q=Stage29Keyword&limit=10"));
        Assert.Equal("Stage29Keyword", searchDoc.RootElement.GetProperty("query").GetString());
        var hits = searchDoc.RootElement.GetProperty("results").EnumerateArray().ToList();
        Assert.NotEmpty(hits);
        Assert.All(hits, h => Assert.Equal(seatId, h.GetProperty("seatId").GetString()));

        // 4. Compact endpoint
        var compactRes = await http.PostAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/compact", JsonBody(new { }));
        Assert.Equal(HttpStatusCode.OK, compactRes.StatusCode);
        using var compactDoc = JsonDocument.Parse(await compactRes.Content.ReadAsStringAsync());
        Assert.True(compactDoc.RootElement.GetProperty("compactedCount").GetInt32() >= 1);
    }

    private BDToolRuntime CreateRuntime(string projectPath) =>
        BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = projectPath,
            EditorProvider = "akio",
            DataRoot = _dataDir,
            CatalogPath = RepoPaths.CatalogFile
        });

    private static BDTool.Contracts.Gateway.ActivityContext NewActivity(string id) => new()
    {
        ActivityId = id,
        TraceId = id,
        Source = ActivitySources.Cli,
        Actor = new ActivityActor { Type = ActorTypes.Ai, AgentId = "stage29-test", SessionId = id }
    };

    private static StringContent JsonBody(object value) =>
        new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_handler(request));
    }
}
