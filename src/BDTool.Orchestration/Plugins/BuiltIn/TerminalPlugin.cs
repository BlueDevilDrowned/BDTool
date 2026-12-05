using BDTool.Contracts.Plugins;

namespace BDTool.Orchestration.Plugins.BuiltIn;

/// <summary>Windows ConPTY 内置终端插件（bdtool.terminal）。</summary>
public sealed class TerminalPlugin : IWorkbenchPlugin
{
    public const string PluginId = "bdtool.terminal";

    public PluginManifest Manifest { get; } = new()
    {
        Id = PluginId,
        Name = "ConPTY 内置终端",
        Version = "1.0.0",
        Description = "基于 Windows ConPTY 与 xterm.js 的工作区多标签交互式终端抽屉。",
        Author = "BDTool",
        Category = PluginCategories.Tools,
        CoreRequired = false,
        DefaultEnabled = true,
        Icon = "terminal-square",
        Permissions = new List<string> { "process.spawn", "workspace.read", "workspace.write", "ui.slot" },
        Slots = new List<string> { "header.actions", "drawers", "contextMenu.contributions" },
        SourceKind = PluginSourceKinds.BuiltIn
    };

    public Task<PluginRouteResult?> TryHandleAsync(PluginHttpContext context, CancellationToken cancellationToken) =>
        Task.FromResult<PluginRouteResult?>(null);
}
