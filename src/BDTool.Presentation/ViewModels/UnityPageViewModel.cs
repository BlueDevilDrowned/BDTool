using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Jobs;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Traces;
using BDTool.Presentation.Commands;
using BDTool.Presentation.Modules;
using BDTool.Presentation.States;

namespace BDTool.Presentation.ViewModels;

public sealed record JobRowViewModel(
    string JobId,
    string OperationId,
    string ProviderId,
    string StatusText,
    StatusSemantic Semantic,
    string Summary,
    string UpdatedAt);

public sealed record TraceSessionRowViewModel(
    string SessionId,
    string Name,
    string Status,
    string UnityVersion,
    string ProviderId,
    int EventsCount,
    int SnapshotsCount,
    bool LimitReached,
    string StopReason,
    string CreatedAt);

public sealed record TraceEventRowViewModel(
    int Sequence,
    long ElapsedMs,
    string Kind,
    string Summary,
    string Severity,
    int ConsoleErrors,
    int SceneObjectCount);

public sealed record TraceSnapshotRowViewModel(
    string SnapshotId,
    string BreakpointName,
    string ActiveScene,
    bool IsPlaying,
    int ConsoleErrors,
    string PerformanceSummary);

/// <summary>Unity 实装页：Editor 能力诊断、持久化 Job 列表，以及 M14 配置驱动 Runtime Trace / Replay。</summary>
public sealed class UnityPageViewModel : PageViewModelBase, IRefreshablePage
{
    private readonly DesktopModulePorts? _ports;
    private TraceSessionRowViewModel? _selectedTraceSession;
    private string _baselineSessionId = string.Empty;
    private string _candidateSessionId = string.Empty;
    private string _traceWindowSeconds = "1.5";
    private string _traceMaxEvents = "8";
    private string _traceMaxSnapshots = "3";
    private string _actionFeedback = string.Empty;
    private string _compareSummary = string.Empty;
    private string _environmentCompareDetail = string.Empty;

    public UnityPageViewModel(DesktopModulePorts? ports = null)
        : base("unity", "Unity", "Editor 诊断、持久化 Job 与 Runtime Trace / Replay")
    {
        _ports = ports;
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync());
        RunTraceCaptureCommand = new RelayCommand(() => _ = RunGatewayActionAsync(
            CapabilityIds.UnityTraceSession,
            BuildTraceSessionInput()), () => CanInvokeGateway());
        RunTraceReplayCommand = new RelayCommand(() => _ = RunGatewayActionAsync(
            CapabilityIds.UnityTraceReplay,
            JsonSerializer.Serialize(new { baselineSessionId = BaselineSessionId.Trim() })),
            () => CanInvokeGateway() && !string.IsNullOrWhiteSpace(BaselineSessionId));
        CompareTracesCommand = new RelayCommand(() => _ = RunGatewayActionAsync(
            CapabilityIds.UnityTraceCompare,
            JsonSerializer.Serialize(new { baselineSessionId = BaselineSessionId.Trim(), candidateSessionId = CandidateSessionId.Trim() })),
            () => CanInvokeGateway() && !string.IsNullOrWhiteSpace(BaselineSessionId) && !string.IsNullOrWhiteSpace(CandidateSessionId));
        RunBuildValidateDryRunCommand = new RelayCommand(() => _ = RunGatewayActionAsync(
            CapabilityIds.UnityBuildValidate,
            "{\"dryRun\":true}"), () => CanInvokeGateway());

