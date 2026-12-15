using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Contracts.Workbench;
using BDTool.Orchestration.Workbench;
using BDTool.Orchestration.Workflow;

namespace BDTool.Tests;

public sealed class Stage43AuthoritativeCancelTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _projectDir;
    private readonly string _storageDir;
    private readonly List<string> _pidFiles = new();

    public Stage43AuthoritativeCancelTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "BDTool_Stage43Cancel_" + Guid.NewGuid().ToString("N")[..8]);
        _projectDir = Path.Combine(_rootDir, "project");
        _storageDir = Path.Combine(_rootDir, "storage");
        Directory.CreateDirectory(_projectDir);
        Directory.CreateDirectory(_storageDir);
    }

    public void Dispose()
    {
        foreach (var pidFile in _pidFiles)
        {
            try
            {
                if (File.Exists(pidFile) && int.TryParse(File.ReadAllText(pidFile).Trim(), out var pid))
                {
                    using var p = Process.GetProcessById(pid);
                    if (!p.HasExited)
                    {
                        p.Kill(entireProcessTree: true);
                    }
                }
            }
            catch
            {
            }
        }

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
    public async Task OpenCodeAcpAdapter_HangingChildAfterPrompt_CancelsCleanlyWithinThreeSeconds()
    {
        var mockExec = WriteNodeLauncher("mock-opencode-hang", """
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
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { sessionId: 'ses-stage43-hang' } }));
                return;
              }
              if (msg.method === 'session/set_model') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: {} }));
                return;
              }
              if (msg.method === 'session/prompt') {
                console.log(JSON.stringify({
                  jsonrpc: '2.0',
                  method: 'session/update',
                  params: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'working...' } }
                }));
                // Deliberately hang silently and ignore session/cancel
                setInterval(() => {}, 60000);
              }
            });
            """);

        var adapter = new OpenCodeAcpAdapter(executablePathOverride: mockExec);
        var session = new AgentSessionRecord { SessionId = "s-oc-hang", ProjectPath = _projectDir };
        var request = new AgentTurnRequest { SessionId = session.SessionId, ProjectPath = _projectDir, Prompt = "hang now" };
        var message = new AgentMessageRecord { Role = "assistant" };

        var promptStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var turnCts = new CancellationTokenSource();

        var runTask = adapter.RunTurnAsync(
            session,
            request,
            profile: null,
            apiKey: null,
            message,
            turnId: "turn-oc-hang",
            onEvent: ev =>
            {
                if (ev.Kind == AgentStreamEventKind.TextDelta && !string.IsNullOrEmpty(ev.Text))
                {
                    promptStarted.TrySetResult();
                }
            },
            approveMutatingToolAsync: null,
            cancellationToken: turnCts.Token);

        await promptStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var sw = Stopwatch.StartNew();
        await turnCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await runTask);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Expected cancel within 3s, actual: {sw.Elapsed.TotalMilliseconds:F0}ms");
    }

    [Fact]
    public async Task OpenCodeAcpAdapter_GrandchildKeepsStderrOpenAfterExit_CompletesWithinThreeSeconds()
    {
        var pidFile = Path.Combine(_rootDir, "oc-grandchild.pid");
        _pidFiles.Add(pidFile);

        var mockExec = WriteNodeLauncher("mock-opencode-stderr-leak", """
            const fs = require('fs');
            const { spawn } = require('child_process');
            const readline = require('readline');
            const pidFile = PID_FILE_JSON;
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on('line', (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              if (msg.method === 'initialize') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { protocolVersion: 1 } }));
                return;
              }
              if (msg.method === 'session/new') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { sessionId: 'ses-stage43-leak' } }));
                return;
              }
              if (msg.method === 'session/prompt') {
                const gc = spawn(process.execPath, ['-e', 'setTimeout(() => {}, 15000)'], {
                  detached: true,
                  stdio: ['ignore', 'ignore', 2]
                });
                fs.writeFileSync(pidFile, String(gc.pid));
                gc.unref();
                console.log(JSON.stringify({
                  jsonrpc: '2.0',
                  method: 'session/update',
                  params: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'exiting-now' } }
                }));
                console.error('stderr-before-crash');
                process.exit(1);
              }
            });
            """.Replace("PID_FILE_JSON", JsonSerializer.Serialize(pidFile), StringComparison.Ordinal));

        var adapter = new OpenCodeAcpAdapter(executablePathOverride: mockExec);
        var session = new AgentSessionRecord { SessionId = "s-oc-leak", ProjectPath = _projectDir };
        var request = new AgentTurnRequest { SessionId = session.SessionId, ProjectPath = _projectDir, Prompt = "crash with leaked stderr" };
        var message = new AgentMessageRecord { Role = "assistant" };

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var sw = new Stopwatch();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await adapter.RunTurnAsync(
                session,
                request,
                profile: null,
                apiKey: null,
                message,
                turnId: "turn-oc-leak",
                onEvent: ev =>
                {
                    if (ev.Kind == AgentStreamEventKind.TextDelta && !sw.IsRunning)
                    {
                        sw.Start();
                    }
                },
                approveMutatingToolAsync: null,
                cancellationToken: timeoutCts.Token));
        sw.Stop();

        Assert.True(sw.Elapsed > TimeSpan.Zero, "Expected child to emit chunk before exiting.");
        Assert.Contains("stderr-before-crash", ex.Message, StringComparison.Ordinal);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Expected bounded stderr exit within 3s, actual: {sw.Elapsed.TotalMilliseconds:F0}ms");
    }

    [Fact]
    public async Task GenericAcpAdapter_GrandchildKeepsStderrOpenAfterExit_CompletesWithinThreeSeconds()
    {
        var pidFile = Path.Combine(_rootDir, "generic-grandchild.pid");
        _pidFiles.Add(pidFile);

        var mockExec = WriteNodeLauncher("mock-generic-stderr-leak", """
            const fs = require('fs');
            const { spawn } = require('child_process');
            const readline = require('readline');
            const pidFile = PID_FILE_JSON;
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.once('line', () => {
              const gc = spawn(process.execPath, ['-e', 'setTimeout(() => {}, 15000)'], {
                detached: true,
                stdio: ['ignore', 'ignore', 2]
              });
              fs.writeFileSync(pidFile, String(gc.pid));
              gc.unref();
              console.log(JSON.stringify({ type: 'text', text: 'generic-ok' }));
              process.exit(0);
            });
            """.Replace("PID_FILE_JSON", JsonSerializer.Serialize(pidFile), StringComparison.Ordinal));

        var adapter = new GenericAcpAdapter(commandOverride: mockExec);
        var session = new AgentSessionRecord { SessionId = "s-gen-leak", ProjectPath = _projectDir };
        var request = new AgentTurnRequest { SessionId = session.SessionId, ProjectPath = _projectDir, Prompt = "hello" };
        var message = new AgentMessageRecord { Role = "assistant" };

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var sw = new Stopwatch();
        await adapter.RunTurnAsync(
            session,
            request,
            profile: null,
            message,
            "turn-gen-leak",
            ev =>
            {
                if (ev.Kind == AgentStreamEventKind.TextDelta && !sw.IsRunning)
                {
                    sw.Start();
                }
            },
            timeoutCts.Token);
        sw.Stop();

        Assert.Equal("generic-ok", message.Content);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Expected completion within 3s despite leaked stderr, actual: {sw.Elapsed.TotalMilliseconds:F0}ms");
    }

    [Fact]
    public async Task GenericAcpAdapter_HangingChild_CancelsCleanlyWithinThreeSeconds()
    {
        var mockExec = WriteNodeLauncher("mock-generic-hang", """
            const readline = require('readline');
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.once('line', () => {
              console.log(JSON.stringify({ type: 'text', text: 'started' }));
              setInterval(() => {}, 60000);
            });
            """);

        var adapter = new GenericAcpAdapter(commandOverride: mockExec);
        var session = new AgentSessionRecord { SessionId = "s-gen-hang", ProjectPath = _projectDir };
        var request = new AgentTurnRequest { SessionId = session.SessionId, ProjectPath = _projectDir, Prompt = "hang" };
        var message = new AgentMessageRecord { Role = "assistant" };

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var turnCts = new CancellationTokenSource();

        var runTask = adapter.RunTurnAsync(
            session,
            request,
            profile: null,
            message,
            "turn-gen-hang",
            ev =>
            {
                if (ev.Kind == AgentStreamEventKind.TextDelta && ev.Text == "started")
                {
                    started.TrySetResult();
                }
            },
            turnCts.Token);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var sw = Stopwatch.StartNew();
        await turnCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await runTask);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Expected cancel within 3s, actual: {sw.Elapsed.TotalMilliseconds:F0}ms");
    }

    [Fact]
    public async Task ExternalMcpStdioBridge_CancelledCall_ResetsProcessAndRecoversCleanly()
    {
        var mockMcp = WriteNodeLauncher("mock-mcp-cancel", """
            const readline = require('readline');
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on('line', (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              if (msg.method === 'initialize') {
                console.log(JSON.stringify({
                  jsonrpc: '2.0',
                  id: msg.id,
                  result: { protocolVersion: '2024-11-05', capabilities: {}, serverInfo: { name: 'mock', version: '1.0.0' } }
                }));
                return;
              }
              if (msg.method === 'tools/list') {
                console.log(JSON.stringify({
                  jsonrpc: '2.0',
                  id: msg.id,
                  result: {
                    tools: [{
                      name: 'probe',
                      description: 'probe tool',
                      inputSchema: { type: 'object', properties: { hang: { type: 'boolean' } } }
                    }]
                  }
                }));
                return;
              }
              if (msg.method === 'tools/call') {
                if (msg.params && msg.params.arguments && msg.params.arguments.hang) {
                  // Deliberately never reply
                  return;
                }
                console.log(JSON.stringify({
                  jsonrpc: '2.0',
                  id: msg.id,
                  result: { isError: false, content: [{ type: 'text', text: 'fresh-ok' }] }
                }));
              }
            });
            """);

        using var bridge = new ExternalMcpStdioBridge(
            explicitServers: [new ExternalMcpServerConfig("demo", mockMcp, Array.Empty<string>())],
            includeUserCodexConfig: false,
            requestTimeout: TimeSpan.FromSeconds(10));

        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var tools = await bridge.DiscoverToolsAsync(_projectDir, testCts.Token);
        var tool = Assert.Single(tools);

        using var cancelCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await bridge.InvokeToolAsync(
                tool.ToolName,
                "{\"hang\":true}",
                "call-hang",
                _projectDir,
                AgentPermissionMode.AutoApprove,
                permissionRules: null,
                approveMutatingToolAsync: null,
                cancellationToken: cancelCts.Token));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Expected MCP cancel within 3s, actual: {sw.Elapsed.TotalMilliseconds:F0}ms");

        // Follow-up call must succeed cleanly on a freshly respawned process (no stale stdout desync).
        var recovered = await bridge.InvokeToolAsync(
            tool.ToolName,
            "{\"hang\":false}",
            "call-recover",
            _projectDir,
            AgentPermissionMode.AutoApprove,
            permissionRules: null,
            approveMutatingToolAsync: null,
            cancellationToken: testCts.Token);

        Assert.False(recovered.IsError);
        Assert.Equal("completed", recovered.ToolCall.Status);
        Assert.Contains("fresh-ok", recovered.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkbenchSubagentChannel_DisposeAsync_ReturnsWithinTwoPointFiveSeconds_WhenHandlerBlocks()
    {
        const string parent = "ses_stage43_stuck";
        var handlerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockForever = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var scope = DirectLlmAgentRunner.BeginSubagentBridgeScope((_, _) =>
        {
            handlerEntered.TrySetResult();
            // Intentionally ignore CancellationToken and block indefinitely.
            return blockForever.Task;
        });

        using var turnCts = new CancellationTokenSource();
        var channel = new WorkbenchSubagentChannel(_projectDir, turnCts.Token);
        channel.BindSession(parent);

        try
        {
            byte[] key = new byte[32];
            using (var credential = new FileStream(channel.KeyFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                credential.ReadExactly(key);
            }

            var signingKey = HMACSHA256.HashData(key, "bdtool-opencode-hook-v1"u8);
            var body = new JsonObject
            {
                ["session"] = parent,
                ["name"] = "subagent__list_seats",
                ["nonce"] = Guid.NewGuid().ToString("N"),
                ["args"] = new JsonObject()
            };
            var bodyBytes = JsonSerializer.SerializeToUtf8Bytes(body);
            var mac = HMACSHA256.HashData(signingKey, bodyBytes);
            var signedArgs = JsonSerializer.SerializeToElement(new JsonObject
            {
                [WorkbenchSubagentChannel.ProofArgument] = Convert.ToBase64String(bodyBytes) + "." + Convert.ToHexString(mac)
            });

            using var clientCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var invokeTask = WorkbenchSubagentChannel.InvokeAsync(
                channel.Port,
                key,
                _projectDir,
                parent,
                "subagent__list_seats",
                signedArgs,
                clientCts.Token);

            await handlerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var sw = Stopwatch.StartNew();
            await channel.DisposeAsync();
            sw.Stop();

            Assert.True(
                sw.Elapsed < TimeSpan.FromMilliseconds(2500),
                $"Expected DisposeAsync within 2.5s despite blocked handler, actual: {sw.Elapsed.TotalMilliseconds:F0}ms");

            // Unblock stuck handler for clean teardown
            blockForever.TrySetResult("{\"status\":\"late\"}");
            try { await invokeTask; } catch { }
        }
        finally
        {
            blockForever.TrySetResult("{\"status\":\"late\"}");
        }
    }

    [Fact]
    public async Task WorkflowRunner_CancelRunAsync_CompletesWithinFourSeconds_WhenStepExecutorIgnoresCancellation()
    {
        var stepStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockStep = new TaskCompletionSource<WorkflowStepExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        var store = new FileWorkflowStore(_storageDir, () => [_projectDir]);
        var runner = new WorkflowRunner(
            store,
            new WorkflowWorktreeManager(_storageDir),
            new StubStepExecutor(_ =>
            {
                stepStarted.TrySetResult();
                // Intentionally ignore CancellationToken and block indefinitely.
                return blockStep.Task;
            }));

        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var created = await runner.CreateRunAsync(new WorkflowCreateRequest
        {
            WorkflowId = WorkflowCatalog.ReadonlyExploreApproveId,
            WorkspaceId = "ws-stage43-cancel",
            ProjectPath = _projectDir,
            SeatId = "seat-main",
            Objective = "test cancelling wedged step",
            AutoStart = false
        }, testCts.Token);

        var runTask = runner.StartRunAsync(created.RunId, CancellationToken.None);
        try
        {
            await stepStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var sw = Stopwatch.StartNew();
            var cancelled = await runner.CancelRunAsync(created.RunId, "authoritative cancel", testCts.Token);
            sw.Stop();

            Assert.Equal(WorkflowRunStatuses.Cancelled, cancelled.Status);
            Assert.Equal("authoritative cancel", cancelled.BlockedReason);
            Assert.True(
                sw.Elapsed < TimeSpan.FromSeconds(4),
                $"Expected CancelRunAsync within 4s despite wedged step, actual: {sw.Elapsed.TotalMilliseconds:F0}ms");

            var persisted = await runner.GetRunAsync(created.RunId, testCts.Token);
            Assert.NotNull(persisted);
            Assert.Equal(WorkflowRunStatuses.Cancelled, persisted!.Status);
        }
        finally
        {
            blockStep.TrySetResult(new WorkflowStepExecutionResult { Succeeded = false, ErrorMessage = "released after cancel" });
            try { await runTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
    }

    private string WriteNodeLauncher(string name, string jsBody)
    {
        var scriptPath = Path.Combine(_rootDir, name + ".js");
        File.WriteAllText(scriptPath, jsBody);

        if (OperatingSystem.IsWindows())
        {
            var cmdPath = Path.Combine(_rootDir, name + ".cmd");
            File.WriteAllText(cmdPath, $"@echo off\r\nnode \"{scriptPath}\" %*\r\n");
            return cmdPath;
        }

        var shPath = Path.Combine(_rootDir, name + ".sh");
        File.WriteAllText(shPath, $"#!/bin/sh\nexec node \"{scriptPath}\" \"$@\"\n");
        File.SetUnixFileMode(shPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return shPath;
    }

    private sealed class StubStepExecutor(Func<WorkflowStepExecutionRequest, Task<WorkflowStepExecutionResult>> handler) : IWorkflowStepExecutor
    {
        public Task<WorkflowStepExecutionResult> ExecuteStepAsync(WorkflowStepExecutionRequest request, CancellationToken cancellationToken) =>
            handler(request);
    }
}
