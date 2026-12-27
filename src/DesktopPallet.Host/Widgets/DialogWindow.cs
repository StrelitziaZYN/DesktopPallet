using System.Diagnostics;
using System.Runtime.InteropServices;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Native;
using DesktopPallet.Host.Rendering;
using DesktopPallet.Host.Services;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.Shell.Common;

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
internal sealed class DialogWindow : ShellWindow, IDisposable
{
    private const string ClassName = "DesktopPalletDialogWindow";
    private const uint ManagerTimerId = 1;
    private const int ManagerTimerIntervalMs = 1000;
    private const uint HoverTimerId = 2;
    private const int HoverTimerIntervalMs = 15;
    private const uint CaretTimerId = 3;
    private const int CaretTimerIntervalMs = 530;

    private static readonly Dictionary<IntPtr, DialogWindow> Instances = new();
    private static Win32.WndProc? _classProc;
    private static bool _classRegistered;

    private readonly DialogMode _mode;
    private readonly string? _changeId;
    private readonly bool _quitOnDestroy;
    private readonly WidgetManagerContext? _manager;
    private readonly ConfigStore _store = new();
    private readonly DialogRenderer? _renderer;
    private readonly DialogScene _scene = new();
    private readonly WidgetManagerScene _managerScene = new();
    // 统一渲染管线：组件管理模式由内置声明式组件产出内容帧，经托盘渲染器（WidgetRenderer）整帧绘制与命中。
    private WidgetRenderer? _managerRenderer;
    private WidgetManagerComponent? _managerComponent;
    private readonly WidgetScene _managerWidgetScene = new();
    private readonly List<WidgetManagerItem> _managerItems = new();
    private readonly List<WidgetManagerInstance> _managerInstances = new();
    private int _managerSelected = -1;
    private int _managerScroll;
    private int _managerHover = -1;
    private int _managerInstanceScroll;
    private int _managerInstanceHover = -1;
    private int _managerHoverControl = WidgetManagerScene.ControlNone;
    private int _managerHoverControlIndex = -1;
    private int _managerHoverDetail = -1;
    /// <summary>组件管理外延按钮（右下加载插件 / 标题前卸载垃圾桶）的悬停/按下 TrayButton 值；None 表示无。</summary>
    private int _managerBtnHover = TrayButton.None;
    private int _managerBtnPressed = TrayButton.None;
    /// <summary>组件管理底部标题胶囊的临时提示（加载/卸载结果），到时清零。</summary>
    private string _managerHintText = "";
    private long _managerHintUntil;
    private System.Threading.Timer? _managerHintTimer;
    private readonly IntPtr _hwnd;
    private uint _dpi;
    private DesktopMetrics _metrics;
    private float _scale;
    private float _titleBarH;
    private bool _closeHover;
    private bool _closePressed;
    private bool _hoverTimerOn;
    private long _hoverLastPaintMs;
    // 自绘文本输入框状态（创建托盘 / 更改路径）：文本 + 光标 + 选区锚点（-1 无选区）+ 闪烁。
    private string _editText = "";
    private int _editCaret;
    private int _editSelectionStart = -1;
    private bool _editFocused;
    private bool _caretVisible;
    private bool _caretTimerOn;
    private bool _trayMissing;
    private bool _disposed;

    private static string FolderText(string key, string fallback,
        params (string Key, string Value)[] args) => WidgetFolderScope.Manifest.Text(key, fallback, args);

    public event Action? Saved;

    public IntPtr Handle => _hwnd;

    private static DialogWindow? FindOpen(DialogMode mode)
    {
        foreach (var w in Instances.Values)
        {
            if (!w._disposed && w._mode == mode && Win32.IsWindow(w._hwnd)) return w;
        }
        return null;
    }

    /// <summary>最近打开过的某模式对话框（Current 被其它模式覆盖时仍能同模式复用）。</summary>
    private static DialogWindow? _lastEditWindow;

    /* ---------------- 静态入口 ---------------- */

    public static DialogWindow? Current { get; private set; }

    public static DialogWindow Open(DialogMode mode, string? changeId, bool quitOnDestroy, Action? onSaved,
        WidgetManagerContext? manager = null)
    {
        // 同模式才复用已打开窗口；不同模式各开各的，避免误把别模式窗口置前。
        DialogWindow? existing = FindOpen(mode);
        if (existing == null && mode is DialogMode.CreateTray or DialogMode.ChangePath)
            existing = _lastEditWindow;
        if (existing != null && !existing._disposed && existing._mode == mode && Win32.IsWindow(existing._hwnd))
        {
            existing.BringToFront();
            return existing;
        }
        var win = new DialogWindow(mode, changeId, quitOnDestroy, onSaved, manager);
        if (mode is DialogMode.CreateTray or DialogMode.ChangePath) _lastEditWindow = win;
        Current = win;
        return win;
    }

