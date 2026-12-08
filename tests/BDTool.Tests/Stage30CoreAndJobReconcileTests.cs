using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Activity;
using BDTool.Contracts;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Jobs;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Workspace;
using BDTool.Core.Unity;
using BDTool.Operations.Jobs;
using BDTool.Provider.Local;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class Stage30CoreAndJobReconcileTests : IDisposable
{
    private readonly TemporaryProjectDirectory _project = new();

    public void Dispose() => _project.Dispose();

    [Theory]
    [InlineData("Enter Safe Mode", "SafeMode")]
    [InlineData("Unity Safe Mode - MyProject", "SafeMode")]
    [InlineData("API Update Required", "ApiUpdate")]
    [InlineData("Save Scene", "SavePrompt")]
    [InlineData("Hold On...", "HoldOn")]
    [InlineData("Import Unity Package", "ImportDialog")]
    [InlineData("Unity Editor Error", "ErrorDialog")]
    public void ClassifyBlockingEditorWindow_DetectsKnownBlockingDialogKeywords(
        string windowTitle,
        string expectedKind)
    {
        var info = UnityEnvironmentService.ClassifyBlockingEditorWindow(
            processId: 4242,
            windowTitle: windowTitle,
            isResponding: true);

        Assert.NotNull(info);
        Assert.Equal(4242, info!.ProcessId);
        Assert.Equal(windowTitle, info.WindowTitle);
        Assert.Equal(expectedKind, info.Kind);
        Assert.True(info.IsResponding);
        Assert.False(string.IsNullOrWhiteSpace(info.Hint));
    }

    [Theory]
    [InlineData("MyProject - SampleScene - PC, Mac & Linux Standalone - Unity 6000.0.23f1", false, "Unresponsive")]
    [InlineData("", false, "Unresponsive")]
    public void ClassifyBlockingEditorWindow_DetectsUnresponsiveWindow(
        string windowTitle,
        bool isResponding,
        string expectedKind)
    {
        var info = UnityEnvironmentService.ClassifyBlockingEditorWindow(
            processId: 5150,
            windowTitle: windowTitle,
            isResponding: isResponding);

        Assert.NotNull(info);
        Assert.Equal(5150, info!.ProcessId);
        Assert.Equal(expectedKind, info.Kind);
        Assert.False(info.IsResponding);
        Assert.False(string.IsNullOrWhiteSpace(info.Hint));
    }

    [Theory]
    [InlineData("MyProject - SampleScene - PC, Mac & Linux Standalone - Unity 6000.0.23f1")]
    [InlineData("")]
    [InlineData(null)]
    public void ClassifyBlockingEditorWindow_ReturnsNullForNormalRespondingWindow(string? windowTitle)
    {
        var info = UnityEnvironmentService.ClassifyBlockingEditorWindow(
            processId: 1001,
            windowTitle: windowTitle,
            isResponding: true);

        Assert.Null(info);
    }

    [Fact]
    public void DetectBlockingEditorDialogs_SafelyHandlesInvalidOrNonUnityProcessIds()
    {
        Assert.Empty(UnityEnvironmentService.DetectBlockingEditorDialogs(-1));
        Assert.Empty(UnityEnvironmentService.DetectBlockingEditorDialogs(int.MaxValue));

        var selfDialogs = UnityEnvironmentService.DetectBlockingEditorDialogs(Environment.ProcessId);
        Assert.NotNull(selfDialogs);
    }

    [Fact]
    public async Task FileJobStore_ReconcileStaleJobsAsync_ConvergesDeadAndEpochMismatchedJobsWhileKeepingLiveJobs()
    {
        var store = new FileJobStore(_project.ProjectPath);
        Assert.IsAssignableFrom<IJobReconciler>(store);

        using var self = Process.GetCurrentProcess();
        var currentStartUtc = self.StartTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        var staleStartUtc = DateTimeOffset.UtcNow.AddDays(-3).ToString("O", CultureInfo.InvariantCulture);
        var now = DateTimeOffset.UtcNow;

        await store.UpsertAsync(new JobRecord
        {
            JobId = "job-dead-pid",
            OperationId = CapabilityIds.UnityTestsRun,
            ProjectPath = _project.ProjectPath,
            Status = OperationStatus.Running,
            CanCancel = true,
            HostProcessId = int.MaxValue,
            HostProcessStartTimeUtc = null,
            CreatedAtUtc = now.AddMinutes(-1),
            UpdatedAtUtc = now.AddMinutes(-1),
            Revision = 1
        }, CancellationToken.None);

        await store.UpsertAsync(new JobRecord
        {
            JobId = "job-epoch-mismatch",
            OperationId = CapabilityIds.UnityBuildValidate,
            ProjectPath = _project.ProjectPath,
            Status = OperationStatus.Queued,
            CanCancel = true,
            HostProcessId = self.Id,
            HostProcessStartTimeUtc = staleStartUtc,
            CreatedAtUtc = now.AddMinutes(-1),
            UpdatedAtUtc = now.AddMinutes(-1),
            Revision = 3
        }, CancellationToken.None);

        await store.UpsertAsync(new JobRecord
        {
            JobId = "job-live-current",
            OperationId = CapabilityIds.UnityTestsRun,
            ProjectPath = _project.ProjectPath,
            Status = OperationStatus.Running,
            CanCancel = true,
            HostProcessId = self.Id,
            HostProcessStartTimeUtc = currentStartUtc,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            Revision = 1
        }, CancellationToken.None);

        await store.UpsertAsync(new JobRecord
        {
            JobId = "job-already-completed",
            OperationId = CapabilityIds.UnityScreenshotCapture,
            ProjectPath = _project.ProjectPath,
            Status = OperationStatus.Completed,
            CanCancel = false,
            HostProcessId = int.MaxValue,
            CreatedAtUtc = now.AddMinutes(-5),
            UpdatedAtUtc = now.AddMinutes(-5),
            Revision = 2
        }, CancellationToken.None);

        var reconciledCount = await store.ReconcileStaleJobsAsync(CancellationToken.None);
        Assert.Equal(2, reconciledCount);

        var deadJob = await store.TryGetAsync("job-dead-pid", CancellationToken.None);
        Assert.NotNull(deadJob);
        Assert.Equal(OperationStatus.Uncertain, deadJob!.Status);
        Assert.Equal("DELIVERY_UNKNOWN", deadJob.ErrorCode);
        Assert.True(deadJob.Reconciled);
        Assert.False(deadJob.CanCancel);
        Assert.Equal(2, deadJob.Revision);
        Assert.False(string.IsNullOrWhiteSpace(deadJob.ReconcileNote));

        var epochJob = await store.TryGetAsync("job-epoch-mismatch", CancellationToken.None);
        Assert.NotNull(epochJob);
        Assert.Equal(OperationStatus.Uncertain, epochJob!.Status);
        Assert.Equal("DELIVERY_UNKNOWN", epochJob.ErrorCode);
        Assert.True(epochJob.Reconciled);
        Assert.False(epochJob.CanCancel);
        Assert.Equal(4, epochJob.Revision);
        Assert.False(string.IsNullOrWhiteSpace(epochJob.ReconcileNote));

        var liveJob = await store.TryGetAsync("job-live-current", CancellationToken.None);
        Assert.NotNull(liveJob);
        Assert.Equal(OperationStatus.Running, liveJob!.Status);
        Assert.False(liveJob.Reconciled);
        Assert.Equal(1, liveJob.Revision);

        var completedJob = await store.TryGetAsync("job-already-completed", CancellationToken.None);
        Assert.NotNull(completedJob);
        Assert.Equal(OperationStatus.Completed, completedJob!.Status);
        Assert.False(completedJob.Reconciled);
        Assert.Equal(2, completedJob.Revision);

        // Second pass must be idempotent.
        var secondPass = await store.ReconcileStaleJobsAsync(CancellationToken.None);
        Assert.Equal(0, secondPass);
    }

    [Fact]
    public async Task FileJobStore_ReconcileStaleJobsAsync_UsesFallbackAgeWhenHostProcessIdIsNull()
    {
        var store = new FileJobStore(_project.ProjectPath);
        var now = DateTimeOffset.UtcNow;

        await store.UpsertAsync(new JobRecord
        {
            JobId = "job-hostless-old",
            OperationId = CapabilityIds.UnityTestsRun,
            ProjectPath = _project.ProjectPath,
            Status = OperationStatus.Running,
            CanCancel = true,
            HostProcessId = null,
            CreatedAtUtc = now.AddMinutes(-20),
            UpdatedAtUtc = now.AddMinutes(-15),
            Revision = 1
        }, CancellationToken.None);

        await store.UpsertAsync(new JobRecord
        {
            JobId = "job-hostless-fresh",
            OperationId = CapabilityIds.UnityTestsRun,
            ProjectPath = _project.ProjectPath,
            Status = OperationStatus.Queued,
            CanCancel = true,
            HostProcessId = null,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            Revision = 1
        }, CancellationToken.None);

        var count = await store.ReconcileStaleJobsAsync(TimeSpan.FromMinutes(10), CancellationToken.None);
        Assert.Equal(1, count);

        var oldJob = await store.TryGetAsync("job-hostless-old", CancellationToken.None);
        Assert.NotNull(oldJob);
        Assert.Equal(OperationStatus.Uncertain, oldJob!.Status);
        Assert.Equal("DELIVERY_UNKNOWN", oldJob.ErrorCode);
        Assert.True(oldJob.Reconciled);
        Assert.Equal(2, oldJob.Revision);

        var freshJob = await store.TryGetAsync("job-hostless-fresh", CancellationToken.None);
        Assert.NotNull(freshJob);
        Assert.Equal(OperationStatus.Queued, freshJob!.Status);
        Assert.False(freshJob.Reconciled);
        Assert.Equal(1, freshJob.Revision);
    }

    [Fact]
    public async Task JobListAndJobStatusHandlers_AutomaticallyReconcileStaleJobs()
    {
        var store = new FileJobStore(_project.ProjectPath);
        using var self = Process.GetCurrentProcess();
        var currentStartUtc = self.StartTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        var now = DateTimeOffset.UtcNow;

        await store.UpsertAsync(new JobRecord
        {
            JobId = "job-crashed-status",
            OperationId = CapabilityIds.UnityTestsRun,
            ProjectPath = _project.ProjectPath,
            Status = OperationStatus.Running,
            CanCancel = true,
            HostProcessId = self.Id,
            HostProcessStartTimeUtc = DateTimeOffset.UtcNow.AddDays(-2).ToString("O", CultureInfo.InvariantCulture),
            CreatedAtUtc = now.AddMinutes(-1),
            UpdatedAtUtc = now.AddMinutes(-1),
            Revision = 1
        }, CancellationToken.None);

        await store.UpsertAsync(new JobRecord
        {
            JobId = "job-live-handler",
            OperationId = CapabilityIds.UnityTestsRun,
            ProjectPath = _project.ProjectPath,
            Status = OperationStatus.Running,
            CanCancel = true,
            HostProcessId = self.Id,
            HostProcessStartTimeUtc = currentStartUtc,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            Revision = 1
        }, CancellationToken.None);

        var context = new TestOperationContext(new LocalWorkspaceKernel(_project.ProjectPath));
        var statusHandler = new JobStatusHandler(store);
        var statusResult = Assert.IsType<OperationResult<JobStatusData>>(
            await statusHandler.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = JobStatusHandler.StableOperationId,
                    ProjectPath = _project.ProjectPath,
                    InputJson = """{"jobId":"job-crashed-status"}"""
                },
                context,
                CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, statusResult.Status);
        Assert.True(statusResult.Data.IsTerminal);
        Assert.Equal(OperationStatus.Uncertain, statusResult.Data.Job.Status);
        Assert.Equal("DELIVERY_UNKNOWN", statusResult.Data.Job.ErrorCode);
        Assert.True(statusResult.Data.Job.Reconciled);
        Assert.Equal(2, statusResult.Data.Revision);

        await store.UpsertAsync(new JobRecord
        {
            JobId = "job-crashed-list",
            OperationId = CapabilityIds.UnityBuildValidate,
            ProjectPath = _project.ProjectPath,
            Status = OperationStatus.Queued,
            CanCancel = true,
            HostProcessId = int.MaxValue,
            CreatedAtUtc = now.AddSeconds(-30),
            UpdatedAtUtc = now.AddSeconds(-30),
            Revision = 1
        }, CancellationToken.None);

        var listHandler = new JobListHandler(store);
        var listResult = Assert.IsType<OperationResult<JobListData>>(
            await listHandler.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = JobListHandler.StableOperationId,
                    ProjectPath = _project.ProjectPath,
                    InputJson = "{}"
                },
                context,
                CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, listResult.Status);
        var byId = listResult.Data.Jobs.ToDictionary(j => j.JobId, StringComparer.Ordinal);
        Assert.Equal(OperationStatus.Uncertain, byId["job-crashed-list"].Status);
        Assert.Equal("DELIVERY_UNKNOWN", byId["job-crashed-list"].ErrorCode);
        Assert.True(byId["job-crashed-list"].Reconciled);
        Assert.Equal(OperationStatus.Running, byId["job-live-handler"].Status);
        Assert.False(byId["job-live-handler"].Reconciled);
    }

    private sealed class TestOperationContext(IWorkspaceKernel workspace) : IOperationContext
    {
        public IWorkspaceKernel Workspace { get; } = workspace;
        public IEditorKernel Editor { get; } = new NoopEditorKernel();
        public IArtifactStore Artifacts => throw new NotSupportedException();
        public ICapabilityInspector Capabilities { get; } = new StubCapabilities();
    }

    private sealed class StubCapabilities : ICapabilityInspector
    {
        public Task<CapabilitySnapshot> GetAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new CapabilitySnapshot());
    }

    private sealed class NoopEditorKernel : IEditorKernel
    {
        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<EditorStatus> GetStatusAsync(EditorStatusRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<OperationHandle> SubmitAsync(EditorOperationRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<EditorOperationResult> GetResultAsync(OperationHandle handle, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task CancelAsync(OperationHandle handle, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
