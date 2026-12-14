using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Composition;
using BDTool.Contracts.Workbench;
using BDTool.Core.Workbench;
using BDTool.Orchestration.Plugins;
using BDTool.Orchestration.Plugins.BuiltIn;
using BDTool.Orchestration.Workbench;
using BDTool.Orchestration.Workflow;
using BDTool.Tests.Support;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BDTool.Tests;

public sealed class Stage41WorkflowDurabilityTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _projectDir;
    private readonly string _storageDir;
    private readonly string _dataDir;

    public Stage41WorkflowDurabilityTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "BDTool_Stage41Wf_" + Guid.NewGuid().ToString("N")[..8]);
        _projectDir = Path.Combine(_rootDir, "project");
        _storageDir = Path.Combine(_rootDir, "storage");
        _dataDir = Path.Combine(_rootDir, "data");
        Directory.CreateDirectory(_projectDir);
        Directory.CreateDirectory(_storageDir);
        Directory.CreateDirectory(_dataDir);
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
    public async Task FileWorkflowStore_DualWritesToProjectState_AndNewRunnerRecoversInterruptedRunningRun()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var storeA = new FileWorkflowStore(_storageDir, () => [_projectDir]);
        var runnerA = new WorkflowRunner(
            storeA,
            new WorkflowWorktreeManager(_storageDir),
            new StubExecutor(_ => Task.FromResult(new WorkflowStepExecutionResult { Succeeded = true, Summary = "ok" })));

        var created = await runnerA.CreateRunAsync(new WorkflowCreateRequest
        {
            WorkflowId = WorkflowCatalog.ReadonlyExploreApproveId,
            WorkspaceId = "ws-recover",
            ProjectPath = _projectDir,
            SeatId = "seat-main",
            Objective = "模拟 Workbench 中断后从项目 .bdtool/state/workflows 恢复",
            AutoStart = false
        }, cts.Token);

        var mirrorPath = FileWorkflowStore.GetProjectRunFilePath(_projectDir, created.RunId);
        Assert.True(File.Exists(mirrorPath), $"应镜像落盘到项目目录：{mirrorPath}");

        // Simulate a mid-step crash where both primary & project mirror were left in Running state.
        var crashTime = DateTimeOffset.UtcNow.AddMinutes(-2);
        await storeA.MutateSyncAsync(created.RunId, r => r with
        {
            Status = WorkflowRunStatuses.Running,
            CurrentStepId = "explore",
            UpdatedAtUtc = crashTime,
            Steps = r.Steps.Select(s => s.StepId == "explore"
                ? s with
                {
                    Status = WorkflowStepStatuses.Running,
                    AssignedSeatId = "seat-main",
                    ActiveAttemptId = "att-crashed",
                    StartedAtUtc = crashTime,
                    Attempts =
                    [
                        new StepAttempt
                        {
                            AttemptId = "att-crashed",
                            AttemptNumber = 1,
                            StepId = "explore",
                            SeatId = "seat-main",
                            RequestId = "req-crash",
                            Status = WorkflowAttemptStatuses.Running,
                            StartedAtUtc = crashTime
                        }
                    ]
                }
                : s).ToList()
        }, cts.Token);

        // Delete primary storage copy to prove a fresh gateway/runner recovers directly from project mirror.
        File.Delete(storeA.GetRunFilePath(created.RunId));

        var storeB = new FileWorkflowStore(_storageDir, () => [_projectDir]);
        var runnerB = new WorkflowRunner(
            storeB,
            new WorkflowWorktreeManager(_storageDir),
            new StubExecutor(_ => Task.FromResult(new WorkflowStepExecutionResult { Succeeded = true, Summary = "resumed-ok" })));

        var recovered = await runnerB.GetRunAsync(created.RunId, cts.Token);
        Assert.NotNull(recovered);
        Assert.Equal(WorkflowRunStatuses.PausedForHuman, recovered.Status);
        Assert.Equal("explore", recovered.CurrentStepId);
        Assert.Contains("workflow__retry", recovered.BlockedReason, StringComparison.Ordinal);

        var exploreStep = recovered.Steps.Single(s => s.StepId == "explore");
        Assert.Equal(WorkflowStepStatuses.PausedForHuman, exploreStep.Status);
        var crashedAttempt = Assert.Single(exploreStep.Attempts);
        Assert.Equal(WorkflowAttemptStatuses.Failed, crashedAttempt.Status);
        Assert.NotNull(crashedAttempt.CompletedAtUtc);

        // Verify RetryStepAsync can resume from the recovered PausedForHuman state.
        var resumed = await runnerB.RetryStepAsync(created.RunId, "explore", confirmed: true, "retry-after-crash", cancellationToken: cts.Token);
        Assert.Equal(WorkflowRunStatuses.PausedForHuman, resumed.Status); // waits at approve step
        Assert.Equal(WorkflowStepStatuses.Passed, resumed.Steps.Single(s => s.StepId == "explore").Status);
        Assert.Equal(WorkflowStepStatuses.WaitingApproval, resumed.Steps.Single(s => s.StepId == "approve").Status);
    }

    [Fact]
    public async Task WorkflowRunner_PersistsRunningAttemptAndExecutionSessionImmediately_AndWaitReturnsPromptly()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var stepEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var seat = new WorkflowSeatCandidate(
            "seat-worker",
            "执行席位",
            "ws-sync",
            "direct-model",
            "auto",
            "m1",
            new HashSet<string>(["workspace.read", "workspace.apply"]));

        var store = new FileWorkflowStore(_storageDir, () => [_projectDir]);
        var runner = new WorkflowRunner(
            store,
            new WorkflowWorktreeManager(_storageDir),
            new StubExecutor(async req =>
            {
                if (req.Step.StepId == "explore")
                {
                    if (req.ReportExecutionSessionAsync is not null)
                    {
                        await req.ReportExecutionSessionAsync("ses-child-exec-01", cts.Token);
                    }

                    stepEntered.TrySetResult();
                    await allowFinish.Task.WaitAsync(cts.Token);
                }

                return new WorkflowStepExecutionResult
                {
                    Succeeded = true,
                    Summary = $"{req.Step.StepId} completed cleanly"
                };
            }),
            seatProvider: _ => [seat]);

        var created = await runner.CreateRunAsync(new WorkflowCreateRequest
        {
            WorkflowId = WorkflowCatalog.ReadonlyExploreApproveId,
            WorkspaceId = "ws-sync",
            ProjectPath = _projectDir,
            SeatId = "seat-dispatcher",
            Objective = "验证步骤启动即落盘 ExecutionSessionId、StepAttempt 与 workflow__wait",
            AutoStart = false
        }, cts.Token);

        var startTask = Task.Run(() => runner.StartRunAsync(created.RunId, cts.Token), cts.Token);
        await stepEntered.Task.WaitAsync(cts.Token);

        var inFlight = await runner.GetRunAsync(created.RunId, cts.Token);
        Assert.NotNull(inFlight);
        var runningStep = inFlight.Steps.Single(s => s.StepId == "explore");
        Assert.Equal(WorkflowStepStatuses.Running, runningStep.Status);
        Assert.Equal("seat-worker", runningStep.AssignedSeatId);
        Assert.Equal("ses-child-exec-01", runningStep.ExecutionSessionId);
        var runningAttempt = Assert.Single(runningStep.Attempts);
        Assert.Equal(WorkflowAttemptStatuses.Running, runningAttempt.Status);
        Assert.Equal("ses-child-exec-01", runningAttempt.ExecutionSessionId);

        // Short wait times out gracefully with timedOut=true while step is still running.
        var (timedOutRun, timedOut, stepNotFound) = await runner.WaitForRunAsync(
            created.RunId,
            TimeSpan.FromMilliseconds(120),
            waitForStepId: "explore",
            cts.Token);
        Assert.True(timedOut);
        Assert.False(stepNotFound);
        Assert.NotNull(timedOutRun);

        // Release step and confirm wait returns immediately with updated attempt (not duplicated).
        var waitTask = runner.WaitForRunAsync(created.RunId, TimeSpan.FromSeconds(10), waitForStepId: "explore", cts.Token);
        allowFinish.TrySetResult();

        var (finishedRun, timedOutAfterFinish, _) = await waitTask;
        await startTask;

        Assert.False(timedOutAfterFinish);
        Assert.NotNull(finishedRun);
        var passedExplore = finishedRun.Steps.Single(s => s.StepId == "explore");
        Assert.Equal(WorkflowStepStatuses.Passed, passedExplore.Status);
        var completedAttempt = Assert.Single(passedExplore.Attempts);
        Assert.Equal(WorkflowAttemptStatuses.Completed, completedAttempt.Status);
        Assert.Equal("ses-child-exec-01", completedAttempt.ExecutionSessionId);

        // Verify compact projection shrinks payload significantly vs full run.
        var fullJson = JsonSerializer.Serialize(finishedRun, WorkbenchJson.Options);
        var compactJson = JsonSerializer.Serialize(WorkflowCompactProjector.ProjectRun(finishedRun), WorkbenchJson.Options);
        Assert.True(compactJson.Length < fullJson.Length, $"compact ({compactJson.Length}) should be smaller than full ({fullJson.Length}).");
        Assert.DoesNotContain("inputSnapshot", compactJson, StringComparison.Ordinal);
        Assert.DoesNotContain(created.Objective, compactJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GatewayWorkflowAdapter_WaitAndCompact_WorkViaWorkflowScope()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            DataRoot = _dataDir,
            CatalogPath = RepoPaths.CatalogFile
        });
        var profiles = new FileModelProfileStore(_dataDir);
        var service = new AgentWorkbenchService(
            profiles,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: new AgentSessionStore());
        using var gateway = CreateTestGateway(runtime, profiles, service);
        await gateway.StartAsync();

        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);
        var bootDoc = JsonDocument.Parse(await http.GetStringAsync("/api/v1/bootstrap", cts.Token));
        var wsId = bootDoc.RootElement.GetProperty("workspaces")[0].GetProperty("id").GetString()!;

        IPluginHostContext host = gateway;
        host.PluginStore.SetPluginEnabled(WorkflowPlugin.PluginId, true, wsId);

        using var seatResp = await http.PostAsJsonAsync("/api/v1/groups", new
        {
            workspaceId = wsId,
            title = "Coordinator",
            provider = "direct",
            instanceId = "direct-model",
            model = "stub-model"
        }, cts.Token);
        seatResp.EnsureSuccessStatusCode();
        var seatId = (await seatResp.Content.ReadFromJsonAsync<JsonElement>(cts.Token))
            .GetProperty("seat").GetProperty("id").GetString()!;

        var stepEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new FileWorkflowStore(_storageDir, () => [_projectDir]);
        var runner = new WorkflowRunner(
            store,
            new WorkflowWorktreeManager(_storageDir),
            new StubExecutor(async _ =>
            {
                stepEntered.TrySetResult();
                await allowFinish.Task.WaitAsync(cts.Token);
                return new WorkflowStepExecutionResult
                {
                    Succeeded = true,
                    Summary = "explore ok",
                    Artifacts = [new WorkflowArtifactEntry("note", "workflow/explore/note.txt", new string('a', 64), 12)]
                };
            }));
        WorkflowHostBridge.SetRunnerForTest(gateway, runner);

        using var scope = DirectLlmAgentRunner.BeginWorkflowScope((req, ct) =>
            WorkflowHostBridge.ExecuteWorkflowToolAsync(gateway, seatId, wsId, req, cts.Token, ct));

        var startRes = await DirectLlmAgentRunner.ExecuteScopedWorkflowToolAsync(
            DirectLlmAgentRunner.WorkflowStartToolName,
            JsonSerializer.Serialize(new
            {
                workflowId = WorkflowCatalog.ReadonlyExploreApproveId,
                objective = new string('X', 2500),
                @async = true
            }),
            "call-start",
            cts.Token);
        Assert.False(startRes.IsError);
        var runId = JsonNode.Parse(startRes.ResultJson)!["runId"]!.GetValue<string>();
        Assert.True(startRes.ResultJson.Length < 2000, "compact workflow__start response should omit long objective.");

        await stepEntered.Task.WaitAsync(cts.Token);

        var waitTimeoutRes = await DirectLlmAgentRunner.ExecuteScopedWorkflowToolAsync(
            DirectLlmAgentRunner.WorkflowWaitToolName,
            JsonSerializer.Serialize(new { runId, timeoutSeconds = 1 }),
            "call-wait-1",
            cts.Token);
        Assert.False(waitTimeoutRes.IsError);
        var timeoutNode = JsonNode.Parse(waitTimeoutRes.ResultJson)!;
        Assert.True(timeoutNode["timedOut"]!.GetValue<bool>());
        Assert.Equal("running", timeoutNode["status"]!.GetValue<string>());

        var waitDoneTask = DirectLlmAgentRunner.ExecuteScopedWorkflowToolAsync(
            DirectLlmAgentRunner.WorkflowWaitToolName,
            JsonSerializer.Serialize(new { runId, timeoutSeconds = 10, waitForStepId = "explore" }),
            "call-wait-2",
            cts.Token);
        allowFinish.TrySetResult();
        var waitDoneRes = await waitDoneTask;
        Assert.False(waitDoneRes.IsError);
        var doneNode = JsonNode.Parse(waitDoneRes.ResultJson)!;
        Assert.False(doneNode["timedOut"]!.GetValue<bool>());
        var steps = doneNode["run"]!["steps"]!.AsArray();
        Assert.Equal("Passed", steps[0]!["status"]!.GetValue<string>());
        Assert.Contains("workflow/explore/note.txt", steps[0]!["artifactPaths"]!.ToJsonString(), StringComparison.Ordinal);

        var listRes = await DirectLlmAgentRunner.ExecuteScopedWorkflowToolAsync(
            DirectLlmAgentRunner.WorkflowListToolName,
            "{}",
            "call-list",
            cts.Token);
        Assert.False(listRes.IsError);
        Assert.True(listRes.ResultJson.Length < 2000);
    }

    [Fact]
    public async Task McpWorkflow_SupportsProgressHeartbeatOnWait_AndOfflineDiskFallbackWhenChannelCloses()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var store = new FileWorkflowStore(_storageDir, () => [_projectDir]);
        var stepStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new WorkflowRunner(
            store,
            new WorkflowWorktreeManager(_storageDir),
            new StubExecutor(_ => Task.FromResult(new WorkflowStepExecutionResult { Succeeded = true, Summary = "done" })));

        var created = await runner.CreateRunAsync(new WorkflowCreateRequest
        {
            WorkflowId = WorkflowCatalog.ReadonlyExploreApproveId,
            WorkspaceId = "ws-mcp-fb",
            ProjectPath = _projectDir,
            SeatId = "seat-parent",
            Objective = "验证 MCP 进度心跳与离线磁盘降级读取",
            AutoStart = true
        }, cts.Token);

        var waitCount = 0;
        using var wfScope = DirectLlmAgentRunner.BeginWorkflowScope(async (req, ct) =>
        {
            if (req.ToolName == DirectLlmAgentRunner.WorkflowWaitToolName)
            {
                Interlocked.Increment(ref waitCount);
                stepStarted.TrySetResult();
                await Task.Delay(2500, ct);
                return JsonSerializer.Serialize(new
                {
                    status = "paused",
                    timedOut = false,
                    runId = created.RunId,
                    run = WorkflowCompactProjector.ProjectRun((await runner.GetRunAsync(created.RunId, ct))!)
                }, WorkbenchJson.Options);
            }

            return JsonSerializer.Serialize(new { status = "completed" });
        });

        var channel = new WorkbenchSubagentChannel(_projectDir, cts.Token, workflowToolsEnabled: true);
        channel.BindSession("ses_stage41_mcp");

        byte[] key;
        using (var credential = new FileStream(channel.KeyFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            key = new byte[32];
            credential.ReadExactly(key);
        }
        var signingKey = HMACSHA256.HashData(key, "bdtool-opencode-hook-v1"u8);

        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            Arguments = [Path.Combine(AppContext.BaseDirectory, "bdtool-mcp.dll"), "--project", _projectDir],
            WorkingDirectory = _projectDir,
            EnvironmentVariables = new Dictionary<string, string?>
            {
                [WorkbenchSubagentChannel.PortVariable] = channel.Port.ToString(),
                [WorkbenchSubagentChannel.KeyFileVariable] = channel.KeyFile,
                [WorkbenchSubagentChannel.WorkflowToolsVariable] = "1"
            }
        });

        await using var client = await McpClient.CreateAsync(transport, cancellationToken: cts.Token);
        var tools = (await client.ListToolsAsync(cancellationToken: cts.Token)).Select(t => t.Name).ToList();
        Assert.Contains("workflow__wait", tools);

        var progressCount = 0;
        var waitArgs = new JsonObject
        {
            ["runId"] = created.RunId,
            ["timeoutSeconds"] = 10
        };
        var bodyBytes = JsonSerializer.SerializeToUtf8Bytes(new JsonObject
        {
            ["session"] = "ses_stage41_mcp",
            ["name"] = "workflow__wait",
            ["nonce"] = "wf-wait-nonce-1",
            ["args"] = waitArgs
        });
        var mac = Convert.ToHexString(HMACSHA256.HashData(signingKey, bodyBytes));

        var waitResult = await client.CallToolAsync(
            "workflow__wait",
            new Dictionary<string, object?>
            {
                ["runId"] = created.RunId,
                ["timeoutSeconds"] = 10,
                [WorkbenchSubagentChannel.ProofArgument] = Convert.ToBase64String(bodyBytes) + "." + mac
            },
            progress: new Progress<ProgressNotificationValue>(_ => Interlocked.Increment(ref progressCount)),
            cancellationToken: cts.Token);
        Assert.False(waitResult.IsError);
        Assert.Equal(1, Volatile.Read(ref waitCount));
        Assert.True(Volatile.Read(ref progressCount) >= 1, "workflow__wait should emit at least one notifications/progress heartbeat.");

        // Now close the loopback channel to simulate Workbench turn disconnect while bdtool-mcp stays alive.
        await channel.DisposeAsync();

        var offlineList = await client.CallToolAsync(
            "workflow__list",
            new Dictionary<string, object?>(),
            cancellationToken: cts.Token);
        Assert.False(offlineList.IsError);
        var listNode = JsonNode.Parse(Assert.IsType<TextContentBlock>(Assert.Single(offlineList.Content)).Text)!;
        Assert.Equal("offline_disk_fallback", listNode["channelState"]!.GetValue<string>());
        Assert.Contains(created.RunId, listNode["runs"]!.ToJsonString(), StringComparison.Ordinal);

        var offlineStatus = await client.CallToolAsync(
            "workflow__status",
            new Dictionary<string, object?> { ["runId"] = created.RunId },
            cancellationToken: cts.Token);
        Assert.False(offlineStatus.IsError);
        var statusNode = JsonNode.Parse(Assert.IsType<TextContentBlock>(Assert.Single(offlineStatus.Content)).Text)!;
        Assert.Equal("offline_disk_fallback", statusNode["channelState"]!.GetValue<string>());
        Assert.Equal(created.RunId, statusNode["run"]!["runId"]!.GetValue<string>());

        var offlineStart = await client.CallToolAsync(
            "workflow__start",
            new Dictionary<string, object?>
            {
                ["workflowId"] = WorkflowCatalog.ReadonlyExploreApproveId,
                ["objective"] = "offline",
                [WorkbenchSubagentChannel.ProofArgument] = Convert.ToBase64String(bodyBytes) + "." + mac
            },
            cancellationToken: cts.Token);
        Assert.True(offlineStart.IsError);
        var startNode = JsonNode.Parse(Assert.IsType<TextContentBlock>(Assert.Single(offlineStart.Content)).Text)!;
        Assert.Equal("offline_disk_fallback", startNode["channelState"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(startNode["recoveryGuidance"]?.GetValue<string>()));

        // Also verify standalone bdtool-mcp (without BDTOOL_TURN_PORT/KEY_FILE) exposes offline read-only workflow tools
        // when project .bdtool/state/workflows/ already contains workflow runs.
        var offlineTransport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            Arguments = [Path.Combine(AppContext.BaseDirectory, "bdtool-mcp.dll"), "--project", _projectDir],
            WorkingDirectory = _projectDir
        });
        await using var offlineClient = await McpClient.CreateAsync(offlineTransport, cancellationToken: cts.Token);
        var offlineClientList = await offlineClient.CallToolAsync("workflow__list", new Dictionary<string, object?>(), cancellationToken: cts.Token);
        Assert.False(offlineClientList.IsError);
        var offlineClientNode = JsonNode.Parse(Assert.IsType<TextContentBlock>(Assert.Single(offlineClientList.Content)).Text)!;
        Assert.Equal("offline_disk_fallback", offlineClientNode["channelState"]!.GetValue<string>());
        Assert.Contains(created.RunId, offlineClientNode["runs"]!.ToJsonString(), StringComparison.Ordinal);
    }

    private WorkbenchLoopbackGateway CreateTestGateway(
        BDToolRuntime runtime,
        FileModelProfileStore profiles,
        AgentWorkbenchService service)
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
            new WorkbenchGatewayOptions
            {
                Port = 0,
                DataRoot = _dataDir,
                StorageRoot = _storageDir,
                InitialProjectPath = _projectDir
            });
    }

    private sealed class StubExecutor(Func<WorkflowStepExecutionRequest, Task<WorkflowStepExecutionResult>> handler) : IWorkflowStepExecutor
    {
        public Task<WorkflowStepExecutionResult> ExecuteStepAsync(WorkflowStepExecutionRequest request, CancellationToken cancellationToken) =>
            handler(request);
    }
}
