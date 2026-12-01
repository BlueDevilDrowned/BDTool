using System.Globalization;
using System.Text.Json;
using System.Windows.Input;
using BDTool.Contracts.Activity;
using BDTool.Presentation.Commands;
using BDTool.Presentation.States;

namespace BDTool.Presentation.ViewModels;

/// <summary>Desktop 显式按关联号读取一条 Activity；不枚举或跟随历史。</summary>
public sealed class ActivityLookupPageViewModel : PageViewModelBase
{
    private readonly IActivityQuery? _query;
    private readonly HashSet<string> _operationIds;
    private readonly RelayCommand _lookupCommand;
    private readonly HashSet<string> _inFlight = new(StringComparer.Ordinal);
    private string _invocationId = string.Empty;
    private long _selectionVersion;
    private LookupResult? _result;

    /// <summary>接收当前工程的可选查询端口和可信目录 ID；构造页面时不发起读取。</summary>
    public ActivityLookupPageViewModel(IActivityQuery? query, IReadOnlySet<string> operationIds)
        : base("activity", "Activity", "按关联号查看 CLI 或 MCP 活动")
    {
        _query = query;
        // 不继承调用方集合的比较器，也不让后续集合修改改变页面的可见范围。
        _operationIds = new HashSet<string>(operationIds, StringComparer.Ordinal);
        _lookupCommand = new RelayCommand(() => _ = LookupAsync(), CanLookup);
        ResetState();
    }

    /// <summary>保留输入原样，不将大小写、分隔符或空白自动改成合法关联号。</summary>
    public string InvocationId
    {
        get => _invocationId;
        set
        {
            var nextId = value ?? string.Empty;
            if (_invocationId == nextId)
            {
                return;
            }

            _invocationId = nextId;
            // 即使之后又选回同号，前一个选择发出的请求也不能发布结果。
            _selectionVersion++;
            SetResult(null);
            ResetState();
            OnPropertyChanged();
            _lookupCommand.RaiseCanExecuteChanged();
        }
    }

    public ICommand LookupCommand => _lookupCommand;

    public string Source => _result?.Source ?? string.Empty;
    public string OperationId => _result?.OperationId ?? string.Empty;
    public string Status => _result?.Status ?? string.Empty;
    public string ExitCode => _result?.ExitCode ?? string.Empty;
    public string ActivityId => _result?.ActivityId ?? string.Empty;

    /// <summary>在 UI 线程触发并更新绑定；端口的同步前置工作和读取均在后台执行。</summary>
    public async Task LookupAsync()
    {
        if (_query is not { } query)
        {
            ResetState();
            return;
        }

        var id = InvocationId;
        if (!IsInvocationId(id))
        {
            SetEmpty("请输入有效关联号", "关联号必须是 32 位小写十六进制 GUID，不含空格或分隔符。");
            return;
        }

        if (!_inFlight.Add(id))
        {
            return;
        }

        var version = _selectionVersion;
        try
        {
            SetResult(null);
            StateTitle = "正在读取 Activity";
            StateMessage = string.Empty;
            State = PageViewState.Loading;
            _lookupCommand.RaiseCanExecuteChanged();

            ActivityRecord? record;
            try
            {
                // GetAsync 进入第一个 await 前可能已经在同步枚举日期目录。
                record = await Task.Run(() => query.GetAsync(id, CancellationToken.None));
            }
            catch (FileNotFoundException)
            {
                if (version == _selectionVersion)
                {
                    SetEmpty("未找到 Activity", "当前工程中没有此关联号对应的记录。");
                }

                return;
            }
            catch (Exception)
            {
                if (version == _selectionVersion)
                {
                    SetError("无法读取 Activity", "读取记录时出错，请稍后重试。");
                }

                return;
            }

            if (version != _selectionVersion)
            {
                return;
            }

            var result = ProjectRecord(record, id);
            if (result is null)
            {
                SetError("无法显示 Activity", "记录与关联号不符，或不属于支持的 CLI / MCP 活动。");
                return;
            }

            SetResult(result);
            StateTitle = "已读取 Activity";
            StateMessage = string.Empty;
            State = PageViewState.Ready;
        }
        finally
        {
            _inFlight.Remove(id);
            _lookupCommand.RaiseCanExecuteChanged();
        }
    }

    /// <summary>同号在途时不能重复读；换号后不必等无关读取结束。</summary>
    private bool CanLookup() =>
        _query is not null && IsInvocationId(InvocationId) && !_inFlight.Contains(InvocationId);

    /// <summary>与入口签发的 GUID N 格式精确比较，不使用存储层的宽松文件名规则。</summary>
    private static bool IsInvocationId(string id) =>
        id.Length == 32 && Guid.TryParseExact(id, "N", out var guid)
        && string.Equals(id, guid.ToString("N"), StringComparison.Ordinal);

    /// <summary>只投影五个值；不保留端口返回的可变记录或其自由文本载荷。</summary>
    private LookupResult? ProjectRecord(ActivityRecord? record, string id)
    {
        if (record is null || record.ActivityId != id || record.TraceId != id)
        {
            return null;
        }

        var source = record.Source;
        var operationId = record.OperationId;
        var status = record.Status;
        if (source is not (ActivitySources.Cli or ActivitySources.Mcp)
            || !_operationIds.Contains(operationId)
            || !Enum.IsDefined(status))
        {
            return null;
        }

        // 成功读取不等于操作成功：保留原状态和退出码，缺失退出码不伪造成 0。
        var statusText = JsonNamingPolicy.CamelCase.ConvertName(status.ToString());
        return new LookupResult(source, operationId, statusText,
            record.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? string.Empty, id);
    }

    /// <summary>回到未读取状态；缺口只使用固定文案，不展示端口内部信息。</summary>
    private void ResetState()
    {
        if (_query is null)
        {
            SetUnsupported("Activity 查询不可用", "当前环境未连接 Activity 查询端口。");
            return;
        }

        SetEmpty("按关联号查找 Activity", "输入 32 位小写关联号后执行查询。");
    }

    /// <summary>先整体替换结果，再通知绑定，防止观察到两条记录交错的字段。</summary>
    private void SetResult(LookupResult? result)
    {
        if (_result == result)
        {
            return;
        }

        _result = result;
        OnPropertyChanged(nameof(Source));
        OnPropertyChanged(nameof(OperationId));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(ExitCode));
        OnPropertyChanged(nameof(ActivityId));
    }

    /// <summary>通过校验后才创建的显示快照。</summary>
    private sealed record LookupResult(string Source, string OperationId, string Status, string ExitCode, string ActivityId);
}
