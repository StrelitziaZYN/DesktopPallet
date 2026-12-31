using System.Drawing;
using System.Runtime.InteropServices;
using DesktopPallet.Core.Widgets;
using Vortice;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DXGI;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using AlphaMode = Vortice.DCommon.AlphaMode;

namespace DesktopPallet.Render;

/// <summary>
/// 离屏光栅器（D1-05）：RenderDisplayList → D2D（DC RenderTarget，WARP/软件光栅）+ DWrite →
/// BGRA 像素（DIB Section 读回）→ PNG（<see cref="PngWriter"/>）。
///
/// 定位与降级规则（见 docs/HEADLESS_RENDER.md §7）：
///  - 只绘制通用原语（面板/显示区/8 区 chrome/条目卡片/文本/图标字形/进度条/开关/滚动条/空态）；
///  - 不创建窗口、不建 D3D 交换链、不依赖宿主 WidgetRenderer，不承诺与宿主逐像素一致；
///  - D2D 固定 96 DPI（不受系统 DPI 影响）、固定色板、固定字体（Segoe UI / Segoe Fluent Icons，缺失回退）；
///  - 输出字节稳定性依赖同一运行时/字体环境：同输入在同一机器连续运行逐字节一致。
/// </summary>
public static class RenderRasterizer
{
    /// <summary>渲染为 PNG 字节（8-bit RGB，不透明）。</summary>
    public static byte[] ToPng(RenderDocument doc)
    {
        var bgra = RenderBgra(doc, out int width, out int height);
        return PngWriter.EncodeRgbFromBgra(width, height, bgra);
    }

    /// <summary>渲染为 BGRA 像素（宽高取 <see cref="RenderViewport.Width"/> / Height）。</summary>
    public static byte[] RenderBgra(RenderDocument doc, out int width, out int height)
    {
        ArgumentNullException.ThrowIfNull(doc);
        width = Math.Max(1, doc.Viewport.Width);
        height = Math.Max(1, doc.Viewport.Height);
        bool light = !string.Equals(doc.Viewport.Theme, "dark", StringComparison.OrdinalIgnoreCase);
        float s = (float)Math.Max(0.5, doc.Viewport.Scale);
        var pal = PaletteTable.For(light);

        IntPtr hdc = IntPtr.Zero, hbmp = IntPtr.Zero, old = IntPtr.Zero, bits = IntPtr.Zero;
        try
        {
            hdc = CreateCompatibleDC(IntPtr.Zero);
            if (hdc == IntPtr.Zero) throw new HeadlessRenderException("CLI005", "离屏光栅初始化失败：CreateCompatibleDC");
            var bmi = new BitmapInfo();
            bmi.Header.Size = (uint)Marshal.SizeOf<BitmapInfoHeader>();
            bmi.Header.Width = width;
            bmi.Header.Height = -height; // top-down DIB
            bmi.Header.Planes = 1;
            bmi.Header.BitCount = 32;
            bmi.Header.Compression = 0; // BI_RGB
            hbmp = CreateDIBSection(hdc, ref bmi, 0, out bits, IntPtr.Zero, 0);
            if (hbmp == IntPtr.Zero || bits == IntPtr.Zero)
                throw new HeadlessRenderException("CLI005", "离屏光栅初始化失败：CreateDIBSection");
            old = SelectObject(hdc, hbmp);

            using var d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory>(Vortice.Direct2D1.FactoryType.SingleThreaded);
            var props = new RenderTargetProperties(
                RenderTargetType.Default,
                new PixelFormat(Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied),
                96f, 96f, RenderTargetUsage.None, FeatureLevel.Default);
            using var rt = d2dFactory.CreateDCRenderTarget(props);
            rt.BindDC(hdc, new RawRect(0, 0, width, height));
            using var dwrite = DWrite.DWriteCreateFactory<IDWriteFactory>();

            rt.BeginDraw();
            rt.Clear(pal.Canvas);
            using (var painter = new Painter(rt, dwrite, pal, s))
                painter.Draw(doc);
            var hr = rt.EndDraw();
            if (hr.Failure) throw new HeadlessRenderException("CLI005", "离屏光栅绘制失败：" + hr);

            var result = new byte[width * height * 4];
            Marshal.Copy(bits, result, 0, result.Length);
            return result;
        }
        catch (HeadlessRenderException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new HeadlessRenderException("CLI005", "离屏光栅失败：" + ex.Message, ex);
        }
        finally
        {
            if (old != IntPtr.Zero && hdc != IntPtr.Zero) SelectObject(hdc, old);
            if (hbmp != IntPtr.Zero) DeleteObject(hbmp);
            if (hdc != IntPtr.Zero) DeleteDC(hdc);
        }
    }

