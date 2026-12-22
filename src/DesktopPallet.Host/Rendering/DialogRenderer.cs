using System.Drawing;
using DesktopPallet.Core;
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

/// <summary>Run 风格小对话框布局（物理像素，全部按 DPI 缩放）。</summary>
internal static class DialogLayoutCalculator
{
    public const int LogicalWidth = 468;
    public const int LogicalHeight = 184;

    public static DialogLayout Compute(int width, int height, float scale, float topOffset = 0f)
    {
        float s = Math.Max(0.5f, scale);
        float mx = 20f * s;
        float top = topOffset + 16f * s;
        var label = new RectangleF(mx, top, Math.Max(1f, width - mx * 2f), 18f * s);
        float editY = label.Bottom + 6f * s;
        float editH = 34f * s;
        float browseW = 34f * s;
        float editW = Math.Max(1f, width - mx * 2f - browseW - 8f * s);
        var editBox = new RectangleF(mx, editY, editW, editH);
        var browse = new RectangleF(width - mx - browseW, editY, browseW, editH);
        var hint = new RectangleF(mx + 2f * s, editBox.Bottom + 8f * s, Math.Max(1f, width - mx * 2f - 4f * s), 16f * s);
        var error = new RectangleF(mx + 2f * s, hint.Bottom + 4f * s, Math.Max(1f, width - mx * 2f - 4f * s), 16f * s);
        float btnH = 34f * s;
        float primaryW = 108f * s;
        float cancelW = 82f * s;
        float btnY = height - 16f * s - btnH;
        var primary = new RectangleF(width - mx - primaryW, btnY, primaryW, btnH);
        var cancel = new RectangleF(primary.X - 8f * s - cancelW, btnY, cancelW, btnH);
        var editNative = new RectangleF(editBox.X + 10f * s, editBox.Y + (editBox.Height - 21f * s) / 2f, Math.Max(1f, editBox.Width - 20f * s), 21f * s);
        return new DialogLayout(label, editBox, browse, hint, error, cancel, primary, editNative);
    }
}

internal sealed class DialogScene
{
    public int Width { get; set; }
    public int Height { get; set; }
    public float Scale { get; set; } = 1f;
    public bool IsLight { get; set; } = true;
    public byte AccentR { get; set; } = 0x00;
    public byte AccentG { get; set; } = 0x67;
    public byte AccentB { get; set; } = 0xC0;
    public string Hint { get; set; } = "";
    public string Error { get; set; } = "";
    public string PrimaryText { get; set; } = "创建托盘";
    public int HoverButton { get; set; } = DialogButton.None;
    public int PressedButton { get; set; } = DialogButton.None;
    public bool EditFocused { get; set; }
    public bool EditEmpty { get; set; } = true;
    public DialogLayout Layout { get; set; }
    /// <summary>标题栏文字（自绘一体化标题栏）。</summary>
    public string Title { get; set; } = "";
    /// <summary>关闭按钮是否被鼠标悬停。</summary>
    public bool CloseHover { get; set; }
    /// <summary>关闭按钮是否被按下。</summary>
    public bool ClosePressed { get; set; }
    /// <summary>标题栏物理高度（自绘一体化标题栏）。</summary>
    public float TitleBarHeight { get; set; }
}

/// <summary>对话框 D2D（HwndRenderTarget）自绘：Fluent 圆角编辑框、按钮与文字；文字输入由原生 EDIT 子窗口承担。</summary>
internal sealed class DialogRenderer : IDisposable
{
    private readonly ID2D1Factory1 _factory;
    private readonly IDWriteFactory _dwrite;
    private ID2D1HwndRenderTarget? _rt;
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
    private IDWriteTextFormat? _titleBarFormat;
    private IDWriteTextFormat? _titleBarGlyphFormat;
    private float _fmtScale = -1f;

    // 统一悬浮高光动画：对话框按钮与组件管理列表行/控件共用同一套聚焦过渡。
    private readonly HoverHighlightGroup _hoverAnim = new();
    public bool HoverAnimating => _hoverAnim.Active;

    public bool Ready => _rt != null;

