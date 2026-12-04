using BDTool.Contracts.Activity;
using BDTool.Contracts.Capabilities;
using BDTool.Presentation.Navigation;
using BDTool.Presentation.ViewModels;

namespace BDTool.Presentation.Modules;

/// <summary>M8 首批八个模块。占位页在后续阶段替换时不需要修改 Shell。</summary>
public static class StandardModules
{
    /// <summary>只给 Activity 页面注入显式工程的只读端口与本构建目录，并按可选端口装配全部实装页。</summary>
    public static IReadOnlyList<IUiModule> Create(
        IActivityQuery? activityQuery = null,
        IReadOnlySet<string>? operationIds = null,
        DesktopModulePorts? ports = null,
        bool includeWorkbench = false)
    {
        var modules = new List<IUiModule>();
        if (includeWorkbench)
        {
            modules.Add(new StandardModule("workbench", "AI Workbench", 5, "内建多模型与 CLI Agent 对话工作台",
                () => new WorkbenchPageViewModel(ports)));
            modules.Add(new StandardModule("models", "Models & Keys", 25, "CC-Switch 模型端点、密钥与 CLI 同步",
                () => new ModelProfilesPageViewModel(ports)));
        }

        modules.AddRange(new IUiModule[]
        {
            new StandardModule("overview", "Overview", 10, "项目与环境概览",
                () => new OverviewPageViewModel(ports)),
            new StandardModule("unity", "Unity", 20, "Editor 状态、Job、构建与 Runtime Trace / Replay",
                () => new UnityPageViewModel(ports)),
            new StandardModule("codex", "Codex", 30, "Skill、Agent Profile、MCP 和配置来源",
                () => new CodexPageViewModel(ports)),
            new StandardModule("operations", "Operations", 40, "操作目录、Schema 和安全执行",
                () => new OperationsPageViewModel(ports)),
            new StandardModule("activity", "Activity", 50, "按关联号查看当前工程的调用摘要",
                () => new ActivityLookupPageViewModel(activityQuery, operationIds ?? new HashSet<string>(StringComparer.Ordinal))),
            new StandardModule("artifacts", "Artifacts", 60, "截图、日志、测试和性能产物",
                () => new ArtifactsPageViewModel(ports)),
            new StandardModule("formation", "Formation", 70, "席位、任务、审核和返工",
                () => new FormationPageViewModel(ports)),
            new StandardModule("settings", "Settings", 80, "项目与桌面设置",
                () => new SettingsPageViewModel(ports))
        });

        return modules;
    }

    private sealed class StandardModule : IUiModule
    {
        private readonly string _subtitle;

        private readonly Func<IPageViewModel>? _createPage;

        public StandardModule(string id, string title, int order, string subtitle, Func<IPageViewModel>? createPage = null)
        {
            Id = id;
            Title = title;
            Order = order;
            _subtitle = subtitle;
            _createPage = createPage;
        }

        public string Id { get; }

        public string Title { get; }

        public int Order { get; }

        public bool IsAvailable(CapabilitySnapshot capabilities) => true;

        public IPageViewModel CreateViewModel() =>
            _createPage?.Invoke() ?? PlaceholderPageViewModel.ComingSoon(Id, Title, _subtitle);
    }
}
