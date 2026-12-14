using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Activity;
using BDTool.Application;
using BDTool.Composition;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Jobs;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Contracts.Workbench;
using BDTool.Contracts.Workspace;
using BDTool.Core.Projects;
using BDTool.Core.Unity;
using BDTool.Mcp;
using BDTool.Operations.Catalog;
using BDTool.Operations.Handlers;
using BDTool.Operations.Unity;
using BDTool.Orchestration;
using BDTool.Orchestration.Workbench;
using BDTool.Provider.Local;
using BDTool.Tests.Support;
using ModelContextProtocol.Protocol;

namespace BDTool.Tests;

public sealed class Stage25CollaborationGovernanceTests : IDisposable
{
    private readonly TemporaryProjectDirectory _project = new();

    public Stage25CollaborationGovernanceTests()
    {
        Directory.CreateDirectory(Path.Combine(_project.ProjectPath, "Assets", "Scripts"));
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
    public async Task S25_1_ProjectContext_ProbesHostSubagentCapability_And_FormationIdentityBackfill()
    {
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Assets", "Scripts", "Hero.cs"),
            "public class Hero {}\n");

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _project.ProjectPath,
            CatalogPath = RepoPaths.CatalogFile
        });

        var previousEnv = Environment.GetEnvironmentVariable("BDTOOL_HOST_SUBAGENTS");
        try
        {
            Environment.SetEnvironmentVariable("BDTOOL_HOST_SUBAGENTS", null);
            var ctxOff = Assert.IsType<OperationResult<ProjectContextData>>(
                await runtime.Gateway.ExecuteAsync(new OperationRequest
                {
                    OperationId = "project.context",
                    ProjectPath = _project.ProjectPath,
                    InputJson = "{}"
                }, NewActivity("s25-ctx-off"), CancellationToken.None));

            Assert.Equal(OperationStatus.Completed, ctxOff.Status);
            Assert.NotNull(ctxOff.Data.Collaboration);
            Assert.False(ctxOff.Data.Collaboration!.HostSubagentDispatchSupported);
            Assert.Equal("single-coordinator-sequential", ctxOff.Data.Collaboration.FallbackMode);
            Assert.Contains("implementer", ctxOff.Data.Collaboration.AvailableMcpProfiles);
            Assert.Contains("reviewer", ctxOff.Data.Collaboration.AvailableMcpProfiles);

            Environment.SetEnvironmentVariable("BDTOOL_HOST_SUBAGENTS", "true");
            var ctxOn = Assert.IsType<OperationResult<ProjectContextData>>(
                await runtime.Gateway.ExecuteAsync(new OperationRequest
                {
                    OperationId = "project.context",
                    ProjectPath = _project.ProjectPath,
                    InputJson = "{}"
                }, NewActivity("s25-ctx-on"), CancellationToken.None));
            Assert.True(ctxOn.Data.Collaboration!.HostSubagentDispatchSupported);
        }
        finally
        {
            Environment.SetEnvironmentVariable("BDTOOL_HOST_SUBAGENTS", previousEnv);
        }

        // formation.create + seat-assign + task-claim with agentId/sessionId
        const string formationId = "fmt-s25-identity";
        var createRes = Assert.IsType<OperationResult<FormationCreateData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = "formation.create",
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new
                {
                    formationId,
                    objective = "Stage 25 身份回填验证",
                    seats = new object[]
                    {
                        new
                        {
                            seatId = "exec-1",
                            role = "executor",
                            displayName = "Executor 1",
                            dispatchMode = "manual",
                            access = "write",
                            writePaths = new[] { "Assets/Scripts/Hero.cs" },
                            agentId = "host-agent-001",
                            sessionId = "ses-001"
                        },
                        new
                        {
                            seatId = "rev-1",
                            role = "reviewer",
                            displayName = "Reviewer 1",
                            dispatchMode = "manual",
                            access = "read"
                        }
                    },
                    tasks = new object[]
                    {
                        new
                        {
                            taskId = "task-1",
                            title = "Modify Hero",
                            executorSeatId = "exec-1",
                            reviewerSeatId = "rev-1",
                            access = "write",
                            writePaths = new[] { "Assets/Scripts/Hero.cs" }
                        }
                    },
                    dryRun = false
                })
            }, NewActivity("s25-fmt-create"), CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, createRes.Status);
        var execSeat = Assert.Single(createRes.Data.Formation.Seats, s => s.Id == "exec-1");
        Assert.Equal("host-agent-001", execSeat.AgentId);
        Assert.Equal("ses-001", execSeat.SessionId);

        var seatAssignRes = Assert.IsType<OperationResult<FormationCommandData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = "formation.seat-assign",
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new
                {
                    formationId,
                    seatId = "exec-2",
                    role = "executor",
                    displayName = "Executor 2",
                    dispatchMode = "manual",
                    access = "write",
                    writePaths = new[] { "Assets/Scripts/Enemy.cs" },
                    agentId = "host-agent-002",
                    sessionId = "ses-002"
                })
            }, NewActivity("s25-seat-assign"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, seatAssignRes.Status);
        var execSeat2 = Assert.Single(seatAssignRes.Data.Formation.Seats, s => s.Id == "exec-2");
        Assert.Equal("host-agent-002", execSeat2.AgentId);

        var claimRes = Assert.IsType<OperationResult<FormationTaskOperationData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationTaskClaim,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new
                {
                    formationId,
                    taskId = "task-1",
                    seatId = "exec-1",
                    agentId = "host-agent-claimed",
                    sessionId = "ses-claimed",
                    dryRun = false
                })
            }, NewActivity("s25-claim"), CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, claimRes.Status);
        Assert.Equal("exec-1", claimRes.Data.RecommendedHolderId);
        Assert.Equal("write", claimRes.Data.Access);
        Assert.Equal(new[] { "Assets/Scripts/Hero.cs" }, claimRes.Data.WritePaths);
        Assert.Equal("host-agent-claimed", claimRes.Data.AgentId);
        Assert.Equal("ses-claimed", claimRes.Data.SessionId);

        // Verify project.context reports activeFormationCount == 1
        var ctxAfter = Assert.IsType<OperationResult<ProjectContextData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = "project.context",
                ProjectPath = _project.ProjectPath,
                InputJson = "{}"
            }, NewActivity("s25-ctx-after"), CancellationToken.None));
        Assert.Equal(1, ctxAfter.Data.Collaboration!.ActiveFormationCount);
        Assert.Contains(formationId, ctxAfter.Data.Collaboration.ActiveFormationIds);
    }

    [Fact]
    public async Task S25_2_FormationWorkspaceScopeGuard_EnforcesHolderId_ReadOnlySeats_And_WritePaths()
    {
        var heroPath = Path.Combine(_project.ProjectPath, "Assets", "Scripts", "Hero.cs");
        var enemyPath = Path.Combine(_project.ProjectPath, "Assets", "Scripts", "Enemy.cs");
        File.WriteAllText(heroPath, "public class Hero { public int Hp = 10; }\n");
        File.WriteAllText(enemyPath, "public class Enemy { public int Hp = 20; }\n");

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _project.ProjectPath,
            CatalogPath = RepoPaths.CatalogFile
        });

        const string formationId = "fmt-s25-scope";
        await runtime.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = "formation.create",
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new
            {
                formationId,
                objective = "写边界硬拦截测试",
                seats = new object[]
                {
                    new
                    {
                        seatId = "exec-hero",
                        role = "executor",
                        access = "write",
                        writePaths = new[] { "Assets/Scripts/Hero.cs" },
                        agentId = "agent-hero"
                    },
                    new
                    {
                        seatId = "rev-1",
                        role = "reviewer",
                        access = "read"
                    }
                },
                tasks = new object[]
                {
                    new
                    {
                        taskId = "task-hero",
                        title = "Edit Hero",
                        executorSeatId = "exec-hero",
                        reviewerSeatId = "rev-1",
                        access = "write",
                        writePaths = new[] { "Assets/Scripts/Hero.cs" }
                    }
                },
                dryRun = false
            })
        }, NewActivity("s25-scope-create"), CancellationToken.None);

        await runtime.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.FormationTaskClaim,
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new
            {
                formationId,
                taskId = "task-hero",
                seatId = "exec-hero",
                dryRun = false
            })
        }, NewActivity("s25-scope-claim"), CancellationToken.None);

        var heroRead = Assert.IsType<OperationResult<WorkspaceReadResult>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.WorkspaceRead,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"relativePath":"Assets/Scripts/Hero.cs"}"""
            }, NewActivity("s25-read-hero"), CancellationToken.None));

        var enemyRead = Assert.IsType<OperationResult<WorkspaceReadResult>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.WorkspaceRead,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"relativePath":"Assets/Scripts/Enemy.cs"}"""
            }, NewActivity("s25-read-enemy"), CancellationToken.None));

        // 1. Missing holderId rejected
        var missingHolder = await runtime.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.WorkspacePatch,
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new
            {
                relativePath = "Assets/Scripts/Hero.cs",
                expectedSha256 = heroRead.Data.Sha256,
                edits = new[] { new { oldText = "Hp = 10", newText = "Hp = 99" } },
                dryRun = false
            })
        }, NewActivity("s25-no-holder"), CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, missingHolder.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, missingHolder.Errors[0].Code);

        // 2. Reviewer seat rejected
        var reviewerWrite = await runtime.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = "workspace.apply",
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new
            {
                relativePath = "Assets/Scripts/Hero.cs",
                content = "// hacked by reviewer\n",
                expectedSha256 = heroRead.Data.Sha256,
                holderId = "rev-1",
                dryRun = false
            })
        }, NewActivity("s25-rev-write"), CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, reviewerWrite.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, reviewerWrite.Errors[0].Code);

        // 3. Out-of-scope writePaths rejected
        var outOfScope = await runtime.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.WorkspacePatch,
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new
            {
                relativePath = "Assets/Scripts/Enemy.cs",
                expectedSha256 = enemyRead.Data.Sha256,
                edits = new[] { new { oldText = "Hp = 20", newText = "Hp = 50" } },
                holderId = "exec-hero",
                dryRun = false
            })
        }, NewActivity("s25-oob"), CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, outOfScope.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, outOfScope.Errors[0].Code);

        // 4. Rename symbol touching Enemy.cs with exec-hero rejected
        var renameOob = await runtime.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = "workspace.rename-symbol",
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new
            {
                oldName = "Enemy",
                newName = "Monster",
                glob = "Assets/Scripts/Enemy.cs",
                holderId = "exec-hero",
                dryRun = false
            })
        }, NewActivity("s25-rename-oob"), CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, renameOob.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, renameOob.Errors[0].Code);

        // 5. Authorized executor using bound agentId within writePaths succeeds
        var validPatch = Assert.IsType<OperationResult<WorkspacePatchResult>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.WorkspacePatch,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new
                {
                    relativePath = "Assets/Scripts/Hero.cs",
                    expectedSha256 = heroRead.Data.Sha256,
                    edits = new[] { new { oldText = "Hp = 10", newText = "Hp = 42" } },
                    holderId = "agent-hero",
                    dryRun = false
                })
            }, NewActivity("s25-valid-patch"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, validPatch.Status);
        Assert.Contains("Hp = 42", File.ReadAllText(heroPath));
    }

    [Fact]
    public async Task S25_2_ApplicationGateway_EditorWriteMutex_CoversRuntimeOps_And_BlocksReviewerSeat()
    {
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var activityStore = new FileActivityStore(_project.ProjectPath);
        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);
        var jobStore = new FileJobStore(_project.ProjectPath);
        var artifactStore = new FileArtifactStore(_project.ProjectPath);

        var formation = new FileFormationService(_project.ProjectPath);
        await formation.CreateFormationAsync(new CreateFormationRequest
        {
            FormationId = "fmt-editor-gate",
            Objective = "Editor lock & reviewer block",
            RequestId = "req-1"
        }, CancellationToken.None);
        await formation.AddSeatAsync(new AddSeatRequest
        {
            FormationId = "fmt-editor-gate",
            SeatId = "rev-1",
            Role = SeatRoles.Reviewer,
            DisplayName = "Reviewer",
            Access = WorkspaceAccesses.Read,
            AgentId = "rev-agent-id",
            RequestId = "req-2"
        }, CancellationToken.None);

        var editorProvider = new ProviderDescriptor
        {
            Id = "stub-editor",
            DisplayName = "Stub Editor",
            Kind = ProviderKinds.Editor,
            ContractVersion = BDToolContract.Version,
            ImplementationVersion = "1.0.0",
            Capabilities = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                [CapabilityIds.EditorStatus] = true,
                ["unity.runtime.playmode"] = true
            }
        };
        var providers = new[] { await workspace.DescribeAsync(CancellationToken.None), editorProvider };

        var stubEditor = new BlockingPlayModeEditorKernel();
        var handlers = new OperationHandlerRegistry()
            .Register(new UnityRuntimePlayModeHandler());
        var capabilities = new CatalogCapabilityInspector(catalog, handlers, providers);
        var contextFactory = new OperationContextFactory(workspace, artifactStore, capabilities, stubEditor);
        var mutex = new FileEditorWriteMutex(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(10));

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
            executionProviderId: "local",
            jobStore: jobStore,
            editorWriteMutex: mutex);

        // 1. Reviewer agent rejected on runtime playmode start
        var reviewerRes = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = "unity.runtime.playmode",
                ProjectPath = _project.ProjectPath,
                InputJson = """{"action":"start"}"""
            },
            new ActivityContext
            {
                ActivityId = "s25-ed-rev",
                TraceId = "s25-ed-rev",
                Source = ActivitySources.Mcp,
                Actor = new ActivityActor { Type = ActorTypes.Ai, AgentId = "rev-agent-id" }
            },
            CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, reviewerRes.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, reviewerRes.Errors[0].Code);

        // 2. Concurrent runtime playmode start blocked by FileEditorWriteMutex, while status is allowed
        var firstTask = gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = "unity.runtime.playmode",
                ProjectPath = _project.ProjectPath,
                InputJson = """{"action":"start"}"""
            },
            NewActivity("s25-ed-first"),
            CancellationToken.None);

        await stubEditor.EnteredSubmit.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var statusWhileLocked = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = "unity.runtime.playmode",
                ProjectPath = _project.ProjectPath,
                InputJson = """{"action":"status"}"""
            },
            NewActivity("s25-ed-status"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, statusWhileLocked.Status);

        var secondWhileLocked = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = "unity.runtime.playmode",
                ProjectPath = _project.ProjectPath,
                InputJson = """{"action":"start"}"""
            },
            NewActivity("s25-ed-second"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, secondWhileLocked.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, secondWhileLocked.Errors[0].Code);

        stubEditor.ReleaseSubmit.TrySetResult(true);
        var firstRes = await firstTask;
        Assert.Equal(OperationStatus.Completed, firstRes.Status);
    }

    [Fact]
    public async Task S25_3_McpProfiles_ImplementerAndReviewer_PruneTools_EnforceInvoker_And_ConfigPassthrough()
    {
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);

        var implementer = McpToolCatalog.CreateList(catalog, "implementer");
        Assert.Contains(implementer.Tools, t => t.Name == "workspace.patch");
        Assert.Contains(implementer.Tools, t => t.Name == "formation.status");
        Assert.Contains(implementer.Tools, t => t.Name == "formation.task-claim");
        Assert.Contains(implementer.Tools, t => t.Name == "formation.task-release");
        Assert.Contains(implementer.Tools, t => t.Name == "formation.task-submit");
        Assert.Contains(implementer.Tools, t => t.Name == "unity.script.create");
        Assert.Contains(implementer.Tools, t => t.Name == "unity.tests.run");
        Assert.DoesNotContain(implementer.Tools, t => t.Name == "formation.create");
        Assert.DoesNotContain(implementer.Tools, t => t.Name == "formation.seat-assign");
        Assert.DoesNotContain(implementer.Tools, t => t.Name == "formation.task-create");
        Assert.DoesNotContain(implementer.Tools, t => t.Name == "formation.task-review");
        Assert.DoesNotContain(implementer.Tools, t => t.Name == "formation.close");
        Assert.DoesNotContain(implementer.Tools, t => t.Name == "unity.scene.open");
        Assert.DoesNotContain(implementer.Tools, t => t.Name == "git.restore");

        var reviewer = McpToolCatalog.CreateList(catalog, "reviewer");
        Assert.Contains(reviewer.Tools, t => t.Name == "git.diff");
        Assert.Contains(reviewer.Tools, t => t.Name == "formation.status");
        Assert.Contains(reviewer.Tools, t => t.Name == "formation.review-bundle");
        Assert.Contains(reviewer.Tools, t => t.Name == "formation.task-review");
        Assert.DoesNotContain(reviewer.Tools, t => t.Name == "workspace.patch");
        Assert.DoesNotContain(reviewer.Tools, t => t.Name == "formation.create");
        Assert.DoesNotContain(reviewer.Tools, t => t.Name == "formation.task-claim");
        Assert.DoesNotContain(reviewer.Tools, t => t.Name == "formation.task-release");

        // McpOperationInvoker enforces profile on CallTool
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _project.ProjectPath,
            CatalogPath = RepoPaths.CatalogFile
        });
        var invoker = new McpOperationInvoker(
            runtime.Gateway,
            _project.ProjectPath,
            catalog: runtime.Catalog,
            profile: "implementer",
            holderId: "exec-1");

        var deniedCall = await invoker.InvokeAsync(new CallToolRequestParams
        {
            Name = "formation.create",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["objective"] = JsonDocument.Parse("\"should be blocked\"").RootElement
            }
        }, CancellationToken.None);
        Assert.True(deniedCall.IsError);
        Assert.Contains(ErrorCodes.CapabilityUnsupported, Assert.IsType<TextContentBlock>(deniedCall.Content[0]).Text);

        // GatewayToolBridge enforces profile
        var bridge = new GatewayToolBridge(runtime.Catalog, runtime.Gateway, profile: "reviewer");
        var defs = bridge.GetToolDefinitions();
        Assert.Contains(defs, d => d.OperationId == "formation.task-review");
        Assert.DoesNotContain(defs, d => d.OperationId == "workspace.patch");

        var bridgeDenied = await bridge.ExecuteToolAsync(
            "workspace__patch",
            "{}",
            "call-1",
            _project.ProjectPath,
            AgentPermissionMode.AutoApprove,
            "rev-1",
            "ses-1",
            "trace-1",
            null,
            CancellationToken.None);
        Assert.True(bridgeDenied.IsError);
        Assert.Equal("PERMISSION_DENIED", bridgeDenied.ToolCall.ErrorCode);

        // config --profile implementer --domains workspace,formation
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exitCode = await McpEntrypoint.RunAsync(
            new[]
            {
                "config",
                "--project", _project.ProjectPath,
                "--format", "codex",
                "--profile", "implementer",
                "--domains", "workspace,formation"
            },
            stdout,
            stderr);
        Assert.Equal(0, exitCode);
        Assert.Contains("\"--profile\", \"implementer\"", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("\"--domains\", \"workspace,formation\"", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task S25_4_EvidenceBackedSubmissionAndReview_VerifiesActivityJobsAndArtifacts()
    {
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Assets", "Scripts", "FeatureA.cs"),
            "public class FeatureA {}\n");
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Assets", "Scripts", "FeatureB.cs"),
            "public class FeatureB {}\n");

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _project.ProjectPath,
            CatalogPath = RepoPaths.CatalogFile
        });

        // Create real Activity, Job, and Artifact on disk
        var actStore = new FileActivityStore(_project.ProjectPath);
        await actStore.RecordAsync(new ActivityRecord
        {
            ActivityId = "act-s25-ok",
            TraceId = "act-s25-ok",
            OperationId = "workspace.patch",
            Status = OperationStatus.Completed,
            StartedAt = DateTimeOffset.UtcNow.AddSeconds(-2),
            FinishedAt = DateTimeOffset.UtcNow,
            ExitCode = 0,
            Actor = new ActivityActor { Type = ActorTypes.Ai }
        }, CancellationToken.None);

        var jobStore = new FileJobStore(_project.ProjectPath);
        await jobStore.UpsertAsync(new JobRecord
        {
            JobId = "job-s25-test",
            OperationId = "unity.tests.run",
            Status = OperationStatus.Completed,
            CreatedAtUtc = DateTimeOffset.UtcNow.AddSeconds(-2),
            UpdatedAtUtc = DateTimeOffset.UtcNow
        }, CancellationToken.None);

        var artifactPath = Path.Combine(_project.ProjectPath, ".bdtool", "artifacts", "test-report.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(artifactPath)!);
        File.WriteAllText(artifactPath, "all tests passed");

        const string formationId = "fmt-s25-evidence";
        var createRes = await runtime.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = "formation.create",
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new
            {
                formationId,
                objective = "证据化交付测试",
                seats = new object[]
                {
                    new { seatId = "exec-1", role = "executor", access = "write", writePaths = new[] { "Assets/Scripts" } },
                    new { seatId = "rev-1", role = "reviewer", access = "read" }
                },
                tasks = new object[]
                {
                    new
                    {
                        taskId = "task-ok",
                        title = "Verified Task",
                        executorSeatId = "exec-1",
                        reviewerSeatId = "rev-1",
                        access = "write",
                        writePaths = new[] { "Assets/Scripts/FeatureA.cs" }
                    },
                    new
                    {
                        taskId = "task-missing",
                        title = "Missing Evidence Task",
                        executorSeatId = "exec-1",
                        reviewerSeatId = "rev-1",
                        access = "write",
                        writePaths = new[] { "Assets/Scripts/FeatureB.cs" }
                    }
                },
                dryRun = false
            })
        }, NewActivity("s25-ev-create"), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, createRes.Status);

        // Task 1: complete verified evidence
        var claim1 = await runtime.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.FormationTaskClaim,
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new { formationId, taskId = "task-ok", seatId = "exec-1", dryRun = false })
        }, NewActivity("s25-ev-claim-1"), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, claim1.Status);

        var submitOk = Assert.IsType<OperationResult<FormationTaskOperationData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationTaskSubmit,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new
                {
                    formationId,
                    taskId = "task-ok",
                    seatId = "exec-1",
                    summary = "完成 FeatureA 并通过测试",
                    changedPaths = new[] { "Assets/Scripts/FeatureA.cs" },
                    activityIds = new[] { "act-s25-ok" },
                    testJobIds = new[] { "job-s25-test" },
                    artifactPaths = new[] { ".bdtool/artifacts/test-report.txt" },
                    dryRun = false
                })
            }, NewActivity("s25-ev-sub-1"), CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, submitOk.Status);
        Assert.NotNull(submitOk.Data.EvidenceVerification);
        Assert.True(submitOk.Data.EvidenceVerification!.AllVerified);
        Assert.Empty(submitOk.Warnings);

        var reviewStrictOk = Assert.IsType<OperationResult<FormationTaskOperationData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationTaskReview,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new
                {
                    formationId,
                    taskId = "task-ok",
                    reviewerSeatId = "rev-1",
                    passed = true,
                    requireVerifiedEvidence = true,
                    comment = "证据核验通过",
                    dryRun = false
                })
            }, NewActivity("s25-ev-rev-1"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, reviewStrictOk.Status);
        Assert.Equal(FormationTaskStates.Passed, reviewStrictOk.Data.TaskState);

        // Task 2: missing activity/job rejected under requireVerifiedEvidence=true
        var claim2 = await runtime.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.FormationTaskClaim,
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new { formationId, taskId = "task-missing", seatId = "exec-1", dryRun = false })
        }, NewActivity("s25-ev-claim-2"), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, claim2.Status);

        var submitMissing = Assert.IsType<OperationResult<FormationTaskOperationData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationTaskSubmit,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new
                {
                    formationId,
                    taskId = "task-missing",
                    seatId = "exec-1",
                    summary = "提交缺失证据",
                    activityIds = new[] { "act-does-not-exist" },
                    testJobIds = new[] { "job-does-not-exist" },
                    dryRun = false
                })
            }, NewActivity("s25-ev-sub-2"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, submitMissing.Status);
        Assert.False(submitMissing.Data.EvidenceVerification!.AllVerified);
        Assert.Contains(submitMissing.Warnings, w => w.Code == "FORMATION_EVIDENCE_UNVERIFIED");

        var reviewStrictBlocked = Assert.IsType<OperationResult<FormationTaskOperationData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationTaskReview,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new
                {
                    formationId,
                    taskId = "task-missing",
                    reviewerSeatId = "rev-1",
                    passed = true,
                    requireVerifiedEvidence = true,
                    dryRun = false
                })
            }, NewActivity("s25-ev-rev-blocked"), CancellationToken.None));
        Assert.Equal(OperationStatus.Failed, reviewStrictBlocked.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, reviewStrictBlocked.Errors[0].Code);
        Assert.False(reviewStrictBlocked.Data.EvidenceVerification!.AllVerified);
    }

    [Fact]
    public async Task S25_5_TimeoutConvergence_TransitionsExpiredFormationToTimedOut_ReleasesLeases_And_GcArchivesIt()
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _project.ProjectPath,
            CatalogPath = RepoPaths.CatalogFile
        });

        const string formationId = "fmt-s25-timeout";
        await runtime.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = "formation.create",
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new
            {
                formationId,
                objective = "超时自动收敛测试",
                budget = new { timeoutMinutes = 1 },
                seats = new object[]
                {
                    new { seatId = "exec-1", role = "executor", access = "write", writePaths = new[] { "Assets/Scripts" } },
                    new { seatId = "rev-1", role = "reviewer", access = "read" }
                },
                tasks = new object[]
                {
                    new
                    {
                        taskId = "task-1",
                        title = "Stalled task",
                        executorSeatId = "exec-1",
                        reviewerSeatId = "rev-1",
                        access = "write",
                        writePaths = new[] { "Assets/Scripts" }
                    }
                },
                dryRun = false
            })
        }, NewActivity("s25-to-create"), CancellationToken.None);

        await runtime.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.WorkspaceLease,
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new
            {
                action = "acquire",
                relativePath = "Assets/Scripts",
                holderId = "exec-1",
                ttlSeconds = 600,
                dryRun = false
            })
        }, NewActivity("s25-to-lease"), CancellationToken.None);

        // Backdate updatedAt by 10 minutes (> timeoutMinutes=1)
        var fmtFile = Path.Combine(_project.ProjectPath, ".bdtool", "state", "formations", formationId + ".json");
        var fmtJson = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(fmtFile))!;
        var rawText = File.ReadAllText(fmtFile);
        var oldTimestamp = DateTimeOffset.UtcNow.AddMinutes(-10).ToString("O");
        var node = System.Text.Json.Nodes.JsonNode.Parse(rawText)!.AsObject();
        node["updatedAt"] = oldTimestamp;
        File.WriteAllText(fmtFile, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        var statusRes = Assert.IsType<OperationResult<FormationStatusOperationData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationStatus,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new { formationId, includeTraces = true })
            }, NewActivity("s25-to-status"), CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, statusRes.Status);
        Assert.Contains(formationId, statusRes.Data.TimedOutFormationIds);
        Assert.Equal(0, statusRes.Data.ActiveFormationCount);
        Assert.Empty(statusRes.Data.ActiveLeases);
        var fmtOut = Assert.Single(statusRes.Data.Formations);
        Assert.Equal(FormationStatuses.TimedOut, fmtOut.Status);
        Assert.Equal(FormationTaskStates.Cancelled, fmtOut.Tasks[0].State);
        Assert.Contains(statusRes.Data.CollaborationTrace, e => e.Kind == "formation.timed-out");

        // Backdate TimedOut formation > 1h so ProjectGc archives it automatically
        var timedOutNode = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(fmtFile))!.AsObject();
        var oldGcTime = DateTimeOffset.UtcNow.AddHours(-2);
        timedOutNode["updatedAt"] = oldGcTime.ToString("O");
        File.WriteAllText(fmtFile, timedOutNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.SetLastWriteTimeUtc(fmtFile, oldGcTime.UtcDateTime);

        var gcRes = Assert.IsType<OperationResult<ProjectGcData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = "project.gc",
                ProjectPath = _project.ProjectPath,
                InputJson = """{"dryRun":false,"archiveZombieFormations":true}"""
            }, NewActivity("s25-to-gc"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, gcRes.Status);
        Assert.Contains(formationId, gcRes.Data.ArchivedFormationIds);
    }

    private static ActivityContext NewActivity(string id) => new()
    {
        ActivityId = id,
        TraceId = id,
        Source = ActivitySources.Cli,
        Actor = new ActivityActor { Type = ActorTypes.Human, AgentId = "tester" }
    };

    private sealed class BlockingPlayModeEditorKernel : IEditorKernel
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _outputs = new();
        public TaskCompletionSource<bool> EnteredSubmit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> ReleaseSubmit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderDescriptor
            {
                Id = "stub-editor",
                DisplayName = "Stub Editor",
                Kind = ProviderKinds.Editor,
                ContractVersion = BDToolContract.Version,
                ImplementationVersion = "1.0.0"
            });

        public Task<EditorStatus> GetStatusAsync(EditorStatusRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new EditorStatus
            {
                State = "ready",
                ProjectPath = request.ProjectPath,
                Message = "ready"
            });

        public async Task<OperationHandle> SubmitAsync(EditorOperationRequest request, CancellationToken cancellationToken)
        {
            using var doc = JsonDocument.Parse(request.InputJson);
            var action = doc.RootElement.TryGetProperty("action", out var actEl) ? actEl.GetString() : "status";
            if (!string.Equals(action, "status", StringComparison.OrdinalIgnoreCase))
            {
                EnteredSubmit.TrySetResult(true);
                await ReleaseSubmit.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            var jobId = Guid.NewGuid().ToString("N");
            _outputs[jobId] = JsonSerializer.Serialize(new
            {
                action = action ?? "status",
                isPlaying = string.Equals(action, "start", StringComparison.OrdinalIgnoreCase),
                isPaused = false,
                isCompiling = false,
                hasCompilationErrors = false,
                changed = !string.Equals(action, "status", StringComparison.OrdinalIgnoreCase),
                verified = true
            });

            return new OperationHandle
            {
                JobId = jobId,
                OperationId = request.OperationId,
                Status = OperationStatus.Completed
            };
        }

        public Task<EditorOperationResult> GetResultAsync(OperationHandle handle, CancellationToken cancellationToken) =>
            Task.FromResult(new EditorOperationResult
            {
                Status = OperationStatus.Completed,
                OutputJson = _outputs.TryGetValue(handle.JobId, out var json) ? json : "{}"
            });

        public Task CancelAsync(OperationHandle handle, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
