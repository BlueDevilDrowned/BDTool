using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BDTool.Composition;
using BDTool.Contracts.Workbench;
using BDTool.Core.Workbench;
using BDTool.Orchestration.Workbench;

namespace BDTool.Tests;

public sealed class Stage31EndToEndClosureTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _projectDir;
    private readonly string _dataDir;
    private readonly string _storageDir;
    private readonly string _webDir;

    public Stage31EndToEndClosureTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "BDTool_Stage31E2E_" + Guid.NewGuid().ToString("N")[..8]);
        _projectDir = Path.Combine(_rootDir, "git-project");
        _dataDir = Path.Combine(_rootDir, "data");
        _storageDir = Path.Combine(_rootDir, "storage");
        _webDir = Path.Combine(_rootDir, "web");

        Directory.CreateDirectory(Path.Combine(_projectDir, "Assets", "Scripts"));
        File.WriteAllText(
            Path.Combine(_projectDir, "Assets", "Scripts", "DemoScript.cs"),
            "public class DemoScript\n{\n    public int Value = 1;\n}\n");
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
    public async Task ContextMeter_Contract_StreamOptions_FallbackUsage_And_SemanticCompact_WorkEndToEnd()
    {
        var capturedRequests = new List<string>();
        var callIndex = 0;

        await using var llmServer = StartMockOpenAiServer(reqBody =>
        {
            capturedRequests.Add(reqBody);
            callIndex++;
            using var reqDoc = JsonDocument.Parse(reqBody);
            var firstRoleContent = reqDoc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString() ?? string.Empty;
            if (firstRoleContent.Contains("对话历史压缩助手", StringComparison.Ordinal))
            {
                return """data: {"choices":[{"delta":{"content":"- 任务目标：验证上下文压缩\n- 已改文件：无\n- 下一步：继续校验"}}]}""" + "\n\n" +
                       """data: {"choices":[{"finish_reason":"stop"}]}""" + "\n\n" +
                       "data: [DONE]\n\n";
            }

            if (callIndex == 1)
            {
                // Turn 1 returns real usage
                return """data: {"choices":[{"delta":{"content":"第一轮回复完成。"}}]}""" + "\n\n" +
                       """data: {"choices":[],"usage":{"prompt_tokens":320,"completion_tokens":45,"total_tokens":365}}""" + "\n\n" +
                       "data: [DONE]\n\n";
            }

            // Subsequent turns omit usage (simulating OpenAI relays that ignore stream_options)
            return """data: {"choices":[{"delta":{"content":"后续轮次估算回复。"}}]}""" + "\n\n" +
                   """data: {"choices":[{"finish_reason":"stop"}]}""" + "\n\n" +
                   "data: [DONE]\n\n";
        });

        var profileStore = new FileModelProfileStore(_dataDir);
        var profile = profileStore.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Stage31 Loopback OpenAI",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            BaseUrl = llmServer.BaseUrl,
            ModelId = "gpt-5.2",
            ApiKey = "sk-stage31-test"
        });
        profileStore.SetActiveProfile(profile.Id);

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

        // Verify role presets endpoint
        using var presetsDoc = JsonDocument.Parse(await http.GetStringAsync("/api/v1/workbench/role-presets"));
        var presets = presetsDoc.RootElement.GetProperty("presets").EnumerateArray().ToList();
        Assert.Contains(presets, p => p.GetProperty("id").GetString() == "code-reviewer");

        // Create seat with rolePresetId
        var createRes = await http.PostAsync("/api/v1/groups", JsonBody(new
        {
            kind = "single",
            title = "Stage31 E2E 会话",
            provider = "dsh",
            instanceId = AgentWorkbenchService.DirectModelBackendId,
            model = profile.Id,
            rolePresetId = "code-reviewer"
        }));
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        using var createdDoc = JsonDocument.Parse(await createRes.Content.ReadAsStringAsync());
        var seatId = createdDoc.RootElement.GetProperty("seat").GetProperty("id").GetString()!;
        Assert.Equal("code-reviewer", createdDoc.RootElement.GetProperty("seat").GetProperty("rolePresetId").GetString());

        // Turn 1: real usage
        await SendAndWaitAsync(http, seatId, "s31-t1", "请做代码审查");

        // Verify outbound request included stream_options.include_usage=true AND code-reviewer prompt
        Assert.NotEmpty(capturedRequests);
        using (var firstReq = JsonDocument.Parse(capturedRequests[0]))
        {
            Assert.True(firstReq.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
            var sysPrompt = firstReq.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!;
            Assert.Contains("代码审查", sysPrompt, StringComparison.Ordinal);
        }

        // Verify GET /context-usage AND GET /history match ContextMeter.tsx contract!
        using (var cuDoc = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/context-usage")))
        {
            var usage = cuDoc.RootElement.GetProperty("usage");
            Assert.Equal(365, usage.GetProperty("usedTokens").GetInt64());
            Assert.Equal(200_000, usage.GetProperty("windowTokens").GetInt64());
            Assert.True(usage.GetProperty("usedPercentage").GetDouble() > 0);
            var details = usage.GetProperty("details").EnumerateArray().ToList();
            Assert.Contains(details, d => d.GetProperty("group").GetString() == "占用分类" && d.GetProperty("name").GetString() == "System prompt" && d.GetProperty("tokens").GetInt64() > 0);
            Assert.Contains(details, d => d.GetProperty("group").GetString() == "占用分类" && d.GetProperty("name").GetString() == "System tools" && d.GetProperty("tokens").GetInt64() > 0);
            Assert.Contains(details, d => d.GetProperty("group").GetString() == "占用分类" && d.GetProperty("name").GetString() == "Free space");
            Assert.Contains(details, d => d.GetProperty("group").GetString() == "本轮用量" && d.GetProperty("name").GetString() == "Input tokens");
        }

        using (var histDoc = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/history")))
        {
            var histUsage = histDoc.RootElement.GetProperty("contextUsage");
            Assert.Equal(365, histUsage.GetProperty("usedTokens").GetInt64());
            Assert.NotEmpty(histUsage.GetProperty("details").EnumerateArray());
        }

        // Send 2 more turns (omitting SSE usage -> fallback estimation must populate positive tokens + details!)
        await SendAndWaitAsync(http, seatId, "s31-t2", "第二轮问题");
        await SendAndWaitAsync(http, seatId, "s31-t3", "第三轮问题");

        using (var fallbackCuDoc = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/context-usage")))
        {
            var usage = fallbackCuDoc.RootElement.GetProperty("usage");
            Assert.True(usage.GetProperty("usedTokens").GetInt64() > 0);
            Assert.NotEmpty(usage.GetProperty("details").EnumerateArray());
        }

        // Compact should call LLM semantic summary
        var compactRes = await http.PostAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/compact", JsonBody(new { }));
        Assert.Equal(HttpStatusCode.OK, compactRes.StatusCode);
        using var compactDoc = JsonDocument.Parse(await compactRes.Content.ReadAsStringAsync());
        Assert.True(compactDoc.RootElement.GetProperty("compactedCount").GetInt32() >= 1);
        Assert.Contains("任务目标：验证上下文压缩", compactDoc.RootElement.GetProperty("summary").GetString()!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DirectModel_StagePatchTool_And_AutoGitCheckpoint_RevertRestoresDiskFile()
    {
        InitGitRepoWithCommit(_projectDir);

        var demoPath = Path.Combine(_projectDir, "Assets", "Scripts", "DemoScript.cs");
        var demoSha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(demoPath))).ToLowerInvariant();
        var round = 0;

        await using var llmServer = StartMockOpenAiServer(_ =>
        {
            round++;
            if (round == 1)
            {
                const string stageDiff =
                    "--- a/Assets/Scripts/DemoScript.cs\n" +
                    "+++ b/Assets/Scripts/DemoScript.cs\n" +
                    "@@ -1,4 +1,4 @@\n" +
                    " public class DemoScript\n" +
                    " {\n" +
                    "-    public int Value = 1;\n" +
                    "+    public int Value = 777;\n" +
                    " }";
                var stageArgs = JsonSerializer.Serialize(new
                {
                    title = "AI 暂存试改",
                    unifiedDiff = stageDiff,
                    targetFiles = new[] { "Assets/Scripts/DemoScript.cs" }
                });
                var patchArgs = JsonSerializer.Serialize(new
                {
                    relativePath = "Assets/Scripts/DemoScript.cs",
                    expectedSha256 = demoSha,
                    edits = new[] { new { oldText = "Value = 1;", newText = "Value = 99;" } },
                    dryRun = false
                });
                var tcPayload = JsonSerializer.Serialize(new
                {
                    choices = new[]
                    {
                        new
                        {
                            delta = new
                            {
                                tool_calls = new object[]
                                {
                                    new { index = 0, id = "call_stage", function = new { name = "workspace__stage_patch", arguments = stageArgs } },
                                    new { index = 1, id = "call_write", function = new { name = "workspace__patch", arguments = patchArgs } }
                                }
                            }
                        }
                    }
                });
                return $"data: {tcPayload}\n\n" +
                       """data: {"choices":[{"finish_reason":"tool_calls"}]}""" + "\n\n" +
                       "data: [DONE]\n\n";
            }

            return """data: {"choices":[{"delta":{"content":"已暂存补丁并修改 DemoScript.cs。"}}]}""" + "\n\n" +
                   """data: {"choices":[{"finish_reason":"stop"}]}""" + "\n\n" +
                   "data: [DONE]\n\n";
        });

        var profileStore = new FileModelProfileStore(_dataDir);
        var profile = profileStore.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Stage31 Git E2E",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            BaseUrl = llmServer.BaseUrl,
            ModelId = "gpt-5.2",
            ApiKey = "sk-stage31-git"
        });
        profileStore.SetActiveProfile(profile.Id);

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

        using var bootstrapDoc = JsonDocument.Parse(await http.GetStringAsync("/api/v1/bootstrap"));
        var wsId = bootstrapDoc.RootElement.GetProperty("workspaces").EnumerateArray()
            .First(w => !w.TryGetProperty("isGeneral", out var ig) || !ig.GetBoolean())
            .GetProperty("id").GetString()!;

        var createRes = await http.PostAsync("/api/v1/groups", JsonBody(new
        {
            workspaceId = wsId,
            kind = "single",
            title = "Stage31 Git Revert",
            provider = "dsh",
            instanceId = AgentWorkbenchService.DirectModelBackendId,
            model = profile.Id
        }));
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        using var createdDoc = JsonDocument.Parse(await createRes.Content.ReadAsStringAsync());
        var seatId = createdDoc.RootElement.GetProperty("seat").GetProperty("id").GetString()!;

        // Use full permission so workspace__patch runs without approval pause
        await http.PatchAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}", JsonBody(new { permissionMode = "full" }));

        await SendAndWaitAsync(http, seatId, "s31-git-1", "暂存一个补丁并把 Value 改成 99");

        // 1. Verify workspace__stage_patch created a Shadow Patch
        using var patchesDoc = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/workspaces/{Uri.EscapeDataString(wsId)}/patches"));
        var stagedPatch = Assert.Single(patchesDoc.RootElement.GetProperty("patches").EnumerateArray());
        Assert.Equal("AI 暂存试改", stagedPatch.GetProperty("title").GetString());

        // 2. Verify DemoScript.cs was modified on disk
        Assert.Contains("Value = 99;", await File.ReadAllTextAsync(demoPath), StringComparison.Ordinal);

        // 3. Verify auto-checkpoint was recorded in history and revert restores disk file!
        using var histDoc = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/history"));
        var items = histDoc.RootElement.GetProperty("items").EnumerateArray().ToList();
        var userTurnId = items.First(i => i.GetProperty("kind").GetString() == "userMessage").GetProperty("turnId").GetString()!;
        Assert.Contains(items, i => (i.GetProperty("text").GetString() ?? string.Empty).Contains("[checkpoint:", StringComparison.Ordinal));

        var revertRes = await http.PostAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/revert", JsonBody(new
        {
            turnId = userTurnId,
            restoreGitCheckpoint = true
        }));
        Assert.Equal(HttpStatusCode.OK, revertRes.StatusCode);
        using var revertDoc = JsonDocument.Parse(await revertRes.Content.ReadAsStringAsync());
        Assert.True(revertDoc.RootElement.GetProperty("gitRestored").GetBoolean());

        // Disk file MUST be back to Value = 1;!
        Assert.Contains("Value = 1;", await File.ReadAllTextAsync(demoPath), StringComparison.Ordinal);
    }

    private static async Task SendAndWaitAsync(HttpClient http, string seatId, string clientRequestId, string prompt)
    {
        var res = await http.PostAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/messages", JsonBody(new
        {
            clientRequestId,
            prompt
        }));
        Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);

        for (var i = 0; i < 120; i++)
        {
            using var histDoc = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/history"));
            if (!histDoc.RootElement.GetProperty("seat").GetProperty("running").GetBoolean())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail("Seat turn did not finish in time.");
    }

    private static void InitGitRepoWithCommit(string projectDir)
    {
        RunGit(projectDir, "init");
        RunGit(projectDir, "config user.email test@bdtool.local");
        RunGit(projectDir, "config user.name BDToolTest");
        RunGit(projectDir, "add -A");
        RunGit(projectDir, "commit -m \"initial\"");
    }

    private static void RunGit(string workingDir, string args)
    {
        using var p = Process.Start(new ProcessStartInfo("git", args)
        {
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        p.WaitForExit(10_000);
        Assert.Equal(0, p.ExitCode);
    }

    private static StringContent JsonBody(object value) =>
        new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static MockLoopbackLlmServer StartMockOpenAiServer(Func<string, string> sseResponder) =>
        new(sseResponder);

    private sealed class MockLoopbackLlmServer : IAsyncDisposable
    {
        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public MockLoopbackLlmServer(Func<string, string> sseResponder)
        {
            var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            tcp.Stop();

            BaseUrl = $"http://127.0.0.1:{port}/v1";
            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();

            _loop = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try
                    {
                        ctx = await _listener.GetContextAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        break;
                    }

                    using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                    var body = await reader.ReadToEndAsync().ConfigureAwait(false);
                    var sse = sseResponder(body);
                    var bytes = Encoding.UTF8.GetBytes(sse);
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "text/event-stream";
                    ctx.Response.ContentEncoding = Encoding.UTF8;
                    await ctx.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
                    ctx.Response.Close();
                }
            });
        }

        public string BaseUrl { get; }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { _listener.Close(); } catch { }
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            _cts.Dispose();
        }
    }
}
