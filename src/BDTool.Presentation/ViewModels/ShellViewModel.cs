using System.Collections.ObjectModel;
using BDTool.Contracts.Capabilities;
using BDTool.Presentation.Commands;
using BDTool.Presentation.Modules;
using BDTool.Presentation.Navigation;
using BDTool.Presentation.States;

namespace BDTool.Presentation.ViewModels;

public sealed record UiSessionActivityRow(
    string ActivityId,
    string OperationId,
    string StatusText,
    StatusSemantic Semantic,
    string Detail);

public sealed record DiscoveredUnityProjectRow(
    string Title,
    string ProjectPath,
    string UnityVersion,
    bool IsRunning,
    int RunningPid,
    string StatusBadge,
    string PluginsSummary);

/// <summary>
/// 主壳状态：模块、当前页、全局项目摘要、Unity 关联切换面板、UI 会话实时 Activity 抽屉与命令面板。
/// 壳不包含页面业务分支，切换项目与启动 Unity 通过 DesktopModulePorts 委托给组合层。
/// </summary>
public sealed class ShellViewModel : ObservableObject
{
    private DesktopModulePorts? _ports;
    private NavigationItemViewModel? _selectedNavigation;
    private IPageViewModel? _currentPage;
    private bool _isCommandPaletteOpen;
    private bool _isProjectSwitcherOpen;
    private bool _isInspectorOpen = true;
    private bool _isActivityDrawerOpen = true;
    private string _commandSearch = string.Empty;
    private string _projectPath;
    private string _unityStatus;
    private string _providerStatus;
    private string _activeProviderId;
    private string _globalError;
    private string _manualProjectPath;
    private string _discoverySummary = "点击刷新探测本机正在运行的 Unity Editor 与 Hub 最近项目。";
    private DiscoveredUnityProjectRow? _selectedDiscoveredProject;

    public ShellViewModel(
        ModuleRegistry registry,
        CapabilitySnapshot capabilities,
        string projectPath,
        string unityStatus,
        string providerStatus,
        string globalError = "",
        DesktopModulePorts? ports = null)
    {
        _ports = ports;
        _projectPath = projectPath;
        _manualProjectPath = projectPath;
        _unityStatus = unityStatus;
        _providerStatus = providerStatus;
        _activeProviderId = string.IsNullOrWhiteSpace(ports?.ActiveProviderId)
            ? (string.IsNullOrWhiteSpace(providerStatus) ? "akio" : providerStatus)
            : ports.ActiveProviderId;
        _globalError = globalError;

        NavigationItems = new ObservableCollection<NavigationItemViewModel>();
        FilteredNavigationItems = new ObservableCollection<NavigationItemViewModel>();

        ToggleCommandPaletteCommand = new RelayCommand(
            () => IsCommandPaletteOpen = !IsCommandPaletteOpen);
        CloseCommandPaletteCommand = new RelayCommand(() => IsCommandPaletteOpen = false);
        ToggleProjectSwitcherCommand = new RelayCommand(() =>
        {
            IsProjectSwitcherOpen = !IsProjectSwitcherOpen;
            if (IsProjectSwitcherOpen)
            {
                _ = DiscoverProjectsAsync();
            }
        });
        CloseProjectSwitcherCommand = new RelayCommand(() => IsProjectSwitcherOpen = false);
        ToggleInspectorCommand = new RelayCommand(() => IsInspectorOpen = !IsInspectorOpen);
        ToggleActivityDrawerCommand = new RelayCommand(() => IsActivityDrawerOpen = !IsActivityDrawerOpen);
        DiscoverProjectsCommand = new RelayCommand(() => _ = DiscoverProjectsAsync());
        AssociateRunningUnityCommand = new RelayCommand(() => _ = AssociateFirstRunningUnityAsync());
        BrowseProjectCommand = new RelayCommand(() => _ = BrowseAndSwitchProjectAsync());
        SwitchToManualProjectCommand = new RelayCommand(
            () => _ = SwitchProjectAsync(ManualProjectPath, ActiveProviderId),
            () => !string.IsNullOrWhiteSpace(ManualProjectPath) && _ports?.OnSwitchProjectAsync is not null);
        SwitchSelectedProjectCommand = new RelayCommand(
            () =>
            {
                if (SelectedDiscoveredProject is not null)
                {
                    _ = SwitchProjectAsync(SelectedDiscoveredProject.ProjectPath, ActiveProviderId);
                }
            },
            () => SelectedDiscoveredProject is not null && _ports?.OnSwitchProjectAsync is not null);
        ToggleProviderCommand = new RelayCommand(
            () =>
            {
                var next = string.Equals(ActiveProviderId, "official", StringComparison.OrdinalIgnoreCase)
                    ? "akio"
                    : "official";
                _ = SwitchProjectAsync(ProjectPath, next);
            },
            () => _ports?.OnSwitchProjectAsync is not null);
        LaunchUnityCommand = new RelayCommand(
            () => _ = LaunchOrAssociateCurrentUnityAsync(),
            () => _ports?.UnityEnvironment is not null && !string.IsNullOrWhiteSpace(ProjectPath));
        RefreshCommand = new RelayCommand(() =>
        {
            if (CurrentPage is IRefreshablePage refreshable)
            {
                _ = refreshable.RefreshAsync();
            }
        });

        LoadNavigation(registry, capabilities, preferredModuleId: null);
    }

