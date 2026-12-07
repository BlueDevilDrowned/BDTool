using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Activity;
using BDTool.Contracts;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Contracts.Workspace;
using BDTool.Core;
using BDTool.Core.Capabilities;
using BDTool.Core.Projects;
using BDTool.Core.Unity;
using BDTool.Operations.Catalog;
using BDTool.Operations.Diagnostics;
using BDTool.Operations.Projects;
using BDTool.Operations.Unity;
using BDTool.Provider.Local;
using BDTool.Tests.Support;
using BDTool.UnityCore;

namespace BDTool.Tests;

public sealed class Stage28AuditFixesPartATests : IDisposable
{
    private readonly TemporaryProjectDirectory _project = new();

    public Stage28AuditFixesPartATests()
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
    public void A1_UnityCoreException_HasAllErrorCodesAndFactories_And_Unity7000PatternsCleaned()
    {
        Assert.True(Enum.IsDefined(typeof(UnityCoreErrorCode), UnityCoreErrorCode.Unsupported));
        Assert.True(Enum.IsDefined(typeof(UnityCoreErrorCode), UnityCoreErrorCode.AssetAlreadyExists));
        Assert.True(Enum.IsDefined(typeof(UnityCoreErrorCode), UnityCoreErrorCode.ExecutionFailed));

        var inner = new InvalidOperationException("inner");
        Assert.Equal(UnityCoreErrorCode.Unsupported, UnityCoreException.Unsupported("u").Code);
        Assert.Equal(UnityCoreErrorCode.AssetAlreadyExists, UnityCoreException.AssetAlreadyExists("a").Code);
        Assert.Equal(UnityCoreErrorCode.ExecutionFailed, UnityCoreException.ExecutionFailed("e", inner).Code);
        Assert.Same(inner, UnityCoreException.ExecutionFailed("e", inner).InnerException);
        Assert.Equal(UnityCoreErrorCode.InvalidArgument, UnityCoreException.InvalidArgument("i").Code);
        Assert.Equal(UnityCoreErrorCode.CapabilityUnsupported, UnityCoreException.CapabilityUnsupported("c").Code);

        var editorDir = Path.Combine(RepoPaths.Root, "unity", "com.bdtool.ai-core", "Editor", "Services");
        var materialSrc = File.ReadAllText(Path.Combine(editorDir, "MaterialManageService.cs"));
        Assert.DoesNotContain("currentRenderPipeline", materialSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("renderPipeline ??", materialSrc, StringComparison.Ordinal);

        var stage26Src = File.ReadAllText(Path.Combine(editorDir, "Stage26UnityServices.cs"));
        Assert.DoesNotContain("defaultRenderPipeline ??", stage26Src, StringComparison.Ordinal);

        var animatorSrc = File.ReadAllText(Path.Combine(editorDir, "AnimatorControllerService.cs"));
        Assert.DoesNotContain("FindState(layer.stateMachine, trimmedState) ??", animatorSrc, StringComparison.Ordinal);

        var timelineSrc = File.ReadAllText(Path.Combine(editorDir, "TimelineManageService.cs"));
        Assert.DoesNotContain("UnityEngine.Object)?.name", timelineSrc, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A1_ProjectBootstrap_RunsPostInstallCompileSelfCheck_SurfacesWarnings_AndSupportsRollbackBackup()
    {
        // 1. Seed a working prior version of com.bdtool.ai-core in the target project so backup exists
        var targetCoreDir = Path.Combine(_project.ProjectPath, "Packages", UnityPackageManagerService.BdtoolCorePackage);
        Directory.CreateDirectory(Path.Combine(targetCoreDir, "Editor"));
        File.WriteAllText(
            Path.Combine(targetCoreDir, "package.json"),
            """{"name":"com.bdtool.ai-core","version":"0.9.0"}""");
        File.WriteAllText(
            Path.Combine(targetCoreDir, "Editor", "WorkingMarker.cs"),
            "namespace BDTool.UnityCore { public static class WorkingMarker { public static int Ok() => 1; } }\n");
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Packages", "manifest.json"),
            """{"dependencies":{"com.bdtool.ai-core":"file:./com.bdtool.ai-core"}}""");

        // 2. Prepare a custom source packages root with a broken com.bdtool.ai-core + valid com.unity.pipeline
        var customSourceRoot = Path.Combine(_project.ProjectPath, "_source_packages");
        var brokenSrcCore = Path.Combine(customSourceRoot, UnityPackageManagerService.BdtoolCorePackage);
        Directory.CreateDirectory(Path.Combine(brokenSrcCore, "Editor"));
        File.WriteAllText(
            Path.Combine(brokenSrcCore, "package.json"),
            """{"name":"com.bdtool.ai-core","version":"1.0.1"}""");
        File.WriteAllText(
            Path.Combine(brokenSrcCore, "Editor", "BrokenCoreScript.cs"),
            "namespace BDTool.UnityCore { public static class BrokenCoreScript { public static int Bad() => MissingCoreSymbol; } }\n");

        var pipelineSrc = Path.Combine(customSourceRoot, UnityPackageManagerService.OfficialPipelinePackage);
        Directory.CreateDirectory(pipelineSrc);
        File.WriteAllText(
            Path.Combine(pipelineSrc, "package.json"),
            """{"name":"com.unity.pipeline","version":"1.0.0"}""");

        // Create BDTool.UnityCore.Editor.csproj so real offline dotnet/csc compile check compiles Packages/com.bdtool.ai-core
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "BDTool.UnityCore.Editor.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>netstandard2.1</TargetFramework>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="Packages\com.bdtool.ai-core\Editor\**\*.cs" />
              </ItemGroup>
            </Project>
            """);

        var pkgService = new UnityPackageManagerService(customSourceRoot);
        var bootstrap = new ProjectBootstrapService(
            new StubUnityEnvService(),
            pkgService,
            skillsSourceRoot: Path.Combine(_project.ProjectPath, "no-skills"),
            agentsSourceRoot: Path.Combine(_project.ProjectPath, "no-agents"),
            mcpServerAssemblyPath: string.Empty);

        // First run without rollbackBackup: surfaces compile error + warning + backup guidance
        var warnRes = await bootstrap.BootstrapAsync(new ProjectBootstrapRequest
        {
            ProjectPath = _project.ProjectPath,
            Provider = "official",
            SourceMode = "copy",
            InstallPlugins = true,
            InstallSkills = false,
            InstallAgents = false,
            SetupCodexMcp = false,
            SetupMcpJson = false,
            SetupGitignore = false,
            VerifyAfterInstall = true,
            RollbackBackup = false,
            DryRun = false
        }, CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, warnRes.Status);
        Assert.True(warnRes.Data.CompileSelfCheckExecuted);
        Assert.False(warnRes.Data.CompileSelfCheckPassed);
        Assert.False(warnRes.Data.PluginsVerified);
        Assert.Equal("failed", warnRes.Data.CompileSelfCheckStatus);
        Assert.False(warnRes.Data.RolledBack);
        Assert.NotEmpty(warnRes.Data.PackageCompileErrors);
        Assert.Contains(warnRes.Data.PackageCompileErrors, e => e.Contains("CS0103", StringComparison.Ordinal));
        Assert.Contains(warnRes.Warnings, w => w.Code == "PACKAGE_COMPILE_ERRORS_DETECTED");
        Assert.Contains("rollbackBackup=true", warnRes.Data.RollbackGuidance, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(targetCoreDir, "Editor", "BrokenCoreScript.cs")));

        // Reset target package to working 0.9.0 and run update with rollbackBackup=true -> auto-restores 0.9.0
        File.Delete(Path.Combine(targetCoreDir, "Editor", "BrokenCoreScript.cs"));
        File.WriteAllText(
            Path.Combine(targetCoreDir, "package.json"),
            """{"name":"com.bdtool.ai-core","version":"0.9.0"}""");
        File.WriteAllText(
            Path.Combine(targetCoreDir, "Editor", "WorkingMarker.cs"),
            "namespace BDTool.UnityCore { public static class WorkingMarker { public static int Ok() => 1; } }\n");

        var rollbackRes = await bootstrap.BootstrapAsync(new ProjectBootstrapRequest
        {
            ProjectPath = _project.ProjectPath,
            Provider = "official",
            SourceMode = "copy",
            InstallPlugins = true,
            InstallSkills = false,
            InstallAgents = false,
            SetupCodexMcp = false,
            SetupMcpJson = false,
            SetupGitignore = false,
            VerifyAfterInstall = true,
            RollbackBackup = true,
            DryRun = false
        }, CancellationToken.None);

        Assert.True(rollbackRes.Data.CompileSelfCheckExecuted);
        Assert.False(rollbackRes.Data.CompileSelfCheckPassed);
        Assert.True(rollbackRes.Data.RolledBack);
        Assert.Equal("failed-rolled-back", rollbackRes.Data.CompileSelfCheckStatus);
        Assert.Contains(rollbackRes.Warnings, w => w.Code == "PACKAGE_COMPILE_ERRORS_DETECTED");
        Assert.True(File.Exists(Path.Combine(targetCoreDir, "Editor", "WorkingMarker.cs")));
        Assert.False(File.Exists(Path.Combine(targetCoreDir, "Editor", "BrokenCoreScript.cs")));
    }

    [Fact]
    public async Task A1_ProjectBootstrap_DetectsStalePackageContentAndCompileFailureInDryRun_AndOverwritesCleanlyOnApply()
    {
        // Default ProjectBootstrapData must not claim CompileSelfCheckPassed=true before check runs
        var defaultData = new ProjectBootstrapData();
        Assert.False(defaultData.CompileSelfCheckPassed);
        Assert.False(defaultData.CompileSelfCheckExecuted);
        Assert.Equal("not-run", defaultData.CompileSelfCheckStatus);

        // Verify unity package manifests were bumped to 0.3.2
        using (var corePkgDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoPaths.Root, "unity", "com.bdtool.ai-core", "package.json"))))
        {
            Assert.Equal("0.3.2", corePkgDoc.RootElement.GetProperty("version").GetString());
        }

        using (var adapterPkgDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoPaths.Root, "unity", "com.bdtool.ai-adapter-akio", "package.json"))))
        {
            Assert.Equal("0.3.2", adapterPkgDoc.RootElement.GetProperty("version").GetString());
            Assert.Equal("0.3.2", adapterPkgDoc.RootElement.GetProperty("dependencies").GetProperty("com.bdtool.ai-core").GetString());
        }

        // 1. Seed stale 0.3.0 com.bdtool.ai-core on disk with the SAME manifest reference ("file:./com.bdtool.ai-core")
        var targetCoreDir = Path.Combine(_project.ProjectPath, "Packages", UnityPackageManagerService.BdtoolCorePackage);
        Directory.CreateDirectory(Path.Combine(targetCoreDir, "Editor", "Services"));
        File.WriteAllText(
            Path.Combine(targetCoreDir, "package.json"),
            """{"name":"com.bdtool.ai-core","version":"0.3.0"}""");
        File.WriteAllText(
            Path.Combine(targetCoreDir, "Editor", "StaleBrokenScript.cs"),
            "namespace BDTool.UnityCore { public static class StaleBrokenScript { public static int Bad() => MissingStaleSymbol; } }\n");
        File.WriteAllText(
            Path.Combine(targetCoreDir, "Editor", "StaleBrokenScript.cs.meta"),
            "guid: 11111111111111111111111111111111\n");
        File.WriteAllText(
            Path.Combine(targetCoreDir, "Editor", "Services", "KeepMeta.cs"),
            "namespace BDTool.UnityCore { public static class KeepMeta { public static int V() => 1; } }\n");
        File.WriteAllText(
            Path.Combine(targetCoreDir, "Editor", "Services", "KeepMeta.cs.meta"),
            "guid: 22222222222222222222222222222222\n");

        var targetPipelineDir = Path.Combine(_project.ProjectPath, "Packages", UnityPackageManagerService.OfficialPipelinePackage);
        Directory.CreateDirectory(targetPipelineDir);
        File.WriteAllText(
            Path.Combine(targetPipelineDir, "package.json"),
            """{"name":"com.unity.pipeline","version":"1.0.0"}""");

        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Packages", "manifest.json"),
            """{"dependencies":{"com.bdtool.ai-core":"file:./com.bdtool.ai-core","com.unity.pipeline":"file:./com.unity.pipeline"}}""");

        // 2. Prepare fixed 0.3.1 source root (removes StaleBrokenScript.cs, adds FixedCoreScript.cs)
        var customSourceRoot = Path.Combine(_project.ProjectPath, "_source_packages");
        var fixedSrcCore = Path.Combine(customSourceRoot, UnityPackageManagerService.BdtoolCorePackage);
        Directory.CreateDirectory(Path.Combine(fixedSrcCore, "Editor", "Services"));
        File.WriteAllText(
            Path.Combine(fixedSrcCore, "package.json"),
            """{"name":"com.bdtool.ai-core","version":"0.3.1"}""");
        File.WriteAllText(
            Path.Combine(fixedSrcCore, "Editor", "FixedCoreScript.cs"),
            "namespace BDTool.UnityCore { public static class FixedCoreScript { public static int Ok() => 42; } }\n");
        File.WriteAllText(
            Path.Combine(fixedSrcCore, "Editor", "Services", "KeepMeta.cs"),
            "namespace BDTool.UnityCore { public static class KeepMeta { public static int V() => 2; } }\n");

        var pipelineSrc = Path.Combine(customSourceRoot, UnityPackageManagerService.OfficialPipelinePackage);
        Directory.CreateDirectory(pipelineSrc);
        File.WriteAllText(
            Path.Combine(pipelineSrc, "package.json"),
            """{"name":"com.unity.pipeline","version":"1.0.0"}""");

        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "BDTool.UnityCore.Editor.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>netstandard2.1</TargetFramework>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="Packages\com.bdtool.ai-core\Editor\**\*.cs" />
              </ItemGroup>
            </Project>
            """);

        var pkgService = new UnityPackageManagerService(customSourceRoot);
        var bootstrap = new ProjectBootstrapService(
            new StubUnityEnvService(),
            pkgService,
            skillsSourceRoot: Path.Combine(_project.ProjectPath, "no-skills"),
            agentsSourceRoot: Path.Combine(_project.ProjectPath, "no-agents"),
            mcpServerAssemblyPath: string.Empty);

        // 3. dryRun=true detects content out-of-sync AND runs non-mutating compile self-check on stale package
        var dryRes = await bootstrap.BootstrapAsync(new ProjectBootstrapRequest
        {
            ProjectPath = _project.ProjectPath,
            Provider = "official",
            SourceMode = "copy",
            InstallPlugins = true,
            InstallSkills = false,
            InstallAgents = false,
            SetupCodexMcp = false,
            SetupMcpJson = false,
            SetupGitignore = false,
            VerifyAfterInstall = true,
            RollbackBackup = true,
            DryRun = true
        }, CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, dryRes.Status);
        Assert.True(dryRes.Data.PluginsChanged);
        var dryCoreItem = Assert.Single(
            dryRes.Data.PluginItems,
            i => i.PackageName == UnityPackageManagerService.BdtoolCorePackage);
        Assert.Equal("planned", dryCoreItem.Status);
        Assert.True(dryCoreItem.Changed);
        Assert.True(dryRes.Data.CompileSelfCheckExecuted);
        Assert.False(dryRes.Data.CompileSelfCheckPassed);
        Assert.Equal("failed", dryRes.Data.CompileSelfCheckStatus);
        Assert.False(dryRes.Data.RolledBack);
        Assert.Contains(dryRes.Data.PackageCompileErrors, e => e.Contains("CS0103", StringComparison.Ordinal));
        Assert.Contains("project.bootstrap(dryRun=false)", dryRes.Data.CompileSelfCheckMessage, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(targetCoreDir, "Editor", "StaleBrokenScript.cs")));
        Assert.False(File.Exists(Path.Combine(targetCoreDir, "Editor", "FixedCoreScript.cs")));

        // 4. dryRun=false overwrites stale package, prunes removed files/orphan metas, preserves kept .meta, and passes compile check
        var applyRes = await bootstrap.BootstrapAsync(new ProjectBootstrapRequest
        {
            ProjectPath = _project.ProjectPath,
            Provider = "official",
            SourceMode = "copy",
            InstallPlugins = true,
            InstallSkills = false,
            InstallAgents = false,
            SetupCodexMcp = false,
            SetupMcpJson = false,
            SetupGitignore = false,
            VerifyAfterInstall = true,
            RollbackBackup = false,
            DryRun = false
        }, CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, applyRes.Status);
        Assert.True(applyRes.Data.PluginsChanged);
        Assert.True(applyRes.Data.PluginsVerified);
        var applyCoreItem = Assert.Single(
            applyRes.Data.PluginItems,
            i => i.PackageName == UnityPackageManagerService.BdtoolCorePackage);
        Assert.Equal("installed", applyCoreItem.Status);
        Assert.True(applyCoreItem.Changed);
        Assert.True(applyRes.Data.CompileSelfCheckExecuted);
        Assert.True(applyRes.Data.CompileSelfCheckPassed);
        Assert.Equal("passed", applyRes.Data.CompileSelfCheckStatus);
        Assert.Empty(applyRes.Data.PackageCompileErrors);
        Assert.True(File.Exists(Path.Combine(targetCoreDir, "Editor", "FixedCoreScript.cs")));
        Assert.False(File.Exists(Path.Combine(targetCoreDir, "Editor", "StaleBrokenScript.cs")));
        Assert.False(File.Exists(Path.Combine(targetCoreDir, "Editor", "StaleBrokenScript.cs.meta")));
        Assert.True(File.Exists(Path.Combine(targetCoreDir, "Editor", "Services", "KeepMeta.cs.meta")));
        Assert.Contains("0.3.1", File.ReadAllText(Path.Combine(targetCoreDir, "package.json")), StringComparison.Ordinal);

        // 5. Subsequent dryRun=true reports up-to-date and CompileSelfCheckPassed=true
        var dryAfterRes = await bootstrap.BootstrapAsync(new ProjectBootstrapRequest
        {
            ProjectPath = _project.ProjectPath,
            Provider = "official",
            SourceMode = "copy",
            InstallPlugins = true,
            InstallSkills = false,
            InstallAgents = false,
            SetupCodexMcp = false,
            SetupMcpJson = false,
            SetupGitignore = false,
            VerifyAfterInstall = true,
            RollbackBackup = false,
            DryRun = true
        }, CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, dryAfterRes.Status);
        Assert.False(dryAfterRes.Data.PluginsChanged);
        var afterCoreItem = Assert.Single(
            dryAfterRes.Data.PluginItems,
            i => i.PackageName == UnityPackageManagerService.BdtoolCorePackage);
        Assert.Equal("up-to-date", afterCoreItem.Status);
        Assert.False(afterCoreItem.Changed);
        Assert.True(dryAfterRes.Data.CompileSelfCheckExecuted);
        Assert.True(dryAfterRes.Data.CompileSelfCheckPassed);
        Assert.Equal("passed", dryAfterRes.Data.CompileSelfCheckStatus);
    }

