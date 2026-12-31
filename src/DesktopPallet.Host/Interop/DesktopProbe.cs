using System.Runtime.InteropServices;
using System.Text;
using DesktopPallet.Host.Native;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Shell;

namespace DesktopPallet.Host.Interop;

internal sealed class WindowNode
{
    public IntPtr Hwnd;
    public string Class = "";
    public string Text = "";
    public bool Visible;
    public int X, Y, W, H;
    public string Hex => Win32.HwndHex(Hwnd);
    public List<WindowNode> Children = new();
}

/// <summary>桌面窗口层级快照与 WorkerW 嵌入策略。仅做探测与挂接，不修改桌面设置。</summary>
internal static class DesktopProbe
{
    private const int MaxDepth = 4;

    public static List<WindowNode> CaptureTree()
    {
        var tops = new List<WindowNode>();
        Win32.EnumWindows((hwnd, _) =>
        {
            var cls = Win32.GetClassName(hwnd);
            var node = new WindowNode { Hwnd = hwnd, Class = cls, Text = Win32.GetWindowText(hwnd) };
            Win32.GetWindowRect(hwnd, out var rect);
            node.X = rect.Left; node.Y = rect.Top; node.W = rect.Width; node.H = rect.Height;
            node.Visible = Win32.IsWindowVisible(hwnd);
            CollectChildren(hwnd, node, 0);
            var hasDefView = ContainsClass(node, "SHELLDLL_DefView");
            if (cls is "Progman" or "WorkerW" || hasDefView || (cls == "Shell_TrayWnd"))
            {
                tops.Add(node);
            }
            return true;
        }, IntPtr.Zero);
        return tops;
    }

    private static void CollectChildren(IntPtr parent, WindowNode parentNode, int depth)
    {
        if (depth >= MaxDepth) return;
        var child = IntPtr.Zero;
        while (true)
        {
            child = Win32.FindWindowExW(parent, child, null, null);
            if (child == IntPtr.Zero) break;
            var cls = Win32.GetClassName(child);
            var node = new WindowNode { Hwnd = child, Class = cls, Text = Win32.GetWindowText(child) };
            Win32.GetWindowRect(child, out var rect);
            node.X = rect.Left; node.Y = rect.Top; node.W = rect.Width; node.H = rect.Height;
            node.Visible = Win32.IsWindowVisible(child);
            CollectChildren(child, node, depth + 1);
            parentNode.Children.Add(node);
        }
    }

    private static bool ContainsClass(WindowNode node, string cls)
    {
        if (node.Class == cls) return true;
        foreach (var c in node.Children)
        {
            if (ContainsClass(c, cls)) return true;
        }
        return false;
    }

    private static WindowNode? FindNode(WindowNode node, string cls)
    {
        if (node.Class == cls) return node;
        foreach (var c in node.Children)
        {
            var found = FindNode(c, cls);
            if (found != null) return found;
        }
        return null;
    }

    private static WindowNode? FindParentOf(WindowNode node, string childClass, out WindowNode? parent)
    {
        foreach (var c in node.Children)
        {
            if (c.Class == childClass && FindNode(c, "SHELLDLL_DefView") is null || c.Class == childClass && ContainsClass(c, "SHELLDLL_DefView"))
            {
                parent = node;
                return c;
            }
            var found = FindParentOf(c, childClass, out parent);
            if (found != null) return found;
        }
        parent = null;
        return null;
    }

    public sealed class DesktopLayerSnapshot
    {
        public List<WindowNode> Tops = new();
        public IntPtr ProgmanHwnd;
        public IntPtr DefViewHwnd;
        public string DefViewHex = "not found";
        public IntPtr DefViewParentHwnd;
        public string DefViewParentClass = "";
        public string DefViewParentHex = "";
        public IntPtr HostWorkerW;            // 承载 SHELLDLL_DefView 的 WorkerW / Progman
        public string HostWorkerWClass = "";
        public string HostWorkerWHex = "";
        public IntPtr WorkerWBehind;           // 位于 DefView 后面的 WorkerW（壁纸层）
        public string WorkerWBehindHex = "";
        public string Summary = "";
    }

    public static DesktopLayerSnapshot Capture(bool prepareWorkerW)
    {
        var snap = new DesktopLayerSnapshot();
        var tree = CaptureTree();
        if (prepareWorkerW && !TryLocate(tree, out _))
        {
            var progman = Win32.FindWindowW("Progman", null);
            if (progman != IntPtr.Zero)
            {
                // explorer 重启/僵死期间缩短同步等待，超时后按当前快照回退，由 Shell 重启退避重试补恢复
                Win32.SendMessageTimeoutW(progman, Win32.SHOW_DESKTOP_MSG_052C, IntPtr.Zero, IntPtr.Zero, 0x0002 /*SMTO_ABORTIFHUNG*/, 250, out _);
            }
            tree = CaptureTree();
        }
        snap.Tops = tree;
        TryLocate(tree, out _);
        LocateInto(snap, tree);
        return snap;
    }