    public ObservableCollection<NavigationItemViewModel> NavigationItems { get; }

    public ObservableCollection<NavigationItemViewModel> FilteredNavigationItems { get; }

    public ObservableCollection<UiSessionActivityRow> SessionActivities { get; } = new();

    public ObservableCollection<DiscoveredUnityProjectRow> DiscoveredProjects { get; } = new();

    public bool HasSessionActivities => SessionActivities.Count > 0;

    public void RecordUiSessionActivity(string activityId, string operationId, string status, string detail)
    {
        var sem = StatusSemantics.FromText(status);
        SessionActivities.Insert(0, new UiSessionActivityRow(activityId, operationId, status, sem, detail));
        OnPropertyChanged(nameof(HasSessionActivities));
    }

    public void RebindRuntime(
        ModuleRegistry registry,
        CapabilitySnapshot capabilities,
        string projectPath,
        string unityStatus,
        string providerStatus,
        DesktopModulePorts? ports = null,
        string globalError = "")
    {
        var previousModuleId = SelectedNavigation?.Id;
        _ports = ports;
        ProjectPath = projectPath;
        ManualProjectPath = projectPath;
        UnityStatus = unityStatus;
        ProviderStatus = providerStatus;
        ActiveProviderId = string.IsNullOrWhiteSpace(ports?.ActiveProviderId) ? providerStatus : ports.ActiveProviderId;
        GlobalError = globalError;
        LoadNavigation(registry, capabilities, previousModuleId);
        RaiseShellCommands();
    }

    private void LoadNavigation(ModuleRegistry registry, CapabilitySnapshot capabilities, string? preferredModuleId)
    {
        NavigationItems.Clear();
        FilteredNavigationItems.Clear();
        foreach (var item in registry.CreateNavigation(capabilities))
        {
            NavigationItems.Add(item);
            FilteredNavigationItems.Add(item);
        }

        if (NavigationItems.Count > 0)
        {
            var match = !string.IsNullOrWhiteSpace(preferredModuleId)
                ? NavigationItems.FirstOrDefault(n => string.Equals(n.Id, preferredModuleId, StringComparison.OrdinalIgnoreCase))
                : null;
            SelectedNavigation = match ?? NavigationItems[0];
        }
    }

    public NavigationItemViewModel? SelectedNavigation
    {
        get => _selectedNavigation;
        set
        {
            if (SetProperty(ref _selectedNavigation, value))
            {
                CurrentPage = value?.Page;
                if (value?.Page is IRefreshablePage refreshable)
                {
                    _ = refreshable.RefreshAsync();
                }
            }
        }
    }

    public IPageViewModel? CurrentPage
    {
        get => _currentPage;
        private set => SetProperty(ref _currentPage, value);
    }

    public bool IsCommandPaletteOpen
    {
        get => _isCommandPaletteOpen;
        set => SetProperty(ref _isCommandPaletteOpen, value);
    }

    public bool IsProjectSwitcherOpen
    {
        get => _isProjectSwitcherOpen;
        set => SetProperty(ref _isProjectSwitcherOpen, value);
    }

