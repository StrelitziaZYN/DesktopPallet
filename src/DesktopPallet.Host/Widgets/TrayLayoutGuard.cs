using System.Runtime.InteropServices;
using DesktopPallet.Core;
using DesktopPallet.Host.Native;

namespace DesktopPallet.Host.Widgets;

/// <summary>托盘外框矩形（屏幕物理像素，含四边外延工具区）。</summary>
internal readonly record struct TrayRect(int X, int Y, int W, int H)
{
    public int Left => X;
    public int Top => Y;
    public int Right => X + W;
    public int Bottom => Y + H;

    public bool Overlaps(TrayRect other) =>
        X < other.Right && Right > other.X && Y < other.Bottom && Bottom > other.Y;
}

/// <summary>
/// 托盘几何约束：所有托盘必须保持互斥（外框不相交）且完整位于所在显示器的工作区内。
/// 位置按桌面图标网格吸附：窗口外框左上角 = 网格原点 + 整数格 + (-2/5 格外延)。
/// 移动、缩放、创建、配置热更新、DPI/分辨率切换统一走这里校验。
/// </summary>
internal static class TrayLayoutGuard
{
    public static TrayRect GetWorkArea(int centerX, int centerY)
    {
        try
        {
            var pt = new Win32.POINT { X = centerX, Y = centerY };
            var mon = Win32.MonitorFromPoint(pt, Win32.MONITOR_DEFAULTTONEAREST);
            if (mon != IntPtr.Zero)
            {
                var mi = new Win32.MONITORINFO
                {
                    cbSize = (uint)Marshal.SizeOf<Win32.MONITORINFO>(),
                };
                if (Win32.GetMonitorInfoW(mon, ref mi))
                {
                    var r = mi.rcWork;
                    return new TrayRect(r.Left, r.Top, Math.Max(1, r.Right - r.Left), Math.Max(1, r.Bottom - r.Top));
                }
            }
        }
        catch
        {
            // 回退虚拟桌面
        }

        int vx = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
        int vy = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
        int vw = Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN));
        int vh = Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN));
        return new TrayRect(vx, vy, vw, vh);
    }

    public static TrayRect GetWorkAreaForRect(int x, int y, int w, int h) =>
        GetWorkArea(x + w / 2, y + h / 2);

    public static bool IsInside(TrayRect rect, TrayRect work) =>
        rect.X >= work.X && rect.Y >= work.Y && rect.Right <= work.Right && rect.Bottom <= work.Bottom;

    public static bool OverlapsAny(TrayRect rect, IReadOnlyList<TrayRect> others)
    {
        for (int i = 0; i < others.Count; i++)
        {
            if (rect.Overlaps(others[i])) return true;
        }
        return false;
    }

    private static int ClampInt(int v, int min, int max) => max < min ? min : Math.Max(min, Math.Min(max, v));

    private static int FloorDiv(int a, int b) => (int)Math.Floor(a / (double)b);
    private static int CeilDiv(int a, int b) => (int)Math.Ceiling(a / (double)b);

    private static TrayRect MakeLatticeRect(DesktopMetrics m, int col, int row, int cols, int rows)
    {
        int cw = Math.Max(1, m.CellWidth);
        int ch = Math.Max(1, m.CellHeight);
        int extX = WidgetGeometry.ExtX(m);
        int extY = WidgetGeometry.ExtY(m);
        int x = m.GridOriginX + col * cw - extX;
        int y = m.GridOriginY + row * ch - extY;
        int w = WidgetGeometry.PanelWidth(m, cols);
        int h = WidgetGeometry.PanelHeight(m, rows);
        return new TrayRect(x, y, w, h);
    }

    /// <summary>
    /// 计算一组可放置的列/行数（超出工作区可容纳的大小时自动收紧）与窗口位置：
    /// 优先期望位置吸附到的网格，若与其它托盘重叠/越界则选择最近的合法网格格位。
    /// </summary>
    public static (int X, int Y, int Columns, int Rows) ResolvePlacement(
        DesktopMetrics m, int columns, int rows, int desiredX, int desiredY, IntPtr excludeHwnd)
    {
        int cw = Math.Max(1, m.CellWidth);
        int ch = Math.Max(1, m.CellHeight);
        int extX = WidgetGeometry.ExtX(m);
        int extY = WidgetGeometry.ExtY(m);

        // 先以期望位置所在显示器的工作区为准；超大窗口收紧到工作区可容纳的最大整格
        var work = GetWorkArea(desiredX + 64, desiredY + 64);
        int maxFitCols = Math.Max(WidgetLimits.MinColumns, (work.W - 2 * extX) / cw);
        int maxFitRows = Math.Max(WidgetLimits.MinRows, (work.H - 2 * extY) / ch);
        columns = Math.Clamp(columns, WidgetLimits.MinColumns, Math.Min(WidgetLimits.MaxColumns, maxFitCols));
        rows = Math.Clamp(rows, WidgetLimits.MinRows, Math.Min(WidgetLimits.MaxRows, maxFitRows));

        int w = WidgetGeometry.PanelWidth(m, columns);
        int h = WidgetGeometry.PanelHeight(m, rows);
        var (sx, sy) = WidgetGeometry.SnapWindow(m, desiredX, desiredY);
        int originX = m.GridOriginX;
        int originY = m.GridOriginY;

        int minCol = CeilDiv(work.X + extX - originX, cw);
        int maxCol = FloorDiv(work.Right - w + extX - originX, cw);
        int minRow = CeilDiv(work.Y + extY - originY, ch);
        int maxRow = FloorDiv(work.Bottom - h + extY - originY, ch);

        if (maxCol < minCol || maxRow < minRow)
        {
            // 极端情况：工作区小到放不下最小整格；仍保证外框左上不越出工作区
            int fx = ClampInt(sx, work.X, Math.Max(work.X, work.Right - w));
            int fy = ClampInt(sy, work.Y, Math.Max(work.Y, work.Bottom - h));
            return (fx, fy, columns, rows);
        }

        int col0 = ClampInt((int)Math.Round((sx + extX - originX) / (double)cw, MidpointRounding.AwayFromZero), minCol, maxCol);
        int row0 = ClampInt((int)Math.Round((sy + extY - originY) / (double)ch, MidpointRounding.AwayFromZero), minRow, maxRow);
        var others = WidgetWindow.GetOtherTargetRects(excludeHwnd);

        // 扫描附近所有合法网格位置，取与期望格位最近（格距平方最小，其次偏好最小位移）的不重叠位置
        int bestX = 0, bestY = 0;
        long bestScore = long.MaxValue;
        bool found = false;
        for (int c = minCol; c <= maxCol; c++)
        {
            for (int r = minRow; r <= maxRow; r++)
            {
                var rect = MakeLatticeRect(m, c, r, columns, rows);
                if (OverlapsAny(rect, others)) continue;
                long dc = c - col0;
                long dr = r - row0;
                long score = dc * dc + dr * dr;
                if (score < bestScore)
                {
                    bestScore = score;
                    bestX = rect.X;
                    bestY = rect.Y;
                    found = true;
                    if (score == 0) return (bestX, bestY, columns, rows);
                }
            }
        }
        if (found) return (bestX, bestY, columns, rows);

        // 桌面完全放满：保持在工作区内（不回退到越界）
        int lx = ClampInt(MakeLatticeRect(m, col0, row0, columns, rows).X, work.X, Math.Max(work.X, work.Right - w));
        int ly = ClampInt(MakeLatticeRect(m, col0, row0, columns, rows).Y, work.Y, Math.Max(work.Y, work.Bottom - h));
        return (lx, ly, columns, rows);
    }

    /// <summary>拖动过程中的实时约束：外框限制在工作区内，且不得进入其它托盘区域（贴边滑动，不走位到对方区域）。</summary>
    public static (int X, int Y) ClampMove(
        DesktopMetrics m, int targetX, int targetY, int w, int h, int oldX, int oldY, IntPtr excludeHwnd)
    {
        var work = GetWorkAreaForRect(targetX, targetY, w, h);
        int minX = work.X;
        int maxX = Math.Max(work.X, work.Right - w);
        int minY = work.Y;
        int maxY = Math.Max(work.Y, work.Bottom - h);

        int x = ClampInt(targetX, minX, maxX);
        int y = ClampInt(targetY, minY, maxY);
        var others = WidgetWindow.GetOtherTargetRects(excludeHwnd);
        if (others.Count == 0) return (x, y);

        for (int iter = 0; iter < 3; iter++)
        {
            bool changed = false;
            foreach (var o in others)
            {
                if (!new TrayRect(x, y, w, h).Overlaps(o)) continue;

                bool oldLeft = oldX + w <= o.X;
                bool oldRight = oldX >= o.Right;
                bool oldAbove = oldY + h <= o.Y;
                bool oldBelow = oldY >= o.Bottom;

                if (oldLeft || oldRight || oldAbove || oldBelow)
                {
                    if ((oldLeft || oldRight) && (oldAbove || oldBelow))
                    {
                        // 位于对方斜角：沿本帧移动较多的轴贴边，另一轴可继续滑动
                        int dx = x - oldX;
                        int dy = y - oldY;
                        if (Math.Abs(dx) >= Math.Abs(dy))
                            x = oldLeft ? o.X - w : o.Right;
                        else
                            y = oldAbove ? o.Y - h : o.Bottom;
                    }
                    else if (oldLeft) x = o.X - w;
                    else if (oldRight) x = o.Right;
                    else if (oldAbove) y = o.Y - h;
                    else if (oldBelow) y = o.Bottom;
                }
                else
                {
                    // 旧位置本已相交（异常数据兜底）：按中心相对方向推出
                    int cx = x + w / 2, cy = y + h / 2;
                    int ox = o.X + o.W / 2, oy = o.Y + o.H / 2;
                    if (Math.Abs(cx - ox) >= Math.Abs(cy - oy))
                        x = cx >= ox ? o.Right : o.X - w;
                    else
                        y = cy >= oy ? o.Bottom : o.Y - h;
                }

                x = ClampInt(x, minX, maxX);
                y = ClampInt(y, minY, maxY);
                changed = true;
            }
            if (!changed) break;
        }
        return (x, y);
    }

    /// <summary>
    /// 四边/四角缩放约束：锚定未拖动的一侧，在不超过所在显示器工作区、不与其它托盘重叠的前提下，
    /// 取不超过请求列数/行数的最大合法整格尺寸（仅拖一个方向时另一方向保持不变）。
    /// </summary>
    public static bool ResolveResize(
        DesktopMetrics m, int edges, int startCols, int startRows, TrayRect startRect, int dx, int dy, IntPtr excludeHwnd,
        out int columns, out int rows, out int x, out int y)
    {
        int cw = Math.Max(1, m.CellWidth);
        int ch = Math.Max(1, m.CellHeight);
        int extX = WidgetGeometry.ExtX(m);
        int extY = WidgetGeometry.ExtY(m);
        int extX2 = extX * 2;
        int extY2 = extY * 2;

        bool horizontal = (edges & (1 | 4)) != 0; // EdgeLeft | EdgeRight
        bool vertical = (edges & (2 | 8)) != 0;   // EdgeTop | EdgeBottom

        int wantCols = startCols;
        int wantRows = startRows;
        if ((edges & 4) != 0) // right
            wantCols = (int)Math.Round((startRect.W + dx - extX2) / (double)cw, MidpointRounding.AwayFromZero);
        else if ((edges & 1) != 0) // left
            wantCols = (int)Math.Round((startRect.W - dx - extX2) / (double)cw, MidpointRounding.AwayFromZero);
        if ((edges & 8) != 0) // bottom
            wantRows = (int)Math.Round((startRect.H + dy - extY2) / (double)ch, MidpointRounding.AwayFromZero);
        else if ((edges & 2) != 0) // top
            wantRows = (int)Math.Round((startRect.H - dy - extY2) / (double)ch, MidpointRounding.AwayFromZero);

        wantCols = Math.Clamp(wantCols, WidgetLimits.MinColumns, WidgetLimits.MaxColumns);
        wantRows = Math.Clamp(wantRows, WidgetLimits.MinRows, WidgetLimits.MaxRows);

        var work = GetWorkAreaForRect(startRect.X, startRect.Y, startRect.W, startRect.H);
        var others = WidgetWindow.GetOtherTargetRects(excludeHwnd);

        bool TryCandidate(int c, int r, out int rx, out int ry)
        {
            rx = startRect.X;
            ry = startRect.Y;
            int nw = WidgetGeometry.PanelWidth(m, c);
            int nh = WidgetGeometry.PanelHeight(m, r);
            int nx = startRect.X;
            int ny = startRect.Y;
            if ((edges & 1) != 0) nx = startRect.Right - nw;
            if ((edges & 2) != 0) ny = startRect.Bottom - nh;
            var (sx, sy) = WidgetGeometry.SnapWindow(m, nx, ny);
            var rect = new TrayRect(sx, sy, nw, nh);
            if (!IsInside(rect, work)) return false;
            if (OverlapsAny(rect, others)) return false;
            rx = sx;
            ry = sy;
            return true;
        }

        if (horizontal && !vertical)
        {
            for (int c = wantCols; c >= WidgetLimits.MinColumns; c--)
            {
                if (TryCandidate(c, startRows, out x, out y))
                {
                    columns = c;
                    rows = startRows;
                    return true;
                }
            }
        }
        else if (vertical && !horizontal)
        {
            for (int r = wantRows; r >= WidgetLimits.MinRows; r--)
            {
                if (TryCandidate(startCols, r, out x, out y))
                {
                    columns = startCols;
                    rows = r;
                    return true;
                }
            }
        }
        else if (horizontal && vertical)
        {
            var (bx, by) = (startRect.X, startRect.Y);
            var (bc, br) = (startCols, startRows);
            int bestArea = -1;
            for (int c = wantCols; c >= WidgetLimits.MinColumns; c--)
            {
                for (int r = wantRows; r >= WidgetLimits.MinRows; r--)
                {
                    if (c * r <= bestArea) break;
                    if (TryCandidate(c, r, out var tx, out var ty))
                    {
                        bestArea = c * r;
                        bc = c;
                        br = r;
                        bx = tx;
                        by = ty;
                        break;
                    }
                }
            }
            if (bestArea > 0)
            {
                columns = bc;
                rows = br;
                x = bx;
                y = by;
                return true;
            }
        }

        // 保持原尺寸/原位置（原状态本身合法）
        columns = startCols;
        rows = startRows;
        x = startRect.X;
        y = startRect.Y;
        return false;
    }
}