    // ---------------- 固定色板（与宿主 Liquid Glass 视觉近似，不作为像素比对基准） ----------------

    private readonly record struct PaletteTableEntry(
        Color4 Canvas, Color4 Panel, Color4 Display, Color4 Card, Color4 Border,
        Color4 Text, Color4 TextSecondary, Color4 Accent, Color4 Track, Color4 Thumb,
        Color4 ButtonBg, Color4 InputBg, Color4 SwitchOff);

    private static Color4 C(byte r, byte g, byte b, byte a = 255) => new(r / 255f, g / 255f, b / 255f, a / 255f);

    private static class PaletteTable
    {
        public static readonly PaletteTableEntry Light = new(
            C(0xE8, 0xEA, 0xEE), C(0xF4, 0xF5, 0xF7), C(0xFB, 0xFB, 0xFC), C(0xFF, 0xFF, 0xFF), C(0, 0, 0, 36),
            C(0x1B, 0x1B, 0x1B), C(0x5B, 0x61, 0x6B), C(0x00, 0x67, 0xC0), C(0, 0, 0, 26), C(0, 0, 0, 82),
            C(0, 0, 0, 13), C(0xFF, 0xFF, 0xFF), C(0, 0, 0, 61));

        public static readonly PaletteTableEntry Dark = new(
            C(0x0C, 0x0E, 0x12), C(0x1F, 0x21, 0x26), C(0x17, 0x19, 0x1D), C(0x2A, 0x2C, 0x31), C(255, 255, 255, 41),
            C(0xFF, 0xFF, 0xFF), C(0xA9, 0xB0, 0xBC), C(0x4C, 0xC2, 0xFF), C(255, 255, 255, 36), C(255, 255, 255, 102),
            C(255, 255, 255, 18), C(0x1B, 0x1D, 0x22), C(255, 255, 255, 71));

        public static PaletteTableEntry For(bool light) => light ? Light : Dark;
    }

