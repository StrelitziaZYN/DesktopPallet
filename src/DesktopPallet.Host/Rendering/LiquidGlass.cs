using System.Drawing;
using System.Numerics;
using Vortice.Direct2D1;
using Vortice.Mathematics;

namespace DesktopPallet.Host.Rendering;

/// <summary>
/// 自绘 Liquid Glass 毛玻璃材质（取消 DWM Mica/Acrylic 路线后由渲染器逐帧绘制）：
/// 多层结构 = 半透明渐变着色 + 强调色/冷色径向光晕 + 指针跟随镜面高光 + 磨砂噪点 +
/// 底部内阴影（玻璃厚度）+ 顶部镜面高光条 + 内侧棱镜折射描边 + 外描边。
/// 全部使用 D2D 渐变/位图画刷，无额外窗口特效或系统依赖，透明合成交换链直接输出。
/// </summary>
internal static class LiquidGlass
{
    /// <summary>在 rect 内绘制 Liquid Glass 面板（rect 为物理像素，radius/scale 为已缩放尺寸）。</summary>
    public static void DrawPanel(ID2D1DeviceContext dc, ID2D1Bitmap1? noise, RectangleF rect, float radius, float scale,
        bool light, byte accentR, byte accentG, byte accentB)
    {
        float w = rect.Width, h = rect.Height;
        if (w <= 2f || h <= 2f) return;
        float s = Math.Max(0.5f, scale);
        float r = Math.Max(1f, radius);
        var rr = new RoundedRectangle(rect, r, r);
        Color4 accent = Fluent2.C(accentR, accentG, accentB);

        // 1) 基底着色：半透明渐变（浅色为乳白玻璃，深色为烟熏玻璃）。无系统背景模糊可用，
        //    因此用高不透明度（约 0.90）压住壁纸纹理的锐度，再靠噪点与高光营造磨砂玻璃质感。
        using (var b = Lin(dc, new[]
               {
                   new GradientStop(0f, light ? Fluent2.C(255, 255, 255, 236) : Fluent2.C(66, 72, 92, 232)),
                   new GradientStop(0.55f, light ? Fluent2.C(246, 248, 252, 228) : Fluent2.C(36, 40, 54, 226)),
                   new GradientStop(1f, light ? Fluent2.C(236, 240, 247, 230) : Fluent2.C(22, 25, 35, 238)),
               }, new Vector2(rect.X, rect.Y), new Vector2(rect.X + w, rect.Y + h)))
        {
            dc.FillRoundedRectangle(rr, b);
        }

        // 2) 强调色光晕（左上）＋冷色光晕（右下）：玻璃折射环境色的色彩流动
        using (var b = Rad(dc, new GradientStop[]
               {
                   new(0f, Fluent2.C(accentR, accentG, accentB, (byte)(light ? 78 : 100))),
                   new(0.5f, Fluent2.C(accentR, accentG, accentB, 24)),
                   new(1f, Fluent2.C(accentR, accentG, accentB, 0)),
               }, rect.X + w * 0.2f, rect.Y + h * 0.08f, w * 0.68f, h * 0.95f))
        {
            dc.FillRoundedRectangle(rr, b);
        }
        using (var b = Rad(dc, new GradientStop[]
               {
                   new(0f, Fluent2.C(120, 172, 255, (byte)(light ? 48 : 66))),
                   new(1f, Fluent2.C(120, 172, 255, 0)),
               }, rect.X + w * 0.86f, rect.Y + h * 0.94f, w * 0.6f, h * 0.85f))
        {
            dc.FillRoundedRectangle(rr, b);
        }

        // 3) 指针跟随光晕已移除（用户要求去掉鼠标光晕）。

        // 4) 磨砂颗粒（噪点贴图平铺，内缩避开圆角保证不溢出圆角轮廓）
        if (noise != null)
        {
            float inset = r * 0.5f;
            var inner = new RectangleF(rect.X + inset, rect.Y + inset, Math.Max(1f, w - inset * 2f), Math.Max(1f, h - inset * 2f));
            try
            {
                using var nb = dc.CreateBitmapBrush(noise, new BitmapBrushProperties(ExtendMode.Wrap, ExtendMode.Wrap, BitmapInterpolationMode.Linear));
                if (nb != null)
                {
                    nb.Opacity = light ? 0.085f : 0.11f;
                    nb.Transform = Matrix3x2.CreateTranslation(rect.X * 0.37f, rect.Y * 0.61f);
                    dc.FillRectangle(inner, nb);
                }
            }
            catch
            {
                // 噪点仅作质感叠加，失败时降级为纯渐变玻璃
            }
        }

        // 5) 底部内阴影：纵向渐变（上方透明 → 底部暗），营造玻璃厚度与边缘压暗
        using (var b = Lin(dc, new[]
               {
                   new GradientStop(0f, Fluent2.C(0, 0, 0, 0)),
                   new GradientStop(0.6f, Fluent2.C(0, 0, 0, 0)),
                   new GradientStop(1f, Fluent2.C(0, 0, 0, (byte)(light ? 32 : 92))),
               }, new Vector2(0f, rect.Y), new Vector2(0f, rect.Y + h)))
        {
            dc.FillRoundedRectangle(rr, b);
        }

        // 6) 顶部镜面高光条（Liquid Glass 标志性的 specular 细亮线）
        if (w > r * 2.4f)
        {
            float padX = r * 1.15f;
            float specH = Math.Max(1f, 1.4f * s);
            var spec = new RectangleF(rect.X + padX, rect.Y + 1.2f * s, Math.Max(1f, w - padX * 2f), specH);
            using var b = Lin(dc, new[]
            {
                new GradientStop(0f, Fluent2.C(255, 255, 255, 0)),
                new GradientStop(0.25f, Fluent2.C(255, 255, 255, (byte)(light ? 175 : 115))),
                new GradientStop(0.75f, Fluent2.C(255, 255, 255, (byte)(light ? 120 : 82))),
                new GradientStop(1f, Fluent2.C(255, 255, 255, 0)),
            }, new Vector2(spec.X, 0f), new Vector2(spec.X + spec.Width, 0f));
            dc.FillRoundedRectangle(new RoundedRectangle(spec, specH / 2f, specH / 2f), b);
        }

        // 7) 内侧棱镜折射描边：左上冷白 → 中段透明 → 右下强调色（模拟玻璃边缘色散与内反射）
        {
            float inset = 0.6f * s;
            float ir = Math.Max(1f, r - inset);
            var rrim = new RoundedRectangle(new RectangleF(rect.X + inset, rect.Y + inset,
                Math.Max(1f, w - inset * 2f), Math.Max(1f, h - inset * 2f)), ir, ir);
            using var b = Lin(dc, new[]
            {
                new GradientStop(0f, Fluent2.C(255, 255, 255, (byte)(light ? 205 : 135))),
                new GradientStop(0.3f, Fluent2.C(180, 220, 255, (byte)(light ? 72 : 52))),
                new GradientStop(0.62f, Fluent2.C(255, 255, 255, 18)),
                new GradientStop(1f, Fluent2.C(accentR, accentG, accentB, (byte)(light ? 125 : 155))),
            }, new Vector2(rect.X, rect.Y), new Vector2(rect.X + w, rect.Y + h));
            dc.DrawRoundedRectangle(rrim, b, 1.1f * s);
        }

        // 8) 外描边：与 Fluent 控件描边一致，保证在浅/深壁纸上都有清晰轮廓
        using (var b = dc.CreateSolidColorBrush(Fluent2.StrokeDefault(light)))
        {
            dc.DrawRoundedRectangle(rr, b, Fluent2.StrokeThin * s);
        }

        // 9) 边缘 rimlight 轮廓高光（统一 Liquid Glass 视觉：静态面板也带轮廓高光）
        DrawRimlight(dc, rect, r, s, light, accentR, accentG, accentB, -0.6f, -0.6f, 0.9f);
    }

