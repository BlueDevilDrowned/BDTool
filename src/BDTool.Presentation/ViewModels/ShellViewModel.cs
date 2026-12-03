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

/// <summary>
/// 主壳状态：模块、当前页、全局项目摘要、UI 会话实时 Activity 抽屉与命令面板。壳不包含页面业务分支。
/// </summary>
public sealed class ShellViewModel : ObservableObject
{
    private NavigationItemViewModel? _selectedNavigation;
    private IPageViewModel? _currentPage;
    private bool _isCommandPaletteOpen;
    private string _commandSearch = string.Empty;
    private string _projectPath;
    private string _unityStatus;
    private string _providerStatus;
    private string _globalError;

    public ShellViewModel(
        ModuleRegistry registry,
        CapabilitySnapshot capabilities,
        string projectPath,
        string unityStatus,
        string providerStatus,
        string globalError = "")
    {
        NavigationItems = registry.CreateNavigation(capabilities);
        FilteredNavigationItems = new ObservableCollection<NavigationItemViewModel>(NavigationItems);
        _projectPath = projectPath;
        _unityStatus = unityStatus;
        _providerStatus = providerStatus;
        _globalError = globalError;
        ToggleCommandPaletteCommand = new RelayCommand(
            () => IsCommandPaletteOpen = !IsCommandPaletteOpen);
        CloseCommandPaletteCommand = new RelayCommand(() => IsCommandPaletteOpen = false);
        RefreshCommand = new RelayCommand(() =>
        {
            if (CurrentPage is IRefreshablePage refreshable)
            {
                _ = refreshable.RefreshAsync();
            }
        });
        if (NavigationItems.Count > 0)
        {
            SelectedNavigation = NavigationItems[0];
        }
    }

    public IReadOnlyList<NavigationItemViewModel> NavigationItems { get; }

    public ObservableCollection<NavigationItemViewModel> FilteredNavigationItems { get; }

    public ObservableCollection<UiSessionActivityRow> SessionActivities { get; } = new();

    public bool HasSessionActivities => SessionActivities.Count > 0;

    public void RecordUiSessionActivity(string activityId, string operationId, string status, string detail)
    {
        var sem = StatusSemantics.FromText(status);
        SessionActivities.Insert(0, new UiSessionActivityRow(activityId, operationId, status, sem, detail));
        OnPropertyChanged(nameof(HasSessionActivities));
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

    public bool HasGlobalError => !string.IsNullOrWhiteSpace(GlobalError);

    public RelayCommand ToggleCommandPaletteCommand { get; }

    public RelayCommand CloseCommandPaletteCommand { get; }

    public RelayCommand RefreshCommand { get; }
}
