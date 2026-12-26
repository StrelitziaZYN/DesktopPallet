using System.Diagnostics;
using System.Numerics;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Interop;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;
using AlphaMode = Vortice.DCommon.AlphaMode;
using DxgiAlphaMode = Vortice.DXGI.AlphaMode;
using D3DFeatureLevel = Vortice.Direct3D.FeatureLevel;
using D3DDriverType = Vortice.Direct3D.DriverType;
using BmpInterp = Vortice.Direct2D1.BitmapInterpolationMode;

namespace DesktopPallet.Host.Rendering;

/// <summary>
/// 原生渲染管线：D3D11 (BGRA) → DirectComposition 视觉树 → D2D DeviceContext 指向 Composition SwapChain。
/// 透明背景 + 逐像素 alpha 由预乘 alpha 的合成交换链提供；全部坐标为物理像素（D2D DPI 固定 96）。
/// 托盘窗口 = 显示区（整数倍桌面网格）+ 四边各 2/5 格外延工具区；
/// 外延区按 8 区模型：宿主放 1 返回 / 3 关闭 / 4 滚动条 / 6 标题 / 7 设置，2/5/8 开放给插件。
/// </summary>
internal sealed class WidgetRenderer : IDisposable
{
    private readonly IntPtr _hwnd;
    // 与对话框共用的单一绘制引擎：进程级设备池 + D2D DeviceContext + DComp 合成交换链。
    private readonly GlassSurface _surface;
    private readonly RenderDevicePool _pool;
    private readonly ID2D1DeviceContext _dc;

    private IDWriteTextFormat? _labelFormat;
    private IDWriteTextFormat? _glyphFormat;
    private IDWriteTextFormat? _hintFormat;
    private IDWriteTextFormat? _subFormat;
    private IDWriteTextFormat? _marqueeFormat;
    private IDWriteTextFormat? _marqueeSubFormat;
    private IDWriteTextFormat? _titleFormat;
    private IDWriteTextFormat? _titleGlyphFormat;
    private IDWriteTextFormat? _btnGlyphFormat;
    private IDWriteTextFormat? _btnGlyphSmallFormat;
    private IDWriteTextFormat? _popLabelFormat;
    private IDWriteTextFormat? _gpuLabelFormat;
    private IDWriteTextFormat? _tooltipFormat;
    private float _formatScale = -1f;
    private float _formatIconSize = -1f;
    private string _titleMeasureText = "";
    private float _titleMeasureScale = -1f;
    private float _titleMeasureWidth;
    private readonly Dictionary<string, float> _labelHeightCache = new(StringComparer.Ordinal);

    /// <summary>
    /// 最近一帧实际使用的工具区布局（含标题文字实测宽度，决定标题阴影框宽度）。
    /// 输入命中检测必须读取这里，才能与绘制出的阴影框逐像素一致。
    /// </summary>
    private ChromeLayout _chrome;
    public ChromeLayout Chrome => _chrome;

    private readonly Dictionary<string, ID2D1Bitmap1> _bitmaps = new(StringComparer.OrdinalIgnoreCase);
    private ID2D1Bitmap1? _canvasBitmap;
    private int _canvasBmpW, _canvasBmpH;

    // 统一悬浮高光动画：功能区块与可交互按钮共用同一套「大范围收敛到目标」聚焦过渡。
    /// <summary>本帧内容层条目表（命中/悬停状态与悬浮动画的唯一来源）。</summary>
    private readonly DisplayList _display = new();
    public bool HoverAnimating => _display.HoverAnimating;
    public DisplayList Display => _display;

    // 图标字体优先 Segoe Fluent Icons（Win11），缺失时回退 Segoe MDL2 Assets（Win10）；
    // 文本字体优先 Segoe UI Variable（Fluent 2 字阶），缺失时回退 Segoe UI。
    private readonly string _iconFont;
    private readonly string _textFont;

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

    public int Width { get; private set; }
    public int Height { get; private set; }
    public string InitInfo { get; private set; } = "";
    public int RenderCount { get; private set; }
    public double RenderMsTotal { get; private set; }

    public WidgetRenderer(IntPtr hwnd, int width, int height)
    {
        _hwnd = hwnd;
        Width = width;
        Height = height;

        // 与对话框共用同一绘制引擎（GlassSurface + RenderDevicePool）。
        _surface = new GlassSurface(_hwnd, width, height);
        _pool = _surface.Pool;
        _dc = _surface.Dc;
        _iconFont = ResolveFont(_pool.DWriteFactory, Fluent2.FontFamilyIcons, Fluent2.FontFamilyIconsFallback);
        _textFont = ResolveFont(_pool.DWriteFactory, Fluent2.FontFamilyText, Fluent2.FontFamilyFallback);
        InitInfo = $"{_surface.InitInfo}; chrome=2/5-grid";
    }

    /// <summary>保证合成画布不小于指定尺寸；返回是否重建了交换链目标（重建后调用方需立即补一帧，避免空白帧闪烁）。</summary>
    public bool EnsureCanvas(int minWidth, int minHeight)
    {
        bool rebuilt = _surface.EnsureCanvas(minWidth, minHeight);
        Width = _surface.Width;
        Height = _surface.Height;
        return rebuilt;
    }

