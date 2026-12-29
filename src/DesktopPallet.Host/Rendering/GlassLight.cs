using System.Drawing;
using System.Numerics;
using Vortice.Direct2D1;
using Vortice.Mathematics;

namespace DesktopPallet.Host.Rendering;

/// <summary>
/// 共享玻璃光照原语：仅服务于悬浮框 lens 与「有交互的按钮」hover 反馈。
/// 提供光向（可随光标倾斜）、单一路径渐变 rim 亮线、均匀半透明白光层、顶部镜面高光。
///
/// 窗口/面板轮廓的边框已改为静态灰色 1px 细线（Fluent2.StrokeDefault + StrokeThin），
/// 由 <see cref="LiquidGlass"/> 在填充的同一路径上绘制，不再经过本类。
///
/// 【边缘规则（硬性）】填充与描边共用同一个 RoundedRectangle(rect, r, r)，
/// 不内缩、不叠加第二层轮廓，圆弧段与直线段粗细恒定且与背景圆角完全贴合。
/// </summary>
internal static class GlassLight
{
    /// <summary>无光标时的固定光向（左上）。</summary>
    public const float FallbackX = -0.6f;
    public const float FallbackY = -0.6f;

    /// <summary>均匀半透明白光层峰值 alpha（8-bit）：深色面板上更亮，浅色面板上克制。</summary>
    private const byte SheenLight = 54;
    private const byte SheenDark = 76;

