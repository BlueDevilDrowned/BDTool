using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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
        var providers = new List<ProviderDescriptor> { workspaceProvider };

        IEditorKernel? editor = null;
        var editorProvider = string.IsNullOrWhiteSpace(options.EditorProvider)
            ? "akio"
            : options.EditorProvider.Trim().ToLowerInvariant();
        if (string.Equals(editorProvider, "akio", StringComparison.Ordinal))
        {
            var unityCliPath = ResolveUnityCliPath(options.UnityCliPath);
            if (!string.IsNullOrWhiteSpace(unityCliPath))
            {
                editor = new AkioEditorKernel(
                    new AkioEditorOptions
                    {
                        UnityCliPath = unityCliPath,
                        ProjectPath = projectPath,
                        UnityEditorPath = ResolveUnityEditorPath(options.UnityEditorPath) ?? string.Empty,
                        DefaultTimeoutMilliseconds = options.EditorTimeoutMilliseconds
                    });
            }
        }
        else if (string.Equals(editorProvider, "official", StringComparison.Ordinal))
        {
            editor = new OfficialEditorKernel(
                new OfficialEditorOptions
                {
                    ProjectPath = projectPath,
                    DefaultTimeoutMilliseconds = options.EditorTimeoutMilliseconds
                });
        }
        else
        {
            throw new InvalidOperationException("未知 Editor Provider：" + options.EditorProvider);
        }

        if (editor is not null)
        {
            providers.Add(editor.DescribeAsync(CancellationToken.None).GetAwaiter().GetResult());
        }

        // 能力注册表只读取公开 Provider 描述；它不触发 Provider 调用，也不把底层工具数量当作 available。
        var capabilityRegistry = CapabilityRegistryFactory.Create(providers);

        // 一致性校验保证目录不会谎报可用，也不会遗漏已注册 Handler。
        var handlers = new OperationHandlerRegistry();
        handlers.Register(new DoctorHandler(
            new FileSystemDoctorEnvironmentProbe(resolvedSkillsRoot, resolvedAgentsRoot, resolvedMcpAssembly),
            catalog,
            options.AppVersion,
            projectPath,
            providers,
            editor));
        handlers.Register(new OperationsListHandler(catalog));
        handlers.Register(new OperationsDescribeHandler(catalog));
        handlers.Register(new CapabilitiesListHandler(capabilityRegistry));
        handlers.Register(new CapabilitiesDescribeHandler(capabilityRegistry));
        handlers.Register(new ProjectContextHandler());
        handlers.Register(new ProjectInspectHandler());
        handlers.Register(new ProjectConsoleStatusHandler());
        handlers.Register(new ProjectConsoleGetHandler());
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
        handlers.Register(new WorkspaceApplyHandler());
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
        handlers.Register(new UnityEditorDiscoverHandler(unityEnvironment));
        handlers.Register(new UnityEditorLaunchHandler(unityEnvironment));
        handlers.Register(new UnityPackageListHandler(unityPackages));
        handlers.Register(new UnityPackageInstallHandler(unityPackages));
        handlers.Register(new UnityPackageRemoveHandler(unityPackages));
        handlers.Register(new UnityPluginSetupHandler(unityPackages));
        handlers.Register(new UnityProjectSettingsHandler(localProjectSettings));
        handlers.Register(new ProjectBootstrapHandler(bootstrapService));
        handlers.Register(new UnityScriptCreateHandler());
        handlers.Register(new UnityScriptRecompileHandler());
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
        handlers.Register(new WorkspacePatchHandler());
        handlers.Register(new WorkspaceListHandler());
        handlers.Register(new WorkspaceMoveHandler());
        handlers.Register(new WorkspaceDeleteHandler());
        var gitService = new BDTool.Core.Git.CoreGitService();
        handlers.Register(new BDTool.Operations.Git.GitStatusHandler(gitService));
        handlers.Register(new BDTool.Operations.Git.GitDiffHandler(gitService));
        handlers.Register(new BDTool.Operations.Git.GitGraphHandler(gitService));
        handlers.Register(new BDTool.Operations.Git.GitCommitInspectHandler(gitService));
        handlers.Register(new BDTool.Operations.Git.GitCheckpointHandler(gitService));
        handlers.Register(new BDTool.Operations.Git.GitRestoreHandler(gitService));
        var leaseService = new BDTool.Core.Workspace.FileWorkspaceLeaseService();
        var formationFactory = new FileFormationServiceFactory();
        handlers.Register(new WorkspaceLeaseHandler(leaseService));
        handlers.Register(new BDTool.Operations.Formation.FormationStatusHandler(formationFactory, leaseService));
        handlers.Register(new BDTool.Operations.Formation.FormationTaskClaimHandler(formationFactory));
        handlers.Register(new BDTool.Operations.Formation.FormationTaskSubmitHandler(formationFactory));
        handlers.Register(new BDTool.Operations.Formation.FormationTaskReviewHandler(formationFactory));
        handlers.Register(new BDTool.Operations.Formation.FormationReviewBundleHandler(formationFactory, leaseService, gitService));
        // 隔离移除没有普通 Handler，由同一绑定的专用路由执行；基础目录仍须与注册表完全一致。
        handlers.EnsureConsistent(baseCatalog);

        // 专用路由同样使能力快照可分发；未绑定时传空，保持原有注册语义。
        var capabilities = new CatalogCapabilityInspector(catalog, handlers, providers, prefabReview?.Route);
        var contextFactory = new OperationContextFactory(
            workspace,
            artifactStore,
            capabilities,
            editor);
        var gateway = new ApplicationGateway(
            catalog,
            handlers,
            capabilities,
            contextFactory,
            activitySink,
            projectPath: projectPath,
            appVersion: options.AppVersion,
            providers: providers,
            artifacts: artifactStore,
            executionProviderId: workspaceProvider.Id,
            prefabRemovalRoute: prefabReview?.Route,
            jobStore: jobStore);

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
}
