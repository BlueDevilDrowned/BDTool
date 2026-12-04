using System.Collections.ObjectModel;
using BDTool.Contracts.Workbench;
using BDTool.Presentation.Commands;
using BDTool.Presentation.Modules;
using BDTool.Presentation.States;

namespace BDTool.Presentation.ViewModels;

public sealed class WorkbenchToolCallViewModel : ObservableObject
{
    private string _status;
    private string _resultSummary;
    private string _activityId;
    private string _errorCode;

    public WorkbenchToolCallViewModel(
        string callId,
        string toolName,
        string argumentsJson,
        bool isMutating,
        string status,
        string resultSummary,
        string activityId,
        string errorCode,
        Action<string>? openActivity)
    {
        CallId = callId;
        ToolName = toolName;
        ArgumentsJson = argumentsJson;
        IsMutating = isMutating;
        _status = status;
        _resultSummary = resultSummary;
        _activityId = activityId;
        _errorCode = errorCode;
        OpenActivityCommand = new RelayCommand(
            () => openActivity?.Invoke(ActivityId),
            () => !string.IsNullOrWhiteSpace(ActivityId) && openActivity is not null);
    }

    public string CallId { get; }
    public string ToolName { get; }
    public string ArgumentsJson { get; }
    public bool IsMutating { get; }
    public RelayCommand OpenActivityCommand { get; }

    public string Status { get => _status; set => SetProperty(ref _status, value); }
    public string ResultSummary { get => _resultSummary; set => SetProperty(ref _resultSummary, value); }
    public string ErrorCode { get => _errorCode; set => SetProperty(ref _errorCode, value); }

