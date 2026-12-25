using System.Drawing;
using Vortice.Direct2D1;

namespace DesktopPallet.Host.Rendering;

/// <summary>
/// 规范 v2.1 / T1.14：托盘与对话框共用渲染帧的唯一入口。
///
/// 共享：GlassSurface（进程级 RenderDevicePool + D2D DeviceContext + DComp 交换链）、
/// LiquidGlass.DrawPanel（面板基底与边框）、TrayChrome（外延几何/命中）、DisplayList（帧条目表）。
/// 不共享：窗口外壳、WndProc、消息面与生命周期（DialogWindow.Open / MediaSource 模式由 DialogSpec 声明）；
/// 托盘仍 WorkerW 子窗口，对话框仍顶层 WS_POPUP。
/// </summary>
internal static class RenderFrame
{
    /// <summary>帧开始：先重建条目表，再开合成交换链帧；所有窗口固定同一顺序。</summary>
    public static void Begin(GlassSurface surface, DisplayList display)
    {
        display.BeginFrame();
        surface.BeginFrame();
    }

    /// <summary>帧结束：先收敛悬浮动画，再提交交换链。</summary>
    public static void End(GlassSurface surface, DisplayList display)
    {
        display.EndFrame();
        surface.EndFrame();
    }

    /// <summary>统一面板绘制（DeviceContext 后端，托盘使用）。</summary>
    public static void DrawPanel(ID2D1DeviceContext dc, GlassSurface surface, RectangleF rect,
        float scale, bool light, byte accentR, byte accentG, byte accentB,
        byte alpha = LiquidGlass.PanelAlpha)
        => LiquidGlass.DrawPanel(dc, surface.Noise, rect, Fluent2.CornerPanel * scale, scale,
            light, accentR, accentG, accentB, alpha);

    /// <summary>统一面板绘制（对话框专用；基底必须不透明，避免 WS_EX_NOREDIRECTIONBITMAP 下透出桌面）。</summary>
    public static void DrawDialogPanel(ID2D1RenderTarget rt, GlassSurface surface, RectangleF rect,
        float scale, bool light, byte accentR, byte accentG, byte accentB)
        => LiquidGlass.DrawGlassPanel(rt, rect, Fluent2.CornerPanel * scale, scale,
            light, accentR, accentG, accentB, LiquidGlass.DialogPanelAlpha);

    /// <summary>外延 chrome 几何的唯一计算入口（与命中测试共用同一份）。</summary>
    public static ChromeLayout Chrome(float w, float h, float scale, float extX, float extY,
        float gridHeight, float titleWidth, int topButtons, float centerX = -1f, float centerY = -1f,
        float originX = 0f, float originY = 0f)
        => TrayChrome.Compute(w, h, scale, extX, extY, gridHeight, titleWidth, topButtons, centerX, centerY, originX, originY);
}
