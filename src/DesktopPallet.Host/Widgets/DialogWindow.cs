using System.Diagnostics;
using System.Runtime.InteropServices;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Native;
using DesktopPallet.Host.Rendering;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Shell;

namespace DesktopPallet.Host.Widgets;

internal enum DialogMode
{
    CreateTray,
    ChangePath,
    /// <summary>组件管理：列出已检测到的组件，双击启用 / 关闭对应桌面托盘。</summary>
    WidgetManager,
}

/// <summary>
/// 原生自绘的 Run 风格对话框（创建托盘 / 更改路径）：
/// 单一标题（标题栏），文件夹路径输入框 + 系统文件管理器选择按钮 + 取消 / 主操作；
/// 与主程序同一 NativeAOT exe，无独立 WinUI Manager 进程。
/// </summary>
internal sealed class DialogWindow : IDisposable
{
    private const string ClassName = "DesktopPalletDialogWindow";
    private const int EditId = 1001;
    private const uint WM_APP_FOCUS = Win32.WM_APP + 42;
    private const uint EM_SETCUEBANNER = 0x1501;
    private const uint ManagerTimerId = 1;
    private const int ManagerTimerIntervalMs = 1000;
    private const uint HoverTimerId = 2;
    private const int HoverTimerIntervalMs = 15;

    private static readonly Dictionary<IntPtr, DialogWindow> Instances = new();
    private static Win32.WndProc? _classProc;
    private static bool _classRegistered;

    private readonly DialogMode _mode;
    private readonly string? _changeId;
    private readonly bool _quitOnDestroy;
    private readonly WidgetManagerContext? _manager;
    private readonly ConfigStore _store = new();
    private readonly DialogRenderer _renderer;
    private readonly DialogScene _scene = new();
    private readonly WidgetManagerScene _managerScene = new();
    private readonly List<WidgetManagerItem> _managerItems = new();
    private readonly List<WidgetManagerInstance> _managerInstances = new();
    private int _managerSelected = -1;
    private int _managerScroll;
    private int _managerHover = -1;
    private int _managerInstanceScroll;
    private int _managerInstanceHover = -1;
    private int _managerHoverControl = WidgetManagerScene.ControlNone;
    private int _managerHoverControlIndex = -1;
    private readonly IntPtr _hwnd;
    private readonly IntPtr _edit;
    private readonly IntPtr _oldEditProc;
    private readonly Win32.WndProc _editProc;
    private readonly IntPtr _editBrush;
    private readonly IntPtr _editFont;
    private uint _dpi;
    private float _scale;
    private float _titleBarH;
    private bool _trackingLeave;
    private bool _closeHover;
    private bool _closePressed;
    private bool _hoverTimerOn;
    private long _hoverLastPaintMs;
    private bool _editEmpty = true;
    private bool _disposed;

    public event Action? Saved;

    public IntPtr Handle => _hwnd;

    /* ---------------- 静态入口 ---------------- */

    public static DialogWindow? Current { get; private set; }

    public static DialogWindow Open(DialogMode mode, string? changeId, bool quitOnDestroy, Action? onSaved,
        WidgetManagerContext? manager = null)
    {
        if (Current != null && Win32.IsWindow(Current._hwnd))
        {
            Current.BringToFront();
            return Current;
        }
        var win = new DialogWindow(mode, changeId, quitOnDestroy, onSaved, manager);
        Current = win;
        return win;
    }

