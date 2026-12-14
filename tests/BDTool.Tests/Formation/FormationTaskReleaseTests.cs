using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Activity;
using BDTool.Application;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Workspace;
using BDTool.Core.Capabilities;
using BDTool.Core.Workspace;
using BDTool.Mcp;
using BDTool.Operations.Catalog;
using BDTool.Operations.Formation;
using BDTool.Operations.Handlers;
using BDTool.Orchestration;
using BDTool.Orchestration.Workbench;
using BDTool.Provider.Local;
using BDTool.Tests.Support;

namespace BDTool.Tests.Formation;

public sealed class FormationTaskReleaseTests : IDisposable
{
    private readonly FormationTestProject _project = new();

    public FormationTaskReleaseTests()
    {
        Directory.CreateDirectory(Path.Combine(_project.ProjectPath, "Assets", "Scripts"));
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Assets", "Scripts", "Hero.cs"),
            "public class Hero { public int Hp = 10; }\n");
    }

    public void Dispose() => _project.Dispose();

    [Fact]
    public async Task Claim_DryRunRelease_ExecuteRelease_RevertsToReady_ReleasesLease_ClearsSeat_ReenqueuesHandoff_AndAllowsReclaim()
    {
        var (gateway, formationService, leaseService) = await CreateTestHarnessAsync();
        const string formationId = "fmt-release-happy";
        const string taskId = "task-hero";
        const string seatId = "exec-1";

        await SeedFormationAsync(formationService, formationId, taskId, seatId);

        // 1. Claim task -> ManualInProgress + write lease + ActiveTaskId
        var claimRes = Assert.IsType<OperationResult<FormationTaskOperationData>>(
            await gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationTaskClaim,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new
                {
                    formationId,
                    taskId,
                    seatId,
                    agentId = "agent-manual-1",
                    sessionId = "ses-manual-1",
                    dryRun = false
                })
            }, NewActivity("release-claim-1"), CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, claimRes.Status);
        Assert.Equal(FormationTaskStates.ManualInProgress, claimRes.Data.TaskState);
        Assert.Contains("Assets/Scripts/Hero.cs", claimRes.Data.AcquiredLeases);

        var leasesAfterClaim = await leaseService.ExecuteAsync(new WorkspaceLeaseRequest
        {
            ProjectPath = _project.ProjectPath,
            Action = "list",
            DryRun = true
        }, CancellationToken.None);
        var activeLease = Assert.Single(leasesAfterClaim.Leases);
        Assert.Equal(seatId, activeLease.HolderId);
        Assert.Equal("Assets/Scripts/Hero.cs", activeLease.RelativePath);

        // 2. Dry-run release -> preview only, no state or lease mutation
        var dryRunRes = Assert.IsType<OperationResult<FormationTaskOperationData>>(
            await gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationTaskRelease,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new
                {
                    formationId,
                    taskId,
                    seatId,
                    reason = "preview handoff",
                    dryRun = true
                })
            }, NewActivity("release-dry-run"), CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, dryRunRes.Status);
        Assert.Equal("release", dryRunRes.Data.Action);
        Assert.True(dryRunRes.Data.DryRun);
        Assert.False(dryRunRes.Data.Executed);
        Assert.Equal(FormationTaskStates.ManualInProgress, dryRunRes.Data.TaskState);

        var afterDryRun = await formationService.GetFormationAsync(formationId, includeReceipts: false, CancellationToken.None);
        Assert.Equal(FormationTaskStates.ManualInProgress, afterDryRun.Data.Tasks[0].State);
        Assert.Equal(taskId, afterDryRun.Data.Seats.Single(s => s.Id == seatId).ActiveTaskId);
        var leasesAfterDryRun = await leaseService.ExecuteAsync(new WorkspaceLeaseRequest
        {
            ProjectPath = _project.ProjectPath,
            Action = "list",
            DryRun = true
        }, CancellationToken.None);
        Assert.Single(leasesAfterDryRun.Leases);

        // 3. Execute release -> reverts to Ready, cancels attempt, releases lease, clears seat, re-enqueues handoff
        var releaseRes = Assert.IsType<OperationResult<FormationTaskOperationData>>(
            await gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationTaskRelease,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new
                {
                    formationId,
                    taskId,
                    seatId,
                    reason = "handoff to subagent",
                    dryRun = false
                })
            }, NewActivity("release-exec"), CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, releaseRes.Status);
        Assert.Equal("release", releaseRes.Data.Action);
        Assert.False(releaseRes.Data.DryRun);
        Assert.True(releaseRes.Data.Executed);
        Assert.Equal(FormationTaskStates.Ready, releaseRes.Data.TaskState);
        Assert.Contains("Assets/Scripts/Hero.cs", releaseRes.Data.ReleasedLeases);

        var afterRelease = await formationService.GetFormationAsync(formationId, includeReceipts: false, CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, afterRelease.Status);
        var releasedTask = Assert.Single(afterRelease.Data.Tasks);
        Assert.Equal(FormationTaskStates.Ready, releasedTask.State);
        var cancelledAttempt = Assert.Single(releasedTask.Attempts);
        Assert.Equal(AttemptStates.Cancelled, cancelledAttempt.State);
        Assert.NotNull(cancelledAttempt.CompletedAt);
        Assert.Equal("TASK_RELEASED", cancelledAttempt.FailureCode);
        Assert.Equal("handoff to subagent", cancelledAttempt.CancellationEvidence);

        var releasedSeat = afterRelease.Data.Seats.Single(s => s.Id == seatId);
        Assert.Equal(string.Empty, releasedSeat.ActiveTaskId);
        Assert.Equal(string.Empty, releasedSeat.AgentId);
        Assert.Equal(string.Empty, releasedSeat.SessionId);

        var pendingExecute = Assert.Single(afterRelease.Data.Handoffs, h => !h.Consumed && h.TaskId == taskId);
        Assert.Equal("execute", pendingExecute.Kind);
        Assert.Equal(seatId, pendingExecute.TargetSeatId);

        var leasesAfterRelease = await leaseService.ExecuteAsync(new WorkspaceLeaseRequest
        {
            ProjectPath = _project.ProjectPath,
            Action = "list",
            DryRun = true
        }, CancellationToken.None);
        Assert.Empty(leasesAfterRelease.Leases);

        // 4. Subsequent claim succeeds cleanly
        var reclaimRes = Assert.IsType<OperationResult<FormationTaskOperationData>>(
            await gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationTaskClaim,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new
                {
                    formationId,
                    taskId,
                    seatId,
                    dryRun = false
                })
            }, NewActivity("release-reclaim"), CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, reclaimRes.Status);
        Assert.Equal(FormationTaskStates.ManualInProgress, reclaimRes.Data.TaskState);
        Assert.Contains("Assets/Scripts/Hero.cs", reclaimRes.Data.AcquiredLeases);

        var afterReclaim = await formationService.GetFormationAsync(formationId, includeReceipts: false, CancellationToken.None);
        Assert.Equal(2, afterReclaim.Data.Tasks[0].Attempts.Count);
        Assert.Equal(AttemptStates.ManualInProgress, afterReclaim.Data.Tasks[0].Attempts[^1].State);
    }

    [Fact]
    public async Task Release_NonManualInProgressOrWrongSeat_FailsWithPreconditionFailed()
    {
        var (gateway, formationService, _) = await CreateTestHarnessAsync();
        const string formationId = "fmt-release-conflict";
        const string taskId = "task-hero";
        const string seatId = "exec-1";

        await SeedFormationAsync(formationService, formationId, taskId, seatId);

        // 1. Releasing Ready task fails with PRECONDITION_FAILED (conflict)
        var readyRelease = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.FormationTaskRelease,
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new
            {
                formationId,
                taskId,
                seatId,
                dryRun = false
            })
        }, NewActivity("release-ready-fail"), CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, readyRelease.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, readyRelease.Errors[0].Code);

        // Direct service call on Ready task also fails with PRECONDITION_FAILED
        var directReadyRelease = await formationService.ReleaseTaskAsync(new ReleaseTaskRequest
        {
            FormationId = formationId,
            TaskId = taskId,
            SeatId = seatId,
            RequestId = "rel-direct-ready"
        }, CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, directReadyRelease.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, directReadyRelease.Errors[0].Code);

        // 2. Claim then try releasing with wrong seatId
        var claimRes = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.FormationTaskClaim,
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new { formationId, taskId, seatId, dryRun = false })
        }, NewActivity("release-wrong-seat-claim"), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, claimRes.Status);

        var wrongSeatRes = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.FormationTaskRelease,
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new
            {
                formationId,
                taskId,
                seatId = "rev-1",
                dryRun = false
            })
        }, NewActivity("release-wrong-seat"), CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, wrongSeatRes.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, wrongSeatRes.Errors[0].Code);

        // 3. Submit task -> releasing Submitted task fails with PRECONDITION_FAILED
        var submitRes = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.FormationTaskSubmit,
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new
            {
                formationId,
                taskId,
                seatId,
                summary = "completed hero",
                dryRun = false
            })
        }, NewActivity("release-submit"), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, submitRes.Status);

        var submittedRelease = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.FormationTaskRelease,
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new
            {
                formationId,
                taskId,
                seatId,
                dryRun = false
            })
        }, NewActivity("release-submitted-fail"), CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, submittedRelease.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, submittedRelease.Errors[0].Code);
    }

    [Fact]
    public async Task Release_AfterRejectedReview_ReenqueuesReworkHandoff()
    {
        var (gateway, formationService, _) = await CreateTestHarnessAsync();
        const string formationId = "fmt-release-rework";
        const string taskId = "task-hero";
        const string seatId = "exec-1";

        await SeedFormationAsync(formationService, formationId, taskId, seatId);

        Assert.Equal(OperationStatus.Completed, (await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.FormationTaskClaim,
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new { formationId, taskId, seatId, dryRun = false })
        }, NewActivity("rework-claim-1"), CancellationToken.None)).Status);

        Assert.Equal(OperationStatus.Completed, (await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.FormationTaskSubmit,
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new
            {
                formationId,
                taskId,
                seatId,
                summary = "first pass",
                dryRun = false
            })
        }, NewActivity("rework-submit-1"), CancellationToken.None)).Status);

        var reviewRes = Assert.IsType<OperationResult<FormationTaskOperationData>>(
            await gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationTaskReview,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new
                {
                    formationId,
                    taskId,
                    reviewerSeatId = "rev-1",
                    passed = false,
                    comment = "Fix edge case in Hero.Hp",
                    requireVerifiedEvidence = false,
                    dryRun = false
                })
            }, NewActivity("rework-review-1"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, reviewRes.Status);
        Assert.Equal(FormationTaskStates.NeedsRework, reviewRes.Data.TaskState);

        // Claim rework attempt, then release it
        Assert.Equal(OperationStatus.Completed, (await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.FormationTaskClaim,
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new { formationId, taskId, seatId, dryRun = false })
        }, NewActivity("rework-claim-2"), CancellationToken.None)).Status);

        var releaseRes = Assert.IsType<OperationResult<FormationTaskOperationData>>(
            await gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationTaskRelease,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new
                {
                    formationId,
                    taskId,
                    seatId,
                    reason = "re-dispatch rework",
                    dryRun = false
                })
            }, NewActivity("rework-release"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, releaseRes.Status);
        Assert.Equal(FormationTaskStates.Ready, releaseRes.Data.TaskState);

        var afterRelease = await formationService.GetFormationAsync(formationId, includeReceipts: false, CancellationToken.None);
        var reworkHandoff = Assert.Single(afterRelease.Data.Handoffs, h => !h.Consumed && h.TaskId == taskId);
        Assert.Equal("rework", reworkHandoff.Kind);
        Assert.Equal(reviewRes.Data.ReviewId, reworkHandoff.ReviewId);
        Assert.Equal("Fix edge case in Hero.Hp", reworkHandoff.ReworkInstruction);
    }

    [Fact]
    public async Task CatalogCapabilityAndBridge_IncludeFormationTaskRelease_AndCompileDiagnoseSchemaUsesString()
    {
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);

        var releaseOp = catalog.Find(CapabilityIds.FormationTaskRelease);
        Assert.NotNull(releaseOp);
        Assert.True(releaseOp!.Implemented);
        Assert.Equal("workspace-write", releaseOp.Effect);
        Assert.True(OperationProfilePolicy.MatchesProfile(releaseOp, "implementer"));
        Assert.False(OperationProfilePolicy.MatchesProfile(releaseOp, "reviewer"));

        var implementerTools = McpToolCatalog.CreateList(catalog, "implementer");
        var releaseMcpTool = Assert.Single(implementerTools.Tools, t => t.Name == CapabilityIds.FormationTaskRelease);
        Assert.True(releaseMcpTool.OutputSchema.HasValue);
        Assert.Equal(JsonValueKind.Object, releaseMcpTool.OutputSchema.Value.ValueKind);
        var reviewerTools = McpToolCatalog.CreateList(catalog, "reviewer");
        Assert.DoesNotContain(reviewerTools.Tools, t => t.Name == CapabilityIds.FormationTaskRelease);

        var compileDiagnose = catalog.Find("unity.compile.diagnose");
        Assert.NotNull(compileDiagnose);
        using var schemaDoc = JsonDocument.Parse(compileDiagnose!.ResultSchemaJson);
        var buildCommandRanType = schemaDoc.RootElement
            .GetProperty("properties")
            .GetProperty("data")
            .GetProperty("properties")
            .GetProperty("buildCommandRan")
            .GetProperty("type")
            .GetString();
        Assert.Equal("string", buildCommandRanType);

        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);
        var workspaceDescriptor = await workspace.DescribeAsync(CancellationToken.None);
        var capabilityRegistry = CapabilityRegistryFactory.Create([workspaceDescriptor]);
        Assert.Contains(capabilityRegistry.List(new CapabilityQuery()), c => c.Id == CapabilityIds.FormationTaskRelease);

        var (gateway, _, _) = await CreateTestHarnessAsync();
        var bridge = new GatewayToolBridge(catalog, gateway);
        var unityTools = bridge.GetToolDefinitions(new ToolBridgeContext(
            IsGeneralWorkspace: false,
            IsUnityProject: true,
            UnityPluginEnabled: true,
            FormationPluginEnabled: true,
            ToolExposeMode: "adaptive"));
        Assert.InRange(unityTools.Count, 18, 35);
        Assert.Contains(unityTools, t => t.OperationId == CapabilityIds.FormationTaskRelease);
    }

    private async Task<(ApplicationGateway Gateway, FileFormationService FormationService, FileWorkspaceLeaseService LeaseService)> CreateTestHarnessAsync()
    {
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var activityStore = new FileActivityStore(_project.ProjectPath);
        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);
        var artifactStore = new FileArtifactStore(_project.ProjectPath);
        var leaseService = new FileWorkspaceLeaseService();
        var formationFactory = new FileFormationServiceFactory();
        var formationService = new FileFormationService(_project.ProjectPath);

        var handlers = new OperationHandlerRegistry()
            .Register(new FormationTaskClaimHandler(formationFactory, leaseService))
            .Register(new FormationTaskReleaseHandler(formationFactory, leaseService))
            .Register(new FormationTaskSubmitHandler(formationFactory, leaseService))
            .Register(new FormationTaskReviewHandler(formationFactory));

        var providers = new[] { await workspace.DescribeAsync(CancellationToken.None) };
        var capabilities = new CatalogCapabilityInspector(catalog, handlers, providers);
        var contextFactory = new OperationContextFactory(workspace, artifactStore, capabilities, editor: null);

        var gateway = new ApplicationGateway(
            catalog,
            handlers,
            capabilities,
            contextFactory,
            activityStore,
            projectPath: _project.ProjectPath,
            appVersion: "test",
            providers: providers,
            artifacts: artifactStore,
            executionProviderId: "local");

        return (gateway, formationService, leaseService);
    }

    private static async Task SeedFormationAsync(
        FileFormationService service,
        string formationId,
        string taskId,
        string seatId)
    {
        var create = await service.CreateFormationAsync(new CreateFormationRequest
        {
            FormationId = formationId,
            Objective = "Test task release lifecycle",
            RequestId = "req-create-" + formationId,
            InitialSeats =
            [
                new AddSeatRequest
                {
                    FormationId = formationId,
                    SeatId = seatId,
                    Role = SeatRoles.Executor,
                    DisplayName = "Executor 1",
                    DispatchMode = DispatchModes.Manual,
                    Access = WorkspaceAccesses.Write,
                    WritePaths = ["Assets/Scripts/Hero.cs"]
                },
                new AddSeatRequest
                {
                    FormationId = formationId,
                    SeatId = "rev-1",
                    Role = SeatRoles.Reviewer,
                    DisplayName = "Reviewer 1",
                    DispatchMode = DispatchModes.Manual,
                    Access = WorkspaceAccesses.Read
                }
            ],
            InitialTasks =
            [
                new CreateFormationTaskRequest
                {
                    FormationId = formationId,
                    TaskId = taskId,
                    Title = "Modify Hero",
                    Objective = "Update Hero HP",
                    Instructions = "Change Hero.Hp safely",
                    Acceptance = "Hero compiles cleanly",
                    ExecutorSeatId = seatId,
                    ReviewerSeatId = "rev-1",
                    Access = WorkspaceAccesses.Write,
                    WritePaths = ["Assets/Scripts/Hero.cs"]
                }
            ]
        }, CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, create.Status);
    }

    private static ActivityContext NewActivity(string id) => new()
    {
        ActivityId = id,
        TraceId = id,
        Source = ActivitySources.Cli,
        Actor = new ActivityActor { Type = ActorTypes.Human, AgentId = "tester" }
    };
}
