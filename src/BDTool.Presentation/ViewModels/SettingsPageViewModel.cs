using System.Globalization;
using BDTool.Contracts.Settings;
using BDTool.Presentation.Commands;
using BDTool.Presentation.Modules;
using BDTool.Presentation.States;

namespace BDTool.Presentation.ViewModels;

/// <summary>Settings 实装页：读取和通过乐观并发 CAS 保存 .bdtool/settings.json，并驱动主题实时切换。</summary>
public sealed class SettingsPageViewModel : PageViewModelBase, IRefreshablePage
{
    private readonly DesktopModulePorts? _ports;
    private string _theme = ProjectSettingsDefaults.Theme;
    private string _captureWidth = ProjectSettingsDefaults.CaptureWidth.ToString(CultureInfo.InvariantCulture);
    private string _captureHeight = ProjectSettingsDefaults.CaptureHeight.ToString(CultureInfo.InvariantCulture);
    private string _captureDpi = ProjectSettingsDefaults.CaptureDpi.ToString(CultureInfo.InvariantCulture);
    private string _expectedSha256 = string.Empty;
    private string _saveFeedback = string.Empty;

    public SettingsPageViewModel(DesktopModulePorts? ports = null)
        : base("settings", "Settings", "项目与桌面设置（CAS 指纹保存）")
    {
        _ports = ports;
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync());
        SaveCommand = new RelayCommand(() => _ = SaveAsync(), () => _ports?.SettingsStore is not null && _ports.ExplicitlyBound);
        ToggleThemeCommand = new RelayCommand(ToggleTheme);

        if (_ports?.SettingsStore is null || !_ports.ExplicitlyBound)
        {
            SetUnsupported("Settings 存储未绑定", "显式绑定项目路径后可读取与持久化 .bdtool/settings.json。");
        }
        else
        {
            State = PageViewState.Ready;
            StateTitle = "项目设置就绪";
            StateMessage = "主题支持 dark / light；保存时校验 ExpectedSha256。";
        }
    }

    public string Theme { get => _theme; set => SetProperty(ref _theme, value); }
    public string CaptureWidth { get => _captureWidth; set => SetProperty(ref _captureWidth, value); }
    public string CaptureHeight { get => _captureHeight; set => SetProperty(ref _captureHeight, value); }
    public string CaptureDpi { get => _captureDpi; set => SetProperty(ref _captureDpi, value); }
    public string ExpectedSha256 { get => _expectedSha256; private set => SetProperty(ref _expectedSha256, value); }
    public string SaveFeedback { get => _saveFeedback; private set => SetProperty(ref _saveFeedback, value); }

    public RelayCommand RefreshCommand { get; }
    public RelayCommand SaveCommand { get; }
    public RelayCommand ToggleThemeCommand { get; }

    private void ToggleTheme()
    {
        Theme = string.Equals(Theme, SettingsThemes.Dark, StringComparison.OrdinalIgnoreCase)
            ? SettingsThemes.Light
            : SettingsThemes.Dark;
        _ports?.OnThemeChanged?.Invoke(Theme);
    }

    public async Task RefreshAsync()
    {
        if (_ports?.SettingsStore is not { } store || !_ports.ExplicitlyBound)
        {
            return;
        }

        State = PageViewState.Loading;
        try
        {
            var res = await store.ReadAsync(CancellationToken.None);
            var data = res.Data;
            if (!data.Exists)
            {
                Theme = _theme;
            }
            else
            {
                Theme = data.Theme;
                _ports.OnThemeChanged?.Invoke(data.Theme);
            }
            CaptureWidth = data.CaptureWidth.ToString(CultureInfo.InvariantCulture);
            CaptureHeight = data.CaptureHeight.ToString(CultureInfo.InvariantCulture);
            CaptureDpi = data.CaptureDpi.ToString(CultureInfo.InvariantCulture);
            ExpectedSha256 = data.Sha256;

            State = PageViewState.Ready;
            StateTitle = data.Exists ? "已加载 .bdtool/settings.json" : "使用默认设置（文件尚未创建）";
            StateMessage = string.IsNullOrWhiteSpace(data.Sha256) ? "首次保存将创建文件。" : $"SHA-256: {data.Sha256}";
        }
        catch (Exception ex)
        {
            SetError("读取设置失败", ex.Message);
        }
    }

    private async Task SaveAsync()
    {
        if (_ports?.SettingsStore is not { } store || !_ports.ExplicitlyBound)
        {
            return;
        }

        if (!int.TryParse(CaptureWidth, NumberStyles.Integer, CultureInfo.InvariantCulture, out var width)
            || !int.TryParse(CaptureHeight, NumberStyles.Integer, CultureInfo.InvariantCulture, out var height)
            || !int.TryParse(CaptureDpi, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dpi))
        {
            SaveFeedback = "捕获宽高和 DPI 必须为整数。";
            return;
        }

        try
        {
            var writeRes = await store.WriteAsync(
                new UpdateProjectSettingsRequest
                {
                    Theme = Theme,
                    CaptureWidth = width,
                    CaptureHeight = height,
                    CaptureDpi = dpi,
                    ExpectedSha256 = ExpectedSha256
                },
                CancellationToken.None);
            if (writeRes.Status != Contracts.OperationStatus.Completed)
            {
                SaveFeedback = "保存失败：" + (writeRes.Errors.FirstOrDefault()?.Message ?? writeRes.Status.ToString());
                return;
            }
            var res = writeRes.Data;
            ExpectedSha256 = res.Settings.Sha256;
            Theme = res.Settings.Theme;
            _ports.OnThemeChanged?.Invoke(Theme);
            SaveFeedback = $"保存成功（changed={res.Changed}, sha256={res.NewSha256[..Math.Min(12, res.NewSha256.Length)]}…）";
            StateTitle = "已保存 .bdtool/settings.json";
            StateMessage = $"SHA-256: {ExpectedSha256}";
        }
        catch (Exception ex)
        {
            SaveFeedback = "保存失败：" + ex.Message;
        }
    }
}
