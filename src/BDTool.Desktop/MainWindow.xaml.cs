using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using BDTool.Core;
using BDTool.Orchestration.Workbench;
using Microsoft.Web.WebView2.Core;

namespace BDTool.Desktop;

/// <summary>WebView2 全窗托管的工作台壳窗口，承载无边框自绘标题栏与本地回环网关。</summary>
public partial class MainWindow : Window
{
    private readonly WorkbenchLoopbackGateway _gateway;
    private readonly Action<string> _onThemeChanged;
    private readonly AppUpdaterService _updater;
    private bool _initialized;
    private Task? _initTask;
    private string? _initError;
    private Uri? _activeBaseUri;
    private long _lastDragTicks;
    private Point _lastDragPoint;

    private string _currentTheme = "dark";
    private readonly string _startupResolution;

    public MainWindow(
        WorkbenchLoopbackGateway gateway,
        Action<string> onThemeChanged,
        Func<Task>? prepareForUpdateRestartAsync = null)
    {
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _onThemeChanged = onThemeChanged ?? throw new ArgumentNullException(nameof(onThemeChanged));
        _updater = new AppUpdaterService(
            PostWebMessageJsonFromAnyThread,
            prepareForUpdateRestartAsync ?? (() => Task.CompletedTask));
        _startupResolution = _gateway.ReadDefaultResolution();
        InitializeComponent();
        WindowStartupLocation = WindowStartupLocation.Manual;
        ApplyResolutionBeforeHwnd(_startupResolution);

        SourceInitialized += (_, _) =>
        {
            ApplyTitleBarTheme(_gateway.ReadTheme());
            ApplyResolution(_startupResolution);
        };
        Loaded += async (_, _) => await EnsureInitializedAsync();
        Closed += (_, _) => _updater.Dispose();
        StateChanged += (_, _) =>
        {
            Browser.Margin = WindowState == WindowState.Maximized ? new Thickness(0) : new Thickness(4);
            ApplyWindowChromeRounding(_currentTheme);
            PostWindowState();
        };
    }

    private void ApplyResolutionBeforeHwnd(string? resolution)
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BDTOOL_CAPTURE_PATH")))
        {
            return;
        }

