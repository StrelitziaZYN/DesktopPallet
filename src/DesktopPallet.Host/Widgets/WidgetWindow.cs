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
internal sealed partial class WidgetWindow : ShellWindow, IDisposable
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
    private const uint TIMER_INLINE_CARET = 10;
    private const uint TIMER_TRANSITION = 11;
    private const int TransitionIntervalMs = 16;
    private const long ToastHoldMs = 1000;
    private const long ToastFadeMs = 250;
    private const int AnimationIntervalMs = 15;
    private const int HoverAnimationIntervalMs = 15;
    /// <summary>包内图片资源解码目标边长（像素，R1 统一上限）：超出时等比缩小，缺失变体时回退基础文件。</summary>
    private const int AssetDecodeSizePx = 512;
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
    private IconResolver _icons = IconResolver.BuiltinOnly;
    /// <summary>当前已注入渲染器的背景位图缓存键（背景包切换/主题翻转时用于移除旧位图）。</summary>
    private string _backgroundKey = "";
    /// <summary>元素级变换过渡调度器（R2）：按稳定 key 维护插值状态；收敛后停表。</summary>
    private readonly TransitionScheduler _transitions = new();
    private bool _transitionTimerOn;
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

    // ---- 局部窗口模型 ----
    // 窗口矩形 = 托盘矩形 + 四周 TrayPad 留白（屏坐标），DComp 视觉偏移恒为 0，交换链直接铺满窗口客户区。
    // 窗口区域是「窗口局部坐标」下的静态圆角，仅在窗口尺寸变化（缩放/DPI）时重建；
    // 平移拖动只发一次 SetWindowPos，DWM 在同一次合成中原子应用位置、区域与交换链内容，
    // 因此既不会遮挡桌面图标/其他托盘，也不存在区域与内容两通道相位差，且移动拖动零重绘。
    private int _canvasX, _canvasY, _canvasW, _canvasH;   // 主屏基准（诊断/DPI 变化检测用）
    private int _trayPad;
    private int _winW, _winH;                             // 当前窗口客户区尺寸（含 TrayPad）
    private bool _regionSynced;

    private static int CalcTrayPad(DesktopMetrics metrics, double dpiScale)
        => (int)Math.Ceiling(Math.Clamp(28f * (float)metrics.ChromeScale(dpiScale), 12f, 56f));

    /// <summary>四周留白：容纳 lens 起始外扩与贴边高亮描边（HoverHighlight.StartExpand ≈ 18×uiScale×1.12）。</summary>
    private int TrayPad => _trayPad;

    /// <summary>窗口左上角在屏幕上的坐标（= 托盘屏坐标 − TrayPad）。</summary>
    private int CanvasOffsetX => _curX - TrayPad;
    private int CanvasOffsetY => _curY - TrayPad;

    /// <summary>
    /// 同步窗口位置与静态圆角区域：
    /// - 纯平移：SetWindowPos(SWP_NOSIZE) 一次提交，零 D2D 重绘、零 Present、零 SetWindowRgn；
    /// - 尺寸变化：同步窗口尺寸、按新尺寸重建静态区域，由 RenderNow 同批 Present 对齐内容。
    /// </summary>
    private void SyncWindowPosition()
    {
        if (_hwnd == IntPtr.Zero || _curW <= 0 || _curH <= 0) return;
        int w = _curW + TrayPad * 2;
        int h = _curH + TrayPad * 2;
        int sx = _curX - TrayPad;
        int sy = _curY - TrayPad;
        int px = sx, py = sy;
        if (_mode == "workerw-desktop" && _embedParent != IntPtr.Zero)
        {
            var pt = new Win32.POINT(sx, sy);
            Win32.ScreenToClient(_embedParent, ref pt);
            px = pt.X; py = pt.Y;
        }
        bool sizeChanged = w != _winW || h != _winH;
        uint flags = Win32.SWP_NOACTIVATE | Win32.SWP_NOZORDER | Win32.SWP_NOCOPYBITS
            | (sizeChanged ? 0u : Win32.SWP_NOSIZE);
        Win32.SetWindowPos(_hwnd, IntPtr.Zero, px, py, w, h, flags);
        if (sizeChanged)
        {
            _winW = w;
            _winH = h;
        }
        // 首次初始化或尺寸变化时同步裁切区域；平移时不再重建，区域随窗口由 DWM 原子携带。
        if (sizeChanged || !_regionSynced)
            SyncWindowRegion();
        _diag.X = _curX;
        _diag.Y = _curY;
    }

    /// <summary>
    /// 静态圆角窗口区域（窗口客户区坐标）：紧贴托盘面板完整轮廓（面板位于 TrayPad 处，
    /// 半径 Fluent2.CornerPanel × uiScale），只留 1px 抗锯齿余量，不额外裁掉托盘边缘，
    /// 也不保留托盘以外的多余裁切区。仅在首次初始化或尺寸变化时重建，平移时由 DWM 随窗口原子携带。
    /// </summary>
    private void SyncWindowRegion()
    {
        if (_hwnd == IntPtr.Zero || _curW <= 0 || _curH <= 0) return;
        int l = TrayPad - 1;
        int t = TrayPad - 1;
        int r = TrayPad + _curW + 1;
        int b = TrayPad + _curH + 1;
        int rad = (int)Math.Round(Math.Clamp(Fluent2.CornerPanel * (float)_uiScale + 1f,
            2f, Math.Min(_curW, _curH) / 2f - 1f));
        if (rad < 2) rad = 2;
        IntPtr rgn = Win32.CreateRoundRectRgn(l, t, r, b, rad * 2, rad * 2);
        if (rgn == IntPtr.Zero) rgn = Win32.CreateRectRgn(l, t, r, b);
        if (rgn == IntPtr.Zero) return;
        // SetWindowRgn 成功后区域归系统所有，调用方不得再释放；失败则自行释放。
        if (!Win32.SetWindowRgn(_hwnd, rgn, true))
            Win32.DeleteObject(rgn);
        else
            _regionSynced = true;
    }

    // 滚动动画：视觉偏移从 _scrollFrom 缓动到 _scrollTarget（目标恒为整格，结束后精确对齐网格）
    private bool _scrollAnimating;
    private float _scrollFrom;
    private float _scrollTarget;
    private long _scrollStartTick;

    private string _mode = "";
    private IntPtr _embedParent;
    private bool _disposed;
    private bool _embedHostLost;

    public IntPtr Handle => _hwnd;
    /// <summary>
    /// 窗口句柄仍有效且仍挂在原桌面层父窗口下。
    /// explorer 重启销毁 Progman/WorkerW 时，子窗口被连带销毁；_embedHostLost 标记被动销毁，
    /// Win32.IsWindow 与 GetParent 兜底覆盖 WM_DESTROY 因 UI 线程阻塞而延迟到达的情况。
    /// </summary>
    public bool IsEmbedAlive =>
        !_disposed
        && !_embedHostLost
        && Win32.IsWindow(_hwnd)
        && (_mode != "workerw-desktop" || _embedParent == IntPtr.Zero || Win32.GetParent(_hwnd) == _embedParent);
    /// <summary>窗口确实嵌入当前桌面层（bottom-most 回退不计入 Shell 重启恢复成功）。</summary>
    public bool IsDesktopEmbedded => _mode == "workerw-desktop" && IsEmbedAlive;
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
        _trayPad = CalcTrayPad(_metrics, _dpiScale);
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

        // 局部窗口 = 托盘矩形 + 四周 TrayPad 留白；窗口只覆盖自身托盘，不遮挡桌面图标与其他托盘。
        int pad = CalcTrayPad(args.Metrics, args.Dpi / 96.0);
        int wx = sx - pad, wy = sy - pad;
        int ww = w + pad * 2, wh = h + pad * 2;
        var hwnd = Win32.CreateWindowExW(
            Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_NOREDIRECTIONBITMAP,
            ClassName, args.Title, Win32.WS_POPUP | Win32.WS_CLIPSIBLINGS,
            wx, wy, ww, wh, IntPtr.Zero, IntPtr.Zero, Win32.GetModuleHandleW(null), IntPtr.Zero);
        if (hwnd == IntPtr.Zero)
        {
            throw new InvalidOperationException("CreateWindowExW failed, err=" + Marshal.GetLastWin32Error());
        }

        var win = new WidgetWindow(hwnd, args, diag, processWatch);
        var (canvasX, canvasY, canvasW, canvasH) = VirtualCanvasRect();
        win._canvasX = canvasX; win._canvasY = canvasY;
        win._canvasW = canvasW; win._canvasH = canvasH;
        win._winW = ww; win._winH = wh;
        Instances[hwnd] = win;
        win.Initialize(w, h);
        return win;
    }

    /// <summary>
    /// 主屏基准矩形（物理像素）：取「主显示器」范围，不含副屏；用于 DPI/显示器变化检测。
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
        // 局部窗口嵌入桌面层：只按托盘 + TrayPad 矩形挂接一次，z 序压在 SHELLDLL_DefView 之上。
        int wx = _curX - TrayPad, wy = _curY - TrayPad;
        int ww = _curW + TrayPad * 2, wh = _curH + TrayPad * 2;
        var (mode, parent, parentClass, detail) = DesktopProbe.Embed(_hwnd, _args.Snap, _args.RequestedMode, wx, wy, ww, wh);
        _mode = mode;
        _embedParent = parent;
        _diag.Mode = mode;
        _diag.EmbedDetail = detail;
        _diag.ParentHwnd = Win32.HwndHex(parent);
        _diag.ParentClass = parentClass;
        Log($"embed: mode={mode}; {detail}");
        Log($"grid: snap={_metrics.SnapToGrid}; origin={_metrics.GridOriginX},{_metrics.GridOriginY}; cell={_metrics.CellWidth}x{_metrics.CellHeight}; ext={WidgetGeometry.ExtX(_metrics)}x{WidgetGeometry.ExtY(_metrics)}; pos={_args.X},{_args.Y}");
        Log($"local-window: rect={wx},{wy} {ww}x{wh} elem={_args.X},{_args.Y} {_curW}x{_curH} pad={TrayPad}");

        var winDpi = Win32.GetDpiForWindow(_hwnd);
        if (winDpi > 0) _dpi = winDpi;
        _dpiScale = _dpi / 96.0;
        _uiScale = _metrics.ChromeScale(_dpiScale);
        _trayPad = CalcTrayPad(_metrics, _dpiScale);

        try
        {
            // 交换链 = 窗口客户区尺寸（托盘尺寸 + TrayPad 呼吸留白），DComp 视觉偏移恒为 0。
            int surfaceW = _curW + TrayPad * 2;
            int surfaceH = _curH + TrayPad * 2;
            _renderer = new WidgetRenderer(_hwnd, surfaceW, surfaceH);
            _diag.RendererInit = _renderer.InitInfo;
        }
        catch (Exception ex)
        {
            _rendererError = ex.GetType().Name + ": " + ex.Message;
            _diag.RendererError = _rendererError;
            _diag.Errors.Add("renderer-init: " + ex);
        }

        ApplyTheme();

        if (_external == null || (ExternalFileOps && !string.IsNullOrWhiteSpace(_folderPath)))
        {
            // 内置文件夹托盘，或声明 FileOps 的外部文件夹类组件：接受资源管理器拖入
            try { Win32.DragAcceptFiles(_hwnd, true); } catch { }
        }

        UpdateLayout();
        SyncWindowPosition();   // 应用静态圆角区域（窗口尺寸/DPI 可能与创建时不同）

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
            // 图片元素的主题变体与着色令牌随主题变化：重建场景资源键并按新键请求位图。
            UpdateLayout();
            RequestVisibleIcons();
            _renderDirty = true;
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
            _scene.SettingsIcon = _externalFrame?.SettingsButtonIcon ?? "";
            _scene.SettingsCommandId = _externalFrame?.SettingsButtonCommandId ?? "";
            _scene.SettingsButtonInteractive = _externalFrame?.SettingsButtonInteractive ?? true;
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
                    if (b == null || !WidgetIconRef.IsValid(b.Icon)) continue;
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
                    if (slot == null || !WidgetLayoutSpec.IsDeclarableSlot(slot.Slot) || !WidgetIconRef.IsValid(slot.Icon)) continue;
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
            _scene.SettingsButtonInteractive = true;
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
        // 局部窗口：交换链铺满窗口客户区，帧根恒为托盘左上（TrayPad），不随屏幕位置变化；
        // 屏幕位置由窗口本身承担，所有绘制与命中都相对局部交换链。
        _scene.FrameLeft = TrayPad;
        _scene.FrameTop = TrayPad;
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
        ResolveSceneAssets(items);
        // 功能区标准单元格网格：按每个元素声明的 spanCols/spanRows 行优先落位；1×1 时与旧铺格逐项一致
        WidgetSceneBuilder.ApplyGrid(_scene, items);
        WidgetSceneBuilder.ApplyExtensionButtons(_scene, _externalFrame ?? new WidgetFrame());
        _diag.EntryCount = items.Count;

        int total = items.Count;
        // 组件声明了可滚动内容（ScrollMode=content 且 ContentHeight>0）时，走「功能区内容滚动」：
        // 宿主在功能区内平移内容，并把外延区滚动条映射到同一偏移。否则沿用原「网格整格行」滚动。
        // 滚动模式声明 ScrollTarget = "cell"（逐格）仅在设置页/对话框的逐格滚动路径生效，托盘仍按整页处理。
        float declaredContentH = _externalFrame?.ScrollMode.Equals("content", StringComparison.OrdinalIgnoreCase) == true
            && _externalFrame.ContentHeight > 0
            && !string.Equals(_externalFrame.ScrollTarget, "cell", StringComparison.OrdinalIgnoreCase)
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
        _icons = IconResolver.For(_external, ThemePackageService.Shared.ActiveIcon);
        _renderer?.SetIconResolver(_icons, _dpiScale);
        PreloadIcons();
        SyncSpinTimer();
    }

    /// <summary>
    /// 主题包（图标包 / 背景包）切换后的原地刷新：重建图标解析器并重新预载图标、重绘背景；
    /// 不重建窗口、不移动位置、不触碰外延八区几何与命中。
    /// </summary>
    public void RefreshThemePacks()
    {
        if (_disposed) return;
        _icons = IconResolver.For(_external, ThemePackageService.Shared.ActiveIcon);
        _renderer?.SetIconResolver(_icons, _dpiScale);
        PreloadIcons();
        _renderDirty = true;
        _sigDirty = true;
        RenderNow("theme-pack");
    }

    /// <summary>场景中存在仍在运行的动画（组件声明）时启用低频重绘（33ms ≈ 30fps），否则停表。</summary>
    private void SyncSpinTimer()
    {
        bool active = _scene.HasActiveAnimations || _scene.HasActiveSprites;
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

    /// <summary>过渡进行中且窗口可见时启用 16ms 过渡定时器；收敛、隐藏或销毁后停表。</summary>
    private void SyncTransitionTimer()
    {
        bool active = _transitions.HasActive && Win32.IsWindowVisible(_hwnd) && !_disposed;
        if (active && !_transitionTimerOn)
        {
            Win32.SetTimer(_hwnd, (UIntPtr)TIMER_TRANSITION, TransitionIntervalMs, IntPtr.Zero);
            _transitionTimerOn = true;
        }
        else if (!active && _transitionTimerOn)
        {
            Win32.KillTimer(_hwnd, (UIntPtr)TIMER_TRANSITION);
            _transitionTimerOn = false;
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
        // 这里只写铺格原点与 chrome 居中基准（局部交换链坐标 / 元素内坐标）。
        _scene.PackLeft = _scene.ElementLeft + px;
        _scene.PackTop = _scene.ElementTop + py;
        // 按下时外框中心在屏幕坐标下恒定；换算到元素内坐标 = 屏幕值 − 托盘当前左/上。
        float centerX = (_resizeAnchorL + _resizeAnchorR) / 2f - _curX;
        float centerY = (_resizeAnchorT + _resizeAnchorB) / 2f - _curY;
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
        // 局部窗口：帧根恒为局部交换链内托盘原点（TrayPad），屏幕位置由窗口本身承担。
        _scene.FrameLeft = TrayPad;
        _scene.FrameTop = TrayPad;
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
            // 目标常规中心（元素内坐标）= 目标左/上 + 目标尺寸/2 − 托盘当前左/上
            float targetCx = _snapAnimTargetL + wTarget / 2f - _curX;
            float targetCy = _snapAnimTargetT + hTarget / 2f - _curY;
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
        SyncWindowPosition();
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
            // 局部窗口：纯位移动画只发一次 SetWindowPos（零重绘/零 Present/零区域重建）；尺寸变化才同步画布。
            if (sizeChanged)
            {
                ApplyAnimatedGeometry();
                RenderNow("anim");
            }
            else
            {
                SyncWindowPosition();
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
            else
            {
                SyncWindowPosition();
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
          .Append('|').Append(_scene.SettingsButtonInteractive ? 1 : 0)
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
          .Append('|').Append(_scene.InlineEdit == null ? "-" :
              _scene.InlineEdit.ItemIndex + "," + _scene.InlineEdit.ElIndex + "," + _scene.InlineEdit.Text
              + "," + _scene.InlineEdit.Caret + "," + (_scene.InlineEdit.CaretVisible ? "1" : "0"))
          .Append('|').Append(_toastText).Append(':').Append(_toastOpacity.ToString("0.##", CultureInfo.InvariantCulture))
          .Append('|').Append(_scene.FontScaleSpec != null
              ? _scene.FontScaleSpec.Value.ToString("0.###", CultureInfo.InvariantCulture) + ','
                + _scene.FontScaleSpec.Default.ToString("0.###", CultureInfo.InvariantCulture) + ','
                + _scene.FontScaleSpec.CommandId + ',' + _scene.FontScaleSpec.Label
              : "-");
        foreach (var kv in _scene.IconBadges) sb.Append('|').Append(kv.Key).Append(':').Append(kv.Value.Icon).Append(':').Append(kv.Value.Text);
        foreach (var kv in _scene.PluginSlots) sb.Append('|').Append(kv.Key).Append(':').Append(kv.Value.Icon).Append(':').Append(kv.Value.CommandId);
        sb.Append('|').Append(_scene.SettingsIcon).Append(':').Append(_scene.SettingsCommandId);
        for (int t = 0; t < _scene.TopButtons.Count; t++) sb.Append('|').Append(_scene.TopButtons[t].Icon).Append(':').Append(_scene.TopButtons[t].CommandId);
        for (int e = 0; e < _scene.ExtensionButtons.Count; e++)
        {
            var eb = _scene.ExtensionButtons[e];
            sb.Append('|').Append(eb.Row).Append(':').Append(eb.Icon).Append(':').Append(eb.CommandId).Append(':').Append(eb.Tone);
        }
        if (_scene.DropdownPopover != null)
            sb.Append('|').Append(_scene.DropdownPopover.CommandId).Append(':')
              .Append(string.Join(',', _scene.DropdownPopover.Options));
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
                      .Append(',').Append(e.TextOverflow)
                      .Append(',').Append(e.Control)
                      .Append(',').Append(e.Options is { Count: > 0 } ? string.Join('/', e.Options) : "")
                      .Append('|').Append(e.IsImage ? 1 : 0).Append('|').Append(e.AssetKey)
                      .Append('|').Append(e.Fit).Append('|').Append(e.Tint)
                      .Append('|').Append(e.Opacity.ToString("0.##"))
                      .Append('|').Append(e.RuntimeRotate.ToString("0.###", CultureInfo.InvariantCulture))
                      .Append('|').Append(e.RuntimeScale.ToString("0.###", CultureInfo.InvariantCulture))
                      .Append('|').Append(e.RuntimeTranslateX.ToString("0.###", CultureInfo.InvariantCulture))
                      .Append('|').Append(e.RuntimeTranslateY.ToString("0.###", CultureInfo.InvariantCulture))
                      .Append('|').Append(e.RuntimeOpacity.ToString("0.###", CultureInfo.InvariantCulture))
                      .Append('|').Append(e.SpriteKey).Append('|').Append(e.Type).Append('|').Append(e.HitDisabled ? 1 : 0);
            sb.Append('~').Append(_renderer != null && _renderer.HasBitmap(it.CoverPath.Length > 0 ? it.CoverPath : it.Path) ? 1 : 0);
        }
        return sb.ToString();
    }

    private void RenderNow(string reason)
    {
        if (_renderer == null || _disposed) return;
        try
        {
            // 帧间过渡（R2）：在跳过判定与签名之前推进插值，运行中的过渡迫使本帧绘制。
            _transitions.Apply(_scene);
            // 局部交换链按需增长（DPI/网格度量变化或拖大托盘时）；重建后强制补一帧，避免空白帧。
            if (_renderer.EnsureCanvas(_curW + TrayPad * 2, _curH + TrayPad * 2))
                _renderDirty = true;
            ThemeBackgroundBinder.Apply(_scene, _renderer, _dpiScale, _isLight, ref _backgroundKey);
            // 局部窗口 + 静态圆角区域：平移时区域随窗口由 DWM 原子携带，缩放时仅尺寸变化重建区域。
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
                && !_transitions.NeedsRender && !_scene.HasActiveSprites
                && !(_renderer.HoverAnimating))
            {
                skip = _externalFrameSignature.Length > 0;
            }
            else
            {
                currentSig = _external != null && _externalFrame != null ? BuildExternalSignature() : "";
                if (currentSig.Length > 0 && currentSig == _externalFrameSignature
                    && !_renderDirty && !_animating && !_snapAnimating && !_scrollAnimating && !_spinTimerOn
                    && _pressMode == PressMode.None && !_resizeDragging
                    && !_transitions.NeedsRender && !_scene.HasActiveSprites && !(_renderer.HoverAnimating))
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
            SyncTransitionTimer();
            // 以本帧实际绘制所用的工具区布局（含标题实测宽度）作为命中检测唯一来源，
            // 保证「仅点击阴影遮罩区域才打开文件夹」不会因首帧测量时机或尺寸动画产生偏差。
            _chrome = _renderer.Chrome;
            _diag.RenderCount = _renderer.RenderCount;
            _diag.AvgRenderMs = _renderer.RenderCount > 0 ? Math.Round(_renderer.RenderMsTotal / _renderer.RenderCount, 2) : 0;
            // 窗口位置/区域由 ApplyContinuousGeometry / SyncWindowPosition 在绘制前提交，
            // 此处不再二次改窗口，保证与交换链帧同批落地。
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
        // 原位编辑态跨帧保留：把正在输入的文本同步到重建后的场景元素。
        SyncInlineEditScene();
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
        int elIdx = canvasX >= 0f ? (_renderer?.HitElementIndex(index, canvasX, canvasY) ?? -1) : -1;
        var item = _scene.Items[index];
        if (item.Elements != null && elIdx >= 0 && elIdx < item.Elements.Count && !string.IsNullOrWhiteSpace(elementCmd))
        {
            var el = item.Elements[elIdx];
            string ctrl = (el.Control ?? "").Trim().ToLowerInvariant();
            if (ctrl == "input")
            {
                string cmd = elementCmd!;
                var rect = _renderer?.HitElementRect(index, canvasX, canvasY) ?? System.Drawing.RectangleF.Empty;
                StartInlineEdit(index, elIdx, cmd, el.Text, rect);
                return;
            }
            if (ctrl == "date")
            {
                string cmd = elementCmd!;
                if (DateOnly.TryParseExact(el.Text, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var initial))
                    DialogWindow.OpenCalendar(initial.Year, initial.Month, initial.Day,
                        picked => InvokeWidgetCommand(cmd, picked));
                else
                    InvokeWidgetCommand(cmd, "");
                return;
            }
            if (ctrl == "dropdown" && el.Options is { Count: > 0 })
            {
                var anchor = _renderer!.HitElementRect(index, canvasX, canvasY);
                _scene.DropdownPopover = new WidgetDropdownPopover
                {
                    Anchor = anchor,
                    Options = el.Options,
                    CommandId = elementCmd!,
                };
                RenderNow("dropdown-open");
                return;
            }
        }
        _scene.DropdownPopover = null;
        InvokeWidgetCommand(!string.IsNullOrWhiteSpace(elementCmd) ? elementCmd : item.CommandId);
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
        _sigDirty = true;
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

    /// <summary>
    /// 解析场景图片元素（R1）：按包资源存储与当前 DPI/主题选取变体，生成位图缓存键与着色 RGB。
    /// 无包资源存储（内置内容/对话框）或资源无效时清空键，渲染端按缺失处理，不影响其它元素。
    /// </summary>
    private void ResolveSceneAssets(List<WidgetSceneItem> items)
    {
        var store = _external?.Assets;
        string pkg = store?.Id ?? _external?.Descriptor.Id ?? "";
        foreach (var item in items)
        {
            if (item.Elements == null) continue;
            foreach (var el in item.Elements)
            {
                if (el.IsSprite)
                {
                    el.SpriteKey = "";
                    el.SpriteResolvedAsset = "";
                    if (store == null || el.SpriteAsset.Length == 0) continue;
                    string? sresolved = store.ResolveVariant(el.SpriteAsset, _dpiScale, _isLight);
                    if (sresolved == null) continue;
                    el.SpriteResolvedAsset = sresolved;
                    el.SpriteKey = $"asset:{pkg}:{sresolved}:none";
                    continue;
                }
                if (!el.IsImage) continue;
                el.AssetKey = "";
                el.ResolvedAsset = "";
                el.AssetTintRgb = 0;
                if (store == null || el.Asset.Length == 0) continue;
                string? resolved = store.ResolveVariant(el.Asset, _dpiScale, _isLight);
                if (resolved == null) continue;
                uint tint = ResolveTintRgb(el.Tint);
                el.ResolvedAsset = resolved;
                el.AssetTintRgb = tint;
                el.AssetKey = $"asset:{pkg}:{resolved}:{(tint == 0 ? "none" : tint.ToString("X6"))}";
            }
        }
    }

    private uint ResolveTintRgb(string tint)
    {
        switch ((tint ?? "").Trim().ToLowerInvariant())
        {
            case "text": return _isLight ? 0x1B1B1Bu : 0xFFFFFFu;
            case "muted": return _isLight ? 0x5B616Bu : 0xA9B0BCu;
            case "accent": return ((uint)_scene.AccentR << 16) | ((uint)_scene.AccentG << 8) | _scene.AccentB;
            case "error": return _isLight ? 0xC42B1Cu : 0xFF99A4u;
            default: return 0;
        }
    }

    private void RequestAssetIcon(WidgetSceneElement el)
    {
        if (el.AssetKey.Length == 0 || el.ResolvedAsset.Length == 0) return;
        var store = _external?.Assets;
        if (store == null) return;
        RequestIconAsset(el.AssetKey, store, el.ResolvedAsset, el.AssetTintRgb);
    }

    /// <summary>序列帧（R3）：图集按 2048 上限解码，避免帧被压到 512 以内失真。</summary>
    private void RequestSpriteIcon(WidgetSceneElement el)
    {
        if (el.SpriteKey.Length == 0 || el.SpriteResolvedAsset.Length == 0) return;
        var store = _external?.Assets;
        if (store == null) return;
        if (_requested.Contains(el.SpriteKey) || _failed.Contains(el.SpriteKey)) return;
        _requested.Add(el.SpriteKey);
        _diag.IconsRequested++;
        string key = el.SpriteKey, resolved = el.SpriteResolvedAsset;
        _iconLoader.EnqueueAsset(key, () => store.Read(resolved) ?? Array.Empty<byte>(),
            2048, 0, OnIconLoaded);
    }

    private void RequestIconAsset(string key, PackageAssetStore store, string resolved, uint tint)
    {
        if (_requested.Contains(key) || _failed.Contains(key)) return;
        _requested.Add(key);
        _diag.IconsRequested++;
        _iconLoader.EnqueueAsset(key, () => store.Read(resolved) ?? Array.Empty<byte>(),
            AssetDecodeSizePx, tint, OnIconLoaded);
    }

    /// <summary>
    /// 预加载图标位图（R1b）：按当前主题与 DPI 解析图标别名到包内资源变体，并与渲染器用同一键缓存。
    /// 覆盖外延 chrome、条目/元素图标、角标、控件内图标；未知别名统一回退 chrome.fallback。
    /// </summary>
    private void PreloadIcons()
    {
        bool light = _isLight;
        uint primary = IconTints.Primary(light);
        uint iconDefault = IconTints.IconDefault(light);
        uint secondary = IconTints.Secondary(light);
        void Req(string? alias, uint tint)
        {
            if (string.IsNullOrWhiteSpace(alias)) return;
            if (!IconKeys.TryBuild(_icons, alias, _dpiScale, light, tint, out string key, out var asset, out string resolved)) return;
            RequestIconAsset(key, asset.Store, resolved, tint);
        }

        // 外延 chrome 固定语义键
        Req("chrome.close", iconDefault);
        Req("chrome.edit", iconDefault);
        Req("chrome.settings", iconDefault);
        Req("chrome.fallback", iconDefault);
        Req("folder", iconDefault);
        Req("chrome.calendar", secondary);
        Req("chrome.chevronDown", secondary);
        Req(_scene.TitleIcon, iconDefault);
        Req(_scene.SettingsIcon, iconDefault);
        if (_scene.TopLeftVisible) Req(_scene.TopLeftIcon, iconDefault);
        foreach (var kv in _scene.PluginSlots) Req(kv.Value.Icon, iconDefault);
        foreach (var b in _scene.TopButtons) Req(b.Icon, iconDefault);
        foreach (var b in _scene.ExtensionButtons)
            Req(b.Icon, string.Equals(b.Tone, "danger", StringComparison.OrdinalIgnoreCase) ? IconTints.White : iconDefault);
        foreach (var kv in _scene.IconBadges) Req(kv.Value.Icon, primary);

        foreach (var item in _scene.Items)
        {
            Req(item.IconKey, primary);
            if (item.Elements == null) continue;
            foreach (var el in item.Elements)
            {
                if (el.IsImage || el.Type == "sprite") continue;
                string ctrl = (el.Control ?? "").Trim().ToLowerInvariant();
                if (ctrl == "date") Req("chrome.calendar", secondary);
                else if (ctrl == "dropdown") Req("chrome.chevronDown", secondary);
                if (!string.IsNullOrEmpty(el.Icon))
                {
                    bool ghost = ctrl == "button" && string.Equals((el.Tone ?? "").Trim(), "ghost", StringComparison.OrdinalIgnoreCase);
                    Req(el.Icon, ctrl == "button" && !ghost ? iconDefault : primary);
                }
            }
        }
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
            if (sceneItem.Elements != null)
            {
                for (int e = 0; e < sceneItem.Elements.Count; e++)
                {
                    var sceneEl = sceneItem.Elements[e];
                    if (sceneEl.IsImage) RequestAssetIcon(sceneEl);
                    else if (sceneEl.IsSprite) RequestSpriteIcon(sceneEl);
                }
            }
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
            else if (update.IsAsset)
            {
                // 包内图片资源解码/读取失败：记一次失败并保留占位（不重试，不回退 Shell）。
                _failed.Add(update.Path);
                _diag.IconsFailed++;
                if (_diag.Errors.Count < 40)
                    _diag.Errors.Add($"asset-fail: {Path.GetFileName(update.Path)} hr=0x{update.HResult:X8}");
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






    // ---------------- 窗口过程 ----------------

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        // 局部窗口：TrayPad 留白与圆角外属透明视觉区，返回 HTTRANSPARENT 让点击穿透到桌面；
        // 仅托盘矩形内交给客户区命中（DisplayList/chrome 同源裁决）。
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
        if (_scene.DropdownPopover != null && (msg == Win32.WM_KILLFOCUS
            || (msg == Win32.WM_ACTIVATE && (wParam.ToInt64() & 0xFFFF) == 0)))
        {
            _scene.DropdownPopover = null;
            RenderNow("dropdown-blur");
        }
        // 原位编辑：窗口真正失活（切换到其它应用）时提交，避免点击托盘内部时误结束编辑。
        if (_scene.InlineEdit != null && msg == Win32.WM_ACTIVATE && (wParam.ToInt64() & 0xFFFF) == 0
            && Environment.TickCount64 - _inlineEditStartMs > 300)
            CommitInlineEdit();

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
                else if (id == TIMER_TRANSITION)
                {
                    // 元素级过渡（R2）：16ms 节拍驱动重绘；全部收敛或窗口不可见时由 SyncTransitionTimer 停表。
                    if (_transitions.HasActive && Win32.IsWindowVisible(_hwnd)) RenderNow("transition");
                    else SyncTransitionTimer();
                }
                else if (id == TIMER_INLINE_CARET)
                {
                    var edit = _scene.InlineEdit;
                    if (edit != null)
                    {
                        edit.CaretVisible = !edit.CaretVisible;
                        _sigDirty = true;
                        RenderNow("inline-caret");
                    }
                    return IntPtr.Zero;
                }
                else if (id == TIMER_TOAST)
                {
                    _sigDirty = true; // toast 文本/透明度变化需越过空闲降载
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
                    // ScreenToClient 得到的是窗口客户区坐标；CursorForClient 按元素内坐标判定，需换算。
                    var (cex, cey) = CanvasToElem(pt.X, pt.Y);
                    Win32.SetCursor(CursorForClient(cex, cey));
                    return new IntPtr(1);
                }
                return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
            }
            case Win32.WM_MOUSEMOVE:
                OnMouseMove(lParam);
                return IntPtr.Zero;
            case Win32.WM_KEYDOWN:
                if (_scene.InlineEdit != null)
                {
                    OnInlineEditKeyDown((int)wParam.ToInt64());
                    return IntPtr.Zero;
                }
                return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
            case Win32.WM_CHAR:
            case Win32.WM_IME_CHAR:
                if (_scene.InlineEdit != null)
                {
                    OnInlineEditChar((int)wParam.ToInt64());
                    return IntPtr.Zero;
                }
                return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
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
            case Win32.WM_QUERYENDSESSION:
                // 系统关机/注销：允许结束，同时停掉刷新定时器，减少退出前的无用工作。
                PrepareForExit();
                return new IntPtr(1);
            case Win32.WM_CLOSE:
                Win32.DestroyWindow(_hwnd);
                return IntPtr.Zero;
            case Win32.WM_DESTROY:
                // Dispose() 先置 _disposed 再 DestroyWindow；此处为 false 说明是父窗口销毁等被动销毁
                if (!_disposed) _embedHostLost = true;
                StopWatcher();
                SyncHoverTimer(false);
                try { _renderer?.Dispose(); } catch { }
                _renderer = null;
                Instances.Remove(_hwnd);
                Log(_embedHostLost ? "destroy: host-lost" : "destroy");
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

    /// <summary>托盘左上角在局部窗口客户区中的坐标（恒为 TrayPad）。</summary>
    private int ElementCanvasX => _curX - CanvasOffsetX;
    private int ElementCanvasY => _curY - CanvasOffsetY;

    /// <summary>窗口客户区坐标（lParam）→ 元素内坐标（减去托盘左上在窗口客户区中的位置）。</summary>
    private (int x, int y) CanvasToElem(int cx, int cy) => (cx - ElementCanvasX, cy - ElementCanvasY);

    /// <summary>元素内坐标 → 局部交换链坐标（DisplayList 与渲染登记同源）。</summary>
    private (int x, int y) ElemToCanvas(int x, int y) => (x + TrayPad, y + TrayPad);

    /// <summary>窗口客户区坐标（lParam）→ 局部交换链坐标（渲染器/DisplayList/FontPopover 同源）。</summary>
    private (int x, int y) ClientToSurface(int cx, int cy) => (cx - ElementCanvasX + TrayPad, cy - ElementCanvasY + TrayPad);

    /// <summary>
    /// 条目命中：入参必须是「局部交换链坐标」（与渲染登记同源）。元素内坐标的调用方须先经 ElemToCanvas 换算。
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
    /// 合成下沉：chrome 命中用元素内坐标（x/y 相对元素原点），而 DisplayList 条目为局部交换链坐标。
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
        // 区 7 左下入口：插件可声明为纯静态图标（与渲染端 ChromeButtonEnabled 同源）。
        if (btn == TrayButton.Path && _external != null && !_scene.SettingsButtonInteractive)
            return TrayButton.None;
        // 宿主通用字号入口：仅在组件声明 frame.FontScale 时参与命中（与渲染端 ChromeButtonEnabled 同源）。
        if (btn == TrayButton.FontScale && _scene.FontScaleSpec == null)
            return TrayButton.None;
        if (btn >= TrayButton.ExtButtonBase && btn < TrayButton.ExtButtonBase + TrayButton.ExtButtonMax)
        {
            int idx = btn - TrayButton.ExtButtonBase;
            if (idx >= _scene.ExtensionButtons.Count || string.IsNullOrWhiteSpace(_scene.ExtensionButtons[idx].CommandId))
                return TrayButton.None;
        }
        if (btn >= TrayButton.DropdownBase && btn < TrayButton.DropdownBase + TrayButton.DropdownMax)
        {
            int idx = btn - TrayButton.DropdownBase;
            if (_scene.DropdownPopover == null || idx >= _scene.DropdownPopover.Options.Count)
                return TrayButton.None;
        }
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
        bool dropdownClosed = _scene.DropdownPopover != null;
        if (dropdownClosed) _scene.DropdownPopover = null;
        // 光晕随光标消失：即使此前未命中任何项，也需重绘清除最后一帧光晕
        if (hadPointer || popoverClosed || dropdownClosed)
        {
            _sigDirty = true;
            RenderNow("hover-leave");
        }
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
        else
        {
            SyncWindowPosition();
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
        // 局部窗口：按下快照取托盘矩形（屏坐标，不含 TrayPad 留白），供 ClampMove/吸附使用。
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

    /// <summary>按局部交换链 X 把浮动条轨道位置映射为实时字号倍率（与 DrawFontPopover 的 knob 计算严格互逆）。
    /// FontPopoverLayout 为局部交换链坐标，调用方需先经 ClientToSurface 换算。</summary>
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
            // ApplyAnimatedGeometry 已同步窗口位置/尺寸与静态区域，RenderNow 同批提交本帧。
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
                if (_external != null)
                {
                    if (_scene.SettingsButtonVisible && _scene.SettingsButtonInteractive)
                    {
                        // 外部组件：区 7 入口 → 组件可覆盖命令（如设置页的 "save"），默认 "settings"
                        string zone7Cmd = !string.IsNullOrWhiteSpace(_scene.SettingsCommandId)
                            ? _scene.SettingsCommandId : "settings";
                        Log($"widget-settings-requested: {zone7Cmd}");
                        InvokeWidgetCommand(zone7Cmd);
                    }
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
                else if (button >= TrayButton.ExtButtonBase && button < TrayButton.ExtButtonBase + TrayButton.ExtButtonMax)
                {
                    int idx = button - TrayButton.ExtButtonBase;
                    if (_external != null && idx >= 0 && idx < _scene.ExtensionButtons.Count)
                    {
                        string cmd = _scene.ExtensionButtons[idx].CommandId;
                        Log($"widget-ext-button: idx={idx} -> {cmd}");
                        InvokeWidgetCommand(cmd);
                    }
                }
                else if (button >= TrayButton.DropdownBase && button < TrayButton.DropdownBase + TrayButton.DropdownMax)
                {
                    int idx = button - TrayButton.DropdownBase;
                    var pop = _scene.DropdownPopover;
                    if (_external != null && pop != null && idx >= 0 && idx < pop.Options.Count)
                    {
                        string cmd = pop.CommandId, chosen = pop.Options[idx];
                        _scene.DropdownPopover = null;
                        Log($"widget-dropdown: idx={idx} -> {cmd} = {chosen}");
                        InvokeWidgetCommand(cmd, chosen);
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





    private void OnDpiChanged(IntPtr wParam, IntPtr lParam)
    {
        uint newDpi = (uint)(wParam.ToInt64() & 0xFFFF);
        if (newDpi > 0) _dpi = newDpi;
        _dpiScale = _dpi / 96.0;
        Log($"dpi-changed: {_dpi}");
        _metrics = QueryMetrics(out var source);
        _diag.MetricsSource = source;
        // 局部窗口：以托盘矩形（屏坐标）作为当前位置基准，不含 TrayPad 留白。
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
    /// 显示器/DPI 变化后刷新主屏基准并重新定位局部窗口（父窗口客户区原点可能已变化）。
    /// </summary>
    private void ResyncCanvasRect()
    {
        var (cx, cy, cw, ch) = VirtualCanvasRect();
        _canvasX = cx; _canvasY = cy; _canvasW = cw; _canvasH = ch;
        SyncWindowPosition();
    }

    private void ResetGeometryAfterMetricChange(int currentLeft, int currentTop)
    {
        StopAnimation();
        StopSnapAnim();
        _uiScale = _metrics.ChromeScale(_dpiScale);
        _trayPad = CalcTrayPad(_metrics, _dpiScale);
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
        SyncWindowPosition();
    }

    private DesktopMetrics QueryMetrics(out string source)
    {
        // DPI / 显示器变化后由 Catalog 使快照失效并统一重取；度量解析唯一实现在服务层。
        Catalog.Shared.Invalidate();
        var metrics = Catalog.Shared.Metrics;
        source = metrics.Source;
        return metrics;
    }

    /// <summary>退出前预收敛：停掉本窗口全部定时器与图标队列，避免退出期间仍在渲染/取缩略图。</summary>
    public void PrepareForExit()
    {
        if (_disposed) return;
        _iconLoader.Close();
        StopWatcher();
        SyncHoverTimer(false);
        try { Win32.KillTimer(_hwnd, (UIntPtr)TIMER_REFRESH); } catch { }
        try { Win32.KillTimer(_hwnd, (UIntPtr)TIMER_WIDGET); } catch { }
        try { Win32.KillTimer(_hwnd, (UIntPtr)TIMER_ANIMATION); } catch { }
        try { Win32.KillTimer(_hwnd, (UIntPtr)TIMER_SNAP_ANIM); } catch { }
        try { Win32.KillTimer(_hwnd, (UIntPtr)TIMER_SCROLL); } catch { }
        try { Win32.KillTimer(_hwnd, (UIntPtr)TIMER_SPIN); } catch { }
        try { Win32.KillTimer(_hwnd, (UIntPtr)TIMER_TOAST); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _iconLoader.Close();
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
