using System.Drawing;
using System.Runtime.InteropServices;
using DesktopPallet.Core;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Native;
using DesktopPallet.Host.Rendering;
using DesktopPallet.Host.Services;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using AntialiasMode = Vortice.Direct2D1.AntialiasMode;

namespace DesktopPallet.Host.Widgets;

/// <summary>
/// 媒体源选择弹窗：点击插件左下角设置按钮时弹出，
/// 列出当前向系统注册媒体会话的应用，选中后把 appId 交给宿主写回实例存储并重载托盘；
/// 无媒体源时显示状态提示并把"确定"作为重新检测入口。
/// 窗口按 8 区外延模型：4 列×3 行功能区（448×441）+ 四边 2/5 格外延（45 / 59），无标题栏，
/// 标题入区 6 底部居中纯文字、关闭固定在区 3 右上。
/// 【纯自绘】不使用任何 GDI 原生子窗口：在 WS_EX_NOREDIRECTIONBITMAP + DComp 合成交换链窗口上，
/// 原生 STATIC/LISTBOX/BUTTON 子窗口无法与合成帧稳定共存，会透出桌面壁纸；提示文本、列表、滚动条、
/// 按钮与悬停/按下反馈全部由 D2D 在本窗口表面绘制，命中与绘制共用同一份 MediaLayout 几何。
/// </summary>
internal sealed class MediaSourceDialog : ShellWindow, IDisposable
{
    private const string ClassName = "DesktopPalletMediaSourceDialog";
    private const int BtnNone = 0;
    private const int BtnOk = 1;
    private const int BtnCancel = 2;

    private static readonly Dictionary<IntPtr, MediaSourceDialog> Instances = new();
    private static Win32.WndProc? _classProc;
    private static bool _classRegistered;
    private static MediaSourceDialog? _current;
    private static Action<string>? _log;

    private readonly IntPtr _hwnd;
    /// <summary>规范 v2.1：dialogs["mediaSource"] 声明（文案/绑定/动作），几何与绘制仍由本窗口统一自绘。</summary>
    private readonly DialogSpec? _spec;
    private readonly List<(string AppId, string Label)> _sources = new();
    private readonly Action<string> _onSelected;
    private readonly Action? _onRetry;
    private bool _disposed;

    // 选择/滚动/悬停/按下状态（全部由自绘承担，无原生控件）
    private int _selected = -1;
    private int _rowTop;
    private int _hoverRow = -1;
    private int _hoverButton = BtnNone;
    private int _pressedButton = BtnNone;

    // 与托盘共用的单一绘制引擎（RenderDevicePool + ID2D1DeviceContext + DComp 合成交换链）
    private readonly GlassSurface _surface;
    /// <summary>T1.14：与托盘/对话框共用的帧条目表（命中与悬停按 Id 查表）。</summary>
    private readonly DisplayList _display = new();
    private ID2D1DeviceContext? _rt;
    private IDWriteTextFormat? _iconFormat;
    private IDWriteTextFormat? _hintFormat;
    private IDWriteTextFormat? _rowFormat;
    private IDWriteTextFormat? _btnFormat;
    private float _fmtScale = -1f;
    private float _scale = 1f;
    private DesktopMetrics _metrics;
    private float _topBandH;
    private int _width, _height;
    private bool _light;
    private bool _closeHover;
    private bool _closePressed;
    // 面板 rimlight 光向随光标倾斜；-1 表示已离开窗口，回退固定光向。
    private int _pointerX = -1, _pointerY = -1;

    // 面板强调色（与 LiquidGlass rim 光向 / 选区同源）
    private const byte AccentR = 0x00, AccentG = 0x67, AccentB = 0xC0;

    /// <summary>纯自绘内容区几何：构造、绘制、命中与 DPI 变更共用唯一计算。</summary>
    private readonly record struct MediaLayout(RectangleF Hint, RectangleF List, RectangleF Ok, RectangleF Cancel);

