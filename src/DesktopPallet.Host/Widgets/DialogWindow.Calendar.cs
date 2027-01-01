using System.Drawing;
using System.Globalization;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Rendering;

namespace DesktopPallet.Host.Widgets;

/// <summary>
/// 日历对话框的统一帧实现：功能区为「年月翻页 + 星期表头 + 6 行日期网格」的内置内容帧，
/// 由 WidgetRenderer 按通用 label / button 控件绘制与命中（元素命令 cal:prev / cal:next / cal:day:yyyy-MM-dd）。
/// </summary>
internal sealed partial class DialogWindow
{
    private const string CalPrevCommand = "cal:prev";
    private const string CalNextCommand = "cal:next";
    private const string CalDayPrefix = "cal:day:";

    /// <summary>日历对话框的统一帧绘制入口。</summary>
    private void DrawCalendarUnified()
    {
        var frame = BuildCalendarFrame();
        DrawWidgetFrame(frame, 4, 2, ms =>
        {
            // 元素级悬停高光：渲染器只对声明了命令的元素（翻页 / 日期格）点亮。
            ms.HoverIndex = 0;
        });
    }

    /// <summary>
    /// 日历内置内容帧：单个 4×2 条目铺满功能区，元素坐标（逻辑像素，相对功能区原点）与旧专用日历布局同源。
    /// </summary>
    private WidgetFrame BuildCalendarFrame()
    {
        float s = Math.Max(0.5f, _scale);
        var fn = ExtWindowLayout.FunctionRect(_state.Width, _state.Height, _metrics);
        float fw = Math.Max(1f, fn.Width / s);
        float fh = Math.Max(1f, fn.Height / s);
        const float pad = 14f, navW = 32f, headerY = 8f, headerH = 30f;
        float nextX = Math.Max(pad, fw - pad - navW);
        float headerX = pad + navW + 4f;
        float headerW = Math.Max(1f, nextX - (pad + navW) - 8f);
        float weekY = headerY + headerH + 8f;
        const float weekH = 22f;
        float colW = Math.Max(1f, (fw - pad * 2f) / 7f);
        float gridY = weekY + weekH + 4f;
        float rowH = Math.Min(32f, Math.Max(16f, (fh - 6f - gridY) / 6f));

        var frame = new WidgetFrame { Title = "", Icon = "", ShowSettingsButton = false };
        var els = new List<WidgetFrameElement>();

        els.Add(new WidgetFrameElement
        {
            Control = "button", Tone = "ghost", Icon = "chevronLeft", CommandId = CalPrevCommand,
            X = pad, Y = headerY, W = navW, H = headerH,
        });
        els.Add(new WidgetFrameElement
        {
            Control = "button", Tone = "ghost", Icon = "chevronRight", CommandId = CalNextCommand,
            X = nextX, Y = headerY, W = navW, H = headerH,
        });
        els.Add(new WidgetFrameElement
        {
            Control = "label", Text = $"{_calYear} 年 {_calMonth} 月", CellAnchor = "center",
            X = headerX, Y = headerY, W = headerW, H = headerH,
        });

        string[] weekdays = { "日", "一", "二", "三", "四", "五", "六" };
        for (int c = 0; c < 7; c++)
        {
            els.Add(new WidgetFrameElement
            {
                Control = "label", Tone = "muted", Text = weekdays[c], CellAnchor = "center",
                X = pad + c * colW, Y = weekY, W = colW, H = weekH,
            });
        }

        DateOnly? selected = _calendarOptions != null && _calYear == _calendarOptions.Year
            && _calMonth == _calendarOptions.Month
            ? new DateOnly(_calYear, _calMonth, Math.Clamp(_calDay, 1, DateTime.DaysInMonth(_calYear, _calMonth)))
            : null;
        int firstDow = (int)new DateOnly(_calYear, _calMonth, 1).DayOfWeek;
        int days = DateTime.DaysInMonth(_calYear, _calMonth);
        for (int i = 0; i < 42; i++)
        {
            int r = i / 7, c = i % 7;
            int day = i - firstDow + 1;
            if (day < 1 || day > days) continue;
            var d = new DateOnly(_calYear, _calMonth, day);
            bool isSelected = selected.HasValue && selected.Value == d;
            els.Add(new WidgetFrameElement
            {
                Control = "button", Tone = isSelected ? "selected" : "ghost",
                Text = day.ToString(CultureInfo.InvariantCulture),
                CommandId = CalDayPrefix + d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                CellAnchor = "center",
                X = pad + c * colW + 2f, Y = gridY + r * rowH + 1f,
                W = Math.Max(1f, colW - 4f), H = Math.Max(1f, rowH - 2f),
            });
        }

        frame.Items.Add(new WidgetFrameItem
        {
            SpanCols = 4, SpanRows = 2, GridCol = 0, GridRow = 0,
            Elements = els,
        });
        return frame;
    }

    /// <summary>命中日历内容元素上的命令（翻页 / 日期格）；无命中返回 null。</summary>
    private string? HitCalendarCommand(float x, float y)
    {
        if (_widgetRenderer == null || _mode != DialogMode.Calendar) return null;
        if (_widgetRenderer.Display.Entries.Count == 0) DrawCalendarUnified();
        return _widgetRenderer.HitElementCommand(0, x, y);
    }
}
