using System.Runtime.InteropServices;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Native;
using DesktopPallet.Host.Rendering;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using AlphaMode = Vortice.DCommon.AlphaMode;
using D2DFeatureLevel = Vortice.Direct2D1.FeatureLevel;

namespace DesktopPallet.Host.Widgets;

/// <summary>
/// 媒体源选择弹窗：点击插件左下角设置按钮时弹出，
/// 列出当前向系统注册媒体会话的应用，选中后把 appId 交给宿主写回实例存储并重载托盘；
/// 无媒体源时显示状态提示并把"确定"作为重新检测入口。
/// 与宿主共用同一 UI 线程消息循环。窗口采用自绘一体化 Liquid Glass 标题栏（与其它对话框一致），
/// 列表/按钮仍为原生标准控件。
/// </summary>
internal sealed class MediaSourceDialog : IDisposable
{
    private const string ClassName = "DesktopPalletMediaSourceDialog";
    private const int IdList = 1001;
    private const int IdOk = 1002;
    private const int IdCancel = 1003;

    private const uint WM_COMMAND = 0x0111;
    private const uint LBS_NOTIFY = 0x0001;
    private const uint LBS_HASSTRINGS = 0x0040;
    private const uint WS_BORDER = 0x00800000;
    private const uint WS_VSCROLL = 0x00200000;
    private const uint BS_DEFPUSHBUTTON = 0x0001;
    private const uint LB_ADDSTRING = 0x0180;
    private const uint LB_GETCURSEL = 0x0188;
    private const uint LB_SETCURSEL = 0x0186;
    private const int LBN_DBLCLK = 2;

    private static readonly Dictionary<IntPtr, MediaSourceDialog> Instances = new();
    private static Win32.WndProc? _classProc;
    private static bool _classRegistered;
    private static MediaSourceDialog? _current;
    private static Action<string>? _log;

    private readonly IntPtr _hwnd;
    private readonly IntPtr _list;
    private readonly IntPtr _font;
    private readonly List<string> _appIds = new();
    private readonly Action<string> _onSelected;
    private readonly Action? _onRetry;
    private bool _disposed;

    // 自绘一体化标题栏
    private ID2D1Factory1? _d2dFactory;
    private IDWriteFactory? _dwrite;
    private ID2D1HwndRenderTarget? _rt;
    private IDWriteTextFormat? _titleFormat;
    private float _scale = 1f;
    private float _titleBarH;
    private int _width, _height;
    private bool _light = true;
    private bool _closeHover;
    private bool _closePressed;