    /// <summary>打开（或置前）媒体源选择弹窗。sources 为 (appId, 显示标签)，current 为当前选中 appId。</summary>
    public static MediaSourceDialog? Open(IReadOnlyList<(string AppId, string Label)> sources,
        string current, Action<string> onSelected, Action<string>? log = null, Action? onRetry = null,
        DialogSpec? spec = null)
    {
        _log = log;
        if (_current != null && !_current._disposed && Win32.IsWindow(_current._hwnd))
        {
            Win32.ShowWindow(_current._hwnd, Win32.SW_SHOW);
            Win32.SetForegroundWindow(_current._hwnd);
            Win32.SetFocus(_current._hwnd);
            return _current;
        }
        try
        {
            var dlg = new MediaSourceDialog(sources, current, onSelected, onRetry, spec);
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
        string current, Action<string> onSelected, Action? onRetry, DialogSpec? spec)
    {
        _onSelected = onSelected;
        _onRetry = onRetry;
        _spec = spec;
        EnsureClass();

        // 度量与 chrome 缩放唯一来源：Catalog 快照 + ExtWindowLayout.ChromeScale（弹窗不直读系统 DPI）。
        uint dpi = Catalog.Shared.Dpi;
        _metrics = Catalog.Shared.Metrics;
        _scale = Math.Max(1f, ExtWindowLayout.ChromeScale(_metrics, dpi / 96.0));
        // 主题解析唯一来源：ThemeService 快照；偏好变化经 Changed 同步已打开的弹窗。
        _light = ThemeService.Shared.Current.IsLight;

        // 8 区外延模型：3 行×4 列功能区 + 四边 2/5 格外延 = 538×559 @96dpi，无标题栏。
        var cells = ExtWindowLayout.MediaSourceCells;
        int clientW = ExtWindowLayout.FrameWidth(_metrics, cells.Cols);
        int clientH = ExtWindowLayout.FrameHeight(_metrics, cells.Rows);
        _topBandH = WidgetGeometry.ExtY(_metrics);
        // 只用 WS_POPUP：不加 WS_THICKFRAME，窗口物理尺寸精确等于八区模型外框；无任何原生子窗口。
        const uint style = Win32.WS_POPUP;
        // 与托盘一致：DComp 合成交换链直接输出，无需系统重定向位图。
        const uint exStyle = Win32.WS_EX_NOREDIRECTIONBITMAP;
        int x = (Win32.GetSystemMetrics(0) - clientW) / 2;
        int y = (Win32.GetSystemMetrics(1) - clientH) / 2;

        _hwnd = Win32.CreateWindowExW(exStyle, ClassName, "选择媒体源", style, x, y, clientW, clientH,
            IntPtr.Zero, IntPtr.Zero, Win32.GetModuleHandleW(null), IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
            throw new InvalidOperationException("CreateWindowExW(media-source) failed, err=" + Marshal.GetLastWin32Error());
        Instances[_hwnd] = this;

        Win32.GetClientRect(_hwnd, out var cr);
        _width = Math.Max(1, cr.Right - cr.Left);
        _height = Math.Max(1, cr.Bottom - cr.Top);

        // 与托盘 / 组件管理 / 创建托盘共用同一 GlassSurface 绘制引擎
        _surface = new GlassSurface(_hwnd, _width, _height);
        _rt = _surface.Dc;

        // 媒体源清单（纯数据；绘制与提交都只读此表）
        for (int i = 0; i < sources.Count; i++)
        {
            _sources.Add(sources[i]);
            if (string.Equals(sources[i].AppId, current, StringComparison.OrdinalIgnoreCase)) _selected = i;
        }
        if (_sources.Count > 0 && _selected < 0) _selected = 0;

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

        Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
        Win32.UpdateWindow(_hwnd);
        Win32.SetForegroundWindow(_hwnd);
        Win32.SetFocus(_hwnd);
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

    /// <summary>指针离开窗口：回退光向、清除悬停，与托盘/对话框同一语义。</summary>
    protected override void OnPointerLeave()
    {
        bool changed = false;
        if (_pointerX != -1 || _pointerY != -1)
        {
            _pointerX = -1;
            _pointerY = -1;
            changed = true;
        }
        if (_closeHover) { _closeHover = false; changed = true; }
        if (_hoverRow != -1) { _hoverRow = -1; changed = true; }
        if (_hoverButton != BtnNone) { _hoverButton = BtnNone; changed = true; }
        if (changed) Invalidate();
    }

    private static void EnsureClass()
    {
        if (_classRegistered) return;
        _classProc = StaticWndProc;
        var wc = new Win32.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<Win32.WNDCLASSEXW>(),
            // CS_DBLCLKS: 列表行需要 WM_LBUTTONDBLCLK 双击直接确定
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

    // ---- 唯一布局计算：功能区 4×3 标准格，内容边距 18 ----
    private MediaLayout ComputeLayout()
    {
        float s = Math.Max(0.5f, _scale);
        var fn = ExtWindowLayout.FunctionRect(_width, _height, _metrics);
        float pad = 18f * s;
        float contentW = Math.Max(1f, fn.Width - pad * 2f);
        float hintY = fn.Y + 26f * s;
        float hintH = 22f * s;
        float listY = hintY + hintH + 10f * s;
        float btnW = 92f * s;
        float btnH = 34f * s;
        float gap = 10f * s;
        float btnY = fn.Bottom - pad - btnH;
        float listH = Math.Max(40f * s, btnY - 16f * s - listY);
        var hint = new RectangleF(fn.X + pad, hintY, contentW, hintH);
        var list = new RectangleF(fn.X + pad, listY, contentW, listH);
        var cancel = new RectangleF(fn.Right - pad - btnW, btnY, btnW, btnH);
        var ok = new RectangleF(cancel.X - gap - btnW, btnY, btnW, btnH);
        return new MediaLayout(hint, list, ok, cancel);
    }

    private float RowHeight => Math.Max(1f, 32f * Math.Max(0.5f, _scale));
    private float ListPad => Math.Max(1f, 6f * Math.Max(0.5f, _scale));

    private int VisibleRows(MediaLayout l)
        => Math.Max(1, (int)Math.Floor(Math.Max(1f, l.List.Height - ListPad * 2f) / RowHeight));

    private void ClampRowTop(MediaLayout l)
    {
        int visible = VisibleRows(l);
        int maxTop = Math.Max(0, _sources.Count - visible);
        _rowTop = Math.Clamp(_rowTop, 0, maxTop);
    }

    private int HitRow(int x, int y, MediaLayout l)
    {
        if (_sources.Count == 0) return -1;
        if (x < l.List.X || x > l.List.Right || y < l.List.Y || y > l.List.Bottom) return -1;
        float innerTop = l.List.Y + ListPad;
        float rel = y - innerTop;
        if (rel < 0) return -1;
        int row = (int)(rel / RowHeight);
        int idx = _rowTop + row;
        return idx >= 0 && idx < _sources.Count ? idx : -1;
    }

    private int HitButton(int x, int y, MediaLayout l)
    {
        if (l.Ok.Contains(x, y)) return BtnOk;
        if (l.Cancel.Contains(x, y)) return BtnCancel;
        return BtnNone;
    }

    private void EnsureRowVisible(int idx, MediaLayout l)
    {
        int visible = VisibleRows(l);
        if (idx < _rowTop) _rowTop = idx;
        else if (idx >= _rowTop + visible) _rowTop = idx - visible + 1;
        ClampRowTop(l);
    }

    // ---- 文本格式：随缩放重建（DPI 变更时 _fmtScale 置 -1） ----
    private void EnsureFormats(float scale)
    {
        if (_hintFormat != null && Math.Abs(_fmtScale - scale) < 0.001f) return;
        DisposeFormats();
        float s = Math.Max(0.5f, scale);
        _fmtScale = s;
        var dw = _surface.Pool.DWriteFactory;

        // 与托盘 _titleGlyphFormat / _btnGlyphFormat 同字号（FontSizeTitle）：外延区图标大小一致。
        _iconFormat = dw.CreateTextFormat("Segoe MDL2 Assets", FontWeight.Normal, FontStyle.Normal,
            FontStretch.Normal, Fluent2.FontSizeTitle * s);
        _iconFormat.WordWrapping = WordWrapping.NoWrap;
        _iconFormat.TextAlignment = TextAlignment.Center;
        _iconFormat.ParagraphAlignment = ParagraphAlignment.Center;

        _hintFormat = dw.CreateTextFormat("Segoe UI", FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 12.5f * s);
        _hintFormat.WordWrapping = WordWrapping.NoWrap;
        _hintFormat.TextAlignment = TextAlignment.Leading;
        _hintFormat.ParagraphAlignment = ParagraphAlignment.Center;
        _hintFormat.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character, Delimiter = 0x2026, DelimiterCount = 1 }, null);

        _rowFormat = dw.CreateTextFormat("Segoe UI", FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 13f * s);
        _rowFormat.WordWrapping = WordWrapping.NoWrap;
        _rowFormat.TextAlignment = TextAlignment.Leading;
        _rowFormat.ParagraphAlignment = ParagraphAlignment.Center;
        _rowFormat.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character, Delimiter = 0x2026, DelimiterCount = 1 }, null);

        _btnFormat = dw.CreateTextFormat("Segoe UI", FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 13f * s);
        _btnFormat.WordWrapping = WordWrapping.NoWrap;
        _btnFormat.TextAlignment = TextAlignment.Center;
        _btnFormat.ParagraphAlignment = ParagraphAlignment.Center;
    }

