using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Codex;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Jobs;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Settings;
using BDTool.Contracts.Traces;
using BDTool.Presentation.Navigation;

namespace BDTool.Presentation.Modules;

/// <summary>Desktop 各实装页所需的受控应用端口集合；不接触 Provider 私有实现。</summary>
public sealed class DesktopModulePorts
{
    public string ProjectPath { get; init; } = string.Empty;

    public bool ExplicitlyBound { get; init; }

    public IApplicationGateway? Gateway { get; init; }

    public IOperationCatalog? Catalog { get; init; }

    public ICapabilityRegistry? CapabilityRegistry { get; init; }

    public IArtifactCatalog? ArtifactCatalog { get; init; }

    public IFormationService? FormationService { get; init; }

    public ICodexStatusQuery? CodexStatusQuery { get; init; }

    public IProjectSettingsStore? SettingsStore { get; init; }

    public IJobStore? JobStore { get; init; }

    public ITraceStore? TraceStore { get; init; }

    public Action<string>? OnThemeChanged { get; init; }

    public Action<string, string, string, string>? OnActivityRecorded { get; init; }
}

/// <summary>支持 F5 或页面按钮刷新的页面契约。</summary>
public interface IRefreshablePage : IPageViewModel
{
    Task RefreshAsync();
}
