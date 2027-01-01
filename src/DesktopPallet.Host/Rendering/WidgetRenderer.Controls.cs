using System.Numerics;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Interop;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using AlphaMode = Vortice.DCommon.AlphaMode;
using BmpInterp = Vortice.Direct2D1.BitmapInterpolationMode;

namespace DesktopPallet.Host.Rendering;

/// <summary>WidgetRenderer 的通用控件与浮层绘制分部：清单行、通用控件、圆盘封面、字号浮层与命令反馈浮窗。</summary>
internal sealed partial class WidgetRenderer
{
    /// <summary>
    /// 清单行绘制：整行矩形只画一行垂直居中的文本。声明 TextStyles 时按通用样式段构建 DirectWrite 布局；
    /// Block/Level 只套用框架中立的通用块级外观（引用竖条、代码块底纹、分隔线、缩进），不认识业务语义。
    /// </summary>
    private void DrawListRow(ID2D1DeviceContext dc, WidgetSceneElement el, float x, float y, float w, float h,
        float scale, ID2D1Brush brush, bool isLight, byte accentR, byte accentG, byte accentB)
    {
        if (w <= 1f || h <= 1f) return;
        float fs = PreviewFs(el.FontScale > 0f ? Math.Clamp(el.FontScale, 0.5f, 3f) : 1f);
        float pad = InlineEditPad * scale;
        string block = (el.Block ?? "").Trim().ToLowerInvariant();
        float indent = Math.Clamp(el.Level, 0, 6) * 12f * scale;
        dc.PushAxisAlignedClip(new Vortice.RawRectF(x, y, x + w, y + h), AntialiasMode.Aliased);
        if (block == "rule")
        {
            var ruleBrush = Brush(dc, isLight ? Fluent2.C(0, 0, 0, 60) : Fluent2.C(255, 255, 255, 70));
            dc.FillRectangle(new Rect(x + pad, y + h * 0.5f, Math.Max(1f, w - pad * 2f), Math.Max(1f, scale)), ruleBrush);
        }
        else
        {
            if (block == "code")
            {
                var bg = Brush(dc, isLight ? Fluent2.C(0, 0, 0, 16) : Fluent2.C(255, 255, 255, 22));
                dc.FillRoundedRectangle(new RoundedRectangle(
                    new System.Drawing.RectangleF(x + pad, y + 1f * scale,
                        Math.Max(1f, w - pad * 2f), Math.Max(1f, h - 2f * scale)),
                    4f * scale, 4f * scale), bg);
            }
            if (block == "quote")
            {
                var bar = Brush(dc, Fluent2.C(accentR, accentG, accentB, 110));
                dc.FillRectangle(new Rect(x + pad + indent, y + 2f * scale,
                    Math.Max(1f, 2f * scale), Math.Max(1f, h - 4f * scale)), bar);
                indent += 8f * scale;
            }
            float textX = x + pad + indent;
            float textW = Math.Max(1f, w - pad * 2f - indent);
            bool ellipsis = string.Equals(el.TextOverflow, "ellipsis", StringComparison.OrdinalIgnoreCase);
            if (ellipsis)
            {
                // 固定行高：布局矩形高度 = 行高，DWrite 对超出可见行的末行按 trimming 补省略号；
                // ParagraphAlignment.Center 使不足整行高的文本垂直居中（与 TextBlock 的标准组合一致）。
                var fmt = GetListRowFormat(fs, scale, ellipsis: true);
                using var layout = _pool.DWriteFactory.CreateTextLayout(el.Text, fmt, textW, Math.Max(1f, h));
                dc.DrawTextLayout(new Vector2(textX, y), layout, brush);
            }
            else if (el.TextStyles is { Count: > 0 })
            {
                var layout = CreateStyledLayout(el.Text, textW, h, el, scale);
                dc.DrawTextLayout(new Vector2(textX, y), layout, brush);
                layout.Dispose();
            }
            else
            {
                dc.DrawText(el.Text, GetListRowFormat(fs, scale, ellipsis: false), new Rect(textX, y, textW, h), brush);
            }
        }
        dc.PopAxisAlignedClip();
    }

