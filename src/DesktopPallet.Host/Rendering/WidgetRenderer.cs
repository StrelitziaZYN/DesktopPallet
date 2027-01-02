using System.Diagnostics;
using System.Numerics;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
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
internal sealed partial class WidgetRenderer : IDisposable
{
    /// <summary>跑马灯首尾停顿占整个循环周期的比例（每端 1 秒 / 默认 ~8 秒循环 ≈ 1/8）。</summary>
    private const float MarqueePauseFraction = 0.125f;

    /// <summary>文本元素（清单行/只读富文本块）的左右内边距（逻辑像素倍数）：贴着功能区边缘对齐。</summary>
    public const float InlineEditPad = 2f;

    private readonly IntPtr _hwnd;
    // 与对话框共用的单一绘制引擎：进程级设备池 + D2D DeviceContext + DComp 合成交换链。
    private readonly GlassSurface _surface;
    private readonly RenderDevicePool _pool;
    private readonly ID2D1DeviceContext _dc;

    private IDWriteTextFormat? _labelFormat;
    private IDWriteTextFormat? _hintFormat;
    private IDWriteTextFormat? _subFormat;
    private IDWriteTextFormat? _buttonFormat;
    private IDWriteTextFormat? _labelLeftFormat;
    private IDWriteTextFormat? _subLeftFormat;
    private IDWriteTextFormat? _subRightFormat;
    private IDWriteTextFormat? _marqueeFormat;
    private IDWriteTextFormat? _marqueeSubFormat;
    private IDWriteTextFormat? _titleFormat;
    private IDWriteTextFormat? _popLabelFormat;
    private IDWriteTextFormat? _iconBadgeFormat;
    private IDWriteTextFormat? _tooltipFormat;
    private IDWriteTextFormat? _toastFormat;
    private float _formatScale = -1f;
    private float _formatIconSize = -1f;
    private string _titleMeasureText = "";
    private float _titleMeasureScale = -1f;
    private float _titleMeasureWidth;
    private readonly Dictionary<string, float> _labelHeightCache = new(StringComparer.Ordinal);
    /// <summary>元素级 FontScale 的文本格式缓存（键 = 对齐|正文/副文本|百分比|DPI，DPI 变化时随 DisposeTextFormats 清空）。</summary>
    private readonly Dictionary<string, IDWriteTextFormat> _scaledLabelFormats = new(StringComparer.Ordinal);
    /// <summary>通用样式文本格式缓存（键 = 字号百分比|DPI 缩放）。</summary>
    private readonly Dictionary<string, IDWriteTextFormat> _editableFormats = new(StringComparer.Ordinal);
    /// <summary>清单行格式缓存（键 = 字号百分比|DPI 缩放），左对齐、顶部对齐、自动换行。</summary>
    private readonly Dictionary<string, IDWriteTextFormat> _listRowFormats = new(StringComparer.Ordinal);
    /// <summary>清单行「自动换行后的实际排版高度」缓存（键 = 行内宽|倍率|DPI|样式数|文本）。</summary>
    private readonly Dictionary<string, float> _listRowHeightCache = new(StringComparer.Ordinal);

    /// <summary>
    /// 最近一帧实际使用的工具区布局（含标题文字实测宽度，决定标题阴影框宽度）。
    /// 输入命中检测必须读取这里，才能与绘制出的阴影框逐像素一致。
    /// </summary>
    private ChromeLayout _chrome;
    public ChromeLayout Chrome => _chrome;
    /// <summary>本帧字号浮动条布局（画布坐标）；未展开时为 Empty，命中与绘制同源。</summary>
    private FontPopoverLayout _fontPopover = FontPopoverLayout.Empty;
    public FontPopoverLayout FontPopover => _fontPopover;
    /// <summary>本帧通用预览字号倍率（作用于清单行/样式块的字号基准）。</summary>
    private float _previewScale = 1f;
    private float PreviewFs(float fs) => Math.Clamp(fs * _previewScale, 0.4f, 4f);
    /// <summary>命令反馈浮窗（由 WidgetResult.Message 驱动，宿主通用能力，不感知具体插件）。</summary>
    private string _toastText = "";
    private float _toastOpacity;
    public void SetToast(string text, float opacity) { _toastText = text ?? ""; _toastOpacity = Math.Clamp(opacity, 0f, 1f); }

    private readonly Dictionary<string, ID2D1Bitmap1> _bitmaps = new(StringComparer.OrdinalIgnoreCase);

    // 统一悬浮高光动画：功能区块与可交互按钮共用同一套「大范围收敛到目标」聚焦过渡。
    /// <summary>本帧内容层条目表（命中/悬停状态与悬浮动画的唯一来源）。</summary>
    private readonly DisplayList _display = new();
    // 画刷池：按 ARGB 缓存 ID2D1SolidColorBrush 跨帧复用，替代每帧几十次 CreateSolidColorBrush/Release。
    // 键为打包的 32 位颜色值（D2D 颜色仅入不查表，同色复用完全安全）。
    private readonly Dictionary<uint, ID2D1SolidColorBrush> _brushes = new();
    /// <summary>圆盘封面的裁剪图层与椭圆遮罩（首次使用时创建，随渲染器释放；几何每帧仅 SetEllipse 更新）。</summary>
    private ID2D1Layer? _discLayer;
    private ID2D1RoundedRectangleGeometry? _bgMask;
    private ID2D1Layer? _bgLayer;
    private (float X, float Y, float W, float H, float R) _bgMaskKey;
    /// <summary>元素级不透明度图层（R2，按需创建并复用）。</summary>
    private ID2D1Layer? _elementLayer;
    private ID2D1EllipseGeometry? _discMask;
    private (float X, float Y, float R) _discMaskKey;
    private ID2D1SolidColorBrush Brush(ID2D1DeviceContext dc, Color4 c)
    {
        uint key = ((uint)(byte)Math.Clamp(c.R * 255f + 0.5f, 0, 255) << 24)
                 | ((uint)(byte)Math.Clamp(c.G * 255f + 0.5f, 0, 255) << 16)
                 | ((uint)(byte)Math.Clamp(c.B * 255f + 0.5f, 0, 255) << 8)
                 | (byte)Math.Clamp(c.A * 255f + 0.5f, 0, 255);
        if (_brushes.TryGetValue(key, out var b)) return b;
        b = dc.CreateSolidColorBrush(c);
        _brushes[key] = b;
        return b;
    }
    /// <summary>未声明 elements[] 的条目退化用的空元素单例（只读，不参与变更，避免每帧分配）。</summary>
    private static readonly IReadOnlyList<WidgetSceneElement> SingleElement = new[] { new WidgetSceneElement() };
    public bool HoverAnimating => _display.HoverAnimating;
    public DisplayList Display => _display;

    /// <summary>最近一帧各条目内元素矩形与交互命令（与绘制/悬停同源，用于元素级点击回传）。</summary>
    private Dictionary<int, List<(System.Drawing.RectangleF Rect, bool Interactive, string CommandId, int ElIndex)>> _elRects = new();

    /// <summary>命中条目内声明了 commandId 的可交互元素（按绘制顺序自顶向下）。</summary>
    public string? HitElementCommand(int itemIndex, float x, float y)
    {
        if (!_elRects.TryGetValue(itemIndex, out var rects)) return null;
        for (int i = rects.Count - 1; i >= 0; i--)
        {
            var r = rects[i];
            if (r.Interactive && !string.IsNullOrWhiteSpace(r.CommandId) && r.Rect.Contains(x, y))
                return r.CommandId;
        }
        return null;
    }

    /// <summary>命中条目内可交互元素的声明序号（与 HitElementCommand 同源）。</summary>
    public int HitElementIndex(int itemIndex, float x, float y) => HitElementHit(itemIndex, x, y, out _);

    /// <summary>命中条目内可交互元素矩形（与绘制/悬停同源，用于下拉浮层锚定）。</summary>
    public System.Drawing.RectangleF HitElementRect(int itemIndex, float x, float y)
    {
        HitElementHit(itemIndex, x, y, out var rect);
        return rect;
    }

    private int HitElementHit(int itemIndex, float x, float y,
        out System.Drawing.RectangleF rect)
    {
        rect = System.Drawing.RectangleF.Empty;
        if (!_elRects.TryGetValue(itemIndex, out var rects)) return -1;
        for (int i = rects.Count - 1; i >= 0; i--)
        {
            var r = rects[i];
            if (r.Interactive && !string.IsNullOrWhiteSpace(r.CommandId) && r.Rect.Contains(x, y))
            {
                rect = r.Rect;
                return r.ElIndex;
            }
        }
        return -1;
    }

    // 文本字体候选链见 Fluent2.TextFontCandidates（插件缺省 Noto Sans）；图标一律为包内图片资源，不使用图标字体。
    private readonly string _textFont;
    private IconResolver? _icons;
    private double _iconDpiScale = 1.0;

    /// <summary>设置图标解析器与当前 DPI 缩放（窗口在布局时调用；渲染器按同一键从位图表取图标）。</summary>
    public void SetIconResolver(IconResolver? resolver, double dpiScale)
    {
        _icons = resolver;
        _iconDpiScale = dpiScale > 0 ? dpiScale : 1.0;
    }

    /// <summary>按图标别名绘制单色图标位图（着色在解码时按主题令牌完成）；位图未就绪时返回 false。</summary>
    private bool DrawIcon(ID2D1DeviceContext dc, string alias, Rect rect, uint tintRgb, bool light, float opacity = 1f)
    {
        if (string.IsNullOrWhiteSpace(alias) || rect.Width <= 0.5f || rect.Height <= 0.5f) return false;
        if (!IconKeys.TryBuild(_icons, alias, _iconDpiScale, light, tintRgb, out string key, out _, out _)) return false;
        if (!_bitmaps.TryGetValue(key, out var bmp)) return false;
        float bw = Math.Max(1f, bmp.Size.Width), bh = Math.Max(1f, bmp.Size.Height);
        float fit = Math.Min(rect.Width / bw, rect.Height / bh);
        float dw = bw * fit, dh = bh * fit;
        dc.DrawBitmap(bmp, new Rect(rect.X + (rect.Width - dw) / 2f, rect.Y + (rect.Height - dh) / 2f, dw, dh),
            Math.Clamp(opacity, 0f, 1f), BmpInterp.Linear, new Rect(0f, 0f, bw, bh));
        return true;
    }

