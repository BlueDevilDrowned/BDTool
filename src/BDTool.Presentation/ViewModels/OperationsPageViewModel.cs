using System.Collections.ObjectModel;
using System.Globalization;
using BDTool.Application.Serialization;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using BDTool.Presentation.Commands;
using BDTool.Presentation.Modules;
using BDTool.Presentation.States;

namespace BDTool.Presentation.ViewModels;

public sealed record OperationRowViewModel(
    string Id,
    string Milestone,
    string Effect,
    string Availability,
    string Description,
    string InputSchemaJson,
    string ResultSchemaJson,
    string RequiredCapabilitiesText);

/// <summary>Operations 实装页：浏览公共 Catalog、Schema 与能力门禁，并通过 Gateway 受控执行。</summary>
public sealed class OperationsPageViewModel : PageViewModelBase, IRefreshablePage
{
    private readonly DesktopModulePorts? _ports;
    private readonly List<OperationRowViewModel> _allOperations = new();
    private string _searchText = string.Empty;
    private OperationRowViewModel? _selectedOperation;
    private string _inputJsonText = "{}";
    private string _executionSummary = string.Empty;
    private string _executionOutputJson = string.Empty;
    private StatusSemantic _executionSemantic = StatusSemantic.Neutral;

    public OperationsPageViewModel(DesktopModulePorts? ports = null)
        : base("operations", "Operations", "操作目录、Schema 和安全执行")
    {
        _ports = ports;
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync());
        ExecuteCommand = new RelayCommand(() => _ = ExecuteSelectedAsync(), () => CanExecuteSelected());

        if (_ports?.Catalog is null)
        {
            SetEmpty("目录未加载", "绑定 BDToolRuntime 后显示公开操作目录与 Schema。");
        }
        else
        {
            LoadCatalog();
            State = PageViewState.Ready;
            StateTitle = "公共目录已加载";
            StateMessage = string.Create(CultureInfo.InvariantCulture, $"共 {_allOperations.Count} 项操作，全部通过 Gateway 审计。");
        }
    }

    public ObservableCollection<OperationRowViewModel> FilteredOperations { get; } = new();

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                ApplyFilter();
            }
        }
    }

    public OperationRowViewModel? SelectedOperation
    {
        get => _selectedOperation;
        set
        {
            if (SetProperty(ref _selectedOperation, value))
            {
                ExecuteCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string InputJsonText { get => _inputJsonText; set => SetProperty(ref _inputJsonText, value); }
    public string ExecutionSummary { get => _executionSummary; private set => SetProperty(ref _executionSummary, value); }
    public string ExecutionOutputJson { get => _executionOutputJson; private set => SetProperty(ref _executionOutputJson, value); }
    public StatusSemantic ExecutionSemantic { get => _executionSemantic; private set => SetProperty(ref _executionSemantic, value); }

    public RelayCommand RefreshCommand { get; }
    public RelayCommand ExecuteCommand { get; }

    private void LoadCatalog()
    {
        _allOperations.Clear();
        if (_ports?.Catalog is null) return;
        foreach (var op in _ports.Catalog.GetAll())
        {
            _allOperations.Add(new OperationRowViewModel(
                op.Id,
                op.Milestone,
                op.Effect,
                op.Availability,
                op.Description,
                op.InputSchemaJson,
                op.ResultSchemaJson,
                string.Join(", ", op.RequiredCapabilities)));
        }
        ApplyFilter();
        if (FilteredOperations.Count > 0 && SelectedOperation is null)
        {
            SelectedOperation = FilteredOperations[0];
        }
    }

    private void ApplyFilter()
    {
        FilteredOperations.Clear();
        var term = SearchText.Trim();
        foreach (var op in _allOperations)
        {
            if (string.IsNullOrEmpty(term)
                || op.Id.Contains(term, StringComparison.OrdinalIgnoreCase)
                || op.Description.Contains(term, StringComparison.OrdinalIgnoreCase)
                || op.Milestone.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                FilteredOperations.Add(op);
            }
        }
    }

    private bool CanExecuteSelected() =>
        _ports?.ExplicitlyBound == true && _ports.Gateway is not null && SelectedOperation is not null;

    public Task RefreshAsync()
    {
        LoadCatalog();
        return Task.CompletedTask;
    }

    private async Task ExecuteSelectedAsync()
    {
        if (_ports?.Gateway is not { } gateway || SelectedOperation is not { } op)
        {
            return;
        }

        var activityId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        try
        {
            ExecutionSummary = $"正在通过 Gateway 执行 {op.Id}...";
            ExecutionSemantic = StatusSemantic.Running;
            var result = await gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = op.Id,
                    ProjectPath = _ports.ProjectPath,
                    InputJson = string.IsNullOrWhiteSpace(InputJsonText) ? "{}" : InputJsonText
                },
                new ActivityContext
                {
                    ActivityId = activityId,
                    TraceId = activityId,
                    Source = ActivitySources.Desktop
                },
                CancellationToken.None);

            ExecutionSemantic = StatusSemantics.FromOperationStatus(result.Status);
            ExecutionSummary = $"{op.Id} -> {result.Status} (activity={activityId})";
            ExecutionOutputJson = OperationResultJsonSerializer.Serialize(result);
            _ports.OnActivityRecorded?.Invoke(activityId, op.Id, result.Status.ToString(), result.Errors.FirstOrDefault()?.Code ?? "OK");
        }
        catch (Exception ex)
        {
            ExecutionSemantic = StatusSemantic.Failed;
            ExecutionSummary = $"执行失败：{ex.Message}";
        }
    }
}