    /// <summary>
    /// 通用控件绘制（框架中立）：组件在元素上声明 control=toggle/button/status/radio/input/date/dropdown/label 时，
    /// 渲染器按控件的通用外观绘制；行内文本一律垂直居中，命中/悬停由条目表与元素命令统一处理。
    /// 渲染器不认识任何业务语义，只做外观与状态呈现。
    /// </summary>
    private void DrawGenericControl(ID2D1DeviceContext dc, WidgetScene s, WidgetSceneElement el,
        string control, float x, float y, float w, float h, ID2D1Brush textBrush, float scale,
        int itemIndex = -1, int elIndex = -1)
    {
        bool light = s.IsLight;
        float s2 = Math.Max(0.5f, scale);
        float fs = el.FontScale > 0f ? el.FontScale : 1f;
        Color4 accent = Fluent2.C(s.AccentR, s.AccentG, s.AccentB);
        var (anchorH, _) = WidgetGridLayout.ParseAnchor(el.CellAnchor);

        // 控件框（input/date/dropdown）共用底纹、边框与垂直居中文本；可选右侧图标字形。
        // 处于宿主原位编辑态时：焦点强调描边 + 选区高亮 + 水平滚动保持光标可见 + 闪烁光标，与编辑框同源。
        void DrawBox(string glyph, float glyphW)
        {
            float r = 5f * s2;
            var edit = s.InlineEdit;
            bool editing = edit != null && edit.ItemIndex == itemIndex && edit.ElIndex == elIndex;
            dc.FillRoundedRectangle(new RoundedRectangle(new System.Drawing.RectangleF(x, y, w, h), r, r),
                Brush(dc, light ? Fluent2.C(255, 255, 255, 220) : Fluent2.C(0x2D, 0x2D, 0x2D, 220)));
            dc.DrawRoundedRectangle(new RoundedRectangle(new System.Drawing.RectangleF(x, y, w, h), r, r),
                editing ? Brush(dc, accent) : Brush(dc, light ? Fluent2.C(0, 0, 0, 38) : Fluent2.C(255, 255, 255, 48)),
                1f * s2);
            float padL = 5f * s2, padR = 5f * s2 + glyphW;
            var fmt = GetRowTextFormat(fs, s2, control == "date" ? 1 : 0);
            string boxText = el.Text ?? "";
            if (editing)
            {
                float avail = Math.Max(1f, w - padL - padR);
                int caret = Math.Clamp(edit!.Caret, 0, boxText.Length);
                float caretOff = caret > 0 ? MeasureTextWidth(boxText[..caret], fmt) : 0f;
                float scrollX = caretOff > avail - 2f * s2 ? caretOff - (avail - 2f * s2) : 0f;
                dc.PushAxisAlignedClip(new Vortice.RawRectF(x + padL, y + 1f * s2, x + w - padR, y + h - 1f * s2),
                    AntialiasMode.Aliased);
                try
                {
                    int selStart = edit.SelectionStart;
                    if (selStart >= 0 && selStart != caret)
                    {
                        int a = Math.Clamp(Math.Min(selStart, caret), 0, boxText.Length);
                        int b = Math.Clamp(Math.Max(selStart, caret), 0, boxText.Length);
                        float x1 = (a > 0 ? MeasureTextWidth(boxText[..a], fmt) : 0f) - scrollX;
                        float x2 = (b > 0 ? MeasureTextWidth(boxText[..b], fmt) : 0f) - scrollX;
                        if (x2 > x1 + 0.5f)
                            dc.FillRectangle(new Rect(x + padL + x1, y + 4f * s2, x2 - x1, Math.Max(1f, h - 8f * s2)),
                                Brush(dc, Fluent2.C(s.AccentR, s.AccentG, s.AccentB, (byte)(light ? 64 : 96))));
                    }
                    if (boxText.Length > 0)
                        dc.DrawText(boxText, fmt, new Rect(x + padL - scrollX, y, 8192f, h), textBrush);
                    if (edit.CaretVisible)
                    {
                        float cx = Math.Clamp(x + padL + caretOff - scrollX, x + padL, x + Math.Max(padL, w - padR - 1f));
                        dc.FillRectangle(new Rect(cx, y + 4f * s2, Math.Max(1f, 1.2f * s2), Math.Max(1f, h - 8f * s2)),
                            Brush(dc, accent));
                    }
                }
                finally { dc.PopAxisAlignedClip(); }
            }
            else if (boxText.Length > 0)
            {
                dc.DrawText(boxText, fmt, new Rect(x + padL, y, Math.Max(1f, w - padL - padR), h), textBrush);
            }
            // 控件内图标与行内文字同量级，不复用大号主图标格式（_glyphFormat），避免撑破控件框。
            var glyphFmt = _btnGlyphSmallFormat ?? _glyphFormat;
            if (glyph.Length > 0 && glyphFmt != null)
                dc.DrawText(glyph, glyphFmt,
                    new Rect(x + w - padR + 1f * s2, y, Math.Max(1f, glyphW - 2f * s2), h),
                    Brush(dc, Fluent2.TextSecondary(light)));
        }

        switch (control)
        {
            case "toggle":
            {
                bool on = el.Value >= 0.5f;
                float tw = Math.Max(1f, w), th = Math.Max(1f, h);
                float r = th / 2f;
                var track = Brush(dc, on ? accent : Fluent2.ControlTrack(light));
                dc.FillRoundedRectangle(new RoundedRectangle(new System.Drawing.RectangleF(x, y, tw, th), r, r), track);
                float inset = Math.Max(2f, th * 0.15f);
                float knobR = Math.Max(1f, (th - inset * 2f) / 2f);
                float kcx = on ? x + tw - inset - knobR : x + inset + knobR;
                float kcy = y + th / 2f;
                var knob = Brush(dc, Fluent2.C(255, 255, 255));
                dc.FillRoundedRectangle(new RoundedRectangle(
                    new System.Drawing.RectangleF(kcx - knobR, kcy - knobR, knobR * 2f, knobR * 2f), knobR, knobR), knob);
                break;
            }
            case "button":
            {
                // 通用语义色调（ghost / selected）：只影响按钮外观，不改变排版与命中。
                // ghost   = 透明底无边框（日历翻页 / 日期格），文字/图标用主文本色；
                // selected = 强调色底 + 白字（日历选中日期），不描边。
                string tone = (el.Tone ?? "").Trim().ToLowerInvariant();
                bool ghost = tone == "ghost";
                bool selected = tone == "selected";
                float radius = ghost || selected
                    ? 6f * s2
                    : Math.Min(Math.Max(1f, h) / 2f, 11f * s2);
                var box = new System.Drawing.RectangleF(x, y, w, h);
                if (selected)
                {
                    dc.FillRoundedRectangle(new RoundedRectangle(box, radius, radius), Brush(dc, accent));
                }
                else if (!ghost)
                {
                    var bg = Brush(dc, light ? Fluent2.C(255, 255, 255) : Fluent2.C(0x33, 0x33, 0x33));
                    dc.FillRoundedRectangle(new RoundedRectangle(box, radius, radius), bg);
                    var border = Brush(dc, light ? Fluent2.C(0, 0, 0, 34) : Fluent2.C(255, 255, 255, 40));
                    dc.DrawRoundedRectangle(new RoundedRectangle(box, radius, radius), border, 1f);
                }
                string label = el.Text ?? "";
                if (label.Length > 0 && _buttonFormat != null)
                {
                    var labelBrush = selected ? Brush(dc, Fluent2.C(255, 255, 255)) : textBrush;
                    dc.DrawText(label, _buttonFormat, new Rect(x, y, w, h), labelBrush);
                }
                else if (el.Icon.Length > 0)
                {
                    // 图标按钮：无文字标签时在按钮矩形内居中绘制声明图标字形（如浏览 / 保存 / 日历翻页）。
                    var iconFmt = _btnGlyphSmallFormat ?? _glyphFormat;
                    if (iconFmt != null)
                        dc.DrawText(GlyphForIcon(el.Icon), iconFmt, new Rect(x, y, w, h),
                            ghost ? textBrush : Brush(dc, Fluent2.IconDefault(light)));
                }
                break;
            }
            case "status":
            case "label":
            {
                string label = el.Text ?? "";
                if (label.Length > 0)
                {
                    var fmt = GetRowTextFormat(fs, s2, anchorH == 0 ? 0 : anchorH == 2 ? 2 : 1);
                    ID2D1Brush sb = control == "status" && el.Value >= 0.5f
                        ? Brush(dc, accent) : (control == "label" ? textBrush
                            : Brush(dc, Fluent2.TextSecondary(light)));
                    // 通用语义色调（error / accent / muted）只覆盖颜色，不改变排版与命中。
                    switch ((el.Tone ?? "").Trim().ToLowerInvariant())
                    {
                        case "error":
                            sb = Brush(dc, light ? Fluent2.C(0xC4, 0x2B, 0x1C) : Fluent2.C(0xFF, 0x99, 0xA4));
                            break;
                        case "accent":
                            sb = Brush(dc, accent);
                            break;
                        case "muted":
                            sb = Brush(dc, Fluent2.TextSecondary(light));
                            break;
                    }
                    dc.DrawText(label, fmt, new Rect(x, y, w, h), sb);
                }
                break;
            }
            case "radio":
            {
                bool on = el.Value >= 0.5f;
                float d = Math.Min(Math.Max(6f, h - 4f * s2), 14f * s2);
                float cy = y + (h - d) / 2f;
                var circle = new Ellipse(new Vector2(x + d / 2f, cy + d / 2f), d / 2f, d / 2f);
                dc.DrawEllipse(circle, Brush(dc, on ? accent : Fluent2.TextSecondary(light)), 1.2f * s2);
                if (on)
                {
                    var inner = new Ellipse(new Vector2(x + d / 2f, cy + d / 2f), d * 0.27f, d * 0.27f);
                    dc.FillEllipse(inner, Brush(dc, accent));
                }
                float tx = x + d + 6f * s2;
                if (el.Text.Length > 0)
                    dc.DrawText(el.Text, GetRowTextFormat(fs, s2, 0),
                        new Rect(tx, y, Math.Max(1f, w - (tx - x)), h), textBrush);
                break;
            }
            case "input":
                DrawBox("", 0f);
                break;
            case "date":
                DrawBox("\uE787", 12f * s2);
                break;
            case "dropdown":
                // 箭头使用 Segoe Fluent / MDL2 图标字形，避免正文文字字体显示缺字方框。
                DrawBox("\uE70D", 12f * s2);
                break;
        }
    }