    /// <summary>
    /// 由矩形中心指向光标的归一化光向；无光标 / 光标落在中心时回退固定光向。
    /// </summary>
    public static (float X, float Y) Direction(RectangleF rect, float cursorX, float cursorY,
        float fallbackX = FallbackX, float fallbackY = FallbackY)
    {
        if (cursorX < 0f || cursorY < 0f) return (fallbackX, fallbackY);
        float cx = rect.X + rect.Width * 0.5f;
        float cy = rect.Y + rect.Height * 0.5f;
        double dx = cursorX - cx, dy = cursorY - cy;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len <= 1.0) return (fallbackX, fallbackY);
        return ((float)(dx / len), (float)(dy / len));
    }

    /// <summary>
    /// 按钮 hover 的 rim 亮线：1 物理像素渐变细线，亮边朝光向、暗边在背面。
    /// dirX/dirY 由 <see cref="Direction"/> 给出即可随光标倾斜。
    /// </summary>
    public static void DrawRim(ID2D1RenderTarget rt, RectangleF rect, float radius, float scale,
        bool light, float dirX, float dirY, float strength = 1f)
    {
        if (rect.Width <= 4f || rect.Height <= 4f) return;
        float k = Math.Clamp(strength, 0f, 2f);
        var rr = new RoundedRectangle(rect, Math.Max(1f, radius), Math.Max(1f, radius));

        float cx = rect.X + rect.Width * 0.5f;
        float cy = rect.Y + rect.Height * 0.5f;
        float reach = Math.Max(rect.Width, rect.Height) * 0.62f;
        double len = Math.Sqrt((double)dirX * dirX + (double)dirY * dirY);
        float ux = len > 1e-3 ? (float)(dirX / len) : -0.7071f;
        float uy = len > 1e-3 ? (float)(dirY / len) : -0.7071f;
        StrokeRim(rt, rr, RimStops(light, k),
            new Vector2(cx - ux * reach, cy - uy * reach),
            new Vector2(cx + ux * reach, cy + uy * reach));
    }

    /// <summary>
    /// 悬浮镜片专用的固定对角轴渐变 rim（保留 HoverHighlight.DrawGradientRim 的既有系数与光向，
    /// 浅色面板上也能看见轮廓高光）。不随光标变化。
    /// </summary>
    public static void DrawLensRim(ID2D1RenderTarget rt, RectangleF rect, float radius,
        bool light, float strength = 1f)
    {
        float k = Math.Clamp(strength, 0f, 2f);
        StrokeRim(rt, new RoundedRectangle(rect, Math.Max(1f, radius), Math.Max(1f, radius)),
            RimStops(light, k),
            new Vector2(rect.X, rect.Y), new Vector2(rect.X + rect.Width, rect.Y + rect.Height));
    }

    /// <summary>镜片 / 按钮边缘既有的单一色阶（原 HoverHighlight 系数），视觉参数不变。</summary>
    private static GradientStop[] RimStops(bool light, float k)
    {
        return new[]
        {
            new GradientStop(0f, Fluent2.C(0, 0, 0, A((light ? 88 : 148) * k))),
            new GradientStop(0.42f, Fluent2.C(0, 0, 0, A(20f * k))),
            new GradientStop(0.6f, Fluent2.C(255, 255, 255, A(36f * k))),
            new GradientStop(1f, Fluent2.C(255, 255, 255, A((light ? 232 : 200) * k))),
        };
    }

    private static void StrokeRim(ID2D1RenderTarget rt, RoundedRectangle rr,
        GradientStop[] stops, Vector2 start, Vector2 end)
    {
        using var col = rt.CreateGradientStopCollection(stops, Gamma.StandardRgb, ExtendMode.Clamp);
        using var brush = rt.CreateLinearGradientBrush(new LinearGradientBrushProperties
        {
            StartPoint = start,
            EndPoint = end,
        }, col);
        rt.DrawRoundedRectangle(rr, brush, 1f);
    }

    /// <summary>
    /// 均匀半透明白光层：铺满整个圆角矩形，无边框、无渐变、无噪点。
    /// 由调用方放在内容之下（z-order 更低），因此只提亮底色、不遮挡图标与文字。
    /// strength 通常接悬浮动画的 alpha，实现出现/消失的渐入渐出。
    /// </summary>
    public static void DrawSheen(ID2D1RenderTarget rt, RectangleF rect, float radius,
        bool light, float strength = 1f)
    {
        if (rect.Width <= 2f || rect.Height <= 2f) return;
        byte a = A((light ? SheenLight : SheenDark) * Math.Clamp(strength, 0f, 1f));
        if (a == 0) return;
        using var brush = rt.CreateSolidColorBrush(Fluent2.C(255, 255, 255, a));
        rt.FillRoundedRectangle(new RoundedRectangle(rect, Math.Max(1f, radius), Math.Max(1f, radius)), brush);
    }

    /// <summary>
    /// 效果图「材质层次」的顶部镜面高光条：白 62%@0.25 → 白 38%@0.75、两端完全透明，
    /// 高 2×scale，左右按圆角内缩。供悬浮镜片与按钮边缘共用。
    /// </summary>
    public static void DrawTopSpecular(ID2D1RenderTarget rt, RectangleF rect, float radius,
        float scale, bool light, float strength = 1f, float heightScale = 1f)
    {
        float s = Math.Max(0.5f, scale);
        float k = Math.Clamp(strength, 0f, 2f);
        float r = Math.Max(1f, radius);
        if (rect.Width <= r * 2.4f) return;
        float padX = r * 1.15f;
        // heightScale 供悬浮镜片收窄高光条（更精致的细线），按钮 hover 沿用默认 1f。
        float specH = Math.Max(1f, 2f * s * Math.Clamp(heightScale, 0.2f, 1f));
        var spec = new RectangleF(rect.X + padX, rect.Y + 1.2f * s,
            Math.Max(1f, rect.Width - padX * 2f), specH);
        var stops = new[]
        {
            new GradientStop(0f, Fluent2.C(255, 255, 255, 0)),
            new GradientStop(0.25f, Fluent2.C(255, 255, 255, A((light ? 158 : 115) * k))),
            new GradientStop(0.75f, Fluent2.C(255, 255, 255, A((light ? 97 : 82) * k))),
            new GradientStop(1f, Fluent2.C(255, 255, 255, 0)),
        };
        using var col = rt.CreateGradientStopCollection(stops, Gamma.StandardRgb, ExtendMode.Clamp);
        using var brush = rt.CreateLinearGradientBrush(new LinearGradientBrushProperties
        {
            StartPoint = new Vector2(spec.X, 0f),
            EndPoint = new Vector2(spec.X + spec.Width, 0f),
        }, col);
        rt.FillRoundedRectangle(new RoundedRectangle(spec, specH / 2f, specH / 2f), brush);
    }

    private static byte A(float value) => (byte)Math.Clamp((int)Math.Round(value), 0, 255);
}
