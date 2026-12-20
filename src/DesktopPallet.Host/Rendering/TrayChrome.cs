using System.Drawing;

namespace DesktopPallet.Host.Rendering;

/// <summary>托盘外延工具区的按钮编号（也用于场景中的悬停/按压状态）。</summary>
internal static class TrayButton
{
    public const int None = -1;
    public const int Title = 0;
    public const int Close = 1;
    public const int Path = 2;
    public const int Opacity = 3;
    public const int TopLeft = 4;
}

internal readonly record struct ChromeLayout(
    RectangleF Title,
    RectangleF Close,
    RectangleF Path,
    RectangleF Opacity,
    RectangleF Popover,
    RectangleF SliderTrack,
    RectangleF SliderHit,
    RectangleF ScrollTrack,
    RectangleF TopLeft);

/// <summary>
/// 四边 2/5 格宽的外延区布局（物理像素）：右上关闭 / 底部左侧更改路径 / 底部居中文件夹标题 /
/// 底部右侧透明度 / 右侧滚动条 / 透明度气泡（含滑杆，默认 80%）。
/// 所有尺寸以 scale（= DPI 缩放 × 桌面图标逻辑尺寸 / 48）为基准，随桌面图标大小同步缩放。
/// </summary>
internal static class TrayChrome
{
    // 底部工具区三图标（标题文件夹 / 更改路径 / 透明度）共用的图标盒与间距系数。
    // 布局计算与绘制必须引用同一组常量，否则可用文字宽会被多减/少减，导致文件名被截断。
    public const float IconBoxFactor = 20f;
    public const float IconGapFactor = 6f;
    public const float TitlePadFactor = 7f;

    public static ChromeLayout Compute(float w, float h, float scale, float extX, float extY, float gridHeight, float titleTextWidth = 0f)
    {
        float s = Math.Max(0.5f, scale);
        float btn = 32f * s;

        // 右上角关闭按钮：右边缘与底部「透明度」按钮严格对齐（同一右内边距）
        float topPad = Math.Max(2f * s, (extY - btn) / 2f);
        float closeX = w - 4f * s - btn;
        var closeRect = new RectangleF(closeX, topPad, btn, btn);

        // 左上角槽位按钮（widget 通过 frame.Slots 声明；左边缘与底部「更改路径/设置」按钮严格对齐）
        var topLeftRect = new RectangleF(4f * s, topPad, btn, btn);

        // 底部工具带：左下更改路径、右下透明度；上下工具带使用相同的内边距与按钮尺寸
        float bottomPad = Math.Max(2f * s, (extY - btn) / 2f);
        float bottomY = h - bottomPad - btn;
        var pathRect = new RectangleF(4f * s, bottomY, btn, btn);
        var opacityRect = new RectangleF(w - 4f * s - btn, bottomY, btn, btn);

        // 文件夹标题：位于底部两个按钮之间并水平居中。
        // 阴影框与触发区共用同一个 titleRect，宽度严格按内容自适应：
        //   图标盒 + 间距 + 实测文字宽 + 左右内边距，使完整文件名可见且框贴合内容。
        // 仅当托盘过窄（超出 maxTitleW）时才收窄，由绘制端以省略号截断。
        float iconBox = IconBoxFactor * s;
        float gap = IconGapFactor * s;
        float padX = TitlePadFactor * s;
        float sideReserve = 4f * s + btn + 6f * s;
        float maxTitleW = Math.Max(0f, w - sideReserve * 2f);
        float contentW = titleTextWidth > 0.5f
            ? iconBox + gap + titleTextWidth
            : iconBox + gap;
        float titleW = Math.Clamp(contentW + padX * 2f, 0f, maxTitleW);
        var titleRect = new RectangleF((w - titleW) / 2f, bottomY, titleW, btn);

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

        // 右侧滚动条：位于显示区右侧外延带内，纵向与显示区高度对齐并上下内缩
        float scrollW = 4f * s;
        float scrollX = w - 18f * s - scrollW;
        var scrollRect = new RectangleF(scrollX, extY + 10f * s, scrollW, Math.Max(1f, gridHeight - 20f * s));

        return new ChromeLayout(titleRect, closeRect, pathRect, opacityRect, popRect, sliderTrack, sliderHit, scrollRect, topLeftRect);
    }

    public static int HitButton(in ChromeLayout layout, float x, float y)
    {
        if (layout.Close.Contains(x, y)) return TrayButton.Close;
        if (layout.Opacity.Contains(x, y)) return TrayButton.Opacity;
        if (layout.Path.Contains(x, y)) return TrayButton.Path;
        if (layout.Title.Contains(x, y)) return TrayButton.Title;
        if (layout.TopLeft.Contains(x, y)) return TrayButton.TopLeft;
        return TrayButton.None;
    }
}
