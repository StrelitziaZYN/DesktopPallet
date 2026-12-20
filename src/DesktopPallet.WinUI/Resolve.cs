using DesktopPallet.Core;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Native;

namespace DesktopPallet.WinUI;

/// <summary>桌面实时度量解析与主题判定（与 V2.0 宿主同一套 Shell/注册表/SPI 数据源）。</summary>
internal static class DesktopState
{
    public static (DesktopMetrics Metrics, DesktopProbe.DesktopLayerSnapshot Snap, uint Dpi) ResolveDesktop()
    {
        var snap = DesktopProbe.Capture(prepareWorkerW: true);
        uint dpi = Win32.GetDpiForSystem();
        DesktopProbe.TryGetListViewOrigin(snap, out var ox, out var oy);
        var live = ShellBridge.QueryDesktopViewMetrics(snap.DefViewHwnd);
        var reg = MetricsResolver.ReadRegistryMetrics();
        var spi = MetricsResolver.ReadSpi();
        var metrics = MetricsResolver.Resolve(dpi, live, reg, spi, ox, oy);
        return (metrics, snap, dpi);
    }

    public static bool ResolveIsLight(string themeMode)
    {
        string mode = ThemeModes.Normalize(themeMode);
        if (mode == ThemeModes.Light) return true;
        if (mode == ThemeModes.Dark) return false;
        try { return MetricsResolver.ReadAppsUseLightTheme(); } catch { return true; }
    }

    /// <summary>为主显示器工作区找一个不与现有条目重叠的网格空位；找不到则 24px 级联偏移兜底。</summary>
    public static (int X, int Y) FindFreeSlot(AppConfig cfg, DesktopMetrics metrics, int cols, int rows)
    {
        int cw = Math.Max(32, metrics.CellWidth);
        int ch = Math.Max(32, metrics.CellHeight);
        int w = metrics.GridWidth(cols);
        int h = metrics.GridHeight(rows);

        int left = 0, top = 0, right = Win32.GetSystemMetrics(0), bottom = Win32.GetSystemMetrics(1);
        try
        {
            var mon = Win32.MonitorFromPoint(new Win32.POINT(8, 8), Win32.MONITOR_DEFAULTTONEAREST);
            var mi = new Win32.MONITORINFO { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Win32.MONITORINFO>() };
            if (mon != IntPtr.Zero && Win32.GetMonitorInfoW(mon, ref mi))
            {
                left = mi.rcWork.Left;
                top = mi.rcWork.Top;
                right = mi.rcWork.Right;
                bottom = mi.rcWork.Bottom;
            }
        }
        catch
        {
        }

        var occupied = new List<(int X, int Y, int W, int H)>();
        foreach (var e in cfg.Widgets)
        {
            occupied.Add((e.X, e.Y, metrics.GridWidth(e.Columns), metrics.GridHeight(e.Rows)));
        }

        for (int y = top + 8; y + h <= bottom; y += ch)
        {
            for (int x = left + 8; x + w <= right; x += cw)
            {
                bool hit = occupied.Any(o => x < o.X + o.W && o.X < x + w && y < o.Y + o.H && o.Y < y + h);
                if (!hit) return (x, y);
            }
        }

        int cascade = 24 * (occupied.Count % 8);
        int fx = Math.Clamp(left + 8 + cascade, left, Math.Max(left, right - w));
        int fy = Math.Clamp(top + 8 + cascade, top, Math.Max(top, bottom - h));
        return (fx, fy);
    }
}
