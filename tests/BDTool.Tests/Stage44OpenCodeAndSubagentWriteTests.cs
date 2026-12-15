using System.Diagnostics;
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

public sealed class Stage44OpenCodeAndSubagentWriteTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _projectDir;
    private readonly string _dataDir;
    private readonly string _storageDir;

    public Stage44OpenCodeAndSubagentWriteTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "BDTool_Stage44_" + Guid.NewGuid().ToString("N")[..8]);
        _projectDir = Path.Combine(_rootDir, "project");
        _dataDir = Path.Combine(_rootDir, "data");
        _storageDir = Path.Combine(_dataDir, "workbench");
        Directory.CreateDirectory(_projectDir);
        Directory.CreateDirectory(_dataDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootDir))
        {
            try { Directory.Delete(_rootDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Stage44_WorkbenchSubagentChannel_ConfigureOpenCode_HookMatchesCreateSeatAndSignsProof()
    {
        using var turnCts = new CancellationTokenSource();
        await using var channel = new WorkbenchSubagentChannel(_projectDir, turnCts.Token);
        channel.BindSession("ses-stage44-hook");

        var startInfo = new ProcessStartInfo("opencode");
        channel.ConfigureOpenCode(startInfo);

        Assert.True(startInfo.Environment.TryGetValue("OPENCODE_CONFIG_CONTENT", out var configJson));
        Assert.False(string.IsNullOrWhiteSpace(configJson));

        var config = JsonNode.Parse(configJson!)!.AsObject();
        var plugins = config["plugin"]!.AsArray();
        var pluginUri = plugins[0]!.GetValue<string>();
        var pluginPath = new Uri(pluginUri).LocalPath;
        Assert.True(File.Exists(pluginPath));

        var scriptText = await File.ReadAllTextAsync(pluginPath);
        Assert.Contains("create_seat", scriptText, StringComparison.Ordinal);

        // Execute the generated ESM plugin under Node to verify tool.execute.before signs bdtool-mcp_subagent__create_seat.
        var runnerPath = Path.Combine(_rootDir, "verify-hook.mjs");
        var runnerScript = """
            import pluginFactory from PLUGIN_URI;
            const plugin = await pluginFactory();
            const payload = { args: { title: 'Writer Seat', role: 'executor', permissionMode: 'full' } };
            await plugin['tool.execute.before']({ tool: 'bdtool-mcp_subagent__create_seat', sessionID: 'ses-stage44-hook' }, payload);
            console.log(JSON.stringify(payload.args));
            """.Replace("PLUGIN_URI", JsonSerializer.Serialize(pluginUri), StringComparison.Ordinal);
        await File.WriteAllTextAsync(runnerPath, runnerScript, new UTF8Encoding(false));

        var nodeStart = new ProcessStartInfo("node", $"\"{runnerPath}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = Process.Start(nodeStart)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        Assert.True(proc.ExitCode == 0, $"Node hook verification failed: {stderr}");

        var signedArgs = JsonSerializer.Deserialize<JsonElement>(stdout.Trim());
        Assert.True(signedArgs.TryGetProperty(WorkbenchSubagentChannel.ProofArgument, out var proofProp));
        var proof = proofProp.GetString();
        Assert.False(string.IsNullOrWhiteSpace(proof));
        var parts = proof!.Split('.', 2);
        Assert.Equal(2, parts.Length);
        var decodedBody = JsonSerializer.Deserialize<JsonElement>(Convert.FromBase64String(parts[0]));
        Assert.Equal("subagent__create_seat", decodedBody.GetProperty("name").GetString());
        Assert.Equal("ses-stage44-hook", decodedBody.GetProperty("session").GetString());
    }

    [Fact]
    public async Task Stage44_OpenCodeWritableCaller_AfterReadOnlyResearcher_SynthesizesWritableDirectSeatForWriteDispatch()
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            DataRoot = _dataDir,
            EditorProvider = "akio",
            CatalogPath = RepoPaths.CatalogFile
        });
        var profiles = new FileModelProfileStore(_dataDir);
        profiles.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "DirectWorker",
            ModelId = "worker-model",
            BaseUrl = "https://mock.local/v1",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            ApiKey = "mock"
        });

        File.WriteAllText(Path.Combine(_projectDir, "spec.md"), "# Read Spec\n");
        const string targetPath = "Assets/Stage44/GeneratedWriter.cs";
        const string expectedContent = "public sealed class GeneratedWriter {}\n";

        var steps = new Queue<string>(["read-finish", "write-apply", "write-finish"]);
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            var body = await req.Content!.ReadFromJsonAsync<JsonElement>(ct);
            var step = steps.Dequeue();
            if (step == "read-finish")
            {
                return InspectionCompletion("""{"conclusion":"read ok","evidence":["spec.md"],"unverified":[],"decisions":[]}""");
            }

            if (step == "write-apply")
            {
                var tools = body.GetProperty("tools").EnumerateArray()
                    .Select(t => t.GetProperty("function").GetProperty("name").GetString())
                    .ToArray();
                Assert.Contains("workspace__apply", tools);
                return ToolCallSse("apply-1", "workspace__apply", JsonSerializer.Serialize(new
                {
                    relativePath = targetPath,
                    content = expectedContent,
                    expectedSha256 = "",
                    createIfMissing = true,
                    dryRun = false
                }));
            }

            var toolMsg = ReadLastToolMessage(body);
            var toolResult = JsonSerializer.Deserialize<JsonElement>(toolMsg);
            Assert.Equal("completed", toolResult.GetProperty("status").GetString());
            return InspectionCompletion("""{"conclusion":"written ok","evidence":["Assets/Stage44/GeneratedWriter.cs"],"unverified":[],"decisions":[]}""");
        });

        var service = new AgentWorkbenchService(
            profiles,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: new AgentSessionStore(),
            httpMessageHandler: handler);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var gateway = CreateTestGateway(runtime, profiles, service);
        await gateway.StartAsync();
        using var http = CreateClient(gateway);
        var ws = await CreateWorkspaceAsync(http, token);

        using var parentResp = await http.PostAsJsonAsync("/api/v1/groups", new
        {
            workspaceId = ws,
            title = "opencode-parent",
            provider = "opencode",
            instanceId = "opencode",
            model = "opencode-native/claude"
        }, token);
        parentResp.EnsureSuccessStatusCode();
        var caller = (await parentResp.Content.ReadFromJsonAsync<JsonElement>(token))
            .GetProperty("seat").GetProperty("id").GetString()!;
        (await http.PatchAsJsonAsync($"/api/v1/seats/{caller}", new { permissionMode = "full" }, token)).EnsureSuccessStatusCode();

        // 1. Dispatch a read-only researcher first, creating an idle read-only direct-model worker seat in the workspace.
        var readCard = new
        {
            goal = "inspect spec.md",
            background = "prior read-only research",
            readScope = "spec.md",
            writeScope = "none",
            acceptanceCriteria = "summary produced",
            stopConditions = "none"
        };
        var readReq = new DirectLlmAgentRunner.SubagentToolRequest(
            "subagent__dispatch",
            "",
            "inspect spec.md",
            Role: "researcher",
            FormationId: null,
            TaskId: null,
            Async: false,
            DispatchId: null,
            DispatchIds: null,
            TimeoutSeconds: null,
            RequestId: "stage44-read-first",
            TaskCardJson: JsonSerializer.Serialize(readCard));
        var readReceipt = JsonSerializer.Deserialize<JsonElement>(
            await gateway.HandleSubagentToolFromTurnAsync(caller, readReq, token));
        Assert.True(
            readReceipt.GetProperty("status").GetString() == "completed",
            $"Expected read-only researcher dispatch completed, got: {readReceipt.GetRawText()}");
        var readOnlySeatId = readReceipt.GetProperty("seatId").GetString()!;

        var storeAfterRead = new WorkbenchWorkspaceStore(_storageDir);
        var readOnlySeat = storeAfterRead.FindSeat(readOnlySeatId);
        Assert.NotNull(readOnlySeat);
        Assert.NotEqual("full", readOnlySeat!.PermissionMode);
        Assert.Equal("ask", readOnlySeat.PermissionMode);

        // 2. Preflight & dispatch a write subagent__dispatch with omitted seatId.
        // Must synthesize a new writable direct-model worker seat instead of failing TASK_CAPABILITY_UNSUPPORTED!
        var writeCard = new
        {
            goal = "create GeneratedWriter.cs",
            background = "follow-up write after read-only researcher",
            readScope = "spec.md",
            writeScope = targetPath,
            acceptanceCriteria = "GeneratedWriter.cs exists",
            stopConditions = "none"
        };

        using var preflightResp = await http.PostAsJsonAsync($"/api/v1/seats/{caller}/subagents/preflight", new
        {
            taskCard = writeCard
        }, token);
        preflightResp.EnsureSuccessStatusCode();
        var preflightJson = await preflightResp.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.True(
            preflightJson.GetProperty("supported").GetBoolean(),
            $"Expected preflight supported=true, got: {preflightJson.GetRawText()}");
        Assert.Equal("direct-model", preflightJson.GetProperty("selectedBackend").GetString());

        var writeReq = new DirectLlmAgentRunner.SubagentToolRequest(
            "subagent__dispatch",
            "",
            "create GeneratedWriter.cs",
            Role: "executor",
            FormationId: null,
            TaskId: null,
            Async: false,
            DispatchId: null,
            DispatchIds: null,
            TimeoutSeconds: null,
            RequestId: "stage44-write-second",
            TaskCardJson: JsonSerializer.Serialize(writeCard));
        var writeReceipt = JsonSerializer.Deserialize<JsonElement>(
            await gateway.HandleSubagentToolFromTurnAsync(caller, writeReq, token));
        Assert.True(
            writeReceipt.GetProperty("status").GetString() == "completed",
            $"Expected write dispatch completed, got: {writeReceipt.GetRawText()}");
        var writerSeatId = writeReceipt.GetProperty("seatId").GetString()!;
        Assert.NotEqual(readOnlySeatId, writerSeatId);
        Assert.Empty(steps);

        var fullTarget = Path.Combine(_projectDir, targetPath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(fullTarget));
        Assert.Equal(expectedContent, File.ReadAllText(fullTarget));

        // 3. A truly read-only caller MUST still be rejected for write dispatch (no permission escalation).
        using var readOnlyCallerResp = await http.PostAsJsonAsync("/api/v1/groups", new
        {
            workspaceId = ws,
            title = "opencode-readonly-parent",
            provider = "opencode",
            instanceId = "opencode",
            model = "opencode-native/claude"
        }, token);
        readOnlyCallerResp.EnsureSuccessStatusCode();
        var readOnlyCaller = (await readOnlyCallerResp.Content.ReadFromJsonAsync<JsonElement>(token))
            .GetProperty("seat").GetProperty("id").GetString()!;
        (await http.PatchAsJsonAsync($"/api/v1/seats/{readOnlyCaller}", new { permissionMode = "ask" }, token)).EnsureSuccessStatusCode();

        using var deniedPreflightResp = await http.PostAsJsonAsync($"/api/v1/seats/{readOnlyCaller}/subagents/preflight", new
        {
            taskCard = writeCard
        }, token);
        deniedPreflightResp.EnsureSuccessStatusCode();
        var deniedPreflight = await deniedPreflightResp.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.False(deniedPreflight.GetProperty("supported").GetBoolean());

        var deniedWriteReq = new DirectLlmAgentRunner.SubagentToolRequest(
            "subagent__dispatch",
            "",
            "should fail for read-only caller",
            Role: "executor",
            FormationId: null,
            TaskId: null,
            Async: false,
            DispatchId: null,
            DispatchIds: null,
            TimeoutSeconds: null,
            RequestId: "stage44-write-denied",
            TaskCardJson: JsonSerializer.Serialize(writeCard));
        var deniedReceipt = JsonSerializer.Deserialize<JsonElement>(
            await gateway.HandleSubagentToolFromTurnAsync(readOnlyCaller, deniedWriteReq, token));
        Assert.Equal("failed", deniedReceipt.GetProperty("status").GetString());
        Assert.Equal("TASK_CAPABILITY_UNSUPPORTED", deniedReceipt.GetProperty("errorCode").GetString());
        Assert.Contains("workspace.apply", deniedReceipt.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stage44_OpenCodeAcpAdapter_ReadOnlyPermission_AllowsExternalDirectoryRead_AndRejectsEditWithRejectOnce()
    {
        var recordedFile = Path.Combine(_rootDir, "permission-outcomes.json");
        var mockExec = WriteNodeLauncher("mock-oc-perm", """
            const fs = require('fs');
            const readline = require('readline');
            const outFile = OUT_FILE_JSON;
            const recorded = {
              envConfig: process.env.OPENCODE_CONFIG_CONTENT || null,
              outcomes: {}
            };
            let promptId = null;
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on('line', (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              if (msg.method === 'initialize') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { protocolVersion: 1 } }));
                return;
              }
              if (msg.method === 'session/new') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { sessionId: 'ses-perm-1' } }));
                return;
              }
              if (msg.method === 'session/prompt') {
                promptId = msg.id;
                console.log(JSON.stringify({
                  jsonrpc: '2.0',
                  id: 101,
                  method: 'session/request_permission',
                  params: {
                    sessionId: 'ses-perm-1',
                    toolCall: { toolCallId: 'tc-ext', title: 'external_directory', kind: 'read', rawInput: { filepath: 'C:\\temp\\.bdtool\\notes.md' } },
                    options: [
                      { optionId: 'allow_once', kind: 'allow_once', name: 'Allow once' },
                      { optionId: 'reject_once', kind: 'reject_once', name: 'Reject once' }
                    ]
                  }
                }));
                return;
              }
              if (msg.id === 101 && msg.result) {
                recorded.outcomes.externalRead = msg.result.outcome;
                console.log(JSON.stringify({
                  jsonrpc: '2.0',
                  id: 102,
                  method: 'session/request_permission',
                  params: {
                    sessionId: 'ses-perm-1',
                    toolCall: { toolCallId: 'tc-edit', title: 'edit src/App.cs', kind: 'edit', rawInput: { filepath: 'src/App.cs', oldString: 'a', newString: 'b' } },
                    options: [
                      { optionId: 'allow_once', kind: 'allow_once', name: 'Allow once' },
                      { optionId: 'reject_once', kind: 'reject_once', name: 'Reject once' }
                    ]
                  }
                }));
                return;
              }
              if (msg.id === 102 && msg.result) {
                recorded.outcomes.edit = msg.result.outcome;
                fs.writeFileSync(outFile, JSON.stringify(recorded));
                if (msg.result.outcome && msg.result.outcome.outcome === 'selected' && msg.result.outcome.optionId === 'reject_once') {
                  console.log(JSON.stringify({
                    jsonrpc: '2.0',
                    method: 'session/update',
                    params: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'Read succeeded and edit was rejected cleanly.' } }
                  }));
                  console.log(JSON.stringify({ jsonrpc: '2.0', id: promptId, result: { stopReason: 'end_turn' } }));
                } else {
                  console.log(JSON.stringify({ jsonrpc: '2.0', id: promptId, result: { stopReason: 'cancelled' } }));
                }
              }
            });
            """.Replace("OUT_FILE_JSON", JsonSerializer.Serialize(recordedFile), StringComparison.Ordinal));

        var adapter = new OpenCodeAcpAdapter(executablePathOverride: mockExec);
        var session = new AgentSessionRecord { SessionId = "s-perm", ProjectPath = _projectDir };
        var request = new AgentTurnRequest
        {
            SessionId = session.SessionId,
            ProjectPath = _projectDir,
            Prompt = "inspect external artifact then attempt edit",
            PermissionMode = AgentPermissionMode.ReadOnly
        };
        var message = new AgentMessageRecord { Role = "assistant" };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await adapter.RunTurnAsync(session, request, null, null, message, "turn-perm", _ => { }, null, cts.Token);

        Assert.Equal("Read succeeded and edit was rejected cleanly.", message.Content);
        Assert.True(File.Exists(recordedFile));
        var recorded = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(recordedFile));

        var extOutcome = recorded.GetProperty("outcomes").GetProperty("externalRead");
        Assert.Equal("selected", extOutcome.GetProperty("outcome").GetString());
        Assert.Equal("allow_once", extOutcome.GetProperty("optionId").GetString());

        var editOutcome = recorded.GetProperty("outcomes").GetProperty("edit");
        Assert.Equal("selected", editOutcome.GetProperty("outcome").GetString());
        Assert.Equal("reject_once", editOutcome.GetProperty("optionId").GetString());

        var envConfigRaw = recorded.GetProperty("envConfig").GetString();
        Assert.False(string.IsNullOrWhiteSpace(envConfigRaw));
        var envConfig = JsonSerializer.Deserialize<JsonElement>(envConfigRaw!);
        var perm = envConfig.GetProperty("permission");
        Assert.Equal("allow", perm.GetProperty("external_directory").GetString());
        Assert.Equal("deny", perm.GetProperty("edit").GetString());
        Assert.Equal("deny", perm.GetProperty("bash").GetString());
    }

    [Fact]
    public async Task Stage44_OpenCodeAcpAdapter_EmptyEndTurnAfterToolCall_TriggersOneWrapUpPrompt()
    {
        var promptCountFile = Path.Combine(_rootDir, "prompt-count.txt");
        var mockExec = WriteNodeLauncher("mock-oc-wrapup", """
            const fs = require('fs');
            const readline = require('readline');
            const countFile = COUNT_FILE_JSON;
            let promptCount = 0;
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on('line', (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              if (msg.method === 'initialize') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { protocolVersion: 1 } }));
                return;
              }
              if (msg.method === 'session/new') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { sessionId: 'ses-wrapup-1' } }));
                return;
              }
              if (msg.method === 'session/prompt') {
                promptCount++;
                fs.writeFileSync(countFile, String(promptCount));
                if (promptCount === 1) {
                  console.log(JSON.stringify({
                    jsonrpc: '2.0',
                    method: 'session/update',
                    params: { sessionUpdate: 'tool_call', toolCallId: 'tc-read-1', title: 'read spec.md', kind: 'read', status: 'in_progress' }
                  }));
                  console.log(JSON.stringify({
                    jsonrpc: '2.0',
                    method: 'session/update',
                    params: { sessionUpdate: 'tool_call_update', toolCallId: 'tc-read-1', status: 'completed', rawOutput: 'spec ok' }
                  }));
                  // Empty end_turn after tool call!
                  console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { stopReason: 'end_turn' } }));
                  return;
                }
                console.log(JSON.stringify({
                  jsonrpc: '2.0',
                  method: 'session/update',
                  params: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: '最终结论：spec.md 校验通过。' } }
                }));
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { stopReason: 'end_turn' } }));
              }
            });
            """.Replace("COUNT_FILE_JSON", JsonSerializer.Serialize(promptCountFile), StringComparison.Ordinal));

        var adapter = new OpenCodeAcpAdapter(executablePathOverride: mockExec);
        var session = new AgentSessionRecord { SessionId = "s-wrapup", ProjectPath = _projectDir };
        var request = new AgentTurnRequest { SessionId = session.SessionId, ProjectPath = _projectDir, Prompt = "inspect and summarize" };
        var message = new AgentMessageRecord { Role = "assistant" };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await adapter.RunTurnAsync(session, request, null, null, message, "turn-wrapup", _ => { }, null, cts.Token);

        Assert.Equal("最终结论：spec.md 校验通过。", message.Content);
        Assert.Equal("2", (await File.ReadAllTextAsync(promptCountFile)).Trim());
        Assert.Single(message.ToolCalls);
    }

    [Fact]
    public async Task Stage44_OpenCodeAcpAdapter_StderrInfoNoiseFiltered_ErrorAndCrashLinesPreserved()
    {
        var mockExec = WriteNodeLauncher("mock-oc-stderr", """
            const readline = require('readline');
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on('line', (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              if (msg.method === 'initialize') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { protocolVersion: 1 } }));
                return;
              }
              if (msg.method === 'session/new') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { sessionId: 'ses-stderr-1' } }));
                return;
              }
              if (msg.method === 'session/prompt') {
                console.error('time=2026-12-15T10:00:00Z level=INFO msg="routine startup chatter 1"');
                console.error('INFO  2026-12-15T10:00:01 +5ms service=acp routine info noise');
                console.error('time=2026-12-15T10:00:02Z level=DEBUG msg="debug trace noise"');
                console.error('time=2026-12-15T10:00:03Z level=ERROR msg="provider quota exhausted"');
                console.error('plain unhandled crash line');
                process.exit(1);
              }
            });
            """);

        var adapter = new OpenCodeAcpAdapter(executablePathOverride: mockExec);
        var session = new AgentSessionRecord { SessionId = "s-stderr", ProjectPath = _projectDir };
        var request = new AgentTurnRequest { SessionId = session.SessionId, ProjectPath = _projectDir, Prompt = "trigger error" };
        var message = new AgentMessageRecord { Role = "assistant" };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            adapter.RunTurnAsync(session, request, null, null, message, "turn-stderr", _ => { }, null, cts.Token));

        Assert.DoesNotContain("routine startup chatter 1", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("routine info noise", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("debug trace noise", ex.Message, StringComparison.Ordinal);
        Assert.Contains("provider quota exhausted", ex.Message, StringComparison.Ordinal);
        Assert.Contains("plain unhandled crash line", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stage44_OpenCodeAcpAdapter_SilentWedgedProcess_FailsWithTimeoutWithinThreeSeconds()
    {
        var mockExec = WriteNodeLauncher("mock-oc-silent-wedge", """
            const readline = require('readline');
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on('line', (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              if (msg.method === 'initialize') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { protocolVersion: 1 } }));
                return;
              }
              if (msg.method === 'session/new') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { sessionId: 'ses-wedge-1' } }));
                return;
              }
              if (msg.method === 'session/prompt') {
                // Deliberately emit nothing and stay wedged silently.
                setInterval(() => {}, 60000);
              }
            });
            """);

        var adapter = new OpenCodeAcpAdapter(
            executablePathOverride: mockExec,
            backendOptions: new WorkbenchBackendOptions
            {
                CliFirstActivityTimeout = TimeSpan.FromMilliseconds(500)
            });
        var session = new AgentSessionRecord { SessionId = "s-wedge", ProjectPath = _projectDir };
        var request = new AgentTurnRequest { SessionId = session.SessionId, ProjectPath = _projectDir, Prompt = "wedge silently" };
        var message = new AgentMessageRecord { Role = "assistant" };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<TimeoutException>(() =>
            adapter.RunTurnAsync(session, request, null, null, message, "turn-wedge", _ => { }, null, cts.Token));
        sw.Stop();

        Assert.False(cts.IsCancellationRequested);
        Assert.Contains("first-activity", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Expected timeout failure within 3s, actual: {sw.Elapsed.TotalMilliseconds:F0}ms");
    }

    [Fact]
    public async Task Stage44_WindowsCmdLauncher_UsesUtf8CodepageAndPreservesChinesePath()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var chineseDir = Path.Combine(_rootDir, "中文工程目录");
        Directory.CreateDirectory(chineseDir);
        var echoCmd = WriteNodeLauncher("mock-utf8-cwd", """
            const idx = process.argv.indexOf('--cwd');
            console.log(idx >= 0 ? process.argv[idx + 1] : '');
            """);

        var startInfo = CliAgentLocator.CreateProcessStartInfo(echoCmd, ["--cwd", chineseDir], chineseDir);
        Assert.Equal("cmd.exe", startInfo.FileName);
        Assert.Contains("chcp 65001 >nul & ", startInfo.Arguments, StringComparison.Ordinal);

        using var proc = Process.Start(startInfo)!;
        var output = (await proc.StandardOutput.ReadToEndAsync()).Trim();
        await proc.WaitForExitAsync();
        Assert.Equal(0, proc.ExitCode);
        Assert.Equal(chineseDir, output);
    }

    private string WriteNodeLauncher(string name, string jsBody)
    {
        var jsPath = Path.Combine(_rootDir, name + ".js");
        File.WriteAllText(jsPath, jsBody, new UTF8Encoding(false));

        if (OperatingSystem.IsWindows())
        {
            var cmdPath = Path.Combine(_rootDir, name + ".cmd");
            File.WriteAllText(cmdPath, $"@echo off\r\nnode \"{jsPath}\" %*\r\n", new UTF8Encoding(false));
            return cmdPath;
        }

        var shPath = Path.Combine(_rootDir, name + ".sh");
        File.WriteAllText(shPath, $"#!/usr/bin/env sh\nexec node \"{jsPath}\" \"$@\"\n", new UTF8Encoding(false));
        File.SetUnixFileMode(shPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return shPath;
    }

    [Fact]
    public async Task Stage44_CreateSeatFullAndAuto_ReusesVirginOwnedSeat_AllowsScopedWrite_CollapsesEmpty_AndDoesNotLeakToSidebar()
    {
        var targetFile = "Assets/Scripts/CreatedByWorker.cs";
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            DataRoot = _dataDir,
            CatalogPath = RepoPaths.CatalogFile
        });
        var profiles = new FileModelProfileStore(_dataDir);
        var profile = profiles.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Stage44SeatFix",
            ModelId = "worker-model",
            BaseUrl = "https://mock.local/v1",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            ApiKey = "mock"
        });
        var modelKey = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId);

        var releaseParent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new Queue<string>(["apply", "done"]);
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            var bodyText = await req.Content!.ReadAsStringAsync(ct);
            if (bodyText.Contains("HOLD_PARENT_TURN", StringComparison.Ordinal))
            {
                await releaseParent.Task.WaitAsync(ct);
                return InspectionCompletion("parent done");
            }

            var body = JsonSerializer.Deserialize<JsonElement>(bodyText);
            var step = calls.Dequeue();
            if (step == "apply")
            {
                return ToolCallSse("call-apply", "workspace__apply", JsonSerializer.Serialize(new
                {
                    relativePath = targetFile,
                    content = "public class CreatedByWorker {}\n",
                    expectedSha256 = "",
                    createIfMissing = true,
                    dryRun = false
                }));
            }

            var toolMsg = ReadLastToolMessage(body);
            Assert.Contains("\"status\":\"completed\"", toolMsg, StringComparison.Ordinal);
            return InspectionCompletion("write done");
        });

        var service = new AgentWorkbenchService(
            profiles,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: new AgentSessionStore(),
            httpMessageHandler: handler);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var gateway = CreateTestGateway(runtime, profiles, service);
        await gateway.StartAsync();
        using var http = CreateClient(gateway);
        var ws = await CreateWorkspaceAsync(http, token);

        using var parentResp = await http.PostAsJsonAsync("/api/v1/groups", new
        {
            workspaceId = ws,
            title = "Main Seat",
            provider = "dsh",
            instanceId = "direct-model",
            model = modelKey
        }, token);
        parentResp.EnsureSuccessStatusCode();
        var caller = (await parentResp.Content.ReadFromJsonAsync<JsonElement>(token))
            .GetProperty("seat").GetProperty("id").GetString()!;
        (await http.PatchAsJsonAsync($"/api/v1/seats/{caller}", new { permissionMode = "full" }, token)).EnsureSuccessStatusCode();

        using var holdResp = await http.PostAsJsonAsync($"/api/v1/seats/{caller}/messages", new
        {
            clientRequestId = "req-hold-stage44-1",
            prompt = "HOLD_PARENT_TURN"
        }, token);
        holdResp.EnsureSuccessStatusCode();
        var parentTurnId = (await holdResp.Content.ReadFromJsonAsync<JsonElement>(token))
            .GetProperty("receipt").GetProperty("turnId").GetString()!;

        try
        {
            // 1. subagent__create_seat with permissionMode="full" persists "full" and AgentPermissionMode.AutoApprove on disk.
            var fullCreateJson = await gateway.HandleSubagentToolFromTurnAsync(
                caller,
                new DirectLlmAgentRunner.SubagentToolRequest(
                    DirectLlmAgentRunner.CreateSeatTool, "", "", "executor", null, null, false, null, null, null,
                    Title: "Full Worker", PermissionMode: "full"),
                token,
                ws,
                parentTurnId);
            var fullCreated = JsonSerializer.Deserialize<JsonElement>(fullCreateJson);
            Assert.Equal("completed", fullCreated.GetProperty("status").GetString());
            Assert.Equal("full", fullCreated.GetProperty("permissionMode").GetString());
            Assert.Equal("autoApprove", fullCreated.GetProperty("agentPermissionMode").GetString());
            var fullSeatId = fullCreated.GetProperty("seatId").GetString()!;
            var fullDiskSession = service.GetSession(_projectDir, fullSeatId);
            Assert.NotNull(fullDiskSession);
            Assert.Equal(AgentPermissionMode.AutoApprove, fullDiskSession!.PermissionMode);
            Assert.True(fullDiskSession.IsInternal);

            // Empty unused seat (attempts: []) can be collapsed cleanly!
            var collapseJson = await gateway.HandleSubagentToolFromTurnAsync(
                caller,
                new DirectLlmAgentRunner.SubagentToolRequest(
                    DirectLlmAgentRunner.CollapseSeatTool, fullSeatId, "", null, null, null, false, null, null, null),
                token,
                ws,
                parentTurnId);
            var collapsed = JsonSerializer.Deserialize<JsonElement>(collapseJson);
            Assert.Equal("completed", collapsed.GetProperty("status").GetString());
            Assert.True(collapsed.GetProperty("collapsed").GetBoolean());

            // 2. subagent__create_seat(permissionMode="auto") + subagent__dispatch(seatId: autoSeatId, freshContext: true)
            //    MUST reuse autoSeatId (no empty shell!) AND allow scoped workspace__apply without hanging on ConfirmWrites!
            var autoCreateJson = await gateway.HandleSubagentToolFromTurnAsync(
                caller,
                new DirectLlmAgentRunner.SubagentToolRequest(
                    DirectLlmAgentRunner.CreateSeatTool, "", "", "executor", null, null, false, null, null, null,
                    Title: "Scoped Auto Worker", PermissionMode: "auto"),
                token,
                ws,
                parentTurnId);
            var autoSeatId = JsonSerializer.Deserialize<JsonElement>(autoCreateJson).GetProperty("seatId").GetString()!;
            var writeCard = JsonSerializer.Serialize(new
            {
                goal = "Create CreatedByWorker.cs",
                background = "Stage 44.1 test",
                readScope = "none",
                writeScope = targetFile,
                acceptanceCriteria = "file created",
                stopConditions = "error"
            });
            var dispatchJson = await gateway.HandleSubagentToolFromTurnAsync(
                caller,
                new DirectLlmAgentRunner.SubagentToolRequest(
                    "subagent__dispatch",
                    autoSeatId,
                    "Create target file",
                    "executor",
                    null,
                    null,
                    false,
                    null,
                    null,
                    null,
                    RequestId: "reuse-virgin-seat",
                    FreshContext: true,
                    TaskCardJson: writeCard),
                token,
                ws,
                parentTurnId);
            var dispatchRes = JsonSerializer.Deserialize<JsonElement>(dispatchJson);
            Assert.Equal("completed", dispatchRes.GetProperty("status").GetString());
            Assert.Equal(autoSeatId, dispatchRes.GetProperty("seatId").GetString());
            Assert.True(File.Exists(Path.Combine(_projectDir, targetFile)));

            // 3. Reloading bootstrap on a fresh store MUST NOT import internal subagent/workflow sessions as top-level sidebar conversations.
            var wfSession = service.CreateSession(_projectDir, "Workflow wf-abc123 · Execute", AgentWorkbenchService.DirectModelBackendId, profile.Id, AgentPermissionMode.AutoApprove);
            service.MarkSessionInternal(_projectDir, wfSession.SessionId);
            var freshStoreDir = Path.Combine(_rootDir, "fresh-store");
            Directory.CreateDirectory(freshStoreDir);
            var freshStore = new WorkbenchWorkspaceStore(freshStoreDir);
            var freshWs = freshStore.UpsertWorkspace(_projectDir, "Reloaded", false, null);
            freshStore.ImportWorkbenchSessions(freshWs, service.ListSessions(_projectDir));
            Assert.DoesNotContain(freshStore.ListSeats(), s => s.Id == fullSeatId || s.Id == autoSeatId || s.Id == wfSession.SessionId);
        }
        finally
        {
            releaseParent.TrySetResult();
        }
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
        using var resp = await http.PostAsJsonAsync("/api/v1/workspaces", new { rootPath = _projectDir, name = "Stage44" }, token);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("id").GetString()!;
    }

    private static HttpResponseMessage SseResponse(string sse) =>
        new(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };

    private static HttpResponseMessage InspectionCompletion(string text)
    {
        var response = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } });
        return SseResponse("data: " + response + "\n\ndata: [DONE]\n\n");
    }

    private static HttpResponseMessage ToolCallSse(string id, string name, string arguments)
    {
        var call = new { index = 0, id, function = new { name, arguments } };
        var delta = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { tool_calls = new[] { call } } } } });
        return SseResponse("data: " + delta + "\n\ndata: [DONE]\n\n");
    }

    private static string ReadLastToolMessage(JsonElement body) =>
        body.GetProperty("messages").EnumerateArray()
            .Last(m => m.GetProperty("role").GetString() == "tool")
            .GetProperty("content").GetString()!;

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