    private void DisposeFormats()
    {
        _iconFormat?.Dispose(); _iconFormat = null;
        _hintFormat?.Dispose(); _hintFormat = null;
        _rowFormat?.Dispose(); _rowFormat = null;
        _btnFormat?.Dispose(); _btnFormat = null;
        _fmtScale = -1f;
    }

    /// <summary>DPI 变更：按新度量重算八区外框、重建文本格式（_fmtScale 失效），内容全部自绘故无需重排子窗口。</summary>
    private void OnDpiChanged(IntPtr wParam, IntPtr lParam)
    {
        uint newDpi = (uint)(wParam.ToInt64() & 0xFFFF);
        Catalog.Shared.Invalidate();
        _metrics = Catalog.Shared.Metrics;
        double dpi = newDpi > 0 ? newDpi : Catalog.Shared.Dpi;
        _scale = Math.Max(1f, ExtWindowLayout.ChromeScale(_metrics, dpi / 96.0));
        _topBandH = WidgetGeometry.ExtY(_metrics);
        var cells = ExtWindowLayout.MediaSourceCells;
        int w = ExtWindowLayout.FrameWidth(_metrics, cells.Cols);
        int h = ExtWindowLayout.FrameHeight(_metrics, cells.Rows);
        int x = 0, y = 0;
        try
        {
            var suggested = Marshal.PtrToStructure<Win32.RECT>(lParam);
            x = suggested.Left;
            y = suggested.Top;
        }
        catch { }
        Win32.SetWindowPos(_hwnd, IntPtr.Zero, x, y, w, h, Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
        DisposeFormats();
        ClampRowTop(ComputeLayout());
        Invalidate();
    }

    private IntPtr WndProc(uint msg, IntPtr wParam, IntPtr lParam)
    {
        // 壳消息（NC / ERASEBKGND / MOUSELEAVE）由 ShellWindow 统一处理，业务消息留在本处。
        var shellResult = HandleShellMessage(_hwnd, msg, wParam, lParam, out bool shellHandled);
        if (shellHandled) return shellResult;

        if (msg == Win32.WM_DPICHANGED)
        {
            OnDpiChanged(wParam, lParam);
            return IntPtr.Zero;
        }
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
            ClampRowTop(ComputeLayout());
            return IntPtr.Zero;
        }
        if (msg == Win32.WM_MOUSEMOVE)
        {
            var pt = ClientPoint(lParam);
            var layout = ComputeLayout();
            bool changed = false;
            // 面板与按钮的 rimlight 光向随光标倾斜，光标每次移动都需重绘。
            if (_pointerX != pt.X || _pointerY != pt.Y)
            {
                _pointerX = pt.X;
                _pointerY = pt.Y;
                changed = true;
            }
            EnsureMouseLeaveTracking(_hwnd);
            bool closeHover = CloseRect.Contains(pt.X, pt.Y);
            if (closeHover != _closeHover) { _closeHover = closeHover; changed = true; }
            int hoverBtn = HitButton(pt.X, pt.Y, layout);
            if (hoverBtn != _hoverButton) { _hoverButton = hoverBtn; changed = true; }
            int hoverRow = HitRow(pt.X, pt.Y, layout);
            if (hoverRow != _hoverRow) { _hoverRow = hoverRow; changed = true; }
            if (changed) Invalidate();
            return IntPtr.Zero;
        }
        if (msg == Win32.WM_LBUTTONDOWN || msg == Win32.WM_LBUTTONDBLCLK)
        {
            var pt = ClientPoint(lParam);
            var layout = ComputeLayout();
            if (CloseRect.Contains(pt.X, pt.Y))
            {
                _closePressed = true;
                Win32.SetCapture(_hwnd);
                Invalidate();
                return IntPtr.Zero;
            }
            int btn = HitButton(pt.X, pt.Y, layout);
            if (btn != BtnNone)
            {
                _pressedButton = btn;
                Win32.SetCapture(_hwnd);
                Invalidate();
                return IntPtr.Zero;
            }
            int row = HitRow(pt.X, pt.Y, layout);
            if (row >= 0)
            {
                _selected = row;
                Invalidate();
                if (msg == Win32.WM_LBUTTONDBLCLK) { Commit(); return IntPtr.Zero; }
                return IntPtr.Zero;
            }
            return Win32.DefWindowProcW(_hwnd, msg, wParam, lParam);
        }
        if (msg == Win32.WM_LBUTTONUP)
        {
            var pt = ClientPoint(lParam);
            if (_closePressed)
            {
                _closePressed = false;
                Win32.ReleaseCapture();
                Invalidate();
                if (CloseRect.Contains(pt.X, pt.Y)) Close();
                return IntPtr.Zero;
            }
            if (_pressedButton != BtnNone)
            {
                int pressed = _pressedButton;
                _pressedButton = BtnNone;
                Win32.ReleaseCapture();
                Invalidate();
                if (HitButton(pt.X, pt.Y, ComputeLayout()) == pressed)
                {
                    if (pressed == BtnOk) Commit();
                    else Close();
                }
                return IntPtr.Zero;
            }
            return Win32.DefWindowProcW(_hwnd, msg, wParam, lParam);
        }
        if (msg == Win32.WM_CAPTURECHANGED)
        {
            if (_closePressed || _pressedButton != BtnNone)
            {
                _closePressed = false;
                _pressedButton = BtnNone;
                Invalidate();
            }
            return IntPtr.Zero;
        }
        if (msg == Win32.WM_MOUSEWHEEL)
        {
            int delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
            if (delta != 0 && _sources.Count > 0)
            {
                var layout = ComputeLayout();
                int step = delta > 0 ? -3 : 3;
                int before = _rowTop;
                _rowTop += step;
                ClampRowTop(layout);
                if (_rowTop != before) Invalidate();
            }
            return IntPtr.Zero;
        }
        if (msg == Win32.WM_KEYDOWN)
        {
            int vk = (int)(wParam.ToInt64() & 0xFFFF);
            var layout = ComputeLayout();
            switch (vk)
            {
                case Win32.VK_ESCAPE:
                    Close();
                    return IntPtr.Zero;
                case Win32.VK_RETURN:
                    Commit();
                    return IntPtr.Zero;
                case Win32.VK_UP:
                    if (_sources.Count > 0)
                    {
                        _selected = _selected <= 0 ? 0 : _selected - 1;
                        if (_selected < 0) _selected = 0;
                        EnsureRowVisible(_selected, layout);
                        Invalidate();
                    }
                    return IntPtr.Zero;
                case Win32.VK_DOWN:
                    if (_sources.Count > 0)
                    {
                        _selected = _selected < 0 ? 0 : Math.Min(_sources.Count - 1, _selected + 1);
                        EnsureRowVisible(_selected, layout);
                        Invalidate();
                    }
                    return IntPtr.Zero;
                case Win32.VK_HOME:
                    if (_sources.Count > 0)
                    {
                        _selected = 0;
                        EnsureRowVisible(_selected, layout);
                        Invalidate();
                    }
                    return IntPtr.Zero;
                case Win32.VK_END:
                    if (_sources.Count > 0)
                    {
                        _selected = _sources.Count - 1;
                        EnsureRowVisible(_selected, layout);
                        Invalidate();
                    }
                    return IntPtr.Zero;
                case Win32.VK_TAB:
                    // 两个按钮仅作焦点提示：切换主/次按钮的强调描边
                    _pressedButton = BtnNone;
                    return IntPtr.Zero;
            }
            return IntPtr.Zero;
        }
        if (msg == Win32.WM_CLOSE) { Close(); return IntPtr.Zero; }
        else if (msg == Win32.WM_DESTROY)
        {
            Instances.Remove(_hwnd);
            if (ReferenceEquals(_current, this)) _current = null;
        }
        return Win32.DefWindowProcW(_hwnd, msg, wParam, lParam);
    }