    /// <summary>
    /// 圆形封面元素：圆形遮罩 + 封面位图（可选按条目声明的 rotate 动画相位绕中心旋转）+ 同心纹路 + 中心标签孔。
    /// 旋转只作用于圆盘内容，圆形遮罩固定；动画声明由组件给出，旋转换算纯几何，渲染器不识别任何插件语义。
    /// </summary>
    private void DrawDisc(ID2D1DeviceContext dc, WidgetScene s, WidgetSceneItem item,
        string anim, int animId, string iconKey,
        float iconLeft, float contentY, float iconDraw, ID2D1Brush textBrush, float scale)
    {
        float r = iconDraw / 2f;
        if (r < 2f) return;
        var center = new System.Numerics.Vector2(iconLeft + r, contentY + r);
        var ellipse = new Ellipse(center, r, r);
        // 图层与椭圆遮罩几何跨帧复用（原每帧新建/释放两次 COM 对象；D2D Layer 可在同 DC 上重复 Push）。
        if (_discLayer == null) _discLayer = dc.CreateLayer();
        // 几何无 SetEllipse（D2D 椭圆几何不可变）：按圆心/半径缓存，覆盖满/换尺寸时才重建。
        var maskKey = (center.X, center.Y, r);
        if (_discMask == null || _discMaskKey != maskKey)
        {
            _discMask?.Dispose();
            _discMask = _pool.D2DFactory.CreateEllipseGeometry(ellipse);
            _discMaskKey = maskKey;
        }
        var layer = _discLayer;
        var mask = _discMask;
        var lp = new LayerParameters
        {
            ContentBounds = new Vortice.RawRectF(iconLeft, contentY, iconLeft + iconDraw, contentY + iconDraw),
            GeometricMask = mask,
            MaskAntialiasMode = AntialiasMode.PerPrimitive,
            MaskTransform = Matrix3x2.Identity,
            Opacity = 1f,
        };
        dc.PushLayer(lp, layer);
        try
        {
            var disc = Brush(dc, Fluent2.C(0x14, 0x14, 0x18, 255));
            dc.FillEllipse(ellipse, disc);
            float angle = anim == AnimType.Rotate ? s.AnimPhase(animId) * (MathF.PI / 180f) : 0f;
            if (angle != 0f) dc.Transform = Matrix3x2.CreateRotation(angle, center);
            try
            {
                if (_bitmaps.TryGetValue(item.Path, out var bmp))
                {
                    // 等比填充（cover）：按位图长宽比放大到「铺满」圆盘正方形，居中裁剪，
                    // 不再把任意比例的封面硬拉伸成正方形（拉伸会让封面比例失真）。
                    float bw = bmp.Size.Width, bh = bmp.Size.Height;
                    float scaleFit = Math.Max(iconDraw / Math.Max(1f, bw), iconDraw / Math.Max(1f, bh));
                    float drawW = bw * scaleFit, drawH = bh * scaleFit;
                    float drawX = iconLeft + (iconDraw - drawW) / 2f;
                    float drawY = contentY + (iconDraw - drawH) / 2f;
                    dc.DrawBitmap(bmp, new Rect(drawX, drawY, drawW, drawH), 1f, BmpInterp.Linear, new Rect(0, 0, bw, bh));
                }
                else if (!string.IsNullOrEmpty(iconKey) && _glyphFormat != null)
                {
                    // 封面尚未就绪：用条目自身声明的图标占位（不写死任何插件图标别名）
                    dc.DrawText(GlyphForIcon(iconKey), _glyphFormat,
                        new Rect(iconLeft, contentY, iconDraw, iconDraw), textBrush);
                }
                var groove = Brush(dc, Fluent2.C(255, 255, 255, 30));
                float step = Math.Max(2f, r * 0.085f);
                for (float rr = r * 0.44f; rr < r * 0.95f; rr += step)
                    dc.DrawEllipse(new Ellipse(center, rr, rr), groove, 0.8f * scale);
                var label = Brush(dc, Fluent2.C(0x2A, 0x2A, 0x30, 235));
                dc.FillEllipse(new Ellipse(center, r * 0.30f, r * 0.30f), label);
                var hole = Brush(dc, Fluent2.C(0xF2, 0xF2, 0xF2, 210));
                dc.FillEllipse(new Ellipse(center, Math.Max(1f, r * 0.045f), Math.Max(1f, r * 0.045f)), hole);
            }
            finally { dc.Transform = Matrix3x2.Identity; }
        }
        finally { dc.PopLayer(); }
    }