    /// <summary>打开（或置前）媒体源选择弹窗。sources 为 (appId, 显示标签)，current 为当前选中 appId。</summary>
    public static MediaSourceDialog? Open(IReadOnlyList<(string AppId, string Label)> sources,
        string current, Action<string> onSelected, Action<string>? log = null, Action? onRetry = null)
    {
        _log = log;
        if (_current != null && !_current._disposed && Win32.IsWindow(_current._hwnd))
        {
            Win32.SetForegroundWindow(_current._hwnd);
            Win32.SetFocus(_current._list);
            return _current;
        }
        try
        {
            var dlg = new MediaSourceDialog(sources, current, onSelected, onRetry);
            _current = dlg;
            return dlg;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"media-source-dialog-fail: {ex.Message}");
            return null;
        }
    }

    private MediaSourceDialog(IReadOnlyList<(string AppId, string Label)> sources,
        string current, Action<string> onSelected, Action? onRetry)
    {
        _onSelected = onSelected;
        _onRetry = onRetry;
        EnsureClass();

        uint dpi = Win32.GetDpiForSystem();
        if (dpi == 0) dpi = 96;
        _scale = Math.Max(1f, dpi / 96f);
        float scale = _scale;
        _light = MetricsResolver.ReadAppsUseLightTheme();

        int clientW = (int)Math.Round(360 * scale);
        int clientH = (int)Math.Round(250 * scale);
        // 自绘一体化标题栏：去掉系统 WS_CAPTION，客户区额外增加标题栏高度
        _titleBarH = GlassTitleBar.Height(scale);
        clientH += (int)Math.Round(_titleBarH);
        const uint style = Win32.WS_POPUP | Win32.WS_THICKFRAME | Win32.WS_CLIPCHILDREN;
        var rc = new Win32.RECT { Left = 0, Top = 0, Right = clientW, Bottom = clientH };
        Win32.AdjustWindowRectExForDpi(ref rc, style, false, 0, dpi);
        int winW = rc.Right - rc.Left;
        int winH = rc.Bottom - rc.Top;
        int x = (Win32.GetSystemMetrics(0) - winW) / 2;
        int y = (Win32.GetSystemMetrics(1) - winH) / 2;

        _hwnd = Win32.CreateWindowExW(0, ClassName, "选择媒体源", style, x, y, winW, winH,
            IntPtr.Zero, IntPtr.Zero, Win32.GetModuleHandleW(null), IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
            throw new InvalidOperationException("CreateWindowExW(media-source) failed, err=" + Marshal.GetLastWin32Error());
        Instances[_hwnd] = this;

        Win32.GetClientRect(_hwnd, out var cr);
        _width = Math.Max(1, cr.Right - cr.Left);
        _height = Math.Max(1, cr.Bottom - cr.Top);

        // 自绘标题栏渲染器
        try
        {
            _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>(Vortice.Direct2D1.FactoryType.SingleThreaded);
            _dwrite = DWrite.DWriteCreateFactory<IDWriteFactory>();
            var props = new RenderTargetProperties(RenderTargetType.Default,
                new Vortice.DCommon.PixelFormat(Vortice.DXGI.Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied), 96f, 96f,
                RenderTargetUsage.None, D2DFeatureLevel.Default);
            _rt = _d2dFactory.CreateHwndRenderTarget(props, new HwndRenderTargetProperties
            {
                Hwnd = _hwnd,
                PixelSize = new SizeI(_width, _height),
                PresentOptions = PresentOptions.None,
            });
            _titleFormat = _dwrite.CreateTextFormat("Segoe UI", FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, 13f * scale);
            _titleFormat.WordWrapping = WordWrapping.NoWrap;
            _titleFormat.TextAlignment = TextAlignment.Leading;
            _titleFormat.ParagraphAlignment = ParagraphAlignment.Center;
        }
        catch { _rt = null; }

        try
        {
            int darkAttr = _light ? 0 : 1;
            Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkAttr, sizeof(int));
            int round = Win32.DWMWCP_ROUND;
            Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
            var margins = new Win32.MARGINS(0, 0, 1, 0);
            Win32.DwmExtendFrameIntoClientArea(_hwnd, ref margins);
        }
        catch { }

        _font = Win32.CreateFontW(-(int)Math.Round(14 * scale), 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
        bool dark = !_light;

        int pad = (int)Math.Round(14 * scale);
        int btnW = (int)Math.Round(88 * scale);
        int btnH = (int)Math.Round(30 * scale);
        int gap = (int)Math.Round(8 * scale);
        int titlePad = (int)Math.Round(_titleBarH);
        int listTop = titlePad + pad + (int)Math.Round(24 * scale);
        int listH = clientH - listTop - btnH - pad * 2;
        int listW = clientW - pad * 2;

        string hintText = sources.Count == 0
            ? "未检测到媒体源，请先在音乐软件或浏览器中播放媒体："
            : "选择要在媒体控制插件中显示的媒体源：";
        var hint = Win32.CreateWindowExW(0, "STATIC", hintText,
            Win32.WS_CHILD | Win32.WS_VISIBLE, pad, titlePad + pad, listW, (int)Math.Round(20 * scale),
            _hwnd, IntPtr.Zero, Win32.GetModuleHandleW(null), IntPtr.Zero);
        if (hint != IntPtr.Zero) Win32.SendMessageW(hint, Win32.WM_SETFONT, _font, new IntPtr(1));

        _list = Win32.CreateWindowExW(0, "LISTBOX", "",
            Win32.WS_CHILD | Win32.WS_VISIBLE | Win32.WS_TABSTOP | WS_BORDER | WS_VSCROLL | LBS_NOTIFY | LBS_HASSTRINGS,
            pad, listTop, listW, Math.Max(40, listH),
            _hwnd, new IntPtr(IdList), Win32.GetModuleHandleW(null), IntPtr.Zero);
        if (_list != IntPtr.Zero)
        {
            Win32.SendMessageW(_list, Win32.WM_SETFONT, _font, new IntPtr(1));
            if (dark) Win32.SetWindowTheme(_list, "DarkMode_Explorer", null);
            int selected = 0;
            for (int i = 0; i < sources.Count; i++)
            {
                _appIds.Add(sources[i].AppId);
                Win32.SendMessageStringW(_list, LB_ADDSTRING, IntPtr.Zero, sources[i].Label);
                if (string.Equals(sources[i].AppId, current, StringComparison.OrdinalIgnoreCase)) selected = i;
            }
            if (sources.Count > 0) Win32.SendMessageW(_list, LB_SETCURSEL, new IntPtr(selected), IntPtr.Zero);
            else Win32.SendMessageStringW(_list, LB_ADDSTRING, IntPtr.Zero,
                "（当前没有检测到媒体源，点击“确定”重新检测）");
        }

        int btnY = clientH - pad - btnH;
        int okX = clientW - pad - btnW * 2 - gap;
        var ok = Win32.CreateWindowExW(0, "BUTTON", "确定",
            Win32.WS_CHILD | Win32.WS_VISIBLE | Win32.WS_TABSTOP | BS_DEFPUSHBUTTON,
            okX, btnY, btnW, btnH, _hwnd, new IntPtr(IdOk), Win32.GetModuleHandleW(null), IntPtr.Zero);
        var cancel = Win32.CreateWindowExW(0, "BUTTON", "取消",
            Win32.WS_CHILD | Win32.WS_VISIBLE | Win32.WS_TABSTOP,
            clientW - pad - btnW, btnY, btnW, btnH, _hwnd, new IntPtr(IdCancel), Win32.GetModuleHandleW(null), IntPtr.Zero);
        if (ok != IntPtr.Zero) Win32.SendMessageW(ok, Win32.WM_SETFONT, _font, new IntPtr(1));
        if (cancel != IntPtr.Zero) Win32.SendMessageW(cancel, Win32.WM_SETFONT, _font, new IntPtr(1));

        Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
        Win32.UpdateWindow(_hwnd);
        Win32.SetForegroundWindow(_hwnd);
        if (_list != IntPtr.Zero) Win32.SetFocus(_list);
    }

    private static void EnsureClass()
    {
        if (_classRegistered) return;
        _classProc = StaticWndProc;
        var wc = new Win32.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<Win32.WNDCLASSEXW>(),
            style = 0x0008,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_classProc),
            hInstance = Win32.GetModuleHandleW(null),
            hIcon = Win32.LoadAppIcon(32),
            hCursor = Win32.LoadCursorW(IntPtr.Zero, new IntPtr(Win32.IDC_ARROW)),
            lpszClassName = ClassName,
        };
        Win32.RegisterClassExW(ref wc);
        _classRegistered = true;
    }

    private static IntPtr StaticWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (Instances.TryGetValue(hWnd, out var self)) return self.WndProc(msg, wParam, lParam);
        return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private IntPtr WndProc(uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == Win32.WM_NCCALCSIZE)
        {
            // 无边框窗口：客户区扩展到整个窗口
            if (wParam != IntPtr.Zero) return IntPtr.Zero;
            return Win32.DefWindowProcW(_hwnd, msg, wParam, lParam);
        }
        if (msg == Win32.WM_NCHITTEST)
        {
            var pt = new Win32.POINT
            {
                X = (short)(lParam.ToInt64() & 0xFFFF),
                Y = (short)((lParam.ToInt64() >> 16) & 0xFFFF),
            };
            Win32.ScreenToClient(_hwnd, ref pt);
            var titleRect = new System.Drawing.RectangleF(0, 0, _width, _titleBarH);
            if (GlassTitleBar.CloseButtonRect(titleRect, _scale).Contains(pt.X, pt.Y)) return new IntPtr(Win32.HTCLIENT);
            if (titleRect.Contains(pt.X, pt.Y)) return new IntPtr(Win32.HTCAPTION);
            return new IntPtr(Win32.HTCLIENT);
        }
        if (msg == Win32.WM_NCACTIVATE) return new IntPtr(1);
        if (msg == Win32.WM_ERASEBKGND) return new IntPtr(1);
        if (msg == Win32.WM_PAINT)
        {
            var ps = new Win32.PAINTSTRUCT();
            Win32.BeginPaint(_hwnd, out ps);
            Draw();
            Win32.EndPaint(_hwnd, ref ps);
            return IntPtr.Zero;
        }
        if (msg == Win32.WM_SIZE)
        {
            _width = Math.Max(1, (int)(lParam.ToInt64() & 0xFFFF));
            _height = Math.Max(1, (int)((lParam.ToInt64() >> 16) & 0xFFFF));
            try { _rt?.Resize(new SizeI(_width, _height)); } catch { }
            return IntPtr.Zero;
        }
        if (msg == Win32.WM_MOUSEMOVE)
        {
            var pt = new Win32.POINT
            {
                X = (short)(lParam.ToInt64() & 0xFFFF),
                Y = (short)((lParam.ToInt64() >> 16) & 0xFFFF),
            };
            var titleRect = new System.Drawing.RectangleF(0, 0, _width, _titleBarH);
            bool hover = GlassTitleBar.CloseButtonRect(titleRect, _scale).Contains(pt.X, pt.Y);
            if (hover != _closeHover) { _closeHover = hover; Invalidate(); }
            return IntPtr.Zero;
        }
        if (msg == Win32.WM_LBUTTONDOWN)
        {
            var pt = new Win32.POINT
            {
                X = (short)(lParam.ToInt64() & 0xFFFF),
                Y = (short)((lParam.ToInt64() >> 16) & 0xFFFF),
            };
            var titleRect = new System.Drawing.RectangleF(0, 0, _width, _titleBarH);
            if (GlassTitleBar.CloseButtonRect(titleRect, _scale).Contains(pt.X, pt.Y))
            {
                _closePressed = true;
                Win32.SetCapture(_hwnd);
                Invalidate();
                return IntPtr.Zero;
            }
            return Win32.DefWindowProcW(_hwnd, msg, wParam, lParam);
        }
        if (msg == Win32.WM_LBUTTONUP)
        {
            if (_closePressed)
            {
                _closePressed = false;
                Win32.ReleaseCapture();
                var pt = new Win32.POINT
                {
                    X = (short)(lParam.ToInt64() & 0xFFFF),
                    Y = (short)((lParam.ToInt64() >> 16) & 0xFFFF),
                };
                Invalidate();
                if (GlassTitleBar.CloseButtonRect(new System.Drawing.RectangleF(0, 0, _width, _titleBarH), _scale).Contains(pt.X, pt.Y))
                    Close();
                return IntPtr.Zero;
            }
            return Win32.DefWindowProcW(_hwnd, msg, wParam, lParam);
        }
        if (msg == Win32.WM_CAPTURECHANGED)
        {
            if (_closePressed) { _closePressed = false; Invalidate(); }
            return IntPtr.Zero;
        }
        if (msg == WM_COMMAND)
        {
            int id = (int)(wParam.ToInt64() & 0xFFFF);
            int code = (int)((wParam.ToInt64() >> 16) & 0xFFFF);
            if (id == IdCancel) { Close(); return IntPtr.Zero; }
            if (id == IdOk || (id == IdList && code == LBN_DBLCLK)) { Commit(); return IntPtr.Zero; }
        }
        else if (msg == Win32.WM_CLOSE) { Close(); return IntPtr.Zero; }
        else if (msg == Win32.WM_DESTROY)
        {
            Instances.Remove(_hwnd);
            if (ReferenceEquals(_current, this)) _current = null;
        }
        return Win32.DefWindowProcW(_hwnd, msg, wParam, lParam);
    }

    private void Invalidate()
    {
        if (_hwnd != IntPtr.Zero) Win32.InvalidateRect(_hwnd, IntPtr.Zero, false);
    }

    private void Draw()
    {
        var rt = _rt;
        if (rt == null) return;
        float s = Math.Max(0.5f, _scale);
        rt.BeginDraw();
        rt.Clear(new Color4(0, 0, 0, 0));
        // Liquid Glass 背景（覆盖含标题栏的完整客户区）
        LiquidGlass.DrawGlassPanel(rt, new System.Drawing.RectangleF(0.5f * s, 0.5f * s,
            Math.Max(1f, _width - 1f * s), Math.Max(1f, _height - 1f * s)), 12f * s, s,
            _light, 0x00, 0x67, 0xC0);
        // 一体化标题：不画独立玻璃条，标题文字直接浮在统一玻璃面板上
        var titleRect = new System.Drawing.RectangleF(0, 0, _width, _titleBarH);
        if (_titleFormat != null)
        {
            using var titleBrush = rt.CreateSolidColorBrush(_light ? C(0x14, 0x18, 0x1F) : C(0xF5, 0xF7, 0xFA));
            var textRect = new System.Drawing.RectangleF(titleRect.X + 16f * s, titleRect.Y,
                Math.Max(1f, titleRect.Width - 16f * s - GlassTitleBar.CloseButtonSize * s), titleRect.Height);
            rt.DrawText("选择媒体源", _titleFormat, new Rect(textRect.X, textRect.Y, textRect.Width, textRect.Height), titleBrush);
        }
        // 关闭按钮
        var closeRect = GlassTitleBar.CloseButtonRect(titleRect, s);
        if (_closePressed)
        {
            using var pressBrush = rt.CreateSolidColorBrush(_light ? C(0, 0, 0, 34) : C(255, 255, 255, 40));
            rt.FillRoundedRectangle(new RoundedRectangle(closeRect, 8f * s, 8f * s), pressBrush);
        }
        else if (_closeHover)
        {
            using var hoverBrush = rt.CreateSolidColorBrush(_light ? C(0, 0, 0, 20) : C(255, 255, 255, 26));
            rt.FillRoundedRectangle(new RoundedRectangle(closeRect, 8f * s, 8f * s), hoverBrush);
        }
        rt.EndDraw();
    }

    private static Color4 C(byte r, byte g, byte b, byte a = 255) => new(r / 255f, g / 255f, b / 255f, a / 255f);

    private void Commit()
    {
        if (_list == IntPtr.Zero) { Close(); return; }
        if (_appIds.Count == 0)
        {
            // 无媒体源时"确定"作为重新检测入口，避免点击无反馈
            Close();
            try { _onRetry?.Invoke(); }
            catch (Exception ex) { _log?.Invoke($"media-source-retry-fail: {ex.Message}"); }
            return;
        }
        int sel = (int)Win32.SendMessageW(_list, LB_GETCURSEL, IntPtr.Zero, IntPtr.Zero).ToInt64();
        if (sel < 0 || sel >= _appIds.Count) { Close(); return; }
        string appId = _appIds[sel];
        Close();
        try { _onSelected(appId); }
        catch (Exception ex) { _log?.Invoke($"media-source-select-fail: {ex.Message}"); }
    }

    private void Close()
    {
        if (_disposed) return;
        Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hwnd != IntPtr.Zero) Win32.DestroyWindow(_hwnd);
        if (_font != IntPtr.Zero) Win32.DeleteObject(_font);
        _titleFormat?.Dispose(); _titleFormat = null;
        try { _rt?.Dispose(); } catch { }
        _rt = null;
        try { _dwrite?.Dispose(); } catch { }
        try { _d2dFactory?.Dispose(); } catch { }
        if (ReferenceEquals(_current, this)) _current = null;
    }
}
