using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BDTool.Composition;
using BDTool.Contracts.Workbench;
using BDTool.Core.Workbench;
using BDTool.Orchestration.Plugins;
using BDTool.Orchestration.Workbench;
using BDTool.Orchestration.Workflow;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class Stage44WorkflowResilienceTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _projectDir;
    private readonly string _dataDir;
    private readonly string _storageDir;

    public Stage44WorkflowResilienceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "bdtool-stage44-" + Guid.NewGuid().ToString("n")[..8]);
        _projectDir = Path.Combine(_tempRoot, "project");
        _dataDir = Path.Combine(_tempRoot, "data");
        _storageDir = Path.Combine(_tempRoot, "storage");
        Directory.CreateDirectory(_projectDir);
        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(_storageDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public async Task ExecuteGateReview_RunsThreeStepsWithStepModels_AndPassesTargetFilesIntoStepPrompt()
    {
        InitGitRepo(_projectDir);
        Directory.CreateDirectory(Path.Combine(_projectDir, "Assets", "Scripts"));
        File.WriteAllText(Path.Combine(_projectDir, "Assets", "Scripts", "PerfTarget.cs"), "// initial\n");
        CommitAll(_projectDir, "initial");

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            DataRoot = _dataDir,
            EditorProvider = "akio",
            CatalogPath = RepoPaths.CatalogFile
        });
        var profiles = new FileModelProfileStore(_dataDir);
        var profile = profiles.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Stage44ExecReview",
            ModelId = "exec-model",
            BaseUrl = "https://mock.local/v1",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            ApiKey = "mock"
        });
        var execModel = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, "exec-model");
        var reviewModel = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, "review-model");

        var observedBodies = new List<string>();
        var stubHandler = new StubHttpMessageHandler(async (req, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            lock (observedBodies) observedBodies.Add(body);

            if (body.Contains("Step: Execute", StringComparison.Ordinal))
            {
                File.WriteAllText(Path.Combine(_projectDir, "Assets", "Scripts", "PerfTarget.cs"), "// optimized\n");
                return SseChatResponse("Executed optimization on PerfTarget.cs");
            }

            if (body.Contains("Step: Review", StringComparison.Ordinal))
            {
                return SseChatResponse("{\"decision\":\"passed\",\"feedback\":\"Clean optimization\"}");
            }

            throw new InvalidOperationException("Unexpected step prompt: " + body);
        });

        var workbenchService = new AgentWorkbenchService(
            profiles,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: new AgentSessionStore(),
            httpMessageHandler: stubHandler);

        using var gateway = CreateTestGateway(runtime, profiles, workbenchService);
        await gateway.StartAsync();

        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

        var bootDoc = JsonDocument.Parse(await http.GetStringAsync("/api/v1/bootstrap"));
        var wsId = bootDoc.RootElement.GetProperty("workspaces")[0].GetProperty("id").GetString()!;
        using var seatRes = await http.PostAsJsonAsync("/api/v1/groups", new
        {
            workspaceId = wsId,
            title = "Stage44 Seat",
            provider = "direct",
            instanceId = "direct-model",
            model = execModel
        });
        seatRes.EnsureSuccessStatusCode();
        var seatId = (await seatRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("seat").GetProperty("id").GetString()!;

        using var createRes = await http.PostAsJsonAsync("/api/v1/workflows", new
        {
            workflowId = WorkflowCatalog.ExecuteGateReviewId,
            workspaceId = wsId,
            seatId,
            stepModels = new Dictionary<string, string>
            {
                ["execute"] = execModel,
                ["review"] = reviewModel
            },
            targetFiles = new[] { "Assets/Scripts/PerfTarget.cs" },
            objective = "Apply agreed optimization to PerfTarget.cs",
            autoStart = true
        });
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        var run = (await createRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("run");
        Assert.Equal("Completed", run.GetProperty("status").GetString());

        var steps = run.GetProperty("steps").EnumerateArray().ToList();
        Assert.Equal(["execute", "gate", "review"], steps.Select(s => s.GetProperty("stepId").GetString()!).ToArray());
        Assert.Equal(execModel, steps[0].GetProperty("assignedModel").GetString());
        Assert.Equal(reviewModel, steps[2].GetProperty("assignedModel").GetString());

        Assert.Equal(2, observedBodies.Count);
        Assert.Contains("\"model\":\"exec-model\"", observedBodies[0], StringComparison.Ordinal);
        Assert.Contains("TargetFiles:", observedBodies[0], StringComparison.Ordinal);
        Assert.Contains("Assets/Scripts/PerfTarget.cs", observedBodies[0], StringComparison.Ordinal);
        Assert.Contains("\"model\":\"review-model\"", observedBodies[1], StringComparison.Ordinal);
        Assert.Contains("TargetFiles:", observedBodies[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveStepTelemetry_IsProjectedInCompactStatusWhileRunning()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var telemetryReported = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowComplete = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var executor = new DelegateStepExecutor(async (req, ct) =>
        {
            if (req.Step.StepId == "execute")
            {
                Assert.NotNull(req.ReportStepActivityAsync);
                var ts = DateTimeOffset.UtcNow;
                await req.ReportStepActivityAsync!(
                    new WorkflowStepActivityUpdate(
                        LastActivityAtUtc: ts,
                        CurrentAction: "正在执行 workspace.patch",
                        LastToolCall: "workspace.patch",
                        ToolCallCount: 3,
                        RecentOperations:
                        [
                            new WorkflowRecentOperation("workspace.read", "completed", ts.AddSeconds(-2), 45),
                            new WorkflowRecentOperation("workspace.patch", "running", ts)
                        ],
                        ModifiedFiles: ["Assets/Scripts/Hero.cs"]),
                    ct);

                telemetryReported.TrySetResult(true);
                await allowComplete.Task.WaitAsync(ct);

                return new WorkflowStepExecutionResult
                {
                    Succeeded = true,
                    Summary = "Patched Hero.cs",
                    ChangedPaths = ["Assets/Scripts/Hero.cs"]
                };
            }

            return new WorkflowStepExecutionResult
            {
                Succeeded = true,
                Summary = "Review passed",
                ReviewDecision = "passed"
            };
        });

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            DataRoot = _dataDir,
            EditorProvider = "akio",
            CatalogPath = RepoPaths.CatalogFile
        });
        var profiles = new FileModelProfileStore(_dataDir);
        var workbenchService = new AgentWorkbenchService(profiles, runtime.Catalog, runtime.Gateway, sessionStore: new AgentSessionStore());
        using var gateway = CreateTestGateway(runtime, profiles, workbenchService);
        await gateway.StartAsync(cts.Token);

        var store = new FileWorkflowStore(_storageDir, () => [_projectDir]);
        var runner = new WorkflowRunner(store, new WorkflowWorktreeManager(_storageDir), executor, runUpdatedCallback: gateway.OnWorkflowRunUpdated);
        WorkflowHostBridge.SetRunnerForTest(gateway, runner);

        var host = (IPluginHostContext)gateway;
        var ws = host.WorkspaceStore.ListWorkspaces().First();
        var seatId = await CreateSeatAsync(gateway, ws.Id, "Telemetry Seat", null);

        var created = await runner.CreateRunAsync(new WorkflowCreateRequest
        {
            WorkflowId = WorkflowCatalog.ExecuteGateReviewId,
            WorkspaceId = ws.Id,
            ProjectPath = _projectDir,
            SeatId = seatId,
            Objective = "Live telemetry check",
            AutoStart = false
        }, cts.Token);

        var bgRunTask = Task.Run(() => runner.StartRunAsync(created.RunId, cts.Token), CancellationToken.None);
        await telemetryReported.Task.WaitAsync(cts.Token);

        var statusJson = await WorkflowHostBridge.ExecuteWorkflowToolAsync(
            gateway,
            seatId,
            ws.Id,
            new DirectLlmAgentRunner.WorkflowToolRequest(
                ToolName: DirectLlmAgentRunner.WorkflowStatusToolName,
                RunId: created.RunId,
                Compact: true),
            cts.Token,
            cts.Token);

        using var doc = JsonDocument.Parse(statusJson);
        var execStep = doc.RootElement.GetProperty("run").GetProperty("steps").EnumerateArray()
            .Single(s => s.GetProperty("stepId").GetString() == "execute");
        Assert.Equal("Running", execStep.GetProperty("status").GetString());
        Assert.Equal("正在执行 workspace.patch", execStep.GetProperty("currentAction").GetString());
        Assert.Equal("workspace.patch", execStep.GetProperty("lastToolCall").GetString());
        Assert.Equal(3, execStep.GetProperty("toolCallCount").GetInt32());
        Assert.True(execStep.TryGetProperty("lastActivityAtUtc", out var actEl) && actEl.ValueKind == JsonValueKind.String);
        Assert.Equal(2, execStep.GetProperty("recentOperations").GetArrayLength());
        Assert.Contains("Assets/Scripts/Hero.cs", execStep.GetProperty("modifiedFiles").EnumerateArray().Select(e => e.GetString()));

        allowComplete.TrySetResult(true);
        var finalRun = await bgRunTask.WaitAsync(cts.Token);
        Assert.Equal(WorkflowRunStatuses.Completed, finalRun.Status);
    }

    [Fact]
    public async Task WorkflowHandoff_PausesRunningWorkflowToPausedForHumanAndReturnsHandoffPackage()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var executeRunning = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var executor = new DelegateStepExecutor(async (req, ct) =>
        {
            if (req.Step.StepId == "plan")
            {
                return new WorkflowStepExecutionResult
                {
                    Succeeded = true,
                    Summary = "Plan summary: optimize MeshBatcher.cs"
                };
            }

            if (req.Step.StepId == "execute")
            {
                var now = DateTimeOffset.UtcNow;
                await req.ReportStepActivityAsync!(
                    new WorkflowStepActivityUpdate(
                        LastActivityAtUtc: now,
                        CurrentAction: "正在修改 MeshBatcher.cs",
                        LastToolCall: "workspace.patch",
                        ToolCallCount: 2,
                        RecentOperations:
                        [
                            new WorkflowRecentOperation("workspace.read", "completed", now.AddSeconds(-1), 20),
                            new WorkflowRecentOperation("workspace.patch", "completed", now, 85)
                        ],
                        ModifiedFiles: ["Assets/Scripts/MeshBatcher.cs"]),
                    ct);
                executeRunning.TrySetResult(true);

                // Block until handoff cancels step CTS
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }

            return new WorkflowStepExecutionResult { Succeeded = true, Summary = "ok" };
        });

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            DataRoot = _dataDir,
            EditorProvider = "akio",
            CatalogPath = RepoPaths.CatalogFile
        });
        var profiles = new FileModelProfileStore(_dataDir);
        var workbenchService = new AgentWorkbenchService(profiles, runtime.Catalog, runtime.Gateway, sessionStore: new AgentSessionStore());
        using var gateway = CreateTestGateway(runtime, profiles, workbenchService);
        await gateway.StartAsync(cts.Token);

        var store = new FileWorkflowStore(_storageDir, () => [_projectDir]);
        var runner = new WorkflowRunner(store, new WorkflowWorktreeManager(_storageDir), executor, runUpdatedCallback: gateway.OnWorkflowRunUpdated);
        WorkflowHostBridge.SetRunnerForTest(gateway, runner);

        var host = (IPluginHostContext)gateway;
        var ws = host.WorkspaceStore.ListWorkspaces().First();
        var seatId = await CreateSeatAsync(gateway, ws.Id, "Handoff Seat", null);

        var created = await runner.CreateRunAsync(new WorkflowCreateRequest
        {
            WorkflowId = WorkflowCatalog.PlanExecuteGateReviewId,
            WorkspaceId = ws.Id,
            ProjectPath = _projectDir,
            SeatId = seatId,
            Objective = "Optimize MeshBatcher",
            AutoStart = false
        }, cts.Token);

        var bgRunTask = Task.Run(async () =>
        {
            try { await runner.StartRunAsync(created.RunId, cts.Token); }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);

        await executeRunning.Task.WaitAsync(cts.Token);

        var handoffJson = await WorkflowHostBridge.ExecuteWorkflowToolAsync(
            gateway,
            seatId,
            ws.Id,
            new DirectLlmAgentRunner.WorkflowToolRequest(
                ToolName: DirectLlmAgentRunner.WorkflowHandoffToolName,
                RunId: created.RunId,
                Reason: "主对话需要直接介入做性能迭代",
                Compact: true),
            cts.Token,
            cts.Token);

        await bgRunTask.WaitAsync(cts.Token);

        using var doc = JsonDocument.Parse(handoffJson);
        var root = doc.RootElement;
        Assert.Equal("paused_for_handoff", root.GetProperty("status").GetString());
        Assert.Equal("execute", root.GetProperty("pausedStepId").GetString());
        Assert.Contains("Assets/Scripts/MeshBatcher.cs", root.GetProperty("modifiedFiles").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(2, root.GetProperty("recentOperations").GetArrayLength());
        Assert.Equal("Plan summary: optimize MeshBatcher.cs", root.GetProperty("upstreamSummaries").GetProperty("plan").GetString());

        var persisted = await runner.GetRunAsync(created.RunId, cts.Token);
        Assert.NotNull(persisted);
        Assert.Equal(WorkflowRunStatuses.PausedForHuman, persisted!.Status);
        Assert.Equal("主对话需要直接介入做性能迭代", persisted.BlockedReason);
        var pausedStep = persisted.Steps.Single(s => s.StepId == "execute");
        Assert.Equal(WorkflowStepStatuses.PausedForHuman, pausedStep.Status);
        Assert.Equal(2, pausedStep.ToolCallCount);
        Assert.Contains("Assets/Scripts/MeshBatcher.cs", pausedStep.ModifiedFiles!);
    }

    [Fact]
    public async Task HostSeatWorkflowStepExecutor_TransientEconnreset_RetriesOnSameSessionAndSucceeds()
    {
        var originalProvider = WorkflowHostBridge.HostSeatWorkflowStepExecutor.TransientRetryDelayProvider;
        WorkflowHostBridge.HostSeatWorkflowStepExecutor.TransientRetryDelayProvider = _ => TimeSpan.FromMilliseconds(10);
        try
        {
            var runtime = BDToolComposition.Create(new BDToolCompositionOptions
            {
                ProjectPath = _projectDir,
                DataRoot = _dataDir,
                EditorProvider = "akio",
                CatalogPath = RepoPaths.CatalogFile
            });
            var profiles = new FileModelProfileStore(_dataDir);
            var profile = profiles.SaveProfile(new ModelProfileSaveRequest
            {
                DisplayName = "Stage44RetryMock",
                ModelId = "retry-model",
                BaseUrl = "https://mock.local/v1",
                ProviderKind = ModelProviderKind.OpenAiCompatible,
                ApiKey = "mock"
            });
            var modelKey = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, "retry-model");

            var httpAttempts = 0;
            var requestBodies = new List<string>();
            var stubHandler = new StubHttpMessageHandler(async (req, ct) =>
            {
                var body = await req.Content!.ReadAsStringAsync(ct);
                lock (requestBodies) requestBodies.Add(body);

                var attempt = Interlocked.Increment(ref httpAttempts);
                if (attempt == 1)
                {
                    throw new IOException("Unable to read data from the transport connection: ECONNRESET.");
                }

                return SseChatResponse("Recovered on same session after ECONNRESET");
            });

            var sessionStore = new AgentSessionStore();
            var workbenchService = new AgentWorkbenchService(
                profiles,
                runtime.Catalog,
                runtime.Gateway,
                sessionStore: sessionStore,
                httpMessageHandler: stubHandler);

            using var gateway = CreateTestGateway(runtime, profiles, workbenchService);
            await gateway.StartAsync();

            var host = (IPluginHostContext)gateway;
            var ws = host.WorkspaceStore.ListWorkspaces().First();
            var seatId = await CreateSeatAsync(gateway, ws.Id, "Retry Seat", modelKey);
            var seat = host.WorkspaceStore.FindSeat(seatId)!;

            var observedSessions = new List<string>();
            var observedActions = new List<string>();
            var executor = new WorkflowHostBridge.HostSeatWorkflowStepExecutor(gateway);
            var step = new StepNode
            {
                StepId = "execute",
                Title = "Execute",
                StepType = WorkflowStepTypes.Execute,
                CapabilityIntent = WorkflowCapabilityIntents.CodeWrite
            };
            var run = new WorkflowRun
            {
                RunId = "wf-retry-econn",
                WorkflowId = WorkflowCatalog.ExecuteGateReviewId,
                WorkflowName = "Execute -> Gate -> Review",
                WorkspaceId = ws.Id,
                ProjectPath = _projectDir,
                SeatId = seat.Id,
                Objective = "Apply patch reliably",
                Steps = [step]
            };

            var result = await executor.ExecuteStepAsync(new WorkflowStepExecutionRequest
            {
                Run = run,
                Step = step,
                Attempt = new StepAttempt
                {
                    AttemptId = "att-1",
                    AttemptNumber = 1,
                    StepId = "execute",
                    RequestId = "req-1",
                    StartedAtUtc = DateTimeOffset.UtcNow
                },
                EffectiveWorkingDirectory = _projectDir,
                InputSnapshot = new WorkflowStepInputSnapshot
                {
                    Objective = run.Objective,
                    EffectiveWorkingDirectory = _projectDir,
                    Model = modelKey
                },
                TargetSeat = new WorkflowSeatCandidate(
                    seat.Id,
                    seat.Title,
                    ws.Id,
                    AgentWorkbenchService.DirectModelBackendId,
                    seat.PermissionMode,
                    modelKey,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "workspace.read", "workspace.apply" }),
                IsReadOnly = false,
                ReportExecutionSessionAsync = (sid, _) =>
                {
                    observedSessions.Add(sid);
                    return Task.CompletedTask;
                },
                ReportStepActivityAsync = (upd, _) =>
                {
                    if (!string.IsNullOrWhiteSpace(upd.CurrentAction))
                    {
                        observedActions.Add(upd.CurrentAction);
                    }

                    return Task.CompletedTask;
                }
            }, CancellationToken.None);

            Assert.True(result.Succeeded, result.ErrorMessage);
            Assert.Equal("Recovered on same session after ECONNRESET", result.OutputText);
            Assert.Equal(2, httpAttempts);
            var sessionId = Assert.Single(observedSessions);
            Assert.Contains(observedActions, a => a.Contains("同会话续跑", StringComparison.Ordinal));

            // Verify second request ran inside the exact same session and preserved prior user message history
            var sessionRecord = workbenchService.GetSession(_projectDir, sessionId);
            Assert.NotNull(sessionRecord);
            Assert.True(sessionRecord!.Messages.Count >= 3, $"Expected preserved session history (>=3 messages), got {sessionRecord.Messages.Count}");
            Assert.Contains("Apply patch reliably", requestBodies[1], StringComparison.Ordinal);
            Assert.Contains("同会话", observedActions.Last(), StringComparison.Ordinal);
        }
        finally
        {
            WorkflowHostBridge.HostSeatWorkflowStepExecutor.TransientRetryDelayProvider = originalProvider;
        }
    }

    [Fact]
    public async Task WorkflowWait_NotifyOnCompletion_ReturnsImmediatelyAndWakesCallerSeatWhenRunCompletes()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            DataRoot = _dataDir,
            EditorProvider = "akio",
            CatalogPath = RepoPaths.CatalogFile
        });
        var profiles = new FileModelProfileStore(_dataDir);
        var profile = profiles.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Stage44WakeupMock",
            ModelId = "wakeup-model",
            BaseUrl = "https://mock.local/v1",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            ApiKey = "mock"
        });
        var modelKey = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, "wakeup-model");

        var wakeupPromptReceived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stubHandler = new StubHttpMessageHandler(async (req, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            if (body.Contains("workflow__status", StringComparison.Ordinal) || body.Contains("runId=", StringComparison.Ordinal))
            {
                wakeupPromptReceived.TrySetResult(body);
                return SseChatResponse("已收到工作流完成唤醒并核对结果。");
            }

            return SseChatResponse("OK");
        });

        var workbenchService = new AgentWorkbenchService(
            profiles,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: new AgentSessionStore(),
            httpMessageHandler: stubHandler);

        using var gateway = CreateTestGateway(runtime, profiles, workbenchService);
        await gateway.StartAsync(cts.Token);

        var stepStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWorkflow = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new DelegateStepExecutor(async (req, ct) =>
        {
            if (req.Step.StepId == "execute")
            {
                stepStarted.TrySetResult(true);
                await releaseWorkflow.Task.WaitAsync(ct);
                return new WorkflowStepExecutionResult { Succeeded = true, Summary = "Execute finished" };
            }

            return new WorkflowStepExecutionResult { Succeeded = true, Summary = "Review passed", ReviewDecision = "passed" };
        });

        var store = new FileWorkflowStore(_storageDir, () => [_projectDir]);
        var runner = new WorkflowRunner(store, new WorkflowWorktreeManager(_storageDir), executor, runUpdatedCallback: gateway.OnWorkflowRunUpdated);
        WorkflowHostBridge.SetRunnerForTest(gateway, runner);

        var host = (IPluginHostContext)gateway;
        var ws = host.WorkspaceStore.ListWorkspaces().First();
        var callerSeatId = await CreateSeatAsync(gateway, ws.Id, "Caller Seat", modelKey);

        var created = await runner.CreateRunAsync(new WorkflowCreateRequest
        {
            WorkflowId = WorkflowCatalog.ExecuteGateReviewId,
            WorkspaceId = ws.Id,
            ProjectPath = _projectDir,
            SeatId = callerSeatId,
            Objective = "Async wakeup test",
            AutoStart = false
        }, cts.Token);

        var bgRunTask = Task.Run(() => runner.StartRunAsync(created.RunId, cts.Token), CancellationToken.None);
        await stepStarted.Task.WaitAsync(cts.Token);

        // Register async notifyOnCompletion wait (should return immediately without blocking!)
        var waitJson = await WorkflowHostBridge.ExecuteWorkflowToolAsync(
            gateway,
            callerSeatId,
            ws.Id,
            new DirectLlmAgentRunner.WorkflowToolRequest(
                ToolName: DirectLlmAgentRunner.WorkflowWaitToolName,
                RunId: created.RunId,
                Compact: true,
                NotifyOnCompletion: true),
            cts.Token,
            cts.Token);

        using (var waitDoc = JsonDocument.Parse(waitJson))
        {
            Assert.Equal("waiting", waitDoc.RootElement.GetProperty("status").GetString());
            Assert.StartsWith("wait-wf-", waitDoc.RootElement.GetProperty("waitId").GetString(), StringComparison.Ordinal);
            Assert.True(waitDoc.RootElement.GetProperty("notifyOnCompletion").GetBoolean());
        }

        // Release workflow -> runner completes -> OnWorkflowRunUpdated wakes caller seat!
        releaseWorkflow.TrySetResult(true);
        var finalRun = await bgRunTask.WaitAsync(cts.Token);
        Assert.Equal(WorkflowRunStatuses.Completed, finalRun.Status);

        var receivedBody = await wakeupPromptReceived.Task.WaitAsync(cts.Token);
        Assert.Contains(created.RunId, receivedBody, StringComparison.Ordinal);
        Assert.Contains("Completed", receivedBody, StringComparison.Ordinal);

        // Also verify flexible timeoutSeconds parsing (float + numeric string + timeout_seconds)
        var capturedReqs = new List<DirectLlmAgentRunner.WorkflowToolRequest>();
        using (DirectLlmAgentRunner.BeginWorkflowScope((r, _) =>
        {
            capturedReqs.Add(r);
            return Task.FromResult("{\"status\":\"completed\"}");
        }))
        {
            await DirectLlmAgentRunner.ExecuteScopedWorkflowToolAsync(
                DirectLlmAgentRunner.WorkflowWaitToolName,
                """{"runId":"wf-1","timeoutSeconds":"45"}""",
                "c1",
                cts.Token);
            await DirectLlmAgentRunner.ExecuteScopedWorkflowToolAsync(
                DirectLlmAgentRunner.WorkflowWaitToolName,
                """{"runId":"wf-1","timeout_seconds":12.6,"notifyOnCompletion":true}""",
                "c2",
                cts.Token);
        }

        Assert.Equal(45, capturedReqs[0].TimeoutSeconds);
        Assert.False(capturedReqs[0].NotifyOnCompletion);
        Assert.Equal(13, capturedReqs[1].TimeoutSeconds);
        Assert.True(capturedReqs[1].NotifyOnCompletion);
    }

    [Fact]
    public async Task NonWorktreeGate_With250PreExistingDirtyFilesInSubdirectoryProject_PrioritizesTargetAndStepModifiedFilesAndExcludesBaselineDirt()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Repo root is _projectDir; actual Unity projectPath is a subdirectory _projectDir/UnityApp
        InitGitRepo(_projectDir);
        var subProjectDir = Path.Combine(_projectDir, "UnityApp");
        var assetsDir = Path.Combine(subProjectDir, "Assets");
        var dirtDir = Path.Combine(subProjectDir, "DirtyArea");
        Directory.CreateDirectory(assetsDir);
        Directory.CreateDirectory(dirtDir);

        File.WriteAllText(Path.Combine(_projectDir, "RepoRootFile.txt"), "root committed\n");
        File.WriteAllText(Path.Combine(assetsDir, "Target.cs"), "// target initial\n");
        File.WriteAllText(Path.Combine(assetsDir, "StepModified.cs"), "// helper initial\n");
        for (var i = 0; i < 130; i++)
        {
            File.WriteAllText(Path.Combine(dirtDir, $"aaa_tracked_dirty_{i:D3}.txt"), $"committed {i}\n");
        }

        CommitAll(_projectDir, "initial");

        // Create 260+ pre-existing dirty & untracked files (both inside UnityApp/ and in repo root)
        File.WriteAllText(Path.Combine(_projectDir, "RepoRootFile.txt"), "root dirty outside subproject\n");
        File.WriteAllText(Path.Combine(_projectDir, "RootUntracked.txt"), "root untracked outside subproject\n");
        for (var i = 0; i < 130; i++)
        {
            File.WriteAllText(Path.Combine(dirtDir, $"aaa_tracked_dirty_{i:D3}.txt"), $"dirty before run {i}\n" + new string('x', 200));
            File.WriteAllText(Path.Combine(dirtDir, $"aaa_untracked_dirty_{i:D3}.txt"), $"untracked before run {i}\n");
        }

        var executor = new DelegateStepExecutor((req, _) =>
        {
            if (req.Step.StepId == "execute")
            {
                File.WriteAllText(Path.Combine(req.EffectiveWorkingDirectory, "Assets", "Target.cs"), "// target optimized in step\n");
                File.WriteAllText(Path.Combine(req.EffectiveWorkingDirectory, "Assets", "StepModified.cs"), "// helper updated in step\n");
                return Task.FromResult(new WorkflowStepExecutionResult
                {
                    Succeeded = true,
                    Summary = "Updated Target.cs and StepModified.cs",
                    ChangedPaths = ["Assets/StepModified.cs"]
                });
            }

            return Task.FromResult(new WorkflowStepExecutionResult
            {
                Succeeded = true,
                Summary = "Review passed",
                ReviewDecision = "passed"
            });
        });

        var runner = new WorkflowRunner(
            new FileWorkflowStore(_storageDir, () => [subProjectDir]),
            new WorkflowWorktreeManager(_storageDir),
            executor);

        var run = await runner.CreateRunAsync(new WorkflowCreateRequest
        {
            WorkflowId = WorkflowCatalog.ExecuteGateReviewId,
            WorkspaceId = "ws-subproject-dirty",
            ProjectPath = subProjectDir,
            TargetFiles = ["Assets/Target.cs"],
            Objective = "Modify target & helper in dirty subdirectory project",
            AutoStart = true
        }, cts.Token);

        Assert.Equal(WorkflowRunStatuses.Completed, run.Status);
        Assert.NotNull(run.BaselineDirtyHashes);
        Assert.True(run.BaselineDirtyHashes!.Count >= 260, $"Expected >=260 baseline dirty hashes, got {run.BaselineDirtyHashes.Count}");
        Assert.DoesNotContain(run.BaselineDirtyHashes.Keys, k => k.Contains("RepoRootFile", StringComparison.OrdinalIgnoreCase));

        var gateStep = run.Steps.Single(s => s.StepId == "gate");
        var gateCp = gateStep.LatestCheckpoint!;
        Assert.True(gateCp.GatePassed);

        // Tier 1 (TargetFiles) first, Tier 2 (StepModified) second, zero baseline dirt!
        Assert.Equal(["Assets/Target.cs", "Assets/StepModified.cs"], gateCp.ChangedFiles.Select(f => f.Path).ToArray());
        Assert.Equal(["Assets/Target.cs", "Assets/StepModified.cs"], gateCp.FileHashes.Keys.ToArray());

        var shaArtifacts = gateCp.Artifacts
            .Where(a => a.Kind == "file-sha256")
            .Select(a => a.Path)
            .ToArray();
        Assert.Equal(["Assets/Target.cs", "Assets/StepModified.cs"], shaArtifacts);

        Assert.DoesNotContain(gateCp.ChangedFiles, f => f.Path.Contains("aaa_tracked_dirty", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(gateCp.ChangedFiles, f => f.Path.Contains("aaa_untracked_dirty", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(gateCp.ChangedFiles, f => f.Path.Contains("RepoRootFile", StringComparison.OrdinalIgnoreCase));

        Assert.Contains("target optimized in step", gateCp.DiffText, StringComparison.Ordinal);
        Assert.Contains("helper updated in step", gateCp.DiffText, StringComparison.Ordinal);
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

    private static async Task<string> CreateSeatAsync(
        WorkbenchLoopbackGateway gateway,
        string workspaceId,
        string title,
        string? model)
    {
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);
        using var res = await http.PostAsJsonAsync("/api/v1/groups", new
        {
            workspaceId,
            title,
            provider = "direct",
            instanceId = "direct-model",
            model
        });
        res.EnsureSuccessStatusCode();
        var json = await res.Content.ReadFromJsonAsync<JsonElement>();
        return json.GetProperty("seat").GetProperty("id").GetString()!;
    }

    private static HttpResponseMessage SseChatResponse(string text)
    {
        var payload = JsonSerializer.Serialize(new
        {
            choices = new[] { new { delta = new { content = text } } }
        });
        var sse = $"data: {payload}\n\ndata: [DONE]\n\n";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        };
    }

    private static void InitGitRepo(string dir)
    {
        RunGit(dir, "init");
        RunGit(dir, "config", "user.name", "Test User");
        RunGit(dir, "config", "user.email", "test@local");
    }

    private static void CommitAll(string dir, string message)
    {
        RunGit(dir, "add", "-A");
        RunGit(dir, "commit", "-m", message);
    }

    private static void RunGit(string dir, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = dir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(start)!;
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit();
        _ = outTask.GetAwaiter().GetResult();
        var err = errTask.GetAwaiter().GetResult();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {err}");
        }
    }

    private sealed class DelegateStepExecutor(
        Func<WorkflowStepExecutionRequest, CancellationToken, Task<WorkflowStepExecutionResult>> handler) : IWorkflowStepExecutor
    {
        public Task<WorkflowStepExecutionResult> ExecuteStepAsync(
            WorkflowStepExecutionRequest request,
            CancellationToken cancellationToken) => handler(request, cancellationToken);
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
