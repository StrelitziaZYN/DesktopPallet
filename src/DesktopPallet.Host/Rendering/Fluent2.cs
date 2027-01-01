using System.Numerics;
using Vortice.Direct2D1;
using Vortice.Mathematics;

namespace DesktopPallet.Host.Rendering;

/// <summary>
/// Fluent 2 设计令牌常量表（圆角 / 字阶 / 间距 / 动效 / 语义色）。
/// 托盘、对话框与自绘 Liquid Glass 材质统一引用，避免魔法数字散落各渲染器。
/// </summary>
internal static class Fluent2
{
    // ---- 圆角（Corner radius，逻辑像素 @96dpi）----
    public const float CornerNone = 0f;
    public const float CornerSmall = 4f;
    public const float CornerMedium = 6f;
    public const float CornerLarge = 8f;
    public const float CornerXLarge = 12f;
    /// <summary>托盘玻璃面板圆角（Liquid Glass 连续大圆角）。</summary>
    public const float CornerPanel = 16f;

    // ---- 间距（Spacing）----
    public const float Space2 = 2f;
    public const float Space4 = 4f;
    public const float Space6 = 6f;
    public const float Space8 = 8f;
    public const float Space10 = 10f;
    public const float Space12 = 12f;
    public const float Space16 = 16f;
    public const float Space20 = 20f;
    public const float Space24 = 24f;

    // ---- 字阶（Type ramp）----
    // 插件内容缺省字体：统一 Noto Sans；未安装时按候选链回退到思源黑体 / 系统字体。
    public const string FontFamilyText = "Noto Sans";
    public const string FontFamilyDisplay = "Noto Sans";
    public const string FontFamilyFallback = "Noto Sans SC";
    /// <summary>插件内容文本字体候选链（按优先级依次探测，取首个已安装字体）。</summary>
    public static readonly string[] TextFontCandidates =
        { "Noto Sans", "Noto Sans SC", "Noto Sans JP", "Segoe UI Variable Text", "Segoe UI" };
    public const string FontFamilyIcons = "Segoe Fluent Icons";
    public const string FontFamilyIconsFallback = "Segoe MDL2 Assets";
    public const float FontSizeCaption = 10.5f;
    public const float FontSizeBody = 12f;
    public const float FontSizeBodyStrong = 13f;
    public const float FontSizeSubtitle = 15f;
    public const float FontSizeTitle = 17f;

    // ---- 描边 ----
    public const float StrokeThin = 1f;
    public const float StrokeThick = 2f;

    // ---- 动效（毫秒）----
    public const int DurationFastMs = 150;
    public const int DurationNormalMs = 250;
    public const int DurationSlowMs = 350;

    // ---- 语义色（浅色 / 深色主题）----
    public static Color4 C(byte r, byte g, byte b, byte a = 255) => new(r / 255f, g / 255f, b / 255f, a / 255f);

    public static Color4 TextPrimary(bool light) => light ? C(0x1B, 0x1B, 0x1B) : C(0xFF, 0xFF, 0xFF);
    public static Color4 TextSecondary(bool light) => light ? C(0x5B, 0x61, 0x6B) : C(0xA9, 0xB0, 0xBC);
    public static Color4 IconDefault(bool light) => light ? C(0x2B, 0x31, 0x3C) : C(0xE6, 0xEA, 0xF2);
    public static Color4 SubtlePressed(bool light) => light ? C(0, 0, 0, 28) : C(255, 255, 255, 44);
    public static Color4 StrokeDefault(bool light) => light ? C(0, 0, 0, 30) : C(255, 255, 255, 34);
    public static Color4 StrokeDivider(bool light) => light ? C(0, 0, 0, 16) : C(255, 255, 255, 20);
    public static Color4 ControlTrack(bool light) => light ? C(0, 0, 0, 30) : C(255, 255, 255, 42);
    public static Color4 TooltipSurface => C(30, 32, 40, 244);
    public static Color4 TooltipBorder => C(255, 255, 255, 42);
    public static Color4 TooltipText => C(0xF2, 0xF4, 0xF8);

    /// <summary>本地化分隔符/符号在文本中的默认字体粗细。</summary>
    public static Vector2 Vec(float x, float y) => new(x, y);
}
