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

    public static DialogLayout Compute(int width, int height, float scale)
    {
        float s = Math.Max(0.5f, scale);
        float mx = 20f * s;
        float top = 16f * s;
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
    private float _fmtScale = -1f;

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
    }

    public void Draw(DialogScene s)
    {
        var rt = _rt;
        if (rt == null) return;
        EnsureFormats(s.Scale);
        float sc = Math.Max(0.5f, s.Scale);
        var layout = s.Layout;
        bool light = s.IsLight;

        Color4 bg = light ? C(0xF3, 0xF3, 0xF3) : C(0x20, 0x20, 0x20);
        Color4 text = light ? C(0x14, 0x18, 0x1F) : C(0xF5, 0xF7, 0xFA);
        Color4 secondary = light ? C(0x5B, 0x5B, 0x5B) : C(0xB8, 0xBC, 0xC4);
        Color4 editBg = light ? C(255, 255, 255) : C(0x2B, 0x2B, 0x2B);
        Color4 editBorder = light ? C(0, 0, 0, 34) : C(255, 255, 255, 40);
        Color4 accent = C(s.AccentR, s.AccentG, s.AccentB);

        rt.BeginDraw();
        rt.Clear(bg);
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
        if (_btnFormat != null)
        {
            rt.DrawText("取消", _btnFormat, R(layout.Cancel), textBrush);
        }

        // 主按钮（强调色）
        bool pressedPrimary = s.PressedButton == DialogButton.Primary;
        bool hoverPrimary = s.HoverButton == DialogButton.Primary;
        Color4 primaryColor = accent;
        if (pressedPrimary) primaryColor = Mix(accent, C(0, 0, 0), 0.22f);
        else if (hoverPrimary) primaryColor = Mix(accent, C(255, 255, 255), 0.12f);
        using (var primaryBrush = rt.CreateSolidColorBrush(primaryColor))
        {
            rt.FillRoundedRectangle(new RoundedRectangle(layout.Primary, radius, radius), primaryBrush);
        }
        if (_btnFormat != null)
        {
            using var whiteBrush = rt.CreateSolidColorBrush(C(255, 255, 255));
            rt.DrawText(s.PrimaryText, _btnFormat, R(layout.Primary), whiteBrush);
        }

        rt.EndDraw();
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

        Color4 bg = light ? C(0xF3, 0xF3, 0xF3) : C(0x20, 0x20, 0x20);
        Color4 text = light ? C(0x14, 0x18, 0x1F) : C(0xF5, 0xF7, 0xFA);
        Color4 secondary = light ? C(0x5B, 0x5B, 0x5B) : C(0xB8, 0xBC, 0xC4);
        Color4 listBg = light ? C(255, 255, 255) : C(0x2B, 0x2B, 0x2B);
        Color4 listBorder = light ? C(0, 0, 0, 34) : C(255, 255, 255, 40);
        Color4 accent = C(owner.AccentR, owner.AccentG, owner.AccentB);
        Color4 accentTint = light ? C(owner.AccentR, owner.AccentG, owner.AccentB, 28) : C(owner.AccentR, owner.AccentG, owner.AccentB, 48);
        Color4 accentSoft = light ? C(owner.AccentR, owner.AccentG, owner.AccentB, 46) : C(owner.AccentR, owner.AccentG, owner.AccentB, 72);
        Color4 hoverTint = light ? C(0, 0, 0, 12) : C(255, 255, 255, 20);
        Color4 controlBg = light ? C(255, 255, 255) : C(0x33, 0x33, 0x33);

        rt.BeginDraw();
        rt.Clear(bg);
        using var textBrush = rt.CreateSolidColorBrush(text);
        using var secondaryBrush = rt.CreateSolidColorBrush(secondary);
        using var accentBrush = rt.CreateSolidColorBrush(accent);
        using var accentTintBrush = rt.CreateSolidColorBrush(accentTint);
        using var accentSoftBrush = rt.CreateSolidColorBrush(accentSoft);
        using var hoverBrush = rt.CreateSolidColorBrush(hoverTint);
        using var listBgBrush = rt.CreateSolidColorBrush(listBg);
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
        var compRR = new RoundedRectangle(layout.ComponentBox, radius, radius);
        rt.FillRoundedRectangle(compRR, listBgBrush);
        rt.DrawRoundedRectangle(compRR, listBorderBrush, 1f * sc);
        var instRR = new RoundedRectangle(layout.InstanceBox, radius, radius);
        rt.FillRoundedRectangle(instRR, listBgBrush);
        rt.DrawRoundedRectangle(instRR, listBorderBrush, 1f * sc);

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
                }
                else if (idx == m.HoverIndex)
                {
                    rt.FillRoundedRectangle(new RoundedRectangle(rowRect, rowRadius, rowRadius), hoverBrush);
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
                if (item.Enabled)
                {
                    if (swHover)
                    {
                        Color4 hoverAccent = Mix(accent, C(255, 255, 255), 0.12f);
                        using var hb = rt.CreateSolidColorBrush(hoverAccent);
                        rt.FillRoundedRectangle(new RoundedRectangle(sw, swR, swR), hb);
                    }
                    else
                    {
                        rt.FillRoundedRectangle(new RoundedRectangle(sw, swR, swR), accentBrush);
                    }
                }
                else
                {
                    using var off = rt.CreateSolidColorBrush(swHover ? (light ? C(0, 0, 0, 58) : C(255, 255, 255, 74))
                        : (light ? C(0, 0, 0, 40) : C(255, 255, 255, 52)));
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
                if (addHover) rt.FillRoundedRectangle(new RoundedRectangle(add, 11f * sc, 11f * sc), accentSoftBrush);
                else rt.FillRoundedRectangle(new RoundedRectangle(add, 11f * sc, 11f * sc), controlBgBrush);
                rt.DrawRoundedRectangle(new RoundedRectangle(add, 11f * sc, 11f * sc), addHover ? accentBrush : listBorderBrush, 1f * sc);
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
                    rt.FillRoundedRectangle(new RoundedRectangle(rowRect, rowRadius, rowRadius), hoverBrush);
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
                if (actHover)
                {
                    Color4 hbColor = light ? C(0, 0, 0, 18) : C(255, 255, 255, 34);
                    using var hb = rt.CreateSolidColorBrush(hbColor);
                    rt.FillRoundedRectangle(new RoundedRectangle(action, 6f * sc, 6f * sc), hb);
                }
                else
                {
                    rt.FillRoundedRectangle(new RoundedRectangle(action, 6f * sc, 6f * sc), controlBgBrush);
                }
                rt.DrawRoundedRectangle(new RoundedRectangle(action, 6f * sc, 6f * sc), listBorderBrush, 1f * sc);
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

        rt.EndDraw();
    }

    private void DrawButtonBg(ID2D1HwndRenderTarget rt, RectangleF rect, int id, DialogScene s, bool light, bool bordered, Color4 accent, float radius, float sc)
    {
        bool hover = s.HoverButton == id;
        bool pressed = s.PressedButton == id;
        Color4 fill = light ? C(255, 255, 255) : C(0x2D, 0x2D, 0x2D);
        if (hover) fill = Mix(fill, light ? C(0, 0, 0) : C(255, 255, 255), light ? 0.05f : 0.08f);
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
