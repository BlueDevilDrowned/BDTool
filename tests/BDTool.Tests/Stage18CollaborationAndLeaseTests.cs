using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Composition;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Workspace;
using BDTool.Orchestration;
using BDTool.Orchestration.Workbench;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class Stage18CollaborationAndLeaseTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _projectDir;
    private readonly string _storageDir;
    private readonly string _webDir;

    public Stage18CollaborationAndLeaseTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "bdtool-stage18-" + Guid.NewGuid().ToString("N")[..8]);
        _projectDir = Path.Combine(_tempRoot, "UnityStage18");
        _storageDir = Path.Combine(_tempRoot, "storage");
        _webDir = Path.Combine(_tempRoot, "web");

        Directory.CreateDirectory(Path.Combine(_projectDir, "Assets", "Scripts"));
        Directory.CreateDirectory(Path.Combine(_projectDir, "ProjectSettings"));
        Directory.CreateDirectory(_storageDir);
        Directory.CreateDirectory(_webDir);
        File.WriteAllText(Path.Combine(_projectDir, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.6.0f1\n");
        File.WriteAllText(Path.Combine(_projectDir, "Assets", "Scripts", "PlayerJump.cs"), "public class PlayerJump {}");
        File.WriteAllText(Path.Combine(_webDir, "index.html"), "<!doctype html><html><body>OK</body></html>");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public async Task WorkspaceLease_And_FormationCollaborationPipeline_WorkEndToEndThroughGateway()
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            CatalogPath = RepoPaths.CatalogFile
        });

        // 1. workspace.lease: acquire, detect overlap conflict from another holder, renew, check, release
        var acquireRes = Assert.IsType<OperationResult<WorkspaceLeaseData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.WorkspaceLease,
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new
                {
                    action = "acquire",
                    relativePath = "Assets/Scripts/PlayerJump.cs",
                    holderId = "executor-1",
                    worktreePath = ".worktrees/exec-1",
                    reason = "修复二段跳重力",
                    ttlSeconds = 300,
                    dryRun = false
                })
            }, NewActivity("lease-acq"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, acquireRes.Status);
        Assert.True(acquireRes.Data.Acquired);
        Assert.False(acquireRes.Data.ConflictDetected);

        var conflictRes = Assert.IsType<OperationResult<WorkspaceLeaseData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.WorkspaceLease,
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new
                {
                    action = "acquire",
                    relativePath = "Assets/Scripts",
                    holderId = "executor-2",
                    dryRun = false
                })
            }, NewActivity("lease-conflict"), CancellationToken.None));
        Assert.Equal(OperationStatus.Failed, conflictRes.Status);
        Assert.True(conflictRes.Data.ConflictDetected);

        // The first lease is an independent precondition check. Release it before
        // the formation workflow acquires its task-bound lease.
        var initialReleaseRes = Assert.IsType<OperationResult<WorkspaceLeaseData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.WorkspaceLease,
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new
                {
                    action = "release",
                    relativePath = "Assets/Scripts/PlayerJump.cs",
                    holderId = "executor-1",
                    dryRun = false
                })
            }, NewActivity("lease-release-before-formation"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, initialReleaseRes.Status);

        // 2. Create formation + seats + task, then drive claim -> submit -> review -> review-bundle via Stage 18 operations
        var formation = new FileFormationService(_projectDir);
        const string formationId = "fmt-stage18-e2e";
        await formation.CreateFormationAsync(new CreateFormationRequest
        {
            FormationId = formationId,
            Objective = "角色跳跃手感调优",
            RequestId = "req-create-1"
        }, CancellationToken.None);
        await formation.AddSeatAsync(new AddSeatRequest
        {
            FormationId = formationId,
            SeatId = "coord-1",
            Role = SeatRoles.Coordinator,
            DisplayName = "统筹席位",
            Access = WorkspaceAccesses.Read,
            RequestId = "req-seat-coord"
        }, CancellationToken.None);
        await formation.AddSeatAsync(new AddSeatRequest
        {
            FormationId = formationId,
            SeatId = "executor-1",
            Role = SeatRoles.Executor,
            DisplayName = "执行席位",
            Access = WorkspaceAccesses.Write,
            WritePaths = ["Assets/Scripts"],
            RequestId = "req-seat-exec"
        }, CancellationToken.None);
        await formation.AddSeatAsync(new AddSeatRequest
        {
            FormationId = formationId,
            SeatId = "reviewer-1",
            Role = SeatRoles.Reviewer,
            DisplayName = "审核席位",
            Access = WorkspaceAccesses.Read,
            RequestId = "req-seat-rev"
        }, CancellationToken.None);
        await formation.CreateTaskAsync(new CreateFormationTaskRequest
        {
            FormationId = formationId,
            TaskId = "task-jump",
            Title = "调整跳跃重力曲线",
            Objective = "优化手感",
            Instructions = "修改 PlayerJump.cs",
            Acceptance = "Console 零报错",
            ExecutorSeatId = "executor-1",
            ReviewerSeatId = "reviewer-1",
            Access = WorkspaceAccesses.Write,
            WritePaths = ["Assets/Scripts/PlayerJump.cs"],
            RequestId = "req-task-jump"
        }, CancellationToken.None);

        var claimRes = Assert.IsType<OperationResult<FormationTaskOperationData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationTaskClaim,
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new
                {
                    formationId,
                    taskId = "task-jump",
                    seatId = "executor-1",
                    dryRun = false
                })
            }, NewActivity("claim"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, claimRes.Status);
        Assert.Equal(FormationTaskStates.ManualInProgress, claimRes.Data.TaskState);
        Assert.Contains("Assets/Scripts/PlayerJump.cs", claimRes.Data.AcquiredLeases);

        var submitRes = Assert.IsType<OperationResult<FormationTaskOperationData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationTaskSubmit,
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new
                {
                    formationId,
                    taskId = "task-jump",
                    seatId = "executor-1",
                    summary = "已调整二段跳重力与地面吸附阈值",
                    changedPaths = new[] { "Assets/Scripts/PlayerJump.cs" },
                    dryRun = false
                })
            }, NewActivity("submit"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, submitRes.Status);
        Assert.Equal(FormationTaskStates.Submitted, submitRes.Data.TaskState);
        Assert.Contains("Assets/Scripts/PlayerJump.cs", submitRes.Data.ReleasedLeases);

        var reviewRes = Assert.IsType<OperationResult<FormationTaskOperationData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationTaskReview,
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new
                {
                    formationId,
                    taskId = "task-jump",
                    reviewerSeatId = "reviewer-1",
                    passed = true,
                    comment = "验收通过",
                    dryRun = false
                })
            }, NewActivity("review"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, reviewRes.Status);
        Assert.Equal(FormationTaskStates.Passed, reviewRes.Data.TaskState);

        var statusRes = Assert.IsType<OperationResult<FormationStatusOperationData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationStatus,
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new { formationId, includeTraces = true })
            }, NewActivity("status"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, statusRes.Status);
        Assert.Single(statusRes.Data.Formations);
        Assert.Empty(statusRes.Data.ActiveLeases);
        Assert.Contains(statusRes.Data.CollaborationTrace, e => e.Kind == "task.submitted" && e.ToSeatId == "reviewer-1");
        Assert.Contains(statusRes.Data.CollaborationTrace, e => e.Kind == "task.review-passed");

        var rawBundle = await runtime.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.FormationReviewBundle,
            ProjectPath = _projectDir,
            InputJson = JsonSerializer.Serialize(new { formationId, includeDiff = false, maxActivityCount = 10 })
        }, NewActivity("bundle"), CancellationToken.None);
        Assert.True(rawBundle.Status == OperationStatus.Completed, string.Join(" | ", rawBundle.Errors.Select(e => $"{e.Code}:{e.Message}:{string.Join(",", e.Details.Select(kv => kv.Key + "=" + kv.Value))}")));
        var bundleRes = Assert.IsType<OperationResult<FormationReviewBundleData>>(rawBundle);
        Assert.Equal(OperationStatus.Completed, bundleRes.Status);
        Assert.Contains("Assets/Scripts/PlayerJump.cs", bundleRes.Data.ChangedFiles);
        Assert.NotEmpty(bundleRes.Data.CollaborationTrace);
        Assert.NotEmpty(bundleRes.Data.ActivityIds);

        var releaseRes = Assert.IsType<OperationResult<WorkspaceLeaseData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.WorkspaceLease,
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new
                {
                    action = "release",
                    relativePath = "Assets/Scripts/PlayerJump.cs",
                    holderId = "executor-1",
                    dryRun = false
                })
            }, NewActivity("lease-rel"), CancellationToken.None));
        Assert.False(releaseRes.Data.Released);
    }

    [Fact]
    public async Task WorkbenchLoopbackGateway_ProjectsLiveFormationSubagents_AndPersistsWindowResolution()
    {
        var formation = new FileFormationService(_projectDir);
        const string formationId = "fmt-gw-18";
        await formation.CreateFormationAsync(new CreateFormationRequest
        {
            FormationId = formationId,
            Objective = "实时编队轨迹投影",
            RequestId = "req-gw-1"
        }, CancellationToken.None);
        await formation.AddSeatAsync(new AddSeatRequest
        {
            FormationId = formationId,
            SeatId = "coord-1",
            Role = SeatRoles.Coordinator,
            DisplayName = "统筹",
            Access = WorkspaceAccesses.Read,
            RequestId = "req-gw-2"
        }, CancellationToken.None);
        await formation.AddSeatAsync(new AddSeatRequest
        {
            FormationId = formationId,
            SeatId = "exec-1",
            Role = SeatRoles.Executor,
            DisplayName = "执行",
            Access = WorkspaceAccesses.Write,
            WritePaths = ["Assets/Scripts"],
            RequestId = "req-gw-3"
        }, CancellationToken.None);
        await formation.AddSeatAsync(new AddSeatRequest
        {
            FormationId = formationId,
            SeatId = "rev-1",
            Role = SeatRoles.Reviewer,
            DisplayName = "审核",
            Access = WorkspaceAccesses.Read,
            RequestId = "req-gw-4"
        }, CancellationToken.None);
        await formation.CreateTaskAsync(new CreateFormationTaskRequest
        {
            FormationId = formationId,
            TaskId = "task-1",
            Title = "实现移动输入",
            Objective = "支持新版输入",
            Instructions = "编辑 PlayerJump.cs",
            Acceptance = "编译通过",
            ExecutorSeatId = "exec-1",
            ReviewerSeatId = "rev-1",
            Access = WorkspaceAccesses.Write,
            WritePaths = ["Assets/Scripts/PlayerJump.cs"],
            RequestId = "req-gw-5"
        }, CancellationToken.None);

        var leaseSvc = new BDTool.Core.Workspace.FileWorkspaceLeaseService();
        await leaseSvc.ExecuteAsync(new WorkspaceLeaseRequest
        {
            ProjectPath = _projectDir,
            Action = "acquire",
            RelativePath = "Assets/Scripts/PlayerJump.cs",
            HolderId = "exec-1",
            DryRun = false
        }, CancellationToken.None);

        using (var gateway = BDToolComposition.CreateWorkbenchGateway(new WorkbenchGatewayOptions
        {
            InitialProjectPath = _projectDir,
            StorageRoot = _storageDir,
            StaticWebRoot = _webDir
        }))
        {
            await gateway.StartAsync();
            Assert.Equal(WorkbenchWorkspaceStore.DefaultWindowResolution, gateway.ReadDefaultResolution());

            using var http = new HttpClient { BaseAddress = gateway.BaseUri };
            http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

            var bootDoc = JsonDocument.Parse(await http.GetStringAsync("/api/v1/bootstrap"));
            var wsId = bootDoc.RootElement.GetProperty("workspaces")[0].GetProperty("id").GetString()!;

            // Create a formation workspace session via /api/v1/formations
            var createFormationRes = await http.PostAsync("/api/v1/formations",
                new StringContent(JsonSerializer.Serialize(new { workspaceId = wsId, theme = "测试编队" }), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Created, createFormationRes.StatusCode);
            using var createDoc = JsonDocument.Parse(await createFormationRes.Content.ReadAsStringAsync());
            var createdSeatId = createDoc.RootElement.GetProperty("seats")[0].GetProperty("id").GetString()!;

            // GET /api/v1/seats/{seatId}/subagents now projects live formation members, trace, leases, and reviewBundle
            var subagentsDoc = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/seats/{createdSeatId}/subagents"));
            Assert.True(subagentsDoc.RootElement.GetProperty("totalCount").GetInt32() >= 3);
            var firstCardId = subagentsDoc.RootElement.GetProperty("cards")[0].GetProperty("id").GetString()!;

            var ctxDoc = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/seats/{createdSeatId}/subagents/{Uri.EscapeDataString(firstCardId)}"));
            Assert.Equal(firstCardId, ctxDoc.RootElement.GetProperty("card").GetProperty("id").GetString());

            // Also verify /api/v1/formations/{formationId}/review-bundle returns bundle
            var bundleDoc = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/formations/{formationId}/review-bundle?workspaceId={wsId}"));
            Assert.Equal(formationId, bundleDoc.RootElement.GetProperty("formationId").GetString());
            Assert.Equal(1, bundleDoc.RootElement.GetProperty("activeLeases").GetArrayLength());
            Assert.True(bundleDoc.RootElement.GetProperty("collaborationTrace").GetArrayLength() >= 2);

            // Persist custom window resolution preset and reload store
            var prefRes = await http.PutAsync("/api/v1/preferences",
                new StringContent(JsonSerializer.Serialize(new { windowResolution = "1920x1080" }), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, prefRes.StatusCode);
            Assert.Equal("1920x1080", gateway.ReadDefaultResolution());
        }

        // Reloading from the same StorageRoot retains 1920x1080 default resolution
        using (var reopened = BDToolComposition.CreateWorkbenchGateway(new WorkbenchGatewayOptions
        {
            InitialProjectPath = _projectDir,
            StorageRoot = _storageDir,
            StaticWebRoot = _webDir
        }))
        {
            Assert.Equal("1920x1080", reopened.ReadDefaultResolution());
        }
    }

    [Fact]
    public void WindowResolution_NormalizesPresetsBoundsAndMaximized()
    {
        Assert.Equal("1440x900", WorkbenchWorkspaceStore.NormalizeWindowResolution(null));
        Assert.Equal("1440x900", WorkbenchWorkspaceStore.NormalizeWindowResolution("invalid"));
        Assert.Equal("1440x900", WorkbenchWorkspaceStore.NormalizeWindowResolution("300x200"));
        Assert.Equal("1920x1080", WorkbenchWorkspaceStore.NormalizeWindowResolution("1920X1080"));
        Assert.Equal("maximized", WorkbenchWorkspaceStore.NormalizeWindowResolution("MAXIMIZED"));

        Assert.True(WorkbenchWorkspaceStore.TryParseWindowResolution("1600x900", out var w, out var h, out var max));
        Assert.Equal(1600, w);
        Assert.Equal(900, h);
        Assert.False(max);

        Assert.True(WorkbenchWorkspaceStore.TryParseWindowResolution("maximized", out _, out _, out var maxFlag));
        Assert.True(maxFlag);
    }

    private static ActivityContext NewActivity(string suffix) => new()
    {
        ActivityId = $"act-s18-{suffix}-{Guid.NewGuid():N}"[..24],
        TraceId = Guid.NewGuid().ToString("N"),
        Source = ActivitySources.Mcp,
        Actor = new ActivityActor { Type = ActorTypes.Ai, AgentId = "stage18-test" }
    };
}
