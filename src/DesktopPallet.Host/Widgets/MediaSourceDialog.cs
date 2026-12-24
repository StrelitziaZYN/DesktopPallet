using System.Runtime.InteropServices;
using DesktopPallet.Core;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Native;
using DesktopPallet.Host.Rendering;
using DesktopPallet.Host.Services;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;

namespace DesktopPallet.Host.Widgets;

/// <summary>
/// 媒体源选择弹窗：点击插件左下角设置按钮时弹出，
/// 列出当前向系统注册媒体会话的应用，选中后把 appId 交给宿主写回实例存储并重载托盘；
/// 无媒体源时显示状态提示并把"确定"作为重新检测入口。
/// 与宿主共用同一 UI 线程消息循环，并与托盘 / 其它对话框共用 GlassSurface 绘制引擎；
/// 窗口按 8 区外延模型：3×2 格功能区（336×294）+ 四边 2/5 格外延（45 / 59），无标题栏，
/// 标题入区 6 底部居中胶囊、关闭固定在区 3 右上；列表/按钮仍为原生标准控件。
/// </summary>
internal sealed class MediaSourceDialog : ShellWindow, IDisposable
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

    // 与托盘共用的单一绘制引擎（RenderDevicePool + ID2D1DeviceContext + DComp 合成交换链）
    private readonly GlassSurface _surface;
    private IDWriteTextFormat? _iconFormat;
    private readonly float _scale = 1f;
    private readonly DesktopMetrics _metrics;
    private readonly float _topBandH;
    private int _width, _height;
    private bool _light;
    private bool _closeHover;
    private bool _closePressed;
    // 本帧内容层条目表：区 3 关闭按钮按 Id 查表，命中与绘制共用同一份 Rect/状态。
    private readonly DisplayList _display = new();
    // 面板 rimlight 光向随光标倾斜；-1 表示已离开窗口，回退固定光向。
    private int _pointerX = -1, _pointerY = -1;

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

        // 度量与 chrome 缩放唯一来源：Catalog 快照 + ExtWindowLayout.ChromeScale（弹窗不直读系统 DPI）。
        uint dpi = Catalog.Shared.Dpi;
        _metrics = Catalog.Shared.Metrics;
        _scale = Math.Max(1f, ExtWindowLayout.ChromeScale(_metrics, dpi / 96.0));
        float scale = _scale;
        // 主题解析唯一来源：ThemeService 快照；偏好变化经 Changed 同步已打开的弹窗。
        _light = ThemeService.Shared.Current.IsLight;

        // 8 区外延模型：3×2 格功能区 + 四边 2/5 格外延 = 426×412 @96dpi，无标题栏。
        int clientW = ExtWindowLayout.FrameWidth(_metrics, 3);
        int clientH = ExtWindowLayout.FrameHeight(_metrics, 2);
        _topBandH = WidgetGeometry.ExtY(_metrics);
        const uint style = Win32.WS_POPUP | Win32.WS_THICKFRAME | Win32.WS_CLIPCHILDREN;
        const uint exStyle = Win32.WS_EX_NOREDIRECTIONBITMAP;
        var rc = new Win32.RECT { Left = 0, Top = 0, Right = clientW, Bottom = clientH };
        Win32.AdjustWindowRectExForDpi(ref rc, style, false, 0, dpi);
        int winW = rc.Right - rc.Left;
        int winH = rc.Bottom - rc.Top;
        int x = (Win32.GetSystemMetrics(0) - winW) / 2;
        int y = (Win32.GetSystemMetrics(1) - winH) / 2;

        _hwnd = Win32.CreateWindowExW(exStyle, ClassName, "选择媒体源", style, x, y, winW, winH,
            IntPtr.Zero, IntPtr.Zero, Win32.GetModuleHandleW(null), IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
            throw new InvalidOperationException("CreateWindowExW(media-source) failed, err=" + Marshal.GetLastWin32Error());
        Instances[_hwnd] = this;

        Win32.GetClientRect(_hwnd, out var cr);
        _width = Math.Max(1, cr.Right - cr.Left);
        _height = Math.Max(1, cr.Bottom - cr.Top);

        // 与托盘 / 组件管理 / 创建托盘共用同一 GlassSurface 绘制引擎
        _surface = new GlassSurface(_hwnd, _width, _height);
        // 与托盘 _titleGlyphFormat / _btnGlyphFormat 同字号（FontSizeTitle）：外延区图标大小一致。
        _iconFormat = _surface.Pool.DWriteFactory.CreateTextFormat("Segoe MDL2 Assets", FontWeight.Normal,
            FontStyle.Normal, FontStretch.Normal, Fluent2.FontSizeTitle * scale);
        _iconFormat.WordWrapping = WordWrapping.NoWrap;
        _iconFormat.TextAlignment = TextAlignment.Center;
        _iconFormat.ParagraphAlignment = ParagraphAlignment.Center;

        try
        {
            int darkAttr = _light ? 0 : 1;
            Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkAttr, sizeof(int));
            // 【关键】关闭 DWM 系统圆角与框架延伸，窗口形状完全由自绘面板圆角路径决定，
            // 否则系统圆角半径与 CornerPanel 不一致，圆角处会留下月牙形空隙与系统灰弧。
            int round = Win32.DWMWCP_DONOTROUND;
            Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        }
        catch { }

        _font = Win32.CreateFontW(-(int)Math.Round(14 * scale), 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
        bool dark = !_light;

        // 功能区 = (45,59,336,294)；内容边距 14，全部原生控件落在功能区内部。
        var fn = ExtWindowLayout.FunctionRect(clientW, clientH, _metrics);
        int fnX = (int)Math.Round(fn.X), fnY = (int)Math.Round(fn.Y);
        int fnRight = (int)Math.Round(fn.Right), fnBottom = (int)Math.Round(fn.Bottom);
        int pad = (int)Math.Round(14 * scale);
        int listX = fnX + pad;
        int listW = (int)Math.Round(fn.Width - pad * 2);
        int hintY = fnY + (int)Math.Round(12 * scale);
        int hintH = (int)Math.Round(18 * scale);
        int listY = hintY + hintH + (int)Math.Round(8 * scale);
        int listH = (int)Math.Round(200 * scale);
        int btnW = (int)Math.Round(88 * scale);
        int btnH = (int)Math.Round(30 * scale);
        int gap = (int)Math.Round(8 * scale);
        int btnY = fnBottom - (int)Math.Round(44 * scale);
        int okX = fnRight - pad - btnW * 2 - gap;
        int cancelX = fnRight - pad - btnW;

        string hintText = sources.Count == 0
            ? "未检测到媒体源，请先在音乐软件或浏览器中播放媒体："
            : "选择要在媒体控制插件中显示的媒体源：";
        var hint = Win32.CreateWindowExW(0, "STATIC", hintText,
            Win32.WS_CHILD | Win32.WS_VISIBLE, listX, hintY, listW, hintH,
            _hwnd, IntPtr.Zero, Win32.GetModuleHandleW(null), IntPtr.Zero);
        if (hint != IntPtr.Zero) Win32.SendMessageW(hint, Win32.WM_SETFONT, _font, new IntPtr(1));

        _list = Win32.CreateWindowExW(0, "LISTBOX", "",
            Win32.WS_CHILD | Win32.WS_VISIBLE | Win32.WS_TABSTOP | WS_BORDER | WS_VSCROLL | LBS_NOTIFY | LBS_HASSTRINGS,
            listX, listY, listW, Math.Max(40, listH),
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

        var ok = Win32.CreateWindowExW(0, "BUTTON", "确定",
            Win32.WS_CHILD | Win32.WS_VISIBLE | Win32.WS_TABSTOP | BS_DEFPUSHBUTTON,
            okX, btnY, btnW, btnH, _hwnd, new IntPtr(IdOk), Win32.GetModuleHandleW(null), IntPtr.Zero);
        var cancel = Win32.CreateWindowExW(0, "BUTTON", "取消",
            Win32.WS_CHILD | Win32.WS_VISIBLE | Win32.WS_TABSTOP,
            cancelX, btnY, btnW, btnH, _hwnd, new IntPtr(IdCancel), Win32.GetModuleHandleW(null), IntPtr.Zero);
        if (ok != IntPtr.Zero) Win32.SendMessageW(ok, Win32.WM_SETFONT, _font, new IntPtr(1));
        if (cancel != IntPtr.Zero) Win32.SendMessageW(cancel, Win32.WM_SETFONT, _font, new IntPtr(1));

        Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
        Win32.UpdateWindow(_hwnd);
        Win32.SetForegroundWindow(_hwnd);
        if (_list != IntPtr.Zero) Win32.SetFocus(_list);
        ThemeService.Shared.Changed += OnThemeChanged;
    }

    /// <summary>主题偏好变化后同步已打开弹窗的深浅色与 DWM 属性。</summary>
    private void OnThemeChanged(ThemeService.ThemeState state)
    {
        if (_disposed) return;
        _light = state.IsLight;
        try
        {
            int darkAttr = _light ? 0 : 1;
            Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkAttr, sizeof(int));
        }
        catch { }
        Invalidate();
    }

    /// <summary>区 3 右上关闭按钮：与托盘同源的 8 区外延几何。</summary>
    private System.Drawing.RectangleF CloseRect =>
        ExtWindowLayout.Chrome(_width, _height, _scale, _metrics, 0f).Close;

    // ---- ShellWindow 外延壳契约：几何与命中全部取自与托盘同源的 ExtWindowLayout ----
    protected override System.Drawing.RectangleF ContentRect =>
        ExtWindowLayout.FunctionRect(_width, _height, _metrics);
    protected override System.Drawing.RectangleF CloseButtonRect => CloseRect;
    protected override float CaptionHeight => _topBandH;
    protected override ChromeLayout CurrentChrome =>
        ExtWindowLayout.Chrome(_width, _height, _scale, _metrics, 0f);

    /// <summary>指针离开窗口：回退光向、清除关闭按钮悬停，与托盘/对话框同一语义。</summary>
    protected override void OnPointerLeave()
    {
        if (_pointerX != -1 || _pointerY != -1)
        {
            _pointerX = -1;
            _pointerY = -1;
            Invalidate();
        }
        if (_closeHover) { _closeHover = false; Invalidate(); }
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

    /// <summary>重建本帧条目表（布局/悬停状态变化后由命中路径调用，不影响悬浮动画）。</summary>
    private void BuildDisplay()
    {
        _display.ClearEntries();
        _display.Add(TrayButton.Close, DisplayEntryKind.Button, CloseRect, "media:close",
            new DisplayEntryState(_closeHover, _closePressed, true));
    }

    private bool HitClose(int x, int y)
        => _display.Hit(x, y, DisplayEntryKind.Button) == TrayButton.Close;

    private IntPtr WndProc(uint msg, IntPtr wParam, IntPtr lParam)
    {
        BuildDisplay();
        // 壳消息（NC / ERASEBKGND / MOUSELEAVE）由 ShellWindow 统一处理，业务消息留在本处。
        var shellResult = HandleShellMessage(_hwnd, msg, wParam, lParam, out bool shellHandled);
        if (shellHandled) return shellResult;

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
            try { _surface.Resize(_width, _height); } catch { }
            return IntPtr.Zero;
        }
        if (msg == Win32.WM_MOUSEMOVE)
        {
            var pt = new Win32.POINT
            {
                X = (short)(lParam.ToInt64() & 0xFFFF),
                Y = (short)((lParam.ToInt64() >> 16) & 0xFFFF),
            };
            // 面板与按钮的 rimlight 光向随光标倾斜，光标每次移动都需重绘。
            if (_pointerX != pt.X || _pointerY != pt.Y)
            {
                _pointerX = pt.X;
                _pointerY = pt.Y;
                Invalidate();
            }
            EnsureMouseLeaveTracking(_hwnd);
            bool hover = HitClose(pt.X, pt.Y);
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
            if (HitClose(pt.X, pt.Y))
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
                if (HitClose(pt.X, pt.Y)) Close();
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
        float s = Math.Max(0.5f, _scale);
        var rt = _surface.Dc;
        byte ar = 0x00, ag = 0x67, ab = 0xC0;
        _surface.BeginFrame();

        // 与托盘完全同源的 Liquid Glass 面板（覆盖完整窗口含四边外延带）：纯色 90% 基底
        // + 同心路径的灰色 1px 细边框，不再叠加任何渐变 rim / 镜面高光。
        var panel = new System.Drawing.RectangleF(0.5f * s, 0.5f * s,
            Math.Max(1f, _width - 1f * s), Math.Max(1f, _height - 1f * s));
        LiquidGlass.DrawPanel(rt, _surface.Noise, panel, Fluent2.CornerPanel * s, s, _light, ar, ag, ab);

        // 区 6 标题胶囊整体移除：胶囊衬底、图标与文字都不再绘制，标题位留空。
        // Chrome 仍用于取区 3 关闭按钮矩形；titleTextWidth 传 0 不再影响任何绘制。
        var chrome = ExtWindowLayout.Chrome(_width, _height, s, _metrics, 0f);

        // 区 3：右上关闭（32×scale），与托盘同源：pressed 用 SubtlePressed 填充，
        // hover 用 DrawGlassEdge（白光层 + 光向随光标倾斜的 rimlight 亮线）。
        var closeRect = chrome.Close;
        float closeR = Fluent2.CornerLarge * s;
        if (_closePressed)
        {
            using var pressBrush = rt.CreateSolidColorBrush(Fluent2.SubtlePressed(_light));
            rt.FillRoundedRectangle(new RoundedRectangle(closeRect, closeR, closeR), pressBrush);
        }
        else if (_closeHover)
        {
            HoverHighlight.DrawGlassEdge(rt, closeRect, closeR, _light, ar, ag, ab, s, 0.8f,
                _pointerX, _pointerY);
        }
        // 与托盘一致：字形铺满整个 32×scale 按钮盒、居中。
        using var glyphBrush2 = rt.CreateSolidColorBrush(Fluent2.IconDefault(_light));
        rt.DrawText("\uE711", _iconFormat!,
            new Rect(closeRect.X, closeRect.Y, closeRect.Width, closeRect.Height), glyphBrush2);

        _surface.EndFrame();
    }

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
        ThemeService.Shared.Changed -= OnThemeChanged;
        if (_hwnd != IntPtr.Zero) Win32.DestroyWindow(_hwnd);
        if (_font != IntPtr.Zero) Win32.DeleteObject(_font);
        _iconFormat?.Dispose(); _iconFormat = null;
        try { _surface.Dispose(); } catch { }
        if (ReferenceEquals(_current, this)) _current = null;
    }
}
