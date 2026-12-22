using System.Diagnostics;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using RectangleF = System.Drawing.RectangleF;

namespace DesktopPallet.Host.Rendering;

/// <summary>单帧高光状态：当前（收敛中）的矩形、透明度与强度标记。</summary>
internal readonly record struct HoverHighlightState(RectangleF Rect, float Alpha, bool Strong, float Progress);

/// <summary>
/// 统一悬浮高光：所有可选项与可交互按钮的悬浮反馈统一为无边框的背景高光。
/// 视觉上像从主体背后投射出的柔光聚光灯：多层椭圆径向渐变（亮白核 + 强调色环境光晕）
/// 从中心向四周平滑衰减到完全透明，不使用任何边框、描边、硬边轮廓或实心色块；
/// 出现时从比目标更大的范围平滑收敛到目标区域（easeOutCubic 聚焦过渡）。
/// </summary>
internal static class HoverHighlight
{
    /// <summary>聚焦收敛动画时长（毫秒）。</summary>
    public const double FocusDurationMs = 220.0;

    /// <summary>起始外扩范围（逻辑像素，按 scale 缩放）。</summary>
    public const float StartExpand = 18f;

    public static HoverHighlightState Interpolate(RectangleF target, float progress, float scale, bool strong)
    {
        float t = Math.Clamp(progress, 0f, 1f);
        // easeOutCubic：快速从大范围收拢，尾段柔和贴合目标区域
        float eased = 1f - (1f - t) * (1f - t) * (1f - t);
        float s = Math.Max(0.5f, scale);
        float expand = StartExpand * s * (strong ? 1.12f : 1f) * (1f - eased);
        var rect = new RectangleF(
            target.X - expand,
            target.Y - expand,
            Math.Max(1f, target.Width + expand * 2f),
            Math.Max(1f, target.Height + expand * 2f));
        // 起始以较淡的柔光出现，随收敛同步增强到完整高光
        float alpha = 0.16f + 0.84f * eased;
        return new HoverHighlightState(rect, alpha, strong, eased);
    }

    /// <summary>
    /// 透镜出现的 swell 收敛：参考组件库 hover 弹簧（HOVER_SCALE 1.04 / HOVER_GROW 0.08，
    /// 宽高相位不同），从略大的玻璃体以 easeOutCubic 收敛到目标单元格。
    /// </summary>
    public static HoverHighlightState InterpolateLens(RectangleF target, float progress, float scale, bool strong)
    {
        float t = Math.Clamp(progress, 0f, 1f);
        float eased = 1f - (1f - t) * (1f - t) * (1f - t);
        float s = Math.Max(0.5f, scale);
        float ex = 6f * s * (1f - eased);
        float ey = 10f * s * (1f - eased);
        var rect = new RectangleF(
            target.X - ex,
            target.Y - ey,
            Math.Max(1f, target.Width + ex * 2f),
            Math.Max(1f, target.Height + ey * 2f));
        float alpha = 0.4f + 0.6f * eased;
        return new HoverHighlightState(rect, alpha, strong, eased);
    }