    private static string ResolveFont(IDWriteFactory factory, params string[] candidates)
    {
        try
        {
            using var collection = factory.GetSystemFontCollection(false);
            if (collection != null)
            {
                for (int i = 0; i < candidates.Length; i++)
                    if (collection.FindFamilyName(candidates[i], out _)) return candidates[i];
            }
        }
        catch
        {
            // 字体枚举失败时直接回退
        }
        return candidates.Length > 0 ? candidates[candidates.Length - 1] : "";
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
        _textFont = ResolveFont(_pool.DWriteFactory, Fluent2.TextFontCandidates);
        InitInfo = $"{_surface.InitInfo}; chrome=2/5-grid; textFont={_textFont}";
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

    /// <summary>按内容键释放单个图标/封面位图（媒体切换时释放旧封面）。</summary>
    public void RemoveIcon(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        if (_bitmaps.TryGetValue(path, out var bmp))
        {
            try { bmp.Dispose(); } catch { }
            _bitmaps.Remove(path);
        }
    }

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

        _labelFormat = _pool.DWriteFactory.CreateTextFormat(textFont, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, Fluent2.FontSizeBody * scale);
        // 按字符换行：文件名多为无空格长串（中文 / 连续字母数字），仅按词边界（Wrap）不会折行、长名直接被裁。
        _labelFormat.WordWrapping = WordWrapping.Character;
        _labelFormat.TextAlignment = TextAlignment.Center;
        _labelFormat.ParagraphAlignment = ParagraphAlignment.Near;
        _labelFormat.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character, Delimiter = 0x2026, DelimiterCount = 1 }, null);

        _hintFormat = _pool.DWriteFactory.CreateTextFormat(textFont, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 11.5f * scale);
        _hintFormat.TextAlignment = TextAlignment.Center;
        _hintFormat.ParagraphAlignment = ParagraphAlignment.Center;

        // 外部组件条目副文本（WidgetFrameItem.SubText）：单行居中，超长省略
        _subFormat = _pool.DWriteFactory.CreateTextFormat(textFont, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, Fluent2.FontSizeCaption * scale);
        _subFormat.WordWrapping = WordWrapping.NoWrap;
        _subFormat.TextAlignment = TextAlignment.Center;
        _subFormat.ParagraphAlignment = ParagraphAlignment.Near;
        _subFormat.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character, Delimiter = 0x2026, DelimiterCount = 1 }, null);

        // 按钮标签（generic control "button"）：单行居中，超长省略
        _buttonFormat = _pool.DWriteFactory.CreateTextFormat(textFont, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, Fluent2.FontSizeCaption * scale);
        _buttonFormat.WordWrapping = WordWrapping.NoWrap;
        _buttonFormat.TextAlignment = TextAlignment.Center;
        _buttonFormat.ParagraphAlignment = ParagraphAlignment.Center;
        _buttonFormat.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character, Delimiter = 0x2026, DelimiterCount = 1 }, null);

        // 左对齐文本（元素声明 centerLeft / topLeft / bottomLeft 等锚点时使用）：与居中标签保持同一换行规则
        // （按字符换行），否则左对齐条目名不换行、居中条目换行，出现「有的换行有的不换」的不一致。
        _labelLeftFormat = _pool.DWriteFactory.CreateTextFormat(textFont, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, Fluent2.FontSizeBody * scale);
        _labelLeftFormat.WordWrapping = WordWrapping.Character;
        _labelLeftFormat.TextAlignment = TextAlignment.Leading;
        _labelLeftFormat.ParagraphAlignment = ParagraphAlignment.Near;
        _labelLeftFormat.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character, Delimiter = 0x2026, DelimiterCount = 1 }, null);
        _subLeftFormat = _pool.DWriteFactory.CreateTextFormat(textFont, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, Fluent2.FontSizeCaption * scale);
        _subLeftFormat.WordWrapping = WordWrapping.NoWrap;
        _subLeftFormat.TextAlignment = TextAlignment.Leading;
        _subLeftFormat.ParagraphAlignment = ParagraphAlignment.Near;
        _subLeftFormat.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character, Delimiter = 0x2026, DelimiterCount = 1 }, null);
        _subRightFormat = _pool.DWriteFactory.CreateTextFormat(textFont, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, Fluent2.FontSizeCaption * scale);
        _subRightFormat.WordWrapping = WordWrapping.NoWrap;
        _subRightFormat.TextAlignment = TextAlignment.Trailing;
        _subRightFormat.ParagraphAlignment = ParagraphAlignment.Near;
        _subRightFormat.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character, Delimiter = 0x2026, DelimiterCount = 1 }, null);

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

        _popLabelFormat = _pool.DWriteFactory.CreateTextFormat(textFont, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 11.5f * scale);
        _popLabelFormat.WordWrapping = WordWrapping.NoWrap;
        _popLabelFormat.TextAlignment = TextAlignment.Leading;
        _popLabelFormat.ParagraphAlignment = ParagraphAlignment.Center;

        // 插件声明的图标内嵌角标文字：字号跟随图标尺寸，粗体居中
        _iconBadgeFormat = _pool.DWriteFactory.CreateTextFormat(textFont, FontWeight.Bold, FontStyle.Normal, FontStretch.Normal, Math.Max(5.5f, iconSizePx * 0.18f));
        _iconBadgeFormat.WordWrapping = WordWrapping.NoWrap;
        _iconBadgeFormat.TextAlignment = TextAlignment.Center;
        _iconBadgeFormat.ParagraphAlignment = ParagraphAlignment.Center;

        // 悬浮提示（tooltip）：左对齐、自动换行
        _tooltipFormat = _pool.DWriteFactory.CreateTextFormat(textFont, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 11f * scale);
        _tooltipFormat.WordWrapping = WordWrapping.Wrap;
        _tooltipFormat.TextAlignment = TextAlignment.Leading;
        _tooltipFormat.ParagraphAlignment = ParagraphAlignment.Near;

        // 命令反馈浮窗：水平/垂直居中
        _toastFormat = _pool.DWriteFactory.CreateTextFormat(textFont, FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, 12f * scale);
        _toastFormat.WordWrapping = WordWrapping.NoWrap;
        _toastFormat.TextAlignment = TextAlignment.Center;
        _toastFormat.ParagraphAlignment = ParagraphAlignment.Center;

        _formatScale = scale;
        _formatIconSize = iconSizePx;
    }

    private void DisposeTextFormats()
    {
        foreach (var fmt in _scaledLabelFormats.Values) fmt.Dispose();
        _scaledLabelFormats.Clear();
        foreach (var fmt in _editableFormats.Values) fmt.Dispose();
        _editableFormats.Clear();
        foreach (var fmt in _listRowFormats.Values) fmt.Dispose();
        _listRowFormats.Clear();
        _listRowHeightCache.Clear();
        _labelFormat?.Dispose(); _labelFormat = null;
        _labelHeightCache.Clear();
        _hintFormat?.Dispose(); _hintFormat = null;
        _subFormat?.Dispose(); _subFormat = null;
        _buttonFormat?.Dispose(); _buttonFormat = null;
        _labelLeftFormat?.Dispose(); _labelLeftFormat = null;
        _subLeftFormat?.Dispose(); _subLeftFormat = null;
        _subRightFormat?.Dispose(); _subRightFormat = null;
        _marqueeFormat?.Dispose(); _marqueeFormat = null;
        _marqueeSubFormat?.Dispose(); _marqueeSubFormat = null;
        _titleFormat?.Dispose(); _titleFormat = null;
        _popLabelFormat?.Dispose(); _popLabelFormat = null;
        _iconBadgeFormat?.Dispose(); _iconBadgeFormat = null;
        _tooltipFormat?.Dispose(); _tooltipFormat = null;
        _toastFormat?.Dispose(); _toastFormat = null;
    }

    /// <summary>按元素字号比例取得左对齐文本格式（1.0 直接复用 _labelLeftFormat）。</summary>
    private IDWriteTextFormat GetScaledLabelFormat(float fontScale, float scale)
        => GetScaledTextFormat(fontScale, scale, center: false, caption: false);

    /// <summary>测量用文本格式：与绘制端（GetScaledTextFormat/false caption）完全同源；fontScale=1 时直接复用静态格式。</summary>
    private IDWriteTextFormat FormatterForMeasure(float fontScale, float scale, bool center)
    {
        float fs = Math.Clamp(fontScale, 0.5f, 3f);
        int pct = (int)Math.Round(fs * 100f);
        if (pct == 100 && Math.Abs(scale - _formatScale) < 0.001f)
            return center ? _labelFormat! : _labelLeftFormat!;
        return GetScaledTextFormat(fontScale, scale, center, caption: false);
    }

    /// <summary>
    /// 按元素字号比例取得正文/副文本格式（1.0 复用静态格式）：对齐方式由锚点决定，副文本与主文本同比缩放。
    /// </summary>
    private IDWriteTextFormat GetScaledTextFormat(float fontScale, float scale, bool center, bool caption)
    {
        float fs = Math.Clamp(fontScale, 0.5f, 3f);
        int pct = (int)Math.Round(fs * 100f);
        if (pct == 100 && Math.Abs(scale - _formatScale) < 0.001f)
            return caption ? (center ? _subFormat! : _subLeftFormat!) : (center ? _labelFormat! : _labelLeftFormat!);
        string key = $"{(center ? "C" : "L")}|{(caption ? "S" : "B")}|{pct}|{scale:0.##}";
        if (_scaledLabelFormats.TryGetValue(key, out var cached)) return cached;
        float basePx = caption ? Fluent2.FontSizeCaption : Fluent2.FontSizeBody;
        var fmt = _pool.DWriteFactory.CreateTextFormat(_textFont, FontWeight.Normal, FontStyle.Normal,
            FontStretch.Normal, basePx * scale * fs);
        fmt.WordWrapping = caption ? WordWrapping.NoWrap : WordWrapping.Character;
        fmt.TextAlignment = center ? TextAlignment.Center : TextAlignment.Leading;
        fmt.ParagraphAlignment = ParagraphAlignment.Near;
        fmt.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character, Delimiter = 0x2026, DelimiterCount = 1 }, null);
        _scaledLabelFormats[key] = fmt;
        return fmt;
    }

    /// <summary>
    /// 通用控件行内文本格式：垂直居中、单行省略，对齐由锚点水平方向（0 左 / 1 中 / 2 右）决定。
    /// 供 radio / input / date / dropdown / label 共用，保证同一行内各控件文字基线一致。
    /// </summary>
    private IDWriteTextFormat GetRowTextFormat(float fontScale, float scale, int align)
    {
        float fs = Math.Clamp(fontScale > 0f ? fontScale : 1f, 0.5f, 3f);
        int pct = (int)Math.Round(fs * 100f);
        string key = $"R|{align}|{pct}|{scale:0.##}";
        if (_scaledLabelFormats.TryGetValue(key, out var cached)) return cached;
        var fmt = _pool.DWriteFactory.CreateTextFormat(_textFont, FontWeight.Normal, FontStyle.Normal,
            FontStretch.Normal, Fluent2.FontSizeCaption * scale * fs);
        fmt.WordWrapping = WordWrapping.NoWrap;
        fmt.TextAlignment = align == 0 ? TextAlignment.Leading
            : align == 2 ? TextAlignment.Trailing : TextAlignment.Center;
        fmt.ParagraphAlignment = ParagraphAlignment.Center;
        fmt.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character, Delimiter = 0x2026, DelimiterCount = 1 }, null);
        _scaledLabelFormats[key] = fmt;
        return fmt;
    }

    /// <summary>
    /// 清单行格式：左对齐、自动换行。grow 模式顶部对齐且不裁剪（行矩形按换行结果撑高）；
    /// ellipsis 模式垂直居中并声明字符级 trimming，配合固定行高的布局矩形在末行末尾显示省略号。
    /// </summary>
    private IDWriteTextFormat GetListRowFormat(float fontScale, float scale, bool ellipsis)
    {
        float fs = Math.Clamp(fontScale, 0.5f, 3f);
        string key = $"{(int)Math.Round(fs * 100)}|{scale:0.##}|{(ellipsis ? "E" : "G")}";
        if (_listRowFormats.TryGetValue(key, out var cached)) return cached;
        var fmt = _pool.DWriteFactory.CreateTextFormat(_textFont, FontWeight.Normal, FontStyle.Normal,
            FontStretch.Normal, Fluent2.FontSizeBody * scale * fs);
        fmt.WordWrapping = WordWrapping.Wrap;
        fmt.TextAlignment = TextAlignment.Leading;
        fmt.ParagraphAlignment = ellipsis ? ParagraphAlignment.Center : ParagraphAlignment.Near;
        if (ellipsis)
            fmt.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character, Delimiter = 0x2026, DelimiterCount = 1 }, null);
        _listRowFormats[key] = fmt;
        return fmt;
    }


    /// <summary>通用样式文本格式：自动换行、左对齐、均匀行距（字号比例 + DPI）。</summary>
    private IDWriteTextFormat GetStyledFormat(float fontScale, float scale)
    {
        float fs = Math.Clamp(fontScale, 0.5f, 3f);
        string key = $"{(int)Math.Round(fs * 100)}|{scale:0.##}";
        if (_editableFormats.TryGetValue(key, out var cached)) return cached;
        float fontPx = Fluent2.FontSizeBody * scale * fs;
        var fmt = _pool.DWriteFactory.CreateTextFormat(_textFont, FontWeight.Normal, FontStyle.Normal,
            FontStretch.Normal, fontPx);
        fmt.WordWrapping = WordWrapping.Wrap;
        fmt.TextAlignment = TextAlignment.Leading;
        fmt.ParagraphAlignment = ParagraphAlignment.Near;
        fmt.SetLineSpacing(LineSpacingMethod.Uniform, fontPx * 1.35f, fontPx * 1.05f);
        _editableFormats[key] = fmt;
        return fmt;
    }

    /// <summary>按组件声明的通用行内样式段构建 DirectWrite 布局（宿主不解释任何业务语义）。</summary>
    private IDWriteTextLayout CreateStyledLayout(string text, float w, float h, WidgetSceneElement el, float scale)
    {
        float fs = PreviewFs(el.FontScale > 0f ? Math.Clamp(el.FontScale, 0.5f, 3f) : 1f);
        var fmt = GetStyledFormat(fs, scale);
        string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var layout = _pool.DWriteFactory.CreateTextLayout(normalized, fmt, Math.Max(1f, w), Math.Max(1f, h));
        float basePx = Fluent2.FontSizeBody * scale * fs;
        if (el.TextStyles is { Count: > 0 } styles)
        {
            foreach (var st in styles)
            {
                if (st == null || st.Length <= 0 || st.Start < 0 || st.Start >= normalized.Length) continue;
                int len = Math.Min(st.Length, normalized.Length - st.Start);
                var range = new TextRange((uint)st.Start, (uint)len);
                float sfs = st.FontScale > 0f ? (float)Math.Clamp(st.FontScale, 0.5, 3.0) : 1f;
                if (Math.Abs(sfs - 1f) > 0.001f) layout.SetFontSize(basePx * sfs, range);
                if (st.Bold) layout.SetFontWeight(FontWeight.SemiBold, range);
                if (st.Italic) layout.SetFontStyle(FontStyle.Italic, range);
                if (st.Code) layout.SetFontFamilyName("Consolas", range);
                if (st.Strike) layout.SetStrikethrough(true, range);
            }
        }
        return layout;
    }

    /// <summary>
    /// 清单行自动换行后的实际排版高度：按与 DrawListRow 完全一致的行内文本宽度与文本格式测量，
    /// 供布局阶段把「固定行高」撑高到换行所需高度，使放大字号 / 收窄宽度后多出的行可见、
    /// 后续行不重叠，且绘制矩形与命中矩形同源。不解释任何业务语义，只依赖通用显示原语。
    /// </summary>
    private float MeasureListRowHeight(WidgetSceneElement el, float w, float scale)
    {
        if (w <= 1f || string.IsNullOrEmpty(el.Text)) return 0f;
        // 固定行高 + 末尾省略模式不撑高，测量无意义。
        if (string.Equals(el.TextOverflow, "ellipsis", StringComparison.OrdinalIgnoreCase)) return 0f;
        string block = (el.Block ?? "").Trim().ToLowerInvariant();
        if (block == "rule") return 0f;
        // 与 DrawListRow 的内边距 / 缩进 / 行内宽度口径逐项一致。
        float pad = InlineEditPad * scale;
        float indent = Math.Clamp(el.Level, 0, 6) * 12f * scale;
        if (block == "quote") indent += 8f * scale;
        float textW = Math.Max(1f, w - pad * 2f - indent);
        float fs = PreviewFs(el.FontScale > 0f ? Math.Clamp(el.FontScale, 0.5f, 3f) : 1f);
        // 倍率量化与 GetStyledFormat / GetListRowFormat 的缓存口径一致，避免拖动时产生冗余键。
        string key = $"{textW:0.##}|{(int)Math.Round(fs * 100)}|{scale:0.##}|{el.TextStyles?.Count ?? 0}|{el.Text}";
        if (_listRowHeightCache.TryGetValue(key, out var cached)) return cached;
        float height;
        try
        {
            if (el.TextStyles is { Count: > 0 })
            {
                using var layout = CreateStyledLayout(el.Text, textW, 4096f, el, scale);
                height = layout.Metrics.Height;
            }
            else
            {
                var fmt = GetListRowFormat(fs, scale, ellipsis: false);
                using var layout = _pool.DWriteFactory.CreateTextLayout(el.Text, fmt, textW, 4096f);
                height = layout.Metrics.Height;
            }
        }
        catch
        {
            height = 0f;
        }
        if (_listRowHeightCache.Count > 1024) _listRowHeightCache.Clear();
        _listRowHeightCache[key] = height;
        return height;
    }

    /// <summary>
    /// 内容滚动模式的实际内容总高（物理像素）：按与 Draw 完全相同的行宽、字号倍率与自动换行口径测量，
    /// 宿主据此把外延滚动条范围映射到功能区内容的真实末端。
    /// </summary>
    public float MeasureContentHeight(WidgetScene s, float scale)
    {
        _previewScale = Math.Clamp(s.PreviewFontScale, 0.5f, 2.2f);
        float total = 0f;
        var grid = s.EnsureGrid();
        for (int i = 0; i < grid.Placements.Count && i < s.Items.Count; i++)
        {
            var placement = grid.Placements[i];
            var elements = s.Items[placement.Index].Elements;
            if (elements is not { Count: > 0 }) continue;
            var (_, _, rw, _) = WidgetGridLayout.RectOf(placement, s.CellW, s.CellH,
                s.GridPackLeft, s.GridPackTop, 0f);
            float rowPadX = InlineEditPad * scale;
            float ew = Math.Max(0f, rw - rowPadX * 2f);
            foreach (var el in elements)
            {
                if (el.ListRowHeight <= 0f) continue;
                float fs = PreviewFs(el.FontScale > 0f ? Math.Clamp(el.FontScale, 0.5f, 3f) : 1f);
                float declaredH = (float)el.ListRowHeight * Fluent2.FontSizeBody * fs * scale;
                total += Math.Max(declaredH, MeasureListRowHeight(el, ew, scale) + 1f * scale);
            }
        }
        return total;
    }

    /// <summary>
    /// 条目文本绘制：声明了 marquee 动画且文本宽度超出可用宽度时，按该动画相位横向循环滚动，
    /// 否则按静态单行绘制（对齐方式沿用格式）。裁剪由调用方负责。
    /// </summary>
    private unsafe void DrawItemText(ID2D1DeviceContext dc, WidgetSceneItem item, WidgetSceneElement el, string text,
        IDWriteTextFormat format, float x, float y, float w, float h, ID2D1Brush brush, WidgetScene s, float scale)
    {
        if (string.IsNullOrEmpty(text)) return;
        string anim = el.AnimId >= 0 ? el.Anim : item.Anim;
        int animId = el.AnimId >= 0 ? el.AnimId : item.AnimId;
        float marqueePhase = anim != AnimType.Marquee ? -1f : s.AnimPhase(animId);
        if (marqueePhase < 0f)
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
        // 循环周期由三段组成：开始停顿(PAUSE) → 滚动(SCROLL) → 结束停顿(PAUSE)。
        // 相位 0..1 覆盖整个周期；停顿段内偏移为 0，表现为文本停住不动。
        float gap = 24f * scale;
        float total = textW + gap;
        float scrollFrac = 1f / (1f + 2f * MarqueePauseFraction);
        float p = marqueePhase % 1f;
        float scrollPhase;
        if (p < MarqueePauseFraction) scrollPhase = 0f;                       // 开始停顿
        else if (p > 1f - MarqueePauseFraction) scrollPhase = 0f;             // 结束停顿
        else scrollPhase = (p - MarqueePauseFraction) / scrollFrac;           // 滚动段
        float offset = scrollPhase * total;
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

    /// <summary>
    /// 测量条目标签（按当前列宽换行）的实际排版高度，用于悬停/选中框贴齐标签底部。
    /// 必须与绘制端使用同一文本格式（含对齐/换行设置），否则测量与绘制口径不一致，
    /// 会出现「有的换行、有的不换行」或换行后被裁的差异。
    /// </summary>
    private float MeasureLabelHeight(string text, float width, float fontScale = 1f, bool center = true)
    {
        var fmt = FormatterForMeasure(fontScale, _formatScale, center);
        if (fmt == null || string.IsNullOrEmpty(text)) return 0f;
        string key = (center ? "C" : "L") + "|" + width.ToString("0.##") + "|" + text + "|" + fontScale.ToString("0.##");
        if (_labelHeightCache.TryGetValue(key, out var cached)) return cached;
        float height;
        try
        {
            using var layout = _pool.DWriteFactory.CreateTextLayout(text, fmt, Math.Max(1f, width), 4096f);
            // 用排版度量（含 WordWrapping=Character 折行后的多行高度）计算；按实际换行行数 × 行高归一，
            // 保证同一文本在不同宽度下高度一致（避免行尾余量导致的高度抖动）。
            float measured = layout.Metrics.Height;
            float lineHeight = _formatScale > 0f ? 12f * _formatScale * 1.34f * fontScale : 0f;
            if (lineHeight > 0.5f && measured > lineHeight * 1.25f)
            {
                int lines = (int)Math.Ceiling(measured / lineHeight - 0.01f);
                measured = Math.Max(lineHeight, lines * lineHeight);
            }
            height = measured;
        }
        catch
        {
            height = 0f;
        }
        if (_labelHeightCache.Count > 512) _labelHeightCache.Clear();
        _labelHeightCache[key] = height;
        return height;
    }

    /// <summary>条目是否声明了带命令的元素（元素级交互入口）。</summary>
    private static bool HasElementCommand(List<WidgetSceneElement>? elements)
    {
        if (elements == null || elements.Count == 0) return false;
        for (int i = 0; i < elements.Count; i++)
            if (!string.IsNullOrWhiteSpace(elements[i].CommandId)) return true;
        return false;
    }

    /// <summary>
    /// 在条目内按指针坐标挑选「悬停高光的目标元素矩形」：只认组件声明的元素占位矩形，
    /// 指针不落在任何元素矩形内（例如跨格条目的留白）时返回空矩形（不画高光）。
    /// 元素按声明顺序取最后一个命中的（后声明者在视觉上靠上，与绘制顺序一致）。
    /// </summary>
    private static System.Drawing.RectangleF PickElementRect(
        Dictionary<int, List<(System.Drawing.RectangleF Rect, bool Interactive, string CommandId, int ElIndex)>> elRectsByPlacement, int index,
        float pointerX, float pointerY,
        WidgetGridPlacement placement, float cellW, float cellH, float pLeft, float pTop, float scroll,
        out int elIndex, bool contentScroll = false, float displayTop = 0f, float displayH = 0f,
        float itemScroll = 0f)
    {
        elIndex = -1;
        if (pointerX < 0f || pointerY < 0f) return System.Drawing.RectangleF.Empty;
        // 指针不在该条目的合并矩形内时，不认为命中该条目（跨格条目留白区不算交互区）。
        // 内容滚动时条目矩形按网格落位不变（列偏移/跨格宽高），纵向命中带取条目矩形与显示区的交集
        // （不随滚动偏移整体平移，屏幕外的行也不会被误命中）。
        var (rx, ry, rw, rh) = WidgetGridLayout.RectOf(placement, cellW, cellH, pLeft, pTop, contentScroll ? 0f : scroll);
        var box = new System.Drawing.RectangleF(rx, ry, rw, rh);
        if (contentScroll)
        {
            // 内容滚动（含条目独立滚动）：条目矩形按网格落位不变（列偏移 / 跨格宽高），
            // 命中带取条目矩形与显示区的纵向交集（不随滚动偏移位移，屏幕外行不误命中）。
            float clipTop = displayTop;
            float clipBottom = displayTop + displayH;
            float top = Math.Max(ry, clipTop), bottom = Math.Min(ry + rh, clipBottom);
            if (bottom - top <= 0.5f) return System.Drawing.RectangleF.Empty;
            box = new System.Drawing.RectangleF(rx, top, rw, bottom - top);
        }
        if (!box.Contains(pointerX, pointerY)) return System.Drawing.RectangleF.Empty;
        if (!elRectsByPlacement.TryGetValue(index, out var rects) || rects.Count == 0)
        {
            // 未声明元素（1 格 1 元素退化）：整个合并矩形就是唯一元素。
            return box;
        }
        // 只认「声明为交互」的元素：指针落在纯展示元素上不画高光。
        for (int i = rects.Count - 1; i >= 0; i--)
        {
            var (r, interactive, _, _) = rects[i];
            if (!interactive || r.Width <= 0.5f || r.Height <= 0.5f) continue;
            if (r.Contains(pointerX, pointerY))
            {
                elIndex = i;
                return r;
            }
        }
        return System.Drawing.RectangleF.Empty;
    }




    /// <summary>托盘帧绘制上下文：承载滚动条与外延按钮反馈命令的配色/指针上下文。</summary>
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

    /// <summary>
    /// 背景包图层：仅在面板矩形内绘制并按与面板相同的圆角路径裁剪；
    /// 支持 cover / contain / stretch / tile 与九宫格对齐，opacity 控制图片不透明度，dim 叠面板基底色遮罩。
    /// 位图未注入时静默跳过（保持纯 Liquid Glass 面板，不崩不阻断）。
    /// </summary>
    private bool TryGetSceneBackground(WidgetScene s, out WidgetBackgroundSpec? bg, out ID2D1Bitmap1? bmp)
    {
        bg = s.Background;
        bmp = null;
        if (bg == null || string.IsNullOrEmpty(bg.Key)) return false;
        if (Math.Clamp(bg.Opacity, 0f, 1f) <= 0.001f) return false;
        if (!_bitmaps.TryGetValue(bg.Key, out bmp) || bmp == null) return false;
        return true;
    }

    private void DrawSceneBackground(ID2D1DeviceContext dc, System.Drawing.RectangleF panelRect, float radius, WidgetScene s,
        WidgetBackgroundSpec bg, ID2D1Bitmap1 bmp, float opacity)
    {
        float pw = panelRect.Width, ph = panelRect.Height;
        if (pw <= 2f || ph <= 2f) return;

        var rr = new RoundedRectangle(panelRect, Math.Max(1f, radius), Math.Max(1f, radius));
        ID2D1RoundedRectangleGeometry? mask = null;
        try
        {
            float r = Math.Max(1f, radius);
            if (_bgMask == null || _bgMaskKey != (panelRect.X, panelRect.Y, pw, ph, r))
            {
                _bgMask?.Dispose();
                _bgMask = _pool.D2DFactory.CreateRoundedRectangleGeometry(rr);
                _bgMaskKey = (panelRect.X, panelRect.Y, pw, ph, r);
            }
            mask = _bgMask;
        }
        catch
        {
            mask = null;
        }

        if (opacity > 0.001f && mask != null)
        {
            try
            {
                _bgLayer ??= dc.CreateLayer();
                var lp = new LayerParameters
                {
                    ContentBounds = new Vortice.RawRectF(panelRect.X, panelRect.Y, panelRect.Right, panelRect.Bottom),
                    GeometricMask = mask,
                    MaskAntialiasMode = AntialiasMode.PerPrimitive,
                    MaskTransform = Matrix3x2.Identity,
                    Opacity = 1f,
                };
                dc.PushLayer(lp, _bgLayer);
                try
                {
                    DrawBackgroundBitmap(dc, bmp, panelRect, bg, opacity);
                }
                finally
                {
                    dc.PopLayer();
                }
            }
            catch
            {
                // 背景绘制失败不影响内容层
            }
        }

        // 遮罩：在背景图之上叠当前深浅色面板基底色，透明度 = dim，保证文字与图标可读性。
        float dim = Math.Clamp(bg.Dim, 0f, 1f);
        if (dim > 0.001f)
        {
            byte a = (byte)Math.Clamp((int)Math.Round(dim * 255f), 0, 255);
            var scrim = s.IsLight ? Fluent2.C(255, 255, 255, a) : Fluent2.C(36, 40, 54, a);
            dc.FillRoundedRectangle(rr, Brush(dc, scrim));
        }
    }

    private static void AlignFactor(string? align, out float ax, out float ay)
    {
        ax = 0.5f;
        ay = 0.5f;
        switch ((align ?? "center").Trim().ToLowerInvariant())
        {
            case "top-left": ax = 0f; ay = 0f; break;
            case "top": ax = 0.5f; ay = 0f; break;
            case "top-right": ax = 1f; ay = 0f; break;
            case "left": ax = 0f; ay = 0.5f; break;
            case "right": ax = 1f; ay = 0.5f; break;
            case "bottom-left": ax = 0f; ay = 1f; break;
            case "bottom": ax = 0.5f; ay = 1f; break;
            case "bottom-right": ax = 1f; ay = 1f; break;
        }
    }

    private static void DrawBackgroundBitmap(ID2D1DeviceContext dc, ID2D1Bitmap1 bmp,
        System.Drawing.RectangleF pr, WidgetBackgroundSpec bg, float opacity)
    {
        float pw = pr.Width, ph = pr.Height;
        float bw = Math.Max(1f, bmp.Size.Width), bh = Math.Max(1f, bmp.Size.Height);
        var full = new Rect(0f, 0f, bw, bh);
        AlignFactor(bg.Align, out float ax, out float ay);
        switch ((bg.Fit ?? "cover").Trim().ToLowerInvariant())
        {
            case "stretch":
                dc.DrawBitmap(bmp, new Rect(pr.X, pr.Y, pw, ph), opacity, BmpInterp.Linear, full);
                break;
            case "contain":
            {
                float fs = Math.Min(pw / bw, ph / bh);
                float dw = bw * fs, dh = bh * fs;
                dc.DrawBitmap(bmp, new Rect(pr.X + (pw - dw) * ax, pr.Y + (ph - dh) * ay, dw, dh),
                    opacity, BmpInterp.Linear, full);
                break;
            }
            case "tile":
            {
                float startX = pw >= bw ? pr.X + (pw - bw) * ax : pr.X + ((pw - bw) * ax % bw + bw) % bw;
                float startY = ph >= bh ? pr.Y + (ph - bh) * ay : pr.Y + ((ph - bh) * ay % bh + bh) % bh;
                for (float y = startY; y < pr.Bottom; y += bh)
                    for (float x = startX; x < pr.Right; x += bw)
                        dc.DrawBitmap(bmp, new Rect(x, y, bw, bh), opacity, BmpInterp.Linear, full);
                break;
            }
            default: // cover：按比例铺满并裁剪溢出（由圆角图层裁剪）
            {
                float fs = Math.Max(pw / bw, ph / bh);
                float dw = bw * fs, dh = bh * fs;
                dc.DrawBitmap(bmp, new Rect(pr.X + (pw - dw) * ax, pr.Y + (ph - dh) * ay, dw, dh),
                    opacity, BmpInterp.Linear, full);
                break;
            }
        }
    }

    public void Draw(WidgetScene s)
    {
        var frameWatch = Stopwatch.StartNew();
        EnsureTextFormats(s.Scale, s.IconSize);
        var dc = _dc;
        float scale = Math.Max(0.5f, s.Scale);
        _previewScale = Math.Clamp(s.PreviewFontScale, 0.5f, 2.2f);
        RenderFrame.Begin(_surface, _display);

        float w = s.Width, h = s.Height;
        // 局部窗口：交换链铺满窗口客户区（托盘尺寸 + TrayPad 留白）；托盘在其中的原点 = FrameLeft/FrameTop。
        // 面板、外延 chrome、内容网格、tooltip 全部相对该原点绘制；屏幕位置由窗口本身承担。
        float ox = s.ElementLeft;
        float oy = s.ElementTop;
        float radius = Fluent2.CornerPanel * scale;
        var panelRect = new System.Drawing.RectangleF(ox + 0.5f * scale, oy + 0.5f * scale,
            Math.Max(1f, w - 1f * scale), Math.Max(1f, h - 1f * scale));

        // 自绘 Liquid Glass 面板：纯色 90% 基底 + 同一路径的灰色 1px 细边框（静态、不随光标）。
        // 面板内不叠任何白光层；白光只作用于悬浮单元格与有交互的按钮。
        // 背景包图层夹在基底与描边之间（同一圆角路径裁剪，不改变窗口区域/命中）。
        // 背景不透明度 p 决定面板内「图片 : 基底色」的配比，同时保持面板整体不透明度不高于原基底：
        // 以 A = 面板基底 alpha，先画 alpha = (A - p) / (1 - p) 的基底、再画 alpha = p 的背景图，
        // 合成后整体 alpha 恰为 A（p ≤ A；托盘 A≈0.902，即背景自身仍保留约 10% 桌面透视）；
        // p > A 时基底退让为 0，整体 alpha = p，直到 p = 1 得到完全不透明面板；对话框 A = 1 仍完全不透明。
        // NoPanel：透明背景清单（如组件管理），不绘制面板与边框。
        if (!s.NoPanel)
        {
            byte alpha = s.PanelAlpha > 0 ? s.PanelAlpha : LiquidGlass.PanelAlpha;
            if (TryGetSceneBackground(s, out var bgSpec, out var bgBmp))
            {
                float panelAlpha = alpha / 255f;
                float p = Math.Clamp(bgSpec!.Opacity, 0f, 1f);
                float baseAlpha = p >= 0.999f ? 0f : Math.Clamp((panelAlpha - p) / (1f - p), 0f, 1f);
                LiquidGlass.DrawPanelBase(dc, panelRect, radius, s.IsLight, (byte)Math.Round(baseAlpha * 255f));
                DrawSceneBackground(dc, panelRect, radius, s, bgSpec, bgBmp!, p);
            }
            else
            {
                LiquidGlass.DrawPanelBase(dc, panelRect, radius, s.IsLight, alpha);
            }
            LiquidGlass.DrawPanelStroke(dc, panelRect, radius, s.IsLight);
        }

        Color4 textColor = Fluent2.TextPrimary(s.IsLight);
        var textBrush = Brush(dc, textColor);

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
        if (gridW > 1f && gridH > 1f)
        {
            // 功能区标准单元格网格：托盘只显示整数行列的标准单元格（严格对齐桌面网格，随桌面网格度量实时重算），
            // 每个元素只在其所占单元格矩形内定位与裁剪（九宫格锚点 + 尺寸适配 + 逐格裁剪），图标与文本不再探出或裁切。
            // 显示区裁剪覆盖连续显示区（不裁切画布）：格数固定、格子尺寸 = 桌面标准格，
            // 新长出的空白区落在被拖的左/上侧，已有元素由铺格原点锚定。
            float clipW = gridW, clipH = gridH;
            // 悬浮反馈覆盖层：lens 状态在裁剪内采集，但白光层与描边在 PopAxisAlignedClip 之后
            // 作为独立覆盖层绘制，避免高亮框被功能区显示区边缘裁切（z-order 仍在内容之上）。
            var lenses = new List<(System.Drawing.RectangleF Rect, float Strength)>();
            float cellRadius = 8f * scale;
            dc.PushAxisAlignedClip(new Vortice.RawRectF(dLeft, dTop, dLeft + clipW, dTop + clipH), AntialiasMode.Aliased);

            if (total > 0)
            {
                var grid = s.EnsureGrid();
                var loadingBrush = Brush(dc, s.IsLight ? Fluent2.C(0, 0, 0, 16) : Fluent2.C(255, 255, 255, 20));
                var subBrush = Brush(dc, Fluent2.TextSecondary(s.IsLight));

                float subH = 10.5f * scale * 1.35f;
                float barH = 4f * scale;
                float padX = 2f * scale;
                float padY = 1.5f * scale;

                // 悬浮 / 拖动落点：白光层（内容之下）与 clear glass lens 描边（内容之上）共用
                // 同一组透镜状态（按元素矩形计算，见下方循环），保证两者矩形、圆角与渐入渐出完全同步。
                bool dragging = s.DragFromIndex >= 0;
                int outline = dragging ? s.DragToIndex : s.HoverIndex;
                // 可编辑文本区（如便签）：整块功能区只有输入光标反馈，不出现高光框/玻璃透镜。
                // 悬停/拖动落点目标元素矩形：由内容循环按「元素占位」填充后统一取透镜状态。
                var lensTargets = new Dictionary<int, System.Drawing.RectangleF>();
                // 每个条目内各元素矩形（按声明顺序）+ 是否交互与命令，用于把指针映射到「声明为交互的元素」上。
                _elRects = new Dictionary<int, List<(System.Drawing.RectangleF Rect, bool Interactive, string CommandId, int ElIndex)>>();

                // 规范 v2.1：元素层绘制的唯一实现。1 格 1 元素时传入的矩形 == 合并矩形，视觉零回归。
                // 元素可自带内容（文本/副文本/图标/数值/动画），未声明的维度沿用所在条目。
                void DrawElement(WidgetSceneItem item, WidgetSceneElement el, float itemX, float itemY, float itemW, float itemH,
                    int itemIndex, int elIndex)
                {
                    // 元素级变换（R2）：绕轴心缩放/旋转 + 位移 + 不透明度；无变换时零开销直通。
                    bool hasMatrix = el.HasTransform && (Math.Abs(el.RuntimeRotate) > 0.001f
                        || Math.Abs(el.RuntimeScale - 1f) > 0.001f
                        || Math.Abs(el.RuntimeTranslateX) > 0.001f
                        || Math.Abs(el.RuntimeTranslateY) > 0.001f);
                    float layerOpacity = el.HasTransform ? Math.Clamp(el.RuntimeOpacity, 0f, 1f) : 1f;
                    if (!hasMatrix && layerOpacity >= 0.999f)
                    {
                        DrawElementCore(item, el, itemX, itemY, itemW, itemH, itemIndex, elIndex);
                        return;
                    }
                    var savedTransform = dc.Transform;
                    if (hasMatrix)
                    {
                        float px = itemX + el.PivotX * itemW, py = itemY + el.PivotY * itemH;
                        var m = Matrix3x2.CreateTranslation(-px, -py);
                        if (Math.Abs(el.RuntimeScale - 1f) > 0.0001f) m = Matrix3x2.Multiply(m, Matrix3x2.CreateScale(el.RuntimeScale));
                        if (Math.Abs(el.RuntimeRotate) > 0.0001f) m = Matrix3x2.Multiply(m, Matrix3x2.CreateRotation(el.RuntimeRotate * MathF.PI / 180f));
                        m = Matrix3x2.Multiply(m, Matrix3x2.CreateTranslation(px + el.RuntimeTranslateX, py + el.RuntimeTranslateY));
                        dc.Transform = Matrix3x2.Multiply(m, savedTransform);
                    }
                    bool layerPushed = false;
                    if (layerOpacity < 0.999f)
                    {
                        try
                        {
                            _elementLayer ??= dc.CreateLayer();
                            var lp = new LayerParameters
                            {
                                ContentBounds = new Vortice.RawRectF(-100000f, -100000f, 100000f, 100000f),
                                GeometricMask = null,
                                MaskAntialiasMode = AntialiasMode.PerPrimitive,
                                MaskTransform = Matrix3x2.Identity,
                                Opacity = layerOpacity,
                            };
                            dc.PushLayer(lp, _elementLayer);
                            layerPushed = true;
                        }
                        catch
                        {
                            layerPushed = false;
                        }
                    }
                    try
                    {
                        DrawElementCore(item, el, itemX, itemY, itemW, itemH, itemIndex, elIndex);
                    }
                    finally
                    {
                        if (layerPushed) dc.PopLayer();
                        dc.Transform = savedTransform;
                    }
                }
                void DrawElementCore(WidgetSceneItem item, WidgetSceneElement el, float itemX, float itemY, float itemW, float itemH,
                    int itemIndex, int elIndex)
                {
                    // 序列帧（R3）与矢量图元（R3）：不继承条目文本/图标语义内容。
                    if (el.IsSprite)
                    {
                        DrawSprite(dc, el, itemX, itemY, itemW, itemH, s);
                        return;
                    }
                    if (el.IsShape)
                    {
                        DrawShape(dc, el, itemX, itemY, itemW, itemH, s, scale);
                        return;
                    }
                    // 图片元素（R1）：按资源位图缓存键绘制包内图片（contain / cover / stretch），不继承条目语义内容。
                    if (el.IsImage)
                    {
                        dc.PushAxisAlignedClip(new Vortice.RawRectF(itemX, itemY, itemX + itemW, itemY + itemH), AntialiasMode.Aliased);
                        if (!string.IsNullOrEmpty(el.AssetKey) && _bitmaps.TryGetValue(el.AssetKey, out var abmp))
                        {
                            float bw = abmp.Size.Width, bh = abmp.Size.Height;
                            if (bw > 0.5f && bh > 0.5f && itemW > 0.5f && itemH > 0.5f)
                            {
                                float alpha = Math.Clamp(el.Opacity * (el.HasTransform ? el.RuntimeOpacity : 1f), 0f, 1f);
                                if (el.Fit == "stretch")
                                {
                                    dc.DrawBitmap(abmp, new Rect(itemX, itemY, itemW, itemH), alpha,
                                        BmpInterp.Linear, new Rect(0f, 0f, bw, bh));
                                }
                                else if (el.Fit == "cover")
                                {
                                    float fs = Math.Max(itemW / bw, itemH / bh);
                                    float sw = itemW / fs, sh = itemH / fs;
                                    dc.DrawBitmap(abmp, new Rect(itemX, itemY, itemW, itemH), alpha,
                                        BmpInterp.Linear, new Rect((bw - sw) / 2f, (bh - sh) / 2f, sw, sh));
                                }
                                else
                                {
                                    float fs = Math.Min(itemW / bw, itemH / bh);
                                    float dw = bw * fs, dh = bh * fs;
                                    dc.DrawBitmap(abmp,
                                        new Rect(itemX + (itemW - dw) / 2f, itemY + (itemH - dh) / 2f, dw, dh),
                                        alpha, BmpInterp.Linear, new Rect(0f, 0f, bw, bh));
                                }
                            }
                        }
                        dc.PopAxisAlignedClip();
                        return;
                    }
                    // 清单行：插件只声明固定高度（字号倍数）与内容，宿主按声明顺序紧挨排列并垂直居中文本。
                    if (el.ListRowHeight > 0f)
                    {
                        DrawListRow(dc, el, itemX, itemY, itemW, itemH, scale, textBrush,
                            s.IsLight, s.AccentR, s.AccentG, s.AccentB);
                        return;
                    }
                    // 元素是有自己内容的视觉单元：封面元素只画封面，信息元素只画自己的文本/进度条。
                    // 二者互不继承对方内容（信息区不再把条目封面再画一遍；封面也不带标题/作者）。
                    string elAnim = el.AnimId >= 0 ? el.Anim : item.Anim;
                    int elAnimId = el.AnimId >= 0 ? el.AnimId : item.AnimId;
                    bool isCover = elAnim == AnimType.Rotate;
                    bool iconOnly = el.IconOnly;
                    string elName = iconOnly || isCover ? "" : (el.Text.Length > 0 ? el.Text : item.Name);
                    // 常驻后缀（如「分钟」）：属值字段的独立文本字段，以最具体的声明优先（元素 > 条目）。
                    string elUnit = iconOnly || isCover ? "" : (el.ValueSuffix.Length > 0 ? el.ValueSuffix : item.ValueSuffix);
                    string elSubText = iconOnly || isCover ? "" : (el.SubText.Length > 0 ? el.SubText : item.SubText);
                    string elSub = elSubText;
                    string elIcon = iconOnly ? el.Icon : (isCover ? el.Icon : (el.Icon.Length > 0 ? el.Icon : item.IconKey));
                    double elValue = iconOnly || isCover ? -1 : (el.Value >= 0 ? el.Value : item.Value);
                    bool hasSub = elSub.Length > 0;
                    bool hasValue = elValue >= 0;
                    // 通用控件语义（框架中立）：toggle / button / status，按控件外观绘制在元素矩形内。
                    string control = (el.Control ?? "").Trim().ToLowerInvariant();
                    if (control.Length > 0)
                    {
                        DrawGenericControl(dc, s, el, control, itemX, itemY, itemW, itemH,
                            textBrush, scale, itemIndex, elIndex);
                        return;
                    }
                    if (isCover)
                    {
                        // 封面元素：按所在区域内的最大正方形居中绘制，不带任何标题/副文本/进度条。
                        float side = Math.Min(itemW, itemH) * 0.9f;
                        float vx = itemX + (itemW - side) / 2f;
                        float vy = itemY + (itemH - side) / 2f;
                        dc.PushAxisAlignedClip(new Vortice.RawRectF(itemX, itemY, itemX + itemW, itemY + itemH), AntialiasMode.Aliased);
                        if (side > 0.5f)
                            DrawDisc(dc, s, item, elAnim, elAnimId, elIcon, vx, vy, side, textBrush, scale);
                        dc.PopAxisAlignedClip();
                        return;
                    }
                    if (iconOnly)
                    {
                        // 纯图标浮层元素（v2.5）：不套用「图标 + 一行文本」的 FitCellContent，
                        // 否则预留的文本行高会把小浮层（如 0.17×0.24 格）的图标压到约 11px 而不可见。
                        // 图标按元素矩形短边自适应居中，配通用半透明圆形底衬保证叠在封面/文字上也清晰。
                        float side = Math.Min(itemW, itemH);
                        float ix = itemX + (itemW - side) / 2f;
                        float iy = itemY + (itemH - side) / 2f;
                        dc.PushAxisAlignedClip(new Vortice.RawRectF(itemX, itemY, itemX + itemW, itemY + itemH), AntialiasMode.Aliased);
                        if (side > 2f && !string.IsNullOrEmpty(elIcon))
                        {
                            // 原色应用标识直接铺满方形，不套单色图标的圆形白底衬
                            if (!IconTints.IsColorIcon(elIcon))
                            {
                                var center = new System.Numerics.Vector2(ix + side / 2f, iy + side / 2f);
                                var circle = new Ellipse(center, side / 2f, side / 2f);
                                var bg = Brush(dc, Fluent2.C(255, 255, 255, (byte)(s.IsLight ? 215 : 55)));
                                var rim = Brush(dc, Fluent2.C(0, 0, 0, (byte)(s.IsLight ? 28 : 65)));
                                dc.FillEllipse(circle, bg);
                                dc.DrawEllipse(circle, rim, 1f);
                            }
                            DrawIcon(dc, elIcon, new Rect(ix, iy, side, side),
                                IconTints.ForAlias(elIcon, IconTints.Primary(s.IsLight)), s.IsLight);
                        }
                        dc.PopAxisAlignedClip();
                        return;
                    }
                    // 可编辑元素使用统一内边距：整块纸面无可见边框/高光，文字与点击光标共用缩进基准。
                    float elPadX = padX;
                    float elFontScale = PreviewFs(el.FontScale > 0f ? Math.Clamp(el.FontScale, 0.5f, 3f) : 1f);
                    string elAnchor = !string.IsNullOrWhiteSpace(el.CellAnchor)
                        ? el.CellAnchor : (item.CellAnchor ?? WidgetLayoutSpec.DefaultCellAnchor);
                    var (elAnchorH, _) = WidgetGridLayout.ParseAnchor(elAnchor);
                    bool leftAlign = elAnchorH == 0;
                    IDWriteTextFormat nameFmt = GetScaledTextFormat(elFontScale, scale, center: !leftAlign, caption: false);
                    bool nameCenter = !leftAlign;
                    float elLineH = lineH * elFontScale;
                    float elSubH = subH * elFontScale;
                    // 元素内容宽度比例（0..1，默认 1）：组件可声明把文本/进度条收窄到自身单元格宽度的指定比例并居中，
                    // 不改变元素占位与命中区。补足 padX*2 使最终内容框 boxW == itemW * ratio。
                    float widthRatio = el.ContentWidthRatio > 0f ? Math.Clamp(el.ContentWidthRatio, 0.1f, 1f) : 1f;
                    float innerW = Math.Max(1f, itemW * widthRatio + (widthRatio < 1f ? elPadX * 2f : 0f));
                    float innerX = itemX + (itemW - innerW) / 2f;
                    float innerH = Math.Max(1f, itemH - padY * 2f);
                    // 项目内容 = 图标 + 名称 + 可选副文本/进度条：按所占单元格实际大小适配（必要时缩小图标），
                    // 内容框再按插件声明的 cellAnchor 九宫格锚点放入单元格，保证不越出单元格。
                    float measuredTextH = MeasureLabelHeight(elName, Math.Max(1f, innerW - elPadX * 2f), elFontScale, nameCenter);
                    // 圆形封面以所占单元格矩形为准（随桌面格尺寸/跨格数变化），普通条目仍用桌面图标尺寸。
                    float preferredIcon = elAnim == AnimType.Rotate ? Math.Min(itemW, itemH) * 0.9f : iconSize;
                    // 元素是否有图标：显式声明了图标 / 条目自带图标资源（Shell 图标位图、真实 target、
                    // 图标别名）/ 圆形封面，都预留图标盒；纯文本元素（如媒体控制信息区）不占图标盒、
                    // 也不画灰色占位块。
                    // 注意：文件夹类条目的图标来自 Shell 图标位图（_bitmaps[item.Path]）——位图异步加载，
                    // 首帧往往还没到位；条目本身也不声明 Icon/IconKey。所以这里以「条目有 target」
                    // 作为「有图标」的稳定依据（不含位图），避免首帧无图标占位、位图到位后才跳变。
                    bool hasIcon = isCover
                        || !string.IsNullOrEmpty(el.Icon)
                        || (!string.IsNullOrEmpty(item.IconKey) && !item.Iconless)
                        || item.HasTarget;
                    var fit = WidgetGridLayout.FitCellContent(
                        innerW, innerH, preferredIcon, scale, measuredTextH, hasSub, hasValue, elPadX, hasIcon, elFontScale);
                    // 内容框宽度：多行/含副文本/进度条时占满可用宽度；单行短文本收紧到内容实际宽度，
                    // 使 cellAnchor 的水平方向（left/center/right）真正影响内容块在单元格内的位置。
                    float boxW = Math.Max(1f, fit.BoxWidth);
                    if (!hasSub && !hasValue && measuredTextH <= elLineH * 1.25f && nameFmt != null)
                    {
                        float naturalTextW = MeasureTextWidth(elName, nameFmt);
                        float iconReserve = hasIcon ? Math.Min(iconSize, boxW) : 0f;
                        float desiredW = Math.Max(iconReserve, naturalTextW + 4f * scale);
                        boxW = Math.Clamp(desiredW, Math.Min(boxW, iconReserve), boxW);
                    }
                    // 锚点语义（规范 v2.1）：九宫格锚点同时决定水平与垂直定位，内容框在单元格内按声明放置。
                    var (contentX, contentY) = WidgetGridLayout.PlaceContent(
                        innerX, itemY, innerW, itemH, boxW, fit.ContentHeight, elAnchor, elPadX, padY);
                    float iconDraw = hasIcon ? fit.IconSize : 0f;
                    // 无图标元素：直接从内容框顶部起排文字/进度条（媒体控制信息区上移）。
                    float labelTop = contentY + iconDraw + (hasIcon ? fit.GapY : 0f);
                    float labelH = fit.LabelHeight;

                    // 整项绘制裁到所占单元格内，避免任何溢出；悬浮高光已在循环前按整格绘制在内容下方
                    dc.PushAxisAlignedClip(new Vortice.RawRectF(itemX, itemY, itemX + itemW, itemY + itemH), AntialiasMode.Aliased);

                    float iconLeft = contentX + (boxW - iconDraw) / 2f;
                    if (elAnim == AnimType.Rotate && iconDraw > 0.5f)
                    {
                        DrawDisc(dc, s, item, elAnim, elAnimId, elIcon, iconLeft, contentY, iconDraw, textBrush, scale);
                    }
                    else if (iconDraw > 0.5f)
                    {
                        // 条目位图（_bitmaps[item.Path]）供「有自己图标资源」的条目使用：
                        //   ① 文件夹/文件的 Shell 图标（条目 Iconless=false 且无 IconKey）；
                        //   ② 封面（只属于带 rotate 动画的封面元素，避免信息元素继承 CoverPath 再画一遍）。
                        // 普通元素若把封面位图再画一遍会重复，所以封面位图只给封面元素；
                        // 而普通图标位图（Shell 图标）只给非封面元素——两者互斥。
                        bool isCoverElement = elAnim == AnimType.Rotate;
                        bool useCoverBitmap = isCoverElement;
                        bool useShellIconBitmap = !isCoverElement && item.Path.Length > 0 && !item.Iconless
                            && string.IsNullOrEmpty(elIcon);
                        if ((useCoverBitmap || useShellIconBitmap)
                            && item.Path.Length > 0 && _bitmaps.TryGetValue(item.Path, out var bmp))
                        {
                            // 原比例（contain）居中绘制：不把任意长宽比的 Shell 缩略图拉伸成正方形，
                            // 与文件资源管理器的缩略图显示保持一致；正方形图标下与填充效果等价。
                            float bw = Math.Max(1f, bmp.Size.Width), bh = Math.Max(1f, bmp.Size.Height);
                            float fitScale = Math.Min(iconDraw / bw, iconDraw / bh);
                            float drawW = bw * fitScale, drawH = bh * fitScale;
                            float drawX = iconLeft + (iconDraw - drawW) / 2f;
                            float drawY = contentY + (iconDraw - drawH) / 2f;
                            dc.DrawBitmap(bmp, new Rect(drawX, drawY, drawW, drawH), 1f, BmpInterp.Linear, new Rect(0, 0, bw, bh));
                        }
                        else if (!string.IsNullOrEmpty(elIcon))
                        {
                            // 图标别名 → 图标资源位图（内置图标包或包 icons 映射）；着色为当前文本色。
                            var iconRect = new Rect(iconLeft, contentY, iconDraw, iconDraw);
                            uint tint = IconTints.Primary(s.IsLight);
                            if (s.IconBadges.TryGetValue(elIcon, out var badge) && !string.IsNullOrEmpty(badge.Text))
                            {
                                DrawIcon(dc, string.IsNullOrEmpty(badge.Icon) ? elIcon : badge.Icon, iconRect, tint, s.IsLight);
                                if (_iconBadgeFormat != null) dc.DrawText(badge.Text, _iconBadgeFormat, iconRect, textBrush);
                            }
                            else
                            {
                                DrawIcon(dc, elIcon, iconRect, tint, s.IsLight);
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
                        float nameH = extraH > 0f ? Math.Min(labelH, elLineH * 1.32f) : labelH;
                        // 文本布局框均裁剪在自身行框内，长文件名不会压到副文本/进度条
                        dc.PushAxisAlignedClip(new Vortice.RawRectF(contentX, labelTop, contentX + boxW, labelTop + Math.Max(1f, nameH)), AntialiasMode.Aliased);
                        DrawItemText(dc, item, el, elName, nameFmt!, contentX, labelTop, boxW, Math.Max(1f, nameH), textBrush, s, scale);
                        dc.PopAxisAlignedClip();

                        float labelBottom = labelTop + labelH;
                        float extraTop = labelTop + nameH;
                        if (hasSub && _subFormat != null && extraTop + 1f < labelBottom)
                        {
                            var subFmt = GetScaledTextFormat(elFontScale, scale, center: !leftAlign, caption: true);
                            float subLineH = Math.Min(elSubH, Math.Max(1f, labelBottom - extraTop));
                            dc.PushAxisAlignedClip(new Vortice.RawRectF(contentX, extraTop, contentX + boxW, extraTop + subLineH), AntialiasMode.Aliased);
                            // 数值字段 + 常驻单位字段：同一行内拼接（数值居中、单位紧随其后），插件只维护纯数值。
                            if (elUnit.Length > 0 && elSubText.Length > 0)
                            {
                                float numW = MeasureTextWidth(elSubText, subFmt);
                                float unitW = MeasureTextWidth(elUnit, subFmt);
                                float totalW = numW + unitW + 2f * scale;
                                float startX = contentX + Math.Max(0f, (boxW - totalW) / 2f);
                                DrawItemText(dc, item, el, elSubText, subFmt, startX, extraTop, numW + 1f * scale, subLineH, subBrush, s, scale);
                                DrawItemText(dc, item, el, elUnit, subFmt, startX + numW + 2f * scale, extraTop, Math.Max(1f, unitW + 2f * scale), subLineH, subBrush, s, scale);
                            }
                            else
                            {
                                DrawItemText(dc, item, el, elSub, subFmt, contentX, extraTop, boxW, subLineH, subBrush, s, scale);
                            }
                            dc.PopAxisAlignedClip();
                            extraTop += elSubH;
                        }
                        if (hasValue && extraTop + barH <= labelBottom + 1f)
                        {
                            // 声明了内容宽度比例时进度条与文本同宽（精确占单元格宽度的 ratio）；
                            // 默认仍保留两侧 4px 内缩。
                            float barW = Math.Max(1f, widthRatio < 1f ? boxW : boxW - 8f * scale);
                            float barX = contentX + (boxW - barW) / 2f;
                            float barY = Math.Min(extraTop + 2f * scale, Math.Max(labelTop, labelBottom - barH));
                            var barTrack = Brush(dc, Fluent2.ControlTrack(s.IsLight));
                            var barFill = Brush(dc, Fluent2.C(s.AccentR, s.AccentG, s.AccentB));
                            var trackRect = new System.Drawing.RectangleF(barX, barY, barW, barH);
                            dc.FillRoundedRectangle(new RoundedRectangle(trackRect, barH / 2f, barH / 2f), barTrack);
                            float t = Math.Clamp((float)elValue, 0f, 1f);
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
                // 未声明 elements 时退化为 1 格 1 元素占满合并矩形。
                for (int i = 0; i < grid.Placements.Count && i < total; i++)
                {
                    var placement = grid.Placements[i];
                    var item = s.Items[placement.Index];
                    // 内容条目登记进帧表：矩形与 WidgetWindow.HitTestItem 同源（WidgetGridLayout.RectOf，
                    // 画布坐标）；外部组件纯展示项（无 target 且无命令）标记不可交互，命中口径一致。
                    // 条目矩形按网格落位（列偏移/跨格宽高保持不变）：内容滚动（整页/逐格）只平移纵向绘制位置
                    // （见下方元素定位）；普通网格滚动（托盘，无 ContentScroll/ItemScrolls）时条目矩形本身
                    // 随全局 ScrollOffset 整体位移。不能把条目矩形覆盖成整块显示区，否则多栏条目会重叠。
                    bool itemContentScroll = s.ContentScroll || s.ItemScrolls.ContainsKey(placement.Index);
                    var (rx, ry, rw, rh) = WidgetGridLayout.RectOf(placement, cellW, cellH, pLeft, pTop,
                        itemContentScroll ? 0f : s.ScrollOffset);
                    // 条目可交互：非外部组件；或有 target / 条目命令；或声明了带命令的元素（元素级交互，
                    // 如组件管理的开关/增加托盘/关闭按钮——条目本身无命令但元素有）。
                    bool interactive = !s.IsExternal || item.HasTarget || !string.IsNullOrWhiteSpace(item.CommandId)
                        || HasElementCommand(item.Elements);
                    _display.Add(DisplayIds.TrayItemBase + placement.Index, DisplayEntryKind.TrayItem,
                        new System.Drawing.RectangleF(rx, ry, rw, rh),
                        $"tray:item:{placement.Index}",
                        new DisplayEntryState(s.HoverIndex == placement.Index, false, interactive),
                        placement.Index, item.CommandId.Length > 0 ? item.CommandId : null);
                    var elements = item.Elements is { Count: > 0 } es ? es : SingleElement;
                    // 功能区滚动：内容在显示区内平移（裁到显示区矩形）。
                    // - 整页滚动（s.ContentScroll）：组件声明 ScrollMode=content 时全部条目随全局 ScrollOffset 平移；
                    // - 逐格滚动（s.ItemScrolls）：仅内容超出所占单元格上限的条目使用自身偏移并裁剪；
                    // - 普通网格（托盘，1×1 条目）：走条目网格滚动，元素纵向整体随 s.ScrollOffset 平移
                    //   （条目矩形本身按网格落位 + 全局偏移，元素相对条目坐标不再被夹回条目高度）。
                    bool hasItemScroll = s.ItemScrolls.TryGetValue(placement.Index, out var itemScrollState);
                    bool contentScroll = s.ContentScroll || hasItemScroll;
                    float itemScroll = s.ContentScroll
                        ? s.ScrollOffset
                        : (hasItemScroll ? itemScrollState!.Offset : 0f);
                    float listCursorY = contentScroll ? -itemScroll : 0f;
                    for (int elIndex = 0; elIndex < elements.Count; elIndex++)
                    {
                        var el = elements[elIndex];
                        // 元素矩形：清单行由宿主按「固定高度 = ListRowHeight × 字号 X」从条目顶部
                        // 紧挨自动排列（不读 X/Y/W/H 与格坐标，不依赖宿主格高）；其余保持原占位/坐标口径。
                        float ex, ey, ew, eh;
                        if (el.ListRowHeight > 0f)
                        {
                            float fs = PreviewFs(el.FontScale > 0f ? Math.Clamp(el.FontScale, 0.5f, 3f) : 1f);
                            float declaredH = el.ListRowHeight * Fluent2.FontSizeBody * fs * scale;
                            float rowPadX = InlineEditPad * scale;
                            ex = rx + rowPadX;
                            ew = Math.Max(0f, rw - rowPadX * 2f);
                            // grow 模式按自动换行结果撑高，避免放大字号后换行出的行被单行矩形裁掉；
                            // ellipsis 模式测量返回 0，保持 ListRowHeight 声明的固定行高。
                            float needed = MeasureListRowHeight(el, ew, scale);
                            float rowH = Math.Max(declaredH, needed + 1f * scale);
                            ey = ry + listCursorY;
                            eh = contentScroll ? rowH : Math.Min(rowH, Math.Max(0f, ry + rh - ey));
                            listCursorY += rowH;
                            if (!contentScroll && (eh <= 0.5f || ey + eh > ry + rh + 0.5f)) continue;
                        }
                        else if (el.Col != 0 || el.Row != 0 || el.SpanCols > 0 || el.SpanRows > 0)
                        {
                            int ec = Math.Clamp(placement.Col + el.Col, placement.Col, Math.Max(placement.Col, placement.EndCol - 1));
                            int er = Math.Clamp(placement.Row + el.Row, placement.Row, Math.Max(placement.Row, placement.EndRow - 1));
                            int esw = Math.Clamp(el.SpanCols <= 0 ? 1 : el.SpanCols, 1, Math.Max(1, placement.EndCol - ec));
                            int esr = Math.Clamp(el.SpanRows <= 0 ? 1 : el.SpanRows, 1, Math.Max(1, placement.EndRow - er));
                            var (erx, ery, erw, erh) = WidgetGridLayout.RectOf(
                                new WidgetGridPlacement(placement.Index, ec, er, esw, esr),
                                cellW, cellH, pLeft, pTop, contentScroll ? 0f : s.ScrollOffset);
                            ex = erx; ey = ery; ew = erw; eh = erh;
                        }
                        else if (contentScroll)
                        {
                    // 内容滚动：相对元素坐标以本条目所占格合并矩形为基准（xy 不随滚动变化），
                    // 纵向随「本条目滚动偏移」平移；超出条目显示上限（单元格）的部分由条目裁剪。
                            float scrollY = itemScroll;
                            float contentH = s.ItemScrolls.TryGetValue(placement.Index, out var cs) ? cs.ContentHeight : s.ContentHeight;
                            float uX = el.Fractional ? el.X * rw : el.PhysicalPx ? el.X : el.X * scale;
                            float uY = el.Fractional ? el.Y * rh : el.PhysicalPx ? el.Y : el.Y * scale;
                            float uW = el.Fractional ? el.W * rw : el.PhysicalPx ? el.W : el.W * scale;
                            float uH = el.Fractional ? el.H * rh : el.PhysicalPx ? el.H : el.H * scale;
                            ex = rx + uX;
                            ey = ry + uY - scrollY;
                            ew = el.W <= 0f ? Math.Max(0f, rx + rw - ex) : uW;
                            eh = el.H <= 0f ? Math.Max(0f, contentH - uY) : uH;
                        }
                        else
                        {
                            float uX = el.Fractional ? el.X * rw : el.PhysicalPx ? el.X : el.X * scale;
                            float uY = el.Fractional ? el.Y * rh : el.PhysicalPx ? el.Y : el.Y * scale;
                            float uW = el.Fractional ? el.W * rw : el.PhysicalPx ? el.W : el.W * scale;
                            float uH = el.Fractional ? el.H * rh : el.PhysicalPx ? el.H : el.H * scale;
                            ex = rx + Math.Clamp(uX, 0f, rw);
                            ey = ry + Math.Clamp(uY, 0f, rh);
                            ew = el.W <= 0f ? Math.Max(0f, rx + rw - ex) : Math.Min(uW, Math.Max(0f, rx + rw - ex));
                            eh = el.H <= 0f ? Math.Max(0f, ry + rh - ey) : Math.Min(uH, Math.Max(0f, ry + rh - ey));
                        }
                        // 显示区已 PushAxisAlignedClip：内容滚动时条目不随滚动位移，清单行按 listCursorY
                        // 在显示区内平移；屏外行直接跳过，可见行保持原始矩形避免文字错位。
                        if (ey + eh <= dTop + 0.5f || ey >= dTop + clipH - 0.5f) continue;
                        if (ex + ew <= dLeft + 0.5f || ex >= dLeft + clipW - 0.5f) continue;
                        // 条目滚动：元素超出本条目所占单元格矩形时裁掉（纵向按单元格显示上限，横向按列区间），
                    // 避免多栏内容互相串画或溢出条目边界。
                        bool itemClip = contentScroll && s.ItemScrolls.ContainsKey(placement.Index);
                        if (itemClip)
                            dc.PushAxisAlignedClip(new Vortice.RawRectF(rx, Math.Max(dTop, ry), rx + rw, Math.Min(dTop + clipH, ry + rh)), AntialiasMode.Aliased);
                        DrawElement(item, el, ex, ey, ew, eh, placement.Index, elIndex);
                        if (itemClip)
                            dc.PopAxisAlignedClip();
                        // 记录本条目内每个元素的矩形（含占位声明）与交互声明，
                        // 供「指针落在哪个（可交互）元素」的悬停高光判定使用。
                        if (!_elRects.TryGetValue(placement.Index, out var rects))
                        {
                            rects = new List<(System.Drawing.RectangleF, bool, string, int)>(elements.Count);
                            _elRects[placement.Index] = rects;
                        }
                        // 元素交互口径：组件在该元素上声明了 CommandId；或单元素条目（1 格 1 元素）
                        // 本身可交互（带 target / Action / CommandId）——后者的可交互区就是整个合并矩形。
                        bool elInteractive = !el.HitDisabled && (!string.IsNullOrWhiteSpace(el.CommandId)
                            || (!s.IsExternal)
                            || (elements.Count == 1
                                && (item.HasTarget || !string.IsNullOrWhiteSpace(item.CommandId)
                                    || !string.IsNullOrWhiteSpace(item.Action))));
                        rects.Add((new System.Drawing.RectangleF(ex, ey, ew, eh), elInteractive, el.CommandId, elIndex));
                    }
                }

                // 悬停/拖动透镜：按「目标元素矩形」计算（跨格条目只描其悬停的那个元素，不再整格描边）。
                // 白光层用未收敛的目标矩形，描边层用收敛后的动画矩形，同一组状态。
                if (outline >= 0 && outline < total && outline < grid.Placements.Count
                    && (!dragging || outline != s.DragFromIndex))
                {
                    var picked = PickElementRect(_elRects, outline, s.PointerX, s.PointerY,
                        grid.Placements[outline], cellW, cellH, pLeft, pTop,
                        s.ItemScrolls.TryGetValue(outline, out var _) ? 0f : s.ScrollOffset, out int elIdx,
                        s.ContentScroll || s.ItemScrolls.ContainsKey(outline), dTop, clipH);
                    if (picked.Width > 0.5f && picked.Height > 0.5f)
                    {
                        var hoveredElements = s.Items[outline].Elements;
                        // 紧挨排列的清单行：竖向零外扩，保留水平收敛与渐入动画但不覆盖相邻行文字。
                        float expandY = elIdx >= 0 && hoveredElements != null && elIdx < hoveredElements.Count
                            && hoveredElements[elIdx].ListRowHeight > 0f ? 0f : 10f;
                        var lens = _display.HoverState($"elem:{outline}:{elIdx}", picked, scale, dragging,
                            lens: true, lensExpandY: expandY);
                        lenses.Add((lens.Rect, lens.Alpha * (dragging ? 1.25f : 1f)));
                    }
                }

            }
            else if (_hintFormat != null)
            {
                var emptyBrush = Brush(dc, s.IsLight ? Fluent2.C(0x5B, 0x5B, 0x5B, 200) : Fluent2.C(0xB0, 0xB0, 0xB0, 200));
                dc.DrawText(s.EmptyText, _hintFormat, new Rect(dLeft + 8f * scale, dTop, Math.Max(1f, gridW - 16f * scale), gridH), emptyBrush);
            }

            dc.PopAxisAlignedClip();

            // ---- 悬浮反馈覆盖层（内容之上、显示区裁剪之外）----
            // 白光层与 clear glass lens 描边在 PopAxisAlignedClip 之后绘制，lens 起始外扩与贴边
            // 描边不再被功能区边缘裁切；仍在内容之上，不遮挡桌面其它区域。
            foreach (var (rect, strength) in lenses)
                GlassLight.DrawSheen(dc, rect, cellRadius, s.IsLight, strength * 0.55f);
            foreach (var (rect, strength) in lenses)
            {
                HoverHighlight.DrawGlassLens(dc, rect, cellRadius,
                    s.PointerX, s.PointerY, s.IsLight, s.AccentR, s.AccentG, s.AccentB,
                    scale, strength);
            }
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

        // ---- 内容帧声明的纵向滚动条（组件管理左右两栏各自的滚动条）----
        // 与外延滚动条同一套外观（轨道 + 滑块），几何来自内容帧、命中与绘制同源登记进帧表。
        if (s.Scrollbars.Count > 0)
        {
            float barW = 4f * scale;
            float hitPad = 5f * scale;
            foreach (var sb in s.Scrollbars)
            {
                float trackH = Math.Max(1f, sb.TrackH);
                float thumbH = Math.Clamp(sb.ThumbH <= 0f ? trackH : sb.ThumbH, 22f * scale, trackH);
                // 非交互滚动条（如设置页按单元格滚动）：只绘制视觉命令、不登记命中条目，避免抢占点击/悬停。
                // 交互式滚动条（如旧版可拖动滚动条）保持登记命中条目。
                bool interactive = sb.Interactive;
                var track = new System.Drawing.RectangleF(sb.TrackX, sb.TrackY, barW, trackH);
                if (interactive)
                    _display.Add(sb.Id, DisplayEntryKind.Scrollbar,
                        new System.Drawing.RectangleF(track.X - hitPad, track.Y, barW + hitPad * 2f, trackH),
                        "content:scrollbar:" + sb.Id);
                _display.AddPaint(new DisplayPaint(DisplayPaintKind.ScrollbarV, track,
                    DisplayLayer.Chrome,
                    sb.Active
                        ? (s.IsLight ? Fluent2.C(0, 0, 0, 34) : Fluent2.C(255, 255, 255, 42))
                        : (s.IsLight ? Fluent2.C(0, 0, 0, 26) : Fluent2.C(255, 255, 255, 30)),
                    sb.Active
                        ? (s.IsLight ? Fluent2.C(0, 0, 0, 150) : Fluent2.C(255, 255, 255, 200))
                        : (s.IsLight ? Fluent2.C(0, 0, 0, 105) : Fluent2.C(255, 255, 255, 155)),
                    barW, thumbH, AlphaScale: Math.Clamp(sb.Opacity, 0f, 1f), Value: Math.Clamp(sb.Value, 0f, 1f)));
            }
        }

        // ---- 外延工具区（8 区模型）：1 左上返回 / 3 右上关闭 / 4 右滚动条 / 6 下边标题 / 7 左下设置 ----
        var iconBrush = Brush(dc, Fluent2.IconDefault(s.IsLight));
        float btnRadius = Fluent2.CornerLarge * scale;

        // 外延按钮交互规则：与 WidgetWindow.FilterChromeButton 严格同源，
        // 无命令的槽位登记为不可交互条目，命中与绘制都不产生反馈。
        bool ChromeButtonEnabled(int id)
        {
            if (id == TrayButton.TopLeft && (!s.TopLeftVisible || string.IsNullOrWhiteSpace(s.TopLeftCmd)))
                return false;
            if ((id == TrayButton.Top || id == TrayButton.BottomRight || id == TrayButton.Left || id == TrayButton.Right)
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
            if (id == TrayButton.Path && (!s.SettingsButtonVisible || !s.SettingsButtonInteractive))
                return false;
            if (id == TrayButton.FontScale)
                return s.FontScaleSpec != null;
            if (id >= TrayButton.ExtButtonBase && id < TrayButton.ExtButtonBase + TrayButton.ExtButtonMax)
            {
                int idx = id - TrayButton.ExtButtonBase;
                return idx < s.ExtensionButtons.Count && !string.IsNullOrWhiteSpace(s.ExtensionButtons[idx].CommandId);
            }
            if (id >= TrayButton.DropdownBase && id < TrayButton.DropdownBase + TrayButton.DropdownMax)
            {
                int idx = id - TrayButton.DropdownBase;
                return s.DropdownPopover != null && idx < s.DropdownPopover.Options.Count;
            }
            return true;
        }

        // 外延按钮：登记进本帧 DisplayList，悬浮/按下反馈作为 Chrome 层命令由 DisplayPainter.DrawFrame 唯一输出。
        void DrawButtonBg(System.Drawing.RectangleF rect, int id)
        {
            var state = new DisplayEntryState(s.HoverButton == id, s.PressedButton == id, ChromeButtonEnabled(id));
            // 命中条目恒登记（Enabled 携带可交互性，命中按 Enabled 过滤）；背景反馈只在
            // 实际悬停/按下时产出绘制命令，避免对不可交互区域产生按钮反馈。
            _display.Add(DisplayIds.ButtonBase + id, DisplayEntryKind.Button, rect,
                $"tray:btn:{id}", state, id);
            if (!state.Hovered && !state.Pressed) return;
            _display.AddPaint(new DisplayPaint(DisplayPaintKind.ButtonFeedback, rect, DisplayLayer.Chrome,
                Fluent2.SubtlePressed(s.IsLight), Radius: btnRadius,
                State: state, AlphaScale: 0.8f));
        }

        // 外延区图标（标题文件夹 / 设置）统一图标盒：同一尺寸、同一垂直中心，避免高低与大小不一。
        // 尺寸来源与 TrayChrome.Compute 共用常量，保证标题阴影框宽度与文字排版严格一致、不截断。
        float iconBox = TrayChrome.ExtIconBox(32f * scale);
        // 底部按钮高度相同（btn），用同一公式求图标盒顶边，保证严格落在同一水平线。
        float IconTop(System.Drawing.RectangleF r) => r.Y + (r.Height - iconBox) / 2f;
        // 外延图标统一居中按 80% 图标盒绘制（不撑满按钮区域）。
        System.Drawing.RectangleF IconRect(System.Drawing.RectangleF r)
            => new(r.X + (r.Width - iconBox) / 2f, r.Y + (r.Height - iconBox) / 2f, iconBox, iconBox);

        // 第一遍只登记按钮条目与 Chrome 层反馈命令；第二遍由 DisplayPainter.DrawFrame 统一输出反馈，
        // 最后绘制字形，保持「反馈在下、图标在上」的原 z-order。
        var glyphs = new List<Action>();
        if (s.TitleTabs.Count > 0)
        {
            // 管理中心底部标题标签组：三个标签水平居中于下中外延区（区 6），
            // 活动标签为强调色淡底胶囊 + 主文本色，其余为次文本色并复用外延按钮悬停反馈。
            int tabCount = Math.Min(s.TitleTabs.Count, TrayButton.HubTabMax);
            float tabPadX = 12f * scale, tabGap = 4f * scale;
            var tabWidths = new float[tabCount];
            float totalTabW = 0f;
            for (int i = 0; i < tabCount; i++)
            {
                float tw = MeasureTitleWidth(s.TitleTabs[i].Label, scale);
                tabWidths[i] = Math.Max(32f * scale * 0.85f, tw + tabPadX * 2f);
                totalTabW += tabWidths[i];
            }
            totalTabW += tabGap * Math.Max(0, tabCount - 1);
            float tabH = chrome.Title.Height > 1f ? chrome.Title.Height : 32f * scale;
            float tabY = chrome.Title.Height > 1f
                ? chrome.Title.Y
                : h - Math.Max(2f * scale, (s.ExtY - tabH) / 2f) - tabH;
            float tabCx = s.ChromeCenterX >= 0f ? s.ChromeCenterX : w / 2f;
            float tabX = tabCx - totalTabW / 2f;
            var tabSecondaryBrush = Brush(dc, Fluent2.TextSecondary(s.IsLight));
            for (int i = 0; i < tabCount; i++)
            {
                var tab = s.TitleTabs[i];
                var tabRect = new System.Drawing.RectangleF(tabX, tabY, tabWidths[i], tabH);
                if (tab.Active)
                {
                    var activeFill = Brush(dc, Fluent2.C(s.AccentR, s.AccentG, s.AccentB, (byte)(s.IsLight ? 40 : 66)));
                    dc.FillRoundedRectangle(new RoundedRectangle(tabRect, btnRadius, btnRadius), activeFill);
                }
                DrawButtonBg(tabRect, TrayButton.HubTabBase + i);
                string tabLabel = tab.Label;
                var tabTextRect = new Rect(tabRect.X + tabPadX - 1f * scale, tabRect.Y,
                    Math.Max(1f, tabRect.Width - tabPadX * 2f + 2f * scale), tabRect.Height);
                if (tab.Active)
                {
                    var activeText = textBrush;
                    glyphs.Add(() => dc.DrawText(tabLabel, _titleFormat!, tabTextRect, activeText));
                }
                else
                {
                    var inactiveText = tabSecondaryBrush;
                    glyphs.Add(() => dc.DrawText(tabLabel, _titleFormat!, tabTextRect, inactiveText));
                }
                tabX += tabWidths[i] + tabGap;
            }
        }
        else
        {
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
                string titleIcon = s.TitleIcon.Length > 0 ? s.TitleIcon : "folder";
                glyphs.Add(() => DrawIcon(dc, titleIcon,
                    new Rect(startX, IconTop(chrome.Title), iconBox, iconBox), IconTints.IconDefault(s.IsLight), s.IsLight));
                if (showText)
                {
                    // 留 1px 余量，避免实测宽度与 rect 宽度相等时浮点误差触发末字省略号截断；
                    // 右侧有 padX 内边距空间，不影响整体居中与阴影框贴合。
                    float textX = startX + iconBox + gap, textW = tw + 1f * scale;
                    glyphs.Add(() => dc.DrawText(s.Title, _titleFormat!, new Rect(textX, chrome.Title.Y, textW, chrome.Title.Height), textBrush));
                }
            }
        }

        DrawButtonBg(chrome.Close, TrayButton.Close);
        glyphs.Add(() => { var cr = IconRect(chrome.Close); DrawIcon(dc, "chrome.close", new Rect(cr.X, cr.Y, cr.Width, cr.Height),
            IconTints.IconDefault(s.IsLight), s.IsLight); });

        // 左上角槽位按钮：仅当 widget 通过 frame.Slots 声明了 topLeft 时绘制（图标别名由 widget 指定）
        if (s.TopLeftVisible && s.TopLeftIcon.Length > 0)
        {
            DrawButtonBg(chrome.TopLeft, TrayButton.TopLeft);
            string icon = s.TopLeftIcon;
            var r = IconRect(chrome.TopLeft);
            glyphs.Add(() => DrawIcon(dc, icon, new Rect(r.X, r.Y, r.Width, r.Height), IconTints.IconDefault(s.IsLight), s.IsLight));
        }

        // 插件开放区槽位（8 区模型 2 上边 / 5 右下 / 8 左边）：widget 声明后按槽位矩形绘制图标按钮
        foreach (var kv in s.PluginSlots)
        {
            var zoneRect = chrome.RectForZone(kv.Key);
            if (zoneRect.Width <= 1f || zoneRect.Height <= 1f) continue;
            string icon = kv.Value.Icon ?? "";
            if (icon.Length == 0) continue;
            DrawButtonBg(zoneRect, kv.Key);
            var r = IconRect(zoneRect);
            glyphs.Add(() => DrawIcon(dc, icon, new Rect(r.X, r.Y, r.Width, r.Height), IconTints.IconDefault(s.IsLight), s.IsLight));
        }

        // 区 5（右下）宿主通用字号入口：组件通过 frame.FontScale 声明后显示，点击展开字号浮动条。
        // 登记为独立 Button 条目（FontScale=300，非插件槽位），命中/反馈与 chrome 同源。
        if (s.FontScaleSpec != null && chrome.BottomRight.Width > 1f)
        {
            var entry = chrome.BottomRight;
            DrawButtonBg(entry, TrayButton.FontScale);
            glyphs.Add(() => dc.DrawText("Aa", _buttonFormat!,
                new Rect(entry.X, entry.Y, entry.Width, entry.Height), iconBrush));
        }

        // 上外延区按钮组（播放控制）：按声明顺序水平居中固定在上外延带顶部中央
        for (int t = 0; t < s.TopButtons.Count && t < chrome.TopButtonRects.Length; t++)
        {
            var btnRect = chrome.TopButtonRects[t];
            if (btnRect.Width <= 1f || btnRect.Height <= 1f) continue;
            DrawButtonBg(btnRect, TrayButton.TopGroupBase + t);
            string btnIcon = s.TopButtons[t].Icon ?? "";
            if (btnIcon.Length == 0) continue;
            var r = IconRect(btnRect);
            glyphs.Add(() => DrawIcon(dc, btnIcon, new Rect(r.X, r.Y, r.Width, r.Height), IconTints.IconDefault(s.IsLight), s.IsLight));
        }

        // 左外延按行按钮列（frame.ExtensionButtons）：按行锚点 Y - 滚动偏移与内容行对齐，
        // 背景与命中统一走 DrawButtonBg（DisplayList 同源）；danger 色调常驻红底提醒。
        float extMinY = chrome.TopLeft.Bottom + 2f * scale;
        float extMaxY = chrome.Path.Y - 2f * scale - chrome.TopLeft.Width;
        for (int e = 0; e < s.ExtensionButtons.Count && e < TrayButton.ExtButtonMax; e++)
        {
            var eb = s.ExtensionButtons[e];
            float bx = chrome.TopLeft.X, bw = chrome.TopLeft.Width;
            float centerY = eb.Row >= 0
                ? dTop + (eb.Row + 0.5f) * cellH - s.ScrollOffset
                : dTop + (float)eb.AnchorY - s.ScrollOffset;
            float by = centerY - bw / 2f;
            if (by < extMinY || by > extMaxY || bw <= 1f) continue;
            var er = new System.Drawing.RectangleF(bx, by, bw, bw);
            bool danger = eb.Tone == "danger";
            if (danger)
            {
                var red = Brush(dc, s.IsLight ? Fluent2.C(0xD1, 0x34, 0x34, 235) : Fluent2.C(0xB3, 0x2A, 0x2A, 245));
                dc.FillRoundedRectangle(new RoundedRectangle(er, btnRadius, btnRadius), red);
            }
            DrawButtonBg(er, TrayButton.ExtButtonBase + e);
            if (eb.Icon.Length == 0) continue;
            string extIcon = eb.Icon;
            uint extTint = danger ? IconTints.White : IconTints.IconDefault(s.IsLight);
            var eir = IconRect(er);
            glyphs.Add(() => DrawIcon(dc, extIcon, new Rect(eir.X, eir.Y, eir.Width, eir.Height), extTint, s.IsLight));
        }

        DrawButtonBg(chrome.Path, TrayButton.Path);
        // 区 7（左下角）设置入口：齿轮图标。folder 托盘保留“更改路径”角标，外部组件不显示角标；
        // 插件 manifest.ui.showSettingsButton=false 时完全隐藏（无设置项时不给无效入口）。
        if (s.SettingsButtonVisible)
        {
            var pathRect = chrome.Path;
            string settingsIcon = s.SettingsIcon.Length > 0 ? s.SettingsIcon : "chrome.settings";
            glyphs.Add(() => DrawIcon(dc, settingsIcon,
                new Rect(pathRect.X + (pathRect.Width - iconBox) / 2f, IconTop(pathRect), iconBox, iconBox),
                IconTints.IconDefault(s.IsLight), s.IsLight));
            if (s.TitleIcon.Length == 0 && s.SettingsIcon.Length == 0)
            {
                // 文件夹托盘的「更改路径」角标（仅内置文件夹托盘语义：标题与设置图标均未由插件声明）
                glyphs.Add(() => DrawIcon(dc, "chrome.edit",
                    new Rect(pathRect.X + (pathRect.Width - iconBox) / 2f + iconBox * 0.55f, IconTop(pathRect) + iconBox * 0.55f, iconBox * 0.5f, iconBox * 0.5f),
                    IconTints.IconDefault(s.IsLight), s.IsLight));
            }
        }

        DisplayPainter.DrawFrame(dc, _display, PaintContext(s));
        foreach (var draw in glyphs) draw();

        // 区 5（右下角）为插件开放区：透明度按钮及其气泡已取消，宿主不绘制标准控件。

        // ---- 拖拽文件经过时的落点高亮（选中框）：一律使用「带透明度的白色」，不注入系统强调色 ----
        if (s.DropHighlight)
        {
            var dropFill = Brush(dc, Fluent2.C(255, 255, 255, (byte)(s.IsLight ? 40 : 30)));
            var dropBorder = Brush(dc, Fluent2.C(255, 255, 255, (byte)(s.IsLight ? 210 : 170)));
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
            if (s.HoverIndex >= 0 && s.HoverIndex < s.Items.Count
                && !string.IsNullOrEmpty(s.Items[s.HoverIndex].Tooltip))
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
            else if (s.HoverButton >= TrayButton.ExtButtonBase
                     && s.HoverButton < TrayButton.ExtButtonBase + TrayButton.ExtButtonMax)
            {
                int idx = s.HoverButton - TrayButton.ExtButtonBase;
                if (idx < s.ExtensionButtons.Count && !string.IsNullOrEmpty(s.ExtensionButtons[idx].Tooltip))
                {
                    float bw = chrome.TopLeft.Width;
                    var ebHover = s.ExtensionButtons[idx];
                    float cyHover = ebHover.Row >= 0
                        ? dTop + (ebHover.Row + 0.5f) * cellH - s.ScrollOffset
                        : dTop + (float)ebHover.AnchorY - s.ScrollOffset;
                    var r = new System.Drawing.RectangleF(chrome.TopLeft.X, cyHover - bw / 2f, bw, bw);
                    tip = s.ExtensionButtons[idx].Tooltip;
                    tipCx = r.X + r.Width / 2f;
                    tipTop = r.Y;
                    tipBottom = r.Y + r.Height;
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
                    // s.PointerX/Y 是局部交换链坐标（宿主经 ClientToSurface 换算）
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
                var tipShadow = Brush(dc, Fluent2.C(0, 0, 0, (byte)(s.IsLight ? 46 : 80)));
                FillRound(dc, new System.Drawing.RectangleF(boxX - 1f * scale, boxY + 2f * scale, boxW + 2f * scale, boxH + 1f * scale), 7f * scale, tipShadow);
                var tipRect = new System.Drawing.RectangleF(boxX, boxY, boxW, boxH);
                var tipBg = Brush(dc, Fluent2.TooltipSurface);
                FillRound(dc, tipRect, 6f * scale, tipBg);
                var tipBorder = Brush(dc, Fluent2.TooltipBorder);
                dc.DrawRoundedRectangle(new RoundedRectangle(tipRect, 6f * scale, 6f * scale), tipBorder, 1f * scale);
                var tipText = Brush(dc, Fluent2.TooltipText);
                dc.DrawTextLayout(new System.Numerics.Vector2(boxX + padX, boxY + padY), layout, tipText);
            }
        }

        // ---- 字号浮动条（宿主通用能力，canvas 最上层）：由 frame.FontScale 声明启用 ----
        _fontPopover = FontPopoverLayout.Empty;
        if (s.FontPopoverVisible && s.FontScaleSpec != null)
            DrawFontPopover(dc, s, chrome, scale, ox, oy, w, h, textBrush);

        // ---- 通用下拉控件浮层（canvas 最上层）：与字体浮层同源的 DisplayList 命中 ----
        if (s.DropdownPopover != null)
            DrawDropdownPopover(dc, s, scale, ox, oy, w, h, textBrush);

        // ---- 命令反馈浮窗（canvas 最上层）：由 WidgetResult.Message 驱动，自动淡出 ----
        DrawToast(dc, s, scale);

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
        foreach (var b in _brushes.Values) { try { b.Dispose(); } catch { } }
        _brushes.Clear();
        try { _discMask?.Dispose(); } catch { }
        try { _discLayer?.Dispose(); } catch { }
        try { _bgMask?.Dispose(); } catch { }
        try { _bgLayer?.Dispose(); } catch { }
        _bgMask = null; _bgLayer = null;
        try { _elementLayer?.Dispose(); } catch { }
        _discMask = null; _discLayer = null; _elementLayer = null;
        ClearIcons();
        _surface.Dispose();
    }
}