    /// <summary>
    /// Liquid Glass 玻璃面板（用于 HwndRenderTarget 承载的对话框 / 新建托盘向导背景）：
    /// 半透明渐变着色 + 强调色/冷色径向光晕 + 底部内阴影 + 顶部镜面高光 + 内侧棱镜折射描边。
    /// 与 <see cref="DrawPanel"/> 的视觉语言一致，但不含噪点与指针光晕（HwndRenderTarget 无位图噪点能力）。
    /// </summary>
    public static void DrawGlassPanel(ID2D1RenderTarget rt, RectangleF rect, float radius, float scale,
        bool light, byte accentR, byte accentG, byte accentB)
    {
        float s = Math.Max(0.5f, scale);
        float w = rect.Width, h = rect.Height;
        if (w <= 2f || h <= 2f) return;
        float r = Math.Max(1f, radius);
        var rr = new RoundedRectangle(rect, r, r);

        void FillGradient(System.Numerics.Vector2 start, System.Numerics.Vector2 end, GradientStop[] stops)
        {
            using var col = rt.CreateGradientStopCollection(stops, Gamma.StandardRgb, ExtendMode.Clamp);
            using var brush = rt.CreateLinearGradientBrush(new LinearGradientBrushProperties { StartPoint = start, EndPoint = end }, col);
            rt.FillRoundedRectangle(rr, brush);
        }

        // 基底着色：纯色半透明玻璃（浅色为乳白玻璃，深色为烟熏玻璃），去掉垂直渐变与径向光晕，
        // 营造干净统一的纯色模糊玻璃质感；磨砂/折射层次交由底部内阴影与噪点承担。

        using (var b = rt.CreateSolidColorBrush(light ? Fluent2.C(246, 248, 252, 234) : Fluent2.C(36, 40, 54, 232)))
        {
            rt.FillRoundedRectangle(rr, b);
        }

        // 底部内阴影
        FillGradient(new System.Numerics.Vector2(0f, rect.Y), new System.Numerics.Vector2(0f, rect.Y + h), new[]
        {
            new GradientStop(0f, Fluent2.C(0, 0, 0, 0)),
            new GradientStop(0.6f, Fluent2.C(0, 0, 0, 0)),
            new GradientStop(1f, Fluent2.C(0, 0, 0, (byte)(light ? 32 : 92))),
        });

        // 顶部镜面高光条
        if (w > r * 2.4f)
        {
            float padX = r * 1.15f;
            float specH = Math.Max(1f, 1.4f * s);
            var spec = new RectangleF(rect.X + padX, rect.Y + 1.2f * s, Math.Max(1f, w - padX * 2f), specH);
            using var col = rt.CreateGradientStopCollection(new[]
            {
                new GradientStop(0f, Fluent2.C(255, 255, 255, 0)),
                new GradientStop(0.25f, Fluent2.C(255, 255, 255, (byte)(light ? 175 : 115))),
                new GradientStop(0.75f, Fluent2.C(255, 255, 255, (byte)(light ? 120 : 82))),
                new GradientStop(1f, Fluent2.C(255, 255, 255, 0)),
            }, Gamma.StandardRgb, ExtendMode.Clamp);
            using var b = rt.CreateLinearGradientBrush(new LinearGradientBrushProperties
            {
                StartPoint = new System.Numerics.Vector2(spec.X, 0f),
                EndPoint = new System.Numerics.Vector2(spec.X + spec.Width, 0f),
            }, col);
            rt.FillRoundedRectangle(new RoundedRectangle(spec, specH / 2f, specH / 2f), b);
        }

        // 内侧棱镜折射描边
        {
            float inset = 0.6f * s;
            float ir = Math.Max(1f, r - inset);
            var rrim = new RoundedRectangle(new RectangleF(rect.X + inset, rect.Y + inset,
                Math.Max(1f, w - inset * 2f), Math.Max(1f, h - inset * 2f)), ir, ir);
            using var col = rt.CreateGradientStopCollection(new[]
            {
                new GradientStop(0f, Fluent2.C(255, 255, 255, (byte)(light ? 205 : 135))),
                new GradientStop(0.3f, Fluent2.C(180, 220, 255, (byte)(light ? 72 : 52))),
                new GradientStop(0.62f, Fluent2.C(255, 255, 255, 18)),
                new GradientStop(1f, Fluent2.C(accentR, accentG, accentB, (byte)(light ? 125 : 155))),
            }, Gamma.StandardRgb, ExtendMode.Clamp);
            using var b = rt.CreateLinearGradientBrush(new LinearGradientBrushProperties
            {
                StartPoint = new System.Numerics.Vector2(rect.X, rect.Y),
                EndPoint = new System.Numerics.Vector2(rect.X + w, rect.Y + h),
            }, col);
            rt.DrawRoundedRectangle(rrim, b, 1.1f * s);
        }

        // 边缘 rimlight 轮廓高光（统一 Liquid Glass 视觉：对话框/向导背景也带轮廓高光）
        DrawRimlight(rt, rect, r, s, light, accentR, accentG, accentB, -0.6f, -0.6f, 0.9f);
    }

