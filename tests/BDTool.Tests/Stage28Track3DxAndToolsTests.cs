using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Activity;
using BDTool.Application.Serialization;
using BDTool.Contracts;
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
using BDTool.Core.Capabilities;
using BDTool.Core.Workspace;
using BDTool.Operations.Formation;
using BDTool.Operations.Handlers;
using BDTool.Operations.Jobs;
using BDTool.Operations.Projects;
using BDTool.Operations.Unity;
using BDTool.Operations.Workspace;
using BDTool.Orchestration;
using BDTool.Provider.Local;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class Stage28Track3DxAndToolsTests : IDisposable
{
    private readonly TemporaryProjectDirectory _project = new();

    public void Dispose() => _project.Dispose();

    [Fact]
    public async Task WorkspaceList_RecursiveWithBasenameGlob_FindsNestedFiles()
    {
        WriteText("Root.cs", "class Root {}");
        WriteText("Assets/Scripts/Player.cs", "class Player {}");
        WriteText("Assets/Scripts/Nested/Motor.cs", "class Motor {}");
        WriteText("Assets/Scripts/Readme.txt", "ignore");

        var handler = new WorkspaceListHandler();
        var ctx = CreateContext(new LocalWorkspaceKernel(_project.ProjectPath));

        var recursiveRes = Assert.IsType<OperationResult<WorkspaceListResult>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.WorkspaceList,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"glob":"*.cs","recursive":true}"""
            }, ctx, CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, recursiveRes.Status);
        var rels = recursiveRes.Data.Entries.Select(e => e.RelativePath).ToArray();
        Assert.Equal(
            new[] { "Assets/Scripts/Nested/Motor.cs", "Assets/Scripts/Player.cs", "Root.cs" },
            rels);

        var nonRecursiveRes = Assert.IsType<OperationResult<WorkspaceListResult>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.WorkspaceList,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"glob":"*.cs","recursive":false}"""
            }, ctx, CancellationToken.None));

        Assert.Equal(new[] { "Root.cs" }, nonRecursiveRes.Data.Entries.Select(e => e.RelativePath).ToArray());
    }

    [Fact]
    public async Task WorkspaceSearch_WithRelativePath_ScopesToSubdirectoryAndReturnsProjectRelativePaths()
    {
        WriteText("Assets/Other/Match.cs", "const string X = \"NEEDLE_T3\";\n");
        WriteText("Assets/Target/Sub/Hit.cs", "const string Y = \"NEEDLE_T3\";\n");
        WriteText("Assets/Target/Top.cs", "const string Z = \"NEEDLE_T3\";\n");

        var handler = new WorkspaceSearchHandler();
        var ctx = CreateContext(new LocalWorkspaceKernel(_project.ProjectPath));

        var scoped = Assert.IsType<OperationResult<WorkspaceSearchResult>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.WorkspaceSearch,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"query":"NEEDLE_T3","relativePath":"Assets/Target","glob":"**/*.cs"}"""
            }, ctx, CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, scoped.Status);
        Assert.Equal(
            new[] { "Assets/Target/Sub/Hit.cs", "Assets/Target/Top.cs" },
            scoped.Data.Matches.Select(m => m.RelativePath).ToArray());

        var missing = await handler.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.WorkspaceSearch,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"query":"NEEDLE_T3","relativePath":"Assets/DoesNotExist"}"""
        }, ctx, CancellationToken.None);

        Assert.Equal(OperationStatus.Failed, missing.Status);
        Assert.Equal(ErrorCodes.NotFound, missing.Errors[0].Code);
    }

    [Fact]
    public async Task UnityComponentInspect_CompactMode_OmitsDisplayNameCapsMaxPropsAndShrinksBatch()
    {
        var manyProps = Enumerable.Range(0, 65)
            .Select(i => new UnitySerializedPropertyEntry
            {
                PropertyPath = $"m_Prop{i}",
                Name = $"m_Prop{i}",
                DisplayName = $"Prop {i}",
                PropertyType = "Integer",
                ValueText = (i + 1).ToString()
            })
            .ToList();

        var editor = new StubTrack3EditorKernel(req =>
        {
            using var doc = JsonDocument.Parse(req.InputJson);
            if (doc.RootElement.TryGetProperty("queries", out _))
            {
                return JsonSerializer.Serialize(new UnityComponentInspectData
                {
                    TargetKind = "batch",
                    AssetOrScenePath = "Assets/Scenes/Main.unity",
                    BatchCount = 2,
                    SucceededCount = 2,
                    BatchItems =
                    [
                        new UnityComponentInspectBatchItem
                        {
                            Ok = true,
                            TargetKind = "scene",
                            AssetOrScenePath = "Assets/Scenes/Main.unity",
                            ObjectPath = "/Player",
                            ObjectName = "Player",
                            ComponentType = "Transform",
                            ComponentShortName = "Transform",
                            GlobalObjectId = "GlobalObjectId_V1-player",
                            PropertyCount = 1,
                            Properties = [new UnitySerializedPropertyEntry { PropertyPath = "m_LocalPosition", Name = "m_LocalPosition", DisplayName = "Local Position", PropertyType = "Vector3", ValueText = "(1, 0, 0)" }]
                        },
                        new UnityComponentInspectBatchItem
                        {
                            Ok = true,
                            TargetKind = "prefab",
                            AssetOrScenePath = "Assets/Prefabs/Enemy.prefab",
                            ObjectPath = "/Enemy",
                            ObjectName = "Enemy",
                            ComponentType = "BoxCollider",
                            ComponentShortName = "BoxCollider",
                            GlobalObjectId = "GlobalObjectId_V1-enemy",
                            PropertyCount = 1,
                            Properties = [new UnitySerializedPropertyEntry { PropertyPath = "m_IsTrigger", Name = "m_IsTrigger", DisplayName = "Is Trigger", PropertyType = "Boolean", ValueText = "true" }]
                        }
                    ]
                }, JsonSerializerOptions.Web);
            }

            return JsonSerializer.Serialize(new UnityComponentInspectData
            {
                TargetKind = "scene",
                AssetOrScenePath = "Assets/Scenes/Main.unity",
                ObjectPath = "/Player",
                ObjectName = "Player",
                ComponentType = "BigScript",
                ComponentShortName = "BigScript",
                PropertyCount = manyProps.Count,
                Properties = manyProps
            }, JsonSerializerOptions.Web);
        });

        var handler = new UnityComponentInspectHandler();
        var ctx = CreateContext(new LocalWorkspaceKernel(_project.ProjectPath), editor);

        var singleCompact = Assert.IsType<OperationResult<UnityComponentInspectData>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.UnityComponentInspect,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"scenePath":"Assets/Scenes/Main.unity","objectPath":"/Player","componentType":"BigScript","compact":true}"""
            }, ctx, CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, singleCompact.Status);
        Assert.True(singleCompact.Data.Compact);
        Assert.Equal(50, singleCompact.Data.Properties.Count);
        Assert.True(singleCompact.Data.Truncated);
        Assert.All(singleCompact.Data.Properties, p =>
        {
            Assert.Null(p.DisplayName);
            Assert.Null(p.Name);
            Assert.Null(p.PropertyType);
        });
        var serializedSingle = OperationResultJsonSerializer.Serialize(singleCompact);
        Assert.DoesNotContain("\"displayName\"", serializedSingle, StringComparison.Ordinal);
        Assert.DoesNotContain("\"name\"", serializedSingle, StringComparison.Ordinal);
        Assert.DoesNotContain("\"propertyType\"", serializedSingle, StringComparison.Ordinal);
        Assert.DoesNotContain("\"depth\"", serializedSingle, StringComparison.Ordinal);
        Assert.DoesNotContain("\"isArray\"", serializedSingle, StringComparison.Ordinal);
        Assert.DoesNotContain("\"arraySize\"", serializedSingle, StringComparison.Ordinal);
        Assert.DoesNotContain("\"enumName\"", serializedSingle, StringComparison.Ordinal);
        Assert.DoesNotContain("\"enumIndex\"", serializedSingle, StringComparison.Ordinal);
        Assert.DoesNotContain("\"objectReference\"", serializedSingle, StringComparison.Ordinal);
        Assert.DoesNotContain("\"childrenTruncated\"", serializedSingle, StringComparison.Ordinal);

        var batchCompact = Assert.IsType<OperationResult<UnityComponentInspectData>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.UnityComponentInspect,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"scenePath":"Assets/Scenes/Main.unity","paths":["/Player","/Enemy"],"componentType":"Transform","compact":true}"""
            }, ctx, CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, batchCompact.Status);
        Assert.True(batchCompact.Data.Compact);
        Assert.NotNull(batchCompact.Data.BatchItems);
        Assert.Equal(string.Empty, batchCompact.Data.BatchItems![0].AssetOrScenePath);
        Assert.Equal(string.Empty, batchCompact.Data.BatchItems[0].TargetKind);
        Assert.Null(batchCompact.Data.BatchItems[0].GlobalObjectId);
        Assert.Equal("Assets/Prefabs/Enemy.prefab", batchCompact.Data.BatchItems[1].AssetOrScenePath);
        Assert.Null(batchCompact.Data.BatchItems[1].GlobalObjectId);
        Assert.Null(batchCompact.Data.BatchItems[1].Properties[0].DisplayName);
        Assert.Null(batchCompact.Data.BatchItems[1].Properties[0].Name);
        Assert.Null(batchCompact.Data.BatchItems[1].Properties[0].PropertyType);
    }

    [Fact]
    public async Task FormationStatus_CompactAndIncludeCompleted_FiltersAndEmitsCleanupHint()
    {
        var factory = new TestFormationServiceFactory();
        var svc = factory.Create(_project.ProjectPath);

        await svc.CreateFormationAsync(new CreateFormationRequest
        {
            FormationId = "fmt-active",
            Objective = "Active",
            RequestId = "req-a1"
        }, CancellationToken.None);
        await svc.AddSeatAsync(new AddSeatRequest
        {
            FormationId = "fmt-active",
            SeatId = "exec-1",
            Role = SeatRoles.Executor,
            DisplayName = "Exec",
            Access = WorkspaceAccesses.Write,
            WritePaths = ["Assets/Scripts"],
            RequestId = "req-a2"
        }, CancellationToken.None);

        await svc.CreateFormationAsync(new CreateFormationRequest
        {
            FormationId = "fmt-paused",
            Objective = "Paused",
            RequestId = "req-p1"
        }, CancellationToken.None);
        await svc.PauseFormationAsync(new TaskCommandRequest
        {
            FormationId = "fmt-paused",
            RequestId = "req-p2"
        }, CancellationToken.None);

        await svc.CreateFormationAsync(new CreateFormationRequest
        {
            FormationId = "fmt-cancelled",
            Objective = "Cancelled",
            RequestId = "req-c1"
        }, CancellationToken.None);
        await svc.CancelFormationAsync(new TaskCommandRequest
        {
            FormationId = "fmt-cancelled",
            RequestId = "req-c2"
        }, CancellationToken.None);

        var statusHandler = new FormationStatusHandler(factory, new FileWorkspaceLeaseService());
        var ctx = CreateContext(new LocalWorkspaceKernel(_project.ProjectPath));

        var compactRes = Assert.IsType<OperationResult<FormationStatusOperationData>>(
            await statusHandler.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationStatus,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"compact":true}"""
            }, ctx, CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, compactRes.Status);
        Assert.Equal(1, compactRes.Data.ActiveFormationCount);
        Assert.Equal(1, compactRes.Data.CompletedCount);
        Assert.Equal(1, compactRes.Data.PausedCount);
        Assert.DoesNotContain(compactRes.Data.Formations, f => f.Id == "fmt-cancelled");
        Assert.Contains(compactRes.Data.Formations, f => f.Id == "fmt-active");
        Assert.Contains(compactRes.Data.Formations, f => f.Id == "fmt-paused");
        Assert.Empty(compactRes.Data.CollaborationTrace);
        Assert.Empty(compactRes.Data.RecommendedHolders);
        Assert.Contains(compactRes.Warnings, w => w.Code == "FORMATION_CLEANUP_HINT" && w.Message.Contains("formation.close", StringComparison.Ordinal));

        var fullRes = Assert.IsType<OperationResult<FormationStatusOperationData>>(
            await statusHandler.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationStatus,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"compact":false,"includeCompleted":true}"""
            }, ctx, CancellationToken.None));

        Assert.Equal(3, fullRes.Data.Formations.Count);
        Assert.Contains(fullRes.Data.Formations, f => f.Id == "fmt-cancelled");
    }

    [Fact]
    public async Task FormationPauseAndResume_LifecycleAndScopeGuardUnblock()
    {
        var factory = new TestFormationServiceFactory();
        var svc = factory.Create(_project.ProjectPath);

        await svc.CreateFormationAsync(new CreateFormationRequest
        {
            FormationId = "fmt-pr",
            Objective = "Test pause resume",
            RequestId = "r-create"
        }, CancellationToken.None);
        await svc.AddSeatAsync(new AddSeatRequest
        {
            FormationId = "fmt-pr",
            SeatId = "exec-1",
            Role = SeatRoles.Executor,
            DisplayName = "Exec",
            Access = WorkspaceAccesses.Write,
            WritePaths = ["Assets/Allowed"],
            RequestId = "r-seat"
        }, CancellationToken.None);
        await svc.AddSeatAsync(new AddSeatRequest
        {
            FormationId = "fmt-pr",
            SeatId = "rev-1",
            Role = SeatRoles.Reviewer,
            DisplayName = "Rev",
            Access = WorkspaceAccesses.Read,
            RequestId = "r-rev"
        }, CancellationToken.None);
        await svc.CreateTaskAsync(new CreateFormationTaskRequest
        {
            FormationId = "fmt-pr",
            TaskId = "t-1",
            Title = "Task 1",
            ExecutorSeatId = "exec-1",
            ReviewerSeatId = "rev-1",
            Access = WorkspaceAccesses.Write,
            WritePaths = ["Assets/Allowed"],
            RequestId = "r-task"
        }, CancellationToken.None);
        await svc.DispatchTaskAsync(new TaskCommandRequest { FormationId = "fmt-pr", TaskId = "t-1", RequestId = "r-disp" }, CancellationToken.None);
        await svc.StartManualTaskAsync(new TaskCommandRequest { FormationId = "fmt-pr", TaskId = "t-1", RequestId = "r-start" }, CancellationToken.None);

        // While InProgress, writing outside writePaths as exec-1 is blocked
        var blockedBefore = FormationWorkspaceScopeGuard.ValidateWorkspaceWrite(_project.ProjectPath, "Assets/Other/Test.cs", "exec-1");
        Assert.False(blockedBefore.Allowed);

        var pauseHandler = new FormationPauseHandler(factory);
        var resumeHandler = new FormationResumeHandler(factory);
        var ctx = CreateContext(new LocalWorkspaceKernel(_project.ProjectPath));

        var pauseDry = Assert.IsType<OperationResult<FormationPauseResumeData>>(
            await pauseHandler.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationPause,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"formationId":"fmt-pr","dryRun":true}"""
            }, ctx, CancellationToken.None));
        Assert.True(pauseDry.Data.DryRun);
        Assert.Equal(FormationStatuses.Paused, pauseDry.Data.Status);

        var pauseApplied = Assert.IsType<OperationResult<FormationPauseResumeData>>(
            await pauseHandler.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationPause,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"formationId":"fmt-pr","reason":"hotfix","dryRun":false}"""
            }, ctx, CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, pauseApplied.Status);
        Assert.Equal(FormationStatuses.Paused, pauseApplied.Data.Status);

        // While Paused, FormationWorkspaceScopeGuard allows writes anywhere
        var allowedWhilePaused = FormationWorkspaceScopeGuard.ValidateWorkspaceWrite(_project.ProjectPath, "Assets/Other/Test.cs", "exec-1");
        Assert.True(allowedWhilePaused.Allowed);

        var resumeApplied = Assert.IsType<OperationResult<FormationPauseResumeData>>(
            await resumeHandler.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationResume,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"formationId":"fmt-pr","dryRun":false}"""
            }, ctx, CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, resumeApplied.Status);
        Assert.Equal(FormationStatuses.InProgress, resumeApplied.Data.Status);

        // After Resume, scope guard blocks out-of-scope write again
        var blockedAfterResume = FormationWorkspaceScopeGuard.ValidateWorkspaceWrite(_project.ProjectPath, "Assets/Other/Test.cs", "exec-1");
        Assert.False(blockedAfterResume.Allowed);
    }

    [Fact]
    public async Task WorkspaceLeaseAndScopeGuard_MetaSiblingCoverage_Works()
    {
        var leaseService = new FileWorkspaceLeaseService();
        var acq = await leaseService.ExecuteAsync(new WorkspaceLeaseRequest
        {
            ProjectPath = _project.ProjectPath,
            Action = "acquire",
            RelativePath = "Assets/Scripts/NewFolder",
            HolderId = "seat-1",
            DryRun = false
        }, CancellationToken.None);
        Assert.True(acq.Acquired);

        var checkSelfMeta = await leaseService.ExecuteAsync(new WorkspaceLeaseRequest
        {
            ProjectPath = _project.ProjectPath,
            Action = "check",
            RelativePath = "Assets/Scripts/NewFolder.meta",
            HolderId = "seat-1",
            DryRun = true
        }, CancellationToken.None);
        Assert.False(checkSelfMeta.ConflictDetected);

        var checkOtherMeta = await leaseService.ExecuteAsync(new WorkspaceLeaseRequest
        {
            ProjectPath = _project.ProjectPath,
            Action = "check",
            RelativePath = "Assets/Scripts/NewFolder.meta",
            HolderId = "seat-2",
            DryRun = true
        }, CancellationToken.None);
        Assert.True(checkOtherMeta.ConflictDetected);

        var factory = new TestFormationServiceFactory();
        var svc = factory.Create(_project.ProjectPath);
        await svc.CreateFormationAsync(new CreateFormationRequest { FormationId = "fmt-meta", Objective = "Meta", RequestId = "m1" }, CancellationToken.None);
        await svc.AddSeatAsync(new AddSeatRequest
        {
            FormationId = "fmt-meta",
            SeatId = "exec-1",
            Role = SeatRoles.Executor,
            DisplayName = "Exec",
            Access = WorkspaceAccesses.Write,
            WritePaths = ["Assets/Scripts/NewFolder"],
            RequestId = "m2"
        }, CancellationToken.None);

        var metaAllowed = FormationWorkspaceScopeGuard.ValidateWorkspaceWrite(
            _project.ProjectPath,
            "Assets/Scripts/NewFolder.meta",
            "exec-1");
        Assert.True(metaAllowed.Allowed);
    }

    [Fact]
    public async Task JobList_NoiseFiltering_ExcludesNonJobBearingAndPreExecutionErrorsByDefault()
    {
        var jobStore = new FileJobStore(_project.ProjectPath);
        var now = DateTimeOffset.UtcNow;

        await jobStore.UpsertAsync(new JobRecord
        {
            JobId = "job-real",
            OperationId = CapabilityIds.UnityTestsRun,
            Status = OperationStatus.Completed,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        }, CancellationToken.None);

        await jobStore.UpsertAsync(new JobRecord
        {
            JobId = "job-active-nonbearing",
            OperationId = CapabilityIds.WorkspaceRead,
            Status = OperationStatus.Running,
            CreatedAtUtc = now.AddSeconds(1),
            UpdatedAtUtc = now.AddSeconds(1)
        }, CancellationToken.None);

        await jobStore.UpsertAsync(new JobRecord
        {
            JobId = "job-noise-nonbearing",
            OperationId = CapabilityIds.WorkspaceRead,
            Status = OperationStatus.Completed,
            CreatedAtUtc = now.AddSeconds(2),
            UpdatedAtUtc = now.AddSeconds(2)
        }, CancellationToken.None);

        await jobStore.UpsertAsync(new JobRecord
        {
            JobId = "job-noise-preexec",
            OperationId = CapabilityIds.UnityTestsRun,
            Status = OperationStatus.Failed,
            ErrorCode = ErrorCodes.PreconditionFailed,
            CreatedAtUtc = now.AddSeconds(3),
            UpdatedAtUtc = now.AddSeconds(3)
        }, CancellationToken.None);

        var handler = new JobListHandler(jobStore);
        var ctx = CreateContext(new LocalWorkspaceKernel(_project.ProjectPath));

        var filtered = Assert.IsType<OperationResult<JobListData>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = "job.list",
                ProjectPath = _project.ProjectPath,
                InputJson = "{}"
            }, ctx, CancellationToken.None));

        Assert.Equal(2, filtered.Data.Total);
        Assert.Equal(new[] { "job-active-nonbearing", "job-real" }, filtered.Data.Jobs.Select(j => j.JobId).ToArray());

        var withNoise = Assert.IsType<OperationResult<JobListData>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = "job.list",
                ProjectPath = _project.ProjectPath,
                InputJson = """{"includeNoise":true}"""
            }, ctx, CancellationToken.None));

        Assert.Equal(4, withNoise.Data.Total);
    }

    [Fact]
    public async Task VerifyCodeChangeWorkflow_BenchmarkLinkage_PassesAndDetectsRegression()
    {
        var baselineJson = """
        {
          "testCount": 1,
          "passed": 1,
          "failed": 0,
          "metrics": [
            { "name": "PhysicsStep", "unit": "ms", "median": 10.0, "average": 10.0, "min": 9.5, "max": 10.5 }
          ]
        }
        """;
        var okResultsJson = """
        {
          "testCount": 1,
          "passed": 1,
          "failed": 0,
          "metrics": [
            { "name": "PhysicsStep", "unit": "ms", "median": 10.4, "average": 10.4, "min": 9.8, "max": 10.8 }
          ]
        }
        """;
        var regressedResultsJson = """
        {
          "testCount": 1,
          "passed": 1,
          "failed": 0,
          "metrics": [
            { "name": "PhysicsStep", "unit": "ms", "median": 14.0, "average": 14.0, "min": 13.0, "max": 15.0 }
          ]
        }
        """;

        WriteText(".bdtool/artifacts/baseline.json", baselineJson);
        WriteText(".bdtool/artifacts/results-ok.json", okResultsJson);
        WriteText(".bdtool/artifacts/results-bad.json", regressedResultsJson);

        var editor = new StubTrack3EditorKernel(req =>
        {
            if (req.OperationId == CapabilityIds.UnityScriptRecompile)
            {
                return JsonSerializer.Serialize(new UnityScriptRecompileData { Compiled = true, Failed = false, CompilationFailed = false, Message = "ok" }, JsonSerializerOptions.Web);
            }
            if (req.OperationId == CapabilityIds.UnityTestsRun)
            {
                return JsonSerializer.Serialize(new UnityTestsRunData
                {
                    RunState = "completed",
                    IsTerminal = true,
                    AllPassed = true,
                    Total = 1,
                    Passed = 1,
                    Failed = 0,
                    Message = "ok"
                }, JsonSerializerOptions.Web);
            }
            return "{}";
        });

        var handler = new VerifyCodeChangeWorkflowHandler();
        var ctx = CreateContext(new LocalWorkspaceKernel(_project.ProjectPath), editor);

        var okRes = Assert.IsType<OperationResult<WorkflowVerifyCodeChangeData>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = VerifyCodeChangeWorkflowHandler.StableOperationId,
                ProjectPath = _project.ProjectPath,
                InputJson = """
                {
                  "clearConsole": false,
                  "runTests": true,
                  "parsePerformance": true,
                  "resultsXmlPath": ".bdtool/artifacts/results-ok.json",
                  "baselinePath": ".bdtool/artifacts/baseline.json",
                  "regressionThresholdPercent": 10.0
                }
                """
            }, ctx, CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, okRes.Status);
        Assert.NotNull(okRes.Data.PerformanceResult);
        Assert.False(okRes.Data.PerformanceResult!.HasRegression);
        Assert.Contains(okRes.Data.Steps, s => s.Step == "tests-parse-performance" && s.Status == "completed");

        var failRes = Assert.IsType<OperationResult<WorkflowVerifyCodeChangeData>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = VerifyCodeChangeWorkflowHandler.StableOperationId,
                ProjectPath = _project.ProjectPath,
                InputJson = """
                {
                  "clearConsole": false,
                  "runTests": true,
                  "parsePerformance": true,
                  "resultsXmlPath": ".bdtool/artifacts/results-bad.json",
                  "baselinePath": ".bdtool/artifacts/baseline.json",
                  "regressionThresholdPercent": 10.0
                }
                """
            }, ctx, CancellationToken.None));

        Assert.Equal(OperationStatus.Failed, failRes.Status);
        Assert.Equal("tests-parse-performance", failRes.Data.FailedStage);
        Assert.NotNull(failRes.Data.PerformanceResult);
        Assert.True(failRes.Data.PerformanceResult!.HasRegression);
        Assert.Contains(failRes.Data.Steps, s => s.Step == "tests-parse-performance" && s.Status == "failed");
    }

    [Fact]
    public async Task ExternalReadRootsStore_And_ProjectContext_SurfaceAuthorizedRoots()
    {
        var extDir = Path.Combine(_project.ProjectPath, "..", "ExternalArt_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(extDir);
        try
        {
            ExternalReadRootsStore.SetAuthorizedRoots(_project.ProjectPath, [extDir, extDir]);
            var loaded = ExternalReadRootsStore.LoadAuthorizedRoots(_project.ProjectPath);
            Assert.Single(loaded);
            Assert.Equal(Path.GetFullPath(extDir), loaded[0]);

            Assert.True(ExternalReadRootsStore.IsPathUnderAuthorizedRoot(_project.ProjectPath, Path.Combine(extDir, "Sub", "Icon.png"), out var matched));
            Assert.Equal(loaded[0], matched);
            Assert.False(ExternalReadRootsStore.IsPathUnderAuthorizedRoot(_project.ProjectPath, Path.Combine(_project.ProjectPath, "..", "Unauthorized", "a.png"), out _));

            var ctxHandler = new ProjectContextHandler();
            var ctxRes = Assert.IsType<OperationResult<ProjectContextData>>(
                await ctxHandler.ExecuteAsync(new OperationRequest
                {
                    OperationId = "project.context",
                    ProjectPath = _project.ProjectPath,
                    InputJson = """{"compact":true}"""
                }, CreateContext(new LocalWorkspaceKernel(_project.ProjectPath)), CancellationToken.None));

            Assert.Equal(OperationStatus.Completed, ctxRes.Status);
            Assert.Equal(loaded, ctxRes.Data.AuthorizedExternalRoots);
        }
        finally
        {
            if (Directory.Exists(extDir)) Directory.Delete(extDir, true);
        }
    }

    [Fact]
    public async Task UnityAssetImportExternal_DryRunApplyOverwriteAndGuidConflict()
    {
        var extDir = Path.Combine(_project.ProjectPath, "..", "ExternalAssets_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(Path.Combine(extDir, "Textures"));
        try
        {
            const string sharedGuid = "1234567890abcdef1234567890abcdef";
            await File.WriteAllTextAsync(Path.Combine(extDir, "Textures", "Hero.png"), "PNG_NEW");
            await File.WriteAllTextAsync(Path.Combine(extDir, "Textures", "Hero.png.meta"), $"fileFormatVersion: 2\nguid: {sharedGuid}\n");
            await File.WriteAllTextAsync(Path.Combine(extDir, "Textures", "Existing.png"), "PNG_SRC_SHOULD_SKIP");

            // Pre-existing asset in Assets/ and conflicting GUID elsewhere
            WriteText("Assets/Imported/Textures/Existing.png", "ORIGINAL");
            WriteText("Assets/Other/Conflict.png.meta", $"fileFormatVersion: 2\nguid: {sharedGuid}\n");

            var handler = new UnityAssetImportExternalHandler();
            var ctx = CreateContext(new LocalWorkspaceKernel(_project.ProjectPath));

            // 1. Unauthorized external root is rejected
            var unauth = await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.UnityAssetImportExternal,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new
                {
                    sourceRoot = extDir,
                    targetFolder = "Assets/Imported",
                    dryRun = true
                })
            }, ctx, CancellationToken.None);
            Assert.Equal(OperationStatus.Failed, unauth.Status);
            Assert.Equal(ErrorCodes.PreconditionFailed, unauth.Errors[0].Code);

            // 2. Authorize external root -> dryRun previews copy, skip, and GUID conflict
            await ExternalReadRootsStore.SetAuthorizedRootsAsync(_project.ProjectPath, [extDir]);

            var dryRes = Assert.IsType<OperationResult<UnityAssetImportExternalData>>(
                await handler.ExecuteAsync(new OperationRequest
                {
                    OperationId = CapabilityIds.UnityAssetImportExternal,
                    ProjectPath = _project.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new
                    {
                        sourceRoot = extDir,
                        targetFolder = "Assets/Imported",
                        overwrite = false,
                        includeMeta = true,
                        dryRun = true
                    })
                }, ctx, CancellationToken.None));

            Assert.Equal(OperationStatus.Completed, dryRes.Status);
            Assert.True(dryRes.Data.DryRun);
            Assert.False(dryRes.Data.Executed);
            Assert.Equal(2, dryRes.Data.PlannedCopyCount); // Hero.png + Hero.png.meta
            Assert.Equal(1, dryRes.Data.SkippedCount); // Existing.png
            Assert.Single(dryRes.Data.GuidConflicts);
            Assert.Contains(dryRes.Warnings, w => w.Code == "UNITY_GUID_CONFLICT");
            Assert.False(File.Exists(Path.Combine(_project.ProjectPath, "Assets", "Imported", "Textures", "Hero.png")));

            // 3. Apply with overwrite=false -> copies only missing, preserves Existing.png
            var applyRes = Assert.IsType<OperationResult<UnityAssetImportExternalData>>(
                await handler.ExecuteAsync(new OperationRequest
                {
                    OperationId = CapabilityIds.UnityAssetImportExternal,
                    ProjectPath = _project.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new
                    {
                        sourceRoot = extDir,
                        targetFolder = "Assets/Imported",
                        overwrite = false,
                        includeMeta = true,
                        dryRun = false
                    })
                }, ctx, CancellationToken.None));

            Assert.Equal(OperationStatus.Completed, applyRes.Status);
            Assert.True(applyRes.Data.Executed);
            Assert.Equal(2, applyRes.Data.CopiedCount);
            Assert.Equal(1, applyRes.Data.SkippedCount);
            Assert.Equal(2, applyRes.ChangedAssets.Count);
            Assert.Equal("PNG_NEW", await File.ReadAllTextAsync(Path.Combine(_project.ProjectPath, "Assets", "Imported", "Textures", "Hero.png")));
            Assert.Equal("ORIGINAL", await File.ReadAllTextAsync(Path.Combine(_project.ProjectPath, "Assets", "Imported", "Textures", "Existing.png")));
        }
        finally
        {
            if (Directory.Exists(extDir)) Directory.Delete(extDir, true);
        }
    }

    [Fact]
    public async Task WorkspaceExec_DryRunExecuteNonZeroAndLargeOutputLog()
    {
        var handler = new WorkspaceExecHandler();
        var ctx = CreateContext(new LocalWorkspaceKernel(_project.ProjectPath));

        var dry = Assert.IsType<OperationResult<WorkspaceExecData>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.WorkspaceExec,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"command":"dotnet","args":["--version"],"dryRun":true}"""
            }, ctx, CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, dry.Status);
        Assert.True(dry.Data.DryRun);
        Assert.False(dry.Data.Executed);

        var escape = await handler.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.WorkspaceExec,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"command":"dotnet","args":["--version"],"workingDirectory":"../outside","dryRun":true}"""
        }, ctx, CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, escape.Status);
        Assert.Equal(ErrorCodes.InvalidArgument, escape.Errors[0].Code);

        var okExec = Assert.IsType<OperationResult<WorkspaceExecData>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.WorkspaceExec,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"command":"dotnet","args":["--version"],"dryRun":false}"""
            }, ctx, CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, okExec.Status);
        Assert.True(okExec.Data.Executed);
        Assert.Equal(0, okExec.Data.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(okExec.Data.Stdout));

        var shell = OperatingSystem.IsWindows() ? "cmd" : "sh";
        var shellFlag = OperatingSystem.IsWindows() ? "/c" : "-c";
        var failExec = Assert.IsType<OperationResult<WorkspaceExecData>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.WorkspaceExec,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new
                {
                    command = shell,
                    args = new[] { shellFlag, "exit 3" },
                    dryRun = false
                })
            }, ctx, CancellationToken.None));
        Assert.Equal(OperationStatus.Failed, failExec.Status);
        Assert.Equal(3, failExec.Data.ExitCode);

        // Large output (> 12,000 chars) spills full log to .bdtool/state/tool-outputs/exec-*.log
        var bigCmd = OperatingSystem.IsWindows()
            ? "powershell"
            : "python3";
        var bigArgs = OperatingSystem.IsWindows()
            ? new[] { "-NoProfile", "-Command", "Write-Output ('A' * 15000)" }
            : new[] { "-c", "print('A' * 15000)" };
        var bigExec = Assert.IsType<OperationResult<WorkspaceExecData>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.WorkspaceExec,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new
                {
                    command = bigCmd,
                    args = bigArgs,
                    dryRun = false,
                    timeoutSeconds = 30
                })
            }, ctx, CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, bigExec.Status);
        Assert.True(bigExec.Data.OutputTruncated);
        Assert.NotNull(bigExec.Data.FullOutputPath);
        Assert.StartsWith(".bdtool/state/tool-outputs/exec-", bigExec.Data.FullOutputPath, StringComparison.Ordinal);
        var logAbs = Path.Combine(_project.ProjectPath, bigExec.Data.FullOutputPath!.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(logAbs));
        Assert.True(new FileInfo(logAbs).Length > 14_000);
    }

    private void WriteText(string relativePath, string content)
    {
        var full = Path.Combine(_project.ProjectPath, relativePath.Replace('/', Path.DirectorySeparatorChar));
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        File.WriteAllText(full, content);
    }

    private static TestOperationContext CreateContext(IWorkspaceKernel workspace, IEditorKernel? editor = null) =>
        new(workspace, editor ?? new NoopEditorKernel());

    private sealed class TestFormationServiceFactory : IFormationServiceFactory
    {
        public IFormationService Create(string projectPath) => new FileFormationService(projectPath);
    }

    private sealed class TestOperationContext(IWorkspaceKernel workspace, IEditorKernel editor) : IOperationContext
    {
        public IWorkspaceKernel Workspace { get; } = workspace;
        public IEditorKernel Editor { get; } = editor;
        public IArtifactStore Artifacts => throw new NotSupportedException();
        public ICapabilityInspector Capabilities => new StubCapabilities();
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

    private sealed class StubTrack3EditorKernel(Func<EditorOperationRequest, string> responder) : IEditorKernel
    {
        private readonly Dictionary<string, string> _results = new();

        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderDescriptor
            {
                Id = "stub-editor",
                Kind = ProviderKinds.Editor,
                DisplayName = "Stub Editor",
                Capabilities = new Dictionary<string, bool>(StringComparer.Ordinal)
                {
                    [CapabilityIds.UnityComponentInspect] = true,
                    [CapabilityIds.UnityScriptRecompile] = true,
                    [CapabilityIds.UnityTestsRun] = true
                }
            });

        public Task<EditorStatus> GetStatusAsync(EditorStatusRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new EditorStatus { State = "ready", ProjectPath = request.ProjectPath });

        public Task<OperationHandle> SubmitAsync(EditorOperationRequest request, CancellationToken cancellationToken)
        {
            var jobId = Guid.NewGuid().ToString("N");
            _results[jobId] = responder(request);
            return Task.FromResult(new OperationHandle { JobId = jobId, OperationId = request.OperationId, Status = OperationStatus.Completed });
        }

        public Task<EditorOperationResult> GetResultAsync(OperationHandle handle, CancellationToken cancellationToken) =>
            Task.FromResult(new EditorOperationResult
            {
                Handle = handle,
                Status = OperationStatus.Completed,
                OutputJson = _results[handle.JobId]
            });

        public Task CancelAsync(OperationHandle handle, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
