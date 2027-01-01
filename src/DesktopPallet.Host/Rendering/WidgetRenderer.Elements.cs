using System.Diagnostics;
using System.Numerics;
using DesktopPallet.Core;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using AlphaMode = Vortice.DCommon.AlphaMode;
using BmpInterp = Vortice.Direct2D1.BitmapInterpolationMode;

namespace DesktopPallet.Host.Rendering;

/// <summary>渲染器扩展分部：矢量图元（R3）、序列帧（R3）与元素级变换（R2）辅助。</summary>
internal sealed partial class WidgetRenderer
{
    /// <summary>
    /// 解析图元颜色：主题令牌（text / muted / accent / error / danger）或 #RRGGBB / #AARRGGBB。
    /// 空或非法返回 null（不绘制）。
    /// </summary>
    private static Color4? ResolveElementColor(string? spec, WidgetScene s)
    {
        if (string.IsNullOrWhiteSpace(spec)) return null;
        string c = spec.Trim();
        switch (c.ToLowerInvariant())
        {
            case "text": return Fluent2.TextPrimary(s.IsLight);
            case "muted": return Fluent2.TextSecondary(s.IsLight);
            case "accent": return Fluent2.C(s.AccentR, s.AccentG, s.AccentB);
            case "error": return s.IsLight ? Fluent2.C(0xC4, 0x2B, 0x1C) : Fluent2.C(0xFF, 0x99, 0xA4);
            case "danger": return s.IsLight ? Fluent2.C(0xD1, 0x34, 0x34) : Fluent2.C(0xB3, 0x2A, 0x2A);
        }
        if (c[0] != '#') return null;
        string hex = c[1..];
        try
        {
            if (hex.Length == 6)
            {
                uint rgb = Convert.ToUInt32(hex, 16);
                return Fluent2.C((byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));
            }
            if (hex.Length == 8)
            {
                uint argb = Convert.ToUInt32(hex, 16);
                return Fluent2.C((byte)((argb >> 16) & 0xFF), (byte)((argb >> 8) & 0xFF), (byte)(argb & 0xFF), (byte)((argb >> 24) & 0xFF));
            }
        }
        catch
        {
            // 非法十六进制颜色：不绘制
        }
        return null;
    }

    /// <summary>矢量图元绘制（rect / ellipse / line / polyline / arc）；坐标相对元素矩形，按当前变换矩阵绘制。</summary>
    private void DrawShape(ID2D1DeviceContext dc, WidgetSceneElement el, float x, float y, float w, float h,
        WidgetScene s, float scale)
    {
        if (w <= 0.5f || h <= 0.5f) return;
        Color4? fillC = ResolveElementColor(el.Fill, s);
        Color4? strokeC = ResolveElementColor(el.Stroke, s);
        ID2D1Brush? fill = fillC.HasValue ? Brush(dc, fillC.Value) : null;
        ID2D1Brush? stroke = strokeC.HasValue ? Brush(dc, strokeC.Value) : null;
        float sw = Math.Max(0.5f, el.StrokeWidth * scale);
        switch (el.Type)
        {
            case "rect":
            {
                var rect = new System.Drawing.RectangleF(x, y, w, h);
                float rad = Math.Max(0f, Math.Min(el.Radius * scale, Math.Min(w, h) / 2f));
                var rr = new RoundedRectangle(rect, rad, rad);
                if (fill != null) dc.FillRoundedRectangle(rr, fill);
                if (stroke != null) dc.DrawRoundedRectangle(rr, stroke, sw);
                break;
            }
            case "ellipse":
            {
                var ellipse = new Ellipse(new Vector2(x + w / 2f, y + h / 2f), w / 2f, h / 2f);
                if (fill != null) dc.FillEllipse(ellipse, fill);
                if (stroke != null) dc.DrawEllipse(ellipse, stroke, sw);
                break;
            }
            case "line":
            case "polyline":
            {
                if (el.Points == null || el.Points.Count < 2) break;
                var pts = new List<Vector2>(el.Points.Count);
                foreach (var p in el.Points)
                    if (p != null) pts.Add(new Vector2(x + (float)p.X * w, y + (float)p.Y * h));
                if (pts.Count < 2) break;
                if (fill != null && el.Type == "polyline" && pts.Count >= 3) FillPolygon(dc, pts, fill);
                if (stroke != null) DrawPolyline(dc, pts, stroke, sw, el.LineCap, closed: el.Type == "polyline" && fill != null);
                break;
            }
            case "arc":
            {
                if (Math.Abs(el.SweepAngle) < 0.01f) break;
                float cx = x + w / 2f, cy = y + h / 2f;
                bool full = Math.Abs(el.SweepAngle) >= 359.5f;
                if (full)
                {
                    var ellipse = new Ellipse(new Vector2(cx, cy), w / 2f, h / 2f);
                    if (fill != null) dc.FillEllipse(ellipse, fill);
                    if (stroke != null) dc.DrawEllipse(ellipse, stroke, sw);
                    break;
                }
                int segs = Math.Max(6, (int)Math.Ceiling(Math.Abs(el.SweepAngle) / 4.0));
                var arc = new List<Vector2>(segs + 1);
                for (int i = 0; i <= segs; i++)
                {
                    double a = (el.StartAngle + el.SweepAngle * i / segs) * Math.PI / 180.0;
                    arc.Add(new Vector2(cx + (float)Math.Cos(a) * w / 2f, cy + (float)Math.Sin(a) * h / 2f));
                }
                if (fill != null)
                {
                    // 非整圆填充按扇形（圆心 + 弧线闭合）处理
                    var pie = new List<Vector2>(arc.Count + 1) { new Vector2(cx, cy) };
                    pie.AddRange(arc);
                    FillPolygon(dc, pie, fill);
                }
                if (stroke != null) DrawPolyline(dc, arc, stroke, sw, el.LineCap, closed: false);
                break;
            }
        }
    }