    private static void FillRound(ID2D1DeviceContext dc, System.Drawing.RectangleF rect, float radius, ID2D1Brush brush)
    {
        if (rect.Width <= 0f || rect.Height <= 0f) return;
        dc.FillRoundedRectangle(new RoundedRectangle(rect, radius, radius), brush);
    }

    /// <summary>
    /// 绘制字号浮动条（画布坐标）：锚定区 5 按钮盒上方、右对齐；面板内为标题 + 倍率 + 拖拉轨道 + 小/复位/大。
    /// 同时算出与绘制完全同源的命中矩形，供 WidgetWindow 做点击/拖动/复位判定。
    /// </summary>
    private void DrawFontPopover(ID2D1DeviceContext dc, WidgetScene s, ChromeLayout chrome, float scale,
        float ox, float oy, float w, float h, ID2D1Brush textBrush)
    {
        var spec = s.FontScaleSpec!;
        float pw = 228f * scale;
        float ph = 84f * scale;
        var entry = chrome.BottomRight;
        // 右边缘与入口按钮右边缘对齐，底边落在入口按钮上方 6px；再夹进元素矩形避免被窗口区域裁掉。
        float px = entry.Right - pw;
        float py = entry.Top - 6f * scale - ph;
        px = Math.Clamp(px, ox + 4f * scale, Math.Max(ox + 4f * scale, ox + w - pw - 4f * scale));
        py = Math.Clamp(py, oy + 4f * scale, Math.Max(oy + 4f * scale, oy + h - ph - 4f * scale));
        var panel = new System.Drawing.RectangleF(px, py, pw, ph);

        float pad = 14f * scale;
        float trackX = px + pad;
        float trackW = Math.Max(1f, pw - pad * 2f);
        float trackY = py + 44f * scale;
        var trackHit = new System.Drawing.RectangleF(trackX, trackY - 11f * scale, trackW, 22f * scale);
        var reset = new System.Drawing.RectangleF(px + pw / 2f - 24f * scale, py + 60f * scale, 48f * scale, 20f * scale);
        _fontPopover = new FontPopoverLayout(panel, trackHit, reset);

        float radius = Fluent2.CornerLarge * scale;
        using (var bg = dc.CreateSolidColorBrush(s.IsLight ? Fluent2.C(255, 255, 255, 240) : Fluent2.C(32, 34, 42, 244)))
            dc.FillRoundedRectangle(new RoundedRectangle(panel, radius, radius), bg);
        using (var border = dc.CreateSolidColorBrush(s.IsLight ? Fluent2.C(0, 0, 0, 30) : Fluent2.C(255, 255, 255, 42)))
            dc.DrawRoundedRectangle(new RoundedRectangle(panel, radius, radius), border, 1f * scale);

        if (_popLabelFormat != null)
        {
            var labelBrush = Brush(dc, Fluent2.TextPrimary(s.IsLight));
            dc.DrawText(spec.Label.Length > 0 ? spec.Label : "字号", _popLabelFormat,
                new Rect(px + pad, py + 8f * scale, pw * 0.55f, 22f * scale), labelBrush);
        }
        if (_buttonFormat != null)
        {
            double baseline = spec.Default > 0 ? spec.Default : (spec.Value > 0 ? spec.Value : 1);
            string valueText = (s.PreviewFontScale / Math.Max(0.01f, (float)baseline)).ToString("0.00") + "×";
            var valueBrush = Brush(dc, Fluent2.TextSecondary(s.IsLight));
            dc.DrawText(valueText, _buttonFormat,
                new Rect(px + pw - pad - 56f * scale, py + 8f * scale, 56f * scale, 22f * scale), valueBrush);
        }

        double min = spec.Min, max = spec.Max;
        if (max - min < 0.0001) { min = spec.Value - 0.2; max = spec.Value + 0.2; }
        float t = (float)Math.Clamp((s.PreviewFontScale - min) / (max - min), 0.0, 1.0);
        float knobX = trackX + t * trackW;
        float trackH = 4f * scale;
        var trackRect = new System.Drawing.RectangleF(trackX, trackY - trackH / 2f, trackW, trackH);
        using (var groove = dc.CreateSolidColorBrush(Fluent2.ControlTrack(s.IsLight)))
            dc.FillRoundedRectangle(new RoundedRectangle(trackRect, trackH / 2f, trackH / 2f), groove);
        if (knobX > trackX + 0.5f)
        {
            var filled = new System.Drawing.RectangleF(trackX, trackRect.Y, knobX - trackX, trackH);
            var fill = Brush(dc, Fluent2.C(s.AccentR, s.AccentG, s.AccentB, 220));
            dc.FillRoundedRectangle(new RoundedRectangle(filled, trackH / 2f, trackH / 2f), fill);
        }
        float kr = 7f * scale;
        var knobCenter = new Vector2(knobX, trackY);
        using (var knobBrush = dc.CreateSolidColorBrush(Fluent2.C(255, 255, 255, 255)))
            dc.FillEllipse(new Ellipse(knobCenter, kr, kr), knobBrush);
        using (var knobRim = dc.CreateSolidColorBrush(Fluent2.C(s.AccentR, s.AccentG, s.AccentB, 235)))
            dc.DrawEllipse(new Ellipse(knobCenter, kr, kr), knobRim, 1.5f * scale);

        if (_buttonFormat != null)
        {
            var hintBrush = Brush(dc, Fluent2.TextSecondary(s.IsLight));
            dc.DrawText("小", _buttonFormat, new Rect(px + pad, py + 60f * scale, 40f * scale, 20f * scale), hintBrush);
            dc.DrawText("大", _buttonFormat, new Rect(px + pw - pad - 40f * scale, py + 60f * scale, 40f * scale, 20f * scale), hintBrush);
            var resetBrush = Brush(dc, Fluent2.C(s.AccentR, s.AccentG, s.AccentB, 235));
            dc.DrawText("复位", _buttonFormat,
                new Rect(reset.X, reset.Y, reset.Width, reset.Height), resetBrush);
        }
    }

