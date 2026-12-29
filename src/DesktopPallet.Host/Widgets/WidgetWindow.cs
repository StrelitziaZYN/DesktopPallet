using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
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
    private const uint TIMER_TOAST = 9;
    private const long ToastHoldMs = 1000;
    private const long ToastFadeMs = 250;
    private const int AnimationIntervalMs = 15;
    private const int HoverAnimationIntervalMs = 15;
    private bool _spinTimerOn;
    private string _toastText = "";
    private float _toastOpacity;
    private long _toastStartMs;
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
        FontSlider,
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
    private static readonly IntPtr CursorIBeam = Win32.LoadCursorW(IntPtr.Zero, new IntPtr(Win32.IDC_IBEAM));

    /// <summary>其它托盘的当前外框（供几何互斥/边界约束使用，排除当前窗口）。
    /// 元素化：读当前实际几何 _cur*（拖动/吸附/移动都实时更新），不再读 _animTarget*——
    /// 后者在缩放吸附路径不更新，会让其它托盘读到过期占位（虚假占位挡路、拖不动）。</summary>
    internal static List<TrayRect> GetOtherTargetRects(IntPtr excludeHwnd)
    {
        var list = new List<TrayRect>(Math.Max(0, Instances.Count - 1));
        foreach (var w in Instances.Values)
        {
            if (w._disposed || w._hwnd == excludeHwnd) continue;
            list.Add(new TrayRect(w._curX, w._curY, w._curW, w._curH));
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
    /// <summary>本窗口已解码过的内存封面内容键（文件缩略图与内存封面共用位图表，释放时按此区分）。</summary>
    private readonly HashSet<string> _coverKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _folderPath;
    private readonly IWidgetComponent? _external;
    private WidgetFrame? _externalFrame;
    /// <summary>外部组件帧签名（内容+布局+悬停/状态），帧未变化时跳过重绘与 DComp 提交（空闲降载）。</summary>
    private string _externalFrameSignature = "";
    /// <summary>签名失效：外部组件帧内容更新或交互/尺寸/状态变更时置位，下次 RenderNow 才重建签名串。</summary>
    private bool _sigDirty = true;
    private bool _renderDirty = true;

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

    /// <summary>最近一次从 provider 帧同步到的字号规格 Value（NaN = 尚未同步）。
    /// 用于把组件持久值初始化到宿主实时倍率，同时避免组件定时 tick 覆盖拖动中的实时值。</summary>
    private double _fontScaleSyncedValue = double.NaN;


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
    /// <summary>吸附启动时窗口尺寸：chrome 居中基准从锚定中心按收敛进度插值回目标常规中心，消除末帧跳变。</summary>
    private int _snapAnimStartW, _snapAnimStartH;

    // 拖动期自由缩放状态（松手后再做整格吸附判定与动画）：
    // 拖动期间只改变窗口矩形与场景几何，不调用 UpdateLayout/不触发组件重排，避免回写整格列行导致状态错乱。
    private bool _resizeDragging;
    /// <summary>最近一次 UpdateLayout 落定的整格行列（拖动/吸附期间 _scene.Columns/Rows 不刷新，绘制以本快照为准）。</summary>
    private int _layoutCols = 1;
    private int _layoutRows = 1;
    private int _resizeFreeCols, _resizeFreeRows;      // 当前连续尺寸对应的整格行列（仅用于日志诊断）

    // 四角坐标模型（一次缩放拖动内只改「被拖的那条边」，其余三条边恒为锚点，不参与任何重算）。
    // 拖动/吸附只提交「被拖边的屏幕像素位置」，不再用 x/y/w/h 四量互相反推。
    private int _resizeAnchorL, _resizeAnchorT, _resizeAnchorR, _resizeAnchorB;
    private int _resizeAnchorCols, _resizeAnchorRows;

    // ---- 元素化：托盘窗口 = 固定全屏透明画布，托盘矩形只是画布内的元素属性 ----
    // 窗口创建后永不 SetWindowPos、永不改尺寸；所有位置/尺寸变化只改 _curX/_curY/_curW/_curH
    // （屏坐标）并重绘同一张画布。画布内容坐标 = 屏坐标 − (_canvasX,_canvasY)。
    // 这样「窗口矩形」这条第二通道从拖动/吸附/移动路径彻底消失，批次错位失去物理基础。
    private int _canvasX, _canvasY, _canvasW, _canvasH;
    /// <summary>画布左上角在屏幕上的坐标（一般等于虚拟屏幕左上角）；内容绘制 = 屏坐标 − 该值。</summary>
    private int CanvasOffsetX => _canvasX;
    private int CanvasOffsetY => _canvasY;

    // 窗口区域虚拟化：窗口矩形保持全屏不变（消除两通道错位），但用 SetWindowRgn 把「窗口的物理
    // 可见区域 + 命中区域」限定为托盘元素矩形（圆角，与绘制面板同半径）→ 不遮挡桌面图标、
    // 不吞桌面右键/点击；四角挖空，桌面图标不被面板圆角外方块遮出白块。
    // 圆角只作用于「窗口区域」，不改变窗口矩形；区域丢失时由 SyncWindowRegion 自检后重建。
    private bool _regionSynced;
    private int _rgnL, _rgnT, _rgnR, _rgnB, _rgnRad;
    private long _regionCheckAt;
    private IntPtr _rgnProbe;

    /// <summary>
    /// 把窗口区域同步为「当前托盘元素矩形（圆角）」（窗口客户区坐标 = 屏坐标 − 画布原点）。
    /// 窗口矩形本身不动（仍全屏），错的只可能是区域——这样既保留元素化的无错位，又不盖住桌面。
    /// 同一矩形重复调用直接跳过（拖动/动画逐帧会调很多次）；每隔一段时间做一次轻量自检，
    /// 发现系统把区域清回「整个窗口」就重建，避免全屏画布盖住桌面。
    /// </summary>
    private void SyncWindowRegion()
    {
        if (_hwnd == IntPtr.Zero) return;
        // 悬浮反馈覆盖层（lens 起始外扩、细描边、白光层）绘制在显示区裁剪之外，
        // 窗口区域需留出一圈呼吸空间，否则贴边高亮框仍会被 SetWindowRgn 裁切。
        // 外扩像素上画布保持透明，命中仍由 chrome/display-list 裁决，不吞桌面点击。
        int grow = (int)Math.Ceiling(Math.Clamp(10f * _uiScale, 4f, 24f));
        int l = _curX - CanvasOffsetX - grow;
        int t = _curY - CanvasOffsetY - grow;
        int r = l + _curW + grow * 2;
        int b = t + _curH + grow * 2;
        // 圆角半径与绘制面板同值（Fluent2.CornerPanel × uiScale），并夹到短边一半以内。
        int rad = (int)Math.Round(Math.Clamp(Fluent2.CornerPanel * _uiScale, 2f, Math.Min(_curW, _curH) / 2f - 1f));
        if (rad < 2) rad = 2;
        bool sameBox = _regionSynced && l == _rgnL && t == _rgnT && r == _rgnR && b == _rgnB && rad == _rgnRad;
        if (sameBox && !RegionWasReset())
            return;
        IntPtr rgn = Win32.CreateRoundRectRgn(l, t, r, b, rad * 2, rad * 2);
        if (rgn == IntPtr.Zero) rgn = Win32.CreateRectRgn(l, t, r, b);
        if (rgn == IntPtr.Zero) return;
        // SetWindowRgn 成功后区域归系统所有，调用方不得再释放；失败则自行释放。
        if (!Win32.SetWindowRgn(_hwnd, rgn, true))
        {
            Win32.DeleteObject(rgn);
            return;
        }
        _regionSynced = true;
        _rgnL = l; _rgnT = t; _rgnR = r; _rgnB = b; _rgnRad = rad;
        _regionCheckAt = Environment.TickCount64;
    }

    /// <summary>
    /// 轻量自检：系统在样式/父窗口/显示器变化后可能把区域清回「整个窗口」。
    /// 用 GetWindowRgn 看当前区域类型，若是「简化区域且外接矩形覆盖整个客户区」则返回 true 触发重建。
    /// 限频 500ms，避免拖动逐帧都去查询区域。
    /// </summary>
    private bool RegionWasReset()
    {
        long now = Environment.TickCount64;
        if (now - _regionCheckAt < 500) return false;
        _regionCheckAt = now;
        if (_rgnProbe == IntPtr.Zero)
        {
            _rgnProbe = Win32.CreateRectRgn(0, 0, 0, 0);
            if (_rgnProbe == IntPtr.Zero) return false;
        }
        int kind = Win32.GetWindowRgn(_hwnd, _rgnProbe);
        if (kind < 1) return true; // ERROR=0：窗口已无区域 → 需要重建
        var box = new Win32.RECT();
        if (Win32.GetRgnBox(_rgnProbe, ref box) == 0) return false;
        // 简化区域且外接矩形约等于整个客户区 → 已退化为整窗，需要重建。
        return box.Left <= 0 && box.Top <= 0
            && box.Width >= _curW - 1 && box.Height >= _curH - 1;
    }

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

    // ---- 外部组件判定：能力位仅作能力预览，不做运行时门控（由插件 provider 自行实现其能力）----
    private bool ExternalFileOps => _external != null && !string.IsNullOrWhiteSpace(_folderPath);
    /// <summary>外部组件是否以 folderPath 为文件作用域（配置了文件夹路径即按作用域处理）。</summary>
    private bool ExternalUsesScope => _external != null && !string.IsNullOrWhiteSpace(_folderPath);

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

        // 元素化：窗口本身是固定全屏透明画布（虚拟屏幕矩形），不是托盘矩形。
        // 托盘矩形只作为画布内的元素属性（args.X/Y + 列行），创建时即由 placed 决定。
        var (canvasX, canvasY, canvasW, canvasH) = VirtualCanvasRect();
        var hwnd = Win32.CreateWindowExW(
            Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_NOREDIRECTIONBITMAP,
            ClassName, args.Title, Win32.WS_POPUP | Win32.WS_CLIPSIBLINGS,
            canvasX, canvasY, canvasW, canvasH, IntPtr.Zero, IntPtr.Zero, Win32.GetModuleHandleW(null), IntPtr.Zero);
        if (hwnd == IntPtr.Zero)
        {
            throw new InvalidOperationException("CreateWindowExW failed, err=" + Marshal.GetLastWin32Error());
        }

        var win = new WidgetWindow(hwnd, args, diag, processWatch);
        win._canvasX = canvasX; win._canvasY = canvasY;
        win._canvasW = canvasW; win._canvasH = canvasH;
        Instances[hwnd] = win;
        win.Initialize(w, h);
        return win;
    }

    /// <summary>
    /// 全屏画布矩形（物理像素）：取「主显示器」范围，不含副屏。
    /// 原因：桌面托盘坐标/WorkerW 嵌入都以主屏为基准（WorkerW 父窗口位于主屏客户区）；
    /// 若用虚拟屏幕（多屏时原点可能是负值）会把窗口推到主屏外被系统裁剪。
    /// </summary>
    private static (int X, int Y, int W, int H) VirtualCanvasRect()
    {
        var pt = new Win32.POINT(0, 0);
        var mon = Win32.MonitorFromPoint(pt, 2 /* MONITOR_DEFAULTTONEAREST */);
        if (mon != IntPtr.Zero)
        {
            var mi = new Win32.MONITORINFO { cbSize = (uint)Marshal.SizeOf<Win32.MONITORINFO>() };
            if (Win32.GetMonitorInfoW(mon, ref mi))
            {
                var r = mi.rcMonitor;
                int w = Math.Max(1, r.Right - r.Left), h = Math.Max(1, r.Bottom - r.Top);
                return (r.Left, r.Top, w, h);
            }
        }
        int sw = Math.Max(1, Win32.GetSystemMetrics(0));
        int sh = Math.Max(1, Win32.GetSystemMetrics(1));
        return (0, 0, sw, sh);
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
        // 元素化：窗口 = 全屏固定画布（虚拟屏幕矩形），嵌入/显示也只按画布矩形提交一次，之后永不移动。
        var (mode, parent, parentClass, detail) = DesktopProbe.Embed(_hwnd, _args.Snap, _args.RequestedMode, _canvasX, _canvasY, _canvasW, _canvasH);
        _mode = mode;
        _embedParent = parent;
        _diag.Mode = mode;
        _diag.EmbedDetail = detail;
        _diag.ParentHwnd = Win32.HwndHex(parent);
        _diag.ParentClass = parentClass;
        Log($"embed: mode={mode}; {detail}");
        Log($"grid: snap={_metrics.SnapToGrid}; origin={_metrics.GridOriginX},{_metrics.GridOriginY}; cell={_metrics.CellWidth}x{_metrics.CellHeight}; ext={WidgetGeometry.ExtX(_metrics)}x{WidgetGeometry.ExtY(_metrics)}; pos={_args.X},{_args.Y}");
        Log($"canvas: rect={_canvasX},{_canvasY} {_canvasW}x{_canvasH} elem={_args.X},{_args.Y} {_curW}x{_curH}");

        try
        {
            // 画布 = 全屏固定画布（不再按托盘列行预留）：拖边只改画布内元素矩形，交换链永不重建。
            _renderer = new WidgetRenderer(_hwnd, _canvasW, _canvasH);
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
        SyncWindowRegion();   // 窗口区域虚拟化：只覆盖托盘元素矩形，不盖桌面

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
        _sigDirty = true;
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
        _scene.IsExternal = _external != null;
        if (_external != null)
        {
            string frameTitle = _externalFrame?.Title ?? "";
            _scene.Title = string.IsNullOrWhiteSpace(frameTitle) ? _external.Descriptor.DisplayName : frameTitle;
            _scene.Status = _externalFrame?.Status ?? "";
            _scene.TitleIcon = _externalFrame?.Icon ?? "";
            _scene.TitleCommandId = _externalFrame?.TitleCommandId ?? "";
            _scene.SettingsButtonVisible = _externalFrame?.ShowSettingsButton ?? true;
            _scene.IconBadges = _externalFrame?.IconBadges ?? new Dictionary<string, WidgetIconBadgeSpec>(StringComparer.OrdinalIgnoreCase);
            // 框架中立字号规格：组件通过 frame.FontScale 声明，宿主只把它映射为「右下入口 + 浮动条」的通用能力。
            // Value 是组件持久值；仅在首次出现或组件值变化时同步到宿主实时倍率，
            // 且拖动浮动条期间不同步（否则组件定时 tick 会把正在拖动的实时值拉回旧值）。
            var fontSpec = _externalFrame?.FontScale;
            _scene.FontScaleSpec = fontSpec;
            if (fontSpec != null)
            {
                double persisted = fontSpec.Value > 0 ? fontSpec.Value
                    : (fontSpec.Default > 0 ? fontSpec.Default : 1.0);
                if (double.IsNaN(_fontScaleSyncedValue) || Math.Abs(persisted - _fontScaleSyncedValue) > 0.0005)
                {
                    _fontScaleSyncedValue = persisted;
                    if (_pressMode != PressMode.FontSlider)
                        _scene.PreviewFontScale = (float)Math.Clamp(persisted, 0.5, 2.2);
                }
            }
            else
            {
                _fontScaleSyncedValue = double.NaN;
                _scene.PreviewFontScale = 1f;
                _scene.FontPopoverVisible = false;
            }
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
            _scene.TitleCommandId = "";
            _scene.SettingsButtonVisible = true;
            _scene.TopLeftIcon = "";
            _scene.TopLeftCmd = "";
            _scene.TopLeftTooltip = "";
            _scene.TopLeftVisible = false;
            _scene.PluginSlots.Clear();
            _scene.TopButtons.Clear();
            _scene.IconBadges = new Dictionary<string, WidgetIconBadgeSpec>(StringComparer.OrdinalIgnoreCase);
            _scene.FontScaleSpec = null;
            _scene.FontPopoverVisible = false;
            _scene.PreviewFontScale = 1f;
            _fontScaleSyncedValue = double.NaN;
        }
        _scene.Metrics = _metrics;
        _scene.Columns = cols;
        _scene.Rows = rows;
        _layoutCols = cols;
        _layoutRows = rows;
        _scene.ExtX = extX;
        _scene.ExtY = extY;
        // 静止布局：帧根 = 元素在画布内的原点（屏坐标 − 画布原点）；显示区/铺格由渲染器按该根叠加 ExtX/ExtY。
        // 元素化后画布不动，只有这个根随托盘移动/缩放改变——所有绘制与命中都相对它。
        _scene.FrameLeft = _curX - CanvasOffsetX;
        _scene.FrameTop = _curY - CanvasOffsetY;
        _scene.PackLeft = -1f;
        _scene.PackTop = -1f;
        _scene.ChromeCenterX = -1f;
        _scene.ChromeCenterY = -1f;
        // 目标网格尺寸用于滚动范围；当前绘制区域使用动画中的实际窗口尺寸（裁剪/背景随之过渡）
        _scene.GridWidth = Math.Max(1, _curW - extX * 2);
        _scene.GridHeight = Math.Max(1, _curH - extY * 2);
        _scene.IconSize = Math.Max(1, iconPx);
        _scene.Width = Math.Max(1, _curW);
        _scene.Height = Math.Max(1, _curH);
        // 传入标题实测宽度：命中框与渲染器实际绘制的阴影框逐像素一致，
        // 否则标题按钮会覆盖整条底部空白区，导致点击非阴影区也打开文件夹。
        float hitTitleW = _renderer?.MeasureTitleWidth(_scene.Title, (float)scale) ?? 0f;
        _chrome = TrayChrome.Compute(_scene.Width, _scene.Height, (float)scale, extX, extY, _scene.GridHeight,
            hitTitleW, _scene.TopButtons.Count, _scene.ChromeCenterX, _scene.ChromeCenterY,
            _scene.ElementLeft, _scene.ElementTop);

        // 内容 = 文件夹条目（不再有内置设置格）；外部组件模式由 WidgetFrame 适配为同构条目
        int prevHover = _scene.HoverIndex;
        List<WidgetSceneItem> items;
        if (_external != null)
        {
            var frameItems = _externalFrame?.Items ?? new List<WidgetFrameItem>();
            Dictionary<string, FolderEntry>? scopeMap = null;
            if (ExternalUsesScope)
            {
                scopeMap = new Dictionary<string, FolderEntry>(StringComparer.Ordinal);
                foreach (var e in _scopeEntries) scopeMap[e.Name] = e;
            }
            var animations = new List<AnimState>(frameItems.Count);
            // 上一帧已累积的动画相位：布局重建（UpdateLayout）会重新构造场景条目，
            // 若不复位相位，每个条目/元素都会从上一次的角度“重新起转”，视觉上就是转到一半又回初始状态。
            var prevAnimPhases = new Dictionary<string, float>(StringComparer.Ordinal);
            foreach (var prev in _scene.Animations)
                if (!string.IsNullOrEmpty(prev.Key)) prevAnimPhases[prev.Key] = prev.Phase;
            items = WidgetSceneBuilder.FromFrameItems(frameItems, scopeMap, prevAnimPhases, animations);
            _scene.Animations = animations;
            _scene.IsEmpty = items.Count == 0;
            string empty = _externalFrame?.EmptyText ?? "";
            _scene.EmptyText = string.IsNullOrWhiteSpace(empty) ? "No items" : empty;
        }
        else
        {
            items = new List<WidgetSceneItem>(_entries.Count);
            foreach (var e in _entries)
            {
                items.Add(new WidgetSceneItem { Name = e.Name, Path = e.FullPath, IsDirectory = e.IsDirectory, Entry = e });
            }
            _scene.IsEmpty = _entries.Count == 0;
            _scene.EmptyText = WidgetFolderScope.Manifest.Text("tray.empty",
                WidgetFolderScope.Manifest?.Ui?.EmptyText ?? "");
        }
        _scene.Items = items;
        // 功能区标准单元格网格：按每个元素声明的 spanCols/spanRows 行优先落位；1×1 时与旧铺格逐项一致
        WidgetSceneBuilder.ApplyGrid(_scene, items);
        _diag.EntryCount = items.Count;

        int total = items.Count;
        // 组件声明了可滚动内容（ScrollMode=content 且 ContentHeight>0）时，走「功能区内容滚动」：
        // 宿主在功能区内平移内容，并把外延区滚动条映射到同一偏移。否则沿用原「网格整格行」滚动。
        float declaredContentH = _externalFrame?.ScrollMode.Equals("content", StringComparison.OrdinalIgnoreCase) == true
            && _externalFrame?.ContentHeight > 0
            ? (float)_externalFrame.ContentHeight : 0f;
        _scene.ContentScroll = declaredContentH > 0f;
        // 内容滚动：以与绘制同源的实测排版高度为准（含字号倍率与换行撑高），
        // 组件声明的 ContentHeight 仅作为启用该模式的标记与兜底；外延滚动条映射到同一偏移。
        _scene.ContentHeight = _scene.ContentScroll
            ? (_renderer?.MeasureContentHeight(_scene, (float)scale) ?? declaredContentH)
            : 0f;
        // 滚动范围按网格实际占用的整格行数（含跨行元素）计算，滚动偏移恒为整格高度
        int rowCount = total == 0 ? 0 : _scene.Grid.TotalRows;
        float contentH = rowCount * cellH;
        // 滚动范围按目标行数计算（而非动画中的临时高度），始终是整格高度，滚动偏移按整格吸附
        _scene.MaxScroll = _scene.ContentScroll
            ? Math.Max(0f, _scene.ContentHeight - _scene.GridHeight)
            : Math.Max(0f, contentH - rows * cellH);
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
        // 格尺寸固定为桌面标准格（静态布局也一致）：不随窗口/动画缩放，避免图标在拖左/上时被挤压位移。
        _scene.AnimCellWidth = _metrics.CellWidth;
        _scene.AnimCellHeight = _metrics.CellHeight;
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

    /// <summary>场景中存在仍在运行的动画（组件声明）时启用低频重绘（33ms ≈ 30fps），否则停表。</summary>
    private void SyncSpinTimer()
    {
        bool active = _scene.HasActiveAnimations;
        if (active && !_spinTimerOn)
        {
            Win32.SetTimer(_hwnd, (UIntPtr)TIMER_SPIN, (uint)AnimClock.IntervalMs, IntPtr.Zero);
            _spinTimerOn = true;
        }
        else if (!active && _spinTimerOn)
        {
            Win32.KillTimer(_hwnd, (UIntPtr)TIMER_SPIN);
            _spinTimerOn = false;
        }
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

    /// <summary>
    /// 方案 B：把「锚定边」写入场景作一等坐标基准（元素化后 FrameLeft/Top 由调用方以上游计算好）。
    /// 元素在画布内的原点 = 屏坐标 − 画布原点，元素尺寸 = 连续窗口尺寸。
    /// 1) 铺格原点按锚定侧贴齐「固定格数 × 标准格」网格 → 已有元素屏幕位置恒定，新空白格落在被拖的左/上侧；
    /// 2) chrome 居中基准取按下时外框中心（屏幕恒定）→ 标题/上按钮组/左区不再以 0.5 速率漂移。
    /// 格数固定为按下时的锚定值，拖动/吸附期不随窗口尺寸反算，彻底消除跨格阶跃与元素重排。
    /// </summary>
    private void ApplyFrameAnchor(int edges, int anchorCols, int anchorRows)
    {
        int extX = WidgetGeometry.ExtX(_metrics);
        int extY = WidgetGeometry.ExtY(_metrics);
        float cw = Math.Max(1, _metrics.CellWidth);
        float ch = Math.Max(1, _metrics.CellHeight);
        float dl = extX, dt = extY;
        float dr = dl + _scene.GridWidth;
        float db = dt + _scene.GridHeight;
        bool anchorRight = (edges & EdgeLeft) != 0;
        bool anchorBottom = (edges & EdgeTop) != 0;
        var (px, py) = WidgetGridLayout.AnchoredPackOrigin(
            dl, dt, dr, db, anchorCols, anchorRows, cw, ch, anchorRight, anchorBottom);
        // 元素化：FrameLeft/Top 由调用方（ApplyFreeGeometry / ApplyAnimatedGeometry）设为元素画布原点；
        // 这里只写铺格原点与 chrome 居中基准（画布内坐标）。
        _scene.PackLeft = _scene.ElementLeft + px;
        _scene.PackTop = _scene.ElementTop + py;
        // 按下时外框中心在屏幕坐标下恒定；换算到画布内 = 屏幕值 − 画布原点。
        float centerX = (_resizeAnchorL + _resizeAnchorR) / 2f - CanvasOffsetX;
        float centerY = (_resizeAnchorT + _resizeAnchorB) / 2f - CanvasOffsetY;
        _scene.ChromeCenterX = anchorRight ? centerX : -1f;
        _scene.ChromeCenterY = anchorBottom ? centerY : -1f;
    }

    /// <summary>
    /// 拖动/动画共用的连续几何场景更新：不重建条目、不调用 UpdateLayout。
    /// 场景基准与 chrome 布局只有这一处实现，拖动与吸附两条路径坐标天然同源。
    /// </summary>
    private void ApplyContinuousGeometry(bool fromDrag)
    {
        _sigDirty = true;
        float scale = (float)_uiScale;
        int extX = WidgetGeometry.ExtX(_metrics);
        int extY = WidgetGeometry.ExtY(_metrics);
        _scene.Scale = scale;
        _scene.ExtX = extX;
        _scene.ExtY = extY;
        _scene.Width = Math.Max(1, _curW);
        _scene.Height = Math.Max(1, _curH);
        _scene.GridWidth = Math.Max(1, _curW - 2 * extX);
        _scene.GridHeight = Math.Max(1, _curH - 2 * extY);
        // 元素化：帧根 = 元素在当前画布内的原点（屏坐标 − 画布原点）。拖动/吸附/移动全路径统一。
        _scene.FrameLeft = _curX - CanvasOffsetX;
        _scene.FrameTop = _curY - CanvasOffsetY;
        // 格数固定为锚定值（拖动期=按下时锚定格，吸附期=目标整格）→ 元素不重排。
        int cols = Math.Max(1, fromDrag ? _resizeAnchorCols : _layoutCols);
        int rows = Math.Max(1, fromDrag ? _resizeAnchorRows : _layoutRows);
        _scene.Columns = cols;
        _scene.Rows = rows;
        if (fromDrag)
        {
            ApplyFrameAnchor(_resizeEdges, cols, rows);
        }
        else if (_snapAnimating)
        {
            // 吸附期：铺格原点按锚定侧贴齐，元素屏幕位置不随窗口收敛而移动。
            ApplyFrameAnchor(_snapAnimEdges, cols, rows);
            // chrome 居中基准：从「锚定中心」按窗口收敛进度插值到「目标常规中心」，避免收敛末帧跳动。
            float wStart = Math.Max(1f, _snapAnimStartW);
            float hStart = Math.Max(1f, _snapAnimStartH);
            float wTarget = Math.Max(1f, _snapAnimTargetR - _snapAnimTargetL);
            float hTarget = Math.Max(1f, _snapAnimTargetB - _snapAnimTargetT);
            float tx = Math.Abs(wStart - wTarget) < 0.5f ? 1f
                : Math.Clamp((wStart - _curW) / (wStart - wTarget), 0f, 1f);
            float ty = Math.Abs(hStart - hTarget) < 0.5f ? 1f
                : Math.Clamp((hStart - _curH) / (hStart - hTarget), 0f, 1f);
            // 目标常规中心（画布坐标）= 目标左/上 + 目标尺寸/2 − 画布原点
            float targetCx = _snapAnimTargetL + wTarget / 2f - CanvasOffsetX;
            float targetCy = _snapAnimTargetT + hTarget / 2f - CanvasOffsetY;
            if (_scene.ChromeCenterX >= 0f)
                _scene.ChromeCenterX += (targetCx - _scene.ChromeCenterX) * tx;
            if (_scene.ChromeCenterY >= 0f)
                _scene.ChromeCenterY += (targetCy - _scene.ChromeCenterY) * ty;
        }
        else
        {
            _scene.PackLeft = -1f;
            _scene.PackTop = -1f;
            _scene.ChromeCenterX = -1f;
            _scene.ChromeCenterY = -1f;
        }
        _scene.AnimCellWidth = _metrics.CellWidth;
        _scene.AnimCellHeight = _metrics.CellHeight;
        _scene.ScrollOffset = _scrollAnimating
            ? Math.Clamp(_scene.ScrollOffset, 0f, _scene.MaxScroll)
            : SnapScroll(_scene.ScrollOffset);
        float hitTitleW = _renderer?.MeasureTitleWidth(_scene.Title, scale) ?? 0f;
        _chrome = TrayChrome.Compute(_scene.Width, _scene.Height, scale, extX, extY, _scene.GridHeight,
            hitTitleW, _scene.TopButtons.Count, _scene.ChromeCenterX, _scene.ChromeCenterY,
            _scene.ElementLeft, _scene.ElementTop);
        _diag.X = _curX;
        _diag.Y = _curY;
        _diag.Width = _curW;
        _diag.Height = _curH;
        SyncWindowRegion();   // 拖动/吸附/动画期：区域随元素矩形实时更新
    }

    /// <summary>自由缩放拖动期调用（格数取按下时锚定值）。</summary>
    private void ApplyFreeGeometry() => ApplyContinuousGeometry(fromDrag: true);

    /// <summary>移动/吸附动画期调用（格数取当前布局整格值）。</summary>
    private void ApplyAnimatedGeometry() => ApplyContinuousGeometry(fromDrag: false);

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
            // 元素化：窗口全屏固定，位置/尺寸动画只是同一画布内的元素矩形连续变化；
            // 无 SetWindowPos、无窗口裁剪，不再需要「先画后扩/先裁后画」顺序。
            ApplyAnimatedGeometry();
            RenderNow(sizeChanged ? "anim" : "anim-move");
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
          .Append('|').Append(_scene.GridPackLeft.ToString("0.#")).Append(',').Append(_scene.GridPackTop.ToString("0.#"))
          .Append(',').Append(_scene.DisplayLeft.ToString("0.#")).Append(',').Append(_scene.DisplayTop.ToString("0.#"))
          .Append(',').Append(_scene.ChromeCenterX.ToString("0.#")).Append(',').Append(_scene.ChromeCenterY.ToString("0.#"))
          .Append('|').Append(_scene.IconSize)
          .Append('|').Append(_isLight ? 'L' : 'D')
          .Append('|').Append(_scene.AccentR).Append('.').Append(_scene.AccentG).Append('.').Append(_scene.AccentB)
          .Append('|').Append(Math.Round(_scene.ScrollOffset)).Append('|').Append(_scene.MaxScroll > 0.5f ? _scene.MaxScroll.ToString("0") : "0")
          .Append('|').Append(_scene.ContentScroll ? 1 : 0).Append(',').Append(_scene.ContentHeight.ToString("0"))
          .Append('|').Append(_scene.IsEmpty ? 1 : 0).Append('|').Append(_scene.EmptyText)
          .Append('|').Append(_scene.Title).Append('|').Append(_scene.Status).Append('|').Append(_scene.TitleIcon)
          .Append('|').Append(_scene.TitleCommandId)
          .Append('|').Append(_scene.SettingsButtonVisible ? 1 : 0)
          .Append('|').Append(_scene.TopLeftVisible ? 1 : 0).Append('|').Append(_scene.TopLeftIcon).Append('|').Append(_scene.TopLeftCmd)
          .Append('|').Append(_scene.Items.Count)
          // 交互状态必须纳入签名：否则鼠标移动/悬停变化时签名不变，空闲降载会把这一帧
          // 直接跳过，表现为 tooltip 与高光框不随鼠标更新。
          .Append('|').Append(_scene.HoverIndex).Append(',').Append(_scene.HoverButton)
          .Append(',').Append(_scene.PointerX).Append(',').Append(_scene.PointerY)
          .Append(',').Append(_scene.SelectedIndex).Append(',').Append(_scene.PressedButton)
          .Append(',').Append(_scene.DragFromIndex).Append(',').Append(_scene.DragToIndex)
          // 字号浮动条状态必须纳入签名：拖动实时倍率 / 浮层展开都会改变画面，
          // 否则空闲降载会跳过这一帧，浮动条不出现、拖拉不跟手。
          .Append('|').Append(_scene.PreviewFontScale.ToString("0.###", CultureInfo.InvariantCulture))
          .Append('|').Append(_scene.FontPopoverVisible ? 1 : 0)
          .Append('|').Append(_toastText).Append(':').Append(_toastOpacity.ToString("0.##", CultureInfo.InvariantCulture))
          .Append('|').Append(_scene.FontScaleSpec != null
              ? _scene.FontScaleSpec.Value.ToString("0.###", CultureInfo.InvariantCulture) + ','
                + _scene.FontScaleSpec.Default.ToString("0.###", CultureInfo.InvariantCulture) + ','
                + _scene.FontScaleSpec.CommandId + ',' + _scene.FontScaleSpec.Label
              : "-");
        foreach (var kv in _scene.IconBadges) sb.Append('|').Append(kv.Key).Append(':').Append(kv.Value.Glyph).Append(':').Append(kv.Value.Text);
        foreach (var kv in _scene.PluginSlots) sb.Append('|').Append(kv.Key).Append(':').Append(kv.Value.Icon).Append(':').Append(kv.Value.CommandId);
        for (int t = 0; t < _scene.TopButtons.Count; t++) sb.Append('|').Append(_scene.TopButtons[t].Icon).Append(':').Append(_scene.TopButtons[t].CommandId);
        for (int i = 0; i < _scene.Items.Count && i < f.Items.Count; i++)
        {
            var it = _scene.Items[i];
            var fi = f.Items[i];
            sb.Append('|').Append(it.Name).Append('~').Append(it.SubText).Append('~').Append(it.IconKey)
              .Append('~').Append(it.Iconless ? 1 : 0).Append('~').Append(it.Anim).Append('~').Append(it.AnimId)
              .Append('~').Append(it.SpanCols).Append('x').Append(it.SpanRows).Append('~').Append(it.CellAnchor)
              .Append('~').Append(fi.Value.ToString("0.###"));
            if (it.Elements is { Count: > 0 } itEls)
                foreach (var e in itEls)
                    sb.Append('~').Append(e.Text).Append(',').Append(e.SubText).Append(',').Append(e.Icon)
                      .Append(',').Append(e.Value.ToString("0.###")).Append(',').Append(e.Anim).Append(',').Append(e.AnimId)
                      .Append(',').Append(e.X.ToString("0.##")).Append(',').Append(e.Y.ToString("0.##"))
                      .Append(',').Append(e.W.ToString("0.##")).Append(',').Append(e.H.ToString("0.##"))
                      .Append(',').Append(e.CommandId).Append(',').Append(e.IconOnly ? 1 : 0)
                      .Append(',').Append(e.Fractional ? 1 : 0).Append(',').Append(e.CellAnchor)
                      .Append(',').Append(e.FontScale.ToString("0.##"))
                      .Append(',').Append(e.Block ?? "").Append(',').Append(e.Level)
                      .Append(',').Append(e.TextStyles?.Count ?? 0)
                      .Append(',').Append(e.ListRowHeight.ToString("0.##"))
                      .Append(',').Append(e.TextOverflow);
            sb.Append('~').Append(_renderer != null && _renderer.HasBitmap(it.CoverPath.Length > 0 ? it.CoverPath : it.Path) ? 1 : 0);
        }
        return sb.ToString();
    }

    private void RenderNow(string reason)
    {
        if (_renderer == null || _disposed) return;
        try
        {
            // 区域同步先于绘制与空闲降载判断，并在 Present 之前提交：
            // 低刷新率下几何已变但帧签名未变而 skip 时，窗口区域仍与本帧画布一致，裁剪不跟手。
            // SyncWindowRegion 内 sameBox 快速返回，逐帧调用开销可忽略。
            SyncWindowRegion();
            // 滚动动画期间保留中间偏移（结束后精确停在整格目标）；静止时保证整格对齐
            _scene.ScrollOffset = _scrollAnimating
                ? Math.Clamp(_scene.ScrollOffset, 0f, _scene.MaxScroll)
                : SnapScroll(_scene.ScrollOffset);
            // 空闲降载：外部组件帧与全部交互/布局状态均未变化，且无动画/旋转时跳过本帧绘制与 DComp 提交。
            // 交互/主题/尺寸/滚动等会改变签名的状态无需依赖 _renderDirty；_renderDirty 仅用于强制补一帧。
            bool skip = false;
            // 签名按需重建：仅在帧内容/交互/布局状态变更（_sigDirty）后才重新拼串，
            // 避免空闲 tick、悬停动画与拖动帧每帧格式化整份场景。
            string currentSig = "";
            if (_external != null && _externalFrame != null
                && !_sigDirty
                && !_renderDirty && !_animating && !_snapAnimating && !_scrollAnimating && !_spinTimerOn
                && _pressMode == PressMode.None
                && !_resizeDragging
                && !(_renderer.HoverAnimating))
            {
                skip = _externalFrameSignature.Length > 0;
            }
            else
            {
                currentSig = _external != null && _externalFrame != null ? BuildExternalSignature() : "";
                if (currentSig.Length > 0 && currentSig == _externalFrameSignature
                    && !_renderDirty && !_animating && !_snapAnimating && !_scrollAnimating && !_spinTimerOn
                    && _pressMode == PressMode.None && !_resizeDragging && !(_renderer.HoverAnimating))
                {
                    _sigDirty = false;
                    skip = true;
                }
            }
            if (skip) return;
            _sigDirty = false;
            _renderDirty = false;
            _externalFrameSignature = currentSig;
            _renderer.Draw(_scene);
            SyncHoverTimer(_renderer.HoverAnimating);
            // 以本帧实际绘制所用的工具区布局（含标题实测宽度）作为命中检测唯一来源，
            // 保证「仅点击阴影遮罩区域才打开文件夹」不会因首帧测量时机或尺寸动画产生偏差。
            _chrome = _renderer.Chrome;
            _diag.RenderCount = _renderer.RenderCount;
            _diag.AvgRenderMs = _renderer.RenderCount > 0 ? Math.Round(_renderer.RenderMsTotal / _renderer.RenderCount, 2) : 0;
            // 区域已在 Present 之前同步（见本方法开头），此处不再二次提交，
            // 避免与刚提交的 DComp 帧产生节拍错位。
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
        _coverKeys.Clear();
        _renderer?.ClearIcons();
        if (_selectedPath.Length > 0 && !_entries.Exists(e => string.Equals(e.FullPath, _selectedPath, StringComparison.OrdinalIgnoreCase)))
        {
            _selectedPath = "";
        }
        UpdateLayout();
        RequestVisibleIcons();
    }

    /// <summary>外部组件内容刷新：从组件取一帧数据并重建场景（不触碰文件夹/图标语义）。</summary>
    private void RefreshExternal()
    {
        if (_external == null) return;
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
            if (frame != null) { _externalFrame = frame; _sigDirty = true; }
        }
        catch (Exception ex)
        {
            _diag.Errors.Add("widget-frame: " + ex.Message);
        }
        UpdateLayout();
        // 封面键已更新：释放不再被当前帧引用的内存封面字节与位图（切歌/换应用后旧封面退出）
        ReleaseStaleCovers();
        RequestVisibleIcons();
        // 注意：这里不置 _renderDirty —— 每 tick 都强制重绘会抵消空闲降载；
        // 帧内容变化只置 _sigDirty：RenderNow 重建签名与上一份比较，相同则仍跳过绘制与 DComp 提交。
    }

    /// <summary>外部组件定时刷新（由 descriptor.IntervalMs 与 Timer 能力位裁决）。</summary>
    private void StartExternalTimer()
    {
        if (_external == null) return;
        int interval = _external.Descriptor.IntervalMs;
        if (interval <= 0) return;
        Win32.SetTimer(_hwnd, (UIntPtr)TIMER_WIDGET, (uint)Math.Clamp(interval, 250, 3_600_000), IntPtr.Zero);
        Log($"widget-timer:{interval}ms");
    }

    private void RefreshContent()
    {
        if (_external != null) RefreshExternal();
        else RefreshFolder();
    }

    /// <summary>外部组件条目点击：优先回传命中的可交互元素 CommandId，否则回退条目 CommandId。</summary>
    private void InvokeWidgetItem(int index, float canvasX = -1f, float canvasY = -1f)
    {
        if (_external == null || index < 0 || index >= _scene.Items.Count) return;
        string? elementCmd = canvasX >= 0f ? _renderer?.HitElementCommand(index, canvasX, canvasY) : null;
        InvokeWidgetCommand(!string.IsNullOrWhiteSpace(elementCmd) ? elementCmd : _scene.Items[index].CommandId);
    }

    /// <summary>向外部组件回传交互命令（display-list 条目与 canvas 热点共用；能力门要求 Interact）。</summary>
    private void InvokeWidgetCommand(string commandId) => InvokeWidgetCommand(commandId, "");

    private void InvokeWidgetCommand(string commandId, string args)
    {
        if (_external == null || string.IsNullOrWhiteSpace(commandId)) return;
        try
        {
            var result = _external.Invoke(new WidgetCommand { Id = commandId, Args = args });
            Log($"widget-invoke: {commandId} handled={result.Handled}");
            if (result.Handled && !string.IsNullOrWhiteSpace(result.Message)) StartToast(result.Message);
        }
        catch (Exception ex)
        {
            _diag.Errors.Add("widget-invoke: " + ex.Message);
        }
        RefreshExternal();
        RenderNow("widget-invoke");
    }

    /// <summary>命令反馈浮窗：停留 1 秒后 250ms 淡出消失（内容来自 WidgetResult.Message）。</summary>
    private void StartToast(string text)
    {
        _toastText = text;
        _toastOpacity = 1f;
        _toastStartMs = Environment.TickCount64;
        _renderer?.SetToast(_toastText, _toastOpacity);
        Win32.SetTimer(_hwnd, (UIntPtr)TIMER_TOAST, 30, IntPtr.Zero);
        RenderNow("toast-start");
    }

    private string ReadClipboardText()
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
        float viewTop = _scene.DisplayTop;
        float viewBottom = _scene.DisplayBottom;
        var grid = _scene.EnsureGrid();
        for (int i = 0; i < grid.Placements.Count; i++)
        {
            var p = grid.Placements[i];
            if (p.Index < 0 || p.Index >= total) continue;
            // 按元素所占单元格行范围判断是否进入视口（支持跨行元素）；与渲染同源的铺格原点
            float top = _scene.GridPackTop + p.Row * cellH - _scene.ScrollOffset;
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

    /// <summary>音视频封面：key 为内存封面内容键（"mem:…"）或历史文件路径。
    /// 内存封面直接由字节解码（不落盘）；无内存字节时退回 Shell 缩略图管线（兼容无封面缓存写入的插件）。
    /// size 由所占单元格矩形推导；格变大时以更大尺寸重新加载，保证放大后的封面清晰。</summary>
    private void RequestCoverIcon(string key, int size)
    {
        if (_failed.Contains(key)) return;
        if (_coverSizes.TryGetValue(key, out int loaded) && loaded >= size) return;
        _coverSizes[key] = size;
        _requested.Remove(key);
        _diag.IconsRequested++;
        byte[]? coverBytes = key.StartsWith("mem:", StringComparison.OrdinalIgnoreCase)
            ? WidgetBlobStore.Get(_args.Id, key) : null;
        if (coverBytes != null)
        {
            _coverKeys.Add(key);
            _iconLoader.EnqueueMemoryCover(key, Math.Max(1, size), coverBytes, OnIconLoaded);
            return;
        }
        _iconLoader.Enqueue(key, Math.Max(1, size), ShellImageKind.ThumbnailOnly, false, OnIconLoaded);
    }

    /// <summary>释放不再被当前帧引用的封面内存字节与位图（切换媒体/封面变化时调用，只清理封面，不动文件夹图标）。</summary>
    private void ReleaseStaleCovers()
    {
        var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _scene.Items)
            if (item.CoverPath.Length > 0) live.Add(item.CoverPath);
        WidgetBlobStore.RetainOnly(_args.Id, live);
        if (_coverKeys.Count == 0) return;
        foreach (var key in _coverKeys.ToArray())
        {
            if (live.Contains(key)) continue;
            _coverKeys.Remove(key);
            _coverSizes.Remove(key);
            _failed.Remove(key);
            _requested.Remove(key);
            _renderer?.RemoveIcon(key);
        }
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
                if (update.Path.StartsWith("mem:", StringComparison.OrdinalIgnoreCase)
                    || _coverKeys.Contains(update.Path))
                {
                    // 内存封面字节解码失败：不再重试，也不回退 Shell（避免把内容键当文件路径查询）
                    _failed.Add(update.Path);
                    continue;
                }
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
            _sigDirty = true;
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
        // 拖拽诊断：resize-*/anim-*/geometry 事件同时落盘 host.log（其余高频日志不落盘，避免刷屏）
        if (DesktopPallet.Core.ConfigPaths.HostLogEnabled
            && (evt.StartsWith("resize-", StringComparison.Ordinal) || evt.StartsWith("free-", StringComparison.Ordinal)
                || evt.StartsWith("anim-", StringComparison.Ordinal) || evt == "drag-start" || evt.StartsWith("drag-end", StringComparison.Ordinal)))
        {
            try
            {
                File.AppendAllText(DesktopPallet.Core.ConfigPaths.HostLogFile,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{_args.Id}] {evt}{Environment.NewLine}");
            }
            catch { }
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
            // 元素化：窗口是全屏画布，落点判定必须用「元素矩形」（屏坐标），不是窗口矩形。
            if (pt.X >= w._curX && pt.X < w._curX + w._curW && pt.Y >= w._curY && pt.Y < w._curY + w._curH)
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
        // 元素化：窗口 = 全屏透明画布。只有托盘元素矩形内的像素属于本窗口；其余区域必须返回
        // HTTRANSPARENT，让点击穿透到桌面/下层窗口（否则全屏画布会吞掉整个桌面的鼠标输入）。
        if (msg == Win32.WM_NCHITTEST)
        {
            long v = lParam.ToInt64();
            int sx = (short)(v & 0xFFFF), sy = (short)((v >> 16) & 0xFFFF);
            int ex0 = _curX, ey0 = _curY;
            if (sx >= ex0 && sx < ex0 + _curW && sy >= ey0 && sy < ey0 + _curH)
                return new IntPtr(Win32.HTCLIENT);
            return new IntPtr(Win32.HTTRANSPARENT);
        }

        // 壳消息（MOUSELEAVE；托盘不接管 NC）由 ShellWindow 统一处理。
        var shellResult = HandleShellMessage(hWnd, msg, wParam, lParam, out bool shellHandled);
        if (shellHandled) return shellResult;

        // 字号浮动条「失焦收起」（双触发之二）：窗口停用 / 失去焦点时关闭浮层。
        // 托盘窗口带 WS_EX_NOACTIVATE，最可靠的失焦信号是 WM_MOUSELEAVE → OnPointerLeave；
        // 这里补齐 WM_ACTIVATE(WA_INACTIVE) / WM_KILLFOCUS，覆盖系统激活变化。
        // 不拦截 WM_CAPTURECHANGED：ReleaseCapture 会同步回送该消息，会误把松手当成失焦。
        if (_scene.FontPopoverVisible && _pressMode != PressMode.FontSlider
            && (msg == Win32.WM_KILLFOCUS
                || (msg == Win32.WM_ACTIVATE && (wParam.ToInt64() & 0xFFFF) == 0)))
        {
            CloseFontPopover("blur");
        }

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
                    // 通用动画时钟：按组件声明的速率推进各动画相位；无活动动画时停表
                    AnimClock.Step(_scene.Animations);
                    RenderNow("anim-tick");
                }
                else if (id == TIMER_TOAST)
                {
                    double elapsed = Environment.TickCount64 - _toastStartMs;
                    if (elapsed >= ToastHoldMs + ToastFadeMs)
                    {
                        Win32.KillTimer(_hwnd, (UIntPtr)TIMER_TOAST);
                        _toastText = "";
                        _toastOpacity = 0f;
                        _renderer?.SetToast("", 0f);
                        RenderNow("toast-end");
                    }
                    else
                    {
                        _toastOpacity = elapsed <= ToastHoldMs
                            ? 1f
                            : (float)(1.0 - (elapsed - ToastHoldMs) / ToastFadeMs);
                        _renderer?.SetToast(_toastText, _toastOpacity);
                        RenderNow("toast-tick");
                    }
                }
                return IntPtr.Zero;
            }
            case Win32.WM_CAPTURECHANGED:
                if (_pressMode != PressMode.None)
                {
                    // lParam = 新的捕获窗口。若仍是本窗口（自消息：重复 SetCapture 触发），
                    // 说明捕获并没有被别的窗口抢走，按压应当继续，不能取消。
                    if (lParam != _hwnd)
                    {
                        FinalizePress(skipReleaseCapture: true);
                    }
                }
                return IntPtr.Zero;
            case Win32.WM_SETCURSOR:
            {
                // 客户区：按当前悬停位置返回系统调整大小双箭头（边缘水平/垂直，四角对角箭头）
                if ((lParam.ToInt64() & 0xFFFF) == 1)
                {
                    Win32.GetCursorPos(out var pt);
                    Win32.ScreenToClient(_hwnd, ref pt);
                    // ScreenToClient 得到的是画布坐标；CursorForClient 按元素内坐标判定，需换算。
                    var (cex, cey) = CanvasToElem(pt.X, pt.Y);
                    Win32.SetCursor(CursorForClient(cex, cey));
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

    /// <summary>客户区坐标（= 画布像素坐标）→ 元素内坐标（减去元素在画布内的原点）。</summary>
    private (int x, int y) CanvasToElem(int cx, int cy) => (cx - (int)Math.Round(_scene.ElementLeft), cy - (int)Math.Round(_scene.ElementTop));

    /// <summary>元素内坐标 → 画布坐标（加回元素在画布内的原点）。</summary>
    private (int x, int y) ElemToCanvas(int x, int y) => (x + (int)Math.Round(_scene.ElementLeft), y + (int)Math.Round(_scene.ElementTop));

    /// <summary>
    /// 条目命中：入参必须是「画布坐标」（与渲染登记同源）。元素内坐标的调用方须先经 ElemToCanvas 换算。
    /// 统一按 DisplayList 的 TrayItem 条目查表；矩形、铺格原点与外部组件纯展示过滤均由 WidgetRenderer.Draw 登记时同源处理。
    /// </summary>
    private int HitTestItem(int x, int y)
    {
        if (_renderer == null) return -1;
        if (x < _scene.DisplayLeft || y < _scene.DisplayTop
            || x >= _scene.DisplayRight || y >= _scene.DisplayBottom) return -1;
        int id = _renderer.Display.Hit(x, y, DisplayEntryKind.TrayItem);
        if (id < DisplayIds.TrayItemBase) return -1;
        int index = id - DisplayIds.TrayItemBase;
        return index >= 0 && index < _scene.Items.Count ? index : -1;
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

    /// <summary>按元素内坐标返回系统光标：可编辑文本区为 I 型插入光标，其余按边缘/箭头。</summary>
    private IntPtr CursorForClient(int x, int y)
    {
        if (_pressMode == PressMode.ResizeTray) return CursorForEdges(_resizeEdges);
        int edges = HitResizeEdges(x, y);
        if (edges != 0) return CursorForEdges(edges);
        if (_renderer != null && _external != null)
        {
            var (cx, cy) = ElemToCanvas(x, y);
            int hit = HitTestItem(cx, cy);
        }
        return CursorArrow;
    }

    // ---- ShellWindow 外延壳契约 ----
    // 托盘保留 WS_THICKFRAME 系统边框命中（四边/四角按整格缩放），不接管 NC 消息。
    protected override bool UsesShellChrome => false;
    protected override System.Drawing.RectangleF ContentRect => _scene.DisplayRect;
    protected override System.Drawing.RectangleF CloseButtonRect => _chrome.Close;
    protected override float CaptionHeight => WidgetGeometry.ExtY(_metrics);
    protected override ChromeLayout CurrentChrome => _chrome;

    /// <summary>
    /// 元素化：chrome 命中用元素内坐标（x/y 相对元素原点），而 DisplayList 条目为画布坐标。
    /// 覆盖基类外壳命中，统一按 DisplayList 的 Button 条目查表（交互过滤已在 WidgetRenderer.Draw 登记时同源完成）。
    /// </summary>
    protected override int HitChromeButton(int x, int y)
    {
        if (_renderer == null) return TrayButton.None;
        var (cx, cy) = ElemToCanvas(x, y);
        int id = _renderer.Display.Hit(cx, cy, DisplayEntryKind.Button,
            DisplayIds.ButtonBase, DisplayIds.ManagerComponentBase - 1);
        if (id < DisplayIds.ButtonBase) return TrayButton.None;
        return FilterChromeButton(id - DisplayIds.ButtonBase);
    }

    /// <summary>
    /// 外框按钮命中过滤；左上角槽位仅在 widget 声明显示且带命令时参与命中；
    /// 外部组件标题仅在其声明了非空 TitleCommandId 时参与命中（无效果位置不做交互、不显示悬停反馈）。
    /// </summary>
    protected override int FilterChromeButton(int btn)
    {
        if (btn == TrayButton.TopLeft && (!_scene.TopLeftVisible || string.IsNullOrWhiteSpace(_scene.TopLeftCmd)))
            return TrayButton.None;
        if ((btn == TrayButton.Top || btn == TrayButton.BottomRight || btn == TrayButton.Left || btn == TrayButton.Right)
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
        // 宿主通用字号入口：仅在组件声明 frame.FontScale 时参与命中（与渲染端 ChromeButtonEnabled 同源）。
        if (btn == TrayButton.FontScale && _scene.FontScaleSpec == null)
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
        // 失焦收起：指针离开托盘即关闭字号浮动条（拖动轨道期间不收起）。
        bool popoverClosed = _scene.FontPopoverVisible && _pressMode != PressMode.FontSlider;
        if (popoverClosed) _scene.FontPopoverVisible = false;
        // 光晕随光标消失：即使此前未命中任何项，也需重绘清除最后一帧光晕
        if (hadPointer || popoverClosed) RenderNow("hover-leave");
    }

    private bool HitScrollbar(int x, int y)
    {
        if (_renderer == null || _scene.MaxScroll <= 0.5f) return false;
        var (cx, cy) = ElemToCanvas(x, y);
        return _renderer.Display.Hit(cx, cy, DisplayEntryKind.Scrollbar) == DisplayIds.TrayScrollbar;
    }

    /// <summary>
    /// 滚动规则（Core 图形规则）：滚动偏移始终是单元格高度的整数倍，每次滚动固定一个整格，
    /// 保证视口内单元格完整且与桌面网格对齐。
    /// </summary>
    private float SnapScroll(float offset)
    {
        float max = _scene.MaxScroll;
        if (max <= 0f) return 0f;
        // 内容滚动：连续像素偏移（内容区自行定位），不对齐整格
        if (_scene.ContentScroll) return Math.Clamp(offset, 0f, max);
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
        _resizeDragging = true;
        _dragMoved = false;
        _resizeStartCols = _args.Columns;
        _resizeStartRows = _args.Rows;
        _resizeFreeCols = _args.Columns;
        _resizeFreeRows = _args.Rows;
        Win32.GetCursorPos(out _pressCursor);
        // 元素化：窗口是固定全屏画布，按下快照取「托盘元素」的当前矩形（屏坐标），不是窗口矩形。
        _pressStartRect = new Win32.RECT { Left = _curX, Top = _curY, Right = _curX + _curW, Bottom = _curY + _curH };
        // 四角坐标快照：按下时的外框四条边（屏幕像素）与整格行列；拖动期间只有被拖边变化。
        _resizeAnchorL = _pressStartRect.Left;
        _resizeAnchorT = _pressStartRect.Top;
        _resizeAnchorR = _pressStartRect.Right;
        _resizeAnchorB = _pressStartRect.Bottom;
        _resizeAnchorCols = _args.Columns;
        _resizeAnchorRows = _args.Rows;
        Win32.SetCursor(CursorForEdges(_resizeEdges));
        // 注意：SetCapture 返回的是「此前持有捕获的窗口句柄」而非成功标志（NULL 表示此前无人持有）。
        Win32.SetCapture(_hwnd);
        Log($"resize-start: edges={edges} cols={_resizeStartCols} rows={_resizeStartRows}");
    }

    /// <summary>收起字号浮动条（双触发之一：点击外部 / 失焦）。返回是否真的发生了收起。</summary>
    private bool CloseFontPopover(string reason)
    {
        if (!_scene.FontPopoverVisible) return false;
        _scene.FontPopoverVisible = false;
        _sigDirty = true;
        _renderDirty = true;
        Log($"font-popover-close: {reason}");
        RenderNow("font-popover-close");
        return true;
    }

    /// <summary>按画布 X 把浮动条轨道位置映射为实时字号倍率（与 DrawFontPopover 的 knob 计算严格互逆）。
    /// FontPopoverLayout 全部为画布坐标，与 ClientXY(lParam) 同源，无需二次换算。</summary>
    private void ApplyFontScaleFromTrack(float canvasX)
    {
        var spec = _scene.FontScaleSpec;
        if (spec == null) return;
        var pop = _renderer?.FontPopover ?? FontPopoverLayout.Empty;
        if (pop.Track.Width <= 1f) return;
        double min = spec.Min, max = spec.Max;
        if (max - min < 0.0001) { min = spec.Value - 0.2; max = spec.Value + 0.2; }
        float t = Math.Clamp((canvasX - pop.Track.X) / pop.Track.Width, 0f, 1f);
        float v = (float)(min + t * (max - min));
        if (Math.Abs(v - _scene.PreviewFontScale) < 0.0005f) return;
        _scene.PreviewFontScale = v;
        _sigDirty = true;
        _renderDirty = true;
        RenderNow("font-slider");
    }

    /// <summary>把当前实时倍率按 CommandId 回传给组件持久化（每实例隔离）。</summary>
    private void CommitFontScale()
    {
        var spec = _scene.FontScaleSpec;
        if (spec == null) return;
        if (string.IsNullOrWhiteSpace(spec.CommandId))
        {
            RenderNow("font-slider-end");
            return;
        }
        string val = _scene.PreviewFontScale.ToString("0.###", CultureInfo.InvariantCulture);
        // 组件下一帧的 Value 即本次提交值：预先记录，避免 UpdateLayout 再触发一次同值同步。
        _fontScaleSyncedValue = _scene.PreviewFontScale;
        Log($"font-scale-commit: {val}");
        InvokeWidgetCommand(spec.CommandId, val);
    }

    /// <summary>复位到组件声明的 Default，并即时持久化（浮动条保持展开）。</summary>
    private void ResetFontScale()
    {
        var spec = _scene.FontScaleSpec;
        if (spec == null) return;
        double baseline = spec.Default > 0 ? spec.Default : (spec.Value > 0 ? spec.Value : 1.0);
        float v = (float)Math.Clamp(baseline, 0.5, 2.2);
        _scene.PreviewFontScale = v;
        _sigDirty = true;
        _renderDirty = true;
        Log($"font-scale-reset: {v:0.###}");
        RenderNow("font-reset");
        CommitFontScale();
    }

    private void OnLButtonDown(IntPtr lParam)
    {
        var (cx, cy) = ClientXY(lParam);       // 画布坐标（= 屏幕 − 画布原点）
        var (x, y) = CanvasToElem(cx, cy);     // 命中用元素内坐标（与绘制相对同一原点）

        // 字号浮动条优先命中：面板/轨道/复位均在画布坐标，与 _renderer.FontPopover 同源。
        // 放在 resize 边缘与 chrome 命中之前，避免贴右下的面板被边缘缩放或插件槽位抢走。
        var pop = _renderer?.FontPopover ?? FontPopoverLayout.Empty;
        if (pop.Visible && _scene.FontPopoverVisible)
        {
            if (pop.Track.Contains(cx, cy))
            {
                _pressMode = PressMode.FontSlider;
                _dragMoved = false;
                Win32.GetCursorPos(out _pressCursor);
                Win32.SetCapture(_hwnd);
                ApplyFontScaleFromTrack(cx);
                return;
            }
            if (pop.Reset.Contains(cx, cy))
            {
                ResetFontScale();
                return;
            }
            if (pop.Panel.Contains(cx, cy)) return;   // 面板内空白：保持展开，消费本次点击
            // 点击外部：双触发收起之一，收起后本次点击不再向下传递（light dismiss）。
            CloseFontPopover("click-outside");
            return;
        }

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
            // 元素内坐标 → 画布坐标（_chrome 为画布坐标），再换算滚动比例
            int canvasY = (int)Math.Round(_scene.ElementTop) + y;
            SetScrollFromTrack(Math.Clamp((canvasY - track.Y) / Math.Max(1f, track.Height), 0f, 1f));
            return;
        }

        var (hx, hy) = ElemToCanvas(x, y);
        int index = HitTestItem(hx, hy);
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
        // 元素化：窗口全屏固定，移动快照取元素当前矩形（屏坐标）。
        _pressStartRect = new Win32.RECT { Left = _curX, Top = _curY, Right = _curX + _curW, Bottom = _curY + _curH };
        Win32.SetCapture(_hwnd);
    }

    private void OnMouseMove(IntPtr lParam)
    {
        // 元素化：客户区坐标 = 画布坐标；x/y 为元素内坐标（命中/chrome/排序用），
        // 指针光晕与 tooltip 用画布坐标（px/py），与渲染器同一坐标系。
        var (cx, cy) = ClientXY(lParam);
        var (x, y) = CanvasToElem(cx, cy);

        if (_pressMode != PressMode.None)
        {
            // 左键已松开（例如丢失 WM_LBUTTONUP）：结束本次按压
            if ((Win32.GetAsyncKeyState(0x01) & 0x8000) == 0)
            {
                // 左键已松开（例如丢失 WM_LBUTTONUP）：结束本次按压。
                // 此时捕获仍在本窗口（是我们自己 SetCapture 得到的），必须主动释放；
                // 若传 skipReleaseCapture: true 会泄漏捕获 → 下次按下 SetCapture 重复触发
                // WM_CAPTURECHANGED(lParam=自己) → 把有效按压误判为“被抢走”而取消（无响应）。
                FinalizePress(skipReleaseCapture: false);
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
                            // 元素化：窗口全屏固定，移动 = 改画布内元素原点并重绘同一张画布（跟手）。
                            ApplyAnimatedGeometry();
                            RenderNow("move-drag");
                        }
                        Win32.SetCursor(CursorArrow);
                    }
                    return;

                case PressMode.ResizeTray:
                    if (!_dragMoved && Math.Abs(dx) < 2 && Math.Abs(dy) < 2) return;
                    _dragMoved = true;
                    Win32.SetCursor(CursorForEdges(_resizeEdges));
                    ApplyFreeResizeFromDrag(dx, dy);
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
                        var (tx, ty) = ElemToCanvas(x, y);
                        int to = HitTestItem(tx, ty);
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
                    SetScrollFromTrack(Math.Clamp((cx - track.X) / Math.Max(1f, track.Height), 0f, 1f));
                    return;

                case PressMode.FontSlider:
                    // 画布坐标直入：轨道矩形本身是画布坐标，与登记/绘制同源，实时重绘预览字号。
                    ApplyFontScaleFromTrack(cx);
                    return;
            }
        }

        // 普通悬停
        int hb = HitChromeButton(x, y);
        var (hvx, hvy) = ElemToCanvas(x, y);
        int hi = HitTestItem(hvx, hvy);
        bool hoverChanged = hb != _scene.HoverButton || hi != _scene.HoverIndex;
        bool pointerMoved = _scene.PointerX != cx || _scene.PointerY != cy;
        if (hoverChanged)
        {
            _scene.HoverButton = hb;
            _scene.HoverIndex = hi;
        }
        // 指针/tooltip 用画布坐标（渲染器 O(1) 直接使用）；命中坐标是元素内坐标。
        _scene.PointerX = cx;
        _scene.PointerY = cy;
        // 鼠标光晕以光标为中心，需随每次移动重绘；tooltip 同样锚定光标
        if (hoverChanged || pointerMoved)
        {
            RenderNow("hover");
        }

        EnsureMouseLeaveTracking(_hwnd);
        Win32.SetCursor(CursorForClient(x, y));
    }

    /// <summary>
    /// 拖动期自由缩放：被拖边连续跟手、锚定边固定，窗口矩形直接取连续值（仅改变窗口几何与
    /// 场景的裁剪尺寸）。**不调用 UpdateLayout**：避免组件用拖动态行列回写布局导致状态错乱；
    /// 行列计数由连续尺寸取整后写入 _resizeFreeCols/_resizeFreeRows，仅用于本帧渲染。
    /// 拖左/上只改 L/T（锚定 R/B），拖右/下只改 R/B（锚定 L/T）；松手后由
    /// BuildSnapTargetFromRect 求整格目标并启动整格吸附动画。
    /// </summary>
    private void ApplyFreeResizeFromDrag(int dx, int dy)
    {
        // 四角模型：四条边各有一个屏幕坐标，本次只改被拖的边；锚定边取自按下时的快照，恒不变。
        // 外框矩形由四条边直接给出，宽高只是派生量，不再用 w/h 反推 x/y。
        int cw = Math.Max(1, _metrics.CellWidth);
        int ch = Math.Max(1, _metrics.CellHeight);
        int extX2 = 2 * WidgetGeometry.ExtX(_metrics);
        int extY2 = 2 * WidgetGeometry.ExtY(_metrics);
        int minW = WidgetLimits.MinColumns * cw + extX2;
        int maxW = WidgetLimits.MaxColumns * cw + extX2;
        int minH = WidgetLimits.MinRows * ch + extY2;
        int maxH = WidgetLimits.MaxRows * ch + extY2;

        int L = _resizeAnchorL, T = _resizeAnchorT, R = _resizeAnchorR, B = _resizeAnchorB;
        if ((_resizeEdges & EdgeLeft) != 0)
        {
            // 拖左：只改 L。宽度 = 锚定右边 R − 新的 L，钳制到最小/最大列宽后由 R 反算 L。
            int rawW = R - (L + dx);
            int w = Math.Clamp(rawW, minW, maxW);
            L = R - w;
        }
        else if ((_resizeEdges & EdgeRight) != 0)
        {
            // 拖右：只改 R，锚定左边 L 不动。
            int rawW = (R + dx) - L;
            int w = Math.Clamp(rawW, minW, maxW);
            R = L + w;
        }
        if ((_resizeEdges & EdgeTop) != 0)
        {
            // 拖上：只改 T。高度 = 锚定下边 B − 新的 T，钳制后由 B 反算 T。
            int rawH = B - (T + dy);
            int h = Math.Clamp(rawH, minH, maxH);
            T = B - h;
        }
        else if ((_resizeEdges & EdgeBottom) != 0)
        {
            // 拖下：只改 B，锚定上边 T 不动。
            int rawH = (B + dy) - T;
            int h = Math.Clamp(rawH, minH, maxH);
            B = T + h;
        }

        // 窗口外框 = 显示区 + 四边外延，锚定边不动（拖左锚定右边 R，拖上锚定下边 B）。
        // 外框矩形由四条边直接给出；显示区原点恒为外延（窗口内）。
        int x = L, y = T, ww = Math.Max(1, R - L), hh = Math.Max(1, B - T);
        // 拖动期不做整托盘互斥/越界“收紧”校验：托盘间重叠只在松手整格吸附时处理。
        if (x == _curX && y == _curY && ww == _curW && hh == _curH) return;
        _curX = x; _curY = y; _curW = ww; _curH = hh;
        _resizeFreeCols = Math.Clamp((int)Math.Round((ww - extX2) / (double)cw, MidpointRounding.AwayFromZero),
            WidgetLimits.MinColumns, WidgetLimits.MaxColumns);
        _resizeFreeRows = Math.Clamp((int)Math.Round((hh - extY2) / (double)ch, MidpointRounding.AwayFromZero),
            WidgetLimits.MinRows, WidgetLimits.MaxRows);

        // 元素化：窗口是全屏固定画布，拖动只改「托盘元素」在画布内的矩形并重绘同一张画布。
        // 不再有窗口矩形（SetWindowPos）与画布内容两条通道的批次错位——物理上不可能再发生。
        // 拖动期只重绘本元素，画布其余区域由背景(透明)自然覆盖（每帧整画布清屏后重绘本元素，见 RenderNow）。
        ApplyFreeGeometry();
        RenderNow("free-resize");
        Log($"free-resize: edges={_resizeEdges} dx={dx} dy={dy} edges(L,T,R,B)={L},{T},{R},{B} rect={_curX},{_curY} {_curW}x{_curH} cols={_resizeFreeCols} rows={_resizeFreeRows}");
    }

    /// <summary>启动整格吸附动画（只让被拖边逼近目标整格边，锚定边固定；按 VSync 节奏每帧一次提交）。</summary>
    private void StartSnapAnimation(int x, int y, int width, int height)
    {
        int cmpX = _snapAnimating ? _snapAnimTargetL : _curX;
        int cmpY = _snapAnimating ? _snapAnimTargetT : _curY;
        int cmpW = _snapAnimating ? _snapAnimTargetR - _snapAnimTargetL : _curW;
        int cmpH = _snapAnimating ? _snapAnimTargetB - _snapAnimTargetT : _curH;
        bool geomChanged = x != cmpX || y != cmpY || width != cmpW || height != cmpH;
        if (!geomChanged) return;
        _snapAnimEdges = _resizeEdges;
        _snapAnimTargetL = x;
        _snapAnimTargetT = y;
        _snapAnimTargetR = x + width;
        _snapAnimTargetB = y + height;
        // 同步普通动画目标，避免 _animTarget* 停留在旧的缩放前几何（过期占位）。
        _animTargetX = x; _animTargetY = y; _animTargetW = width; _animTargetH = height;
        if (_curX == x && _curY == y && _curW == width && _curH == height)
        {
            // 已在目标矩形：先停吸附动画再刷新几何，使帧基准回落到静止布局（常规居中/左上铺格）。
            StopSnapAnim();
            ApplyAnimatedGeometry();
            RenderNow("snap-idle");
            return;
        }
        if (!_snapAnimating)
        {
            _snapAnimating = true;
            _snapAnimStartW = _curW;
            _snapAnimStartH = _curH;
            _snapAnimLastTick = Stopwatch.GetTimestamp();
            Win32.SetTimer(_hwnd, (UIntPtr)TIMER_SNAP_ANIM, AnimationIntervalMs, IntPtr.Zero);
            OnSnapAnimTick(); // 立刻起步，不等第一个定时器间隔
        }
    }

    /// <summary>
    /// 松手吸附：以当前连续窗口矩形反解整格目标（锚定边取按下时的锚定边，被拖边取最近整格；
    /// 受工作区/互斥/最小最大约束逐格收紧），更新 cols/rows 并启动整格吸附动画。
    /// </summary>
    private void BuildSnapTargetFromRect()
    {
        int cw = Math.Max(1, _metrics.CellWidth);
        int ch = Math.Max(1, _metrics.CellHeight);
        int extX2 = 2 * WidgetGeometry.ExtX(_metrics);
        int extY2 = 2 * WidgetGeometry.ExtY(_metrics);

        // 四角模型：未被拖动的边恒为按下时的锚点（屏幕像素），被拖动的边取最近整格。
        // 窗口外框 = 显示区 + 四边外延，锚定边不动：目标列/行由当前窗口几何反解。
        int cols = _args.Columns, rows = _args.Rows;
        if ((_resizeEdges & (EdgeLeft | EdgeRight)) != 0)
            cols = Math.Clamp((int)Math.Round((_curW - extX2) / (double)cw, MidpointRounding.AwayFromZero),
                WidgetLimits.MinColumns, WidgetLimits.MaxColumns);
        if ((_resizeEdges & (EdgeTop | EdgeBottom)) != 0)
            rows = Math.Clamp((int)Math.Round((_curH - extY2) / (double)ch, MidpointRounding.AwayFromZero),
                WidgetLimits.MinRows, WidgetLimits.MaxRows);

        var work = TrayLayoutGuard.GetWorkAreaForRect(_resizeAnchorL, _resizeAnchorT, _resizeAnchorR - _resizeAnchorL, _resizeAnchorB - _resizeAnchorT);
        var others = WidgetWindow.GetOtherTargetRects(_hwnd);
        bool Try(int c, int r, out TrayRect rect)
        {
            int w = WidgetGeometry.PanelWidth(_metrics, c);
            int h = WidgetGeometry.PanelHeight(_metrics, r);
            // 目标窗口外框：拖左/上时位置固定（L/T = 锚点），拖右/下时锚定左边/上边并按整格扩展。
            // 由于左/上拖时窗口外框不动、显示区被滑动到锚定边，最终仍等价于“外框贴锚定边”。
            int L = (_resizeEdges & EdgeLeft) != 0 ? _resizeAnchorR - w : _resizeAnchorL;
            int Rr = (_resizeEdges & EdgeRight) != 0 ? _resizeAnchorL + w : _resizeAnchorR;
            int T = (_resizeEdges & EdgeTop) != 0 ? _resizeAnchorB - h : _resizeAnchorT;
            int Bb = (_resizeEdges & EdgeBottom) != 0 ? _resizeAnchorT + h : _resizeAnchorB;
            rect = new TrayRect(L, T, Math.Max(1, Rr - L), Math.Max(1, Bb - T));
            return TrayLayoutGuard.IsInside(rect, work) && !TrayLayoutGuard.OverlapsAny(rect, others);
        }
        if (!Try(cols, rows, out var final))
        {
            int c = cols, r = rows;
            bool ok = false;
            for (int i = 0; i < WidgetLimits.MaxColumns + WidgetLimits.MaxRows; i++)
            {
                if (Try(c, r, out final)) { cols = c; rows = r; ok = true; break; }
                bool moved = false;
                if (c != _resizeAnchorCols) { c -= Math.Sign(c - _resizeAnchorCols); moved = true; }
                if (r != _resizeAnchorRows) { r -= Math.Sign(r - _resizeAnchorRows); moved = true; }
                if (!moved) break;
            }
            if (!ok)
            {
                cols = _resizeAnchorCols; rows = _resizeAnchorRows;
                Try(cols, rows, out final);
            }
        }
        // 目标窗口外框 = final（锚定边不动、被拖边取最近整格）。
        TrayRect windowTarget = final;
        _args.X = final.X; _args.Y = final.Y;
        // 先把布局切到目标整格行列（松手后唯一的一次布局更新），再启动整格吸附动画
        bool sizeChanged = cols != _args.Columns || rows != _args.Rows;
        if (sizeChanged)
        {
            _args.Columns = cols; _args.Rows = rows;
            _external?.SetGridSize(cols, rows);
            UpdateLayout();
            RequestVisibleIcons();
        }
        Log($"resize-snap: rect={_curX},{_curY} {_curW}x{_curH} -> target={final.X},{final.Y} {final.W}x{final.H} cols={cols} rows={rows}");
        StartSnapAnimation(windowTarget.X, windowTarget.Y, windowTarget.W, windowTarget.H);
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

        bool changed = nx != _curX || ny != _curY || nw != _curW || nh != _curH;
        if (changed)
        {
            _curX = nx; _curY = ny; _curW = nw; _curH = nh;
            ApplyAnimatedGeometry();
            RenderNow("snap-anim");
            // 元素化：窗口全屏固定，无需 SetWindowPos / DwmFlush；吸附帧只是同一画布的一次重绘。
        }
        if (L == _snapAnimTargetL && T == _snapAnimTargetT
            && R == _snapAnimTargetR && B == _snapAnimTargetB)
        {
            // 收敛完成：先停表，再以静止布局刷新帧基准并提交终帧。
            // 签名按需重建：ApplyAnimatedGeometry 会置 _sigDirty，保证终帧一定重建签名，不会被空闲降载误判 skip。
            StopSnapAnim();
            _renderDirty = true;
            ApplyAnimatedGeometry();
            RenderNow("snap-end");
        }
    }

    /// <summary>结束当前按压/拖动（鼠标抬起、丢失捕获、丢失按键状态共用）。</summary>
    private void FinalizePress(bool skipReleaseCapture)
    {
        var mode = _pressMode;
        if (mode == PressMode.None)
        {
            // 已无按压状态，但捕获可能仍在本窗口（例如上一次 skipReleaseCapture: true 漏了释放）。
            // 不释放会让捕获泄漏 → 下次按下 SetCapture 重复触发 WM_CAPTURECHANGED(lParam=自己)
            // → 有效按压被误判为“被抢走”而取消（按键无响应）。这里兜底释放，保证捕获不残留。
            if (!skipReleaseCapture && Win32.GetCapture() == _hwnd) Win32.ReleaseCapture();
            return;
        }
        _pressMode = PressMode.None;

        Win32.GetCursorPos(out var cur);
        Win32.ScreenToClient(_hwnd, ref cur);
        // 客户区坐标 = 画布坐标；px/py 统一为元素内坐标（与 OnLButtonDown / HitChromeButton 同坐标系）。
        var (epx, epy) = CanvasToElem(cur.X, cur.Y);
        int px = epx, py = epy;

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
                    _resizeDragging = false;
                    BuildSnapTargetFromRect();
                    CommitGeometry("resize-end");
                }
                else
                {
                    _resizeDragging = false;
                    RenderNow("resize-cancel");
                }
                break;
            case PressMode.DragItem:
                if (_dragMoved) FinishItemDrag();
                break;
            case PressMode.Scrollbar:
                RenderNow("scroll-end");
                break;
            case PressMode.FontSlider:
                // 松手后值稳定：回传组件命令持久化（每实例隔离）；浮动条仍保持展开，
                // 由「点击外部 / 失焦」双触发收起。
                CommitFontScale();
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
                    var (wpx, wpy) = ElemToCanvas(px, py);
                    if (widx >= 0 && widx < _scene.Items.Count && HitTestItem(wpx, wpy) == widx)
                    {
                        InvokeWidgetItem(widx, wpx, wpy);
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
            case TrayButton.Right:
                if (_external != null && _scene.PluginSlots.TryGetValue(button, out var pluginSlot)
                    && !string.IsNullOrWhiteSpace(pluginSlot.CommandId))
                {
                    Log($"widget-slot-command: zone={button} -> {pluginSlot.CommandId}");
                    InvokeWidgetCommand(pluginSlot.CommandId);
                }
                break;
            case TrayButton.Path:
                if (_external != null && _scene.SettingsButtonVisible)
                {
                    // 外部组件：设置入口 → 把 settings 命令交给 widget，设置页面由 widget 自行绘制
                    Log("widget-settings-requested");
                    InvokeWidgetCommand("settings");
                    break;
                }
                Log("change-path-requested");
                ChangePathRequested?.Invoke(_args.Id);
                break;
            case TrayButton.FontScale:
                // 宿主通用字号入口：切换浮动条，不回传组件命令（值稳定后才由 FinalizePress/Reset 回传）。
                if (_scene.FontScaleSpec != null)
                {
                    _scene.FontPopoverVisible = !_scene.FontPopoverVisible;
                    _sigDirty = true;
                    _renderDirty = true;
                    Log($"font-popover: {(_scene.FontPopoverVisible ? "open" : "close")}");
                    RenderNow("font-popover");
                }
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
        // 松手时吸附动画可能尚未收敛：写回整格目标而非动画中间位置，且不打断动画，
        // 让它自然收敛，不制造「松手跳一格」。
        GeometryCommitted?.Invoke(_args.Id, _args.X, _args.Y, _args.Columns, _args.Rows);
    }

    private void OnLButtonDblClk(IntPtr lParam)
    {
        var (x, y) = ClientXY(lParam);
        // 浮动条展开时优先消费双击（CS_DBLCLKS 会把第二击变成 DBLCLK 而非 DOWN/UP），
        // 否则快速点击轨道会漏掉一次倍率提交。
        if (_scene.FontPopoverVisible)
        {
            var fpop = _renderer?.FontPopover ?? FontPopoverLayout.Empty;
            if (fpop.Visible)
            {
                if (fpop.Reset.Contains(x, y)) { ResetFontScale(); return; }
                if (fpop.Track.Contains(x, y)) { ApplyFontScaleFromTrack(x); CommitFontScale(); return; }
                if (fpop.Panel.Contains(x, y)) return;
                CloseFontPopover("click-outside");
                return;
            }
        }
        if (_external != null)
        {
            // 外部组件：窗口类带 CS_DBLCLKS 时，系统把第二击变成 WM_LBUTTONDBLCLK 而不再发 WM_LBUTTONDOWN/UP，
            // 若不处理，widget 收不到第二击（表现为双击/切换需要点很多次）。这里把第二击同样作为条目命令回传。
            int idx = HitTestItem(x, y);
            if (idx >= 0)
            {
                var item = _scene.Items[idx];
                if (item.HasTarget && string.Equals(item.Action, "open", StringComparison.OrdinalIgnoreCase))
                {
                    Log($"open-target: {item.Name}");
                    ShellOpen(item.Path);
                    return;
                }
                var (dcx, dcy) = ElemToCanvas(x, y);
                Log($"widget-dblclick: {idx}");
                InvokeWidgetItem(idx, dcx, dcy);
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
        var (x, y) = ClientXY(lParam);
        // 右键菜单属于「失焦/点击外部」，先收起浮动条再走 Shell 菜单路径。
        if (_scene.FontPopoverVisible) CloseFontPopover("context-menu");
        int index = HitTestItem(x, y);
        Win32.GetCursorPos(out var pt);

        // 优先使用 Windows Shell 原生右键菜单；失败时回退到内置精简菜单。
        // 内置与外部组件共用同一条路径：外部组件仅允许对带 target 的条目弹出文件菜单。
        bool hasFile = index >= 0 && (_external == null || _scene.Items[index].HasTarget);
        bool shown = false;
        if (hasFile)
        {
            Log($"context-menu-item: {_scene.Items[index].Name}");
            shown = ShellContextMenu.ShowForItem(_hwnd, _scene.Items[index].Path, pt.X, pt.Y)
                || ShellContextMenu.ShowForFolderBackground(_hwnd, _folderPath, pt.X, pt.Y);
        }
        else if (!string.IsNullOrWhiteSpace(_folderPath) && Directory.Exists(_folderPath))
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
        // 元素化：窗口是全屏画布，「当前位置」取元素矩形（屏坐标），不是窗口矩形。
        ResetGeometryAfterMetricChange(_curX, _curY);
        // 显示器/DPI 变化后画布矩形需跟随新的主屏范围（唯一允许改窗口矩形的时机：非拖动态）。
        ResyncCanvasRect();
        RefreshContent();
        CaptureWindowSnapshot();
        RenderNow("dpi");
    }

    private void OnDisplayChange()
    {
        Log("display-change");
        _metrics = QueryMetrics(out var source);
        _diag.MetricsSource = source;
        ResetGeometryAfterMetricChange(_curX, _curY);
        ResyncCanvasRect();
        RefreshContent();
        CaptureWindowSnapshot();
        RenderNow("display");
    }

    /// <summary>
    /// 显示器/DPI 变化后同步全屏画布矩形（主屏范围可能改变）：更新 _canvas* 并仅在此处
    /// SetWindowPos 调整画布窗口矩形（非拖动态，不参与拖动/吸附，不会引入错位）。
    /// </summary>
    private void ResyncCanvasRect()
    {
        var (cx, cy, cw, ch) = VirtualCanvasRect();
        if (cx == _canvasX && cy == _canvasY && cw == _canvasW && ch == _canvasH) return;
        _canvasX = cx; _canvasY = cy; _canvasW = cw; _canvasH = ch;
        if (_mode == "workerw-desktop" && _embedParent != IntPtr.Zero)
        {
            var pt = new Win32.POINT(cx, cy);
            Win32.ScreenToClient(_embedParent, ref pt);
            Win32.SetWindowPos(_hwnd, Win32.HWND_TOP, pt.X, pt.Y, cw, ch, Win32.SWP_NOACTIVATE);
        }
        else
        {
            Win32.SetWindowPos(_hwnd, IntPtr.Zero, cx, cy, cw, ch, Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
        }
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
