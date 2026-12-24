using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Native;
using DesktopPallet.Host.Probe;
using DesktopPallet.Host.Rendering;
using DesktopPallet.Host.Services;

namespace DesktopPallet.Host.Widgets;

internal sealed class WidgetArgs
{
    public string Id { get; set; } = "";
    /// <summary>组件类型："folder" 或外部组件 descriptor.Kind。</summary>
    public string Kind { get; set; } = "folder";
    /// <summary>外部组件实例（非空时进入外部数据源模式，忽略 FolderPath）。</summary>
    public IWidgetComponent? External { get; set; }
    public string FolderPath { get; set; } = "";
    public string Title { get; set; } = "";
    public int Columns { get; set; } = WidgetLimits.DefaultColumns;
    public int Rows { get; set; } = WidgetLimits.DefaultRows;
    public int X { get; set; } = 80;
    public int Y { get; set; } = 80;
    /// <summary>主题偏好：system / dark / light。</summary>
    public string ThemeMode { get; set; } = ThemeModes.System;
    public DesktopMetrics Metrics { get; set; } = new(48, 112, 147, "default");
    public uint Dpi { get; set; } = 96;
    public string RequestedMode { get; set; } = "auto";
    public DesktopProbe.DesktopLayerSnapshot Snap { get; set; } = new();
    public bool EnableAcrylicProbe { get; set; } = true;
}

/// <summary>
/// 单个桌面托盘窗口：WorkerW 真桌面层嵌入（回退置底悬浮）、D2D 渲染、输入处理与文件夹监听。
/// 窗口 = 显示区（列×格宽 × 行×格高，严格对齐桌面图标网格）+ 四边各 2/5 格外延工具区；
/// 外延区按 8 区模型：宿主占 1 左上返回、3 右上关闭、4 右滚动条、6 下边标题、7 左下设置；
/// 2 上边 / 5 右下 / 8 左边为插件开放区，宿主不放置标准控件（透明度按钮已取消）。
/// 显示区内：选中/双击打开、拖到桌面或其他托盘=真实移动文件；四边与四角可拖动按整格调整大小；
/// 外延空白区可拖动移动托盘；支持从资源管理器拖入文件移入该文件夹。
/// </summary>
internal sealed class WidgetWindow : ShellWindow, IDisposable
{
    private const string ClassName = "DesktopPalletWidgetWindow";
    private const uint WM_APP_ICON = Win32.WM_APP + 1;
    private const uint WM_APP_REFRESH = Win32.WM_APP + 2;
    private const uint TIMER_REFRESH = 1;
    private const uint TIMER_AUTOEXIT = 2;
    private const uint TIMER_ANIMATION = 3;
    private const uint TIMER_WIDGET = 4;
    private const uint TIMER_SCROLL = 5;
    private const uint TIMER_HOVER = 6;
    private const uint TIMER_SPIN = 7;
    private const uint TIMER_SNAP_ANIM = 8;
    private const int AnimationIntervalMs = 15;
    private const int HoverAnimationIntervalMs = 15;
    private const int SpinIntervalMs = 33;
    private bool _spinTimerOn;
    private const double ScrollAnimationMs = 180.0;

    private const int EdgeLeft = 1;
    private const int EdgeTop = 2;
    private const int EdgeRight = 4;
    private const int EdgeBottom = 8;

    private enum PressMode
    {
        None = 0,
        ButtonPress,
        MoveTray,
        ResizeTray,
        DragItem,
        Scrollbar,
        WidgetItem,
        /// <summary>canvas 模式：在内容区热点上按下，松手未拖动时回传 CommandId。</summary>
        WidgetCanvas,
    }

    private static readonly Dictionary<IntPtr, WidgetWindow> Instances = new();
    private static Win32.WndProc? _wndProc;
    private static bool _classRegistered;
    private static readonly IntPtr CursorArrow = Win32.LoadCursorW(IntPtr.Zero, new IntPtr(Win32.IDC_ARROW));
    private static readonly IntPtr CursorSizeWE = Win32.LoadCursorW(IntPtr.Zero, new IntPtr(Win32.IDC_SIZEWE));
    private static readonly IntPtr CursorSizeNS = Win32.LoadCursorW(IntPtr.Zero, new IntPtr(Win32.IDC_SIZENS));
    private static readonly IntPtr CursorSizeNWSE = Win32.LoadCursorW(IntPtr.Zero, new IntPtr(Win32.IDC_SIZENWSE));
    private static readonly IntPtr CursorSizeNESW = Win32.LoadCursorW(IntPtr.Zero, new IntPtr(Win32.IDC_SIZENESW));
    private static readonly IntPtr CursorHand = Win32.LoadCursorW(IntPtr.Zero, new IntPtr(Win32.IDC_HAND));

    /// <summary>其它托盘的目标外框（供几何互斥/边界约束使用，排除当前窗口）。</summary>
    internal static List<TrayRect> GetOtherTargetRects(IntPtr excludeHwnd)
    {
        var list = new List<TrayRect>(Math.Max(0, Instances.Count - 1));
        foreach (var w in Instances.Values)
        {
            if (w._disposed || w._hwnd == excludeHwnd) continue;
            list.Add(new TrayRect(w._animTargetX, w._animTargetY, w._animTargetW, w._animTargetH));
        }
        return list;
    }

    private readonly IntPtr _hwnd;
    private readonly WidgetArgs _args;
    private readonly WidgetDiag _diag;
    private readonly Stopwatch _processWatch;
    private readonly IconLoader _iconLoader = new(3);
    private readonly ConcurrentQueue<IconLoader.Update> _iconUpdates = new();
    private readonly WidgetScene _scene = new();
    private readonly HashSet<string> _requested = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failed = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>封面已请求的位图边长（按单元格尺寸变化重新以更大尺寸加载）。</summary>
    private readonly Dictionary<string, int> _coverSizes = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _folderPath;
    private readonly IWidgetComponent? _external;
    private WidgetFrame? _externalFrame;
    /// <summary>外部组件帧签名（内容+布局+悬停/状态），帧未变化时跳过重绘与 DComp 提交（空闲降载）。</summary>
    private string _externalFrameSignature = "";
    private bool _renderDirty = true;

    // ---- 内容区自绘（ABI 2）：canvas 模式只画位图 + 热点命中，不构建条目 ----
    private readonly bool _canvasMode;
    private byte[]? _canvasPixels;
    private int _canvasPixelW;
    private int _canvasPixelH;
    private List<WidgetCanvasHotspot> _canvasHotspots = new();
    private long _canvasSequence;
    private string _pressedHotspotCmd = "";

    private WidgetRenderer? _renderer;
    private string _rendererError = "";
    private DesktopMetrics _metrics;
    private uint _dpi;
    private double _dpiScale;
    private double _uiScale = 1.0;
    private bool _iconsOnly;
    private bool _isLight = true;
    private string _themeMode = ThemeModes.System;
    private List<FolderEntry> _entries = new();
    /// <summary>外部组件作用域（folderPath）当前一层枚举快照，用于 target 校验与图标/元数据复用。</summary>
    private List<FolderEntry> _scopeEntries = new();
    private FileSystemWatcher? _watcher;
    private int _refreshPending;
    private long _debounceStartTick;
    private string _selectedPath = "";
    private double _firstFrameMs = -1;

    // 交互状态
    private PressMode _pressMode;
    private bool _dragMoved;
    private Win32.POINT _pressCursor;
    private Win32.RECT _pressStartRect;
    private int _pressedIndex = -1;
    private int _widgetDragToIndex = -1;
    private int _pressedButton = TrayButton.None;
    private int _resizeEdges;
    private int _resizeStartCols;
    private int _resizeStartRows;
    private string _dragSourcePath = "";
    private WidgetWindow? _dropTarget;
    private bool _hoverTimerOn;
    private ChromeLayout _chrome;

    // 过渡动画：当前窗口几何 -> 目标几何（按整格/吸附网格），60fps 定时平滑收敛
    private int _curX, _curY, _curW, _curH;
    private int _animTargetX, _animTargetY, _animTargetW, _animTargetH;
    private bool _animating;
    private bool _animResizing;
    private long _animLastTick;

    // 整格吸附动画：唯一允许改变窗口矩形的路径，按 VSync 节奏每帧一次原子提交。
    // 只让被拖的边逼近目标整格边，锚定边恒不变；快速拖动时只更新目标、不打断当前帧，
    // 因此同一合成周期内不会堆叠多次 SetWindowPos / Present（消除快拖残留的错位帧）。
    private bool _snapAnimating;
    private int _snapAnimEdges;
    private int _snapAnimTargetL, _snapAnimTargetT, _snapAnimTargetR, _snapAnimTargetB;
    private long _snapAnimLastTick;

    // 滚动动画：视觉偏移从 _scrollFrom 缓动到 _scrollTarget（目标恒为整格，结束后精确对齐网格）
    private bool _scrollAnimating;
    private float _scrollFrom;
    private float _scrollTarget;
    private long _scrollStartTick;

    private string _mode = "";
    private IntPtr _embedParent;
    private bool _disposed;

    public IntPtr Handle => _hwnd;
    public string Id => _args.Id;
    public DesktopMetrics Metrics => _metrics;
    public string FolderPath => _folderPath;
    public bool IsExternal => _external != null;
    /// <summary>外延组件实例（folder 托盘为 null）；供宿主在窗口回收后按引用计数 StopWorker。</summary>
    public IWidgetComponent? External => _external;
    public string WidgetKind => _args.Kind;
    public string ExternalWidgetId => _external?.Descriptor.Id ?? "";
    public bool RendererReady => _renderer != null;
    public string RendererError => _rendererError;

    // ---- 外部组件能力判定（ABI 3）----
    private bool ExternalShell => _external != null && (_external.Descriptor.Capabilities & WidgetCapability.Shell) != 0;
    private bool ExternalFileOps => _external != null && (_external.Descriptor.Capabilities & WidgetCapability.FileOps) != 0;
    /// <summary>外部组件是否以 folderPath 为文件作用域（File 能力且配置了文件夹路径）。</summary>
    private bool ExternalUsesScope => _external != null
        && (_external.Descriptor.Capabilities & WidgetCapability.File) != 0
        && !string.IsNullOrWhiteSpace(_folderPath);

    /// <summary>拖动结束后的屏幕坐标（供宿主写回配置）。</summary>
    public event Action<string, int, int>? PositionCommitted;

    /// <summary>四边缩放结束后的位置与整格列/行（供宿主写回配置）。</summary>
    public event Action<string, int, int, int, int>? GeometryCommitted;

    /// <summary>点击右上角 ×：请求关闭并移除该托盘。</summary>
    public event Action<string>? CloseRequested;

    /// <summary>点击左下角更改路径：请求打开“更改路径”对话框。</summary>
    public event Action<string>? ChangePathRequested;

    private WidgetWindow(IntPtr hwnd, WidgetArgs args, WidgetDiag diag, Stopwatch processWatch)
    {
        _hwnd = hwnd;
        _args = args;
        _diag = diag;
        _processWatch = processWatch;
        _folderPath = args.FolderPath;
        _external = args.External;
        _metrics = args.Metrics;
        _dpi = args.Dpi;
        _dpiScale = _dpi / 96.0;
        _uiScale = _metrics.ChromeScale(_dpiScale);
        _themeMode = ThemeModes.Normalize(args.ThemeMode);
        _canvasMode = _external != null && _external.SupportsCanvas;
    }

    public bool Matches(string folderPath, int columns, int rows)
    {
        return string.Equals(_folderPath, folderPath, StringComparison.OrdinalIgnoreCase)
            && _args.Columns == columns
            && _args.Rows == rows;
    }