    // ---------------- GDI DIB Section（读回像素） ----------------

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        public uint Colors;
    }

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfo pbmi, uint usage, out IntPtr bits,
        IntPtr hSection, uint offset);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern bool DeleteObject(IntPtr h);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern bool DeleteDC(IntPtr hdc);

    // ---------------- 绘制器 ----------------

    private sealed class Painter : IDisposable
    {
        private readonly ID2D1RenderTarget _rt;
        private readonly IDWriteFactory _dw;
        private readonly PaletteTableEntry _pal;
        private readonly float _s;
        private readonly string _textFamily;
        private readonly string _iconFamily;
        private readonly List<IDisposable> _owned = new();
        private readonly Dictionary<string, IDWriteTextFormat> _formats = new(StringComparer.Ordinal);
        private readonly ID2D1SolidColorBrush _bPanel, _bDisplay, _bCard, _bBorder, _bText, _bSub, _bAccent,
            _bTrack, _bThumb, _bBtn, _bInput, _bSwitchOff, _bWhite;

        public Painter(ID2D1RenderTarget rt, IDWriteFactory dw, PaletteTableEntry pal, float scale)
        {
            _rt = rt;
            _dw = dw;
            _pal = pal;
            _s = scale;
            _textFamily = ResolveFont(_dw, "Segoe UI Variable Text", "Segoe UI");
            _iconFamily = ResolveFont(_dw, "Segoe Fluent Icons", "Segoe MDL2 Assets");
            _bPanel = Brush(pal.Panel);
            _bDisplay = Brush(pal.Display);
            _bCard = Brush(pal.Card);
            _bBorder = Brush(pal.Border);
            _bText = Brush(pal.Text);
            _bSub = Brush(pal.TextSecondary);
            _bAccent = Brush(pal.Accent);
            _bTrack = Brush(pal.Track);
            _bThumb = Brush(pal.Thumb);
            _bBtn = Brush(pal.ButtonBg);
            _bInput = Brush(pal.InputBg);
            _bSwitchOff = Brush(pal.SwitchOff);
            _bWhite = Brush(C(0xFF, 0xFF, 0xFF));
        }

        public void Dispose()
        {
            foreach (var d in _owned) d.Dispose();
            _owned.Clear();
            _formats.Clear();
        }

        private ID2D1SolidColorBrush Brush(Color4 c)
        {
            var b = _rt.CreateSolidColorBrush(c);
            _owned.Add(b);
            return b;
        }

        private static string ResolveFont(IDWriteFactory factory, string preferred, string fallback)
        {
            try
            {
                using var collection = factory.GetSystemFontCollection(false);
                if (collection != null && collection.FindFamilyName(preferred, out _)) return preferred;
            }
            catch
            {
                // 字体枚举失败时直接回退
            }
            return fallback;
        }

        private IDWriteTextFormat Fmt(string family, FontWeight weight, float size, TextAlignment align,
            ParagraphAlignment par = ParagraphAlignment.Center, bool wrap = false)
        {
            float px = Math.Max(1f, size);
            string key = $"{family}|{(int)weight}|{px:F2}|{(int)align}|{(int)par}|{(wrap ? 1 : 0)}";
            if (_formats.TryGetValue(key, out var f)) return f;
            f = _dw.CreateTextFormat(family, weight, FontStyle.Normal, FontStretch.Normal, px);
            f.TextAlignment = align;
            f.ParagraphAlignment = par;
            f.WordWrapping = wrap ? WordWrapping.Wrap : WordWrapping.NoWrap;
            _formats[key] = f;
            _owned.Add(f);
            return f;
        }

        // ---- 原语 ----

        private void FillRect(RenderRect r, ID2D1SolidColorBrush b)
        {
            if (r.Width <= 0f || r.Height <= 0f) return;
            _rt.FillRectangle(new RectangleF(r.X, r.Y, r.Width, r.Height), b);
        }

        private void FillRound(RenderRect r, float radius, ID2D1SolidColorBrush b)
        {
            if (r.Width <= 0f || r.Height <= 0f) return;
            float rad = Math.Clamp(radius, 0f, Math.Min(r.Width, r.Height) / 2f);
            _rt.FillRoundedRectangle(new RoundedRectangle(new RectangleF(r.X, r.Y, r.Width, r.Height), rad, rad), b);
        }

        private void StrokeRound(RenderRect r, float radius, ID2D1SolidColorBrush b, float stroke)
        {
            if (r.Width <= 0f || r.Height <= 0f) return;
            float rad = Math.Clamp(radius, 0f, Math.Min(r.Width, r.Height) / 2f);
            _rt.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(r.X, r.Y, r.Width, r.Height), rad, rad), b, stroke);
        }

        private void Text(string text, IDWriteTextFormat fmt, RenderRect r, ID2D1SolidColorBrush brush)
        {
            if (string.IsNullOrEmpty(text) || r.Width <= 1f || r.Height <= 1f) return;
            _rt.DrawText(text, fmt, new Rect(r.X, r.Y, r.Width, r.Height), brush);
        }

        private void GlyphRaw(string glyph, RenderRect r, float fontSize, ID2D1SolidColorBrush brush)
        {
            if (string.IsNullOrEmpty(glyph)) return;
            var fmt = Fmt(_iconFamily, FontWeight.Normal, fontSize, TextAlignment.Center);
            Text(glyph, fmt, r, brush);
        }

        private void Glyph(string icon, RenderRect r, float fontSize, ID2D1SolidColorBrush brush)
        {
            if (string.IsNullOrWhiteSpace(icon)) return;
            GlyphRaw(GlyphForIcon(icon), r, fontSize, brush);
        }

        private void TextOrGlyph(string icon, string text, RenderRect r, float fontSize, ID2D1SolidColorBrush brush)
        {
            if (!string.IsNullOrWhiteSpace(icon))
                Glyph(icon, r, fontSize, brush);
            else if (!string.IsNullOrEmpty(text))
                Text(text, Fmt(_textFamily, FontWeight.Normal, fontSize, TextAlignment.Center), r, brush);
        }

        // ---- 图元映射（镜像宿主 WidgetRenderer.GlyphForIcon） ----

        private static string GlyphForIcon(string key)
        {
            if (WidgetLayoutSpec.TryResolveGlyph(key, out var glyph)) return glyph;
            return key.Trim().ToLowerInvariant() switch
            {
                "cpu" or "processor" => "\uE950",
                "mem" or "memory" or "ram" => "\uE964",
                "time" or "clock" or "uptime" => "\uE823",
                "disk" or "storage" => "\uEDA2",
                "net" or "network" or "wifi" => "\uE968",
                "service" or "gear" or "settings" => "\uE713",
                "perf" or "monitor" or "chart" or "analytics" => "\uE9D2",
                "back" or "return" or "backarrow" => "\uE72B",
                "chevron" or "chevronleft" => "\uE76B",
                "gpu" or "graphics" or "video" => "\uE950",
                "battery" or "power" => "\uE83F",
                "volume" or "sound" or "audio" => "\uE767",
                "folder" or "directory" => "\uE8B7",
                "calendar" or "date" => "\uE787",
                "prev" or "previous" or "prevtrack" => "\uE892",
                "next" or "nexttrack" => "\uE893",
                "play" => "\uE768",
                "pause" => "\uE769",
                "playpause" => "\uE768",
                "media" or "music" => "\uE8D6",
                _ => "\uE8B7",
            };
        }

        // ---- 文档 → 画布 ----

        public void Draw(RenderDocument doc)
        {
            var entries = doc.DisplayList.Entries;
            // 面板基底永远先画（保证内容/外延按钮位于其上层）
            foreach (var e in entries)
                if (e.Kind == "panel") DrawPanel(e);

            foreach (var e in entries)
            {
                switch (e.Kind)
                {
                    case "panel":
                        break;
                    case "display":
                        FillRect(e.Rect, _bDisplay);
                        break;
                    case "chrome":
                        DrawChrome(e);
                        break;
                    case "slot":
                    case "topButton":
                    case "extensionButton":
                        DrawIconButton(e.Rect, e.Icon ?? "");
                        break;
                    case "scrollbar":
                        DrawScrollbar(e);
                        break;
                    case "emptyText":
                        Text(e.Text ?? "",
                            Fmt(_textFamily, FontWeight.Normal, 12f * _s, TextAlignment.Center, ParagraphAlignment.Center, wrap: true),
                            e.Rect, _bSub);
                        break;
                    case "item":
                        DrawItem(e);
                        break;
                }
            }
        }

        private void DrawPanel(RenderEntry e)
        {
            float radius = e.Radius ?? 16f * _s;
            FillRound(e.Rect, radius, _bPanel);
            StrokeRound(e.Rect, radius, _bBorder, Math.Max(1f, 1f * _s));
        }

        private void DrawChrome(RenderEntry e)
        {
            if (e.Visible == false) return;
            switch (e.Role)
            {
                case "title":
                    DrawTitle(e);
                    break;
                case "close":
                    FillRound(e.Rect, 6f * _s, _bBtn);
                    GlyphRaw("\uE711", e.Rect, 17f * _s, _bText);
                    break;
                case "back":
                    DrawIconButton(e.Rect, string.IsNullOrWhiteSpace(e.Icon) ? "back" : e.Icon!);
                    break;
                case "settings":
                    DrawIconButton(e.Rect, string.IsNullOrWhiteSpace(e.Icon) ? "settings" : e.Icon!);
                    break;
                case "fontScale":
                    FillRound(e.Rect, 6f * _s, _bBtn);
                    TextOrGlyph(e.Icon ?? "", e.Text ?? "Aa", e.Rect, 12f * _s, _bText);
                    break;
            }
        }

        private void DrawTitle(RenderEntry e)
        {
            var r = e.Rect;
            if (r.Width <= 1f || r.Height <= 1f) return;
            float pad = 7f * _s, iconBox = 20f * _s, gap = 6f * _s;
            string icon = e.Icon ?? "";
            float textX = r.X + pad;
            if (icon.Length > 0)
            {
                Glyph(icon, new RenderRect(r.X + pad, r.Y, iconBox, r.Height), 15f * _s, _bText);
                textX = r.X + pad + iconBox + gap;
            }
            float textW = Math.Max(0f, r.X + r.Width - pad - textX);
            Text(e.Text ?? "", Fmt(_textFamily, FontWeight.SemiBold, 13f * _s, TextAlignment.Leading),
                new RenderRect(textX, r.Y, textW, r.Height), _bText);
        }

        private void DrawIconButton(RenderRect rect, string icon)
        {
            if (rect.Width <= 1f || rect.Height <= 1f) return;
            FillRound(rect, 6f * _s, _bBtn);
            Glyph(icon, rect, 17f * _s, _bText);
        }

        private void DrawScrollbar(RenderEntry e)
        {
            var r = e.Rect;
            if (r.Width <= 0f || r.Height <= 0f) return;
            float rad = r.Width / 2f;
            FillRound(r, rad, _bTrack);
            float thumb = Math.Clamp(e.ThumbLength ?? r.Height * 0.4f, 1f, r.Height);
            float frac = (float)Math.Clamp(e.Value ?? 0d, 0d, 1d);
            var tr = new RenderRect(r.X, r.Y + (r.Height - thumb) * frac, r.Width, thumb);
            FillRound(tr, rad, _bThumb);
        }

        private void DrawItem(RenderEntry e)
        {
            var r = e.Rect;
            float inset = 2f * _s;
            var card = new RenderRect(r.X + inset, r.Y + inset,
                Math.Max(0f, r.Width - inset * 2f), Math.Max(0f, r.Height - inset * 2f));
            float radius = 8f * _s;
            FillRound(card, radius, _bCard);
            StrokeRound(card, radius, _bBorder, Math.Max(1f, 1f * _s));

            if (e.Elements is { Count: > 0 })
            {
                bool anyDrawn = false;
                foreach (var el in e.Elements)
                    if (DrawElement(el, card)) anyDrawn = true;
                if (anyDrawn) return;
            }
            // 元素全部为空（例如占位元素只声明动画）时回退绘制条目自身的文本/副文本/图标/进度
            DrawStack(e.Icon ?? "", e.Text ?? "", e.SubText ?? "", e.Value, e.Anchor ?? "", card, 1.0);
        }

        /// <summary>绘制单个元素；返回是否实际绘制了内容（供条目级空元素回退判断）。</summary>
        private bool DrawElement(RenderElement el, RenderRect card)
        {
            var r = el.Rect.Width > 0.5f && el.Rect.Height > 0.5f ? el.Rect : card;
            bool hasText = !string.IsNullOrEmpty(el.Text);
            bool hasSub = !string.IsNullOrEmpty(el.SubText);
            bool hasIcon = !string.IsNullOrEmpty(el.Icon);
            bool hasValue = el.Value >= 0;
            if (!hasText && !hasSub && !hasIcon && !hasValue) return false;

            string control = (el.Control ?? "").Trim().ToLowerInvariant();
            switch (control)
            {
                case "input":
                case "dropdown":
                case "date":
                    DrawInput(el, r, control);
                    break;
                case "label":
                    Text(el.Text ?? "", Fmt(_textFamily, FontWeight.Normal, 12f * _s, TextAlignment.Leading), r, _bText);
                    break;
                case "radio":
                    DrawRadio(el, r);
                    break;
                case "toggle":
                    DrawToggle(r, el.Value >= 0.5);
                    break;
                default:
                    if (el.IconOnly)
                        Glyph(el.Icon ?? "", r, Math.Max(8f * _s, Math.Min(r.Height * 0.7f, 20f * _s)), _bText);
                    else
                        DrawStack(el.Icon ?? "", el.Text ?? "", el.SubText ?? "", hasValue ? el.Value : null, el.Anchor ?? "", r, el.FontScale);
                    break;
            }
            return true;
        }

        /// <summary>垂直三段栈：图标（上部，可选）→ 主文本 → 副文本 → 进度条（底部，Value 0..1）。</summary>
        private void DrawStack(string icon, string text, string sub, double? value, string anchor, RenderRect rect, double fontScale)
        {
            bool hasIcon = !string.IsNullOrEmpty(icon);
            bool hasText = !string.IsNullOrEmpty(text);
            bool hasSub = !string.IsNullOrEmpty(sub);
            bool hasBar = value is >= 0;
            if (!hasIcon && !hasText && !hasSub && !hasBar) return;

            float fs = 12f * _s * (float)Math.Clamp(fontScale <= 0 ? 1.0 : fontScale, 0.5, 3.0);
            var align = anchor.Contains("Left", StringComparison.OrdinalIgnoreCase) ? TextAlignment.Leading : TextAlignment.Center;
            float barH = hasBar ? Math.Max(3f, 4f * _s) : 0f;
            float contentH = Math.Max(1f, rect.Height - (hasBar ? barH + 4f * _s : 0f));

            float y = rect.Y;
            if (hasIcon)
            {
                float iconAreaH = hasText || hasSub ? contentH * 0.5f : contentH;
                float iconSize = Math.Max(8f * _s, Math.Min(iconAreaH * 0.9f, 24f * _s));
                Glyph(icon, new RenderRect(rect.X, y, rect.Width, Math.Max(1f, iconAreaH)), iconSize, _bText);
            }
            float textTop = hasIcon ? y + contentH * 0.48f : y;
            float textH = Math.Max(1f, contentH - (textTop - y));
            float subSize = 10.5f * _s;
            if (hasText && hasSub)
            {
                Text(text, Fmt(_textFamily, FontWeight.Normal, fs, align, ParagraphAlignment.Center, wrap: true),
                    new RenderRect(rect.X, textTop, rect.Width, textH * 0.56f), _bText);
                Text(sub, Fmt(_textFamily, FontWeight.Normal, subSize, align, ParagraphAlignment.Center, wrap: true),
                    new RenderRect(rect.X, textTop + textH * 0.56f, rect.Width, textH * 0.44f), _bSub);
            }
            else if (hasText)
            {
                Text(text, Fmt(_textFamily, FontWeight.Normal, fs, align, ParagraphAlignment.Center, wrap: true),
                    new RenderRect(rect.X, textTop, rect.Width, textH), _bText);
            }
            else if (hasSub)
            {
                Text(sub, Fmt(_textFamily, FontWeight.Normal, subSize, align, ParagraphAlignment.Center, wrap: true),
                    new RenderRect(rect.X, textTop, rect.Width, textH), _bSub);
            }

            if (hasBar)
            {
                float bw = Math.Max(0f, rect.Width - 8f * _s);
                float bx = rect.X + (rect.Width - bw) / 2f;
                float by = rect.Y + rect.Height - barH;
                FillRound(new RenderRect(bx, by, bw, barH), barH / 2f, _bTrack);
                float frac = (float)Math.Clamp(value ?? 0d, 0d, 1d);
                if (frac > 0f)
                    FillRound(new RenderRect(bx, by, Math.Max(barH, bw * frac), barH), barH / 2f, _bAccent);
            }
        }

        private void DrawInput(RenderElement el, RenderRect r, string control)
        {
            float radius = 4f * _s;
            FillRound(r, radius, _bInput);
            StrokeRound(r, radius, _bBorder, Math.Max(1f, 1f * _s));
            float padX = 4f * _s;
            float rightW = control == "dropdown" ? 14f * _s : 0f;
            var tr = new RenderRect(r.X + padX, r.Y, Math.Max(0f, r.Width - padX * 2f - rightW), r.Height);
            Text(el.Text ?? "", Fmt(_textFamily, FontWeight.Normal, 11f * _s, TextAlignment.Leading), tr, _bText);
            if (control == "dropdown" && rightW > 0f)
                GlyphRaw("\uE70D", new RenderRect(r.X + r.Width - rightW, r.Y, rightW, r.Height), 10f * _s, _bSub);
        }

        private void DrawRadio(RenderElement el, RenderRect r)
        {
            bool on = el.Value >= 0.5;
            FillRound(r, 4f * _s, _bBtn);
            float padX = 6f * _s;
            Text((on ? "\u25CF " : "\u25CB ") + (el.Text ?? ""),
                Fmt(_textFamily, FontWeight.Normal, 11.5f * _s, TextAlignment.Leading),
                new RenderRect(r.X + padX, r.Y, Math.Max(0f, r.Width - padX), r.Height), on ? _bText : _bSub);
        }

        private void DrawToggle(RenderRect r, bool on)
        {
            float h = Math.Min(r.Height, 20f * _s);
            float w = Math.Min(r.Width, h * 1.8f);
            if (w < h * 1.4f) { w = Math.Max(1f, r.Width); h = Math.Max(1f, w / 1.8f); }
            float x = r.X + (r.Width - w) / 2f;
            float y = r.Y + (r.Height - h) / 2f;
            FillRound(new RenderRect(x, y, w, h), h / 2f, on ? _bAccent : _bSwitchOff);
            float pad = Math.Max(1.5f, 2f * _s);
            float knob = Math.Max(1f, h - pad * 2f);
            float kx = on ? x + w - pad - knob : x + pad;
            FillRound(new RenderRect(kx, y + (h - knob) / 2f, knob, knob), knob / 2f, _bWhite);
        }
    }
}
