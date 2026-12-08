using System.Net;
using System.Text;
using System.Text.Json;
using BDTool.Composition;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Workbench;
using BDTool.Core.Workbench;
using BDTool.Core.Workspace;
using BDTool.Orchestration.Workbench;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class Stage30OrchestrationAndGatewayTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _projectDir;
    private readonly string _dataDir;
    private readonly string _storageDir;
    private readonly string _webDir;

    public Stage30OrchestrationAndGatewayTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "BDTool_Stage30_" + Guid.NewGuid().ToString("N")[..8]);
        _projectDir = Path.Combine(_rootDir, "unity-project");
        _dataDir = Path.Combine(_rootDir, "data");
        _storageDir = Path.Combine(_rootDir, "storage");
        _webDir = Path.Combine(_rootDir, "web");

        Directory.CreateDirectory(Path.Combine(_projectDir, "Assets", "Scripts"));
        Directory.CreateDirectory(Path.Combine(_projectDir, "ProjectSettings"));
        Directory.CreateDirectory(Path.Combine(_projectDir, ".agents", "skills", "stage30-skill"));

        File.WriteAllText(Path.Combine(_projectDir, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.6.0f1\n");
        File.WriteAllText(
            Path.Combine(_projectDir, "Assets", "Scripts", "DemoScript.cs"),
            "public class DemoScript\n{\n    public int Value = 1;\n}\n");
        File.WriteAllText(
            Path.Combine(_projectDir, "Assets", "Scripts", "SecondScript.cs"),
            "public class SecondScript\n{\n    public string Name = \"ok\";\n}\n");
        File.WriteAllText(
            Path.Combine(_projectDir, ".agents", "skills", "stage30-skill", "SKILL.md"),
            "---\nname: stage30-skill\ndescription: Stage 30 skill doc.\n---\n# Detailed Rule\nAlways check Shadow Patches before applying.\n");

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
    public async Task ToolPermissionRuleEngine_And_GatewayToolBridge_EnforceResourceScopedRules()
    {
        var runtime = CreateRuntime(_projectDir);
        var bridge = new GatewayToolBridge(runtime.Catalog, runtime.Gateway);

        var rules = new List<ToolPermissionRule>
        {
            new()
            {
                RuleId = "r-deny-secret",
                OperationPattern = "workspace.*",
                ResourcePattern = "ProjectSettings/*",
                Decision = PermissionDecisionKind.Deny,
                Scope = "global"
            },
            new()
            {
                RuleId = "r-allow-scripts",
                OperationPattern = "workspace.patch",
                ResourcePattern = "Assets/Scripts/*.cs",
                Decision = PermissionDecisionKind.Allow,
                Scope = "global"
            },
            new()
            {
                RuleId = "r-ask-read",
                OperationPattern = "workspace.read",
                ResourcePattern = "Assets/Scripts/DemoScript.cs",
                Decision = PermissionDecisionKind.Ask,
                Scope = "session"
            }
        };

        Assert.Equal(
            PermissionDecisionKind.Deny,
            ToolPermissionRuleEngine.Evaluate(rules, "workspace.read", "workspace__read", """{"relativePath":"ProjectSettings/ProjectVersion.txt"}"""));
        Assert.Equal(
            PermissionDecisionKind.Allow,
            ToolPermissionRuleEngine.Evaluate(rules, "workspace.patch", "workspace__patch", """{"relativePath":"Assets\\Scripts\\DemoScript.cs"}"""));
        Assert.Equal(
            PermissionDecisionKind.Ask,
            ToolPermissionRuleEngine.Evaluate(rules, "workspace.read", "workspace__read", """{"relativePath":"Assets/Scripts/DemoScript.cs"}"""));

        // 1. Deny rule blocks even under AutoApprove
        var denied = await bridge.ExecuteToolAsync(
            "workspace__read",
            """{"relativePath":"ProjectSettings/ProjectVersion.txt"}""",
            "c-deny",
            _projectDir,
            AgentPermissionMode.AutoApprove,
            "agent",
            "ses",
            "trace",
            null,
            rules,
            CancellationToken.None);
        Assert.True(denied.IsError);
        Assert.Equal("PERMISSION_DENIED", denied.ToolCall.ErrorCode);

        // 2. Ask rule triggers prompt even under AutoApprove for read tool
        var prompted = false;
        var asked = await bridge.ExecuteToolAsync(
            "workspace__read",
            """{"relativePath":"Assets/Scripts/DemoScript.cs"}""",
            "c-ask",
            _projectDir,
            AgentPermissionMode.AutoApprove,
            "agent",
            "ses",
            "trace",
            (_, _) => { prompted = true; return Task.FromResult(false); },
            rules,
            CancellationToken.None);
        Assert.True(prompted);
        Assert.True(asked.IsError);
        Assert.Equal("USER_REJECTED", asked.ToolCall.ErrorCode);

        // 3. Allow rule bypasses ConfirmWrites prompt for matching mutating path even with dryRun=false
        var demoBytes = await File.ReadAllBytesAsync(Path.Combine(_projectDir, "Assets", "Scripts", "DemoScript.cs"));
        var demoSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(demoBytes)).ToLowerInvariant();
        var confirmPrompted = false;
        var allowed = await bridge.ExecuteToolAsync(
            "workspace__patch",
            JsonSerializer.Serialize(new
            {
                relativePath = "Assets/Scripts/DemoScript.cs",
                expectedSha256 = demoSha,
                edits = new[] { new { oldText = "Value = 1;", newText = "Value = 2;" } },
                dryRun = false
            }),
            "c-allow",
            _projectDir,
            AgentPermissionMode.ConfirmWrites,
            "agent",
            "ses",
            "trace",
            (_, _) => { confirmPrompted = true; return Task.FromResult(false); },
            rules,
            CancellationToken.None);
        Assert.False(confirmPrompted);
        Assert.False(allowed.IsError);
    }

    [Fact]
    public async Task DirectLlmAgentRunner_SupportsSkillOnDemand_And_ParallelReadOnlyTools()
    {
        var runtime = CreateRuntime(_projectDir);
        var profileStore = new FileModelProfileStore(_dataDir);
        var profile = profileStore.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Stage30 OpenAI Mock",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            BaseUrl = "https://mock.stage30.local/v1",
            ModelId = "gpt-5.2",
            ApiKey = "sk-stage30-test"
        });

        var round = 0;
        var secondRoundPayload = string.Empty;
        var handler = new StubHttpMessageHandler(req =>
        {
            round++;
            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            if (round == 1)
            {
                // Round 1 emits two parallel-eligible read calls + one path-traversal read test
                var sse =
                    """data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_1","function":{"name":"skill__list","arguments":"{}"}},{"index":1,"id":"call_2","function":{"name":"skill__read","arguments":"{\"skillName\":\"stage30-skill\"}"}},{"index":2,"id":"call_3","function":{"name":"workspace__read","arguments":"{\"relativePath\":\"Assets/Scripts/SecondScript.cs\"}"}},{"index":3,"id":"call_4","function":{"name":"skill__read","arguments":"{\"skillName\":\"stage30-skill\",\"relativePath\":\"../../ProjectSettings/ProjectVersion.txt\"}"}}]}}]}""" + "\n\n" +
                    """data: {"choices":[{"finish_reason":"tool_calls"}]}""" + "\n\n" +
                    "data: [DONE]\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                };
            }

            secondRoundPayload = body;
            var finalSse =
                """data: {"choices":[{"delta":{"content":"已完成技能读取与脚本检查。"}}]}""" + "\n\n" +
                """data: {"choices":[{"finish_reason":"stop"}]}""" + "\n\n" +
                "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(finalSse, Encoding.UTF8, "text/event-stream")
            };
        });

        var runner = new DirectLlmAgentRunner(
            profileStore,
            new GatewayToolBridge(runtime.Catalog, runtime.Gateway),
            httpMessageHandler: handler);

        var session = new AgentSessionRecord
        {
            SessionId = "ses-s30-skill",
            ProjectPath = _projectDir,
            ProfileId = profile.Id
        };
        var assistantMsg = new AgentMessageRecord { MessageId = "msg-s30", Role = "assistant" };
        var events = new List<AgentStreamEvent>();

        await runner.RunTurnAsync(
            session,
            new AgentTurnRequest
            {
                SessionId = session.SessionId,
                ProjectPath = _projectDir,
                Prompt = "检查 skill 与脚本",
                ProfileId = profile.Id,
                EnableSkillTool = true,
                MaxParallelReadTools = 4,
                EnableExternalMcpTools = false
            },
            profile,
            assistantMsg,
            "turn-s30-1",
            ev => events.Add(ev),
            null,
            CancellationToken.None);

        Assert.Equal(2, round);
        Assert.Equal("已完成技能读取与脚本检查。", assistantMsg.Content);
        Assert.Equal(4, assistantMsg.ToolCalls.Count);
        Assert.Equal("completed", assistantMsg.ToolCalls[0].Status);
        Assert.Equal("completed", assistantMsg.ToolCalls[1].Status);
        Assert.Equal("completed", assistantMsg.ToolCalls[2].Status);
        Assert.Equal("failed", assistantMsg.ToolCalls[3].Status);
        Assert.Equal("PATH_POLICY_VIOLATION", assistantMsg.ToolCalls[3].ErrorCode);

        // Verify original tool result order was preserved in round 2 request payload
        using var payloadDoc = JsonDocument.Parse(secondRoundPayload);
        var toolMessages = payloadDoc.RootElement.GetProperty("messages")
            .EnumerateArray()
            .Where(m => m.GetProperty("role").GetString() == "tool")
            .ToList();
        Assert.Equal(4, toolMessages.Count);
        Assert.Equal("call_1", toolMessages[0].GetProperty("tool_call_id").GetString());
        Assert.Equal("call_2", toolMessages[1].GetProperty("tool_call_id").GetString());
        Assert.Equal("call_3", toolMessages[2].GetProperty("tool_call_id").GetString());
        Assert.Equal("call_4", toolMessages[3].GetProperty("tool_call_id").GetString());
        Assert.Contains("Always check Shadow Patches before applying.", toolMessages[1].GetProperty("content").GetString()!, StringComparison.Ordinal);
        Assert.Contains("SecondScript", toolMessages[2].GetProperty("content").GetString()!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExternalMcpStdioBridge_DiscoversAndExecutesToolWithPermissionGates()
    {
        var scriptPath = Path.Combine(_rootDir, "mock-mcp.cjs");
        await File.WriteAllTextAsync(scriptPath, """
            let buf = '';
            process.stdin.setEncoding('utf8');
            process.stdin.on('data', chunk => {
              buf += chunk;
              let idx;
              while ((idx = buf.indexOf('\n')) >= 0) {
                const line = buf.slice(0, idx).trim();
                buf = buf.slice(idx + 1);
                if (!line) continue;
                const msg = JSON.parse(line);
                if (msg.method === 'initialize') {
                  process.stdout.write(JSON.stringify({
                    jsonrpc: '2.0',
                    id: msg.id,
                    result: { protocolVersion: '2024-11-05', capabilities: {}, serverInfo: { name: 'mock', version: '1.0.0' } }
                  }) + '\n');
                } else if (msg.method === 'tools/list') {
                  process.stdout.write(JSON.stringify({
                    jsonrpc: '2.0',
                    id: msg.id,
                    result: {
                      tools: [{
                        name: 'echo',
                        description: 'Echo input text',
                        inputSchema: { type: 'object', properties: { text: { type: 'string' } }, required: ['text'] }
                      }]
                    }
                  }) + '\n');
                } else if (msg.method === 'tools/call') {
                  process.stdout.write(JSON.stringify({
                    jsonrpc: '2.0',
                    id: msg.id,
                    result: { content: [{ type: 'text', text: 'echo:' + (msg.params?.arguments?.text || '') }], isError: false }
                  }) + '\n');
                }
              }
            });
            """);

        using var bridge = new ExternalMcpStdioBridge(
            explicitServers: [new ExternalMcpServerConfig("mock", "node", [scriptPath])],
            includeUserCodexConfig: false,
            requestTimeout: TimeSpan.FromSeconds(10));

        var tools = await bridge.DiscoverToolsAsync(_projectDir, CancellationToken.None);
        var echoTool = Assert.Single(tools);
        Assert.Equal("mcp__mock__echo", echoTool.ToolName);

        // ReadOnly blocks without Allow rule
        var ro = await bridge.InvokeToolAsync(
            "mcp__mock__echo",
            """{"text":"hi"}""",
            "c1",
            _projectDir,
            AgentPermissionMode.ReadOnly,
            null,
            null,
            CancellationToken.None);
        Assert.True(ro.IsError);
        Assert.Equal("PERMISSION_DENIED", ro.ToolCall.ErrorCode);

        // Allow rule permits execution and returns server content
        var allowRules = new List<ToolPermissionRule>
        {
            new() { OperationPattern = "mcp__mock__*", ResourcePattern = "*", Decision = PermissionDecisionKind.Allow }
        };
        var ok = await bridge.InvokeToolAsync(
            "mcp__mock__echo",
            """{"text":"stage30"}""",
            "c2",
            _projectDir,
            AgentPermissionMode.ConfirmWrites,
            allowRules,
            null,
            CancellationToken.None);
        Assert.False(ok.IsError);
        Assert.Contains("echo:stage30", ok.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkbenchGateway_Permissions_Inbox_Fork_Revert_And_ShadowPatches_WorkEndToEnd()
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

        // 1. Resolve initial workspace id
        using var bootstrapDoc = JsonDocument.Parse(await http.GetStringAsync("/api/v1/bootstrap"));
        var wsId = bootstrapDoc.RootElement.GetProperty("workspaces").EnumerateArray()
            .First(w => !w.TryGetProperty("isGeneral", out var ig) || !ig.GetBoolean())
            .GetProperty("id").GetString()!;

        // 2. Permission rules PUT/GET
        var putRulesRes = await http.PutAsync("/api/v1/permissions/rules", JsonBody(new
        {
            rules = new[]
            {
                new
                {
                    ruleId = "rule-1",
                    operationPattern = "workspace.read",
                    resourcePattern = "Assets/**",
                    decision = "allow",
                    scope = "global"
                }
            }
        }));
        Assert.Equal(HttpStatusCode.OK, putRulesRes.StatusCode);
        using var getRulesDoc = JsonDocument.Parse(await http.GetStringAsync("/api/v1/permissions/rules"));
        var loadedRule = Assert.Single(getRulesDoc.RootElement.GetProperty("rules").EnumerateArray());
        Assert.Equal("rule-1", loadedRule.GetProperty("ruleId").GetString());

        // 3. Create seat & execute 2 turns via inbox/messages
        var createRes = await http.PostAsync("/api/v1/groups", JsonBody(new
        {
            workspaceId = wsId,
            kind = "single",
            title = "Stage30 会话",
            provider = "dsh",
            instanceId = AgentWorkbenchService.DirectModelBackendId
        }));
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        using var createdDoc = JsonDocument.Parse(await createRes.Content.ReadAsStringAsync());
        var seatId = createdDoc.RootElement.GetProperty("seat").GetProperty("id").GetString()!;

        // Enqueue 2 items into inbox (first drains immediately; second queues or drains next)
        var in1 = await http.PostAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/inbox", JsonBody(new
        {
            clientRequestId = "s30-in-1",
            prompt = "第一条任务",
            mode = "queue"
        }));
        Assert.Equal(HttpStatusCode.OK, in1.StatusCode);

        // Add one removable inbox item while idle or busy, then wait for all turns to settle
        await WaitSeatIdleAsync(http, seatId);

        var msg2 = await http.PostAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/messages", JsonBody(new
        {
            clientRequestId = "s30-msg-2",
            prompt = "第二条任务"
        }));
        Assert.Equal(HttpStatusCode.Accepted, msg2.StatusCode);
        await WaitSeatIdleAsync(http, seatId);

        // Check history has both user turns
        using var historyDoc = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/history"));
        var items = historyDoc.RootElement.GetProperty("items").EnumerateArray().ToList();
        var userItems = items.Where(i => i.GetProperty("kind").GetString() == "userMessage").ToList();
        Assert.Equal(2, userItems.Count);
        var secondTurnId = userItems[1].GetProperty("turnId").GetString()!;

        // 4. Fork seat up to turn 1
        var firstTurnId = userItems[0].GetProperty("turnId").GetString()!;
        var forkRes = await http.PostAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/fork", JsonBody(new
        {
            upToTurnId = firstTurnId,
            title = "分支探索"
        }));
        Assert.Equal(HttpStatusCode.Created, forkRes.StatusCode);
        using var forkDoc = JsonDocument.Parse(await forkRes.Content.ReadAsStringAsync());
        var forkedSeatId = forkDoc.RootElement.GetProperty("seat").GetProperty("id").GetString()!;
        using var forkHistory = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/seats/{Uri.EscapeDataString(forkedSeatId)}/history"));
        Assert.Single(
            forkHistory.RootElement.GetProperty("items").EnumerateArray(),
            i => i.GetProperty("kind").GetString() == "userMessage");

        // 5. Revert original seat back before secondTurnId
        var revertRes = await http.PostAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/revert", JsonBody(new
        {
            turnId = secondTurnId,
            restoreGitCheckpoint = false
        }));
        Assert.Equal(HttpStatusCode.OK, revertRes.StatusCode);
        using var afterRevert = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/history"));
        Assert.Single(
            afterRevert.RootElement.GetProperty("items").EnumerateArray(),
            i => i.GetProperty("kind").GetString() == "userMessage");

        // 6. Shadow Patch (in-place patch staging without Git worktrees)
        const string diff = """
            --- a/Assets/Scripts/DemoScript.cs
            +++ b/Assets/Scripts/DemoScript.cs
            @@ -1,4 +1,4 @@
             public class DemoScript
             {
            -    public int Value = 1;
            +    public int Value = 42;
             }
            """;
        var createPatchRes = await http.PostAsync($"/api/v1/workspaces/{Uri.EscapeDataString(wsId)}/patches", JsonBody(new
        {
            seatId,
            title = "修改 Value 为 42",
            unifiedDiff = diff,
            targetFiles = new[] { "Assets/Scripts/DemoScript.cs" }
        }));
        Assert.Equal(HttpStatusCode.Created, createPatchRes.StatusCode);
        using var patchDoc = JsonDocument.Parse(await createPatchRes.Content.ReadAsStringAsync());
        var patchId = patchDoc.RootElement.GetProperty("patch").GetProperty("patchId").GetString()!;

        var applyRes = await http.PostAsync($"/api/v1/workspaces/{Uri.EscapeDataString(wsId)}/patches/{Uri.EscapeDataString(patchId)}/apply", JsonBody(new { }));
        Assert.Equal(HttpStatusCode.OK, applyRes.StatusCode);

        var updatedScript = await File.ReadAllTextAsync(Path.Combine(_projectDir, "Assets", "Scripts", "DemoScript.cs"));
        Assert.Contains("public int Value = 42;", updatedScript, StringComparison.Ordinal);

        var delPatchRes = await http.DeleteAsync($"/api/v1/workspaces/{Uri.EscapeDataString(wsId)}/patches/{Uri.EscapeDataString(patchId)}");
        Assert.Equal(HttpStatusCode.NoContent, delPatchRes.StatusCode);
    }

    private static async Task WaitSeatIdleAsync(HttpClient http, string seatId)
    {
        for (var i = 0; i < 60; i++)
        {
            using var txDoc = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/history"));
            if (!txDoc.RootElement.GetProperty("seat").GetProperty("running").GetBoolean())
            {
                return;
            }

            await Task.Delay(50);
        }
    }

    private BDToolRuntime CreateRuntime(string projectPath) =>
        BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = projectPath,
            EditorProvider = "akio",
            DataRoot = _dataDir,
            CatalogPath = RepoPaths.CatalogFile
        });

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