    /// <summary>外部组件实例是否与配置一致（类型/组件 Id/作用域文件夹/列行）。</summary>
    public bool MatchesExternal(string kind, string widgetId, string folderPath, int columns, int rows)
    {
        return _external != null
            && string.Equals(_args.Kind, kind, StringComparison.OrdinalIgnoreCase)
            && string.Equals(_external.Descriptor.Id, widgetId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(_folderPath, folderPath ?? "", StringComparison.OrdinalIgnoreCase)
            && _args.Columns == columns
            && _args.Rows == rows;
    }

    public static WidgetWindow Create(WidgetArgs args, WidgetDiag diag, Stopwatch processWatch)
    {
        EnsureClass();
        // 始终吸附到桌面图标网格，并保证在桌面工作区内、不与已有托盘重叠
        var placed = TrayLayoutGuard.ResolvePlacement(
            args.Metrics, args.Columns, args.Rows, args.X, args.Y, IntPtr.Zero);
        args.Columns = placed.Columns;
        args.Rows = placed.Rows;
        args.X = placed.X;
        args.Y = placed.Y;
        var (sx, sy) = (placed.X, placed.Y);
        int w = WidgetGeometry.PanelWidth(args.Metrics, args.Columns);
        int h = WidgetGeometry.PanelHeight(args.Metrics, args.Rows);

        var hwnd = Win32.CreateWindowExW(
            Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_NOREDIRECTIONBITMAP,
            ClassName, args.Title, Win32.WS_POPUP | Win32.WS_CLIPSIBLINGS,
            sx, sy, w, h, IntPtr.Zero, IntPtr.Zero, Win32.GetModuleHandleW(null), IntPtr.Zero);
        if (hwnd == IntPtr.Zero)
        {
            throw new InvalidOperationException("CreateWindowExW failed, err=" + Marshal.GetLastWin32Error());
        }

        var win = new WidgetWindow(hwnd, args, diag, processWatch);
        Instances[hwnd] = win;
        win.Initialize(w, h);
        return win;
    }

    private static void EnsureClass()
    {
        if (_classRegistered) return;
        _wndProc = StaticWndProc;
        var wc = new Win32.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<Win32.WNDCLASSEXW>(),
            style = 0x0008, // CS_DBLCLKS
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = Win32.GetModuleHandleW(null),
            hCursor = Win32.LoadCursorW(IntPtr.Zero, new IntPtr(32512)), // IDC_ARROW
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

    private void Initialize(int initialWidth, int initialHeight)
    {
        _diag.WidgetId = _args.Id;
        _diag.WindowHwnd = Win32.HwndHex(_hwnd);
        _diag.RequestedMode = _args.RequestedMode;
        _diag.FolderPath = _folderPath;
        _diag.WorkerWPrepared = true;
        _diag.HierarchySummary = _args.Snap.Summary;
        _diag.MetricsSource = _metrics.Source;
        _diag.IconSizeLogical = _metrics.IconSize;
        _diag.CellWidth = _metrics.CellWidth;
        _diag.CellHeight = _metrics.CellHeight;
        _diag.SnapToGrid = _metrics.SnapToGrid;
        _diag.GridOriginX = _metrics.GridOriginX;
        _diag.GridOriginY = _metrics.GridOriginY;

        _curX = _args.X;
        _curY = _args.Y;
        _curW = WidgetGeometry.PanelWidth(_metrics, _args.Columns);
        _curH = WidgetGeometry.PanelHeight(_metrics, _args.Rows);
        _animTargetX = _curX;
        _animTargetY = _curY;
        _animTargetW = _curW;
        _animTargetH = _curH;

        // 先完成桌面层嵌入（SetParent -> Progman/WorkerW），再绑定 DirectComposition 渲染器：
        // 子窗口样式/父子关系在渲染目标绑定前一次性落定，避免绑定后改父带来的重定向面重建。
        // 嵌入失败（例如进程运行在低完整性级别时跨进程 SetParent 返回 ERROR_ACCESS_DENIED=5）
        // 时 Embed 自身回退为置底工具窗口（bottom-most），不阻断启动。
        var (mode, parent, parentClass, detail) = DesktopProbe.Embed(_hwnd, _args.Snap, _args.RequestedMode, _args.X, _args.Y, initialWidth, initialHeight);
        _mode = mode;
        _embedParent = parent;
        _diag.Mode = mode;
        _diag.EmbedDetail = detail;
        _diag.ParentHwnd = Win32.HwndHex(parent);
        _diag.ParentClass = parentClass;
        Log($"embed: mode={mode}; {detail}");
        Log($"grid: snap={_metrics.SnapToGrid}; origin={_metrics.GridOriginX},{_metrics.GridOriginY}; cell={_metrics.CellWidth}x{_metrics.CellHeight}; ext={WidgetGeometry.ExtX(_metrics)}x{WidgetGeometry.ExtY(_metrics)}; pos={_args.X},{_args.Y}");

        try
        {
            // 画布预留扩张空间：拖动缩放时无需每个网格步重建交换链
            int canvasW = CanvasWidthFor(_args.Columns);
            int canvasH = CanvasHeightFor(_args.Rows);
            _renderer = new WidgetRenderer(_hwnd, canvasW, canvasH);
            _diag.RendererInit = _renderer.InitInfo;
        }
        catch (Exception ex)
        {
            _rendererError = ex.GetType().Name + ": " + ex.Message;
            _diag.RendererError = _rendererError;
            _diag.Errors.Add("renderer-init: " + ex);
        }

        var winDpi = Win32.GetDpiForWindow(_hwnd);
        if (winDpi > 0) _dpi = winDpi;
        _dpiScale = _dpi / 96.0;
        _uiScale = _metrics.ChromeScale(_dpiScale);

        ApplyTheme();

        if (_external == null || (ExternalFileOps && !string.IsNullOrWhiteSpace(_folderPath)))
        {
            // 内置文件夹托盘，或声明 FileOps 的外部文件夹类组件：接受资源管理器拖入
            try { Win32.DragAcceptFiles(_hwnd, true); } catch { }
        }

        UpdateLayout();
        SetWindowGeometry(_curX, _curY, _curW, _curH);

        CaptureWindowSnapshot();
        // 已取消 DWM Mica/Acrylic 路线：材质由 WidgetRenderer 自绘 Liquid Glass，不再调用系统背景特效
        _diag.AcrylicAttempt = "none (self-drawn liquid glass)";
        _diag.AcrylicResult = "self-drawn";

        if (_external != null)
        {
            _external.SetGridSize(_args.Columns, _args.Rows);
            RefreshExternal();
            _renderDirty = true;
            StartExternalTimer();
            // File 能力 + 有效 folderPath：监听目录变化，防抖后自动触发一次 tick 拉新帧
            if (ExternalUsesScope) StartWatcher();
        }
        else
        {
            RefreshFolder();
            StartWatcher();
        }
        RenderNow("initial");
    }

    private void CaptureWindowSnapshot()
    {
        var parent = Win32.GetParent(_hwnd);
        Win32.GetWindowRect(_hwnd, out var rect);
        _diag.IsChild = (Win32.GetWindowLongPtr(_hwnd, Win32.GWL_STYLE).ToInt64() & Win32.WS_CHILD) != 0;
        _diag.Style = Win32.GetWindowLongPtr(_hwnd, Win32.GWL_STYLE).ToInt64();
        _diag.ExStyle = Win32.GetWindowLongPtr(_hwnd, Win32.GWL_EXSTYLE).ToInt64();
        _diag.IsVisible = Win32.IsWindowVisible(_hwnd);
        _diag.ParentHwnd = Win32.HwndHex(parent);
        _diag.ParentClass = parent != IntPtr.Zero ? Win32.GetClassName(parent) : "";
        _diag.X = rect.Left;
        _diag.Y = rect.Top;
        _diag.Width = rect.Width;
        _diag.Height = rect.Height;
        _diag.WindowRectAfter = $"{rect.Left},{rect.Top} {rect.Width}x{rect.Height}";
        _diag.Dpi = (int)_dpi;
        _diag.Scale = Math.Round(_dpiScale, 3);
    }

    private void ApplyTheme()
    {
        // 主题解析唯一来源：窗口按自身偏好向服务取快照，不直读注册表深浅色/强调色。
        var state = ThemeService.Shared.Resolve(_themeMode);
        _isLight = state.IsLight;
        _iconsOnly = MetricsResolver.ReadIconsOnly();
        _scene.IsLight = _isLight;
        _scene.AccentR = state.AccentR;
        _scene.AccentG = state.AccentG;
        _scene.AccentB = state.AccentB;
        _diag.Theme = _isLight ? "light" : "dark";
        Log($"theme:{(_isLight ? "light" : "dark")};mode={_themeMode};accent=#{_scene.AccentR:X2}{_scene.AccentG:X2}{_scene.AccentB:X2};iconsOnly={_iconsOnly}");
    }

    /// <summary>主题偏好热更新（深色 / 浅色 / 跟随系统），无需重建窗口。</summary>
    public void SetThemePreference(string mode)
    {
        mode = ThemeModes.Normalize(mode);
        if (_themeMode == mode) return;
        bool before = _isLight;
        _themeMode = mode;
        _args.ThemeMode = mode;
        ApplyTheme();
        if (before != _isLight)
        {
            Log($"theme-change: {mode} -> {(_isLight ? "light" : "dark")}");
            RenderNow("theme");
        }
    }

    private void UpdateLayout()
    {
        uint dpi = Win32.GetDpiForWindow(_hwnd);
        if (dpi > 0) _dpi = dpi;
        _dpiScale = _dpi / 96.0;
        _uiScale = _metrics.ChromeScale(_dpiScale);
        double scale = _uiScale;

        int cellW = _metrics.CellWidth;
        int cellH = _metrics.CellHeight;
        int cols = Math.Max(1, _args.Columns);
        int rows = Math.Max(1, _args.Rows);
        int extX = WidgetGeometry.ExtX(_metrics);
        int extY = WidgetGeometry.ExtY(_metrics);
        int gridW = cols * cellW;
        int gridH = rows * cellH;
        int targetW = gridW + extX * 2;
        int targetH = gridH + extY * 2;
        int iconPx = _metrics.DisplayIconSize(_dpiScale);

        if (_curW <= 0 || _curH <= 0)
        {
            _curW = targetW;
            _curH = targetH;
        }

        _scene.Scale = (float)scale;
        if (_external != null)
        {
            string frameTitle = _externalFrame?.Title ?? "";
            _scene.Title = string.IsNullOrWhiteSpace(frameTitle) ? _external.Descriptor.DisplayName : frameTitle;
            _scene.Status = _externalFrame?.Status ?? "";
            _scene.TitleIcon = _externalFrame?.Icon ?? "";
            // 槽位（8 区模型）：1 左上返回 topLeft 由宿主固定绘制区承载；2 上边 top / 5 右下 bottomRight / 8 左边 left
            // 为插件开放区，由 widget 在 frame.Slots 中声明图标别名与命令后宿主绘制并回传命令
            string slotIcon = "", slotCmd = "", slotTooltip = "";
            _scene.PluginSlots.Clear();
            _scene.TopButtons.Clear();
            var topButtons = _externalFrame?.TopButtons;
            if (topButtons != null)
            {
                for (int t = 0; t < topButtons.Count; t++)
                {
                    var b = topButtons[t];
                    if (b == null || !WidgetLayoutSpec.IsAllowedIcon(b.Icon)) continue;
                    _scene.TopButtons.Add(new WidgetSceneSlot
                    {
                        Icon = b.Icon,
                        CommandId = b.CommandId ?? "",
                        Tooltip = b.Tooltip ?? "",
                    });
                }
            }
            var slots = _externalFrame?.Slots;
            if (slots != null)
            {
                for (int i = 0; i < slots.Count; i++)
                {
                    var slot = slots[i];
                    if (slot == null || !WidgetLayoutSpec.IsDeclarableSlot(slot.Slot) || !WidgetLayoutSpec.IsAllowedIcon(slot.Icon)) continue;
                    string name = (slot.Slot ?? "").Trim().ToLowerInvariant();
                    if (name == "topleft")
                    {
                        if (slotIcon.Length > 0) continue;
                        slotIcon = slot.Icon;
                        slotCmd = slot.CommandId ?? "";
                        slotTooltip = slot.Tooltip ?? "";
                    }
                    else
                    {
                        int zone = WidgetLayoutSpec.ZoneForSlot(name);
                        if (zone <= 0 || _scene.PluginSlots.ContainsKey(zone)) continue;
                        _scene.PluginSlots[zone] = new WidgetSceneSlot
                        {
                            Icon = slot.Icon,
                            CommandId = slot.CommandId ?? "",
                            Tooltip = slot.Tooltip ?? "",
                        };
                    }
                }
            }
            _scene.TopLeftIcon = slotIcon;
            _scene.TopLeftCmd = slotCmd;
            _scene.TopLeftTooltip = slotTooltip;
            _scene.TopLeftVisible = slotIcon.Length > 0;
        }
        else
        {
            _scene.Title = string.IsNullOrWhiteSpace(_args.Title) ? Path.GetFileName(_folderPath) : _args.Title;
            _scene.Status = "";
            _scene.TitleIcon = "";
            _scene.TopLeftIcon = "";
            _scene.TopLeftCmd = "";
            _scene.TopLeftTooltip = "";
            _scene.TopLeftVisible = false;
            _scene.PluginSlots.Clear();
            _scene.TopButtons.Clear();
        }
        _scene.Metrics = _metrics;
        _scene.Columns = cols;
        _scene.Rows = rows;
        _scene.ExtX = extX;
        _scene.ExtY = extY;
        // 目标网格尺寸用于滚动范围；当前绘制区域使用动画中的实际窗口尺寸（裁剪/背景随之过渡）
        _scene.GridWidth = Math.Max(1, _curW - extX * 2);
        _scene.GridHeight = Math.Max(1, _curH - extY * 2);
        _scene.IconSize = Math.Max(1, iconPx);
        _scene.Width = Math.Max(1, _curW);
        _scene.Height = Math.Max(1, _curH);
        _scene.CanvasMode = _canvasMode;
        _scene.CanvasPixels = _canvasPixels;
        _scene.CanvasPixelWidth = _canvasPixelW;
        _scene.CanvasPixelHeight = _canvasPixelH;
        // 传入标题实测宽度：命中框与渲染器实际绘制的阴影框逐像素一致，
        // 否则标题按钮会覆盖整条底部空白区，导致点击非阴影区也打开文件夹。
        float hitTitleW = _renderer?.MeasureTitleWidth(_scene.Title, (float)scale) ?? 0f;
        _chrome = TrayChrome.Compute(_scene.Width, _scene.Height, (float)scale, extX, extY, _scene.GridHeight,
            hitTitleW, _scene.TopButtons.Count);

        // 内容 = 文件夹条目（不再有内置设置格）；外部组件模式由 WidgetFrame 适配为同构条目
        int prevHover = _scene.HoverIndex;
        List<WidgetSceneItem> items;
        if (_external != null && _canvasMode)
        {
            // 内容区自绘：不构建条目，直接贴组件位图
            items = new List<WidgetSceneItem>();
            _scene.IsEmpty = _canvasPixels == null;
            _scene.EmptyText = "正在加载组件…";
        }
        else if (_external != null)
        {
            var frameItems = _externalFrame?.Items ?? new List<WidgetFrameItem>();
            Dictionary<string, FolderEntry>? scopeMap = null;
            if (ExternalUsesScope)
            {
                scopeMap = new Dictionary<string, FolderEntry>(StringComparer.Ordinal);
                foreach (var e in _scopeEntries) scopeMap[e.Name] = e;
            }
            items = new List<WidgetSceneItem>(frameItems.Count);
            for (int i = 0; i < frameItems.Count; i++)
            {
                var fi = frameItems[i];
                FolderEntry? scopeEntry = null;
                if (scopeMap != null && !string.IsNullOrEmpty(fi.Target)
                    && scopeMap.TryGetValue(fi.Target, out var matched))
                {
                    scopeEntry = matched;
                }
                items.Add(new WidgetSceneItem
                {
                    Name = fi.Text ?? "",
                    // target 合法时映射为真实路径（图标/选中/Shell 菜单/拖放管线直接复用）；
                    // 声明封面的条目以封面缓存路径为图标键，交给统一图标管线加载
                    Path = scopeEntry != null ? scopeEntry.FullPath
                        : (!string.IsNullOrEmpty(fi.CoverPath) ? fi.CoverPath : "widget:" + i),
                    IsDirectory = scopeEntry?.IsDirectory ?? false,
                    Entry = scopeEntry,
                    HasTarget = scopeEntry != null,
                    Action = fi.Action ?? "",
                    SubText = fi.SubText ?? "",
                    IconKey = fi.Icon ?? "",
                    Value = fi.Value,
                    CommandId = fi.CommandId ?? "",
                    Tooltip = fi.Tooltip ?? "",
                    SpanCols = fi.SpanCols,
                    SpanRows = fi.SpanRows,
                    CellAnchor = string.IsNullOrWhiteSpace(fi.CellAnchor) ? WidgetLayoutSpec.DefaultCellAnchor : fi.CellAnchor,
                    CoverPath = fi.CoverPath ?? "",
                    // 未声明图标/封面、且无真实 target 的纯文本条目（如媒体控制信息区）：
                    // 不应出现灰色占位图标，也不应占用图标高度。
                    Iconless = scopeEntry == null && string.IsNullOrEmpty(fi.Icon) && string.IsNullOrEmpty(fi.CoverPath),
                    Vinyl = fi.Vinyl,
                    Spin = fi.Spin,
                    Marquee = fi.Marquee,
                    // 规范 v2.1：ui.primitives 现有 spanCols/spanRows/cellAnchor 映射为 1 格 1 元素
                    Elements = new List<WidgetGridElement> { WidgetGridElement.Full },
                });
            }
            _scene.IsEmpty = items.Count == 0;
            string empty = _externalFrame?.EmptyText ?? "";
            _scene.EmptyText = string.IsNullOrWhiteSpace(empty) ? "组件暂无内容" : empty;
        }
        else
        {
            items = new List<WidgetSceneItem>(_entries.Count);
            foreach (var e in _entries)
            {
                items.Add(new WidgetSceneItem { Name = e.Name, Path = e.FullPath, IsDirectory = e.IsDirectory, Entry = e });
            }
            _scene.IsEmpty = _entries.Count == 0;
            _scene.EmptyText = "此文件夹为空";
        }
        _scene.Items = items;
        // 功能区标准单元格网格：按每个元素声明的 spanCols/spanRows 行优先落位；1×1 时与旧铺格逐项一致
        _scene.Grid = WidgetGridLayout.Pack(cols, BuildItemSpans(items));
        _diag.EntryCount = items.Count;

        int total = items.Count;
        // 滚动范围按网格实际占用的整格行数（含跨行元素）计算，滚动偏移恒为整格高度
        int rowCount = total == 0 ? 0 : _scene.Grid.TotalRows;
        float contentH = rowCount * cellH;
        // 滚动范围按目标行数计算（而非动画中的临时高度），始终是整格高度，滚动偏移按整格吸附
        _scene.MaxScroll = Math.Max(0f, contentH - rows * cellH);
        if (_scrollAnimating)
        {
            // 滚动动画进行中：保留中间偏移，仅把起止点夹回新的滚动范围（目标本身仍为整格）
            _scrollTarget = SnapScroll(Math.Clamp(_scrollTarget, 0f, _scene.MaxScroll));
            _scrollFrom = Math.Clamp(_scrollFrom, 0f, _scene.MaxScroll);
            _scene.ScrollOffset = Math.Clamp(_scene.ScrollOffset, 0f, _scene.MaxScroll);
            if (Math.Abs(_scrollTarget - _scene.ScrollOffset) < 0.5f)
            {
                _scene.ScrollOffset = _scrollTarget;
                StopScrollAnimation();
            }
        }
        else
        {
            _scene.ScrollOffset = SnapScroll(_scene.ScrollOffset);
        }
        // 格尺寸始终按「当前场景网格宽 / 布局行列数」推导（与 ApplyAnimatedGeometry 同一口径），
        // 动画未开始时也不回退到桌面默认 112px——否则按新列数×旧格宽排布会溢出旧窗口右侧导致闪烁。
        // 静止态下 GridWidth == cols*CellWidth，故结果与桌面度量一致。
        _scene.AnimCellWidth = _scene.GridWidth / (float)Math.Max(1, cols);
        _scene.AnimCellHeight = _scene.GridHeight / (float)Math.Max(1, rows);
        // 周期刷新时保留悬停项（条目数/顺序未变时悬浮高亮与 tooltip 不应闪烁消失）
        _scene.HoverIndex = prevHover >= 0 && prevHover < items.Count ? prevHover : -1;
        if (_selectedPath.Length > 0)
        {
            _scene.SelectedIndex = _scene.Items.FindIndex(i => string.Equals(i.Path, _selectedPath, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            _scene.SelectedIndex = -1;
        }

        _diag.IconSizePx = iconPx;
        _diag.Width = targetW;
        _diag.Height = targetH;
        _diag.SnapToGrid = _metrics.SnapToGrid;
        _diag.GridOriginX = _metrics.GridOriginX;
        _diag.GridOriginY = _metrics.GridOriginY;
        SyncSpinTimer();
    }

    /// <summary>存在「播放中的黑胶封面」或存在跑马灯条目时启用低频重绘（33ms ≈ 30fps），否则停表。</summary>
    private void SyncSpinTimer()
    {
        bool active = false;
        foreach (var it in _scene.Items)
        {
            if ((it.Vinyl && it.Spin) || it.Marquee) { active = true; break; }
        }
        if (active && !_spinTimerOn)
        {
            Win32.SetTimer(_hwnd, (UIntPtr)TIMER_SPIN, SpinIntervalMs, IntPtr.Zero);
            _spinTimerOn = true;
        }
        else if (!active && _spinTimerOn)
        {
            Win32.KillTimer(_hwnd, (UIntPtr)TIMER_SPIN);
            _spinTimerOn = false;
        }
    }

    /// <param name="resizeGeometry">
    /// true 表示这是「缩放导致的矩形变化」：必须带 SWP_NOCOPYBITS，禁止系统把旧客户区位图
    /// 复制/平移到新矩形。默认 SetWindowPos 会做这次位图补偿，于是画布锚点随客户区原点
    /// 左移时，右/下对齐的关闭按钮等内容先被整体平移一格，等新画布到达再被拉回，
    /// 视觉上就是「边缘 / 关闭按钮位移又弹回」。
    /// </param>
    private void SetWindowGeometry(int screenX, int screenY, int width, int height, bool resizeGeometry = false)
    {
        uint flags = Win32.SWP_NOACTIVATE | (resizeGeometry ? Win32.SWP_NOCOPYBITS : 0);
        if (_mode == "workerw-desktop" && _embedParent != IntPtr.Zero)
        {
            var pt = new Win32.POINT(screenX, screenY);
            Win32.ScreenToClient(_embedParent, ref pt);
            // 桌面嵌入模式：把屏幕矩形换算到父窗口客户区坐标后一次提交。
            Win32.SetWindowPos(_hwnd, Win32.HWND_TOP, pt.X, pt.Y, width, height, flags);
        }
        else
        {
            Win32.SetWindowPos(_hwnd, IntPtr.Zero, screenX, screenY, width, height,
                Win32.SWP_NOZORDER | flags);
        }
        // 注意：此处不放任何诊断/日志 I/O。缩放路径必须在 Present 之后调用本方法，
        // 再 DwmFlush 等待窗口矩形与画布在同一次 DWM 合成中落地。
    }

    /// <summary>外部（配置热更新）要求移动到指定位置：受互斥/桌面边界约束，吸附网格并平滑过渡；无变化则不动。</summary>
    public void MoveTo(int x, int y)
    {
        var placed = TrayLayoutGuard.ResolvePlacement(_metrics, _args.Columns, _args.Rows, x, y, _hwnd);
        int sx = placed.X, sy = placed.Y;
        if (_animating)
        {
            if (_animTargetX == sx && _animTargetY == sy) return;
            // 过渡进行中（尤其是尺寸缩放动画）：只改位置目标，不打断/不覆盖尺寸目标
            _args.X = sx;
            _args.Y = sy;
            _animTargetX = sx;
            _animTargetY = sy;
            if (!_animResizing)
            {
                _animTargetW = _curW;
                _animTargetH = _curH;
            }
            Log($"move-retarget: {sx},{sy}");
            return;
        }
        if (_curX == sx && _curY == sy) return;
        _args.X = sx;
        _args.Y = sy;
        StartAnimation(sx, sy, _curW, _curH, resize: false);
        Log($"move-to: {sx},{sy}");
    }

    // 画布按档位预留：同一档位内拖动缩放只裁剪窗口、不重建交换链，把缩放松手时的重建次数降到最少
    private static int CanvasCapacityCols(int columns)
    {
        if (columns <= 5) return Math.Min(WidgetLimits.MaxColumns, 5);
        if (columns <= 8) return Math.Min(WidgetLimits.MaxColumns, 8);
        if (columns <= 11) return Math.Min(WidgetLimits.MaxColumns, 11);
        return WidgetLimits.MaxColumns;
    }

    private static int CanvasCapacityRows(int rows)
    {
        if (rows <= 6) return Math.Min(WidgetLimits.MaxRows, 6);
        if (rows <= 10) return Math.Min(WidgetLimits.MaxRows, 10);
        if (rows <= 14) return Math.Min(WidgetLimits.MaxRows, 14);
        return WidgetLimits.MaxRows;
    }

    private int CanvasWidthFor(int columns)
    {
        return WidgetGeometry.PanelWidth(_metrics, CanvasCapacityCols(columns));
    }

    private int CanvasHeightFor(int rows)
    {
        return WidgetGeometry.PanelHeight(_metrics, CanvasCapacityRows(rows));
    }

    private bool EnsureCanvasFor(int columns, int rows)
    {
        return _renderer != null && _renderer.EnsureCanvas(CanvasWidthFor(columns), CanvasHeightFor(rows));
    }

    private void StartAnimation(int tx, int ty, int tw, int th, bool resize)
    {
        tw = Math.Max(1, tw);
        th = Math.Max(1, th);
        _animTargetX = tx;
        _animTargetY = ty;
        _animTargetW = tw;
        _animTargetH = th;
        _animResizing = resize;
        if (_curX == tx && _curY == ty && _curW == tw && _curH == th)
        {
            StopAnimation();
            if (resize)
            {
                ApplyAnimatedGeometry();
                RenderNow("anim-idle");
            }
            return;
        }
        if (!_animating)
        {
            _animating = true;
            _animLastTick = Stopwatch.GetTimestamp();
            Win32.SetTimer(_hwnd, (UIntPtr)TIMER_ANIMATION, AnimationIntervalMs, IntPtr.Zero);
        }
    }

    private void StopAnimation()
    {
        if (!_animating) return;
        _animating = false;
        Win32.KillTimer(_hwnd, (UIntPtr)TIMER_ANIMATION);
    }

    private static int Approach(int cur, int target, double k)
    {
        if (cur == target) return cur;
        int next = (int)Math.Round(cur + (target - cur) * k, MidpointRounding.AwayFromZero);
        if (next == cur) next = cur + (target > cur ? 1 : -1);
        if ((target > cur && next > target) || (target < cur && next < target)) next = target;
        return next;
    }

    /// <summary>只按当前动画窗口尺寸刷新绘制区域/裁剪/装饰，不重建条目列表。</summary>
    private void ApplyAnimatedGeometry()
    {
        float scale = (float)_uiScale;
        int extX = WidgetGeometry.ExtX(_metrics);
        int extY = WidgetGeometry.ExtY(_metrics);
        _scene.Scale = scale;
        _scene.ExtX = extX;
        _scene.ExtY = extY;
        _scene.Width = Math.Max(1, _curW);
        _scene.Height = Math.Max(1, _curH);
        _scene.GridWidth = Math.Max(1, _curW - extX * 2);
        _scene.GridHeight = Math.Max(1, _curH - extY * 2);
        // 拖动缩放动画中的当前帧格尺寸：按窗口动画尺寸插值（布局行列数已切到目标值），
        // 让元素矩形随拖动平滑变形而非瞬间跳变。
        _scene.AnimCellWidth = _scene.GridWidth / (float)Math.Max(1, _scene.Columns);
        _scene.AnimCellHeight = _scene.GridHeight / (float)Math.Max(1, _scene.Rows);
        _scene.ScrollOffset = _scrollAnimating
            ? Math.Clamp(_scene.ScrollOffset, 0f, _scene.MaxScroll)
            : SnapScroll(_scene.ScrollOffset);
        float hitTitleW2 = _renderer?.MeasureTitleWidth(_scene.Title, scale) ?? 0f;
        _chrome = TrayChrome.Compute(_scene.Width, _scene.Height, scale, extX, extY, _scene.GridHeight, hitTitleW2);
        _diag.X = _curX;
        _diag.Y = _curY;
        _diag.Width = _curW;
        _diag.Height = _curH;
    }

    private void OnAnimationTick()
    {
        if (!_animating) return;
        long now = Stopwatch.GetTimestamp();
        double dt = (now - _animLastTick) * 1000.0 / Stopwatch.Frequency;
        _animLastTick = now;
        dt = Math.Clamp(dt, 1.0, 50.0);
        double k = 1.0 - Math.Exp(-dt / 42.0);
        int nx = Approach(_curX, _animTargetX, k);
        int ny = Approach(_curY, _animTargetY, k);
        int nw = Approach(_curW, _animTargetW, k);
        int nh = Approach(_curH, _animTargetH, k);
        int oldW = _curW, oldH = _curH;
        bool sizeChanged = nw != oldW || nh != oldH;
        bool moved = nx != _curX || ny != _curY || sizeChanged;
        _curX = nx; _curY = ny; _curW = nw; _curH = nh;
        if (moved)
        {
            bool growing = nw > oldW || nh > oldH;
            bool shrinking = nw < oldW || nh < oldH;
            if (sizeChanged)
            {
                ApplyAnimatedGeometry();
            }
            if (sizeChanged && growing && !shrinking)
            {
                // 放大：先把新尺寸的完整一帧呈交合成画布，再放大窗口揭示新区域，避免边缘出现一帧空白
                RenderNow("anim-grow");
                SetWindowGeometry(_curX, _curY, _curW, _curH);
            }
            else
            {
                // 缩小 / 纯平移：先调整窗口裁剪，再提交新一帧
                SetWindowGeometry(_curX, _curY, _curW, _curH);
                if (sizeChanged || _animResizing)
                {
                    RenderNow("anim");
                }
            }
        }
        bool done = _curX == _animTargetX && _curY == _animTargetY && _curW == _animTargetW && _curH == _animTargetH;
        if (done)
        {
            StopAnimation();
            if (_animResizing)
            {
                ApplyAnimatedGeometry();
                RenderNow("anim-end");
            }
            CaptureWindowSnapshot();
            Log($"anim-end: rect={_curX},{_curY} {_curW}x{_curH}");
        }
    }

    public void RefreshNow()
    {
        RefreshContent();
        RenderNow("manual-refresh");
    }

    /// <summary>
    /// 外部组件内容签名：涵盖全部绘制相关视觉状态（帧内容、标题/槽位、滚动、尺寸、主题与图标就绪状态）。
    /// 与上一次绘制一致且无动画/交互时，RenderNow 直接跳过 D2D 绘制与 DComp 提交（空闲窗口零渲染开销）。
    /// 悬停/指针/按下等交互状态不纳入签名：鼠标移动本身会直接触发 RenderNow，
    /// 而含悬停的 tooltip 锚定光标，若纳入签名会导致空闲 tick 与悬停状态互相覆盖重绘。
    /// </summary>
    private string BuildExternalSignature()
    {
        if (_external == null || _externalFrame == null) return "";
        var sb = new StringBuilder(256);
        var f = _externalFrame;
        sb.Append(_scene.Width).Append('x').Append(_scene.Height)
          .Append('|').Append(_scene.ExtX).Append('x').Append(_scene.ExtY)
          .Append('|').Append(_scene.GridWidth).Append('x').Append(_scene.GridHeight)
          .Append('|').Append(_scene.IconSize)
          .Append('|').Append(_isLight ? 'L' : 'D')
          .Append('|').Append(_scene.AccentR).Append('.').Append(_scene.AccentG).Append('.').Append(_scene.AccentB)
          .Append('|').Append(Math.Round(_scene.ScrollOffset)).Append('|').Append(_scene.MaxScroll > 0.5f ? _scene.MaxScroll.ToString("0") : "0")
          .Append('|').Append(_scene.IsEmpty ? 1 : 0).Append('|').Append(_scene.EmptyText)
          .Append('|').Append(_scene.Title).Append('|').Append(_scene.Status).Append('|').Append(_scene.TitleIcon)
          .Append('|').Append(_scene.TopLeftVisible ? 1 : 0).Append('|').Append(_scene.TopLeftIcon)
          .Append('|').Append(_scene.Items.Count);
        foreach (var kv in _scene.PluginSlots) sb.Append('|').Append(kv.Key).Append(':').Append(kv.Value.Icon);
        for (int t = 0; t < _scene.TopButtons.Count; t++) sb.Append('|').Append(_scene.TopButtons[t].Icon).Append(':').Append(_scene.TopButtons[t].CommandId);
        for (int i = 0; i < _scene.Items.Count && i < f.Items.Count; i++)
        {
            var it = _scene.Items[i];
            var fi = f.Items[i];
            sb.Append('|').Append(it.Name).Append('~').Append(it.SubText).Append('~').Append(it.IconKey)
              .Append('~').Append(it.Iconless ? 1 : 0).Append('~').Append(it.Vinyl ? 1 : 0).Append('~').Append(it.Spin ? 1 : 0)
              .Append('~').Append(it.Marquee ? 1 : 0)
              .Append('~').Append(it.SpanCols).Append('x').Append(it.SpanRows).Append('~').Append(it.CellAnchor)
              .Append('~').Append(fi.Value.ToString("0.###"));
            sb.Append('~').Append(_renderer != null && _renderer.HasBitmap(it.CoverPath.Length > 0 ? it.CoverPath : it.Path) ? 1 : 0);
        }
        return sb.ToString();
    }

    private void RenderNow(string reason)
    {
        if (_renderer == null || _disposed) return;
        try
        {
            // 滚动动画期间保留中间偏移（结束后精确停在整格目标）；静止时保证整格对齐
            _scene.ScrollOffset = _scrollAnimating
                ? Math.Clamp(_scene.ScrollOffset, 0f, _scene.MaxScroll)
                : SnapScroll(_scene.ScrollOffset);
            // 空闲降载：外部组件帧与全部交互/布局状态均未变化，且无动画/旋转时跳过本帧绘制与 DComp 提交。
            // 交互/主题/尺寸/滚动等会改变签名的状态无需依赖 _renderDirty；_renderDirty 仅用于强制补一帧。
            bool skip = false;
            string currentSig = _external != null && _externalFrame != null ? BuildExternalSignature() : "";
            if (_external != null && _externalFrame != null
                && !_renderDirty && !_animating && !_snapAnimating && !_scrollAnimating && !_spinTimerOn
                && _pressMode == PressMode.None
                && !(_renderer.HoverAnimating))
            {
                skip = currentSig.Length > 0 && currentSig == _externalFrameSignature;
            }
            if (skip) return;
            _renderDirty = false;
            _externalFrameSignature = currentSig;
            _renderer.Draw(_scene);
            SyncHoverTimer(_renderer.HoverAnimating);
            // 以本帧实际绘制所用的工具区布局（含标题实测宽度）作为命中检测唯一来源，
            // 保证「仅点击阴影遮罩区域才打开文件夹」不会因首帧测量时机或尺寸动画产生偏差。
            _chrome = _renderer.Chrome;
            _diag.RenderCount = _renderer.RenderCount;
            _diag.AvgRenderMs = _renderer.RenderCount > 0 ? Math.Round(_renderer.RenderMsTotal / _renderer.RenderCount, 2) : 0;
            if (_firstFrameMs < 0)
            {
                _firstFrameMs = _processWatch.Elapsed.TotalMilliseconds;
                _diag.FirstFrameMs = Math.Round(_firstFrameMs, 1);
                _diag.StartupMs = _diag.FirstFrameMs;
                Log($"first-frame:{reason}; ms={_diag.FirstFrameMs}");
            }
        }
        catch (Exception ex)
        {
            _diag.Errors.Add("render: " + ex.Message);
            SyncHoverTimer(false);
        }
    }

    /// <summary>按悬浮高光动画是否仍在进行，启停 15ms 重绘定时器。</summary>
    private void SyncHoverTimer(bool active)
    {
        if (active && !_hoverTimerOn)
        {
            Win32.SetTimer(_hwnd, (UIntPtr)TIMER_HOVER, HoverAnimationIntervalMs, IntPtr.Zero);
            _hoverTimerOn = true;
        }
        else if (!active && _hoverTimerOn)
        {
            Win32.KillTimer(_hwnd, (UIntPtr)TIMER_HOVER);
            _hoverTimerOn = false;
        }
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
            _diag.Errors.Add("read-folder: " + ex.Message);
        }

        _diag.EntryCount = _entries.Count;
        _requested.Clear();
        _failed.Clear();
        _coverSizes.Clear();
        _renderer?.ClearIcons();
        if (_selectedPath.Length > 0 && !_entries.Exists(e => string.Equals(e.FullPath, _selectedPath, StringComparison.OrdinalIgnoreCase)))
        {
            _selectedPath = "";
        }
        EnsureCanvasFor(_args.Columns, _args.Rows);
        UpdateLayout();
        RequestVisibleIcons();
    }

    /// <summary>外部组件内容刷新：从组件取一帧数据并重建场景（不触碰文件夹/图标语义）。</summary>
    private void RefreshExternal()
    {
        if (_external == null) return;
        if (_canvasMode)
        {
            RefreshExternalCanvas();
            EnsureCanvasFor(_args.Columns, _args.Rows);
            UpdateLayout();
            return;
        }
        try
        {
            if (ExternalUsesScope) _scopeEntries = FolderReader.Read(_folderPath).ToList();
        }
        catch (Exception ex)
        {
            _scopeEntries = new List<FolderEntry>();
            _diag.Errors.Add("read-scope: " + ex.Message);
        }
        try
        {
            var frame = _external.GetFrame();
            if (frame != null) _externalFrame = frame;
        }
        catch (Exception ex)
        {
            _diag.Errors.Add("widget-frame: " + ex.Message);
        }
        EnsureCanvasFor(_args.Columns, _args.Rows);
        UpdateLayout();
        RequestVisibleIcons();
        // 注意：这里不置 _renderDirty —— 每 tick 都强制重绘会抵消空闲降载；
        // 帧内容变化会体现在 BuildExternalSignature（标题/进度/封面等），由 RenderNow 自动判定是否需要重绘。
    }

    /// <summary>
    /// canvas 模式内容刷新：按当前列行与桌面网格度量下发像素尺寸，拉取预乘 BGRA 位图与热点。
    /// 组件回复 unchanged 时复用上一帧位图（不拷贝共享内存）。
    /// </summary>
    private void RefreshExternalCanvas()
    {
        if (_external == null) return;
        try
        {
            int w = Math.Max(1, _args.Columns * Math.Max(1, _metrics.CellWidth));
            int h = Math.Max(1, _args.Rows * Math.Max(1, _metrics.CellHeight));
            string theme = _isLight ? ThemeModes.Light : ThemeModes.Dark;
            long seq = ++_canvasSequence;
            var result = _external.RenderCanvas(w, h, _dpiScale, theme, seq);
            if (result == null)
            {
                _diag.Errors.Add("widget-canvas: no result");
                return;
            }
            if (!result.Reply.Ok)
            {
                _diag.Errors.Add("widget-canvas: " + result.Reply.Message);
                return;
            }
            _canvasHotspots = result.Reply.Hotspots ?? new List<WidgetCanvasHotspot>();
            if (result.Pixels != null && result.Pixels.Length >= w * h * 4)
            {
                _canvasPixels = result.Pixels;
                _canvasPixelW = w;
                _canvasPixelH = h;
            }
            else if (_canvasPixels != null && (_canvasPixelW != w || _canvasPixelH != h))
            {
                _diag.Errors.Add($"widget-canvas: unchanged with size change {_canvasPixelW}x{_canvasPixelH} -> {w}x{h}");
            }
        }
        catch (Exception ex)
        {
            _diag.Errors.Add("widget-canvas: " + ex.Message);
        }
    }

    /// <summary>外部组件定时刷新（由 descriptor.IntervalMs 与 Timer 能力位裁决）。</summary>
    private void StartExternalTimer()
    {
        if (_external == null) return;
        int interval = _external.Descriptor.IntervalMs;
        if (interval <= 0) return;
        if ((_external.Descriptor.Capabilities & WidgetCapability.Timer) == 0)
        {
            Log("widget-timer-denied: capability not granted");
            return;
        }
        Win32.SetTimer(_hwnd, (UIntPtr)TIMER_WIDGET, (uint)Math.Clamp(interval, 250, 3_600_000), IntPtr.Zero);
        Log($"widget-timer:{interval}ms");
    }

    private void RefreshContent()
    {
        if (_external != null) RefreshExternal();
        else RefreshFolder();
    }

    /// <summary>外部组件条目点击：把 CommandId 作为交互命令回传组件（能力门要求 Interact）。</summary>
    private void InvokeWidgetItem(int index)
    {
        if (_external == null || index < 0 || index >= _scene.Items.Count) return;
        InvokeWidgetCommand(_scene.Items[index].CommandId);
    }

    /// <summary>向外部组件回传交互命令（display-list 条目与 canvas 热点共用；能力门要求 Interact）。</summary>
    private void InvokeWidgetCommand(string commandId)
    {
        if (_external == null || string.IsNullOrWhiteSpace(commandId)) return;
        if ((_external.Descriptor.Capabilities & WidgetCapability.Interact) == 0)
        {
            Log("widget-invoke-denied: interact not granted");
            return;
        }
        try
        {
            var result = _external.Invoke(new WidgetCommand { Id = commandId });
            Log($"widget-invoke: {commandId} handled={result.Handled}");
        }
        catch (Exception ex)
        {
            _diag.Errors.Add("widget-invoke: " + ex.Message);
        }
        RefreshExternal();
        RenderNow("widget-invoke");
    }

    /// <summary>
    /// canvas 内容区热点命中：窗口客户区坐标 → 画布坐标（原点为显示区左上角），列表靠后者优先。
    /// 按当前显示区矩形与画布像素尺寸换算，兼容缩放动画中的临时拉伸。
    /// </summary>
    private WidgetCanvasHotspot? HitCanvasHotspot(int x, int y)
    {
        if (!_canvasMode || _canvasPixelW <= 0 || _canvasPixelH <= 0) return null;
        int withinX = x - _scene.ExtX;
        int withinY = y - _scene.ExtY;
        if (withinX < 0 || withinY < 0 || withinX >= _scene.GridWidth || withinY >= _scene.GridHeight) return null;
        int cx = (int)Math.Floor(withinX * (_canvasPixelW / (double)Math.Max(1, _scene.GridWidth)));
        int cy = (int)Math.Floor(withinY * (_canvasPixelH / (double)Math.Max(1, _scene.GridHeight)));
        for (int i = _canvasHotspots.Count - 1; i >= 0; i--)
        {
            var h = _canvasHotspots[i];
            if (h.W <= 0 || h.H <= 0) continue;
            if (cx >= h.X && cx < h.X + h.W && cy >= h.Y && cy < h.Y + h.H) return h;
        }
        return null;
    }

    private static List<WidgetGridSpan> BuildItemSpans(List<WidgetSceneItem> items)
    {
        var spans = new List<WidgetGridSpan>(items.Count);
        for (int i = 0; i < items.Count; i++)
            spans.Add(new WidgetGridSpan(items[i].SpanCols, items[i].SpanRows));
        return spans;
    }

    private void RequestVisibleIcons()
    {
        int total = _scene.Items.Count;
        if (total == 0) return;
        float cellH = _metrics.CellHeight;
        float cellW = _metrics.CellWidth;
        float viewTop = _scene.ExtY;
        float viewBottom = _scene.ExtY + _scene.GridHeight;
        var grid = _scene.EnsureGrid();
        for (int i = 0; i < grid.Placements.Count; i++)
        {
            var p = grid.Placements[i];
            if (p.Index < 0 || p.Index >= total) continue;
            // 按元素所占单元格行范围判断是否进入视口（支持跨行元素）
            float top = _scene.ExtY + p.Row * cellH - _scene.ScrollOffset;
            float bottom = top + p.SpanRows * cellH;
            if (bottom <= viewTop + 0.5f || top >= viewBottom - 0.5f) continue;
            var sceneItem = _scene.Items[p.Index];
            if (sceneItem.Entry != null) RequestIcon(sceneItem.Entry);
            else if (!string.IsNullOrEmpty(sceneItem.CoverPath))
            {
                // 封面绘制尺寸随单元格变化，位图加载尺寸同源，避免放大后模糊。
                int coverPx = (int)Math.Max(_scene.IconSize,
                    Math.Min(p.SpanCols * cellW, p.SpanRows * cellH) * 0.9f);
                RequestCoverIcon(sceneItem.CoverPath, coverPx);
            }
        }
    }

    /// <summary>音视频封面：复用 Shell 缩略图管线，按缓存文件路径加载位图（内容 hash 去重）。
    /// size 由所占单元格矩形推导；格变大时以更大尺寸重新加载，保证放大后的封面清晰。</summary>
    private void RequestCoverIcon(string path, int size)
    {
        if (_failed.Contains(path)) return;
        if (_coverSizes.TryGetValue(path, out int loaded) && loaded >= size) return;
        _coverSizes[path] = size;
        _requested.Remove(path);
        _diag.IconsRequested++;
        _iconLoader.Enqueue(path, Math.Max(1, size), ShellImageKind.ThumbnailOnly, false, OnIconLoaded);
    }

    private void RequestIcon(FolderEntry entry)
    {
        var path = entry.FullPath;
        if (_requested.Contains(path) || _failed.Contains(path)) return;
        _requested.Add(path);
        bool thumbnail = !_iconsOnly && ShellBridge.IsThumbnailCandidate(path, entry.IsDirectory, entry.Attributes);
        var kind = thumbnail ? ShellImageKind.ThumbnailOnly : ShellImageKind.IconOnly;
        bool cacheOnly = ShellBridge.IsCloudPlaceholder(entry.Attributes);
        int size = Math.Max(1, _scene.IconSize);
        _diag.IconsRequested++;
        _iconLoader.Enqueue(path, size, kind, cacheOnly, OnIconLoaded);
    }

    private void OnIconLoaded(IconLoader.Update update)
    {
        _iconUpdates.Enqueue(update);
        Win32.PostMessageW(_hwnd, WM_APP_ICON, IntPtr.Zero, IntPtr.Zero);
    }

    private void DrainIconUpdates()
    {
        bool changed = false;
        while (_iconUpdates.TryDequeue(out var update))
        {
            if (update.Bitmap != null)
            {
                if (_renderer != null && _renderer.SetIcon(update.Path, update.Bitmap))
                {
                    _diag.IconsLoaded++;
                    changed = true;
                }
            }
            else if (update.Kind == ShellImageKind.ThumbnailOnly)
            {
                var entry = _entries.Find(e => string.Equals(e.FullPath, update.Path, StringComparison.OrdinalIgnoreCase));
                if (entry == null)
                {
                    foreach (var item in _scene.Items)
                    {
                        if (item.Entry != null && string.Equals(item.Entry.FullPath, update.Path, StringComparison.OrdinalIgnoreCase))
                        {
                            entry = item.Entry;
                            break;
                        }
                    }
                }
                if (entry != null)
                {
                    _diag.IconsRequested++;
                    _iconLoader.Enqueue(entry.FullPath, Math.Max(1, _scene.IconSize), ShellImageKind.IconOnly, false, OnIconLoaded);
                }
                else
                {
                    // 封面文件缩略图不可用：不再对该路径重试
                    _failed.Add(update.Path);
                }
            }
            else
            {
                _failed.Add(update.Path);
                _diag.IconsFailed++;
                if (_diag.Errors.Count < 40)
                {
                    _diag.Errors.Add($"icon-fail: {Path.GetFileName(update.Path)} kind={update.Kind} hr=0x{update.HResult:X8} size={_scene.IconSize} flags={update.Flags}");
                }
            }
        }
        if (changed)
        {
            _renderDirty = true;
            RenderNow("icons");
        }
    }

    private void StartWatcher()
    {
        if (!Directory.Exists(_folderPath)) return;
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
            _watcher.Renamed += OnFsRenamed;
            _watcher.Error += OnFsError;
            _watcher.EnableRaisingEvents = true;
            Log("watcher:started");
        }
        catch (Exception ex)
        {
            _diag.Errors.Add("watcher: " + ex.Message);
        }
    }

    private void StopWatcher()
    {
        if (_watcher == null) return;
        try
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
        }
        catch
        {
            // ignore
        }
        _watcher = null;
    }

    private void OnFsEvent(object sender, FileSystemEventArgs e) => PostRefresh($"fs:{e.ChangeType}");
    private void OnFsRenamed(object sender, RenamedEventArgs e) => PostRefresh("fs:Renamed");
    private void OnFsError(object sender, ErrorEventArgs e) => PostRefresh("fs:Error");

    private void PostRefresh(string why)
    {
        if (Interlocked.Exchange(ref _refreshPending, 1) == 0)
        {
            _debounceStartTick = Stopwatch.GetTimestamp();
            Log(why);
        }
        Win32.PostMessageW(_hwnd, WM_APP_REFRESH, IntPtr.Zero, IntPtr.Zero);
    }

    public void RequestRefresh()
    {
        PostRefresh("external:refresh");
    }

    private void OpenFolder() => ShellOpen(_folderPath);

    private void ShellOpen(string path)
    {
        try
        {
            // 关键：owner 传 IntPtr.Zero。托盘窗口是 WorkerW 子窗口，把它作为 owner 传给 ShellExecute
            // 时，exe 提权 / 文档关联等 Shell 目标可能被静默丢弃（表现为双击或右键「打开」无反应）。
            var ret = Win32.ShellExecuteW(IntPtr.Zero, "open", path, null, null, Win32.SW_SHOWNORMAL);
            if (ret.ToInt64() <= 32)
            {
                Log($"shellexecute-fail: {path} ret={ret.ToInt64()}");
            }
        }
        catch (Exception ex)
        {
            _diag.Errors.Add("shellexecute: " + ex.Message);
        }
    }

    private void Log(string evt)
    {
        if (_diag.Events.Count < 200)
        {
            _diag.Events.Add($"{_processWatch.Elapsed.TotalMilliseconds:0}ms {evt}");
        }
    }

    // ---------------- 拖放（内部图标拖动 + 资源管理器拖入） ----------------

    private void SetDropHighlight(bool on)
    {
        if (_disposed) return;
        if (_scene.DropHighlight == on) return;
        _scene.DropHighlight = on;
        RenderNow("drop-highlight");
    }

    private void SetDropTarget(WidgetWindow? target)
    {
        if (ReferenceEquals(_dropTarget, target)) return;
        _dropTarget?.SetDropHighlight(false);
        _dropTarget = target;
        _dropTarget?.SetDropHighlight(true);
    }

    private WidgetWindow? ResolveDropTargetAtCursor()
    {
        Win32.GetCursorPos(out var pt);
        foreach (var kv in Instances)
        {
            var w = kv.Value;
            if (w._disposed || !Win32.IsWindowVisible(w._hwnd)) continue;
            if (string.IsNullOrWhiteSpace(w._folderPath)) continue; // 非文件夹类组件不接受文件拖入
            Win32.GetWindowRect(w._hwnd, out var r);
            if (pt.X >= r.Left && pt.X < r.Right && pt.Y >= r.Top && pt.Y < r.Bottom)
            {
                return w;
            }
        }
        return null;
    }

    private void FinishItemDrag()
    {
        var source = _dragSourcePath;
        var target = ResolveDropTargetAtCursor();
        SetDropTarget(null);
        _dragSourcePath = "";
        if (string.IsNullOrEmpty(source)) return;
        if (target == this)
        {
            Log("drag-cancel-self");
            return;
        }
        string destFolder = target != null ? target._folderPath : DesktopCatalog.DesktopDirectory;
        if (string.IsNullOrWhiteSpace(destFolder))
        {
            Log("drag-cancel: no-folder");
            return;
        }
        bool moved = FileMover.MoveInto(source, destFolder, out var dest, out var err);
        if (moved)
        {
            Log($"move-file: {Path.GetFileName(source)} -> {dest}");
            RefreshNow();
            target?.RefreshNow();
        }
        else if (err.Length > 0)
        {
            Log($"move-fail: {err}");
        }
        else
        {
            Log("move-skip: same-folder");
        }
    }

    private void OnDropFiles(IntPtr hDrop)
    {
        // 外部组件仅当声明 FileOps 且配置了文件夹作用域时才接受拖入（移入作用域根目录）
        if (_external != null && !(ExternalFileOps && !string.IsNullOrWhiteSpace(_folderPath)))
        {
            try { Win32.DragFinish(hDrop); } catch { }
            Log("drop-ignored: external widget");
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
                var sb = new StringBuilder((int)len + 1);
                Win32.DragQueryFileW(hDrop, i, sb, (uint)sb.Capacity);
                var src = sb.ToString();
                if (FileMover.MoveInto(src, _folderPath, out var dest, out var err))
                {
                    moved++;
                    Log($"drop-move: {Path.GetFileName(src)} -> {dest}");
                }
                else if (err.Length > 0)
                {
                    Log($"drop-skip: {err}");
                }
            }
            Win32.DragFinish(hDrop);
            if (moved > 0) RefreshNow();
        }
        catch (Exception ex)
        {
            Log("drop-fail: " + ex.Message);
        }
    }

