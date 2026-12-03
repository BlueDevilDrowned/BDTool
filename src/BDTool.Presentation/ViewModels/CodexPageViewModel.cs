using System.Collections.ObjectModel;
using BDTool.Contracts.Codex;
using BDTool.Presentation.Commands;
using BDTool.Presentation.Modules;
using BDTool.Presentation.States;

namespace BDTool.Presentation.ViewModels;

public sealed record CodexSkillRowViewModel(string Name, bool ManagedByBdtool, bool HasSkillFile, string Checksum);
public sealed record CodexAgentRowViewModel(string Name, bool ManagedByBdtool, bool HasRequiredFields);
public sealed record CodexMcpRowViewModel(string Format, string State, string FilePath);

/// <summary>Codex 实装页：只读展示项目级 Skill、Agent Profile 与 MCP 配置状态，宿主加载状态始终标注 Unverified。</summary>
public sealed class CodexPageViewModel : PageViewModelBase, IRefreshablePage
{
    private readonly DesktopModulePorts? _ports;
    private string _hostLoadState = CodexHostLoadStates.Unverified;
    private string _skillsRootPath = string.Empty;
    private string _agentsRootPath = string.Empty;

    public CodexPageViewModel(DesktopModulePorts? ports = null)
        : base("codex", "Codex", "Skill、Agent Profile、MCP 与配置来源")
    {
        _ports = ports;
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync());
        if (_ports?.CodexStatusQuery is null || !_ports.ExplicitlyBound)
        {
            SetUnsupported("Codex 项目查询未绑定", "显式绑定项目路径后读取 .codex / .agents 文件态；宿主加载状态保持 Unverified。");
        }
        else
        {
            State = PageViewState.Ready;
            StateTitle = "Codex 项目文件态";
            StateMessage = "宿主进程实际加载状态保持 Unverified，只展示项目磁盘配置。";
        }
    }

    public string HostLoadState { get => _hostLoadState; private set => SetProperty(ref _hostLoadState, value); }
    public string SkillsRootPath { get => _skillsRootPath; private set => SetProperty(ref _skillsRootPath, value); }
    public string AgentsRootPath { get => _agentsRootPath; private set => SetProperty(ref _agentsRootPath, value); }
    public ObservableCollection<CodexSkillRowViewModel> Skills { get; } = new();
    public ObservableCollection<CodexAgentRowViewModel> AgentProfiles { get; } = new();
    public ObservableCollection<CodexMcpRowViewModel> McpConfigurations { get; } = new();
    public ObservableCollection<string> Diagnostics { get; } = new();
    public RelayCommand RefreshCommand { get; }

    public async Task RefreshAsync()
    {
        if (_ports?.CodexStatusQuery is not { } query || !_ports.ExplicitlyBound)
        {
            return;
        }

        State = PageViewState.Loading;
        try
        {
            var res = await query.GetStatusAsync(CancellationToken.None);
            var data = res.Data;
            HostLoadState = string.IsNullOrWhiteSpace(data.HostLoadState) ? CodexHostLoadStates.Unverified : data.HostLoadState;
            SkillsRootPath = data.SkillsRootPath;
            AgentsRootPath = data.AgentsRootPath;

            Skills.Clear();
            foreach (var s in data.Skills)
            {
                Skills.Add(new CodexSkillRowViewModel(s.Name, s.ManagedByBdtool, s.HasSkillFile, s.ManagedChecksum));
            }
            AgentProfiles.Clear();
            foreach (var a in data.AgentProfiles)
            {
                AgentProfiles.Add(new CodexAgentRowViewModel(a.Name, a.ManagedByBdtool, a.HasName && a.HasDescription && a.HasDeveloperInstructions));
            }
            McpConfigurations.Clear();
            foreach (var m in data.McpConfigurations)
            {
                McpConfigurations.Add(new CodexMcpRowViewModel(m.Format, m.ParseState, m.FilePath));
            }
            Diagnostics.Clear();
            foreach (var d in data.Diagnostics)
            {
                Diagnostics.Add($"[{d.Severity}] {d.Code}: {d.Message}");
            }

            State = PageViewState.Ready;
            StateTitle = $"Codex 文件态（宿主状态：{HostLoadState}）";
            StateMessage = $"Skills: {Skills.Count} | Agents: {AgentProfiles.Count} | MCP 配置: {McpConfigurations.Count}";
        }
        catch (Exception ex)
        {
            SetError("读取 Codex 文件态失败", ex.Message);
        }
    }
}
