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

/// <summary>Artifacts 实装页：分页浏览项目 .bdtool/artifacts/、受限文本预览与 PNG 图像真图预览。</summary>
public sealed class ArtifactsPageViewModel : PageViewModelBase, IRefreshablePage
{
    private const int MaxImagePreviewBytes = ArtifactPreviewLimits.MaxAllowedBytes;
    private readonly DesktopModulePorts? _ports;
    private ArtifactRowViewModel? _selectedArtifact;
    private string _previewNotice = string.Empty;
    private string _previewContent = string.Empty;
    private byte[]? _previewImageBytes;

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
            StateMessage = "选择任意产物可按最大 64 KiB 预览文本，或直接渲染图像截图。";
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

    public byte[]? PreviewImageBytes
    {
        get => _previewImageBytes;
        private set
        {
            if (SetProperty(ref _previewImageBytes, value))
            {
                OnPropertyChanged(nameof(HasImagePreview));
            }
        }
    }

    public bool HasImagePreview => PreviewImageBytes is { Length: > 0 };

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
            StateMessage = page.TotalCount == 0 ? "执行测试、截图、Build 验证或 Trace 后产物将显示在这里。" : "文本预览严格限制单次读取大小，图像使用内存解码。";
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
            var isImage = row.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
            var preview = await catalog.PreviewAsync(
                new ArtifactPreviewRequest
                {
                    Reference = row.Reference,
                    MaxBytes = isImage ? MaxImagePreviewBytes : ArtifactPreviewLimits.DefaultMaxBytes
                },
                CancellationToken.None);

            if (isImage)
            {
                if (preview.IsTruncated)
                {
                    PreviewImageBytes = null;
                    PreviewNotice = $"图像超过预览上限（{preview.FileSizeBytes} > {MaxImagePreviewBytes} 字节），已截断，请打开原文件查看。";
                    PreviewContent = $"[图像字节={preview.FileSizeBytes}B，超过单次 {MaxImagePreviewBytes}B 预览上限]";
                    return;
                }

                PreviewImageBytes = preview.Bytes;
                PreviewNotice = $"图像产物：{row.FileName} ({row.SizeBytes} 字节, type={row.ContentType})";
                PreviewContent = $"[图像字节={preview.Bytes.Length}B，内存只读解码展示]";
                return;
            }

            PreviewImageBytes = null;
            var text = Encoding.UTF8.GetString(preview.Bytes);
            PreviewNotice = preview.IsTruncated
                ? $"已预览前 {preview.Bytes.Length} 字节（完整大小 {preview.FileSizeBytes} 字节，已截断）。"
                : $"完整内容（{preview.Bytes.Length} 字节）。";
            PreviewContent = text;
        }
        catch (Exception ex)
        {
            PreviewImageBytes = null;
            PreviewNotice = "预览失败";
            PreviewContent = ex.Message;
        }
    }
}
