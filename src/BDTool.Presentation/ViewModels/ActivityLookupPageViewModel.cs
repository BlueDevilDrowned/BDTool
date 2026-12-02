using System.Globalization;
using System.Text.Json;
using System.Windows.Input;
using BDTool.Contracts.Activity;
using BDTool.Presentation.Commands;
using BDTool.Presentation.States;

namespace BDTool.Presentation.ViewModels;

/// <summary>Desktop 显式按关联号读取 Activity 摘要与已记录的附件声明；不枚举历史或读取附件正文。</summary>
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

    /// <summary>只有通过 Activity 校验的选择才发布附件状态和只读行。</summary>
    public string AttachmentsStatus => _result?.AttachmentsStatus ?? string.Empty;
    public IReadOnlyList<AttachmentRow> Attachments =>
        _result?.Attachments ?? Array.Empty<AttachmentRow>();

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

            var attachmentLookup = query as IActivityAttachmentLookup;
            ActivityRecord? record;
            ActivityAttachmentDeclarations? declarations = null;
            try
            {
                // 端口可能在首个 await 前枚举日期目录。扩展端口一次读取原件，不能再回退读摘要。
                if (attachmentLookup is not null)
                {
                    var read = await Task.Run(() => attachmentLookup.GetWithAttachmentsAsync(id, CancellationToken.None));
                    record = read.Record;
                    declarations = read.Declarations;
                }
                else
                {
                    record = await Task.Run(() => query.GetAsync(id, CancellationToken.None));
                }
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

            var result = ProjectRecord(record, id, attachmentLookup is not null, declarations);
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

    /// <summary>先验证原有五字段摘要的授权边界，再独立处理附件声明；不保留记录或自由文本载荷。</summary>
    private LookupResult? ProjectRecord(
        ActivityRecord? record, string id, bool supportsAttachments, ActivityAttachmentDeclarations? declarations)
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
        var (attachmentsStatus, attachments) = ProjectAttachments(id, supportsAttachments, declarations);
        return new LookupResult(source, operationId, statusText,
            record.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? string.Empty, id, attachmentsStatus, attachments);
    }

    /// <summary>区分旧端口、损坏声明和合法空投影；坏声明不使可用摘要失效。</summary>
    private static (string Status, IReadOnlyList<AttachmentRow> Rows) ProjectAttachments(
        string id, bool supported, ActivityAttachmentDeclarations? declarations)
    {
        if (!supported)
        {
            return ("当前 Activity 查询端口不支持附件声明。", Array.Empty<AttachmentRow>());
        }

        if (declarations?.Attachments is not { } attachments || declarations.ActivityId != id)
        {
            return ("无法显示附件声明。", Array.Empty<AttachmentRow>());
        }

        // 字段由端口校验和脱敏；这里不保留可变 DTO，按原序逐行复制六个声明值。
        var snapshot = new AttachmentRow[attachments.Count];
        for (var i = 0; i < snapshot.Length; i++)
        {
            if (attachments[i] is not { } item)
            {
                return ("无法显示附件声明。", Array.Empty<AttachmentRow>());
            }

            snapshot[i] = new AttachmentRow(
                item.Kind, item.ArtifactId, item.ContentType, item.DeclaredSizeBytes, item.DeclaredSha256, item.State);
        }

        return snapshot.Length == 0
            ? ("未记录附件声明。", Array.Empty<AttachmentRow>())
            : (FormattableString.Invariant($"已记录 {snapshot.Length} 项附件声明。"), Array.AsReadOnly(snapshot));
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
        OnPropertyChanged(nameof(AttachmentsStatus));
        OnPropertyChanged(nameof(Attachments));
    }

    /// <summary>附件声明的六个展示字段，不携带存储对象、预览或正文。</summary>
    public sealed record AttachmentRow(
        string Kind, string ArtifactId, string ContentType, long DeclaredSizeBytes, string DeclaredSha256, string State);

    /// <summary>通过校验后才整体发布摘要和附件状态，避免换号或迟到的请求留下旧行。</summary>
    private sealed record LookupResult(
        string Source, string OperationId, string Status, string ExitCode, string ActivityId,
        string AttachmentsStatus, IReadOnlyList<AttachmentRow> Attachments);
}