    /// <summary>
    /// Clear glass lens：参考 bilalgursen/liquid-glass 的镜片语言，用于鼠标悬浮在有元素的单元格上。
    /// 镜片中间完全不填充（内容原样透出，不会盖住单元格），只在边缘形成：
    /// ① rim light 朝光标倾斜（facing²×0.9 / away²×0.55 与固定 studio 光按 0.4/0.6 混合，
    ///    对应引擎 uLightDir / uLightMix / rimDir）；② 顶部镜面高光细线。
    /// 全部为细线与柔光环，无任何整格填充、内阴影或硬边色块。
    /// cursorX/cursorY 为与 rect 同一坐标系的光标位置；&lt;0 时退回固定上方光。
    /// </summary>
    public static void DrawGlassLens(ID2D1RenderTarget rt, RectangleF rect, float radius,
        float cursorX, float cursorY, bool light, byte accentR, byte accentG, byte accentB,
        float scale, float strength = 1f)
    {
        if (rect.Width <= 4f || rect.Height <= 4f) return;
        float s = Math.Max(0.5f, scale);
        float k = Math.Clamp(strength, 0f, 2f);
        float inset = 0.8f * s;
        var inner = new RectangleF(rect.X + inset, rect.Y + inset,
            Math.Max(2f, rect.Width - inset * 2f), Math.Max(2f, rect.Height - inset * 2f));
        float r = Math.Max(1f, Math.Min(radius, Math.Min(inner.Width, inner.Height) * 0.5f));
        var rr = new RoundedRectangle(inner, r, r);

        float cx = inner.X + inner.Width * 0.5f;
        float cy = inner.Y + inner.Height * 0.5f;
        float reach = Math.Max(inner.Width, inner.Height) * 0.62f;

        // 光标方向：无效（无光标/正好落在中心）时退回上方的固定光，与引擎 aimOf 的 -π/2 一致。
        float dx = cursorX - cx, dy = cursorY - cy;
        double dist = Math.Sqrt((double)dx * dx + (double)dy * dy);
        float ux, uy;
        if (cursorX >= 0f && cursorY >= 0f && dist > 1.0)
        {
            ux = (float)(dx / dist);
            uy = (float)(dy / dist);
        }
        else
        {
            ux = 0f; uy = -1f;
        }

        // 亮度常量：uRim=0.55、lean=0.4 → aimed 占 0.22、studio 占 0.33；
        // gain 用于把 WebGL 的 0..1 加色换算到 8-bit alpha，并按浅色玻璃适度收敛。
        float gain = 3.1f * k;
        // 适度放大光标方向的权重（引擎 lean=0.4），使亮边随光标移动的变化可辨；
        // studio 固定光保留整圈基础亮度，避免出现半框残影。
        byte aimedNear = A(0.22f * 0.9f * 255f * gain * 1.3f);      // 朝向光标一侧最亮
        byte aimedFar = A(0.22f * 0.55f * 255f * gain * 1.3f);       // 背离侧为其回声
        byte studioRight = A(0.33f * 0.9f * 255f * gain * 0.58f);
        byte studioLeft = A(0.33f * 0.55f * 255f * gain * 0.58f);

        void Stroke(GradientStop[] stops, System.Numerics.Vector2 start, System.Numerics.Vector2 end,
            float width, RectangleF box, float boxRadius)
        {
            using var col = rt.CreateGradientStopCollection(stops, Gamma.StandardRgb, ExtendMode.Clamp);
            using var brush = rt.CreateLinearGradientBrush(new LinearGradientBrushProperties
            {
                StartPoint = start,
                EndPoint = end,
            }, col);
            rt.DrawRoundedRectangle(new RoundedRectangle(box, boxRadius, boxRadius), brush, width);
        }

        // 沿光标方向的渐变：0 = 背离光标，1 = 朝向光标；两侧中段透明，形成透镜亮边而非整圈描边。
        var aimedStops = new[]
        {
            new GradientStop(0f, Fluent2.C(255, 255, 255, A(aimedFar * 0.5f))),
            new GradientStop(0.3f, Fluent2.C(255, 255, 255, A(aimedFar * 0.32f))),
            new GradientStop(0.44f, Fluent2.C(255, 255, 255, 0)),
            new GradientStop(0.56f, Fluent2.C(255, 255, 255, 0)),
            new GradientStop(0.7f, Fluent2.C(255, 255, 255, A(aimedNear * 0.32f))),
            new GradientStop(1f, Fluent2.C(255, 255, 255, A(aimedNear * 0.5f))),
        };
        var aimedStart = new System.Numerics.Vector2(cx - ux * reach, cy - uy * reach);
        var aimedEnd = new System.Numerics.Vector2(cx + ux * reach, cy + uy * reach);

        // 固定 studio 光：整圈保留一层很弱的基础亮边，右亮、左次之；
        // 与光标光叠加后，亮边整体向光标倾斜而不出现半框残影。
        var studioStops = new[]
        {
            new GradientStop(0f, Fluent2.C(255, 255, 255, A(studioLeft * 0.5f))),
            new GradientStop(0.35f, Fluent2.C(255, 255, 255, A(studioLeft * 0.1f))),
            new GradientStop(0.65f, Fluent2.C(255, 255, 255, A(studioRight * 0.1f))),
            new GradientStop(1f, Fluent2.C(255, 255, 255, A(studioRight * 0.5f))),
        };
        var studioStart = new System.Numerics.Vector2(inner.X, inner.Y);
        var studioEnd = new System.Numerics.Vector2(inner.X + inner.Width, inner.Y + inner.Height);

        // ① 朝光标一侧的 fresnel 柔光带（透镜内缘聚光，仅贴边、不覆盖中心）
        var fresnelStops = new[]
        {
            new GradientStop(0f, Fluent2.C(255, 255, 255, 0)),
            new GradientStop(0.42f, Fluent2.C(255, 255, 255, 0)),
            new GradientStop(0.72f, Fluent2.C(255, 255, 255, A(aimedNear * 0.07f))),
            new GradientStop(1f, Fluent2.C(255, 255, 255, A(aimedNear * 0.16f))),
        };
        Stroke(fresnelStops, aimedStart, aimedEnd, 9f * s, inner, r);
        // ② 柔和光环（较宽的渐隐亮边），③ 明亮细线（rim light 本体）
        Stroke(aimedStops, aimedStart, aimedEnd, 4.2f * s, inner, r);
        Stroke(studioStops, studioStart, studioEnd, 3.4f * s, inner, r);
        Stroke(aimedStops, aimedStart, aimedEnd, 1.15f * s, inner, r);
        Stroke(studioStops, studioStart, studioEnd, 0.9f * s, inner, r);

        // ⑤ 外侧稳定细边框：视觉粗细恒定为 1 物理像素，不随 DPI/缩放倍率变化。
        //    用独立的完整不透明渐变（非中段透明的 aimedStops），保证整圈轮廓连续不断线，
        //    与内层柔和 rim light 叠加，形成「柔光 + 锐利轮廓」的稳定边界。
        {
            var outlineStops = new[]
            {
                new GradientStop(0f, Fluent2.C(255, 255, 255, A(aimedFar * 0.55f))),
                new GradientStop(0.5f, Fluent2.C(255, 255, 255, A(aimedNear * 0.20f))),
                new GradientStop(1f, Fluent2.C(255, 255, 255, A(aimedNear * 0.55f))),
            };
            using var col = rt.CreateGradientStopCollection(outlineStops, Gamma.StandardRgb, ExtendMode.Clamp);
            using var brush = rt.CreateLinearGradientBrush(new LinearGradientBrushProperties
            {
                StartPoint = aimedStart,
                EndPoint = aimedEnd,
            }, col);
            rt.DrawRoundedRectangle(new RoundedRectangle(rect, Math.Max(1f, radius), Math.Max(1f, radius)), brush, 1f);
        }

        // ③ 内侧 bevel 阴影已移除（用户要求去掉内阴影）。

        // ④ 顶部镜面高光细线（Liquid Glass 标志性 specular）
        float specH = Math.Max(1f, 1.1f * s);
        float padX = r * 1.1f;
        if (inner.Width > padX * 2f + 2f)
        {
            var spec = new RectangleF(inner.X + padX, inner.Y + 0.8f * s,
                Math.Max(1f, inner.Width - padX * 2f), specH);
            var specStops = new[]
            {
                new GradientStop(0f, Fluent2.C(255, 255, 255, 0)),
                new GradientStop(0.25f, Fluent2.C(255, 255, 255, A((light ? 62 : 46) * k))),
                new GradientStop(0.75f, Fluent2.C(255, 255, 255, A((light ? 44 : 32) * k))),
                new GradientStop(1f, Fluent2.C(255, 255, 255, 0)),
            };
            using (var sc = rt.CreateGradientStopCollection(specStops, Gamma.StandardRgb, ExtendMode.Clamp))
            using (var sb = rt.CreateLinearGradientBrush(new LinearGradientBrushProperties
            {
                StartPoint = new System.Numerics.Vector2(spec.X, 0f),
                EndPoint = new System.Numerics.Vector2(spec.X + spec.Width, 0f),
            }, sc))
            {
                rt.FillRoundedRectangle(new RoundedRectangle(spec, specH / 2f, specH / 2f), sb);
            }
        }
    }

