using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Activity;
using BDTool.Application;
using BDTool.Application.Jobs;
using BDTool.Composition;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Jobs;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Contracts.Workspace;
using BDTool.Core.Unity;
using BDTool.Core.Workspace;
using BDTool.Operations.Catalog;
using BDTool.Operations.Formation;
using BDTool.Operations.Handlers;
using BDTool.Operations.Jobs;
using BDTool.Operations.Projects;
using BDTool.Operations.Unity;
using BDTool.Operations.Workspace;
using BDTool.Orchestration;
using BDTool.Provider.Akio;
using BDTool.Provider.Local;
using BDTool.Provider.Official;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class Stage28AuditFixesPartBTests : IDisposable
{
    private readonly TemporaryProjectDirectory _project = new();

    private static readonly byte[] ValidPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    public Stage28AuditFixesPartBTests()
    {
        Directory.CreateDirectory(Path.Combine(_project.ProjectPath, "Assets", "Scripts"));
        Directory.CreateDirectory(Path.Combine(_project.ProjectPath, "Assets", "Shaders"));
        Directory.CreateDirectory(Path.Combine(_project.ProjectPath, "ProjectSettings"));
        Directory.CreateDirectory(Path.Combine(_project.ProjectPath, "Packages"));
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "ProjectSettings", "ProjectVersion.txt"),
            "m_EditorVersion: 6000.6.0f1\n");
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Packages", "manifest.json"),
            "{\"dependencies\":{}}\n");
    }

    public void Dispose() => _project.Dispose();

    [Fact]
    public async Task A3_ReadOnlyActions_AreExemptFromFormationScopeAndHolderId()
    {
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var activityStore = new FileActivityStore(_project.ProjectPath);
        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);
        var jobStore = new FileJobStore(_project.ProjectPath);
        var artifactStore = new FileArtifactStore(_project.ProjectPath);
        var leaseService = new FileWorkspaceLeaseService();
        var formationFactory = new FileFormationServiceFactory();

        var editorProvider = new ProviderDescriptor
        {
            Id = "akio",
            DisplayName = "Stub Akio",
            Kind = ProviderKinds.Editor,
            ContractVersion = BDToolContract.Version,
            ImplementationVersion = "0.3.0",
            Capabilities = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                [CapabilityIds.EditorStatus] = true,
                [CapabilityIds.UnityShaderManage] = true,
                [CapabilityIds.UnityMaterialManage] = true,
                [CapabilityIds.UnityRuntimePlayMode] = true,
                [CapabilityIds.UnityRenderSettings] = true,
                [CapabilityIds.UnityEditorMenu] = true
            }
        };
        var providers = new[] { await workspace.DescribeAsync(CancellationToken.None), editorProvider };
        var stubEditor = new AuditStubEditorKernel();
        var handlers = new OperationHandlerRegistry()
            .Register(new FormationCreateHandler(formationFactory))
            .Register(new FormationTaskClaimHandler(formationFactory))
            .Register(new WorkspaceLeaseHandler(leaseService))
            .Register(new UnityShaderManageHandler())
            .Register(new UnityMaterialManageHandler())
            .Register(new UnityRuntimePlayModeHandler())
            .Register(new UnityRenderSettingsHandler())
            .Register(new UnityEditorMenuHandler());
        var capabilities = new CatalogCapabilityInspector(catalog, handlers, providers);
        var contextFactory = new OperationContextFactory(workspace, artifactStore, capabilities, stubEditor);
        var gateway = new ApplicationGateway(
            catalog, handlers, capabilities, contextFactory, activityStore,
            _project.ProjectPath, "test", providers, artifactStore, "local",
            jobStore: jobStore, editorWriteMutex: new FileEditorWriteMutex());

        const string formationId = "fmt-a3-ro";
        await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = "formation.create",
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new
            {
                formationId,
                objective = "Read-only action granularity check",
                seats = new object[]
                {
                    new { seatId = "exec-1", role = "executor", access = "write", writePaths = new[] { "Assets/Shaders" } },
                    new { seatId = "rev-1", role = "reviewer", access = "read" }
                },
                tasks = new object[]
                {
                    new { taskId = "task-1", title = "Shader task", executorSeatId = "exec-1", reviewerSeatId = "rev-1", access = "write", writePaths = new[] { "Assets/Shaders" } }
                },
                dryRun = false
            })
        }, NewActivity("a3-create"), CancellationToken.None);

        await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.FormationTaskClaim,
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new { formationId, taskId = "task-1", seatId = "exec-1", dryRun = false })
        }, NewActivity("a3-claim"), CancellationToken.None);

        // Read-only actions without holderId (even with dryRun=false) must succeed
        var shaderFind = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityShaderManage,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"action":"find","query":"Standard","dryRun":false}"""
        }, NewActivity("a3-shader-find"), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, shaderFind.Status);

        var shaderInspect = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityShaderManage,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"action":"inspect","assetPath":"Assets/Shaders/Sample.shader","dryRun":false}"""
        }, NewActivity("a3-shader-inspect"), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, shaderInspect.Status);

        var matInspect = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityMaterialManage,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"action":"inspect","assetPath":"Assets/Mat.mat","dryRun":false}"""
        }, NewActivity("a3-mat-inspect"), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, matInspect.Status);

        var playStatus = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityRuntimePlayMode,
            ProjectPath = _project.ProjectPath,
            InputJson = "{}"
        }, NewActivity("a3-pm-status"), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, playStatus.Status);

        var renderGet = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityRenderSettings,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"action":"get","dryRun":false}"""
        }, NewActivity("a3-render-get"), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, renderGet.Status);

        var menuList = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityEditorMenu,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"action":"list","dryRun":false}"""
        }, NewActivity("a3-menu-list"), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, menuList.Status);

        var leaseList = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.WorkspaceLease,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"action":"list"}"""
        }, NewActivity("a3-lease-list"), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, leaseList.Status);

        // Mutating action without holderId is still blocked
        var shaderWriteBlocked = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityShaderManage,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"action":"set_keyword","keyword":"_DEBUG","dryRun":false}"""
        }, NewActivity("a3-shader-write-blocked"), CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, shaderWriteBlocked.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, shaderWriteBlocked.Errors[0].Code);
    }

    [Fact]
    public async Task A3_JobRecordingPolicy_NeverPersistsPreflightOrValidationRejections()
    {
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var activityStore = new FileActivityStore(_project.ProjectPath);
        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);
        var jobStore = new FileJobStore(_project.ProjectPath);
        var artifactStore = new FileArtifactStore(_project.ProjectPath);

        var editorProvider = new ProviderDescriptor
        {
            Id = "akio",
            DisplayName = "Stub Akio",
            Kind = ProviderKinds.Editor,
            ContractVersion = BDToolContract.Version,
            ImplementationVersion = "0.3.0",
            Capabilities = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                [CapabilityIds.EditorStatus] = true,
                [CapabilityIds.UnityBuildValidate] = true,
                [CapabilityIds.UnityScreenshotCapture] = true
            }
        };
        var providers = new[] { await workspace.DescribeAsync(CancellationToken.None), editorProvider };
        var stubEditor = new AuditStubEditorKernel { FailScreenshotWithUnfocused = true };
        var handlers = new OperationHandlerRegistry()
            .Register(new UnityBuildValidateHandler(jobStore))
            .Register(new UnityScreenshotCaptureHandler())
            .Register(new JobListHandler(jobStore));
        var capabilities = new CatalogCapabilityInspector(catalog, handlers, providers);
        var contextFactory = new OperationContextFactory(workspace, artifactStore, capabilities, stubEditor);
        var gateway = new ApplicationGateway(
            catalog, handlers, capabilities, contextFactory, activityStore,
            _project.ProjectPath, "test", providers, artifactStore, "local",
            jobStore: jobStore);

        // 1. INVALID_ARGUMENT on build.validate (missing outputPath when dryRun=false)
        var invalidBuild = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityBuildValidate,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"dryRun":false}"""
        }, NewActivity("a3-job-invalid-build"), CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, invalidBuild.Status);
        Assert.Equal(ErrorCodes.InvalidArgument, invalidBuild.Errors[0].Code);

        // 2. DryRun=true on build.validate
        var dryBuild = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityBuildValidate,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"dryRun":true,"scenes":["Assets/Main.unity"]}"""
        }, NewActivity("a3-job-dry-build"), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, dryBuild.Status);

        // 3. INVALID_ARGUMENT on screenshot.capture
        var invalidShot = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityScreenshotCapture,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"view":"invalid"}"""
        }, NewActivity("a3-job-invalid-shot"), CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, invalidShot.Status);

        // 4. PRECONDITION_FAILED on screenshot.capture (unfocused Game View)
        var preconditionShot = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityScreenshotCapture,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"view":"game","includeUi":true}"""
        }, NewActivity("a3-job-precond-shot"), CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, preconditionShot.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, preconditionShot.Errors[0].Code);

        // 5. Direct policy check for LEASE_REQUIRED / PERMISSION_DENIED
        var act = ActivityRecordFactory.CreateStarted(
            NewActivity("a3-direct"),
            new OperationRequest { OperationId = CapabilityIds.UnityScreenshotCapture, ProjectPath = _project.ProjectPath },
            DateTimeOffset.UtcNow,
            ActivityContentPolicy.Summarize("{}", "input", CapabilityIds.UnityScreenshotCapture));
        Assert.False(JobRecordingPolicy.ShouldRecordJob(act, new OperationResult
        {
            Status = OperationStatus.Failed,
            Errors = { new KernelError { Code = "LEASE_REQUIRED", Stage = "lease", Message = "lease required" } }
        }));
        Assert.False(JobRecordingPolicy.ShouldRecordJob(act, new OperationResult
        {
            Status = OperationStatus.Failed,
            Errors = { new KernelError { Code = "PERMISSION_DENIED", Stage = "perm", Message = "denied" } }
        }));

        // Job list must remain completely clean (0 jobs)
        var jobsBefore = Assert.IsType<OperationResult<JobListData>>(
            await gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = "job.list",
                ProjectPath = _project.ProjectPath,
                InputJson = "{}"
            }, NewActivity("a3-jobs-empty"), CancellationToken.None));
        Assert.Equal(0, jobsBefore.Data.Total);

        // Real completed screenshot creates exactly 1 job
        stubEditor.FailScreenshotWithUnfocused = false;
        var okShot = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityScreenshotCapture,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"view":"game"}"""
        }, NewActivity("a3-job-ok-shot"), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, okShot.Status);

        var jobsAfter = Assert.IsType<OperationResult<JobListData>>(
            await gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = "job.list",
                ProjectPath = _project.ProjectPath,
                InputJson = "{}"
            }, NewActivity("a3-jobs-one"), CancellationToken.None));
        Assert.Equal(1, jobsAfter.Data.Total);
        Assert.Equal(CapabilityIds.UnityScreenshotCapture, jobsAfter.Data.Jobs[0].OperationId);
    }

    [Fact]
    public async Task B1_SingleSessionMode_IssuesAndAcceptsSessionToken_WhilePreservingWritePathsCheckpointsAndReviewBundle()
    {
        var allowedPath = Path.Combine(_project.ProjectPath, "Assets", "Scripts", "Allowed.cs");
        var forbiddenPath = Path.Combine(_project.ProjectPath, "Assets", "Scripts", "Forbidden.cs");
        File.WriteAllText(allowedPath, "public class Allowed { public int V = 1; }\n");
        File.WriteAllText(forbiddenPath, "public class Forbidden { public int V = 1; }\n");

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _project.ProjectPath,
            CatalogPath = RepoPaths.CatalogFile
        });

        var prevEnv = Environment.GetEnvironmentVariable("BDTOOL_HOST_SUBAGENTS");
        try
        {
            Environment.SetEnvironmentVariable("BDTOOL_HOST_SUBAGENTS", null);
            const string formationId = "fmt-b1-session";
            const string sessionId = "ses-b1-coordinator";

            var createRes = Assert.IsType<OperationResult<FormationCreateData>>(
                await runtime.Gateway.ExecuteAsync(new OperationRequest
                {
                    OperationId = "formation.create",
                    ProjectPath = _project.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new
                    {
                        formationId,
                        objective = "B1 单会话默认令牌协作验证",
                        seats = new object[]
                        {
                            new { seatId = "exec-1", role = "executor", access = "write", writePaths = new[] { "Assets/Scripts/Allowed.cs" } },
                            new { seatId = "rev-1", role = "reviewer", access = "read" }
                        },
                        tasks = new object[]
                        {
                            new
                            {
                                taskId = "task-1",
                                title = "Update Allowed",
                                executorSeatId = "exec-1",
                                reviewerSeatId = "rev-1",
                                access = "write",
                                writePaths = new[] { "Assets/Scripts/Allowed.cs" }
                            }
                        },
                        dryRun = false
                    })
                }, NewActivity("b1-create", sessionId), CancellationToken.None));

            Assert.Equal(OperationStatus.Completed, createRes.Status);
            Assert.True(createRes.Data.LogicalRoleScopeOnly);
            Assert.True(createRes.Proof.Evidence.TryGetValue("sessionHolderToken", out var sessionToken));
            Assert.False(string.IsNullOrWhiteSpace(sessionToken));

            var claimRes = await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationTaskClaim,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new { formationId, taskId = "task-1", seatId = "exec-1", dryRun = false })
            }, NewActivity("b1-claim", sessionId), CancellationToken.None);
            Assert.Equal(OperationStatus.Completed, claimRes.Status);

            var allowedRead = Assert.IsType<OperationResult<WorkspaceReadResult>>(
                await runtime.Gateway.ExecuteAsync(new OperationRequest
                {
                    OperationId = CapabilityIds.WorkspaceRead,
                    ProjectPath = _project.ProjectPath,
                    InputJson = """{"relativePath":"Assets/Scripts/Allowed.cs"}"""
                }, NewActivity("b1-read-allowed", sessionId), CancellationToken.None));

            var forbiddenRead = Assert.IsType<OperationResult<WorkspaceReadResult>>(
                await runtime.Gateway.ExecuteAsync(new OperationRequest
                {
                    OperationId = CapabilityIds.WorkspaceRead,
                    ProjectPath = _project.ProjectPath,
                    InputJson = """{"relativePath":"Assets/Scripts/Forbidden.cs"}"""
                }, NewActivity("b1-read-forbidden", sessionId), CancellationToken.None));

            // 1. Same session omits holderId -> succeeds within writePaths
            var patchSameSession = await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.WorkspacePatch,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new
                {
                    relativePath = "Assets/Scripts/Allowed.cs",
                    expectedSha256 = allowedRead.Data.Sha256,
                    edits = new[] { new { oldText = "V = 1", newText = "V = 2" } },
                    dryRun = false
                })
            }, NewActivity("b1-patch-session", sessionId), CancellationToken.None);
            Assert.Equal(OperationStatus.Completed, patchSameSession.Status);

            // 2. Same session omits holderId on out-of-scope path -> blocked by writePaths
            var patchOob = await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.WorkspacePatch,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new
                {
                    relativePath = "Assets/Scripts/Forbidden.cs",
                    expectedSha256 = forbiddenRead.Data.Sha256,
                    edits = new[] { new { oldText = "V = 1", newText = "V = 99" } },
                    dryRun = false
                })
            }, NewActivity("b1-patch-oob", sessionId), CancellationToken.None);
            Assert.Equal(OperationStatus.Failed, patchOob.Status);
            Assert.Equal(ErrorCodes.PreconditionFailed, patchOob.Errors[0].Code);

            // 3. Passing issued sessionHolderToken explicitly from another session -> succeeds within writePaths
            var rereadAllowed = Assert.IsType<OperationResult<WorkspaceReadResult>>(
                await runtime.Gateway.ExecuteAsync(new OperationRequest
                {
                    OperationId = CapabilityIds.WorkspaceRead,
                    ProjectPath = _project.ProjectPath,
                    InputJson = """{"relativePath":"Assets/Scripts/Allowed.cs"}"""
                }, NewActivity("b1-reread"), CancellationToken.None));
            var patchExplicitToken = await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.WorkspacePatch,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new
                {
                    relativePath = "Assets/Scripts/Allowed.cs",
                    expectedSha256 = rereadAllowed.Data.Sha256,
                    edits = new[] { new { oldText = "V = 2", newText = "V = 3" } },
                    holderId = sessionToken,
                    dryRun = false
                })
            }, NewActivity("b1-patch-token"), CancellationToken.None);
            Assert.Equal(OperationStatus.Completed, patchExplicitToken.Status);

            // 4. Explicit reviewer seat is still rejected
            var patchReviewer = await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.WorkspacePatch,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new
                {
                    relativePath = "Assets/Scripts/Allowed.cs",
                    expectedSha256 = rereadAllowed.Data.Sha256,
                    edits = new[] { new { oldText = "V = 3", newText = "V = 4" } },
                    holderId = "rev-1",
                    dryRun = false
                })
            }, NewActivity("b1-patch-rev", sessionId), CancellationToken.None);
            Assert.Equal(OperationStatus.Failed, patchReviewer.Status);
            Assert.Equal(ErrorCodes.PreconditionFailed, patchReviewer.Errors[0].Code);

            // 5. Checkpoints[] and review-bundle preserved
            var ckptRes = Assert.IsType<OperationResult<FormationTaskProgressData>>(
                await runtime.Gateway.ExecuteAsync(new OperationRequest
                {
                    OperationId = CapabilityIds.FormationTaskProgress,
                    ProjectPath = _project.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new
                    {
                        formationId,
                        taskId = "task-1",
                        step = "patched_allowed",
                        status = "completed",
                        files = new[] { "Assets/Scripts/Allowed.cs" }
                    })
                }, NewActivity("b1-ckpt", sessionId), CancellationToken.None));
            Assert.Equal(OperationStatus.Completed, ckptRes.Status);
            Assert.Equal(1, ckptRes.Data.TotalCheckpoints);

            var bundleRes = Assert.IsType<OperationResult<FormationReviewBundleData>>(
                await runtime.Gateway.ExecuteAsync(new OperationRequest
                {
                    OperationId = CapabilityIds.FormationReviewBundle,
                    ProjectPath = _project.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new { formationId, includeDiff = false })
                }, NewActivity("b1-bundle", sessionId), CancellationToken.None));
            Assert.Equal(OperationStatus.Completed, bundleRes.Status);
            Assert.Equal(formationId, bundleRes.Data.FormationId);

            // 6. Close formation revokes session token
            var closeRes = await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = "formation.close",
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new { formationId, mode = "cancel", dryRun = false })
            }, NewActivity("b1-close", sessionId), CancellationToken.None);
            Assert.Equal(OperationStatus.Completed, closeRes.Status);
        }
        finally
        {
            Environment.SetEnvironmentVariable("BDTOOL_HOST_SUBAGENTS", prevEnv);
        }
    }

    [Fact]
    public async Task A4_ProjectProbe_AkioUnknownToolFallback_Returns8TypedFieldsOnEmptyInput()
    {
        var runner = new AkioUnknownProbeRunner(_project.ProjectPath);
        using var kernel = new AkioEditorKernel(
            new AkioEditorOptions { UnityCliPath = "unity-cli.exe", ProjectPath = _project.ProjectPath },
            runner);
        var handler = new ProjectProbeHandler();
        var ctx = new SimpleOperationContext(new LocalWorkspaceKernel(_project.ProjectPath), kernel, new FileArtifactStore(_project.ProjectPath), new StubCapInspector(true));

        var result = await handler.ExecuteAsync(new OperationRequest
        {
            OperationId = "project.probe",
            ProjectPath = _project.ProjectPath,
            InputJson = "{}"
        }, ctx, CancellationToken.None);

        var typed = Assert.IsType<OperationResult<ProjectProbeData>>(result);
        Assert.Equal(OperationStatus.Completed, typed.Status);
        Assert.Equal("6000.6.0f1", typed.Data.UnityVersion);
        Assert.Equal("SampleScene", typed.Data.SceneName);
        Assert.Equal("Assets/Scenes/SampleScene.unity", typed.Data.ScenePath);
        Assert.True(typed.Data.SceneIsDirty);
        Assert.Equal(2, typed.Data.RootObjectCount);
        Assert.False(string.IsNullOrWhiteSpace(typed.Data.Product));
        Assert.False(string.IsNullOrWhiteSpace(typed.Data.Platform));
        Assert.False(string.IsNullOrWhiteSpace(typed.Data.ObservedAtUtc));
    }

    [Fact]
    public async Task A4_ProjectInspect_DefaultsIncludeComponentsTrue_And_ResolvesUnityVersion()
    {
        var runner = new AkioInspectRunner(_project.ProjectPath);
        using var kernel = new AkioEditorKernel(
            new AkioEditorOptions { UnityCliPath = "unity-cli.exe", ProjectPath = _project.ProjectPath },
            runner);
        var handler = new ProjectInspectHandler();
        var ctx = new SimpleOperationContext(new LocalWorkspaceKernel(_project.ProjectPath), kernel, new FileArtifactStore(_project.ProjectPath), new StubCapInspector(true));

        var result = await handler.ExecuteAsync(new OperationRequest
        {
            OperationId = "project.inspect",
            ProjectPath = _project.ProjectPath,
            InputJson = "{}"
        }, ctx, CancellationToken.None);

        var typed = Assert.IsType<OperationResult<ProjectInspectData>>(result);
        Assert.Equal(OperationStatus.Completed, typed.Status);
        Assert.Equal("6000.6.0f1", typed.Data.UnityVersion);
        Assert.True(runner.LastIncludeComponents);
        var node = Assert.Single(typed.Data.Hierarchy);
        Assert.Equal(new[] { "Transform", "Camera" }, node.Components);

        // nameOnly=true suppresses default includeComponents
        var nameOnlyResult = await handler.ExecuteAsync(new OperationRequest
        {
            OperationId = "project.inspect",
            ProjectPath = _project.ProjectPath,
            InputJson = """{"nameOnly":true}"""
        }, ctx, CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, nameOnlyResult.Status);
        Assert.False(runner.LastIncludeComponents);
    }

    [Fact]
    public async Task A4_UnityBuildStatus_WithoutBuildIdOrJobIdAndNoHistory_ReturnsCompletedStateNone()
    {
        var jobStore = new FileJobStore(_project.ProjectPath);
        var artifacts = new FileArtifactStore(_project.ProjectPath);
        var runner = new AkioNoBuildHistoryRunner(_project.ProjectPath);
        using var akioKernel = new AkioEditorKernel(
            new AkioEditorOptions { UnityCliPath = "unity-cli.exe", ProjectPath = _project.ProjectPath },
            runner);
        var handler = new UnityBuildStatusHandler(jobStore);
        var ctx = new SimpleOperationContext(new LocalWorkspaceKernel(_project.ProjectPath), akioKernel, artifacts, new StubCapInspector(true));

        var res = await handler.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityBuildStatus,
            ProjectPath = _project.ProjectPath,
            InputJson = "{}"
        }, ctx, CancellationToken.None);

        var typed = Assert.IsType<OperationResult<UnityBuildStatusData>>(res);
        Assert.Equal(OperationStatus.Completed, typed.Status);
        Assert.Equal("none", typed.Data.BuildState);
        Assert.True(typed.Data.IsTerminal);
        Assert.False(typed.Data.OutputVerified);
        Assert.False(typed.Data.RuntimeQualityVerified);
    }

    [Fact]
    public async Task A4_UnityScreenshotCapture_DefaultIncludeUiFalse_And_UnfocusedGuidance()
    {
        var akioRunner = new AkioScreenshotInspectRunner(_project.ProjectPath, ValidPngBytes);
        using var akioKernel = new AkioEditorKernel(
            new AkioEditorOptions { UnityCliPath = "unity-cli.exe", ProjectPath = _project.ProjectPath },
            akioRunner);
        var handler = new UnityScreenshotCaptureHandler();
        var ctx = new SimpleOperationContext(new LocalWorkspaceKernel(_project.ProjectPath), akioKernel, new FileArtifactStore(_project.ProjectPath), new StubCapInspector(true));

        var okEmptyDefault = await handler.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityScreenshotCapture,
            ProjectPath = _project.ProjectPath,
            InputJson = "{}"
        }, ctx, CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, okEmptyDefault.Status);
        Assert.False(akioRunner.LastIncludeUi);

        // Akio sends includeUI=false by default

        var okDefault = await handler.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityScreenshotCapture,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"view":"game"}"""
        }, ctx, CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, okDefault.Status);
        Assert.False(akioRunner.LastIncludeUi);

        // Explicit includeUi=true failing with GAME_VIEW_NOT_FOCUSED returns PreconditionFailed + Next guidance
        akioRunner.FailGameViewNotFocused = true;
        var failedUi = await handler.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityScreenshotCapture,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"view":"game","includeUi":true}"""
        }, ctx, CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, failedUi.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, failedUi.Errors[0].Code);
        Assert.Contains("includeUi=false", failedUi.Errors[0].Message, StringComparison.Ordinal);
        Assert.NotNull(failedUi.Next);

        // Official sends overlay=false by default
        var officialClient = new RecordingOfficialClient();
        officialClient.Enqueue("capture game_view", JsonSerializer.Serialize(new
        {
            base64 = Convert.ToBase64String(ValidPngBytes),
            width = 1280,
            height = 720,
            source = "game"
        }));
        using var officialKernel = new OfficialEditorKernel(new OfficialEditorOptions { ProjectPath = _project.ProjectPath }, officialClient);
        var offHandle = await officialKernel.SubmitAsync(new EditorOperationRequest
        {
            ProjectPath = _project.ProjectPath,
            OperationId = CapabilityIds.UnityScreenshotCapture,
            InputJson = """{"view":"game"}""",
            Mutating = false
        }, CancellationToken.None);
        while ((await officialKernel.GetResultAsync(offHandle, CancellationToken.None)).Status is OperationStatus.Queued or OperationStatus.Running)
        {
            await Task.Delay(10);
        }
        Assert.Equal("false", officialClient.LastParameters?["overlay"]?.ToString());
    }

    [Fact]
    public async Task A4_UnityProfilerSnapshot_EditModeNoFrameTiming_AvoidsUnwarnedVerifiedTrue()
    {
        var artifacts = new FileArtifactStore(_project.ProjectPath);
        var stubEditor = new AuditStubEditorKernel
        {
            ProfilerSnapshotOverride = new UnityProfilerSnapshotData
            {
                SampleSource = "akio:profiler_get_metrics",
                IsPlaying = false,
                DrawCalls = 0,
                Batches = 0,
                TotalAllocatedBytes = 0,
                FrameTimingAvailable = false,
                Verified = true
            }
        };
        var handler = new UnityProfilerSnapshotHandler();
        var ctx = new SimpleOperationContext(new LocalWorkspaceKernel(_project.ProjectPath), stubEditor, artifacts, new StubCapInspector(true));

        var zeroRes = Assert.IsType<OperationResult<UnityProfilerSnapshotData>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.UnityProfilerSnapshot,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"includeFrameTiming":true}"""
            }, ctx, CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, zeroRes.Status);
        Assert.False(zeroRes.Data.FrameTimingAvailable);
        Assert.False(zeroRes.Data.Verified);
        Assert.NotEmpty(zeroRes.Warnings);

        // Non-zero render counters in EditMode without frame timing -> explicit warning must be present
        stubEditor.ProfilerSnapshotOverride = new UnityProfilerSnapshotData
        {
            SampleSource = "stub:profiler",
            IsPlaying = false,
            DrawCalls = 4,
            Batches = 2,
            TotalAllocatedBytes = 1024,
            FrameTimingAvailable = false,
            Verified = true
        };
        var partialRes = Assert.IsType<OperationResult<UnityProfilerSnapshotData>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.UnityProfilerSnapshot,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"includeFrameTiming":true}"""
            }, ctx, CancellationToken.None));
        Assert.False(partialRes.Data.FrameTimingAvailable);
        Assert.NotEmpty(partialRes.Warnings);
    }

    private static BDTool.Contracts.Gateway.ActivityContext NewActivity(string id, string? sessionId = null) => new()
    {
        ActivityId = id,
        TraceId = id,
        Source = ActivitySources.Cli,
        Actor = new ActivityActor
        {
            Type = ActorTypes.Human,
            AgentId = "tester",
            SessionId = sessionId ?? string.Empty
        }
    };

    private sealed class SimpleOperationContext(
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

    private sealed class StubCapInspector(bool available) : ICapabilityInspector
    {
        public Task<CapabilitySnapshot> GetAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new CapabilitySnapshot
            {
                ProviderId = "akio",
                Capabilities = new Dictionary<string, bool>(StringComparer.Ordinal)
                {
                    [CapabilityIds.EditorStatus] = available,
                    [CapabilityIds.EditorToolRead] = available,
                    [CapabilityIds.UnityBuildStatus] = available,
                    [CapabilityIds.UnityScreenshotCapture] = available,
                    [CapabilityIds.UnityProfilerSnapshot] = available
                }
            });
    }

    private sealed class AuditStubEditorKernel : IEditorKernel
    {
        private readonly Dictionary<string, string> _results = new(StringComparer.Ordinal);
        public bool FailScreenshotWithUnfocused { get; set; }
        public UnityProfilerSnapshotData? ProfilerSnapshotOverride { get; set; }

        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderDescriptor
            {
                Id = "akio",
                DisplayName = "Stub Akio",
                Kind = ProviderKinds.Editor,
                ContractVersion = BDToolContract.Version,
                ImplementationVersion = "0.3.0"
            });

        public Task<EditorStatus> GetStatusAsync(EditorStatusRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new EditorStatus { State = "ready", ProjectPath = request.ProjectPath });

        public Task<OperationHandle> SubmitAsync(EditorOperationRequest request, CancellationToken cancellationToken)
        {
            if (request.OperationId == CapabilityIds.UnityScreenshotCapture && FailScreenshotWithUnfocused)
            {
                throw new EditorException(
                    ErrorCodes.PreconditionFailed,
                    "Game View is not focused.",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["upstreamCode"] = "GAME_VIEW_NOT_FOCUSED"
                    });
            }

            var jobId = "stub-" + Guid.NewGuid().ToString("N");
            var output = request.OperationId switch
            {
                CapabilityIds.UnityShaderManage => JsonSerializer.Serialize(new UnityShaderManageData { Action = "find", Message = "ok" }, JsonSerializerOptions.Web),
                CapabilityIds.UnityMaterialManage => JsonSerializer.Serialize(new UnityMaterialManageData { Action = "inspect", AssetPath = "Assets/Mat.mat", Message = "ok" }, JsonSerializerOptions.Web),
                CapabilityIds.UnityRuntimePlayMode => JsonSerializer.Serialize(new UnityRuntimePlayModeData { Action = "status", IsPlaying = false, Verified = true, Message = "ok" }, JsonSerializerOptions.Web),
                CapabilityIds.UnityRenderSettings => JsonSerializer.Serialize(new UnityRenderSettingsData { Action = "get", Verified = true, Message = "ok" }, JsonSerializerOptions.Web),
                CapabilityIds.UnityEditorMenu => JsonSerializer.Serialize(new UnityEditorMenuData { Action = "list", Message = "ok" }, JsonSerializerOptions.Web),
                CapabilityIds.UnityBuildValidate => JsonSerializer.Serialize(new UnityBuildValidateData { Target = "StandaloneWindows64", Valid = true, BuildState = "validated", IsTerminal = true, DryRun = true }, JsonSerializerOptions.Web),
                CapabilityIds.UnityScreenshotCapture => JsonSerializer.Serialize(new UnityScreenshotCapturePayload
                {
                    View = "game",
                    Source = "camera",
                    Width = 1,
                    Height = 1,
                    Encoding = "png",
                    Base64Png = Convert.ToBase64String(ValidPngBytes),
                    Message = "ok"
                }, JsonSerializerOptions.Web),
                CapabilityIds.UnityProfilerSnapshot => JsonSerializer.Serialize(ProfilerSnapshotOverride ?? new UnityProfilerSnapshotData(), JsonSerializerOptions.Web),
                _ => "{}"
            };
            _results[jobId] = output;
            return Task.FromResult(new OperationHandle
            {
                JobId = jobId,
                OperationId = request.OperationId,
                Status = OperationStatus.Completed
            });
        }

        public Task<EditorOperationResult> GetResultAsync(OperationHandle handle, CancellationToken cancellationToken) =>
            Task.FromResult(new EditorOperationResult
            {
                Handle = handle,
                Status = OperationStatus.Completed,
                OutputJson = _results.TryGetValue(handle.JobId ?? string.Empty, out var json) ? json : "{}"
            });

        public Task CancelAsync(OperationHandle handle, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class AkioUnknownProbeRunner(string projectPath) : IUnityCliProcessRunner
    {
        public Task<UnityCliProcessResult> RunAsync(UnityCliInvocation invocation, CancellationToken cancellationToken)
        {
            var args = string.Join(" ", invocation.Arguments);
            if (args.Contains("editor status", StringComparison.Ordinal))
            {
                return Task.FromResult(SuccessJson(JsonSerializer.Serialize(new
                {
                    state = "ready",
                    projectPath,
                    pid = 999
                })));
            }

            if (args.Contains("tool schema bdtool_read_only_probe", StringComparison.Ordinal))
            {
                return Task.FromResult(new UnityCliProcessResult
                {
                    ExitCode = 2,
                    Stdout = """{"success":false,"errors":[{"code":"INVALID_ARGUMENT","message":"INVALID_ARGUMENT: Unknown tool `bdtool_read_only_probe`."}]}""",
                    Stderr = string.Empty
                });
            }

            if (args.Contains("tool call get_scene_info", StringComparison.Ordinal))
            {
                return Task.FromResult(SuccessJson("""{"sceneName":"SampleScene","scenePath":"Assets/Scenes/SampleScene.unity","isLoaded":true,"isActive":true,"isDirty":true}"""));
            }

            if (args.Contains("tool call get_hierarchy", StringComparison.Ordinal))
            {
                return Task.FromResult(SuccessJson("""{"sceneName":"SampleScene","objectCount":2,"hierarchy":[{"name":"A"},{"name":"B"}]}"""));
            }

            if (args.Contains("tool call get_editor_state", StringComparison.Ordinal))
            {
                return Task.FromResult(SuccessJson("""{"isPlaying":false,"productName":"MyGame","platform":"WindowsEditor"}"""));
            }

            throw new InvalidOperationException("Unexpected args: " + args);
        }
    }

    private sealed class AkioInspectRunner(string projectPath) : IUnityCliProcessRunner
    {
        public bool LastIncludeComponents { get; private set; }

        public Task<UnityCliProcessResult> RunAsync(UnityCliInvocation invocation, CancellationToken cancellationToken)
        {
            var args = string.Join(" ", invocation.Arguments);
            if (args.Contains("editor status", StringComparison.Ordinal))
            {
                return Task.FromResult(SuccessJson(JsonSerializer.Serialize(new { state = "ready", projectPath, pid = 999 })));
            }

            if (args.Contains("tool schema get_hierarchy", StringComparison.Ordinal))
            {
                return Task.FromResult(SuccessJson("""{"name":"get_hierarchy","mutating":false,"params_schema":{}}"""));
            }

            if (args.Contains("tool call get_hierarchy", StringComparison.Ordinal))
            {
                var jsonIdx = invocation.Arguments.IndexOf("--json");
                var inputJson = invocation.Arguments[jsonIdx + 1];
                using var doc = JsonDocument.Parse(inputJson);
                LastIncludeComponents = doc.RootElement.TryGetProperty("includeComponents", out var inc) && inc.GetBoolean();
                return Task.FromResult(SuccessJson(
                    """{"sceneName":"SampleScene","isPrefabMode":false,"objectCount":1,"hierarchy":[{"name":"Main Camera","path":"/Main Camera","isActive":true,"components":["Transform","Camera"]}]}"""));
            }

            throw new InvalidOperationException("Unexpected args: " + args);
        }
    }

    private sealed class AkioNoBuildHistoryRunner(string projectPath) : IUnityCliProcessRunner
    {
        public Task<UnityCliProcessResult> RunAsync(UnityCliInvocation invocation, CancellationToken cancellationToken)
        {
            var args = string.Join(" ", invocation.Arguments);
            if (args.Contains("editor status", StringComparison.Ordinal))
            {
                return Task.FromResult(SuccessJson(JsonSerializer.Serialize(new { state = "ready", projectPath, pid = 999 })));
            }

            if (args.Contains("tool schema get_build_status", StringComparison.Ordinal))
            {
                return Task.FromResult(SuccessJson("""{"name":"get_build_status","mutating":false,"params_schema":{}}"""));
            }

            throw new InvalidOperationException("Unexpected args: " + args);
        }
    }

    private sealed class AkioScreenshotInspectRunner(string projectPath, byte[] pngBytes) : IUnityCliProcessRunner
    {
        public bool LastIncludeUi { get; private set; }
        public bool FailGameViewNotFocused { get; set; }

        public Task<UnityCliProcessResult> RunAsync(UnityCliInvocation invocation, CancellationToken cancellationToken)
        {
            var args = string.Join(" ", invocation.Arguments);
            if (args.Contains("editor status", StringComparison.Ordinal))
            {
                return Task.FromResult(SuccessJson(JsonSerializer.Serialize(new { state = "ready", projectPath, pid = 999 })));
            }

            if (args.Contains("tool schema capture_screenshot", StringComparison.Ordinal))
            {
                return Task.FromResult(SuccessJson("""{"name":"capture_screenshot","mutating":true,"params_schema":{}}"""));
            }

            if (args.Contains("tool call execute_menu_item", StringComparison.Ordinal))
            {
                return Task.FromResult(SuccessJson("""{"executed":true}"""));
            }

            if (args.Contains("tool call capture_screenshot", StringComparison.Ordinal))
            {
                var jsonIdx = invocation.Arguments.IndexOf("--json");
                using var doc = JsonDocument.Parse(invocation.Arguments[jsonIdx + 1]);
                LastIncludeUi = doc.RootElement.TryGetProperty("includeUI", out var ui) && ui.GetBoolean();

                if (FailGameViewNotFocused)
                {
                    return Task.FromResult(new UnityCliProcessResult
                    {
                        ExitCode = 4,
                        Stdout = """{"success":false,"data":{"code":"GAME_VIEW_NOT_FOCUSED","error":"Focus the Game View before capturing UI."}}""",
                        Stderr = string.Empty
                    });
                }

                return Task.FromResult(SuccessJson(JsonSerializer.Serialize(new
                {
                    captureMode = "game",
                    width = 1280,
                    height = 720,
                    base64Data = Convert.ToBase64String(pngBytes),
                    message = "captured"
                })));
            }

            throw new InvalidOperationException("Unexpected args: " + args);
        }
    }

    private sealed class RecordingOfficialClient : IOfficialPipelineClient
    {
        private readonly Queue<(string Command, string Json)> _responses = new();
        public Dictionary<string, object?>? LastParameters { get; private set; }

        public void Enqueue(string command, string json) => _responses.Enqueue((command, json));

        public void Dispose()
        {
        }

        public Task<OfficialPipelineStatusSnapshot> GetStatusAsync(string projectPath, int timeoutMilliseconds, CancellationToken cancellationToken) =>
            Task.FromResult(new OfficialPipelineStatusSnapshot { State = "ready", ProjectPath = projectPath, UnityVersion = "6000.6.0f1" });

        public Task<JsonElement> ExecuteAsync(
            string projectPath,
            string command,
            IReadOnlyDictionary<string, object?> parameters,
            int timeoutMilliseconds,
            CancellationToken cancellationToken)
        {
            LastParameters = new Dictionary<string, object?>(parameters, StringComparer.Ordinal);
            var (expectedCmd, json) = _responses.Dequeue();
            Assert.Equal(expectedCmd, command);
            using var doc = JsonDocument.Parse(json);
            return Task.FromResult(doc.RootElement.Clone());
        }
    }

    private static UnityCliProcessResult SuccessJson(string dataJson) => new()
    {
        ExitCode = 0,
        Stdout = "{\"success\":true,\"errors\":[],\"warnings\":[],\"data\":" + dataJson + "}",
        Stderr = string.Empty
    };
}