    /// <summary>绘制命令反馈浮窗：功能区显示区居中胶囊，按 opacity 淡出；最上层绘制，不参与命中。</summary>
    private void DrawToast(ID2D1DeviceContext dc, WidgetScene s, float scale)
    {
        if (_toastOpacity <= 0.01f || string.IsNullOrEmpty(_toastText) || _toastFormat == null) return;
        float boxH = 34f * scale;
        float padX = 18f * scale;
        float boxW = Math.Min(Math.Max(40f, s.GridWidth - 16f * scale),
            Math.Max(96f * scale, _toastText.Length * 14f * scale + padX * 2f));
        float cx = s.DisplayLeft + s.GridWidth / 2f;
        float cy = s.DisplayTop + s.GridHeight / 2f;
        var rect = new System.Drawing.RectangleF(cx - boxW / 2f, cy - boxH / 2f, boxW, boxH);
        float r = boxH / 2f;
        byte a = (byte)Math.Round(230f * _toastOpacity);
        using (var bg = dc.CreateSolidColorBrush(s.IsLight ? Fluent2.C(32, 34, 42, a) : Fluent2.C(242, 244, 250, a)))
            dc.FillRoundedRectangle(new RoundedRectangle(rect, r, r), bg);
        using (var border = dc.CreateSolidColorBrush(s.IsLight ? Fluent2.C(0, 0, 0, (byte)(a / 8)) : Fluent2.C(255, 255, 255, (byte)(a / 6))))
            dc.DrawRoundedRectangle(new RoundedRectangle(rect, r, r), border, 1f * scale);
        byte ta = (byte)Math.Round(255f * _toastOpacity);
        using (var text = dc.CreateSolidColorBrush(s.IsLight ? Fluent2.C(255, 255, 255, ta) : Fluent2.C(28, 30, 38, ta)))
            dc.DrawText(_toastText, _toastFormat, new Rect(rect.X, rect.Y, rect.Width, rect.Height), text);
    }