    public bool SetIcon(string path, IconBitmap? icon)
    {
        if (icon == null) return false;
        try
        {
            if (_bitmaps.TryGetValue(path, out var old))
            {
                old.Dispose();
                _bitmaps.Remove(path);
            }
            var props = new BitmapProperties1(
                new PixelFormat(Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied),
                96f, 96f,
                BitmapOptions.None);
            ID2D1Bitmap1 bmp;
            unsafe
            {
                fixed (byte* p = icon.Pixels)
                {
                    bmp = _dc.CreateBitmap(new SizeI(icon.Width, icon.Height), (IntPtr)p, (uint)(icon.Width * 4), props);
                }
            }
            _bitmaps[path] = bmp;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void ClearIcons()
    {
        foreach (var bmp in _bitmaps.Values)
        {
            bmp.Dispose();
        }
        _bitmaps.Clear();
    }

    /// <summary>是否已有该路径的图标/封面位图（外部帧签名用：位图就绪会改变画面）。</summary>
    public bool HasBitmap(string path) => !string.IsNullOrEmpty(path) && _bitmaps.ContainsKey(path);

    private void EnsureTextFormats(float scale, float iconSizePx)
    {
        if (Math.Abs(_formatScale - scale) < 0.001f
            && Math.Abs(_formatIconSize - iconSizePx) < 0.5f
            && _labelFormat != null)
        {
            return;
        }
        DisposeTextFormats();
        string textFont = _textFont;
        string iconFont = _iconFont;

        _labelFormat = _pool.DWriteFactory.CreateTextFormat(textFont, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, Fluent2.FontSizeBody * scale);
        _labelFormat.WordWrapping = WordWrapping.Wrap;
        _labelFormat.TextAlignment = TextAlignment.Center;
        _labelFormat.ParagraphAlignment = ParagraphAlignment.Near;
        _labelFormat.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character, Delimiter = 0x2026, DelimiterCount = 1 }, null);

        _glyphFormat = _pool.DWriteFactory.CreateTextFormat(iconFont, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, Math.Max(8f, iconSizePx * 0.72f));
        _glyphFormat.WordWrapping = WordWrapping.NoWrap;
        _glyphFormat.TextAlignment = TextAlignment.Center;
        _glyphFormat.ParagraphAlignment = ParagraphAlignment.Center;

        _hintFormat = _pool.DWriteFactory.CreateTextFormat(textFont, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 11.5f * scale);
        _hintFormat.TextAlignment = TextAlignment.Center;
        _hintFormat.ParagraphAlignment = ParagraphAlignment.Center;

        // 外部组件条目副文本（WidgetFrameItem.SubText）：单行居中，超长省略
        _subFormat = _pool.DWriteFactory.CreateTextFormat(textFont, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, Fluent2.FontSizeCaption * scale);
        _subFormat.WordWrapping = WordWrapping.NoWrap;
        _subFormat.TextAlignment = TextAlignment.Center;
        _subFormat.ParagraphAlignment = ParagraphAlignment.Near;
        _subFormat.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character, Delimiter = 0x2026, DelimiterCount = 1 }, null);

        // 跑马灯格式：单行、不换行、左对齐、无省略号裁剪（超宽时整段绘制并循环平移）。
        _marqueeFormat = _pool.DWriteFactory.CreateTextFormat(textFont, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, Fluent2.FontSizeBody * scale);
        _marqueeFormat.WordWrapping = WordWrapping.NoWrap;
        _marqueeFormat.TextAlignment = TextAlignment.Leading;
        _marqueeFormat.ParagraphAlignment = ParagraphAlignment.Near;

        _marqueeSubFormat = _pool.DWriteFactory.CreateTextFormat(textFont, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, Fluent2.FontSizeCaption * scale);
        _marqueeSubFormat.WordWrapping = WordWrapping.NoWrap;
        _marqueeSubFormat.TextAlignment = TextAlignment.Leading;
        _marqueeSubFormat.ParagraphAlignment = ParagraphAlignment.Near;

        _titleFormat = _pool.DWriteFactory.CreateTextFormat(textFont, FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, Fluent2.FontSizeBodyStrong * scale);
        _titleFormat.WordWrapping = WordWrapping.NoWrap;
        _titleFormat.TextAlignment = TextAlignment.Leading;
        _titleFormat.ParagraphAlignment = ParagraphAlignment.Center;
        _titleFormat.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character, Delimiter = 0x2026, DelimiterCount = 1 }, null);

        // 外延区图标字形（标题 / 设置 / 关闭）统一字号，保证视觉高度一致
        _titleGlyphFormat = _pool.DWriteFactory.CreateTextFormat(iconFont, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, Fluent2.FontSizeTitle * scale);
        _titleGlyphFormat.WordWrapping = WordWrapping.NoWrap;
        _titleGlyphFormat.TextAlignment = TextAlignment.Center;
        _titleGlyphFormat.ParagraphAlignment = ParagraphAlignment.Center;

        _btnGlyphFormat = _pool.DWriteFactory.CreateTextFormat(iconFont, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, Fluent2.FontSizeTitle * scale);
        _btnGlyphFormat.WordWrapping = WordWrapping.NoWrap;
        _btnGlyphFormat.TextAlignment = TextAlignment.Center;
        _btnGlyphFormat.ParagraphAlignment = ParagraphAlignment.Center;

        _btnGlyphSmallFormat = _pool.DWriteFactory.CreateTextFormat(iconFont, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 9.5f * scale);
        _btnGlyphSmallFormat.WordWrapping = WordWrapping.NoWrap;
        _btnGlyphSmallFormat.TextAlignment = TextAlignment.Center;
        _btnGlyphSmallFormat.ParagraphAlignment = ParagraphAlignment.Center;

        _popLabelFormat = _pool.DWriteFactory.CreateTextFormat(textFont, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 11.5f * scale);
        _popLabelFormat.WordWrapping = WordWrapping.NoWrap;
        _popLabelFormat.TextAlignment = TextAlignment.Leading;
        _popLabelFormat.ParagraphAlignment = ParagraphAlignment.Center;

        // GPU 图标内嵌 "GPU" 字样：字号跟随图标尺寸，粗体居中
        _gpuLabelFormat = _pool.DWriteFactory.CreateTextFormat(textFont, FontWeight.Bold, FontStyle.Normal, FontStretch.Normal, Math.Max(5.5f, iconSizePx * 0.18f));
        _gpuLabelFormat.WordWrapping = WordWrapping.NoWrap;
        _gpuLabelFormat.TextAlignment = TextAlignment.Center;
        _gpuLabelFormat.ParagraphAlignment = ParagraphAlignment.Center;

        // 悬浮提示（tooltip）：左对齐、自动换行
        _tooltipFormat = _pool.DWriteFactory.CreateTextFormat(textFont, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 11f * scale);
        _tooltipFormat.WordWrapping = WordWrapping.Wrap;
        _tooltipFormat.TextAlignment = TextAlignment.Leading;
        _tooltipFormat.ParagraphAlignment = ParagraphAlignment.Near;

        _formatScale = scale;
        _formatIconSize = iconSizePx;
    }

    private void DisposeTextFormats()
    {
        _labelFormat?.Dispose(); _labelFormat = null;
        _labelHeightCache.Clear();
        _glyphFormat?.Dispose(); _glyphFormat = null;
        _hintFormat?.Dispose(); _hintFormat = null;
        _subFormat?.Dispose(); _subFormat = null;
        _marqueeFormat?.Dispose(); _marqueeFormat = null;
        _marqueeSubFormat?.Dispose(); _marqueeSubFormat = null;
        _titleFormat?.Dispose(); _titleFormat = null;
        _titleGlyphFormat?.Dispose(); _titleGlyphFormat = null;
        _btnGlyphFormat?.Dispose(); _btnGlyphFormat = null;
        _btnGlyphSmallFormat?.Dispose(); _btnGlyphSmallFormat = null;
        _popLabelFormat?.Dispose(); _popLabelFormat = null;
        _gpuLabelFormat?.Dispose(); _gpuLabelFormat = null;
        _tooltipFormat?.Dispose(); _tooltipFormat = null;
    }

    /// <summary>
    /// 条目文本绘制：Marquee 条目且文本宽度超出可用宽度时，按 s.MarqueePhase 横向循环滚动（跑马灯），
    /// 否则按静态单行绘制（对齐方式沿用格式）。裁剪由调用方负责。
    /// </summary>
    private unsafe void DrawItemText(ID2D1DeviceContext dc, WidgetSceneItem item, string text,
        IDWriteTextFormat format, float x, float y, float w, float h, ID2D1Brush brush, WidgetScene s, float scale)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (!item.Marquee)
        {
            dc.DrawText(text, format, new Rect(x, y, w, h), brush);
            return;
        }
        var fmt = (format == _subFormat ? _marqueeSubFormat : _marqueeFormat) ?? format;
        float textW = MeasureTextWidth(text, fmt);
        if (textW <= w - 2f * scale)
        {
            dc.DrawText(text, format, new Rect(x, y, w, h), brush);
            return;
        }
        // 循环周期 = 文本宽度 + 间隔；用文本布局 + 水平偏移绘制两段实现无缝滚动。
        float gap = 24f * scale;
        float total = textW + gap;
        float offset = (s.MarqueePhase % 1f) * total;
        using var layout = _pool.DWriteFactory.CreateTextLayout(text, fmt, 8192f, h);
        // 第一段（从 x-offset 起）、第二段（x-offset+total 补齐右端）
        dc.DrawTextLayout(new Vector2(x - offset, y), layout, brush);
        dc.DrawTextLayout(new Vector2(x - offset + total, y), layout, brush);
    }

    /// <summary>测量任意文本在指定格式下的物理宽度（用于文本卡片单行/两行自适应）。</summary>
    private float MeasureTextWidth(string text, IDWriteTextFormat? format)
    {
        if (string.IsNullOrEmpty(text) || format == null) return 0f;
        try
        {
            using var layout = _pool.DWriteFactory.CreateTextLayout(text, format, 4096f, 100f);
            return layout.Metrics.WidthIncludingTrailingWhitespace;
        }
        catch
        {
            return text.Length * 12f;
        }
    }

    /// <summary>测量标题文字物理宽度（用于底部居中标题自适应宽度与省略号截断）。</summary>
    public float MeasureTitleWidth(string title, float scale)
    {
        if (string.IsNullOrEmpty(title) || _titleFormat == null) return 0f;
        if (_titleMeasureScale == scale && string.Equals(_titleMeasureText, title, StringComparison.Ordinal))
        {
            return _titleMeasureWidth;
        }
        float width;
        try
        {
            using var layout = _pool.DWriteFactory.CreateTextLayout(title, _titleFormat, 4096f, 100f);
            width = layout.Metrics.WidthIncludingTrailingWhitespace;
        }
        catch
        {
            width = title.Length * 13f * scale;
        }
        _titleMeasureText = title;
        _titleMeasureScale = scale;
        _titleMeasureWidth = width;
        return width;
    }

    /// <summary>测量条目标签（按当前列宽换行）的实际排版高度，用于悬停/选中框贴齐标签底部。</summary>
    private float MeasureLabelHeight(string text, float width)
    {
        if (_labelFormat == null || string.IsNullOrEmpty(text)) return 0f;
        string key = width.ToString("0.##") + "|" + text;
        if (_labelHeightCache.TryGetValue(key, out var cached)) return cached;
        float height;
        try
        {
            using var layout = _pool.DWriteFactory.CreateTextLayout(text, _labelFormat, Math.Max(1f, width), 4096f);
            height = layout.Metrics.Height;
        }
        catch
        {
            height = 0f;
        }
        if (_labelHeightCache.Count > 512) _labelHeightCache.Clear();
        _labelHeightCache[key] = height;
        return height;
    }

    /// <summary>外部组件图标别名 → Segoe MDL2 Assets 字形（支持插件自声明 glyph:XXXX）。</summary>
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
            "prev" or "previous" or "prevtrack" => "\uE892",
            "next" or "nexttrack" => "\uE893",
            "play" => "\uE768",
            "pause" => "\uE769",
            "playpause" => "\uE768",
            "media" or "music" => "\uE8D6",
            _ => "\uE8B7",
        };
    }

    /// <summary>
    /// GPU 专用图标：直接沿用 CPU 芯片字形（\uE950，芯片轮廓 + 四边引脚，内部留白），
    /// 在芯片正中央叠加粗体 "GPU" 字样。不使用显示器或自绘显卡轮廓。
    /// </summary>
    private void DrawGpuIcon(ID2D1DeviceContext dc, System.Drawing.RectangleF box, ID2D1Brush brush)
    {
        if (box.Width <= 0f || box.Height <= 0f || _glyphFormat == null) return;
        var glyphRect = new Rect(box.X, box.Y, box.Width, box.Height);
        dc.DrawText("\uE950", _glyphFormat, glyphRect, brush);
        if (_gpuLabelFormat != null)
        {
            // 芯片内部留白区域较小，字号按图标尺寸比例；居中与芯片中心对齐
            dc.DrawText("GPU", _gpuLabelFormat, glyphRect, brush);
        }
    }

    /// <summary>
    /// 黑胶唱片式封面：圆形裁剪 + 音频封面位图（播放时按场景 SpinAngle 缓慢旋转）+ 同心纹路 + 中心标签孔。
    /// 旋转只作用于圆盘内容，圆形遮罩固定，保证不越出条目图标框；暂停时 Spin 为 false，角度不再推进。
    /// </summary>
    private void DrawVinyl(ID2D1DeviceContext dc, WidgetScene s, WidgetSceneItem item,
        float iconLeft, float contentY, float iconDraw, ID2D1Brush textBrush, float scale)
    {
        float r = iconDraw / 2f;
        if (r < 2f) return;
        var center = new System.Numerics.Vector2(iconLeft + r, contentY + r);
        var ellipse = new Ellipse(center, r, r);
        using var layer = dc.CreateLayer();
        using var mask = _pool.D2DFactory.CreateEllipseGeometry(ellipse);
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
            using var disc = dc.CreateSolidColorBrush(Fluent2.C(0x14, 0x14, 0x18, 255));
            dc.FillEllipse(ellipse, disc);
            float angle = item.Spin ? s.SpinAngle * (MathF.PI / 180f) : 0f;
            if (angle != 0f) dc.Transform = Matrix3x2.CreateRotation(angle, center);
            try
            {
                if (_bitmaps.TryGetValue(item.Path, out var bmp))
                {
                    float bw = bmp.Size.Width, bh = bmp.Size.Height;
                    dc.DrawBitmap(bmp, new Rect(iconLeft, contentY, iconDraw, iconDraw), 1f, BmpInterp.Linear, new Rect(0, 0, bw, bh));
                }
                else
                {
                    // 封面尚未就绪：以唱片字形占位，仍保持旋转语义
                    dc.DrawText(GlyphForIcon("media"), _glyphFormat!,
                        new Rect(iconLeft, contentY, iconDraw, iconDraw), textBrush);
                }
                using var groove = dc.CreateSolidColorBrush(Fluent2.C(255, 255, 255, 30));
                float step = Math.Max(2f, r * 0.085f);
                for (float rr = r * 0.44f; rr < r * 0.95f; rr += step)
                    dc.DrawEllipse(new Ellipse(center, rr, rr), groove, 0.8f * scale);
                using var label = dc.CreateSolidColorBrush(Fluent2.C(0x2A, 0x2A, 0x30, 235));
                dc.FillEllipse(new Ellipse(center, r * 0.30f, r * 0.30f), label);
                using var hole = dc.CreateSolidColorBrush(Fluent2.C(0xF2, 0xF2, 0xF2, 210));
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

    /// <summary>托盘帧绘制上下文：目前仅承载滚动条与外延按钮反馈命令，字形仍走窗口自身格式表。</summary>
    private static DisplayPaintContext PaintContext(WidgetScene s) => new()
    {
        Scale = Math.Max(0.5f, s.Scale),
        Light = s.IsLight,
        AccentR = s.AccentR,
        AccentG = s.AccentG,
        AccentB = s.AccentB,
        PointerX = s.PointerX,
        PointerY = s.PointerY,
    };

    public void Draw(WidgetScene s)
    {
        var frameWatch = Stopwatch.StartNew();
        EnsureTextFormats(s.Scale, s.IconSize);
        var dc = _dc;
        float scale = Math.Max(0.5f, s.Scale);
        RenderFrame.Begin(_surface, _display);

        float w = s.Width, h = s.Height;
        // 元素化：画布 = 全屏固定窗口；元素（整托盘）在画布内的原点 = FrameLeft/FrameTop。
        // 面板、外延 chrome、内容网格、tooltip 全部相对该原点绘制（坐标系整体平移，尺寸口径不变）。
        float ox = s.ElementLeft;
        float oy = s.ElementTop;
        float radius = Fluent2.CornerPanel * scale;
        var panelRect = new System.Drawing.RectangleF(ox + 0.5f * scale, oy + 0.5f * scale,
            Math.Max(1f, w - 1f * scale), Math.Max(1f, h - 1f * scale));

        // 自绘 Liquid Glass 面板：纯色 90% 基底 + 同一路径的灰色 1px 细边框（静态、不随光标）。
        // 面板内不叠任何白光层；白光只作用于悬浮单元格与有交互的按钮。
        RenderFrame.DrawPanel(dc, _surface, panelRect, scale, s.IsLight,
            s.AccentR, s.AccentG, s.AccentB);

        Color4 textColor = Fluent2.TextPrimary(s.IsLight);
        using var textBrush = dc.CreateSolidColorBrush(textColor);

        float cellW = s.CellW;
        float cellH = s.CellH;
        int total = s.Items.Count;
        float iconSize = s.IconSize;
        float labelFontPx = 12f * scale;
        float lineH = labelFontPx * 1.34f;

        float extX = s.ExtX;
        float extY = s.ExtY;
        // 帧基准（一等坐标基准）：显示区原点与铺格原点分离。
        // dLeft/dTop = 显示区四边（连续，裁剪/位图/tooltip 用）；pLeft/pTop = 网格铺格原点（按锚定侧贴齐，元素用）。
        float dLeft = s.DisplayLeft;
        float dTop = s.DisplayTop;
        float pLeft = s.GridPackLeft;
        float pTop = s.GridPackTop;
        float gridW = s.GridWidth;
        float gridH = s.GridHeight;
        float titleTextW = MeasureTitleWidth(s.Title, scale);

        // ---- 显示区（文件夹内容，裁剪在整数倍网格矩形内）----
        if (gridW > 1f && gridH > 1f && s.CanvasMode)
        {
            // 内容区自绘：只裁剪到精确显示区矩形，贴 widget 写入共享内存的预乘 BGRA 位图
            dc.PushAxisAlignedClip(new Vortice.RawRectF(dLeft, dTop, dLeft + gridW, dTop + gridH), AntialiasMode.Aliased);
            bool drawn = false;
            if (s.CanvasPixels != null && s.CanvasPixelWidth > 0 && s.CanvasPixelHeight > 0
                && s.CanvasPixels.Length >= s.CanvasPixelWidth * s.CanvasPixelHeight * 4)
            {
                try
                {
                    if (_canvasBitmap == null || _canvasBmpW != s.CanvasPixelWidth || _canvasBmpH != s.CanvasPixelHeight)
                    {
                        _canvasBitmap?.Dispose();
                        _canvasBitmap = null;
                        var canvasProps = new BitmapProperties1(
                            new PixelFormat(Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied),
                            96f, 96f,
                            BitmapOptions.None);
                        unsafe
                        {
                            fixed (byte* p = s.CanvasPixels)
                            {
                                _canvasBitmap = _dc.CreateBitmap(new SizeI(s.CanvasPixelWidth, s.CanvasPixelHeight),
                                    (IntPtr)p, (uint)(s.CanvasPixelWidth * 4), canvasProps);
                            }
                        }
                        _canvasBmpW = s.CanvasPixelWidth;
                        _canvasBmpH = s.CanvasPixelHeight;
                    }
                    dc.DrawBitmap(_canvasBitmap, new Rect(dLeft, dTop, gridW, gridH), 1f, BmpInterp.Linear,
                        new Rect(0, 0, _canvasBmpW, _canvasBmpH));
                    drawn = true;
                }
                catch
                {
                    drawn = false;
                }
            }
            if (!drawn && _hintFormat != null)
            {
                using var loadingBrush = dc.CreateSolidColorBrush(s.IsLight ? Fluent2.C(0x5B, 0x5B, 0x5B, 200) : Fluent2.C(0xB0, 0xB0, 0xB0, 200));
                dc.DrawText(string.IsNullOrEmpty(s.Status) ? "正在加载组件…" : s.Status, _hintFormat,
                    new Rect(dLeft + 8f * scale, dTop, Math.Max(1f, gridW - 16f * scale), gridH), loadingBrush);
            }
            dc.PopAxisAlignedClip();
        }
        else if (gridW > 1f && gridH > 1f)
        {
            // 功能区标准单元格网格：托盘只显示整数行列的标准单元格（严格对齐桌面网格，随桌面网格度量实时重算），
            // 每个元素只在其所占单元格矩形内定位与裁剪（九宫格锚点 + 尺寸适配 + 逐格裁剪），图标与文本不再探出或裁切。
            // 显示区裁剪覆盖连续显示区（不裁切画布）：格数固定、格子尺寸 = 桌面标准格，
            // 新长出的空白区落在被拖的左/上侧，已有元素由铺格原点锚定。
            float clipW = gridW, clipH = gridH;
            dc.PushAxisAlignedClip(new Vortice.RawRectF(dLeft, dTop, dLeft + clipW, dTop + clipH), AntialiasMode.Aliased);

            if (total > 0)
            {
                var grid = s.EnsureGrid();
                using var loadingBrush = dc.CreateSolidColorBrush(s.IsLight ? Fluent2.C(0, 0, 0, 16) : Fluent2.C(255, 255, 255, 20));
                using var subBrush = dc.CreateSolidColorBrush(Fluent2.TextSecondary(s.IsLight));

                float subH = 10.5f * scale * 1.35f;
                float barH = 4f * scale;
                float padX = 2f * scale;
                float padY = 1.5f * scale;

                // 悬浮 / 拖动落点：先向共享动画状态机取一次 lens 状态（跨格逐格）。
                // 白光层（内容之下）与 clear glass lens 描边（内容之上）共用同一组状态，
                // 保证两者矩形、圆角与渐入渐出完全同步，且不重复驱动动画。
                bool dragging = s.DragFromIndex >= 0;
                int outline = dragging ? s.DragToIndex : s.HoverIndex;
                float cellRadius = 8f * scale;
                var lenses = new List<(System.Drawing.RectangleF Rect, float Strength)>();
                if (outline >= 0 && outline < total && outline < grid.Placements.Count
                    && (!dragging || outline != s.DragFromIndex))
                {
                    // 格级透镜：直接遍历 Cells 层（物理/动画单位）。跨格元素仍逐格取状态，透镜动画不丢。
                    foreach (var cellInfo in grid.Cells)
                    {
                        if (cellInfo.Index != outline) continue;
                        int dr = cellInfo.Row - cellInfo.OriginRow;
                        int dcl = cellInfo.Col - cellInfo.OriginCol;
                        var (gx, gy, gw, gh) = WidgetGridLayout.RectOf(
                            new WidgetGridPlacement(0, cellInfo.Col, cellInfo.Row, 1, 1),
                            cellW, cellH, pLeft, pTop, s.ScrollOffset);
                        var cell = new System.Drawing.RectangleF(gx, gy, gw, gh);
                        var lens = _display.HoverState($"cell:{outline}:{dr}:{dcl}", cell, scale, dragging, lens: true);
                        lenses.Add((lens.Rect, lens.Alpha * (dragging ? 1.25f : 1f)));
                    }
                }

                // 悬浮框内白色高光：均匀半透明白层，铺满悬浮单元格圆角矩形，
                // z-order 位于图标/文字之下，只随悬浮出现/消失渐入渐出，不影响内容展示与 rimlight。
                foreach (var (rect, strength) in lenses)
                    GlassLight.DrawSheen(dc, rect, cellRadius, s.IsLight, strength);

                // 规范 v2.1：元素层绘制的唯一实现。1 格 1 元素时传入的矩形 == 合并矩形，视觉零回归。
                void DrawElement(WidgetSceneItem item, float itemX, float itemY, float itemW, float itemH)
                {
                    bool hasSub = item.SubText.Length > 0;
                    bool hasValue = item.Value >= 0;
                    // 黑胶封面条目（Vinyl）：纯封面（无标题/副文本/进度）时按单元格内最大正方形居中绘制，
                    // 不预留文字高度；若有进度条（信息区不可同排时的降级布局），封面占上部、进度条在下。
                    bool vinylOnly = item.Vinyl && !hasSub && !hasValue && string.IsNullOrEmpty(item.Name);
                    if (vinylOnly)
                    {
                        float side = Math.Min(itemW, itemH) * 0.9f;
                        float vx = itemX + (itemW - side) / 2f;
                        float vy = itemY + (itemH - side) / 2f;
                        dc.PushAxisAlignedClip(new Vortice.RawRectF(itemX, itemY, itemX + itemW, itemY + itemH), AntialiasMode.Aliased);
                        if (item.Vinyl && side > 0.5f)
                            DrawVinyl(dc, s, item, vx, vy, side, textBrush, scale);
                        dc.PopAxisAlignedClip();
                        return;
                    }
                    float innerW = Math.Max(1f, itemW);
                    float innerH = Math.Max(1f, itemH - padY * 2f);
                    // 项目内容 = 图标 + 名称 + 可选副文本/进度条：按所占单元格实际大小适配（必要时缩小图标），
                    // 内容框再按插件声明的 cellAnchor 九宫格锚点放入单元格，保证不越出单元格。
                    float measuredTextH = MeasureLabelHeight(item.Name, Math.Max(1f, innerW - padX * 2f));
                    // 黑胶封面以所占单元格矩形为准（随桌面格尺寸/跨格数变化），普通条目仍用桌面图标尺寸。
                    float preferredIcon = item.Vinyl ? Math.Min(itemW, itemH) * 0.9f : iconSize;
                    bool hasIcon = !item.Iconless;
                    var fit = WidgetGridLayout.FitCellContent(
                        innerW, innerH, preferredIcon, scale, measuredTextH, hasSub, hasValue, padX, hasIcon);
                    // 内容框宽度：多行/含副文本/进度条时占满可用宽度；单行短文本收紧到内容实际宽度，
                    // 使 cellAnchor 的水平方向（left/center/right）真正影响内容块在单元格内的位置。
                    float boxW = Math.Max(1f, fit.BoxWidth);
                    if (!hasSub && !hasValue && measuredTextH <= lineH * 1.25f && _labelFormat != null)
                    {
                        float naturalTextW = MeasureTextWidth(item.Name, _labelFormat);
                        float iconReserve = hasIcon ? Math.Min(iconSize, boxW) : 0f;
                        float desiredW = Math.Max(iconReserve, naturalTextW + 4f * scale);
                        boxW = Math.Clamp(desiredW, Math.Min(boxW, iconReserve), boxW);
                    }
                    var (contentX, contentY) = WidgetGridLayout.PlaceContent(
                        itemX, itemY, itemW, itemH, boxW, fit.ContentHeight, item.CellAnchor, padX, padY);
                    float iconDraw = hasIcon ? fit.IconSize : 0f;
                    // 无图标元素：直接从内容框顶部起排文字/进度条（媒体控制信息区上移）。
                    float labelTop = contentY + iconDraw + (hasIcon ? fit.GapY : 0f);
                    float labelH = fit.LabelHeight;

                    // 整项绘制裁到所占单元格内，避免任何溢出；悬浮高光已在循环前按整格绘制在内容下方
                    dc.PushAxisAlignedClip(new Vortice.RawRectF(itemX, itemY, itemX + itemW, itemY + itemH), AntialiasMode.Aliased);

                    float iconLeft = contentX + (boxW - iconDraw) / 2f;
                    if (item.Vinyl && iconDraw > 0.5f)
                    {
                        DrawVinyl(dc, s, item, iconLeft, contentY, iconDraw, textBrush, scale);
                    }
                    else if (iconDraw > 0.5f)
                    {
                        if (_bitmaps.TryGetValue(item.Path, out var bmp))
                        {
                            float bw = bmp.Size.Width, bh = bmp.Size.Height;
                            dc.DrawBitmap(bmp, new Rect(iconLeft, contentY, iconDraw, iconDraw), 1f, BmpInterp.Linear, new Rect(0, 0, bw, bh));
                        }
                        else if (!string.IsNullOrEmpty(item.IconKey))
                        {
                            if (string.Equals(item.IconKey, "gpu", StringComparison.OrdinalIgnoreCase))
                            {
                                // GPU 专用图标：CPU 芯片字形 + 居中 GPU 字样
                                DrawGpuIcon(dc, new System.Drawing.RectangleF(iconLeft, contentY, iconDraw, iconDraw), textBrush);
                            }
                            else
                            {
                                // 外部组件图标别名：用系统字形绘制，不依赖 Shell 图标或文件系统
                                dc.DrawText(GlyphForIcon(item.IconKey), _glyphFormat!, new Rect(iconLeft, contentY, iconDraw, iconDraw), textBrush);
                            }
                        }
                        else
                        {
                            float ph = iconDraw * 0.72f;
                            var phRect = new System.Drawing.RectangleF(iconLeft + (iconDraw - ph) / 2f, contentY + (iconDraw - ph) / 2f, ph, ph);
                            dc.FillRoundedRectangle(new RoundedRectangle(phRect, 7f * scale, 7f * scale), loadingBrush);
                        }
                    }

                    if (labelH > 1f)
                    {
                        // 外部组件：支持副文本（第二行）与 0..1 数值进度条；无 Value 时只显示文字
                        float extraH = (hasSub ? subH : 0f) + (hasValue ? barH + 4f * scale : 0f);
                        float nameH = extraH > 0f ? Math.Min(labelH, lineH * 1.32f) : labelH;
                        // 文本布局框均裁剪在自身行框内，长文件名不会压到副文本/进度条
                        dc.PushAxisAlignedClip(new Vortice.RawRectF(contentX, labelTop, contentX + boxW, labelTop + Math.Max(1f, nameH)), AntialiasMode.Aliased);
                        DrawItemText(dc, item, item.Name, _labelFormat!, contentX, labelTop, boxW, Math.Max(1f, nameH), textBrush, s, scale);
                        dc.PopAxisAlignedClip();

                        float labelBottom = labelTop + labelH;
                        float extraTop = labelTop + nameH;
                        if (hasSub && _subFormat != null && extraTop + 1f < labelBottom)
                        {
                            float subLineH = Math.Min(subH, Math.Max(1f, labelBottom - extraTop));
                            dc.PushAxisAlignedClip(new Vortice.RawRectF(contentX, extraTop, contentX + boxW, extraTop + subLineH), AntialiasMode.Aliased);
                            DrawItemText(dc, item, item.SubText, _subFormat, contentX, extraTop, boxW, subLineH, subBrush, s, scale);
                            dc.PopAxisAlignedClip();
                            extraTop += subH;
                        }
                        if (hasValue && extraTop + barH <= labelBottom + 1f)
                        {
                            float barW = Math.Max(1f, boxW - 8f * scale);
                            float barX = contentX + (boxW - barW) / 2f;
                            float barY = Math.Min(extraTop + 2f * scale, Math.Max(labelTop, labelBottom - barH));
                            using var barTrack = dc.CreateSolidColorBrush(Fluent2.ControlTrack(s.IsLight));
                            using var barFill = dc.CreateSolidColorBrush(Fluent2.C(s.AccentR, s.AccentG, s.AccentB));
                            var trackRect = new System.Drawing.RectangleF(barX, barY, barW, barH);
                            dc.FillRoundedRectangle(new RoundedRectangle(trackRect, barH / 2f, barH / 2f), barTrack);
                            float t = Math.Clamp((float)item.Value, 0f, 1f);
                            if (t > 0.001f)
                            {
                                var fillRect = new System.Drawing.RectangleF(barX, barY, Math.Max(barH, barW * t), barH);
                                dc.FillRoundedRectangle(new RoundedRectangle(fillRect, barH / 2f, barH / 2f), barFill);
                            }
                        }
                    }
                    dc.PopAxisAlignedClip();
                }

                // 双层模型：外层按 placement 取合并矩形，内层按 elements[] 逐个落位绘制；
                // 未声明 elements 时退化为 1 格 1 元素。
                var single = new[] { WidgetGridElement.Full };
                for (int i = 0; i < grid.Placements.Count && i < total; i++)
                {
                    var placement = grid.Placements[i];
                    var item = s.Items[placement.Index];
                    // 内容条目登记进帧表：矩形与 WidgetWindow.HitTestItem 同源（WidgetGridLayout.RectOf，
                    // 画布坐标）；外部组件纯展示项（无 target 且无命令）标记不可交互，命中口径一致。
                    var (rx, ry, rw, rh) = WidgetGridLayout.RectOf(placement, cellW, cellH,
                        pLeft, pTop, s.ScrollOffset);
                    bool interactive = !s.IsExternal || item.HasTarget || !string.IsNullOrWhiteSpace(item.CommandId);
                    _display.Add(DisplayIds.TrayItemBase + placement.Index, DisplayEntryKind.TrayItem,
                        new System.Drawing.RectangleF(rx, ry, rw, rh),
                        $"tray:item:{placement.Index}",
                        new DisplayEntryState(s.HoverIndex == placement.Index, false, interactive),
                        placement.Index, item.CommandId.Length > 0 ? item.CommandId : null);
                    var elements = item.Elements is { Count: > 0 } es ? es : (IReadOnlyList<WidgetGridElement>)single;
                    foreach (var el in elements)
                    {
                        var ep = WidgetGridLayout.ElementPlacement(
                            placement, el, cellW, cellH, pLeft, pTop, s.ScrollOffset, scale);
                        if (ep.Y + ep.H <= dTop + 0.5f || ep.Y >= dTop + clipH - 0.5f) continue;
                        if (ep.X + ep.W <= dLeft + 0.5f || ep.X >= dLeft + clipW - 0.5f) continue;
                        DrawElement(item, ep.X, ep.Y, ep.W, ep.H);
                    }
                }

                // 悬浮 / 拖动落点：内容之上绘制 clear glass lens 的三层描边 rimlight（保持原样不动），
                // 镜片中间不填充、只靠朝光标倾斜的 rim light 与内侧 bevel 阴影体现玻璃厚度；
                // 与上方白光层共用同一组 lens 矩形，反馈连续完整且与玻璃面板边缘语言一致。
                foreach (var (rect, strength) in lenses)
                {
                    HoverHighlight.DrawGlassLens(dc, rect, cellRadius,
                        s.PointerX, s.PointerY, s.IsLight, s.AccentR, s.AccentG, s.AccentB,
                        scale, strength);
                }
            }
            else if (_hintFormat != null)
            {
                using var emptyBrush = dc.CreateSolidColorBrush(s.IsLight ? Fluent2.C(0x5B, 0x5B, 0x5B, 200) : Fluent2.C(0xB0, 0xB0, 0xB0, 200));
                dc.DrawText(s.EmptyText, _hintFormat, new Rect(dLeft + 8f * scale, dTop, Math.Max(1f, gridW - 16f * scale), gridH), emptyBrush);
            }

            dc.PopAxisAlignedClip();
        }

        // 存下与本帧绘制完全一致的布局（含标题实测宽度），输入命中检测必须以此为准。
        // 元素化：chrome 输出画布坐标（= 元素内坐标 + 元素原点 ox/oy）。
        var chrome = _chrome = RenderFrame.Chrome(w, h, scale, extX, extY, gridH, titleTextW, s.TopButtons.Count,
            s.ChromeCenterX, s.ChromeCenterY, ox, oy);

        // ---- 右侧滚动条（内容溢出时，仅此一条自绘滚动条；绘制与命中同源登记进帧表）----
        if (s.MaxScroll > 0.5f && chrome.ScrollTrack.Height > 1f)
        {
            float trackH = chrome.ScrollTrack.Height;
            float contentH = trackH + s.MaxScroll;
            float thumbH = Math.Max(22f * scale, trackH * (trackH / Math.Max(1f, contentH)));
            float pad = 5f * scale;
            _display.Add(DisplayIds.TrayScrollbar, DisplayEntryKind.Scrollbar,
                new System.Drawing.RectangleF(chrome.ScrollTrack.X - pad, chrome.ScrollTrack.Y,
                    chrome.ScrollTrack.Width + pad * 2f, chrome.ScrollTrack.Height),
                "tray:scrollbar");
            _display.AddPaint(new DisplayPaint(DisplayPaintKind.Scrollbar, chrome.ScrollTrack,
                DisplayLayer.Chrome,
                s.IsLight ? Fluent2.C(0, 0, 0, 26) : Fluent2.C(255, 255, 255, 30),
                s.IsLight ? Fluent2.C(0, 0, 0, 105) : Fluent2.C(255, 255, 255, 155),
                chrome.ScrollTrack.Width, thumbH, Value: s.ScrollOffset / s.MaxScroll));
        }

        // ---- 外延工具区（8 区模型）：1 左上返回 / 3 右上关闭 / 4 右滚动条 / 6 下边标题 / 7 左下设置 ----
        using var iconBrush = dc.CreateSolidColorBrush(Fluent2.IconDefault(s.IsLight));
        float btnRadius = Fluent2.CornerLarge * scale;

        // 外延按钮交互规则：与 WidgetWindow.FilterChromeButton 严格同源，
        // 无命令的槽位登记为不可交互条目，命中与绘制都不产生反馈。
        bool ChromeButtonEnabled(int id)
        {
            if (id == TrayButton.TopLeft && (!s.TopLeftVisible || string.IsNullOrWhiteSpace(s.TopLeftCmd)))
                return false;
            if ((id == TrayButton.Top || id == TrayButton.BottomRight || id == TrayButton.Left)
                && (!s.PluginSlots.TryGetValue(id, out var slot) || string.IsNullOrWhiteSpace(slot.CommandId)))
                return false;
            if (id >= TrayButton.TopGroupBase && id < TrayButton.TopGroupBase + TrayButton.TopGroupMax)
            {
                int idx = id - TrayButton.TopGroupBase;
                if (idx >= s.TopButtons.Count || string.IsNullOrWhiteSpace(s.TopButtons[idx].CommandId))
                    return false;
            }
            if (id == TrayButton.Title && s.IsExternal && string.IsNullOrWhiteSpace(s.TitleCommandId))
                return false;
            return true;
        }

        // 外延按钮：登记进本帧 DisplayList，悬浮/按下反馈作为 Chrome 层命令由 DisplayPainter.DrawFrame 唯一输出。
        void DrawButtonBg(System.Drawing.RectangleF rect, int id)
        {
            var state = new DisplayEntryState(s.HoverButton == id, s.PressedButton == id, ChromeButtonEnabled(id));
            _display.Add(DisplayIds.ButtonBase + id, DisplayEntryKind.Button, rect,
                $"tray:btn:{id}", state, id);
            _display.AddPaint(new DisplayPaint(DisplayPaintKind.ButtonFeedback, rect, DisplayLayer.Chrome,
                Fluent2.SubtlePressed(s.IsLight), Radius: btnRadius,
                State: state, AlphaScale: 0.8f));
        }

        // 外延区图标（标题文件夹 / 设置）统一图标盒：同一尺寸、同一垂直中心，避免高低与大小不一。
        // 尺寸来源与 TrayChrome.Compute 共用常量，保证标题阴影框宽度与文字排版严格一致、不截断。
        float iconBox = TrayChrome.IconBoxFactor * scale;
        // 底部按钮高度相同（btn），用同一公式求图标盒顶边，保证严格落在同一水平线。
        float IconTop(System.Drawing.RectangleF r) => r.Y + (r.Height - iconBox) / 2f;

        // 第一遍只登记按钮条目与 Chrome 层反馈命令；第二遍由 DisplayPainter.DrawFrame 统一输出反馈，
        // 最后绘制字形，保持「反馈在下、图标在上」的原 z-order。
        var glyphs = new List<Action>();
        DrawButtonBg(chrome.Title, TrayButton.Title);
        if (chrome.Title.Width > 4f * scale)
        {
            // 底部居中标题：文件夹图标 + 文字作为整体水平居中；空间不足时文字缩窄并由 DWrite 省略号截断
            float gap = TrayChrome.IconGapFactor * scale, padX = TrayChrome.TitlePadFactor * scale;
            float availTextW = Math.Max(0f, chrome.Title.Width - padX * 2f - iconBox - gap);
            float tw = s.Title.Length > 0 && availTextW > 4f * scale
                ? Math.Min(titleTextW > 0f ? titleTextW : availTextW, availTextW)
                : 0f;
            bool showText = tw > 4f * scale;
            float contentW = showText ? iconBox + gap + tw : iconBox;
            float startX = chrome.Title.X + (chrome.Title.Width - contentW) / 2f;
            string titleGlyph = s.TitleIcon.Length > 0 ? GlyphForIcon(s.TitleIcon) : "\uE8B7";
            glyphs.Add(() => dc.DrawText(titleGlyph, _titleGlyphFormat!, new Rect(startX, IconTop(chrome.Title), iconBox, iconBox), iconBrush));
            if (showText)
            {
                // 留 1px 余量，避免实测宽度与 rect 宽度相等时浮点误差触发末字省略号截断；
                // 右侧有 padX 内边距空间，不影响整体居中与阴影框贴合。
                float textX = startX + iconBox + gap, textW = tw + 1f * scale;
                glyphs.Add(() => dc.DrawText(s.Title, _titleFormat!, new Rect(textX, chrome.Title.Y, textW, chrome.Title.Height), textBrush));
            }
        }

        DrawButtonBg(chrome.Close, TrayButton.Close);
        glyphs.Add(() => dc.DrawText("\uE711", _btnGlyphFormat!, new Rect(chrome.Close.X, chrome.Close.Y, chrome.Close.Width, chrome.Close.Height), iconBrush));

        // 左上角槽位按钮：仅当 widget 通过 frame.Slots 声明了 topLeft 时绘制（图标别名由 widget 指定）
        if (s.TopLeftVisible && s.TopLeftIcon.Length > 0)
        {
            DrawButtonBg(chrome.TopLeft, TrayButton.TopLeft);
            string g = GlyphForIcon(s.TopLeftIcon);
            var r = chrome.TopLeft;
            glyphs.Add(() => dc.DrawText(g, _btnGlyphFormat!, new Rect(r.X, r.Y, r.Width, r.Height), iconBrush));
        }

        // 插件开放区槽位（8 区模型 2 上边 / 5 右下 / 8 左边）：widget 声明后按槽位矩形绘制图标按钮
        foreach (var kv in s.PluginSlots)
        {
            var zoneRect = chrome.RectForZone(kv.Key);
            if (zoneRect.Width <= 1f || zoneRect.Height <= 1f) continue;
            string icon = kv.Value.Icon ?? "";
            if (icon.Length == 0) continue;
            DrawButtonBg(zoneRect, kv.Key);
            string g = GlyphForIcon(icon);
            var r = zoneRect;
            glyphs.Add(() => dc.DrawText(g, _btnGlyphFormat!, new Rect(r.X, r.Y, r.Width, r.Height), iconBrush));
        }

        // 上外延区按钮组（播放控制）：按声明顺序水平居中固定在上外延带顶部中央
        for (int t = 0; t < s.TopButtons.Count && t < chrome.TopButtonRects.Length; t++)
        {
            var btnRect = chrome.TopButtonRects[t];
            if (btnRect.Width <= 1f || btnRect.Height <= 1f) continue;
            DrawButtonBg(btnRect, TrayButton.TopGroupBase + t);
            string glyphIcon = s.TopButtons[t].Icon ?? "";
            if (glyphIcon.Length == 0) continue;
            string g = GlyphForIcon(glyphIcon);
            var r = btnRect;
            glyphs.Add(() => dc.DrawText(g, _btnGlyphFormat!, new Rect(r.X, r.Y, r.Width, r.Height), iconBrush));
        }

        DrawButtonBg(chrome.Path, TrayButton.Path);
        // 区 7（左下角）设置入口：齿轮图标。folder 托盘保留“更改路径”角标，外部组件不显示角标。
        var pathRect = chrome.Path;
        glyphs.Add(() => dc.DrawText("\uE713", _btnGlyphFormat!, new Rect(pathRect.X + (pathRect.Width - iconBox) / 2f, IconTop(pathRect), iconBox, iconBox), iconBrush));
        if (s.TitleIcon.Length == 0)
        {
            glyphs.Add(() => dc.DrawText("\uE70F", _btnGlyphSmallFormat!, new Rect(pathRect.X + (pathRect.Width - iconBox) / 2f + iconBox * 0.55f, IconTop(pathRect) + iconBox * 0.55f, iconBox * 0.5f, iconBox * 0.5f), iconBrush));
        }

        DisplayPainter.DrawFrame(dc, _display, PaintContext(s));
        foreach (var draw in glyphs) draw();

        // 区 5（右下角）为插件开放区：透明度按钮及其气泡已取消，宿主不绘制标准控件。

        // ---- 拖拽文件经过时的落点高亮（选中框）：一律使用「带透明度的白色」，不注入系统强调色 ----
        if (s.DropHighlight)
        {
            using var dropFill = dc.CreateSolidColorBrush(Fluent2.C(255, 255, 255, (byte)(s.IsLight ? 40 : 30)));
            using var dropBorder = dc.CreateSolidColorBrush(Fluent2.C(255, 255, 255, (byte)(s.IsLight ? 210 : 170)));
            float inset = 1.5f * scale;
            var dropRect = new System.Drawing.RectangleF(ox + inset, oy + inset, Math.Max(1f, w - inset * 2f), Math.Max(1f, h - inset * 2f));
            dc.FillRoundedRectangle(new RoundedRectangle(dropRect, radius, radius), dropFill);
            // 恒定 1 物理像素轮廓，避免随 DPI 放大后圆弧粗细不一
            dc.DrawRoundedRectangle(new RoundedRectangle(dropRect, radius, radius), dropBorder, 1f);
        }

        // ---- 悬停提示（tooltip）：界面只显示关键数值，完整信息在鼠标悬浮时以浮层展示 ----
        if (s.DragFromIndex < 0)
        {
            string tip = "";
            float tipCx = 0f, tipTop = 0f, tipBottom = 0f;
            if (s.HoverIndex >= 0 && s.HoverIndex < s.Items.Count && !string.IsNullOrEmpty(s.Items[s.HoverIndex].Tooltip))
            {
                var tipGrid = s.EnsureGrid();
                if (s.HoverIndex < tipGrid.Placements.Count)
                {
                    var tp = tipGrid.Placements[s.HoverIndex];
                    var (tx, ty, tw, th) = WidgetGridLayout.RectOf(tp, cellW, cellH, pLeft, pTop, s.ScrollOffset);
                    tipCx = tx + tw / 2f;
                    tipTop = ty;
                    tipBottom = ty + th;
                }
                tip = s.Items[s.HoverIndex].Tooltip;
            }
            else if (s.HoverButton == TrayButton.TopLeft && s.TopLeftVisible && !string.IsNullOrEmpty(s.TopLeftTooltip))
            {
                tip = s.TopLeftTooltip;
                tipCx = chrome.TopLeft.X + chrome.TopLeft.Width / 2f;
                tipTop = chrome.TopLeft.Y;
                tipBottom = chrome.TopLeft.Y + chrome.TopLeft.Height;
            }
            else if (s.PluginSlots.TryGetValue(s.HoverButton, out var hoverSlot) && !string.IsNullOrEmpty(hoverSlot.Tooltip))
            {
                var zoneRect = chrome.RectForZone(s.HoverButton);
                if (zoneRect.Width > 1f)
                {
                    tip = hoverSlot.Tooltip;
                    tipCx = zoneRect.X + zoneRect.Width / 2f;
                    tipTop = zoneRect.Y;
                    tipBottom = zoneRect.Y + zoneRect.Height;
                }
            }
            else if (s.HoverButton >= TrayButton.TopGroupBase
                     && s.HoverButton < TrayButton.TopGroupBase + TrayButton.TopGroupMax)
            {
                int idx = s.HoverButton - TrayButton.TopGroupBase;
                if (idx < s.TopButtons.Count && idx < chrome.TopButtonRects.Length
                    && !string.IsNullOrEmpty(s.TopButtons[idx].Tooltip))
                {
                    var r = chrome.TopButtonRects[idx];
                    if (r.Width > 1f)
                    {
                        tip = s.TopButtons[idx].Tooltip;
                        tipCx = r.X + r.Width / 2f;
                        tipTop = r.Y;
                        tipBottom = r.Y + r.Height;
                    }
                }
            }
            if (tip.Length > 0 && _tooltipFormat != null && _popLabelFormat != null)
            {
                // 元素化：tooltip 为画布坐标（元素原点 ox/oy + 元素内位置）；元素边界按 ox..ox+w / oy..oy+h 夹取，
                // 画布 = 全屏，tooltip 在元素外（相邻空白区）也能画出来。
                float padX = 8f * scale, padY = 5f * scale;
                float avail = Math.Max(40f * scale, w - 12f * scale - padX * 2f);
                float measured = MeasureTextWidth(tip, _popLabelFormat);
                float textW = Math.Clamp(measured, 16f * scale, Math.Min(230f * scale, avail));
                using var layout = _pool.DWriteFactory.CreateTextLayout(tip, _tooltipFormat, textW + 1f, 1000f);
                float textH = Math.Max(14f * scale, layout.Metrics.Height);
                float boxW = Math.Min(w - 8f * scale, textW + padX * 2f);
                float boxH = textH + padY * 2f;
                float boxX, boxY;
                float elemL = ox + 4f * scale, elemR = ox + w - 4f * scale;
                float elemT = oy + 4f * scale, elemB = oy + h - 4f * scale;
                if (s.PointerX >= 0 && s.PointerY >= 0)
                {
                    // s.PointerX/Y 是画布坐标（宿主经 ClientXY 换算到元素内后加回元素原点）
                    float gapX = 12f * scale, gapY = 16f * scale;
                    boxX = s.PointerX + gapX + boxW > elemR
                        ? s.PointerX - gapX - boxW
                        : s.PointerX + gapX;
                    boxX = Math.Clamp(boxX, elemL, Math.Max(elemL, elemR - boxW));
                    boxY = s.PointerY + gapY;
                    if (boxY + boxH > elemB) boxY = s.PointerY - gapY - boxH;
                    boxY = Math.Clamp(boxY, elemT, Math.Max(elemT, elemB - boxH));
                }
                else
                {
                    boxX = Math.Clamp(tipCx - boxW / 2f, elemL, Math.Max(elemL, elemR - boxW));
                    boxY = tipBottom + 4f * scale;
                    if (boxY + boxH > elemB) boxY = tipTop - boxH - 4f * scale;
                    boxY = Math.Clamp(boxY, elemT, Math.Max(elemT, elemB - boxH));
                }
                using var tipShadow = dc.CreateSolidColorBrush(Fluent2.C(0, 0, 0, (byte)(s.IsLight ? 46 : 80)));
                FillRound(dc, new System.Drawing.RectangleF(boxX - 1f * scale, boxY + 2f * scale, boxW + 2f * scale, boxH + 1f * scale), 7f * scale, tipShadow);
                var tipRect = new System.Drawing.RectangleF(boxX, boxY, boxW, boxH);
                using var tipBg = dc.CreateSolidColorBrush(Fluent2.TooltipSurface);
                FillRound(dc, tipRect, 6f * scale, tipBg);
                using var tipBorder = dc.CreateSolidColorBrush(Fluent2.TooltipBorder);
                dc.DrawRoundedRectangle(new RoundedRectangle(tipRect, 6f * scale, 6f * scale), tipBorder, 1f * scale);
                using var tipText = dc.CreateSolidColorBrush(Fluent2.TooltipText);
                dc.DrawTextLayout(new System.Numerics.Vector2(boxX + padX, boxY + padY), layout, tipText);
            }
        }

        RenderFrame.End(_surface, _display);

        RenderCount++;
        RenderMsTotal += frameWatch.Elapsed.TotalMilliseconds;
    }

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // 只释放窗口级资源；共享设备由 RenderDevicePool 引用计数管理，
        // 最后一个渲染器释放时才统一销毁设备。
        DisposeTextFormats();
        ClearIcons();
        _canvasBitmap?.Dispose();
        _canvasBitmap = null;
        _surface.Dispose();
    }
}