    private static Win32.POINT ClientPoint(IntPtr lParam) => new()
    {
        X = (short)(lParam.ToInt64() & 0xFFFF),
        Y = (short)((lParam.ToInt64() >> 16) & 0xFFFF),
    };

    private void Invalidate()
    {
        if (_hwnd != IntPtr.Zero) Win32.InvalidateRect(_hwnd, IntPtr.Zero, false);
    }

    private void Draw()
    {
        var rt = _rt;
        if (rt == null) return;
        float s = Math.Max(0.5f, _scale);
        EnsureFormats(s);
        bool light = _light;
        var layout = ComputeLayout();
        ClampRowTop(layout);

        RenderFrame.Begin(_surface, _display);

        // 与托盘完全同源的 Liquid Glass 面板（覆盖完整窗口含四边外延带）：不透明基底（DialogPanelAlpha）
        // + 同心路径 1px 细边框，不叠加任何渐变 rim / 镜面高光，确保不透出桌面背景。
        var panel = new RectangleF(0.5f * s, 0.5f * s,
            Math.Max(1f, _width - 1f * s), Math.Max(1f, _height - 1f * s));
        RenderFrame.DrawDialogPanel(rt, _surface, panel, s, light, AccentR, AccentG, AccentB);

        // 外延区 6 标题：无标题栏模型下仅用于取外延 chrome 几何（关闭按钮落区 3 右上）；
        // 标题文字绘制与否不影响布局，此处与旧版一致不画标题文字。
        var chrome = ExtWindowLayout.Chrome(_width, _height, s, _metrics, 0f);

        // T1.14：自绘列表行与按钮登记进 DisplayList，与托盘/对话框共用帧条目表。
        _display.Add(DisplayIds.MediaSourceBase, DisplayEntryKind.Button, chrome.Close,
            "media:close", new DisplayEntryState(_closeHover, _closePressed, true), commandId: "cancel");
        _display.Add(DisplayIds.MediaSourceBase + 1, DisplayEntryKind.Button, layout.Cancel,
            "media:cancel", new DisplayEntryState(_hoverButton == BtnCancel, _pressedButton == BtnCancel, true), commandId: "cancel");
        _display.Add(DisplayIds.MediaSourceBase + 2, DisplayEntryKind.Button, layout.Ok,
            "media:ok", new DisplayEntryState(_hoverButton == BtnOk, _pressedButton == BtnOk, true), commandId: "ok");
        int visibleForEntries = VisibleRows(layout);
        for (int r = 0; r < visibleForEntries; r++)
        {
            int idx = _rowTop + r;
            if (idx >= _sources.Count) break;
            float rowY = layout.List.Y + ListPad + r * RowHeight;
            float rowW = Math.Max(1f, layout.List.Width - 8f * s
                - (_sources.Count > visibleForEntries ? 10f * s : 0f));
            var rowRect = new RectangleF(layout.List.X + 4f * s, rowY + 1f, rowW, Math.Max(1f, RowHeight - 2f));
            _display.Add(DisplayIds.MediaSourceBase + 100 + r, DisplayEntryKind.ListRow, rowRect,
                $"media:row:{idx}", new DisplayEntryState(idx == _hoverRow, false, true), idx);
        }

        // 区 3：右上关闭（32×scale），pressed 用 SubtlePressed 填充，hover 用 DrawGlassEdge。
        var closeRect = chrome.Close;
        float closeR = Fluent2.CornerLarge * s;
        if (_closePressed)
        {
            using var pressBrush = rt.CreateSolidColorBrush(Fluent2.SubtlePressed(light));
            rt.FillRoundedRectangle(new RoundedRectangle(closeRect, closeR, closeR), pressBrush);
        }
        else if (_closeHover)
        {
            HoverHighlight.DrawGlassEdge(rt, closeRect, closeR, light, AccentR, AccentG, AccentB, s, 0.8f,
                _pointerX, _pointerY);
        }
        if (_iconFormat != null)
        {
            using var glyphBrush = rt.CreateSolidColorBrush(Fluent2.IconDefault(light));
            rt.DrawText("\uE711", _iconFormat, R(closeRect), glyphBrush);
        }

        Color4 text = light ? Fluent2.C(0x14, 0x18, 0x1F) : Fluent2.C(0xF5, 0xF7, 0xFA);
        Color4 secondary = light ? Fluent2.C(0x5B, 0x5B, 0x5B) : Fluent2.C(0xB8, 0xBC, 0xC4);
        Color4 accent = Fluent2.C(AccentR, AccentG, AccentB);
        using var textBrush = rt.CreateSolidColorBrush(text);
        using var secondaryBrush = rt.CreateSolidColorBrush(secondary);
        using var accentBrush = rt.CreateSolidColorBrush(accent);

        // ---- 提示文本（自绘，替代 STATIC） ----
        if (_hintFormat != null)
        {
            string hintText = _sources.Count == 0
                ? "未检测到媒体源，请先在音乐软件或浏览器中播放媒体："
                : (_spec?.Status is { Length: > 0 } st ? st
                    : SpecText("text", "选择要在媒体控制插件中显示的媒体源："));
            rt.DrawText(hintText, _hintFormat, R(layout.Hint), secondaryBrush);
        }

        // ---- 列表容器（自绘，替代 LISTBOX） ----
        float listR = 6f * s;
        Color4 listBg = light ? Fluent2.C(255, 255, 255) : Fluent2.C(0x2B, 0x2B, 0x2B);
        Color4 listBorder = light ? Fluent2.C(0, 0, 0, 34) : Fluent2.C(255, 255, 255, 40);
        using (var bgBrush = rt.CreateSolidColorBrush(listBg))
        using (var borderBrush = rt.CreateSolidColorBrush(listBorder))
        {
            var rr = new RoundedRectangle(layout.List, listR, listR);
            rt.FillRoundedRectangle(rr, bgBrush);
            rt.DrawRoundedRectangle(rr, borderBrush, 1f);
        }

        float rowH = RowHeight;
        float pad = ListPad;
        float rowInset = 4f * s;
        float textInset = 12f * s;
        int visible = VisibleRows(layout);
        bool needScrollbar = _sources.Count > visible;
        float scrollW = needScrollbar ? 10f * s : 0f;

        rt.PushAxisAlignedClip(new Vortice.RawRectF(layout.List.X + 1f, layout.List.Y + 1f, layout.List.Right - 1f, layout.List.Bottom - 1f),
            AntialiasMode.Aliased);
        try
        {
            if (_sources.Count == 0)
            {
                if (_hintFormat != null)
                {
                    var emptyRect = new RectangleF(layout.List.X + textInset, layout.List.Y + pad * 2f,
                        Math.Max(1f, layout.List.Width - textInset * 2f), rowH);
                    rt.DrawText("（当前没有检测到媒体源，点击“确定”重新检测）", _hintFormat, R(emptyRect), secondaryBrush);
                }
            }
            else
            {
                for (int r = 0; r < visible; r++)
                {
                    int idx = _rowTop + r;
                    if (idx >= _sources.Count) break;
                    float rowY = layout.List.Y + pad + r * rowH;
                    var rowRect = new RectangleF(layout.List.X + rowInset, rowY + 1f,
                        Math.Max(1f, layout.List.Width - rowInset * 2f - scrollW), Math.Max(1f, rowH - 2f));
                    float rowRad = 4f * s;
                    bool selected = idx == _selected;
                    if (selected)
                    {
                        using var selBrush = rt.CreateSolidColorBrush(accent);
                        rt.FillRoundedRectangle(new RoundedRectangle(rowRect, rowRad, rowRad), selBrush);
                    }
                    else if (idx == _hoverRow)
                    {
                        using var hovBrush = rt.CreateSolidColorBrush(light ? Fluent2.C(0, 0, 0, 16) : Fluent2.C(255, 255, 255, 22));
                        rt.FillRoundedRectangle(new RoundedRectangle(rowRect, rowRad, rowRad), hovBrush);
                    }
                    if (_rowFormat != null)
                    {
                        var tr = new RectangleF(rowRect.X + textInset, rowRect.Y,
                            Math.Max(1f, rowRect.Width - textInset * 2f), rowRect.Height);
                        if (selected)
                        {
                            using var whiteBrush = rt.CreateSolidColorBrush(Fluent2.C(255, 255, 255));
                            rt.DrawText(_sources[idx].Label, _rowFormat, R(tr), whiteBrush);
                        }
                        else
                        {
                            rt.DrawText(_sources[idx].Label, _rowFormat, R(tr), textBrush);
                        }
                    }
                }
            }
        }
        finally { rt.PopAxisAlignedClip(); }

        // 滚动条（条目超出可视行数时）：3px 细轨 + 滑块，与组件管理列表同源样式。
        if (needScrollbar)
        {
            float trackW = 3f * s;
            float trackX = layout.List.Right - 7f * s;
            float trackY = layout.List.Y + 8f * s;
            float trackH = Math.Max(1f, layout.List.Height - 16f * s);
            using var tb = rt.CreateSolidColorBrush(light ? Fluent2.C(0, 0, 0, 26) : Fluent2.C(255, 255, 255, 30));
            using var thb = rt.CreateSolidColorBrush(light ? Fluent2.C(0, 0, 0, 105) : Fluent2.C(255, 255, 255, 155));
            rt.FillRoundedRectangle(new RoundedRectangle(new RectangleF(trackX, trackY, trackW, trackH), trackW / 2f, trackW / 2f), tb);
            float thumbH = Math.Max(20f * s, trackH * visible / _sources.Count);
            int maxScroll = Math.Max(1, _sources.Count - visible);
            float frac = Math.Clamp(_rowTop / (float)maxScroll, 0f, 1f);
            rt.FillRoundedRectangle(new RoundedRectangle(new RectangleF(trackX, trackY + (trackH - thumbH) * frac, trackW, thumbH), trackW / 2f, trackW / 2f), thb);
        }

        // ---- 按钮（自绘，替代 BUTTON） ----
        float btnR = 6f * s;
        Color4 btnBg = light ? Fluent2.C(255, 255, 255) : Fluent2.C(0x2D, 0x2D, 0x2D);
        Color4 btnBorder = light ? Fluent2.C(0, 0, 0, 28) : Fluent2.C(255, 255, 255, 36);

        // 取消（次按钮）
        {
            Color4 fill = _pressedButton == BtnCancel
                ? Mix(btnBg, light ? Fluent2.C(0, 0, 0) : Fluent2.C(255, 255, 255), light ? 0.11f : 0.16f)
                : btnBg;
            using var fillBrush = rt.CreateSolidColorBrush(fill);
            using var borderBrush = rt.CreateSolidColorBrush(btnBorder);
            var rr = new RoundedRectangle(layout.Cancel, btnR, btnR);
            rt.FillRoundedRectangle(rr, fillBrush);
            rt.DrawRoundedRectangle(rr, borderBrush, 1f);
            if (_hoverButton == BtnCancel && _pressedButton == BtnNone)
                HoverHighlight.DrawGlassEdge(rt, layout.Cancel, btnR, light, AccentR, AccentG, AccentB, s, 0.8f, _pointerX, _pointerY);
            if (_btnFormat != null) rt.DrawText(SpecButtonText("cancel", "取消"), _btnFormat, R(layout.Cancel), textBrush);
        }

        // 确定（强调色主按钮）
        {
            Color4 fill = _pressedButton == BtnOk ? Mix(accent, Fluent2.C(0, 0, 0), 0.22f) : accent;
            using var fillBrush = rt.CreateSolidColorBrush(fill);
            rt.FillRoundedRectangle(new RoundedRectangle(layout.Ok, btnR, btnR), fillBrush);
            if (_hoverButton == BtnOk && _pressedButton == BtnNone)
                HoverHighlight.DrawGlassEdge(rt, layout.Ok, btnR, light, AccentR, AccentG, AccentB, s, 0.30f, _pointerX, _pointerY);
            if (_btnFormat != null)
            {
                using var whiteBrush = rt.CreateSolidColorBrush(Fluent2.C(255, 255, 255));
                rt.DrawText(SpecButtonText("ok", "确定"), _btnFormat, R(layout.Ok), whiteBrush);
            }
        }

        RenderFrame.End(_surface, _display);
    }

