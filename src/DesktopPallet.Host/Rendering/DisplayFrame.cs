using System.Drawing;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using RectangleF = System.Drawing.RectangleF;

namespace DesktopPallet.Host.Rendering;

/// <summary>帧命令分层：同层按登记顺序绘制，层间固定 z 序。</summary>
internal enum DisplayLayer
{
    /// <summary>面板基底与分隔线（由 RenderFrame 负责，命令表仅用于叠加）。</summary>
    Panel = 0,
    /// <summary>内容区控件与文本。</summary>
    Content = 1,
    /// <summary>外延 chrome（标题 / 关闭 / 保存）。</summary>
    Chrome = 2,
    /// <summary>最上层交互反馈与动态提示。</summary>
    Overlay = 3,
}

/// <summary>结构化绘制原语：DrawFrame 只识别这些命令，特效（玻璃/透镜/位图）仍在帧表外叠加。</summary>
internal enum DisplayPaintKind
{
    None = 0,
    FillRoundRect,
    StrokeRoundRect,
    FillRect,
    Text,
    /// <summary>滚动条：Rect=轨道，Radius=轨道宽，StrokeWidth=滑块高，Value=滚动比例 0..1。</summary>
    Scrollbar,
    /// <summary>纵向滚动条：Rect=轨道，Radius=轨道宽，StrokeWidth=滑块高，Value=滚动比例 0..1（0 顶部）。</summary>
    ScrollbarV,
    /// <summary>外延按钮悬浮/按下反馈，Color 为按下态填充色。</summary>
    ButtonFeedback,
    /// <summary>开关：Rect=轨道，Color=开启色，Secondary=关闭态滑块色，Value=1 开 / 0 关。</summary>
    Toggle,
    ClipPush,
    ClipPop,
}

/// <summary>文本格式角色：由窗口渲染器把自身 DWrite 格式表映射进来，避免 DisplayPainter 持有设备资源。</summary>
internal enum DisplayTextRole
{
    Label,
    Hint,
    Error,
    Placeholder,
    Button,
    ButtonBold,
    Glyph,
    RowName,
    RowSub,
    Badge,
    Title,
    TitleBarGlyph,
}

/// <summary>
/// 一条帧绘制命令。与 <see cref="DisplayEntry"/> 分离：条目表负责命中/悬停身份，
/// 命令表负责像素输出，二者由各窗口的 BuildFrame 同一次遍历生成，几何天然同源。
/// </summary>
internal readonly record struct DisplayPaint(
    DisplayPaintKind Kind,
    RectangleF Rect,
    DisplayLayer Layer,
    Color4 Color,
    Color4 Secondary = default,
    float Radius = 0f,
    float StrokeWidth = 1f,
    string? Text = null,
    DisplayTextRole TextRole = DisplayTextRole.Label,
    DisplayEntryState State = default,
    float AlphaScale = 1f,
    float Value = 0f);

/// <summary>帧绘制上下文：主题色、DPI 缩放、指针位置与 DWrite 格式查找。</summary>
internal sealed class DisplayPaintContext
{
    public float Scale { get; init; } = 1f;
    public bool Light { get; init; } = true;
    public byte AccentR { get; init; }
    public byte AccentG { get; init; } = 0x67;
    public byte AccentB { get; init; } = 0xC0;
    public int PointerX { get; init; } = -1;
    public int PointerY { get; init; } = -1;
    public Func<DisplayTextRole, IDWriteTextFormat?>? Format { get; init; }
}

internal static partial class DisplayPainter
{
    private static Rect ToRect(RectangleF r) => new(r.X, r.Y, r.Width, r.Height);

    /// <summary>按透明度系数缩放颜色的 alpha 通道（用于滚动条淡入淡出等过渡绘制）。</summary>
    private static Color4 ColorWithAlpha(Color4 c, float alpha) => new(c.R, c.G, c.B, c.A * alpha);

