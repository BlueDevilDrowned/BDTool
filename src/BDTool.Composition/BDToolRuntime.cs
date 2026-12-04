using BDTool.Contracts.Gateway;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Codex;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Jobs;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Settings;
using BDTool.Contracts.Traces;
using BDTool.Contracts.Unity;
using BDTool.Contracts.Workbench;
using BDTool.Operations.Handlers;

namespace BDTool.Composition;

/// <summary>
/// 组合完成后的应用实例。只暴露应用侧端口，不暴露任何基础设施实现，
/// 保证 CLI 与后续 UI 通过同一入口访问应用。
/// </summary>
public sealed class BDToolRuntime
{
    public BDToolRuntime(
        IOperationCatalog catalog,
        IOperationHandlerRegistry handlers,
        IApplicationGateway gateway,
        IActivityQuery activityQuery,
        IActivityStream activityStream,
        IActivityDiagnosticReport activityDiagnosticReport,
        IArtifactCatalog artifactCatalog,
        IFormationService formation,
        ICodexStatusQuery codexStatus,
        IProjectSettingsStore settings,
        ICapabilityInspector capabilities,
        ICapabilityRegistry capabilityRegistry,
        string projectPath,
        string catalogPath,
        ICodexMcpRegistration? codexMcpRegistration = null,
        IJobStore? jobStore = null,
        ITraceStore? traceStore = null,
        IUnityEnvironmentService? unityEnvironment = null,
        IUnityPackageManagerService? unityPackages = null,
        IUnityProjectSettingsLocalService? unityProjectSettings = null,
        IProjectBootstrapService? bootstrapService = null,
        IModelProfileStore? modelProfiles = null,
        IAgentWorkbenchService? agentWorkbench = null)
    {
        Catalog = catalog;
        Handlers = handlers;
        Gateway = gateway;
        ActivityQuery = activityQuery;
        ActivityStream = activityStream;
        ActivityDiagnosticReport = activityDiagnosticReport;
        ArtifactCatalog = artifactCatalog;
        Formation = formation;
        CodexStatus = codexStatus;
        Settings = settings;
        Capabilities = capabilities;
        CapabilityRegistry = capabilityRegistry;
        ProjectPath = projectPath;
        CatalogPath = catalogPath;
        CodexMcpRegistration = codexMcpRegistration;
        JobStore = jobStore;
        TraceStore = traceStore;
        UnityEnvironment = unityEnvironment;
        UnityPackages = unityPackages;
        UnityProjectSettings = unityProjectSettings;
        BootstrapService = bootstrapService;
        ModelProfiles = modelProfiles;
        AgentWorkbench = agentWorkbench;
    }

    /// <summary>冻结的操作目录快照。</summary>
    public IOperationCatalog Catalog { get; }

    /// <summary>当前构建注册的 M1 Handler 集合。</summary>
    public IOperationHandlerRegistry Handlers { get; }

    /// <summary>表现层唯一执行入口。</summary>
    public IApplicationGateway Gateway { get; }

    /// <summary>
    /// Activity 查询端口。CLI 只通过该端口列出或读取活动记录，
    /// 不直接构造文件存储，也不感知 Provider 品牌。
    /// </summary>
    public IActivityQuery ActivityQuery { get; }

    /// <summary>Activity 实时跟随端口；UI 重连后按 ActivityId 去重。</summary>
    public IActivityStream ActivityStream { get; }

    /// <summary>仅生成固定聚合字段的诊断报告；输出位置由调用入口处理。</summary>
    public IActivityDiagnosticReport ActivityDiagnosticReport { get; }

    /// <summary>Artifacts 只读目录端口；写入能力只留在 Application OperationContext。</summary>
    public IArtifactCatalog ArtifactCatalog { get; }

    /// <summary>M7 Formation 服务；CLI 经组合根访问，不直接依赖 Orchestration。</summary>
    public IFormationService Formation { get; }

    /// <summary>
    /// Codex 文件态查询端口。只读取项目内 Skill、Agent Profile 与 MCP 配置，
    /// 不修改宿主配置；结果中的宿主加载状态固定为 Unverified。
    /// </summary>
    public ICodexStatusQuery CodexStatus { get; }

    /// <summary>项目级 MCP 受控注册端口；不访问宿主信任或用户级设置。</summary>
    public ICodexMcpRegistration? CodexMcpRegistration { get; }

    /// <summary>项目级白名单设置端口；不访问 Codex 宿主配置。</summary>
    public IProjectSettingsStore Settings { get; }

    /// <summary>页面能力快照入口；表现层不直接读取 Provider。</summary>
    public ICapabilityInspector Capabilities { get; }

    /// <summary>M9.1 只读能力注册表；执行仍必须通过 Gateway。</summary>
    public ICapabilityRegistry CapabilityRegistry { get; }

    /// <summary>解析后的项目路径。</summary>
    public string ProjectPath { get; }

    /// <summary>实际使用的操作目录路径，用于诊断。</summary>
    public string CatalogPath { get; }

    /// <summary>项目持久化 Job 存储端口（只读查询与治理经 Gateway）。</summary>
    public IJobStore? JobStore { get; }

    /// <summary>项目持久化 Trace 会话存储端口。</summary>
    public ITraceStore? TraceStore { get; }

    /// <summary>Unity 安装、运行实例与项目关联服务端口。</summary>
    public IUnityEnvironmentService? UnityEnvironment { get; }

    /// <summary>Unity UPM 包与插件管理端口。</summary>
    public IUnityPackageManagerService? UnityPackages { get; }

    /// <summary>Unity ProjectSettings 本地读写服务端口。</summary>
    public IUnityProjectSettingsLocalService? UnityProjectSettings { get; }

    /// <summary>项目一键初始化端口。</summary>
    public IProjectBootstrapService? BootstrapService { get; }

    /// <summary>CC-Switch 模型端点与加密密钥管理端口。</summary>
    public IModelProfileStore? ModelProfiles { get; }

    /// <summary>内建多后端 AI 对话工作台服务。</summary>
    public IAgentWorkbenchService? AgentWorkbench { get; }
}
