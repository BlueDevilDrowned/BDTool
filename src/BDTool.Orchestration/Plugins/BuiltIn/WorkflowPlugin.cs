using BDTool.Contracts.Plugins;
using BDTool.Orchestration.Workflow;

namespace BDTool.Orchestration.Plugins.BuiltIn;

/// <summary>
/// 确定性工作流插件（bdtool.workflow）：
/// 提供 /plugins/bdtool.workflow/workflows* 路由，将编排工作流从 Formation 解耦独立运行。
/// </summary>
public sealed class WorkflowPlugin : IWorkbenchPlugin
{
    public const string PluginId = "bdtool.workflow";

    public PluginManifest Manifest { get; } = new()
    {
        Id = PluginId,
        Name = "确定性工作流引擎",
        Version = "1.0.0",
        Description = "提供 Plan/Execute/Gate/Review、Unity 安全变更、只读审批与 GitWorktree 并行隔离编码等确定性工作流。",
        Author = "BDTool",
        Category = PluginCategories.Collaboration,
        CoreRequired = false,
        DefaultEnabled = true,
        Icon = "git-merge",
        Permissions = new List<string> { "workspace.read", "workspace.apply", "sessions.orchestrate", "ui.slot" },
        Slots = new List<string> { "sidebar.nav", "modals", "inspector.tabs" },
        SourceKind = PluginSourceKinds.BuiltIn
    };

    public Task<PluginRouteResult?> TryHandleAsync(PluginHttpContext context, CancellationToken cancellationToken) =>
        WorkflowHostBridge.TryHandleRouteAsync(context, context.SubParts, cancellationToken);
}
