using BDTool.Contracts.Activity;
using BDTool.Contracts.Capabilities;
using BDTool.Presentation.Navigation;
using BDTool.Presentation.ViewModels;

namespace BDTool.Presentation.Modules;

/// <summary>M8 首批八个模块。占位页在后续阶段替换时不需要修改 Shell。</summary>
public static class StandardModules
{
    /// <summary>只给 Activity 页面注入显式工程的只读端口与本构建目录，不让其他模块共享历史记录。</summary>
    public static IReadOnlyList<IUiModule> Create(
        IActivityQuery? activityQuery = null, IReadOnlySet<string>? operationIds = null) => new IUiModule[]
    {
        new StandardModule("overview", "Overview", 10, "项目与环境概览"),
        new StandardModule("unity", "Unity", 20, "Editor 状态、诊断和操作验收"),
        new StandardModule("codex", "Codex", 30, "Skill、Agent Profile、MCP 和配置来源"),
        new StandardModule("operations", "Operations", 40, "操作目录、Schema 和安全执行"),
        new StandardModule("activity", "Activity", 50, "按关联号查看当前工程的调用摘要",
            () => new ActivityLookupPageViewModel(activityQuery, operationIds ?? new HashSet<string>(StringComparer.Ordinal))),
        new StandardModule("artifacts", "Artifacts", 60, "截图、日志、测试和性能产物"),
        new StandardModule("formation", "Formation", 70, "席位、任务、审核和返工"),
        new StandardModule("settings", "Settings", 80, "项目与桌面设置")
    };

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