    private static bool TryLocate(List<WindowNode> tops, out WindowNode? host)
    {
        host = null;
        foreach (var top in tops)
        {
            if (top.Class == "Progman" && ContainsClass(top, "SHELLDLL_DefView"))
            {
                host = top; return true;
            }
        }
        foreach (var top in tops)
        {
            if (top.Class == "WorkerW" && ContainsClass(top, "SHELLDLL_DefView"))
            {
                host = top; return true;
            }
        }
        // Progman 直接承载 SHELLDLL_DefView 的情况
        foreach (var top in tops)
        {
            if (top.Class == "Progman") { host = top; return true; }
        }
        return false;
    }

    private static void LocateInto(DesktopLayerSnapshot snap, List<WindowNode> tops)
    {
        var progman = Win32.FindWindowW("Progman", null);
        snap.ProgmanHwnd = progman;
        if (!TryLocate(tops, out var host) || host == null)
        {
            snap.Summary = "no Progman/WorkerW host found";
            return;
        }

        snap.HostWorkerW = host.Hwnd;
        snap.HostWorkerWClass = host.Class;
        snap.HostWorkerWHex = Win32.HwndHex(host.Hwnd);

        var defView = FindNode(host, "SHELLDLL_DefView");
        // 若 host 自身不是 DefView 的父级，则找直接父级
        if (defView != null)
        {
            snap.DefViewHwnd = defView.Hwnd;
            snap.DefViewHex = Win32.HwndHex(defView.Hwnd);
        }
        var parentNode = FindDirectParent(host, defView);
        if (parentNode != null)
        {
            snap.DefViewParentHwnd = parentNode.Hwnd;
            snap.DefViewParentClass = parentNode.Class;
            snap.DefViewParentHex = Win32.HwndHex(parentNode.Hwnd);
        }
        else if (defView != null)
        {
            snap.DefViewParentHwnd = Win32.GetParent(defView.Hwnd);
            snap.DefViewParentClass = Win32.GetClassName(snap.DefViewParentHwnd);
            snap.DefViewParentHex = Win32.HwndHex(snap.DefViewParentHwnd);
        }

        // 壁纸层 WorkerW：位于宿主 WorkerW 之后的下一个顶层 WorkerW
        if (host.Class == "WorkerW")
        {
            var behind = Win32.FindWindowExW(IntPtr.Zero, host.Hwnd, "WorkerW", null);
            if (behind != IntPtr.Zero)
            {
                snap.WorkerWBehind = behind;
                snap.WorkerWBehindHex = Win32.HwndHex(behind);
            }
        }

        snap.Summary = $"host={snap.HostWorkerWClass}@{snap.HostWorkerWHex}; defview={snap.DefViewHex}; defviewParent={snap.DefViewParentClass}@{snap.DefViewParentHex}; workerwBehind={snap.WorkerWBehindHex}";
    }

    private static WindowNode? FindDirectParent(WindowNode node, WindowNode? target)
    {
        if (target == null) return null;
        foreach (var c in node.Children)
        {
            if (ReferenceEquals(c, target)) return node;
            var r = FindDirectParent(c, target);
            if (r != null) return r;
        }
        return null;
    }

    /// <summary>
    /// 桌面图标网格原点（屏幕坐标，物理像素），作为网格对齐基准。
    /// 注意：桌面 SysListView32 覆盖整个虚拟屏幕（多显示器时其客户区原点 = 虚拟屏幕左上角）；
    /// 例如存在位于主屏上方的显示器时，客户区原点为 (0,-1080) 而非图标网格起点。
    /// 实测（LVM_GETITEMPOSITION）主屏图标的单元格 (0,0) 从主显示器左上角开始，
    /// 因此原点必须取主显示器 rcMonitor 左上角（标准坐标为 (0,0)），不能再直接用 ListView 客户区原点，
    /// 否则托盘网格会按 cellHeight 取模产生整体纵向/横向偏移（图标下沉）。
    /// </summary>
    public static bool TryGetListViewOrigin(DesktopLayerSnapshot snap, out int originX, out int originY)
    {
        originX = 0;
        originY = 0;
        if (snap.DefViewHwnd == IntPtr.Zero) return false;
        var listView = Win32.FindWindowExW(snap.DefViewHwnd, IntPtr.Zero, "SysListView32", null);
        if (listView == IntPtr.Zero) return false;

        // 主显示器（主屏左上角即图标网格原点）
        var mon = Win32.MonitorFromPoint(new Win32.POINT(0, 0), Win32.MONITOR_DEFAULTTONEAREST);
        if (mon != IntPtr.Zero)
        {
            var mi = new Win32.MONITORINFO { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Win32.MONITORINFO>() };
            if (Win32.GetMonitorInfoW(mon, ref mi))
            {
                originX = mi.rcMonitor.Left;
                originY = mi.rcMonitor.Top;
                return true;
            }
        }

        // 回退：单显示器/传统布局下 ListView 客户区原点与图标网格起点一致
        var pt = new Win32.POINT(0, 0);
        if (!Win32.ClientToScreen(listView, ref pt)) return false;
        originX = pt.X;
        originY = pt.Y;
        return true;
    }