    /// <summary>
    /// 统一「边缘 rimlight（轮廓高光）」原语：参考 bilalgursen/liquid-glass 引擎的 rim light
    /// （uRim=0.55、facing²×0.9 + away²×0.55、fresnel pow(1-n·z,6)、lean=0.4 朝光源倾斜）。
    /// 在 rect 内缘绘制三层：① 宽 fresnel 柔光带（贴边渐隐）② 明亮 rim 细线（朝光源倾斜）
    /// ③ 最外缘 1px outline（不随 scale 变化的稳定轮廓线）。
    /// lightDirX/lightDirY 为光源方向单位向量（默认左上 (-0.6,-0.6)）；&lt;0 表示无效。
    /// 供托盘面板、对话框背景、标题栏、卡片、按钮、开关、徽章等所有玻璃表面统一复用，
    /// 使静态态与悬浮态的轮廓高光视觉一致。
    /// </summary>
    public static void DrawRimlight(ID2D1RenderTarget rt, RectangleF rect, float radius, float scale,
        bool light, byte accentR, byte accentG, byte accentB,
        float lightDirX = -0.6f, float lightDirY = -0.6f, float strength = 1f)
    {
        if (rect.Width <= 4f || rect.Height <= 4f) return;
        float s = Math.Max(0.5f, scale);
        float k = Math.Clamp(strength, 0f, 2f);
        float inset = 0.7f * s;
        var inner = new RectangleF(rect.X + inset, rect.Y + inset,
            Math.Max(2f, rect.Width - inset * 2f), Math.Max(2f, rect.Height - inset * 2f));
        float r = Math.Max(1f, Math.Min(radius, Math.Min(inner.Width, inner.Height) * 0.5f));
        var rr = new RoundedRectangle(inner, r, r);

        float cx = inner.X + inner.Width * 0.5f;
        float cy = inner.Y + inner.Height * 0.5f;
        float reach = Math.Max(inner.Width, inner.Height) * 0.62f;

        // 光源方向：归一化；无效时回退左上固定光
        float dx = lightDirX, dy = lightDirY;
        double len = Math.Sqrt((double)dx * dx + (double)dy * dy);
        float ux, uy;
        if (len > 1e-3)
        {
            ux = (float)(dx / len); uy = (float)(dy / len);
        }
        else
        {
            ux = -0.6f; uy = -0.6f;
            double l2 = Math.Sqrt((double)ux * ux + (double)uy * uy);
            ux = (float)(ux / l2); uy = (float)(uy / l2);
        }

        // 参考库常量：uRim=0.55、facing²×0.9、away²×0.55、fresnel 0.02×pow(6)
        float gain = 3.1f * k;
        byte near = A(0.55f * 0.9f * 255f * gain);
        byte far = A(0.55f * 0.55f * 255f * gain);

        // 朝光源方向的线性渐变：0=背离光源，1=朝向光源
        var stops = new[]
        {
            new GradientStop(0f, Fluent2.C(255, 255, 255, A(far * 0.55f))),
            new GradientStop(0.35f, Fluent2.C(255, 255, 255, A(far * 0.12f))),
            new GradientStop(0.62f, Fluent2.C(255, 255, 255, A(near * 0.10f))),
            new GradientStop(1f, Fluent2.C(255, 255, 255, A(near * 0.55f))),
        };
        var start = new Vector2(cx - ux * reach, cy - uy * reach);
        var end = new Vector2(cx + ux * reach, cy + uy * reach);

        void Stroke(float width)
        {
            using var col = rt.CreateGradientStopCollection(stops, Gamma.StandardRgb, ExtendMode.Clamp);
            using var brush = rt.CreateLinearGradientBrush(new LinearGradientBrushProperties
            {
                StartPoint = start,
                EndPoint = end,
            }, col);
            rt.DrawRoundedRectangle(rr, brush, width);
        }

        // ① 宽 fresnel 柔光带（贴边渐隐，仅边缘、不覆盖中心）
        var fresnel = new[]
        {
            new GradientStop(0f, Fluent2.C(255, 255, 255, 0)),
            new GradientStop(0.42f, Fluent2.C(255, 255, 255, 0)),
            new GradientStop(0.74f, Fluent2.C(255, 255, 255, A(near * 0.06f))),
            new GradientStop(1f, Fluent2.C(255, 255, 255, A(near * 0.14f))),
        };
        using (var col = rt.CreateGradientStopCollection(fresnel, Gamma.StandardRgb, ExtendMode.Clamp))
        using (var brush = rt.CreateLinearGradientBrush(new LinearGradientBrushProperties { StartPoint = start, EndPoint = end }, col))
        {
            rt.DrawRoundedRectangle(rr, brush, 5f * s);
        }

        // ② 柔和光环 + ③ 明亮 rim 细线（朝光源倾斜）
        Stroke(3.0f * s);
        Stroke(1.0f * s);

        // ④ 最外缘稳定 outline：视觉粗细恒定 1 物理像素，不随 DPI/缩放变化
        using (var col = rt.CreateGradientStopCollection(new[]
        {
            new GradientStop(0f, Fluent2.C(255, 255, 255, A(far * 0.5f))),
            new GradientStop(0.5f, Fluent2.C(255, 255, 255, A(near * 0.18f))),
            new GradientStop(1f, Fluent2.C(255, 255, 255, A(near * 0.5f))),
        }, Gamma.StandardRgb, ExtendMode.Clamp))
        using (var obrush = rt.CreateLinearGradientBrush(new LinearGradientBrushProperties { StartPoint = start, EndPoint = end }, col))
        {
            rt.DrawRoundedRectangle(new RoundedRectangle(rect, Math.Max(1f, radius), Math.Max(1f, radius)), obrush, 1f);
        }
    }

