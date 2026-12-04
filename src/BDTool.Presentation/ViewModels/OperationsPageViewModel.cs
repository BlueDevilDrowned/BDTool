using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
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

/// <summary>Operations 实装页：浏览公共 Catalog、Schema、从 Schema 生成示例输入，并通过 Gateway 受控执行。</summary>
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
        GenerateSampleInputCommand = new RelayCommand(
            () => GenerateSampleInput(),
            () => SelectedOperation is not null);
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
                GenerateSampleInputCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string InputJsonText { get => _inputJsonText; set => SetProperty(ref _inputJsonText, value); }
    public string ExecutionSummary { get => _executionSummary; private set => SetProperty(ref _executionSummary, value); }
    public string ExecutionOutputJson { get => _executionOutputJson; private set => SetProperty(ref _executionOutputJson, value); }
    public StatusSemantic ExecutionSemantic { get => _executionSemantic; private set => SetProperty(ref _executionSemantic, value); }

    public RelayCommand RefreshCommand { get; }
    public RelayCommand GenerateSampleInputCommand { get; }
    public RelayCommand ExecuteCommand { get; }

    public void GenerateSampleInput()
    {
        if (SelectedOperation is null)
        {
            return;
        }

        InputJsonText = BuildSampleInputFromSchema(SelectedOperation.InputSchemaJson);
    }

    internal static string BuildSampleInputFromSchema(string schemaJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(schemaJson) ? "{}" : schemaJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("properties", out var props) || props.ValueKind != JsonValueKind.Object)
            {
                return "{}";
            }

            var required = new HashSet<string>(StringComparer.Ordinal);
            if (root.TryGetProperty("required", out var reqEl) && reqEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in reqEl.EnumerateArray())
                {
                    if (r.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(r.GetString()))
                    {
                        required.Add(r.GetString()!);
                    }
                }
            }

            var obj = new JsonObject();
            foreach (var prop in props.EnumerateObject())
            {
                if (!required.Contains(prop.Name) && prop.Name != "dryRun")
                {
                    continue;
                }

                obj[prop.Name] = BuildSampleValue(prop.Name, prop.Value);
            }

            if (props.TryGetProperty("dryRun", out _) && !obj.ContainsKey("dryRun"))
            {
                obj["dryRun"] = true;
            }

            return obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }
        catch
        {
            return "{}";
        }
    }

    private static JsonNode BuildSampleValue(string name, JsonElement schema)
    {
        if (name == "dryRun")
        {
            return JsonValue.Create(true);
        }

        if (schema.TryGetProperty("enum", out var enumEl) && enumEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in enumEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    return JsonValue.Create(item.GetString() ?? string.Empty);
                }
            }
        }

        var type = schema.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String
            ? tEl.GetString()
            : "string";
        return type switch
        {
            "boolean" => JsonValue.Create(false),
            "integer" => JsonValue.Create(schema.TryGetProperty("minimum", out var minEl) && minEl.TryGetInt32(out var min) ? min : 1),
            "number" => JsonValue.Create(1.0),
            "array" => new JsonArray(),
            "object" => new JsonObject(),
            _ => JsonValue.Create(name.Contains("Path", StringComparison.OrdinalIgnoreCase) ? "Assets/" : string.Empty)
        };
    }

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
            var catalogTimeout = _ports.Catalog?.Find(op.Id)?.TimeoutSeconds ?? 60;
            var result = await gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = op.Id,
                    ProjectPath = _ports.ProjectPath,
                    InputJson = string.IsNullOrWhiteSpace(InputJsonText) ? "{}" : InputJsonText,
                    TimeoutSeconds = catalogTimeout > 0 ? catalogTimeout : 60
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
