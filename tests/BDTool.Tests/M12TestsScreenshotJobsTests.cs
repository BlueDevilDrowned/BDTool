using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Activity;
using BDTool.Application;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Jobs;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Contracts.Workspace;
using BDTool.Operations.Catalog;
using BDTool.Operations.Handlers;
using BDTool.Operations.Jobs;
using BDTool.Operations.Unity;
using BDTool.Provider.Akio;
using BDTool.Provider.Local;
using BDTool.Provider.Official;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class M12TestsScreenshotJobsTests : IDisposable
{
    private readonly TemporaryProjectDirectory _project = new();

    // Minimal valid 1x1 transparent PNG
    private static readonly byte[] ValidPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    public void Dispose() => _project.Dispose();

    [Fact]
    public async Task FileJobStore_UpsertQueryFilterAndInvalidId()
    {
        var store = new FileJobStore(_project.ProjectPath);
        var t0 = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);

        await store.UpsertAsync(new JobRecord
        {
            JobId = "job-1",
            OperationId = CapabilityIds.UnityTestsRun,
            ProviderId = "official",
            ProjectPath = _project.ProjectPath,
            Status = OperationStatus.Running,
            CreatedAtUtc = t0,
            UpdatedAtUtc = t0
        }, CancellationToken.None);

        await store.UpsertAsync(new JobRecord
        {
            JobId = "job-2",
            OperationId = CapabilityIds.UnityScreenshotCapture,
            ProviderId = "akio",
            ProjectPath = _project.ProjectPath,
            Status = OperationStatus.Completed,
            CreatedAtUtc = t0.AddSeconds(1),
            UpdatedAtUtc = t0.AddSeconds(5)
        }, CancellationToken.None);

        var loaded = await store.TryGetAsync("job-1", CancellationToken.None);
        Assert.NotNull(loaded);
        Assert.Equal(OperationStatus.Running, loaded!.Status);

        var allPage = await store.QueryAsync(new JobQuery(), CancellationToken.None);
        Assert.Equal(2, allPage.Total);
        Assert.Equal(new[] { "job-2", "job-1" }, allPage.Jobs.Select(j => j.JobId));

        var filtered = await store.QueryAsync(new JobQuery { Status = OperationStatus.Running }, CancellationToken.None);
        var only = Assert.Single(filtered.Jobs);
        Assert.Equal("job-1", only.JobId);

        await Assert.ThrowsAsync<ArgumentException>(() => store.TryGetAsync("../escape", CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => store.TryGetAsync("bad/id", CancellationToken.None));
    }

    [Fact]
    public async Task UnityTestsRun_WaitFalse_ReturnsRunningAndNeverMarksPassed()
    {
        var jobStore = new FileJobStore(_project.ProjectPath);
        var artifacts = new FileArtifactStore(_project.ProjectPath);
        var editor = new StubEditorKernel(_ => new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = JsonSerializer.Serialize(new UnityTestsRunData
            {
                RemoteRunId = "remote-1",
                Mode = "PlayMode",
                RunState = "running",
                IsTerminal = false,
                AllPassed = false,
                Message = "Started async PlayMode tests."
            }, JsonSerializerOptions.Web)
        });

        var context = new TestOperationContext(new LocalWorkspaceKernel(_project.ProjectPath), editor, artifacts, new StubCapabilities(true));
        var handler = new UnityTestsRunHandler(jobStore);

        var result = await handler.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityTestsRun,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"mode":"PlayMode","waitForCompletion":false}"""
            },
            context,
            CancellationToken.None);

        Assert.Equal(OperationStatus.Running, result.Status);
        var typed = Assert.IsType<OperationResult<UnityTestsRunData>>(result);
        Assert.False(typed.Data.IsTerminal);
        Assert.False(typed.Data.AllPassed);
        Assert.Equal("running", typed.Data.RunState);
        Assert.Equal("false", typed.Proof.Evidence["passed"]);
        Assert.Empty(typed.Artifacts);
        Assert.NotNull(typed.Next);

        var persisted = await jobStore.TryGetAsync(typed.Data.JobId, CancellationToken.None);
        Assert.NotNull(persisted);
        Assert.Equal(OperationStatus.Running, persisted!.Status);
        Assert.True(persisted.CanCancel);
    }

    [Fact]
    public async Task UnityTestsRun_FailedCases_ReturnsFailedAndNonPassingProofWithXmlArtifact()
    {
        var jobStore = new FileJobStore(_project.ProjectPath);
        var artifacts = new FileArtifactStore(_project.ProjectPath);
        var editor = new StubEditorKernel(_ => new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = JsonSerializer.Serialize(new UnityTestsRunData
            {
                RemoteRunId = "remote-fail",
                Mode = "EditMode",
                RunState = "completed",
                IsTerminal = true,
                Total = 2,
                Passed = 1,
                Failed = 1,
                DurationSeconds = 0.42,
                Failures =
                [
                    new UnityTestCaseResultData
                    {
                        Name = "FailTest",
                        FullName = "Suite.FailTest",
                        Status = "Failed",
                        Message = "Expected 1 got 2"
                    }
                ],
                Tests =
                [
                    new UnityTestCaseResultData { Name = "PassTest", FullName = "Suite.PassTest", Status = "Passed" },
                    new UnityTestCaseResultData { Name = "FailTest", FullName = "Suite.FailTest", Status = "Failed", Message = "Expected 1 got 2" }
                ]
            }, JsonSerializerOptions.Web)
        });

        var context = new TestOperationContext(new LocalWorkspaceKernel(_project.ProjectPath), editor, artifacts, new StubCapabilities(true));
        var handler = new UnityTestsRunHandler(jobStore);

        var result = await handler.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityTestsRun,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"mode":"EditMode","waitForCompletion":true}"""
            },
            context,
            CancellationToken.None);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var typed = Assert.IsType<OperationResult<UnityTestsRunData>>(result);
        Assert.False(typed.Data.AllPassed);
        Assert.Equal(1, typed.Data.Failed);
        Assert.Equal("false", typed.Proof.Evidence["passed"]);
        Assert.Equal(string.Empty, typed.Proof.OutputFingerprint);
        var xmlRef = Assert.Single(typed.Artifacts);
        Assert.Equal("application/xml", xmlRef.ContentType);
        Assert.True(await artifacts.ExistsAsync(xmlRef, CancellationToken.None));
    }

    [Fact]
    public async Task UnityTestsRun_AllPassed_WritesXmlArtifactAndPassingProof()
    {
        var jobStore = new FileJobStore(_project.ProjectPath);
        var artifacts = new FileArtifactStore(_project.ProjectPath);
        var editor = new StubEditorKernel(_ => new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = JsonSerializer.Serialize(new UnityTestsRunData
            {
                RemoteRunId = "remote-ok",
                Mode = "EditMode",
                RunState = "completed",
                IsTerminal = true,
                AllPassed = true,
                Total = 1,
                Passed = 1,
                Failed = 0,
                DurationSeconds = 0.12,
                Tests =
                [
                    new UnityTestCaseResultData { Name = "OkTest", FullName = "Suite.OkTest", Status = "Passed", DurationSeconds = 0.12 }
                ]
            }, JsonSerializerOptions.Web)
        });

        var context = new TestOperationContext(new LocalWorkspaceKernel(_project.ProjectPath), editor, artifacts, new StubCapabilities(true));
        var handler = new UnityTestsRunHandler(jobStore);

        var result = await handler.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityTestsRun,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"mode":"EditMode"}"""
            },
            context,
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, result.Status);
        var typed = Assert.IsType<OperationResult<UnityTestsRunData>>(result);
        Assert.True(typed.Data.AllPassed);
        var xmlRef = Assert.Single(typed.Artifacts);
        Assert.Equal(xmlRef.Sha256, typed.Proof.OutputFingerprint);
        Assert.Equal("true", typed.Proof.Evidence["passed"]);
    }

    [Fact]
    public async Task JobStatus_And_JobCancel_ConvergeAndPreserveUncertainOnUnknownStop()
    {
        var jobStore = new FileJobStore(_project.ProjectPath);
        var artifacts = new FileArtifactStore(_project.ProjectPath);

        // 1. job.status refreshes active unity.tests.run when unity.tests.status reaches terminal
        await jobStore.UpsertAsync(new JobRecord
        {
            JobId = "job-async-1",
            OperationId = CapabilityIds.UnityTestsRun,
            ProjectPath = _project.ProjectPath,
            Status = OperationStatus.Running,
            CanCancel = true,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["testMode"] = "PlayMode" }
        }, CancellationToken.None);

        var statusEditor = new StubEditorKernel(req =>
        {
            if (req.OperationId == CapabilityIds.UnityTestsStatus)
            {
                return new EditorOperationResult
                {
                    Status = OperationStatus.Completed,
                    OutputJson = JsonSerializer.Serialize(new UnityTestsStatusData
                    {
                        Mode = "PlayMode",
                        RunState = "completed",
                        IsTerminal = true,
                        AllPassed = true,
                        Total = 1,
                        Passed = 1,
                        Failed = 0
                    }, JsonSerializerOptions.Web)
                };
            }

            throw new EditorException(ErrorCodes.NotFound, "missing");
        });

        var context = new TestOperationContext(new LocalWorkspaceKernel(_project.ProjectPath), statusEditor, artifacts, new StubCapabilities(true));
        var statusResult = await new JobStatusHandler(jobStore).ExecuteAsync(
            new OperationRequest { OperationId = "job.status", ProjectPath = _project.ProjectPath, InputJson = """{"jobId":"job-async-1"}""" },
            context,
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, statusResult.Status);
        var statusTyped = Assert.IsType<OperationResult<JobStatusData>>(statusResult);
        Assert.True(statusTyped.Data.IsTerminal);
        Assert.Equal(OperationStatus.Completed, statusTyped.Data.Job.Status);
        Assert.Single(statusTyped.Artifacts);

        // 2. job.cancel on cross-process running job without remote cancel returns Uncertain (DELIVERY_UNKNOWN)
        await jobStore.UpsertAsync(new JobRecord
        {
            JobId = "job-cross-proc",
            OperationId = CapabilityIds.UnityTestsRun,
            ProjectPath = _project.ProjectPath,
            EditorJobId = "old-proc-handle",
            Status = OperationStatus.Running,
            CanCancel = true,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        }, CancellationToken.None);

        var unsupportedCancelEditor = new StubEditorKernel(_ =>
            throw new EditorException(ErrorCodes.CapabilityUnsupported, "unsupported"));
        var unsupportedCtx = new TestOperationContext(new LocalWorkspaceKernel(_project.ProjectPath), unsupportedCancelEditor, artifacts, new StubCapabilities(false));
        var cancelResult = await new JobCancelHandler(jobStore).ExecuteAsync(
            new OperationRequest { OperationId = "job.cancel", ProjectPath = _project.ProjectPath, InputJson = """{"jobId":"job-cross-proc"}""" },
            unsupportedCtx,
            CancellationToken.None);

        Assert.Equal(OperationStatus.Uncertain, cancelResult.Status);
        var cancelTyped = Assert.IsType<OperationResult<JobCancelData>>(cancelResult);
        Assert.True(cancelTyped.Data.CancelRequested);
        Assert.False(cancelTyped.Data.CancelApplied);
        Assert.Equal(OperationStatus.Uncertain, cancelTyped.Data.Job.Status);
        Assert.Equal(ErrorCodes.ExecutionUncertain, cancelTyped.Errors[0].Code);

        // 3. Re-cancelling terminal job is idempotent
        var secondCancel = await new JobCancelHandler(jobStore).ExecuteAsync(
            new OperationRequest { OperationId = "job.cancel", ProjectPath = _project.ProjectPath, InputJson = """{"jobId":"job-cross-proc"}""" },
            unsupportedCtx,
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, secondCancel.Status);
        Assert.True(Assert.IsType<OperationResult<JobCancelData>>(secondCancel).Data.AlreadyTerminal);
    }

    [Fact]
    public async Task UnityScreenshotCapture_PersistsVerifiedPngArtifactAndRejectsInvalidPng()
    {
        var artifacts = new FileArtifactStore(_project.ProjectPath);
        var editor = new StubEditorKernel(_ => new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = JsonSerializer.Serialize(new UnityScreenshotCapturePayload
            {
                View = "game",
                Source = "camera",
                Width = 1,
                Height = 1,
                Encoding = "png",
                Base64Png = Convert.ToBase64String(ValidPngBytes),
                Message = "ok"
            }, JsonSerializerOptions.Web)
        });

        var context = new TestOperationContext(new LocalWorkspaceKernel(_project.ProjectPath), editor, artifacts, new StubCapabilities(true));
        var handler = new UnityScreenshotCaptureHandler();

        var result = await handler.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityScreenshotCapture,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"view":"game","source":"camera","width":1,"height":1}"""
            },
            context,
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, result.Status);
        var typed = Assert.IsType<OperationResult<UnityScreenshotCaptureData>>(result);
        Assert.True(typed.Data.Verified);
        var expectedSha = Convert.ToHexString(SHA256.HashData(ValidPngBytes)).ToLowerInvariant();
        Assert.Equal(expectedSha, typed.Data.Sha256);
        Assert.Equal(expectedSha, typed.Proof.OutputFingerprint);
        var artifact = Assert.Single(typed.Artifacts);
        Assert.Equal("image/png", artifact.ContentType);

        // Reject invalid PNG bytes
        var badEditor = new StubEditorKernel(_ => new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = JsonSerializer.Serialize(new UnityScreenshotCapturePayload
            {
                View = "game",
                Source = "camera",
                Width = 1,
                Height = 1,
                Base64Png = Convert.ToBase64String("NOT_A_PNG_123456789012345"u8.ToArray())
            }, JsonSerializerOptions.Web)
        });
        var badCtx = new TestOperationContext(new LocalWorkspaceKernel(_project.ProjectPath), badEditor, artifacts, new StubCapabilities(true));
        var badResult = await handler.ExecuteAsync(
            new OperationRequest { OperationId = CapabilityIds.UnityScreenshotCapture, ProjectPath = _project.ProjectPath, InputJson = """{"view":"game"}""" },
            badCtx,
            CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, badResult.Status);
        Assert.Equal(ErrorCodes.ExecutionFailed, badResult.Errors[0].Code);
    }

    [Fact]
    public async Task OfficialProtocol_TestsAndScreenshot_MapsSyncAsyncAndPreconditionErrors()
    {
        WriteOfficialDescriptor(_project.ProjectPath);
        var client = new FakeOfficialClient();
        using var kernel = new OfficialEditorKernel(new OfficialEditorOptions { ProjectPath = _project.ProjectPath }, client);

        var descriptor = await kernel.DescribeAsync(CancellationToken.None);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityTestsRun]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityTestsStatus]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityScreenshotCapture]);

        client.Enqueue("test run", """{"summary":{"total":1,"passed":1,"failed":0,"skipped":0,"inconclusive":0},"results":[{"fullName":"T.A","status":"Passed","duration":0.1}],"duration":0.1,"mode":"EditMode"}""");
        var testHandle = await kernel.SubmitAsync(
            new EditorOperationRequest
            {
                ProjectPath = _project.ProjectPath,
                OperationId = CapabilityIds.UnityTestsRun,
                InputJson = """{"mode":"EditMode","waitForCompletion":true}""",
                Mutating = false
            },
            CancellationToken.None);
        var testResult = await WaitOfficialAsync(kernel, testHandle);
        Assert.Equal(OperationStatus.Completed, testResult.Status);
        var parsedRun = JsonSerializer.Deserialize<UnityTestsRunData>(testResult.OutputJson, JsonSerializerOptions.Web)!;
        Assert.True(parsedRun.AllPassed);
        Assert.Equal(1, parsedRun.Passed);

        client.EnqueueException("capture game_view", new OfficialPipelineException(
            ErrorCodes.ExecutionFailed,
            "Command Execution Failed",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["errorDetails"] = "No GPU available (the Editor runs with -nographics); cannot capture."
            }));
        var shotHandle = await kernel.SubmitAsync(
            new EditorOperationRequest
            {
                ProjectPath = _project.ProjectPath,
                OperationId = CapabilityIds.UnityScreenshotCapture,
                InputJson = """{"view":"game"}""",
                Mutating = false
            },
            CancellationToken.None);
        var shotResult = await WaitOfficialAsync(kernel, shotHandle);
        Assert.Equal(OperationStatus.Failed, shotResult.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, shotResult.Errors[0].Code);
    }

    [Fact]
    public async Task AkioProtocol_TestsAndScreenshot_ValidatesSchemasAndPollsStatus()
    {
        var runner = new FakeAkioRunner(_project.ProjectPath, ValidPngBytes);
        using var kernel = new AkioEditorKernel(
            new AkioEditorOptions { UnityCliPath = "unity-cli.exe", ProjectPath = _project.ProjectPath },
            runner);

        var descriptor = await kernel.DescribeAsync(CancellationToken.None);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityTestsRun]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityTestsStatus]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityScreenshotCapture]);

        var testHandle = await kernel.SubmitAsync(
            new EditorOperationRequest
            {
                ProjectPath = _project.ProjectPath,
                OperationId = CapabilityIds.UnityTestsRun,
                InputJson = """{"mode":"EditMode","waitForCompletion":true}""",
                Mutating = false
            },
            CancellationToken.None);
        var testResult = await WaitAkioAsync(kernel, testHandle);
        Assert.Equal(OperationStatus.Completed, testResult.Status);
        var runData = JsonSerializer.Deserialize<UnityTestsRunData>(testResult.OutputJson, JsonSerializerOptions.Web)!;
        Assert.True(runData.AllPassed);
        Assert.Equal(1, runData.Passed);

        var shotHandle = await kernel.SubmitAsync(
            new EditorOperationRequest
            {
                ProjectPath = _project.ProjectPath,
                OperationId = CapabilityIds.UnityScreenshotCapture,
                InputJson = """{"view":"scene","width":640,"height":360}""",
                Mutating = false
            },
            CancellationToken.None);
        var shotResult = await WaitAkioAsync(kernel, shotHandle);
        Assert.Equal(OperationStatus.Completed, shotResult.Status);
        var payload = JsonSerializer.Deserialize<UnityScreenshotCapturePayload>(shotResult.OutputJson, JsonSerializerOptions.Web)!;
        Assert.Equal("scene", payload.View);
        Assert.Equal(Convert.ToBase64String(ValidPngBytes), payload.Base64Png);
    }

    [Fact]
    public async Task AkioProtocol_FailingTestStatusWithDataSuccessFalse_StillParsesMetrics()
    {
        var runner = new FakeAkioFailingTestRunner(_project.ProjectPath);
        using var kernel = new AkioEditorKernel(
            new AkioEditorOptions { UnityCliPath = "unity-cli.exe", ProjectPath = _project.ProjectPath },
            runner);

        var handle = await kernel.SubmitAsync(
            new EditorOperationRequest
            {
                ProjectPath = _project.ProjectPath,
                OperationId = CapabilityIds.UnityTestsRun,
                InputJson = """{"mode":"EditMode","waitForCompletion":true}""",
                Mutating = false
            },
            CancellationToken.None);
        var result = await WaitAkioAsync(kernel, handle);
        Assert.Equal(OperationStatus.Completed, result.Status);
        var runData = JsonSerializer.Deserialize<UnityTestsRunData>(result.OutputJson, JsonSerializerOptions.Web)!;
        Assert.False(runData.AllPassed);
        Assert.Equal(1, runData.Total);
        Assert.Equal(1, runData.Failed);
        Assert.Single(runData.Failures);
    }

    [Fact]
    public async Task ApplicationGateway_WithFileJobStore_PersistsAndQueriesJobs()
    {
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var activityStore = new FileActivityStore(_project.ProjectPath);
        var artifactStore = new FileArtifactStore(_project.ProjectPath);
        var jobStore = new FileJobStore(_project.ProjectPath);
        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);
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

        var handlers = new OperationHandlerRegistry()
            .Register(new UnityScreenshotCaptureHandler())
            .Register(new JobListHandler(jobStore))
            .Register(new JobStatusHandler(jobStore));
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
                    [CapabilityIds.UnityScreenshotCapture] = true
                }
            }
        };
        var capabilities = new CatalogCapabilityInspector(catalog, handlers, providers);
        var contextFactory = new OperationContextFactory(workspace, artifactStore, capabilities, editor);
        var gateway = new ApplicationGateway(
            catalog, handlers, capabilities, contextFactory, activityStore,
            _project.ProjectPath, "1.0.0-test", providers, artifactStore, "local", null, jobStore);

        var shotResult = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityScreenshotCapture,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"view":"game","source":"camera"}"""
            },
            new BDTool.Contracts.Gateway.ActivityContext { ActivityId = "act-shot-1", TraceId = "trace-1", Source = ActivitySources.Cli },
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, shotResult.Status);

        var listResult = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = "job.list",
                ProjectPath = _project.ProjectPath,
                InputJson = "{}"
            },
            new BDTool.Contracts.Gateway.ActivityContext { ActivityId = "act-list-1", TraceId = "trace-2", Source = ActivitySources.Cli },
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, listResult.Status);
        var listData = Assert.IsType<OperationResult<JobListData>>(listResult).Data;
        var persisted = Assert.Single(listData.Jobs);
        Assert.Equal("job-act-shot-1", persisted.JobId);
        Assert.Equal(CapabilityIds.UnityScreenshotCapture, persisted.OperationId);
        Assert.Equal("stub-editor", persisted.ProviderId);
        Assert.Single(persisted.Artifacts);
    }

    private static async Task<EditorOperationResult> WaitOfficialAsync(OfficialEditorKernel kernel, OperationHandle handle)
    {
        for (var i = 0; i < 40; i++)
        {
            var res = await kernel.GetResultAsync(handle, CancellationToken.None);
            if (res.Status is not (OperationStatus.Queued or OperationStatus.Running))
                return res;
            await Task.Delay(25);
        }

        throw new TimeoutException("Official job did not complete.");
    }

    private static async Task<EditorOperationResult> WaitAkioAsync(AkioEditorKernel kernel, OperationHandle handle)
    {
        for (var i = 0; i < 40; i++)
        {
            var res = await kernel.GetResultAsync(handle, CancellationToken.None);
            if (res.Status is not (OperationStatus.Queued or OperationStatus.Running))
                return res;
            await Task.Delay(25);
        }

        throw new TimeoutException("Akio job did not complete.");
    }

    private static void WriteOfficialDescriptor(string projectPath)
    {
        var dir = Path.Combine(projectPath, "Library", "Pipeline");
        Directory.CreateDirectory(dir);
        File.WriteAllText(
            Path.Combine(dir, ".unity-pipeline-port"),
            JsonSerializer.Serialize(new
            {
                pid = 9999,
                port = 7899,
                projectPath,
                unityVersion = "6000.6.0f1",
                lastHeartbeat = DateTimeOffset.UtcNow,
                evalToken = "test-token"
            }));
    }

    private sealed class TestOperationContext(
        IWorkspaceKernel workspace,
        IEditorKernel editor,
        IArtifactStore artifacts,
        ICapabilityInspector capabilities) : IOperationContext
    {
        public IWorkspaceKernel Workspace => workspace;
        public IEditorKernel Editor => editor;
        public IArtifactStore Artifacts => artifacts;
        public ICapabilityInspector Capabilities => capabilities;
    }

    private sealed class StubCapabilities(bool supported) : ICapabilityInspector
    {
        public Task<CapabilitySnapshot> GetAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new CapabilitySnapshot
            {
                ProviderId = "stub",
                Capabilities = new Dictionary<string, bool>(StringComparer.Ordinal)
                {
                    [CapabilityIds.UnityTestsRun] = supported,
                    [CapabilityIds.UnityTestsStatus] = supported,
                    [CapabilityIds.UnityScreenshotCapture] = supported
                }
            });
    }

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
                return Task.FromResult(res);
            throw new EditorException(ErrorCodes.NotFound, "not found");
        }

        public Task CancelAsync(OperationHandle handle, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakeOfficialClient : IOfficialPipelineClient
    {
        private readonly Dictionary<string, Queue<Func<JsonElement>>> _responses = new(StringComparer.Ordinal);

        public void Enqueue(string command, string json)
        {
            if (!_responses.TryGetValue(command, out var q))
            {
                q = new Queue<Func<JsonElement>>();
                _responses[command] = q;
            }

            q.Enqueue(() => JsonDocument.Parse(json).RootElement.Clone());
        }

        public void EnqueueException(string command, Exception ex)
        {
            if (!_responses.TryGetValue(command, out var q))
            {
                q = new Queue<Func<JsonElement>>();
                _responses[command] = q;
            }

            q.Enqueue(() => throw ex);
        }

        public Task<OfficialPipelineStatusSnapshot> GetStatusAsync(string projectPath, int timeoutMilliseconds, CancellationToken cancellationToken) =>
            Task.FromResult(new OfficialPipelineStatusSnapshot
            {
                State = "ready",
                ProjectPath = projectPath,
                UnityVersion = "6000.6.0f1",
                ProcessId = 9999
            });

        public Task<JsonElement> ExecuteAsync(
            string projectPath,
            string command,
            IReadOnlyDictionary<string, object?> parameters,
            int timeoutMilliseconds,
            CancellationToken cancellationToken)
        {
            if (_responses.TryGetValue(command, out var q) && q.Count > 0)
            {
                return Task.FromResult(q.Dequeue().Invoke());
            }

            throw new InvalidOperationException("Unexpected command: " + command);
        }

        public void Dispose() { }
    }

    private sealed class FakeAkioRunner(string projectPath, byte[] pngBytes) : IUnityCliProcessRunner
    {
        public Task<UnityCliProcessResult> RunAsync(UnityCliInvocation invocation, CancellationToken cancellationToken)
        {
            var args = string.Join(" ", invocation.Arguments);
            string stdout;
            if (args.Contains("editor status", StringComparison.Ordinal))
            {
                stdout = JsonSerializer.Serialize(new
                {
                    status = "success",
                    data = new
                    {
                        state = "ready",
                        projectPath,
                        pid = 1234,
                        editor = new
                        {
                            isPlaying = false,
                            isPaused = false,
                            isCompiling = false,
                            isUpdating = false,
                            playability = new { reason = "ready" }
                        }
                    }
                });
            }
            else if (args.Contains("tool schema run_tests", StringComparison.Ordinal))
            {
                stdout = """{"status":"success","data":{"name":"run_tests","mutating":true}}""";
            }
            else if (args.Contains("tool schema get_test_status", StringComparison.Ordinal))
            {
                stdout = """{"status":"success","data":{"name":"get_test_status","mutating":false}}""";
            }
            else if (args.Contains("tool schema capture_screenshot", StringComparison.Ordinal))
            {
                stdout = """{"status":"success","data":{"name":"capture_screenshot","mutating":true}}""";
            }
            else if (args.Contains("tool call run_tests", StringComparison.Ordinal))
            {
                stdout = """{"status":"success","data":{"status":"running","runId":"akio-run-1"}}""";
            }
            else if (args.Contains("tool call get_test_status", StringComparison.Ordinal))
            {
                stdout = """{"status":"success","data":{"status":"completed","runId":"akio-run-1","testMode":"EditMode","totalTests":1,"passedTests":1,"failedTests":0,"skippedTests":0,"inconclusiveTests":0,"tests":[{"name":"T1","fullName":"Suite.T1","status":"Passed","duration":0.05}]}}""";
            }
            else if (args.Contains("tool call capture_screenshot", StringComparison.Ordinal))
            {
                stdout = JsonSerializer.Serialize(new
                {
                    status = "success",
                    data = new
                    {
                        captureMode = "scene",
                        width = 640,
                        height = 360,
                        base64Data = Convert.ToBase64String(pngBytes),
                        message = "captured"
                    }
                });
            }
            else
            {
                throw new InvalidOperationException("Unexpected akio args: " + args);
            }

            return Task.FromResult(new UnityCliProcessResult { ExitCode = 0, Stdout = stdout, Stderr = string.Empty });
        }
    }

    private sealed class FakeAkioFailingTestRunner(string projectPath) : IUnityCliProcessRunner
    {
        public Task<UnityCliProcessResult> RunAsync(UnityCliInvocation invocation, CancellationToken cancellationToken)
        {
            var args = string.Join(" ", invocation.Arguments);
            if (args.Contains("editor status", StringComparison.Ordinal))
            {
                var stdout = JsonSerializer.Serialize(new
                {
                    status = "success",
                    data = new
                    {
                        state = "ready",
                        projectPath,
                        pid = 1234,
                        editor = new { isPlaying = false, isPaused = false, isCompiling = false, isUpdating = false, playability = new { reason = "ready" } }
                    }
                });
                return Task.FromResult(new UnityCliProcessResult { ExitCode = 0, Stdout = stdout, Stderr = string.Empty });
            }

            if (args.Contains("tool schema run_tests", StringComparison.Ordinal))
                return Task.FromResult(new UnityCliProcessResult { ExitCode = 0, Stdout = """{"status":"success","data":{"name":"run_tests","mutating":true}}""" });
            if (args.Contains("tool schema get_test_status", StringComparison.Ordinal))
                return Task.FromResult(new UnityCliProcessResult { ExitCode = 0, Stdout = """{"status":"success","data":{"name":"get_test_status","mutating":false}}""" });
            if (args.Contains("tool call run_tests", StringComparison.Ordinal))
                return Task.FromResult(new UnityCliProcessResult { ExitCode = 0, Stdout = """{"status":"success","data":{"status":"running","runId":"akio-fail-1"}}""" });
            if (args.Contains("tool call get_test_status", StringComparison.Ordinal))
                return Task.FromResult(new UnityCliProcessResult
                {
                    ExitCode = 5,
                    Stdout = """{"status":"success","data":{"status":"completed","success":false,"runId":"akio-fail-1","testMode":"EditMode","totalTests":1,"passedTests":0,"failedTests":1,"skippedTests":0,"inconclusiveTests":0,"failures":[{"testName":"Suite.Fail1","message":"Boom"}],"tests":[{"name":"Fail1","fullName":"Suite.Fail1","status":"Failed","duration":0.03,"message":"Boom"}]}}"""
                });

            throw new InvalidOperationException("Unexpected akio args: " + args);
        }
    }
}
