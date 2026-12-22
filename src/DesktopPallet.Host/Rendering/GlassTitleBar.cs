using System.Drawing;
using Vortice.Direct2D1;

namespace DesktopPallet.Host.Rendering;

/// <summary>
/// 一体化标题区的几何常量与关闭按钮矩形计算（不绘制独立玻璃条）。
/// 标题文字与关闭按钮直接浮在下方统一 Liquid Glass 面板上，与内容区融为一体；
/// 这里仅负责标题区高度与关闭按钮的命中/绘制矩形。
/// </summary>
internal static class GlassTitleBar
{
    /// <summary>标题区逻辑高度（逻辑像素 @96dpi，绘制时按 scale 缩放）。</summary>
    public const float LogicalHeight = 44f;

    /// <summary>关闭按钮边长（逻辑像素）。</summary>
    public const float CloseButtonSize = 46f;

    /// <summary>标题区总物理高度（含 scale）。</summary>
    public static float Height(float scale) => LogicalHeight * Math.Max(0.5f, scale);

    /// <summary>关闭按钮矩形（物理像素，位于标题区右端）。</summary>
    public static RectangleF CloseButtonRect(RectangleF titleBar, float scale)
    {
        float s = Math.Max(0.5f, scale);
        float size = CloseButtonSize * s;
        return new RectangleF(titleBar.Right - size, titleBar.Y, size, titleBar.Height);
    }
}
