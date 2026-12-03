using System.Collections.ObjectModel;
using System.Globalization;
using BDTool.Contracts.Formation;
using BDTool.Presentation.Commands;
using BDTool.Presentation.Modules;
using BDTool.Presentation.States;

namespace BDTool.Presentation.ViewModels;

public sealed record FormationSummaryRowViewModel(
    string FormationId,
    string Title,
    string StatusText,
    StatusSemantic Semantic,
    int SeatCount,
    int TaskCount);

public sealed record FormationTaskRowViewModel(
    string TaskId,
    string Title,
    string SeatId,
    string StatusText,
    StatusSemantic Semantic);

/// <summary>Formation 实装页：只读查看当前项目的 Formation 席位、任务状态、审核与返工。</summary>
public sealed class FormationPageViewModel : PageViewModelBase, IRefreshablePage
{
    private readonly DesktopModulePorts? _ports;
    private FormationSummaryRowViewModel? _selectedFormation;

    public FormationPageViewModel(DesktopModulePorts? ports = null)
        : base("formation", "Formation", "席位、任务、审核和返工")
    {
        _ports = ports;
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync());
        if (_ports?.FormationService is null || !_ports.ExplicitlyBound)
        {
            SetUnsupported("Formation 服务未绑定", "显式绑定项目路径后查看 .bdtool/state/formations/。");
        }
        else
        {
            State = PageViewState.Ready;
            StateTitle = "Formation 编排列表";
            StateMessage = "选择 Formation 可查看席位与任务状态。";
        }
    }

    public ObservableCollection<FormationSummaryRowViewModel> Formations { get; } = new();
    public ObservableCollection<FormationTaskRowViewModel> Tasks { get; } = new();

    public FormationSummaryRowViewModel? SelectedFormation
    {
        get => _selectedFormation;
        set
        {
            if (SetProperty(ref _selectedFormation, value) && value is not null)
            {
                _ = LoadDetailAsync(value.FormationId);
            }
        }
    }

    public RelayCommand RefreshCommand { get; }

    public async Task RefreshAsync()
    {
        if (_ports?.FormationService is not { } service || !_ports.ExplicitlyBound)
        {
            return;
        }

        State = PageViewState.Loading;
        try
        {
            var res = await service.ListFormationsAsync(CancellationToken.None);
            Formations.Clear();
            Tasks.Clear();
            foreach (var item in res.Data.Formations)
            {
                var sem = StatusSemantics.FromText(item.Status);
                Formations.Add(new FormationSummaryRowViewModel(
                    item.Id,
                    item.Objective,
                    item.Status,
                    sem,
                    item.SeatCount,
                    item.TaskCount));
            }
            State = Formations.Count == 0 ? PageViewState.Empty : PageViewState.Ready;
            StateTitle = Formations.Count == 0 ? "暂无 Formation 记录" : $"共 {Formations.Count} 个 Formation";
            StateMessage = Formations.Count == 0 ? "通过 bdtool formation create 创建多代理编排任务。" : "状态词统一由 StatusSemantics 映射。";
        }
        catch (Exception ex)
        {
            SetError("读取 Formation 列表失败", ex.Message);
        }
    }

    private async Task LoadDetailAsync(string formationId)
    {
        if (_ports?.FormationService is not { } service)
        {
            return;
        }

        try
        {
            var res = await service.GetFormationAsync(formationId, includeReceipts: false, CancellationToken.None);
            Tasks.Clear();
            foreach (var t in res.Data.Tasks)
            {
                Tasks.Add(new FormationTaskRowViewModel(
                    t.Id,
                    t.Title,
                    t.ExecutorSeatId,
                    t.State,
                    StatusSemantics.FromText(t.State)));
            }
        }
        catch (Exception ex)
        {
            SetError("读取 Formation 详情失败", ex.Message);
        }
    }
}