    [Fact]
    public async Task A2_CompileDiagnoseAuto_AlignsLiveConsole_FallsBackToDotnetWhenLogEmpty_AndGroupsByScope()
    {
        // Setup Editor.log with 0 errors (stale clean refresh) while live Editor reports compilationFailed=true
        var logPath = Path.Combine(_project.ProjectPath, "SyntheticEditor.log");
        File.WriteAllText(
            logPath,
            "Initialize engine version: 7000.0.0a8\nRefresh: detecting if any assets need to be imported or removed ...\n");

        // Broken script in Assets/ AND broken script in Packages/com.bdtool.ai-core/
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Assets", "Scripts", "BrokenAsset.cs"),
            "public class BrokenAsset { public void F() { UnknownAssetSymbol(); } }\n");

        var pkgEditorDir = Path.Combine(_project.ProjectPath, "Packages", "com.bdtool.ai-core", "Editor");
        Directory.CreateDirectory(pkgEditorDir);
        File.WriteAllText(
            Path.Combine(pkgEditorDir, "BrokenPkg.cs"),
            "public class BrokenPkg { public void P() { UnknownPackageSymbol(); } }\n");

        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Assembly-CSharp.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>netstandard2.1</TargetFramework>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="Assets\Scripts\BrokenAsset.cs" />
              </ItemGroup>
            </Project>
            """);

        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "BDTool.UnityCore.Editor.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>netstandard2.1</TargetFramework>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="Packages\com.bdtool.ai-core\Editor\BrokenPkg.cs" />
              </ItemGroup>
            </Project>
            """);

        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "TestProj.sln"),
            """
            Microsoft Visual Studio Solution File, Format Version 12.00
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Assembly-CSharp", "Assembly-CSharp.csproj", "{11111111-1111-1111-1111-111111111111}"
            EndProject
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "BDTool.UnityCore.Editor", "BDTool.UnityCore.Editor.csproj", "{22222222-2222-2222-2222-222222222222}"
            EndProject
            Global
            	GlobalSection(SolutionConfigurationPlatforms) = preSolution
            		Debug|Any CPU = Debug|Any CPU
            	EndGlobalSection
            	GlobalSection(ProjectConfigurationPlatforms) = postSolution
            		{11111111-1111-1111-1111-111111111111}.Debug|Any CPU.ActiveCfg = Debug|Any CPU
            		{11111111-1111-1111-1111-111111111111}.Debug|Any CPU.Build.0 = Debug|Any CPU
            		{22222222-2222-2222-2222-222222222222}.Debug|Any CPU.ActiveCfg = Debug|Any CPU
            		{22222222-2222-2222-2222-222222222222}.Debug|Any CPU.Build.0 = Debug|Any CPU
            	EndGlobalSection
            EndGlobal
            """);

        var diagService = new UnityOfflineCompileDiagnosticService();
        var handler = new UnityCompileDiagnoseHandler(diagService);

        // 1. compilationFailed=true with 0 matches in Editor.log -> auto falls back to dotnet & groups Assets vs Packages
        var editorWithFailure = new ConsoleStubEditorKernel(_project.ProjectPath, new ProjectConsoleStatusData
        {
            Errors = 2,
            Warnings = 0,
            Logs = 1,
            CompilationFailed = true,
            Compiling = false
        });
        var opCtxFailed = new TestOpContext(
            new LocalWorkspaceKernel(_project.ProjectPath),
            new FileArtifactStore(_project.ProjectPath),
            new StubCapabilities(),
            editorWithFailure);

        var failedRes = Assert.IsType<OperationResult<UnityCompileDiagnoseData>>(
            await handler.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = UnityCompileDiagnoseHandler.StableOperationId,
                    ProjectPath = _project.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new { mode = "auto", editorLogPath = logPath, maxDiagnostics = 50 })
                },
                opCtxFailed,
                CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, failedRes.Status);
        Assert.True(failedRes.Data.HasErrors);
        Assert.Equal(true, failedRes.Data.EditorCompilationFailed);
        Assert.StartsWith("dotnet", failedRes.Data.ModeUsed, StringComparison.Ordinal);
        Assert.True(failedRes.Data.AssetsErrorCount >= 1);
        Assert.True(failedRes.Data.PackagesErrorCount >= 1);
        Assert.Contains(failedRes.Data.Diagnostics, d => d.Category == "Assets" && d.Code == "CS0103");
        Assert.Contains(failedRes.Data.Diagnostics, d => d.Category == "Packages" && d.Code == "CS0103");
        Assert.Equal(failedRes.Data.AssetsErrorCount, failedRes.Data.ErrorCountsByScope["Assets"]);
        Assert.Equal(failedRes.Data.PackagesErrorCount, failedRes.Data.ErrorCountsByScope["Packages"]);

        // 2. compilationFailed=false -> aligns with live console-status and does not report stale log errors
        File.WriteAllText(
            logPath,
            "Initialize engine version: 7000.0.0a8\nAssets/Scripts/OldError.cs(1,1): error CS0103: stale\n");
        var editorClean = new ConsoleStubEditorKernel(_project.ProjectPath, new ProjectConsoleStatusData
        {
            Errors = 0,
            Warnings = 0,
            Logs = 1,
            CompilationFailed = false,
            Compiling = false
        });
        var opCtxClean = new TestOpContext(
            new LocalWorkspaceKernel(_project.ProjectPath),
            new FileArtifactStore(_project.ProjectPath),
            new StubCapabilities(),
            editorClean);

        var cleanRes = Assert.IsType<OperationResult<UnityCompileDiagnoseData>>(
            await handler.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = UnityCompileDiagnoseHandler.StableOperationId,
                    ProjectPath = _project.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new { mode = "auto", editorLogPath = logPath })
                },
                opCtxClean,
                CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, cleanRes.Status);
        Assert.Equal("console", cleanRes.Data.ModeUsed);
        Assert.False(cleanRes.Data.HasErrors);
        Assert.Equal(false, cleanRes.Data.EditorCompilationFailed);
        Assert.Equal(0, cleanRes.Data.ErrorCount);
    }

    [Fact]
    public async Task A2_DoctorAndProjectContext_MarkEditorDegradedWhenCompilationFailed()
    {
        var editor = new ConsoleStubEditorKernel(_project.ProjectPath, new ProjectConsoleStatusData
        {
            Errors = 3,
            Warnings = 1,
            Logs = 2,
            CompilationFailed = true,
            Compiling = false
        });
        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);
        var providers = new[]
        {
            await workspace.DescribeAsync(CancellationToken.None),
            await editor.DescribeAsync(CancellationToken.None)
        };

        // 1. system.doctor marks unity.connection Warn, Integration=degraded, State=degraded
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var doctorProbe = new FixedDoctorProbe(_project.ProjectPath);
        var doctor = new DoctorHandler(doctorProbe, catalog, BDToolIdentity.Version, _project.ProjectPath, providers, editor);
        var doctorRes = Assert.IsType<OperationResult<DoctorReport>>(
            await doctor.ExecuteAsync(
                new OperationRequest { OperationId = DoctorHandler.StableOperationId, ProjectPath = _project.ProjectPath },
                new TestOpContext(workspace, new FileArtifactStore(_project.ProjectPath), new StubCapabilities(), editor),
                CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, doctorRes.Status);
        Assert.Equal(DoctorStates.Degraded, doctorRes.Data.State);
        Assert.Equal("degraded", doctorRes.Data.Unity.Integration);
        Assert.Contains("旧域内存运行中，代码未重新加载", doctorRes.Data.Unity.Detail, StringComparison.Ordinal);
        Assert.Contains("compilationFailed=true", doctorRes.Data.Unity.Detail, StringComparison.Ordinal);
        var unityCheck = Assert.Single(doctorRes.Data.Checks, c => c.Id == "unity.connection");
        Assert.Equal(DoctorCheckStatuses.Warn, unityCheck.Status);
        Assert.Equal("unity.compile.diagnose", doctorRes.Next?.Command);

        // 2. project.context marks Editor.Status=degraded with clear message
        var ctxHandler = new ProjectContextHandler();
        var ctxRes = Assert.IsType<OperationResult<ProjectContextData>>(
            await ctxHandler.ExecuteAsync(
                new OperationRequest { OperationId = ProjectContextHandler.StableOperationId, ProjectPath = _project.ProjectPath },
                new TestOpContext(workspace, new FileArtifactStore(_project.ProjectPath), new StubCapabilities(), editor),
                CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, ctxRes.Status);
        Assert.Equal("degraded", ctxRes.Data.Editor.Status);
        Assert.Contains("旧域内存运行中，代码未重新加载", ctxRes.Data.Editor.Message, StringComparison.Ordinal);
        Assert.Contains("compilationFailed=true", ctxRes.Data.Editor.Message, StringComparison.Ordinal);
    }

    private sealed class StubUnityEnvService : IUnityEnvironmentService
    {
        public Task<OperationResult<UnityEditorDiscoverData>> DiscoverAsync(string projectPath, bool includeHubProjects, CancellationToken cancellationToken) =>
            Task.FromResult(new OperationResult<UnityEditorDiscoverData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityEditorDiscoverData { CurrentProjectPath = projectPath }
            });

        public Task<OperationResult<UnityEditorLaunchData>> LaunchOrAssociateAsync(string projectPath, string preferredEditorPath, bool dryRun, CancellationToken cancellationToken) =>
            Task.FromResult(new OperationResult<UnityEditorLaunchData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityEditorLaunchData { ProjectPath = projectPath, DryRun = dryRun }
            });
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

    private sealed class ConsoleStubEditorKernel(string projectPath, ProjectConsoleStatusData consoleStatus) : IEditorKernel
    {
        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderDescriptor
            {
                Id = "stub-editor",
                DisplayName = "Stub Editor",
                Kind = ProviderKinds.Editor,
                ContractVersion = BDToolContract.Version,
                ImplementationVersion = "1.0.0",
                Capabilities = new Dictionary<string, bool>(StringComparer.Ordinal)
                {
                    [CapabilityIds.EditorStatus] = true,
                    [CapabilityIds.EditorConsoleStatus] = true,
                    [CapabilityIds.EditorConsoleGet] = true
                }
            });

        public Task<EditorStatus> GetStatusAsync(EditorStatusRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new EditorStatus
            {
                State = "ready",
                ProjectPath = projectPath,
                UnityVersion = "7000.0.0a8",
                ProcessId = 4242,
                Message = "Connected to old AppDomain"
            });

        public Task<OperationHandle> SubmitAsync(EditorOperationRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new OperationHandle { JobId = "job-" + request.OperationId, OperationId = request.OperationId });

        public Task<EditorOperationResult> GetResultAsync(OperationHandle handle, CancellationToken cancellationToken)
        {
            var outputJson = handle.OperationId switch
            {
                ProjectConsoleStatusHandler.StableOperationId => JsonSerializer.Serialize(consoleStatus),
                ProjectConsoleGetHandler.StableOperationId => JsonSerializer.Serialize(new ProjectConsoleLogData
                {
                    Counts = consoleStatus,
                    CompilationFailed = consoleStatus.CompilationFailed,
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
