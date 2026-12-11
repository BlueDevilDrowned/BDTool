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
using BDTool.Contracts.Activity;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Contracts.Workspace;
using BDTool.Core;
using BDTool.Core.Capabilities;
using BDTool.Core.Projects;
using BDTool.Core.Unity;
using BDTool.Operations.Capabilities;
using BDTool.Operations.Catalog;
using BDTool.Operations.Diagnostics;
using BDTool.Operations.Projects;
using BDTool.Operations.Unity;
using BDTool.Provider.Local;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class Stage28Track2AuditTests : IDisposable
{
    private readonly TemporaryProjectDirectory _project = new();

    public Stage28Track2AuditTests()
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
    public async Task T1a_CompileDiagnose_SupportsSlnxWithNestedFolderProjects()
    {
        var projSubDir = Path.Combine(_project.ProjectPath, "Projects");
        Directory.CreateDirectory(projSubDir);

        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Assets", "Scripts", "CleanRuntime.cs"),
            "public class CleanRuntime { public int Ok() => 42; }\n");
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Assets", "Scripts", "BrokenEditorTool.cs"),
            "public class BrokenEditorTool { public void Run() { UndefinedEditorHelper(); } }\n");

        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Game.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>netstandard2.1</TargetFramework>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="Assets\Scripts\CleanRuntime.cs" />
              </ItemGroup>
            </Project>
            """);

        File.WriteAllText(
            Path.Combine(projSubDir, "Game.Editor.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>netstandard2.1</TargetFramework>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="..\Assets\Scripts\BrokenEditorTool.cs" />
              </ItemGroup>
            </Project>
            """);

        var projectName = Path.GetFileName(_project.ProjectPath);
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, $"{projectName}.slnx"),
            """
            <Solution>
              <Project Path="Game.csproj" />
              <Folder Name="/Editor/">
                <Project Path="Projects/Game.Editor.csproj" />
              </Folder>
            </Solution>
            """);

        var service = new UnityOfflineCompileDiagnosticService();
        var res = await service.DiagnoseAsync(
            new UnityCompileDiagnoseRequest
            {
                ProjectPath = _project.ProjectPath,
                Mode = "dotnet",
                MaxDiagnostics = 30
            },
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, res.Status);
        Assert.NotNull(res.Data);
        Assert.True(res.Data.HasErrors);
        Assert.Equal("dotnet", res.Data.ModeUsed);
        Assert.Contains(res.Data.Diagnostics, d => d.Code == "CS0103" && d.Message.Contains("UndefinedEditorHelper", StringComparison.Ordinal));
    }

    [Fact]
    public async Task T1b_CompileDiagnose_AggregatesSiblingAsmdefAndEditorCsprojs_WhenNoSlnOrSlnx()
    {
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Assets", "Scripts", "CleanMain.cs"),
            "public class CleanMain { public int Value => 1; }\n");
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Assets", "Scripts", "BrokenAsmdefEditor.cs"),
            "public class BrokenAsmdefEditor { public void Check() { MissingAsmdefSymbol(); } }\n");

        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Assembly-CSharp.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>netstandard2.1</TargetFramework>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="Assets\Scripts\CleanMain.cs" />
              </ItemGroup>
            </Project>
            """);

        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "MyGame.Editor.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>netstandard2.1</TargetFramework>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="Assets\Scripts\BrokenAsmdefEditor.cs" />
              </ItemGroup>
            </Project>
            """);

        var service = new UnityOfflineCompileDiagnosticService();
        var res = await service.DiagnoseAsync(
            new UnityCompileDiagnoseRequest
            {
                ProjectPath = _project.ProjectPath,
                Mode = "dotnet",
                MaxDiagnostics = 30
            },
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, res.Status);
        Assert.NotNull(res.Data);
        Assert.True(res.Data.HasErrors);
        Assert.Equal("dotnet", res.Data.ModeUsed);
        Assert.Contains(res.Data.Diagnostics, d => d.Code == "CS0103" && d.Message.Contains("MissingAsmdefSymbol", StringComparison.Ordinal));
    }

    [Fact]
    public async Task T2_ParsePerformance_MarkdownColumnsAligned_AllStatisticalColumns()
    {
        var mdPath = Path.Combine(_project.ProjectPath, "Logs", "aligned-bench.md");
        Directory.CreateDirectory(Path.GetDirectoryName(mdPath)!);
        File.WriteAllText(mdPath, """
            # Benchmark Report

            | Metric | Unit | Min | Mean | P50 | P95 | P99 | Max | StdDev | Samples |
            | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
            | FrameTime | ms | 4.1 | 7.5 | 7.2 | 11.4 | 13.8 | 15.2 | 2.15 | 120 |
            | GcAlloc | KB | 0.5 | 1.2 | 1.0 | 2.4 | 3.1 | 4.0 | 0.65 | 120 |

            | Benchmark | P50 | P95 | Max |
            | --- | --- | --- | --- |
            | LoadSceneMs | 12.0 | 18.5 | 21.0 |
            """);

        var service = new UnityPerformanceAnalysisService();
        var res = await service.ParsePerformanceTestsAsync(
            _project.ProjectPath,
            "Logs/aligned-bench.md",
            baselinePath: null,
            regressionThresholdPercent: 10.0,
            thresholds: null,
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, res.Status);
        Assert.Equal(3, res.Data.SampleGroupCount);

        var frame = Assert.Single(res.Data.Metrics, m => m.SampleGroup == "FrameTime");
        Assert.Equal("ms", frame.Unit);
        Assert.Equal(4.1, frame.Min);
        Assert.Equal(7.5, frame.Mean);
        Assert.Equal(7.2, frame.MedianP50);
        Assert.Equal(11.4, frame.P95);
        Assert.Equal(13.8, frame.P99);
        Assert.Equal(15.2, frame.Max);
        Assert.Equal(2.15, frame.StdDev);
        Assert.Equal(120, frame.SampleCount);

        var gc = Assert.Single(res.Data.Metrics, m => m.SampleGroup == "GcAlloc");
        Assert.Equal("KB", gc.Unit);
        Assert.Equal(0.5, gc.Min);
        Assert.Equal(1.2, gc.Mean);
        Assert.Equal(1.0, gc.MedianP50);
        Assert.Equal(2.4, gc.P95);
        Assert.Equal(3.1, gc.P99);
        Assert.Equal(4.0, gc.Max);
        Assert.Equal(0.65, gc.StdDev);
        Assert.Equal(120, gc.SampleCount);

        var scene = Assert.Single(res.Data.Metrics, m => m.SampleGroup == "LoadSceneMs");
        Assert.Equal(12.0, scene.Mean);
        Assert.Equal(12.0, scene.MedianP50);
        Assert.Equal(18.5, scene.P95);
        Assert.Equal(21.0, scene.Max);
        Assert.Equal(1, scene.SampleCount);
        Assert.Equal(0.0, scene.StdDev);
    }

    [Fact]
    public async Task T3_CompileDiagnoseHandler_SetsEditorCompilationFailedTrue_WhenEditorStateIsDegraded()
    {
        var logPath = Path.Combine(_project.ProjectPath, "EmptyEditor.log");
        File.WriteAllText(logPath, "Initialize engine version: 7000.0.0a8\n");

        var handler = new UnityCompileDiagnoseHandler(new UnityOfflineCompileDiagnosticService());
        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);
        var artifacts = new FileArtifactStore(_project.ProjectPath);
        var caps = new StubCapabilities();

        // Case 1: degraded state + consoleStatus returns null CompilationFailed & 0 Errors
        var degradedNullFieldsEditor = new Track2StubEditorKernel(
            "degraded-null-fields",
            _project.ProjectPath,
            editorState: "degraded",
            consoleStatus: new ProjectConsoleStatusData
            {
                Errors = 0,
                Warnings = 0,
                Logs = 0,
                CompilationFailed = null,
                Compiling = false
            });

        var res1 = Assert.IsType<OperationResult<UnityCompileDiagnoseData>>(
            await handler.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = UnityCompileDiagnoseHandler.StableOperationId,
                    ProjectPath = _project.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new { mode = "auto", editorLogPath = logPath })
                },
                new TestOpContext(workspace, artifacts, caps, degradedNullFieldsEditor),
                CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, res1.Status);
        Assert.True(res1.Data.HasErrors);
        Assert.Equal(true, res1.Data.EditorCompilationFailed);

        // Case 2: degraded state + consoleStatus probe fails (throws Timeout)
        var degradedTimeoutProbeEditor = new Track2StubEditorKernel(
            "degraded-timeout-probe",
            _project.ProjectPath,
            editorState: "degraded",
            submitException: new EditorException(ErrorCodes.Timeout, "console probe timed out"));

        var res2 = Assert.IsType<OperationResult<UnityCompileDiagnoseData>>(
            await handler.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = UnityCompileDiagnoseHandler.StableOperationId,
                    ProjectPath = _project.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new { mode = "auto", editorLogPath = logPath })
                },
                new TestOpContext(workspace, artifacts, caps, degradedTimeoutProbeEditor),
                CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, res2.Status);
        Assert.True(res2.Data.HasErrors);
        Assert.Equal(true, res2.Data.EditorCompilationFailed);
    }

    [Fact]
    public async Task T4_CapabilityRegistryAndComposition_ReportUnsupportedCapabilitiesAndPluginDrift()
    {
        // 1. CapabilityRegistryFactory reflects Capabilities[id] = false as Unsupported & clarifies profiler modes
        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);
        var wsDesc = await workspace.DescribeAsync(CancellationToken.None);
        var editorDesc = new ProviderDescriptor
        {
            Id = "akio",
            DisplayName = "Akio Unity Editor",
            Kind = ProviderKinds.Editor,
            ContractVersion = BDToolContract.Version,
            ImplementationVersion = "0.3.0",
            Capabilities = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                [CapabilityIds.EditorStatus] = true,
                [CapabilityIds.UnityEcsInspect] = false,
                [CapabilityIds.UnityBurstInspect] = false
            }
        };

        var registry = CapabilityRegistryFactory.Create([wsDesc, editorDesc]);
        var listHandler = new CapabilitiesListHandler(registry);
        var unsupportedRes = Assert.IsType<OperationResult<CapabilityListData>>(
            await listHandler.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = CapabilitiesListHandler.StableOperationId,
                    ProjectPath = _project.ProjectPath,
                    InputJson = """{"status":"unsupported"}"""
                },
                new TestOpContext(workspace, new FileArtifactStore(_project.ProjectPath), new StubCapabilities(), new Track2StubEditorKernel("stub", _project.ProjectPath, "ready")),
                CancellationToken.None));

        Assert.Contains(unsupportedRes.Data.Capabilities, c => c.Id == CapabilityIds.UnityEcsInspect && c.Status == CapabilityStatuses.Unsupported);
        Assert.Contains(unsupportedRes.Data.Capabilities, c => c.Id == CapabilityIds.UnityBurstInspect && c.Status == CapabilityStatuses.Unsupported);

        var profilerDesc = registry.Describe(CapabilityIds.UnityProfilerAnalyze);
        Assert.NotNull(profilerDesc);
        Assert.False(profilerDesc!.RequiresPlayMode);
        Assert.Contains(profilerDesc.Preconditions, p => p.Contains("mode='file'", StringComparison.Ordinal));
        Assert.Contains(profilerDesc.Preconditions, p => p.Contains("mode='live'", StringComparison.Ordinal));

        // 2. BDToolComposition local 0.3.0 package calibration marks Stage 26 tools unsupported & exposes Limits version drift
        var corePkgDir = Path.Combine(_project.ProjectPath, "Packages", UnityPackageManagerService.BdtoolCorePackage);
        var adapterPkgDir = Path.Combine(_project.ProjectPath, "Packages", UnityPackageManagerService.BdtoolAkioAdapterPackage);
        Directory.CreateDirectory(corePkgDir);
        Directory.CreateDirectory(Path.Combine(adapterPkgDir, "Editor", "Tools"));
        File.WriteAllText(Path.Combine(corePkgDir, "package.json"), """{"name":"com.bdtool.ai-core","version":"0.3.0"}""");
        File.WriteAllText(Path.Combine(adapterPkgDir, "package.json"), """{"name":"com.bdtool.ai-adapter-akio","version":"0.3.0"}""");
        File.WriteAllText(Path.Combine(_project.ProjectPath, "Packages", "manifest.json"),
            """{"dependencies":{"com.bdtool.ai-core":"file:./com.bdtool.ai-core","com.bdtool.ai-adapter-akio":"file:./com.bdtool.ai-adapter-akio"}}""");

        var fakeCli = Path.Combine(_project.ProjectPath, "unity-cli.exe");
        File.WriteAllText(fakeCli, "stub");

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _project.ProjectPath,
            CatalogPath = RepoPaths.CatalogFile,
            EditorProvider = "akio",
            UnityCliPath = fakeCli
        });

        var capListRes = Assert.IsType<OperationResult<CapabilityListData>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = CapabilitiesListHandler.StableOperationId,
                    ProjectPath = _project.ProjectPath,
                    InputJson = """{"status":"unsupported"}"""
                },
                NewActivity("t4-cap-list"),
                CancellationToken.None));

        Assert.Contains(capListRes.Data.Capabilities, c => c.Id == CapabilityIds.UnityEcsInspect);
        Assert.Contains(capListRes.Data.Capabilities, c => c.Id == CapabilityIds.UnityBurstInspect);

        // 3. DoctorHandler reports plugin version mismatch in Unity.Detail and Next when Limits show drift
        var connectedProvider = new ProviderDescriptor
        {
            Id = "akio",
            DisplayName = "Akio",
            Kind = ProviderKinds.Editor,
            ContractVersion = BDToolContract.Version,
            ImplementationVersion = "0.3.2",
            Capabilities = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                [CapabilityIds.EditorStatus] = true,
                [CapabilityIds.EditorConsoleStatus] = true
            },
            Limits = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["installedCoreVersion"] = "0.3.0",
                ["installedAdapterVersion"] = "0.3.0",
                ["bundledPluginVersion"] = "0.3.2"
            }
        };
        var stubEditor = new Track2StubEditorKernel("akio", _project.ProjectPath, "ready",
            new ProjectConsoleStatusData { Errors = 0, Warnings = 0, CompilationFailed = false });
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var doctor = new DoctorHandler(new FixedDoctorProbe(_project.ProjectPath), catalog, BDToolIdentity.Version, _project.ProjectPath, [wsDesc, connectedProvider], stubEditor);

        var doctorRes = Assert.IsType<OperationResult<DoctorReport>>(
            await doctor.ExecuteAsync(
                new OperationRequest { OperationId = DoctorHandler.StableOperationId, ProjectPath = _project.ProjectPath },
                new TestOpContext(workspace, new FileArtifactStore(_project.ProjectPath), new StubCapabilities(), stubEditor),
                CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, doctorRes.Status);
        Assert.Contains("0.3.2", doctorRes.Data.Unity.Detail, StringComparison.Ordinal);
        Assert.Contains("0.3.0", doctorRes.Data.Unity.Detail, StringComparison.Ordinal);
        Assert.NotNull(doctorRes.Next);
        Assert.Contains("installPlugins", doctorRes.Next!.Command, StringComparison.Ordinal);
    }

    [Fact]
    public async Task T5_ProfilerAnalyzeHandler_AddsWarning_WhenLiveSamplingValidIsFalse()
    {
        var handler = new UnityProfilerAnalyzeHandler(new UnityPerformanceAnalysisService());
        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);
        var artifacts = new FileArtifactStore(_project.ProjectPath);
        var caps = new StubCapabilities();

        var editor = new Track2StubEditorKernel(
            "akio",
            _project.ProjectPath,
            "ready",
            profilerData: new UnityProfilerAnalyzeData
            {
                ModeUsed = "live",
                IsPlaying = false,
                LiveSamplingValid = false,
                SampleCount = 0,
                ThresholdPassed = false,
                Message = "EditMode invalid sample"
            });

        var res = Assert.IsType<OperationResult<UnityProfilerAnalyzeData>>(
            await handler.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = UnityProfilerAnalyzeHandler.StableOperationId,
                    ProjectPath = _project.ProjectPath,
                    InputJson = """{"mode":"live"}"""
                },
                new TestOpContext(workspace, artifacts, caps, editor),
                CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, res.Status);
        Assert.Contains(res.Warnings, w => w.Code == "PROFILER_EDITMODE_INVALID_SAMPLE");
    }

    [Fact]
    public void T6_IdentityVersionAndMilestone_MatchTargetOneThreeEleven()
    {
        Assert.Equal("1.10.0", BDToolIdentity.Version);
        Assert.Equal("M8.1", BDToolIdentity.Milestone);
        Assert.Equal(BDToolIdentity.Milestone, DoctorHandler.CurrentMilestone);
    }

    [Fact]
    public async Task T7_ParsePerformance_CrlfMultiSectionPlayModeLatestFormat()
    {
        var mdPath = Path.Combine(_project.ProjectPath, ".bdtool", "artifacts", "benchmarks", "playmode-latest.md");
        Directory.CreateDirectory(Path.GetDirectoryName(mdPath)!);
        var crlfMarkdown = string.Join(
            "\r\n",
            [
                "# PlayMode Benchmark Report",
                "",
                "## Radius12_Baseline",
                "",
                "| SampleGroup | Unit | N | Min | Median (P50) | Mean | P95 | P99 | Max | StdDev |",
                "| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |",
                "| `WorldStreaming.Pump` | ms | 240 | 0.41 | 0.85 | 0.92 | 1.45 | 1.92 | 2.30 | 0.31 |",
                "",
                "## Radius24_Stress",
                "",
                "| SampleGroup | Unit | N | Min | Median (P50) | Mean | P95 | P99 | Max | StdDev |",
                "| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |",
                "| `WorldStreaming.Pump` | ms | 180 | 1.10 | 2.15 | 2.28 | 3.60 | 4.10 | 4.85 | 0.62 |"
            ]);
        File.WriteAllText(mdPath, crlfMarkdown);

        var service = new UnityPerformanceAnalysisService();
        var res = await service.ParsePerformanceTestsAsync(
            _project.ProjectPath,
            ".bdtool/artifacts/benchmarks/playmode-latest.md",
            baselinePath: null,
            regressionThresholdPercent: 10.0,
            thresholds: null,
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, res.Status);
        Assert.Equal(2, res.Data.SampleGroupCount);
        Assert.Equal(2, res.Data.TotalTests);
        Assert.Equal(2, res.Data.PassedTests);

        var baseline = Assert.Single(res.Data.Metrics, m => m.TestName == "Radius12_Baseline");
        Assert.Equal("WorldStreaming.Pump", baseline.SampleGroup);
        Assert.Equal("ms", baseline.Unit);
        Assert.Equal(240, baseline.SampleCount);
        Assert.Equal(0.41, baseline.Min);
        Assert.Equal(0.85, baseline.MedianP50);
        Assert.Equal(0.92, baseline.Mean);
        Assert.Equal(1.45, baseline.P95);
        Assert.Equal(1.92, baseline.P99);
        Assert.Equal(2.3, baseline.Max);
        Assert.Equal(0.31, baseline.StdDev);

        var stress = Assert.Single(res.Data.Metrics, m => m.TestName == "Radius24_Stress");
        Assert.Equal("WorldStreaming.Pump", stress.SampleGroup);
        Assert.Equal(180, stress.SampleCount);
        Assert.Equal(2.15, stress.MedianP50);
        Assert.Equal(2.28, stress.Mean);
        Assert.Equal(3.6, stress.P95);
        Assert.Equal(4.1, stress.P99);
        Assert.Equal(4.85, stress.Max);
        Assert.Equal(0.62, stress.StdDev);
    }

    [Fact]
    public async Task T8_CompositeEditorKernel_UnifiedConsoleRouting_AndCapabilityRegistryInheritsAkioVerified()
    {
        var official = new Track2StubEditorKernel(
            "official",
            _project.ProjectPath,
            "ready",
            new ProjectConsoleStatusData { Errors = 0, Warnings = 1 },
            capabilities: new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                [CapabilityIds.EditorStatus] = true,
                [CapabilityIds.EditorConsoleStatus] = true,
                [CapabilityIds.EditorConsoleGet] = true
            });
        var akio = new Track2StubEditorKernel(
            "akio",
            _project.ProjectPath,
            "ready",
            new ProjectConsoleStatusData { Errors = 3, Warnings = 2 },
            capabilities: new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                [CapabilityIds.EditorStatus] = true,
                [CapabilityIds.EditorConsoleStatus] = true,
                [CapabilityIds.EditorConsoleGet] = true,
                [CapabilityIds.EditorConsoleClear] = true
            });

        var officialDesc = await official.DescribeAsync(CancellationToken.None);
        var akioDesc = await akio.DescribeAsync(CancellationToken.None);
        using var composite = new CompositeEditorKernel(official, officialDesc, akio, akioDesc);
        var compositeDesc = await composite.DescribeAsync(CancellationToken.None);

        var statusHandle = await composite.SubmitAsync(
            new EditorOperationRequest { OperationId = ProjectConsoleStatusHandler.StableOperationId, ProjectPath = _project.ProjectPath, InputJson = "{}" },
            CancellationToken.None);
        Assert.StartsWith("akio-", statusHandle.JobId, StringComparison.Ordinal);

        var getHandle = await composite.SubmitAsync(
            new EditorOperationRequest { OperationId = ProjectConsoleGetHandler.StableOperationId, ProjectPath = _project.ProjectPath, InputJson = "{}" },
            CancellationToken.None);
        Assert.StartsWith("akio-", getHandle.JobId, StringComparison.Ordinal);

        var clearHandle = await composite.SubmitAsync(
            new EditorOperationRequest { OperationId = ProjectConsoleClearHandler.StableOperationId, ProjectPath = _project.ProjectPath, InputJson = "{}", Mutating = true },
            CancellationToken.None);
        Assert.StartsWith("akio-", clearHandle.JobId, StringComparison.Ordinal);

        // CapabilityRegistryFactory inherits verified akio entries under composite
        var workspaceDesc = await new LocalWorkspaceKernel(_project.ProjectPath).DescribeAsync(CancellationToken.None);
        var verified = new Dictionary<string, VerifiedCapabilityRecord>(StringComparer.Ordinal)
        {
            [ProjectVerifiedCapabilitiesStore.BuildKey("akio", CapabilityIds.EditorConsoleClear)] = new VerifiedCapabilityRecord
            {
                ProviderId = "akio",
                CapabilityId = CapabilityIds.EditorConsoleClear,
                OperationId = ProjectConsoleClearHandler.StableOperationId,
                ActivityId = "act-clear-1",
                VerifiedAtUtc = "2026-12-07T00:00:00Z"
            }
        };
        var registry = CapabilityRegistryFactory.Create([workspaceDesc, compositeDesc], verified);
        var clearCap = registry.Describe(ProjectConsoleClearHandler.StableOperationId);
        Assert.NotNull(clearCap);
        Assert.Equal(CapabilityStatuses.Available, clearCap!.Status);
        var compositeBinding = Assert.Single(clearCap.Bindings, b => b.ProviderId == "composite");
        Assert.Equal(CapabilityStatuses.Available, compositeBinding.Status);
    }

    [Fact]
    public async Task T9_ProviderHotRefresh_TriggeredByProjectBootstrapAndScriptRecompile()
    {
        var slot = new RecordingEditorSlot();
        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);
        var artifacts = new FileArtifactStore(_project.ProjectPath);
        var caps = new StubCapabilities();

        // 1. ProjectBootstrapHandler triggers RefreshAsync on non-dry-run plugin change
        var bootHandler = new ProjectBootstrapHandler(new StubBootstrapService(pluginsChanged: true), slot);
        var bootRes = await bootHandler.ExecuteAsync(
            new OperationRequest
            {
                OperationId = ProjectBootstrapHandler.StableOperationId,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"dryRun":false}"""
            },
            new TestOpContext(workspace, artifacts, caps, new Track2StubEditorKernel("akio", _project.ProjectPath, "ready")),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, bootRes.Status);
        Assert.Single(slot.RefreshedProjectPaths);
        Assert.Equal(_project.ProjectPath, slot.RefreshedProjectPaths[0]);

        // 2. UnityScriptRecompileHandler triggers RefreshAsync only on success
        var recompileOkEditor = new RecompileStubEditorKernel(failed: false);
        var recompileHandler = new UnityScriptRecompileHandler(slot);
        var recompileOkRes = await recompileHandler.ExecuteAsync(
            new OperationRequest
            {
                OperationId = UnityScriptRecompileHandler.StableOperationId,
                ProjectPath = _project.ProjectPath,
                InputJson = "{}"
            },
            new TestOpContext(workspace, artifacts, caps, recompileOkEditor),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, recompileOkRes.Status);
        Assert.Equal(2, slot.RefreshedProjectPaths.Count);

        var recompileFailEditor = new RecompileStubEditorKernel(failed: true);
        var recompileFailRes = await recompileHandler.ExecuteAsync(
            new OperationRequest
            {
                OperationId = UnityScriptRecompileHandler.StableOperationId,
                ProjectPath = _project.ProjectPath,
                InputJson = "{}"
            },
            new TestOpContext(workspace, artifacts, caps, recompileFailEditor),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, recompileFailRes.Status);
        Assert.Equal(2, slot.RefreshedProjectPaths.Count);
    }

    [Fact]
    public async Task T10_ProjectBootstrapService_DetectsSlnx_AndSplitsPackageWarnings()
    {
        var projectName = Path.GetFileName(_project.ProjectPath);
        File.WriteAllText(Path.Combine(_project.ProjectPath, $"{projectName}.slnx"), "<Solution />\n");
        var corePkgDir = Path.Combine(_project.ProjectPath, "Packages", UnityPackageManagerService.BdtoolCorePackage);
        Directory.CreateDirectory(corePkgDir);

        var diagStub = new StubCompileDiagnosticService();
        var service = new ProjectBootstrapService(
            new StubUnityEnvironmentService(),
            new StubPackageManagerService(),
            skillsSourceRoot: Path.Combine(_project.ProjectPath, "_no_skills"),
            agentsSourceRoot: Path.Combine(_project.ProjectPath, "_no_agents"),
            mcpServerAssemblyPath: string.Empty,
            compileDiagnosticService: diagStub);

        var res = await service.BootstrapAsync(
            new ProjectBootstrapRequest
            {
                ProjectPath = _project.ProjectPath,
                Provider = "both",
                InstallPlugins = true,
                InstallSkills = false,
                InstallAgents = false,
                SetupCodexMcp = false,
                SetupMcpJson = false,
                SetupGitignore = false,
                DryRun = false,
                VerifyAfterInstall = true
            },
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, res.Status);
        Assert.NotNull(diagStub.LastRequest);
        Assert.Equal("dotnet", diagStub.LastRequest!.Mode);
        Assert.True(res.Data.CompileSelfCheckExecuted);
        Assert.True(res.Data.CompileSelfCheckPassed);
        Assert.Equal("passed", res.Data.CompileSelfCheckStatus);
        Assert.Contains("packageWarnings=0, projectWarnings=52", res.Data.CompileSelfCheckMessage, StringComparison.Ordinal);
    }

    private static ActivityContext NewActivity(string id) => new()
    {
        ActivityId = id,
        TraceId = id,
        Source = ActivitySources.Cli,
        Actor = new ActivityActor { Type = ActorTypes.Ai }
    };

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

    private sealed class Track2StubEditorKernel(
        string id,
        string projectPath,
        string editorState,
        ProjectConsoleStatusData? consoleStatus = null,
        Exception? submitException = null,
        UnityProfilerAnalyzeData? profilerData = null,
        IReadOnlyDictionary<string, bool>? capabilities = null) : IEditorKernel
    {
        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderDescriptor
            {
                Id = id,
                DisplayName = id,
                Kind = ProviderKinds.Editor,
                ContractVersion = BDToolContract.Version,
                ImplementationVersion = "0.3.3",
                Capabilities = capabilities is not null
                    ? new Dictionary<string, bool>(capabilities, StringComparer.Ordinal)
                    : new Dictionary<string, bool>(StringComparer.Ordinal)
                    {
                        [CapabilityIds.EditorStatus] = true,
                        [CapabilityIds.EditorConsoleStatus] = true,
                        [CapabilityIds.EditorConsoleGet] = true,
                        [CapabilityIds.UnityProfilerAnalyze] = true
                    }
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
                CapabilityIds.UnityProfilerAnalyze => JsonSerializer.Serialize(profilerData ?? new UnityProfilerAnalyzeData()),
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

    private sealed class RecordingEditorSlot : IRuntimeEditorProviderSlot
    {
        public List<string?> RefreshedProjectPaths { get; } = new();
        public IEditorKernel? CurrentEditor => null;
        public IReadOnlyList<ProviderDescriptor> CurrentProviders => Array.Empty<ProviderDescriptor>();
        public string ActiveProviderId => "akio";

        public Task<OperationResult<UnityEditorConnectData>> ConnectAsync(
            string? preferredProvider,
            string? projectPath,
            CancellationToken cancellationToken) =>
            Task.FromResult(new OperationResult<UnityEditorConnectData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityEditorConnectData { Connected = true, Assembled = true, ProviderId = "akio" }
            });

        public Task RefreshAsync(string? projectPath, CancellationToken cancellationToken)
        {
            RefreshedProjectPaths.Add(projectPath);
            return Task.CompletedTask;
        }
    }

    private sealed class StubBootstrapService(bool pluginsChanged) : IProjectBootstrapService
    {
        public Task<OperationResult<ProjectBootstrapData>> BootstrapAsync(
            ProjectBootstrapRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new OperationResult<ProjectBootstrapData>
            {
                Status = OperationStatus.Completed,
                Data = new ProjectBootstrapData
                {
                    ProjectPath = request.ProjectPath,
                    Provider = request.Provider,
                    DryRun = request.DryRun,
                    PluginsChanged = pluginsChanged,
                    PluginsVerified = true
                }
            });
    }

    private sealed class RecompileStubEditorKernel(bool failed) : IEditorKernel
    {
        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderDescriptor
            {
                Id = "akio",
                Kind = ProviderKinds.Editor,
                DisplayName = "akio",
                Capabilities = new Dictionary<string, bool>(StringComparer.Ordinal)
                {
                    [CapabilityIds.UnityScriptRecompile] = true
                }
            });

        public Task<EditorStatus> GetStatusAsync(EditorStatusRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new EditorStatus { State = "ready", ProjectPath = request.ProjectPath });

        public Task<OperationHandle> SubmitAsync(EditorOperationRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new OperationHandle { JobId = "recompile-1", OperationId = request.OperationId });

        public Task<EditorOperationResult> GetResultAsync(OperationHandle handle, CancellationToken cancellationToken) =>
            Task.FromResult(new EditorOperationResult
            {
                Handle = handle,
                Status = OperationStatus.Completed,
                OutputJson = JsonSerializer.Serialize(new UnityScriptRecompileData
                {
                    Status = failed ? "failed" : "completed",
                    Compiled = !failed,
                    Failed = failed,
                    CompilationFailed = failed,
                    Message = failed ? "compile failed" : "ok"
                })
            });

        public Task CancelAsync(OperationHandle handle, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class StubCompileDiagnosticService : IUnityOfflineCompileDiagnosticService
    {
        public UnityCompileDiagnoseRequest? LastRequest { get; private set; }

        public Task<OperationResult<UnityCompileDiagnoseData>> DiagnoseAsync(
            UnityCompileDiagnoseRequest request,
            CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            var diagnostics = Enumerable.Range(1, 52)
                .Select(i => new UnityCompileDiagnosticItem
                {
                    Severity = "warning",
                    Code = "CS0168",
                    File = $"Assets/Scripts/File{i}.cs",
                    Line = i,
                    Column = 1,
                    Message = "Unused local variable",
                    Category = "Assets"
                })
                .ToList();
            return Task.FromResult(new OperationResult<UnityCompileDiagnoseData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityCompileDiagnoseData
                {
                    ModeUsed = "dotnet",
                    HasErrors = false,
                    ErrorCount = 0,
                    WarningCount = 52,
                    Diagnostics = diagnostics
                }
            });
        }
    }

    private sealed class StubUnityEnvironmentService : IUnityEnvironmentService
    {
        public Task<OperationResult<UnityEditorDiscoverData>> DiscoverAsync(
            string currentProjectPath,
            bool includeHubProjects = true,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new OperationResult<UnityEditorDiscoverData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityEditorDiscoverData()
            });

        public Task<OperationResult<UnityEditorLaunchData>> LaunchOrAssociateAsync(
            string projectPath,
            string preferredEditorPath = "",
            bool dryRun = false,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new OperationResult<UnityEditorLaunchData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityEditorLaunchData()
            });
    }

    private sealed class StubPackageManagerService : IUnityPackageManagerService
    {
        public Task<OperationResult<UnityPackageListData>> ListAsync(
            string projectPath,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new OperationResult<UnityPackageListData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityPackageListData()
            });

        public Task<OperationResult<UnityPackageChangeData>> InstallAsync(
            UnityPackageInstallRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new OperationResult<UnityPackageChangeData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityPackageChangeData()
            });

        public Task<OperationResult<UnityPackageChangeData>> RemoveAsync(
            UnityPackageRemoveRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new OperationResult<UnityPackageChangeData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityPackageChangeData()
            });

        public Task<OperationResult<UnityPluginSetupData>> SetupPluginsAsync(
            UnityPluginSetupRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new OperationResult<UnityPluginSetupData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityPluginSetupData
                {
                    Changed = true,
                    Verified = true,
                    Items =
                    [
                        new UnityPluginSetupItem
                        {
                            PackageName = UnityPackageManagerService.BdtoolCorePackage,
                            Status = "installed",
                            Changed = true
                        }
                    ]
                }
            });
    }
}
