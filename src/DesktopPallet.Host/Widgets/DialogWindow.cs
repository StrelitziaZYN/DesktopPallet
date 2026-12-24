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

namespace DesktopPallet.Host.Widgets;

internal enum DialogMode
{
    CreateTray,
    ChangePath,
    /// <summary>组件管理：列出已检测到的组件，双击启用 / 关闭对应桌面托盘。</summary>
    WidgetManager,
    /// <summary>媒体源选择：界面完全由插件 manifest dialogs["mediaSource"] 声明，走统一声明式对话框渲染管线。</summary>
    MediaSource,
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
    // ---- MediaSource 模式（统一声明式对话框管线）：spec 来自插件 manifest dialogs["mediaSource"] ----
    private DialogSpec? _mediaSpec;
    private MediaSourceDialogHost? _mediaHost;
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
    private bool _disposed;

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
    private static DialogWindow? _lastMediaWindow;
    private static DialogWindow? _lastEditWindow;

    /* ---------------- 静态入口 ---------------- */

    public static DialogWindow? Current { get; private set; }

    public static DialogWindow Open(DialogMode mode, string? changeId, bool quitOnDestroy, Action? onSaved,
        WidgetManagerContext? manager = null)
    {
        // 同模式才复用已打开窗口；不同模式（如媒体源弹窗打开时点更改路径）各开各的，避免误把别模式窗口置前。
        DialogWindow? existing = FindOpen(mode);
        if (existing == null && mode is DialogMode.CreateTray or DialogMode.ChangePath)
            existing = _lastEditWindow;
        if (existing != null && !existing._disposed && existing._mode == mode && Win32.IsWindow(existing._hwnd))
        {
            existing.BringToFront();
            return existing;
        }
        var win = new DialogWindow(mode, changeId, quitOnDestroy, onSaved, manager, null, null);
        if (mode is DialogMode.CreateTray or DialogMode.ChangePath) _lastEditWindow = win;
        Current = win;
        return win;
    }

    /// <summary>
    /// 打开媒体源选择对话框（统一声明式管线）：界面完全来自插件 manifest dialogs["mediaSource"]
    /// （<paramref name="spec"/>），数据与回调由 <paramref name="host"/> 注入；未声明 spec 时返回 null。
    /// </summary>
    public static DialogWindow? OpenMediaSource(DialogSpec? spec, MediaSourceDialogHost host)
    {
        if (spec == null) return null;
        if ((FindOpen(DialogMode.MediaSource) ?? _lastMediaWindow) is { } open
            && !open._disposed && Win32.IsWindow(open._hwnd))
        {
            // 复用已打开窗口：宿主数据（实例/回调/源列表）与 spec 整体替换为新上下文，再刷新绘制。
            open.ReplaceMediaHost(host, spec);
            open.BringToFront();
            return open;
        }
        var win = new DialogWindow(DialogMode.MediaSource, null, false, null, null, spec, host);
        _lastMediaWindow = win;
        Current = win;
        return win;
    }

    private DialogWindow(DialogMode mode, string? changeId, bool quitOnDestroy, Action? onSaved,
        WidgetManagerContext? manager = null, DialogSpec? mediaSpec = null, MediaSourceDialogHost? mediaHost = null)
    {
        _mode = mode;
        _changeId = changeId;
        _quitOnDestroy = quitOnDestroy;
        _manager = manager;
        _mediaSpec = mediaSpec;
        _mediaHost = mediaHost;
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
        _scene.ShowChromeActions = mode == DialogMode.MediaSource;
        _scene.AccentR = theme.AccentR;
        _scene.AccentG = theme.AccentG;
        _scene.AccentB = theme.AccentB;
        _scene.Scale = _scale;
        ThemeService.Shared.Changed += OnThemeChanged;

        // 8 区外延模型：窗口 = 整数个标准格的功能区 + 四边各 2/5 格外延；无标题栏。
        int clientW = mode == DialogMode.WidgetManager
            ? WidgetManagerLayoutCalc.LogicalWidth(_metrics)
            : mode == DialogMode.MediaSource && mediaSpec != null
                ? ExtWindowLayout.FrameWidth(_metrics, mediaSpec.Columns)
                : DialogLayoutCalculator.LogicalWidth(_metrics);
        int clientH = mode == DialogMode.WidgetManager
            ? WidgetManagerLayoutCalc.LogicalHeight(_metrics)
            : mode == DialogMode.MediaSource && mediaSpec != null
                ? ExtWindowLayout.FrameHeight(_metrics, mediaSpec.Rows)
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
            DialogMode.CreateTray => "创建托盘",
            DialogMode.WidgetManager => "组件管理",
            DialogMode.MediaSource => string.IsNullOrWhiteSpace(mediaSpec?.Title) ? "选择媒体源" : mediaSpec!.Title,
            _ => "更改路径",
        };
        _scene.Title = title;
        if (mode != DialogMode.WidgetManager && mode != DialogMode.MediaSource)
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

