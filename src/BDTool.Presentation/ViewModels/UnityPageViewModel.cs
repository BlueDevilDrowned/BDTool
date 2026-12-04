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
using BDTool.Contracts.Unity;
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

public sealed record UnityPluginStatusRow(
    string PackageName,
    string Role,
    bool Installed,
    string StatusText,
    StatusSemantic Semantic,
    string ReferenceText);

/// <summary>
/// Unity 实装页：Editor 自动关联与启动、UPM 插件包安装配置、Player/BuildSettings 读写、
/// 持久化 Job 列表，以及 M14 配置驱动 Runtime Trace / Replay。
/// </summary>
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
    private string _unityVersionSummary = "未识别";
    private string _runningEditorSummary = "未检测到运行中的 Unity Editor";
    private string _companyName = string.Empty;
    private string _productName = string.Empty;
    private string _bundleVersion = string.Empty;
    private string _buildScenesSummary = string.Empty;
    private string _customPackageName = string.Empty;
    private string _customPackageReference = string.Empty;

    public UnityPageViewModel(DesktopModulePorts? ports = null)
        : base("unity", "Unity", "Editor 关联、插件安装、项目配置、Job 与 Runtime Trace / Replay")
    {
        _ports = ports;
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync());
        LaunchOrAssociateEditorCommand = new RelayCommand(
            () => _ = RunGatewayActionAsync(CapabilityIds.UnityEditorLaunch, "{\"dryRun\":false}"),
            () => CanInvokeGateway());
        SetupAllPluginsCommand = new RelayCommand(
            () => _ = RunGatewayActionAsync(CapabilityIds.UnityPluginSetup, "{\"provider\":\"both\",\"sourceMode\":\"auto\",\"dryRun\":false}"),
            () => CanInvokeGateway());
        SetupOfficialPluginsCommand = new RelayCommand(
            () => _ = RunGatewayActionAsync(CapabilityIds.UnityPluginSetup, "{\"provider\":\"official\",\"sourceMode\":\"auto\",\"dryRun\":false}"),
            () => CanInvokeGateway());
        SetupAkioPluginsCommand = new RelayCommand(
            () => _ = RunGatewayActionAsync(CapabilityIds.UnityPluginSetup, "{\"provider\":\"akio\",\"sourceMode\":\"auto\",\"dryRun\":false}"),
            () => CanInvokeGateway());
        SetupPluginsDryRunCommand = new RelayCommand(
            () => _ = RunGatewayActionAsync(CapabilityIds.UnityPluginSetup, "{\"provider\":\"both\",\"sourceMode\":\"auto\",\"dryRun\":true}"),
            () => CanInvokeGateway());
        InstallCustomPackageCommand = new RelayCommand(
            () => _ = RunGatewayActionAsync(
                CapabilityIds.UnityPackageInstall,
                JsonSerializer.Serialize(new
                {
                    packageName = CustomPackageName.Trim(),
                    versionOrReference = CustomPackageReference.Trim(),
                    sourceMode = "auto",
                    dryRun = false
                })),
            () => CanInvokeGateway() && !string.IsNullOrWhiteSpace(CustomPackageName));
        ReadProjectSettingsCommand = new RelayCommand(
            () => _ = ReadSettingsAsync(),
            () => CanInvokeGateway());
        SavePlayerSettingsCommand = new RelayCommand(
            () => _ = RunGatewayActionAsync(
                CapabilityIds.UnityProjectSettings,
                JsonSerializer.Serialize(new
                {
                    action = "set_player",
                    dryRun = false,
                    companyName = CompanyName,
                    productName = ProductName,
                    bundleVersion = BundleVersion
                })),
            () => CanInvokeGateway());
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
            SetEmpty("未绑定项目或 Editor", "显式绑定项目后可配置 Unity 插件、ProjectSettings 与 Trace / Replay。");
        }
        else
        {
            State = PageViewState.Ready;
            StateTitle = "Unity 工作区就绪";
            StateMessage = "点击刷新读取 Unity 实例、插件状态、项目配置、Job 与 Trace 会话。";
        }
    }

    public ObservableCollection<UnityPluginStatusRow> Plugins { get; } = new();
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

    public string UnityVersionSummary { get => _unityVersionSummary; private set => SetProperty(ref _unityVersionSummary, value); }
    public string RunningEditorSummary { get => _runningEditorSummary; private set => SetProperty(ref _runningEditorSummary, value); }
    public string CompanyName { get => _companyName; set => SetProperty(ref _companyName, value); }
    public string ProductName { get => _productName; set => SetProperty(ref _productName, value); }
    public string BundleVersion { get => _bundleVersion; set => SetProperty(ref _bundleVersion, value); }
    public string BuildScenesSummary { get => _buildScenesSummary; private set => SetProperty(ref _buildScenesSummary, value); }
    public string CustomPackageName
    {
        get => _customPackageName;
        set
        {
            if (SetProperty(ref _customPackageName, value))
            {
                InstallCustomPackageCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string CustomPackageReference { get => _customPackageReference; set => SetProperty(ref _customPackageReference, value); }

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
    public RelayCommand LaunchOrAssociateEditorCommand { get; }
    public RelayCommand SetupAllPluginsCommand { get; }
    public RelayCommand SetupOfficialPluginsCommand { get; }
    public RelayCommand SetupAkioPluginsCommand { get; }
    public RelayCommand SetupPluginsDryRunCommand { get; }
    public RelayCommand InstallCustomPackageCommand { get; }
    public RelayCommand ReadProjectSettingsCommand { get; }
    public RelayCommand SavePlayerSettingsCommand { get; }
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
        StateTitle = "正在读取 Unity 实例、插件状态与 Trace 会话";
        StateMessage = string.Empty;

        try
        {
            if (_ports.UnityEnvironment is { } env)
            {
                var discover = await env.DiscoverAsync(_ports.ProjectPath, includeHubProjects: false, CancellationToken.None);
                UnityVersionSummary = string.IsNullOrWhiteSpace(discover.Data.CurrentProjectUnityVersion)
                    ? $"未知（本机已安装 {discover.Data.InstalledEditors.Count} 个 Unity）"
                    : discover.Data.CurrentProjectUnityVersion;
                var match = discover.Data.RunningEditors.FirstOrDefault(r =>
                    string.Equals(r.ProjectPath, _ports.ProjectPath.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));
                RunningEditorSummary = match is not null
                    ? $"运行中 PID {match.ProcessId}（Official={(match.OfficialPipelineConnected ? match.OfficialPort.ToString(CultureInfo.InvariantCulture) : "off")}, Akio={(match.AkioBridgeConnected ? match.AkioPort.ToString(CultureInfo.InvariantCulture) : "off")}）"
                    : discover.Data.RunningEditors.Count > 0
                        ? $"本机共有 {discover.Data.RunningEditors.Count} 个其他 Unity 实例运行中"
                        : "当前项目未打开 Unity Editor";
            }

            if (_ports.ExplicitlyBound && _ports.UnityPackages is { } packages)
            {
                var pkgRes = await packages.ListAsync(_ports.ProjectPath, CancellationToken.None);
                Plugins.Clear();
                if (pkgRes.Status == OperationStatus.Completed)
                {
                    foreach (var p in pkgRes.Data.Plugins)
                    {
                        var sem = p.Installed
                            ? StatusSemantic.Success
                            : p.LocalSourceAvailable ? StatusSemantic.Warning : StatusSemantic.Failed;
                        var text = p.Installed
                            ? "已安装"
                            : p.LocalSourceAvailable ? "待安装(本地包可用)" : "未安装";
                        Plugins.Add(new UnityPluginStatusRow(
                            p.PackageName,
                            p.Role,
                            p.Installed,
                            text,
                            sem,
                            string.IsNullOrWhiteSpace(p.DeclaredReference) ? p.LocalSourcePath : p.DeclaredReference));
                    }
                }
            }
            else
            {
                Plugins.Clear();
            }

            if (_ports.ExplicitlyBound && _ports.Gateway is not null)
            {
                await ReadSettingsAsync(silent: true);
            }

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
            StateTitle = "Unity 与配置状态已更新";
            StateMessage = string.Create(
                CultureInfo.InvariantCulture,
                $"插件项 {Plugins.Count} | Jobs {Jobs.Count} | Traces {TraceSessions.Count}");
        }
        catch (Exception ex)
        {
            SetError("读取 Unity/Trace 状态失败", ex.Message);
        }
    }

    private async Task ReadSettingsAsync(bool silent = false)
    {
        if (_ports?.Gateway is not { } gateway || !_ports.ExplicitlyBound)
        {
            return;
        }

        try
        {
            var activityId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
            var res = await gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = CapabilityIds.UnityProjectSettings,
                    ProjectPath = _ports.ProjectPath,
                    InputJson = "{\"action\":\"get\",\"preferEditor\":false}"
                },
                new ActivityContext { ActivityId = activityId, TraceId = activityId, Source = ActivitySources.Desktop },
                CancellationToken.None);

            if (res is OperationResult<UnityProjectSettingsData> settingsRes && res.Status == OperationStatus.Completed)
            {
                CompanyName = settingsRes.Data.CompanyName;
                ProductName = settingsRes.Data.ProductName;
                BundleVersion = settingsRes.Data.BundleVersion;
                BuildScenesSummary = settingsRes.Data.BuildScenes.Count == 0
                    ? "BuildSettings 暂无场景"
                    : string.Join(" | ", settingsRes.Data.BuildScenes.Select(s => $"{s.Path} ({(s.Enabled ? "启用" : "禁用")})"));
                if (!silent)
                {
                    ActionFeedback = "已读取 ProjectSettings。";
                }
            }
        }
        catch (Exception ex)
        {
            if (!silent)
            {
                ActionFeedback = "读取 ProjectSettings 失败：" + ex.Message;
            }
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
            else if (result is OperationResult<UnityPluginSetupData> setup)
            {
                ActionFeedback = setup.Data.Message;
            }
            else if (result is OperationResult<UnityPackageChangeData> pkgChange)
            {
                ActionFeedback = pkgChange.Data.Message;
            }
            else if (result is OperationResult<UnityProjectSettingsData> settings)
            {
                ActionFeedback = settings.Data.Message;
            }
            else if (result is OperationResult<UnityEditorLaunchData> launch)
            {
                ActionFeedback = launch.Data.Message;
            }

            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ActionFeedback = $"{operationId} 执行异常：{ex.Message}";
        }
    }
}