    /// <summary>
    /// 纯边缘亮线（Liquid Glass rim light，不含内阴影与填充）：为对话框、新建托盘向导的
    /// 可交互控件与托盘外延按钮提供一圈柔和的玻璃描边 + 顶部镜面高光细线。
    /// 使用固定的左亮右弱 studio 光（不随光标倾斜），仅画细线与柔光环，不覆盖内容。
    /// </summary>
    public static void DrawGlassEdge(ID2D1RenderTarget rt, RectangleF rect, float radius,
        bool light, byte accentR, byte accentG, byte accentB, float scale, float strength = 1f)
    {
        if (rect.Width <= 4f || rect.Height <= 4f) return;
        float s = Math.Max(0.5f, scale);
        float k = Math.Clamp(strength, 0f, 2f);
        float inset = 0.8f * s;
        var inner = new RectangleF(rect.X + inset, rect.Y + inset,
            Math.Max(2f, rect.Width - inset * 2f), Math.Max(2f, rect.Height - inset * 2f));
        float r = Math.Max(1f, Math.Min(radius, Math.Min(inner.Width, inner.Height) * 0.5f));

        float gain = 3.1f * k;
        byte right = A(0.33f * 0.9f * 255f * gain * 0.6f);
        byte left = A(0.33f * 0.55f * 255f * gain * 0.6f);

        void Stroke(GradientStop[] stops, System.Numerics.Vector2 start, System.Numerics.Vector2 end,
            float width, RectangleF box, float boxRadius)
        {
            using var col = rt.CreateGradientStopCollection(stops, Gamma.StandardRgb, ExtendMode.Clamp);
            using var brush = rt.CreateLinearGradientBrush(new LinearGradientBrushProperties
            {
                StartPoint = start,
                EndPoint = end,
            }, col);
            rt.DrawRoundedRectangle(new RoundedRectangle(box, boxRadius, boxRadius), brush, width);
        }

        // 固定 studio 光：整圈弱亮边，右亮、左次之。
        var studioStops = new[]
        {
            new GradientStop(0f, Fluent2.C(255, 255, 255, A(left * 0.5f))),
            new GradientStop(0.35f, Fluent2.C(255, 255, 255, A(left * 0.1f))),
            new GradientStop(0.65f, Fluent2.C(255, 255, 255, A(right * 0.1f))),
            new GradientStop(1f, Fluent2.C(255, 255, 255, A(right * 0.5f))),
        };
        var studioStart = new System.Numerics.Vector2(inner.X, inner.Y);
        var studioEnd = new System.Numerics.Vector2(inner.X + inner.Width, inner.Y + inner.Height);

        // 柔和光环（较宽的渐隐亮边）＋ 明亮细线（rim light 本体）
        Stroke(studioStops, studioStart, studioEnd, 3.4f * s, inner, r);
        Stroke(studioStops, studioStart, studioEnd, 0.9f * s, inner, r);

        // 外侧稳定细边框：视觉粗细恒定为 1 物理像素，不随 DPI/缩放倍率变化。
        //    用独立的完整不透明渐变（非中段透明的 studioStops），保证整圈轮廓连续不断线。
        {
            var outlineStops = new[]
            {
                new GradientStop(0f, Fluent2.C(255, 255, 255, A(left * 0.55f))),
                new GradientStop(0.5f, Fluent2.C(255, 255, 255, A(right * 0.20f))),
                new GradientStop(1f, Fluent2.C(255, 255, 255, A(right * 0.55f))),
            };
            using var col = rt.CreateGradientStopCollection(outlineStops, Gamma.StandardRgb, ExtendMode.Clamp);
            using var brush = rt.CreateLinearGradientBrush(new LinearGradientBrushProperties
            {
                StartPoint = studioStart,
                EndPoint = studioEnd,
            }, col);
            rt.DrawRoundedRectangle(new RoundedRectangle(rect, Math.Max(1f, radius), Math.Max(1f, radius)), brush, 1f);
        }

        // 顶部镜面高光细线（Liquid Glass 标志性 specular）
        float specH = Math.Max(1f, 1.1f * s);
        float padX = r * 1.1f;
        if (inner.Width > padX * 2f + 2f)
        {
            var spec = new RectangleF(inner.X + padX, inner.Y + 0.8f * s,
                Math.Max(1f, inner.Width - padX * 2f), specH);
            var specStops = new[]
            {
                new GradientStop(0f, Fluent2.C(255, 255, 255, 0)),
                new GradientStop(0.25f, Fluent2.C(255, 255, 255, A((light ? 62 : 46) * k))),
                new GradientStop(0.75f, Fluent2.C(255, 255, 255, A((light ? 44 : 32) * k))),
                new GradientStop(1f, Fluent2.C(255, 255, 255, 0)),
            };
            using (var sc = rt.CreateGradientStopCollection(specStops, Gamma.StandardRgb, ExtendMode.Clamp))
            using (var sb = rt.CreateLinearGradientBrush(new LinearGradientBrushProperties
            {
                StartPoint = new System.Numerics.Vector2(spec.X, 0f),
                EndPoint = new System.Numerics.Vector2(spec.X + spec.Width, 0f),
            }, sc))
            {
                rt.FillRoundedRectangle(new RoundedRectangle(spec, specH / 2f, specH / 2f), sb);
            }
        }
    }