        if (_ports is null)
        {
            SetEmpty("未绑定项目或 Editor", "显式绑定项目后可查看 Editor Job 与 Runtime Trace / Replay 记录。");
        }
        else
        {
            State = PageViewState.Ready;
            StateTitle = "Unity 与 Trace 工作区就绪";
            StateMessage = "点击刷新读取最新 Job 与 Trace 会话。";
        }
    }

    public ObservableCollection<JobRowViewModel> Jobs { get; } = new();
    public ObservableCollection<TraceSessionRowViewModel> TraceSessions { get; } = new();
    public ObservableCollection<TraceEventRowViewModel> SelectedEvents { get; } = new();
    public ObservableCollection<TraceSnapshotRowViewModel> SelectedSnapshots { get; } = new();

    public TraceSessionRowViewModel? SelectedTraceSession
    {
        get => _selectedTraceSession;
        set
        {
            if (SetProperty(ref _selectedTraceSession, value))
            {
                if (value is not null)
                {
                    if (string.IsNullOrWhiteSpace(BaselineSessionId))
                    {
                        BaselineSessionId = value.SessionId;
                    }
                    else
                    {
                        CandidateSessionId = value.SessionId;
                    }
                    _ = LoadTraceDetailsAsync(value.SessionId);
                }
            }
        }
    }

    public string BaselineSessionId
    {
        get => _baselineSessionId;
        set
        {
            if (SetProperty(ref _baselineSessionId, value))
            {
                RunTraceReplayCommand.RaiseCanExecuteChanged();
                CompareTracesCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string CandidateSessionId
    {
        get => _candidateSessionId;
        set
        {
            if (SetProperty(ref _candidateSessionId, value))
            {
                CompareTracesCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string TraceWindowSeconds { get => _traceWindowSeconds; set => SetProperty(ref _traceWindowSeconds, value); }
    public string TraceMaxEvents { get => _traceMaxEvents; set => SetProperty(ref _traceMaxEvents, value); }
    public string TraceMaxSnapshots { get => _traceMaxSnapshots; set => SetProperty(ref _traceMaxSnapshots, value); }
    public string ActionFeedback { get => _actionFeedback; private set => SetProperty(ref _actionFeedback, value); }
    public string CompareSummary { get => _compareSummary; private set => SetProperty(ref _compareSummary, value); }
    public string EnvironmentCompareDetail { get => _environmentCompareDetail; private set => SetProperty(ref _environmentCompareDetail, value); }

    public RelayCommand RefreshCommand { get; }
    public RelayCommand RunTraceCaptureCommand { get; }
    public RelayCommand RunTraceReplayCommand { get; }
    public RelayCommand CompareTracesCommand { get; }
    public RelayCommand RunBuildValidateDryRunCommand { get; }

    private bool CanInvokeGateway() => _ports?.ExplicitlyBound == true && _ports.Gateway is not null;

    private string BuildTraceSessionInput()
    {
        var window = double.TryParse(TraceWindowSeconds, NumberStyles.Float, CultureInfo.InvariantCulture, out var w) ? Math.Clamp(w, 0.2, 60.0) : 1.5;
        var maxEv = int.TryParse(TraceMaxEvents, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ev) ? Math.Clamp(ev, 1, 200) : 8;
        var maxSn = int.TryParse(TraceMaxSnapshots, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sn) ? Math.Clamp(sn, 1, 50) : 3;
        return JsonSerializer.Serialize(new
        {
            name = "desktop-trace",
            mode = "capture",
            timeWindowSeconds = window,
            sampleIntervalMs = 250,
            maxEvents = maxEv,
            maxSnapshots = maxSn
        });
    }

    public async Task RefreshAsync()
    {
        if (_ports is null)
        {
            return;
        }

        State = PageViewState.Loading;
        StateTitle = "正在读取 Job 与 Trace 会话";
        StateMessage = string.Empty;

        try
        {
            if (_ports.ExplicitlyBound && _ports.JobStore is { } jobStore)
            {
                var page = await jobStore.QueryAsync(new JobQuery { Limit = 50 }, CancellationToken.None);
                Jobs.Clear();
                foreach (var job in page.Jobs)
                {
                    var semantic = StatusSemantics.FromOperationStatus(job.Status);
                    Jobs.Add(new JobRowViewModel(
                        job.JobId,
                        job.OperationId,
                        job.ProviderId,
                        StatusSemantics.ToDisplayText(semantic),
                        semantic,
                        job.Summary,
                        job.UpdatedAtUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)));
                }
            }
            else
            {
                Jobs.Clear();
            }

            if (_ports.ExplicitlyBound && _ports.TraceStore is { } traceStore)
            {
                var tracePage = await traceStore.QuerySessionsAsync(new TraceSessionQuery { Limit = 50 }, CancellationToken.None);
                TraceSessions.Clear();
                foreach (var s in tracePage.Sessions)
                {
                    TraceSessions.Add(new TraceSessionRowViewModel(
                        s.SessionId,
                        s.Name,
                        s.Status,
                        s.UnityVersion,
                        s.ProviderId,
                        s.EventsCount,
                        s.SnapshotsCount,
                        s.LimitReached,
                        s.StopReason,
                        s.CreatedAtUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)));
                }
            }
            else
            {
                TraceSessions.Clear();
            }

            State = PageViewState.Ready;
            StateTitle = "Unity 与 Trace 数据已更新";
            StateMessage = string.Create(CultureInfo.InvariantCulture, $"已加载 {Jobs.Count} 个 Job 与 {TraceSessions.Count} 个 Trace 会话。");
        }
        catch (Exception ex)
        {
            SetError("读取 Unity/Trace 状态失败", ex.Message);
        }
    }

    private async Task LoadTraceDetailsAsync(string sessionId)
    {
        if (_ports?.TraceStore is not { } traceStore)
        {
            return;
        }

        try
        {
            var record = await traceStore.TryGetSessionAsync(sessionId, CancellationToken.None);
            SelectedEvents.Clear();
            SelectedSnapshots.Clear();
            if (record is null) return;

            foreach (var ev in record.Events)
            {
                SelectedEvents.Add(new TraceEventRowViewModel(ev.Sequence, ev.ElapsedMs, ev.Kind, ev.Summary, ev.Severity, ev.ConsoleErrors, ev.SceneObjectCount));
            }
            foreach (var snap in record.Snapshots)
            {
                SelectedSnapshots.Add(new TraceSnapshotRowViewModel(snap.SnapshotId, snap.BreakpointName, snap.ActiveScene, snap.IsPlaying, snap.ConsoleErrorCount, snap.PerformanceSummary));
            }
        }
        catch (Exception ex)
        {
            ActionFeedback = "读取 Trace 详情失败：" + ex.Message;
        }
    }

    private async Task RunGatewayActionAsync(string operationId, string inputJson)
    {
        if (_ports?.Gateway is not { } gateway)
        {
            return;
        }

        var activityId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        try
        {
            ActionFeedback = $"正在执行 {operationId}...";
            var result = await gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = operationId,
                    ProjectPath = _ports.ProjectPath,
                    InputJson = inputJson
                },
                new ActivityContext
                {
                    ActivityId = activityId,
                    TraceId = activityId,
                    Source = ActivitySources.Desktop
                },
                CancellationToken.None);

            _ports.OnActivityRecorded?.Invoke(activityId, operationId, result.Status.ToString(), result.Errors.FirstOrDefault()?.Code ?? "OK");
            ActionFeedback = $"{operationId} -> {result.Status} (activity={activityId})";
            if (result is OperationResult<UnityTraceCompareData> cmp)
            {
                CompareSummary = cmp.Data.Message;
                EnvironmentCompareDetail = cmp.Data.EnvironmentMatched
                    ? "环境指纹一致"
                    : string.Join("; ", cmp.Data.EnvironmentMismatches);
            }
            else if (result is OperationResult<UnityTraceReplayData> rep)
            {
                CompareSummary = rep.Data.Message;
                EnvironmentCompareDetail = rep.Data.EnvironmentMatched
                    ? "回放环境一致"
                    : string.Join("; ", rep.Data.EnvironmentMismatches);
            }
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ActionFeedback = $"{operationId} 执行异常：{ex.Message}";
        }
    }
}