    public bool IsInspectorOpen
    {
        get => _isInspectorOpen;
        set => SetProperty(ref _isInspectorOpen, value);
    }

    public bool IsActivityDrawerOpen
    {
        get => _isActivityDrawerOpen;
        set => SetProperty(ref _isActivityDrawerOpen, value);
    }

    public void NavigateToModule(string moduleId, string? activityId = null)
    {
        var match = NavigationItems.FirstOrDefault(n => string.Equals(n.Id, moduleId, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            return;
        }

        SelectedNavigation = match;
        if (!string.IsNullOrWhiteSpace(activityId) && match.Page is ActivityLookupPageViewModel lookup)
        {
            lookup.InvocationId = activityId;
            if (lookup.LookupCommand.CanExecute(null))
            {
                lookup.LookupCommand.Execute(null);
            }
        }
    }

    public string CommandSearch
    {
        get => _commandSearch;
        set
        {
            if (SetProperty(ref _commandSearch, value))
            {
                FilteredNavigationItems.Clear();
                var term = value.Trim();
                foreach (var item in NavigationItems)
                {
                    if (string.IsNullOrEmpty(term)
                        || item.Title.Contains(term, StringComparison.OrdinalIgnoreCase)
                        || item.Id.Contains(term, StringComparison.OrdinalIgnoreCase))
                    {
                        FilteredNavigationItems.Add(item);
                    }
                }
            }
        }
    }

    public string ProjectPath
    {
        get => _projectPath;
        set => SetProperty(ref _projectPath, value);
    }

    public string ManualProjectPath
    {
        get => _manualProjectPath;
        set
        {
            if (SetProperty(ref _manualProjectPath, value))
            {
                SwitchToManualProjectCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string UnityStatus
    {
        get => _unityStatus;
        set => SetProperty(ref _unityStatus, value);
    }

    public string ProviderStatus
    {
        get => _providerStatus;
        set => SetProperty(ref _providerStatus, value);
    }

    public string ActiveProviderId
    {
        get => _activeProviderId;
        set => SetProperty(ref _activeProviderId, value);
    }

    public string GlobalError
    {
        get => _globalError;
        set
        {
            if (SetProperty(ref _globalError, value))
            {
                OnPropertyChanged(nameof(HasGlobalError));
            }
        }
    }

    public string DiscoverySummary
    {
        get => _discoverySummary;
        private set => SetProperty(ref _discoverySummary, value);
    }

    public DiscoveredUnityProjectRow? SelectedDiscoveredProject
    {
        get => _selectedDiscoveredProject;
        set
        {
            if (SetProperty(ref _selectedDiscoveredProject, value))
            {
                if (value is not null)
                {
                    ManualProjectPath = value.ProjectPath;
                }

                SwitchSelectedProjectCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasGlobalError => !string.IsNullOrWhiteSpace(GlobalError);

    public RelayCommand ToggleCommandPaletteCommand { get; }
    public RelayCommand CloseCommandPaletteCommand { get; }
    public RelayCommand ToggleProjectSwitcherCommand { get; }
    public RelayCommand CloseProjectSwitcherCommand { get; }
    public RelayCommand ToggleInspectorCommand { get; }
    public RelayCommand ToggleActivityDrawerCommand { get; }
    public RelayCommand DiscoverProjectsCommand { get; }
    public RelayCommand AssociateRunningUnityCommand { get; }
    public RelayCommand BrowseProjectCommand { get; }
    public RelayCommand SwitchToManualProjectCommand { get; }
    public RelayCommand SwitchSelectedProjectCommand { get; }
    public RelayCommand ToggleProviderCommand { get; }
    public RelayCommand LaunchUnityCommand { get; }
    public RelayCommand RefreshCommand { get; }

    public async Task DiscoverProjectsAsync()
    {
        if (_ports?.UnityEnvironment is not { } env)
        {
            DiscoverySummary = "Unity 环境探测服务未装配。";
            return;
        }

        try
        {
            var res = await env.DiscoverAsync(ProjectPath, includeHubProjects: true, CancellationToken.None);
            var data = res.Data;
            DiscoveredProjects.Clear();

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in data.RunningEditors)
            {
                if (seen.Add(r.ProjectPath))
                {
                    DiscoveredProjects.Add(new DiscoveredUnityProjectRow(
                        string.IsNullOrWhiteSpace(r.ProjectName) ? Path.GetFileName(r.ProjectPath) : r.ProjectName,
                        r.ProjectPath,
                        r.UnityVersion,
                        IsRunning: true,
                        r.ProcessId,
                        $"运行中 PID {r.ProcessId}",
                        r.InstalledPlugins.Count == 0 ? "未装插件" : string.Join(", ", r.InstalledPlugins)));
                }
            }

            foreach (var h in data.HubProjects)
            {
                if (seen.Add(h.ProjectPath))
                {
                    DiscoveredProjects.Add(new DiscoveredUnityProjectRow(
                        h.Title,
                        h.ProjectPath,
                        h.UnityVersion,
                        h.IsRunning,
                        h.RunningPid,
                        h.IsRunning ? $"运行中 PID {h.RunningPid}" : "Hub 最近项目",
                        h.InstalledPlugins.Count == 0 ? string.Empty : string.Join(", ", h.InstalledPlugins)));
                }
            }

            DiscoverySummary = $"检测到 {data.RunningEditors.Count} 个运行中 Unity、{data.HubProjects.Count} 个 Hub 项目、{data.InstalledEditors.Count} 个本机安装版本。";
            var currentRunning = data.RunningEditors.FirstOrDefault(r =>
                string.Equals(r.ProjectPath, ProjectPath, StringComparison.OrdinalIgnoreCase));
            if (currentRunning is not null)
            {
                UnityStatus = $"已运行 PID {currentRunning.ProcessId} ({currentRunning.UnityVersion})";
            }
        }
        catch (Exception ex)
        {
            DiscoverySummary = "探测 Unity 项目失败：" + ex.Message;
        }
    }

    private async Task AssociateFirstRunningUnityAsync()
    {
        await DiscoverProjectsAsync();
        var running = DiscoveredProjects.FirstOrDefault(p => p.IsRunning);
        if (running is null)
        {
            DiscoverySummary = "当前未检测到正在运行的 Unity Editor 实例。";
            return;
        }

        await SwitchProjectAsync(running.ProjectPath, ActiveProviderId);
    }

    private async Task BrowseAndSwitchProjectAsync()
    {
        if (_ports?.OnBrowseProjectFolderAsync is not { } browse)
        {
            return;
        }

        var selected = await browse();
        if (!string.IsNullOrWhiteSpace(selected))
        {
            ManualProjectPath = selected;
            await SwitchProjectAsync(selected, ActiveProviderId);
        }
    }

    private async Task SwitchProjectAsync(string targetPath, string providerId)
    {
        if (_ports?.OnSwitchProjectAsync is not { } switcher || string.IsNullOrWhiteSpace(targetPath))
        {
            return;
        }

        try
        {
            await switcher(targetPath.Trim(), providerId);
            IsProjectSwitcherOpen = false;
            await DiscoverProjectsAsync();
        }
        catch (Exception ex)
        {
            GlobalError = "切换项目失败：" + ex.Message;
        }
    }

    private async Task LaunchOrAssociateCurrentUnityAsync()
    {
        if (_ports?.UnityEnvironment is not { } env || string.IsNullOrWhiteSpace(ProjectPath))
        {
            return;
        }

        try
        {
            var res = await env.LaunchOrAssociateAsync(ProjectPath, string.Empty, dryRun: false, CancellationToken.None);
            DiscoverySummary = res.Data.Message;
            if (res.Status == Contracts.OperationStatus.Completed && res.Data.ProcessId > 0)
            {
                UnityStatus = res.Data.AlreadyRunning
                    ? $"已关联 PID {res.Data.ProcessId}"
                    : $"启动中 PID {res.Data.ProcessId}";
            }
            else if (res.Errors.Count > 0)
            {
                GlobalError = res.Errors[0].Message;
            }
        }
        catch (Exception ex)
        {
            GlobalError = "启动/关联 Unity 失败：" + ex.Message;
        }
    }

    private void RaiseShellCommands()
    {
        SwitchToManualProjectCommand.RaiseCanExecuteChanged();
        SwitchSelectedProjectCommand.RaiseCanExecuteChanged();
        ToggleProviderCommand.RaiseCanExecuteChanged();
        LaunchUnityCommand.RaiseCanExecuteChanged();
    }
}