    private static byte A(float value) => (byte)Math.Clamp((int)Math.Round(value), 0, 255);
}

/// <summary>
/// 多目标悬浮高光动画状态机：同一帧内对每个当前悬浮目标调用 <see cref="Use"/>，
/// 帧末调用 <see cref="EndFrame"/> 自动清理已离开的目标；同一目标持续悬浮时不重启动画。
/// </summary>
internal sealed class HoverHighlightGroup
{
    private sealed class Entry
    {
        public long StartTicks;
        public RectangleF Target;
        public bool Strong;
    }

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly List<string> _seen = new();
    private long _nowTicks;

    /// <summary>是否仍有未完成的聚焦收敛动画（供宿主决定是否继续驱动重绘定时器）。</summary>
    public bool Active { get; private set; }

    public void BeginFrame(long? nowTicks = null)
    {
        _nowTicks = nowTicks ?? Stopwatch.GetTimestamp();
        _seen.Clear();
        Active = false;
    }

    public HoverHighlightState Use(string key, RectangleF target, float scale, bool strong = false)
        => UseCore(key, target, scale, strong, false);

    /// <summary>透镜 swell 收敛（宽高不同幅度），用于悬浮单元格的 clear glass lens。</summary>
    public HoverHighlightState UseLens(string key, RectangleF target, float scale, bool strong = false)
        => UseCore(key, target, scale, strong, true);

