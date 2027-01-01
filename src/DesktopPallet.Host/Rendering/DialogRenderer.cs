using System.Drawing;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Widgets;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using AlphaMode = Vortice.DCommon.AlphaMode;
using D2DFeatureLevel = Vortice.Direct2D1.FeatureLevel;

namespace DesktopPallet.Host.Rendering;

internal static class DialogButton
{
    public const int None = -1;
    public const int Browse = 0;
    public const int Cancel = 1;
    public const int Primary = 2;
}

internal readonly record struct DialogLayout(
    RectangleF Label,
    RectangleF EditBox,
    RectangleF Browse,
    RectangleF Hint,
    RectangleF Error,
    RectangleF Cancel,
    RectangleF Primary,
    RectangleF EditNative);

/// <summary>
/// 创建托盘 / 更改路径对话框布局：功能区 = 1 行×4 个标准格（448×147），四边各外延 2/5 格（45 / 59），
/// 窗口 538×265。标签 / 输入 / 提示紧凑排在一行功能区内部；保存动作不再占功能区整行，
/// 而是固定到区 5（右下外延）的图标按钮；区 3 关闭、区 6 居中纯文字标题由 DrawExtChrome 承担。
/// </summary>
internal static class DialogLayoutCalculator
{
    public static int LogicalWidth(DesktopMetrics metrics) => ExtWindowLayout.FrameWidth(metrics, ExtWindowLayout.CreateTrayCells.Cols);
    public static int LogicalHeight(DesktopMetrics metrics) => ExtWindowLayout.FrameHeight(metrics, ExtWindowLayout.CreateTrayCells.Rows);

    public static DialogLayout Compute(int width, int height, float chromeScale, DesktopMetrics metrics)
    {
        float s = Math.Max(0.5f, chromeScale);
        var fn = ExtWindowLayout.FunctionRect(width, height, metrics);
        float mx = fn.X + 18f * s;
        float contentW = Math.Max(1f, fn.Width - 36f * s);
        var label = new RectangleF(mx, fn.Y + 10f * s, contentW, 18f * s);
        float editH = 36f * s;
        float editY = label.Bottom + 6f * s;
        float browseW = 36f * s;
        float editW = Math.Max(1f, contentW - browseW - 10f * s);
        var editBox = new RectangleF(mx, editY, editW, editH);
        var browse = new RectangleF(mx + editW + 10f * s, editY, browseW, editH);
        var hint = new RectangleF(mx + 2f * s, editBox.Bottom + 8f * s, Math.Max(1f, contentW - 4f * s), 18f * s);
        var error = new RectangleF(hint.X, hint.Y, hint.Width, hint.Height);
        // 区 5（右下外延）：与托盘 8 区同源的 chrome 矩形；保存图标按钮命中/绘制共用同一矩形。
        var chrome = ExtWindowLayout.Chrome(width, height, s, metrics, 0f);
        var primary = chrome.BottomRight;
        // 取消按钮已取消：保留空矩形，使 DisplayList 与命中路径无需分支。
        var cancel = RectangleF.Empty;
        var editNative = new RectangleF(editBox.X + 10f * s, editBox.Y + (editBox.Height - 21f * s) / 2f, Math.Max(1f, editBox.Width - 20f * s), 21f * s);
        return new DialogLayout(label, editBox, browse, hint, error, cancel, primary, editNative);
    }
}