    public static (string mode, IntPtr parent, string parentClass, string detail) Embed(IntPtr hwnd, DesktopLayerSnapshot snap, string requestedMode, int x, int y, int w, int h)
    {
        if (requestedMode == "top")
        {
            Win32.SetWindowPos(hwnd, Win32.HWND_TOP, x, y, w, h, Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);
            return ("top-level", IntPtr.Zero, "", "requested top-level mode");
        }

        // 1) 真桌面层：挂到承载桌面图标的 WorkerW/Progman 下，作为其子窗口（z 序压在 SHELLDLL_DefView 之上）
        var target = snap.HostWorkerW;
        if (target != IntPtr.Zero && requestedMode != "bottom")
        {
            var style = (long)Win32.GetWindowLongPtr(hwnd, Win32.GWL_STYLE).ToInt64();
            var newStyle = (style & ~(long)Win32.WS_POPUP) | Win32.WS_CHILD | Win32.WS_CLIPSIBLINGS;
            Win32.SetWindowLongPtr(hwnd, Win32.GWL_STYLE, new IntPtr(newStyle));
            Marshal.SetLastPInvokeError(0);
            IntPtr prevParent = Win32.SetParent(hwnd, target);
            int err = Marshal.GetLastWin32Error();
            var parentNow = Win32.GetParent(hwnd);
            if (parentNow == target)
            {
                // 父窗口坐标系换算（WorkerW 通常位于屏幕原点）
                var pt = new Win32.POINT(x, y);
                Win32.ScreenToClient(target, ref pt);
                Win32.SetWindowPos(hwnd, Win32.HWND_TOP, pt.X, pt.Y, w, h, Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);
                string okDetail = $"SetParent -> {snap.HostWorkerWClass}@{snap.HostWorkerWHex}; coords=({pt.X},{pt.Y})";
                LogEmbed("workerw-desktop", okDetail);
                return ("workerw-desktop", target, snap.HostWorkerWClass, okDetail);
            }
            LogEmbed("embed-fail", $"SetParent failed: target={snap.HostWorkerWClass}@{snap.HostWorkerWHex} prev={Win32.HwndHex(prevParent)} err={err} parentNow={Win32.HwndHex(parentNow)} exStyle={Win32.HwndHex(Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE))}; {snap.Summary}");
            // 失败：还原顶层样式
            Win32.SetParent(hwnd, IntPtr.Zero);
            newStyle = (style & ~(long)Win32.WS_CHILD) | Win32.WS_POPUP;
            Win32.SetWindowLongPtr(hwnd, Win32.GWL_STYLE, new IntPtr(newStyle));
        }

        // 2) 回退：无激活置底工具窗口
        var ex = (long)Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE).ToInt64();
        ex |= Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE;
        Win32.SetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE, new IntPtr(ex));
        Win32.SetWindowPos(hwnd, Win32.HWND_BOTTOM, x, y, w, h, Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);
        LogEmbed("bottom-most", $"target=0? {snap.HostWorkerW == IntPtr.Zero}; requestedMode={requestedMode}; {snap.Summary}");
        return ("bottom-most", IntPtr.Zero, "", "WorkerW embed unavailable -> bottom-most tool window");
    }

    /// <summary>把桌面层嵌入结果写入 host.log，便于现场排查 Win+D 常驻失效原因。</summary>
    private static void LogEmbed(string mode, string detail)
    {
        if (!DesktopPallet.Core.ConfigPaths.HostLogEnabled) return;
        try
        {
            Directory.CreateDirectory(DesktopPallet.Core.ConfigPaths.RootDirectory);
            File.AppendAllText(DesktopPallet.Core.ConfigPaths.HostLogFile,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} embed: mode={mode}; {detail}{Environment.NewLine}");
        }
        catch
        {
            // 日志失败不影响窗口创建
        }
    }
}
