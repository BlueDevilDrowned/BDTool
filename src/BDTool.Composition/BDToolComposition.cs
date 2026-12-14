using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using BDTool.Application;
using BDTool.Application.Diagnostics;
using BDTool.Application.Offline;
using BDTool.Activity;
using BDTool.Composition.PrefabReview;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Agents;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Jobs;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Skills;
using BDTool.Contracts.Settings;
using BDTool.Contracts.Traces;
using BDTool.Contracts.Unity;
using BDTool.Contracts.Workbench;
using BDTool.Core.Agents;
using BDTool.Core.Capabilities;
using BDTool.Core.Codex;
using BDTool.Core.Projects;
using BDTool.Core.Skills;
using BDTool.Core.Settings;
using BDTool.Core.Unity;
using BDTool.Core.Workbench;
using BDTool.Core.Workspace;
using BDTool.Operations.Catalog;
using BDTool.Operations.Capabilities;
using BDTool.Operations.Diagnostics;
using BDTool.Operations.Handlers;
using BDTool.Operations.Jobs;
using BDTool.Operations.Operations;
using BDTool.Operations.Projects;
using BDTool.Operations.Traces;
using BDTool.Operations.Unity;
using BDTool.Operations.Workspace;
using BDTool.Orchestration;
using BDTool.Orchestration.Workbench;
using BDTool.Provider.Local;
using BDTool.Provider.Akio;
using BDTool.Provider.Official;

namespace BDTool.Composition;

/// <summary>
/// 唯一组合根。使用显式工厂而不是 DI 容器：依赖顺序和空实现都在这里可见，
/// CLI 不得自行构造目录、注册表或网关。
/// </summary>
public static class BDToolComposition
{
    /// <summary>输出目录下的默认目录文件相对路径。</summary>
    public const string DefaultCatalogRelativePath = "catalog/operations.json";

    /// <summary>发布包内 Skill 根目录相对路径，随 CLI 输出复制。</summary>
    private const string SkillsRelativePath = "skills";

    /// <summary>发布包内固定 Agent Profile 根目录相对路径。</summary>
    private const string AgentsRelativePath = "agents";

    /// <summary>
    /// 装配运行时：目录 + Workspace/可选 Editor Provider + Handler + 文件存储 + 网关。
    /// 基础设施只在这里创建，CLI 通过运行时访问器查询 Activity。
    /// </summary>
    public static BDToolRuntime Create(BDToolCompositionOptions? options = null) =>
        CreateCore(options ?? new BDToolCompositionOptions(), captureMcpActivity: false, out _);

    /// <summary>为单个 MCP 宿主装配绑定项目的捕获器；普通运行时不装配该端口。</summary>
    public static BDToolRuntime CreateForMcp(BDToolCompositionOptions options, out McpActivityCapture capture)
    {
        ArgumentNullException.ThrowIfNull(options);
        var runtime = CreateCore(options, captureMcpActivity: true, out var mcpCapture);
        capture = mcpCapture!; // 仅此入口启用捕获器，且与网关共用同一个项目存储实例。
        return runtime;
    }

