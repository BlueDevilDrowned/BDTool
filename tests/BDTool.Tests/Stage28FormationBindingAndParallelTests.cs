using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Composition;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Workbench;
using BDTool.Contracts.Workspace;
using BDTool.Core.Formation;
using BDTool.Core.Workbench;
using BDTool.Core.Workspace;
using BDTool.Orchestration;
using BDTool.Orchestration.Workbench;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed partial class Stage28FormationBindingAndParallelTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _dataDir;
    private readonly string _storageDir;
    private readonly string _webDir;
    private readonly string _projectDir;

    public Stage28FormationBindingAndParallelTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "BDTool_Stage28_6_" + Guid.NewGuid().ToString("N")[..8]);
        _dataDir = Path.Combine(_rootDir, "data");
        _storageDir = Path.Combine(_rootDir, "storage");
        _webDir = Path.Combine(_rootDir, "web");
        _projectDir = Path.Combine(_rootDir, "UnityProject");

        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(_storageDir);
        Directory.CreateDirectory(_webDir);
        Directory.CreateDirectory(Path.Combine(_projectDir, "Assets", "Scripts"));
        Directory.CreateDirectory(Path.Combine(_projectDir, "Assets", "Shared"));
        Directory.CreateDirectory(Path.Combine(_projectDir, "Assets", "Outside"));
        Directory.CreateDirectory(Path.Combine(_projectDir, "ProjectSettings"));

        File.WriteAllText(Path.Combine(_webDir, "index.html"), "<!doctype html><html><body>ok</body></html>");
        File.WriteAllText(Path.Combine(_projectDir, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.6.0f1\n");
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
    public async Task ProjectContext_ReportsGranularHostDispatchCapabilities()
    {
        var prevSubagents = Environment.GetEnvironmentVariable("BDTOOL_HOST_SUBAGENTS");
        var prevAutoSchedule = Environment.GetEnvironmentVariable("BDTOOL_HOST_AUTO_SCHEDULE");
        try
        {
            Environment.SetEnvironmentVariable("BDTOOL_HOST_SUBAGENTS", null);
            Environment.SetEnvironmentVariable("BDTOOL_HOST_AUTO_SCHEDULE", null);

            var runtime = BDToolComposition.Create(new BDToolCompositionOptions
            {
                ProjectPath = _projectDir,
                EditorProvider = "akio",
                DataRoot = _dataDir,
                CatalogPath = RepoPaths.CatalogFile
            });

            // 1. Default: all three flags false
            var defaultRes = Assert.IsType<OperationResult<ProjectContextData>>(
                await runtime.Gateway.ExecuteAsync(new OperationRequest
                {
                    OperationId = "project.context",
                    ProjectPath = _projectDir,
                    InputJson = "{}"
                }, NewActivity("ctx-default"), CancellationToken.None));

            Assert.Equal(OperationStatus.Completed, defaultRes.Status);
            Assert.NotNull(defaultRes.Data.Collaboration);
            Assert.False(defaultRes.Data.Collaboration!.HostSubagentDispatchSupported);
            Assert.False(defaultRes.Data.Collaboration.CanDispatchDirectly);
            Assert.False(defaultRes.Data.Collaboration.CanBindFormationTasks);
            Assert.False(defaultRes.Data.Collaboration.CanAutoSchedule);

            // 2. Ambient PushHostDispatchCapabilities(true, true, false)
            using (FormationWorkspaceScopeGuard.PushHostDispatchCapabilities(
                canDispatchDirectly: true,
                canBindFormationTasks: true,
                canAutoSchedule: false))
            {
                var scopedRes = Assert.IsType<OperationResult<ProjectContextData>>(
                    await runtime.Gateway.ExecuteAsync(new OperationRequest
                    {
                        OperationId = "project.context",
                        ProjectPath = _projectDir,
                        InputJson = "{}"
                    }, NewActivity("ctx-scoped"), CancellationToken.None));

                Assert.Equal(OperationStatus.Completed, scopedRes.Status);
                Assert.True(scopedRes.Data.Collaboration!.HostSubagentDispatchSupported);
                Assert.True(scopedRes.Data.Collaboration.CanDispatchDirectly);
                Assert.True(scopedRes.Data.Collaboration.CanBindFormationTasks);
                Assert.False(scopedRes.Data.Collaboration.CanAutoSchedule);
            }

            // 3. BDTOOL_HOST_AUTO_SCHEDULE=true toggles CanAutoSchedule without enabling direct dispatch
            Environment.SetEnvironmentVariable("BDTOOL_HOST_AUTO_SCHEDULE", "true");
            var envRes = Assert.IsType<OperationResult<ProjectContextData>>(
                await runtime.Gateway.ExecuteAsync(new OperationRequest
                {
                    OperationId = "project.context",
                    ProjectPath = _projectDir,
                    InputJson = "{}"
                }, NewActivity("ctx-auto"), CancellationToken.None));

            Assert.Equal(OperationStatus.Completed, envRes.Status);
            Assert.False(envRes.Data.Collaboration!.CanDispatchDirectly);
            Assert.False(envRes.Data.Collaboration.CanBindFormationTasks);
            Assert.True(envRes.Data.Collaboration.CanAutoSchedule);
        }
        finally
        {
            Environment.SetEnvironmentVariable("BDTOOL_HOST_SUBAGENTS", prevSubagents);
            Environment.SetEnvironmentVariable("BDTOOL_HOST_AUTO_SCHEDULE", prevAutoSchedule);
        }
    }

    [Fact]
    public async Task SubagentDispatch_WithFormationIdAndTaskId_BindsRuntimeIdentityEnforcesScopeAndPreservesClaimedTrace()
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            EditorProvider = "akio",
            DataRoot = _dataDir,
            CatalogPath = RepoPaths.CatalogFile
        });

        // 1. Create formation with Native executor seat & task
        const string formationId = "fmt-bind-e2e";
        const string taskId = "task-move";
        await runtime.Formation.CreateFormationAsync(new CreateFormationRequest
        {
            FormationId = formationId,
            Objective = "实现玩家移动",
            RequestId = "req-create"
        }, CancellationToken.None);
        await runtime.Formation.AddSeatAsync(new AddSeatRequest
        {
            FormationId = formationId,
            SeatId = "coord-1",
            Role = SeatRoles.Coordinator,
            DisplayName = "统筹",
            DispatchMode = DispatchModes.Manual,
            Access = WorkspaceAccesses.Read,
            RequestId = "req-seat-coord"
        }, CancellationToken.None);
        await runtime.Formation.AddSeatAsync(new AddSeatRequest
        {
            FormationId = formationId,
            SeatId = "exec-1",
            Role = SeatRoles.Executor,
            DisplayName = "执行",
            DispatchMode = DispatchModes.Native,
            Access = WorkspaceAccesses.Write,
            WritePaths = ["Assets/Scripts"],
            SubagentMax = 0,
            RequestId = "req-seat-exec"
        }, CancellationToken.None);
        await runtime.Formation.AddSeatAsync(new AddSeatRequest
        {
            FormationId = formationId,
            SeatId = "rev-1",
            Role = SeatRoles.Reviewer,
            DisplayName = "审核",
            DispatchMode = DispatchModes.Manual,
            Access = WorkspaceAccesses.Read,
            RequestId = "req-seat-rev"
        }, CancellationToken.None);
        await runtime.Formation.CreateTaskAsync(new CreateFormationTaskRequest
        {
            FormationId = formationId,
            TaskId = taskId,
            Title = "实现移动脚本",
            Objective = "新增 PlayerMove.cs",
            Instructions = "写入 Assets/Scripts/PlayerMove.cs",
            Acceptance = "文件存在且作用域受控",
            ExecutorSeatId = "exec-1",
            ReviewerSeatId = "rev-1",
            Access = WorkspaceAccesses.Write,
            WritePaths = ["Assets/Scripts"],
            RequestId = "req-task-1"
        }, CancellationToken.None);

        var profileStore = new FileModelProfileStore(_dataDir);
        var coordProfile = profileStore.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Coord Model",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            BaseUrl = "https://mock.local/v1",
            ModelId = "model-coord-bind",
            ApiKey = "sk-coord"
        });
        var execProfile = profileStore.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Exec Model",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            BaseUrl = "https://mock.local/v1",
            ModelId = "model-exec-bind",
            ApiKey = "sk-exec"
        });

        var coordRound = 0;
        var execRound = 0;
        string? observedTaskStateDuringChild = null;
        string? observedOutsideWriteResult = null;
        string? observedInScopeWriteResult = null;
        string? observedDispatchReceiptJson = null;

        var stubHandler = new StubHttpMessageHandler(async (req, _) =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            var model = doc.RootElement.GetProperty("model").GetString();

            if (string.Equals(model, "model-exec-bind", StringComparison.Ordinal))
            {
                execRound++;
                if (execRound == 1)
                {
                    var fm = await runtime.Formation.GetFormationAsync(formationId, false, CancellationToken.None);
                    observedTaskStateDuringChild = fm.Data.Tasks.Single(t => t.Id == taskId).State;

                    // In-scope write WITHOUT holderId -> succeeds via ambient ActorScope
                    var inScopeArgs = JsonSerializer.Serialize(new
                    {
                        relativePath = "Assets/Scripts/PlayerMove.cs",
                        content = "public class PlayerMove {}\n",
                        createIfMissing = true,
                        dryRun = false
                    });
                    return ToolCallSse("call_in_scope", "workspace__apply", inScopeArgs);
                }

                if (execRound == 2)
                {
                    observedInScopeWriteResult = ReadLastToolMessage(doc.RootElement);
                    // Out-of-scope write WITHOUT holderId -> blocked by FormationWorkspaceScopeGuard
                    var outScopeArgs = JsonSerializer.Serialize(new
                    {
                        relativePath = "Assets/Outside/Evil.cs",
                        content = "public class Evil {}\n",
                        createIfMissing = true,
                        dryRun = false
                    });
                    return ToolCallSse("call_out_scope", "workspace__apply", outScopeArgs);
                }

                observedOutsideWriteResult = ReadLastToolMessage(doc.RootElement);
                return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"已完成 PlayerMove.cs 写入\"}}]}\n\ndata: [DONE]\n\n");
            }

            coordRound++;
            if (coordRound == 1)
            {
                var tools = doc.RootElement.GetProperty("tools").EnumerateArray()
                    .Select(t => t.GetProperty("function").GetProperty("name").GetString()!)
                    .ToList();
                Assert.Contains("subagent__dispatch", tools);
                Assert.Contains("subagent__status", tools);
                Assert.Contains("subagent__wait", tools);
                Assert.Contains("subagent__cancel", tools);

                var args = JsonSerializer.Serialize(new
                {
                    prompt = "请实现 PlayerMove.cs",
                    formationId,
                    taskId
                });
                return ToolCallSse("call_sub_bind", "subagent__dispatch", args);
            }

            observedDispatchReceiptJson = ReadLastToolMessage(doc.RootElement);
            return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"统筹完成派发并验证绑定\"}}]}\n\ndata: [DONE]\n\n");
        });

        var agentWorkbench = new AgentWorkbenchService(
            profileStore,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: new AgentSessionStore(),
            httpMessageHandler: stubHandler);

        using var gateway = CreateTestGateway(runtime, profileStore, agentWorkbench);
        await gateway.StartAsync();

        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

        var wsId = await CreateWorkspaceAsync(http);
        var coordSeatId = await CreateGroupSeatAsync(
            http,
            wsId,
            "统筹",
            WorkbenchLoopbackGateway.BuildAggregatedModelKey(coordProfile.Id, "model-coord-bind"));

        // Materialize exec-1 seat with execProfile model so child turn uses model-exec-bind
        var workbenchStore = ((BDTool.Orchestration.Plugins.IPluginHostContext)gateway).WorkspaceStore;
        var coordinator = workbenchStore.FindSeat(coordSeatId)!;
        workbenchStore.SaveGroup(workbenchStore.FindGroup(coordinator.GroupId)! with { Kind = "formation", FormationRunId = formationId });
        workbenchStore.SaveSeat(coordinator with { FormationMemberId = "coord-1" });
        var ensureRes = await http.PostAsync(
            $"/api/v1/seats/{Uri.EscapeDataString(coordSeatId)}/subagents/formation:exec-1/session",
            JsonBody(new { }));
        Assert.Equal(HttpStatusCode.OK, ensureRes.StatusCode);
        using var ensureDoc = JsonDocument.Parse(await ensureRes.Content.ReadAsStringAsync());
        var execWorkbenchSeatId = ensureDoc.RootElement.GetProperty("seat").GetProperty("id").GetString()!;

        var patchExecRes = await http.PatchAsync(
            $"/api/v1/seats/{Uri.EscapeDataString(execWorkbenchSeatId)}",
            JsonBody(new
            {
                model = WorkbenchLoopbackGateway.BuildAggregatedModelKey(execProfile.Id, "model-exec-bind"),
                permissionMode = "full"
            }));
        Assert.Equal(HttpStatusCode.OK, patchExecRes.StatusCode);

        // This fixture authorizes unattended writes within the bound formation scope. The
        // executor's full permission alone must not elevate its caller's permission.
        using var authorizeCaller = await http.PatchAsync($"/api/v1/seats/{Uri.EscapeDataString(coordSeatId)}",
            JsonBody(new { permissionMode = "full" }));
        Assert.Equal(HttpStatusCode.OK, authorizeCaller.StatusCode);

        // Send coordinator turn
        var msgRes = await http.PostAsync($"/api/v1/seats/{Uri.EscapeDataString(coordSeatId)}/messages", JsonBody(new
        {
            clientRequestId = "req-coord-bind-1",
            prompt = "派发 exec-1 执行 task-move"
        }));
        Assert.Equal(HttpStatusCode.Accepted, msgRes.StatusCode);

        await WaitForSeatTurnCompletionAsync(http, coordSeatId);

        Assert.Equal(FormationTaskStates.Running, observedTaskStateDuringChild);
        Assert.NotNull(observedInScopeWriteResult);
        using (var inDoc = JsonDocument.Parse(observedInScopeWriteResult!))
        {
            Assert.Equal("completed", inDoc.RootElement.GetProperty("status").GetString());
        }
        Assert.True(File.Exists(Path.Combine(_projectDir, "Assets", "Scripts", "PlayerMove.cs")));

        Assert.NotNull(observedOutsideWriteResult);
        using (var outDoc = JsonDocument.Parse(observedOutsideWriteResult!))
        {
            Assert.Equal("failed", outDoc.RootElement.GetProperty("status").GetString());
        }
        Assert.False(File.Exists(Path.Combine(_projectDir, "Assets", "Outside", "Evil.cs")));

        Assert.NotNull(observedDispatchReceiptJson);
        using var receiptDoc = JsonDocument.Parse(observedDispatchReceiptJson!);
        Assert.Equal("completed", receiptDoc.RootElement.GetProperty("status").GetString());
        var dispatchId = receiptDoc.RootElement.GetProperty("dispatchId").GetString()!;
        Assert.StartsWith("disp-", dispatchId, StringComparison.Ordinal);
        var executionSeatId = receiptDoc.RootElement.GetProperty("seatId").GetString()!;
        Assert.NotEqual(execWorkbenchSeatId, executionSeatId);
        var executionSeat = Assert.IsType<WorkbenchSeatSessionDto>(workbenchStore.FindSeat(executionSeatId));
        Assert.Equal(coordSeatId, executionSeat.OwnerSeatId);
        Assert.Equal("exec-1", executionSeat.FormationMemberId);
        Assert.Null(workbenchStore.FindSeat(execWorkbenchSeatId)!.OwnerSeatId);
        Assert.Equal(taskId, receiptDoc.RootElement.GetProperty("taskId").GetString());
        Assert.Equal(formationId, receiptDoc.RootElement.GetProperty("formationId").GetString());
        var attemptId = receiptDoc.RootElement.GetProperty("attemptId").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(attemptId));

        // Verify persisted formation attempt identity
        var afterDispatchFm = (await runtime.Formation.GetFormationAsync(formationId, false, CancellationToken.None)).Data;
        var afterTask = afterDispatchFm.Tasks.Single(t => t.Id == taskId);
        var attempt = afterTask.Attempts.Single(a => a.Id == attemptId);
        Assert.Equal("exec-1", attempt.AgentId);
        Assert.Equal(executionSeatId, attempt.SessionId);
        Assert.Equal(dispatchId, attempt.DispatchId);
        Assert.Equal(FormationTaskStates.Running, attempt.InitialState);

        // Hand the shared script scope back before the next formation claims it.
        var nativeSubmit = await runtime.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.FormationTaskSubmit,
            ProjectPath = _projectDir,
            InputJson = JsonSerializer.Serialize(new { formationId, taskId, seatId = "exec-1", summary = "PlayerMove.cs written",
                changedPaths = new[] { "Assets/Scripts/PlayerMove.cs" }, dryRun = false })
        }, NewActivity("native-submit"), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, nativeSubmit.Status);

        // Verify task.claimed trace immutability on Manual claim -> submit
        const string manualFmtId = "fmt-trace-imm";
        await runtime.Formation.CreateFormationAsync(new CreateFormationRequest
        {
            FormationId = manualFmtId,
            Objective = "轨迹不变性测试",
            RequestId = "req-t-create"
        }, CancellationToken.None);
        await runtime.Formation.AddSeatAsync(new AddSeatRequest
        {
            FormationId = manualFmtId,
            SeatId = "exec-m",
            Role = SeatRoles.Executor,
            DisplayName = "执行",
            DispatchMode = DispatchModes.Manual,
            Access = WorkspaceAccesses.Write,
            WritePaths = ["Assets/Scripts"],
            RequestId = "req-t-exec"
        }, CancellationToken.None);
        await runtime.Formation.AddSeatAsync(new AddSeatRequest
        {
            FormationId = manualFmtId,
            SeatId = "rev-m",
            Role = SeatRoles.Reviewer,
            DisplayName = "审核",
            DispatchMode = DispatchModes.Manual,
            Access = WorkspaceAccesses.Read,
            RequestId = "req-t-rev"
        }, CancellationToken.None);
        await runtime.Formation.CreateTaskAsync(new CreateFormationTaskRequest
        {
            FormationId = manualFmtId,
            TaskId = "task-m",
            Title = "人工任务",
            Objective = "写入脚本",
            Instructions = "写入 Assets/Scripts/Manual.cs",
            Acceptance = "完成",
            ExecutorSeatId = "exec-m",
            ReviewerSeatId = "rev-m",
            Access = WorkspaceAccesses.Write,
            WritePaths = ["Assets/Scripts"],
            RequestId = "req-t-task"
        }, CancellationToken.None);

        var claimRes = await runtime.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.FormationTaskClaim,
            ProjectPath = _projectDir,
            InputJson = JsonSerializer.Serialize(new
            {
                formationId = manualFmtId,
                taskId = "task-m",
                seatId = "exec-m",
                dryRun = false
            })
        }, NewActivity("t-claim"), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, claimRes.Status);

        var traceBeforeSubmit = FormationCollaborationTraceBuilder.BuildTrace(
            (await runtime.Formation.GetFormationAsync(manualFmtId, false, CancellationToken.None)).Data);
        var claimedEventBefore = traceBeforeSubmit.Single(e => e.Kind == "task.claimed");

        await File.WriteAllTextAsync(Path.Combine(_projectDir, "Assets", "Scripts", "Manual.cs"), "public class Manual {}\n");
        var submitRes = await runtime.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.FormationTaskSubmit,
            ProjectPath = _projectDir,
            InputJson = JsonSerializer.Serialize(new
            {
                formationId = manualFmtId,
                taskId = "task-m",
                seatId = "exec-m",
                summary = "提交 Manual.cs",
                changedPaths = new[] { "Assets/Scripts/Manual.cs" },
                dryRun = false
            })
        }, NewActivity("t-submit"), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, submitRes.Status);

        var afterSubmitFm = (await runtime.Formation.GetFormationAsync(manualFmtId, false, CancellationToken.None)).Data;
        var afterManualAttempt = afterSubmitFm.Tasks.Single().Attempts.Single();
        Assert.Equal(FormationTaskStates.ManualInProgress, afterManualAttempt.InitialState);
        Assert.Equal(AttemptStates.Submitted, afterManualAttempt.State);

        var traceAfterSubmit = FormationCollaborationTraceBuilder.BuildTrace(afterSubmitFm);
        var claimedEventAfter = traceAfterSubmit.Single(e => e.Kind == "task.claimed");
        Assert.Equal(claimedEventBefore.Summary, claimedEventAfter.Summary);
        Assert.DoesNotContain("Submitted", claimedEventAfter.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(traceAfterSubmit, e => e.Kind == "task.submitted");
    }

    [Fact]
    public async Task FormationTaskLifecycle_ClaimAcquiresLeases_SubmitReleasesAndSingleReworkClaimSucceeds()
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            EditorProvider = "akio",
            DataRoot = _dataDir,
            CatalogPath = RepoPaths.CatalogFile
        });

        const string formationId = "fmt-lease-cycle";
        const string taskId = "task-1";
        var createRes = Assert.IsType<OperationResult<FormationCreateData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = "formation.create",
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new
                {
                    formationId,
                    objective = "验证租约联动与返工认领",
                    seats = new object[]
                    {
                        new { seatId = "exec-1", role = "Executor", displayName = "执行1", access = "write", writePaths = new[] { "Assets/Scripts" } },
                        new { seatId = "rev-1", role = "Reviewer", displayName = "审核", access = "read" }
                    },
                    tasks = new object[]
                    {
                        new
                        {
                            taskId,
                            title = "修改脚本",
                            objective = "更新 Player.cs",
                            instructions = "写入 Assets/Scripts/Player.cs",
                            acceptance = "通过审核",
                            executorSeatId = "exec-1",
                            reviewerSeatId = "rev-1",
                            access = "write",
                            writePaths = new[] { "Assets/Scripts" }
                        }
                    },
                    dryRun = false
                })
            }, NewActivity("lease-create"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, createRes.Status);

        // 1. Claim acquires leases
        var claim1 = Assert.IsType<OperationResult<FormationTaskOperationData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationTaskClaim,
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new { formationId, taskId, seatId = "exec-1", dryRun = false })
            }, NewActivity("claim-1"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, claim1.Status);
        Assert.Equal(FormationTaskStates.ManualInProgress, claim1.Data.TaskState);
        Assert.Contains("Assets/Scripts", claim1.Data.AcquiredLeases);

        // 2. Submit computes FileFingerprints & releases leases
        var targetFile = Path.Combine(_projectDir, "Assets", "Scripts", "Player.cs");
        await File.WriteAllTextAsync(targetFile, "public class Player { public int Hp = 10; }\n");

        var submitRes = Assert.IsType<OperationResult<FormationTaskOperationData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationTaskSubmit,
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new
                {
                    formationId,
                    taskId,
                    seatId = "exec-1",
                    summary = "第一轮提交",
                    changedPaths = new[] { "Assets/Scripts/Player.cs" },
                    dryRun = false
                })
            }, NewActivity("submit-1"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, submitRes.Status);
        Assert.Equal(FormationTaskStates.Submitted, submitRes.Data.TaskState);
        Assert.Contains("Assets/Scripts", submitRes.Data.ReleasedLeases);

        var afterSubmitFm = (await runtime.Formation.GetFormationAsync(formationId, false, CancellationToken.None)).Data;
        var submission = afterSubmitFm.Tasks.Single(t => t.Id == taskId).Submissions.Single();
        var fp = Assert.Single(submission.FileFingerprints, f => f.Path == "Assets/Scripts/Player.cs");
        Assert.Equal(64, fp.Sha256.Length);

        // 3. Review(passed: false) transitions to NeedsRework and populates PendingHandoffs
        var reviewFail = Assert.IsType<OperationResult<FormationTaskOperationData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationTaskReview,
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new
                {
                    formationId,
                    taskId,
                    reviewerSeatId = "rev-1",
                    passed = false,
                    comment = "请补充注释",
                    requireVerifiedEvidence = false,
                    dryRun = false
                })
            }, NewActivity("review-fail"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, reviewFail.Status);
        Assert.Equal(FormationTaskStates.NeedsRework, reviewFail.Data.TaskState);
        Assert.NotEmpty(reviewFail.Data.PendingHandoffs);
        Assert.Contains(reviewFail.Data.PendingHandoffs, h => h.TargetSeatId == "exec-1" && h.Kind == "rework" && !h.Consumed);

        // 4. Single formation.task-claim on NeedsRework succeeds directly and re-acquires leases
        var reworkClaim = Assert.IsType<OperationResult<FormationTaskOperationData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationTaskClaim,
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new { formationId, taskId, seatId = "exec-1", dryRun = false })
            }, NewActivity("claim-rework"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, reworkClaim.Status);
        Assert.Equal(FormationTaskStates.ManualInProgress, reworkClaim.Data.TaskState);
        Assert.Contains("Assets/Scripts", reworkClaim.Data.AcquiredLeases);
    }

    [Fact]
    public async Task FormationTaskClaim_ConflictReturnsLeaseConflictWithHolderAndExpiry()
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            EditorProvider = "akio",
            DataRoot = _dataDir,
            CatalogPath = RepoPaths.CatalogFile
        });

        await runtime.Formation.CreateFormationAsync(new CreateFormationRequest
        {
            FormationId = "fmt-conflict-1",
            Objective = "持有租约",
            RequestId = "c1-create"
        }, CancellationToken.None);
        await runtime.Formation.AddSeatAsync(new AddSeatRequest
        {
            FormationId = "fmt-conflict-1",
            SeatId = "exec-1",
            Role = SeatRoles.Executor,
            DisplayName = "执行1",
            Access = WorkspaceAccesses.Write,
            WritePaths = ["Assets/Scripts"],
            RequestId = "c1-seat"
        }, CancellationToken.None);
        await runtime.Formation.AddSeatAsync(new AddSeatRequest
        {
            FormationId = "fmt-conflict-1",
            SeatId = "rev-1",
            Role = SeatRoles.Reviewer,
            DisplayName = "审核",
            Access = WorkspaceAccesses.Read,
            RequestId = "c1-rev"
        }, CancellationToken.None);
        await runtime.Formation.CreateTaskAsync(new CreateFormationTaskRequest
        {
            FormationId = "fmt-conflict-1",
            TaskId = "task-1",
            Title = "任务1",
            Objective = "占锁",
            Instructions = "写入 Assets/Scripts",
            Acceptance = "ok",
            ExecutorSeatId = "exec-1",
            ReviewerSeatId = "rev-1",
            Access = WorkspaceAccesses.Write,
            WritePaths = ["Assets/Scripts"],
            RequestId = "c1-task"
        }, CancellationToken.None);

        var claim1 = await runtime.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.FormationTaskClaim,
            ProjectPath = _projectDir,
            InputJson = JsonSerializer.Serialize(new { formationId = "fmt-conflict-1", taskId = "task-1", seatId = "exec-1", dryRun = false })
        }, NewActivity("c1-claim"), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, claim1.Status);

        const string conflictFmtId = "fmt-conflict-2";
        await runtime.Formation.CreateFormationAsync(new CreateFormationRequest
        {
            FormationId = conflictFmtId,
            Objective = "冲突测试",
            RequestId = "c2-create"
        }, CancellationToken.None);
        await runtime.Formation.AddSeatAsync(new AddSeatRequest
        {
            FormationId = conflictFmtId,
            SeatId = "exec-other",
            Role = SeatRoles.Executor,
            DisplayName = "冲突席位",
            Access = WorkspaceAccesses.Write,
            WritePaths = ["Assets/Scripts"],
            RequestId = "c2-seat"
        }, CancellationToken.None);
        await runtime.Formation.AddSeatAsync(new AddSeatRequest
        {
            FormationId = conflictFmtId,
            SeatId = "rev-other",
            Role = SeatRoles.Reviewer,
            DisplayName = "审核",
            Access = WorkspaceAccesses.Read,
            RequestId = "c2-rev"
        }, CancellationToken.None);
        await runtime.Formation.CreateTaskAsync(new CreateFormationTaskRequest
        {
            FormationId = conflictFmtId,
            TaskId = "task-conflict",
            Title = "冲突任务",
            Objective = "冲突",
            Instructions = "写入 Assets/Scripts",
            Acceptance = "ok",
            ExecutorSeatId = "exec-other",
            ReviewerSeatId = "rev-other",
            Access = WorkspaceAccesses.Write,
            WritePaths = ["Assets/Scripts"],
            RequestId = "c2-task"
        }, CancellationToken.None);

        var conflictClaim = Assert.IsType<OperationResult<FormationTaskOperationData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationTaskClaim,
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new
                {
                    formationId = conflictFmtId,
                    taskId = "task-conflict",
                    seatId = "exec-other",
                    dryRun = false
                })
            }, NewActivity("claim-conflict"), CancellationToken.None));
        Assert.Equal(OperationStatus.Failed, conflictClaim.Status);
        var leaseError = Assert.Single(conflictClaim.Errors, e => e.Code == "LEASE_CONFLICT");
        Assert.Equal("exec-1", leaseError.Details["conflictHolderId"]);
        Assert.False(string.IsNullOrWhiteSpace(leaseError.Details["expiresAtUtc"]));
    }

    [Fact]
    public async Task SubagentAsyncParallelDispatch_ExecutesConcurrentlyWithRealOverlapAndSupportsStatusWaitAndCancel()
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            EditorProvider = "akio",
            DataRoot = _dataDir,
            CatalogPath = RepoPaths.CatalogFile
        });

        var profileStore = new FileModelProfileStore(_dataDir);
        var profile = profileStore.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Parallel Model",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            BaseUrl = "https://mock.local/v1",
            ModelId = "model-parallel",
            ApiKey = "sk-parallel"
        });

        var coordRound = 0;
        var workerTimings = new ConcurrentDictionary<string, (DateTimeOffset Start, DateTimeOffset End)>();
        var dispatchReceipt1 = string.Empty;
        var dispatchReceipt2 = string.Empty;
        var statusResultJson = string.Empty;
        var waitResultJson = string.Empty;
        var cancelResultJson = string.Empty;
        var cancelledStatusJson = string.Empty;

        var stubHandler = new StubHttpMessageHandler(async (req, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var messages = doc.RootElement.GetProperty("messages").EnumerateArray().ToList();
            var firstUserText = messages.First(m => m.GetProperty("role").GetString() == "user").GetProperty("content").GetString() ?? string.Empty;

            if (firstUserText.Contains("PARALLEL_WORKER_A", StringComparison.Ordinal))
            {
                var s = DateTimeOffset.UtcNow;
                await Task.Delay(320, ct);
                var e = DateTimeOffset.UtcNow;
                workerTimings["A"] = (s, e);
                return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"Worker A done\"}}]}\n\ndata: [DONE]\n\n");
            }

            if (firstUserText.Contains("PARALLEL_WORKER_B", StringComparison.Ordinal))
            {
                var s = DateTimeOffset.UtcNow;
                await Task.Delay(320, ct);
                var e = DateTimeOffset.UtcNow;
                workerTimings["B"] = (s, e);
                return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"Worker B done\"}}]}\n\ndata: [DONE]\n\n");
            }

            if (firstUserText.Contains("CANCEL_ME_WORKER", StringComparison.Ordinal))
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"Should not finish\"}}]}\n\ndata: [DONE]\n\n");
            }

            coordRound++;
            switch (coordRound)
            {
                case 1:
                    return ToolCallSse("call_p1", "subagent__dispatch", JsonSerializer.Serialize(new
                    {
                        prompt = "PARALLEL_WORKER_A: inspect scripts",
                        role = "researcher",
                        async = true
                    }));

                case 2:
                    dispatchReceipt1 = ReadLastToolMessage(doc.RootElement);
                    return ToolCallSse("call_p2", "subagent__dispatch", JsonSerializer.Serialize(new
                    {
                        prompt = "PARALLEL_WORKER_B: inspect assets",
                        role = "researcher",
                        async = true
                    }));

                case 3:
                    dispatchReceipt2 = ReadLastToolMessage(doc.RootElement);
                    var d1 = JsonDocument.Parse(dispatchReceipt1).RootElement.GetProperty("dispatchId").GetString()!;
                    return ToolCallSse("call_status_1", "subagent__status", JsonSerializer.Serialize(new
                    {
                        dispatchId = d1
                    }));

                case 4:
                    statusResultJson = ReadLastToolMessage(doc.RootElement);
                    var id1 = JsonDocument.Parse(dispatchReceipt1).RootElement.GetProperty("dispatchId").GetString()!;
                    var id2 = JsonDocument.Parse(dispatchReceipt2).RootElement.GetProperty("dispatchId").GetString()!;
                    return ToolCallSse("call_wait_all", "subagent__wait", JsonSerializer.Serialize(new
                    {
                        dispatchIds = new[] { id1, id2 },
                        timeoutSeconds = 30
                    }));

                case 5:
                    waitResultJson = ReadLastToolMessage(doc.RootElement);
                    return ToolCallSse("call_cancel_spawn", "subagent__dispatch", JsonSerializer.Serialize(new
                    {
                        prompt = "CANCEL_ME_WORKER: long work",
                        role = "researcher",
                        async = true
                    }));

                case 6:
                    var cancelSpawnDoc = JsonDocument.Parse(ReadLastToolMessage(doc.RootElement));
                    var cancelId = cancelSpawnDoc.RootElement.GetProperty("dispatchId").GetString()!;
                    return ToolCallSse("call_cancel_exec", "subagent__cancel", JsonSerializer.Serialize(new
                    {
                        dispatchId = cancelId
                    }));

                case 7:
                    cancelResultJson = ReadLastToolMessage(doc.RootElement);
                    var cancelledId = JsonDocument.Parse(cancelResultJson).RootElement.GetProperty("dispatchId").GetString()!;
                    return ToolCallSse("call_cancel_status", "subagent__status", JsonSerializer.Serialize(new
                    {
                        dispatchId = cancelledId
                    }));

                default:
                    cancelledStatusJson = ReadLastToolMessage(doc.RootElement);
                    return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"All parallel checks finished\"}}]}\n\ndata: [DONE]\n\n");
            }
        });

        var agentWorkbench = new AgentWorkbenchService(
            profileStore,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: new AgentSessionStore(),
            httpMessageHandler: stubHandler);

        using var gateway = CreateTestGateway(runtime, profileStore, agentWorkbench);
        await gateway.StartAsync();

        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

        var wsId = await CreateWorkspaceAsync(http);
        var coordSeatId = await CreateGroupSeatAsync(
            http,
            wsId,
            "统筹",
            WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, "model-parallel"));

        var sw = Stopwatch.StartNew();
        var msgRes = await http.PostAsync($"/api/v1/seats/{Uri.EscapeDataString(coordSeatId)}/messages", JsonBody(new
        {
            clientRequestId = "req-parallel-1",
            prompt = "Run two async workers in parallel"
        }));
        Assert.Equal(HttpStatusCode.Accepted, msgRes.StatusCode);

        await WaitForSeatTurnCompletionAsync(http, coordSeatId);
        sw.Stop();

        using var rec1Doc = JsonDocument.Parse(dispatchReceipt1);
        using var rec2Doc = JsonDocument.Parse(dispatchReceipt2);
        Assert.Equal("running", rec1Doc.RootElement.GetProperty("status").GetString());
        Assert.Equal("running", rec2Doc.RootElement.GetProperty("status").GetString());
        Assert.NotEqual(
            rec1Doc.RootElement.GetProperty("seatId").GetString(),
            rec2Doc.RootElement.GetProperty("seatId").GetString());

        using var statusDoc = JsonDocument.Parse(statusResultJson);
        Assert.True(statusDoc.RootElement.GetProperty("status").GetString() is "running" or "completed");

        using var waitDoc = JsonDocument.Parse(waitResultJson);
        Assert.Equal("completed", waitDoc.RootElement.GetProperty("status").GetString());
        var results = waitDoc.RootElement.GetProperty("results").EnumerateArray().ToList();
        Assert.Equal(2, results.Count);
        Assert.All(results, r => Assert.Equal("completed", r.GetProperty("status").GetString()));

        Assert.True(workerTimings.TryGetValue("A", out var timeA));
        Assert.True(workerTimings.TryGetValue("B", out var timeB));
        var maxStarted = timeA.Start > timeB.Start ? timeA.Start : timeB.Start;
        var minCompleted = timeA.End < timeB.End ? timeA.End : timeB.End;
        Assert.True(maxStarted < minCompleted, $"Expected parallel overlap: A=({timeA.Start:O}..{timeA.End:O}), B=({timeB.Start:O}..{timeB.End:O})");

        using var cancelDoc = JsonDocument.Parse(cancelResultJson);
        Assert.Equal("cancelled", cancelDoc.RootElement.GetProperty("status").GetString());

        using var cancelledStatusDoc = JsonDocument.Parse(cancelledStatusJson);
        Assert.Equal("cancelled", cancelledStatusDoc.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task FormationReviewBundle_ExcludesUnchangedPreExistingDirtyFiles_AndIncludesIfModifiedLater()
    {
        RunGit(_projectDir, "init");
        RunGit(_projectDir, "config", "user.email", "test@bdtool.local");
        RunGit(_projectDir, "config", "user.name", "BDTool Tester");

        var preDirtyFile = Path.Combine(_projectDir, "Assets", "PreExistingDirty.cs");
        var cleanFile = Path.Combine(_projectDir, "Assets", "Clean.cs");
        await File.WriteAllTextAsync(preDirtyFile, "public class PreExistingDirty { int v = 1; }\n");
        await File.WriteAllTextAsync(cleanFile, "public class Clean {}\n");
        RunGit(_projectDir, "add", ".");
        RunGit(_projectDir, "commit", "-m", "chore: initial");

        // Dirty repo BEFORE formation.create
        await File.WriteAllTextAsync(preDirtyFile, "public class PreExistingDirty { int v = 2; }\n");
        var preUntrackedFile = Path.Combine(_projectDir, "Assets", "PreExistingUntracked.txt");
        await File.WriteAllTextAsync(preUntrackedFile, "untracked before formation\n");

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            EditorProvider = "akio",
            DataRoot = _dataDir,
            CatalogPath = RepoPaths.CatalogFile
        });

        const string formationId = "fmt-baseline-scope";
        var createRes = Assert.IsType<OperationResult<FormationCreateData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = "formation.create",
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new
                {
                    formationId,
                    objective = "基线脏文件排除测试",
                    seats = new object[]
                    {
                        new { seatId = "exec-1", role = "Executor", displayName = "执行", access = "write", writePaths = new[] { "Assets" } },
                        new { seatId = "rev-1", role = "Reviewer", displayName = "审核", access = "read" }
                    },
                    tasks = new object[]
                    {
                        new
                        {
                            taskId = "task-1",
                            title = "新增脚本",
                            objective = "新增 TaskChange.cs",
                            instructions = "写入 Assets/TaskChange.cs",
                            acceptance = "done",
                            executorSeatId = "exec-1",
                            reviewerSeatId = "rev-1",
                            access = "write",
                            writePaths = new[] { "Assets" }
                        }
                    },
                    dryRun = false
                })
            }, NewActivity("base-create"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, createRes.Status);
        Assert.Contains("Assets/PreExistingDirty.cs", createRes.Data.Formation.BaselineDirtyPaths);
        Assert.Contains("Assets/PreExistingUntracked.txt", createRes.Data.Formation.BaselineDirtyPaths);

        // Modify only Assets/TaskChange.cs during the formation
        await File.WriteAllTextAsync(Path.Combine(_projectDir, "Assets", "TaskChange.cs"), "public class TaskChange {}\n");

        var bundle1 = Assert.IsType<OperationResult<FormationReviewBundleData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationReviewBundle,
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new { formationId })
            }, NewActivity("bundle-1"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, bundle1.Status);
        Assert.True(bundle1.Data.BaselineExcludedCount >= 2);
        Assert.Contains("Assets/PreExistingDirty.cs", bundle1.Data.BaselineExcludedFiles);
        Assert.Contains("Assets/PreExistingUntracked.txt", bundle1.Data.BaselineExcludedFiles);
        Assert.Contains("Assets/TaskChange.cs", bundle1.Data.ChangedFiles);
        Assert.DoesNotContain("Assets/PreExistingDirty.cs", bundle1.Data.ChangedFiles);
        Assert.DoesNotContain("Assets/PreExistingUntracked.txt", bundle1.Data.ChangedFiles);

        // Now modify PreExistingDirty.cs again during the formation -> hash changes -> MUST appear in ChangedFiles
        await File.WriteAllTextAsync(preDirtyFile, "public class PreExistingDirty { int v = 3; }\n");

        var bundle2 = Assert.IsType<OperationResult<FormationReviewBundleData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationReviewBundle,
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new { formationId })
            }, NewActivity("bundle-2"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, bundle2.Status);
        Assert.Contains("Assets/PreExistingDirty.cs", bundle2.Data.ChangedFiles);
        Assert.Contains("Assets/TaskChange.cs", bundle2.Data.ChangedFiles);
        Assert.DoesNotContain("Assets/PreExistingUntracked.txt", bundle2.Data.ChangedFiles);
    }

    [Fact]
    public async Task FormationCreate_IsAtomicOnInvalidTask_AndSupportsDependencyOrderedSharedWritePaths()
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            EditorProvider = "akio",
            DataRoot = _dataDir,
            CatalogPath = RepoPaths.CatalogFile
        });

        // 1. Invalid task writePath (.bdtool/evil.json) fails atomically with ZERO partial file left on disk
        const string badFmtId = "fmt-atomic-bad";
        var badRes = Assert.IsType<OperationResult<FormationCreateData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = "formation.create",
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new
                {
                    formationId = badFmtId,
                    objective = "原子性失败测试",
                    seats = new object[]
                    {
                        new { seatId = "exec-1", role = "Executor", displayName = "执行", access = "write", writePaths = new[] { "Assets/Scripts" } },
                        new { seatId = "rev-1", role = "Reviewer", displayName = "审核", access = "read" }
                    },
                    tasks = new object[]
                    {
                        new
                        {
                            taskId = "task-bad",
                            title = "非法路径任务",
                            objective = "bad",
                            instructions = "bad",
                            acceptance = "bad",
                            executorSeatId = "exec-1",
                            reviewerSeatId = "rev-1",
                            access = "write",
                            writePaths = new[] { ".bdtool/evil.json" }
                        }
                    },
                    dryRun = false
                })
            }, NewActivity("bad-create"), CancellationToken.None));
        Assert.Equal(OperationStatus.Failed, badRes.Status);
        Assert.False(File.Exists(Path.Combine(_projectDir, ".bdtool", "formations", badFmtId + ".json")));

        // 2. Two tasks sharing Assets/Shared/File.cs WITHOUT DependsOn are rejected atomically
        const string overlapFmtId = "fmt-overlap-no-dep";
        var overlapRes = Assert.IsType<OperationResult<FormationCreateData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = "formation.create",
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new
                {
                    formationId = overlapFmtId,
                    objective = "无依赖共享路径应被拒绝",
                    seats = new object[]
                    {
                        new { seatId = "exec-1", role = "Executor", displayName = "执行", access = "write", writePaths = new[] { "Assets/Shared/File.cs" } },
                        new { seatId = "rev-1", role = "Reviewer", displayName = "审核", access = "read" }
                    },
                    tasks = new object[]
                    {
                        new
                        {
                            taskId = "task-1",
                            title = "任务1",
                            objective = "step1",
                            instructions = "write shared",
                            acceptance = "ok",
                            executorSeatId = "exec-1",
                            reviewerSeatId = "rev-1",
                            access = "write",
                            writePaths = new[] { "Assets/Shared/File.cs" }
                        },
                        new
                        {
                            taskId = "task-2",
                            title = "任务2",
                            objective = "step2",
                            instructions = "write shared",
                            acceptance = "ok",
                            executorSeatId = "exec-1",
                            reviewerSeatId = "rev-1",
                            access = "write",
                            writePaths = new[] { "Assets/Shared/File.cs" }
                        }
                    },
                    dryRun = false
                })
            }, NewActivity("overlap-create"), CancellationToken.None));
        Assert.Equal(OperationStatus.Failed, overlapRes.Status);
        Assert.False(File.Exists(Path.Combine(_projectDir, ".bdtool", "formations", overlapFmtId + ".json")));

        // 3. Two tasks sharing Assets/Shared/File.cs WITH task-2 DependsOn ["task-1"] succeed and execute serially
        const string orderedFmtId = "fmt-ordered-shared";
        var orderedRes = Assert.IsType<OperationResult<FormationCreateData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = "formation.create",
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new
                {
                    formationId = orderedFmtId,
                    objective = "依赖串行共享文件",
                    seats = new object[]
                    {
                        new { seatId = "exec-1", role = "Executor", displayName = "执行", access = "write", writePaths = new[] { "Assets/Shared/File.cs" } },
                        new { seatId = "rev-1", role = "Reviewer", displayName = "审核", access = "read" }
                    },
                    tasks = new object[]
                    {
                        new
                        {
                            taskId = "task-1",
                            title = "阶段1",
                            objective = "创建 File.cs",
                            instructions = "写入基础代码",
                            acceptance = "ok",
                            executorSeatId = "exec-1",
                            reviewerSeatId = "rev-1",
                            access = "write",
                            writePaths = new[] { "Assets/Shared/File.cs" }
                        },
                        new
                        {
                            taskId = "task-2",
                            title = "阶段2",
                            objective = "扩展 File.cs",
                            instructions = "补充方法",
                            acceptance = "ok",
                            executorSeatId = "exec-1",
                            reviewerSeatId = "rev-1",
                            access = "write",
                            writePaths = new[] { "Assets/Shared/File.cs" },
                            dependsOn = new[] { "task-1" }
                        }
                    },
                    dryRun = false
                })
            }, NewActivity("ordered-create"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, orderedRes.Status);
        Assert.Equal(FormationTaskStates.Ready, orderedRes.Data.Formation.Tasks.Single(t => t.Id == "task-1").State);
        Assert.Equal(FormationTaskStates.Blocked, orderedRes.Data.Formation.Tasks.Single(t => t.Id == "task-2").State);

        // Drive task-1: claim -> write -> submit -> review(passed: true)
        var claim1 = await runtime.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.FormationTaskClaim,
            ProjectPath = _projectDir,
            InputJson = JsonSerializer.Serialize(new { formationId = orderedFmtId, taskId = "task-1", seatId = "exec-1", dryRun = false })
        }, NewActivity("ord-claim-1"), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, claim1.Status);

        await File.WriteAllTextAsync(Path.Combine(_projectDir, "Assets", "Shared", "File.cs"), "public class SharedFile { public int A = 1; }\n");

        var submit1 = await runtime.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.FormationTaskSubmit,
            ProjectPath = _projectDir,
            InputJson = JsonSerializer.Serialize(new
            {
                formationId = orderedFmtId,
                taskId = "task-1",
                seatId = "exec-1",
                summary = "阶段1完成",
                changedPaths = new[] { "Assets/Shared/File.cs" },
                dryRun = false
            })
        }, NewActivity("ord-sub-1"), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, submit1.Status);

        var review1 = Assert.IsType<OperationResult<FormationTaskOperationData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationTaskReview,
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new
                {
                    formationId = orderedFmtId,
                    taskId = "task-1",
                    reviewerSeatId = "rev-1",
                    passed = true,
                    comment = "阶段1通过",
                    requireVerifiedEvidence = false,
                    dryRun = false
                })
            }, NewActivity("ord-rev-1"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, review1.Status);
        Assert.Equal(FormationTaskStates.Passed, review1.Data.TaskState);

        // Verify task-2 unlocked to Ready and claimable with lease acquisition
        var afterUnlockFm = (await runtime.Formation.GetFormationAsync(orderedFmtId, false, CancellationToken.None)).Data;
        Assert.Equal(FormationTaskStates.Ready, afterUnlockFm.Tasks.Single(t => t.Id == "task-2").State);

        var claim2 = Assert.IsType<OperationResult<FormationTaskOperationData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationTaskClaim,
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new { formationId = orderedFmtId, taskId = "task-2", seatId = "exec-1", dryRun = false })
            }, NewActivity("ord-claim-2"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, claim2.Status);
        Assert.Equal(FormationTaskStates.ManualInProgress, claim2.Data.TaskState);
        Assert.Contains("Assets/Shared/File.cs", claim2.Data.AcquiredLeases);
    }

    private WorkbenchLoopbackGateway CreateTestGateway(
        BDToolRuntime runtime,
        FileModelProfileStore profileStore,
        AgentWorkbenchService agentWorkbench) =>
        new(
            profileStore,
            agentWorkbench,
            (projectPath, providerId) => new WorkbenchWorkspaceServices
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
                AgentWorkbench = agentWorkbench
            },
            new WorkbenchGatewayOptions
            {
                DataRoot = _dataDir,
                StorageRoot = _storageDir,
                StaticWebRoot = _webDir
            });

    private async Task<string> CreateWorkspaceAsync(HttpClient http)
    {
        var wsRes = await http.PostAsync("/api/v1/workspaces", JsonBody(new { rootPath = _projectDir, name = "Stage28Proj" }));
        Assert.Equal(HttpStatusCode.Created, wsRes.StatusCode);
        using var wsDoc = JsonDocument.Parse(await wsRes.Content.ReadAsStringAsync());
        return wsDoc.RootElement.GetProperty("id").GetString()!;
    }

    private static async Task<string> CreateGroupSeatAsync(HttpClient http, string wsId, string title, string modelKey)
    {
        var groupRes = await http.PostAsync("/api/v1/groups", JsonBody(new
        {
            workspaceId = wsId,
            title,
            provider = "dsh",
            instanceId = AgentWorkbenchService.DirectModelBackendId,
            model = modelKey
        }));
        Assert.Equal(HttpStatusCode.Created, groupRes.StatusCode);
        using var groupDoc = JsonDocument.Parse(await groupRes.Content.ReadAsStringAsync());
        return groupDoc.RootElement.GetProperty("seat").GetProperty("id").GetString()!;
    }

    private static async Task WaitForSeatTurnCompletionAsync(HttpClient http, string seatId)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var historyDoc = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/history"));
            var running = historyDoc.RootElement.GetProperty("seat").GetProperty("running").GetBoolean();
            var receipts = historyDoc.RootElement.GetProperty("receipts").EnumerateArray().ToList();
            if (!running && receipts.Any(r => r.GetProperty("state").GetString() is "completed" or "failed" or "cancelled"))
            {
                var lastReceipt = receipts.Last();
                Assert.Equal("completed", lastReceipt.GetProperty("state").GetString());
                return;
            }
            await Task.Delay(40);
        }

        throw new TimeoutException($"Timed out waiting for seat {seatId} turn completion.");
    }

    private static string ReadLastToolMessage(JsonElement root) =>
        root.GetProperty("messages").EnumerateArray()
            .Last(m => m.GetProperty("role").GetString() == "tool")
            .GetProperty("content").GetString()!;

    private static BDTool.Contracts.Gateway.ActivityContext NewActivity(string id) => new()
    {
        ActivityId = $"act-s286-{id}-{Guid.NewGuid():N}"[..24],
        TraceId = Guid.NewGuid().ToString("N"),
        Source = ActivitySources.Mcp,
        Actor = new ActivityActor { Type = ActorTypes.Ai, AgentId = "stage28-6-tests" }
    };

    private static void RunGit(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi)!;
        proc.WaitForExit();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {proc.StandardError.ReadToEnd()}");
        }
    }

    private static StringContent JsonBody(object payload) =>
        new(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

    private static HttpResponseMessage SseResponse(string sse) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        };

    private static HttpResponseMessage ToolCallSse(string callId, string toolName, string argumentsJson)
    {
        var chunk = new JsonObject
        {
            ["choices"] = new JsonArray
            {
                new JsonObject
                {
                    ["delta"] = new JsonObject
                    {
                        ["tool_calls"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["index"] = 0,
                                ["id"] = callId,
                                ["function"] = new JsonObject
                                {
                                    ["name"] = toolName,
                                    ["arguments"] = argumentsJson
                                }
                            }
                        }
                    }
                }
            }
        };

        return SseResponse($"data: {chunk.ToJsonString()}\n\ndata: [DONE]\n\n");
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
