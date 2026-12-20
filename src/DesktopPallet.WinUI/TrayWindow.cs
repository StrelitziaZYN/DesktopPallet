using System.Collections.Concurrent;
using System.Runtime.InteropServices.WindowsRuntime;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Native;
using DesktopPallet.Host.Widgets;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;

namespace DesktopPallet.WinUI;

/// <summary>托盘窗口创建参数（对应 V2.0 的 WidgetArgs）。</summary>
internal sealed class TrayArgs
{
    public required string Id { get; init; }
    public string Kind { get; init; } = "folder";
    public IWidgetComponent? External { get; init; }
    public string FolderPath { get; init; } = "";
    public string Title { get; init; } = "";
    public int Columns { get; init; } = WidgetLimits.DefaultColumns;
    public int Rows { get; init; } = WidgetLimits.DefaultRows;
    public int X { get; init; } = 80;
    public int Y { get; init; } = 80;
    public required DesktopMetrics Metrics { get; init; }
    public uint Dpi { get; init; } = 96;
    public string ThemeMode { get; init; } = ThemeModes.System;
}

/// <summary>可控制受保护光标属性的根面板。</summary>
internal sealed partial class TrayRootPanel : Grid
{
    public InputCursor? Cursor
    {
        set => ProtectedCursor = value;
    }
}

/// <summary>
/// WinUI 3 桌面托盘窗口：
/// 无边框顶层窗口 + DesktopAcrylicBackdrop（Win10 自动纯色回退），不抢焦点、置底（显示桌面例外）；
/// 内容区为 ScrollViewer 网格（整格滚轮滚动 + 180ms ease-out），XAML 控件承载 Shell 图标/缩略图、
/// 标准 ToolTip、进度条、外延工具区（标题/关闭/设置或更改路径/左上槽位）。
/// </summary>
internal sealed partial class TrayWindow : Window, IDisposable
{
    private sealed class TrayItem
    {
        public string Text = "";
        public string SubText = "";
        public string IconKey = "";
        public string CommandId = "";
        public string Tooltip = "";
        public string Action = "";
        public double Value = -1;
        public bool HasTarget;
        public string TargetPath = "";
        public FolderEntry? Entry;
        public bool IsStat;
    }

    private enum PressKind { None, ItemTarget, ItemCommand, MoveTray, ResizeTray }

    private const double ScrollAnimationMs = 180.0;
    private const int TimerIntervalMs = 15;

    private readonly TrayArgs _args;
    private readonly string _id;
    private readonly string _folderPath;
    private readonly IWidgetComponent? _external;
    private readonly IntPtr _hwnd;
    private readonly DesktopMetrics _metrics;
    private uint _dpi;
    private double _dpiScale;
    private double _cs;   // ChromeScale（物理像素逻辑系数）
    private double _ui;   // 每逻辑单位对应的 XAML DIP（= cs / dpiScale）
    private bool _isLight;
    private string _themeMode;
    private bool _externalShell;
    private bool _externalFileOps;
    private bool _externalUsesScope;
    private DesktopAcrylicController? _acrylic;
    private SystemBackdropConfiguration? _backdropConfig;
    private bool _iconsOnly;

    // 实际几何（物理像素）与动画目标
    private int _curX, _curY, _curW, _curH;
    private int _animTargetX, _animTargetY, _animTargetW, _animTargetH;
    private int _cols, _rows;
    private DispatcherQueueTimer? _animTimer;
    private long _animStartTick;
    private int _animFromX, _animFromY, _animFromW, _animFromH;
    private Action? _animDone;
    private bool _animating;

    // XAML 元素
    private readonly TrayRootPanel _root;
    private readonly Border _panel;
    private readonly Grid _viewport;
    private readonly TranslateTransform _rowsTransform;
    private readonly Border _scrollThumb;
    private double _scrollOffsetDip;
    private bool _thumbDragging;
    private int _thumbDragStartY;
    private double _thumbDragStartOffset;
    private readonly StackPanel _rowsPanel;
    private readonly TextBlock _emptyText;
    private readonly Button _titleButton;
    private readonly TextBlock _titleText;
    private readonly TextBlock _statusText;
    private readonly Button _closeButton;
    private readonly Button _pathButton;
    private readonly Button _slotButton;
    private readonly FontFamily _glyphFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    private readonly List<TrayItem> _items = new();
    private readonly List<Grid> _cellRoots = new();
    private readonly List<Border> _cellHighlights = new();

    // 数据
    private List<FolderEntry> _entries = new();
    private List<FolderEntry> _scopeEntries = new();
    private Dictionary<string, FolderEntry>? _scopeByRef;
    private WidgetFrame? _externalFrame;
    private string _title = "";
    private string _status = "";
    private string _slotIcon = "";
    private string _slotCmd = "";
    private string _slotTooltip = "";
    private bool _slotVisible;
    private int _selectedIndex = -1;
    private int _hoverIndex = -1;
    private bool _dropHighlight;

    // 指针交互状态
    private PressKind _pressKind = PressKind.None;
    private int _pressIndex = -1;
    private Point _pressPoint;
    private int _pressScreenX, _pressScreenY;
    private bool _dragMoved;
    private int _dragFrom = -1;
    private int _dragTo = -1;
    private int _dropCellIndex = -1;
    private string _dragSourcePath = "";
    private TrayWindow? _dropTarget;
    private int _resizeEdges;
    private int _moveStartX, _moveStartY;
    private TrayRect _resizeStartRect;
    private int _resizeStartCols, _resizeStartRows;
    private int _lastClickIndex = -1;
    private long _lastClickTick;
    private IntPtr _capturedCellHwnd;

    // 主题画刷
    private SolidColorBrush _hoverBrush = null!;
    private SolidColorBrush _selectedBrush = null!;
    private SolidColorBrush _accentBrush = null!;
    private SolidColorBrush _borderBrush = null!;
    private SolidColorBrush _semiBrush = null!;

    // 图标
    private readonly IconLoader _iconLoader = new(3);
    private readonly ConcurrentQueue<IconLoader.Update> _iconUpdates = new();
    private readonly Dictionary<string, WriteableBitmap> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<Image>> _iconImages = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _requestedIcons = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failedIcons = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FolderEntry> _entriesByPath = new(StringComparer.OrdinalIgnoreCase);

    // 目录监听 / 定时刷新 / 滚动
    private FileSystemWatcher? _watcher;
    private DispatcherQueueTimer? _refreshDebounce;
    private DispatcherQueueTimer? _widgetTimer;
    private DispatcherQueueTimer? _scrollTimer;
    private bool _scrollAnimating;
    private double _scrollFrom;
    private double _scrollTarget;
    private long _scrollStartTick;
    private long _fileDropCount;
    private bool _disposed;
    private WndProcHook? _hook;

    // 显示桌面例外：平时 Z 序放在最底（HWND_BOTTOM=1）；当 Win+D 把 Progman 提到顶层并占据前台时，
    // 托盘临时插到 Progman 正上方，从而在“显示桌面”期间仍保留在桌面层；恢复后重新回到最底。
    private IntPtr _zOrderAfter = new IntPtr(1);
    private IntPtr _desktopHwnd;
    private NativeExt.WinEventProc? _fgHookProc;
    private IntPtr _fgHook;
    private DispatcherQueueTimer? _zRecheckTimer;
    private int _zRecheckAttempt;

    // 光标
    private static readonly InputCursor? CursorDefault = null;
    private static readonly InputCursor CursorWE = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
    private static readonly InputCursor CursorNS = InputSystemCursor.Create(InputSystemCursorShape.SizeNorthSouth);
    private static readonly InputCursor CursorNWSE = InputSystemCursor.Create(InputSystemCursorShape.SizeNorthwestSoutheast);
    private static readonly InputCursor CursorNESW = InputSystemCursor.Create(InputSystemCursorShape.SizeNortheastSouthwest);

    private static readonly List<TrayWindow> ActiveWindows = new();

    public string Id => _id;
    public string FolderPath => _folderPath;
    public IWidgetComponent? External => _external;
    public string WidgetKind => _args.Kind;
    public bool IsExternal => _external != null;
    public string ExternalWidgetId => _external?.Descriptor.Id ?? "";
    public DesktopMetrics Metrics => _metrics;
    public bool IsDisposed => _disposed;
    public int CurrentCols => _cols;
    public int CurrentRows => _rows;

    public bool MatchesFolder(string folderPath, int columns, int rows)
    {
        if (_external != null) return false;
        return string.Equals(_folderPath, folderPath, StringComparison.OrdinalIgnoreCase)
            && _cols == columns && _rows == rows;
    }

    public bool MatchesExternal(string kind, string widgetId, string folderPath, int columns, int rows)
    {
        if (_external == null) return false;
        return string.Equals(_args.Kind, kind, StringComparison.OrdinalIgnoreCase)
            && string.Equals(_external.Descriptor.Id, widgetId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(_folderPath, folderPath, StringComparison.OrdinalIgnoreCase)
            && _cols == columns && _rows == rows;
    }

    public event Action<string, int, int>? PositionCommitted;
    public event Action<string, int, int, int, int>? GeometryCommitted;
    public event Action<string>? CloseRequested;
    public event Action<string>? ChangePathRequested;

    public TrayWindow(TrayArgs args)
    {
        _args = args;
        _id = args.Id;
        _folderPath = args.FolderPath ?? "";
        _external = args.External;
        _metrics = args.Metrics;
        _dpi = args.Dpi > 0 ? args.Dpi : 96;
        _dpiScale = _dpi / 96.0;
        _cs = _metrics.ChromeScale(_dpiScale);
        _ui = Math.Max(0.5, _cs / _dpiScale);
        _themeMode = ThemeModes.Normalize(args.ThemeMode);
        _isLight = DesktopState.ResolveIsLight(_themeMode);
        _cols = Math.Max(1, args.Columns);
        _rows = Math.Max(1, args.Rows);
        _iconsOnly = MetricsResolver.ReadIconsOnly();
        if (_external != null)
        {
            var caps = _external.Descriptor.Capabilities;
            _externalShell = (caps & WidgetCapability.Shell) != 0;
            _externalFileOps = (caps & WidgetCapability.FileOps) != 0;
            _externalUsesScope = !string.IsNullOrWhiteSpace(_folderPath) && (caps & WidgetCapability.File) != 0;
        }

        _root = new TrayRootPanel
        {
            RequestedTheme = _isLight ? ElementTheme.Light : ElementTheme.Dark,
            // 透明背景仅用于命中测试：让空区拖动移动、四边缩放、滚轮等覆盖整个窗口；
            // 透明画刷不影响窗口背后的亚克力材质透出。
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        };
        AutomationProperties.SetAutomationId(_root, "tray-root-" + _id);

        _panel = new Border
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            IsHitTestVisible = false,
        };
        _root.Children.Add(_panel);

        // 自定义滚动视口：整格吸附滚动 + 180ms ease-out 动画 + 右侧滚动条由 Core 统一控制，
        // 避免 ScrollViewer 的直接操作在条目拖拽时抢占指针捕获。
        _viewport = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        _rowsTransform = new TranslateTransform();
        _rowsPanel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            RenderTransform = _rowsTransform,
        };
        _viewport.Children.Add(_rowsPanel);
        _scrollThumb = new Border
        {
            Width = 3.5,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            CornerRadius = new CornerRadius(2),
            Visibility = Visibility.Collapsed,
        };
        _scrollThumb.PointerPressed += OnScrollThumbPressed;
        _scrollThumb.PointerMoved += OnScrollThumbMoved;
        _scrollThumb.PointerReleased += OnScrollThumbReleased;
        _scrollThumb.PointerCanceled += OnScrollThumbReleased;
        _scrollThumb.PointerCaptureLost += OnScrollThumbCaptureLost;
        _viewport.Children.Add(_scrollThumb);
        _root.Children.Add(_viewport);

