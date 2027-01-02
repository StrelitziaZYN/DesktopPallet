using System.Drawing;
using Vortice.Direct2D1;
using Vortice.Mathematics;

namespace DesktopPallet.Host.Rendering;

/// <summary>
/// 自绘 Liquid Glass 面板：纯白（深色主题为中性深灰）90% 不透明度基底 + 同一路径的灰色 1px 细边框。
///
/// 【边缘规则（硬性）】填充与描边必须共用同一个 <see cref="RoundedRectangle"/> 路径
/// （同一 rect、同一 radius，不做 inset 内缩、不叠加第二层轮廓）。
/// 任何"内缩矩形 + 半径递减"或"系统 DWM 圆角 + 自绘圆角"都会让两条圆弧半径不同，
/// 在圆角处留下月牙形空隙。窗口形状完全由本面板决定，DWM 系统圆角必须关闭。
///
/// 面板不再绘制渐变 rimlight：边框统一用 Fluent2.StrokeDefault（浅色黑 30 / 深色白 34）
/// 与 Fluent2.StrokeThin（1 物理像素），不随光标变化。
/// 悬浮框 lens 与按钮 hover 的光照仍由 GlassLight / HoverHighlight 独立负责。
/// </summary>
internal static class LiquidGlass
{
    /// <summary>托盘玻璃基底不透明度：90%（230/255），透出桌面属材质设计。</summary>
    public const byte PanelAlpha = 230;

    /// <summary>对话框玻璃基底不透明度：完全不透明（255），避免对话框透出桌面背景。</summary>
    public const byte DialogPanelAlpha = 255;

    /// <summary>
    /// 在 rect 内绘制 Liquid Glass 面板（rect 为物理像素，radius/scale 为已缩放尺寸）。
    /// alpha 为基底不透明度：托盘默认 <see cref="PanelAlpha"/>，对话框传 <see cref="DialogPanelAlpha"/>。
    /// accent 参数为兼容既有调用点保留；基底为纯色，不再叠加噪点/柔光/内阴影等杂色层。
    /// </summary>
    public static void DrawPanel(ID2D1DeviceContext dc, RectangleF rect, float radius, float scale,
        bool light, byte accentR, byte accentG, byte accentB, byte alpha = PanelAlpha)
    {
        DrawPanelBase(dc, rect, radius, light, alpha);
        DrawPanelStroke(dc, rect, radius, light);
    }

    /// <summary>仅绘制面板基底填充（背景包图层需夹在基底与描边之间；与描边共用同一圆角半径）。</summary>
    public static void DrawPanelBase(ID2D1DeviceContext dc, RectangleF rect, float radius, bool light, byte alpha = PanelAlpha)
    {
        float w = rect.Width, h = rect.Height;
        if (w <= 2f || h <= 2f) return;
        float r = Math.Max(1f, radius);
        var rr = new RoundedRectangle(rect, r, r);
        using var b = dc.CreateSolidColorBrush(light
            ? Fluent2.C(255, 255, 255, alpha)
            : Fluent2.C(36, 40, 54, alpha));
        dc.FillRoundedRectangle(rr, b);
    }

    /// <summary>仅绘制面板 1px 细边框（与基底同心同半径）。</summary>
    public static void DrawPanelStroke(ID2D1DeviceContext dc, RectangleF rect, float radius, bool light)
    {
        float w = rect.Width, h = rect.Height;
        if (w <= 2f || h <= 2f) return;
        float r = Math.Max(1f, radius);
        var rr = new RoundedRectangle(rect, r, r);
        using var stroke = dc.CreateSolidColorBrush(Fluent2.StrokeDefault(light));
        dc.DrawRoundedRectangle(rr, stroke, Fluent2.StrokeThin);
    }

    /// <summary>Liquid Glass 玻璃面板（ID2D1RenderTarget 版本，与 <see cref="DrawPanel"/> 完全一致）。</summary>
    public static void DrawGlassPanel(ID2D1RenderTarget rt, RectangleF rect, float radius, float scale,
        bool light, byte accentR, byte accentG, byte accentB, byte alpha = PanelAlpha)
    {
        float w = rect.Width, h = rect.Height;
        if (w <= 2f || h <= 2f) return;
        float r = Math.Max(1f, radius);
        var rr = new RoundedRectangle(rect, r, r); // 唯一边缘路径：填充与描边共用

        using (var b = rt.CreateSolidColorBrush(light
                   ? Fluent2.C(255, 255, 255, alpha)
                   : Fluent2.C(36, 40, 54, alpha)))
        {
            rt.FillRoundedRectangle(rr, b);
        }

        // 灰色 1px 细边框：与填充同心同半径，圆角处不留空隙；静态、不随光标变化。
        using var stroke = rt.CreateSolidColorBrush(Fluent2.StrokeDefault(light));
        rt.DrawRoundedRectangle(rr, stroke, Fluent2.StrokeThin);
    }
}