internal sealed class DialogScene
{
    public int Width { get; set; }
    public int Height { get; set; }
    public float Scale { get; set; } = 1f;
    /// <summary>与托盘同源的桌面度量快照（外延几何 / chrome 命中唯一数据源）。</summary>
    public DesktopMetrics Metrics { get; set; }
    public bool IsLight { get; set; } = true;
    public byte AccentR { get; set; } = 0x00;
    public byte AccentG { get; set; } = 0x67;
    public byte AccentB { get; set; } = 0xC0;
    public string Hint { get; set; } = "";
    public string Error { get; set; } = "";
    public string Label { get; set; } = "";
    public string Placeholder { get; set; } = "";
    public string PrimaryText { get; set; } = "";
    /// <summary>文件夹托盘插件的声明式文案表（核心仅保留中性兜底）。</summary>
    public WidgetPackageManifest? TextsManifest { get; set; }
    public string Text(string key, string fallback) => TextsManifest.Text(key, fallback);
    public int HoverButton { get; set; } = DialogButton.None;
    public int PressedButton { get; set; } = DialogButton.None;
    public bool EditFocused { get; set; }
    public bool EditEmpty { get; set; } = true;
    /// <summary>自绘输入框内容（不再使用原生 EDIT 子窗口）；光标与选区为 UTF-16 索引。</summary>
    public string EditText { get; set; } = "";
    public int EditCaret { get; set; }
    public int EditSelectionStart { get; set; } = -1;
    public bool ShowCaret { get; set; }
    public DialogLayout Layout { get; set; }
    /// <summary>标题栏文字（自绘一体化标题栏）。</summary>
    public string Title { get; set; } = "";
    /// <summary>关闭按钮是否被鼠标悬停。</summary>
    public bool CloseHover { get; set; }
    /// <summary>外延动作（区 1 取消 / 区 5 保存）是否绘制；声明式对话框开启。</summary>
    public bool ShowChromeActions { get; set; }
    /// <summary>是否绘制文件夹浏览按钮（通用文本输入对话框关闭）。</summary>
    public bool ShowBrowse { get; set; } = true;
    /// <summary>关闭按钮是否被按下。</summary>
    public bool ClosePressed { get; set; }
    /// <summary>标题栏物理高度（自绘一体化标题栏）。</summary>
    public float TitleBarHeight { get; set; }
    /// <summary>最近一次鼠标在窗口客户区的位置（物理像素）；-1 表示已离开，光向回退固定值。</summary>
    public int PointerX { get; set; } = -1;
    public int PointerY { get; set; } = -1;
}

/// <summary>对话框 D2D（HwndRenderTarget）自绘：Fluent 圆角编辑框、按钮与文字；文字输入由原生 EDIT 子窗口承担。</summary>
internal sealed partial class DialogRenderer : IDisposable
{
    // 与托盘共用同一绘制引擎：进程级设备池 + D2D DeviceContext + DComp 合成交换链。
    private readonly GlassSurface _surface;
    private readonly IDWriteFactory _dwrite;
    private readonly ID2D1DeviceContext _rt;
    private IDWriteTextFormat? _labelFormat;
    private IDWriteTextFormat? _hintFormat;
    private IDWriteTextFormat? _errorFormat;
    private IDWriteTextFormat? _btnFormat;
    private IDWriteTextFormat? _btnBoldFormat;
    private IDWriteTextFormat? _glyphFormat;
    private IDWriteTextFormat? _placeholderFormat;
    private IDWriteTextFormat? _rowNameFormat;
    private IDWriteTextFormat? _rowSubFormat;
    private IDWriteTextFormat? _badgeFormat;
    private IDWriteTextFormat? _titleFormat;
    private IDWriteTextFormat? _titleBarGlyphFormat;
    private float _fmtScale = -1f;

    // 统一悬浮高光动画：对话框按钮与组件管理列表行/控件共用同一套聚焦过渡。
    /// <summary>本帧内容层条目表（命中/悬停状态与悬浮动画的唯一来源）。</summary>
    private readonly DisplayList _display = new();
    public bool HoverAnimating => _display.HoverAnimating;
    public DisplayList Display => _display;

    public bool Ready => _rt != null;

    public DialogRenderer(IntPtr hwnd, int width, int height)
    {
        _surface = new GlassSurface(hwnd, width, height);
        _rt = _surface.Dc;
        // 文本格式由共享池的 DWriteFactory 创建；格式对象本身仍由本渲染器释放。
        _dwrite = _surface.Pool.DWriteFactory;
    }

