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
using BDTool.Contracts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Core;
using BDTool.Core.Capabilities;
using BDTool.Core.Projects;
using BDTool.Core.Skills;
using BDTool.Core.Unity;
using BDTool.Mcp;
using BDTool.Operations.Catalog;
using BDTool.Operations.Diagnostics;
using BDTool.Operations.Handlers;
using BDTool.Operations.Projects;
using BDTool.Provider.Local;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class Stage17DriftAndWorkflowGuidanceTests : IDisposable
{
    private readonly TemporaryProjectDirectory _project = new();
    private readonly string _fakeMcpDll;

    public Stage17DriftAndWorkflowGuidanceTests()
    {
        _fakeMcpDll = Path.Combine(_project.ProjectPath, ".bdtool-test-mcp", "bdtool-mcp.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(_fakeMcpDll)!);
        File.WriteAllText(_fakeMcpDll, "stub-mcp");
    }

    public void Dispose() => _project.Dispose();

    [Fact]
    public async Task Doctor_DetectsIntegrationDrift_AndHealsAfterBootstrap()
    {
        var skillsRoot = Path.Combine(RepoPaths.Root, "skills");
        var agentsRoot = Path.Combine(RepoPaths.Root, "agents");
        var probe = new FileSystemDoctorEnvironmentProbe(skillsRoot, agentsRoot, _fakeMcpDll);
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);
        var providers = new List<ProviderDescriptor> { await workspace.DescribeAsync(CancellationToken.None) };
        var doctor = new DoctorHandler(probe, catalog, BDToolIdentity.Version, _project.ProjectPath, providers);
        var ctx = new TestCtx(workspace, new FileArtifactStore(_project.ProjectPath), new CatalogCapabilityInspector(catalog, new OperationHandlerRegistry(), providers));

        // 1. 全空未接入目录：integration.drift 为 skipped，不破坏既有 ready 语义。
        var initialRes = Assert.IsType<OperationResult<DoctorReport>>(
            await doctor.ExecuteAsync(new OperationRequest { OperationId = "system.doctor", ProjectPath = _project.ProjectPath }, ctx, CancellationToken.None));
        Assert.Equal(DoctorStates.Ready, initialRes.Data.State);
        Assert.Equal(DoctorCheckStatuses.Skipped, Assert.Single(initialRes.Data.Checks, c => c.Id == "integration.drift").Status);

        // 2. 通过 ProjectBootstrapService 一键接入后，integration.drift 通过且 State=ready。
        var bootstrap = new ProjectBootstrapService(
            new StubUnityEnvService(),
            new StubUnityPkgService(),
            skillsRoot,
            agentsRoot,
            _fakeMcpDll);
        var bootRes = await bootstrap.BootstrapAsync(new ProjectBootstrapRequest
        {
            ProjectPath = _project.ProjectPath,
            InstallPlugins = false,
            InstallSkills = true,
            InstallAgents = true,
            SetupCodexMcp = true,
            SetupMcpJson = true,
            DryRun = false
        }, CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, bootRes.Status);

        var alignedRes = Assert.IsType<OperationResult<DoctorReport>>(
            await doctor.ExecuteAsync(new OperationRequest { OperationId = "system.doctor", ProjectPath = _project.ProjectPath }, ctx, CancellationToken.None));
        Assert.Equal(DoctorStates.Ready, alignedRes.Data.State);
        Assert.Equal(DoctorCheckStatuses.Pass, Assert.Single(alignedRes.Data.Checks, c => c.Id == "integration.drift").Status);
        Assert.Null(alignedRes.Next);

        // 3. 制造漂移：删除 .codex/config.toml 并篡改 Skill 校验和标记 -> non-blocking Warn + Next 建议 bootstrap。
        File.Delete(Path.Combine(_project.ProjectPath, ".codex", "config.toml"));
        var markerPath = Path.Combine(_project.ProjectPath, ".agents", "skills", "bdtool-overview", ".bdtool-managed");
        await File.WriteAllTextAsync(markerPath, "bdtool-managed-skill\nversion=1\nname=bdtool-overview\nchecksum=" + new string('0', 64) + "\n");

        var driftedRes = Assert.IsType<OperationResult<DoctorReport>>(
            await doctor.ExecuteAsync(new OperationRequest { OperationId = "system.doctor", ProjectPath = _project.ProjectPath }, ctx, CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, driftedRes.Status);
        Assert.Equal(DoctorStates.Degraded, driftedRes.Data.State);
        var driftCheck = Assert.Single(driftedRes.Data.Checks, c => c.Id == "integration.drift");
        Assert.Equal(DoctorCheckStatuses.Warn, driftCheck.Status);
        Assert.Contains("config.toml", driftCheck.Detail);
        Assert.Contains("bdtool-overview", driftCheck.Detail);
        Assert.NotNull(driftedRes.Next);
        Assert.Contains("project.bootstrap", driftedRes.Next!.Command);

        // 4. 再次运行 bootstrap 修复漂移，Doctor 恢复 Pass。
        var healRes = await bootstrap.BootstrapAsync(new ProjectBootstrapRequest
        {
            ProjectPath = _project.ProjectPath,
            InstallPlugins = false,
            InstallSkills = true,
            InstallAgents = true,
            SetupCodexMcp = true,
            SetupMcpJson = true,
            DryRun = false
        }, CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, healRes.Status);

        var healedDoctor = Assert.IsType<OperationResult<DoctorReport>>(
            await doctor.ExecuteAsync(new OperationRequest { OperationId = "system.doctor", ProjectPath = _project.ProjectPath }, ctx, CancellationToken.None));
        Assert.Equal(DoctorStates.Ready, healedDoctor.Data.State);
        Assert.Equal(DoctorCheckStatuses.Pass, Assert.Single(healedDoctor.Data.Checks, c => c.Id == "integration.drift").Status);
    }

    [Fact]
    public async Task ProjectContext_And_Skills_ExposeFourStageWorkflowGuidance()
    {
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);
        var providers = new List<ProviderDescriptor> { await workspace.DescribeAsync(CancellationToken.None) };
        var handlers = new OperationHandlerRegistry();
        handlers.Register(new ProjectContextHandler());
        var artifacts = new FileArtifactStore(_project.ProjectPath);
        var capabilities = new CatalogCapabilityInspector(catalog, handlers, providers);
        var gateway = new ApplicationGateway(
            catalog,
            handlers,
            capabilities,
            new OperationContextFactory(workspace, artifacts, capabilities),
            new FileActivityStore(_project.ProjectPath),
            _project.ProjectPath,
            BDToolIdentity.Version,
            providers,
            artifacts);

        var res = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = "project.context",
            ProjectPath = _project.ProjectPath,
            InputJson = "{}"
        }, new BDTool.Contracts.Gateway.ActivityContext
        {
            ActivityId = Guid.NewGuid().ToString("N"),
            TraceId = Guid.NewGuid().ToString("N"),
            Source = BDTool.Contracts.Activity.ActivitySources.Mcp,
            Actor = new BDTool.Contracts.Activity.ActivityActor { Type = BDTool.Contracts.Activity.ActorTypes.Ai, AgentId = "stage17-test" }
        }, CancellationToken.None);

        var ctxData = Assert.IsType<OperationResult<ProjectContextData>>(res).Data;
        Assert.NotNull(ctxData.WorkflowGuidance);
        Assert.Equal("bdtool-workflow-v1", ctxData.WorkflowGuidance!.StandardVersion);
        Assert.Equal(4, ctxData.WorkflowGuidance.Phases.Count);
        Assert.Equal(["explore-align", "local-implement", "compile-verify", "review-deliver"], ctxData.WorkflowGuidance.Phases.Select(p => p.Id).ToArray());
        Assert.Contains("workspace.patch", ctxData.WorkflowGuidance.Phases[1].RecommendedOperations);
        Assert.Contains("git.diff", ctxData.WorkflowGuidance.Phases[3].RecommendedOperations);

        // 验证安装后的 Skills 包含 4 阶段标准协作指引。
        var installed = new SkillInstaller(Path.Combine(RepoPaths.Root, "skills")).Install(_project.ProjectPath);
        Assert.Equal(2, installed.Skills.Count);
        var overviewMd = await File.ReadAllTextAsync(Path.Combine(_project.ProjectPath, ".agents", "skills", "bdtool-overview", "SKILL.md"));
        var unityWorkMd = await File.ReadAllTextAsync(Path.Combine(_project.ProjectPath, ".agents", "skills", "bdtool-unity-work", "SKILL.md"));
        Assert.Contains("workspace.patch", overviewMd);
        Assert.Contains("git.diff", overviewMd);
        Assert.Contains("4 阶段标准协作节奏", unityWorkMd);
    }

    private sealed class TestCtx(
        BDTool.Contracts.Workspace.IWorkspaceKernel workspace,
        BDTool.Contracts.Artifacts.IArtifactStore artifacts,
        ICapabilityInspector capabilities) : IOperationContext
    {
        public BDTool.Contracts.Workspace.IWorkspaceKernel Workspace { get; } = workspace;
        public BDTool.Contracts.Editor.IEditorKernel Editor => throw new NotSupportedException();
        public BDTool.Contracts.Artifacts.IArtifactStore Artifacts { get; } = artifacts;
        public ICapabilityInspector Capabilities { get; } = capabilities;
    }

    private sealed class StubUnityEnvService : IUnityEnvironmentService
    {
        public Task<OperationResult<UnityEditorDiscoverData>> DiscoverAsync(string currentProjectPath, bool includeHubProjects = true, CancellationToken cancellationToken = default) =>
            Task.FromResult(new OperationResult<UnityEditorDiscoverData> { Status = OperationStatus.Completed, Data = new UnityEditorDiscoverData() });

        public Task<OperationResult<UnityEditorLaunchData>> LaunchOrAssociateAsync(string projectPath, string preferredEditorPath = "", bool dryRun = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class StubUnityPkgService : IUnityPackageManagerService
    {
        public Task<OperationResult<UnityPackageListData>> ListAsync(string projectPath, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<OperationResult<UnityPackageChangeData>> InstallAsync(UnityPackageInstallRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<OperationResult<UnityPackageChangeData>> RemoveAsync(UnityPackageRemoveRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<OperationResult<UnityPluginSetupData>> SetupPluginsAsync(UnityPluginSetupRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