    public DialogRenderer(IntPtr hwnd, int width, int height)
    {
        _factory = D2D1.D2D1CreateFactory<ID2D1Factory1>(Vortice.Direct2D1.FactoryType.SingleThreaded);
        _dwrite = DWrite.DWriteCreateFactory<IDWriteFactory>();
        try
        {
            CreateTarget(hwnd, width, height);
        }
        catch
        {
            _rt = null;
        }
    }

    private void CreateTarget(IntPtr hwnd, int width, int height)
    {
        _rt?.Dispose();
        _rt = null;
        var props = new RenderTargetProperties(
            RenderTargetType.Default,
            new PixelFormat(Vortice.DXGI.Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied),
            96f, 96f,
            RenderTargetUsage.None,
            D2DFeatureLevel.Default);
        var hprops = new HwndRenderTargetProperties
        {
            Hwnd = hwnd,
            PixelSize = new SizeI(Math.Max(1, width), Math.Max(1, height)),
            PresentOptions = PresentOptions.None,
        };
        _rt = _factory.CreateHwndRenderTarget(props, hprops);
    }

    private static Color4 C(byte r, byte g, byte b, byte a = 255) => new(r / 255f, g / 255f, b / 255f, a / 255f);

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

        _titleBarFormat = _dwrite.CreateTextFormat("Segoe UI", FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, 13f * s);
        _titleBarFormat.WordWrapping = WordWrapping.NoWrap;
        _titleBarFormat.TextAlignment = TextAlignment.Leading;
        _titleBarFormat.ParagraphAlignment = ParagraphAlignment.Center;
        _titleBarFormat.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character, Delimiter = 0x2026, DelimiterCount = 1 }, null);

        _titleBarGlyphFormat = _dwrite.CreateTextFormat("Segoe MDL2 Assets", FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 11f * s);
        _titleBarGlyphFormat.WordWrapping = WordWrapping.NoWrap;
        _titleBarGlyphFormat.TextAlignment = TextAlignment.Center;
        _titleBarGlyphFormat.ParagraphAlignment = ParagraphAlignment.Center;
    }

    private void DisposeFormats()
    {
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
        _titleBarFormat?.Dispose(); _titleBarFormat = null;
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
        _hoverAnim.BeginFrame();

        void DrawButtonHover(string key, RectangleF rect, float radius, int id, float alphaScale = 1f)
        {
            if (s.HoverButton != id) return;
            if (s.PressedButton == id) return;
            // 按钮悬浮统一为 Liquid Glass 边缘亮线（无填充）
            HoverHighlight.DrawGlassEdge(rt, rect, radius, light, s.AccentR, s.AccentG, s.AccentB, sc, alphaScale);
        }

        Color4 bg = light ? C(0xF3, 0xF3, 0xF3) : C(0x20, 0x20, 0x20);
        Color4 text = light ? C(0x14, 0x18, 0x1F) : C(0xF5, 0xF7, 0xFA);
        Color4 secondary = light ? C(0x5B, 0x5B, 0x5B) : C(0xB8, 0xBC, 0xC4);
        Color4 editBg = light ? C(255, 255, 255) : C(0x2B, 0x2B, 0x2B);
        Color4 editBorder = light ? C(0, 0, 0, 34) : C(255, 255, 255, 40);
        Color4 accent = C(s.AccentR, s.AccentG, s.AccentB);

        rt.BeginDraw();
        rt.Clear(new Color4(0, 0, 0, 0));
        // Liquid Glass 背景：对话框整体应用玻璃材质（覆盖含标题栏的完整客户区）
        LiquidGlass.DrawGlassPanel(rt, new RectangleF(0.5f * sc, 0.5f * sc,
            Math.Max(1f, s.Width - 1f * sc), Math.Max(1f, s.Height - 1f * sc)), 12f * sc, sc,
            light, s.AccentR, s.AccentG, s.AccentB);
        DrawTitleBar(rt, s, sc, light);
        using var textBrush = rt.CreateSolidColorBrush(text);
        using var secondaryBrush = rt.CreateSolidColorBrush(secondary);
        using var accentBrush = rt.CreateSolidColorBrush(accent);
        using var editBgBrush = rt.CreateSolidColorBrush(editBg);
        using var editBorderBrush = rt.CreateSolidColorBrush(editBorder);

        // 标签
        if (_labelFormat != null)
        {
            rt.DrawText("文件夹", _labelFormat, R(layout.Label), secondaryBrush);
        }

        // 编辑框容器（原生 EDIT 覆盖在其内部）
        float radius = 6f * sc;
        var editRR = new RoundedRectangle(layout.EditBox, radius, radius);
        rt.FillRoundedRectangle(editRR, editBgBrush);
        if (s.EditFocused)
        {
            var r2 = new RectangleF(layout.EditBox.X, layout.EditBox.Y, layout.EditBox.Width, layout.EditBox.Height);
            var inner = new RoundedRectangle(r2, radius, radius);
            rt.DrawRoundedRectangle(inner, accentBrush, 1.6f * sc);
        }
        else
        {
            rt.DrawRoundedRectangle(editRR, editBorderBrush, 1f * sc);
        }
        if (s.EditEmpty && _placeholderFormat != null)
        {
            var ph = new RectangleF(layout.EditNative.X, layout.EditNative.Y, Math.Max(1f, layout.EditBox.Right - 14f * sc - layout.EditNative.X), layout.EditNative.Height);
            using var phBrush = rt.CreateSolidColorBrush(light ? C(0x8A, 0x8F, 0x98) : C(0x8A, 0x8F, 0x98));
            rt.DrawText("输入文件夹路径，或点击右侧按钮选择", _placeholderFormat, R(ph), phBrush);
        }

        // 文件夹浏览按钮
        DrawButtonBg(rt, layout.Browse, DialogButton.Browse, s, light, false, accent, radius, sc);
        DrawButtonHover("dlg:browse", layout.Browse, radius, DialogButton.Browse);
        if (_glyphFormat != null)
        {
            var glyphColor = light ? C(0x2B, 0x31, 0x3C) : C(0xE6, 0xEA, 0xF2);
            using var glyphBrush = rt.CreateSolidColorBrush(glyphColor);
            rt.DrawText("\uE8B7", _glyphFormat, R(layout.Browse), glyphBrush);
        }

        // 提示与错误
        if (_hintFormat != null && s.Error.Length == 0)
        {
            rt.DrawText(s.Hint, _hintFormat, R(layout.Hint), secondaryBrush);
        }
        if (s.Error.Length > 0 && _errorFormat != null)
        {
            using var errBrush = rt.CreateSolidColorBrush(light ? C(0xC4, 0x2B, 0x1C) : C(0xFF, 0x99, 0xA4));
            rt.DrawText(s.Error, _errorFormat, R(layout.Error), errBrush);
        }

        // 取消按钮
        DrawButtonBg(rt, layout.Cancel, DialogButton.Cancel, s, light, true, accent, radius, sc);
        DrawButtonHover("dlg:cancel", layout.Cancel, radius, DialogButton.Cancel);
        if (_btnFormat != null)
        {
            rt.DrawText("取消", _btnFormat, R(layout.Cancel), textBrush);
        }

        // 主按钮（强调色）：悬浮时叠加高光背景，不再压暗/混色
        bool pressedPrimary = s.PressedButton == DialogButton.Primary;
        Color4 primaryColor = pressedPrimary ? Mix(accent, C(0, 0, 0), 0.22f) : accent;
        using (var primaryBrush = rt.CreateSolidColorBrush(primaryColor))
        {
            rt.FillRoundedRectangle(new RoundedRectangle(layout.Primary, radius, radius), primaryBrush);
        }
        // 强调色主按钮：叠加低强度高光（保留白字对比度）
        DrawButtonHover("dlg:primary", layout.Primary, radius, DialogButton.Primary, 0.30f);
        if (_btnFormat != null)
        {
            using var whiteBrush = rt.CreateSolidColorBrush(C(255, 255, 255));
            rt.DrawText(s.PrimaryText, _btnFormat, R(layout.Primary), whiteBrush);
        }

        _hoverAnim.EndFrame();
        rt.EndDraw();
    }

    /// <summary>绘制一体化标题：不绘制独立玻璃条或分隔线，标题文字与关闭按钮直接浮在下方统一 Liquid Glass 面板上，与内容区融为一体。</summary>
    private void DrawTitleBar(ID2D1HwndRenderTarget rt, DialogScene s, float sc, bool light)
    {
        float titleH = s.TitleBarHeight > 1f ? s.TitleBarHeight : GlassTitleBar.Height(sc);
        if (titleH < 4f) return;
        var titleRect = new RectangleF(0, 0, s.Width, titleH);

        // 标题文字（左对齐，垂直居中），直接绘制在统一玻璃面板上
        if (_titleBarFormat != null && s.Title.Length > 0)
        {
            using var titleBrush = rt.CreateSolidColorBrush(light ? C(0x14, 0x18, 0x1F) : C(0xF5, 0xF7, 0xFA));
            var textRect = new RectangleF(titleRect.X + 16f * sc, titleRect.Y,
                Math.Max(1f, titleRect.Width - 16f * sc - GlassTitleBar.CloseButtonSize * sc), titleRect.Height);
            rt.DrawText(s.Title, _titleBarFormat, R(textRect), titleBrush);
        }

        // 关闭按钮（×）：自绘，支持 hover / pressed 反馈
        var closeRect = GlassTitleBar.CloseButtonRect(titleRect, sc);
        float glyphSize = 16f * sc;
        float cx = closeRect.X + closeRect.Width / 2f;
        float cy = closeRect.Y + closeRect.Height / 2f;
        var glyphRect = new RectangleF(cx - glyphSize / 2f, cy - glyphSize / 2f, glyphSize, glyphSize);

        if (s.ClosePressed)
        {
            using var pressBrush = rt.CreateSolidColorBrush(light ? C(0, 0, 0, 34) : C(255, 255, 255, 40));
            rt.FillRoundedRectangle(new RoundedRectangle(closeRect, 8f * sc, 8f * sc), pressBrush);
        }
        else if (s.CloseHover)
        {
            using var hoverBrush = rt.CreateSolidColorBrush(light ? C(0, 0, 0, 20) : C(255, 255, 255, 26));
            rt.FillRoundedRectangle(new RoundedRectangle(closeRect, 8f * sc, 8f * sc), hoverBrush);
        }

        if (_titleBarGlyphFormat != null)
        {
            using var glyphBrush = rt.CreateSolidColorBrush(light ? C(0x2B, 0x31, 0x3C) : C(0xE6, 0xEA, 0xF2));
            rt.DrawText("\uE711", _titleBarGlyphFormat, new Rect(glyphRect.X, glyphRect.Y, glyphRect.Width, glyphRect.Height), glyphBrush);
        }
    }

    /// <summary>组件管理界面：左侧组件列表（开关 + 增加托盘）+ 右侧实例管理区（状态/资源/快速关闭）+ 底部状态栏。</summary>
    public void DrawManager(DialogScene owner, WidgetManagerScene m)
    {
        var rt = _rt;
        if (rt == null) return;
        EnsureFormats(owner.Scale);
        float sc = Math.Max(0.5f, owner.Scale);
        bool light = owner.IsLight;
        var layout = m.Layout;
        _hoverAnim.BeginFrame();

        void DrawHover(string key, RectangleF rect, float radius)
        {
            // 组件管理列表行/控件悬浮统一为 Liquid Glass 边缘亮线（无填充）
            HoverHighlight.DrawGlassEdge(rt, rect, radius, light, owner.AccentR, owner.AccentG, owner.AccentB, sc);
        }

        Color4 bg = light ? C(0xF3, 0xF3, 0xF3) : C(0x20, 0x20, 0x20);
        Color4 text = light ? C(0x14, 0x18, 0x1F) : C(0xF5, 0xF7, 0xFA);
        Color4 secondary = light ? C(0x5B, 0x5B, 0x5B) : C(0xB8, 0xBC, 0xC4);
        Color4 listBorder = light ? C(0, 0, 0, 34) : C(255, 255, 255, 40);
        Color4 accent = C(owner.AccentR, owner.AccentG, owner.AccentB);
        Color4 accentTint = light ? C(owner.AccentR, owner.AccentG, owner.AccentB, 28) : C(owner.AccentR, owner.AccentG, owner.AccentB, 48);
        Color4 controlBg = light ? C(255, 255, 255) : C(0x33, 0x33, 0x33);

        rt.BeginDraw();
        rt.Clear(new Color4(0, 0, 0, 0));
        // Liquid Glass 背景：组件管理窗口整体应用玻璃材质（覆盖含标题栏的完整客户区）
        LiquidGlass.DrawGlassPanel(rt, new RectangleF(0.5f * sc, 0.5f * sc,
            Math.Max(1f, owner.Width - 1f * sc), Math.Max(1f, owner.Height - 1f * sc)), 12f * sc, sc,
            light, owner.AccentR, owner.AccentG, owner.AccentB);
        DrawTitleBar(rt, owner, sc, light);
        using var textBrush = rt.CreateSolidColorBrush(text);
        using var secondaryBrush = rt.CreateSolidColorBrush(secondary);
        using var accentBrush = rt.CreateSolidColorBrush(accent);
        using var accentTintBrush = rt.CreateSolidColorBrush(accentTint);
        using var listBorderBrush = rt.CreateSolidColorBrush(listBorder);
        using var whiteBrush = rt.CreateSolidColorBrush(C(255, 255, 255));
        using var controlBgBrush = rt.CreateSolidColorBrush(controlBg);
        using var trackOffBrush = rt.CreateSolidColorBrush(light ? C(0, 0, 0, 40) : C(255, 255, 255, 52));
        using var knobOffBrush = rt.CreateSolidColorBrush(light ? C(255, 255, 255) : C(0xD0, 0xD4, 0xDC));

        // ---- 栏目标题 ----
        if (_labelFormat != null)
        {
            var h1 = new RectangleF(layout.ComponentBox.X + 2f * sc, layout.ComponentBox.Y - 20f * sc, layout.ComponentBox.Width, 18f * sc);
            rt.DrawText("已检测到的组件", _labelFormat, R(h1), secondaryBrush);
            string rightHeader = m.Runtime.Length > 0 ? "实例管理 · " + m.Runtime : "实例管理";
            var h2 = new RectangleF(layout.InstanceBox.X + 2f * sc, layout.InstanceBox.Y - 20f * sc, layout.InstanceBox.Width, 18f * sc);
            rt.DrawText(rightHeader, _labelFormat, R(h2), secondaryBrush);
        }

        float radius = 8f * sc;
        // 移除白色色块底板：左右两栏不再填充白色圆角背景，内容直接落在 Liquid Glass 面板上。
        // 仅在两栏之间的空隙居中处保留一根细分隔线（不随分辨率变化的 1 物理像素视觉线）。
        float dividerX = layout.ComponentBox.Right + (layout.InstanceBox.X - layout.ComponentBox.Right) / 2f;
        float dividerTop = layout.ComponentBox.Y;
        float dividerBottom = layout.ComponentBox.Bottom;
        using (var dividerBrush = rt.CreateSolidColorBrush(light ? C(0, 0, 0, 34) : C(255, 255, 255, 40)))
        {
            // 细分隔线：以 1 物理像素绘制（HwndRenderTarget 坐标即物理像素），不随 scale 变化
            rt.FillRectangle(new RectangleF(dividerX - 0.5f, dividerTop, 1f, Math.Max(1f, dividerBottom - dividerTop)), dividerBrush);
        }

        void DrawScrollbar(RectangleF box, int total, int visible, int scroll)
        {
            if (total <= visible) return;
            float trackW = 3f * sc;
            float trackX = box.Right - 7f * sc;
            float trackY = box.Y + 8f * sc;
            float trackH = box.Height - 16f * sc;
            using var tb = rt.CreateSolidColorBrush(light ? C(0, 0, 0, 26) : C(255, 255, 255, 30));
            using var thb = rt.CreateSolidColorBrush(light ? C(0, 0, 0, 105) : C(255, 255, 255, 155));
            var trackRect = new RectangleF(trackX, trackY, trackW, trackH);
            rt.FillRoundedRectangle(new RoundedRectangle(trackRect, trackW / 2f, trackW / 2f), tb);
            float thumbH = Math.Max(20f * sc, trackH * visible / total);
            int maxScroll = Math.Max(1, total - visible);
            float frac = Math.Clamp(scroll / (float)maxScroll, 0f, 1f);
            var thumbRect = new RectangleF(trackX, trackY + (trackH - thumbH) * frac, trackW, thumbH);
            rt.FillRoundedRectangle(new RoundedRectangle(thumbRect, trackW / 2f, trackW / 2f), thb);
        }

        // ================= 左栏：组件列表 =================
        var items = m.Items;
        int total = items.Count;
        if (total == 0)
        {
            if (_hintFormat != null)
            {
                var pad = new RectangleF(layout.ComponentBox.X + 12f * sc, layout.ComponentBox.Y + 12f * sc,
                    Math.Max(1f, layout.ComponentBox.Width - 24f * sc), 18f * sc);
                rt.DrawText(m.EmptyText, _hintFormat, R(pad), secondaryBrush);
            }
        }
        else
        {
            for (int r = 0; r < layout.VisibleComponentRows; r++)
            {
                int idx = m.ScrollRow + r;
                if (idx >= total) break;
                var item = items[idx];
                var rowRect = WidgetManagerLayoutCalc.RowRect(layout.ComponentBox, layout, r, sc);
                float rowRadius = 6f * sc;
                if (idx == m.SelectedIndex)
                {
                    rt.FillRoundedRectangle(new RoundedRectangle(rowRect, rowRadius, rowRadius), accentTintBrush);
                    // 选中行：静态边缘 rimlight 轮廓高光（统一 Liquid Glass 视觉）
                    LiquidGlass.DrawRimlight(rt, rowRect, rowRadius, sc, light, owner.AccentR, owner.AccentG, owner.AccentB, -0.6f, -0.6f, 0.5f);
                }
                if (idx == m.HoverIndex)
                {
                    DrawHover("mgr:row:" + idx, rowRect, rowRadius);
                }

                float textX = rowRect.X + 12f * sc;
                float textW = WidgetManagerLayoutCalc.ComponentTextWidth(rowRect, sc);
                if (_rowNameFormat != null)
                {
                    rt.DrawText(item.Name, _rowNameFormat,
                        new Rect(textX, rowRect.Y + 6f * sc, textW, 20f * sc), textBrush);
                }
                if (_rowSubFormat != null)
                {
                    string ver = item.Version.Length > 0 ? "v" + item.Version : "v?";
                    string tier = item.IsolationTier.ToLowerInvariant() switch
                    {
                        "inproc" => "内置",
                        "quickjs-vm" => "QuickJS",
                        _ => item.IsolationTier,
                    };
                    string sub = $"{ver} · {tier} · 实例 {item.RunningCount}/{item.InstanceCount}";
                    rt.DrawText(sub, _rowSubFormat,
                        new Rect(textX, rowRect.Y + 28f * sc, textW, 16f * sc), secondaryBrush);
                }

                // 启用开关（点击切换该组件所有实例的显隐）
                var sw = WidgetManagerLayoutCalc.SwitchRect(rowRect, sc);
                bool swHover = m.HoverControl == WidgetManagerScene.ControlSwitch && m.HoverControlIndex == idx;
                float swR = sw.Height / 2f;
                if (swHover)
                {
                    // 开关悬浮：玻璃边缘亮线环绕开关（外扩少许，轨道与滑块保持清晰）
                    float halo = 5f * sc;
                    DrawHover("mgr:sw:" + idx,
                        new RectangleF(sw.X - halo, sw.Y - halo, sw.Width + halo * 2f, sw.Height + halo * 2f), swR + halo);
                }
                if (item.Enabled)
                {
                    rt.FillRoundedRectangle(new RoundedRectangle(sw, swR, swR), accentBrush);
                    // 开关（开）：静态边缘 rimlight 轮廓高光
                    LiquidGlass.DrawRimlight(rt, sw, swR, sc, light, owner.AccentR, owner.AccentG, owner.AccentB, -0.6f, -0.6f, 0.45f);
                }
                else
                {
                    using var off = rt.CreateSolidColorBrush(light ? C(0, 0, 0, 40) : C(255, 255, 255, 52));
                    rt.FillRoundedRectangle(new RoundedRectangle(sw, swR, swR), off);
                }
                float knobR = (sw.Height - 6f * sc) / 2f;
                float knobCy = sw.Y + sw.Height / 2f;
                float knobCx = item.Enabled ? sw.Right - 3f * sc - knobR : sw.X + 3f * sc + knobR;
                var knobRect = new RectangleF(knobCx - knobR, knobCy - knobR, knobR * 2f, knobR * 2f);
                rt.FillRoundedRectangle(new RoundedRectangle(knobRect, knobR, knobR), item.Enabled ? whiteBrush : knobOffBrush);

                // 「增加托盘」：每次点击为组件新增一个实例并立即启动
                var add = WidgetManagerLayoutCalc.AddRect(rowRect, sc);
                bool addHover = m.HoverControl == WidgetManagerScene.ControlAdd && m.HoverControlIndex == idx;
                rt.FillRoundedRectangle(new RoundedRectangle(add, 11f * sc, 11f * sc), controlBgBrush);
                if (addHover) DrawHover("mgr:add:" + idx, add, 11f * sc);
                // 悬浮反馈仅由玻璃边缘亮线承担，静态描边保持不变
                rt.DrawRoundedRectangle(new RoundedRectangle(add, 11f * sc, 11f * sc), listBorderBrush, 1f * sc);
                // 静态边缘 rimlight 轮廓高光（统一 Liquid Glass 视觉）
                LiquidGlass.DrawRimlight(rt, add, 11f * sc, sc, light, owner.AccentR, owner.AccentG, owner.AccentB, -0.6f, -0.6f, 0.4f);
                if (_badgeFormat != null)
                {
                    rt.DrawText("增加托盘", _badgeFormat, R(add), addHover ? accentBrush : textBrush);
                }
            }
            DrawScrollbar(layout.ComponentBox, total, layout.VisibleComponentRows, m.ScrollRow);
        }

        // ================= 右栏：实例管理 =================
        var insts = m.Instances;
        int instTotal = insts.Count;
        if (instTotal == 0)
        {
            if (_hintFormat != null)
            {
                var pad = new RectangleF(layout.InstanceBox.X + 12f * sc, layout.InstanceBox.Y + 12f * sc,
                    Math.Max(1f, layout.InstanceBox.Width - 24f * sc), 18f * sc);
                rt.DrawText(m.InstanceEmptyText, _hintFormat, R(pad), secondaryBrush);
            }
        }
        else
        {
            for (int r = 0; r < layout.VisibleInstanceRows; r++)
            {
                int idx = m.InstanceScrollRow + r;
                if (idx >= instTotal) break;
                var inst = insts[idx];
                var rowRect = WidgetManagerLayoutCalc.RowRect(layout.InstanceBox, layout, r, sc);
                float rowRadius = 6f * sc;
                if (idx == m.InstanceHover)
                {
                    DrawHover("mgr:inst:" + idx, rowRect, rowRadius);
                }

                float textX = rowRect.X + 12f * sc;
                float textW = WidgetManagerLayoutCalc.InstanceTextWidth(rowRect, sc);
                if (_rowNameFormat != null)
                {
                    rt.DrawText(inst.Name, _rowNameFormat,
                        new Rect(textX, rowRect.Y + 6f * sc, textW, 20f * sc), textBrush);
                }
                if (_rowSubFormat != null)
                {
                    rt.DrawText(inst.Detail, _rowSubFormat,
                        new Rect(textX, rowRect.Y + 26f * sc, textW, 16f * sc), secondaryBrush);
                    rt.DrawText(inst.Resource, _rowSubFormat,
                        new Rect(textX, rowRect.Y + 42f * sc, textW, 16f * sc), secondaryBrush);
                }

                // 状态标签：运行中（强调色）/ 已关闭（描边）
                var badge = WidgetManagerLayoutCalc.StateBadgeRect(rowRect, sc);
                float badgeR = badge.Height / 2f;
                if (inst.Running)
                {
                    rt.FillRoundedRectangle(new RoundedRectangle(badge, badgeR, badgeR), accentBrush);
                    // 状态徽章（运行中）：静态边缘 rimlight 轮廓高光
                    LiquidGlass.DrawRimlight(rt, badge, badgeR, sc, light, owner.AccentR, owner.AccentG, owner.AccentB, -0.6f, -0.6f, 0.45f);
                    if (_badgeFormat != null) rt.DrawText("运行中", _badgeFormat, R(badge), whiteBrush);
                }
                else
                {
                    rt.DrawRoundedRectangle(new RoundedRectangle(badge, badgeR, badgeR), listBorderBrush, 1f * sc);
                    if (_badgeFormat != null) rt.DrawText("已关闭", _badgeFormat, R(badge), secondaryBrush);
                }

                // 快速关闭 / 重新启动
                var action = WidgetManagerLayoutCalc.ActionRect(rowRect, sc);
                bool actHover = m.HoverControl == WidgetManagerScene.ControlInstanceAction && m.HoverControlIndex == idx;
                rt.FillRoundedRectangle(new RoundedRectangle(action, 6f * sc, 6f * sc), controlBgBrush);
                if (actHover) DrawHover("mgr:act:" + idx, action, 6f * sc);
                rt.DrawRoundedRectangle(new RoundedRectangle(action, 6f * sc, 6f * sc), listBorderBrush, 1f * sc);
                // 静态边缘 rimlight 轮廓高光（统一 Liquid Glass 视觉）
                LiquidGlass.DrawRimlight(rt, action, 6f * sc, sc, light, owner.AccentR, owner.AccentG, owner.AccentB, -0.6f, -0.6f, 0.4f);
                if (_badgeFormat != null)
                {
                    rt.DrawText(inst.Running ? "关闭" : "启动", _badgeFormat, R(action), textBrush);
                }
            }
            DrawScrollbar(layout.InstanceBox, instTotal, layout.VisibleInstanceRows, m.InstanceScrollRow);
        }

        if (_hintFormat != null)
        {
            if (m.Footer.Length > 0)
                rt.DrawText(m.Footer, _hintFormat, R(layout.Footer), secondaryBrush);
            else if (m.Hint.Length > 0)
                rt.DrawText(m.Hint, _hintFormat, R(layout.Footer), secondaryBrush);
            if (m.Rejected.Length > 0)
                rt.DrawText(m.Rejected, _hintFormat, R(layout.Rejected), secondaryBrush);
        }

        _hoverAnim.EndFrame();
        rt.EndDraw();
    }

    private void DrawButtonBg(ID2D1HwndRenderTarget rt, RectangleF rect, int id, DialogScene s, bool light, bool bordered, Color4 accent, float radius, float sc)
    {
        bool pressed = s.PressedButton == id;
        Color4 fill = light ? C(255, 255, 255) : C(0x2D, 0x2D, 0x2D);
        if (pressed) fill = Mix(fill, light ? C(0, 0, 0) : C(255, 255, 255), light ? 0.11f : 0.16f);
        using var fillBrush = rt.CreateSolidColorBrush(fill);
        var rr = new RoundedRectangle(rect, radius, radius);
        rt.FillRoundedRectangle(rr, fillBrush);
        if (bordered)
        {
            using var borderBrush = rt.CreateSolidColorBrush(light ? C(0, 0, 0, 28) : C(255, 255, 255, 36));
            rt.DrawRoundedRectangle(rr, borderBrush, 1f * sc);
        }
    }

    private static Color4 Mix(Color4 a, Color4 b, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return new Color4(a.R + (b.R - a.R) * t, a.G + (b.G - a.G) * t, a.B + (b.B - a.B) * t, 1f);
    }

    public void Resize(int width, int height)
    {
        try
        {
            _rt?.Resize(new SizeI(Math.Max(1, width), Math.Max(1, height)));
        }
        catch
        {
            // 保留旧目标
        }
    }

    public void Dispose()
    {
        DisposeFormats();
        _rt?.Dispose();
        _rt = null;
        _factory.Dispose();
        _dwrite.Dispose();
    }
}
