using System.Globalization;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Jobs;
using BDTool.Contracts.Traces;
using BDTool.Presentation.Commands;
using BDTool.Presentation.Modules;
using BDTool.Presentation.States;

namespace BDTool.Presentation.ViewModels;

/// <summary>Overview 实装页：汇总项目绑定、能力矩阵分布、Artifact/Job/Trace 计数。</summary>
public sealed class OverviewPageViewModel : PageViewModelBase, IRefreshablePage
{
    private readonly DesktopModulePorts? _ports;
    private string _projectPath = string.Empty;
    private string _bindingStatus = "未显式绑定项目";
    private int _availableCount;
    private int _unverifiedCount;
    private int _unsupportedCount;
    private int _plannedCount;
    private int _operationCount;
    private int _jobCount;
    private int _traceCount;
    private int _artifactCount;

    public OverviewPageViewModel(DesktopModulePorts? ports = null)
        : base("overview", "Overview", "项目与环境概览")
    {
        _ports = ports;
        _projectPath = ports?.ProjectPath ?? string.Empty;
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync());

        if (_ports is null)
        {
            SetEmpty("等待项目绑定", "通过显式项目路径启动 Desktop 以加载能力、Job 与 Artifact 统计。");
        }
        else
        {
            _bindingStatus = _ports.ExplicitlyBound ? "已显式绑定项目" : "当前工作目录上下文";
            LoadSyncSummary();
            State = PageViewState.Ready;
            StateTitle = "项目概览就绪";
            StateMessage = "已加载目录、能力快照与本地持久化索引摘要。";
        }
    }

    public string ProjectPath { get => _projectPath; private set => SetProperty(ref _projectPath, value); }
    public string BindingStatus { get => _bindingStatus; private set => SetProperty(ref _bindingStatus, value); }
    public int AvailableCount { get => _availableCount; private set => SetProperty(ref _availableCount, value); }
    public int UnverifiedCount { get => _unverifiedCount; private set => SetProperty(ref _unverifiedCount, value); }
    public int UnsupportedCount { get => _unsupportedCount; private set => SetProperty(ref _unsupportedCount, value); }
    public int PlannedCount { get => _plannedCount; private set => SetProperty(ref _plannedCount, value); }
    public int OperationCount { get => _operationCount; private set => SetProperty(ref _operationCount, value); }
    public int JobCount { get => _jobCount; private set => SetProperty(ref _jobCount, value); }
    public int TraceCount { get => _traceCount; private set => SetProperty(ref _traceCount, value); }
    public int ArtifactCount { get => _artifactCount; private set => SetProperty(ref _artifactCount, value); }

    public RelayCommand RefreshCommand { get; }

    private void LoadSyncSummary()
    {
        if (_ports?.Catalog is { } catalog)
        {
            OperationCount = catalog.GetAll().Count;
        }
        if (_ports?.CapabilityRegistry is { } registry)
        {
            var all = registry.List(new CapabilityQuery());
            AvailableCount = all.Count(c => string.Equals(c.Status, CapabilityStatuses.Available, StringComparison.Ordinal));
            UnverifiedCount = all.Count(c => string.Equals(c.Status, CapabilityStatuses.Unverified, StringComparison.Ordinal));
            UnsupportedCount = all.Count(c => string.Equals(c.Status, CapabilityStatuses.Unsupported, StringComparison.Ordinal));
            PlannedCount = all.Count(c => string.Equals(c.Status, CapabilityStatuses.Planned, StringComparison.Ordinal));
        }
    }

    public async Task RefreshAsync()
    {
        if (_ports is null)
        {
            return;
        }

        State = PageViewState.Loading;
        StateTitle = "正在刷新项目概览";
        StateMessage = string.Empty;

        try
        {
            LoadSyncSummary();
            if (_ports.ExplicitlyBound)
            {
                if (_ports.JobStore is { } jobStore)
                {
                    var jobs = await jobStore.QueryAsync(new JobQuery { Limit = 1 }, CancellationToken.None);
                    JobCount = jobs.Total;
                }
                if (_ports.TraceStore is { } traceStore)
                {
                    var traces = await traceStore.QuerySessionsAsync(new TraceSessionQuery { Limit = 1 }, CancellationToken.None);
                    TraceCount = traces.Total;
                }
                if (_ports.ArtifactCatalog is { } artifacts)
                {
                    var page = await artifacts.QueryAsync(new ArtifactQuery { Limit = 1 }, CancellationToken.None);
                    ArtifactCount = page.TotalCount;
                }
            }

            State = PageViewState.Ready;
            StateTitle = "项目概览就绪";
            StateMessage = string.Create(
                CultureInfo.InvariantCulture,
                $"操作 {OperationCount} 项 | Job {JobCount} | Trace {TraceCount} | Artifact {ArtifactCount}");
        }
        catch (Exception ex)
        {
            SetError("概览加载失败", ex.Message);
        }
    }
}
