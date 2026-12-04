using System.Collections.ObjectModel;
using BDTool.Contracts.Workbench;
using BDTool.Presentation.Commands;
using BDTool.Presentation.Modules;
using BDTool.Presentation.States;

namespace BDTool.Presentation.ViewModels;

public sealed record ModelProfileRowViewModel(
    string Id,
    string DisplayName,
    ModelProviderKind ProviderKind,
    string BaseUrl,
    string ModelId,
    string ReasoningEffort,
    string MaskedApiKey,
    bool HasApiKey,
    bool IsActive,
    string CustomCliCommand,
    string CustomCliArgs,
    string ExtraHeadersJson,
    string SystemPrompt)
{
    public string ProviderLabel => ProviderKind switch
    {
        ModelProviderKind.OpenAiCompatible => "OpenAI / 兼容",
        ModelProviderKind.OpenAiResponses => "OpenAI Responses",
        ModelProviderKind.Anthropic => "Anthropic / Claude API",
        ModelProviderKind.Gemini => "Google Gemini",
        ModelProviderKind.CodexCli => "Codex CLI",
        ModelProviderKind.ClaudeCli => "Claude Code CLI",
        ModelProviderKind.AcpCli => "ACP / 自定义 CLI",
        _ => ProviderKind.ToString()
    };

    public string ActiveBadge => IsActive ? "ACTIVE" : string.Empty;
    public string KeyBadge => HasApiKey ? MaskedApiKey : "未配置密钥";
}

/// <summary>
/// CC-Switch 风格模型、端点与密钥管理页 ViewModel；
/// 不保存明文密钥到业务状态，所有加密持久化与连通性探测由 IModelProfileStore 完成。
/// </summary>
public sealed class ModelProfilesPageViewModel : PageViewModelBase, IRefreshablePage
{
    private readonly DesktopModulePorts? _ports;
    private ModelProfileRowViewModel? _selectedProfile;
    private string _editId = string.Empty;
    private string _editDisplayName = string.Empty;
    private ModelProviderKind _editProviderKind = ModelProviderKind.OpenAiCompatible;
    private string _editBaseUrl = "https://api.openai.com/v1";
    private string _editModelId = "gpt-5.2";
    private string _editReasoningEffort = "medium";
    private string _editApiKey = string.Empty;
    private bool _clearExistingKey;
    private string _editCustomCliCommand = string.Empty;
    private string _editCustomCliArgs = string.Empty;
    private string _editExtraHeadersJson = "{}";
    private string _editSystemPrompt = string.Empty;
    private string _statusMessage = "配置任意模型端点与 API Key，并支持一键切换激活或同步到 CLI 宿主。";
    private StatusSemantic _statusSemantic = StatusSemantic.Neutral;
    private string _probeSummary = string.Empty;
    private bool _isBusy;

    public ModelProfilesPageViewModel(DesktopModulePorts? ports)
        : base("models", "Models & Keys", "CC-Switch 模型端点、加密密钥管理与一键切换")
    {
        _ports = ports;
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync());
        NewProfileCommand = new RelayCommand(StartNewProfile);
        SaveProfileCommand = new RelayCommand(
            () => _ = SaveProfileAsync(),
            () => !IsBusy && !string.IsNullOrWhiteSpace(EditDisplayName) && _ports?.ModelProfiles is not null);
        SetActiveCommand = new RelayCommand(
            () => _ = SetActiveAsync(),
            () => !IsBusy && SelectedProfile is not null && _ports?.ModelProfiles is not null);
        DeleteProfileCommand = new RelayCommand(
            () => _ = DeleteSelectedAsync(),
            () => !IsBusy && SelectedProfile is not null && _ports?.ModelProfiles is not null);
        ProbeCommand = new RelayCommand(
            () => _ = ProbeSelectedAsync(),
            () => !IsBusy && SelectedProfile is not null && _ports?.ModelProfiles is not null);
        SyncProjectCodexCommand = new RelayCommand(
            () => SyncSelectedToHost("project-codex"),
            () => !IsBusy && SelectedProfile is not null && _ports?.ModelProfiles is not null && !string.IsNullOrWhiteSpace(_ports.ProjectPath));
        SyncUserCodexCommand = new RelayCommand(
            () => SyncSelectedToHost("codex"),
            () => !IsBusy && SelectedProfile is not null && _ports?.ModelProfiles is not null);
        SyncUserClaudeCommand = new RelayCommand(
            () => SyncSelectedToHost("claude"),
            () => !IsBusy && SelectedProfile is not null && _ports?.ModelProfiles is not null);
        ApplyPresetOpenAiCommand = new RelayCommand(() => ApplyPreset(ModelProviderKind.OpenAiCompatible, "OpenAI GPT", "https://api.openai.com/v1", "gpt-5.2"));
        ApplyPresetAnthropicCommand = new RelayCommand(() => ApplyPreset(ModelProviderKind.Anthropic, "Claude Sonnet", "https://api.anthropic.com", "claude-sonnet-4-5"));
        ApplyPresetGeminiCommand = new RelayCommand(() => ApplyPreset(ModelProviderKind.Gemini, "Gemini Pro", "https://generativelanguage.googleapis.com", "gemini-2.5-pro"));
        ApplyPresetDeepSeekCommand = new RelayCommand(() => ApplyPreset(ModelProviderKind.OpenAiCompatible, "DeepSeek Chat", "https://api.deepseek.com/v1", "deepseek-chat"));
        ApplyPresetOllamaCommand = new RelayCommand(() => ApplyPreset(ModelProviderKind.OpenAiCompatible, "Ollama Local", "http://127.0.0.1:11434/v1", "qwen2.5-coder:14b"));

