using BDTool.Contracts.Plugins;

namespace BDTool.Orchestration.Plugins.BuiltIn;

/// <summary>Git Diff 工作区变更检视插件（bdtool.git）。</summary>
public sealed class GitDiffPlugin : IWorkbenchPlugin
{
    public const string PluginId = "bdtool.git";

    public PluginManifest Manifest { get; } = new()
    {
        Id = PluginId,
        Name = "Git 变更与差异检视",
        Version = "1.0.0",
        Description = "实时追踪分支与提交图谱（Git Graph）、已暂存/未暂存/未跟踪文件变更，并在右侧检视栏渲染统一 Diff 视图。",
        Author = "BDTool",
        Category = PluginCategories.Tools,
        CoreRequired = false,
        DefaultEnabled = true,
        Icon = "git-branch",
        Permissions = new List<string> { "workspace.read", "ui.slot" },
        Slots = new List<string> { "inspector.tabs", "contextMenu.contributions" },
        SourceKind = PluginSourceKinds.BuiltIn
    };

    public Task<PluginRouteResult?> TryHandleAsync(PluginHttpContext context, CancellationToken cancellationToken) =>
        Task.FromResult<PluginRouteResult?>(null);
}