    private DialogWindow(DialogMode mode, string? changeId, bool quitOnDestroy, Action? onSaved, WidgetManagerContext? manager = null)
    {
        _mode = mode;
        _changeId = changeId;
        _quitOnDestroy = quitOnDestroy;
        _manager = manager;
        if (onSaved != null) Saved += onSaved;

        EnsureClass();
        _dpi = Win32.GetDpiForSystem();
        if (_dpi == 0) _dpi = 96;
        _scale = _dpi / 96f;

        bool systemLight = MetricsResolver.ReadAppsUseLightTheme();
        string themeMode = ThemeModes.System;
        try { themeMode = ThemeModes.Normalize(_store.Load().ThemeMode); } catch { }
        _scene.IsLight = themeMode switch
        {
            ThemeModes.Light => true,
            ThemeModes.Dark => false,
            _ => systemLight,
        };
        uint accent = MetricsResolver.ReadAccentColor();
        _scene.AccentR = (byte)(accent & 0xFF);
        _scene.AccentG = (byte)((accent >> 8) & 0xFF);
        _scene.AccentB = (byte)((accent >> 16) & 0xFF);
        _scene.Scale = _scale;

        // 8 区外延模型：窗口 = 整数个标准格的功能区 + 四边各 2/5 格外延；无标题栏。
        int clientW = mode == DialogMode.WidgetManager
            ? WidgetManagerLayoutCalc.LogicalWidth(_scale)
            : DialogLayoutCalculator.LogicalWidth(_scale);
        int clientH = mode == DialogMode.WidgetManager
            ? WidgetManagerLayoutCalc.LogicalHeight(_scale)
            : DialogLayoutCalculator.LogicalHeight(_scale);
        // 顶部外延带兼作拖动区（无独立标题栏）。
        _titleBarH = ExtWindowLayout.ExtY * Math.Max(0.5f, _scale);
        const uint style = Win32.WS_POPUP | Win32.WS_THICKFRAME | Win32.WS_CLIPCHILDREN;
        // 与托盘一致：DComp 合成交换链直接输出，无需系统重定向位图。
        const uint exStyle = Win32.WS_EX_NOREDIRECTIONBITMAP;
        var rc = new Win32.RECT { Left = 0, Top = 0, Right = clientW, Bottom = clientH };
        Win32.AdjustWindowRectExForDpi(ref rc, style, false, 0, _dpi);
        int winW = rc.Right - rc.Left;
        int winH = rc.Bottom - rc.Top;

        Win32.GetCursorPos(out var cursor);
        var monitor = Win32.MonitorFromPoint(cursor, Win32.MONITOR_DEFAULTTONEAREST);
        int x = (Win32.GetSystemMetrics(0) - winW) / 2;
        int y = (Win32.GetSystemMetrics(1) - winH) / 2;
        if (monitor != IntPtr.Zero)
        {
            var mi = new Win32.MONITORINFO { cbSize = (uint)Marshal.SizeOf<Win32.MONITORINFO>() };
            if (Win32.GetMonitorInfoW(monitor, ref mi))
            {
                x = mi.rcWork.Left + (mi.rcWork.Right - mi.rcWork.Left - winW) / 2;
                y = mi.rcWork.Top + (mi.rcWork.Bottom - mi.rcWork.Top - winH) / 2;
            }
        }

        string title = mode switch
        {
            DialogMode.CreateTray => "创建托盘",
            DialogMode.WidgetManager => "组件管理",
            _ => "更改路径",
        };
        _scene.Title = title;
        if (mode != DialogMode.WidgetManager)
        {
            _scene.PrimaryText = mode == DialogMode.CreateTray ? "创建托盘" : "保存路径";
            _scene.Hint = mode == DialogMode.CreateTray
                ? "点击文件夹按钮，在文件管理器中选择要变成托盘的文件夹"
                : "输入或选择新的文件夹路径，保存后立即应用到桌面托盘";
        }

        _hwnd = Win32.CreateWindowExW(exStyle, ClassName, title, style, x, y, winW, winH,
            IntPtr.Zero, IntPtr.Zero, Win32.GetModuleHandleW(null), IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
        {
            throw new InvalidOperationException("CreateWindowExW(dialog) failed, err=" + Marshal.GetLastWin32Error());
        }
        Instances[_hwnd] = this;

        try
        {
            var iconSmall = Win32.LoadAppIcon(16);
            var iconBig = Win32.LoadAppIcon(32);
            Win32.SendMessageW(_hwnd, Win32.WM_SETICON, new IntPtr(Win32.ICON_SMALL), iconSmall);
            Win32.SendMessageW(_hwnd, Win32.WM_SETICON, new IntPtr(Win32.ICON_BIG), iconBig);
        }
        catch { }

        ApplyDwmChrome();

        // 原生 EDIT 子窗口（输入/IME/剪贴板沿用系统组件）；组件管理界面没有输入框
        UpdateSceneLayout(clientW, clientH);
        _editProc = EditProc;
        if (mode == DialogMode.WidgetManager)
        {
            _editFont = IntPtr.Zero;
            _edit = IntPtr.Zero;
            _editBrush = IntPtr.Zero;
            _oldEditProc = IntPtr.Zero;
        }
        else
        {
            var e = _scene.Layout.EditNative;
            _editFont = Win32.CreateFontW(-(int)Math.Round(14 * _scale), 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
            _edit = Win32.CreateWindowExW(0, "EDIT", "",
                Win32.WS_CHILD | Win32.WS_VISIBLE | Win32.WS_TABSTOP | Win32.ES_LEFT | Win32.ES_AUTOHSCROLL,
                (int)e.X, (int)e.Y, (int)e.Width, (int)e.Height,
                _hwnd, new IntPtr(EditId), Win32.GetModuleHandleW(null), IntPtr.Zero);
            if (_edit != IntPtr.Zero)
            {
                Win32.SendMessageW(_edit, Win32.WM_SETFONT, _editFont, new IntPtr(1));
                Win32.SendMessageW(_edit, (uint)Win32.EM_LIMITTEXT, new IntPtr(32767), IntPtr.Zero);
                Win32.SetWindowTheme(_edit, _scene.IsLight ? "Explorer" : "DarkMode_Explorer", null);
                Win32.SendMessageStringW(_edit, EM_SETCUEBANNER, new IntPtr(1), "输入文件夹路径");
                var bgColor = _scene.IsLight ? 0xFFFFFFu : 0x2B2B2Bu;
                _editBrush = Win32.CreateSolidBrush(ColorRef(bgColor));
                _oldEditProc = Win32.SetWindowLongPtr(_edit, Win32.GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_editProc));
            }
            else
            {
                _editBrush = IntPtr.Zero;
                _oldEditProc = IntPtr.Zero;
            }
        }

        _renderer = new DialogRenderer(_hwnd, clientW, clientH);

        string initial = "";
        if (mode == DialogMode.ChangePath)
        {
            var cfg = _store.Load();
            var w = cfg.Widgets.FirstOrDefault(x => string.Equals(x.Id, _changeId, StringComparison.OrdinalIgnoreCase));
            if (w == null)
            {
                _scene.Error = "该托盘已不存在，可能已被关闭。";
            }
            else
            {
                initial = w.FolderPath;
            }
        }
        if (_edit != IntPtr.Zero && initial.Length > 0)
        {
            Win32.SetWindowTextW(_edit, initial);
            _editEmpty = initial.Length == 0;
            Win32.SendMessageW(_edit, (uint)Win32.EM_SETSEL, IntPtr.Zero, new IntPtr(-1));
        }
        else
        {
            _editEmpty = true;
        }
        _scene.EditEmpty = _editEmpty;

        Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
        Win32.UpdateWindow(_hwnd);
        Win32.SetForegroundWindow(_hwnd);
        if (mode == DialogMode.WidgetManager)
        {
            ReloadManager(0);
            Win32.SetTimer(_hwnd, (UIntPtr)ManagerTimerId, ManagerTimerIntervalMs, IntPtr.Zero);
            Win32.SetFocus(_hwnd);
        }
        else if (_edit != IntPtr.Zero)
        {
            Win32.SetFocus(_edit);
        }
        Invalidate();
    }

    private static uint ColorRef(uint rgb) => (rgb & 0xFF) << 16 | (rgb & 0xFF00) | (rgb >> 16 & 0xFF);

    /// <summary>区 3 右上关闭按钮矩形：与托盘同源的 8 区外延几何（TrayChrome.Compute）。</summary>
    private System.Drawing.RectangleF CloseRect =>
        ExtWindowLayout.Chrome(_scene.Width, _scene.Height, _scale, 0f).Close;

    private void BringToFront()
    {
        Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
        Win32.SetForegroundWindow(_hwnd);
        if (_edit != IntPtr.Zero) Win32.SetFocus(_edit);
        else Win32.SetFocus(_hwnd);
    }

    private void ApplyDwmChrome()
    {
        try
        {
            int dark = _scene.IsLight ? 0 : 1;
            Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            // 【关键】关闭 DWM 系统圆角：系统圆角半径与自绘面板 CornerPanel 不同，
            // 会在圆角处产生灰色系统弧与自绘填充之间的月牙形空隙。窗口形状完全由
            // LiquidGlass.DrawPanel 的圆角路径决定（WS_EX_NOREDIRECTIONBITMAP + 预乘 alpha 交换链）。
            // 同理不再 DwmExtendFrameIntoClientArea，避免系统框架边缘叠在自绘圆角之外。
            int round = Win32.DWMWCP_DONOTROUND;
            Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        }
        catch { }
    }

    private static void EnsureClass()
    {
        if (_classRegistered) return;
        _classProc = StaticWndProc;
        var wc = new Win32.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<Win32.WNDCLASSEXW>(),
            // CS_DBLCLKS: 组件管理列表需要 WM_LBUTTONDBLCLK 双击切换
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
        if (Instances.TryGetValue(hWnd, out var self))
        {
            return self.WndProc(hWnd, msg, wParam, lParam);
        }
        return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void UpdateSceneLayout(int width, int height)
    {
        _scene.Width = width;
        _scene.Height = height;
        _scene.Scale = _scale;
        _scene.TitleBarHeight = _titleBarH;
        _scene.Layout = DialogLayoutCalculator.Compute(width, height, _scale);
        if (_mode == DialogMode.WidgetManager)
        {
            _managerScene.Layout = WidgetManagerLayoutCalc.Compute(width, height, _scale);
            ClampManagerScroll();
        }
    }

    private void Invalidate()
    {
        if (_hwnd != IntPtr.Zero) Win32.InvalidateRect(_hwnd, IntPtr.Zero, false);
    }

    private IntPtr EditProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case Win32.WM_KEYDOWN:
                if (wParam.ToInt64() == Win32.VK_RETURN)
                {
                    Win32.PostMessageW(_hwnd, Win32.WM_APP_SUBMIT, IntPtr.Zero, IntPtr.Zero);
                    return IntPtr.Zero;
                }
                if (wParam.ToInt64() == Win32.VK_ESCAPE)
                {
                    Win32.PostMessageW(_hwnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    return IntPtr.Zero;
                }
                break;
            case Win32.WM_CHAR:
                if (wParam.ToInt64() == Win32.VK_RETURN || wParam.ToInt64() == Win32.VK_ESCAPE || wParam.ToInt64() == Win32.VK_TAB)
                {
                    return IntPtr.Zero;
                }
                break;
            case Win32.WM_SETFOCUS:
            case Win32.WM_KILLFOCUS:
            {
                var r = Win32.CallWindowProcW(_oldEditProc, hWnd, msg, wParam, lParam);
                Win32.PostMessageW(_hwnd, WM_APP_FOCUS, IntPtr.Zero, IntPtr.Zero);
                return r;
            }
        }
        return Win32.CallWindowProcW(_oldEditProc, hWnd, msg, wParam, lParam);
    }

    private int HitButton(int x, int y)
    {
        if (_mode == DialogMode.WidgetManager) return DialogButton.None;
        var l = _scene.Layout;
        if (l.Browse.Contains(x, y)) return DialogButton.Browse;
        if (l.Cancel.Contains(x, y)) return DialogButton.Cancel;
        if (l.Primary.Contains(x, y)) return DialogButton.Primary;
        return DialogButton.None;
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case Win32.WM_PAINT:
            {
                var ps = new Win32.PAINTSTRUCT();
                Win32.BeginPaint(hWnd, out ps);
                try
                {
                    if (_mode == DialogMode.WidgetManager)
                    {
                        SyncManagerScene();
                        _renderer.DrawManager(_scene, _managerScene);
                    }
                    else
                    {
                        _scene.EditFocused = _edit != IntPtr.Zero && Win32.GetFocus() == _edit;
                        _renderer.Draw(_scene);
                    }
                    _hoverLastPaintMs = Environment.TickCount64;
                    SyncHoverTimer(_renderer.HoverAnimating);
                }
                catch { }
                Win32.EndPaint(hWnd, ref ps);
                return IntPtr.Zero;
            }
            case Win32.WM_NCCALCSIZE:
            {
                // 无边框窗口：客户区扩展到整个窗口，去掉 WS_THICKFRAME 的非客户边框。
                // wParam == TRUE 时 lParam 指向 NCCALCSIZE_PARAMS，返回 0 表示使用完整窗口矩形作为客户区。
                if (wParam != IntPtr.Zero) return IntPtr.Zero;
                return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
            }
            case Win32.WM_NCHITTEST:
            {
                // 无标题栏：顶部外延带（区 1/2/3 所在带）返回 HTCAPTION 可拖动，
                // 区 3 关闭按钮返回 HTCLIENT 由自绘按钮处理点击，其余交给客户区。
                var pt = new Win32.POINT
                {
                    X = (short)(lParam.ToInt64() & 0xFFFF),
                    Y = (short)((lParam.ToInt64() >> 16) & 0xFFFF),
                };
                Win32.ScreenToClient(hWnd, ref pt);
                if (CloseRect.Contains(pt.X, pt.Y)) return new IntPtr(Win32.HTCLIENT);
                if (pt.Y >= 0 && pt.Y < _titleBarH) return new IntPtr(Win32.HTCAPTION);
                return new IntPtr(Win32.HTCLIENT);
            }
            case Win32.WM_NCACTIVATE:
            {
                // 保留系统激活态（阴影/圆角随激活变化），但自绘内容不受影响；返回 TRUE 让 DWM 处理默认激活。
                return new IntPtr(1);
            }
            case Win32.WM_SIZE:
            {
                int w = (int)(lParam.ToInt64() & 0xFFFF);
                int h = (int)((lParam.ToInt64() >> 16) & 0xFFFF);
                if (w > 0 && h > 0)
                {
                    UpdateSceneLayout(w, h);
                    var e = _scene.Layout.EditNative;
                    if (_edit != IntPtr.Zero)
                    {
                        Win32.SetWindowPos(_edit, IntPtr.Zero, (int)e.X, (int)e.Y, (int)e.Width, (int)e.Height,
                            Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
                    }
                    _renderer.Resize(w, h);
                    Invalidate();
                }
                return IntPtr.Zero;
            }            case Win32.WM_ERASEBKGND:
                return new IntPtr(1);
            case Win32.WM_CTLCOLOREDIT:
            {
                if (_editBrush != IntPtr.Zero)
                {
                    var hdc = wParam;
                    uint bg = _scene.IsLight ? 0xFFFFFFu : 0x2B2B2Bu;
                    uint fg = _scene.IsLight ? 0x1F1814u : 0xFAF7F5u;
                    Win32.SetTextColor(hdc, ColorRef(fg));
                    Win32.SetBkColor(hdc, ColorRef(bg));
                    return _editBrush;
                }
                break;
            }
            case WM_APP_FOCUS:
                Invalidate();
                return IntPtr.Zero;
            case Win32.WM_MOUSEMOVE:
            {
                var (x, y) = ClientXY(lParam);
                // 面板与按钮的 rimlight 光向随光标倾斜，光标每次移动都需重绘。
                if (_scene.PointerX != x || _scene.PointerY != y)
                {
                    _scene.PointerX = x;
                    _scene.PointerY = y;
                    Invalidate();
                }
                // 区 3 右上角关闭按钮 hover 反馈
                bool closeHover = CloseRect.Contains(x, y);
                if (closeHover != _closeHover)
                {
                    _closeHover = closeHover;
                    _scene.CloseHover = closeHover;
                    Invalidate();
                }
                if (_mode == DialogMode.WidgetManager)
                {
                    SyncManagerHover(x, y);
                    bool handCursor = _managerHover >= 0 || _managerInstanceHover >= 0
                        || _managerHoverControl != WidgetManagerScene.ControlNone || closeHover;
                    Win32.SetCursor(Win32.LoadCursorW(IntPtr.Zero, new IntPtr(handCursor ? Win32.IDC_HAND : Win32.IDC_ARROW)));
                    EnsureMouseLeaveTracking();
                    return IntPtr.Zero;
                }
                if (_scene.PressedButton != DialogButton.None)
                {
                    break;
                }
                int hit = HitButton(x, y);
                if (hit != _scene.HoverButton)
                {
                    _scene.HoverButton = hit;
                    Invalidate();
                }
                bool hand = hit != DialogButton.None || closeHover;
                Win32.SetCursor(Win32.LoadCursorW(IntPtr.Zero, new IntPtr(hand ? Win32.IDC_HAND : Win32.IDC_ARROW)));
                EnsureMouseLeaveTracking();
                return IntPtr.Zero;
            }
            case Win32.WM_MOUSELEAVE:
                _trackingLeave = false;
                // 光向回退固定值：即使此前未命中任何控件，也需重绘清除最后一帧倾斜光。
                if (_scene.PointerX != -1 || _scene.PointerY != -1)
                {
                    _scene.PointerX = -1;
                    _scene.PointerY = -1;
                    Invalidate();
                }
                if (_closeHover)
                {
                    _closeHover = false;
                    _scene.CloseHover = false;
                    Invalidate();
                }
                if (_mode == DialogMode.WidgetManager)
                {
                    if (_managerHover != -1 || _managerInstanceHover != -1
                        || _managerHoverControl != WidgetManagerScene.ControlNone)
                    {
                        _managerHover = -1;
                        _managerInstanceHover = -1;
                        _managerHoverControl = WidgetManagerScene.ControlNone;
                        _managerHoverControlIndex = -1;
                        Invalidate();
                    }
                    return IntPtr.Zero;
                }
                if (_scene.HoverButton != DialogButton.None)
                {
                    _scene.HoverButton = DialogButton.None;
                    Invalidate();
                }
                return IntPtr.Zero;
            case Win32.WM_LBUTTONDOWN:
            {
                var (x, y) = ClientXY(lParam);
                // 区 3 关闭按钮：按下给出 pressed 反馈
                if (CloseRect.Contains(x, y))
                {
                    _closePressed = true;
                    _scene.ClosePressed = true;
                    Win32.SetCapture(_hwnd);
                    Invalidate();
                    return IntPtr.Zero;
                }
                if (_mode == DialogMode.WidgetManager)
                {
                    var (comp, inst, ctrl, _) = HitManagerControl(x, y);
                    if (ctrl == WidgetManagerScene.ControlSwitch)
                    {
                        if (comp >= 0) ToggleManagerItem(comp);
                        return IntPtr.Zero;
                    }
                    if (ctrl == WidgetManagerScene.ControlAdd)
                    {
                        if (comp >= 0) AddManagerInstance(comp);
                        return IntPtr.Zero;
                    }
                    if (ctrl == WidgetManagerScene.ControlInstanceAction)
                    {
                        if (inst >= 0 && inst < _managerInstances.Count)
                            ToggleManagerInstance(inst, _managerInstances[inst].Running);
                        return IntPtr.Zero;
                    }
                    if (comp >= 0 && _managerSelected != comp)
                    {
                        _managerSelected = comp;
                        _managerInstanceScroll = 0;
                        LoadManagerInstances();
                        Invalidate();
                    }
                    return IntPtr.Zero;
                }
                int hit = HitButton(x, y);
                if (hit != DialogButton.None)
                {
                    _scene.PressedButton = hit;
                    _scene.HoverButton = hit;
                    Win32.SetCapture(_hwnd);
                    Invalidate();
                }
                return IntPtr.Zero;
            }
            case Win32.WM_LBUTTONUP:
            {
                if (_closePressed)
                {
                    _closePressed = false;
                    _scene.ClosePressed = false;
                    Win32.ReleaseCapture();
                    var (cx, cy) = ClientXY(lParam);
                    Invalidate();
                    if (CloseRect.Contains(cx, cy)) Win32.PostMessageW(_hwnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    return IntPtr.Zero;
                }
                if (_mode == DialogMode.WidgetManager) return IntPtr.Zero;
                int pressed = _scene.PressedButton;
                _scene.PressedButton = DialogButton.None;
                if (pressed != DialogButton.None)
                {
                    Win32.ReleaseCapture();
                    var (x, y) = ClientXY(lParam);
                    int hit = HitButton(x, y);
                    _scene.HoverButton = hit;
                    Invalidate();
                    if (hit == pressed) PerformButton(hit);
                }
                return IntPtr.Zero;
            }
            case Win32.WM_LBUTTONDBLCLK:
            {
                if (_mode == DialogMode.WidgetManager)
                {
                    var (x, y) = ClientXY(lParam);
                    var (comp, _, ctrl, _) = HitManagerControl(x, y);
                    // 双击组件行切换启用/关闭；双击控件（开关/增加托盘/实例操作）不重复触发
                    if (ctrl == WidgetManagerScene.ControlNone && comp >= 0)
                    {
                        _managerSelected = comp;
                        ToggleManagerItem(comp);
                    }
                }
                return IntPtr.Zero;
            }
            case Win32.WM_KEYDOWN:
            {
                if (_mode == DialogMode.WidgetManager)
                {
                    OnManagerKeyDown((int)wParam.ToInt64());
                    return IntPtr.Zero;
                }
                break;
            }
            case Win32.WM_MOUSEWHEEL:
            {
                if (_mode == DialogMode.WidgetManager)
                {
                    long wp = wParam.ToInt64();
                    int delta = (short)((wp >> 16) & 0xFFFF);
                    if (delta != 0)
                    {
                        var pt = new Win32.POINT
                        {
                            X = (short)(lParam.ToInt64() & 0xFFFF),
                            Y = (short)((lParam.ToInt64() >> 16) & 0xFFFF),
                        };
                        Win32.ScreenToClient(_hwnd, ref pt);
                        if (_managerScene.Layout.InstanceBox.Contains(pt.X, pt.Y))
                        {
                            _managerInstanceScroll -= delta / 120;
                            ClampInstanceScroll();
                        }
                        else
                        {
                            _managerScroll -= delta / 120 * 1;
                            ClampManagerScroll();
                        }
                        Invalidate();
                    }
                    return IntPtr.Zero;
                }
                break;
            }
            case Win32.WM_TIMER:
                if (wParam.ToInt64() == HoverTimerId)
                {
                    // 悬浮高光聚焦收敛动画：逐帧重绘直到收敛完成；窗口不可见/被遮挡长时间无绘制时自动停表
                    if (Environment.TickCount64 - _hoverLastPaintMs > 600)
                    {
                        SyncHoverTimer(false);
                        return IntPtr.Zero;
                    }
                    Invalidate();
                    return IntPtr.Zero;
                }
                if (_mode == DialogMode.WidgetManager && wParam.ToInt64() == ManagerTimerId)
                {
                    RefreshManagerLive();
                    return IntPtr.Zero;
                }
                break;
            case Win32.WM_ACTIVATE:
                if (_mode == DialogMode.WidgetManager && (wParam.ToInt64() & 0xFFFF) != 0)
                {
                    RefreshManagerLive();
                }
                break;
            case Win32.WM_CAPTURECHANGED:
                if (_scene.PressedButton != DialogButton.None)
                {
                    _scene.PressedButton = DialogButton.None;
                    Invalidate();
                }
                if (_closePressed)
                {
                    _closePressed = false;
                    _scene.ClosePressed = false;
                    Invalidate();
                }
                return IntPtr.Zero;
            case Win32.WM_APP_SUBMIT:
                Submit();
                return IntPtr.Zero;
            case Win32.WM_CLOSE:
                Win32.DestroyWindow(_hwnd);
                return IntPtr.Zero;
            case Win32.WM_DPICHANGED:
                OnDpiChanged(wParam, lParam);
                return IntPtr.Zero;
            case Win32.WM_DESTROY:
                SyncHoverTimer(false);
                if (_mode == DialogMode.WidgetManager)
                {
                    try { Win32.KillTimer(_hwnd, (UIntPtr)ManagerTimerId); } catch { }
                }
                Cleanup();
                return IntPtr.Zero;
        }
        return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    /// <summary>按悬浮高光动画是否仍在进行，启停 15ms 重绘定时器。</summary>
    private void SyncHoverTimer(bool active)
    {
        if (active && !_hoverTimerOn)
        {
            Win32.SetTimer(_hwnd, (UIntPtr)HoverTimerId, HoverTimerIntervalMs, IntPtr.Zero);
            _hoverTimerOn = true;
        }
        else if (!active && _hoverTimerOn)
        {
            Win32.KillTimer(_hwnd, (UIntPtr)HoverTimerId);
            _hoverTimerOn = false;
        }
    }

    private void EnsureMouseLeaveTracking()
    {
        if (_trackingLeave) return;
        var tme = new Win32.TRACKMOUSEEVENT
        {
            cbSize = (uint)Marshal.SizeOf<Win32.TRACKMOUSEEVENT>(),
            dwFlags = Win32.TME_LEAVE,
            hwndTrack = _hwnd,
            dwHoverTime = 0,
        };
        Win32.TrackMouseEvent(ref tme);
        _trackingLeave = true;
    }

    // ---- 组件管理界面 ----

    private void ReloadManager(int selectIndex)
    {
        _managerItems.Clear();
        if (_manager != null)
        {
            try { _managerItems.AddRange(_manager.LoadItems()); } catch { }
        }
        if (_managerItems.Count == 0)
        {
            _managerSelected = -1;
            _managerScroll = 0;
            _managerHover = -1;
        }
        else
        {
            _managerSelected = selectIndex < 0 ? 0 : Math.Min(selectIndex, _managerItems.Count - 1);
            EnsureManagerSelectionVisible();
        }
        _managerInstanceHover = -1;
        _managerHoverControl = WidgetManagerScene.ControlNone;
        _managerHoverControlIndex = -1;
        LoadManagerInstances();
        Invalidate();
    }

    /// <summary>右侧实例管理区刷新：加载当前选中组件的全部实例（保留实例滚动，夹回有效范围）。</summary>
    private void LoadManagerInstances()
    {
        _managerInstances.Clear();
        if (_manager != null && _managerSelected >= 0 && _managerSelected < _managerItems.Count)
        {
            try { _managerInstances.AddRange(_manager.LoadInstances(_managerItems[_managerSelected].Id)); } catch { }
        }
        ClampInstanceScroll();
    }

    /// <summary>定时/窗口激活刷新：同步组件启用状态与实例运行状态/占用资源，保持当前组件选择。</summary>
    private void RefreshManagerLive()
    {
        if (_manager == null || _mode != DialogMode.WidgetManager) return;
        try
        {
            string selId = _managerSelected >= 0 && _managerSelected < _managerItems.Count
                ? _managerItems[_managerSelected].Id : "";
            var items = _manager.LoadItems();
            _managerItems.Clear();
            _managerItems.AddRange(items);
            if (_managerItems.Count == 0)
            {
                _managerSelected = -1;
                _managerScroll = 0;
            }
            else
            {
                int idx = selId.Length > 0
                    ? _managerItems.FindIndex(i => string.Equals(i.Id, selId, StringComparison.OrdinalIgnoreCase))
                    : 0;
                _managerSelected = idx >= 0 ? idx : Math.Min(Math.Max(_managerSelected, 0), _managerItems.Count - 1);
                EnsureManagerSelectionVisible();
            }
            LoadManagerInstances();
        }
        catch
        {
            // 刷新失败保持上一帧
        }
        Invalidate();
    }

    private void SyncManagerScene()
    {
        _managerScene.Items = _managerItems;
        _managerScene.Instances = _managerInstances;
        _managerScene.SelectedIndex = _managerSelected;
        _managerScene.HoverIndex = _managerHover;
        _managerScene.ScrollRow = _managerScroll;
        _managerScene.InstanceHover = _managerInstanceHover;
        _managerScene.InstanceScrollRow = _managerInstanceScroll;
        _managerScene.HoverControl = _managerHoverControl;
        _managerScene.HoverControlIndex = _managerHoverControlIndex;
        _managerScene.Hint = "双击组件切换启用 / 关闭；「增加托盘」每次新增一个实例";
        _managerScene.Footer = "";
        _managerScene.Rejected = "";
        _managerScene.Runtime = "";
        if (_manager != null)
        {
            try
            {
                _managerScene.Runtime = _manager.RuntimeSummary() ?? "";
                int rejected = _manager.RejectedCount();
                if (rejected > 0) _managerScene.Rejected = $"另有 {rejected} 个组件加载失败（详见 host.log）";
            }
            catch { }
        }
        if (_managerSelected >= 0 && _managerSelected < _managerItems.Count)
        {
            var it = _managerItems[_managerSelected];
            string ver = string.IsNullOrEmpty(it.Version) ? "未记录" : "v" + it.Version;
            string tier = it.IsolationTier.ToLowerInvariant() switch
            {
                "inproc" => "进程内（内置）",
                "quickjs-vm" => "QuickJS 脚本",
                _ => it.IsolationTier,
            };
            _managerScene.Footer = $"版本：{ver} · 隔离：{tier} · {it.Columns}×{it.Rows}";
        }
    }

    /// <summary>命中组件列表/实例列表的行与控件：返回组件行、实例行、控件类型与控件所属行。</summary>
    private (int component, int instance, int control, int controlIndex) HitManagerControl(int x, int y)
    {
        var l = _managerScene.Layout;
        if (_managerInstances.Count > 0 && l.InstanceBox.Contains(x, y))
        {
            int max = Math.Max(1, l.VisibleInstanceRows);
            for (int r = 0; r < max; r++)
            {
                int idx = _managerInstanceScroll + r;
                if (idx >= _managerInstances.Count) break;
                var rect = WidgetManagerLayoutCalc.RowRect(l.InstanceBox, l, r, _scale);
                if (!rect.Contains(x, y)) continue;
                if (WidgetManagerLayoutCalc.ActionRect(rect, _scale).Contains(x, y))
                    return (-1, idx, WidgetManagerScene.ControlInstanceAction, idx);
                return (-1, idx, WidgetManagerScene.ControlNone, -1);
            }
            return (-1, -1, WidgetManagerScene.ControlNone, -1);
        }
        if (_managerItems.Count > 0 && l.ComponentBox.Contains(x, y))
        {
            int max = Math.Max(1, l.VisibleComponentRows);
            for (int r = 0; r < max; r++)
            {
                int idx = _managerScroll + r;
                if (idx >= _managerItems.Count) break;
                var rect = WidgetManagerLayoutCalc.RowRect(l.ComponentBox, l, r, _scale);
                if (!rect.Contains(x, y)) continue;
                if (WidgetManagerLayoutCalc.SwitchRect(rect, _scale).Contains(x, y))
                    return (idx, -1, WidgetManagerScene.ControlSwitch, idx);
                if (WidgetManagerLayoutCalc.AddRect(rect, _scale).Contains(x, y))
                    return (idx, -1, WidgetManagerScene.ControlAdd, idx);
                return (idx, -1, WidgetManagerScene.ControlNone, -1);
            }
        }
        return (-1, -1, WidgetManagerScene.ControlNone, -1);
    }

    private void SyncManagerHover(int x, int y)
    {
        var (comp, inst, ctrl, ctrlIdx) = HitManagerControl(x, y);
        if (_managerHover != comp || _managerInstanceHover != inst
            || _managerHoverControl != ctrl || _managerHoverControlIndex != ctrlIdx)
        {
            _managerHover = comp;
            _managerInstanceHover = inst;
            _managerHoverControl = ctrl;
            _managerHoverControlIndex = ctrlIdx;
            Invalidate();
        }
    }

    private void ToggleManagerItem(int index)
    {
        if (_manager == null || index < 0 || index >= _managerItems.Count) return;
        try
        {
            _manager.Toggle(_managerItems[index]);
        }
        catch
        {
            // 切换失败保持原状态
        }
        ReloadManager(index);
    }

    /// <summary>「增加托盘」：为组件新增一个实例并立即启动；folder-tray 先选择文件夹，其余组件直接新建。</summary>
    private void AddManagerInstance(int index)
    {
        if (_manager == null || index < 0 || index >= _managerItems.Count) return;
        var item = _managerItems[index];
        string? folder = null;
        if (string.Equals(item.Kind, "folder-tray", StringComparison.OrdinalIgnoreCase))
        {
            folder = PickFolderPath(_hwnd, "选择要添加为托盘的文件夹");
            if (string.IsNullOrEmpty(folder)) return;
        }
        try
        {
            _manager.AddInstance(item, folder);
        }
        catch
        {
            // 新增失败保持当前界面
        }
        ReloadManager(index);
        // 新实例追加在末尾：滚动到可见
        int visible = Math.Max(1, _managerScene.Layout.VisibleInstanceRows);
        _managerInstanceScroll = Math.Max(0, _managerInstances.Count - visible);
        Invalidate();
    }

    /// <summary>实例快速关闭 / 重新启动。</summary>
    private void ToggleManagerInstance(int index, bool running)
    {
        if (_manager == null || index < 0 || index >= _managerInstances.Count) return;
        try
        {
            string id = _managerInstances[index].Id;
            if (running) _manager.CloseInstance(id);
            else _manager.StartInstance(id);
        }
        catch
        {
            // 失败保持当前界面
        }
        RefreshManagerLive();
    }

    private void OnManagerKeyDown(int vk)
    {
        switch (vk)
        {
            case Win32.VK_ESCAPE:
                Win32.PostMessageW(_hwnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                break;
            case Win32.VK_UP:
                if (_managerSelected > 0)
                {
                    _managerSelected--;
                    EnsureManagerSelectionVisible();
                    _managerInstanceScroll = 0;
                    LoadManagerInstances();
                    Invalidate();
                }
                break;
            case Win32.VK_DOWN:
                if (_managerSelected >= 0 && _managerSelected < _managerItems.Count - 1)
                {
                    _managerSelected++;
                    EnsureManagerSelectionVisible();
                    _managerInstanceScroll = 0;
                    LoadManagerInstances();
                    Invalidate();
                }
                break;
            case Win32.VK_SPACE:
            case Win32.VK_RETURN:
                ToggleManagerItem(_managerSelected);
                break;
        }
    }

    private void EnsureManagerSelectionVisible()
    {
        int visible = Math.Max(1, _managerScene.Layout.VisibleComponentRows);
        if (_managerSelected < 0) return;
        if (_managerSelected < _managerScroll) _managerScroll = _managerSelected;
        else if (_managerSelected >= _managerScroll + visible) _managerScroll = _managerSelected - visible + 1;
        ClampManagerScroll();
    }

    private void ClampManagerScroll()
    {
        int visible = Math.Max(1, _managerScene.Layout.VisibleComponentRows);
        int max = Math.Max(0, _managerItems.Count - visible);
        _managerScroll = Math.Clamp(_managerScroll, 0, max);
    }

    private void ClampInstanceScroll()
    {
        int visible = Math.Max(1, _managerScene.Layout.VisibleInstanceRows);
        int max = Math.Max(0, _managerInstances.Count - visible);
        _managerInstanceScroll = Math.Clamp(_managerInstanceScroll, 0, max);
    }

    private void OnDpiChanged(IntPtr wParam, IntPtr lParam)
    {
        uint newDpi = (uint)(wParam.ToInt64() & 0xFFFF);
        if (newDpi > 0) _dpi = newDpi;
        _scale = _dpi / 96f;
        try
        {
            var suggested = Marshal.PtrToStructure<Win32.RECT>(lParam);
            Win32.SetWindowPos(_hwnd, IntPtr.Zero, suggested.Left, suggested.Top,
                suggested.Right - suggested.Left, suggested.Bottom - suggested.Top,
                Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
        }
        catch { }
        Invalidate();
    }

    private void PerformButton(int button)
    {
        switch (button)
        {
            case DialogButton.Browse:
                BrowseFolder();
                break;
            case DialogButton.Cancel:
                Win32.PostMessageW(_hwnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                break;
            case DialogButton.Primary:
                Submit();
                break;
        }
    }

    private void BrowseFolder()
    {
        string path = PickFolderPath(_hwnd, "选择文件夹");
        if (path.Length == 0) return;
        if (_edit != IntPtr.Zero)
        {
            Win32.SetWindowTextW(_edit, path);
            Win32.SendMessageW(_edit, (uint)Win32.EM_SETSEL, IntPtr.Zero, new IntPtr(-1));
            Win32.SetFocus(_edit);
        }
        _editEmpty = false;
        _scene.EditEmpty = false;
        _scene.Error = "";
        Invalidate();
    }

    /// <summary>供「新建托盘」向导复用的文件夹选择入口。</summary>
    internal static string PickFolder(IntPtr owner, string title) => PickFolderPath(owner, title);

    /// <summary>打开系统文件夹选择器（IFileOpenDialog + FOS_PICKFOLDERS）；取消/失败返回空串。</summary>
    private static unsafe string PickFolderPath(IntPtr owner, string title)
    {
        try
        {
            var clsid = new Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7");
            var iid = typeof(IFileOpenDialog).GUID;
            int hr = Win32.CoCreateInstance(ref clsid, IntPtr.Zero, 1 /*CLSCTX_INPROC_SERVER*/, ref iid, out var pDlg);
            if (hr < 0 || pDlg == IntPtr.Zero) return "";
            var dlg = (IFileOpenDialog*)pDlg;
            try
            {
                FILEOPENDIALOGOPTIONS opts;
                dlg->GetOptions(&opts);
                dlg->SetOptions(opts | FILEOPENDIALOGOPTIONS.FOS_PICKFOLDERS | FILEOPENDIALOGOPTIONS.FOS_FORCEFILESYSTEM | FILEOPENDIALOGOPTIONS.FOS_PATHMUSTEXIST);
                fixed (char* pTitle = title)
                {
                    dlg->SetTitle(pTitle);
                }
                if (dlg->Show(new HWND(owner)).Failed) return "";
                IShellItem* item = null;
                if (dlg->GetResult(&item).Failed || item == null) return "";
                try
                {
                    var hrName = item->GetDisplayName(SIGDN.SIGDN_FILESYSPATH, out var pszPath);
                    if (hrName.Succeeded && pszPath.Value != null)
                    {
                        string path = pszPath.ToString();
                        return path ?? "";
                    }
                    return "";
                }
                finally
                {
                    item->Release();
                }
            }
            finally
            {
                dlg->Release();
            }
        }
        catch
        {
            return "";
        }
    }

    private void ShowError(string message)
    {
        _scene.Error = message;
        Invalidate();
    }

    private void Submit()
    {
        if (_scene.Error.StartsWith("该托盘已不存在", StringComparison.Ordinal)) return;
        string raw = _edit != IntPtr.Zero ? Win32.GetWindowTextString(_edit) : "";
        raw = raw.Trim().Trim('"').Trim();
        if (raw.Length == 0)
        {
            ShowError("请输入或选择文件夹路径。");
            return;
        }
        string full;
        try
        {
            full = Path.GetFullPath(raw);
        }
        catch
        {
            ShowError("路径格式不正确，请检查后重试。");
            return;
        }
        if (!Directory.Exists(full))
        {
            ShowError("文件夹不存在，请检查路径。");
            return;
        }

        try
        {
            var config = _store.Load();
            if (_mode == DialogMode.ChangePath)
            {
                var target = config.Widgets.FirstOrDefault(w => string.Equals(w.Id, _changeId, StringComparison.OrdinalIgnoreCase));
                if (target == null)
                {
                    ShowError("该托盘已不存在，可能已被关闭。");
                    return;
                }
                target.FolderPath = full;
                target.DisplayName = FolderNameOf(full);
                target.Visible = true;
                _store.Save(config);
                FinishSave();
                return;
            }

            var existing = config.Widgets.FirstOrDefault(w => string.Equals(w.FolderPath, full, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                FinishSave();
                return;
            }

            int slot = config.Widgets.Count;
            // 新建托盘优先使用 dp.folder-tray 组件；组件包未部署时回退内置 folder 实现
            bool useFolderWidget = FolderTrayWidgetAvailable;
            var cfg = new WidgetConfig
            {
                Id = Guid.NewGuid().ToString("N"),
                Kind = useFolderWidget ? "folder-tray" : "folder",
                WidgetId = useFolderWidget ? "dp.folder-tray" : "",
                FolderPath = full,
                DisplayName = FolderNameOf(full),
                Form = WidgetForm.DesktopWidget,
                Columns = WidgetLimits.DefaultColumns,
                Rows = WidgetLimits.DefaultRows,
                X = 80 + (slot % 3) * 520,
                Y = 80 + (slot / 3) * 660,
                Visible = true,
            };
            config.Widgets.Add(cfg);
            if (!config.HasCreatedWidget)
            {
                config.HasCreatedWidget = true;
                config.StartWithWindows = true;
            }
            _store.Save(config);
            AutoStart.Apply(config.StartWithWindows, ToolLocator.FindHostExe());
            FinishSave();
        }
        catch (Exception ex)
        {
            ShowError("保存失败：" + ex.Message);
        }
    }

    private static string FolderNameOf(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? path : name;
    }

    /// <summary>程序目录 widgets/ 下是否部署了 dp.folder-tray 组件包（zip 包或开发目录）。</summary>
    private static bool FolderTrayWidgetAvailable
    {
        get
        {
            try
            {
                string root = Path.Combine(ConfigPaths.AppDirectory, "widgets");
                if (!Directory.Exists(root)) return false;
                foreach (var pkg in Directory.EnumerateFiles(root, "*" + WidgetPackageReader.Extension))
                {
                    try
                    {
                        var contents = WidgetPackageReader.Read(pkg);
                        if (string.Equals(contents.Manifest.Id, "dp.folder-tray", StringComparison.OrdinalIgnoreCase)) return true;
                    }
                    catch
                    {
                        // 忽略损坏的包
                    }
                }
                foreach (var dir in Directory.EnumerateDirectories(root))
                {
                    if (File.Exists(Path.Combine(dir, "widget.js"))
                        && string.Equals(Path.GetFileName(dir), "dp.folder-tray", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch
            {
                // 探测失败时回退内置实现
            }
            return false;
        }
    }

    private void FinishSave()
    {
        try
        {
            Saved?.Invoke();
        }
        catch
        {
            // 回调失败不影响保存结果
        }
        Win32.DestroyWindow(_hwnd);
    }

    private static (int x, int y) ClientXY(IntPtr lParam)
    {
        long v = lParam.ToInt64();
        return ((short)(v & 0xFFFF), (short)((v >> 16) & 0xFFFF));
    }

    private void Cleanup()
    {
        if (_disposed) return;
        _disposed = true;
        Instances.Remove(_hwnd);
        if (ReferenceEquals(Current, this)) Current = null;
        try { _renderer.Dispose(); } catch { }
        if (_editBrush != IntPtr.Zero) Win32.DeleteObject(_editBrush);
        if (_editFont != IntPtr.Zero) Win32.DeleteObject(_editFont);
        if (_quitOnDestroy) Win32.PostQuitMessage(0);
    }

    public void Dispose()
    {
        if (!_disposed && Win32.IsWindow(_hwnd)) Win32.DestroyWindow(_hwnd);
    }
}

/// <summary>独立对话框进程（--create-tray / --change-path）：保存后通知/拉起常驻宿主。</summary>
internal static class DialogApp
{
    public static int Run(string[] args)
    {
        try
        {
            ConfigPaths.EnsureInitialized();
        }
        catch (ConfigAccessException ex)
        {
            try
            {
                Win32.MessageBoxW(IntPtr.Zero, ex.Message, "DesktopPallet 启动失败",
                    Win32.MB_OK | Win32.MB_ICONERROR | Win32.MB_TOPMOST);
            }
            catch { }
            return 4;
        }
        DialogMode mode = DialogMode.CreateTray;
        string? changeId = null;
        if (args.Length >= 1 && string.Equals(args[0], "--change-path", StringComparison.OrdinalIgnoreCase))
        {
            mode = DialogMode.ChangePath;
            changeId = args.Length >= 2 ? args[1] : "";
        }
        else if (args.Length >= 1 && string.Equals(args[0], "--create-tray", StringComparison.OrdinalIgnoreCase))
        {
            mode = DialogMode.CreateTray;
        }

        try
        {
            DialogWindow.Open(mode, changeId, quitOnDestroy: true, onSaved: () =>
            {
                bool hostRunning = Win32.FindWindowW("DesktopPalletTrayHost", null) != IntPtr.Zero;
                if (!hostRunning)
                {
                    try
                    {
                        var exe = ToolLocator.FindHostExe();
                        if (!string.IsNullOrEmpty(exe))
                        {
                            Process.Start(new ProcessStartInfo(exe)
                            {
                                UseShellExecute = false,
                                WorkingDirectory = Path.GetDirectoryName(exe)!,
                            });
                        }
                    }
                    catch { }
                }
                var msg = Win32.RegisterWindowMessageW(ConfigMessages.ConfigChanged);
                if (msg != 0) Win32.PostMessageW(new IntPtr(0xFFFF), msg, IntPtr.Zero, IntPtr.Zero);
            });
        }
        catch (Exception ex)
        {
            try
            {
                Directory.CreateDirectory(ConfigPaths.RootDirectory);
                File.AppendAllText(Path.Combine(ConfigPaths.RootDirectory, "host.log"),
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} dialog-init-fail: {ex}\n");
            }
            catch { }
            return 3;
        }

        while (Win32.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            Win32.TranslateMessage(ref msg);
            Win32.DispatchMessageW(ref msg);
        }
        return 0;
    }
}