    /// <summary>绘制通用 dropdown 浮层：候选项按 DrawButtonBg 登记 DisplayList Button，命中与悬停同源。</summary>
    private void DrawDropdownPopover(ID2D1DeviceContext dc, WidgetScene s, float scale,
        float ox, float oy, float w, float h, ID2D1Brush textBrush)
    {
        var pop = s.DropdownPopover!;
        if (pop.Options.Count <= 0 || pop.Options.Count > TrayButton.DropdownMax) return;
        pop.OptionRects.Clear();
        float itemH = 28f * scale, pad = 6f * scale;
        float optionW = Math.Max(72f * scale, pop.Anchor.Width);
        float px = Math.Clamp(pop.Anchor.X, ox + 4f * scale, Math.Max(ox + 4f * scale, ox + w - optionW - 4f * scale));
        float ph = pop.Options.Count * itemH + pad * 2f;
        float py = pop.Anchor.Bottom + 4f * scale;
        if (py + ph > oy + h - 4f * scale)
            py = Math.Max(oy + 4f * scale, pop.Anchor.Y - ph - 4f * scale);
        var panel = new System.Drawing.RectangleF(px, py, optionW, ph);
        pop.Panel = panel;
        float r = 8f * scale;
        dc.FillRoundedRectangle(new RoundedRectangle(panel, r, r),
            Brush(dc, s.IsLight ? Fluent2.C(255, 255, 255, 245) : Fluent2.C(36, 38, 46, 248)));
        dc.DrawRoundedRectangle(new RoundedRectangle(panel, r, r),
            Brush(dc, s.IsLight ? Fluent2.C(0, 0, 0, 36) : Fluent2.C(255, 255, 255, 46)), 1f * scale);
        for (int i = 0; i < pop.Options.Count; i++)
        {
            var rect = new System.Drawing.RectangleF(px + pad, py + pad + i * itemH, optionW - pad * 2f, itemH);
            pop.OptionRects.Add(rect);
            int id = TrayButton.DropdownBase + i;
            var st = new DisplayEntryState(s.HoverButton == id, s.PressedButton == id,
                !string.IsNullOrWhiteSpace(pop.CommandId));
            _display.Add(DisplayIds.ButtonBase + id, DisplayEntryKind.Button, rect,
                $"tray:dropdown:{id}", st, id);
            if (st.Hovered || st.Pressed)
                _display.AddPaint(new DisplayPaint(DisplayPaintKind.ButtonFeedback, rect, DisplayLayer.Chrome,
                    Fluent2.SubtlePressed(s.IsLight), Radius: 6f * scale, State: st, AlphaScale: 0.8f));
            if (_buttonFormat != null)
                dc.DrawText(pop.Options[i], _buttonFormat,
                    new Rect(rect.X + 8f * scale, rect.Y, rect.Width - 16f * scale, rect.Height), textBrush);
        }
    }
}