        WorkbenchWorkspaceStore.TryParseWindowResolution(resolution, out var targetWidth, out var targetHeight, out _);
        var monitor = GetCursorPos(out var cursor)
            ? MonitorFromPoint(cursor, MonitorDefaultToNearest)
            : MonitorFromPoint(default, MonitorDefaultToPrimary);
        if (TryGetMonitorMetrics(monitor, out var workArea, out var scaleX, out var scaleY))
        {
            var workW = Math.Max(1, workArea.Right - workArea.Left);
            var workH = Math.Max(1, workArea.Bottom - workArea.Top);
            var minPhysW = (int)Math.Ceiling(MinWidth * scaleX);
            var minPhysH = (int)Math.Ceiling(MinHeight * scaleY);
            var physW = Math.Clamp(targetWidth, Math.Min(minPhysW, workW), workW);
            var physH = Math.Clamp(targetHeight, Math.Min(minPhysH, workH), workH);
            var physX = workArea.Left + (workW - physW) / 2;
            var physY = workArea.Top + (workH - physH) / 2;

            // Window 尚未创建 HWND 前先按主显示器 DPI 计算逻辑坐标作为初始值，SourceInitialized 后会用 SetWindowPos 精确落位。
            var primaryScale = GetPrimaryDpiScale();
            Width = physW / primaryScale.X;
            Height = physH / primaryScale.Y;
            Left = physX / primaryScale.X;
            Top = physY / primaryScale.Y;
        }
        else
        {
            var area = SystemParameters.WorkArea;
            if (area.Width > 0 && area.Height > 0)
            {
                Width = Math.Min(targetWidth, Math.Max(MinWidth, area.Width));
                Height = Math.Min(targetHeight, Math.Max(MinHeight, area.Height));
                Left = area.Left + (area.Width - Width) / 2;
                Top = area.Top + (area.Height - Height) / 2;
            }
            else
            {
                Width = Math.Max(MinWidth, targetWidth);
                Height = Math.Max(MinHeight, targetHeight);
            }
        }
    }

    private void ApplyResolution(string? resolution)
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BDTOOL_CAPTURE_PATH")))
        {
            return;
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            ApplyResolutionBeforeHwnd(resolution);
            return;
        }

        WorkbenchWorkspaceStore.TryParseWindowResolution(resolution, out var targetWidth, out var targetHeight, out var maximized);
        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (!TryGetMonitorMetrics(monitor, out var workArea, out var scaleX, out var scaleY))
        {
            var area = SystemParameters.WorkArea;
            if (WindowState != WindowState.Normal)
            {
                WindowState = WindowState.Normal;
            }

            if (area.Width > 0 && area.Height > 0)
            {
                Width = Math.Min(targetWidth, Math.Max(MinWidth, area.Width));
                Height = Math.Min(targetHeight, Math.Max(MinHeight, area.Height));
                Left = area.Left + (area.Width - Width) / 2;
                Top = area.Top + (area.Height - Height) / 2;
            }
            else
            {
                Width = Math.Max(MinWidth, targetWidth);
                Height = Math.Max(MinHeight, targetHeight);
            }

            WindowState = maximized ? WindowState.Maximized : WindowState.Normal;
            Browser.Margin = WindowState == WindowState.Maximized ? new Thickness(0) : new Thickness(4);
            ApplyWindowChromeRounding(_currentTheme);
            return;
        }

        var workW = Math.Max(1, workArea.Right - workArea.Left);
        var workH = Math.Max(1, workArea.Bottom - workArea.Top);
        var minPhysW = (int)Math.Ceiling(MinWidth * scaleX);
        var minPhysH = (int)Math.Ceiling(MinHeight * scaleY);
        var physW = Math.Clamp(targetWidth, Math.Min(minPhysW, workW), workW);
        var physH = Math.Clamp(targetHeight, Math.Min(minPhysH, workH), workH);
        var physX = workArea.Left + (workW - physW) / 2;
        var physY = workArea.Top + (workH - physH) / 2;

        if (WindowState != WindowState.Normal)
        {
            WindowState = WindowState.Normal;
        }

        // 先用 Win32 SetWindowPos 按真实物理像素落位到目标显示器；窗口尚未 Loaded 时同步写入逻辑坐标以免 Show() 阶段被旧尺寸覆盖。
        SetWindowPos(hwnd, IntPtr.Zero, physX, physY, physW, physH, SwpNoZOrder | SwpNoActivate);
        if (!IsLoaded)
        {
            if (TryGetMonitorMetrics(MonitorFromWindow(hwnd, MonitorDefaultToNearest), out _, out var activeScaleX, out var activeScaleY))
            {
                scaleX = activeScaleX;
                scaleY = activeScaleY;
            }

            Width = physW / scaleX;
            Height = physH / scaleY;
            Left = physX / scaleX;
            Top = physY / scaleY;
        }

        if (maximized)
        {
            WindowState = WindowState.Maximized;
        }

        Browser.Margin = WindowState == WindowState.Maximized ? new Thickness(0) : new Thickness(4);
        ApplyWindowChromeRounding(_currentTheme);
    }

    private static (double X, double Y) GetPrimaryDpiScale()
    {
        var primary = MonitorFromPoint(default, MonitorDefaultToPrimary);
        return TryGetMonitorMetrics(primary, out _, out var sx, out var sy) ? (sx, sy) : (1.0, 1.0);
    }

    private static bool TryGetMonitorMetrics(IntPtr hMonitor, out NativeRect workArea, out double scaleX, out double scaleY)
    {
        workArea = default;
        scaleX = 1.0;
        scaleY = 1.0;
        if (hMonitor == IntPtr.Zero)
        {
            return false;
        }

        var info = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(hMonitor, ref info))
        {
            return false;
        }

        workArea = info.rcWork;
        try
        {
            if (GetDpiForMonitor(hMonitor, MdtEffectiveDpi, out var dpiX, out var dpiY) == 0 && dpiX > 0 && dpiY > 0)
            {
                scaleX = dpiX / 96.0;
                scaleY = dpiY / 96.0;
            }
        }
        catch
        {
            // 非 Windows 8.1+ 或缺少 shcore 时回退 96 DPI。
        }

        return true;
    }

    public async Task InitializeAndCaptureAsync(string capturePath, string? themeOverride, string? script)
    {
        await EnsureInitializedAsync();
        if (!_initialized || Browser.CoreWebView2 is null)
        {
            throw new InvalidOperationException("WebView2 未初始化，无法执行真实截图捕获：" + (_initError ?? "未知原因"));
        }

        var core = Browser.CoreWebView2;
        if (!string.IsNullOrWhiteSpace(themeOverride) && themeOverride is "dark" or "light")
        {
            await core.ExecuteScriptAsync($"document.documentElement.dataset.theme = {JsonSerializer.Serialize(themeOverride)};");
            ApplyTitleBarTheme(themeOverride);
        }

        // 等待前端连接状态变为 online 且工作台主内容（bootstrapReady）渲染完毕
        for (var i = 0; i < 60; i++)
        {
            var ready = await core.ExecuteScriptAsync(
                "(() => Boolean(document.querySelector('.workspace-header') && !document.querySelector('.connection-banner') && (document.querySelector('.home-composer') || document.querySelector('.chat-main'))))()");
            if (string.Equals(ready, "true", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            await Task.Delay(150);
        }

        if (!string.IsNullOrWhiteSpace(script))
        {
            await core.ExecuteScriptAsync(script);
            await Task.Delay(450);
        }

        await core.ExecuteScriptAsync("document.fonts?.ready ?? Promise.resolve()");
        await Task.Delay(250);

        var dir = Path.GetDirectoryName(Path.GetFullPath(capturePath));
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        using var stream = File.Create(capturePath);
        await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
    }

    private Task EnsureInitializedAsync()
    {
        if (_initialized) return Task.CompletedTask;
        if (_initTask is not null) return _initTask;
        _initTask = EnsureInitializedCoreAsync();
        return _initTask;
    }

    private async Task EnsureInitializedCoreAsync()
    {
        try
        {
            _initError = null;
            FallbackPanel.Visibility = Visibility.Collapsed;
            Browser.Visibility = Visibility.Visible;

            await _gateway.StartAsync().ConfigureAwait(true);
            _activeBaseUri = _gateway.BaseUri;
            var theme = _gateway.ReadTheme();
            ApplyTitleBarTheme(theme);

            string? runtimeVersion;
            try { runtimeVersion = CoreWebView2Environment.GetAvailableBrowserVersionString(); }
            catch { runtimeVersion = null; }
            if (string.IsNullOrWhiteSpace(runtimeVersion))
            {
                _initError = "未检测到 Microsoft Edge WebView2 Runtime。";
                ShowFallback("本机未检测到 Microsoft Edge WebView2 Runtime。可先点击下方按钮用默认浏览器打开工作台，或安装 Evergreen WebView2 Runtime 后重试。");
                return;
            }

            var userDataDir = Environment.GetEnvironmentVariable("BDTOOL_WEBVIEW2_USERDATA");
            if (string.IsNullOrWhiteSpace(userDataDir))
            {
                userDataDir = Path.Combine(
                    BDToolDataPaths.ResolveDefaultDataDirectory(Environment.GetEnvironmentVariable(BDToolDataPaths.DataDirectoryEnvVar)),
                    "webview2");
            }

            Directory.CreateDirectory(userDataDir);
            var env = await CoreWebView2Environment.CreateAsync(null, userDataDir, new CoreWebView2EnvironmentOptions());
            await Browser.EnsureCoreWebView2Async(env);

            var core = Browser.CoreWebView2;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsBuiltInErrorPageEnabled = false;
            core.Settings.AreDevToolsEnabled = true;

            var exactOrigin = _gateway.BaseUri.GetLeftPart(UriPartial.Authority);
            var configJson = JsonSerializer.Serialize(new
            {
                token = _gateway.SessionToken,
                baseUrl = exactOrigin,
                protocolVersion = WorkbenchJson.ProtocolVersion,
                theme,
                titleBar = "custom",
                appAvatarUrl = "/avatars/app.png",
                appVersion = _updater.CurrentVersion
            });
            var originLiteral = JsonSerializer.Serialize(exactOrigin);
            await core.AddScriptToExecuteOnDocumentCreatedAsync(
                $"(() => {{ if (window === window.top && window.location.origin === {originLiteral}) {{ Object.defineProperty(window, '__WORKBENCH_CONFIG__', {{ value: Object.freeze({configJson}), writable: false, configurable: false }}); }} }})();");

            core.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                OpenExternalUrl(args.Uri);
            };
            core.NavigationStarting += (_, args) =>
            {
                if (IsSameOrigin(args.Uri)) return;
                args.Cancel = true;
                OpenExternalUrl(args.Uri);
            };
            core.FrameNavigationStarting += (_, args) =>
            {
                if (!IsSameOrigin(args.Uri)) args.Cancel = true;
            };
            core.WebMessageReceived += OnWebMessageReceived;
            core.NavigationCompleted += (_, _) => PostWindowState();

            var navCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnInitialNav(object? _, CoreWebView2NavigationCompletedEventArgs __)
            {
                core.NavigationCompleted -= OnInitialNav;
                navCompleted.TrySetResult();
            }

            core.NavigationCompleted += OnInitialNav;
            core.Navigate(_gateway.BaseUri.AbsoluteUri);
            await navCompleted.Task;
            _initialized = true;
        }
        catch (Exception error)
        {
            _initError = error.ToString();
            ShowFallback("工作台窗口初始化出错：" + error.Message);
        }
        finally
        {
            if (!_initialized)
            {
                _initTask = null;
            }
        }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (!IsSameOrigin(args.Source)) return;
        try
        {
            using var doc = JsonDocument.Parse(args.WebMessageAsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var typeProp) || typeProp.ValueKind != JsonValueKind.String)
            {
                return;
            }

            switch (typeProp.GetString())
            {
                case "theme":
                    if (root.TryGetProperty("theme", out var themeProp) && themeProp.ValueKind == JsonValueKind.String &&
                        themeProp.GetString() is { } mode && mode is "dark" or "light")
                    {
                        ApplyTitleBarTheme(mode);
                    }
                    break;

                case "window":
                    if (root.TryGetProperty("action", out var actionProp) && actionProp.ValueKind == JsonValueKind.String)
                    {
                        var edge = root.TryGetProperty("edge", out var edgeProp) && edgeProp.ValueKind == JsonValueKind.String
                            ? edgeProp.GetString()
                            : null;
                        var resolution = root.TryGetProperty("resolution", out var resProp) && resProp.ValueKind == JsonValueKind.String
                            ? resProp.GetString()
                            : null;
                        HandleWindowAction(actionProp.GetString(), edge, resolution);
                    }
                    break;

                case "appUpdate":
                    if (root.TryGetProperty("action", out var updateAction) && updateAction.ValueKind == JsonValueKind.String)
                    {
                        _ = _updater.HandleActionAsync(updateAction.GetString());
                    }
                    break;
            }
        }
        catch (Exception error)
        {
            Trace.TraceWarning("WebView2 message error: {0}", error.Message);
        }
    }

    private void HandleWindowAction(string? action, string? edge = null, string? resolution = null)
    {
        switch (action)
        {
            case "minimize":
                WindowState = WindowState.Minimized;
                break;
            case "maximize":
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                PostWindowState();
                break;
            case "setResolution":
                ApplyResolution(resolution);
                PostWindowState();
                break;
            case "close":
                Close();
                break;
            case "drag":
                BeginWindowDragOrToggleMaximize();
                break;
            case "resize":
                BeginWindowResize(edge);
                break;
            case "flashTaskbar":
                FlashTaskbarIfUnfocused();
                break;
        }
    }

    private void FlashTaskbarIfUnfocused()
    {
        if (IsActive && WindowState != WindowState.Minimized) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var info = new FlashWInfo
        {
            cbSize = (uint)Marshal.SizeOf<FlashWInfo>(),
            hwnd = hwnd,
            dwFlags = FlashwAll | FlashwTimerNoFg,
            uCount = 4,
            dwTimeout = 0
        };
        _ = FlashWindowEx(ref info);
    }

    private void BeginWindowResize(string? edge)
    {
        if (WindowState == WindowState.Maximized) return;
        var hitTest = edge switch
        {
            "left" => HtLeft,
            "right" => HtRight,
            "top" => HtTop,
            "topLeft" => HtTopLeft,
            "topRight" => HtTopRight,
            "bottom" => HtBottom,
            "bottomLeft" => HtBottomLeft,
            "bottomRight" => HtBottomRight,
            _ => 0
        };
        if (hitTest == 0) return;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero && (GetAsyncKeyState(VkLbutton) & 0x00008000) != 0)
        {
            ReleaseCapture();
            SendMessage(hwnd, WmNclButtonDown, (IntPtr)hitTest, IntPtr.Zero);
        }
    }

    private void BeginWindowDragOrToggleMaximize()
    {
        var now = Environment.TickCount64;
        var currentPoint = GetCursorPos(out var pt) ? new Point(pt.X, pt.Y) : default;
        var isDoubleClick = now - _lastDragTicks <= 450
            && Math.Abs(currentPoint.X - _lastDragPoint.X) <= 6
            && Math.Abs(currentPoint.Y - _lastDragPoint.Y) <= 6;
        _lastDragTicks = now;
        _lastDragPoint = currentPoint;

        if (isDoubleClick)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            PostWindowState();
            return;
        }

        // WebView2 子窗口捕获鼠标后 WPF DragMove 会失效，改用 Win32 ReleaseCapture + WM_NCLBUTTONDOWN(HTCAPTION)
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero && (GetAsyncKeyState(VkLbutton) & 0x8000) != 0)
        {
            ReleaseCapture();
            SendMessage(hwnd, WmNclButtonDown, (IntPtr)HtCaption, IntPtr.Zero);
            return;
        }

        try { DragMove(); } catch { }
    }

    private void PostWebMessageJsonFromAnyThread(string json)
    {
        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                Browser.CoreWebView2?.PostWebMessageAsJson(json);
            }
            catch
            {
            }
        });
    }

    private void PostWindowState()
    {
        if (Browser.CoreWebView2 is not { } core) return;
        core.PostWebMessageAsJson(JsonSerializer.Serialize(new
        {
            type = "windowState",
            maximized = WindowState == WindowState.Maximized,
            appAvatarUrl = "/avatars/app.png"
        }));
    }

    private void ApplyTitleBarTheme(string theme)
    {
        var isDark = !string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase);
        _currentTheme = isDark ? "dark" : "light";
        _onThemeChanged(_currentTheme);

        if (FindResource("brush.background.canvas") is SolidColorBrush brush)
        {
            Browser.DefaultBackgroundColor = System.Drawing.Color.FromArgb(brush.Color.A, brush.Color.R, brush.Color.G, brush.Color.B);
        }

        ApplyWindowChromeRounding(_currentTheme);
    }

    private void ApplyWindowChromeRounding(string theme)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        var isDark = !string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase);
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            var darkAttr = isDark ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref darkAttr, sizeof(int));

            // Windows 11 原生圆角矩形（最大化时自动切回直角以贴合屏幕边缘）
            var cornerPref = WindowState == WindowState.Maximized ? DwmwcpDoNotRound : DwmwcpRound;
            _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref cornerPref, sizeof(int));

            // 细微的 DWM 边框色调（BGR 格式）
            var borderColor = isDark ? 0x002E3033 : 0x00C8D6D9;
            _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref borderColor, sizeof(int));
        }
    }

    private bool IsSameOrigin(string url)
    {
        if (_activeBaseUri is null || !Uri.TryCreate(url, UriKind.Absolute, out var target))
        {
            return false;
        }

        return Uri.Compare(target, _activeBaseUri, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;
    }

    private static void OpenExternalUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var target) || target.Scheme is not ("http" or "https"))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(target.AbsoluteUri) { UseShellExecute = true });
        }
        catch
        {
        }
    }

    private void ShowFallback(string detail)
    {
        Browser.Visibility = Visibility.Collapsed;
        FallbackPanel.Visibility = Visibility.Visible;
        FallbackDetail.Text = detail;
    }

    private void OnOpenExternalBrowserClick(object sender, RoutedEventArgs e)
    {
        if (_activeBaseUri is null) return;
        var code = _gateway.CreateExchangeCode();
        var uri = new Uri(_activeBaseUri, $"?code={Uri.EscapeDataString(code)}");
        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }

    private async void OnRetryInitializeClick(object sender, RoutedEventArgs e) =>
        await EnsureInitializedAsync();

    private const int VkLbutton = 0x01;
    private const int WmNclButtonDown = 0x00A1;
    private const int HtCaption = 2;
    private const int HtLeft = 10;
    private const int HtRight = 11;
    private const int HtTop = 12;
    private const int HtTopLeft = 13;
    private const int HtTopRight = 14;
    private const int HtBottom = 15;
    private const int HtBottomLeft = 16;
    private const int HtBottomRight = 17;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwcpDoNotRound = 1;
    private const int DwmwcpRound = 2;
    private const uint MonitorDefaultToPrimary = 1;
    private const uint MonitorDefaultToNearest = 2;
    private const int MdtEffectiveDpi = 0;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public int cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint pt);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint pt, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private const uint FlashwAll = 0x00000003;
    private const uint FlashwTimerNoFg = 0x0000000C;

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashWInfo
    {
        public uint cbSize;
        public IntPtr hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }

    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FlashWInfo pwfi);
}