        _emptyText = new TextBlock
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };
        _root.Children.Add(_emptyText);

        // 外延工具区按钮
        _closeButton = MakeChromeButton("\uE711", "关闭", "tray-close", OnCloseClick);
        _root.Children.Add(_closeButton);

        _pathButton = MakeChromeButton("\uE713", _external != null ? "设置" : "更改路径…", _external != null ? "tray-settings" : "tray-change-path", OnPathClick);
        _root.Children.Add(_pathButton);

        _slotButton = MakeChromeButton("\uE72B", "返回", "tray-slot-topLeft", OnSlotClick);
        _slotButton.Visibility = Visibility.Collapsed;
        _root.Children.Add(_slotButton);

        _titleText = new TextBlock
        {
            FontSize = 12.5 * _ui,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            MaxLines = 1,
        };
        _statusText = new TextBlock
        {
            FontSize = 10 * _ui,
            Opacity = 0.7,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            MaxLines = 1,
            Visibility = Visibility.Collapsed,
        };
        _titleButton = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(8 * _ui, 2 * _ui, 8 * _ui, 2 * _ui),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Content = new StackPanel
            {
                Orientation = Orientation.Vertical,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children = { _titleText, _statusText },
            },
        };
        AutomationProperties.SetAutomationId(_titleButton, "tray-title");
        _titleButton.Click += OnTitleClick;
        _root.Children.Add(_titleButton);

        Title = "DesktopPallet Tray";
        SetupTrayBackdrop();
        Content = _root;

        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        ConfigureNativeWindow();
        ApplyThemeBrushes();

        // 根面板指针事件（空区移动/四边缩放/滚轮）
        _root.PointerPressed += OnRootPointerPressed;
        _root.PointerMoved += OnRootPointerMoved;
        _root.PointerReleased += OnRootPointerReleased;
        _root.PointerCanceled += OnRootPointerCanceled;
        _root.PointerCaptureLost += OnRootPointerCaptureLost;
        _root.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnRootPointerMovedHandledToo), true);
        _root.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnRootWheel), true);

        _hook = new WndProcHook(_hwnd, HookWndProc);
        Win32.DragAcceptFiles(_hwnd, true);

        // 前台窗口变化监听：识别显示桌面（Progman）状态
        try
        {
            _desktopHwnd = Win32.FindWindowW("Progman", null);
            _fgHookProc = OnForegroundWinEvent;
            _fgHook = NativeExt.SetWinEventHook(NativeExt.EVENT_SYSTEM_FOREGROUND, NativeExt.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero, _fgHookProc, 0, 0, NativeExt.WINEVENT_OUTOFCONTEXT | NativeExt.WINEVENT_SKIPOWNPROCESS);
        }
        catch { }

        // 初始落位（网格吸附 + 工作区/互斥约束）
        int initialX = args.X, initialY = args.Y;
        var placed = TrayLayoutGuard.ResolvePlacement(_metrics, _cols, _rows, initialX, initialY, _hwnd);
        _curX = _animTargetX = placed.X;
        _curY = _animTargetY = placed.Y;
        _curW = _animTargetW = WidgetGeometry.PanelWidth(_metrics, _cols);
        _curH = _animTargetH = WidgetGeometry.PanelHeight(_metrics, _rows);

        // 初始内容
        RefreshContent(initial: true);
        UpdateLayoutAndChrome();
        RebuildCells();
        ApplyWindowGeometry(_curX, _curY, _curW, _curH);

        ActiveWindows.Add(this);
        TrayRegistry.Register(GetTargetRectForRegistry);

        // 显示但不激活、置底
        try { AppWindow.Show(false); } catch { }
        Win32.SetWindowPos(_hwnd, Win32.HWND_BOTTOM, _curX, _curY, _curW, _curH, NativeExt.SWP_NOACTIVATE);
        ApplyDesktopZOrder(NativeExt.GetForegroundWindow(), 0);
        AppLog.Write($"tray-create {_id} kind={_args.Kind} folder={_folderPath} pos={_curX},{_curY} size={_curW}x{_curH} cols={_cols} rows={_rows}");

        if (_external != null) StartExternalTimer();
        else StartWatcher();
    }

    private TrayRect? GetTargetRectForRegistry(IntPtr excludeHwnd)
    {
        if (_disposed || _hwnd == excludeHwnd) return null;
        return new TrayRect(_animTargetX, _animTargetY, _animTargetW, _animTargetH);
    }

    // ---------------- 背景材质 ----------------

    /// <summary>
    /// 托盘背景：官方 DesktopAcrylicController 亚克力材质，并固定 InputActive 为 true——
    /// 托盘窗口按设计不抢焦点/永不处于激活态，而系统亚克力在非激活态会退化为纯色，导致材质不可见。
    /// 不支持亚克力的系统（如 Win10）回退到 DesktopAcrylicBackdrop 的标准纯色表现。
    /// </summary>
    private void SetupTrayBackdrop()
    {
        try
        {
            if (DesktopAcrylicController.IsSupported())
            {
                var config = new SystemBackdropConfiguration
                {
                    IsInputActive = true,
                    Theme = _isLight ? SystemBackdropTheme.Light : SystemBackdropTheme.Dark,
                };
                var controller = new DesktopAcrylicController();
                controller.AddSystemBackdropTarget(WinRT.CastExtensions.As<ICompositionSupportsSystemBackdrop>(this));
                controller.SetSystemBackdropConfiguration(config);
                _backdropConfig = config;
                _acrylic = controller;
                return;
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"tray-acrylic-fail {_id}: {ex.Message}");
            try { _acrylic?.Dispose(); } catch { }
            _acrylic = null;
            _backdropConfig = null;
        }
        SystemBackdrop = new DesktopAcrylicBackdrop();
    }

    // ---------------- 原生窗口样式 ----------------

    private void ConfigureNativeWindow()
    {
        try
        {
            var presenter = AppWindow.Presenter as OverlappedPresenter;
            if (presenter != null)
            {
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsResizable = false;
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
                presenter.IsAlwaysOnTop = false;
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("tray-presenter-fail: " + ex.Message);
        }

        long style = Win32.GetWindowLongPtr(_hwnd, NativeExt.GWL_STYLE).ToInt64();
        style &= ~(long)(NativeExt.WS_CAPTION | NativeExt.WS_THICKFRAME | NativeExt.WS_SYSMENU | NativeExt.WS_MINIMIZEBOX | NativeExt.WS_MAXIMIZEBOX);
        Win32.SetWindowLongPtr(_hwnd, NativeExt.GWL_STYLE, new IntPtr(style));
        long exStyle = Win32.GetWindowLongPtr(_hwnd, NativeExt.GWL_EXSTYLE).ToInt64();
        exStyle = (exStyle | NativeExt.WS_EX_TOOLWINDOW | NativeExt.WS_EX_NOACTIVATE) & ~(long)NativeExt.WS_EX_APPWINDOW;
        Win32.SetWindowLongPtr(_hwnd, NativeExt.GWL_EXSTYLE, new IntPtr(exStyle));

        ApplyDwmChrome();
    }

    private void ApplyDwmChrome()
    {
        try
        {
            int dark = _isLight ? 0 : 1;
            Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            int corner = 2; // DWMWCP_ROUND
            Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        }
        catch
        {
            // Win10 无圆角/深色标题栏属性，忽略
        }
    }

    private void ApplyWindowGeometry(int x, int y, int w, int h)
    {
        try
        {
            AppWindow.MoveAndResize(new RectInt32(x, y, w, h));
        }
        catch
        {
            Win32.SetWindowPos(_hwnd, Win32.HWND_BOTTOM, x, y, w, h, NativeExt.SWP_NOACTIVATE);
        }
    }

    // ---------------- WndProc 钩子 ----------------

    private unsafe (bool handled, IntPtr result) HookWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case NativeExt.WM_WINDOWPOSCHANGING:
            {
                if (lParam != IntPtr.Zero)
                {
                    var wp = (NativeExt.WINDOWPOS*)lParam;
                    if ((wp->flags & NativeExt.SWP_NOZORDER) == 0)
                    {
                        // 置底（位于普通窗口之下、桌面之上）；显示桌面期间为桌面 Progman 之上
                        wp->hwndInsertAfter = _zOrderAfter;
                    }
                }
                return (false, IntPtr.Zero);
            }
            case Win32.WM_DRAWITEM:
            case Win32.WM_MEASUREITEM:
            case Win32.WM_INITMENUPOPUP:
            case Win32.WM_MENUCHAR:
            {
                if (ShellContextMenu.ForwardMenuMessage(msg, wParam, lParam, out var menuResult))
                    return (true, menuResult);
                break;
            }
            case Win32.WM_DROPFILES:
                HandleDropFiles(wParam);
                return (true, IntPtr.Zero);
            case NativeExt.WM_SYSCOMMAND:
            {
                uint cmd = (uint)(wParam.ToInt64() & 0xFFF0);
                if (cmd == NativeExt.SC_MINIMIZE) return (true, IntPtr.Zero);
                break;
            }
            case Win32.WM_SIZE:
            {
                if (wParam.ToInt64() == 1) // SIZE_MINIMIZED：显示桌面/最小化请求例外
                {
                    _root.DispatcherQueue.TryEnqueue(RestoreFromMinimize);
                    return (true, IntPtr.Zero);
                }
                break;
            }
            case Win32.WM_SETTINGCHANGE:
            case Win32.WM_THEMECHANGED:
            {
                _root.DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_disposed && _themeMode == ThemeModes.System) ApplyThemeMode(ThemeModes.System);
                });
                return (false, IntPtr.Zero);
            }
            case Win32.WM_DPICHANGED:
            {
                _root.DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_disposed) HandleDpiChanged();
                });
                return (false, IntPtr.Zero);
            }
        }
        return (false, IntPtr.Zero);
    }

    private void RestoreFromMinimize()
    {
        if (_disposed) return;
        Win32.ShowWindow(_hwnd, (int)NativeExt.SW_SHOWNOACTIVATE);
        Win32.SetWindowPos(_hwnd, _zOrderAfter, _curX, _curY, _curW, _curH, NativeExt.SWP_NOACTIVATE);
        AppLog.Write($"tray-restore-minimize {_id}");
    }

    private void OnForegroundWinEvent(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (_disposed || idObject != 0) return;
        try
        {
            _root.DispatcherQueue.TryEnqueue(() =>
            {
                if (!_disposed) ApplyDesktopZOrder(hwnd, 0);
            });
        }
        catch { }
    }

    /// <summary>
    /// 前台窗口为桌面（Progman / 显示桌面 WorkerW）时：
    /// 若 Win+D 已把 Progman 提到本托盘上方（显示桌面状态），把托盘插到 Progman 正上方（即最上层非置顶窗口之上），
    /// 让托盘在“显示桌面”期间仍留在桌面上；否则（普通桌面点击）保持置底。前台切回普通窗口后重新置底。
    /// </summary>
    private void ApplyDesktopZOrder(IntPtr fg, int attempt)
    {
        if (_disposed) return;
        IntPtr after = new IntPtr(1);
        bool desktopRaised = false;
        try
        {
            if (_desktopHwnd == IntPtr.Zero || !Win32.IsWindow(_desktopHwnd))
                _desktopHwnd = Win32.FindWindowW("Progman", null);
            IntPtr root = fg != IntPtr.Zero ? NativeExt.GetAncestor(fg, NativeExt.GA_ROOT) : IntPtr.Zero;
            bool desktopFg = root != IntPtr.Zero && (root == _desktopHwnd || IsDesktopLayerClass(root));
            if (desktopFg && _desktopHwnd != IntPtr.Zero)
            {
                if (IsBelowWindow(_hwnd, _desktopHwnd))
                {
                    // 找到 Progman 正上方的窗口（跳过本项目其它托盘），插到它下面 = 紧贴 Progman 之上
                    IntPtr prev = NativeExt.GetWindow(_desktopHwnd, NativeExt.GW_HWNDPREV);
                    while (prev != IntPtr.Zero && IsOwnTrayWindow(prev))
                        prev = NativeExt.GetWindow(prev, NativeExt.GW_HWNDPREV);
                    after = prev;
                    desktopRaised = true;
                }
                else if (attempt < 4)
                {
                    // Win+D 的前台切换事件先于 Progman 置顶完成，稍后复查几次
                    ScheduleDesktopZOrderRecheck(attempt + 1);
                }
            }
        }
        catch { }
        if (desktopRaised) _zRecheckAttempt = 0;
        bool changed = after != _zOrderAfter;
        _zOrderAfter = after;
        try
        {
            Win32.SetWindowPos(_hwnd, after, 0, 0, 0, 0,
                NativeExt.SWP_NOMOVE | NativeExt.SWP_NOSIZE | NativeExt.SWP_NOACTIVATE);
            if (changed) AppLog.Write($"tray-zorder {_id}: after=0x{after.ToInt64():X}");
        }
        catch { }
    }

    private void ScheduleDesktopZOrderRecheck(int attempt)
    {
        if (_disposed) return;
        _zRecheckAttempt = attempt;
        if (_zRecheckTimer == null)
        {
            _zRecheckTimer = _root.DispatcherQueue.CreateTimer();
            _zRecheckTimer.Interval = TimeSpan.FromMilliseconds(90);
            _zRecheckTimer.IsRepeating = false;
            _zRecheckTimer.Tick += (_, _) =>
            {
                if (!_disposed) ApplyDesktopZOrder(NativeExt.GetForegroundWindow(), _zRecheckAttempt);
            };
        }
        _zRecheckTimer.Stop();
        _zRecheckTimer.Start();
    }

    /// <summary>Z 序中 test 窗口是否位于 reference 窗口之下（更靠后）。</summary>
    private static bool IsBelowWindow(IntPtr test, IntPtr reference)
    {
        IntPtr cur = NativeExt.GetWindow(reference, NativeExt.GW_HWNDNEXT);
        int guard = 0;
        while (cur != IntPtr.Zero && guard++ < 4096)
        {
            if (cur == test) return true;
            cur = NativeExt.GetWindow(cur, NativeExt.GW_HWNDNEXT);
        }
        return false;
    }

    private static bool IsOwnTrayWindow(IntPtr hwnd)
    {
        for (int i = 0; i < ActiveWindows.Count; i++)
        {
            if (ActiveWindows[i]._hwnd == hwnd) return true;
        }
        return false;
    }

    private static bool IsDesktopLayerClass(IntPtr hwnd)
    {
        try
        {
            var sb = new System.Text.StringBuilder(32);
            if (NativeExt.GetClassNameW(hwnd, sb, sb.Capacity) <= 0) return false;
            string cls = sb.ToString();
            return cls == "Progman" || cls == "WorkerW";
        }
        catch
        {
            return false;
        }
    }

    private void HandleDpiChanged()
    {
        try
        {
            uint dpi = Win32.GetDpiForWindow(_hwnd);
            if (dpi == 0) return;
            if (dpi == _dpi) return;
            _dpi = dpi;
            _dpiScale = _dpi / 96.0;
            _cs = _metrics.ChromeScale(_dpiScale);
            _ui = Math.Max(0.5, _cs / _dpiScale);
            int w = WidgetGeometry.PanelWidth(_metrics, _cols);
            int h = WidgetGeometry.PanelHeight(_metrics, _rows);
            _curW = _animTargetW = w;
            _curH = _animTargetH = h;
            ApplyWindowGeometry(_curX, _curY, _curW, _curH);
            UpdateLayoutAndChrome();
            ApplyThemeBrushes();
            RebuildCells();
            AppLog.Write($"tray-dpi {_id} dpi={dpi}");
        }
        catch (Exception ex)
        {
            AppLog.Write("tray-dpi-fail: " + ex.Message);
        }
    }

    // ---------------- 主题 ----------------

    public void SetThemeMode(string themeMode)
    {
        themeMode = ThemeModes.Normalize(themeMode);
        if (_themeMode == themeMode) return;
        _themeMode = themeMode;
        ApplyThemeMode(themeMode);
    }

    private void ApplyThemeMode(string themeMode)
    {
        bool light = DesktopState.ResolveIsLight(themeMode);
        if (light == _isLight) return;
        _isLight = light;
        _root.RequestedTheme = _isLight ? ElementTheme.Light : ElementTheme.Dark;
        if (_backdropConfig != null)
            _backdropConfig.Theme = _isLight ? SystemBackdropTheme.Light : SystemBackdropTheme.Dark;
        ApplyDwmChrome();
        ApplyThemeBrushes();
        UpdateLayoutAndChrome();
        RebuildCells();
    }

    private static Color C(byte r, byte g, byte b, byte a = 255) => Color.FromArgb(a, r, g, b);

    private void ApplyThemeBrushes()
    {
        _hoverBrush = new SolidColorBrush(_isLight ? C(0, 0, 0, 14) : C(255, 255, 255, 14));
        _selectedBrush = new SolidColorBrush(_isLight ? C(0, 0, 0, 24) : C(255, 255, 255, 26));
        _accentBrush = new SolidColorBrush(AccentColor());
        _borderBrush = new SolidColorBrush(_isLight ? C(0, 0, 0, 26) : C(255, 255, 255, 34));
        _semiBrush = new SolidColorBrush(_isLight ? C(0, 0, 0, 12) : C(255, 255, 255, 18));
        _scrollThumb.Background = new SolidColorBrush(_isLight ? C(0, 0, 0, 92) : C(255, 255, 255, 120));
        _panel.BorderBrush = _borderBrush;
        _panel.CornerRadius = new CornerRadius(Math.Min(10, 10 * _ui));
        _panel.BorderThickness = new Thickness(1);
        _emptyText.Foreground = new SolidColorBrush(_isLight ? C(0, 0, 0, 130) : C(255, 255, 255, 150));
    }

    private static Color AccentColor()
    {
        try
        {
            uint c = MetricsResolver.ReadAccentColor();
            byte r = (byte)(c & 0xFF), g = (byte)((c >> 8) & 0xFF), b = (byte)((c >> 16) & 0xFF);
            if (r + g + b < 30) return C(0, 120, 212);
            return C(r, g, b);
        }
        catch
        {
            return C(0, 120, 212);
        }
    }

    private SolidColorBrush TextBrush(double opacity = 1.0)
    {
        byte a = (byte)Math.Clamp(opacity * 255, 0, 255);
        return new SolidColorBrush(_isLight ? C(0x1A, 0x1A, 0x1A, a) : C(0xF2, 0xF2, 0xF2, a));
    }

    // ---------------- 内容刷新 ----------------

    private void RefreshContent(bool initial = false)
    {
        if (_disposed) return;
        if (_external != null) RefreshExternal(initial);
        else RefreshFolder();
    }

    private void RefreshFolder()
    {
        try
        {
            _entries = FolderReader.Read(_folderPath).ToList();
        }
        catch (Exception ex)
        {
            _entries = new List<FolderEntry>();
            AppLog.Write($"tray-read-folder-fail {_id}: {ex.Message}");
        }
        _items.Clear();
        _entriesByPath.Clear();
        foreach (var e in _entries)
        {
            _entriesByPath[e.FullPath] = e;
            _items.Add(new TrayItem
            {
                Text = e.Name,
                HasTarget = true,
                TargetPath = e.FullPath,
                Action = "open",
                Entry = e,
                Tooltip = e.Name,
                IsStat = false,
            });
        }
        _title = string.IsNullOrWhiteSpace(_args.Title) ? FolderNameOf(_folderPath) : _args.Title;
        _status = "";
        _slotVisible = false;
        _slotIcon = "";
        _slotCmd = "";
        _slotTooltip = "";
        _requestedIcons.Clear();
        _failedIcons.Clear();
        if (_selectedIndex >= _items.Count) _selectedIndex = -1;
    }

    private void RefreshExternal(bool initial = false)
    {
        if (_external == null) return;
        if (_externalUsesScope)
        {
            try { _scopeEntries = FolderReader.Read(_folderPath).ToList(); }
            catch { _scopeEntries = new List<FolderEntry>(); }
            _scopeByRef = new Dictionary<string, FolderEntry>(StringComparer.Ordinal);
            foreach (var e in _scopeEntries) _scopeByRef[e.Name] = e;
        }
        else
        {
            _scopeEntries = new List<FolderEntry>();
            _scopeByRef = null;
        }
        try
        {
            var frame = _external.GetFrame();
            if (frame != null) _externalFrame = frame;
        }
        catch (Exception ex)
        {
            AppLog.Write($"tray-frame-fail {_id}: {ex.Message}");
        }

        _items.Clear();
        _entriesByPath.Clear();
        if (_externalUsesScope)
        {
            foreach (var e in _scopeEntries) _entriesByPath[e.FullPath] = e;
        }

        var frameItems = _externalFrame?.Items ?? new List<WidgetFrameItem>();
        for (int i = 0; i < frameItems.Count; i++)
        {
            var fi = frameItems[i];
            FolderEntry? scopeEntry = null;
            if (_scopeByRef != null && !string.IsNullOrEmpty(fi.Target)
                && _scopeByRef.TryGetValue(fi.Target, out var matched))
            {
                scopeEntry = matched;
            }
            _items.Add(new TrayItem
            {
                Text = fi.Text ?? "",
                SubText = fi.SubText ?? "",
                IconKey = fi.Icon ?? "",
                CommandId = fi.CommandId ?? "",
                Tooltip = fi.Tooltip ?? "",
                Action = fi.Action ?? "",
                Value = fi.Value,
                HasTarget = scopeEntry != null,
                TargetPath = scopeEntry != null ? scopeEntry.FullPath : "",
                Entry = scopeEntry,
                IsStat = _external != null && scopeEntry == null,
            });
        }

        _title = !string.IsNullOrWhiteSpace(_externalFrame?.Title)
            ? _externalFrame!.Title
            : _external!.Descriptor.DisplayName;
        _status = _externalFrame?.Status ?? "";

        // 左上槽位：仅接受规范内槽位与图标别名
        _slotVisible = false;
        _slotIcon = "";
        _slotCmd = "";
        _slotTooltip = "";
        var slots = _externalFrame?.Slots;
        if (slots != null)
        {
            for (int i = 0; i < slots.Count; i++)
            {
                var slot = slots[i];
                if (slot == null) continue;
                if (WidgetLayoutSpec.IsDeclarableSlot(slot.Slot)
                    && string.Equals(slot.Slot, "topLeft", StringComparison.OrdinalIgnoreCase)
                    && WidgetLayoutSpec.IsAllowedIcon(slot.Icon))
                {
                    _slotVisible = true;
                    _slotIcon = slot.Icon;
                    _slotCmd = slot.CommandId ?? "";
                    _slotTooltip = slot.Tooltip ?? "";
                    break;
                }
            }
        }

        if (!initial)
        {
            // 保留悬停/选中位置（同索引），清空已不存在的图标失败缓存
            _failedIcons.Clear();
        }
    }

    private void InvokeWidgetCommand(string commandId)
    {
        if (_external == null || string.IsNullOrWhiteSpace(commandId)) return;
        if ((_external.Descriptor.Capabilities & WidgetCapability.Interact) == 0)
        {
            AppLog.Write($"tray-invoke-denied {_id}: interact not granted");
            return;
        }
        try
        {
            var result = _external.Invoke(new WidgetCommand { Id = commandId });
            AppLog.Write($"tray-invoke {_id}: {commandId} handled={result.Handled}");
        }
        catch (Exception ex)
        {
            AppLog.Write($"tray-invoke-fail {_id}: {commandId} {ex.Message}");
        }
        RefreshExternal();
        UpdateLayoutAndChrome();
        RebuildCells();
    }

    private void StartWatcher()
    {
        if (string.IsNullOrWhiteSpace(_folderPath) || !Directory.Exists(_folderPath)) return;
        try
        {
            _watcher = new FileSystemWatcher(_folderPath)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Attributes,
                InternalBufferSize = 16 * 1024,
            };
            _watcher.Created += OnFsEvent;
            _watcher.Deleted += OnFsEvent;
            _watcher.Changed += OnFsEvent;
            _watcher.Renamed += OnFsEvent;
            _watcher.Error += (_, _) => PostRefreshDebounced();
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            AppLog.Write($"tray-watcher-fail {_id}: {ex.Message}");
        }
    }

    private void OnFsEvent(object sender, FileSystemEventArgs e) => PostRefreshDebounced();

    private void PostRefreshDebounced()
    {
        if (_disposed) return;
        _root.DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed) return;
            if (_refreshDebounce == null)
            {
                _refreshDebounce = _root.DispatcherQueue.CreateTimer();
                _refreshDebounce.Interval = TimeSpan.FromMilliseconds(300);
                _refreshDebounce.IsRepeating = false;
                _refreshDebounce.Tick += (_, _) =>
                {
                    if (_disposed) return;
                    RefreshContent();
                    UpdateLayoutAndChrome();
                    RebuildCells();
                };
            }
            _refreshDebounce.Stop();
            _refreshDebounce.Start();
        });
    }

    private void StartExternalTimer()
    {
        if (_external == null || _disposed) return;
        int interval = _external.Descriptor.IntervalMs;
        if (interval <= 0) return;
        if ((_external.Descriptor.Capabilities & WidgetCapability.Timer) == 0)
        {
            AppLog.Write($"tray-timer-denied {_id}");
            return;
        }
        _widgetTimer = _root.DispatcherQueue.CreateTimer();
        _widgetTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(interval, 250, 3_600_000));
        _widgetTimer.IsRepeating = true;
        _widgetTimer.Tick += (_, _) =>
        {
            if (_disposed) return;
            RefreshExternal();
            UpdateLayoutAndChrome();
            RebuildCells();
        };
        _widgetTimer.Start();
    }

    // ---------------- 布局与 XAML 构建 ----------------

    private void UpdateLayoutAndChrome()
    {
        double cellWDip = _metrics.CellWidth / _dpiScale;
        double cellHDip = _metrics.CellHeight / _dpiScale;
        double extXDip = WidgetGeometry.ExtX(_metrics) / _dpiScale;
        double extYDip = WidgetGeometry.ExtY(_metrics) / _dpiScale;
        double gridWDip = _cols * cellWDip;
        double gridHDip = _rows * cellHDip;

        double edgeBandDip = Math.Max(4, 5 * _ui);
        _viewport.Margin = new Thickness(extXDip, extYDip, 0, 0);
        _viewport.Width = gridWDip + Math.Max(8, extXDip * 0.72 - Math.Min(edgeBandDip, 4));
        _viewport.Height = gridHDip;
        _viewport.Clip = new RectangleGeometry
        {
            Rect = new Rect(0, 0, _viewport.Width, _viewport.Height),
        };
        _scrollThumb.Width = Math.Max(3, 3.5 * _ui);
        _scrollThumb.CornerRadius = new CornerRadius(Math.Max(1.5, 2 * _ui));
        _rowsPanel.Width = gridWDip;
        ApplyScrollOffset(_scrollOffsetDip);
        _emptyText.Width = gridWDip;
        _emptyText.Margin = new Thickness(extXDip, extYDip + Math.Max(0, gridHDip / 2 - 14 * _ui), 0, 0);
        _emptyText.FontSize = 12 * _ui;
        string empty = _external != null
            ? (string.IsNullOrWhiteSpace(_externalFrame?.EmptyText) ? "组件暂无内容" : _externalFrame!.EmptyText)
            : "此文件夹为空";
        _emptyText.Text = empty;
        _emptyText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        double btnW = 32 * _ui, btnH = 26 * _ui;
        double padX = Math.Max(3, (extXDip - btnW) / 2);
        double padY = Math.Max(2, (extYDip - btnH) / 2);
        _closeButton.Width = btnW;
        _closeButton.Height = btnH;
        _closeButton.Margin = new Thickness(0, padY, padX, 0);
        _closeButton.HorizontalAlignment = HorizontalAlignment.Right;
        _closeButton.VerticalAlignment = VerticalAlignment.Top;
        _closeButton.FontSize = 11 * _ui;

        _pathButton.Width = btnW + 4 * _ui;
        _pathButton.Height = btnH;
        _pathButton.Margin = new Thickness(Math.Max(3, (extXDip - btnW) / 2), 0, 0, padY);
        _pathButton.HorizontalAlignment = HorizontalAlignment.Left;
        _pathButton.VerticalAlignment = VerticalAlignment.Bottom;
        _pathButton.FontSize = 12 * _ui;

        _slotButton.Width = btnW;
        _slotButton.Height = btnH;
        _slotButton.Margin = new Thickness(padX, padY, 0, 0);
        _slotButton.HorizontalAlignment = HorizontalAlignment.Left;
        _slotButton.VerticalAlignment = VerticalAlignment.Top;
        _slotButton.FontSize = 12 * _ui;
        _slotButton.Visibility = _external != null && _slotVisible ? Visibility.Visible : Visibility.Collapsed;
        if (_slotVisible)
        {
            if (_slotButton.Content is FontIcon fi) fi.Glyph = GlyphFor(_slotIcon);
            string tip = string.IsNullOrWhiteSpace(_slotTooltip) ? "返回" : _slotTooltip;
            ToolTipService.SetToolTip(_slotButton, tip);
            AutomationProperties.SetName(_slotButton, tip);
        }

        double titleMaxW = Math.Max(60, gridWDip - 2 * (btnW + 8 * _ui));
        _titleButton.MaxWidth = titleMaxW;
        _titleButton.Margin = new Thickness(0, 0, 0, Math.Max(1, padY * 0.4));
        _titleText.FontSize = 12.5 * _ui;
        _statusText.FontSize = 10 * _ui;
        _titleText.Text = _title;
        _statusText.Text = _status;
        _statusText.Visibility = string.IsNullOrWhiteSpace(_status) ? Visibility.Collapsed : Visibility.Visible;
        _titleText.MaxWidth = titleMaxW - 16 * _ui;
        _statusText.MaxWidth = titleMaxW - 16 * _ui;
        string titleTip = _external != null
            ? (string.IsNullOrWhiteSpace(_externalFrame?.TitleCommandId) ? _title : _title + " · 点击" )
            : "打开文件夹";
        ToolTipService.SetToolTip(_titleButton, titleTip);
        AutomationProperties.SetName(_titleButton, _title);

        _pathButton.Visibility = _external != null || !string.IsNullOrWhiteSpace(_folderPath)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private Button MakeChromeButton(string glyph, string tip, string automationId, RoutedEventHandler click)
    {
        var icon = new FontIcon { Glyph = glyph, FontFamily = _glyphFont };
        var b = new Button
        {
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4 * _ui),
            Content = icon,
        };
        AutomationProperties.SetAutomationId(b, automationId);
        AutomationProperties.SetName(b, tip);
        ToolTipService.SetToolTip(b, tip);
        b.Click += click;
        return b;
    }

    private static string FolderNameOf(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? path : name;
    }

    private static string GlyphFor(string key)
    {
        return (key ?? "").ToLowerInvariant() switch
        {
            "back" => "\uE72B",
            "chevron" => "\uE70D",
            "settings" or "gear" => "\uE713",
            "folder" => "\uE8B7",
            "perf" => "\uE9D9",
            "cpu" => "\uE950",
            "mem" => "\uE964",
            "gpu" => "\uE7F4",
            "disk" => "\uEDA2",
            "net" => "\uE774",
            "volume" => "\uE767",
            "battery" => "\uE83F",
            "time" => "\uE917",
            "service" => "\uE912",
            _ => "\uE8B7",
        };
    }

    // ---------------- 单元格构建 ----------------

    private void RebuildCells()
    {
        if (_disposed) return;
        _rowsPanel.Children.Clear();
        _cellRoots.Clear();
        _cellHighlights.Clear();
        _iconImages.Clear();
        _dropCellIndex = -1;
        int cols = Math.Max(1, _cols);
        double cellWDip = _metrics.CellWidth / _dpiScale;
        double cellHDip = _metrics.CellHeight / _dpiScale;

        StackPanel? rowPanel = null;
        for (int i = 0; i < _items.Count; i++)
        {
            int col = i % cols;
            if (col == 0)
            {
                rowPanel = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Width = cols * cellWDip,
                    Height = cellHDip,
                };
                _rowsPanel.Children.Add(rowPanel);
            }
            var cell = BuildCell(i, cellWDip, cellHDip);
            rowPanel!.Children.Add(cell);
        }
        ApplyScrollOffset(Math.Min(_scrollOffsetDip, MaxScrollDip()));
        UpdateEmptyVisibility();
    }

    private void UpdateEmptyVisibility()
    {
        _emptyText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private Grid BuildCell(int index, double cellWDip, double cellHDip)
    {
        var item = _items[index];
        var cell = new Grid
        {
            Width = cellWDip,
            Height = cellHDip,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Tag = index,
        };
        AutomationProperties.SetAutomationId(cell, "tray-item-" + index);
        AutomationProperties.SetName(cell, item.Text);

        var highlight = new Border
        {
            CornerRadius = new CornerRadius(6 * _ui),
            Margin = new Thickness(3 * _ui),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(1.5 * _ui),
            BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            IsHitTestVisible = false,
        };
        cell.Children.Add(highlight);

        if (item.HasTarget && item.Entry != null)
        {
            BuildFileTile(cell, item, cellWDip, cellHDip);
        }
        else
        {
            BuildStatTile(cell, item, cellWDip, cellHDip);
        }

        // 选中/悬停/拖放高亮
        if (index == _selectedIndex && _external != null && !item.HasTarget)
            highlight.Background = _selectedBrush;
        if (index == _dropCellIndex)
        {
            highlight.Background = _semiBrush;
            highlight.BorderBrush = _accentBrush;
        }
        else if (index == _selectedIndex && (item.HasTarget || item.IsStat))
        {
            highlight.Background = _selectedBrush;
        }
        else if (index == _hoverIndex)
        {
            highlight.Background = _hoverBrush;
        }

        if (!string.IsNullOrWhiteSpace(item.Tooltip))
        {
            ToolTipService.SetToolTip(cell, new ToolTip { Content = item.Tooltip });
        }

        cell.PointerPressed += OnCellPointerPressed;
        cell.PointerMoved += OnCellPointerMoved;
        cell.PointerReleased += OnCellPointerReleased;
        cell.PointerCanceled += OnCellPointerCanceled;
        cell.PointerCaptureLost += OnCellPointerCaptureLost;
        cell.PointerEntered += (_, _) => OnCellHover(index, true);
        cell.PointerExited += (_, _) => OnCellHover(index, false);
        cell.RightTapped += (_, e) => OnCellRightTapped(index, e);

        _cellRoots.Add(cell);
        _cellHighlights.Add(highlight);
        return cell;
    }

    private void BuildFileTile(Grid cell, TrayItem item, double cellWDip, double cellHDip)
    {
        double iconDip = _metrics.DisplayIconSize(_dpiScale) / _dpiScale;
        var stack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(4 * _ui, 2 * _ui, 4 * _ui, 2 * _ui),
        };
        var image = new Image
        {
            Width = iconDip,
            Height = iconDip,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        stack.Children.Add(image);
        var name = new TextBlock
        {
            Text = item.Text,
            FontSize = 11.5 * _ui,
            LineHeight = 13.5 * _ui,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 2,
            MaxWidth = Math.Max(20, cellWDip - 10 * _ui),
            Margin = new Thickness(0, 3 * _ui, 0, 0),
            Foreground = TextBrush(1.0),
        };
        stack.Children.Add(name);
        cell.Children.Add(stack);

        string path = item.TargetPath;
        if (path.Length == 0) return;
        if (_iconCache.TryGetValue(path, out var cached))
        {
            image.Source = cached;
            return;
        }
        if (!_iconImages.TryGetValue(path, out var list))
        {
            list = new List<Image>();
            _iconImages[path] = list;
        }
        list.Add(image);
        if (_entriesByPath.TryGetValue(path, out var entry)) RequestIcon(entry);
    }

    private void BuildStatTile(Grid cell, TrayItem item, double cellWDip, double cellHDip)
    {
        bool hasValue = item.Value >= 0;
        var stack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12 * _ui, 4 * _ui, 12 * _ui, 4 * _ui),
            Spacing = 2 * _ui,
        };
        var head = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6 * _ui,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var glyph = new FontIcon
        {
            Glyph = GlyphFor(item.IconKey),
            FontFamily = _glyphFont,
            FontSize = 13 * _ui,
            Foreground = _isLight ? new SolidColorBrush(C(0, 120, 212)) : new SolidColorBrush(C(0x8C, 0xC8, 0xFF)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        head.Children.Add(glyph);
        head.Children.Add(new TextBlock
        {
            Text = item.Text,
            FontSize = 12 * _ui,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            Foreground = TextBrush(0.9),
            VerticalAlignment = VerticalAlignment.Center,
        });
        stack.Children.Add(head);

        if (!string.IsNullOrWhiteSpace(item.SubText))
        {
            stack.Children.Add(new TextBlock
            {
                Text = item.SubText,
                FontSize = (hasValue ? 17 : 12.5) * _ui,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
                Foreground = TextBrush(1.0),
                Margin = new Thickness(0, 1 * _ui, 0, hasValue ? 2 * _ui : 0),
            });
        }

        if (hasValue)
        {
            double ratio = Math.Clamp(item.Value, 0, 1);
            var track = new Grid
            {
                Height = 3.5 * _ui,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(2 * _ui),
                Background = _semiBrush,
                Margin = new Thickness(0, 2 * _ui, 0, 0),
            };
            var bar = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                CornerRadius = new CornerRadius(2 * _ui),
                Background = _accentBrush,
            };
            // 用固定比例占位宽度避免布局循环：按列宽可用宽度折算
            bar.Width = Math.Max(0.0, ratio) * 1.0; // 实际宽度在 Measure 后调整由容器裁剪
            track.SizeChanged += (_, e) =>
            {
                bar.Width = Math.Max(0, (e.NewSize.Width) * ratio);
            };
            track.Children.Add(bar);
            stack.Children.Add(track);
        }

        cell.Children.Add(stack);
    }

    // ---------------- 图标加载 ----------------

    private void RequestVisibleIcons()
    {
        if (_items.Count == 0) return;
        int cols = Math.Max(1, _cols);
        double cellH = _metrics.CellHeight;
        double offset = _scrollOffsetDip * _dpiScale; // 物理像素
        double gridH = _rows * cellH;
        int totalRows = (_items.Count + cols - 1) / cols;
        int firstRow = Math.Max(0, (int)Math.Floor(offset / cellH));
        int lastRow = Math.Min(totalRows - 1, (int)Math.Floor(Math.Max(0, offset + gridH - 0.5) / cellH));
        for (int row = firstRow; row <= lastRow; row++)
        {
            for (int col = 0; col < cols; col++)
            {
                int index = row * cols + col;
                if (index >= _items.Count) break;
                var item = _items[index];
                if (item.HasTarget && item.Entry != null) RequestIcon(item.Entry);
            }
        }
    }

    private void RequestIcon(FolderEntry entry)
    {
        string path = entry.FullPath;
        if (_iconCache.ContainsKey(path)) return;
        if (_requestedIcons.Contains(path) || _failedIcons.Contains(path)) return;
        _requestedIcons.Add(path);
        bool thumbnail = !_iconsOnly && ShellBridge.IsThumbnailCandidate(path, entry.IsDirectory, entry.Attributes);
        var kind = thumbnail ? ShellImageKind.ThumbnailOnly : ShellImageKind.IconOnly;
        bool cacheOnly = ShellBridge.IsCloudPlaceholder(entry.Attributes);
        int size = Math.Max(1, _metrics.DisplayIconSize(_dpiScale));
        _iconLoader.Enqueue(path, size, kind, cacheOnly, OnIconLoaded);
    }

    private void OnIconLoaded(IconLoader.Update update)
    {
        _iconUpdates.Enqueue(update);
        _root.DispatcherQueue.TryEnqueue(DrainIconUpdates);
    }

    private void DrainIconUpdates()
    {
        if (_disposed) return;
        while (_iconUpdates.TryDequeue(out var update))
        {
            if (update.Bitmap != null)
            {
                WriteableBitmap bmp;
                try
                {
                    bmp = new WriteableBitmap(update.Bitmap.Width, update.Bitmap.Height);
                    using (var stream = bmp.PixelBuffer.AsStream())
                    {
                        stream.Write(update.Bitmap.Pixels, 0, update.Bitmap.Pixels.Length);
                    }
                    bmp.Invalidate();
                }
                catch (Exception ex)
                {
                    AppLog.Write($"tray-icon-convert-fail {_id}: {ex.Message}");
                    _failedIcons.Add(update.Path);
                    continue;
                }
                _iconCache[update.Path] = bmp;
                if (_iconImages.TryGetValue(update.Path, out var images))
                {
                    foreach (var img in images) img.Source = bmp;
                }
            }
            else if (update.Kind == ShellImageKind.ThumbnailOnly)
            {
                if (_entriesByPath.TryGetValue(update.Path, out var entry))
                {
                    _iconLoader.Enqueue(entry.FullPath, Math.Max(1, _metrics.DisplayIconSize(_dpiScale)),
                        ShellImageKind.IconOnly, false, OnIconLoaded);
                }
            }
            else
            {
                _failedIcons.Add(update.Path);
                AppLog.Write($"tray-icon-fail {_id}: {Path.GetFileName(update.Path)} hr=0x{update.HResult:X8}");
            }
        }
    }

    // ---------------- 滚动（整格吸附 + 180ms ease-out） ----------------

    private void OnRootWheel(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed) return;
        var point = e.GetCurrentPoint(_root);
        int delta = point.Properties.MouseWheelDelta;
        if (delta == 0) return;
        double cellH = _metrics.CellHeight / _dpiScale;
        int totalRows = (_items.Count + _cols - 1) / _cols;
        double maxScroll = Math.Max(0, (totalRows - _rows) * cellH);
        if (maxScroll <= 0.5) return;
        double basePos = _scrollAnimating ? _scrollTarget : _scrollOffsetDip;
        double target = basePos + (delta > 0 ? -cellH : cellH);
        target = Math.Clamp(Math.Round(target / cellH) * cellH, 0, Math.Round(maxScroll / cellH) * cellH);
        if (Math.Abs(target - basePos) < 0.5) return;
        ClearHover();
        StartScrollAnimation(target);
        e.Handled = true;
    }

    private double MaxScrollDip()
    {
        double cellH = _metrics.CellHeight / _dpiScale;
        if (cellH <= 0) return 0;
        int totalRows = (_items.Count + _cols - 1) / _cols;
        return Math.Max(0, (totalRows - _rows) * cellH);
    }

    private void ApplyScrollOffset(double dip)
    {
        double max = MaxScrollDip();
        dip = Math.Clamp(dip, 0, max);
        _scrollOffsetDip = dip;
        _rowsTransform.Y = -dip;
        UpdateScrollThumb();
        RequestVisibleIcons();
    }

    private void UpdateScrollThumb()
    {
        double cellH = _metrics.CellHeight / _dpiScale;
        double gridH = _rows * cellH;
        double totalH = ((_items.Count + _cols - 1) / _cols) * cellH;
        double max = Math.Max(0, totalH - gridH);
        if (max <= 0.5 || gridH <= 0 || _items.Count == 0)
        {
            _scrollThumb.Visibility = Visibility.Collapsed;
            return;
        }
        double viewH = gridH;
        double thumbH = Math.Max(24 * _ui, viewH * (viewH / totalH));
        if (thumbH > viewH) thumbH = viewH;
        double top = (viewH - thumbH) * (_scrollOffsetDip / max);
        _scrollThumb.Height = thumbH;
        _scrollThumb.Margin = new Thickness(0, top, Math.Max(1, 2 * _ui), 0);
        _scrollThumb.Visibility = Visibility.Visible;
    }

    private void OnScrollThumbPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed) return;
        var pt = e.GetCurrentPoint(_scrollThumb);
        if (!pt.Properties.IsLeftButtonPressed) return;
        StopScrollAnimation();
        Win32.GetCursorPos(out var cur);
        _thumbDragging = true;
        _thumbDragStartY = cur.Y;
        _thumbDragStartOffset = _scrollOffsetDip;
        _scrollThumb.CapturePointer(e.Pointer);
        ClearHover();
        e.Handled = true;
    }

    private void OnScrollThumbMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed || !_thumbDragging) return;
        Win32.GetCursorPos(out var cur);
        int dyPx = cur.Y - _thumbDragStartY;
        double viewH = _rows * _metrics.CellHeight / _dpiScale;
        double totalH = ((_items.Count + _cols - 1) / _cols) * _metrics.CellHeight / _dpiScale;
        double max = Math.Max(0, totalH - viewH);
        double thumbH = Math.Max(24 * _ui, viewH * (viewH / totalH));
        if (thumbH > viewH) thumbH = viewH;
        double span = Math.Max(1, viewH - thumbH);
        double offset = _thumbDragStartOffset + (dyPx / _dpiScale) * (max / span);
        ApplyScrollOffset(offset);
        e.Handled = true;
    }

    private void OnScrollThumbReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_thumbDragging) return;
        _thumbDragging = false;
        _scrollThumb.ReleasePointerCapture(e.Pointer);
        // 松手吸附到最近整格
        double cellH = _metrics.CellHeight / _dpiScale;
        if (cellH > 0)
        {
            double max = MaxScrollDip();
            double snapped = Math.Clamp(Math.Round(_scrollOffsetDip / cellH) * cellH, 0, max);
            if (Math.Abs(snapped - _scrollOffsetDip) > 0.5) StartScrollAnimation(snapped);
            else ApplyScrollOffset(snapped);
        }
        e.Handled = true;
    }

    private void OnScrollThumbCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _thumbDragging = false;
    }

    private void StartScrollAnimation(double target)
    {
        if (_scrollTimer == null)
        {
            _scrollTimer = _root.DispatcherQueue.CreateTimer();
            _scrollTimer.Interval = TimeSpan.FromMilliseconds(TimerIntervalMs);
            _scrollTimer.IsRepeating = true;
            _scrollTimer.Tick += OnScrollTick;
        }
        _scrollFrom = _scrollOffsetDip;
        _scrollTarget = target;
        _scrollStartTick = Environment.TickCount64;
        _scrollAnimating = true;
        _scrollTimer.Start();
    }

    private void OnScrollTick(object? sender, object e)
    {
        if (_disposed) { _scrollTimer?.Stop(); return; }
        double t = Math.Clamp((Environment.TickCount64 - _scrollStartTick) / ScrollAnimationMs, 0, 1);
        double eased = 1 - Math.Pow(1 - t, 3);
        double pos = _scrollFrom + (_scrollTarget - _scrollFrom) * eased;
        if (t >= 1.0)
        {
            _scrollTimer?.Stop();
            _scrollAnimating = false;
            ApplyScrollOffset(_scrollTarget);
        }
        else
        {
            ApplyScrollOffset(pos);
        }
    }

    private void StopScrollAnimation()
    {
        _scrollAnimating = false;
        _scrollTimer?.Stop();
    }

    private void ClearHover()
    {
        if (_hoverIndex >= 0)
        {
            SetCellVisual(_hoverIndex);
            _hoverIndex = -1;
        }
    }

    // ---------------- 单元格指针交互 ----------------

    private void OnCellHover(int index, bool entered)
    {
        if (_disposed || _pressKind != PressKind.None) return;
        if (entered)
        {
            if (_hoverIndex != index)
            {
                int old = _hoverIndex;
                _hoverIndex = index;
                if (old >= 0) SetCellVisual(old);
                SetCellVisual(index);
            }
        }
        else if (_hoverIndex == index)
        {
            _hoverIndex = -1;
            SetCellVisual(index);
        }
    }

    private void SetCellVisual(int index)
    {
        if (index < 0 || index >= _cellHighlights.Count) return;
        var hl = _cellHighlights[index];
        if (index == _dropCellIndex)
        {
            hl.Background = _semiBrush;
            hl.BorderBrush = _accentBrush;
        }
        else if (index == _selectedIndex)
        {
            hl.Background = _selectedBrush;
            hl.BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
        else if (index == _hoverIndex)
        {
            hl.Background = _hoverBrush;
            hl.BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
        else
        {
            hl.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            hl.BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
    }

    private void RefreshCellVisuals()
    {
        for (int i = 0; i < _cellHighlights.Count; i++) SetCellVisual(i);
    }

    private void OnCellPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed) return;
        var cell = (Grid)sender;
        var pt = e.GetCurrentPoint(cell);
        if (!pt.Properties.IsLeftButtonPressed) return;
        int index = (int)cell.Tag;
        if (index < 0 || index >= _items.Count) return;
        if (_pressKind != PressKind.None) return;

        _pressKind = PressKind.ItemTarget;
        _pressIndex = index;
        _dragMoved = false;
        _dragFrom = -1;
        _dragTo = -1;
        _pressPoint = pt.Position;
        Win32.GetCursorPos(out var cur);
        _pressScreenX = cur.X;
        _pressScreenY = cur.Y;
        var item = _items[index];
        if (_external != null && !item.HasTarget)
        {
            _pressKind = PressKind.ItemCommand;
            _dragSourcePath = "";
        }
        else
        {
            _dragSourcePath = item.HasTarget && (_external == null || _externalFileOps) ? item.TargetPath : "";
            if (item.HasTarget)
            {
                _selectedIndex = index;
                RefreshCellVisuals();
            }
        }
        // 捕获到根面板：单元自身捕获在指针移出单元/子元素重排时会被系统提前释放，根面板捕获稳定可靠
        _root.CapturePointer(e.Pointer);
        _capturedCellHwnd = _hwnd;
        e.Handled = true;
    }

    private void OnCellPointerMoved(object sender, PointerRoutedEventArgs e) => HandleCellDragMove(e);

    private void HandleCellDragMove(PointerRoutedEventArgs e)
    {
        if (_disposed || (_pressKind != PressKind.ItemTarget && _pressKind != PressKind.ItemCommand)) return;
        Win32.GetCursorPos(out var cur);
        int dx = cur.X - _pressScreenX;
        int dy = cur.Y - _pressScreenY;
        int threshold = Math.Max(3, (int)Math.Round(4 * _dpiScale));

        if (!_dragMoved && (Math.Abs(dx) > threshold || Math.Abs(dy) > threshold))
        {
            _dragMoved = true;
            if (_pressKind == PressKind.ItemCommand)
            {
                _dragFrom = _pressIndex;
                _dragTo = _pressIndex;
                AppLog.Write($"tray-widget-reorder-start {_id}: {_dragFrom}");
            }
            else if (_pressKind == PressKind.ItemTarget && _dragSourcePath.Length > 0)
            {
                AppLog.Write($"tray-drag-item-start {_id}: {Path.GetFileName(_dragSourcePath)}");
            }
        }
        if (!_dragMoved) return;

        if (_pressKind == PressKind.ItemTarget)
        {
            if (_dragSourcePath.Length == 0) return;
            var target = ResolveDropTargetAtCursor();
            if (target == this) target = null;
            SetDropTarget(target);
        }
        else if (_pressKind == PressKind.ItemCommand)
        {
            // 拖动排序：用屏幕坐标命中目标条目（PointerRoutedEventArgs 在捕获/拖拽下坐标可能滞后）
            int to = HitItemIndexAtScreenPoint(cur.X, cur.Y);
            if (to != _dragTo)
            {
                int old = _dragTo;
                _dragTo = to;
                SetDropCell(to);
                if (old >= 0) RefreshCellVisuals();
            }
        }
    }

    private void OnCellPointerReleased(object sender, PointerRoutedEventArgs e) => HandleCellPointerRelease(e);

    private void HandleCellPointerRelease(PointerRoutedEventArgs e)
    {
        if (_disposed || (_pressKind != PressKind.ItemTarget && _pressKind != PressKind.ItemCommand)) return;
        var kind = _pressKind;
        int index = _pressIndex;
        bool moved = _dragMoved;
        // 先取状态再释放捕获：ReleasePointerCapture 会同步触发 PointerCaptureLost
        _pressKind = PressKind.None;
        _capturedCellHwnd = IntPtr.Zero;
        bool inside = false;
        if (index >= 0 && index < _cellRoots.Count)
        {
            var cell = _cellRoots[index];
            var pt = e.GetCurrentPoint(cell);
            inside = pt.Position.X >= 0 && pt.Position.Y >= 0 && pt.Position.X <= cell.ActualWidth && pt.Position.Y <= cell.ActualHeight;
        }
        _root.ReleasePointerCapture(e.Pointer);

        if (kind == PressKind.ItemTarget)
        {
            if (moved)
            {
                FinishItemDrag(_dragSourcePath);
            }
            else if (inside && index >= 0 && index < _items.Count)
            {
                var item = _items[index];
                long now = Environment.TickCount64;
                bool isDouble = _lastClickIndex == index && now - _lastClickTick <= NativeExt.GetDoubleClickTime();
                _lastClickIndex = index;
                _lastClickTick = now;
                if (isDouble && item.HasTarget)
                {
                    if (_external == null || (_externalShell && string.Equals(item.Action, "open", StringComparison.OrdinalIgnoreCase)))
                    {
                        AppLog.Write($"tray-open-item {_id}: {item.Text}");
                        ShellOpen(item.TargetPath);
                    }
                    else if (_external != null)
                    {
                        InvokeWidgetCommand(item.CommandId);
                    }
                    _lastClickIndex = -1;
                }
                else if (_external != null && item.HasTarget && !string.IsNullOrEmpty(item.CommandId))
                {
                    // 带 target 的条目单击：按命令回传（folder-tray 无 commandId，保持仅选中）
                    InvokeWidgetCommand(item.CommandId);
                }
            }
        }
        else if (kind == PressKind.ItemCommand)
        {
            if (moved)
            {
                int from = _dragFrom, to = _dragTo;
                if (from >= 0 && to >= 0 && from != to && from < _items.Count && to < _items.Count)
                {
                    AppLog.Write($"tray-widget-reorder-drop {_id}: {from}->{to}");
                    _dragFrom = -1;
                    _dragTo = -1;
                    SetDropCell(-1);
                    InvokeWidgetCommand($"reorder:{from}:{to}");
                }
                else
                {
                    ResetDragState();
                }
            }
            else if (inside && index >= 0 && index < _items.Count)
            {
                long now = Environment.TickCount64;
                bool isDouble = _lastClickIndex == index && now - _lastClickTick <= NativeExt.GetDoubleClickTime();
                _lastClickIndex = index;
                _lastClickTick = now;
                var item = _items[index];
                if (!string.IsNullOrEmpty(item.CommandId))
                {
                    InvokeWidgetCommand(item.CommandId);
                }
                _ = isDouble;
            }
        }
        ResetDragState();
        e.Handled = true;
    }

    private void OnCellPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_pressKind == PressKind.ItemTarget && _dragMoved)
        {
            FinishItemDrag(_dragSourcePath);
        }
        _pressKind = PressKind.None;
        ResetDragState();
    }

    private void OnCellPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_pressKind == PressKind.ItemTarget || _pressKind == PressKind.ItemCommand)
        {
            _pressKind = PressKind.None;
            _capturedCellHwnd = IntPtr.Zero;
            ResetDragState();
        }
    }

    private void ResetDragState()
    {
        SetDropTarget(null);
        SetDropCell(-1);
        _dragSourcePath = "";
        _dragFrom = -1;
        _dragTo = -1;
        _dragMoved = false;
        _pressIndex = -1;
    }

    private void SetDropCell(int index)
    {
        if (_dropCellIndex == index) return;
        int old = _dropCellIndex;
        _dropCellIndex = index;
        if (old >= 0) SetCellVisual(old);
        if (index >= 0) SetCellVisual(index);
    }

    private int HitItemIndexAtScreenPoint(int screenX, int screenY)
    {
        Win32.GetWindowRect(_hwnd, out var wr);
        double scrollPx = _scrollOffsetDip * _dpiScale;
        double x = screenX - wr.Left - WidgetGeometry.ExtX(_metrics);
        double y = screenY - wr.Top - WidgetGeometry.ExtY(_metrics) + scrollPx;
        double cellW = Math.Max(1, _metrics.CellWidth);
        double cellH = Math.Max(1, _metrics.CellHeight);
        if (x < 0 || x >= _cols * cellW || y < 0) return -1;
        int col = (int)Math.Floor(x / cellW);
        int row = (int)Math.Floor(y / cellH);
        int index = row * _cols + col;
        return index >= 0 && index < _items.Count ? index : -1;
    }

    // ---------------- 右键 Shell 菜单 ----------------

    private void OnCellRightTapped(int index, RightTappedRoutedEventArgs e)
    {
        if (_disposed) return;
        e.Handled = true;
        if (_external != null && !_externalShell)
        {
            AppLog.Write($"tray-context-menu-ignored {_id}: external widget without Shell");
            return;
        }
        Win32.GetCursorPos(out var pt);
        bool shown = false;
        string targetPath = "";
        bool hasFile = index >= 0 && index < _items.Count && _items[index].HasTarget;
        if (hasFile) targetPath = _items[index].TargetPath;
        try
        {
            if (_external != null)
            {
                if (hasFile)
                {
                    shown = ShellContextMenu.ShowForItem(_hwnd, targetPath, pt.X, pt.Y)
                        || (!string.IsNullOrWhiteSpace(_folderPath) && Directory.Exists(_folderPath)
                            && ShellContextMenu.ShowForFolderBackground(_hwnd, _folderPath, pt.X, pt.Y));
                }
                else if (!string.IsNullOrWhiteSpace(_folderPath) && Directory.Exists(_folderPath))
                {
                    shown = ShellContextMenu.ShowForFolderBackground(_hwnd, _folderPath, pt.X, pt.Y)
                        || ShellContextMenu.ShowForItem(_hwnd, _folderPath, pt.X, pt.Y);
                }
            }
            else
            {
                if (hasFile)
                {
                    shown = ShellContextMenu.ShowForItem(_hwnd, targetPath, pt.X, pt.Y)
                        || ShellContextMenu.ShowForFolderBackground(_hwnd, _folderPath, pt.X, pt.Y);
                }
                else
                {
                    shown = ShellContextMenu.ShowForFolderBackground(_hwnd, _folderPath, pt.X, pt.Y)
                        || ShellContextMenu.ShowForItem(_hwnd, _folderPath, pt.X, pt.Y);
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"tray-context-menu-fail {_id}: {ex.Message}");
        }
        if (!shown && _external != null && !hasFile) return;
        // 菜单关闭后刷新可见图标状态
        RequestVisibleIcons();
        SetDropTarget(null);
    }

    // ---------------- 拖放（内部移动 + 资源管理器拖入） ----------------

    private void SetDropTarget(TrayWindow? target)
    {
        if (ReferenceEquals(_dropTarget, target)) return;
        _dropTarget?.SetDropHighlight(false);
        _dropTarget = target;
        _dropTarget?.SetDropHighlight(true);
    }

    private void SetDropHighlight(bool on)
    {
        if (_disposed || _dropHighlight == on) return;
        _dropHighlight = on;
        _panel.BorderBrush = on ? _accentBrush : _borderBrush;
        _panel.BorderThickness = new Thickness(on ? 2 : 1);
    }

    private TrayWindow? ResolveDropTargetAtCursor()
    {
        Win32.GetCursorPos(out var pt);
        for (int i = 0; i < ActiveWindows.Count; i++)
        {
            var w = ActiveWindows[i];
            if (w._disposed || w == this) continue;
            if (string.IsNullOrWhiteSpace(w._folderPath) || !Directory.Exists(w._folderPath)) continue;
            if (w._external != null && !w._externalFileOps) continue;
            Win32.GetWindowRect(w._hwnd, out var r);
            if (pt.X >= r.Left && pt.X < r.Right && pt.Y >= r.Top && pt.Y < r.Bottom) return w;
        }
        return null;
    }

    private void FinishItemDrag(string source)
    {
        var target = ResolveDropTargetAtCursor();
        SetDropTarget(null);
        if (target == this) target = null;
        if (string.IsNullOrEmpty(source)) return;
        string destFolder = target != null ? target._folderPath : DesktopCatalog.DesktopDirectory;
        if (string.IsNullOrWhiteSpace(destFolder)) return;
        if (FileMover.MoveInto(source, destFolder, out var dest, out var err))
        {
            AppLog.Write($"tray-move-file {_id}: {Path.GetFileName(source)} -> {dest}");
            RefreshNow();
            target?.RefreshNow();
        }
        else if (err.Length > 0)
        {
            AppLog.Write($"tray-move-fail {_id}: {err}");
        }
    }

    private void HandleDropFiles(IntPtr hDrop)
    {
        // 外部组件仅当声明 FileOps 且配置了文件夹作用域时才接受拖入（移入作用域根目录）
        if (_external != null && !(_externalFileOps && !string.IsNullOrWhiteSpace(_folderPath)))
        {
            try { Win32.DragFinish(hDrop); } catch { }
            AppLog.Write($"tray-drop-ignored {_id}: external widget");
            return;
        }
        try
        {
            uint count = Win32.DragQueryFileW(hDrop, 0xFFFFFFFF, null, 0);
            int moved = 0;
            for (uint i = 0; i < count && i < 128; i++)
            {
                uint len = Win32.DragQueryFileW(hDrop, i, null, 0);
                if (len == 0 || len > 32767) continue;
                var sb = new System.Text.StringBuilder((int)len + 1);
                Win32.DragQueryFileW(hDrop, i, sb, (uint)sb.Capacity);
                string src = sb.ToString();
                if (FileMover.MoveInto(src, _folderPath, out var dest, out var err))
                {
                    moved++;
                    AppLog.Write($"tray-drop-move {_id}: {Path.GetFileName(src)} -> {dest}");
                }
                else if (err.Length > 0)
                {
                    AppLog.Write($"tray-drop-skip {_id}: {err}");
                }
            }
            Win32.DragFinish(hDrop);
            if (moved > 0)
            {
                _fileDropCount += moved;
                RefreshNow();
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"tray-drop-fail {_id}: {ex.Message}");
        }
    }

    // ---------------- 空区拖动移动 / 四边缩放 ----------------

    private int HitResizeEdges(double xDip, double yDip)
    {
        double wDip = _curW / _dpiScale;
        double hDip = _curH / _dpiScale;
        double band = Math.Max(4, 5 * _ui);
        int edges = 0;
        if (xDip <= band) edges |= 1;
        else if (xDip >= wDip - band) edges |= 4;
        if (yDip <= band) edges |= 2;
        else if (yDip >= hDip - band) edges |= 8;
        return edges;
    }

    private static InputCursor? CursorForEdges(int edges)
    {
        return edges switch
        {
            1 or 4 => CursorWE,
            2 or 8 => CursorNS,
            1 | 2 or 4 | 8 => CursorNWSE,
            1 | 8 or 4 | 2 => CursorNESW,
            _ => CursorDefault,
        };
    }

    private void OnRootPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed) return;
        var pt = e.GetCurrentPoint(_root);
        if (!pt.Properties.IsLeftButtonPressed) return;
        if (_pressKind != PressKind.None) return;
        Win32.GetCursorPos(out var cur);
        _pressScreenX = cur.X;
        _pressScreenY = cur.Y;
        _dragMoved = false;
        _pressPoint = pt.Position;
        int edges = HitResizeEdges(pt.Position.X, pt.Position.Y);
        if (edges != 0)
        {
            BeginResize(edges, e);
            e.Handled = true;
            return;
        }
        // 空区按下：清空选中，拖动移动托盘
        if (_selectedIndex >= 0)
        {
            _selectedIndex = -1;
            RefreshCellVisuals();
        }
        FinishWindowAnimation();
        _pressKind = PressKind.MoveTray;
        _curX = _animTargetX;
        _curY = _animTargetY;
        _curW = _animTargetW;
        _curH = _animTargetH;
        _moveStartX = _curX;
        _moveStartY = _curY;
        _root.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void BeginResize(int edges, PointerRoutedEventArgs e)
    {
        _pressKind = PressKind.ResizeTray;
        _resizeEdges = edges;
        _resizeStartCols = _cols;
        _resizeStartRows = _rows;
        _resizeStartRect = new TrayRect(_curX, _curY, _curW, _curH);
        _root.Cursor = CursorForEdges(edges);
        _root.CapturePointer(e.Pointer);
    }

    private void OnRootPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed || _pressKind == PressKind.None) return;
        if (_pressKind == PressKind.ItemTarget || _pressKind == PressKind.ItemCommand)
        {
            HandleCellDragMove(e);
            return;
        }
        Win32.GetCursorPos(out var cur);
        int dx = cur.X - _pressScreenX;
        int dy = cur.Y - _pressScreenY;
        int threshold = Math.Max(3, (int)Math.Round(4 * _dpiScale));

        if (_pressKind == PressKind.MoveTray)
        {
            if (!_dragMoved && (Math.Abs(dx) > threshold || Math.Abs(dy) > threshold))
            {
                _dragMoved = true;
            }
            if (_dragMoved)
            {
                int targetX = _moveStartX + dx;
                int targetY = _moveStartY + dy;
                var (mx, my) = TrayLayoutGuard.ClampMove(_metrics, targetX, targetY, _curW, _curH, _curX, _curY, _hwnd);
                if (mx != _curX || my != _curY || mx != _animTargetX || my != _animTargetY)
                {
                    _curX = _animTargetX = mx;
                    _curY = _animTargetY = my;
                    ApplyWindowGeometry(_curX, _curY, _curW, _curH);
                }
            }
        }
        else if (_pressKind == PressKind.ResizeTray)
        {
            if (!_dragMoved && (Math.Abs(dx) > 2 || Math.Abs(dy) > 2)) _dragMoved = true;
            if (!_dragMoved) return;
            TrayLayoutGuard.ResolveResize(_metrics, _resizeEdges, _resizeStartCols, _resizeStartRows,
                _resizeStartRect, dx, dy, _hwnd, out int cols, out int rows, out int x, out int y);
            if (cols != _cols || rows != _rows || x != _curX || y != _curY)
            {
                ApplyResize(cols, rows, x, y);
            }
        }
    }

    private void OnRootPointerMovedHandledToo(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed || _pressKind != PressKind.None) return;
        var pt = e.GetCurrentPoint(_root).Position;
        int edges = HitResizeEdges(pt.X, pt.Y);
        _root.Cursor = edges != 0 ? CursorForEdges(edges) : CursorDefault;
    }

    private void OnRootPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed || _pressKind == PressKind.None) return;
        if (_pressKind == PressKind.ItemTarget || _pressKind == PressKind.ItemCommand)
        {
            HandleCellPointerRelease(e);
            return;
        }
        // 先取状态再释放捕获：ReleasePointerCapture 会同步触发 PointerCaptureLost
        var kind = _pressKind;
        _pressKind = PressKind.None;
        _root.Cursor = CursorDefault;
        _root.ReleasePointerCapture(e.Pointer);
        if (kind == PressKind.MoveTray)
        {
            if (_dragMoved)
            {
                // 松手吸附到网格并平滑过渡，然后提交位置
                var placed = TrayLayoutGuard.ResolvePlacement(_metrics, _cols, _rows, _curX, _curY, _hwnd);
                int sx = placed.X, sy = placed.Y;
                int targetW = WidgetGeometry.PanelWidth(_metrics, _cols);
                int targetH = WidgetGeometry.PanelHeight(_metrics, _rows);
                _animTargetX = sx;
                _animTargetY = sy;
                _animTargetW = targetW;
                _animTargetH = targetH;
                StartWindowAnimation(_curX, _curY, _curW, _curH, sx, sy, targetW, targetH, () =>
                {
                    PositionCommitted?.Invoke(_id, sx, sy);
                });
                AppLog.Write($"tray-move-commit {_id}: {sx},{sy}");
            }
        }
        else if (kind == PressKind.ResizeTray)
        {
            if (_dragMoved)
            {
                _animTargetX = _curX;
                _animTargetY = _curY;
                _animTargetW = WidgetGeometry.PanelWidth(_metrics, _cols);
                _animTargetH = WidgetGeometry.PanelHeight(_metrics, _rows);
                GeometryCommitted?.Invoke(_id, _curX, _curY, _cols, _rows);
                AppLog.Write($"tray-resize-commit {_id}: pos={_curX},{_curY} {_cols}x{_rows}");
            }
        }
        e.Handled = true;
    }

    private void OnRootPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_pressKind != PressKind.None)
        {
            _pressKind = PressKind.None;
            _root.Cursor = CursorDefault;
        }
    }

    private void OnRootPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_pressKind == PressKind.MoveTray || _pressKind == PressKind.ResizeTray)
        {
            _pressKind = PressKind.None;
            _root.Cursor = CursorDefault;
        }
        else if (_pressKind == PressKind.ItemTarget || _pressKind == PressKind.ItemCommand)
        {
            _pressKind = PressKind.None;
            _capturedCellHwnd = IntPtr.Zero;
            ResetDragState();
        }
    }

    private void ApplyResize(int cols, int rows, int x, int y)
    {
        bool sizeChanged = cols != _cols || rows != _rows;
        _cols = cols;
        _rows = rows;
        _curX = _animTargetX = x;
        _curY = _animTargetY = y;
        _curW = _animTargetW = WidgetGeometry.PanelWidth(_metrics, _cols);
        _curH = _animTargetH = WidgetGeometry.PanelHeight(_metrics, _rows);
        ApplyWindowGeometry(_curX, _curY, _curW, _curH);
        UpdateLayoutAndChrome();
        if (sizeChanged)
        {
            RebuildCells();
        }
        else
        {
            // 仅位置变化：无需重建
        }
    }

    // ---------------- 窗口几何动画 ----------------

    private void StartWindowAnimation(int fromX, int fromY, int fromW, int fromH, int toX, int toY, int toW, int toH, Action? done)
    {
        _animTimer ??= CreateAnimTimer();
        _animFromX = fromX;
        _animFromY = fromY;
        _animFromW = fromW;
        _animFromH = fromH;
        _animDone = done;
        _animStartTick = Environment.TickCount64;
        _animating = true;
        _animTimer.Stop();
        _animTimer.Start();
    }

    private DispatcherQueueTimer CreateAnimTimer()
    {
        var t = _root.DispatcherQueue.CreateTimer();
        t.Interval = TimeSpan.FromMilliseconds(TimerIntervalMs);
        t.IsRepeating = true;
        t.Tick += (_, _) => OnWindowAnimTick();
        return t;
    }

    private void OnWindowAnimTick()
    {
        if (_disposed) { _animTimer?.Stop(); return; }
        double t = Math.Clamp((Environment.TickCount64 - _animStartTick) / 180.0, 0, 1);
        double eased = 1 - Math.Pow(1 - t, 3);
        int x = (int)Math.Round(_animFromX + (_animTargetX - _animFromX) * eased);
        int y = (int)Math.Round(_animFromY + (_animTargetY - _animFromY) * eased);
        int w = (int)Math.Round(_animFromW + (_animTargetW - _animFromW) * eased);
        int h = (int)Math.Round(_animFromH + (_animTargetH - _animFromH) * eased);
        _curX = x;
        _curY = y;
        _curW = w;
        _curH = h;
        ApplyWindowGeometry(x, y, w, h);
        if (t >= 1.0)
        {
            _animTimer?.Stop();
            _curX = _animTargetX;
            _curY = _animTargetY;
            _curW = _animTargetW;
            _curH = _animTargetH;
            ApplyWindowGeometry(_curX, _curY, _curW, _curH);
            _animating = false;
            var done = _animDone;
            _animDone = null;
            done?.Invoke();
        }
    }

    private void FinishWindowAnimation()
    {
        if (!_animating) return;
        _animTimer?.Stop();
        _curX = _animTargetX;
        _curY = _animTargetY;
        _curW = _animTargetW;
        _curH = _animTargetH;
        ApplyWindowGeometry(_curX, _curY, _curW, _curH);
        _animating = false;
        var done = _animDone;
        _animDone = null;
        done?.Invoke();
    }

    public void MoveTo(int x, int y)
    {
        if (_disposed) return;
        var placed = TrayLayoutGuard.ResolvePlacement(_metrics, _cols, _rows, x, y, _hwnd);
        int sx = placed.X, sy = placed.Y;
        if (_animating && _animTargetX == sx && _animTargetY == sy) return;
        if (!_animating && _animTargetX == sx && _animTargetY == sy) return;
        StartWindowAnimation(_curX, _curY, _curW, _curH, sx, sy, _animTargetW, _animTargetH, null);
        _animTargetX = sx;
        _animTargetY = sy;
    }

    public void RefreshNow()
    {
        if (_disposed) return;
        RefreshContent();
        UpdateLayoutAndChrome();
        RebuildCells();
    }

    // ---------------- 工具区按钮 ----------------

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        AppLog.Write($"tray-close-requested {_id}");
        CloseRequested?.Invoke(_id);
    }

    private void OnPathClick(object sender, RoutedEventArgs e)
    {
        if (_external != null)
        {
            AppLog.Write($"tray-settings-requested {_id}");
            InvokeWidgetCommand("settings");
            return;
        }
        AppLog.Write($"tray-change-path-requested {_id}");
        ChangePathRequested?.Invoke(_id);
    }

    private void OnTitleClick(object sender, RoutedEventArgs e)
    {
        if (_external != null)
        {
            string titleCmd = _externalFrame?.TitleCommandId ?? "";
            if (!string.IsNullOrWhiteSpace(titleCmd))
            {
                InvokeWidgetCommand(titleCmd);
            }
            else
            {
                AppLog.Write($"tray-title-no-command {_id}");
            }
            return;
        }
        ShellOpen(_folderPath);
    }

    private void OnSlotClick(object sender, RoutedEventArgs e)
    {
        if (_external == null || !_slotVisible) return;
        if (!string.IsNullOrEmpty(_slotCmd))
        {
            AppLog.Write($"tray-slot-command {_id}: topLeft -> {_slotCmd}");
            InvokeWidgetCommand(_slotCmd);
        }
    }

    private void ShellOpen(string path)
    {
        try
        {
            var ret = Win32.ShellExecuteW(IntPtr.Zero, "open", path, null, null, Win32.SW_SHOWNORMAL);
            if (ret.ToInt64() <= 32) AppLog.Write($"tray-shellexecute-fail {_id}: {path} ret={ret.ToInt64()}");
        }
        catch (Exception ex)
        {
            AppLog.Write($"tray-shellexecute-fail {_id}: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ActiveWindows.Remove(this);
        TrayRegistry.Unregister(GetTargetRectForRegistry);
        try { _widgetTimer?.Stop(); } catch { }
        try { _refreshDebounce?.Stop(); } catch { }
        try { _scrollTimer?.Stop(); } catch { }
        try { _animTimer?.Stop(); } catch { }
        try { _zRecheckTimer?.Stop(); } catch { }
        try
        {
            if (_watcher != null)
            {
                _watcher.EnableRaisingEvents = false;
                _watcher.Dispose();
                _watcher = null;
            }
        }
        catch { }
        try { _hook?.Dispose(); _hook = null; } catch { }
        try
        {
            if (_fgHook != IntPtr.Zero)
            {
                NativeExt.UnhookWinEvent(_fgHook);
                _fgHook = IntPtr.Zero;
            }
            _fgHookProc = null;
        }
        catch { }
        try { Win32.DragAcceptFiles(_hwnd, false); } catch { }
        try { Win32.ShowWindow(_hwnd, Win32.SW_HIDE); } catch { }
        try { Close(); } catch { }
        AppLog.Write($"tray-dispose {_id}");
    }
}
