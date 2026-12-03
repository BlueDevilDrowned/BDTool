using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using BDTool.Contracts.Artifacts;
using BDTool.Presentation.Commands;
using BDTool.Presentation.Modules;
using BDTool.Presentation.States;

namespace BDTool.Presentation.ViewModels;

public sealed record ArtifactRowViewModel(
    string ArtifactId,
    string FileName,
    string RelativePath,
    string ContentType,
    long SizeBytes,
    string LastModifiedUtc,
    ArtifactReference Reference);

/// <summary>Artifacts 实装页：分页浏览项目 .bdtool/artifacts/ 并执行受限字节上限预览。</summary>
public sealed class ArtifactsPageViewModel : PageViewModelBase, IRefreshablePage
{
    private readonly DesktopModulePorts? _ports;
    private ArtifactRowViewModel? _selectedArtifact;
    private string _previewNotice = string.Empty;
    private string _previewContent = string.Empty;

    public ArtifactsPageViewModel(DesktopModulePorts? ports = null)
        : base("artifacts", "Artifacts", "截图、日志、测试、构建与 Trace 产物")
    {
        _ports = ports;
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync());
        if (_ports?.ArtifactCatalog is null || !_ports.ExplicitlyBound)
        {
            SetUnsupported("Artifacts 目录未绑定", "显式绑定项目路径后可浏览 .bdtool/artifacts/ 中的只读产物。");
        }
        else
        {
            State = PageViewState.Ready;
            StateTitle = "Artifacts 浏览器就绪";
            StateMessage = "选择任意产物可按最大 64 KiB 预览限制读取内容。";
        }
    }

    public ObservableCollection<ArtifactRowViewModel> Artifacts { get; } = new();

    public ArtifactRowViewModel? SelectedArtifact
    {
        get => _selectedArtifact;
        set
        {
            if (SetProperty(ref _selectedArtifact, value) && value is not null)
            {
                _ = PreviewSelectedAsync(value);
            }
        }
    }

    public string PreviewNotice { get => _previewNotice; private set => SetProperty(ref _previewNotice, value); }
    public string PreviewContent { get => _previewContent; private set => SetProperty(ref _previewContent, value); }
    public RelayCommand RefreshCommand { get; }

    public async Task RefreshAsync()
    {
        if (_ports?.ArtifactCatalog is not { } catalog || !_ports.ExplicitlyBound)
        {
            return;
        }

        State = PageViewState.Loading;
        try
        {
            var page = await catalog.QueryAsync(new ArtifactQuery { Offset = 0, Limit = 100 }, CancellationToken.None);
            Artifacts.Clear();
            foreach (var item in page.Items)
            {
                Artifacts.Add(new ArtifactRowViewModel(
                    item.Reference.ArtifactId,
                    item.Reference.FileName,
                    item.Reference.RelativePath,
                    item.Reference.ContentType,
                    item.Reference.SizeBytes,
                    item.LastModifiedUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    item.Reference));
            }
            State = page.TotalCount == 0 ? PageViewState.Empty : PageViewState.Ready;
            StateTitle = page.TotalCount == 0 ? "暂无 Artifact" : $"共 {page.TotalCount} 项 Artifact";
            StateMessage = page.TotalCount == 0 ? "执行测试、截图、Build 验证或 Trace 后产物将显示在这里。" : "预览严格限制单次读取大小。";
        }
        catch (Exception ex)
        {
            SetError("枚举 Artifact 失败", ex.Message);
        }
    }

    private async Task PreviewSelectedAsync(ArtifactRowViewModel row)
    {
        if (_ports?.ArtifactCatalog is not { } catalog)
        {
            return;
        }

        try
        {
            var preview = await catalog.PreviewAsync(
                new ArtifactPreviewRequest
                {
                    Reference = row.Reference,
                    MaxBytes = ArtifactPreviewLimits.DefaultMaxBytes
                },
                CancellationToken.None);

            if (row.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                PreviewNotice = $"图像产物：{row.FileName} ({row.SizeBytes} 字节, type={row.ContentType})";
                PreviewContent = $"[二进制图像字节前缀={preview.Bytes.Length}B，PNG 魔数校验请查看对应 Activity Proof]";
                return;
            }

            var text = Encoding.UTF8.GetString(preview.Bytes);
            PreviewNotice = preview.IsTruncated
                ? $"已预览前 {preview.Bytes.Length} 字节（完整大小 {preview.FileSizeBytes} 字节，已截断）。"
                : $"完整内容（{preview.Bytes.Length} 字节）。";
            PreviewContent = text;
        }
        catch (Exception ex)
        {
            PreviewNotice = "预览失败";
            PreviewContent = ex.Message;
        }
    }
}
