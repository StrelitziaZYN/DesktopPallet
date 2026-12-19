using System.Drawing;

namespace DeskWidgets.Host.Rendering;

/// <summary>托盘外延工具区的按钮编号（也用于场景中的悬停/按压状态）。</summary>
internal static class TrayButton
{
    public const int None = -1;
    public const int Title = 0;
    public const int Close = 1;
    public const int Path = 2;
    public const int Opacity = 3;
}

internal readonly record struct ChromeLayout(
    RectangleF Title,
    RectangleF Close,
    RectangleF Path,
    RectangleF Opacity,
    RectangleF Popover,
    RectangleF SliderTrack,
    RectangleF SliderHit,
    RectangleF ScrollTrack);

/// <summary>
/// 四边 2/5 格宽的外延区布局（物理像素）：顶部左标题 / 顶部右关闭 / 左下更改路径 / 右下透明度 /
/// 右侧滚动条 / 透明度气泡（含滑杆，默认 80%）。
/// </summary>
internal static class TrayChrome
{
    public static ChromeLayout Compute(float w, float h, float scale, float extX, float extY, float gridHeight)
    {
        float s = Math.Max(0.5f, scale);
        float btn = 32f * s;

        float topPad = Math.Max(2f * s, (extY - btn) / 2f);
        float closeX = w - 7f * s - btn;
        var closeRect = new RectangleF(closeX, topPad, btn, btn);
        var titleRect = new RectangleF(4f * s, topPad, Math.Max(0f, closeX - 8f * s - 4f * s), btn);

        float bottomPad = Math.Max(2f * s, (extY - btn) / 2f);
        float bottomY = h - bottomPad - btn;
        var pathRect = new RectangleF(4f * s, bottomY, btn, btn);
        var opacityRect = new RectangleF(w - 4f * s - btn, bottomY, btn, btn);

        // 透明度气泡：右下按钮上方，窗口过窄时自动收窄避免溢出
        float popW = Math.Min(204f * s, Math.Max(96f * s, w - 8f * s));
        float popH = 64f * s;
        float popX = Math.Clamp(w - 10f * s - popW, 4f * s, Math.Max(4f * s, w - 4f * s - popW));
        float popY = Math.Max(4f * s, bottomY - 12f * s - popH);
        var popRect = new RectangleF(popX, popY, popW, popH);

        float trackX = popX + 12f * s;
        float trackW = Math.Max(8f * s, popW - 24f * s);
        float trackY = popY + 40f * s;
        float trackH = 4f * s;
        var sliderTrack = new RectangleF(trackX, trackY, trackW, trackH);
        var sliderHit = new RectangleF(trackX - 10f * s, trackY - 12f * s, trackW + 20f * s, trackH + 24f * s);

        // 右侧滚动条：位于显示区右侧外延带内，纵向与显示区高度对齐并上下内缩 10px
        float scrollW = 4f * s;
        float scrollX = w - 18f * s - scrollW;
        var scrollRect = new RectangleF(scrollX, extY + 10f * s, scrollW, Math.Max(1f, gridHeight - 20f * s));

        return new ChromeLayout(titleRect, closeRect, pathRect, opacityRect, popRect, sliderTrack, sliderHit, scrollRect);
    }

    public static int HitButton(in ChromeLayout layout, float x, float y)
    {
        if (layout.Close.Contains(x, y)) return TrayButton.Close;
        if (layout.Opacity.Contains(x, y)) return TrayButton.Opacity;
        if (layout.Path.Contains(x, y)) return TrayButton.Path;
        if (layout.Title.Contains(x, y)) return TrayButton.Title;
        return TrayButton.None;
    }
}