        LoadProfiles();
    }

    public ObservableCollection<ModelProfileRowViewModel> Profiles { get; } = new();

    public IReadOnlyList<ModelProviderKind> ProviderKinds { get; } = Enum.GetValues<ModelProviderKind>();

    public IReadOnlyList<string> ReasoningEfforts { get; } = new[] { "low", "medium", "high", "xhigh" };

    public ModelProfileRowViewModel? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (SetProperty(ref _selectedProfile, value))
            {
                if (value is not null)
                {
                    PopulateEditor(value);
                }

                RaiseCommands();
            }
        }
    }

    public string EditId { get => _editId; set => SetProperty(ref _editId, value); }
    public string EditDisplayName
    {
        get => _editDisplayName;
        set
        {
            if (SetProperty(ref _editDisplayName, value))
            {
                SaveProfileCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public ModelProviderKind EditProviderKind { get => _editProviderKind; set => SetProperty(ref _editProviderKind, value); }
    public string EditBaseUrl { get => _editBaseUrl; set => SetProperty(ref _editBaseUrl, value); }
    public string EditModelId { get => _editModelId; set => SetProperty(ref _editModelId, value); }
    public string EditReasoningEffort { get => _editReasoningEffort; set => SetProperty(ref _editReasoningEffort, value); }
    public string EditApiKey { get => _editApiKey; set => SetProperty(ref _editApiKey, value); }
    public bool ClearExistingKey { get => _clearExistingKey; set => SetProperty(ref _clearExistingKey, value); }
    public string EditCustomCliCommand { get => _editCustomCliCommand; set => SetProperty(ref _editCustomCliCommand, value); }
    public string EditCustomCliArgs { get => _editCustomCliArgs; set => SetProperty(ref _editCustomCliArgs, value); }
    public string EditExtraHeadersJson { get => _editExtraHeadersJson; set => SetProperty(ref _editExtraHeadersJson, value); }
    public string EditSystemPrompt { get => _editSystemPrompt; set => SetProperty(ref _editSystemPrompt, value); }
    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }
    public StatusSemantic StatusSemantic { get => _statusSemantic; private set => SetProperty(ref _statusSemantic, value); }
    public string ProbeSummary { get => _probeSummary; private set => SetProperty(ref _probeSummary, value); }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RaiseCommands();
            }
        }
    }

    public RelayCommand RefreshCommand { get; }
    public RelayCommand NewProfileCommand { get; }
    public RelayCommand SaveProfileCommand { get; }
    public RelayCommand SetActiveCommand { get; }
    public RelayCommand DeleteProfileCommand { get; }
    public RelayCommand ProbeCommand { get; }
    public RelayCommand SyncProjectCodexCommand { get; }
    public RelayCommand SyncUserCodexCommand { get; }
    public RelayCommand SyncUserClaudeCommand { get; }
    public RelayCommand ApplyPresetOpenAiCommand { get; }
    public RelayCommand ApplyPresetAnthropicCommand { get; }
    public RelayCommand ApplyPresetGeminiCommand { get; }
    public RelayCommand ApplyPresetDeepSeekCommand { get; }
    public RelayCommand ApplyPresetOllamaCommand { get; }

    public Task RefreshAsync()
    {
        LoadProfiles();
        return Task.CompletedTask;
    }

    private void LoadProfiles()
    {
        var previousId = SelectedProfile?.Id;
        Profiles.Clear();
        if (_ports?.ModelProfiles is null)
        {
            State = PageViewState.Unsupported;
            StatusMessage = "当前环境未挂载模型配置存储端口。";
            StatusSemantic = StatusSemantic.Unsupported;
            return;
        }

        State = PageViewState.Ready;
        foreach (var p in _ports.ModelProfiles.ListProfiles())
        {
            Profiles.Add(ToRow(p));
        }

        var match = Profiles.FirstOrDefault(p => string.Equals(p.Id, previousId, StringComparison.Ordinal))
            ?? Profiles.FirstOrDefault(p => p.IsActive)
            ?? Profiles.FirstOrDefault();
        SelectedProfile = match;
        if (match is null)
        {
            StartNewProfile();
        }
    }

    private void StartNewProfile()
    {
        SelectedProfile = null;
        EditId = string.Empty;
        EditDisplayName = "New Model Profile";
        EditProviderKind = ModelProviderKind.OpenAiCompatible;
        EditBaseUrl = "https://api.openai.com/v1";
        EditModelId = "gpt-5.2";
        EditReasoningEffort = "medium";
        EditApiKey = string.Empty;
        ClearExistingKey = false;
        EditCustomCliCommand = string.Empty;
        EditCustomCliArgs = string.Empty;
        EditExtraHeadersJson = "{}";
        EditSystemPrompt = string.Empty;
        StatusMessage = "填写名称、端点、模型与 API Key 后点击保存。";
        StatusSemantic = StatusSemantic.Neutral;
    }

    private void ApplyPreset(ModelProviderKind kind, string name, string baseUrl, string modelId)
    {
        EditProviderKind = kind;
        if (string.IsNullOrWhiteSpace(EditId))
        {
            EditDisplayName = name;
        }

        EditBaseUrl = baseUrl;
        EditModelId = modelId;
        StatusMessage = $"已填入 {name} 模板端点，请输入/更新 API Key 后保存。";
        StatusSemantic = StatusSemantic.Neutral;
    }

    private void PopulateEditor(ModelProfileRowViewModel row)
    {
        EditId = row.Id;
        EditDisplayName = row.DisplayName;
        EditProviderKind = row.ProviderKind;
        EditBaseUrl = row.BaseUrl;
        EditModelId = row.ModelId;
        EditReasoningEffort = string.IsNullOrWhiteSpace(row.ReasoningEffort) ? "medium" : row.ReasoningEffort;
        EditApiKey = string.Empty;
        ClearExistingKey = false;
        EditCustomCliCommand = row.CustomCliCommand;
        EditCustomCliArgs = row.CustomCliArgs;
        EditExtraHeadersJson = string.IsNullOrWhiteSpace(row.ExtraHeadersJson) ? "{}" : row.ExtraHeadersJson;
        EditSystemPrompt = row.SystemPrompt;
    }

    private Task SaveProfileAsync()
    {
        if (_ports?.ModelProfiles is null)
        {
            return Task.CompletedTask;
        }

        try
        {
            IsBusy = true;
            var keyArg = ClearExistingKey
                ? string.Empty
                : (string.IsNullOrWhiteSpace(EditApiKey) ? null : EditApiKey.Trim());
            var saved = _ports.ModelProfiles.SaveProfile(new ModelProfileSaveRequest
            {
                Id = string.IsNullOrWhiteSpace(EditId) ? null : EditId.Trim(),
                DisplayName = EditDisplayName.Trim(),
                ProviderKind = EditProviderKind,
                BaseUrl = EditBaseUrl.Trim(),
                ModelId = EditModelId.Trim(),
                ReasoningEffort = EditReasoningEffort.Trim(),
                CustomCliCommand = EditCustomCliCommand.Trim(),
                CustomCliArgs = EditCustomCliArgs.Trim(),
                ExtraHeadersJson = string.IsNullOrWhiteSpace(EditExtraHeadersJson) ? "{}" : EditExtraHeadersJson.Trim(),
                SystemPrompt = EditSystemPrompt,
                ApiKey = keyArg,
                SetActive = Profiles.Count == 0
            });
            EditApiKey = string.Empty;
            ClearExistingKey = false;
            LoadProfiles();
            SelectedProfile = Profiles.FirstOrDefault(p => p.Id == saved.Id);
            StatusMessage = $"已加密保存配置档 {saved.DisplayName}（{saved.ModelId}）。";
            StatusSemantic = StatusSemantic.Success;
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
            StatusSemantic = StatusSemantic.Failed;
        }
        finally
        {
            IsBusy = false;
        }

        return Task.CompletedTask;
    }

    private Task SetActiveAsync()
    {
        if (_ports?.ModelProfiles is null || SelectedProfile is null)
        {
            return Task.CompletedTask;
        }

        try
        {
            var active = _ports.ModelProfiles.SetActiveProfile(SelectedProfile.Id);
            LoadProfiles();
            SelectedProfile = Profiles.FirstOrDefault(p => p.Id == active.Id);
            StatusMessage = $"已一键切换默认激活模型为：{active.DisplayName}（{active.ModelId}）。";
            StatusSemantic = StatusSemantic.Success;
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
            StatusSemantic = StatusSemantic.Failed;
        }

        return Task.CompletedTask;
    }

    private Task DeleteSelectedAsync()
    {
        if (_ports?.ModelProfiles is null || SelectedProfile is null)
        {
            return Task.CompletedTask;
        }

        var name = SelectedProfile.DisplayName;
        if (_ports.ModelProfiles.DeleteProfile(SelectedProfile.Id))
        {
            LoadProfiles();
            StatusMessage = $"已删除配置档 {name} 及关联密钥。";
            StatusSemantic = StatusSemantic.Success;
        }

        return Task.CompletedTask;
    }

    private async Task ProbeSelectedAsync()
    {
        if (_ports?.ModelProfiles is null || SelectedProfile is null)
        {
            return;
        }

        try
        {
            IsBusy = true;
            StatusSemantic = StatusSemantic.Running;
            StatusMessage = $"正在探测 {SelectedProfile.DisplayName} 连通性...";
            var res = await _ports.ModelProfiles.ProbeProfileAsync(SelectedProfile.Id, CancellationToken.None);
            StatusSemantic = res.Reachable ? StatusSemantic.Success : StatusSemantic.Failed;
            StatusMessage = $"{res.Message}（{res.LatencyMs} ms，HTTP {res.StatusCode}）";
            ProbeSummary = res.DiscoveredModels.Count > 0
                ? "可用模型样例：" + string.Join(", ", res.DiscoveredModels.Take(12))
                : string.Empty;
        }
        catch (Exception ex)
        {
            StatusSemantic = StatusSemantic.Failed;
            StatusMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void SyncSelectedToHost(string targetHost)
    {
        if (_ports?.ModelProfiles is null || SelectedProfile is null)
        {
            return;
        }

        try
        {
            var res = _ports.ModelProfiles.SyncToCliHost(SelectedProfile.Id, targetHost, _ports.ProjectPath);
            StatusSemantic = res.Succeeded ? StatusSemantic.Success : StatusSemantic.Failed;
            StatusMessage = res.Message + (string.IsNullOrWhiteSpace(res.BackedUpPath) ? string.Empty : $"（备份：{res.BackedUpPath}）");
        }
        catch (Exception ex)
        {
            StatusSemantic = StatusSemantic.Failed;
            StatusMessage = ex.Message;
        }
    }

    private static ModelProfileRowViewModel ToRow(ModelProfile p) =>
        new(
            p.Id,
            p.DisplayName,
            p.ProviderKind,
            p.BaseUrl,
            p.ModelId,
            p.ReasoningEffort,
            p.MaskedApiKey,
            p.HasApiKey,
            p.IsActive,
            p.CustomCliCommand,
            p.CustomCliArgs,
            p.ExtraHeadersJson,
            p.SystemPrompt);

    private void RaiseCommands()
    {
        SaveProfileCommand.RaiseCanExecuteChanged();
        SetActiveCommand.RaiseCanExecuteChanged();
        DeleteProfileCommand.RaiseCanExecuteChanged();
        ProbeCommand.RaiseCanExecuteChanged();
        SyncProjectCodexCommand.RaiseCanExecuteChanged();
        SyncUserCodexCommand.RaiseCanExecuteChanged();
        SyncUserClaudeCommand.RaiseCanExecuteChanged();
    }
}