    public string ActivityId
    {
        get => _activityId;
        set
        {
            if (SetProperty(ref _activityId, value))
            {
                OnPropertyChanged(nameof(HasActivityId));
                OpenActivityCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasActivityId => !string.IsNullOrWhiteSpace(ActivityId);
}

public sealed class WorkbenchMessageViewModel : ObservableObject
{
    private string _content;
    private string _reasoningContent;
    private string _errorMessage;

    public WorkbenchMessageViewModel(
        string messageId,
        string role,
        string content,
        string reasoningContent,
        string headerLabel,
        string errorMessage)
    {
        MessageId = messageId;
        Role = role;
        _content = content;
        _reasoningContent = reasoningContent;
        HeaderLabel = headerLabel;
        _errorMessage = errorMessage;
    }

    public string MessageId { get; }
    public string Role { get; }
    public string HeaderLabel { get; }
    public bool IsUser => string.Equals(Role, "user", StringComparison.OrdinalIgnoreCase);
    public bool IsAssistant => !IsUser;

    public string Content
    {
        get => _content;
        set => SetProperty(ref _content, value);
    }

    public string ReasoningContent
    {
        get => _reasoningContent;
        set
        {
            if (SetProperty(ref _reasoningContent, value))
            {
                OnPropertyChanged(nameof(HasReasoning));
            }
        }
    }

    public bool HasReasoning => !string.IsNullOrWhiteSpace(ReasoningContent);

    public string ErrorMessage
    {
        get => _errorMessage;
        set
        {
            if (SetProperty(ref _errorMessage, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public ObservableCollection<WorkbenchToolCallViewModel> ToolCalls { get; } = new();
}

public sealed record WorkbenchSessionRowViewModel(
    string SessionId,
    string Title,
    string BackendId,
    string ProfileId,
    DateTimeOffset UpdatedAtUtc)
{
    public string UpdatedText => UpdatedAtUtc.ToLocalTime().ToString("MM-dd HH:mm");
}

/// <summary>
/// Stage 9 内建多后端 AI 对话工作台 ViewModel：
/// 支持 Direct LLM API（CC-Switch 模型/Key）与 Codex/Claude/ACP CLI 双轨对话、流式输出、工具卡片与写审批。
/// </summary>
public sealed class WorkbenchPageViewModel : PageViewModelBase, IRefreshablePage
{
    private readonly DesktopModulePorts? _ports;
    private readonly SynchronizationContext? _uiContext;
    private CancellationTokenSource? _turnCts;
    private TaskCompletionSource<bool>? _pendingApprovalTcs;
    private WorkbenchSessionRowViewModel? _selectedSession;
    private AgentBackendDescriptor? _selectedBackend;
    private ModelProfile? _selectedModelProfile;
    private AgentPermissionMode _selectedPermissionMode = AgentPermissionMode.ConfirmWrites;
    private string _inputPrompt = string.Empty;
    private string _referencedAssetsText = string.Empty;
    private string _statusMessage = "就绪：选择模型配置档或 CLI 后端，直接对话执行 Unity 与工作区任务。";
    private StatusSemantic _statusSemantic = StatusSemantic.Neutral;
    private bool _isStreaming;
    private bool _hasPendingApproval;
    private string _pendingApprovalSummary = string.Empty;

    public WorkbenchPageViewModel(DesktopModulePorts? ports)
        : base("workbench", "AI Workbench", "多模型 / CLI Agent 对话工作台与 Unity 实时协作")
    {
        _ports = ports;
        _uiContext = SynchronizationContext.Current;

        RefreshCommand = new RelayCommand(() => _ = RefreshAsync());
        NewSessionCommand = new RelayCommand(CreateNewSession, () => !IsStreaming && _ports?.AgentWorkbench is not null);
        DeleteSessionCommand = new RelayCommand(DeleteSelectedSession, () => !IsStreaming && SelectedSession is not null && _ports?.AgentWorkbench is not null);
        SendTurnCommand = new RelayCommand(
            () => _ = SendTurnAsync(),
            () => !IsStreaming && !string.IsNullOrWhiteSpace(InputPrompt) && _ports?.AgentWorkbench is not null);
        CancelTurnCommand = new RelayCommand(() => _turnCts?.Cancel(), () => IsStreaming);
        ApprovePendingToolCommand = new RelayCommand(() => ResolvePendingApproval(true), () => HasPendingApproval);
        DenyPendingToolCommand = new RelayCommand(() => ResolvePendingApproval(false), () => HasPendingApproval);
        OpenModelsPageCommand = new RelayCommand(
            () => _ports?.OnNavigateToModule?.Invoke("models", null),
            () => _ports?.OnNavigateToModule is not null);
        QuickPromptInspectCommand = new RelayCommand(() =>
        {
            InputPrompt = "检查当前 Unity 工程状态、编辑器连接与最近编译日志摘要。";
        });
        QuickPromptAuthorScriptCommand = new RelayCommand(() =>
        {
            InputPrompt = "创建一个简单的旋转演示 MonoBehaviour 脚本并触发重编译验证无报错。";
        });
        QuickPromptFindAssetsCommand = new RelayCommand(() =>
        {
            InputPrompt = "检索当前 Unity 项目中的全部 C# 脚本和 Prefab 资产并总结结构。";
        });

        Messages.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasMessages));
            OnPropertyChanged(nameof(HasNoMessages));
        };

        LoadWorkbenchState();
    }

    public ObservableCollection<WorkbenchSessionRowViewModel> Sessions { get; } = new();
    public ObservableCollection<WorkbenchMessageViewModel> Messages { get; } = new();
    public ObservableCollection<AgentBackendDescriptor> Backends { get; } = new();
    public ObservableCollection<ModelProfile> ModelProfiles { get; } = new();

    public IReadOnlyList<AgentPermissionMode> PermissionModes { get; } = Enum.GetValues<AgentPermissionMode>();

    public WorkbenchSessionRowViewModel? SelectedSession
    {
        get => _selectedSession;
        set
        {
            if (SetProperty(ref _selectedSession, value))
            {
                LoadSelectedSessionMessages();
                DeleteSessionCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public AgentBackendDescriptor? SelectedBackend
    {
        get => _selectedBackend;
        set => SetProperty(ref _selectedBackend, value);
    }

    public ModelProfile? SelectedModelProfile
    {
        get => _selectedModelProfile;
        set
        {
            if (SetProperty(ref _selectedModelProfile, value) && value is not null && _ports?.ModelProfiles is not null)
            {
                try
                {
                    if (!value.IsActive)
                    {
                        _ports.ModelProfiles.SetActiveProfile(value.Id);
                    }
                }
                catch
                {
                    // 切换激活模型失败时保留当前 UI 选中状态，待发送时报告错误。
                }
            }
        }
    }

    public AgentPermissionMode SelectedPermissionMode
    {
        get => _selectedPermissionMode;
        set => SetProperty(ref _selectedPermissionMode, value);
    }

    public string InputPrompt
    {
        get => _inputPrompt;
        set
        {
            if (SetProperty(ref _inputPrompt, value))
            {
                SendTurnCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string ReferencedAssetsText
    {
        get => _referencedAssetsText;
        set => SetProperty(ref _referencedAssetsText, value);
    }

    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }
    public StatusSemantic StatusSemantic { get => _statusSemantic; private set => SetProperty(ref _statusSemantic, value); }

    public bool IsStreaming
    {
        get => _isStreaming;
        private set
        {
            if (SetProperty(ref _isStreaming, value))
            {
                SendTurnCommand.RaiseCanExecuteChanged();
                CancelTurnCommand.RaiseCanExecuteChanged();
                NewSessionCommand.RaiseCanExecuteChanged();
                DeleteSessionCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasPendingApproval
    {
        get => _hasPendingApproval;
        private set
        {
            if (SetProperty(ref _hasPendingApproval, value))
            {
                ApprovePendingToolCommand.RaiseCanExecuteChanged();
                DenyPendingToolCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string PendingApprovalSummary { get => _pendingApprovalSummary; private set => SetProperty(ref _pendingApprovalSummary, value); }

    public RelayCommand RefreshCommand { get; }
    public RelayCommand NewSessionCommand { get; }
    public RelayCommand DeleteSessionCommand { get; }
    public RelayCommand SendTurnCommand { get; }
    public RelayCommand CancelTurnCommand { get; }
    public RelayCommand ApprovePendingToolCommand { get; }
    public RelayCommand DenyPendingToolCommand { get; }
    public RelayCommand OpenModelsPageCommand { get; }
    public RelayCommand QuickPromptInspectCommand { get; }
    public RelayCommand QuickPromptAuthorScriptCommand { get; }
    public RelayCommand QuickPromptFindAssetsCommand { get; }

    public bool HasMessages => Messages.Count > 0;
    public bool HasNoMessages => Messages.Count == 0;

    public Task RefreshAsync()
    {
        LoadWorkbenchState();
        return Task.CompletedTask;
    }

    private void LoadWorkbenchState()
    {
        if (_ports?.AgentWorkbench is null)
        {
            State = PageViewState.Unsupported;
            StatusMessage = "AI 工作台服务未就绪。";
            StatusSemantic = StatusSemantic.Unsupported;
            return;
        }

        State = PageViewState.Ready;
        var prevBackendId = SelectedBackend?.Id;
        var prevSessionId = SelectedSession?.SessionId;

        Backends.Clear();
        foreach (var b in _ports.AgentWorkbench.ListBackends())
        {
            Backends.Add(b);
        }

        SelectedBackend = Backends.FirstOrDefault(b => string.Equals(b.Id, prevBackendId, StringComparison.Ordinal))
            ?? Backends.FirstOrDefault(b => b.Available)
            ?? Backends.FirstOrDefault();

        ModelProfiles.Clear();
        if (_ports.ModelProfiles is not null)
        {
            foreach (var p in _ports.ModelProfiles.ListProfiles())
            {
                ModelProfiles.Add(p);
            }

            SelectedModelProfile = ModelProfiles.FirstOrDefault(p => p.IsActive) ?? ModelProfiles.FirstOrDefault();
        }

        Sessions.Clear();
        if (!string.IsNullOrWhiteSpace(_ports.ProjectPath))
        {
            foreach (var s in _ports.AgentWorkbench.ListSessions(_ports.ProjectPath))
            {
                Sessions.Add(new WorkbenchSessionRowViewModel(s.SessionId, s.Title, s.BackendId, s.ProfileId, s.UpdatedAtUtc));
            }
        }

        SelectedSession = Sessions.FirstOrDefault(s => string.Equals(s.SessionId, prevSessionId, StringComparison.Ordinal))
            ?? Sessions.FirstOrDefault();
        if (SelectedSession is null)
        {
            Messages.Clear();
        }
    }

    private void LoadSelectedSessionMessages()
    {
        Messages.Clear();
        if (_ports?.AgentWorkbench is null || SelectedSession is null || string.IsNullOrWhiteSpace(_ports.ProjectPath))
        {
            return;
        }

        var full = _ports.AgentWorkbench.GetSession(_ports.ProjectPath, SelectedSession.SessionId);
        if (full is null)
        {
            return;
        }

        foreach (var m in full.Messages)
        {
            var header = string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase)
                ? "You"
                : $"{m.BackendId}" + (string.IsNullOrWhiteSpace(m.ModelId) ? string.Empty : $" · {m.ModelId}");
            var vm = new WorkbenchMessageViewModel(m.MessageId, m.Role, m.Content, m.ReasoningContent, header, m.ErrorMessage);
            foreach (var tc in m.ToolCalls)
            {
                vm.ToolCalls.Add(new WorkbenchToolCallViewModel(
                    tc.CallId,
                    tc.ToolName,
                    tc.ArgumentsJson,
                    tc.IsMutating,
                    tc.Status,
                    tc.ResultSummary,
                    tc.ActivityId,
                    tc.ErrorCode,
                    NavigateToActivity));
            }

            Messages.Add(vm);
        }
    }

    private void CreateNewSession()
    {
        if (_ports?.AgentWorkbench is null || string.IsNullOrWhiteSpace(_ports.ProjectPath))
        {
            return;
        }

        var created = _ports.AgentWorkbench.CreateSession(
            _ports.ProjectPath,
            $"对话 {Sessions.Count + 1}",
            SelectedBackend?.Id,
            SelectedModelProfile?.Id,
            SelectedPermissionMode);
        LoadWorkbenchState();
        SelectedSession = Sessions.FirstOrDefault(s => s.SessionId == created.SessionId);
        StatusMessage = $"已新建会话：{created.Title}";
        StatusSemantic = StatusSemantic.Neutral;
    }

    private void DeleteSelectedSession()
    {
        if (_ports?.AgentWorkbench is null || SelectedSession is null || string.IsNullOrWhiteSpace(_ports.ProjectPath))
        {
            return;
        }

        if (_ports.AgentWorkbench.DeleteSession(_ports.ProjectPath, SelectedSession.SessionId))
        {
            LoadWorkbenchState();
            StatusMessage = "已删除会话。";
            StatusSemantic = StatusSemantic.Neutral;
        }
    }

    private async Task SendTurnAsync()
    {
        if (_ports?.AgentWorkbench is null || IsStreaming || string.IsNullOrWhiteSpace(InputPrompt))
        {
            return;
        }

        var prompt = InputPrompt.Trim();
        InputPrompt = string.Empty;

        var sessionId = SelectedSession?.SessionId;
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            var created = _ports.AgentWorkbench.CreateSession(
                _ports.ProjectPath,
                prompt.Length > 28 ? prompt[..28] + "…" : prompt,
                SelectedBackend?.Id,
                SelectedModelProfile?.Id,
                SelectedPermissionMode);
            sessionId = created.SessionId;
            LoadWorkbenchState();
            SelectedSession = Sessions.FirstOrDefault(s => s.SessionId == sessionId);
        }

        var userMsg = new WorkbenchMessageViewModel(
            Guid.NewGuid().ToString("N"),
            "user",
            prompt,
            string.Empty,
            "You",
            string.Empty);
        var assistantHeader = SelectedBackend?.DisplayName ?? "Assistant";
        if (SelectedModelProfile is not null)
        {
            assistantHeader += $" · {SelectedModelProfile.ModelId}";
        }

        var assistantMsg = new WorkbenchMessageViewModel(
            Guid.NewGuid().ToString("N"),
            "assistant",
            string.Empty,
            string.Empty,
            assistantHeader,
            string.Empty);

        Messages.Add(userMsg);
        Messages.Add(assistantMsg);

        var refs = ReferencedAssetsText
            .Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        _turnCts = new CancellationTokenSource();
        IsStreaming = true;
        StatusSemantic = StatusSemantic.Running;
        StatusMessage = "AI 正在思考并按需调用 BDTool...";

        try
        {
            var updated = await _ports.AgentWorkbench.RunTurnAsync(
                new AgentTurnRequest
                {
                    SessionId = sessionId!,
                    ProjectPath = _ports.ProjectPath,
                    Prompt = prompt,
                    BackendId = SelectedBackend?.Id ?? "direct-model",
                    ProfileId = SelectedModelProfile?.Id ?? string.Empty,
                    PermissionMode = SelectedPermissionMode,
                    ReferencedAssets = refs,
                    ActiveProviderId = _ports.ActiveProviderId
                },
                ev => DispatchToUi(() => ApplyStreamEvent(ev, assistantMsg)),
                (tool, ct) => RequestApprovalAsync(tool, ct),
                _turnCts.Token);

            LoadWorkbenchState();
            SelectedSession = Sessions.FirstOrDefault(s => s.SessionId == updated.SessionId);
            StatusSemantic = StatusSemantic.Success;
            StatusMessage = "本轮对话已完成。";
        }
        catch (OperationCanceledException)
        {
            assistantMsg.ErrorMessage = "已取消本轮生成。";
            StatusSemantic = StatusSemantic.Warning;
            StatusMessage = "已取消本轮对话。";
        }
        catch (Exception ex)
        {
            assistantMsg.ErrorMessage = ex.Message;
            StatusSemantic = StatusSemantic.Failed;
            StatusMessage = ex.Message;
        }
        finally
        {
            HasPendingApproval = false;
            _pendingApprovalTcs = null;
            _turnCts?.Dispose();
            _turnCts = null;
            IsStreaming = false;
        }
    }

    private void ApplyStreamEvent(AgentStreamEvent ev, WorkbenchMessageViewModel assistantMsg)
    {
        switch (ev.Kind)
        {
            case AgentStreamEventKind.Status when !string.IsNullOrWhiteSpace(ev.Text):
                StatusMessage = ev.Text;
                break;
            case AgentStreamEventKind.TextDelta:
                assistantMsg.Content += ev.Text;
                break;
            case AgentStreamEventKind.ReasoningDelta:
                assistantMsg.ReasoningContent += ev.Text;
                break;
            case AgentStreamEventKind.ToolCallStarted when ev.ToolCall is not null:
                assistantMsg.ToolCalls.Add(new WorkbenchToolCallViewModel(
                    ev.ToolCall.CallId,
                    ev.ToolCall.ToolName,
                    ev.ToolCall.ArgumentsJson,
                    ev.ToolCall.IsMutating,
                    ev.ToolCall.Status,
                    ev.ToolCall.ResultSummary,
                    ev.ToolCall.ActivityId,
                    ev.ToolCall.ErrorCode,
                    NavigateToActivity));
                break;
            case AgentStreamEventKind.ToolCallFinished when ev.ToolCall is not null:
                var existing = assistantMsg.ToolCalls.FirstOrDefault(t => string.Equals(t.CallId, ev.ToolCall.CallId, StringComparison.Ordinal));
                if (existing is not null)
                {
                    existing.Status = ev.ToolCall.Status;
                    existing.ResultSummary = ev.ToolCall.ResultSummary;
                    existing.ActivityId = ev.ToolCall.ActivityId;
                    existing.ErrorCode = ev.ToolCall.ErrorCode;
                }
                else
                {
                    assistantMsg.ToolCalls.Add(new WorkbenchToolCallViewModel(
                        ev.ToolCall.CallId,
                        ev.ToolCall.ToolName,
                        ev.ToolCall.ArgumentsJson,
                        ev.ToolCall.IsMutating,
                        ev.ToolCall.Status,
                        ev.ToolCall.ResultSummary,
                        ev.ToolCall.ActivityId,
                        ev.ToolCall.ErrorCode,
                        NavigateToActivity));
                }

                if (!string.IsNullOrWhiteSpace(ev.ToolCall.ActivityId))
                {
                    _ports?.OnActivityRecorded?.Invoke(
                        ev.ToolCall.ActivityId,
                        ev.ToolCall.ToolName,
                        ev.ToolCall.Status,
                        ev.ToolCall.ResultSummary);
                }

                break;
            case AgentStreamEventKind.Failed when !string.IsNullOrWhiteSpace(ev.ErrorMessage):
                assistantMsg.ErrorMessage = ev.ErrorMessage;
                break;
        }
    }

    private async Task<bool> RequestApprovalAsync(AgentToolCallRecord tool, CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
        DispatchToUi(() =>
        {
            _pendingApprovalTcs = tcs;
            PendingApprovalSummary = $"AI 请求执行写入操作：{tool.ToolName}（参数：{tool.ArgumentsJson}）";
            HasPendingApproval = true;
            StatusSemantic = StatusSemantic.Warning;
            StatusMessage = $"等待确认写入：{tool.ToolName}";
        });

        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            DispatchToUi(() =>
            {
                HasPendingApproval = false;
                _pendingApprovalTcs = null;
            });
        }
    }

    private void ResolvePendingApproval(bool approved)
    {
        _pendingApprovalTcs?.TrySetResult(approved);
        HasPendingApproval = false;
    }

    private void NavigateToActivity(string activityId)
    {
        if (!string.IsNullOrWhiteSpace(activityId))
        {
            _ports?.OnNavigateToModule?.Invoke("activity", activityId);
        }
    }

    private void DispatchToUi(Action action)
    {
        if (_uiContext is not null)
        {
            _uiContext.Post(_ => action(), null);
        }
        else
        {
            action();
        }
    }
}
