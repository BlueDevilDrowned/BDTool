using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Activity;
using BDTool.Application;
using BDTool.Application.Diagnostics;
using BDTool.Composition;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Contracts.Workspace;
using BDTool.Core;
using BDTool.Core.Capabilities;
using BDTool.Core.Codex;
using BDTool.Core.Projects;
using BDTool.Core.Unity;
using BDTool.Core.Workspace;
using BDTool.Mcp;
using BDTool.Operations.Catalog;
using BDTool.Operations.Diagnostics;
using BDTool.Operations.Handlers;
using BDTool.Operations.Projects;
using BDTool.Operations.Unity;
using BDTool.Orchestration;
using BDTool.Provider.Akio;
using BDTool.Provider.Local;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class Stage26UpgradeAndUnityDiagnosticsTests : IDisposable
{
    private readonly TemporaryProjectDirectory _project = new();

    public Stage26UpgradeAndUnityDiagnosticsTests()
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
    public async Task S26_1_Unity7000BuiltinTestFramework_RoleProfilesInMcpConfigs_And_ZeroByteBackupCleanup()
    {
        // 1. Unity 7000 resolves com.unity.test-framework in packages-lock.json without declaring in manifest.json
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Packages", "packages-lock.json"),
            """
            {
              "dependencies": {
                "com.unity.test-framework": {
                  "version": "1.4.5",
                  "depth": 0,
                  "source": "builtin"
                }
              }
            }
            """);

        var pkgService = new UnityPackageManagerService();
        var listRes = await pkgService.ListAsync(_project.ProjectPath, CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, listRes.Status);
        var tfHealth = Assert.Single(listRes.Data.Plugins, p => p.PackageName == UnityPackageManagerService.TestFrameworkPackage);
        Assert.True(tfHealth.Installed);
        Assert.StartsWith("lockfile:1.4.5", tfHealth.DeclaredReference, StringComparison.Ordinal);

        // SetupPluginsAsync must classify test-framework as builtin already-installed and NOT inject into manifest.json
        Directory.CreateDirectory(Path.Combine(_project.ProjectPath, "Packages", UnityPackageManagerService.BdtoolCorePackage));
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Packages", UnityPackageManagerService.BdtoolCorePackage, "package.json"),
            """{"name":"com.bdtool.ai-core","version":"1.0.0"}""");
        Directory.CreateDirectory(Path.Combine(_project.ProjectPath, "Packages", UnityPackageManagerService.OfficialPipelinePackage));
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Packages", UnityPackageManagerService.OfficialPipelinePackage, "package.json"),
            """{"name":"com.unity.pipeline","version":"1.0.0"}""");

        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Packages", "manifest.json"),
            """{"dependencies":{"com.bdtool.ai-core":"file:./com.bdtool.ai-core","com.unity.pipeline":"file:./com.unity.pipeline"}}""");

        var setupRes = await pkgService.SetupPluginsAsync(new UnityPluginSetupRequest
        {
            ProjectPath = _project.ProjectPath,
            Provider = "official",
            SourceMode = "auto",
            IncludeTestFramework = true,
            DryRun = false
        }, CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, setupRes.Status);
        var tfSetup = Assert.Single(setupRes.Data.Items, i => i.PackageName == UnityPackageManagerService.TestFrameworkPackage);
        Assert.Equal("already-installed", tfSetup.Status);
        Assert.Equal("builtin", tfSetup.SourceMode);
        Assert.False(tfSetup.Changed);
        Assert.DoesNotContain("com.unity.test-framework", File.ReadAllText(Path.Combine(_project.ProjectPath, "Packages", "manifest.json")));

        // 2. Legacy 0-byte .bak.* deleted while non-empty .bak.* preserved, and role profiles registered in .codex/config.toml & .mcp.json
        var codexDir = Path.Combine(_project.ProjectPath, ".codex");
        Directory.CreateDirectory(codexDir);
        File.WriteAllText(Path.Combine(codexDir, "config.toml.bak.empty"), string.Empty);
        File.WriteAllText(Path.Combine(codexDir, "config.toml.bak.nonempty"), "old = true\n");
        File.WriteAllText(Path.Combine(_project.ProjectPath, ".mcp.json.bak.empty"), string.Empty);

        var fakeMcpDll = Path.Combine(_project.ProjectPath, "bdtool-mcp.dll");
        File.WriteAllText(fakeMcpDll, "stub-mcp");
        var skillsRoot = Path.Combine(RepoPaths.Root, "skills");
        var agentsRoot = Path.Combine(RepoPaths.Root, "agents");

        var bootstrap = new ProjectBootstrapService(
            new StubUnityEnvService(),
            pkgService,
            skillsRoot,
            agentsRoot,
            fakeMcpDll);
        var bootRes = await bootstrap.BootstrapAsync(new ProjectBootstrapRequest
        {
            ProjectPath = _project.ProjectPath,
            InstallPlugins = false,
            InstallSkills = true,
            InstallAgents = true,
            SetupCodexMcp = true,
            SetupMcpJson = true,
            SetupGitignore = true,
            DryRun = false
        }, CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, bootRes.Status);

        Assert.False(File.Exists(Path.Combine(codexDir, "config.toml.bak.empty")));
        Assert.False(File.Exists(Path.Combine(_project.ProjectPath, ".mcp.json.bak.empty")));
        Assert.True(File.Exists(Path.Combine(_project.ProjectPath, ".bdtool", "backups", "codex", "config.toml.bak.nonempty")));

        var tomlText = File.ReadAllText(Path.Combine(codexDir, "config.toml"));
        Assert.Contains("[mcp_servers.bdtool]", tomlText, StringComparison.Ordinal);
        Assert.Contains("[mcp_servers.bdtool_implementer]", tomlText, StringComparison.Ordinal);
        Assert.Contains("[mcp_servers.bdtool_reviewer]", tomlText, StringComparison.Ordinal);
        Assert.Contains("[mcp_servers.bdtool_coordinator]", tomlText, StringComparison.Ordinal);
        Assert.Contains("\"--profile\", \"implementer\"", tomlText, StringComparison.Ordinal);
        Assert.Contains("\"--profile\", \"reviewer\"", tomlText, StringComparison.Ordinal);

        using var mcpDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_project.ProjectPath, ".mcp.json")));
        var servers = mcpDoc.RootElement.GetProperty("mcpServers");
        Assert.True(servers.TryGetProperty("bdtool", out _));
        Assert.True(servers.TryGetProperty("bdtool_implementer", out _));
        Assert.True(servers.TryGetProperty("bdtool_reviewer", out _));
        Assert.True(servers.TryGetProperty("bdtool_coordinator", out _));

        // Drift inspector passes when aligned
        var inspector = new ProjectIntegrationDriftInspector(skillsRoot, agentsRoot, fakeMcpDll);
        var driftAligned = await inspector.InspectAsync(_project.ProjectPath, CancellationToken.None);
        Assert.Empty(driftAligned.DriftItems);

        // DoctorHandler recommends installPlugins: false when drift exists
        File.Delete(Path.Combine(_project.ProjectPath, ".mcp.json"));
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);
        var providers = new List<ProviderDescriptor> { await workspace.DescribeAsync(CancellationToken.None) };
        var probe = new FileSystemDoctorEnvironmentProbe(skillsRoot, agentsRoot, fakeMcpDll);
        var doctor = new DoctorHandler(probe, catalog, BDToolIdentity.Version, _project.ProjectPath, providers);
        var doctorRes = Assert.IsType<OperationResult<DoctorReport>>(
            await doctor.ExecuteAsync(new OperationRequest { OperationId = "system.doctor", ProjectPath = _project.ProjectPath },
                new TestOpContext(workspace, new FileArtifactStore(_project.ProjectPath), new CatalogCapabilityInspector(catalog, new OperationHandlerRegistry(), providers)),
                CancellationToken.None));
        Assert.NotNull(doctorRes.Next);
        Assert.Contains("\"installPlugins\":false", doctorRes.Next!.Command, StringComparison.Ordinal);
    }

    [Fact]
    public async Task S26_2_OfflineCompileDiagnose_ModeDotnet_HandlesMissingAssetsJsonAndReportsRealCsError()
    {
        // Create an SDK-style .csproj without running restore (so obj/project.assets.json is missing -> NETSDK1004 on --no-restore)
        var brokenCs = Path.Combine(_project.ProjectPath, "Assets", "Scripts", "BrokenOffline.cs");
        File.WriteAllText(
            brokenCs,
            "public class BrokenOffline { public void Test() { UnknownSymbolHere(); } }\n");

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

        var service = new UnityOfflineCompileDiagnosticService();
        var res = await service.DiagnoseAsync(new UnityCompileDiagnoseRequest
        {
            ProjectPath = _project.ProjectPath,
            Mode = "dotnet",
            MaxDiagnostics = 20
        }, CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, res.Status);
        Assert.True(res.Data.HasErrors);
        Assert.True(res.Data.ErrorCount >= 1);
        Assert.Contains(res.Data.Diagnostics, d => d.Code == "CS0103");
        Assert.DoesNotContain(res.Data.Diagnostics, d => d.Code == "NETSDK1004");
    }

    [Fact]
    public async Task S26_3_HardLockPassesHolderIdForEditorWrite_And_TaskReviewDefaultsRequireVerifiedEvidenceTrue()
    {
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var activityStore = new FileActivityStore(_project.ProjectPath);
        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);
        var jobStore = new FileJobStore(_project.ProjectPath);
        var artifactStore = new FileArtifactStore(_project.ProjectPath);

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
                [CapabilityIds.UnityShaderManage] = true
            }
        };
        var providers = new[] { await workspace.DescribeAsync(CancellationToken.None), editorProvider };

        var stubEditor = new Stage26StubEditorKernel();
        var handlers = new OperationHandlerRegistry()
            .Register(new UnityShaderManageHandler())
            .Register(new BDTool.Operations.Formation.FormationCreateHandler(new FileFormationServiceFactory()))
            .Register(new BDTool.Operations.Formation.FormationTaskClaimHandler(new FileFormationServiceFactory()))
            .Register(new BDTool.Operations.Formation.FormationTaskSubmitHandler(new FileFormationServiceFactory()))
            .Register(new BDTool.Operations.Formation.FormationTaskReviewHandler(new FileFormationServiceFactory()));
        var capabilities = new CatalogCapabilityInspector(catalog, handlers, providers);
        var contextFactory = new OperationContextFactory(workspace, artifactStore, capabilities, stubEditor);
        var gateway = new ApplicationGateway(
            catalog, handlers, capabilities, contextFactory, activityStore,
            _project.ProjectPath, "test", providers, artifactStore, "local",
            jobStore: jobStore, editorWriteMutex: new FileEditorWriteMutex());

        // Create Formation with active task + executor & reviewer
        const string formationId = "fmt-s26-lock";
        await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = "formation.create",
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new
            {
                formationId,
                objective = "Editor 写锁与默认证据门禁",
                seats = new object[]
                {
                    new { seatId = "exec-1", role = "executor", access = "write", writePaths = new[] { "Assets/Shaders" } },
                    new { seatId = "rev-1", role = "reviewer", access = "read" }
                },
                tasks = new object[]
                {
                    new
                    {
                        taskId = "task-1",
                        title = "Edit shader",
                        executorSeatId = "exec-1",
                        reviewerSeatId = "rev-1",
                        access = "write",
                        writePaths = new[] { "Assets/Shaders" }
                    }
                },
                dryRun = false
            })
        }, NewActivity("s26-fmt-create"), CancellationToken.None);

        await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.FormationTaskClaim,
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new { formationId, taskId = "task-1", seatId = "exec-1", dryRun = false })
        }, NewActivity("s26-claim"), CancellationToken.None);

        // 1. Missing holderId during active task must fail
        var noHolder = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityShaderManage,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"action":"set_keyword","keyword":"_DEBUG","dryRun":false}"""
        }, NewActivity("s26-no-holder"), CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, noHolder.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, noHolder.Errors[0].Code);

        // 2. Reviewer holderId must fail
        var revHolder = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityShaderManage,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"action":"set_keyword","keyword":"_DEBUG","holderId":"rev-1","dryRun":false}"""
        }, NewActivity("s26-rev-holder"), CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, revHolder.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, revHolder.Errors[0].Code);

        // 3. Authorized executor holderId succeeds (Gateway strips holderId before strict handler parses input)
        var execOk = Assert.IsType<OperationResult<UnityShaderManageData>>(
            await gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.UnityShaderManage,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"action":"set_keyword","keyword":"_DEBUG","holderId":"exec-1","dryRun":false}"""
            }, NewActivity("s26-exec-ok"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, execOk.Status);
        Assert.True(execOk.Data.Changed);

        // 4. Submit with bogus activityId, then call formation.task-review WITHOUT specifying requireVerifiedEvidence -> defaults to true & blocks passed=true!
        await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.FormationTaskSubmit,
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new
            {
                formationId,
                taskId = "task-1",
                seatId = "exec-1",
                summary = "提交假活动 ID",
                activityIds = new[] { "act-nonexistent-s26" },
                dryRun = false
            })
        }, NewActivity("s26-sub-bad"), CancellationToken.None);

        var defaultStrictReview = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.FormationTaskReview,
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new
            {
                formationId,
                taskId = "task-1",
                reviewerSeatId = "rev-1",
                passed = true,
                dryRun = false
            })
        }, NewActivity("s26-rev-default"), CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, defaultStrictReview.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, defaultStrictReview.Errors[0].Code);
    }

    [Fact]
    public async Task S26_4_DynamicCapabilityPromotion_GcJobNoiseCleanup_And_SemanticCSharpSymbols()
    {
        // 1. Dynamic capability promotion after real non-dryRun execution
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
                [CapabilityIds.UnityBurstInspect] = true
            }
        };
        var providers = new[] { await workspace.DescribeAsync(CancellationToken.None), editorProvider };
        var stubEditor = new Stage26StubEditorKernel();
        var handlers = new OperationHandlerRegistry()
            .Register(new UnityBurstInspectHandler());

        // Before execution: unverified
        var beforeRegistry = CapabilityRegistryFactory.Create(providers, ProjectVerifiedCapabilitiesStore.LoadSnapshot(_project.ProjectPath));
        Assert.Equal(CapabilityStatuses.Unverified, beforeRegistry.Describe(CapabilityIds.UnityBurstInspect)!.Status);

        var capInspector = new CatalogCapabilityInspector(catalog, handlers, providers);
        var gateway = new ApplicationGateway(
            catalog, handlers, capInspector,
            new OperationContextFactory(workspace, artifactStore, capInspector, stubEditor),
            activityStore, _project.ProjectPath, "test", providers, artifactStore, "local", jobStore: jobStore);

        var burstRes = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityBurstInspect,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"action":"status"}"""
        }, NewActivity("s26-burst-verify"), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, burstRes.Status);

        // After execution: verified store promotes unity.burst.inspect to available
        var afterRegistry = CapabilityRegistryFactory.Create(providers, ProjectVerifiedCapabilitiesStore.LoadSnapshot(_project.ProjectPath));
        var promoted = afterRegistry.Describe(CapabilityIds.UnityBurstInspect)!;
        Assert.Equal(CapabilityStatuses.Available, promoted.Status);
        Assert.Contains(promoted.Bindings[0].Evidence, e => e.Kind == CapabilityEvidenceKinds.RuntimeExecution);

        // 2. ProjectGcService cleans terminal non-async noise jobs while preserving active/valid async jobs
        var jobsDir = Path.Combine(_project.ProjectPath, ".bdtool", "state", "jobs");
        Directory.CreateDirectory(jobsDir);
        var noiseJobPath = Path.Combine(jobsDir, "job-noise.json");
        var validAsyncJobPath = Path.Combine(jobsDir, "job-tests.json");
        File.WriteAllText(noiseJobPath, """{"jobId":"job-noise","operationId":"project.context","status":"Completed"}""");
        File.WriteAllText(validAsyncJobPath, """{"jobId":"job-tests","operationId":"unity.tests.run","status":"Completed"}""");

        var gc = await new ProjectGcService().RunAsync(new ProjectGcRequest
        {
            ProjectPath = _project.ProjectPath,
            DryRun = false
        }, CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, gc.Status);
        Assert.False(File.Exists(noiseJobPath));
        Assert.True(File.Exists(validAsyncJobPath));

        // 3. Semantic C# symbol mode avoids shadowing locals, unrelated class members, and wrong method overload arity
        var moverCs = Path.Combine(_project.ProjectPath, "Assets", "Scripts", "Movers.cs");
        File.WriteAllText(
            moverCs,
            """
            public class PlayerMover
            {
                public int Speed = 5;
                public void UpdateSpeed()
                {
                    int Speed = 99;
                    int x = Speed + this.Speed;
                }
                public int Compute(int a) => a;
                public int Compute(int a, int b) => a + b;
            }
            public class EnemyMover
            {
                public int Speed = 10;
                public void Tick()
                {
                    var p = new PlayerMover();
                    int v = p.Speed + this.Speed;
                    int r1 = p.Compute(1);
                    int r2 = p.Compute(1, 2);
                }
            }
            """);

        var symService = new CSharpSymbolService();
        var renamePreview = await symService.RenameSymbolAsync(new WorkspaceRenameSymbolRequest
        {
            ProjectPath = _project.ProjectPath,
            OldName = "Speed",
            NewName = "MoveSpeed",
            Mode = "semantic",
            TargetType = "PlayerMover",
            DryRun = true
        }, CancellationToken.None);

        Assert.Equal("semantic", renamePreview.ModeUsed);
        // Should rename PlayerMover.Speed declaration, this.Speed in PlayerMover, and p.Speed in EnemyMover = 3 replacements
        // Must NOT rename `int Speed = 99` local, `Speed +` shadowed local, EnemyMover.Speed declaration, or EnemyMover `this.Speed`!
        Assert.Equal(3, renamePreview.TotalReplacements);

        var overloadRefs = await symService.FindSymbolsAsync(new WorkspaceSymbolsRequest
        {
            ProjectPath = _project.ProjectPath,
            Action = "references",
            Query = "Compute",
            Mode = "semantic",
            Arity = 2
        }, CancellationToken.None);
        Assert.Equal("semantic", overloadRefs.ModeUsed);
        Assert.Equal(2, overloadRefs.References.Count); // declaration Compute(int a, int b) + call p.Compute(1, 2)
    }

    [Fact]
    public async Task S26_5_ProfilerAnalyze_TestsParsePerformance_And_CatalogMcpExpose122Operations()
    {
        // 1. Catalog & MCP exposure
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        Assert.True(catalog.GetAll().Count >= 122);
        var mcp = McpToolCatalog.CreateList(catalog);
        Assert.Equal(catalog.GetAll().Count, mcp.Tools.Count);

        // 2. Offline Profiler analyze (JSON & CSV)
        var artifactsDir = Path.Combine(_project.ProjectPath, ".bdtool", "artifacts");
        Directory.CreateDirectory(artifactsDir);
        File.WriteAllText(
            Path.Combine(artifactsDir, "sample-profiler.json"),
            """
            {
              "frames": [
                {"frameTimeMs": 8.0, "gcAllocKb": 1.2},
                {"frameTimeMs": 10.0, "gcAllocKb": 0.8},
                {"frameTimeMs": 22.0, "gcAllocKb": 4.0}
              ],
              "markers": [
                {"name": "PlayerLoop.Update", "totalMs": 6.5, "selfMs": 2.1, "calls": 3, "gcAllocKb": 4.0}
              ]
            }
            """);

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _project.ProjectPath,
            CatalogPath = RepoPaths.CatalogFile
        });

        var profRes = Assert.IsType<OperationResult<UnityProfilerAnalyzeData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.UnityProfilerAnalyze,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"mode":"file","sourcePath":".bdtool/artifacts/sample-profiler.json","maxP95FrameMs":16.6}"""
            }, NewActivity("s26-prof"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, profRes.Status);
        Assert.Equal(3, profRes.Data.SampleCount);
        Assert.False(profRes.Data.ThresholdPassed);
        Assert.Single(profRes.Data.ThresholdViolations);
        Assert.Single(profRes.Data.TopMarkers);

        // 3. Offline NUnit XML performance test parsing + baseline regression comparison
        File.WriteAllText(
            Path.Combine(artifactsDir, "BaselinePerf.json"),
            """
            {
              "results": [
                {
                  "Name": "PhysicsStepBenchmark",
                  "SampleGroups": [
                    { "Name": "StepMs", "Unit": "ms", "Samples": [4.0, 4.1, 3.9, 4.0] }
                  ]
                }
              ]
            }
            """);

        File.WriteAllText(
            Path.Combine(artifactsDir, "TestResults.xml"),
            """
            <?xml version="1.0" encoding="utf-8"?>
            <test-run id="1" total="1" passed="1" failed="0">
              <test-case fullname="PhysicsStepBenchmark" result="Passed">
                <output><![CDATA[
            ##performancetestresult2:{"Name":"PhysicsStepBenchmark","SampleGroups":[{"Name":"StepMs","Unit":"ms","Samples":[6.0,6.2,6.1,6.3]}]}
                ]]></output>
              </test-case>
            </test-run>
            """);

        var perfRes = Assert.IsType<OperationResult<UnityTestsParsePerformanceData>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.UnityTestsParsePerformance,
                ProjectPath = _project.ProjectPath,
                InputJson = """
                {
                  "resultsXmlPath": ".bdtool/artifacts/TestResults.xml",
                  "baselinePath": ".bdtool/artifacts/BaselinePerf.json",
                  "regressionThresholdPercent": 10
                }
                """
            }, NewActivity("s26-perf-parse"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, perfRes.Status);
        Assert.True(perfRes.Data.HasRegression);
        var metric = Assert.Single(perfRes.Data.Metrics);
        Assert.Equal("PhysicsStepBenchmark", metric.TestName);
        Assert.True(metric.RegressionDetected);
        Assert.True(metric.DeltaPercent > 40);
    }

    [Fact]
    public async Task S26_5_AkioEditorKernel_RoundTripsAllStage26UnityTools()
    {
        var fakeCli = Path.Combine(_project.ProjectPath, "unity-cli.exe");
        File.WriteAllText(fakeCli, "stub");
        var runner = new DelegateCliRunner((invocation, _) =>
        {
            var args = invocation.Arguments;
            if (args is [.., "editor", "status"])
            {
                var readyJson = JsonSerializer.Serialize(new
                {
                    success = true,
                    data = new
                    {
                        projectPath = _project.ProjectPath,
                        unityVersion = "7000.0.0a8",
                        state = "ready",
                        isPlaying = false,
                        isCompiling = false
                    }
                });
                return Task.FromResult(new UnityCliProcessResult { ExitCode = 0, Stdout = readyJson, Stderr = string.Empty });
            }

            if (args is [.., "tool", "schema", var toolName])
            {
                var isReadOnly = toolName is "bdtool_core_burst_inspect" or "bdtool_core_ecs_inspect" or "bdtool_core_profiler_analyze";
                var schemaJson = JsonSerializer.Serialize(new
                {
                    success = true,
                    data = new { name = toolName, mutating = !isReadOnly }
                });
                return Task.FromResult(new UnityCliProcessResult { ExitCode = 0, Stdout = schemaJson, Stderr = string.Empty });
            }

            if (args is [.., "tool", "call", var calledTool, "--json", _])
            {
                object payload = calledTool switch
                {
                    "bdtool_core_console_clear" => new { cleared = true, dryRun = false, cursorReset = true, session = "s1", beforeErrors = 2, beforeWarnings = 1, beforeLogs = 5, afterErrors = 0, afterWarnings = 0, afterLogs = 0, message = "cleared" },
                    "bdtool_core_editor_control" => new { action = "refresh", dryRun = false, executed = true, verified = true, savedScenes = false, processId = 1234, editorReconnected = false, message = "refreshed" },
                    "bdtool_core_shader_manage" => new { action = "find", dryRun = true, changed = false, verified = true, hasErrors = false, shaders = new[] { new { name = "Custom/Test", assetPath = "Assets/Shaders/Test.shader", renderQueue = 2000, hasErrors = false } }, message = "ok" },
                    "bdtool_core_render_settings" => new { action = "get", dryRun = false, changed = false, verified = true, qualityLevelIndex = 2, qualityLevelName = "High", vSyncCount = 1, antiAliasing = 4, fogEnabled = false, gravity = new[] { 0f, -9.81f, 0f }, fixedDeltaTime = 0.02f, timeScale = 1f, message = "ok" },
                    "bdtool_core_asset_create" => new { assetType = "RenderTexture", assetPath = "Assets/RT/Probe.renderTexture", dryRun = false, created = true, verified = true, newSha256 = new string('a', 64), changedAssets = new[] { "Assets/RT/Probe.renderTexture" }, message = "created" },
                    "bdtool_core_prefab_variant" => new { action = "create", assetPath = "Assets/Prefabs/HeroVar.prefab", sourcePrefabPath = "Assets/Prefabs/Hero.prefab", isVariant = true, dryRun = false, created = true, verified = true, newSha256 = new string('b', 64), changedAssets = new[] { "Assets/Prefabs/HeroVar.prefab" }, message = "created" },
                    "bdtool_core_burst_inspect" => new { action = "status", burstInstalled = false, compilationEnabled = false, jobCount = 0, jobs = Array.Empty<object>(), message = "not installed" },
                    "bdtool_core_ecs_inspect" => new { action = "worlds", entitiesInstalled = false, worlds = Array.Empty<object>(), systems = Array.Empty<object>(), subScenes = Array.Empty<object>(), message = "not installed" },
                    "bdtool_core_profiler_analyze" => new { modeUsed = "live", sampleCount = 1, meanFrameMs = 8.5, minFrameMs = 8.5, maxFrameMs = 8.5, p50FrameMs = 8.5, p95FrameMs = 8.5, p99FrameMs = 8.5, averageFps = 117.6, totalGcAllocKb = 512.0, thresholdPassed = true, message = "ok" },
                    _ => throw new InvalidOperationException("Unexpected tool: " + calledTool)
                };
                var respJson = JsonSerializer.Serialize(new { success = true, data = new { ok = true, data = payload } });
                return Task.FromResult(new UnityCliProcessResult { ExitCode = 0, Stdout = respJson, Stderr = string.Empty });
            }

            throw new InvalidOperationException("Unexpected args: " + string.Join(" ", args));
        });

        using var akio = new AkioEditorKernel(new AkioEditorOptions
        {
            UnityCliPath = fakeCli,
            ProjectPath = _project.ProjectPath
        }, runner);

        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);
        var providers = new List<ProviderDescriptor>
        {
            await workspace.DescribeAsync(CancellationToken.None),
            await akio.DescribeAsync(CancellationToken.None)
        };

        var handlers = new OperationHandlerRegistry()
            .Register(new ProjectConsoleClearHandler())
            .Register(new UnityEditorControlHandler(new StubUnityEnvService()))
            .Register(new UnityShaderManageHandler())
            .Register(new UnityRenderSettingsHandler())
            .Register(new UnityAssetCreateHandler())
            .Register(new UnityPrefabVariantHandler())
            .Register(new UnityBurstInspectHandler())
            .Register(new UnityEcsInspectHandler())
            .Register(new UnityProfilerAnalyzeHandler());

        var artifacts = new FileArtifactStore(_project.ProjectPath);
        var capInspector = new CatalogCapabilityInspector(catalog, handlers, providers);
        var gateway = new ApplicationGateway(
            catalog, handlers, capInspector,
            new OperationContextFactory(workspace, artifacts, capInspector, akio),
            new FileActivityStore(_project.ProjectPath),
            _project.ProjectPath, "test", providers, artifacts, "local",
            jobStore: new FileJobStore(_project.ProjectPath));

        var clearRes = Assert.IsType<OperationResult<ProjectConsoleClearData>>(
            await gateway.ExecuteAsync(new OperationRequest { OperationId = "project.console-clear", ProjectPath = _project.ProjectPath, InputJson = """{"dryRun":false}""" }, NewActivity("ak-clear"), CancellationToken.None));
        Assert.True(clearRes.Data.Cleared);

        var ctrlRes = Assert.IsType<OperationResult<UnityEditorControlData>>(
            await gateway.ExecuteAsync(new OperationRequest { OperationId = CapabilityIds.UnityEditorControl, ProjectPath = _project.ProjectPath, InputJson = """{"action":"refresh","dryRun":false}""" }, NewActivity("ak-ctrl"), CancellationToken.None));
        Assert.True(ctrlRes.Data.Executed);

        var shaderRes = Assert.IsType<OperationResult<UnityShaderManageData>>(
            await gateway.ExecuteAsync(new OperationRequest { OperationId = CapabilityIds.UnityShaderManage, ProjectPath = _project.ProjectPath, InputJson = """{"action":"find"}""" }, NewActivity("ak-shader"), CancellationToken.None));
        Assert.Single(shaderRes.Data.Shaders);

        var renderRes = Assert.IsType<OperationResult<UnityRenderSettingsData>>(
            await gateway.ExecuteAsync(new OperationRequest { OperationId = CapabilityIds.UnityRenderSettings, ProjectPath = _project.ProjectPath, InputJson = """{"action":"get"}""" }, NewActivity("ak-render"), CancellationToken.None));
        Assert.Equal("High", renderRes.Data.QualityLevelName);

        var assetRes = Assert.IsType<OperationResult<UnityAssetCreateData>>(
            await gateway.ExecuteAsync(new OperationRequest { OperationId = CapabilityIds.UnityAssetCreate, ProjectPath = _project.ProjectPath, InputJson = """{"assetType":"RenderTexture","assetPath":"Assets/RT/Probe.renderTexture","dryRun":false}""" }, NewActivity("ak-asset"), CancellationToken.None));
        Assert.True(assetRes.Data.Created);
        Assert.Contains("Assets/RT/Probe.renderTexture", assetRes.ChangedAssets);

        var varRes = Assert.IsType<OperationResult<UnityPrefabVariantData>>(
            await gateway.ExecuteAsync(new OperationRequest { OperationId = CapabilityIds.UnityPrefabVariant, ProjectPath = _project.ProjectPath, InputJson = """{"action":"create","sourcePrefabPath":"Assets/Prefabs/Hero.prefab","variantPath":"Assets/Prefabs/HeroVar.prefab","dryRun":false}""" }, NewActivity("ak-var"), CancellationToken.None));
        Assert.True(varRes.Data.IsVariant);
        Assert.True(varRes.Data.Created);

        var burstRes = Assert.IsType<OperationResult<UnityBurstInspectData>>(
            await gateway.ExecuteAsync(new OperationRequest { OperationId = CapabilityIds.UnityBurstInspect, ProjectPath = _project.ProjectPath, InputJson = """{"action":"status"}""" }, NewActivity("ak-burst"), CancellationToken.None));
        Assert.False(burstRes.Data.BurstInstalled);

        var ecsRes = Assert.IsType<OperationResult<UnityEcsInspectData>>(
            await gateway.ExecuteAsync(new OperationRequest { OperationId = CapabilityIds.UnityEcsInspect, ProjectPath = _project.ProjectPath, InputJson = """{"action":"worlds"}""" }, NewActivity("ak-ecs"), CancellationToken.None));
        Assert.False(ecsRes.Data.EntitiesInstalled);

        var profLiveRes = Assert.IsType<OperationResult<UnityProfilerAnalyzeData>>(
            await gateway.ExecuteAsync(new OperationRequest { OperationId = CapabilityIds.UnityProfilerAnalyze, ProjectPath = _project.ProjectPath, InputJson = """{"mode":"live"}""" }, NewActivity("ak-prof"), CancellationToken.None));
        Assert.Equal("live", profLiveRes.Data.ModeUsed);
    }

    private sealed class DelegateCliRunner(
        Func<UnityCliInvocation, CancellationToken, Task<UnityCliProcessResult>> handler) : IUnityCliProcessRunner
    {
        public Task<UnityCliProcessResult> RunAsync(UnityCliInvocation invocation, CancellationToken cancellationToken) =>
            handler(invocation, cancellationToken);
    }

    private static ActivityContext NewActivity(string id) => new()
    {
        ActivityId = id,
        TraceId = id,
        Source = ActivitySources.Cli,
        Actor = new ActivityActor { Type = ActorTypes.Ai }
    };

    private sealed class StubUnityEnvService : IUnityEnvironmentService
    {
        public Task<OperationResult<UnityEditorDiscoverData>> DiscoverAsync(string projectPath, bool includeHubProjects, CancellationToken cancellationToken) =>
            Task.FromResult(new OperationResult<UnityEditorDiscoverData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityEditorDiscoverData { CurrentProjectPath = projectPath }
            });

        public Task<OperationResult<UnityEditorLaunchData>> LaunchOrAssociateAsync(string projectPath, string? preferredEditorPath, bool dryRun, CancellationToken cancellationToken) =>
            Task.FromResult(new OperationResult<UnityEditorLaunchData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityEditorLaunchData { ProjectPath = projectPath, DryRun = dryRun }
            });
    }

    private sealed class TestOpContext(
        LocalWorkspaceKernel workspace,
        FileArtifactStore artifacts,
        CatalogCapabilityInspector capabilities) : IOperationContext
    {
        public IWorkspaceKernel Workspace => workspace;
        public IEditorKernel Editor => throw new NotSupportedException();
        public IArtifactStore Artifacts => artifacts;
        public ICapabilityInspector Capabilities => capabilities;
    }

    private sealed class Stage26StubEditorKernel : IEditorKernel
    {
        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderDescriptor { Id = "akio", Kind = ProviderKinds.Editor });

        public Task<EditorStatus> GetStatusAsync(EditorStatusRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new EditorStatus { State = "ready", ProjectPath = request.ProjectPath });

        public Task<OperationHandle> SubmitAsync(EditorOperationRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new OperationHandle { JobId = "job-" + Guid.NewGuid().ToString("N")[..8], OperationId = request.OperationId });

        public Task<EditorOperationResult> GetResultAsync(OperationHandle handle, CancellationToken cancellationToken)
        {
            var outputJson = handle.OperationId switch
            {
                CapabilityIds.UnityShaderManage => JsonSerializer.Serialize(new UnityShaderManageData
                {
                    Action = "set_keyword",
                    Changed = true,
                    Verified = true,
                    Keywords = ["_DEBUG"]
                }),
                CapabilityIds.UnityBurstInspect => JsonSerializer.Serialize(new UnityBurstInspectData
                {
                    Action = "status",
                    BurstInstalled = false,
                    Message = "未安装 Burst"
                }),
                _ => "{}"
            };

            return Task.FromResult(new EditorOperationResult
            {
                Status = OperationStatus.Completed,
                OutputJson = outputJson
            });
        }

        public Task CancelAsync(OperationHandle handle, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
