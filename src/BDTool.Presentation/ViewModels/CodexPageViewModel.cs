using System.Collections.ObjectModel;
using System.Globalization;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Codex;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Presentation.Commands;
using BDTool.Presentation.Modules;
using BDTool.Presentation.States;

namespace BDTool.Presentation.ViewModels;

public sealed record CodexSkillRowViewModel(string Name, bool ManagedByBdtool, bool HasSkillFile, string Checksum);
public sealed record CodexAgentRowViewModel(string Name, bool ManagedByBdtool, bool HasRequiredFields);
public sealed record CodexMcpRowViewModel(string Format, string State, string FilePath);

/// <summary>
/// Codex 实装页：展示项目级 Skill、Agent Profile 与 MCP 配置状态，并提供一键安装、
/// 受控注册 .codex/config.toml / .mcp.json 及 project.bootstrap 初始化能力。
/// 宿主加载状态始终诚实标注 Unverified。
/// </summary>
public sealed class CodexPageViewModel : PageViewModelBase, IRefreshablePage
{
    private readonly DesktopModulePorts? _ports;
    private string _hostLoadState = CodexHostLoadStates.Unverified;
    private string _skillsRootPath = string.Empty;
    private string _agentsRootPath = string.Empty;
    private string _actionFeedback = string.Empty;

    public CodexPageViewModel(DesktopModulePorts? ports = null)
        : base("codex", "Codex", "Skill、Agent Profile、MCP 与一键项目初始化")
    {
        _ports = ports;
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync());
        InstallSkillsCommand = new RelayCommand(() => _ = RunCodexActionAsync("skills"), () => CanRunAction());
        InstallAgentsCommand = new RelayCommand(() => _ = RunCodexActionAsync("agents"), () => CanRunAction());
        SetupCodexMcpCommand = new RelayCommand(() => _ = RunCodexActionAsync("codex-mcp"), () => CanRunAction());
        SetupMcpJsonCommand = new RelayCommand(() => _ = RunCodexActionAsync("mcp-json"), () => CanRunAction());
        BootstrapProjectCommand = new RelayCommand(() => _ = RunBootstrapAsync(), () => _ports?.ExplicitlyBound == true && _ports.Gateway is not null);

        if (_ports?.CodexStatusQuery is null || !_ports.ExplicitlyBound)
        {
            SetUnsupported("Codex 项目查询未绑定", "显式绑定项目路径后读取 .codex / .agents 文件态并支持一键初始化。");
        }
        else
        {
            State = PageViewState.Ready;
            StateTitle = "Codex 项目文件态";
            StateMessage = "宿主进程实际加载状态保持 Unverified，可在此直接安装 Skills / Agents / MCP。";
        }
    }

    public string HostLoadState { get => _hostLoadState; private set => SetProperty(ref _hostLoadState, value); }
    public string SkillsRootPath { get => _skillsRootPath; private set => SetProperty(ref _skillsRootPath, value); }
    public string AgentsRootPath { get => _agentsRootPath; private set => SetProperty(ref _agentsRootPath, value); }
    public string ActionFeedback { get => _actionFeedback; private set => SetProperty(ref _actionFeedback, value); }
    public ObservableCollection<CodexSkillRowViewModel> Skills { get; } = new();
    public ObservableCollection<CodexAgentRowViewModel> AgentProfiles { get; } = new();
    public ObservableCollection<CodexMcpRowViewModel> McpConfigurations { get; } = new();
    public ObservableCollection<string> Diagnostics { get; } = new();

    public RelayCommand RefreshCommand { get; }
    public RelayCommand InstallSkillsCommand { get; }
    public RelayCommand InstallAgentsCommand { get; }
    public RelayCommand SetupCodexMcpCommand { get; }
    public RelayCommand SetupMcpJsonCommand { get; }
    public RelayCommand BootstrapProjectCommand { get; }

    private bool CanRunAction() => _ports?.ExplicitlyBound == true && _ports.OnCodexActionAsync is not null;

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

    private async Task RunCodexActionAsync(string action)
    {
        if (_ports?.OnCodexActionAsync is not { } handler)
        {
            return;
        }

        try
        {
            ActionFeedback = $"正在执行 {action}...";
            ActionFeedback = await handler(action);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ActionFeedback = $"{action} 失败：{ex.Message}";
        }
    }

    private async Task RunBootstrapAsync()
    {
        if (_ports?.Gateway is not { } gateway || !_ports.ExplicitlyBound)
        {
            return;
        }

        var activityId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        try
        {
            ActionFeedback = "正在一键初始化项目（Unity 插件 + Skills + Agents + MCP）...";
            var res = await gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = CapabilityIds.ProjectBootstrap,
                    ProjectPath = _ports.ProjectPath,
                    InputJson = "{\"provider\":\"both\",\"sourceMode\":\"auto\",\"dryRun\":false}"
                },
                new ActivityContext
                {
                    ActivityId = activityId,
                    TraceId = activityId,
                    Source = ActivitySources.Desktop
                },
                CancellationToken.None);

            _ports.OnActivityRecorded?.Invoke(activityId, CapabilityIds.ProjectBootstrap, res.Status.ToString(), res.Errors.FirstOrDefault()?.Code ?? "OK");
            ActionFeedback = res is OperationResult<ProjectBootstrapData> boot
                ? boot.Data.Summary
                : $"{CapabilityIds.ProjectBootstrap} -> {res.Status}";
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ActionFeedback = "Bootstrap 执行失败：" + ex.Message;
        }
    }
}