    private DialogWindow(DialogMode mode, string? changeId, bool quitOnDestroy, Action? onSaved,
        WidgetManagerContext? manager = null)
    {
        _mode = mode;
        _changeId = changeId;
        _quitOnDestroy = quitOnDestroy;
        _manager = manager;
        if (onSaved != null) Saved += onSaved;

        EnsureClass();
        // 度量与 chrome 缩放唯一来源：Catalog 快照 + ExtWindowLayout.ChromeScale（窗口不直读系统 DPI）。
        _dpi = Catalog.Shared.Dpi;
        _metrics = Catalog.Shared.Metrics;
        _scale = ExtWindowLayout.ChromeScale(_metrics, _dpi / 96.0);

        string themeMode = ThemeModes.System;
        try { themeMode = ThemeModes.Normalize(_store.Load().ThemeMode); } catch { }
        // 主题解析唯一来源：ThemeService 统一给出深浅色与强调色快照。
        var theme = ThemeService.Shared.Resolve(themeMode);
        _scene.IsLight = theme.IsLight;
        _scene.AccentR = theme.AccentR;
        _scene.AccentG = theme.AccentG;
        _scene.AccentB = theme.AccentB;
        _scene.Scale = _scale;
        ThemeService.Shared.Changed += OnThemeChanged;

        // 8 区外延模型：窗口 = 整数个标准格的功能区 + 四边各 2/5 格外延；无标题栏。
        int clientW = mode == DialogMode.WidgetManager
            ? ExtWindowLayout.FrameWidth(_metrics, ExtWindowLayout.ManagerCells.Cols)
            : DialogLayoutCalculator.LogicalWidth(_metrics);
        int clientH = mode == DialogMode.WidgetManager
            ? ExtWindowLayout.FrameHeight(_metrics, ExtWindowLayout.ManagerCells.Rows)
            : DialogLayoutCalculator.LogicalHeight(_metrics);
        // 顶部外延带兼作拖动区（无独立标题栏）；外延为物理像素，不再二次缩放。
        _titleBarH = WidgetGeometry.ExtY(_metrics);
        // 只用 WS_POPUP：不加 WS_THICKFRAME（WM_NCCALCSIZE 返回 0 时边框扩张会凭空放大窗口 14px），
        // 窗口物理尺寸精确等于八区模型外框，功能区落在整数格上。
        const uint style = Win32.WS_POPUP | Win32.WS_CLIPCHILDREN;
        // 与托盘一致：DComp 合成交换链直接输出，无需系统重定向位图。
        const uint exStyle = Win32.WS_EX_NOREDIRECTIONBITMAP;
        int winW = clientW;
        int winH = clientH;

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
            DialogMode.CreateTray => FolderText("folder.title.create", "Create tray"),
            DialogMode.WidgetManager => "组件管理",
            _ => FolderText("folder.title.change", "Change path"),
        };
        _scene.Title = title;
        _scene.TextsManifest = WidgetFolderScope.Manifest;
        _scene.Label = FolderText("folder.label", "Folder");
        _scene.Placeholder = FolderText("folder.placeholder", "Enter folder path");
        if (mode != DialogMode.WidgetManager)
        {
            _scene.PrimaryText = mode == DialogMode.CreateTray
                ? FolderText("folder.primary.create", "Create tray")
                : FolderText("folder.primary.change", "Save path");
            // 更改路径（文件夹插件设置）不再显示提示行；仅创建托盘保留引导文案。
            if (mode == DialogMode.CreateTray)
                _scene.Hint = FolderText("folder.hint.create", "Choose a folder in File Explorer to turn into a desktop tray");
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

        // 纯自绘窗口：不再创建原生 EDIT 子窗口（WS_EX_NOREDIRECTIONBITMAP + DComp 下原生子窗口会透出桌面壁纸）；
        // 输入框文本、选区、光标与 IME 提交结果由 DialogRenderer 绘制、本窗口处理键盘/剪贴板。
        UpdateSceneLayout(clientW, clientH);
        // 一个窗口只有一个 DComp 绘制表面（GlassSurface）：同一 hwnd 上第二个 CreateTargetForHwnd
        // 会让第二个表面构造失败（NRE）。组件管理因此不持有 DialogRenderer，统一由 WidgetRenderer 绘制；
        // 其它对话窗（创建托盘 / 更改路径）仍只持有 DialogRenderer。
        if (mode == DialogMode.WidgetManager)
        {
            _managerRenderer = new WidgetRenderer(_hwnd, clientW, clientH);
            _managerComponent = new WidgetManagerComponent(manager, themeMode, _dpi / 96.0, null);
        }
        else
        {
            _renderer = new DialogRenderer(_hwnd, clientW, clientH);
        }

        string initial = "";
        if (mode == DialogMode.ChangePath)
        {
            var cfg = _store.Load();
            var w = cfg.Widgets.FirstOrDefault(x => string.Equals(x.Id, _changeId, StringComparison.OrdinalIgnoreCase));
            if (w == null)
            {
                _trayMissing = true;
                _scene.Error = FolderText("folder.error.missing", "This tray no longer exists; it may have been closed.");
            }
            else
            {
                initial = w.FolderPath;
            }
        }
        _editText = initial;
        _editCaret = initial.Length;
        _editSelectionStart = -1;
        SyncEditScene();

        Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
        Win32.UpdateWindow(_hwnd);
        Win32.SetForegroundWindow(_hwnd);
        if (mode == DialogMode.WidgetManager)
        {
            ReloadManager(0);
            Win32.SetTimer(_hwnd, (UIntPtr)ManagerTimerId, ManagerTimerIntervalMs, IntPtr.Zero);
            Win32.SetFocus(_hwnd);
        }
        else
        {
            _editFocused = true;
            _caretVisible = true;
            Win32.SetFocus(_hwnd);
            SyncCaretTimer(true);
        }
        Invalidate();
    }

    private static uint ColorRef(uint rgb) => (rgb & 0xFF) << 16 | (rgb & 0xFF00) | (rgb >> 16 & 0xFF);

    /// <summary>
    /// 组件管理外延按钮命中：右下角外延区（区 5）= 加载插件；底部标题胶囊左侧 = 卸载插件（垃圾桶）。
    /// 返回 TrayButton 值（BottomRight / TitleLeading）或 TrayButton.None。
    /// </summary>
    private int HitManagerButton(int x, int y)
    {
        if (_mode != DialogMode.WidgetManager) return TrayButton.None;
        var chrome = CurrentChrome;
        if (chrome.BottomRight.Width > 1f && chrome.BottomRight.Contains(x, y))
            return TrayButton.BottomRight;
        // 标题前垃圾桶：与渲染器一致的几何（紧贴标题胶囊左侧，同高）。
        if (chrome.Title.Width > 4f * _scale)
        {
            float lbtnW = chrome.Title.Height, gapTitle = 2f * _scale;
            var leadRect = new System.Drawing.RectangleF(chrome.Title.X - gapTitle - lbtnW, chrome.Title.Y, lbtnW, lbtnW);
            if (leadRect.Contains(x, y)) return TrayButton.TitleLeading;
        }
        return TrayButton.None;
    }

    /// <summary>NCHITTEST 钩子：组件管理外延按钮区域返回 HTCLIENT（否则被 HTCAPTION 吞掉点击）。</summary>
    protected override bool IsClientChromeAt(int x, int y) => HitManagerButton(x, y) != TrayButton.None;