    // 画刷池：按颜色 ARGB 跨帧复用（与创建它的 RT 绑定）。
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ID2D1RenderTarget, Dictionary<uint, ID2D1SolidColorBrush>> BrushPools = new();
    private static ID2D1SolidColorBrush Brush(ID2D1RenderTarget rt, Color4 c)
    {
        var pool = BrushPools.GetOrCreateValue(rt);
        uint key = ((uint)(byte)Math.Clamp(c.R * 255f + 0.5f, 0, 255) << 24)
                 | ((uint)(byte)Math.Clamp(c.G * 255f + 0.5f, 0, 255) << 16)
                 | ((uint)(byte)Math.Clamp(c.B * 255f + 0.5f, 0, 255) << 8)
                 | (byte)Math.Clamp(c.A * 255f + 0.5f, 0, 255);
        if (pool.TryGetValue(key, out var b)) return b;
        b = rt.CreateSolidColorBrush(c);
        pool[key] = b;
        return b;
    }

    private static Rect R(RectangleF r) => new(r.X, r.Y, r.Width, r.Height);

    private void EnsureFormats(float scale)
    {
        if (_labelFormat != null && Math.Abs(_fmtScale - scale) < 0.001f) return;
        DisposeFormats();
        float s = Math.Max(0.5f, scale);
        _fmtScale = s;

        _labelFormat = _dwrite.CreateTextFormat("Segoe UI", FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 12f * s);
        _labelFormat.WordWrapping = WordWrapping.NoWrap;
        _labelFormat.TextAlignment = TextAlignment.Leading;
        _labelFormat.ParagraphAlignment = ParagraphAlignment.Center;

        _hintFormat = _dwrite.CreateTextFormat("Segoe UI", FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 11.5f * s);
        _hintFormat.WordWrapping = WordWrapping.NoWrap;
        _hintFormat.TextAlignment = TextAlignment.Leading;
        _hintFormat.ParagraphAlignment = ParagraphAlignment.Center;

        _errorFormat = _dwrite.CreateTextFormat("Segoe UI", FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 11.5f * s);
        _errorFormat.WordWrapping = WordWrapping.NoWrap;
        _errorFormat.TextAlignment = TextAlignment.Leading;
        _errorFormat.ParagraphAlignment = ParagraphAlignment.Center;

        _placeholderFormat = _dwrite.CreateTextFormat("Segoe UI", FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 13f * s);
        _placeholderFormat.WordWrapping = WordWrapping.NoWrap;
        _placeholderFormat.TextAlignment = TextAlignment.Leading;
        _placeholderFormat.ParagraphAlignment = ParagraphAlignment.Center;

        _btnFormat = _dwrite.CreateTextFormat("Segoe UI", FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 13f * s);
        _btnFormat.WordWrapping = WordWrapping.NoWrap;
        _btnFormat.TextAlignment = TextAlignment.Center;
        _btnFormat.ParagraphAlignment = ParagraphAlignment.Center;

        _btnBoldFormat = _dwrite.CreateTextFormat("Segoe UI", FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, 13f * s);
        _btnBoldFormat.WordWrapping = WordWrapping.NoWrap;
        _btnBoldFormat.TextAlignment = TextAlignment.Center;
        _btnBoldFormat.ParagraphAlignment = ParagraphAlignment.Center;

        _glyphFormat = _dwrite.CreateTextFormat("Segoe MDL2 Assets", FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 16f * s);
        _glyphFormat.WordWrapping = WordWrapping.NoWrap;
        _glyphFormat.TextAlignment = TextAlignment.Center;
        _glyphFormat.ParagraphAlignment = ParagraphAlignment.Center;

        // ---- 组件管理列表行 ----
        _rowNameFormat = _dwrite.CreateTextFormat("Segoe UI", FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, 13f * s);
        _rowNameFormat.WordWrapping = WordWrapping.NoWrap;
        _rowNameFormat.TextAlignment = TextAlignment.Leading;
        _rowNameFormat.ParagraphAlignment = ParagraphAlignment.Center;
        _rowNameFormat.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character, Delimiter = 0x2026, DelimiterCount = 1 }, null);

        _rowSubFormat = _dwrite.CreateTextFormat("Segoe UI", FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 11.5f * s);
        _rowSubFormat.WordWrapping = WordWrapping.NoWrap;
        _rowSubFormat.TextAlignment = TextAlignment.Leading;
        _rowSubFormat.ParagraphAlignment = ParagraphAlignment.Center;
        _rowSubFormat.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character, Delimiter = 0x2026, DelimiterCount = 1 }, null);

        _badgeFormat = _dwrite.CreateTextFormat("Segoe UI", FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, 11.5f * s);
        _badgeFormat.WordWrapping = WordWrapping.NoWrap;
        _badgeFormat.TextAlignment = TextAlignment.Center;
        _badgeFormat.ParagraphAlignment = ParagraphAlignment.Center;

        // 外延区 6 居中纯文字标题（无胶囊衬底/边框/图标）
        _titleFormat = _dwrite.CreateTextFormat("Segoe UI", FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, 12.5f * s);
        _titleFormat.WordWrapping = WordWrapping.NoWrap;
        _titleFormat.TextAlignment = TextAlignment.Center;
        _titleFormat.ParagraphAlignment = ParagraphAlignment.Center;

        // 与托盘 _titleGlyphFormat / _btnGlyphFormat 同字号（FontSizeTitle）：外延区图标大小一致。
        _titleBarGlyphFormat = _dwrite.CreateTextFormat("Segoe MDL2 Assets", FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, Fluent2.FontSizeTitle * s);
        _titleBarGlyphFormat.WordWrapping = WordWrapping.NoWrap;
        _titleBarGlyphFormat.TextAlignment = TextAlignment.Center;
        _titleBarGlyphFormat.ParagraphAlignment = ParagraphAlignment.Center;
    }

    private IDWriteTextFormat? FormatFor(DisplayTextRole role) => role switch
    {
        DisplayTextRole.Label => _labelFormat,
        DisplayTextRole.Hint => _hintFormat,
        DisplayTextRole.Error => _errorFormat,
        DisplayTextRole.Placeholder => _placeholderFormat,
        DisplayTextRole.Button => _btnFormat,
        DisplayTextRole.ButtonBold => _btnBoldFormat,
        DisplayTextRole.Glyph => _glyphFormat,
        DisplayTextRole.RowName => _rowNameFormat,
        DisplayTextRole.RowSub => _rowSubFormat,
        DisplayTextRole.Badge => _badgeFormat,
        DisplayTextRole.Title => _titleFormat,
        DisplayTextRole.TitleBarGlyph => _titleBarGlyphFormat,
        _ => null,
    };

    /// <summary>把当前窗口的主题/格式表打包为 DisplayPainter.DrawFrame 的上下文。</summary>
    public DisplayPaintContext PaintContext(DialogScene s) => new()
    {
        Scale = Math.Max(0.5f, s.Scale),
        Light = s.IsLight,
        AccentR = s.AccentR,
        AccentG = s.AccentG,
        AccentB = s.AccentB,
        PointerX = s.PointerX,
        PointerY = s.PointerY,
        Format = FormatFor,
    };

    private void DisposeFormats()
    {
        _titleFormat?.Dispose(); _titleFormat = null;
        _labelFormat?.Dispose(); _labelFormat = null;
        _hintFormat?.Dispose(); _hintFormat = null;
        _errorFormat?.Dispose(); _errorFormat = null;
        _placeholderFormat?.Dispose(); _placeholderFormat = null;
        _btnFormat?.Dispose(); _btnFormat = null;
        _btnBoldFormat?.Dispose(); _btnBoldFormat = null;
        _glyphFormat?.Dispose(); _glyphFormat = null;
        _rowNameFormat?.Dispose(); _rowNameFormat = null;
        _rowSubFormat?.Dispose(); _rowSubFormat = null;
        _badgeFormat?.Dispose(); _badgeFormat = null;
        _titleBarGlyphFormat?.Dispose(); _titleBarGlyphFormat = null;
    }

    public void Draw(DialogScene s)
    {
        var rt = _rt;
        if (rt == null) return;
        EnsureFormats(s.Scale);
        float sc = Math.Max(0.5f, s.Scale);
        var layout = s.Layout;
        bool light = s.IsLight;
        _display.BeginFrame();

        // 按钮条目登记 + 悬浮/按下反馈：与托盘共用 DisplayPainter 唯一实现。
        void DrawButtonHover(RectangleF rect, float radius, int id, float alphaScale = 1f)
        {
            var state = new DisplayEntryState(s.HoverButton == id, s.PressedButton == id, true);
            _display.Add(DisplayIds.ButtonBase + id, DisplayEntryKind.Button, rect,
                $"dlg:btn:{id}", state, id);
            DisplayPainter.DrawButtonFeedback(rt, rect, radius, state,
                light, s.AccentR, s.AccentG, s.AccentB, sc, alphaScale,
                s.PointerX, s.PointerY, pressedFill: false, pressedColor: default);
        }

        Color4 bg = light ? Fluent2.C(0xF3, 0xF3, 0xF3) : Fluent2.C(0x20, 0x20, 0x20);
        Color4 text = light ? Fluent2.C(0x14, 0x18, 0x1F) : Fluent2.C(0xF5, 0xF7, 0xFA);
        Color4 secondary = light ? Fluent2.C(0x5B, 0x5B, 0x5B) : Fluent2.C(0xB8, 0xBC, 0xC4);
        Color4 editBg = light ? Fluent2.C(255, 255, 255) : Fluent2.C(0x2B, 0x2B, 0x2B);
        Color4 editBorder = light ? Fluent2.C(0, 0, 0, 34) : Fluent2.C(255, 255, 255, 40);
        Color4 accent = Fluent2.C(s.AccentR, s.AccentG, s.AccentB);

        _surface.BeginFrame();
        // 对话框面板使用完全不透明基底（DialogPanelAlpha）：与托盘同一路径/边框，但不透出桌面背景。
        // 面板内不叠白光层，白光只作用于悬浮框与有交互的按钮。
        RenderFrame.DrawDialogPanel(rt, _surface, new RectangleF(0.5f * sc, 0.5f * sc,
            Math.Max(1f, s.Width - 1f * sc), Math.Max(1f, s.Height - 1f * sc)), sc,
            light, s.AccentR, s.AccentG, s.AccentB);
        BuildExtChrome(s, sc, light);
        var textBrush = Brush(rt, text);
        var secondaryBrush = Brush(rt, secondary);
        var accentBrush = Brush(rt, accent);
        var editBgBrush = Brush(rt, editBg);
        var editBorderBrush = Brush(rt, editBorder);

        // 标签
        if (_labelFormat != null)
        {
            rt.DrawText(s.Label, _labelFormat, R(layout.Label), secondaryBrush);
        }

        // 编辑框容器（原生 EDIT 覆盖在其内部）
        float radius = 6f * sc;
        var editRR = new RoundedRectangle(layout.EditBox, radius, radius);
        rt.FillRoundedRectangle(editRR, editBgBrush);
        if (s.EditFocused)
        {
            // 焦点环：恒定 1 物理像素，避免圆弧处出现粗细不一
            rt.DrawRoundedRectangle(editRR, accentBrush, 1f);
        }
        else
        {
            rt.DrawRoundedRectangle(editRR, editBorderBrush, 1f);
        }
        // 自绘输入框内容：单行文本 + 选区高亮 + 闪烁光标 + 空态占位提示。
        // （原生 EDIT 子窗口在 WS_EX_NOREDIRECTIONBITMAP + DComp 合成下会透出桌面壁纸，故改为自绘。）
        DrawEditContent(rt, s, layout, textArea: new RectangleF(
            layout.EditBox.X + 12f * sc, layout.EditBox.Y,
            Math.Max(1f, layout.EditBox.Width - 24f * sc), layout.EditBox.Height),
            light, textBrush, sc);

        // 文件夹浏览按钮（通用文本输入对话框不显示）
        if (s.ShowBrowse)
        {
            DrawButtonBg(rt, layout.Browse, DialogButton.Browse, s, light, false, accent, radius, sc);
            DrawButtonHover(layout.Browse, radius, DialogButton.Browse);
            if (_glyphFormat != null)
            {
                var glyphColor = light ? Fluent2.C(0x2B, 0x31, 0x3C) : Fluent2.C(0xE6, 0xEA, 0xF2);
                var glyphBrush = Brush(rt, glyphColor);
                rt.DrawText("\uE8B7", _glyphFormat, R(layout.Browse), glyphBrush);
            }
        }

        // 提示与错误
        if (_hintFormat != null && s.Error.Length == 0)
        {
            rt.DrawText(s.Hint, _hintFormat, R(layout.Hint), secondaryBrush);
        }
        if (s.Error.Length > 0 && _errorFormat != null)
        {
            var errBrush = Brush(rt, light ? Fluent2.C(0xC4, 0x2B, 0x1C) : Fluent2.C(0xFF, 0x99, 0xA4));
            rt.DrawText(s.Error, _errorFormat, R(layout.Error), errBrush);
        }

        // 主按钮（区 5 右下外延）：普通按钮效果（中性表面 + 1px 中性描边，无强调色衬底），
        // 显示保存字形 \uE74E；悬浮/按下反馈与其它按钮同源。
        // 取消按钮与功能区内的文本按钮行已移除，功能区只承载标签 / 输入 / 浏览 / 提示。
        float chromeRadius = Fluent2.CornerLarge * sc;
        DrawButtonBg(rt, layout.Primary, DialogButton.Primary, s, light, true, accent, chromeRadius, sc);
        DrawButtonHover(layout.Primary, chromeRadius, DialogButton.Primary);
        if (_titleBarGlyphFormat != null)
        {
            var glyphBrush = Brush(rt, Fluent2.IconDefault(light));
            rt.DrawText("\uE74E", _titleBarGlyphFormat, R(layout.Primary), glyphBrush);
        }

        DisplayPainter.DrawFrame(rt, _display, PaintContext(s));
        RenderFrame.End(_surface, _display);
    }

    /// <summary>自绘单行输入框：水平滚动保持光标可见，选区/光标/占位与主题同源。</summary>
    private void DrawEditContent(ID2D1RenderTarget rt, DialogScene s, DialogLayout layout, RectangleF textArea,
        bool light, ID2D1Brush textBrush, float sc)
    {
        if (_placeholderFormat == null) return;
        string text = s.EditText ?? "";
        int len = text.Length;
        int caret = Math.Clamp(s.EditCaret, 0, len);
        if (text.Length == 0)
        {
            var phColor = light ? Fluent2.C(0x8A, 0x8A, 0x8A) : Fluent2.C(0x8A, 0x8E, 0x96);
            var phBrush = Brush(rt, phColor);
            rt.DrawText(s.Placeholder, _placeholderFormat, R(textArea), phBrush);
            if (s.EditFocused && s.ShowCaret)
                DrawCaret(rt, textArea.X, textArea, light, sc);
            return;
        }
        float availW = Math.Max(1f, textArea.Width);
        float caretX = MeasurePrefix(text, caret);
        float scrollX = Math.Max(0f, caretX - Math.Max(1f, availW - 2f * sc));
        // 选区高亮（在文字下层）
        int selStart = s.EditSelectionStart;
        if (selStart >= 0 && selStart != caret)
        {
            int a = Math.Min(selStart, caret), b = Math.Max(selStart, caret);
            float x1 = MeasurePrefix(text, a) - scrollX;
            float x2 = MeasurePrefix(text, b) - scrollX;
            rt.PushAxisAlignedClip(new Vortice.RawRectF(textArea.X, textArea.Y, textArea.Right, textArea.Bottom), AntialiasMode.Aliased);
            try
            {
                var selBrush = Brush(rt, Fluent2.C(s.AccentR, s.AccentG, s.AccentB,
                    (byte)(light ? 64 : 96)));
                rt.FillRectangle(new RectangleF(textArea.X + Math.Max(0f, x1), textArea.Y + 5f * sc,
                    Math.Max(1f, Math.Max(0f, x2) - Math.Max(0f, x1)), Math.Max(1f, textArea.Height - 10f * sc)), selBrush);
            }
            finally { rt.PopAxisAlignedClip(); }
        }
        rt.PushAxisAlignedClip(new Vortice.RawRectF(textArea.X, textArea.Y, textArea.Right, textArea.Bottom), AntialiasMode.Aliased);
        try
        {
            rt.DrawText(text, _placeholderFormat,
                new Rect(textArea.X - scrollX, textArea.Y, 8192f, textArea.Height), textBrush);
        }
        finally { rt.PopAxisAlignedClip(); }
        if (s.EditFocused && s.ShowCaret)
            DrawCaret(rt, textArea.X + Math.Clamp(caretX - scrollX, 0f, availW - 1f), textArea, light, sc);
    }

    private void DrawCaret(ID2D1RenderTarget rt, float x, RectangleF textArea, bool light, float sc)
    {
        var brush = Brush(rt, light ? Fluent2.C(0x14, 0x18, 0x1F) : Fluent2.C(0xF5, 0xF7, 0xFA));
        rt.FillRectangle(new RectangleF(x, textArea.Y + 5f * sc, 1f, Math.Max(1f, textArea.Height - 10f * sc)), brush);
    }

    /// <summary>测量文本前缀宽度（光标/选区定位）；异常时按等宽估算回退。</summary>
    private float MeasurePrefix(string text, int count)
    {
        if (count <= 0) return 0f;
        int n = Math.Min(count, text.Length);
        if (_placeholderFormat == null) return n * 7.5f * Math.Max(0.5f, _fmtScale);
        try
        {
            using var layout = _dwrite.CreateTextLayout(text.Substring(0, n), _placeholderFormat, 100000f, 100f);
            return layout.Metrics.WidthIncludingTrailingWhitespace;
        }
        catch
        {
            return n * 7.5f * Math.Max(0.5f, _fmtScale);
        }
    }

    private float MeasureTitleWidth(string title, float sc)
    {
        if (string.IsNullOrEmpty(title) || _titleFormat == null) return 0f;
        try
        {
            using var layout = _dwrite.CreateTextLayout(title, _titleFormat, 4096f, 100f);
            return layout.Metrics.WidthIncludingTrailingWhitespace;
        }
        catch
        {
            return title.Length * 13f * sc;
        }
    }

    /// <summary>
    /// 外延窗口 chrome（无标题栏）：区 6 底部居中纯文字标题、关闭固定在区 3 右上，
    /// 几何与托盘同源（TrayChrome.Compute）。面板镜面高光与外框渐变 rim 由 LiquidGlass.DrawPanel
    /// 统一绘制（同源同心路径），此处不再叠加第二层，避免圆弧处出现粗细不一的双线。
    /// </summary>
    public ChromeLayout BuildExtChrome(DialogScene s, float sc, bool light)
    {
        // 区 6 标题：遵循八区布局，居中纯文字（无胶囊衬底、无边框、无图标，避免按钮观感）。
        float titleTextW = MeasureTitleWidth(s.Title, sc);
        var chrome = ExtWindowLayout.Chrome(s.Width, s.Height, sc, s.Metrics, titleTextW);
        var d = _display;
        if (s.Title.Length > 0 && chrome.Title.Width > 4f * sc)
        {
            d.AddPaint(new DisplayPaint(DisplayPaintKind.Text, chrome.Title, DisplayLayer.Chrome,
                light ? Fluent2.C(0x14, 0x18, 0x1F) : Fluent2.C(0xF5, 0xF7, 0xFA),
                Text: s.Title, TextRole: DisplayTextRole.Title));
        }

        // 区 3：右上关闭（32×scale），与托盘同源：pressed 用 SubtlePressed 填充，
        // hover 用 DrawButtonFeedback（白光层 + 光向随光标倾斜的 rimlight 亮线）。
        var closeRect = chrome.Close;
        float closeR = Fluent2.CornerLarge * sc;
        Color4 subtle = Fluent2.SubtlePressed(light);
        if (s.ClosePressed)
        {
            d.AddPaint(new DisplayPaint(DisplayPaintKind.FillRoundRect, closeRect, DisplayLayer.Chrome,
                subtle, Radius: closeR));
        }
        else if (s.CloseHover)
        {
            d.AddPaint(new DisplayPaint(DisplayPaintKind.ButtonFeedback, closeRect, DisplayLayer.Chrome,
                subtle, Radius: closeR, State: new DisplayEntryState(true, false, true), AlphaScale: 0.8f));
        }
        // 与托盘一致：字形铺满整个 32×scale 按钮盒、居中（TrayChrome.IconBoxFactor 仅用于胶囊图标）。
        d.AddPaint(new DisplayPaint(DisplayPaintKind.Text, closeRect, DisplayLayer.Chrome,
            Fluent2.IconDefault(light), Text: "\uE711", TextRole: DisplayTextRole.TitleBarGlyph));

        // 外延动作：仅区 5（右下）保存（与「更改路径」对话框同源几何与普通按钮样式）。
        // 区 1（左下）取消与 Esc / 右上关闭重复，不再绘制；按钮矩形即 chrome.BottomRight。
        if (s.ShowChromeActions)
        {
            float chromeRadius = Fluent2.CornerLarge * sc;
            var saveRect = chrome.BottomRight;
            bool saveHover = s.HoverButton == DialogButton.Primary;
            bool savePressed = s.PressedButton == DialogButton.Primary;
            d.AddPaint(new DisplayPaint(DisplayPaintKind.FillRoundRect, saveRect, DisplayLayer.Chrome,
                savePressed ? subtle : (light ? Fluent2.C(255, 255, 255) : Fluent2.C(0x2D, 0x2D, 0x2D)),
                Radius: chromeRadius));
            d.AddPaint(new DisplayPaint(DisplayPaintKind.StrokeRoundRect, saveRect, DisplayLayer.Chrome,
                light ? Fluent2.C(0, 0, 0, 28) : Fluent2.C(255, 255, 255, 36),
                Radius: chromeRadius, StrokeWidth: 1f));
            if (saveHover && !savePressed)
            {
                d.AddPaint(new DisplayPaint(DisplayPaintKind.ButtonFeedback, saveRect, DisplayLayer.Chrome,
                    subtle, Radius: chromeRadius, State: new DisplayEntryState(true, false, true), AlphaScale: 0.8f));
            }
            d.AddPaint(new DisplayPaint(DisplayPaintKind.Text, saveRect, DisplayLayer.Chrome,
                Fluent2.IconDefault(light), Text: "\uE74E", TextRole: DisplayTextRole.TitleBarGlyph));
        }
        return chrome;
    }

    private void DrawButtonBg(ID2D1RenderTarget rt, RectangleF rect, int id, DialogScene s, bool light, bool bordered, Color4 accent, float radius, float sc)
    {
        bool pressed = s.PressedButton == id;
        Color4 fill = light ? Fluent2.C(255, 255, 255) : Fluent2.C(0x2D, 0x2D, 0x2D);
        if (pressed) fill = Mix(fill, light ? Fluent2.C(0, 0, 0) : Fluent2.C(255, 255, 255), light ? 0.11f : 0.16f);
        var fillBrush = Brush(rt, fill);
        var rr = new RoundedRectangle(rect, radius, radius);
        rt.FillRoundedRectangle(rr, fillBrush);
        if (bordered)
        {
            var borderBrush = Brush(rt, light ? Fluent2.C(0, 0, 0, 28) : Fluent2.C(255, 255, 255, 36));
            rt.DrawRoundedRectangle(rr, borderBrush, 1f);
        }
    }

    private static Color4 Mix(Color4 a, Color4 b, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return new Color4(a.R + (b.R - a.R) * t, a.G + (b.G - a.G) * t, a.B + (b.B - a.B) * t, 1f);
    }

    public void Resize(int width, int height)
    {
        try { _surface.Resize(width, height); }
        catch { /* 保留旧画布 */ }
    }

    public void Dispose()
    {
        DisposeFormats();
        _surface.Dispose();
    }
}