    private void FillPolygon(ID2D1DeviceContext dc, IReadOnlyList<Vector2> pts, ID2D1Brush brush)
    {
        if (pts.Count < 3) return;
        try
        {
            using var geom = _pool.D2DFactory.CreatePathGeometry();
            using (var sink = geom.Open())
            {
                sink.BeginFigure(pts[0], FigureBegin.Filled);
                for (int i = 1; i < pts.Count; i++) sink.AddLine(pts[i]);
                sink.EndFigure(FigureEnd.Closed);
                sink.Close();
            }
            dc.FillGeometry(geom, brush);
        }
        catch
        {
            // 图元构造失败不抛出，跳过本元素
        }
    }

    private static void DrawPolyline(ID2D1DeviceContext dc, IReadOnlyList<Vector2> pts, ID2D1Brush brush,
        float width, string lineCap, bool closed)
    {
        for (int i = 0; i + 1 < pts.Count; i++)
            dc.DrawLine(pts[i], pts[i + 1], brush, width);
        if (closed && pts.Count > 2) dc.DrawLine(pts[^1], pts[0], brush, width);
        if (string.Equals(lineCap, "round", StringComparison.OrdinalIgnoreCase))
        {
            float r = width / 2f;
            for (int i = 0; i < pts.Count; i++)
                dc.FillEllipse(new Ellipse(pts[i], r, r), brush);
        }
    }

    /// <summary>序列帧绘制（R3）：按时间与 fps 计算帧索引，从图集位图取子矩形；隐藏/停播时停在首帧。</summary>
    private void DrawSprite(ID2D1DeviceContext dc, WidgetSceneElement el, float x, float y, float w, float h, WidgetScene s)
    {
        if (string.IsNullOrEmpty(el.SpriteKey) || !_bitmaps.TryGetValue(el.SpriteKey, out var bmp)) return;
        float bw = Math.Max(1f, bmp.Size.Width), bh = Math.Max(1f, bmp.Size.Height);
        int count = Math.Max(1, el.SpriteFrameCount);
        float fw = el.SpriteFrameW > 0 ? Math.Min(el.SpriteFrameW, bw) : bw / count;
        float fh = el.SpriteFrameH > 0 ? Math.Min(el.SpriteFrameH, bh) : bh;
        if (fw < 1f || fh < 1f) return;
        int cols = Math.Max(1, (int)(bw / fw));
        int rows = Math.Max(1, (int)(bh / fh));
        int maxFrames = Math.Min(count, cols * rows);
        int idx = 0;
        if (el.SpritePlaying && maxFrames > 1)
        {
            double sec = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
            long n = (long)(sec * Math.Max(0.1, el.SpriteFps));
            idx = el.SpriteLoop ? (int)(n % maxFrames) : (int)Math.Min(maxFrames - 1, n);
        }
        idx = Math.Clamp(idx, 0, maxFrames - 1);
        var src = new Rect((idx % cols) * fw, (idx / cols) * fh, fw, fh);
        float alpha = Math.Clamp(el.Opacity * el.RuntimeOpacity, 0f, 1f);
        dc.PushAxisAlignedClip(new Vortice.RawRectF(x, y, x + w, y + h), AntialiasMode.Aliased);
        try
        {
            if (el.Fit == "stretch")
            {
                dc.DrawBitmap(bmp, new Rect(x, y, w, h), alpha, BmpInterp.Linear, src);
            }
            else
            {
                float fit = el.Fit == "cover" ? Math.Max(w / fw, h / fh) : Math.Min(w / fw, h / fh);
                float dw = fw * fit, dh = fh * fit;
                dc.DrawBitmap(bmp, new Rect(x + (w - dw) / 2f, y + (h - dh) / 2f, dw, dh), alpha, BmpInterp.Linear, src);
            }
        }
        finally
        {
            dc.PopAxisAlignedClip();
        }
    }
}