    /// <summary>区 3 右上关闭按钮矩形：与托盘同源的 8 区外延几何（TrayChrome.Compute）。</summary>
    private System.Drawing.RectangleF CloseRect =>
        ExtWindowLayout.Chrome(_scene.Width, _scene.Height, _scale, _metrics, 0f).Close;

    // ---- ShellWindow 外延壳契约 ----
    protected override System.Drawing.RectangleF ContentRect =>
        ExtWindowLayout.FunctionRect(_scene.Width, _scene.Height, _metrics);
    protected override System.Drawing.RectangleF CloseButtonRect => CloseRect;
    protected override float CaptionHeight => _titleBarH;
    protected override ChromeLayout CurrentChrome =>
        ExtWindowLayout.Chrome(_scene.Width, _scene.Height, _scale, _metrics, 0f);

    /// <summary>指针离开：回退光向、清除关闭按钮与所有控件悬停态。</summary>
    protected override void OnPointerLeave()
    {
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
                || _managerHoverControl != WidgetManagerScene.ControlNone || _managerHoverDetail != -1
                || _managerBtnHover != TrayButton.None)
            {
                _managerHover = -1;
                _managerInstanceHover = -1;
                _managerHoverControl = WidgetManagerScene.ControlNone;
                _managerHoverControlIndex = -1;
                _managerHoverDetail = -1;
                _managerBtnHover = TrayButton.None;
                Invalidate();
            }
            return;
        }
        if (_scene.HoverButton != DialogButton.None)
        {
            _scene.HoverButton = DialogButton.None;
            Invalidate();
        }
    }

    private void BringToFront()
    {
        Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
        Win32.SetForegroundWindow(_hwnd);
        Win32.SetFocus(_hwnd);
        _editFocused = true;
        _caretVisible = true;
        SyncCaretTimer(true);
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
        _scene.Metrics = _metrics;
        _scene.TitleBarHeight = _titleBarH;
        _scene.Layout = DialogLayoutCalculator.Compute(width, height, _scale, _metrics);
        if (_mode == DialogMode.WidgetManager)
        {
            // 两栏布局（左 3×3 / 右 3×4）：分栏框与可见行数同时作为组件内容与实例内容的行数口径，
            // 必须在窗口创建与尺寸变化时同步计算（否则 Visible*Rows 为 0，滚动/命中换算全部失真）。
            _managerScene.Layout = WidgetManagerLayoutCalc.Compute(width, height, _scale, _metrics);
            ClampManagerScroll();
            ClampInstanceScroll();
            return;
        }
    }

    private void Invalidate()
    {
        if (_hwnd != IntPtr.Zero) Win32.InvalidateRect(_hwnd, IntPtr.Zero, false);
    }

    // ---------------- 自绘文本输入框（创建托盘 / 更改路径） ----------------

    private void SyncEditScene()
    {
        string editText = _editText ?? "";
        _scene.EditText = editText;
        _scene.EditCaret = _editCaret;
        _scene.EditSelectionStart = _editSelectionStart;
        _scene.EditEmpty = editText.Length == 0;
        _scene.EditFocused = _editFocused;
        _scene.ShowCaret = _editFocused && _caretVisible;
    }

    private void SyncCaretTimer(bool active)
    {
        if (active && !_caretTimerOn)
        {
            Win32.SetTimer(_hwnd, (UIntPtr)CaretTimerId, CaretTimerIntervalMs, IntPtr.Zero);
            _caretTimerOn = true;
        }
        else if (!active && _caretTimerOn)
        {
            Win32.KillTimer(_hwnd, (UIntPtr)CaretTimerId);
            _caretTimerOn = false;
        }
    }

    /// <summary>编辑后重置光标为可见并重新计时闪烁周期。</summary>
    private void ResetCaretBlink()
    {
        _caretVisible = true;
        if (_caretTimerOn)
        {
            Win32.KillTimer(_hwnd, (UIntPtr)CaretTimerId);
            Win32.SetTimer(_hwnd, (UIntPtr)CaretTimerId, CaretTimerIntervalMs, IntPtr.Zero);
        }
    }

    private bool HasEditSelection => _editSelectionStart >= 0 && _editSelectionStart != _editCaret;

    private (int a, int b) EditSelectionRange()
    {
        int caret = Math.Clamp(_editCaret, 0, _editText.Length);
        int anchor = Math.Clamp(_editSelectionStart, 0, _editText.Length);
        return anchor <= caret ? (anchor, caret) : (caret, anchor);
    }

    private string SelectedEditText()
    {
        if (!HasEditSelection) return "";
        var (a, b) = EditSelectionRange();
        return _editText.Substring(a, b - a);
    }

    private void DeleteEditSelection()
    {
        if (!HasEditSelection) { _editSelectionStart = -1; return; }
        var (a, b) = EditSelectionRange();
        _editText = _editText.Remove(a, b - a);
        _editCaret = a;
        _editSelectionStart = -1;
    }

    private void InsertEditText(string text)
    {
        if (string.IsNullOrEmpty(text) || _editText.Length >= 32767) return;
        if (text.Length > 32767 - _editText.Length) text = text.Substring(0, 32767 - _editText.Length);
        if (HasEditSelection) DeleteEditSelection();
        int caret = Math.Clamp(_editCaret, 0, _editText.Length);
        _editText = _editText.Insert(caret, text);
        _editCaret = caret + text.Length;
        _editSelectionStart = -1;
        _scene.Error = "";
        ResetCaretBlink();
        Invalidate();
    }

    private void DeleteEditBackOrForward(int direction)
    {
        if (HasEditSelection)
        {
            DeleteEditSelection();
        }
        else if (direction < 0 && _editCaret > 0)
        {
            _editText = _editText.Remove(_editCaret - 1, 1);
            _editCaret--;
        }
        else if (direction > 0 && _editCaret < _editText.Length)
        {
            _editText = _editText.Remove(_editCaret, 1);
        }
        else
        {
            return;
        }
        _scene.Error = "";
        ResetCaretBlink();
        Invalidate();
    }

    private void MoveEditCaret(int delta, bool extend)
    {
        if (!extend && HasEditSelection)
        {
            var (a, b) = EditSelectionRange();
            _editCaret = delta < 0 ? a : b;
            _editSelectionStart = -1;
        }
        else
        {
            if (extend && _editSelectionStart < 0) _editSelectionStart = _editCaret;
            _editCaret = Math.Clamp(_editCaret + delta, 0, _editText.Length);
            if (extend && _editSelectionStart == _editCaret) _editSelectionStart = -1;
        }
        ResetCaretBlink();
        Invalidate();
    }

    private void MoveEditCaretTo(int pos, bool extend)
    {
        int target = Math.Clamp(pos, 0, _editText.Length);
        if (!extend)
        {
            _editSelectionStart = -1;
            _editCaret = target;
        }
        else
        {
            if (_editSelectionStart < 0) _editSelectionStart = _editCaret;
            _editCaret = target;
            if (_editSelectionStart == _editCaret) _editSelectionStart = -1;
        }
        ResetCaretBlink();
        Invalidate();
    }

    private void SelectAllEdit()
    {
        if (_editText.Length == 0) return;
        _editSelectionStart = 0;
        _editCaret = _editText.Length;
        ResetCaretBlink();
        Invalidate();
    }

    private void CopySelection(bool cut)
    {
        string selected = SelectedEditText();
        if (selected.Length == 0) return;
        SetClipboardText(selected);
        if (cut) DeleteEditSelection();
        ResetCaretBlink();
        Invalidate();
    }

    private void PasteClipboard()
    {
        string text = GetClipboardText();
        if (text.Length == 0) return;
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (char ch in text) if (ch >= 32 && ch != 127) sb.Append(ch);
        InsertEditText(sb.ToString());
    }

    private string GetClipboardText()
    {
        try
        {
            if (!Win32.OpenClipboard(_hwnd)) return "";
            try
            {
                var h = Win32.GetClipboardData(Win32.CF_UNICODETEXT);
                if (h == IntPtr.Zero) return "";
                var p = Win32.GlobalLock(h);
                if (p == IntPtr.Zero) return "";
                try { return Marshal.PtrToStringUni(p) ?? ""; }
                finally { Win32.GlobalUnlock(h); }
            }
            finally { Win32.CloseClipboard(); }
        }
        catch { return ""; }
    }

    private void SetClipboardText(string text)
    {
        try
        {
            if (!Win32.OpenClipboard(_hwnd)) return;
            try
            {
                Win32.EmptyClipboard();
                int bytes = (text.Length + 1) * 2;
                var h = Win32.GlobalAlloc(Win32.GMEM_MOVEABLE, (UIntPtr)bytes);
                if (h == IntPtr.Zero) return;
                var p = Win32.GlobalLock(h);
                if (p == IntPtr.Zero) { Win32.GlobalFree(h); return; }
                Marshal.Copy(text.ToCharArray(), 0, p, text.Length);
                Marshal.WriteInt16(p, text.Length * 2, 0);
                Win32.GlobalUnlock(h);
                Win32.SetClipboardData(Win32.CF_UNICODETEXT, h);
            }
            finally { Win32.CloseClipboard(); }
        }
        catch { }
    }

    private void OnEditKeyDown(int vk)
    {
        bool ctrl = (Win32.GetKeyState(Win32.VK_CONTROL) & 0x8000) != 0;
        bool shift = (Win32.GetKeyState(Win32.VK_SHIFT) & 0x8000) != 0;
        if (ctrl)
        {
            switch (vk)
            {
                case Win32.VK_A: SelectAllEdit(); return;
                case Win32.VK_C: CopySelection(false); return;
                case Win32.VK_X: CopySelection(true); return;
                case Win32.VK_V: PasteClipboard(); return;
            }
            return;
        }
        switch (vk)
        {
            case Win32.VK_RETURN: Submit(); return;
            case Win32.VK_ESCAPE: Win32.PostMessageW(_hwnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero); return;
            case Win32.VK_BACK: DeleteEditBackOrForward(-1); return;
            case Win32.VK_DELETE: DeleteEditBackOrForward(1); return;
            case Win32.VK_LEFT: MoveEditCaret(-1, shift); return;
            case Win32.VK_RIGHT: MoveEditCaret(1, shift); return;
            case Win32.VK_HOME: MoveEditCaretTo(0, shift); return;
            case Win32.VK_END: MoveEditCaretTo(_editText.Length, shift); return;
        }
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
        // 壳消息（NC / ERASEBKGND / MOUSELEAVE）由 ShellWindow 统一处理，业务消息留在本 switch。
        var shellResult = HandleShellMessage(hWnd, msg, wParam, lParam, out bool shellHandled);
        if (shellHandled) return shellResult;

        switch (msg)
        {
            case Win32.WM_PAINT:
            {
                var ps = new Win32.PAINTSTRUCT();
                Win32.BeginPaint(hWnd, out ps);
                Exception? paintError = null;
                try
                {
                    if (_mode == DialogMode.WidgetManager)
                    {
                        DrawManagerUnified();
                    }
                    else
                    {
                        SyncEditScene();
                        _renderer?.Draw(_scene);
                    }
                    _hoverLastPaintMs = Environment.TickCount64;
                    SyncHoverTimer((_mode == DialogMode.WidgetManager)
                        ? _managerRenderer?.HoverAnimating ?? false : _renderer?.HoverAnimating ?? false);
                }
                catch (Exception ex)
                {
                    paintError = ex;
                    LogOnce("paint failed: " + ex.GetType().Name + ": " + ex.Message);
                }
                Win32.EndPaint(hWnd, ref ps);
                if (paintError != null)
                {
                    // 绘制异常不静默：失败时仍向调用方暴露（不进入 /dev/null 吞噬）。
                    throw paintError;
                }
                return IntPtr.Zero;
            }
            case Win32.WM_SIZE:
            {
                int w = (int)(lParam.ToInt64() & 0xFFFF);
                int h = (int)((lParam.ToInt64() >> 16) & 0xFFFF);
                if (w > 0 && h > 0)
                {
                    UpdateSceneLayout(w, h);
                    _managerRenderer?.EnsureCanvas(w, h);
                    _renderer?.Resize(w, h);
                    Invalidate();
                }
                return IntPtr.Zero;
            }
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
                    int btnHover = HitManagerButton(x, y);
                    if (btnHover != _managerBtnHover)
                    {
                        _managerBtnHover = btnHover;
                        Invalidate();
                    }
                    bool handCursor = _managerHover >= 0 || _managerInstanceHover >= 0
                        || _managerHoverControl != WidgetManagerScene.ControlNone || closeHover
                        || _managerBtnHover != TrayButton.None;
                    Win32.SetCursor(Win32.LoadCursorW(IntPtr.Zero, new IntPtr(handCursor ? Win32.IDC_HAND : Win32.IDC_ARROW)));
                    EnsureMouseLeaveTracking(hWnd);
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
                bool iBeam = !hand && _scene.Layout.EditBox.Contains(x, y);
                int cursorId = hand ? Win32.IDC_HAND : (iBeam ? Win32.IDC_IBEAM : Win32.IDC_ARROW);
                Win32.SetCursor(Win32.LoadCursorW(IntPtr.Zero, new IntPtr(cursorId)));
                EnsureMouseLeaveTracking(hWnd);
                return IntPtr.Zero;
            }
            case Win32.WM_LBUTTONDOWN:
            {
                var (x, y) = ClientXY(lParam);
                // 组件管理外延按钮（右下加载插件 / 标题前卸载垃圾桶）：按下反馈并捕获鼠标
                int mgrBtnDown = HitManagerButton(x, y);
                if (mgrBtnDown != TrayButton.None)
                {
                    _managerBtnPressed = mgrBtnDown;
                    Win32.SetCapture(_hwnd);
                    Invalidate();
                    return IntPtr.Zero;
                }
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
                    // 清单不再有「选中组件 → 切到右栏」语义：右栏固定展示全部正在运行的实例。
                    return IntPtr.Zero;
                }
                // 点击编辑框：聚焦并把光标放到末尾（清空选区），不抢占按钮按压逻辑。
                if (_scene.Layout.EditBox.Contains(x, y))
                {
                    _editFocused = true;
                    _editSelectionStart = -1;
                    _editCaret = _editText.Length;
                    Win32.SetFocus(_hwnd);
                    ResetCaretBlink();
                    Invalidate();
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
                if (_managerBtnPressed != TrayButton.None)
                {
                    int pressedBtn = _managerBtnPressed;
                    _managerBtnPressed = TrayButton.None;
                    Win32.ReleaseCapture();
                    var (tx, ty) = ClientXY(lParam);
                    _managerBtnHover = HitManagerButton(tx, ty);
                    Invalidate();
                    if (HitManagerButton(tx, ty) == pressedBtn) PerformManagerButton(pressedBtn);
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
                    // 双击组件行空白处切换启用/关闭；命中控件元素（开关/增加托盘/实例操作）不重复触发
                    if (ctrl == WidgetManagerScene.ControlNone && comp >= 0)
                        ToggleManagerItem(comp);
                }
                return IntPtr.Zero;
            }
            case Win32.WM_KEYDOWN:
            {
                int vk = (int)wParam.ToInt64();
                if (_mode == DialogMode.WidgetManager)
                {
                    OnManagerKeyDown(vk);
                    return IntPtr.Zero;
                }
                OnEditKeyDown(vk);
                return IntPtr.Zero;
            }
            case Win32.WM_CHAR:
            case Win32.WM_IME_CHAR:
            {
                if (_mode == DialogMode.WidgetManager) break;
                int code = (int)wParam.ToInt64();
                if (code >= 32 && code != 127) InsertEditText(((char)code).ToString());
                return IntPtr.Zero;
            }
            case Win32.WM_SETFOCUS:
            {
                if (_mode != DialogMode.WidgetManager)
                {
                    _editFocused = true;
                    _caretVisible = true;
                    SyncCaretTimer(true);
                    Invalidate();
                }
                return IntPtr.Zero;
            }
            case Win32.WM_KILLFOCUS:
            {
                if (_mode != DialogMode.WidgetManager)
                {
                    _editFocused = false;
                    _caretVisible = false;
                    SyncCaretTimer(false);
                    Invalidate();
                }
                return IntPtr.Zero;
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
                        // 两栏清单带：左栏 = 功能区列 0..2，右栏 = 列 3..6（按格边界划分，与内容布局一致）。
                        float splitX = WidgetGeometry.ExtX(_metrics) + 3f * _metrics.CellWidth;
                        if (pt.X >= splitX)
                        {
                            _managerInstanceScroll -= delta / 120;
                            ClampInstanceScroll();
                        }
                        else
                        {
                            _managerScroll -= delta / 120;
                            ClampManagerScroll();
                        }
                        Invalidate();
                    }
                    return IntPtr.Zero;
                }
                break;
            }
            case Win32.WM_TIMER:
                if (wParam.ToInt64() == CaretTimerId)
                {
                    if (_editFocused)
                    {
                        _caretVisible = !_caretVisible;
                        Invalidate();
                    }
                    return IntPtr.Zero;
                }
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
        _managerHoverDetail = -1;
        LoadManagerInstances();
        Invalidate();
    }

    /// <summary>右侧「正在运行的实例」清单：汇总全部组件中正在运行（Running）的实例。</summary>
    private void LoadManagerInstances()
    {
        _managerInstances.Clear();
        if (_manager != null)
        {
            foreach (var it in _managerItems)
            {
                try
                {
                    foreach (var inst in _manager.LoadInstances(it.Id))
                        if (inst.Running) _managerInstances.Add(inst);
                }
                catch { /* 单个组件读取失败不影响其它行 */ }
            }
        }
        ClampInstanceScroll();
    }

    /// <summary>定时/窗口激活刷新：同步组件启用状态与实例运行状态/占用资源，保持当前组件选择。</summary>
    private void RefreshManagerLive()
    {
        if (_manager == null || _mode != DialogMode.WidgetManager) return;
        try
        {
            var items = _manager.LoadItems();
            _managerItems.Clear();
            _managerItems.AddRange(items);
            _managerSelected = Math.Clamp(_managerSelected, -1, _managerItems.Count - 1);
            ClampManagerScroll();
            LoadManagerInstances();
        }
        catch
        {
            // 刷新失败保持上一帧
        }
        Invalidate();
    }

    /// <summary>
    /// 组件管理的统一渲染入口：内置声明式组件（WidgetManagerComponent）产出内容帧 →
    /// WidgetSceneBuilder 映射为场景 → 托盘渲染器（WidgetRenderer）整帧绘制与登记命中。
    /// 面板、外延 chrome、网格内容、滚动条与提示全部由这一条管线输出。
    /// </summary>
    private void DrawManagerUnified()
    {
        if (_managerRenderer == null || _managerComponent == null)
            throw new InvalidOperationException("widget-manager renderer not initialized");
        _managerComponent.ComponentScroll = _managerScroll;
        _managerComponent.InstanceScroll = _managerInstanceScroll;
        _managerComponent.VisibleComponentRows = Math.Max(1, _managerScene.Layout.VisibleComponentRows);
        _managerComponent.VisibleInstanceRows = Math.Max(1, _managerScene.Layout.VisibleInstanceRows);
        var frame = _managerComponent.GetFrame();
        var prevPhases = new Dictionary<string, float>(StringComparer.Ordinal);
        foreach (var a in _managerWidgetScene.Animations)
            if (!string.IsNullOrEmpty(a.Key)) prevPhases[a.Key] = a.Phase;
        var animations = new List<AnimState>(frame.Items.Count);
        var items = WidgetSceneBuilder.FromFrameItems(frame.Items, null, prevPhases, animations);

        var ms = _managerWidgetScene;
        ms.Animations = animations;
        ms.Width = _scene.Width;
        ms.Height = _scene.Height;
        ms.Scale = _scale;
        ms.IsLight = _scene.IsLight;
        ms.AccentR = _scene.AccentR;
        ms.AccentG = _scene.AccentG;
        ms.AccentB = _scene.AccentB;
        if (_managerHintText.Length > 0 && Environment.TickCount64 < _managerHintUntil)
        {
            ms.Title = _managerHintText;
        }
        else
        {
            _managerHintText = "";
            ms.Title = frame.Title;
        }
        ms.TitleIcon = frame.Icon;
        ms.Status = frame.Status;
        ms.IsExternal = true;
        // 保留对话框白色面板背景（Liquid Glass 不透明基底），清单仅在面板内排版，不额外绘制行卡片。
        ms.NoPanel = false;
        ms.SettingsButtonVisible = false;
        ms.Metrics = _metrics;
        ms.ExtX = WidgetGeometry.ExtX(_metrics);
        ms.ExtY = WidgetGeometry.ExtY(_metrics);
        ms.Columns = 7;
        ms.Rows = 3;
        ms.FrameLeft = 0f;
        ms.FrameTop = 0f;
        ms.PackLeft = -1f;
        ms.PackTop = -1f;
        ms.IconSize = _metrics.DisplayIconSize(_dpi / 96.0);
        ms.GridWidth = Math.Max(1, ms.Width - ms.ExtX * 2);
        ms.GridHeight = Math.Max(1, ms.Height - ms.ExtY * 2);
        ms.Items = items;
        WidgetSceneBuilder.ApplyGrid(ms, items);
        ms.PointerX = _scene.PointerX;
        ms.PointerY = _scene.PointerY;
        // 组件管理不再有「详情」图标，不显示条目级 tooltip。
        ms.HoverIndex = -1;
        // 外延槽位：右下角（区 5）= 加载插件（打开系统文件选择框选 .zip）；标题胶囊左侧 = 卸载插件（垃圾桶）。
        ms.TopButtons.Clear();
        ms.PluginSlots.Clear();
        ms.PluginSlots[TrayZone.BottomRight] = new WidgetSceneSlot
        {
            Icon = "glyph:E710", // 加号：加载插件
            CommandId = "mgr:loadPlugin",
            Tooltip = "加载插件（选择 .zip 安装）",
        };
        ms.TitleLeadingButton = new WidgetSceneSlot
        {
            Icon = "glyph:E74D", // 垃圾桶：卸载插件
            CommandId = "mgr:unloadPlugin",
            Tooltip = "卸载插件（删除悬停/选中的插件包）",
        };
        // 外延 chrome 的悬停/按下反馈走与托盘同源的 TrayButton 常量。
        ms.HoverButton = _closeHover ? TrayButton.Close : _managerBtnHover;
        ms.PressedButton = _closePressed ? TrayButton.Close : _managerBtnPressed;
        _managerRenderer.Draw(ms);
    }

    /// <summary>
    /// 组件管理命中：统一渲染管线的 DisplayList 元素级命令（mgr:*）单一来源。
    /// 帧结构：条目 0 = 左栏合并区域（组件清单），条目 1 = 右栏合并区域（正在运行的实例清单）。
    /// 返回 (组件行/-1, 实例行/-1, 控件类型, 控件所属行)。
    /// </summary>
    private (int component, int instance, int control, int controlIndex) HitManagerControl(int x, int y)
    {
        if (_managerRenderer == null || _managerComponent == null)
            return (-1, -1, WidgetManagerScene.ControlNone, -1);
        var disp = _managerRenderer.Display;
        if (disp.Entries.Count == 0) DrawManagerUnified();
        int entryId = disp.Hit(x, y, DisplayEntryKind.TrayItem);
        if (entryId < 0) return (-1, -1, WidgetManagerScene.ControlNone, -1);
        if (!disp.TryGet(entryId, out var e)) return (-1, -1, WidgetManagerScene.ControlNone, -1);
        int itemIdx = e.Index;

        string? cmd = _managerRenderer.HitElementCommand(itemIdx, x, y);
        if (string.IsNullOrEmpty(cmd))
        {
            // 行空白处：按 y 回落映射到所在行（用于光标手型/悬停），无命令。
            int area = itemIdx == 0 ? 0 : 1;
            var rect = disp.RectOf(entryId);
            int row = (int)((y - (rect.Y + WidgetManagerComponent.HeaderH)) / WidgetManagerComponent.RowH);
            return (area == 0 ? ManagerRowComponentIndex(row) : -1,
                    area == 1 ? ManagerRowInstanceIndex(row) : -1,
                    WidgetManagerScene.ControlNone, -1);
        }
        if (cmd.StartsWith("mgr:inst:", StringComparison.Ordinal))
        {
            int instIdx = _managerInstances.FindIndex(i => string.Equals("mgr:inst:" + i.Id, cmd, StringComparison.Ordinal));
            if (instIdx < 0) return (-1, -1, WidgetManagerScene.ControlNone, -1);
            return (-1, instIdx, WidgetManagerScene.ControlInstanceAction, instIdx);
        }
        if (cmd.StartsWith("mgr:switch:", StringComparison.Ordinal))
        {
            int i = FindManagerItem(cmd, "mgr:switch:");
            return (i, -1, WidgetManagerScene.ControlSwitch, i);
        }
        if (cmd.StartsWith("mgr:add:", StringComparison.Ordinal))
        {
            int i = FindManagerItem(cmd, "mgr:add:");
            return (i, -1, WidgetManagerScene.ControlAdd, i);
        }
        return (-1, -1, WidgetManagerScene.ControlNone, -1);
    }

    /// <summary>左栏可视行 r → 组件数据索引（越界返回 -1）。</summary>
    private int ManagerRowComponentIndex(int row)
    {
        int visible = Math.Max(1, _managerScene.Layout.VisibleComponentRows);
        int first = Math.Clamp(_managerScroll, 0, Math.Max(0, _managerItems.Count - visible));
        int idx = first + row;
        return row >= 0 && idx >= 0 && idx < _managerItems.Count ? idx : -1;
    }

    /// <summary>右栏可视行 r → 运行实例数据索引（越界返回 -1）。</summary>
    private int ManagerRowInstanceIndex(int row)
    {
        int visible = Math.Max(1, _managerScene.Layout.VisibleInstanceRows);
        int first = Math.Clamp(_managerInstanceScroll, 0, Math.Max(0, _managerInstances.Count - visible));
        int idx = first + row;
        return row >= 0 && idx >= 0 && idx < _managerInstances.Count ? idx : -1;
    }

    private int FindManagerItem(string cmd, string prefix)
    {
        string id = cmd.Substring(prefix.Length);
        for (int i = 0; i < _managerItems.Count; i++)
            if (string.Equals(_managerItems[i].Id, id, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    private void SyncManagerHover(int x, int y)
    {
        var (comp, inst, ctrl, ctrlIdx) = HitManagerControl(x, y);
        // 详情图标已移除：不再有详情悬浮态。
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
        if (string.Equals(item.Kind, WidgetFolderScope.Kind, StringComparison.OrdinalIgnoreCase))
        {
            folder = PickFolderPath(_hwnd, FolderText("folder.picker.add", "Select a folder to add as a tray"));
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
                _managerScroll = Math.Max(0, _managerScroll - 1);
                ClampManagerScroll();
                Invalidate();
                break;
            case Win32.VK_DOWN:
                _managerScroll++;
                ClampManagerScroll();
                Invalidate();
                break;
            case Win32.VK_PRIOR: // Page Up：上一页（组件清单）
                _managerScroll = Math.Max(0, _managerScroll - VisibleManagerRows());
                ClampManagerScroll();
                Invalidate();
                break;
            case Win32.VK_NEXT: // Page Down：下一页（组件清单）
                _managerScroll += VisibleManagerRows();
                ClampManagerScroll();
                Invalidate();
                break;
            case Win32.VK_SPACE:
            case Win32.VK_RETURN:
                if (_managerSelected >= 0 && _managerSelected < _managerItems.Count)
                    ToggleManagerItem(_managerSelected);
                break;
        }
    }

    private int VisibleManagerRows() => Math.Max(1, _managerScene.Layout.VisibleComponentRows);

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
        // 快照失效后由 Catalog 统一重取；窗口自身不拼装度量。
        Catalog.Shared.Invalidate();
        _metrics = Catalog.Shared.Metrics;
        _scale = ExtWindowLayout.ChromeScale(_metrics, _dpi / 96.0);
        try
        {
            var suggested = Marshal.PtrToStructure<Win32.RECT>(lParam);
            Win32.SetWindowPos(_hwnd, IntPtr.Zero, suggested.Left, suggested.Top,
                suggested.Right - suggested.Left, suggested.Bottom - suggested.Top,
                Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
        }
        catch { }
        Win32.GetClientRect(_hwnd, out var cr);
        if (cr.Right - cr.Left > 0 && cr.Bottom - cr.Top > 0)
            UpdateSceneLayout(cr.Right - cr.Left, cr.Bottom - cr.Top);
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
        string path = PickFolderPath(_hwnd, FolderText("folder.picker.browse", "Select folder"));
        if (path.Length == 0) return;
        _editText = path;
        _editCaret = path.Length;
        _editSelectionStart = -1;
        _scene.EditEmpty = false;
        _scene.Error = "";
        ResetCaretBlink();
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

    /// <summary>打开系统文件选择器（IFileOpenDialog，选单个 .zip 插件包）；取消/失败返回空串。</summary>
    private static unsafe string PickPluginZipPath(IntPtr owner, string title)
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
                dlg->SetOptions(opts | FILEOPENDIALOGOPTIONS.FOS_FORCEFILESYSTEM | FILEOPENDIALOGOPTIONS.FOS_FILEMUSTEXIST | FILEOPENDIALOGOPTIONS.FOS_PATHMUSTEXIST);
                fixed (char* pTitle = title)
                {
                    dlg->SetTitle(pTitle);
                }
                // 过滤器：插件包 (*.zip)
                fixed (char* pName = "插件包 (*.zip)")
                fixed (char* pSpec = "*.zip")
                {
                    var filter = new COMDLG_FILTERSPEC { pszName = pName, pszSpec = pSpec };
                    dlg->SetFileTypes(1, &filter);
                }
                if (dlg->Show(new HWND(owner)).Failed) return "";
                IShellItem* item = null;
                if (dlg->GetResult(&item).Failed || item == null) return "";
                try
                {
                    var hrName = item->GetDisplayName(SIGDN.SIGDN_FILESYSPATH, out var pszPath);
                    if (hrName.Succeeded && pszPath.Value != null) return pszPath.ToString() ?? "";
                    return "";
                }
                finally { item->Release(); }
            }
            finally { dlg->Release(); }
        }
        catch { return ""; }
    }

    /// <summary>
    /// 组件管理外延按钮动作：右下角（TrayButton.BottomRight）= 加载插件（系统文件选择框选 zip 安装并热重载）；
    /// 标题前垃圾桶（TrayButton.TitleLeading）= 卸载悬停/选中的插件。
    /// </summary>
    private void PerformManagerButton(int trayButton)
    {
        if (_manager == null) return;
        if (trayButton == TrayButton.BottomRight)
        {
            string zip = PickPluginZipPath(_hwnd, "选择插件包 (.zip)");
            if (zip.Length == 0) return;
            bool ok = false;
            try { ok = _manager.LoadPlugin(zip); } catch { }
            ReloadManager(_managerSelected);
            ShowManagerHint(ok ? "插件已加载" : "加载失败（包无效或校验未通过）");
            Invalidate();
            return;
        }
        if (trayButton == TrayButton.TitleLeading)
        {
            int target = _managerHover >= 0 && _managerHover < _managerItems.Count
                ? _managerHover
                : (_managerSelected >= 0 && _managerSelected < _managerItems.Count ? _managerSelected : -1);
            if (target < 0)
            {
                ShowManagerHint("请先悬停或选择一个插件再卸载");
                Invalidate();
                return;
            }
            string id = _managerItems[target].Id;
            string name = _managerItems[target].Name;
            bool ok = false;
            try { ok = _manager.UnloadPlugin(id); } catch { }
            ReloadManager(Math.Min(target, Math.Max(0, _managerItems.Count - 1)));
            ShowManagerHint(ok ? $"已卸载：{name}" : $"卸载失败：{name}");
            Invalidate();
        }
    }

    /// <summary>组件管理窗口底部标题胶囊处的临时提示（3.5 秒后恢复为「组件管理」）。</summary>
    private void ShowManagerHint(string text)
    {
        _managerHintText = text;
        _managerHintUntil = Environment.TickCount64 + 3500;
        SyncManagerHintTimer();
    }

    private void SyncManagerHintTimer()
    {
        if (_managerHintText.Length == 0) return;
        long remain = _managerHintUntil - Environment.TickCount64;
        if (remain <= 0)
        {
            _managerHintText = "";
            return;
        }
        try
        {
            _managerHintTimer?.Dispose();
            _managerHintTimer = new System.Threading.Timer(_ =>
            {
                _managerHintTimer?.Dispose();
                _managerHintTimer = null;
            }, null, (int)remain + 50, Timeout.Infinite);
        }
        catch { }
    }

    private void ShowError(string message)
    {
        _scene.Error = message;
        Invalidate();
    }

    private void Submit()
    {
        if (_trayMissing) return;
        string raw = _editText ?? "";
        raw = raw.Trim().Trim('"').Trim();
        if (raw.Length == 0)
        {
            ShowError(FolderText("folder.error.empty", "Enter or choose a folder path."));
            return;
        }
        string full;
        try
        {
            full = Path.GetFullPath(raw);
        }
        catch
        {
            ShowError(FolderText("folder.error.invalidPath", "Invalid path format; check and retry."));
            return;
        }
        if (!Directory.Exists(full))
        {
            ShowError(FolderText("folder.error.notFound", "Folder does not exist; check the path."));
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
                    _trayMissing = true;
                    ShowError(FolderText("folder.error.missing", "This tray no longer exists; it may have been closed."));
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
            // 新建托盘优先使用声明 folder-tray 作用域的插件；未部署时回退内置 folder 实现
            var folderWidget = WidgetFolderScope.Manifest;
            var cfg = new WidgetConfig
            {
                Id = Guid.NewGuid().ToString("N"),
                Kind = folderWidget?.Kind ?? "folder",
                WidgetId = folderWidget?.Id ?? "",
                FolderPath = full,
                DisplayName = FolderNameOf(full),
                Form = WidgetForm.DesktopWidget,
                Columns = folderWidget?.Columns ?? WidgetLimits.DefaultColumns,
                Rows = folderWidget?.Rows ?? WidgetLimits.DefaultRows,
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
            ShowError(FolderText("folder.error.saveFailed", "Save failed: {err}", ("err", ex.Message)));
        }
    }

    private static string FolderNameOf(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? path : name;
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

    /// <summary>主题偏好变化后同步已打开对话框的场景配色（UI 线程事件驱动）。</summary>
    private void OnThemeChanged(ThemeService.ThemeState state)
    {
        if (_disposed) return;
        _scene.IsLight = state.IsLight;
        _scene.AccentR = state.AccentR;
        _scene.AccentG = state.AccentG;
        _scene.AccentB = state.AccentB;
        Invalidate();
    }

    private static readonly HashSet<string> _loggedOnce = new(StringComparer.Ordinal);

    /// <summary>关键失败写入 host.log（同键只记一次，不吞掉错误）。</summary>
    private static void LogOnce(string message)
    {
        if (!ConfigPaths.HostLogEnabled) return;
        if (!_loggedOnce.Add(message)) return;
        try
        {
            Directory.CreateDirectory(ConfigPaths.RootDirectory);
            File.AppendAllText(ConfigPaths.HostLogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}\n");
        }
        catch { }
    }

    private void Cleanup()
    {
        if (_disposed) return;
        _disposed = true;
        ThemeService.Shared.Changed -= OnThemeChanged;
        Instances.Remove(_hwnd);
        if (ReferenceEquals(Current, this)) Current = null;
        if (ReferenceEquals(_lastEditWindow, this)) _lastEditWindow = null;
        SyncCaretTimer(false);
        try { _managerRenderer?.Dispose(); } catch { }
        try { _renderer?.Dispose(); } catch { }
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
            if (ConfigPaths.HostLogEnabled)
            {
                try
                {
                    Directory.CreateDirectory(ConfigPaths.RootDirectory);
                    File.AppendAllText(ConfigPaths.HostLogFile,
                        $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} dialog-init-fail: {ex}\n");
                }
                catch { }
            }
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