    private static byte A(float value) => (byte)Math.Clamp((int)Math.Round(value), 0, 255);

    private static ID2D1LinearGradientBrush Lin(ID2D1DeviceContext dc, GradientStop[] stops, Vector2 start, Vector2 end)
    {
        var collection = dc.CreateGradientStopCollection(stops, Gamma.StandardRgb, ExtendMode.Clamp);
        try
        {
            return dc.CreateLinearGradientBrush(new LinearGradientBrushProperties { StartPoint = start, EndPoint = end }, collection);
        }
        catch
        {
            collection.Dispose();
            throw;
        }
    }

    private static ID2D1RadialGradientBrush Rad(ID2D1DeviceContext dc, GradientStop[] stops, float cx, float cy, float rx, float ry)
    {
        var collection = dc.CreateGradientStopCollection(stops, Gamma.StandardRgb, ExtendMode.Clamp);
        try
        {
            return dc.CreateRadialGradientBrush(new RadialGradientBrushProperties
            {
                Center = new Vector2(cx, cy),
                GradientOriginOffset = Vector2.Zero,
                RadiusX = Math.Max(1f, rx),
                RadiusY = Math.Max(1f, ry),
            }, collection);
        }
        catch
        {
            collection.Dispose();
            throw;
        }
    }
}