    // ---------------- 窗口过程 ----------------

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        // 壳消息（MOUSELEAVE；托盘不接管 NC）由 ShellWindow 统一处理。
        var shellResult = HandleShellMessage(hWnd, msg, wParam, lParam, out bool shellHandled);
        if (shellHandled) return shellResult;

        switch (msg)
        {
            case Win32.WM_PAINT:
            {
                var ps = new Win32.PAINTSTRUCT();
                Win32.BeginPaint(hWnd, out ps);
                Win32.EndPaint(hWnd, ref ps);
                return IntPtr.Zero;
            }
            case WM_APP_ICON:
                DrainIconUpdates();
                return IntPtr.Zero;
            case WM_APP_REFRESH:
                Win32.SetTimer(_hwnd, (UIntPtr)TIMER_REFRESH, 300, IntPtr.Zero);
                return IntPtr.Zero;
            case Win32.WM_DROPFILES:
                OnDropFiles(wParam);
                return IntPtr.Zero;
            case Win32.WM_TIMER:
            {
                var id = (uint)wParam.ToInt64();
                if (id == TIMER_REFRESH)
                {
                    Win32.KillTimer(_hwnd, (UIntPtr)TIMER_REFRESH);
                    double latency = (Stopwatch.GetTimestamp() - _debounceStartTick) * 1000.0 / Stopwatch.Frequency;
                    RefreshContent();
                    _diag.RefreshCount++;
                    _diag.LastRefreshLatencyMs = Math.Round(latency, 1);
                    Interlocked.Exchange(ref _refreshPending, 0);
                    Log($"refresh: entries={_scene.Items.Count}; latency={latency:0}ms");
                    RenderNow("refresh");
                }
                else if (id == TIMER_AUTOEXIT)
                {
                    Win32.KillTimer(_hwnd, (UIntPtr)TIMER_AUTOEXIT);
                    Log("auto-exit");
                    Win32.PostQuitMessage(0);
                }
                else if (id == TIMER_ANIMATION)
                {
                    OnAnimationTick();
                }
                else if (id == TIMER_SNAP_ANIM)
                {
                    OnSnapAnimTick();
                }
                else if (id == TIMER_SCROLL)
                {
                    OnScrollTick();
                }
                else if (id == TIMER_HOVER)
                {
                    // 悬浮高光聚焦收敛动画：逐帧重绘直到收敛完成，完成后自动停表
                    RenderNow("hover-anim");
                }
                else if (id == TIMER_WIDGET)
                {
                    RefreshExternal();
                    RenderNow("widget-tick");
                }
                else if (id == TIMER_SPIN)
                {
                    // 黑胶缓慢旋转：约 18°/s（20 秒一圈），暂停时由 SyncSpinTimer 停表
                    _scene.SpinAngle = (_scene.SpinAngle + 0.6f) % 360f;
                    // 跑马灯：相位每拍前进 1/120（约 4 秒走完一个循环 = 文本宽+间隔），无缝循环
                    _scene.MarqueePhase = (_scene.MarqueePhase + 1f / 120f) % 1f;
                    RenderNow("spin-tick");
                }
                return IntPtr.Zero;
            }
            case Win32.WM_CAPTURECHANGED:
                if (_pressMode != PressMode.None)
                {
                    FinalizePress(skipReleaseCapture: true);
                }
                return IntPtr.Zero;
            case Win32.WM_SETCURSOR:
            {
                // 客户区：按当前悬停位置返回系统调整大小双箭头（边缘水平/垂直，四角对角箭头）
                if ((lParam.ToInt64() & 0xFFFF) == 1)
                {
                    Win32.GetCursorPos(out var pt);
                    Win32.ScreenToClient(_hwnd, ref pt);
                    Win32.SetCursor(CursorForClient(pt.X, pt.Y));
                    return new IntPtr(1);
                }
                return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
            }
            case Win32.WM_MOUSEMOVE:
                OnMouseMove(lParam);
                return IntPtr.Zero;
            case Win32.WM_LBUTTONDOWN:
                OnLButtonDown(lParam);
                return IntPtr.Zero;
            case Win32.WM_LBUTTONUP:
                FinalizePress(skipReleaseCapture: false);
                return IntPtr.Zero;
            case Win32.WM_LBUTTONDBLCLK:
                OnLButtonDblClk(lParam);
                return IntPtr.Zero;
            case Win32.WM_DRAWITEM:
            case Win32.WM_MEASUREITEM:
            case Win32.WM_INITMENUPOPUP:
            case Win32.WM_MENUCHAR:
                // 系统右键菜单（Shell 扩展）自绘项/子菜单消息转发
                if (ShellContextMenu.ForwardMenuMessage(msg, wParam, lParam, out var menuResult))
                {
                    return menuResult;
                }
                return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
            case Win32.WM_CONTEXTMENU:
                // 键盘菜单键 / Shift+F10：按光标位置弹出与右键一致的系统菜单
                OnRButtonUp(IntPtr.Zero);
                return IntPtr.Zero;
            case Win32.WM_RBUTTONUP:
                OnRButtonUp(lParam);
                return IntPtr.Zero;
            case Win32.WM_MOUSEWHEEL:
                OnMouseWheel(wParam);
                return IntPtr.Zero;
            case Win32.WM_SETTINGCHANGE:
            case Win32.WM_THEMECHANGED:
            {
                bool before = _isLight;
                ApplyTheme();
                Log($"theme-event: msg=0x{msg:X}; {(_isLight ? "light" : "dark")}");
                if (before != _isLight) RenderNow("theme");
                return IntPtr.Zero;
            }
            case Win32.WM_DPICHANGED:
                OnDpiChanged(wParam, lParam);
                return IntPtr.Zero;
            case Win32.WM_DISPLAYCHANGE:
                OnDisplayChange();
                return IntPtr.Zero;
            case Win32.WM_CLOSE:
                Win32.DestroyWindow(_hwnd);
                return IntPtr.Zero;
            case Win32.WM_DESTROY:
                StopWatcher();
                SyncHoverTimer(false);
                try { _renderer?.Dispose(); } catch { }
                _renderer = null;
                Instances.Remove(_hwnd);
                Log("destroy");
                return IntPtr.Zero;
            default:
                return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
        }
    }

    private static (int x, int y) ClientXY(IntPtr lParam)
    {
        long v = lParam.ToInt64();
        return ((short)(v & 0xFFFF), (short)((v >> 16) & 0xFFFF));
    }

    private int HitTestItem(int x, int y)
    {
        if (x < _scene.ExtX || y < _scene.ExtY
            || x >= _scene.ExtX + _scene.GridWidth || y >= _scene.ExtY + _scene.GridHeight) return -1;
        float cellW = _metrics.CellWidth;
        float cellH = _metrics.CellHeight;
        var grid = _scene.EnsureGrid();
        var placements = grid.Placements;
        for (int i = 0; i < placements.Count; i++)
        {
            var p = placements[i];
            if (p.Index < 0 || p.Index >= _scene.Items.Count) continue;
            // 按元素实际占用的标准单元格矩形命中（跨格元素覆盖其完整所占区域；空格子不命中，可拖动托盘）
            var (rx, ry, rw, rh) = WidgetGridLayout.RectOf(p, cellW, cellH, _scene.ExtX, _scene.ExtY, _scene.ScrollOffset);
            if (x < rx || x >= rx + rw || y < ry || y >= ry + rh) continue;
            // Core 交互规则：外部组件中没有任何点击/拖动效果（无 target 且无命令）的纯展示项不做交互
            if (_external != null)
            {
                var it = _scene.Items[p.Index];
                if (!it.HasTarget && string.IsNullOrWhiteSpace(it.CommandId)) return -1;
            }
            return p.Index;
        }
        return -1;
    }

    private int HitResizeEdges(int x, int y)
    {
        int m = Math.Max(4, (int)Math.Round(6 * _dpiScale));
        if (x < 0 || y < 0 || x >= _scene.Width || y >= _scene.Height) return 0;
        int edges = 0;
        if (x < m) edges |= EdgeLeft;
        else if (x >= _scene.Width - m) edges |= EdgeRight;
        if (y < m) edges |= EdgeTop;
        else if (y >= _scene.Height - m) edges |= EdgeBottom;
        return edges;
    }

    private static IntPtr CursorForEdges(int edges)
    {
        if (edges == 0) return CursorArrow;
        bool left = (edges & EdgeLeft) != 0;
        bool top = (edges & EdgeTop) != 0;
        bool right = (edges & EdgeRight) != 0;
        bool bottom = (edges & EdgeBottom) != 0;
        if ((left && top) || (right && bottom)) return CursorSizeNWSE;
        if ((right && top) || (left && bottom)) return CursorSizeNESW;
        if (left || right) return CursorSizeWE;
        if (top || bottom) return CursorSizeNS;
        return CursorArrow;
    }

    /// <summary>按窗口内坐标返回系统光标：可调整大小边缘/四角使用对应双箭头，其余为箭头。</summary>
    private IntPtr CursorForClient(int x, int y)
    {
        if (_pressMode == PressMode.ResizeTray) return CursorForEdges(_resizeEdges);
        int edges = HitResizeEdges(x, y);
        if (edges != 0) return CursorForEdges(edges);
        if (_canvasMode && HitCanvasHotspot(x, y) != null) return CursorHand;
        return CursorArrow;
    }

    // ---- ShellWindow 外延壳契约 ----
    // 托盘保留 WS_THICKFRAME 系统边框命中（四边/四角按整格缩放），不接管 NC 消息。
    protected override bool UsesShellChrome => false;
    protected override System.Drawing.RectangleF ContentRect =>
        ExtWindowLayout.FunctionRect(_scene.Width, _scene.Height, _metrics);
    protected override System.Drawing.RectangleF CloseButtonRect => _chrome.Close;
    protected override float CaptionHeight => WidgetGeometry.ExtY(_metrics);
    protected override ChromeLayout CurrentChrome => _chrome;

    /// <summary>
    /// 外框按钮命中过滤；左上角槽位仅在 widget 声明显示且带命令时参与命中；
    /// 外部组件标题仅在其声明了非空 TitleCommandId 时参与命中（无效果位置不做交互、不显示悬停反馈）。
    /// 命中查表本身由 ShellWindow.HitChromeButton → TrayChrome.HitButton 唯一承担。
    /// </summary>
    protected override int FilterChromeButton(int btn)
    {
        if (btn == TrayButton.TopLeft && (!_scene.TopLeftVisible || string.IsNullOrWhiteSpace(_scene.TopLeftCmd)))
            return TrayButton.None;
        if ((btn == TrayButton.Top || btn == TrayButton.BottomRight || btn == TrayButton.Left)
            && (!_scene.PluginSlots.TryGetValue(btn, out var slot) || string.IsNullOrWhiteSpace(slot.CommandId)))
            return TrayButton.None;
        if (btn >= TrayButton.TopGroupBase && btn < TrayButton.TopGroupBase + TrayButton.TopGroupMax)
        {
            int idx = btn - TrayButton.TopGroupBase;
            if (idx >= _scene.TopButtons.Count || string.IsNullOrWhiteSpace(_scene.TopButtons[idx].CommandId))
                return TrayButton.None;
        }
        if (btn == TrayButton.Title && _external != null && string.IsNullOrWhiteSpace(_externalFrame?.TitleCommandId))
            return TrayButton.None;
        return btn;
    }

    /// <summary>指针离开：回退光晕、清除悬停项与外框按钮悬停态。</summary>
    protected override void OnPointerLeave()
    {
        bool hadPointer = _scene.PointerX >= 0 || _scene.PointerY >= 0;
        _scene.PointerX = -1;
        _scene.PointerY = -1;
        _scene.HoverIndex = -1;
        _scene.HoverButton = TrayButton.None;
        // 光晕随光标消失：即使此前未命中任何项，也需重绘清除最后一帧光晕
        if (hadPointer) RenderNow("hover-leave");
    }

    private bool HitScrollbar(int x, int y)
    {
        if (_scene.MaxScroll <= 0.5f) return false;
        var r = _chrome.ScrollTrack;
        float pad = 5f * (_scene.Scale > 0 ? _scene.Scale : 1f);
        return x >= r.X - pad && x <= r.Right + pad && y >= r.Y && y <= r.Bottom;
    }

    /// <summary>
    /// 滚动规则（Core 图形规则）：滚动偏移始终是单元格高度的整数倍，每次滚动固定一个整格，
    /// 保证视口内单元格完整且与桌面网格对齐。
    /// </summary>
    private float SnapScroll(float offset)
    {
        float max = _scene.MaxScroll;
        if (max <= 0f) return 0f;
        float step = Math.Max(1, _metrics.CellHeight);
        float snapped = (float)Math.Round(offset / step, MidpointRounding.AwayFromZero) * step;
        return Math.Clamp(snapped, 0f, max);
    }

    private void SetScrollFromTrack(float frac)
    {
        var max = _scene.MaxScroll;
        if (max <= 0f) return;
        // 拖动滚动条跟手：取消进行中的滚轮动画并立即定位到整格位置
        StopScrollAnimation();
        float newOffset = SnapScroll(frac * max);
        if (Math.Abs(newOffset - _scene.ScrollOffset) < 0.5f) return;
        _scene.ScrollOffset = newOffset;
        RequestVisibleIcons();
        RenderNow("scroll");
    }

    /// <summary>滚动动画入口：目标恒为整格偏移，视觉上从当前位置缓动过去，结束后精确对齐网格。</summary>
    private void StartScrollTo(float target)
    {
        target = SnapScroll(target);
        float cur = _scene.ScrollOffset;
        if (Math.Abs(target - cur) < 0.5f)
        {
            StopScrollAnimation();
            _scene.ScrollOffset = target;
            return;
        }
        _scrollFrom = cur;
        _scrollTarget = target;
        _scrollStartTick = Stopwatch.GetTimestamp();
        if (!_scrollAnimating)
        {
            _scrollAnimating = true;
            Win32.SetTimer(_hwnd, (UIntPtr)TIMER_SCROLL, AnimationIntervalMs, IntPtr.Zero);
        }
    }

    private void StopScrollAnimation()
    {
        if (!_scrollAnimating) return;
        _scrollAnimating = false;
        Win32.KillTimer(_hwnd, (UIntPtr)TIMER_SCROLL);
    }

    private void OnScrollTick()
    {
        if (!_scrollAnimating) return;
        double elapsedMs = (Stopwatch.GetTimestamp() - _scrollStartTick) * 1000.0 / Stopwatch.Frequency;
        double t = Math.Clamp(elapsedMs / ScrollAnimationMs, 0.0, 1.0);
        if (t >= 1.0)
        {
            _scene.ScrollOffset = _scrollTarget;
            StopScrollAnimation();
        }
        else
        {
            double eased = 1.0 - Math.Pow(1.0 - t, 3.0); // ease-out cubic
            _scene.ScrollOffset = (float)(_scrollFrom + (_scrollTarget - _scrollFrom) * eased);
        }
        RequestVisibleIcons();
        RenderNow("scroll-anim");
    }

    private void FinishAnimationNow()
    {
        if (!_animating) return;
        StopAnimation();
        _curX = _animTargetX;
        _curY = _animTargetY;
        _curW = _animTargetW;
        _curH = _animTargetH;
        SetWindowGeometry(_curX, _curY, _curW, _curH);
        if (_animResizing)
        {
            ApplyAnimatedGeometry();
            RenderNow("anim-finish");
        }
        _animResizing = false;
    }

    private void BeginResize(int edges)
    {
        FinishAnimationNow();
        StopSnapAnim(); // 上一次吸附动画若未收敛，以当前实际矩形作为新拖动的起点
        _pressMode = PressMode.ResizeTray;
        _resizeEdges = edges;
        _dragMoved = false;
        _resizeStartCols = _args.Columns;
        _resizeStartRows = _args.Rows;
        Win32.GetCursorPos(out _pressCursor);
        Win32.GetWindowRect(_hwnd, out _pressStartRect);
        Win32.SetCursor(CursorForEdges(_resizeEdges));
        Win32.SetCapture(_hwnd);
        Log($"resize-start: edges={edges} cols={_resizeStartCols} rows={_resizeStartRows}");
    }

    private void OnLButtonDown(IntPtr lParam)
    {
        var (x, y) = ClientXY(lParam);

        int edges = HitResizeEdges(x, y);
        if (edges != 0)
        {
            BeginResize(edges);
            return;
        }

        int btn = HitChromeButton(x, y);
        if (btn != TrayButton.None)
        {
            _pressedButton = btn;
            _scene.PressedButton = btn;
            _pressMode = PressMode.ButtonPress;
            _dragMoved = false;
            Win32.GetCursorPos(out _pressCursor);
            Win32.SetCapture(_hwnd);
            RenderNow("btn-press");
            return;
        }

        if (HitScrollbar(x, y))
        {
            _pressMode = PressMode.Scrollbar;
            _dragMoved = false;
            Win32.GetCursorPos(out _pressCursor);
            Win32.SetCapture(_hwnd);
            var track = _chrome.ScrollTrack;
            SetScrollFromTrack(Math.Clamp((y - track.Y) / Math.Max(1f, track.Height), 0f, 1f));
            return;
        }

        if (_canvasMode)
        {
            var hotspot = HitCanvasHotspot(x, y);
            if (hotspot != null)
            {
                _pressedHotspotCmd = hotspot.Cmd ?? "";
                _pressMode = PressMode.WidgetCanvas;
                _dragMoved = false;
                Win32.GetCursorPos(out _pressCursor);
                Win32.SetCapture(_hwnd);
                Log($"widget-hotspot: {_pressedHotspotCmd}");
                return;
            }
            // 热点之外：继续走下方「空白区拖动托盘」路径
        }

        int index = HitTestItem(x, y);
        if (index >= 0)
        {
            if (_external != null)
            {
                var extItem = _scene.Items[index];
                if (extItem.HasTarget)
                {
                    // 带合法 target 的条目：复用文件夹选中/拖放管线（拖出 = FileOps 真实移动；双击由 Action 决定）
                    _selectedPath = extItem.Path;
                    _scene.SelectedIndex = index;
                    _pressedIndex = index;
                    _dragSourcePath = ExternalFileOps ? extItem.Path : "";
                    _pressMode = PressMode.DragItem;
                    _dragMoved = false;
                    Win32.GetCursorPos(out _pressCursor);
                    Win32.SetCapture(_hwnd);
                    Log($"select-target: {extItem.Name}");
                    RenderNow("select");
                    return;
                }
                // 普通展示项：单击选中，松手未拖动时回传 CommandId（拖出排序）
                _selectedPath = extItem.Path;
                _scene.SelectedIndex = index;
                _pressedIndex = index;
                _pressMode = PressMode.WidgetItem;
                _dragMoved = false;
                Win32.GetCursorPos(out _pressCursor);
                Win32.SetCapture(_hwnd);
                Log($"widget-select: {extItem.Name}");
                RenderNow("widget-select");
                return;
            }
            _selectedPath = _scene.Items[index].Path;
            _scene.SelectedIndex = index;
            _pressedIndex = index;
            _dragSourcePath = _scene.Items[index].Path;
            _pressMode = PressMode.DragItem;
            _dragMoved = false;
            Win32.GetCursorPos(out _pressCursor);
            Win32.SetCapture(_hwnd);
            Log($"select: {_scene.Items[index].Name}");
            RenderNow("select");
            return;
        }

        // 显示区空白或外延空白区：拖动移动托盘（拖动中自由跟随，松手吸附网格并平滑过渡）
        if (_scene.SelectedIndex != -1)
        {
            _selectedPath = "";
            _scene.SelectedIndex = -1;
            RenderNow("deselect");
        }
        FinishAnimationNow();
        _pressMode = PressMode.MoveTray;
        _dragMoved = false;
        Win32.GetCursorPos(out _pressCursor);
        Win32.GetWindowRect(_hwnd, out _pressStartRect);
        _curX = _pressStartRect.Left;
        _curY = _pressStartRect.Top;
        _curW = _pressStartRect.Width;
        _curH = _pressStartRect.Height;
        _animTargetX = _curX; _animTargetY = _curY; _animTargetW = _curW; _animTargetH = _curH;
        Win32.SetCapture(_hwnd);
    }

    private void OnMouseMove(IntPtr lParam)
    {
        var (x, y) = ClientXY(lParam);

        if (_pressMode != PressMode.None)
        {
            // 左键已松开（例如丢失 WM_LBUTTONUP）：结束本次按压
            if ((Win32.GetAsyncKeyState(0x01) & 0x8000) == 0)
            {
                FinalizePress(skipReleaseCapture: true);
                return;
            }

            Win32.GetCursorPos(out var cur);
            int dx = cur.X - _pressCursor.X;
            int dy = cur.Y - _pressCursor.Y;
            int threshold = Math.Max(3, (int)Math.Round(4 * _dpiScale));

            switch (_pressMode)
            {
                case PressMode.MoveTray:
                    if (!_dragMoved && (Math.Abs(dx) > threshold || Math.Abs(dy) > threshold))
                    {
                        _dragMoved = true;
                        Log("drag-start");
                    }
                    if (_dragMoved)
                    {
                        // 互斥 + 桌面工作区边界：实时阻止进入其它托盘区域或越出桌面
                        int targetX = _pressStartRect.Left + dx;
                        int targetY = _pressStartRect.Top + dy;
                        var (mx, my) = TrayLayoutGuard.ClampMove(
                            _metrics, targetX, targetY, _pressStartRect.Width, _pressStartRect.Height,
                            _curX, _curY, _hwnd);
                        if (mx != _curX || my != _curY)
                        {
                            _curX = mx;
                            _curY = my;
                            _animTargetX = mx; _animTargetY = my;
                            _animTargetW = _pressStartRect.Width; _animTargetH = _pressStartRect.Height;
                            SetWindowGeometry(mx, my, _pressStartRect.Width, _pressStartRect.Height);
                        }
                        Win32.SetCursor(CursorArrow);
                    }
                    return;

                case PressMode.ResizeTray:
                    if (!_dragMoved && Math.Abs(dx) < 2 && Math.Abs(dy) < 2) return;
                    _dragMoved = true;
                    Win32.SetCursor(CursorForEdges(_resizeEdges));
                    ApplyResizeFromDrag(dx, dy);
                    return;

                case PressMode.DragItem:
                    if (string.IsNullOrEmpty(_dragSourcePath)) return; // 未授予 FileOps 的 target 条目只选中不拖动
                    if (!_dragMoved && (Math.Abs(dx) > Math.Max(4, threshold) || Math.Abs(dy) > Math.Max(4, threshold)))
                    {
                        _dragMoved = true;
                        Log($"drag-item-start: {Path.GetFileName(_dragSourcePath)}");
                    }
                    if (_dragMoved)
                    {
                        var target = ResolveDropTargetAtCursor();
                        if (target == this) target = null;
                        SetDropTarget(target);
                    }
                    return;

                case PressMode.WidgetItem:
                    // 外部组件条目拖动排序：Core 只做命中检测，顺序状态交给 widget
                    if (!_dragMoved)
                    {
                        if (Math.Abs(dx) > threshold || Math.Abs(dy) > threshold)
                        {
                            _dragMoved = true;
                            _scene.DragFromIndex = _pressedIndex;
                            Log($"widget-reorder-start: {_pressedIndex}");
                        }
                    }
                    if (_dragMoved)
                    {
                        int to = HitTestItem(x, y);
                        if (to != _widgetDragToIndex)
                        {
                            _widgetDragToIndex = to;
                            _scene.DragToIndex = to;
                            RenderNow("widget-reorder-hover");
                        }
                    }
                    return;

                case PressMode.Scrollbar:
                    var track = _chrome.ScrollTrack;
                    SetScrollFromTrack(Math.Clamp((y - track.Y) / Math.Max(1f, track.Height), 0f, 1f));
                    return;
            }
        }

        // 普通悬停
        int hb = HitChromeButton(x, y);
        int hi = _canvasMode ? -1 : HitTestItem(x, y);
        bool hoverChanged = hb != _scene.HoverButton || hi != _scene.HoverIndex;
        bool pointerMoved = _scene.PointerX != x || _scene.PointerY != y;
        if (hoverChanged)
        {
            _scene.HoverButton = hb;
            _scene.HoverIndex = hi;
        }
        _scene.PointerX = x;
        _scene.PointerY = y;
        // 鼠标光晕以光标为中心，需随每次移动重绘；tooltip 同样锚定光标
        if (hoverChanged || pointerMoved)
        {
            RenderNow("hover");
        }

        EnsureMouseLeaveTracking(_hwnd);
        Win32.SetCursor(CursorForClient(x, y));
    }

    /// <summary>
    /// 单边缩放：只有被拖动的那一条边允许变化，且按整格吸附；其余三边在整个拖动过程中
    /// 逐像素固定为按下时的矩形（拖左/上锚定右/下，拖右/下锚定左/上）。
    ///
    /// 鼠标位移先投影成「期望的连续格数」，再在半格边界吸附（带滞回）得到整数列/行；
    /// 窗口尺寸恒为 PanelWidth(cols)/PanelHeight(rows)，被拖边由锚定边反推。
    /// 同一格内鼠标怎么动都不触发任何 SetWindowPos / Present，因此没有连续跟手、
    /// 没有松手再吸附的两阶段动画，也不会有橡皮筋回弹或溢出被切。
    /// </summary>
    private void ApplyResizeFromDrag(int dx, int dy)
    {
        var start = new TrayRect(_pressStartRect.Left, _pressStartRect.Top,
            _pressStartRect.Width, _pressStartRect.Height);
        int cw = Math.Max(1, _metrics.CellWidth);
        int ch = Math.Max(1, _metrics.CellHeight);
        int extX2 = 2 * WidgetGeometry.ExtX(_metrics);
        int extY2 = 2 * WidgetGeometry.ExtY(_metrics);
        const double HysteresisCells = 0.18;

        // 当前已吸附到的整格行列，作为滞回基准
        int curCols = _args.Columns, curRows = _args.Rows;
        int cols = curCols, rows = curRows;

        if ((_resizeEdges & (EdgeLeft | EdgeRight)) != 0)
        {
            int anchor = (_resizeEdges & EdgeLeft) != 0 ? start.Right : start.Left;
            int edge = (_resizeEdges & EdgeLeft) != 0 ? start.Left + dx : start.Right + dx;
            double exact = (Math.Abs(edge - anchor) - extX2) / (double)cw;
            if (exact > curCols + 0.5 + HysteresisCells || exact < curCols - 0.5 - HysteresisCells)
            {
                cols = (int)Math.Clamp(Math.Round(exact, MidpointRounding.AwayFromZero),
                    WidgetLimits.MinColumns, WidgetLimits.MaxColumns);
            }
        }
        if ((_resizeEdges & (EdgeTop | EdgeBottom)) != 0)
        {
            int anchor = (_resizeEdges & EdgeTop) != 0 ? start.Bottom : start.Top;
            int edge = (_resizeEdges & EdgeTop) != 0 ? start.Top + dy : start.Bottom + dy;
            double exact = (Math.Abs(edge - anchor) - extY2) / (double)ch;
            if (exact > curRows + 0.5 + HysteresisCells || exact < curRows - 0.5 - HysteresisCells)
            {
                rows = (int)Math.Clamp(Math.Round(exact, MidpointRounding.AwayFromZero),
                    WidgetLimits.MinRows, WidgetLimits.MaxRows);
            }
        }

        var work = TrayLayoutGuard.GetWorkAreaForRect(start.X, start.Y, start.W, start.H);
        var others = WidgetWindow.GetOtherTargetRects(_hwnd);

        // 候选矩形：锚定边恒取自 start，被拖边由整格尺寸反推；四边/四角行为完全一致。
        bool Try(int c, int r, out TrayRect rect)
        {
            int w = WidgetGeometry.PanelWidth(_metrics, c);
            int h = WidgetGeometry.PanelHeight(_metrics, r);
            int x = start.X, y = start.Y;
            if ((_resizeEdges & EdgeLeft) != 0) x = start.Right - w;
            if ((_resizeEdges & EdgeTop) != 0) y = start.Bottom - h;
            rect = new TrayRect(x, y, w, h);
            return TrayLayoutGuard.IsInside(rect, work)
                && !TrayLayoutGuard.OverlapsAny(rect, others);
        }

        if (!Try(cols, rows, out var final))
        {
            // 越界或与其它托盘重叠：朝按下时的尺寸逐格收紧，绝不移动锚定边、绝不换位置。
            int c = cols, r = rows;
            bool ok = false;
            for (int i = 0; i < WidgetLimits.MaxColumns + WidgetLimits.MaxRows; i++)
            {
                if (Try(c, r, out final)) { cols = c; rows = r; ok = true; break; }
                bool moved = false;
                if (c != _resizeStartCols) { c -= Math.Sign(c - _resizeStartCols); moved = true; }
                if (r != _resizeStartRows) { r -= Math.Sign(r - _resizeStartRows); moved = true; }
                if (!moved) break;
            }
            if (!ok)
            {
                final = start;
                cols = _resizeStartCols;
                rows = _resizeStartRows;
            }
        }

        // 同一整格内不提交：由 ApplyResize 与「当前吸附目标」比对后直接返回（动画中间几何不参与判定）。
        ApplyResize(cols, rows, final.X, final.Y, final.W, final.H);
    }

    private void ApplyResize(int cols, int rows, int x, int y, int width, int height)
    {
        bool sizeChanged = cols != _args.Columns || rows != _args.Rows;
        // 与「当前吸附目标」比较；动画中与显示几何比较会把每次鼠标消息都误判成新目标
        int cmpX = _snapAnimating ? _snapAnimTargetL : _curX;
        int cmpY = _snapAnimating ? _snapAnimTargetT : _curY;
        int cmpW = _snapAnimating ? _snapAnimTargetR - _snapAnimTargetL : _curW;
        int cmpH = _snapAnimating ? _snapAnimTargetB - _snapAnimTargetT : _curH;
        bool geomChanged = x != cmpX || y != cmpY || width != cmpW || height != cmpH;
        if (!sizeChanged && !geomChanged) return;
        _args.Columns = cols;
        _args.Rows = rows;
        _args.X = x;
        _args.Y = y;
        if (sizeChanged)
        {
            // 先确保画布足够（仅在跨档位/超出预留空间时才重建）
            EnsureCanvasFor(cols, rows);
            // 宿主实时网格尺寸下发给组件：封面放大等自适应布局按 resize 后尺寸判定
            _external?.SetGridSize(cols, rows);
        }
        UpdateLayout();
        if (sizeChanged) RequestVisibleIcons();
        _diag.X = x;
        _diag.Y = y;
        _diag.Width = width;
        _diag.Height = height;
        // 此处绝不直接改窗口矩形：只把「整格目标」重定向给吸附动画。
        // 动画按 VSync 节奏每帧做一次原子提交，因此无论鼠标消息来得多快，
        // 一个合成周期内最多只有一次 SetWindowPos + Present，不会堆叠出错位帧。
        _snapAnimEdges = _resizeEdges;
        _snapAnimTargetL = x;
        _snapAnimTargetT = y;
        _snapAnimTargetR = x + width;
        _snapAnimTargetB = y + height;
        if (_curX == x && _curY == y && _curW == width && _curH == height)
        {
            ApplyAnimatedGeometry();
            StopSnapAnim();
            return;
        }
        if (!_snapAnimating)
        {
            _snapAnimating = true;
            _snapAnimLastTick = Stopwatch.GetTimestamp();
            Win32.SetTimer(_hwnd, (UIntPtr)TIMER_SNAP_ANIM, AnimationIntervalMs, IntPtr.Zero);
            OnSnapAnimTick(); // 立刻起步，不等第一个定时器间隔
        }
    }

    private void StopSnapAnim()
    {
        if (!_snapAnimating) return;
        _snapAnimating = false;
        Win32.KillTimer(_hwnd, (UIntPtr)TIMER_SNAP_ANIM);
    }

    /// <summary>
    /// 整格吸附动画：只让被拖的边单调逼近目标整格边，锚定边（其余三边）恒定不动。
    /// 每帧 = 一次原子提交（同尺寸画布 Present(1) → SetWindowPos(SWP_NOCOPYBITS) → DwmFlush），
    /// 画布内容与窗口矩形始终在同一 DWM 批次生效。Approach 无过冲，因此没有橡皮筋回弹。
    /// </summary>
    private void OnSnapAnimTick()
    {
        if (!_snapAnimating) return;
        long now = Stopwatch.GetTimestamp();
        double dt = (now - _snapAnimLastTick) * 1000.0 / Stopwatch.Frequency;
        _snapAnimLastTick = now;
        dt = Math.Clamp(dt, 1.0, 50.0);
        double k = 1.0 - Math.Exp(-dt / 30.0);

        int L = _curX, T = _curY, R = _curX + _curW, B = _curY + _curH;
        if ((_snapAnimEdges & EdgeLeft) != 0) L = Approach(L, _snapAnimTargetL, k);
        if ((_snapAnimEdges & EdgeRight) != 0) R = Approach(R, _snapAnimTargetR, k);
        if ((_snapAnimEdges & EdgeTop) != 0) T = Approach(T, _snapAnimTargetT, k);
        if ((_snapAnimEdges & EdgeBottom) != 0) B = Approach(B, _snapAnimTargetB, k);
        int nx = L, ny = T, nw = Math.Max(1, R - L), nh = Math.Max(1, B - T);

        if (nx != _curX || ny != _curY || nw != _curW || nh != _curH)
        {
            _curX = nx; _curY = ny; _curW = nw; _curH = nh;
            ApplyAnimatedGeometry();
            RenderNow("snap-anim");
            SetWindowGeometry(_curX, _curY, _curW, _curH, resizeGeometry: true);
            try { Win32.DwmFlush(); } catch { }
        }
        if (L == _snapAnimTargetL && T == _snapAnimTargetT
            && R == _snapAnimTargetR && B == _snapAnimTargetB)
        {
            StopSnapAnim();
        }
    }

    /// <summary>结束当前按压/拖动（鼠标抬起、丢失捕获、丢失按键状态共用）。</summary>
    private void FinalizePress(bool skipReleaseCapture)
    {
        var mode = _pressMode;
        if (mode == PressMode.None) return;
        _pressMode = PressMode.None;

        Win32.GetCursorPos(out var cur);
        Win32.ScreenToClient(_hwnd, ref cur);
        int px = cur.X, py = cur.Y;

        if (!skipReleaseCapture) Win32.ReleaseCapture();

        switch (mode)
        {
            case PressMode.ButtonPress:
            {
                int pressed = _pressedButton;
                _pressedButton = TrayButton.None;
                _scene.PressedButton = TrayButton.None;
                int hit = HitChromeButton(px, py);
                if (hit == pressed)
                {
                    PerformButton(pressed);
                }
                else
                {
                    RenderNow("btn-cancel");
                }
                break;
            }
            case PressMode.MoveTray:
                if (_dragMoved)
                {
                    CommitPosition("drag-end");
                }
                else
                {
                    RenderNow("press-clear");
                }
                break;
            case PressMode.ResizeTray:
                if (_dragMoved)
                {
                    CommitGeometry("resize-end");
                }
                else
                {
                    RenderNow("resize-cancel");
                }
                break;
            case PressMode.DragItem:
                if (_dragMoved) FinishItemDrag();
                break;
            case PressMode.Scrollbar:
                RenderNow("scroll-end");
                break;
            case PressMode.WidgetItem:
                if (_dragMoved)
                {
                    int from = _pressedIndex, to = _widgetDragToIndex;
                    if (from >= 0 && to >= 0 && from != to && from < _scene.Items.Count && to < _scene.Items.Count)
                    {
                        // 通用命令：源索引与目标索引交给 widget，由 widget 决定如何重排自己的数据
                        Log($"widget-reorder-drop: {from}->{to}");
                        InvokeWidgetCommand($"reorder:{from}:{to}");
                    }
                    else
                    {
                        RenderNow("widget-reorder-cancel");
                    }
                }
                else
                {
                    int widx = _pressedIndex;
                    if (widx >= 0 && widx < _scene.Items.Count && HitTestItem(px, py) == widx)
                    {
                        InvokeWidgetItem(widx);
                    }
                    else
                    {
                        RenderNow("widget-press-cancel");
                    }
                }
                break;
            case PressMode.WidgetCanvas:
                if (!_dragMoved)
                {
                    var up = HitCanvasHotspot(px, py);
                    if (up != null && string.Equals(up.Cmd ?? "", _pressedHotspotCmd, StringComparison.Ordinal))
                    {
                        InvokeWidgetCommand(_pressedHotspotCmd);
                    }
                    else
                    {
                        RenderNow("widget-press-cancel");
                    }
                }
                break;
        }

        _dragMoved = false;
        _pressedIndex = -1;
        _widgetDragToIndex = -1;
        _scene.DragFromIndex = -1;
        _scene.DragToIndex = -1;
        _pressedButton = TrayButton.None;
        _scene.PressedButton = TrayButton.None;
        _resizeEdges = 0;
        _pressedHotspotCmd = "";
    }

    private void PerformButton(int button)
    {
        switch (button)
        {
            case TrayButton.Title:
                if (_external != null)
                {
                    string titleCmd = _externalFrame?.TitleCommandId ?? "";
                    if (!string.IsNullOrWhiteSpace(titleCmd))
                    {
                        Log($"widget-title-command: {titleCmd}");
                        InvokeWidgetCommand(titleCmd);
                    }
                    else
                    {
                        Log("widget-title: no command");
                    }
                    break;
                }
                Log("open-folder");
                OpenFolder();
                break;
            case TrayButton.Close:
                Log("close-requested");
                CloseRequested?.Invoke(_args.Id);
                break;
            case TrayButton.TopLeft:
                if (_external != null && _scene.TopLeftVisible)
                {
                    // 左上角槽位：命令由 widget 在 frame.Slots 中声明，点击后原样回传
                    Log($"widget-slot-command: topLeft -> {_scene.TopLeftCmd}");
                    if (!string.IsNullOrEmpty(_scene.TopLeftCmd)) InvokeWidgetCommand(_scene.TopLeftCmd);
                }
                break;
            case TrayButton.Top:
            case TrayButton.BottomRight:
            case TrayButton.Left:
                if (_external != null && _scene.PluginSlots.TryGetValue(button, out var pluginSlot)
                    && !string.IsNullOrWhiteSpace(pluginSlot.CommandId))
                {
                    Log($"widget-slot-command: zone={button} -> {pluginSlot.CommandId}");
                    InvokeWidgetCommand(pluginSlot.CommandId);
                }
                break;
            case TrayButton.Path:
                if (_external != null)
                {
                    // 外部组件：设置入口 → 把 settings 命令交给 widget，设置页面由 widget 自行绘制
                    Log("widget-settings-requested");
                    InvokeWidgetCommand("settings");
                    break;
                }
                Log("change-path-requested");
                ChangePathRequested?.Invoke(_args.Id);
                break;
            default:
                if (button >= TrayButton.TopGroupBase && button < TrayButton.TopGroupBase + TrayButton.TopGroupMax)
                {
                    int idx = button - TrayButton.TopGroupBase;
                    if (_external != null && idx >= 0 && idx < _scene.TopButtons.Count
                        && !string.IsNullOrWhiteSpace(_scene.TopButtons[idx].CommandId))
                    {
                        string cmd = _scene.TopButtons[idx].CommandId;
                        Log($"widget-top-button: idx={idx} -> {cmd}");
                        InvokeWidgetCommand(cmd);
                    }
                }
                break;
        }
    }

    private void CommitPosition(string reason)
    {
        // 松手后吸附到桌面网格，并确保仍在桌面工作区内且不与其它托盘重叠，再平滑过渡到目标位置
        var placed = TrayLayoutGuard.ResolvePlacement(_metrics, _args.Columns, _args.Rows, _curX, _curY, _hwnd);
        int sx = placed.X, sy = placed.Y;
        _args.X = sx;
        _args.Y = sy;
        _diag.X = sx;
        _diag.Y = sy;
        Log($"{reason}: cur={_curX},{_curY} -> snap={sx},{sy}");
        StartAnimation(sx, sy, _curW, _curH, resize: false);
        PositionCommitted?.Invoke(_args.Id, sx, sy);
    }

    private void CommitGeometry(string reason)
    {
        // 拖动过程中已按整格吸附，松手不再改变任何几何：只把最终整格状态写回配置。
        // 这样不存在「松手跳一格 / 弹回」的二次位移，四边行为与拖动时完全一致。
        Log($"{reason}: target={_args.X},{_args.Y} cols={_args.Columns} rows={_args.Rows} animating={_snapAnimating}");
        EnsureCanvasFor(_args.Columns, _args.Rows);
        // 松手时吸附动画可能尚未收敛：写回整格目标而非动画中间位置，且不打断动画，
        // 让它自然收敛，不制造「松手跳一格」。
        GeometryCommitted?.Invoke(_args.Id, _args.X, _args.Y, _args.Columns, _args.Rows);
        if (_canvasMode && !_snapAnimating)
        {
            // 尺寸变化后画布像素尺寸随之变化：重新拉取一帧自绘内容
            RefreshExternal();
            RenderNow("canvas-resize");
        }
    }

    private void OnLButtonDblClk(IntPtr lParam)
    {
        var (x, y) = ClientXY(lParam);
        if (_external != null)
        {
            // 外部组件：窗口类带 CS_DBLCLKS 时，系统把第二击变成 WM_LBUTTONDBLCLK 而不再发 WM_LBUTTONDOWN/UP，
            // 若不处理，widget 收不到第二击（表现为双击/切换需要点很多次）。这里把第二击同样作为条目命令回传。
            int idx = _canvasMode ? -1 : HitTestItem(x, y);
            if (idx >= 0)
            {
                var item = _scene.Items[idx];
                if (item.HasTarget && string.Equals(item.Action, "open", StringComparison.OrdinalIgnoreCase) && ExternalShell)
                {
                    Log($"open-target: {item.Name}");
                    ShellOpen(item.Path);
                    return;
                }
                Log($"widget-dblclick: {idx}");
                InvokeWidgetItem(idx);
            }
            return;
        }
        int index = HitTestItem(x, y);
        if (index >= 0)
        {
            var item = _scene.Items[index];
            Log($"open-item: {item.Name}");
            ShellOpen(item.Path);
        }
    }

    private void OnRButtonUp(IntPtr lParam)
    {
        if (_external != null && !ExternalShell)
        {
            // 能力门：Shell 原生菜单需要 Shell 能力位（文档：带 target 的条目/背景由 Core 直接弹）
            Log("context-menu-ignored: external widget without Shell");
            return;
        }
        var (x, y) = ClientXY(lParam);
        int index = HitTestItem(x, y);
        Win32.GetCursorPos(out var pt);

        // 优先使用 Windows Shell 原生右键菜单；失败时回退到内置精简菜单
        bool shown;
        if (_external != null)
        {
            string targetPath = "";
            bool hasFile = index >= 0 && _scene.Items[index].HasTarget;
            if (hasFile) targetPath = _scene.Items[index].Path;
            if (hasFile)
            {
                Log($"context-menu-item: {_scene.Items[index].Name}");
                shown = ShellContextMenu.ShowForItem(_hwnd, targetPath, pt.X, pt.Y)
                    || ShellContextMenu.ShowForFolderBackground(_hwnd, _folderPath, pt.X, pt.Y);
            }
            else if (!string.IsNullOrWhiteSpace(_folderPath) && Directory.Exists(_folderPath))
            {
                Log("context-menu-background");
                shown = ShellContextMenu.ShowForFolderBackground(_hwnd, _folderPath, pt.X, pt.Y)
                    || ShellContextMenu.ShowForItem(_hwnd, _folderPath, pt.X, pt.Y);
            }
            else
            {
                shown = false;
            }
            if (shown)
            {
                RequestVisibleIcons();
                RenderNow("menu-close");
                return;
            }
            ShowFallbackMenu(index, pt);
            return;
        }
        if (index >= 0)
        {
            var itemPath = _scene.Items[index].Path;
            Log($"context-menu-item: {_scene.Items[index].Name}");
            shown = ShellContextMenu.ShowForItem(_hwnd, itemPath, pt.X, pt.Y)
                || ShellContextMenu.ShowForFolderBackground(_hwnd, _folderPath, pt.X, pt.Y);
        }
        else
        {
            Log("context-menu-background");
            shown = ShellContextMenu.ShowForFolderBackground(_hwnd, _folderPath, pt.X, pt.Y)
                || ShellContextMenu.ShowForItem(_hwnd, _folderPath, pt.X, pt.Y);
        }
        if (shown)
        {
            RequestVisibleIcons();
            RenderNow("menu-close");
            return;
        }

        Log("context-menu-fallback");
        ShowFallbackMenu(index, pt);
    }

    /// <summary>系统 Shell 菜单不可用时的内置精简菜单（打开 / 在资源管理器中显示 / 刷新 / 退出）。</summary>
    private void ShowFallbackMenu(int index, Win32.POINT pt)
    {
        var menu = Win32.CreatePopupMenu();
        const int cmdOpenItem = 1, cmdRevealItem = 2, cmdOpenFolder = 10, cmdRefresh = 11, cmdExit = 12;

        bool hasFile = index >= 0 && index < _scene.Items.Count
            && (_external == null || _scene.Items[index].HasTarget);
        if (hasFile)
        {
            Win32.AppendMenuW(menu, Win32.MF_STRING, (UIntPtr)cmdOpenItem, "打开");
            Win32.AppendMenuW(menu, Win32.MF_STRING, (UIntPtr)cmdRevealItem, "在资源管理器中显示");
            Win32.AppendMenuW(menu, Win32.MF_SEPARATOR, UIntPtr.Zero, null);
        }
        Win32.AppendMenuW(menu, Win32.MF_STRING, (UIntPtr)cmdOpenFolder, "打开文件夹");
        Win32.AppendMenuW(menu, Win32.MF_STRING, (UIntPtr)cmdRefresh, "刷新");
        Win32.AppendMenuW(menu, Win32.MF_SEPARATOR, UIntPtr.Zero, null);
        Win32.AppendMenuW(menu, Win32.MF_STRING, (UIntPtr)cmdExit, "退出");

        Win32.SetForegroundWindow(_hwnd);
        int cmd = Win32.TrackPopupMenuEx(menu, Win32.TPM_RETURNCMD | Win32.TPM_RIGHTBUTTON, pt.X, pt.Y, _hwnd, IntPtr.Zero);
        Win32.DestroyMenu(menu);
        Win32.PostMessageW(_hwnd, 0, IntPtr.Zero, IntPtr.Zero);

        switch (cmd)
        {
            case cmdOpenItem when hasFile:
                ShellOpen(_scene.Items[index].Path);
                break;
            case cmdRevealItem when hasFile:
                Win32.ShellExecuteW(IntPtr.Zero, "open", "explorer.exe", $"/select,\"{_scene.Items[index].Path}\"", null, Win32.SW_SHOWNORMAL);
                break;
            case cmdOpenFolder:
                if (!string.IsNullOrWhiteSpace(_folderPath)) OpenFolder();
                break;
            case cmdRefresh:
                RefreshNow();
                break;
            case cmdExit:
                Win32.PostQuitMessage(0);
                break;
        }
    }

    private void OnMouseWheel(IntPtr wParam)
    {
        long wp = wParam.ToInt64();
        int delta = (short)((wp >> 16) & 0xFFFF);
        if (delta == 0 || _scene.MaxScroll <= 0f) return;
        // 固定每次滚动一个单元格（整格）：从当前滚动目标继续累加，视觉上平滑滚动过去
        float step = Math.Max(1, _metrics.CellHeight);
        float basePos = _scrollAnimating ? _scrollTarget : _scene.ScrollOffset;
        float target = SnapScroll(basePos + (delta > 0 ? -step : step));
        if (Math.Abs(target - basePos) < 0.5f) return;
        // 滚动后原悬停条目位置已变：清空条目悬停，避免 tooltip/高亮停留在旧条目上（下次鼠标移动重新命中）
        if (_scene.HoverIndex >= 0)
        {
            _scene.HoverIndex = -1;
            RenderNow("scroll-clear-hover");
        }
        StartScrollTo(target);
    }

    private void OnDpiChanged(IntPtr wParam, IntPtr lParam)
    {
        uint newDpi = (uint)(wParam.ToInt64() & 0xFFFF);
        if (newDpi > 0) _dpi = newDpi;
        _dpiScale = _dpi / 96.0;
        Log($"dpi-changed: {_dpi}");
        _metrics = QueryMetrics(out var source);
        _diag.MetricsSource = source;
        Win32.GetWindowRect(_hwnd, out var rect);
        ResetGeometryAfterMetricChange(rect.Left, rect.Top);
        RefreshContent();
        SetWindowGeometry(_curX, _curY, _curW, _curH);
        CaptureWindowSnapshot();
        RenderNow("dpi");
    }

    private void OnDisplayChange()
    {
        Log("display-change");
        _metrics = QueryMetrics(out var source);
        _diag.MetricsSource = source;
        Win32.GetWindowRect(_hwnd, out var rect);
        ResetGeometryAfterMetricChange(rect.Left, rect.Top);
        RefreshContent();
        SetWindowGeometry(_curX, _curY, _curW, _curH);
        CaptureWindowSnapshot();
        RenderNow("display");
    }

    private void ResetGeometryAfterMetricChange(int currentLeft, int currentTop)
    {
        StopAnimation();
        StopSnapAnim();
        _uiScale = _metrics.ChromeScale(_dpiScale);
        var placed = TrayLayoutGuard.ResolvePlacement(_metrics, _args.Columns, _args.Rows, currentLeft, currentTop, _hwnd);
        int sx = placed.X, sy = placed.Y;
        _args.Columns = placed.Columns;
        _args.Rows = placed.Rows;
        _args.X = sx;
        _args.Y = sy;
        _curX = sx;
        _curY = sy;
        _curW = WidgetGeometry.PanelWidth(_metrics, placed.Columns);
        _curH = WidgetGeometry.PanelHeight(_metrics, placed.Rows);
        _animTargetX = _curX; _animTargetY = _curY; _animTargetW = _curW; _animTargetH = _curH;
        _animResizing = false;
    }

    private DesktopMetrics QueryMetrics(out string source)
    {
        // DPI / 显示器变化后由 Catalog 使快照失效并统一重取；度量解析唯一实现在服务层。
        Catalog.Shared.Invalidate();
        var metrics = Catalog.Shared.Metrics;
        source = metrics.Source;
        return metrics;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopWatcher();
        try { _renderer?.Dispose(); } catch { }
        _renderer = null;
        if (Win32.IsWindow(_hwnd))
        {
            Win32.DestroyWindow(_hwnd);
        }
        Instances.Remove(_hwnd);
    }
}