        // 纯自绘窗口：不再创建原生 EDIT 子窗口（WS_EX_NOREDIRECTIONBITMAP + DComp 下原生子窗口会透出桌面壁纸）；
        // 输入框文本、选区、光标与 IME 提交结果由 DialogRenderer 绘制、本窗口处理键盘/剪贴板。
        UpdateSceneLayout(clientW, clientH);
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
        else if (mode == DialogMode.MediaSource)
        {
            Win32.SetFocus(_hwnd);
            MediaProbe.SnapshotChanged += OnMediaSnapshotChanged;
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
                || _managerHoverControl != WidgetManagerScene.ControlNone)
            {
                _managerHover = -1;
                _managerInstanceHover = -1;
                _managerHoverControl = WidgetManagerScene.ControlNone;
                _managerHoverControlIndex = -1;
                Invalidate();
            }
            return;
        }
        if (_mode == DialogMode.MediaSource)
        {
            if (_mediaHost != null && (_mediaHost.HoverIndex != -1 || _mediaHost.HoveredAction.Length > 0))
            {
                _mediaHost.HoverIndex = -1;
                _mediaHost.HoveredAction = "";
                _mediaHost.PressedAction = "";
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
            _managerScene.Layout = WidgetManagerLayoutCalc.Compute(width, height, _scale, _metrics);
            ClampManagerScroll();
            return;
        }
        if (_mode == DialogMode.MediaSource && _mediaSpec != null)
        {
            var fn = ExtWindowLayout.FunctionRect(width, height, _metrics);
            _mediaSpec.Layout(_metrics.CellWidth, _metrics.CellHeight, fn.X, fn.Y, _scale);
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

    // ---------------- MediaSource 模式：统一声明式对话框（dialogs["mediaSource"] → DrawSpec） ----------------

    /// <summary>列表按内容自适应后的矩形（与 DialogControlPainter 的 listBox 完全同口径）。</summary>
    /// <summary>列表最终矩形：统一内容块布局（DialogRenderer.LayoutUnifiedBlock）已写入元素 Rect（自然高度），
    /// 此处只保证不小于最小一行高（兼容未走统一布局的调用）。</summary>
    private static System.Drawing.RectangleF MediaListBox(System.Drawing.RectangleF rect, int total, float sc)
    {
        float rowH = 32f * sc;
        float pad = 6f * sc;
        float minH = pad * 2f + rowH;
        return new System.Drawing.RectangleF(rect.X, rect.Y, rect.Width, Math.Max(rect.Height, minH));
    }

    private static int MediaListVisibleRows(System.Drawing.RectangleF rect, int total, float sc)
    {
        var box = MediaListBox(rect, total, sc);
        float rowH = 32f * sc;
        return Math.Max(1, (int)Math.Floor(Math.Max(1f, box.Height - 12f * sc) / rowH));
    }

    /// <summary>当前 MediaSource 声明式对话框的计算数据（矩形由 DialogSpec.Layout 给出，绘制与命中共源）。</summary>
    private DialogControlData BuildMediaData()
    {
        var host = _mediaHost!;
        var spec = _mediaSpec!;
        var fn = ExtWindowLayout.FunctionRect(_scene.Width, _scene.Height, _metrics);
        spec.Layout(_metrics.CellWidth, _metrics.CellHeight, fn.X, fn.Y, _scale);
        var list = spec.Elements.Find(e => e.Type == "list");
        var items = new List<string>(host.Sources.Count);
        var labels = new List<string>(host.Sources.Count);
        var data = new DialogControlData
        {
            Text = "",
            ListItems = items,
            ListLabels = labels,
            SelectedIndex = host.SelectedIndex,
            HoverIndex = host.HoverIndex,
            ScrollRow = host.ScrollRow,
            RowHeight = 32f,
            EmptyText = host.Sources.Count == 0 ? "（当前没有检测到媒体源，点击“确定”重新检测）" : "",
            HoveredAction = host.HoveredAction,
            PressedAction = host.PressedAction,
        };
        for (int i = 0; i < host.Sources.Count; i++)
        {
            items.Add(host.Sources[i].AppId);
            labels.Add(host.Sources[i].Label);
        }
        if (list != null)
        {
            // 统一内容块布局（与 DrawSpec 同一函数）：先确定提示/列表在合并区域内的最终矩形，
            // 再用最终列表高度求可见行数（布局确定性：与 data.ScrollRow 无关，无循环依赖）。
            Rendering.DialogRenderer.LayoutUnifiedBlock(spec, data, fn, _scale);
            float sc = Math.Max(0.5f, _scale);
            int visible = MediaListVisibleRows(list.Rect, host.Sources.Count, sc);
            host.ClampScroll(visible, 32);
            data.ScrollRow = host.ScrollRow;
        }
        return data;
    }

    /// <summary>绘制 MediaSource 一帧：面板 + 外延 chrome + 插件声明控件（全走 DialogRenderer.DrawSpec）。</summary>
    private void DrawMediaSpec()
    {
        if (_mediaSpec == null || _mediaHost == null) return;
        var data = BuildMediaData();
        var spec = _mediaSpec;
        var fn = ExtWindowLayout.FunctionRect(_scene.Width, _scene.Height, _metrics);
        // 需要标题/状态栏文案由 spec 驱动；DrawExtChrome 使用 _scene.Title（已在 ctor 按 spec.Title 设置）。
        _scene.Metrics = _metrics;
        _scene.CloseHover = _closeHover;
        _scene.ClosePressed = _closePressed;
        var theme = ThemeService.Shared.Current;
        _scene.AccentR = theme.AccentR;
        _scene.AccentG = theme.AccentG;
        _scene.AccentB = theme.AccentB;
        _scene.IsLight = theme.IsLight;
        // 规范 v2.1 对话框的外延动作（与「更改路径」对话框一致）：区 1 取消 / 区 5 保存。
        _scene.HoverButton = _mediaHost.HoveredAction == "ok" ? DialogButton.Primary : DialogButton.None;
        _scene.PressedButton = _mediaHost.PressedAction == "ok" ? DialogButton.Primary : DialogButton.None;
        _renderer.DrawSpec(spec, _scene, data, fn, _scale);
    }

    /// <summary>MediaSource 命中：返回点击的 DisplayList 条目（按钮 action 或列表行索引）。</summary>
    private DisplayEntry? HitMediaEntry(int x, int y)
    {
        if (_mediaSpec == null || _mediaHost == null) return null;
        _renderer.Display.ClearEntries();
        // 重建条目表（不绘制）：与 DrawSpec 使用同一 spec.Layout、统一内容块布局与同一 Id 规则。
        var data = BuildMediaData();
        var spec = _mediaSpec;
        var fn = ExtWindowLayout.FunctionRect(_scene.Width, _scene.Height, _metrics);
        Rendering.DialogRenderer.LayoutUnifiedBlock(spec, data, fn, _scale);
        foreach (var e in spec.Elements)
        {
            _renderer.Display.Add(e.DisplayId, e.Type == "button" ? DisplayEntryKind.Button
                : e.Type == "list" ? DisplayEntryKind.ListRow
                : e.Type == "input" ? DisplayEntryKind.Input
                : e.Type == "toggle" ? DisplayEntryKind.Toggle
                : e.Type == "image" ? DisplayEntryKind.Image
                : e.Type == "progress" ? DisplayEntryKind.Progress : DisplayEntryKind.Text,
                e.Rect, $"dialog:{spec.Id}:{e.DisplayId}", DisplayEntryState.Default,
                commandId: e.Action.Length > 0 ? e.Action : null);
        }
        // 列表行：与 DialogControlPainter 的 listBox 几何一致（按内容自适应高度并垂直居中，
        // 内边距 6、行高 32 scaled、行左 4 右 8）。
        var list = spec.Elements.Find(e => e.Type == "list");
        if (list != null)
        {
            float sc = Math.Max(0.5f, _scale);
            float rowH = 32f * sc;
            float pad = 6f * sc;
            int total = data.ListItems.Count;
            var listBox = MediaListBox(list.Rect, total, sc);
            int visible = Math.Max(1, (int)Math.Floor(Math.Max(1f, listBox.Height - pad * 2f) / rowH));
            bool needScrollbar = total > visible;
            float scrollW = needScrollbar ? 10f * sc : 0f;
            int scroll = Math.Clamp(data.ScrollRow, 0, Math.Max(0, total - visible));
            for (int r = 0; r < visible; r++)
            {
                int idx = scroll + r;
                if (idx >= total) break;
                float rowTop = listBox.Y + pad + r * rowH;
                var rowRect = new System.Drawing.RectangleF(listBox.X + 4f * sc, rowTop + 1f,
                    Math.Max(1f, listBox.Width - 8f * sc - scrollW), Math.Max(1f, rowH - 2f));
                int rowId = (list.DisplayId + 1000) + r;
                _renderer.Display.Add(rowId, DisplayEntryKind.ListRow, rowRect,
                    $"dialog:{spec.Id}:row:{idx}", DisplayEntryState.Default, index: idx);
            }
        }
        // 外延 chrome 动作（最后登记 → DisplayList.Hit 反向遍历优先命中）：仅区 5 保存。
        // 左下区 1 的取消按钮与 Esc / 右上关闭重复，不再绘制与命中。
        var chrome = ExtWindowLayout.Chrome(_scene.Width, _scene.Height, _scale, _metrics, 0f);
        _renderer.Display.Add(DisplayIds.DialogElementBase - 1, DisplayEntryKind.Button, chrome.BottomRight,
            $"dialog:{spec.Id}:chrome:ok", DisplayEntryState.Default, commandId: "ok");
        return _renderer.Display.TryHit(x, y, out var hit) ? hit : null;
    }

    private void SyncMediaHover(int x, int y)
    {
        if (_mediaSpec == null || _mediaHost == null) return;
        var host = _mediaHost;
        string hoveredAction = "";
        int hoverRow = -1;
        var hit = HitMediaEntry(x, y);
        if (hit is { } e)
        {
            if (e.Kind == DisplayEntryKind.Button && e.CommandId is { Length: > 0 } cmd) hoveredAction = cmd;
            else if (e.Kind == DisplayEntryKind.ListRow && e.Index >= 0) hoverRow = e.Index;
        }
        _scene.PointerX = x;
        _scene.PointerY = y;
        bool changed = host.HoveredAction != hoveredAction || host.HoverIndex != hoverRow
            || _scene.PointerX != x || _scene.PointerY != y;
        host.HoveredAction = hoveredAction;
        host.HoverIndex = hoverRow;
        if (changed) Invalidate();
    }

    /// <summary>MediaSource 键盘：Esc 关闭、回车确认、上下/Home/End 移动选中并保证可见、滚轮滚动。</summary>
    private void OnMediaKeyDown(int vk)
    {
        if (_mediaHost == null || _mediaSpec == null) return;
        var host = _mediaHost;
        var fn = ExtWindowLayout.FunctionRect(_scene.Width, _scene.Height, _metrics);
        var spec = _mediaSpec;
        spec.Layout(_metrics.CellWidth, _metrics.CellHeight, fn.X, fn.Y, _scale);
        var list = spec.Elements.Find(e => e.Type == "list");
        int visible = 1;
        if (list != null)
        {
            float sc = Math.Max(0.5f, _scale);
            visible = MediaListVisibleRows(list.Rect, host.Sources.Count, sc);
        }
        switch (vk)
        {
            case Win32.VK_ESCAPE:
                Win32.PostMessageW(_hwnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                break;
            case Win32.VK_RETURN:
                CommitMediaSource();
                break;
            case Win32.VK_UP:
                host.MoveSelection(-1, visible);
                Invalidate();
                break;
            case Win32.VK_DOWN:
                host.MoveSelection(1, visible);
                Invalidate();
                break;
            case Win32.VK_HOME:
                host.MoveSelection(-host.Sources.Count, visible);
                Invalidate();
                break;
            case Win32.VK_END:
                host.MoveSelection(host.Sources.Count, visible);
                Invalidate();
                break;
        }
    }

    private void OnMediaWheel(int delta, int x, int y)
    {
        if (_mediaHost == null || _mediaSpec == null || _mediaHost.Sources.Count == 0) return;
        var host = _mediaHost;
        var fn = ExtWindowLayout.FunctionRect(_scene.Width, _scene.Height, _metrics);
        var spec = _mediaSpec;
        spec.Layout(_metrics.CellWidth, _metrics.CellHeight, fn.X, fn.Y, _scale);
        var list = spec.Elements.Find(e => e.Type == "list");
        if (list == null) return;
        float sc = Math.Max(0.5f, _scale);
        int visible = MediaListVisibleRows(list.Rect, host.Sources.Count, sc);
        int before = host.ScrollRow;
        host.ScrollRow += delta > 0 ? -3 : 3;
        host.ClampScroll(visible, 32);
        if (host.ScrollRow != before) Invalidate();
    }

    /// <summary>复用时替换宿主数据（同模式再次打开指向另一个实例/回调）与 spec 并重绘。</summary>
    private void ReplaceMediaHost(MediaSourceDialogHost host, DialogSpec spec)
    {
        _mediaHost = host;
        _mediaSpec = spec;
        Invalidate();
    }

    private void CommitMediaSource()
    {
        if (_mediaHost == null) return;
        var host = _mediaHost;
        bool hadSources = host.Sources.Count > 0;
        string appId = host.SelectedIndex >= 0 && host.SelectedIndex < host.Sources.Count
            ? host.Sources[host.SelectedIndex].AppId : "";
        // 关闭当前弹窗（WM_CLOSE 走 DestroyWindow → Cleanup），再触发回调。
        Win32.PostMessageW(_hwnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        if (!hadSources)
        {
            try { host.OnRetry?.Invoke(); } catch (Exception ex) { host.Log?.Invoke("media-source-retry-fail: " + ex.Message); }
            return;
        }
        if (appId.Length == 0) return;
        try { host.OnSelected(appId); }
        catch (Exception ex) { host.Log?.Invoke("media-source-select-fail: " + ex.Message); }
    }

    private int HitButton(int x, int y)
    {
        if (_mode == DialogMode.WidgetManager || _mode == DialogMode.MediaSource) return DialogButton.None;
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
                try
                {
                    if (_mode == DialogMode.WidgetManager)
                    {
                        SyncManagerScene();
                        _renderer.DrawManager(_scene, _managerScene);
                    }
                    else if (_mode == DialogMode.MediaSource && _mediaSpec != null && _mediaHost != null)
                    {
                        DrawMediaSpec();
                    }
                    else
                    {
                        SyncEditScene();
                        _renderer.Draw(_scene);
                    }
                    _hoverLastPaintMs = Environment.TickCount64;
                    SyncHoverTimer(_renderer.HoverAnimating);
                }
                catch { }
                Win32.EndPaint(hWnd, ref ps);
                return IntPtr.Zero;
            }
            case Win32.WM_SIZE:
            {
                int w = (int)(lParam.ToInt64() & 0xFFFF);
                int h = (int)((lParam.ToInt64() >> 16) & 0xFFFF);
                if (w > 0 && h > 0)
                {
                    UpdateSceneLayout(w, h);
                    _renderer.Resize(w, h);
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
                    bool handCursor = _managerHover >= 0 || _managerInstanceHover >= 0
                        || _managerHoverControl != WidgetManagerScene.ControlNone || closeHover;
                    Win32.SetCursor(Win32.LoadCursorW(IntPtr.Zero, new IntPtr(handCursor ? Win32.IDC_HAND : Win32.IDC_ARROW)));
                    EnsureMouseLeaveTracking(hWnd);
                    return IntPtr.Zero;
                }
                if (_mode == DialogMode.MediaSource)
                {
                    SyncMediaHover(x, y);
                    var mhit = HitMediaEntry(x, y);
                    bool handM = closeHover || (mhit is { } me && (me.Kind == DisplayEntryKind.Button || me.Kind == DisplayEntryKind.ListRow));
                    Win32.SetCursor(Win32.LoadCursorW(IntPtr.Zero, new IntPtr(handM ? Win32.IDC_HAND : Win32.IDC_ARROW)));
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
                // 区 3 关闭按钮：按下给出 pressed 反馈
                if (CloseRect.Contains(x, y))
                {
                    _closePressed = true;
                    _scene.ClosePressed = true;
                    Win32.SetCapture(_hwnd);
                    Invalidate();
                    return IntPtr.Zero;
                }
                if (_mode == DialogMode.MediaSource)
                {
                    var mhit = HitMediaEntry(x, y);
                    if (mhit is { } me)
                    {
                        if (me.Kind == DisplayEntryKind.ListRow && me.Index >= 0 && _mediaHost != null)
                        {
                            _mediaHost.SelectedIndex = me.Index;
                            _mediaHost.HoverIndex = me.Index;
                            Invalidate();
                        }
                        else if (me.Kind == DisplayEntryKind.Button && me.CommandId is { Length: > 0 } cmd && _mediaHost != null)
                        {
                            _mediaHost.PressedAction = cmd;
                            _mediaHost.HoveredAction = cmd;
                            Win32.SetCapture(_hwnd);
                            Invalidate();
                        }
                    }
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
                if (_mode == DialogMode.WidgetManager) return IntPtr.Zero;
                if (_mode == DialogMode.MediaSource)
                {
                    if (_mediaHost != null && _mediaHost.PressedAction.Length > 0)
                    {
                        string pressedAction = _mediaHost.PressedAction;
                        _mediaHost.PressedAction = "";
                        Win32.ReleaseCapture();
                        var (mx, my) = ClientXY(lParam);
                        var mhit = HitMediaEntry(mx, my);
                        string hitAction = mhit is { Kind: DisplayEntryKind.Button } mb ? mb.CommandId ?? "" : "";
                        _mediaHost.HoveredAction = hitAction;
                        Invalidate();
                        if (hitAction == pressedAction)
                        {
                            if (pressedAction.Equals("ok", StringComparison.OrdinalIgnoreCase)) CommitMediaSource();
                            else if (pressedAction.Equals("cancel", StringComparison.OrdinalIgnoreCase))
                                Win32.PostMessageW(_hwnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                        }
                    }
                    return IntPtr.Zero;
                }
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
                if (_mode == DialogMode.MediaSource)
                {
                    var (dx, dy) = ClientXY(lParam);
                    var mhit = HitMediaEntry(dx, dy);
                    if (mhit is { } me && me.Kind == DisplayEntryKind.ListRow && me.Index >= 0 && _mediaHost != null)
                    {
                        _mediaHost.SelectedIndex = me.Index;
                        CommitMediaSource();
                    }
                    return IntPtr.Zero;
                }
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
                int vk = (int)wParam.ToInt64();
                if (_mode == DialogMode.WidgetManager)
                {
                    OnManagerKeyDown(vk);
                    return IntPtr.Zero;
                }
                if (_mode == DialogMode.MediaSource)
                {
                    OnMediaKeyDown(vk);
                    return IntPtr.Zero;
                }
                OnEditKeyDown(vk);
                return IntPtr.Zero;
            }
            case Win32.WM_CHAR:
            case Win32.WM_IME_CHAR:
            {
                if (_mode == DialogMode.WidgetManager || _mode == DialogMode.MediaSource) break;
                int code = (int)wParam.ToInt64();
                if (code >= 32 && code != 127) InsertEditText(((char)code).ToString());
                return IntPtr.Zero;
            }
            case Win32.WM_SETFOCUS:
            {
                if (_mode == DialogMode.MediaSource) return IntPtr.Zero;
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
                if (_mode == DialogMode.MediaSource) return IntPtr.Zero;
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
                if (_mode == DialogMode.MediaSource)
                {
                    long wp = wParam.ToInt64();
                    int delta = (short)((wp >> 16) & 0xFFFF);
                    var pt = new Win32.POINT
                    {
                        X = (short)(lParam.ToInt64() & 0xFFFF),
                        Y = (short)((lParam.ToInt64() >> 16) & 0xFFFF),
                    };
                    Win32.ScreenToClient(_hwnd, ref pt);
                    OnMediaWheel(delta, pt.X, pt.Y);
                    return IntPtr.Zero;
                }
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
                if (_mediaHost != null && _mediaHost.PressedAction.Length > 0)
                {
                    _mediaHost.PressedAction = "";
                    Invalidate();
                }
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
            case Win32.WM_APP_MEDIA_REFRESH:
                if (_mode == DialogMode.MediaSource && _mediaHost != null)
                {
                    _mediaHost.Refresh();
                    Invalidate();
                }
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
                "declarative-host" => "声明式（宿主渲染）",
                _ => it.IsolationTier,
            };
            _managerScene.Footer = $"版本：{ver} · 隔离：{tier} · {it.Columns}×{it.Rows}";
        }
    }

    /// <summary>命中组件列表/实例列表的行与控件：返回组件行、实例行、控件类型与控件所属行。</summary>
    /// <summary>
    /// 命中统一走 DisplayList 的 Id 查表：矩形由 BuildManagerEntries 从 WidgetManagerLayoutCalc 生成，
    /// 本处不再重复任何 Contains/RowRect 几何判断，绘制与命中共享同一份条目表。
    /// </summary>
    private (int component, int instance, int control, int controlIndex) HitManagerControl(int x, int y)
    {
        SyncManagerScene(); // 保证滚动/选中/悬停等场景状态与条目表同步
        _renderer.BuildManagerEntries(_managerScene, _scale);
        int id = _renderer.Display.Hit(x, y);
        if (id < 0 || !_renderer.Display.TryGet(id, out var e))
            return (-1, -1, WidgetManagerScene.ControlNone, -1);
        int idx = e.Index;
        if (id >= DisplayIds.ManagerActionBase)
            return (-1, idx, WidgetManagerScene.ControlInstanceAction, idx);
        if (id >= DisplayIds.ManagerInstanceBase)
            return (-1, idx, WidgetManagerScene.ControlNone, -1);
        if (id >= DisplayIds.ManagerAddBase)
            return (idx, -1, WidgetManagerScene.ControlAdd, idx);
        if (id >= DisplayIds.ManagerSwitchBase)
            return (idx, -1, WidgetManagerScene.ControlSwitch, idx);
        return (idx, -1, WidgetManagerScene.ControlNone, -1);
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
        string path = PickFolderPath(_hwnd, "选择文件夹");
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

    private void ShowError(string message)
    {
        _scene.Error = message;
        Invalidate();
    }

    private void Submit()
    {
        if (_scene.Error.StartsWith("该托盘已不存在", StringComparison.Ordinal)) return;
        string raw = _editText ?? "";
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

    private long _lastMediaRefreshTick;

    /// <summary>MediaProbe 后台线程：会话集合变化时投递 UI 线程刷新（节流 400ms）。</summary>
    private void OnMediaSnapshotChanged()
    {
        if (_mode != DialogMode.MediaSource || _mediaHost == null || _hwnd == IntPtr.Zero) return;
        long now = Environment.TickCount64;
        if (now - _lastMediaRefreshTick < 400) return;
        _lastMediaRefreshTick = now;
        Win32.PostMessageW(_hwnd, Win32.WM_APP_MEDIA_REFRESH, IntPtr.Zero, IntPtr.Zero);
    }

    private void Cleanup()
    {
        if (_disposed) return;
        _disposed = true;
        ThemeService.Shared.Changed -= OnThemeChanged;
        if (_mode == DialogMode.MediaSource) MediaProbe.SnapshotChanged -= OnMediaSnapshotChanged;
        Instances.Remove(_hwnd);
        if (ReferenceEquals(Current, this)) Current = null;
        if (ReferenceEquals(_lastMediaWindow, this)) _lastMediaWindow = null;
        if (ReferenceEquals(_lastEditWindow, this)) _lastEditWindow = null;
        SyncCaretTimer(false);
        try { _renderer.Dispose(); } catch { }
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
