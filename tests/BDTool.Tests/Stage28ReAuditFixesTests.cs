using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Activity;
using BDTool.Application.Diagnostics;
using BDTool.Composition;
using BDTool.Contracts;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Contracts.Workspace;
using BDTool.Core;
using BDTool.Core.Unity;
using BDTool.Operations.Catalog;
using BDTool.Operations.Diagnostics;
using BDTool.Operations.Projects;
using BDTool.Operations.Unity;
using BDTool.Provider.Local;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class Stage28ReAuditFixesTests : IDisposable
{
    private readonly TemporaryProjectDirectory _project = new();

    public Stage28ReAuditFixesTests()
    {
        Directory.CreateDirectory(Path.Combine(_project.ProjectPath, "Assets", "Scripts"));
        Directory.CreateDirectory(Path.Combine(_project.ProjectPath, "ProjectSettings"));
        Directory.CreateDirectory(Path.Combine(_project.ProjectPath, "Packages"));
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "ProjectSettings", "ProjectVersion.txt"),
            "m_EditorVersion: 7000.0.0a8\n");
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Packages", "manifest.json"),
            "{\"dependencies\":{}}\n");
    }

    public void Dispose() => _project.Dispose();

    [Fact]
    public async Task Item2_CompileDiagnoseAuto_FallsBackToDotnet_WhenLogEmptyAndLiveFailedNull_OrEditorDegraded()
    {
        var logPath = Path.Combine(_project.ProjectPath, "SyntheticEditor.log");
        File.WriteAllText(
            logPath,
            "Initialize engine version: 7000.0.0a8\nRefresh: detecting if any assets need to be imported or removed ...\n");

        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Assets", "Scripts", "BrokenOffline.cs"),
            "public class BrokenOffline { public void Run() { MissingSymbolCall(); } }\n");

        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Assembly-CSharp.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>netstandard2.1</TargetFramework>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="Assets\Scripts\BrokenOffline.cs" />
              </ItemGroup>
            </Project>
            """);

        var handler = new UnityCompileDiagnoseHandler(new UnityOfflineCompileDiagnosticService());
        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);
        var artifacts = new FileArtifactStore(_project.ProjectPath);
        var caps = new StubCapabilities();

        // 1. Editor state == "degraded" and consoleStatus has Errors > 0 with CompilationFailed == null
        var degradedEditor = new ConfigurableStubEditorKernel(
            "degraded-stub",
            _project.ProjectPath,
            editorState: "degraded",
            consoleStatus: new ProjectConsoleStatusData
            {
                Errors = 1,
                Warnings = 0,
                Logs = 0,
                CompilationFailed = null,
                Compiling = false
            });

        var degradedRes = Assert.IsType<OperationResult<UnityCompileDiagnoseData>>(
            await handler.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = UnityCompileDiagnoseHandler.StableOperationId,
                    ProjectPath = _project.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new { mode = "auto", editorLogPath = logPath, maxDiagnostics = 30 })
                },
                new TestOpContext(workspace, artifacts, caps, degradedEditor),
                CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, degradedRes.Status);
        Assert.True(degradedRes.Data.HasErrors);
        Assert.Equal(true, degradedRes.Data.EditorCompilationFailed);
        Assert.Equal("dotnet", degradedRes.Data.ModeUsed);
        Assert.Contains(degradedRes.Data.Diagnostics, d => d.Code == "CS0103");

        // 2. Console status probe times out -> liveFailed == null, clean Editor.log -> auto still falls back to dotnet
        var timeoutProbeEditor = new ConfigurableStubEditorKernel(
            "timeout-stub",
            _project.ProjectPath,
            editorState: "ready",
            submitException: new EditorException(ErrorCodes.Timeout, "probe timed out"));

        var nullLiveRes = Assert.IsType<OperationResult<UnityCompileDiagnoseData>>(
            await handler.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = UnityCompileDiagnoseHandler.StableOperationId,
                    ProjectPath = _project.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new { mode = "auto", editorLogPath = logPath, maxDiagnostics = 30 })
                },
                new TestOpContext(workspace, artifacts, caps, timeoutProbeEditor),
                CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, nullLiveRes.Status);
        Assert.True(nullLiveRes.Data.HasErrors);
        Assert.Equal("dotnet", nullLiveRes.Data.ModeUsed);
        Assert.Contains(nullLiveRes.Data.Diagnostics, d => d.Code == "CS0103");
    }

    [Fact]
    public async Task Item2_DoctorHandler_MarksDegraded_WhenConsoleHasErrorsWithoutExplicitCompilationFailed()
    {
        var editor = new ConfigurableStubEditorKernel(
            "console-errors-stub",
            _project.ProjectPath,
            editorState: "ready",
            consoleStatus: new ProjectConsoleStatusData
            {
                Errors = 2,
                Warnings = 1,
                Logs = 0,
                CompilationFailed = null,
                Compiling = false
            });
        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);
        var providers = new[]
        {
            await workspace.DescribeAsync(CancellationToken.None),
            await editor.DescribeAsync(CancellationToken.None)
        };

        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var doctor = new DoctorHandler(new FixedDoctorProbe(_project.ProjectPath), catalog, BDToolIdentity.Version, _project.ProjectPath, providers, editor);
        var doctorRes = Assert.IsType<OperationResult<DoctorReport>>(
            await doctor.ExecuteAsync(
                new OperationRequest { OperationId = DoctorHandler.StableOperationId, ProjectPath = _project.ProjectPath },
                new TestOpContext(workspace, new FileArtifactStore(_project.ProjectPath), new StubCapabilities(), editor),
                CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, doctorRes.Status);
        Assert.Equal(DoctorStates.Degraded, doctorRes.Data.State);
        Assert.Equal("degraded", doctorRes.Data.Unity.Integration);
        var unityCheck = Assert.Single(doctorRes.Data.Checks, c => c.Id == "unity.connection");
        Assert.Equal(DoctorCheckStatuses.Warn, unityCheck.Status);
        Assert.Equal("unity.compile.diagnose", doctorRes.Next?.Command);
    }

    [Fact]
    public async Task Item2_CompositeEditorKernel_ReadOnlyFallsBackOnPrimaryTimeout_MutatingStaysStrict()
    {
        var primary = new ConfigurableStubEditorKernel(
            "official",
            _project.ProjectPath,
            editorState: "ready",
            capabilities: [CapabilityIds.EditorStatus, CapabilityIds.EditorConsoleStatus, CapabilityIds.UnitySerializedWrite],
            submitException: new EditorException(ErrorCodes.Timeout, "primary timed out"));
        var secondary = new ConfigurableStubEditorKernel(
            "akio",
            _project.ProjectPath,
            editorState: "ready",
            capabilities: [CapabilityIds.EditorStatus, CapabilityIds.EditorConsoleStatus, CapabilityIds.UnitySerializedWrite],
            consoleStatus: new ProjectConsoleStatusData { Errors = 1, Warnings = 0, CompilationFailed = true });

        var pDesc = await primary.DescribeAsync(CancellationToken.None);
        var sDesc = await secondary.DescribeAsync(CancellationToken.None);
        using var composite = new CompositeEditorKernel(primary, pDesc, secondary, sDesc);

        // Read-only request falls back to secondary on primary Timeout
        var readHandle = await composite.SubmitAsync(
            new EditorOperationRequest
            {
                OperationId = ProjectConsoleStatusHandler.StableOperationId,
                ProjectPath = _project.ProjectPath,
                InputJson = "{}",
                Mutating = false
            },
            CancellationToken.None);
        var readResult = await composite.GetResultAsync(readHandle, CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, readResult.Status);
        Assert.Contains("compilationFailed", readResult.OutputJson, StringComparison.OrdinalIgnoreCase);

        // Mutating write request does NOT fall back on primary Timeout
        var ex = await Assert.ThrowsAsync<EditorException>(() => composite.SubmitAsync(
            new EditorOperationRequest
            {
                OperationId = CapabilityIds.UnitySerializedWrite,
                ProjectPath = _project.ProjectPath,
                InputJson = "{}",
                Mutating = true
            },
            CancellationToken.None));
        Assert.Equal(ErrorCodes.Timeout, ex.Code);
    }

    [Fact]
    public async Task Item4_ParsePerformance_ParsesTestsSampleGroupsJson_AndPreservesPercentiles()
    {
        var jsonPath = Path.Combine(_project.ProjectPath, ".bdtool", "artifacts", "benchmarks", "worldgen.json");
        Directory.CreateDirectory(Path.GetDirectoryName(jsonPath)!);
        File.WriteAllText(jsonPath, """
            {
              "schema": "worldgen-benchmark-v1",
              "generatedUtc": "2026-12-06T12:00:00Z",
              "tests": [
                {
                  "name": "WorldGen_GenerateChunk_16x16",
                  "passed": true,
                  "sampleGroups": [
                    {
                      "name": "ChunkGenMs",
                      "unit": "ms",
                      "sampleCount": 20,
                      "min": 4.2,
                      "max": 12.8,
                      "mean": 6.5,
                      "p50": 6.1,
                      "p95": 10.4,
                      "p99": 12.1,
                      "stdDev": 1.85
                    }
                  ]
                },
                {
                  "testName": "WorldGen_BiomeBlend",
                  "status": "Failed",
                  "sampleGroups": [
                    {
                      "name": "BlendMs",
                      "unit": "ms",
                      "samples": [1.0, 2.0, 3.0]
                    }
                  ]
                }
              ]
            }
            """);

        var service = new UnityPerformanceAnalysisService();
        var res = await service.ParsePerformanceTestsAsync(
            _project.ProjectPath,
            ".bdtool/artifacts/benchmarks/worldgen.json",
            baselinePath: null,
            regressionThresholdPercent: 10.0,
            thresholds: [new UnityBenchmarkThresholdRule { Metric = "ChunkGenMs", MaxP95 = 12.0 }],
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, res.Status);
        Assert.Empty(res.Warnings);
        Assert.True(res.Data.ThresholdPassed);
        Assert.Equal(2, res.Data.TotalTests);
        Assert.Equal(1, res.Data.PassedTests);
        Assert.Equal(1, res.Data.FailedTests);
        Assert.Equal(2, res.Data.SampleGroupCount);

        var chunkMetric = Assert.Single(res.Data.Metrics, m => m.SampleGroup == "ChunkGenMs");
        Assert.Equal("WorldGen_GenerateChunk_16x16", chunkMetric.TestName);
        Assert.Equal(20, chunkMetric.SampleCount);
        Assert.Equal(4.2, chunkMetric.Min);
        Assert.Equal(12.8, chunkMetric.Max);
        Assert.Equal(6.5, chunkMetric.Mean);
        Assert.Equal(6.1, chunkMetric.MedianP50);
        Assert.Equal(10.4, chunkMetric.P95);
        Assert.Equal(12.1, chunkMetric.P99);
        Assert.Equal(1.85, chunkMetric.StdDev);

        var blendMetric = Assert.Single(res.Data.Metrics, m => m.SampleGroup == "BlendMs");
        Assert.Equal("WorldGen_BiomeBlend", blendMetric.TestName);
        Assert.Equal(3, blendMetric.SampleCount);
        Assert.Equal(2.0, blendMetric.Mean);
    }

    [Fact]
    public async Task Item4_ParsePerformance_MarkdownStrict_IgnoresMetadataHeadersAndParsesValidTable()
    {
        var mdPath = Path.Combine(_project.ProjectPath, "Logs", "bench-report.md");
        Directory.CreateDirectory(Path.GetDirectoryName(mdPath)!);
        File.WriteAllText(mdPath, """
            # WorldGen Benchmark Report

            - Generated (UTC): 2026-12-06T14:30:00Z
            - Unity: 7000.0.0a8
            - GPU: NVIDIA GeForce RTX 4060
            - CPU: AMD Ryzen 7 7800X3D
            - RAM: 32 GB
            - Seed: 42
            - ChunkGenTimeMs: 4.5 ms

            | Property | Value |
            | --- | --- |
            | Generated (UTC) | 2026-12-06T14:30:00Z |
            | Unity | 7000.0.0a8 |
            | GPU | NVIDIA GeForce RTX 4060 |

            | Metric | Unit | Mean | P95 | Max |
            | --- | --- | --- | --- | --- |
            | FrameTimeMs | ms | 8.5 | 11.2 | 13.0 |
            """);

        var service = new UnityPerformanceAnalysisService();
        var res = await service.ParsePerformanceTestsAsync(
            _project.ProjectPath,
            "Logs/bench-report.md",
            baselinePath: null,
            regressionThresholdPercent: 10.0,
            thresholds: null,
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, res.Status);
        Assert.Empty(res.Warnings);
        Assert.True(res.Data.ThresholdPassed);
        Assert.Equal(2, res.Data.SampleGroupCount);
        Assert.Contains(res.Data.Metrics, m => m.SampleGroup == "ChunkGenTimeMs" && m.Mean == 4.5);
        Assert.Contains(res.Data.Metrics, m => m.SampleGroup == "FrameTimeMs" && m.Mean == 8.5 && m.P95 == 11.2 && m.Max == 13.0);
        Assert.DoesNotContain(res.Data.Metrics, m => m.Mean is 2026.0 or 7000.0 or 4060.0 or 7.0 or 32.0 or 42.0);
    }

    [Fact]
    public async Task Item4_ZeroSampleStrictness_MarksThresholdFailedAndEmitsWarning()
    {
        var artifactsDir = Path.Combine(_project.ProjectPath, ".bdtool", "artifacts");
        Directory.CreateDirectory(artifactsDir);

        // 1. Incompatible worldgen-benchmark JSON fed to unity.profiler.analyze(mode: "file")
        var benchJsonRel = ".bdtool/artifacts/incompatible-bench.json";
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, benchJsonRel),
            """
            {
              "schema": "worldgen-benchmark-v1",
              "tests": [
                {
                  "name": "WorldGenTest",
                  "sampleGroups": [
                    { "name": "ChunkGenMs", "unit": "ms", "mean": 6.5 }
                  ]
                }
              ]
            }
            """);

        var service = new UnityPerformanceAnalysisService();
        var profRes = await service.AnalyzeFileAsync(
            _project.ProjectPath,
            benchJsonRel,
            maxP95FrameMs: null,
            maxGcAllocKb: null,
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, profRes.Status);
        Assert.Equal(0, profRes.Data.SampleCount);
        Assert.False(profRes.Data.ThresholdPassed);
        Assert.NotEmpty(profRes.Data.ThresholdViolations);
        Assert.Contains(profRes.Warnings, w => w.Code == "EMPTY_PROFILER_SAMPLES");

        // 2. Metadata-only Markdown fed to unity.tests.parse-performance
        var metaOnlyMdRel = ".bdtool/artifacts/metadata-only.md";
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, metaOnlyMdRel),
            """
            - Generated (UTC): 2026-12-06T14:30:00Z
            - Unity: 7000.0.0a8
            - GPU: NVIDIA GeForce RTX 4060
            """);

        var perfNoRules = await service.ParsePerformanceTestsAsync(
            _project.ProjectPath,
            metaOnlyMdRel,
            baselinePath: null,
            regressionThresholdPercent: 10.0,
            thresholds: null,
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, perfNoRules.Status);
        Assert.Equal(0, perfNoRules.Data.SampleGroupCount);
        Assert.False(perfNoRules.Data.ThresholdPassed);
        Assert.NotEmpty(perfNoRules.Data.ThresholdViolations);
        Assert.Contains(perfNoRules.Warnings, w => w.Code == "EMPTY_PERFORMANCE_SAMPLES");
    }

    [Fact]
    public async Task Item1_DoctorDetectsBundledUnityPluginDrift_And_RecommendsInstallPluginsTrue()
    {
        var bundledRoot = Path.Combine(_project.ProjectPath, "_bundled_unity");
        var bundledCore = Path.Combine(bundledRoot, UnityPackageManagerService.BdtoolCorePackage);
        Directory.CreateDirectory(Path.Combine(bundledCore, "Editor"));
        File.WriteAllText(Path.Combine(bundledCore, "package.json"), """{"name":"com.bdtool.ai-core","version":"0.3.1"}""");
        File.WriteAllText(Path.Combine(bundledCore, "Editor", "UnityCoreException.cs"), "// 0.3.1 fixed\n");

        var projectCore = Path.Combine(_project.ProjectPath, "Packages", UnityPackageManagerService.BdtoolCorePackage);
        Directory.CreateDirectory(Path.Combine(projectCore, "Editor"));
        File.WriteAllText(Path.Combine(projectCore, "package.json"), """{"name":"com.bdtool.ai-core","version":"0.3.0"}""");
        File.WriteAllText(Path.Combine(projectCore, "Editor", "UnityCoreException.cs"), "// 0.3.0 stale\n");
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Packages", "manifest.json"),
            """{"dependencies":{"com.bdtool.ai-core":"file:./com.bdtool.ai-core"}}""");

        var probe = new FileSystemDoctorEnvironmentProbe(
            packageManager: new UnityPackageManagerService(bundledRoot));
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);
        var providers = new[] { await workspace.DescribeAsync(CancellationToken.None) };
        var doctor = new DoctorHandler(probe, catalog, BDToolIdentity.Version, _project.ProjectPath, providers);

        var res = Assert.IsType<OperationResult<DoctorReport>>(
            await doctor.ExecuteAsync(
                new OperationRequest { OperationId = DoctorHandler.StableOperationId, ProjectPath = _project.ProjectPath },
                new TestOpContext(workspace, new FileArtifactStore(_project.ProjectPath), new StubCapabilities(), new ConfigurableStubEditorKernel("stub", _project.ProjectPath, "not-connected")),
                CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, res.Status);
        Assert.Equal(DoctorStates.Degraded, res.Data.State);
        var driftCheck = Assert.Single(res.Data.Checks, c => c.Id == "integration.drift");
        Assert.Equal(DoctorCheckStatuses.Warn, driftCheck.Status);
        Assert.Contains("com.bdtool.ai-core", driftCheck.Detail, StringComparison.Ordinal);
        Assert.Contains("\"installPlugins\":true", res.Next!.Command, StringComparison.Ordinal);
    }

    private sealed class FixedDoctorProbe(string projectPath) : IDoctorEnvironmentProbe
    {
        public Task<DoctorEnvironmentSnapshot> ProbeAsync(string _, CancellationToken cancellationToken) =>
            Task.FromResult(new DoctorEnvironmentSnapshot
            {
                ProjectPath = projectPath,
                ProjectExists = true,
                ProjectDetail = "ok",
                StateRoot = Path.Combine(projectPath, ".bdtool"),
                StateRootWritable = true,
                StateRootDetail = "ok",
                ActivityRoot = Path.Combine(projectPath, ".bdtool", "state", "activity"),
                ActivityRootWritable = true,
                ActivityRootDetail = "ok"
            });
    }

    private sealed class StubCapabilities : ICapabilityInspector
    {
        public Task<CapabilitySnapshot> GetAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new CapabilitySnapshot());
    }

    private sealed class TestOpContext(
        IWorkspaceKernel workspace,
        IArtifactStore artifacts,
        ICapabilityInspector capabilities,
        IEditorKernel editor) : IOperationContext
    {
        public IWorkspaceKernel Workspace => workspace;
        public IEditorKernel Editor => editor;
        public IArtifactStore Artifacts => artifacts;
        public ICapabilityInspector Capabilities => capabilities;
    }

    private sealed class ConfigurableStubEditorKernel(
        string id,
        string projectPath,
        string editorState,
        ProjectConsoleStatusData? consoleStatus = null,
        Exception? submitException = null,
        IEnumerable<string>? capabilities = null) : IEditorKernel
    {
        private readonly Dictionary<string, bool> _caps = (capabilities ??
            [CapabilityIds.EditorStatus, CapabilityIds.EditorConsoleStatus, CapabilityIds.EditorConsoleGet])
            .ToDictionary(c => c, _ => true, StringComparer.Ordinal);

        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderDescriptor
            {
                Id = id,
                DisplayName = id,
                Kind = ProviderKinds.Editor,
                ContractVersion = BDToolContract.Version,
                ImplementationVersion = "1.0.0",
                Capabilities = new Dictionary<string, bool>(_caps, StringComparer.Ordinal)
            });

        public Task<EditorStatus> GetStatusAsync(EditorStatusRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new EditorStatus
            {
                State = editorState,
                ProjectPath = projectPath,
                UnityVersion = "7000.0.0a8",
                ProcessId = 4242,
                Message = "Connected"
            });

        public Task<OperationHandle> SubmitAsync(EditorOperationRequest request, CancellationToken cancellationToken)
        {
            if (submitException is not null)
            {
                throw submitException;
            }

            return Task.FromResult(new OperationHandle { JobId = $"{id}-{request.OperationId}", OperationId = request.OperationId });
        }

        public Task<EditorOperationResult> GetResultAsync(OperationHandle handle, CancellationToken cancellationToken)
        {
            var status = consoleStatus ?? new ProjectConsoleStatusData();
            var outputJson = handle.OperationId switch
            {
                ProjectConsoleStatusHandler.StableOperationId => JsonSerializer.Serialize(status),
                ProjectConsoleGetHandler.StableOperationId => JsonSerializer.Serialize(new ProjectConsoleLogData
                {
                    Counts = status,
                    CompilationFailed = status.CompilationFailed,
                    Entries = new List<ProjectConsoleLogEntry>()
                }),
                _ => "{}"
            };

            return Task.FromResult(new EditorOperationResult
            {
                Handle = handle,
                Status = OperationStatus.Completed,
                OutputJson = outputJson
            });
        }

        public Task CancelAsync(OperationHandle handle, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
