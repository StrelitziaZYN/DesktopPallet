using System.Drawing;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Widgets;
using Vortice.Direct2D1;
using Vortice.Mathematics;

namespace DesktopPallet.Host.Rendering;

/// <summary>日历单元格：矩形、动作（prev / next / day:yyyy-MM-dd）与显示文本，绘制与命中同源。</summary>
internal readonly record struct CalendarCell(
    RectangleF Rect, string Action, string Text, bool Selected, bool Muted);

internal sealed record CalendarLayout(
    RectangleF HeaderLabel,
    List<CalendarCell> Cells)
{
    public string? Hit(float x, float y)
    {
        foreach (var c in Cells)
            if (c.Action.Length > 0 && c.Rect.Contains(x, y)) return c.Action;
        return null;
    }
}

/// <summary>
/// 八区外延日历对话框绘制（框架中立）：仅区 3 关闭按钮，功能区为年月翻页 + 星期表头 + 6 行日期网格。
/// 点击日期由调用方回传 yyyy-MM-dd 并自动关闭对话框。
/// </summary>
internal sealed partial class DialogRenderer
{
    public static CalendarLayout ComputeCalendar(int width, int height, float scale,
        DesktopMetrics metrics, int year, int month, DateOnly? selected)
    {
        float s = Math.Max(0.5f, scale);
        var fn = ExtWindowLayout.FunctionRect(width, height, metrics);
        float pad = 14f * s;
        float navW = 32f * s;
        float headerY = fn.Y + 8f * s;
        float headerH = 30f * s;
        var prev = new RectangleF(fn.X + pad, headerY, navW, headerH);
        var next = new RectangleF(fn.Right - pad - navW, headerY, navW, headerH);
        var headerLabel = new RectangleF(prev.Right + 4f * s, headerY,
            Math.Max(1f, next.X - prev.Right - 8f * s), headerH);

        var cells = new List<CalendarCell>(2 + 7 + 42);
        cells.Add(new CalendarCell(prev, "prev", "\uE76B", false, false));
        cells.Add(new CalendarCell(next, "next", "\uE76C", false, false));

        float weekY = headerY + headerH + 8f * s;
        float weekH = 22f * s;
        float colW = Math.Max(1f, (fn.Width - pad * 2f) / 7f);
        string[] weekdays = { "日", "一", "二", "三", "四", "五", "六" };
        for (int c = 0; c < 7; c++)
            cells.Add(new CalendarCell(new RectangleF(fn.X + pad + c * colW, weekY, colW, weekH),
                "", weekdays[c], false, true));

        float gridY = weekY + weekH + 4f * s;
        float rowH = Math.Min(32f * s, Math.Max(16f * s, (fn.Bottom - 6f * s - gridY) / 6f));
        int firstDow = (int)new DateOnly(year, month, 1).DayOfWeek;
        int days = DateTime.DaysInMonth(year, month);
        for (int i = 0; i < 42; i++)
        {
            int r = i / 7, c = i % 7;
            var rect = new RectangleF(fn.X + pad + c * colW + 2f * s,
                gridY + r * rowH + 1f * s, Math.Max(1f, colW - 4f * s), Math.Max(1f, rowH - 2f * s));
            int day = i - firstDow + 1;
            if (day < 1 || day > days)
            {
                cells.Add(new CalendarCell(rect, "", "", false, true));
                continue;
            }
            var d = new DateOnly(year, month, day);
            string action = "day:" + d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            cells.Add(new CalendarCell(rect, action, day.ToString(System.Globalization.CultureInfo.InvariantCulture),
                selected.HasValue && selected.Value == d, false));
        }
        return new CalendarLayout(headerLabel, cells);
    }

    public void DrawCalendar(DialogScene s, CalendarLayout layout, int year, int month,
        string hoverAction, string pressedAction)
    {
        var rt = _rt;
        if (rt == null) return;
        float sc = Math.Max(0.5f, s.Scale);
        EnsureFormats(s.Scale);
        bool light = s.IsLight;
        _display.BeginFrame();
        _surface.BeginFrame();

        RenderFrame.DrawDialogPanel(rt, _surface, new RectangleF(0.5f * sc, 0.5f * sc,
            Math.Max(1f, s.Width - 1f * sc), Math.Max(1f, s.Height - 1f * sc)), sc,
            light, s.AccentR, s.AccentG, s.AccentB);
        // 八区外延：仅区 3 右上关闭；标题与区 5 动作均隐藏。
        BuildExtChrome(s, sc, light);

        Color4 accent = Fluent2.C(s.AccentR, s.AccentG, s.AccentB);
        var accentBrush = Brush(rt, accent);
        var primaryBrush = Brush(rt, Fluent2.TextPrimary(light));
        var secondaryBrush = Brush(rt, Fluent2.TextSecondary(light));
        var subtleBrush = Brush(rt, Fluent2.SubtlePressed(light));
        float radius = 6f * sc;

        static Rect R(RectangleF r) => new(r.X, r.Y, r.Width, r.Height);

        if (_btnBoldFormat != null)
        {
            string label = $"{year} 年 {month} 月";
            rt.DrawText(label, _btnBoldFormat, R(layout.HeaderLabel), primaryBrush);
        }
        for (int i = 0; i < layout.Cells.Count; i++)
        {
            var c = layout.Cells[i];
            if (c.Rect.Width <= 0.5f || c.Rect.Height <= 0.5f) continue;
            string displayId = c.Action.Length > 0 ? $"calendar:{c.Action}" : "";
            if (displayId.Length > 0)
                _display.Add(DisplayIds.DialogElementBase + i, DisplayEntryKind.Button,
                    c.Rect, displayId, DisplayEntryState.Default, commandId: c.Action);

            bool hover = c.Action.Length > 0 && string.Equals(c.Action, hoverAction, StringComparison.Ordinal);
            bool pressed = c.Action.Length > 0 && string.Equals(c.Action, pressedAction, StringComparison.Ordinal);
            if (c.Action is "prev" or "next")
            {
                if (hover || pressed)
                    rt.FillRoundedRectangle(new RoundedRectangle(c.Rect, radius, radius), subtleBrush);
                if (_glyphFormat != null && c.Text.Length > 0)
                    rt.DrawText(c.Text, _glyphFormat, R(c.Rect), primaryBrush);
                continue;
            }
            if (c.Action.Length == 0)
            {
                if (_btnFormat != null && c.Text.Length > 0)
                    rt.DrawText(c.Text, _btnFormat, R(c.Rect), secondaryBrush);
                continue;
            }
            // 日期格：选中态强调色底 + 白字，悬浮/按下态中性半透明底。
            if (c.Selected)
                rt.FillRoundedRectangle(new RoundedRectangle(c.Rect, radius, radius), accentBrush);
            else if (hover || pressed)
                rt.FillRoundedRectangle(new RoundedRectangle(c.Rect, radius, radius), subtleBrush);
            if (_btnFormat != null && c.Text.Length > 0)
                rt.DrawText(c.Text, _btnFormat, R(c.Rect),
                    c.Selected ? Brush(rt, Fluent2.C(255, 255, 255)) : primaryBrush);
        }

        DisplayPainter.DrawFrame(rt, _display, PaintContext(s));
        RenderFrame.End(_surface, _display);
    }
}