    private HoverHighlightState UseCore(string key, RectangleF target, float scale, bool strong, bool lens)
    {
        _seen.Add(key);
        if (!_entries.TryGetValue(key, out var entry))
        {
            entry = new Entry { StartTicks = _nowTicks, Target = target, Strong = strong };
            _entries[key] = entry;
        }
        else
        {
            entry.Target = target;
            entry.Strong = strong;
        }
        double ms = (_nowTicks - entry.StartTicks) * 1000.0 / Stopwatch.Frequency;
        float progress = (float)Math.Clamp(ms / HoverHighlight.FocusDurationMs, 0.0, 1.0);
        if (progress < 1f) Active = true;
        return lens
            ? HoverHighlight.InterpolateLens(entry.Target, progress, scale, strong)
            : HoverHighlight.Interpolate(entry.Target, progress, scale, strong);
    }

    public void EndFrame()
    {
        if (_entries.Count == 0)
        {
            Active = false;
            return;
        }
        List<string>? dead = null;
        foreach (var kv in _entries)
        {
            bool seen = false;
            for (int i = 0; i < _seen.Count; i++)
            {
                if (string.Equals(_seen[i], kv.Key, StringComparison.Ordinal)) { seen = true; break; }
            }
            if (!seen) (dead ??= new List<string>()).Add(kv.Key);
        }
        if (dead != null)
        {
            foreach (var k in dead) _entries.Remove(k);
        }
        if (_entries.Count == 0) Active = false;
    }

    public void Reset()
    {
        _entries.Clear();
        _seen.Clear();
        Active = false;
    }
}
