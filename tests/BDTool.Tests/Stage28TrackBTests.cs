using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Activity;
using BDTool.Composition;
using BDTool.Contracts;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Git;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Contracts.Workspace;
using BDTool.Core.Capabilities;
using BDTool.Core.Unity;
using BDTool.Core.Workspace;
using BDTool.Mcp;
using BDTool.Operations.Capabilities;
using BDTool.Operations.Catalog;
using BDTool.Operations.Git;
using BDTool.Operations.Handlers;
using BDTool.Operations.Projects;
using BDTool.Operations.Unity;
using BDTool.Provider.Local;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class Stage28TrackBTests : IDisposable
{
    private readonly TemporaryProjectDirectory _project = new();

    private static readonly byte[] ValidPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    public void Dispose() => _project.Dispose();

    [Fact]
    public async Task B2_ProjectContext_CompactMode_OmitsHeavyGuidanceAndCapabilities()
    {
        var handler = new ProjectContextHandler();
        var ctx = new SimpleContext(
            new LocalWorkspaceKernel(_project.ProjectPath),
            new StubPlayModeEditorKernel(_project.ProjectPath, ValidPngBytes),
            new FileArtifactStore(_project.ProjectPath),
            new StubCapInspector());

        var full = Assert.IsType<OperationResult<ProjectContextData>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = "project.context",
                ProjectPath = _project.ProjectPath,
                InputJson = "{}"
            }, ctx, CancellationToken.None));
        Assert.NotNull(full.Data.WorkflowGuidance);
        Assert.NotEmpty(full.Data.Capabilities.Capabilities);

        var compact = Assert.IsType<OperationResult<ProjectContextData>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = "project.context",
                ProjectPath = _project.ProjectPath,
                InputJson = """{"compact":true}"""
            }, ctx, CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, compact.Status);
        Assert.Null(compact.Data.WorkflowGuidance);
        Assert.Empty(compact.Data.Capabilities.Capabilities);
        Assert.Equal("true", compact.Data.Capabilities.Limits["compact"]);
        Assert.NotNull(compact.Data.Collaboration);
    }

    [Fact]
    public async Task B2_GitStatus_And_CapabilitiesList_SupportCompactFiltering()
    {
        var gitHandler = new GitStatusHandler(new FakeGitWorkspaceService());
        var ctx = new SimpleContext(
            new LocalWorkspaceKernel(_project.ProjectPath),
            new StubPlayModeEditorKernel(_project.ProjectPath, ValidPngBytes),
            new FileArtifactStore(_project.ProjectPath),
            new StubCapInspector());

        var gitCompact = Assert.IsType<OperationResult<GitStatusData>>(
            await gitHandler.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.GitStatus,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"compact":true,"maxFiles":5}"""
            }, ctx, CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, gitCompact.Status);
        Assert.True(gitCompact.Data.Compact);
        Assert.True(gitCompact.Data.FilesTruncated);
        Assert.Equal(40, gitCompact.Data.TotalFileCount);
        Assert.Equal(5, gitCompact.Data.Files.Count);

        var registry = CapabilityRegistryFactory.Create(Array.Empty<ProviderDescriptor>());
        var capHandler = new CapabilitiesListHandler(registry);
        var capCompact = Assert.IsType<OperationResult<CapabilityListData>>(
            await capHandler.ExecuteAsync(new OperationRequest
            {
                OperationId = "capabilities.list",
                ProjectPath = _project.ProjectPath,
                InputJson = """{"compact":true}"""
            }, ctx, CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, capCompact.Status);
        Assert.DoesNotContain(capCompact.Data.Capabilities, c => c.Status == CapabilityStatuses.Planned);

        var capWithPlanned = Assert.IsType<OperationResult<CapabilityListData>>(
            await capHandler.ExecuteAsync(new OperationRequest
            {
                OperationId = "capabilities.list",
                ProjectPath = _project.ProjectPath,
                InputJson = """{"compact":true,"includePlanned":true}"""
            }, ctx, CancellationToken.None));
        Assert.True(capWithPlanned.Data.Capabilities.Count >= capCompact.Data.Capabilities.Count);
    }

    [Fact]
    public async Task B2_B3_ComponentInspect_FiltersNonDefault_ArrayPropertyFilter_And_Batch()
    {
        var editor = new StubPlayModeEditorKernel(_project.ProjectPath, ValidPngBytes);
        var handler = new UnityComponentInspectHandler();
        var ctx = new SimpleContext(
            new LocalWorkspaceKernel(_project.ProjectPath),
            editor,
            new FileArtifactStore(_project.ProjectPath),
            new StubCapInspector());

        // Single nonDefaultOnly + array propertyFilter
        var filtered = Assert.IsType<OperationResult<UnityComponentInspectData>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.UnityComponentInspect,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"objectPath":"/Player","componentType":"PlayerMotor","propertyFilter":["m_Speed","m_ObjectHideFlags","m_Zero"],"nonDefaultOnly":true}"""
            }, ctx, CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, filtered.Status);
        var propNames = filtered.Data.Properties.Select(p => p.Name).ToArray();
        Assert.Equal(new[] { "m_Speed" }, propNames);

        // Batch inspect via paths[] + componentTypes[]
        var batch = Assert.IsType<OperationResult<UnityComponentInspectData>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.UnityComponentInspect,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"paths":["/Player","/Missing"],"componentTypes":["Transform","PlayerMotor"],"nonDefaultOnly":true,"continueOnError":true}"""
            }, ctx, CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, batch.Status);
        Assert.Equal("batch", batch.Data.TargetKind);
        Assert.Equal(4, batch.Data.BatchCount);
        Assert.Equal(2, batch.Data.SucceededCount);
        Assert.Equal(2, batch.Data.FailedCount);
        Assert.NotNull(batch.Data.BatchItems);
        Assert.Equal(4, batch.Data.BatchItems!.Count);
        Assert.Contains(batch.Warnings, w => w.Code == "BATCH_PARTIAL_FAILURE");
    }

    [Fact]
    public async Task B3_GameObjectInspect_BatchPathsAndComponentTypes_AggregatesAndFilters()
    {
        var editor = new StubPlayModeEditorKernel(_project.ProjectPath, ValidPngBytes);
        var handler = new UnityGameObjectInspectHandler();
        var ctx = new SimpleContext(
            new LocalWorkspaceKernel(_project.ProjectPath),
            editor,
            new FileArtifactStore(_project.ProjectPath),
            new StubCapInspector());

        var batch = Assert.IsType<OperationResult<UnitySceneInspectionData>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = "unity.gameobject.inspect",
                ProjectPath = _project.ProjectPath,
                InputJson = """{"paths":["/Player","/Enemy","/Missing"],"componentTypes":["BoxCollider"],"continueOnError":true}"""
            }, ctx, CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, batch.Status);
        Assert.Equal(2, batch.Data.ObjectCount);
        Assert.Equal(2, batch.Data.Hierarchy.Count);
        Assert.All(batch.Data.Hierarchy, node => Assert.Equal(new[] { "UnityEngine.BoxCollider" }, node.Components));
        Assert.Contains(batch.Warnings, w => w.Code == "BATCH_ITEM_FAILED");
    }

    [Fact]
    public async Task B4_ParsePerformance_SupportsCsvMarkdownJsonAndThresholdGates()
    {
        var csvPath = Path.Combine(_project.ProjectPath, "Logs", "bench.csv");
        Directory.CreateDirectory(Path.GetDirectoryName(csvPath)!);
        File.WriteAllText(csvPath, """
            metric,unit,value
            FrameTimeMs,ms,10.0
            FrameTimeMs,ms,22.0
            DrawCalls,count,120
            """);

        var handler = new UnityTestsParsePerformanceHandler(new UnityPerformanceAnalysisService());
        var ctx = new SimpleContext(
            new LocalWorkspaceKernel(_project.ProjectPath),
            new StubPlayModeEditorKernel(_project.ProjectPath, ValidPngBytes),
            new FileArtifactStore(_project.ProjectPath),
            new StubCapInspector());

        var failGate = Assert.IsType<OperationResult<UnityTestsParsePerformanceData>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.UnityTestsParsePerformance,
                ProjectPath = _project.ProjectPath,
                InputJson = """
                {
                  "resultsXmlPath": "Logs/bench.csv",
                  "thresholds": [
                    { "metric": "FrameTimeMs", "maxMean": 15.0 }
                  ]
                }
                """
            }, ctx, CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, failGate.Status);
        Assert.False(failGate.Data.ThresholdPassed);
        Assert.NotEmpty(failGate.Data.ThresholdViolations);

        var mdPath = Path.Combine(_project.ProjectPath, "Logs", "bench.md");
        File.WriteAllText(mdPath, """
            | Metric | Unit | Value |
            | --- | --- | --- |
            | FrameTimeMs | ms | 8.5 |
            | FrameTimeMs | ms | 9.5 |
            """);

        var passGate = Assert.IsType<OperationResult<UnityTestsParsePerformanceData>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.UnityTestsParsePerformance,
                ProjectPath = _project.ProjectPath,
                InputJson = """
                {
                  "resultsXmlPath": "Logs/bench.md",
                  "thresholds": [
                    { "metric": "FrameTimeMs", "maxMean": 12.0, "maxP95": 15.0 }
                  ]
                }
                """
            }, ctx, CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, passGate.Status);
        Assert.True(passGate.Data.ThresholdPassed);
        Assert.Empty(passGate.Data.ThresholdViolations);
    }

    [Fact]
    public async Task B4_VerifyPlayModeWorkflow_RegisteredInCatalogAndExecutesEndToEndWithAutoExit()
    {
        // Verify registration across Catalog, MCP, ProfilePolicy, CapabilityRegistry, and Composition
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var op = Assert.Single(catalog.GetAll(), o => o.Id == "workflow.verify-playmode");
        Assert.True(op.Implemented);
        Assert.Equal(OperationAvailability.Available, op.Availability);

        var mcp = McpToolCatalog.CreateList(catalog);
        Assert.Contains(mcp.Tools, t => t.Name == "workflow.verify-playmode");

        Assert.True(OperationProfilePolicy.MatchesProfile(op, "coding"));
        Assert.True(OperationProfilePolicy.MatchesProfile(op, "implementer"));

        var capReg = CapabilityRegistryFactory.Create(Array.Empty<ProviderDescriptor>());
        Assert.Contains(capReg.List(new CapabilityQuery()), c => c.Id == "workflow.verify-playmode");

        var jsonBenchPath = Path.Combine(_project.ProjectPath, "Logs", "playmode-bench.json");
        Directory.CreateDirectory(Path.GetDirectoryName(jsonBenchPath)!);
        File.WriteAllText(jsonBenchPath, """{"metrics":[{"name":"FrameTimeMs","unit":"ms","samples":[11.2,12.4]}]}""");

        var editor = new StubPlayModeEditorKernel(_project.ProjectPath, ValidPngBytes);
        var handler = new VerifyPlayModeWorkflowHandler(new UnityPerformanceAnalysisService());
        var ctx = new SimpleContext(
            new LocalWorkspaceKernel(_project.ProjectPath),
            editor,
            new FileArtifactStore(_project.ProjectPath),
            new StubCapInspector());

        // Passing run
        var pass = Assert.IsType<OperationResult<WorkflowVerifyPlayModeData>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = "workflow.verify-playmode",
                ProjectPath = _project.ProjectPath,
                InputJson = """
                {
                  "waitSeconds": 0,
                  "captureProfiler": true,
                  "captureScreenshot": true,
                  "benchmarkPath": "Logs/playmode-bench.json",
                  "thresholds": [{"metric":"FrameTimeMs","maxMean":16.6}]
                }
                """
            }, ctx, CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, pass.Status);
        Assert.True(pass.Data.EnteredPlayMode);
        Assert.True(pass.Data.ExitedPlayMode);
        Assert.False(editor.IsPlaying);
        Assert.NotNull(pass.Data.Profiler);
        Assert.NotNull(pass.Data.Screenshot);
        Assert.Single(pass.Data.ConsoleErrors);
        Assert.True(pass.Data.ThresholdPassed);

        // Failing threshold still exits PlayMode cleanly
        var fail = Assert.IsType<OperationResult<WorkflowVerifyPlayModeData>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = "workflow.verify-playmode",
                ProjectPath = _project.ProjectPath,
                InputJson = """
                {
                  "waitSeconds": 0,
                  "captureProfiler": false,
                  "captureScreenshot": false,
                  "benchmarkPath": "Logs/playmode-bench.json",
                  "thresholds": [{"metric":"FrameTimeMs","maxMean":5.0}]
                }
                """
            }, ctx, CancellationToken.None));

        Assert.Equal(OperationStatus.Failed, fail.Status);
        Assert.Equal("benchmark-gate", fail.Data.FailedStage);
        Assert.False(fail.Data.ThresholdPassed);
        Assert.True(fail.Data.ExitedPlayMode);
        Assert.False(editor.IsPlaying);
    }

    [Fact]
    public async Task CapabilitiesList_WorkflowDomainFilter_ReturnsWorkflowCapabilities()
    {
        var registry = CapabilityRegistryFactory.Create(Array.Empty<ProviderDescriptor>());
        var capHandler = new CapabilitiesListHandler(registry);
        var ctx = new SimpleContext(
            new LocalWorkspaceKernel(_project.ProjectPath),
            new StubPlayModeEditorKernel(_project.ProjectPath, ValidPngBytes),
            new FileArtifactStore(_project.ProjectPath),
            new StubCapInspector());

        var result = Assert.IsType<OperationResult<CapabilityListData>>(
            await capHandler.ExecuteAsync(new OperationRequest
            {
                OperationId = "capabilities.list",
                ProjectPath = _project.ProjectPath,
                InputJson = """{"domain":"workflow"}"""
            }, ctx, CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.NotEmpty(result.Data.Capabilities);
        Assert.Contains(result.Data.Capabilities, c => c.Id == "workflow.safe-edit-prefab");
        Assert.Contains(result.Data.Capabilities, c => c.Id == "workflow.verify-playmode");
        Assert.Contains(result.Data.Capabilities, c => c.Id == "workflow.modify-component");
        Assert.Contains(result.Data.Capabilities, c => c.Id == "workflow.validate-build");
        Assert.All(result.Data.Capabilities, c =>
            Assert.True(
                string.Equals(c.Domain, "workflow", StringComparison.OrdinalIgnoreCase)
                || c.Id.StartsWith("workflow.", StringComparison.OrdinalIgnoreCase)));

        var upperResult = Assert.IsType<OperationResult<CapabilityListData>>(
            await capHandler.ExecuteAsync(new OperationRequest
            {
                OperationId = "capabilities.list",
                ProjectPath = _project.ProjectPath,
                InputJson = """{"domain":"Workflow"}"""
            }, ctx, CancellationToken.None));

        Assert.Equal(
            result.Data.Capabilities.Select(c => c.Id),
            upperResult.Data.Capabilities.Select(c => c.Id));
    }

    private sealed class SimpleContext(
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

    private sealed class StubCapInspector : ICapabilityInspector
    {
        public Task<CapabilitySnapshot> GetAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new CapabilitySnapshot
            {
                ProviderId = "akio",
                Capabilities = new Dictionary<string, bool>(StringComparer.Ordinal)
                {
                    [CapabilityIds.EditorStatus] = true,
                    [CapabilityIds.EditorConsoleGet] = true,
                    [CapabilityIds.UnitySceneInspect] = true,
                    [CapabilityIds.UnityComponentInspect] = true,
                    [CapabilityIds.UnityProfilerSnapshot] = true,
                    [CapabilityIds.UnityScreenshotCapture] = true,
                    [CapabilityIds.UnityRuntimePlayMode] = true
                }
            });
    }

    private sealed class FakeGitWorkspaceService : IGitWorkspaceService
    {
        public Task<GitStatusData> GetStatusAsync(string projectPath, bool includeUntracked, CancellationToken cancellationToken)
        {
            var files = Enumerable.Range(1, 40)
                .Select(i => new GitStatusFileEntry { Path = $"Assets/Scripts/File{i}.cs", IndexStatus = "M" })
                .ToList();
            return Task.FromResult(new GitStatusData
            {
                IsGitRepository = true,
                RootPath = projectPath,
                Branch = "main",
                HeadSha = "deadbeef",
                IsDirty = true,
                Files = files
            });
        }

        public Task<GitDiffData> GetDiffAsync(string projectPath, string? path, bool staged, string? baseRef, string? headRef, int maxDiffChars, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<GitGraphData> GetGraphAsync(string projectPath, int limit, bool allBranches, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<GitCommitInspectData> InspectCommitAsync(string projectPath, string commitSha, int maxDiffChars, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<GitCheckpointData> CreateCheckpointAsync(string projectPath, string? label, string message, bool includeUntracked, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<GitRestoreData> RestoreAsync(string projectPath, string targetRef, List<string> paths, bool stagedOnly, bool dryRun, CancellationToken cancellationToken) => throw new NotImplementedException();
    }

    private sealed class StubPlayModeEditorKernel(string projectPath, byte[] pngBytes) : IEditorKernel
    {
        private readonly Dictionary<string, string> _results = new(StringComparer.Ordinal);
        public bool IsPlaying { get; private set; }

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
            Task.FromResult(new EditorStatus { State = "ready", ProjectPath = projectPath, UnityVersion = "6000.6.0f1" });

        public Task<OperationHandle> SubmitAsync(EditorOperationRequest request, CancellationToken cancellationToken)
        {
            var id = Guid.NewGuid().ToString("N");
            if (request.OperationId == CapabilityIds.UnityRuntimePlayMode)
            {
                using var doc = JsonDocument.Parse(request.InputJson);
                var action = doc.RootElement.GetProperty("action").GetString();
                if (action == "start") IsPlaying = true;
                else if (action == "stop") IsPlaying = false;
                _results[id] = JsonSerializer.Serialize(new UnityRuntimePlayModeData
                {
                    Action = action ?? "status",
                    IsPlaying = IsPlaying,
                    IsPaused = false,
                    Message = action ?? "status"
                }, JsonSerializerOptions.Web);
            }
            else if (request.OperationId == CapabilityIds.UnityProfilerSnapshot)
            {
                _results[id] = JsonSerializer.Serialize(new UnityProfilerSnapshotData
                {
                    SampleSource = "stub:profiler",
                    IsPlaying = IsPlaying,
                    CpuFrameTimeMs = 11.5,
                    FrameTimingAvailable = true,
                    DrawCalls = 42,
                    Batches = 18,
                    TotalAllocatedBytes = 2048,
                    Verified = true,
                    Message = "Captured PlayMode profiler"
                }, JsonSerializerOptions.Web);
            }
            else if (request.OperationId == CapabilityIds.UnityScreenshotCapture)
            {
                _results[id] = JsonSerializer.Serialize(new
                {
                    view = "game",
                    source = "camera",
                    width = 1280,
                    height = 720,
                    base64Png = Convert.ToBase64String(pngBytes),
                    message = "captured"
                });
            }
            else if (request.OperationId is CapabilityIds.EditorConsoleGet or ProjectConsoleGetHandler.StableOperationId)
            {
                _results[id] = JsonSerializer.Serialize(new ProjectConsoleLogData
                {
                    Entries =
                    [
                        new ProjectConsoleLogEntry { Level = "error", Message = "NullReferenceException in Test" }
                    ],
                    Returned = 1
                });
            }
            else if (request.OperationId is CapabilityIds.EditorConsoleStatus or "project.console-status")
            {
                _results[id] = JsonSerializer.Serialize(new ProjectConsoleStatusData
                {
                    CompilationFailed = false,
                    Errors = 0,
                    Warnings = 0
                }, JsonSerializerOptions.Web);
            }
            else if (request.OperationId == CapabilityIds.UnityComponentInspect)
            {
                using var doc = JsonDocument.Parse(request.InputJson);
                var objPath = doc.RootElement.TryGetProperty("objectPath", out var op) ? op.GetString() : string.Empty;
                var compType = doc.RootElement.TryGetProperty("componentType", out var ct) ? ct.GetString() : "Component";
                if (objPath == "/Missing")
                {
                    throw new EditorException(ErrorCodes.NotFound, "对象不存在：" + objPath);
                }

                _results[id] = JsonSerializer.Serialize(new UnityComponentInspectData
                {
                    TargetKind = "scene",
                    AssetOrScenePath = "Assets/Scenes/Main.unity",
                    ObjectPath = objPath ?? "/Player",
                    ObjectName = "Player",
                    ComponentType = compType ?? "PlayerMotor",
                    ComponentShortName = compType ?? "PlayerMotor",
                    ComponentIndex = 0,
                    PropertyCount = 4,
                    Properties =
                    [
                        new UnitySerializedPropertyEntry { PropertyPath = "m_ObjectHideFlags", Name = "m_ObjectHideFlags", PropertyType = "Integer", ValueText = "0" },
                        new UnitySerializedPropertyEntry { PropertyPath = "m_Zero", Name = "m_Zero", PropertyType = "Float", ValueText = "0" },
                        new UnitySerializedPropertyEntry { PropertyPath = "m_Speed", Name = "m_Speed", PropertyType = "Float", ValueText = "7.5" },
                        new UnitySerializedPropertyEntry { PropertyPath = "m_Damage", Name = "m_Damage", PropertyType = "Integer", ValueText = "25" }
                    ]
                }, JsonSerializerOptions.Web);
            }
            else if (request.OperationId == "unity.scene.inspect")
            {
                using var doc = JsonDocument.Parse(request.InputJson);
                var path = doc.RootElement.GetProperty("target").GetProperty("hierarchyPath").GetString() ?? "/";
                if (path == "/Missing")
                {
                    throw new EditorException(ErrorCodes.NotFound, "场景对象不存在：" + path);
                }

                _results[id] = JsonSerializer.Serialize(new UnitySceneInspectionData
                {
                    SceneName = "Main",
                    ScenePath = "Assets/Scenes/Main.unity",
                    IsDirty = false,
                    ObjectCount = 1,
                    Truncated = false,
                    Hierarchy =
                    [
                        new UnityInspectedObject
                        {
                            Name = path.TrimStart('/'),
                            HierarchyPath = path,
                            ActiveSelf = true,
                            Components = ["UnityEngine.Transform", "UnityEngine.BoxCollider", "Game.Controller"]
                        }
                    ]
                }, JsonSerializerOptions.Web);
            }

            return Task.FromResult(new OperationHandle { OperationId = request.OperationId, JobId = id });
        }

        public Task<EditorOperationResult> GetResultAsync(OperationHandle handle, CancellationToken cancellationToken) =>
            Task.FromResult(new EditorOperationResult
            {
                Handle = handle,
                Status = OperationStatus.Completed,
                OutputJson = _results[handle.JobId!]
            });

        public Task CancelAsync(OperationHandle handle, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