    /// <summary>规范 v2.1：取 dialogs[] 中首个指定类型元素的文案（无声明时回退默认文案）。</summary>
    private string SpecText(string type, string fallback)
    {
        if (_spec != null)
            foreach (var e in _spec.Elements)
                if (e.Type == type && e.Text.Length > 0) return e.Text;
        return fallback;
    }

    private string SpecButtonText(string action, string fallback)
    {
        if (_spec != null)
            foreach (var e in _spec.Elements)
                if (e.Type == "button" && e.Action.Equals(action, StringComparison.OrdinalIgnoreCase)
                    && e.Text.Length > 0) return e.Text;
        return fallback;
    }

    private static Rect R(RectangleF r) => new(r.X, r.Y, r.Width, r.Height);

    private static Color4 Mix(Color4 a, Color4 b, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return new Color4(a.R + (b.R - a.R) * t, a.G + (b.G - a.G) * t, a.B + (b.B - a.B) * t, 1f);
    }

    private void Commit()
    {
        if (_sources.Count == 0)
        {
            // 无媒体源时"确定"作为重新检测入口，避免点击无反馈
            Close();
            try { _onRetry?.Invoke(); }
            catch (Exception ex) { _log?.Invoke($"media-source-retry-fail: {ex.Message}"); }
            return;
        }
        if (_selected < 0 || _selected >= _sources.Count) { Close(); return; }
        string appId = _sources[_selected].AppId;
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
        DisposeFormats();
        try { _surface.Dispose(); } catch { }
        _rt = null;
        if (ReferenceEquals(_current, this)) _current = null;
    }
}