    /// <summary>
    /// 唯一的结构化 D2D 输出入口：按层顺序执行帧命令表。
    /// 面板玻璃基底（RenderFrame.DrawPanel）由调用方在本方法之前绘制。
    /// </summary>
    public static void DrawFrame(ID2D1RenderTarget rt, DisplayList display, DisplayPaintContext ctx)
    {
        var paints = display.Paints;
        int clipDepth = 0;
        try
        {
            for (int layer = (int)DisplayLayer.Panel; layer <= (int)DisplayLayer.Overlay; layer++)
            {
                for (int i = 0; i < paints.Count; i++)
                {
                    var p = paints[i];
                    if (p.Kind == DisplayPaintKind.None || (int)p.Layer != layer) continue;
                    switch (p.Kind)
                    {
                        case DisplayPaintKind.FillRoundRect:
                        {
                            using var brush = rt.CreateSolidColorBrush(p.Color);
                            rt.FillRoundedRectangle(new RoundedRectangle(p.Rect, p.Radius, p.Radius), brush);
                            break;
                        }
                        case DisplayPaintKind.StrokeRoundRect:
                        {
                            using var brush = rt.CreateSolidColorBrush(p.Color);
                            rt.DrawRoundedRectangle(new RoundedRectangle(p.Rect, p.Radius, p.Radius), brush, p.StrokeWidth);
                            break;
                        }
                        case DisplayPaintKind.FillRect:
                        {
                            using var brush = rt.CreateSolidColorBrush(p.Color);
                            rt.FillRectangle(p.Rect, brush);
                            break;
                        }
                        case DisplayPaintKind.Text:
                        {
                            if (string.IsNullOrEmpty(p.Text)) break;
                            var fmt = ctx.Format?.Invoke(p.TextRole);
                            if (fmt == null) break;
                            using var brush = rt.CreateSolidColorBrush(p.Color);
                            rt.DrawText(p.Text, fmt, ToRect(p.Rect), brush);
                            break;
                        }
                        case DisplayPaintKind.Scrollbar:
                        case DisplayPaintKind.ScrollbarV:
                        {
                            float alpha = Math.Clamp(p.AlphaScale, 0f, 1f);
                            if (alpha <= 0.01f) break;
                            float trackW = p.Radius;
                            float thumbH = p.StrokeWidth;
                            float r = trackW / 2f;
                            using var trackBrush = rt.CreateSolidColorBrush(ColorWithAlpha(p.Color, alpha));
                            using var thumbBrush = rt.CreateSolidColorBrush(ColorWithAlpha(p.Secondary, alpha));
                            rt.FillRoundedRectangle(new RoundedRectangle(p.Rect, r, r), trackBrush);
                            var thumbRect = new RectangleF(p.Rect.X,
                                p.Rect.Y + (p.Rect.Height - thumbH) * Math.Clamp(p.Value, 0f, 1f),
                                trackW, thumbH);
                            rt.FillRoundedRectangle(new RoundedRectangle(thumbRect, r, r), thumbBrush);
                            break;
                        }
                        case DisplayPaintKind.ButtonFeedback:
                        {
                            DrawButtonFeedback(rt, p.Rect, p.Radius, p.State, ctx.Light,
                                ctx.AccentR, ctx.AccentG, ctx.AccentB, ctx.Scale, p.AlphaScale,
                                ctx.PointerX, ctx.PointerY, pressedFill: true, pressedColor: p.Color);
                            break;
                        }
                        case DisplayPaintKind.Toggle:
                        {
                            float swR = p.Rect.Height / 2f;
                            bool on = p.Value >= 0.5f;
                            using var trackBrush = rt.CreateSolidColorBrush(p.Color);
                            rt.FillRoundedRectangle(new RoundedRectangle(p.Rect, swR, swR), trackBrush);
                            float knobR = (p.Rect.Height - 6f * ctx.Scale) / 2f;
                            float knobCy = p.Rect.Y + p.Rect.Height / 2f;
                            float knobCx = on ? p.Rect.Right - 3f * ctx.Scale - knobR : p.Rect.X + 3f * ctx.Scale + knobR;
                            var knob = new RectangleF(knobCx - knobR, knobCy - knobR, knobR * 2f, knobR * 2f);
                            using var knobBrush = rt.CreateSolidColorBrush(p.Secondary);
                            rt.FillRoundedRectangle(new RoundedRectangle(knob, knobR, knobR), knobBrush);
                            break;
                        }
                        case DisplayPaintKind.ClipPush:
                        {
                            rt.PushAxisAlignedClip(new Vortice.RawRectF(p.Rect.X, p.Rect.Y, p.Rect.Right, p.Rect.Bottom),
                                AntialiasMode.Aliased);
                            clipDepth++;
                            break;
                        }
                        case DisplayPaintKind.ClipPop:
                        {
                            if (clipDepth > 0) { rt.PopAxisAlignedClip(); clipDepth--; }
                            break;
                        }
                    }
                }
            }
        }
        finally
        {
            while (clipDepth > 0) { try { rt.PopAxisAlignedClip(); } catch { /* 设备已失效 */ } clipDepth--; }
        }
    }
}