    /// <summary>
    /// 装配 Stage 10 WebView2 工作台 Loopback 网关：
    /// 共享单一 ModelProfileStore，并按工作区路径与 Provider 缓存并解析各工作区的 BDToolRuntime 端口。
    /// </summary>
    public static WorkbenchLoopbackGateway CreateWorkbenchGateway(
        WorkbenchGatewayOptions? options = null,
        BDToolCompositionOptions? baseOptions = null)
    {
        var baseOpts = baseOptions ?? new BDToolCompositionOptions();
        var initialPath = string.IsNullOrWhiteSpace(options?.InitialProjectPath)
            ? (string.IsNullOrWhiteSpace(baseOpts.ProjectPath) ? Directory.GetCurrentDirectory() : Path.GetFullPath(baseOpts.ProjectPath))
            : Path.GetFullPath(options!.InitialProjectPath!);
        var initialProvider = string.IsNullOrWhiteSpace(options?.InitialProviderId)
            ? (string.IsNullOrWhiteSpace(baseOpts.EditorProvider) ? "akio" : baseOpts.EditorProvider.Trim().ToLowerInvariant())
            : options!.InitialProviderId.Trim().ToLowerInvariant();

        var cache = new ConcurrentDictionary<string, BDToolRuntime>(StringComparer.OrdinalIgnoreCase);

        BDToolRuntime GetOrCreateRuntime(string projectPath, string? providerId)
        {
            var normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath));
            var normalizedProvider = string.IsNullOrWhiteSpace(providerId) ? initialProvider : providerId.Trim().ToLowerInvariant();
            var key = $"{normalizedProvider}|{normalizedPath}";
            return cache.GetOrAdd(key, _ => Create(new BDToolCompositionOptions
            {
                ProjectPath = normalizedPath,
                CatalogPath = baseOpts.CatalogPath,
                AppVersion = baseOpts.AppVersion,
                EditorProvider = normalizedProvider,
                UnityCliPath = baseOpts.UnityCliPath,
                UnityEditorPath = baseOpts.UnityEditorPath,
                McpServerAssemblyPath = baseOpts.McpServerAssemblyPath,
                EditorTimeoutMilliseconds = baseOpts.EditorTimeoutMilliseconds,
                DataRoot = options?.DataRoot ?? baseOpts.DataRoot
            }));
        }

        var rootRuntime = GetOrCreateRuntime(initialPath, initialProvider);
        var modelProfiles = rootRuntime.ModelProfiles ?? new FileModelProfileStore();
        var rootWorkbench = rootRuntime.AgentWorkbench!;

        return new WorkbenchLoopbackGateway(
            modelProfiles,
            rootWorkbench,
            (projectPath, providerId) =>
            {
                var rt = GetOrCreateRuntime(projectPath, providerId);
                return new WorkbenchWorkspaceServices
                {
                    ProjectPath = rt.ProjectPath,
                    ActiveProviderId = string.IsNullOrWhiteSpace(providerId) ? initialProvider : providerId.Trim().ToLowerInvariant(),
                    Gateway = rt.Gateway,
                    Catalog = rt.Catalog,
                    CapabilityRegistry = rt.CapabilityRegistry,
                    Capabilities = rt.Capabilities,
                    ActivityQuery = rt.ActivityQuery,
                    ArtifactCatalog = rt.ArtifactCatalog,
                    CodexStatus = rt.CodexStatus,
                    CodexMcpRegistration = rt.CodexMcpRegistration,
                    Settings = rt.Settings,
                    Formation = rt.Formation,
                    UnityEnvironment = rt.UnityEnvironment,
                    UnityPackages = rt.UnityPackages,
                    UnityProjectSettings = rt.UnityProjectSettings,
                    BootstrapService = rt.BootstrapService,
                    AgentWorkbench = rt.AgentWorkbench
                };
            },
            options);
    }

    /// <summary>共享组合流程，只按宿主类型替换网关的 Activity 写入端口。</summary>
    private static BDToolRuntime CreateCore(
        BDToolCompositionOptions options,
        bool captureMcpActivity,
        out McpActivityCapture? capture)
    {
        var projectPath = string.IsNullOrWhiteSpace(options.ProjectPath)
            ? Directory.GetCurrentDirectory()
            : Path.GetFullPath(options.ProjectPath);
        var catalogPath = ResolveCatalogPath(options.CatalogPath);

        var baseCatalog = OperationCatalogLoader.Load(catalogPath);
        // 宿主未完整配置时直接使用原目录；成功绑定时只给本次运行时追加专用命令。
        var prefabReview = PrefabReviewHostBinding.TryCreate(options, projectPath, baseCatalog);
        var catalog = prefabReview?.Catalog ?? baseCatalog;

        // 项目级存储负责原子写入与查询，网关只接触端口。
        var activityStore = new FileActivityStore(projectPath);
        capture = captureMcpActivity ? new McpActivityCapture(activityStore) : null;
        IActivitySink activitySink = capture is null ? activityStore : capture;
        var artifactStore = new FileArtifactStore(projectPath);
        var jobStore = new FileJobStore(projectPath);
        var traceStore = new FileTraceStore(projectPath);
        var settingsStore = new FileProjectSettingsStore(projectPath);
        var unityEnvironment = new UnityEnvironmentService();
        var unityPackages = new UnityPackageManagerService();
        var localProjectSettings = new LocalUnityProjectSettingsService();
        var resolvedSkillsRoot = ResolveBundledDirectory(SkillsRelativePath);
        var resolvedAgentsRoot = ResolveBundledDirectory(AgentsRelativePath);
        var resolvedMcpAssembly = ResolveMcpServerAssemblyPath(options.McpServerAssemblyPath) ?? string.Empty;
        var bootstrapService = new ProjectBootstrapService(
            unityEnvironment,
            unityPackages,
            resolvedSkillsRoot,
            resolvedAgentsRoot,
            resolvedMcpAssembly);

        // 唯一允许直接依赖 Provider.Local 的位置。Provider 绑定项目根，
        // 描述快照注入 Application/Doctor/能力检查，业务层不按品牌分支。
        var workspace = new LocalWorkspaceKernel(projectPath);
        var workspaceProvider = workspace.DescribeAsync(CancellationToken.None)
            .GetAwaiter()
            .GetResult();

        var editorProvider = string.IsNullOrWhiteSpace(options.EditorProvider)
            ? "akio"
            : options.EditorProvider.Trim().ToLowerInvariant();
        var editor = TryCreateInitialEditor(editorProvider, projectPath, options);
        var initialEditorDescriptor = editor is null
            ? null
            : editor.DescribeAsync(CancellationToken.None).GetAwaiter().GetResult();
        if (initialEditorDescriptor is not null && !string.IsNullOrWhiteSpace(projectPath) && Directory.Exists(projectPath))
        {
            initialEditorDescriptor = CalibrateDescriptorFromLocalPackages(initialEditorDescriptor, projectPath);
        }
        var editorSlot = new RuntimeEditorProviderSlot(
            workspaceProvider,
            options,
            projectPath,
            unityEnvironment,
            editor,
            initialEditorDescriptor);

        // 能力注册表只读取公开 Provider 描述与项目已核验能力快照；它不触发 Provider 调用，也不把底层工具数量当作 available。
        var capabilityRegistry = new DynamicCapabilityRegistry(() => editorSlot.CurrentProviders, projectPath);

        // 一致性校验保证目录不会谎报可用，也不会遗漏已注册 Handler。
        var handlers = new OperationHandlerRegistry();
        handlers.Register(new DoctorHandler(
            new FileSystemDoctorEnvironmentProbe(resolvedSkillsRoot, resolvedAgentsRoot, resolvedMcpAssembly, unityPackages),
            catalog,
            options.AppVersion,
            projectPath,
            editorSlot.CurrentProviders,
            editor,
            editorSlot));
        handlers.Register(new OperationsListHandler(catalog));
        handlers.Register(new OperationsDescribeHandler(catalog));
        handlers.Register(new OperationsFindHandler(catalog));
        var deferredSubExecutor = new DeferredGatewayExecutor();
        handlers.Register(new OperationsInvokeHandler(catalog, deferredSubExecutor));
        handlers.Register(new OperationsBatchHandler(catalog, deferredSubExecutor));
        handlers.Register(new CapabilitiesListHandler(capabilityRegistry));
        handlers.Register(new CapabilitiesDescribeHandler(capabilityRegistry));
        handlers.Register(new ProjectContextHandler());
        handlers.Register(new ProjectInspectHandler());
        handlers.Register(new ProjectConsoleStatusHandler());
        handlers.Register(new ProjectConsoleGetHandler());
        handlers.Register(new ProjectConsoleClearHandler());
        handlers.Register(new UnityAssetDependenciesHandler());
        handlers.Register(new UnitySceneInspectHandler());
        handlers.Register(new UnitySceneOpenHandler());
        handlers.Register(new UnitySceneSaveHandler());
        handlers.Register(new UnityGameObjectInspectHandler());
        handlers.Register(new UnityGameObjectCreateHandler());
        handlers.Register(new UnityGameObjectModifyHandler());
        handlers.Register(new UnityGameObjectDeleteHandler());
        handlers.Register(new UnityPrefabInspectHandler());
        handlers.Register(new UnityPrefabValidateHandler());
        handlers.Register(new UnityPrefabPatchHandler());
        handlers.Register(new UnityPrefabCreateHandler());
        handlers.Register(new UnityPrefabInstantiateHandler());
        handlers.Register(new UnityPrefabApplyInstanceHandler());
        handlers.Register(new UnityPrefabRevertInstanceHandler());
        handlers.Register(new SafeEditPrefabWorkflowHandler());
        handlers.Register(new ModifyComponentWorkflowHandler());
        handlers.Register(new UnityComponentModifyHandler());
        handlers.Register(new UnityComponentAddHandler());
        handlers.Register(new InspectSceneWorkflowHandler());
        handlers.Register(new InspectUnityProjectWorkflowHandler());
        handlers.Register(new DiagnoseEditorWorkflowHandler());
        handlers.Register(new ProjectProbeHandler());
        handlers.Register(new ProjectAssetSnapshotHandler());
        handlers.Register(new PrefabSetActiveHandler());
        handlers.Register(new WorkspaceReadHandler());
        handlers.Register(new WorkspaceSearchHandler());
        handlers.Register(new WorkspaceFingerprintHandler());
        var leaseService = new BDTool.Core.Workspace.FileWorkspaceLeaseService();
        var formationFactory = new FileFormationServiceFactory();
        var editorWriteMutex = new FileEditorWriteMutex();
        handlers.Register(new WorkspaceApplyHandler(leaseService));
        handlers.Register(new JobListHandler(jobStore));
        handlers.Register(new JobStatusHandler(jobStore));
        handlers.Register(new JobCancelHandler(jobStore));
        handlers.Register(new UnityTestsRunHandler(jobStore));
        handlers.Register(new UnityTestsStatusHandler(jobStore));
        handlers.Register(new UnityScreenshotCaptureHandler());
        handlers.Register(new UnityBuildValidateHandler(jobStore));
        handlers.Register(new UnityBuildStatusHandler(jobStore));
        handlers.Register(new ValidateBuildWorkflowHandler(jobStore));
        handlers.Register(new UnityTraceSessionHandler(traceStore));
        handlers.Register(new UnityTraceQueryHandler(traceStore));
        handlers.Register(new UnityTraceCompareHandler(traceStore));
        handlers.Register(new UnityTraceReplayHandler(traceStore));
        handlers.Register(new UnityAnimatorControllerHandler());
        handlers.Register(new VerifyAnimatorWorkflowHandler());
        handlers.Register(new UnityProfilerSnapshotHandler());
        handlers.Register(new ProfilePerformanceWorkflowHandler(traceStore));
        handlers.Register(new UnityRuntimePlayModeHandler());
        handlers.Register(new RuntimeDebugWorkflowHandler(traceStore));
        handlers.Register(new UnityEditorDiscoverHandler(unityEnvironment, editorSlot));
        handlers.Register(new UnityEditorLaunchHandler(unityEnvironment, editorSlot));
        handlers.Register(new UnityEditorConnectHandler(editorSlot));
        var offlineCompileDiagnose = new UnityOfflineCompileDiagnosticService();
        handlers.Register(new UnityCompileDiagnoseHandler(offlineCompileDiagnose));
        handlers.Register(new VerifyCodeChangeWorkflowHandler(jobStore, offlineCompileDiagnose));
        handlers.Register(new UnityPackageListHandler(unityPackages));
        handlers.Register(new UnityPackageInstallHandler(unityPackages, editorSlot));
        handlers.Register(new UnityPackageRemoveHandler(unityPackages, editorSlot));
        handlers.Register(new UnityPluginSetupHandler(unityPackages, editorSlot));
        handlers.Register(new UnityProjectSettingsHandler(localProjectSettings));
        handlers.Register(new ProjectBootstrapHandler(bootstrapService, editorSlot));
        handlers.Register(new ProjectGcHandler(new ProjectGcService()));
        handlers.Register(new UnityScriptCreateHandler());
        handlers.Register(new UnityScriptRecompileHandler(editorSlot));
        handlers.Register(new UnityScriptAttachHandler());
        handlers.Register(new AuthorScriptWorkflowHandler());
        handlers.Register(new UnityAssetFindHandler());
        handlers.Register(new UnityGameObjectComponentRemoveHandler());
        handlers.Register(new UnityComponentInspectHandler());
        handlers.Register(new UnityGenericComponentAddHandler());
        handlers.Register(new UnitySerializedWriteHandler());
        handlers.Register(new UnityMaterialManageHandler());
        handlers.Register(new UnityScriptableObjectManageHandler());
        handlers.Register(new UnityUiManageHandler());
        handlers.Register(new UnityAssetImporterHandler());
        handlers.Register(new UnityAssetUsagesHandler());
        handlers.Register(new UnityAssetRefactorHandler());
        handlers.Register(new UnityAddressablesBuildHandler());
        handlers.Register(new UnityInputManageHandler());
        handlers.Register(new UnityTimelineManageHandler());
        handlers.Register(new UnityVfxManageHandler());
        handlers.Register(new UnitySceneModifyHandler());
        handlers.Register(new UnityRuntimeInteractHandler());
        handlers.Register(new UnityEditorMenuHandler());
        handlers.Register(new UnityEditorControlHandler(unityEnvironment, editorSlot));
        handlers.Register(new UnityShaderManageHandler());
        handlers.Register(new UnityRenderSettingsHandler());
        handlers.Register(new UnityAssetCreateHandler());
        handlers.Register(new UnityPrefabVariantHandler());
        handlers.Register(new UnityBurstInspectHandler());
        handlers.Register(new UnityEcsInspectHandler());
        var perfAnalysisService = new UnityPerformanceAnalysisService();
        handlers.Register(new UnityProfilerAnalyzeHandler(perfAnalysisService));
        handlers.Register(new UnityTestsParsePerformanceHandler(perfAnalysisService));
        handlers.Register(new VerifyPlayModeWorkflowHandler(perfAnalysisService));
        handlers.Register(new WorkspacePatchHandler(leaseService));
        handlers.Register(new WorkspacePatchBatchHandler(leaseService));
        handlers.Register(new WorkspaceListHandler());
        handlers.Register(new WorkspaceMoveHandler(leaseService));
        handlers.Register(new WorkspaceDeleteHandler(leaseService));
        handlers.Register(new WorkspaceExecHandler());
        handlers.Register(new UnityAssetImportExternalHandler(leaseService));
        var symbolService = new BDTool.Core.Workspace.CSharpSymbolService();
        handlers.Register(new WorkspaceSymbolsHandler(symbolService));
        handlers.Register(new WorkspaceRenameSymbolHandler(symbolService, leaseService));
        var gitService = new BDTool.Core.Git.CoreGitService();
        handlers.Register(new BDTool.Operations.Git.GitStatusHandler(gitService));
        handlers.Register(new BDTool.Operations.Git.GitDiffHandler(gitService));
        handlers.Register(new BDTool.Operations.Git.GitGraphHandler(gitService));
        handlers.Register(new BDTool.Operations.Git.GitCommitInspectHandler(gitService));
        handlers.Register(new BDTool.Operations.Git.GitCheckpointHandler(gitService));
        handlers.Register(new BDTool.Operations.Git.GitRestoreHandler(gitService));
        handlers.Register(new WorkspaceLeaseHandler(leaseService));
        handlers.Register(new BDTool.Operations.Formation.FormationStatusHandler(formationFactory, leaseService, gitService));
        handlers.Register(new BDTool.Operations.Formation.FormationCreateHandler(formationFactory, gitService));
        handlers.Register(new BDTool.Operations.Formation.FormationSeatAssignHandler(formationFactory));
        handlers.Register(new BDTool.Operations.Formation.FormationSeatUpdateHandler(formationFactory));
        handlers.Register(new BDTool.Operations.Formation.FormationTaskCreateHandler(formationFactory));
        handlers.Register(new BDTool.Operations.Formation.FormationTaskUpdateHandler(formationFactory));
        handlers.Register(new BDTool.Operations.Formation.FormationTaskProgressHandler(formationFactory));
        handlers.Register(new BDTool.Operations.Formation.FormationRenewHandler(formationFactory));
        handlers.Register(new BDTool.Operations.Formation.FormationPauseHandler(formationFactory));
        handlers.Register(new BDTool.Operations.Formation.FormationResumeHandler(formationFactory));
        handlers.Register(new BDTool.Operations.Formation.FormationCloseHandler(formationFactory, leaseService));
        handlers.Register(new BDTool.Operations.Formation.FormationTaskClaimHandler(formationFactory, leaseService));
        handlers.Register(new BDTool.Operations.Formation.FormationTaskReleaseHandler(formationFactory, leaseService));
        handlers.Register(new BDTool.Operations.Formation.FormationTaskSubmitHandler(formationFactory, leaseService));
        handlers.Register(new BDTool.Operations.Formation.FormationTaskReviewHandler(formationFactory));
        handlers.Register(new BDTool.Operations.Formation.FormationReviewBundleHandler(formationFactory, leaseService, gitService));
        // 隔离移除没有普通 Handler，由同一绑定的专用路由执行；基础目录仍须与注册表完全一致。
        handlers.EnsureConsistent(baseCatalog);

        // 专用路由同样使能力快照可分发；未绑定时传空，保持原有注册语义。
        var capabilities = new CatalogCapabilityInspector(
            catalog,
            handlers,
            editorSlot.CurrentProviders,
            prefabReview?.Route,
            () => editorSlot.CurrentProviders);
        var contextFactory = new OperationContextFactory(
            workspace,
            artifactStore,
            capabilities,
            editor,
            editorSlot);
        var gateway = new ApplicationGateway(
            catalog,
            handlers,
            capabilities,
            contextFactory,
            activitySink,
            projectPath: projectPath,
            appVersion: options.AppVersion,
            providers: editorSlot.CurrentProviders,
            artifacts: artifactStore,
            executionProviderId: workspaceProvider.Id,
            prefabRemovalRoute: prefabReview?.Route,
            jobStore: jobStore,
            providerSource: () => editorSlot.CurrentProviders,
            editorWriteMutex: editorWriteMutex);
        deferredSubExecutor.Gateway = gateway;

        var formation = new FileFormationService(projectPath);
        // 文件态查询和受控写入是独立端口；未指定本机服务位置时不开放写入。
        var codexStatus = new FileCodexStatusQuery(projectPath);
        var effectiveMcpPath = string.IsNullOrWhiteSpace(options.McpServerAssemblyPath)
            ? ResolveMcpServerAssemblyPath(null)
            : options.McpServerAssemblyPath;
        var codexMcpRegistration = string.IsNullOrWhiteSpace(effectiveMcpPath)
            ? null
            : new FileCodexMcpRegistration(projectPath, effectiveMcpPath);
        var modelProfiles = new FileModelProfileStore(options.DataRoot);
        var agentWorkbench = new AgentWorkbenchService(
            modelProfiles,
            catalog,
            gateway,
            backendOptions: new WorkbenchBackendOptions
            {
                McpAssemblyPath = effectiveMcpPath
            });
        return new BDToolRuntime(
            catalog,
            handlers,
            gateway,
            activityStore,
            activityStore,
            new ActivityDiagnosticReport(activityStore),
            artifactStore,
            formation,
            codexStatus,
            settingsStore,
            capabilities,
            capabilityRegistry,
            projectPath,
            catalogPath,
            codexMcpRegistration,
            jobStore,
            traceStore,
            unityEnvironment,
            unityPackages,
            localProjectSettings,
            bootstrapService,
            modelProfiles,
            agentWorkbench);
    }

    /// <summary>
    /// 把发布包内的 Skill 安装到项目的 project 作用域。Cli 只调用该入口，不直接依赖
    /// Core 安装器；源根为空时使用 AppContext.BaseDirectory/skills（CLI 输出目录）。
    /// 安装不经过目录或 Gateway，因此不会创建 Activity；冲突与失败只映射为结果信封。
    /// </summary>
    public static OperationResult<SkillInstallResult> InstallProjectSkills(
        string projectPath,
        string? sourceSkillsRoot,
        string appVersion)
    {
        if (string.IsNullOrWhiteSpace(appVersion))
        {
            throw new ArgumentException("应用版本不能为空。", nameof(appVersion));
        }

        var resolvedProjectPath = string.IsNullOrWhiteSpace(projectPath)
            ? Directory.GetCurrentDirectory()
            : projectPath;
        var resolvedSourceRoot = string.IsNullOrWhiteSpace(sourceSkillsRoot)
            ? Path.Combine(AppContext.BaseDirectory, SkillsRelativePath)
            : sourceSkillsRoot;

        try
        {
            var result = new SkillInstaller(resolvedSourceRoot).Install(resolvedProjectPath);
            var envelope = new OperationResult<SkillInstallResult>
            {
                Data = result,
                Status = result.Conflicts.Count == 0 ? OperationStatus.Completed : OperationStatus.Failed
            };

            // appVersion 只作为证据记录，不参与安装判定；结果成功与否完全由安装器返回。
            envelope.Proof.Evidence["appVersion"] = appVersion;
            envelope.Proof.Evidence["scope"] = result.Scope;

            if (result.Conflicts.Count > 0)
            {
                envelope.Errors.Add(new KernelError
                {
                    Code = ErrorCodes.PreconditionFailed,
                    Stage = "skills",
                    Message = "Skill 安装目标存在冲突，未写入任何文件。",
                    Retryable = false,
                    Details = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["conflictCount"] = result.Conflicts.Count.ToString(CultureInfo.InvariantCulture),
                        ["skillsRoot"] = result.SkillsRoot
                    }
                });
            }

            return envelope;
        }
        catch (SkillInstallerException exception)
        {
            var failure = new OperationResult<SkillInstallResult>
            {
                Status = OperationStatus.Failed,
                Data = new SkillInstallResult
                {
                    Scope = SkillInstaller.ProjectScope,
                    ProjectPath = resolvedProjectPath,
                    SkillsRoot = string.Empty
                }
            };
            failure.Errors.Add(new KernelError
            {
                Code = exception.Code,
                Stage = "skills",
                Message = exception.Message,
                Retryable = false,
                Details = new Dictionary<string, string>(StringComparer.Ordinal)
            });
            failure.Proof.Evidence["appVersion"] = appVersion;
            return failure;
        }
    }

    /// <summary>
    /// 把发布包中的固定 Agent Profile 安装到项目级 .codex/agents。
    /// 未受管同名文件产生冲突时不写入任何 Profile，也不生成 Activity。
    /// </summary>
    public static OperationResult<AgentProfileInstallResult> InstallProjectAgentProfiles(
        string projectPath,
        string? sourceAgentsRoot,
        string appVersion)
    {
        if (string.IsNullOrWhiteSpace(appVersion))
        {
            throw new ArgumentException("应用版本不能为空。", nameof(appVersion));
        }

        var resolvedProjectPath = string.IsNullOrWhiteSpace(projectPath)
            ? Directory.GetCurrentDirectory()
            : projectPath;
        var resolvedSourceRoot = string.IsNullOrWhiteSpace(sourceAgentsRoot)
            ? Path.Combine(AppContext.BaseDirectory, AgentsRelativePath)
            : sourceAgentsRoot;

        try
        {
            var data = new AgentProfileInstaller(resolvedSourceRoot).Install(resolvedProjectPath);
            var result = new OperationResult<AgentProfileInstallResult>
            {
                Status = data.Conflicts.Count == 0
                    ? OperationStatus.Completed
                    : OperationStatus.Failed,
                Data = data
            };
            result.Proof.Evidence["appVersion"] = appVersion;
            result.Proof.Evidence["scope"] = data.Scope;
            if (data.Conflicts.Count > 0)
            {
                result.Errors.Add(new KernelError
                {
                    Code = ErrorCodes.PreconditionFailed,
                    Stage = "agents",
                    Message = "Agent Profile 安装目标存在冲突，未写入任何文件。",
                    Retryable = false,
                    Details = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["conflictCount"] = data.Conflicts.Count.ToString(
                            CultureInfo.InvariantCulture),
                        ["agentsRoot"] = data.AgentsRoot
                    }
                });
            }

            return result;
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or InvalidOperationException
                or ArgumentException
                or BDTool.Core.Workspace.PathPolicyException)
        {
            var failure = new OperationResult<AgentProfileInstallResult>
            {
                Status = OperationStatus.Failed,
                Data = new AgentProfileInstallResult
                {
                    Scope = AgentProfileInstaller.ProjectScope,
                    ProjectPath = resolvedProjectPath,
                    AgentsRoot = string.Empty
                }
            };
            failure.Errors.Add(new KernelError
            {
                Code = ErrorCodes.ExecutionFailed,
                Stage = "agents",
                Message = "Agent Profile 安装失败：" + exception.Message,
                Retryable = false,
                Details = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["exceptionType"] = exception.GetType().Name
                }
            });
            failure.Proof.Evidence["appVersion"] = appVersion;
            return failure;
        }
    }

    /// <summary>解析目录文件路径：显式路径优先，否则取应用输出目录。</summary>
    public static string ResolveCatalogPath(string? catalogPath)
    {
        if (!string.IsNullOrWhiteSpace(catalogPath))
        {
            return Path.GetFullPath(catalogPath);
        }

        var basePath = Path.Combine(AppContext.BaseDirectory, "catalog", "operations.json");
        return Path.GetFullPath(basePath);
    }

    /// <summary>
    /// 按显式路径、BDTOOL_UNITY_CLI_PATH、当前目录及祖先目录下 .tools、PATH 的顺序
    /// 寻找 `unity-cli.exe`。CLI 常从仓库根启动，仓库根的 .tools/unity-cli 是默认安装
    /// 位置。显式/环境变量给出但文件不存在时不静默回退到别的版本；PATH 只读不改。
    /// 只返回真实存在的文件，缺失时 Editor Provider 不参与装配。
    /// </summary>
    public static string? ResolveUnityCliPath(string? configuredPath = null)
    {
        var executableName = OperatingSystem.IsWindows() ? "unity-cli.exe" : "unity-cli";

        // 显式参数优先级最高；调用方指定了 A 却静默连到 PATH 上的 B 会让诊断失真。
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            return File.Exists(configuredPath) ? Path.GetFullPath(configuredPath) : null;
        }

        var environmentPath = Environment.GetEnvironmentVariable("BDTOOL_UNITY_CLI_PATH");
        if (!string.IsNullOrWhiteSpace(environmentPath))
        {
            return File.Exists(environmentPath) ? Path.GetFullPath(environmentPath) : null;
        }

        // 优先查找打包输出目录（AppContext.BaseDirectory）内随主程序发布的 unity-cli。
        var baseCandidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, ".tools", "unity-cli", "win-x64", executableName),
            Path.Combine(AppContext.BaseDirectory, ".tools", "unity-cli", executableName),
            Path.Combine(AppContext.BaseDirectory, executableName)
        };
        foreach (var candidate in baseCandidates)
        {
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        // 从当前目录逐级向上找仓库内默认安装位置，覆盖“从仓库根或任意子目录启动”。
        for (var directory = new DirectoryInfo(Directory.GetCurrentDirectory());
             directory is not null;
             directory = directory.Parent)
        {
            var ridCandidate = Path.Combine(
                directory.FullName,
                ".tools",
                "unity-cli",
                "win-x64",
                executableName);
            if (File.Exists(ridCandidate))
            {
                return Path.GetFullPath(ridCandidate);
            }

            var flatCandidate = Path.Combine(
                directory.FullName,
                ".tools",
                "unity-cli",
                executableName);
            if (File.Exists(flatCandidate))
            {
                return Path.GetFullPath(flatCandidate);
            }
        }

        var pathEntries = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var entry in pathEntries)
        {
            var candidate = Path.Combine(entry.Trim(), executableName);
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        return null;
    }

    /// <summary>解析可选 Unity Editor 路径，不校验版本，由版本闸门负责。</summary>
    public static string? ResolveUnityEditorPath(string? configuredPath = null)
    {
        var candidate = !string.IsNullOrWhiteSpace(configuredPath)
            ? configuredPath
            : Environment.GetEnvironmentVariable("BDTOOL_UNITY_EDITOR_PATH");
        if (string.IsNullOrWhiteSpace(candidate))
        {
            candidate = Environment.GetEnvironmentVariable("UNITY_EDITOR_PATH");
        }

        return !string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate)
            ? Path.GetFullPath(candidate)
            : null;
    }

    /// <summary>解析内置打包目录（如 skills / agents），先查输出目录，再向上查仓库根。</summary>
    public static string ResolveBundledDirectory(string relativeFolder)
    {
        var direct = Path.Combine(AppContext.BaseDirectory, relativeFolder);
        if (Directory.Exists(direct))
        {
            return Path.GetFullPath(direct);
        }

        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, relativeFolder);
            if (Directory.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        for (var dir = new DirectoryInfo(Directory.GetCurrentDirectory()); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, relativeFolder);
            if (Directory.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        return Path.GetFullPath(direct);
    }

    /// <summary>解析 bdtool-mcp.dll 绝对路径。</summary>
    public static string? ResolveMcpServerAssemblyPath(string? configuredPath = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            return File.Exists(configuredPath) ? Path.GetFullPath(configuredPath) : null;
        }

        var direct = Path.Combine(AppContext.BaseDirectory, "bdtool-mcp.dll");
        if (File.Exists(direct))
        {
            return Path.GetFullPath(direct);
        }

        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                foreach (var config in new[] { "Release", "Debug" })
                {
                    var candidate = Path.Combine(dir.FullName, "src", "BDTool.Mcp", "bin", config, "net10.0", "bdtool-mcp.dll");
                    if (File.Exists(candidate))
                    {
                        return Path.GetFullPath(candidate);
                    }
                }
            }
        }

        return null;
    }

    /// <summary>直接应用项目级 .codex/config.toml MCP 注册（供 Desktop 与 CLI 复用）。</summary>
    public static async Task<OperationResult<Contracts.Codex.CodexMcpRegistrationPreview>> ApplyProjectCodexMcpAsync(
        string projectPath,
        CancellationToken cancellationToken = default)
    {
        var assembly = ResolveMcpServerAssemblyPath(null) ?? string.Empty;
        var reg = new FileCodexMcpRegistration(projectPath, assembly);
        var preview = await reg.PreviewAsync(cancellationToken).ConfigureAwait(false);
        if (preview.Status != OperationStatus.Completed || !preview.Data.HasChanges)
        {
            return preview;
        }

        return await reg.ApplyAsync(preview.Data.Revision, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>直接应用项目级 .mcp.json 注册（供 Desktop 与 CLI 复用）。</summary>
    public static async Task<OperationResult<Contracts.Codex.CodexMcpRegistrationPreview>> ApplyProjectMcpJsonAsync(
        string projectPath,
        CancellationToken cancellationToken = default)
    {
        var assembly = ResolveMcpServerAssemblyPath(null) ?? string.Empty;
        var reg = new FileMcpJsonRegistration(projectPath, assembly);
        var preview = await reg.PreviewAsync(cancellationToken).ConfigureAwait(false);
        if (preview.Status != OperationStatus.Completed || !preview.Data.HasChanges)
        {
            return preview;
        }

        return await reg.ApplyAsync(preview.Data.Revision, cancellationToken).ConfigureAwait(false);
    }

    private static IEditorKernel? TryCreateInitialEditor(
        string editorProvider,
        string projectPath,
        BDToolCompositionOptions options)
    {
        if (string.Equals(editorProvider, "akio", StringComparison.Ordinal))
        {
            var unityCliPath = ResolveUnityCliPath(options.UnityCliPath);
            return string.IsNullOrWhiteSpace(unityCliPath)
                ? null
                : CreateAkioEditor(unityCliPath, projectPath, options);
        }

        if (string.Equals(editorProvider, "official", StringComparison.Ordinal))
        {
            return CreateOfficialEditor(projectPath, options);
        }

        if (string.Equals(editorProvider, "both", StringComparison.Ordinal))
        {
            var unityCliPath = ResolveUnityCliPath(options.UnityCliPath);
            var official = CreateOfficialEditor(projectPath, options);
            if (string.IsNullOrWhiteSpace(unityCliPath))
            {
                return official;
            }

            var akio = CreateAkioEditor(unityCliPath, projectPath, options);
            return CreateCompositeEditor(official, akio);
        }

        if (string.Equals(editorProvider, "auto", StringComparison.Ordinal))
        {
            var unityCliPath = ResolveUnityCliPath(options.UnityCliPath);
            var hasAkioCli = !string.IsNullOrWhiteSpace(unityCliPath);
            var signals = ProbeProjectEditorSignals(projectPath);
            var hasOfficialSignal = signals.HasOfficialPort || signals.HasOfficialPackage;
            if (hasOfficialSignal && hasAkioCli && signals.HasAkioPackage)
            {
                return CreateCompositeEditor(
                    CreateOfficialEditor(projectPath, options),
                    CreateAkioEditor(unityCliPath!, projectPath, options));
            }

            var officialOnly = hasOfficialSignal && !signals.HasAkioPackage;

            if (hasAkioCli && (signals.HasAkioPackage || !officialOnly))
            {
                return CreateAkioEditor(unityCliPath!, projectPath, options);
            }

            if (hasOfficialSignal)
            {
                return CreateOfficialEditor(projectPath, options);
            }

            if (hasAkioCli)
            {
                return CreateAkioEditor(unityCliPath!, projectPath, options);
            }

            return null;
        }

        throw new InvalidOperationException("未知 Editor Provider：" + options.EditorProvider);
    }

    private static CompositeEditorKernel CreateCompositeEditor(
        IEditorKernel primary,
        IEditorKernel secondary)
    {
        var primaryDesc = primary.DescribeAsync(CancellationToken.None).GetAwaiter().GetResult();
        var secondaryDesc = secondary.DescribeAsync(CancellationToken.None).GetAwaiter().GetResult();
        return new CompositeEditorKernel(primary, primaryDesc, secondary, secondaryDesc);
    }

    private static AkioEditorKernel CreateAkioEditor(
        string unityCliPath,
        string projectPath,
        BDToolCompositionOptions options) =>
        new(new AkioEditorOptions
        {
            UnityCliPath = unityCliPath,
            ProjectPath = projectPath,
            UnityEditorPath = ResolveUnityEditorPath(options.UnityEditorPath) ?? string.Empty,
            DefaultTimeoutMilliseconds = options.EditorTimeoutMilliseconds
        });

    private static OfficialEditorKernel CreateOfficialEditor(
        string projectPath,
        BDToolCompositionOptions options) =>
        new(new OfficialEditorOptions
        {
            ProjectPath = projectPath,
            DefaultTimeoutMilliseconds = options.EditorTimeoutMilliseconds
        });

    private static EditorProjectSignals ProbeProjectEditorSignals(string projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath) || !Directory.Exists(projectPath))
        {
            return default;
        }

        var officialPortPath = Path.Combine(projectPath, "Library", "Pipeline", ".unity-pipeline-port");
        var hasOfficialPort = File.Exists(officialPortPath);

        var hasAkioPackage = false;
        var hasOfficialPackage = false;
        var manifestPath = Path.Combine(projectPath, "Packages", "manifest.json");
        if (File.Exists(manifestPath))
        {
            try
            {
                using var stream = File.OpenRead(manifestPath);
                using var doc = JsonDocument.Parse(stream);
                if (doc.RootElement.TryGetProperty("dependencies", out var deps)
                    && deps.ValueKind == JsonValueKind.Object)
                {
                    hasAkioPackage = deps.TryGetProperty(UnityPackageManagerService.AkioBridgePackage, out _);
                    hasOfficialPackage = deps.TryGetProperty(UnityPackageManagerService.OfficialPipelinePackage, out _);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // manifest 无法解析时降级为仅看运行端口与可执行文件。
            }
        }

        return new EditorProjectSignals(hasAkioPackage, hasOfficialPackage, hasOfficialPort);
    }

    private static bool MatchesProjectPath(string? expectedPath, string? actualPath)
    {
        if (string.IsNullOrWhiteSpace(expectedPath) || string.IsNullOrWhiteSpace(actualPath))
        {
            return false;
        }

        try
        {
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            return string.Equals(
                NormalizeProjectPathForMatch(expectedPath),
                NormalizeProjectPathForMatch(actualPath),
                comparison);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string NormalizeProjectPathForMatch(string path)
    {
        var full = Path.GetFullPath(path.Trim());
        var root = Path.GetPathRoot(full) ?? string.Empty;
        return full.Length > root.Length
            ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : full;
    }

    private const string BundledUnityPluginVersion = "0.3.3";

    private static ProviderDescriptor CalibrateDescriptorFromLocalPackages(
        ProviderDescriptor descriptor,
        string projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath)
            || !Directory.Exists(projectPath)
            || (!string.Equals(descriptor.Id, "akio", StringComparison.Ordinal)
                && !string.Equals(descriptor.Id, "composite", StringComparison.Ordinal)))
        {
            return descriptor;
        }

        var coreVersion = TryReadLocalPackageJsonVersion(projectPath, UnityPackageManagerService.BdtoolCorePackage);
        var adapterVersion = TryReadLocalPackageJsonVersion(projectPath, UnityPackageManagerService.BdtoolAkioAdapterPackage);

        Dictionary<string, bool>? calibratedCaps = null;
        var adapterDir = TryResolveLocalPackageDirectory(projectPath, UnityPackageManagerService.BdtoolAkioAdapterPackage);
        var adapterToolsDir = adapterDir is not null ? Path.Combine(adapterDir, "Editor", "Tools") : null;
        var toolsDirExists = adapterToolsDir is not null && Directory.Exists(adapterToolsDir);
        var parsedAdapterVer = TryParsePackageSemVer(adapterVersion);
        var isPreStage26Version = parsedAdapterVer is not null && parsedAdapterVer < new Version(0, 3, 1);

        void MarkUnsupported(params string[] ids)
        {
            calibratedCaps ??= new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var id in ids)
            {
                if (descriptor.Capabilities.ContainsKey(id))
                {
                    calibratedCaps[id] = false;
                }
            }
        }

        if (isPreStage26Version || (toolsDirExists && !File.Exists(Path.Combine(adapterToolsDir!, "CoreStage26Tools.cs"))))
        {
            MarkUnsupported(
                CapabilityIds.UnityEditorControl,
                CapabilityIds.UnityShaderManage,
                CapabilityIds.UnityRenderSettings,
                CapabilityIds.UnityAssetCreate,
                CapabilityIds.UnityPrefabVariant,
                CapabilityIds.UnityBurstInspect,
                CapabilityIds.UnityEcsInspect,
                CapabilityIds.UnityProfilerAnalyze);
        }

        if (toolsDirExists)
        {
            if (!File.Exists(Path.Combine(adapterToolsDir!, "CoreSceneInspectTool.cs")))
            {
                MarkUnsupported(CapabilityIds.UnitySceneInspect);
            }
            if (!File.Exists(Path.Combine(adapterToolsDir!, "CorePrefabInspectTool.cs")))
            {
                MarkUnsupported(CapabilityIds.UnityPrefabInspect);
            }
            if (!File.Exists(Path.Combine(adapterToolsDir!, "CoreComponentInspectTool.cs")))
            {
                MarkUnsupported(CapabilityIds.UnityComponentInspect);
            }
            if (!File.Exists(Path.Combine(adapterToolsDir!, "CorePrefabSetActiveTool.cs")))
            {
                MarkUnsupported(CapabilityIds.EditorToolWrite);
            }
            if (!File.Exists(Path.Combine(adapterToolsDir!, "CoreConsoleTools.cs")))
            {
                MarkUnsupported(CapabilityIds.EditorConsoleStatus, CapabilityIds.EditorConsoleGet, CapabilityIds.EditorConsoleClear);
            }
            if (!File.Exists(Path.Combine(adapterToolsDir!, "CoreStage15Tools.cs")))
            {
                MarkUnsupported(CapabilityIds.UnityRuntimeInteract, CapabilityIds.UnityEditorMenu);
            }
            if (!File.Exists(Path.Combine(adapterToolsDir!, "CoreStage14Tools.cs")))
            {
                MarkUnsupported(CapabilityIds.UnityTimelineManage, CapabilityIds.UnityAddressablesBuild, CapabilityIds.UnityVfxManage, CapabilityIds.UnityInputManage, CapabilityIds.UnitySceneModify);
            }
            if (!File.Exists(Path.Combine(adapterToolsDir!, "CoreStage13Tools.cs")))
            {
                MarkUnsupported(CapabilityIds.UnityComponentAddGeneric, CapabilityIds.UnitySerializedWrite, CapabilityIds.UnityMaterialManage, CapabilityIds.UnityScriptableObjectManage, CapabilityIds.UnityUiManage, CapabilityIds.UnityAssetImporter, CapabilityIds.UnityAssetUsages, CapabilityIds.UnityAssetRefactor);
            }
        }

        if (string.IsNullOrWhiteSpace(coreVersion)
            && string.IsNullOrWhiteSpace(adapterVersion)
            && calibratedCaps is null)
        {
            return descriptor;
        }

        return MergeAkioProbeSnapshot(descriptor, coreVersion, adapterVersion, calibratedCaps);
    }

    private static ProviderDescriptor MergeAkioProbeSnapshot(
        ProviderDescriptor baseDescriptor,
        string? coreVersion,
        string? adapterVersion,
        IReadOnlyDictionary<string, bool>? probedCapabilities)
    {
        var mergedCaps = new Dictionary<string, bool>(baseDescriptor.Capabilities, StringComparer.Ordinal);
        if (probedCapabilities is not null)
        {
            foreach (var (cap, supported) in probedCapabilities)
            {
                mergedCaps[cap] = supported;
            }
        }

        var mergedLimits = new Dictionary<string, string>(baseDescriptor.Limits, StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(coreVersion))
        {
            mergedLimits["installedCoreVersion"] = coreVersion;
        }

        if (!string.IsNullOrWhiteSpace(adapterVersion))
        {
            mergedLimits["installedAdapterVersion"] = adapterVersion;
        }

        if (!string.IsNullOrWhiteSpace(coreVersion) || !string.IsNullOrWhiteSpace(adapterVersion))
        {
            mergedLimits["bundledPluginVersion"] = BundledUnityPluginVersion;
        }

        return new ProviderDescriptor
        {
            Id = baseDescriptor.Id,
            DisplayName = baseDescriptor.DisplayName,
            Kind = baseDescriptor.Kind,
            ContractVersion = baseDescriptor.ContractVersion,
            ImplementationVersion = baseDescriptor.ImplementationVersion,
            UnityRange = baseDescriptor.UnityRange,
            Capabilities = mergedCaps,
            Limits = mergedLimits
        };
    }

    private static string? TryResolveLocalPackageDirectory(string projectPath, string packageName)
    {
        try
        {
            var packagesDir = Path.Combine(projectPath, "Packages", packageName);
            if (Directory.Exists(packagesDir))
            {
                return packagesDir;
            }

            var cacheRoot = Path.Combine(projectPath, "Library", "PackageCache");
            if (!Directory.Exists(cacheRoot))
            {
                return null;
            }

            var candidates = Directory.GetDirectories(cacheRoot, packageName + "@*");
            if (candidates.Length == 0)
            {
                return null;
            }

            string? bestDir = null;
            Version? bestVersion = null;
            DateTime bestWriteTimeUtc = DateTime.MinValue;
            foreach (var candidate in candidates)
            {
                var version = TryParsePackageSemVer(TryReadPackageJsonVersionFromFile(Path.Combine(candidate, "package.json")));
                var writeTimeUtc = Directory.GetLastWriteTimeUtc(candidate);
                if (bestDir is null
                    || ComparePackageCacheCandidate(version, writeTimeUtc, candidate, bestVersion, bestWriteTimeUtc, bestDir) > 0)
                {
                    bestDir = candidate;
                    bestVersion = version;
                    bestWriteTimeUtc = writeTimeUtc;
                }
            }

            return bestDir;
        }
        catch
        {
            return null;
        }
    }

    private static int ComparePackageCacheCandidate(
        Version? leftVersion,
        DateTime leftWriteTimeUtc,
        string leftPath,
        Version? rightVersion,
        DateTime rightWriteTimeUtc,
        string rightPath)
    {
        if (leftVersion is not null && rightVersion is not null)
        {
            var versionCmp = leftVersion.CompareTo(rightVersion);
            if (versionCmp != 0)
            {
                return versionCmp;
            }
        }
        else if (leftVersion is not null)
        {
            return 1;
        }
        else if (rightVersion is not null)
        {
            return -1;
        }

        var timeCmp = leftWriteTimeUtc.CompareTo(rightWriteTimeUtc);
        if (timeCmp != 0)
        {
            return timeCmp;
        }

        return StringComparer.OrdinalIgnoreCase.Compare(leftPath, rightPath);
    }

    private static Version? TryParsePackageSemVer(string? rawVersion)
    {
        if (string.IsNullOrWhiteSpace(rawVersion))
        {
            return null;
        }

        var trimmed = rawVersion.Trim();
        var dashIndex = trimmed.IndexOf('-');
        if (dashIndex >= 0)
        {
            trimmed = trimmed[..dashIndex];
        }

        return Version.TryParse(trimmed, out var parsed) ? parsed : null;
    }

    private static string? TryReadLocalPackageJsonVersion(string projectPath, string packageName)
    {
        var packageDir = TryResolveLocalPackageDirectory(projectPath, packageName);
        return packageDir is null
            ? null
            : TryReadPackageJsonVersionFromFile(Path.Combine(packageDir, "package.json"));
    }

    private static string? TryReadPackageJsonVersionFromFile(string pkgJsonPath)
    {
        try
        {
            if (!File.Exists(pkgJsonPath))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(pkgJsonPath));
            return doc.RootElement.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;
        }
        catch
        {
            return null;
        }
    }

    private readonly record struct EditorProjectSignals(
        bool HasAkioPackage,
        bool HasOfficialPackage,
        bool HasOfficialPort);

    private sealed class RuntimeEditorProviderSlot : IRuntimeEditorProviderSlot
    {
        private readonly object _lock = new();
        private readonly ProviderDescriptor _workspaceProvider;
        private readonly BDToolCompositionOptions _options;
        private readonly string _defaultProjectPath;
        private readonly IUnityEnvironmentService _unityEnvironment;
        private IEditorKernel? _editor;
        private IReadOnlyList<ProviderDescriptor> _providers;
        private string _activeProviderId;

        public RuntimeEditorProviderSlot(
            ProviderDescriptor workspaceProvider,
            BDToolCompositionOptions options,
            string defaultProjectPath,
            IUnityEnvironmentService unityEnvironment,
            IEditorKernel? initialEditor,
            ProviderDescriptor? initialEditorDescriptor)
        {
            _workspaceProvider = workspaceProvider ?? throw new ArgumentNullException(nameof(workspaceProvider));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _defaultProjectPath = defaultProjectPath;
            _unityEnvironment = unityEnvironment ?? throw new ArgumentNullException(nameof(unityEnvironment));
            _editor = initialEditor;
            if (initialEditor is not null && initialEditorDescriptor is not null)
            {
                _providers = new[] { _workspaceProvider, initialEditorDescriptor };
                _activeProviderId = initialEditorDescriptor.Id;
            }
            else
            {
                _providers = new[] { _workspaceProvider };
                _activeProviderId = string.Empty;
            }
        }

        public IEditorKernel? CurrentEditor
        {
            get
            {
                lock (_lock)
                {
                    return _editor;
                }
            }
        }

        public IReadOnlyList<ProviderDescriptor> CurrentProviders
        {
            get
            {
                lock (_lock)
                {
                    return _providers;
                }
            }
        }

        public string ActiveProviderId
        {
            get
            {
                lock (_lock)
                {
                    return _activeProviderId;
                }
            }
        }

        public async Task RefreshAsync(
            string? projectPath,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var effectiveProjectPath = string.IsNullOrWhiteSpace(projectPath)
                ? _defaultProjectPath
                : projectPath;
            string preferredMode;
            lock (_lock)
            {
                preferredMode = _editor is not null && string.Equals(_activeProviderId, "composite", StringComparison.Ordinal)
                    ? "both"
                    : "auto";
            }

            await ConnectAsync(preferredMode, effectiveProjectPath, cancellationToken).ConfigureAwait(false);
        }

        public async Task<OperationResult<UnityEditorConnectData>> ConnectAsync(
            string? preferredProvider,
            string? projectPath,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var mode = string.IsNullOrWhiteSpace(preferredProvider)
                ? "auto"
                : preferredProvider.Trim().ToLowerInvariant();
            if (mode is not ("auto" or "akio" or "official" or "both"))
            {
                return FailConnect(
                    ErrorCodes.InvalidArgument,
                    "字段 provider 只支持 auto、akio、official 或 both。",
                    new UnityEditorConnectData
                    {
                        PreviousProviderId = ActiveProviderId,
                        ProjectPath = _defaultProjectPath,
                        EditorStatus = "invalid-argument",
                        ModeUsed = mode
                    });
            }

            string effectiveProjectPath;
            try
            {
                effectiveProjectPath = string.IsNullOrWhiteSpace(projectPath)
                    ? _defaultProjectPath
                    : Path.GetFullPath(projectPath);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return FailConnect(
                    ErrorCodes.InvalidArgument,
                    "项目路径无效：" + ex.Message,
                    new UnityEditorConnectData
                    {
                        PreviousProviderId = ActiveProviderId,
                        ProjectPath = projectPath ?? string.Empty,
                        EditorStatus = "invalid-argument",
                        ModeUsed = mode
                    });
            }

            if (!Directory.Exists(effectiveProjectPath))
            {
                return FailConnect(
                    ErrorCodes.ProjectNotFound,
                    "项目目录不存在：" + effectiveProjectPath,
                    new UnityEditorConnectData
                    {
                        PreviousProviderId = ActiveProviderId,
                        ProjectPath = effectiveProjectPath,
                        EditorStatus = "project-not-found",
                        ModeUsed = mode
                    });
            }

            var previousProviderId = ActiveProviderId;
            var signals = ProbeProjectEditorSignals(effectiveProjectPath);
            var unityCliPath = ResolveUnityCliPath(_options.UnityCliPath);

            RunningUnityEditorInfo? runningMatch = null;
            try
            {
                var discoverResult = await _unityEnvironment.DiscoverAsync(
                    effectiveProjectPath,
                    includeHubProjects: false,
                    cancellationToken).ConfigureAwait(false);
                if (discoverResult.Status == OperationStatus.Completed && discoverResult.Data is not null)
                {
                    runningMatch = discoverResult.Data.RunningEditors.FirstOrDefault(r =>
                        MatchesProjectPath(effectiveProjectPath, r.ProjectPath));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 环境发现失败时回退到基于文件信号与 unity-cli 的探测。
            }

            var candidates = new List<string>(2);
            if (string.Equals(mode, "akio", StringComparison.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(unityCliPath))
                {
                    return FailConnect(
                        ErrorCodes.EditorNotFound,
                        "未找到 unity-cli 可执行文件，无法装配 Akio Editor Provider。",
                        new UnityEditorConnectData
                        {
                            Connected = false,
                            Assembled = false,
                            ProviderId = previousProviderId,
                            PreviousProviderId = previousProviderId,
                            ProjectPath = effectiveProjectPath,
                            EditorStatus = "not-assembled",
                            Message = "未找到 unity-cli 可执行文件，无法装配 Akio Editor Provider。",
                            ModeUsed = mode
                        });
                }

                candidates.Add("akio");
            }
            else if (string.Equals(mode, "official", StringComparison.Ordinal))
            {
                candidates.Add("official");
            }
            else if (string.Equals(mode, "both", StringComparison.Ordinal))
            {
                candidates.Add("official");
                if (!string.IsNullOrWhiteSpace(unityCliPath))
                {
                    candidates.Add("akio");
                }
            }
            else
            {
                var akioAvailable = !string.IsNullOrWhiteSpace(unityCliPath);
                var officialSignaled = signals.HasOfficialPort
                    || signals.HasOfficialPackage
                    || runningMatch?.OfficialPipelineConnected == true;
                var akioPreferred = akioAvailable
                    && (runningMatch?.AkioBridgeConnected == true || signals.HasAkioPackage || !officialSignaled);

                if (akioPreferred)
                {
                    candidates.Add("akio");
                    if (officialSignaled)
                    {
                        candidates.Add("official");
                    }
                }
                else if (officialSignaled)
                {
                    candidates.Add("official");
                    if (akioAvailable)
                    {
                        candidates.Add("akio");
                    }
                }
                else if (akioAvailable)
                {
                    candidates.Add("akio");
                }

                if (candidates.Count == 0)
                {
                    return FailConnect(
                        ErrorCodes.EditorNotFound,
                        "未探测到可用的 Unity Editor Provider（缺少 unity-cli 与 com.unity.pipeline）。",
                        new UnityEditorConnectData
                        {
                            Connected = false,
                            Assembled = false,
                            ProviderId = previousProviderId,
                            PreviousProviderId = previousProviderId,
                            ProjectPath = effectiveProjectPath,
                            EditorStatus = "not-assembled",
                            Message = "未探测到可用的 Unity Editor Provider（缺少 unity-cli 与 com.unity.pipeline）。",
                            ModeUsed = mode
                        });
                }
            }

            var connectedResults = new List<(string Id, IEditorKernel Kernel, ProviderDescriptor Descriptor, EditorStatus Status)>();
            var assembledResults = new List<(string Id, IEditorKernel Kernel, ProviderDescriptor Descriptor, EditorStatus Status)>();
            string? lastErrorCode = null;
            string? lastErrorMessage = null;

            foreach (var candidateId in candidates)
            {
                var maxAttempts = string.Equals(candidateId, "akio", StringComparison.Ordinal) ? 2 : 1;
                for (var attempt = 0; attempt < maxAttempts; attempt++)
                {
                    IEditorKernel candidateKernel = string.Equals(candidateId, "akio", StringComparison.Ordinal)
                        ? CreateAkioEditor(unityCliPath!, effectiveProjectPath, _options)
                        : CreateOfficialEditor(effectiveProjectPath, _options);

                    try
                    {
                        var descriptor = await candidateKernel.DescribeAsync(cancellationToken).ConfigureAwait(false);
                        if (candidateKernel is AkioEditorKernel akioKernel)
                        {
                            try
                            {
                                var probe = await akioKernel.ProbeCapabilitiesAsync(effectiveProjectPath, cancellationToken)
                                    .ConfigureAwait(false);
                                var coreVersion = probe.CoreVersion
                                    ?? TryReadLocalPackageJsonVersion(effectiveProjectPath, UnityPackageManagerService.BdtoolCorePackage);
                                var adapterVersion = probe.AdapterVersion
                                    ?? TryReadLocalPackageJsonVersion(effectiveProjectPath, UnityPackageManagerService.BdtoolAkioAdapterPackage);
                                descriptor = MergeAkioProbeSnapshot(descriptor, coreVersion, adapterVersion, probe.Capabilities);
                            }
                            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch
                            {
                                descriptor = CalibrateDescriptorFromLocalPackages(descriptor, effectiveProjectPath);
                            }
                        }
                        else
                        {
                            descriptor = CalibrateDescriptorFromLocalPackages(descriptor, effectiveProjectPath);
                        }

                        var status = await candidateKernel.GetStatusAsync(
                            new EditorStatusRequest { ProjectPath = effectiveProjectPath },
                            cancellationToken).ConfigureAwait(false);

                        var projectMatches = MatchesProjectPath(effectiveProjectPath, status.ProjectPath);
                        var connected = string.Equals(status.State, "ready", StringComparison.Ordinal) && projectMatches;
                        assembledResults.Add((candidateId, candidateKernel, descriptor, status));
                        if (connected)
                        {
                            connectedResults.Add((candidateId, candidateKernel, descriptor, status));
                        }

                        break;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        if (candidateKernel is IDisposable disposableOnCancel)
                        {
                            disposableOnCancel.Dispose();
                        }

                        throw;
                    }
                    catch (TimeoutException ex)
                    {
                        if (candidateKernel is IDisposable disposableOnTimeout)
                        {
                            disposableOnTimeout.Dispose();
                        }

                        lastErrorCode = ErrorCodes.Timeout;
                        lastErrorMessage = ex.Message;
                        if (attempt + 1 < maxAttempts)
                        {
                            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
                            continue;
                        }
                    }
                    catch (EditorException ex)
                    {
                        if (candidateKernel is IDisposable disposableOnEditorEx)
                        {
                            disposableOnEditorEx.Dispose();
                        }

                        lastErrorCode = ex.Code;
                        lastErrorMessage = ex.Message;
                        if (attempt + 1 < maxAttempts
                            && ex.Code is ErrorCodes.Timeout or ErrorCodes.EditorNotReady or ErrorCodes.EditorDisconnected or ErrorCodes.ExecutionFailed)
                        {
                            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
                            continue;
                        }

                        break;
                    }
                }
            }

            // 当 official 与 akio 同时就绪（或显式 mode=both 且双端均已装配）时，装配复合路由器合并全部能力。
            var shouldComposeConnected = connectedResults.Count >= 2;
            var shouldComposeBoth = string.Equals(mode, "both", StringComparison.Ordinal) && assembledResults.Count >= 2;
            if (shouldComposeConnected || shouldComposeBoth)
            {
                var pool = shouldComposeConnected ? connectedResults : assembledResults;
                var officialEntry = pool.FirstOrDefault(x => string.Equals(x.Id, "official", StringComparison.Ordinal));
                var akioEntry = pool.FirstOrDefault(x => string.Equals(x.Id, "akio", StringComparison.Ordinal));
                if (officialEntry.Kernel is not null && akioEntry.Kernel is not null)
                {
                    var composite = new CompositeEditorKernel(
                        officialEntry.Kernel,
                        officialEntry.Descriptor,
                        akioEntry.Kernel,
                        akioEntry.Descriptor);
                    var compositeDesc = await composite.DescribeAsync(cancellationToken).ConfigureAwait(false);
                    foreach (var limitKey in new[] { "installedCoreVersion", "installedAdapterVersion", "bundledPluginVersion" })
                    {
                        if (akioEntry.Descriptor.Limits.TryGetValue(limitKey, out var limitVal)
                            && !string.IsNullOrWhiteSpace(limitVal))
                        {
                            compositeDesc.Limits[limitKey] = limitVal;
                        }
                    }
                    var compositeStatus = composite.MergeStatuses(officialEntry.Status, akioEntry.Status);
                    var isConnected = connectedResults.Count > 0;
                    SwapSlot(composite, compositeDesc);
                    return new OperationResult<UnityEditorConnectData>
                    {
                        Status = OperationStatus.Completed,
                        Data = new UnityEditorConnectData
                        {
                            Connected = isConnected,
                            Assembled = true,
                            ProviderId = compositeDesc.Id,
                            PreviousProviderId = previousProviderId,
                            ProjectPath = effectiveProjectPath,
                            UnityVersion = compositeStatus.UnityVersion,
                            ProcessId = compositeStatus.ProcessId,
                            EditorStatus = compositeStatus.State,
                            Message = compositeStatus.Message,
                            ModeUsed = mode
                        }
                    };
                }
            }

            if (connectedResults.Count > 0)
            {
                var primary = connectedResults[0];
                SwapSlot(primary.Kernel, primary.Descriptor);
                return new OperationResult<UnityEditorConnectData>
                {
                    Status = OperationStatus.Completed,
                    Data = new UnityEditorConnectData
                    {
                        Connected = true,
                        Assembled = true,
                        ProviderId = primary.Descriptor.Id,
                        PreviousProviderId = previousProviderId,
                        ProjectPath = effectiveProjectPath,
                        UnityVersion = primary.Status.UnityVersion,
                        ProcessId = primary.Status.ProcessId,
                        EditorStatus = primary.Status.State,
                        Message = string.IsNullOrWhiteSpace(primary.Status.Message)
                            ? $"已连接 {primary.Descriptor.Id} Editor Provider。"
                            : primary.Status.Message,
                        ModeUsed = mode
                    }
                };
            }

            if (assembledResults.Count > 0)
            {
                var assembled = assembledResults[0];
                SwapSlot(assembled.Kernel, assembled.Descriptor);
                var message = string.IsNullOrWhiteSpace(assembled.Status.Message)
                    ? $"已装配 {assembled.Descriptor.Id} Editor Provider，当前 Editor 状态为 {assembled.Status.State}。"
                    : assembled.Status.Message;
                return new OperationResult<UnityEditorConnectData>
                {
                    Status = OperationStatus.Completed,
                    Data = new UnityEditorConnectData
                    {
                        Connected = false,
                        Assembled = true,
                        ProviderId = assembled.Descriptor.Id,
                        PreviousProviderId = previousProviderId,
                        ProjectPath = effectiveProjectPath,
                        UnityVersion = assembled.Status.UnityVersion,
                        ProcessId = assembled.Status.ProcessId,
                        EditorStatus = assembled.Status.State,
                        Message = message,
                        ModeUsed = mode
                    }
                };
            }

            var errorCode = string.IsNullOrWhiteSpace(lastErrorCode) ? ErrorCodes.EditorNotReady : lastErrorCode;
            var errorMessage = string.IsNullOrWhiteSpace(lastErrorMessage)
                ? "连接 Unity Editor Provider 失败。"
                : lastErrorMessage;
            return FailConnect(
                errorCode,
                errorMessage,
                new UnityEditorConnectData
                {
                    Connected = false,
                    Assembled = false,
                    ProviderId = ActiveProviderId,
                    PreviousProviderId = previousProviderId,
                    ProjectPath = effectiveProjectPath,
                    EditorStatus = "error",
                    Message = errorMessage,
                    ModeUsed = mode
                });
        }

        private void SwapSlot(IEditorKernel kernel, ProviderDescriptor descriptor)
        {
            var nextProviders = new[] { _workspaceProvider, descriptor };
            lock (_lock)
            {
                _editor = kernel;
                _providers = nextProviders;
                _activeProviderId = descriptor.Id;
            }
        }

        private static OperationResult<UnityEditorConnectData> FailConnect(
            string code,
            string message,
            UnityEditorConnectData data)
        {
            var result = new OperationResult<UnityEditorConnectData>
            {
                Status = OperationStatus.Failed,
                Data = data
            };
            result.Errors.Add(new KernelError
            {
                Code = code,
                Stage = "unity.editor.connect",
                Message = message,
                Retryable = false
            });
            return result;
        }
    }

    private sealed class DynamicCapabilityRegistry : ICapabilityRegistry
    {
        private readonly Func<IReadOnlyList<ProviderDescriptor>> _providerSource;
        private readonly string _projectPath;
        private readonly object _lock = new();
        private IReadOnlyList<ProviderDescriptor>? _cachedProviders;
        private long _cachedVerifiedStamp = -1;
        private ICapabilityRegistry? _cachedRegistry;

        public DynamicCapabilityRegistry(Func<IReadOnlyList<ProviderDescriptor>> providerSource, string projectPath = "")
        {
            _providerSource = providerSource;
            _projectPath = projectPath ?? string.Empty;
        }

        public IReadOnlyList<CapabilityDescriptor> List(Contracts.Capabilities.CapabilityQuery query) =>
            GetRegistry().List(query);

        public Contracts.Capabilities.CapabilityDescriptor? Describe(string capabilityId) =>
            GetRegistry().Describe(capabilityId);

        private ICapabilityRegistry GetRegistry()
        {
            var current = _providerSource();
            var verifiedStamp = ProjectVerifiedCapabilitiesStore.GetVersionStamp(_projectPath);
            lock (_lock)
            {
                if (_cachedRegistry is null
                    || !ReferenceEquals(_cachedProviders, current)
                    || _cachedVerifiedStamp != verifiedStamp)
                {
                    _cachedProviders = current;
                    _cachedVerifiedStamp = verifiedStamp;
                    var verifiedSnapshot = ProjectVerifiedCapabilitiesStore.LoadSnapshot(_projectPath);
                    _cachedRegistry = CapabilityRegistryFactory.Create(current, verifiedSnapshot);
                }

                return _cachedRegistry;
            }
        }
    }

    private sealed class DeferredGatewayExecutor : IOperationSubExecutor
    {
        public IApplicationGateway? Gateway { get; set; }

        public Task<OperationResult> ExecuteAsync(OperationRequest request, CancellationToken cancellationToken)
        {
            var gateway = Gateway ?? throw new InvalidOperationException("ApplicationGateway 尚未装配完成。");
            var actor = FormationWorkspaceScopeGuard.GetCurrentActorScope();
            var id = Guid.NewGuid().ToString("N");
            var activity = new ActivityContext
            {
                ActivityId = id,
                TraceId = id,
                Source = ActivitySources.Cli,
                Actor = new ActivityActor
                {
                    Type = string.IsNullOrWhiteSpace(actor.AgentId) ? ActorTypes.Human : ActorTypes.Ai,
                    AgentId = actor.AgentId ?? string.Empty,
                    SessionId = actor.SessionId ?? string.Empty
                }
            };
            return gateway.ExecuteAsync(request, activity, cancellationToken);
        }
    }
}
