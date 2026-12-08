using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Activity;
using BDTool.Application;
using BDTool.Application.Diagnostics;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Jobs;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Core.Unity;
using BDTool.Operations.Catalog;
using BDTool.Operations.Diagnostics;
using BDTool.Operations.Handlers;
using BDTool.Operations.Unity;
using BDTool.Provider.Local;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class Stage31ApplicationAndDoctorTests : IDisposable
{
    private readonly TemporaryProjectDirectory _project = new();

    private static readonly byte[] ValidPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    public void Dispose() => _project.Dispose();

    [Fact]
    public async Task ApplicationGateway_UnityTestsRun_RecordsHostProcessIdAndEpoch_AndReconcilesEpochMismatch()
    {
        var jobStore = new FileJobStore(_project.ProjectPath);
        var editor = new StubEditorKernel(req =>
        {
            if (req.OperationId == CapabilityIds.UnityTestsRun)
            {
                return new EditorOperationResult
                {
                    Status = OperationStatus.Completed,
                    OutputJson = JsonSerializer.Serialize(new UnityTestsRunData
                    {
                        Mode = "editmode",
                        RunState = "running",
                        IsTerminal = false,
                        WaitForCompletion = false,
                        Message = "Tests started"
                    }, JsonSerializerOptions.Web)
                };
            }

            return new EditorOperationResult { Status = OperationStatus.Completed, OutputJson = "{}" };
        });

        var gateway = await CreateGatewayAsync(
            jobStore,
            editor,
            new OperationHandlerRegistry().Register(new UnityTestsRunHandler(jobStore)));

        var runResult = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityTestsRun,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"mode":"editmode","waitForCompletion":false}"""
            },
            new ActivityContext
            {
                ActivityId = "act-s31-test-1",
                TraceId = "trace-s31-1",
                Source = ActivitySources.Cli
            },
            CancellationToken.None);

        var typedRun = Assert.IsType<OperationResult<UnityTestsRunData>>(runResult);
        Assert.Equal(OperationStatus.Running, typedRun.Status);
        Assert.False(string.IsNullOrWhiteSpace(typedRun.Data.JobId));

        var liveRecord = await jobStore.TryGetAsync(typedRun.Data.JobId, CancellationToken.None);
        Assert.NotNull(liveRecord);
        Assert.Equal(OperationStatus.Running, liveRecord!.Status);
        Assert.Equal(Environment.ProcessId, liveRecord.HostProcessId);
        Assert.False(string.IsNullOrWhiteSpace(liveRecord.HostProcessStartTimeUtc));
        Assert.True(DateTimeOffset.TryParse(
            liveRecord.HostProcessStartTimeUtc,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out _));
        Assert.True(UnityEnvironmentService.VerifyProcessEpoch(
            Environment.ProcessId,
            liveRecord.HostProcessStartTimeUtc));

        // Live process + matching epoch must remain untouched by reconciliation.
        var firstPass = await jobStore.ReconcileStaleJobsAsync(CancellationToken.None);
        Assert.Equal(0, firstPass);

        var stillLive = await jobStore.TryGetAsync(typedRun.Data.JobId, CancellationToken.None);
        Assert.NotNull(stillLive);
        Assert.Equal(OperationStatus.Running, stillLive!.Status);
        Assert.False(stillLive.Reconciled);
        Assert.Equal(Environment.ProcessId, stillLive.HostProcessId);

        // Add an epoch-mismatched job sharing the same PID; reconciler must converge only that one.
        await jobStore.UpsertAsync(new JobRecord
        {
            JobId = "job-s31-epoch-mismatch",
            OperationId = CapabilityIds.UnityTestsRun,
            ProjectPath = _project.ProjectPath,
            Status = OperationStatus.Running,
            CanCancel = true,
            HostProcessId = Environment.ProcessId,
            HostProcessStartTimeUtc = DateTimeOffset.UtcNow.AddDays(-2).ToString("O", CultureInfo.InvariantCulture),
            CreatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1),
            UpdatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1),
            Revision = 1
        }, CancellationToken.None);

        var secondPass = await jobStore.ReconcileStaleJobsAsync(CancellationToken.None);
        Assert.Equal(1, secondPass);

        var reconciledMismatch = await jobStore.TryGetAsync("job-s31-epoch-mismatch", CancellationToken.None);
        Assert.NotNull(reconciledMismatch);
        Assert.Equal(OperationStatus.Uncertain, reconciledMismatch!.Status);
        Assert.Equal("DELIVERY_UNKNOWN", reconciledMismatch.ErrorCode);
        Assert.True(reconciledMismatch.Reconciled);
        Assert.False(reconciledMismatch.CanCancel);

        var preservedLive = await jobStore.TryGetAsync(typedRun.Data.JobId, CancellationToken.None);
        Assert.NotNull(preservedLive);
        Assert.Equal(OperationStatus.Running, preservedLive!.Status);
        Assert.False(preservedLive.Reconciled);
    }

    [Fact]
    public async Task ApplicationGateway_ScreenshotCapture_RecordsHostProcessIdOnNewJobRecord()
    {
        var jobStore = new FileJobStore(_project.ProjectPath);
        var editor = new StubEditorKernel(req =>
        {
            if (req.OperationId == CapabilityIds.UnityScreenshotCapture)
            {
                return new EditorOperationResult
                {
                    Status = OperationStatus.Completed,
                    OutputJson = JsonSerializer.Serialize(new UnityScreenshotCapturePayload
                    {
                        View = "game",
                        Source = "camera",
                        Width = 1,
                        Height = 1,
                        Encoding = "png",
                        Base64Png = Convert.ToBase64String(ValidPngBytes)
                    }, JsonSerializerOptions.Web)
                };
            }

            return new EditorOperationResult { Status = OperationStatus.Completed, OutputJson = "{}" };
        });

        var gateway = await CreateGatewayAsync(
            jobStore,
            editor,
            new OperationHandlerRegistry().Register(new UnityScreenshotCaptureHandler()));

        var shotResult = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityScreenshotCapture,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"view":"game","source":"camera"}"""
            },
            new ActivityContext
            {
                ActivityId = "act-s31-shot-1",
                TraceId = "trace-s31-2",
                Source = ActivitySources.Cli
            },
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, shotResult.Status);

        var persisted = await jobStore.TryGetAsync("job-act-s31-shot-1", CancellationToken.None);
        Assert.NotNull(persisted);
        Assert.Equal(Environment.ProcessId, persisted!.HostProcessId);
        Assert.True(UnityEnvironmentService.VerifyProcessEpoch(
            Environment.ProcessId,
            persisted.HostProcessStartTimeUtc));
    }

    [Fact]
    public async Task DoctorHandler_WithBlockingDialogs_EmitsWarnCheckAndNextAction()
    {
        var snapshot = CreateReadySnapshot();
        snapshot.BlockingDialogs.Add(new DoctorBlockingDialogSnapshot(
            ProcessId: 4242,
            WindowTitle: "Enter Safe Mode",
            Kind: "SafeMode",
            IsResponding: true,
            Hint: "Unity Editor 检测到编译错误并停留在 Enter Safe Mode 对话框。"));

        var handler = new DoctorHandler(
            new FakeProbe(snapshot),
            CatalogWithDoctor(),
            "1.4.1",
            @"C:\project",
            new[] { ValidWorkspaceProvider() },
            new FakeEditor(new EditorStatus
            {
                State = "ready",
                ProjectPath = @"C:\project",
                UnityVersion = "6000.0.0f1"
            }));

        var result = await handler.ExecuteAsync(
            new OperationRequest
            {
                OperationId = DoctorHandler.StableOperationId,
                ProjectPath = @"C:\project"
            },
            StubContext.Instance,
            CancellationToken.None);

        var typed = Assert.IsType<OperationResult<DoctorReport>>(result);
        Assert.Equal(OperationStatus.Completed, typed.Status);
        Assert.Equal(DoctorStates.Degraded, typed.Data.State);
        Assert.Empty(typed.Errors);

        var dialogCheck = Assert.Single(typed.Data.Checks, c => c.Id == "unity.dialogs");
        Assert.Equal(DoctorCheckStatuses.Warn, dialogCheck.Status);
        Assert.Equal("Unity 阻塞弹窗探测", dialogCheck.Title);
        Assert.Contains("4242", dialogCheck.Detail, StringComparison.Ordinal);
        Assert.Contains("SafeMode", dialogCheck.Detail, StringComparison.Ordinal);
        Assert.Contains("Enter Safe Mode", dialogCheck.Detail, StringComparison.Ordinal);
        Assert.Contains("Enter Safe Mode 对话框", dialogCheck.Detail, StringComparison.Ordinal);

        Assert.NotNull(typed.Next);
        Assert.Equal("unity.editor.discover", typed.Next!.Command);
        Assert.Contains("4242", typed.Next.Description, StringComparison.Ordinal);
        Assert.Contains("SafeMode", typed.Next.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DoctorHandler_WithoutBlockingDialogs_KeepsReadyWithoutUnityDialogsNoise()
    {
        var snapshot = CreateReadySnapshot();
        Assert.Empty(snapshot.BlockingDialogs);

        var handler = new DoctorHandler(
            new FakeProbe(snapshot),
            CatalogWithDoctor(),
            "1.4.1",
            @"C:\project",
            new[] { ValidWorkspaceProvider() },
            new FakeEditor(new EditorStatus
            {
                State = "ready",
                ProjectPath = @"C:\project",
                UnityVersion = "6000.0.0f1"
            }));

        var result = await handler.ExecuteAsync(
            new OperationRequest
            {
                OperationId = DoctorHandler.StableOperationId,
                ProjectPath = @"C:\project"
            },
            StubContext.Instance,
            CancellationToken.None);

        var typed = Assert.IsType<OperationResult<DoctorReport>>(result);
        Assert.Equal(OperationStatus.Completed, typed.Status);
        Assert.Equal(DoctorStates.Ready, typed.Data.State);
        Assert.DoesNotContain(typed.Data.Checks, c => c.Id == "unity.dialogs");
        Assert.Null(typed.Next);
    }

    [Fact]
    public async Task FileSystemDoctorEnvironmentProbe_UnityProjectDirectory_SafelyPopulatesBlockingDialogs()
    {
        Directory.CreateDirectory(Path.Combine(_project.ProjectPath, "Assets"));
        Directory.CreateDirectory(Path.Combine(_project.ProjectPath, "ProjectSettings"));

        var probe = new FileSystemDoctorEnvironmentProbe();
        var snapshot = await probe.ProbeAsync(_project.ProjectPath, CancellationToken.None);

        Assert.True(snapshot.ProjectExists);
        Assert.True(snapshot.StateRootWritable);
        Assert.True(snapshot.ActivityRootWritable);
        Assert.NotNull(snapshot.BlockingDialogs);
    }

    private async Task<ApplicationGateway> CreateGatewayAsync(
        FileJobStore jobStore,
        IEditorKernel editor,
        OperationHandlerRegistry handlers)
    {
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var activityStore = new FileActivityStore(_project.ProjectPath);
        var artifactStore = new FileArtifactStore(_project.ProjectPath);
        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);
        var providers = new List<ProviderDescriptor>
        {
            await workspace.DescribeAsync(CancellationToken.None),
            new ProviderDescriptor
            {
                Id = "stub-editor",
                Kind = ProviderKinds.Editor,
                Capabilities = new Dictionary<string, bool>(StringComparer.Ordinal)
                {
                    [CapabilityIds.EditorStatus] = true,
                    [CapabilityIds.UnityTestsRun] = true,
                    [CapabilityIds.UnityScreenshotCapture] = true
                }
            }
        };
        var capabilities = new CatalogCapabilityInspector(catalog, handlers, providers);
        var contextFactory = new OperationContextFactory(workspace, artifactStore, capabilities, editor);

        return new ApplicationGateway(
            catalog,
            handlers,
            capabilities,
            contextFactory,
            activityStore,
            _project.ProjectPath,
            "1.4.1-test",
            providers,
            artifactStore,
            "local",
            null,
            jobStore);
    }

    private static DoctorEnvironmentSnapshot CreateReadySnapshot() => new DoctorEnvironmentSnapshot
    {
        ProjectPath = @"C:\project",
        ProjectExists = true,
        ProjectDetail = "项目目录存在。",
        StateRoot = @"C:\project\.bdtool",
        StateRootWritable = true,
        StateRootDetail = "目录可创建并可写。",
        ActivityRoot = @"C:\project\.bdtool\state\activity",
        ActivityRootWritable = true,
        ActivityRootDetail = "目录可创建并可写。"
    };

    private static IOperationCatalog CatalogWithDoctor() => new StubCatalog(new OperationDescriptor
    {
        Id = DoctorHandler.StableOperationId,
        Description = "doctor",
        Effect = OperationEffects.Read,
        Environment = new List<string> { OperationEnvironments.Workspace },
        Implemented = true,
        Availability = OperationAvailability.Available,
        Milestone = "M0"
    });

    private static ProviderDescriptor ValidWorkspaceProvider() => new ProviderDescriptor
    {
        Id = "local",
        DisplayName = "Local Workspace",
        Kind = ProviderKinds.Workspace,
        ContractVersion = BDToolContract.Version,
        ImplementationVersion = "0.1.0",
        Capabilities = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            [CapabilityIds.WorkspaceRead] = true,
            [CapabilityIds.WorkspaceWrite] = true,
            [CapabilityIds.WorkspaceSearch] = true,
            [CapabilityIds.WorkspaceFingerprint] = true
        }
    };

    private sealed class StubEditorKernel(Func<EditorOperationRequest, EditorOperationResult> execute) : IEditorKernel
    {
        private readonly Dictionary<string, EditorOperationResult> _results = new(StringComparer.Ordinal);

        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderDescriptor { Id = "stub", Kind = ProviderKinds.Editor });

        public Task<EditorStatus> GetStatusAsync(EditorStatusRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new EditorStatus { State = "ready" });

        public Task<OperationHandle> SubmitAsync(EditorOperationRequest request, CancellationToken cancellationToken)
        {
            var jobId = "stub-" + Guid.NewGuid().ToString("N");
            var res = execute(request);
            res.Handle = new OperationHandle { JobId = jobId, OperationId = request.OperationId, Status = res.Status };
            _results[jobId] = res;
            return Task.FromResult(res.Handle);
        }

        public Task<EditorOperationResult> GetResultAsync(OperationHandle handle, CancellationToken cancellationToken)
        {
            if (_results.TryGetValue(handle.JobId, out var res))
            {
                return Task.FromResult(res);
            }

            throw new EditorException(ErrorCodes.NotFound, "not found");
        }

        public Task CancelAsync(OperationHandle handle, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakeProbe(DoctorEnvironmentSnapshot snapshot) : IDoctorEnvironmentProbe
    {
        public Task<DoctorEnvironmentSnapshot> ProbeAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult(snapshot);
    }

    private sealed class FakeEditor(EditorStatus status) : IEditorKernel
    {
        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderDescriptor
            {
                Id = "akio",
                DisplayName = "Akio",
                Kind = ProviderKinds.Editor,
                ContractVersion = BDToolContract.Version,
                ImplementationVersion = "0.2.0"
            });

        public Task<EditorStatus> GetStatusAsync(EditorStatusRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(status);

        public Task<OperationHandle> SubmitAsync(EditorOperationRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<EditorOperationResult> GetResultAsync(OperationHandle handle, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task CancelAsync(OperationHandle handle, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class StubCatalog(OperationDescriptor descriptor) : IOperationCatalog
    {
        private readonly List<OperationDescriptor> _items = new() { descriptor };

        public IReadOnlyList<OperationDescriptor> GetAll() => _items;

        public OperationDescriptor? Find(string? operationId) =>
            _items.Find(item => string.Equals(item.Id, operationId, StringComparison.Ordinal));
    }

    private sealed class StubContext : IOperationContext
    {
        public static readonly StubContext Instance = new();

        public Contracts.Workspace.IWorkspaceKernel Workspace => throw new NotSupportedException();

        public IEditorKernel Editor => throw new NotSupportedException();

        public Contracts.Artifacts.IArtifactStore Artifacts => throw new NotSupportedException();

        public ICapabilityInspector Capabilities => throw new NotSupportedException();
    }
}
