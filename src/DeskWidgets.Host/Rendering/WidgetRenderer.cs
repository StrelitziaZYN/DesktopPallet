using System.Diagnostics;
using DeskWidgets.Core;
using DeskWidgets.Host.Interop;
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

namespace DeskWidgets.Host.Rendering;

/// <summary>
/// 原生渲染管线：D3D11 (BGRA) → DirectComposition 视觉树 → D2D DeviceContext 指向 Composition SwapChain。
/// 透明背景 + 逐像素 alpha 由预乘 alpha 的合成交换链提供；全部坐标为物理像素（D2D DPI 固定 96）。
/// 托盘窗口 = 显示区（整数倍桌面网格）+ 四边各 2/5 格外延工具区；
/// 外延区放标题 / 关闭 / 更改路径 / 透明度（默认 80%）/ 右侧滚动条。
/// </summary>
internal sealed class WidgetRenderer : IDisposable
{
    private readonly IntPtr _hwnd;
    private ID3D11Device _device = null!;
    private ID3D11DeviceContext _context = null!;
    private IDXGIDevice _dxgiDevice = null!;
    private IDCompositionDevice _dcompDevice = null!;
    private IDCompositionTarget _dcompTarget = null!;
    private IDCompositionVisual _visual = null!;
    private ID2D1Factory1 _d2dFactory = null!;
    private ID2D1Device _d2dDevice = null!;
    private ID2D1DeviceContext _dc = null!;
    private IDWriteFactory _dwrite = null!;
    private IDXGISwapChain1? _swapChain;
    private ID2D1Bitmap1? _targetBitmap;

    private IDWriteTextFormat? _labelFormat;
    private IDWriteTextFormat? _glyphFormat;
    private IDWriteTextFormat? _hintFormat;
    private IDWriteTextFormat? _titleFormat;
    private IDWriteTextFormat? _titleGlyphFormat;
    private IDWriteTextFormat? _btnGlyphFormat;
    private IDWriteTextFormat? _btnGlyphSmallFormat;
    private IDWriteTextFormat? _popLabelFormat;
    private IDWriteTextFormat? _popValueFormat;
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

        var levels = new[] { D3DFeatureLevel.Level_11_1, D3DFeatureLevel.Level_11_0, D3DFeatureLevel.Level_10_1, D3DFeatureLevel.Level_10_0 };
        const DeviceCreationFlags flags = DeviceCreationFlags.BgraSupport;
        var result = D3D11.D3D11CreateDevice(IntPtr.Zero, D3DDriverType.Hardware, flags, levels, out _device!, out _context!);
        string driver = "hardware";
        if (result.Failure)
        {
            result = D3D11.D3D11CreateDevice(IntPtr.Zero, D3DDriverType.Warp, flags, levels, out _device!, out _context!);
            driver = "warp";
            result.CheckError();
        }

        _dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        _dcompDevice = DComp.DCompositionCreateDevice<IDCompositionDevice>(_dxgiDevice);
        _dcompDevice.CreateTargetForHwnd(_hwnd, true, out _dcompTarget);
        _visual = _dcompDevice.CreateVisual();
        _dcompTarget.SetRoot(_visual);

        _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>(Vortice.Direct2D1.FactoryType.SingleThreaded);
        _d2dDevice = _d2dFactory.CreateDevice(_dxgiDevice);
        _dc = _d2dDevice.CreateDeviceContext(DeviceContextOptions.None);
        _dc.SetDpi(96f, 96f); // 物理像素坐标
        _dwrite = DWrite.DWriteCreateFactory<IDWriteFactory>();

        InitInfo = $"d3d={driver}; swapchain=composition(premultiplied); d2d=dpi96; chrome=2/5-grid";
        CreateSwapChain(width, height);
    }

    private void CreateSwapChain(int width, int height)
    {
        using var factory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(false);
        var desc = new SwapChainDescription1(
            (uint)Math.Max(1, width), (uint)Math.Max(1, height),
            Format.B8G8R8A8_UNorm,
            false,
            Usage.RenderTargetOutput,
            2,
            Scaling.Stretch,
            SwapEffect.FlipSequential,
            DxgiAlphaMode.Premultiplied);
        _swapChain = factory.CreateSwapChainForComposition(_device, desc);
        _visual.SetContent(_swapChain).CheckError();
        _dcompDevice.Commit().CheckError();
        CreateTargetBitmap();
    }

    private void CreateTargetBitmap()
    {
        _targetBitmap?.Dispose();
        using var backBuffer = _swapChain!.GetBuffer<IDXGISurface>(0);
        var props = new BitmapProperties1(
            new PixelFormat(Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied),
            96f, 96f,
            BitmapOptions.Target | BitmapOptions.CannotDraw);
        _targetBitmap = _dc.CreateBitmapFromDxgiSurface(backBuffer, props);
        _dc.Target = _targetBitmap;
    }

    /// <summary>
    /// 保证合成画布不小于指定尺寸：画布预留成长空间，窗口拖动缩放时无需每个网格步都重建交换链，
    /// 从而消除缩放闪烁（窗口只裁剪画布）。仅在需要扩张时重建。
    /// </summary>
    /// <summary>保证合成画布不小于指定尺寸；返回是否重建了交换链目标（重建后调用方需立即补一帧，避免空白帧闪烁）。</summary>
    public bool EnsureCanvas(int minWidth, int minHeight)
    {
        minWidth = Math.Max(1, minWidth);
        minHeight = Math.Max(1, minHeight);
        if (_swapChain != null && Width >= minWidth && Height >= minHeight) return false;
        int width = Math.Max(minWidth, Width);
        int height = Math.Max(minHeight, Height);
        Width = width;
        Height = height;
        try
        {
            _targetBitmap?.Dispose();
            _targetBitmap = null;
            _swapChain!.ResizeBuffers(2, (uint)width, (uint)height, Format.B8G8R8A8_UNorm, SwapChainFlags.None).CheckError();
            CreateTargetBitmap();
        }
        catch
        {
            try
            {
                _targetBitmap?.Dispose();
                _targetBitmap = null;
                _swapChain?.Dispose();
                _swapChain = null;
                CreateSwapChain(width, height);
            }
            catch
            {
                // 保留旧链；下一帧尝试恢复
            }
        }
        return true;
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

    private void EnsureTextFormats(float scale, float iconSizePx)
    {
        if (Math.Abs(_formatScale - scale) < 0.001f
            && Math.Abs(_formatIconSize - iconSizePx) < 0.5f
            && _labelFormat != null)
        {
            return;
        }
        DisposeTextFormats();

        _labelFormat = _dwrite.CreateTextFormat("Segoe UI", FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 12f * scale);
        _labelFormat.WordWrapping = WordWrapping.Wrap;
        _labelFormat.TextAlignment = TextAlignment.Center;
        _labelFormat.ParagraphAlignment = ParagraphAlignment.Near;
        _labelFormat.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character, Delimiter = 0x2026, DelimiterCount = 1 }, null);

        _glyphFormat = _dwrite.CreateTextFormat("Segoe MDL2 Assets", FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, Math.Max(8f, iconSizePx * 0.72f));
        _glyphFormat.WordWrapping = WordWrapping.NoWrap;
        _glyphFormat.TextAlignment = TextAlignment.Center;
        _glyphFormat.ParagraphAlignment = ParagraphAlignment.Center;

        _hintFormat = _dwrite.CreateTextFormat("Segoe UI", FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 11.5f * scale);
        _hintFormat.TextAlignment = TextAlignment.Center;
        _hintFormat.ParagraphAlignment = ParagraphAlignment.Center;

        _titleFormat = _dwrite.CreateTextFormat("Segoe UI", FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, 13f * scale);
        _titleFormat.WordWrapping = WordWrapping.NoWrap;
        _titleFormat.TextAlignment = TextAlignment.Leading;
        _titleFormat.ParagraphAlignment = ParagraphAlignment.Center;
        _titleFormat.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character, Delimiter = 0x2026, DelimiterCount = 1 }, null);

        // 底部三个图标（标题文件夹 / 更改路径 / 透明度）统一字号，保证视觉高度一致
        _titleGlyphFormat = _dwrite.CreateTextFormat("Segoe MDL2 Assets", FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 17f * scale);
        _titleGlyphFormat.WordWrapping = WordWrapping.NoWrap;
        _titleGlyphFormat.TextAlignment = TextAlignment.Center;
        _titleGlyphFormat.ParagraphAlignment = ParagraphAlignment.Center;

        _btnGlyphFormat = _dwrite.CreateTextFormat("Segoe MDL2 Assets", FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 17f * scale);
        _btnGlyphFormat.WordWrapping = WordWrapping.NoWrap;
        _btnGlyphFormat.TextAlignment = TextAlignment.Center;
        _btnGlyphFormat.ParagraphAlignment = ParagraphAlignment.Center;

        _btnGlyphSmallFormat = _dwrite.CreateTextFormat("Segoe MDL2 Assets", FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 9.5f * scale);
        _btnGlyphSmallFormat.WordWrapping = WordWrapping.NoWrap;
        _btnGlyphSmallFormat.TextAlignment = TextAlignment.Center;
        _btnGlyphSmallFormat.ParagraphAlignment = ParagraphAlignment.Center;

        _popLabelFormat = _dwrite.CreateTextFormat("Segoe UI", FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 11.5f * scale);
        _popLabelFormat.WordWrapping = WordWrapping.NoWrap;
        _popLabelFormat.TextAlignment = TextAlignment.Leading;
        _popLabelFormat.ParagraphAlignment = ParagraphAlignment.Center;

        _popValueFormat = _dwrite.CreateTextFormat("Segoe UI", FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, 11.5f * scale);
        _popValueFormat.WordWrapping = WordWrapping.NoWrap;
        _popValueFormat.TextAlignment = TextAlignment.Trailing;
        _popValueFormat.ParagraphAlignment = ParagraphAlignment.Center;

        _formatScale = scale;
        _formatIconSize = iconSizePx;
    }

    private void DisposeTextFormats()
    {
        _labelFormat?.Dispose(); _labelFormat = null;
        _labelHeightCache.Clear();
        _glyphFormat?.Dispose(); _glyphFormat = null;
        _hintFormat?.Dispose(); _hintFormat = null;
        _titleFormat?.Dispose(); _titleFormat = null;
        _titleGlyphFormat?.Dispose(); _titleGlyphFormat = null;
        _btnGlyphFormat?.Dispose(); _btnGlyphFormat = null;
        _btnGlyphSmallFormat?.Dispose(); _btnGlyphSmallFormat = null;
        _popLabelFormat?.Dispose(); _popLabelFormat = null;
        _popValueFormat?.Dispose(); _popValueFormat = null;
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
            using var layout = _dwrite.CreateTextLayout(title, _titleFormat, 4096f, 100f);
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
            using var layout = _dwrite.CreateTextLayout(text, _labelFormat, Math.Max(1f, width), 4096f);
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

    private static Color4 C(byte r, byte g, byte b, byte a = 255) => new(r / 255f, g / 255f, b / 255f, a / 255f);

    private static void FillRound(ID2D1DeviceContext dc, System.Drawing.RectangleF rect, float radius, ID2D1Brush brush)
    {
        if (rect.Width <= 0f || rect.Height <= 0f) return;
        dc.FillRoundedRectangle(new RoundedRectangle(rect, radius, radius), brush);
    }

    public void Draw(WidgetScene s)
    {
        var frameWatch = Stopwatch.StartNew();
        EnsureTextFormats(s.Scale, s.IconSize);
        var dc = _dc;
        float scale = Math.Max(0.5f, s.Scale);

        dc.BeginDraw();
        dc.Clear(new Color4(0, 0, 0, 0));

        float w = s.Width, h = s.Height;
        float radius = 14f * scale;
        var panelRect = new System.Drawing.RectangleF(0.5f * scale, 0.5f * scale,
            Math.Max(1f, w - 1f * scale), Math.Max(1f, h - 1f * scale));

        byte panelAlpha = (byte)Math.Round(255f * Math.Clamp(s.BackgroundOpacity, 0f, 1f));
        Color4 panelColor = s.IsLight ? C(250, 250, 250, panelAlpha) : C(28, 31, 40, panelAlpha);
        using (var bg = dc.CreateSolidColorBrush(panelColor))
        {
            dc.FillRoundedRectangle(new RoundedRectangle(panelRect, radius, radius), bg);
        }
        Color4 borderColor = s.IsLight ? C(0, 0, 0, 34) : C(255, 255, 255, 42);
        using (var border = dc.CreateSolidColorBrush(borderColor))
        {
            dc.DrawRoundedRectangle(new RoundedRectangle(panelRect, radius, radius), border, 1f * scale);
        }

        Color4 textColor = s.IsLight ? C(0x14, 0x18, 0x1F) : C(0xF5, 0xF7, 0xFA);
        using var textBrush = dc.CreateSolidColorBrush(textColor);

        float cellW = s.Metrics.CellWidth;
        float cellH = s.Metrics.CellHeight;
        int cols = Math.Max(1, s.Columns);
        int total = s.Items.Count;
        float iconSize = s.IconSize;
        float labelFontPx = 12f * scale;
        float lineH = labelFontPx * 1.34f;
        float extX = s.ExtX;
        float extY = s.ExtY;
        float gridW = s.GridWidth;
        float gridH = s.GridHeight;
        float titleTextW = MeasureTitleWidth(s.Title, scale);

        // ---- 显示区（文件夹内容，裁剪在整数倍网格矩形内）----
        if (gridW > 1f && gridH > 1f)
        {
            // 图标按桌面位置略高 5px（视觉上贴齐桌面图标行），顶部裁剪相应放宽到外延带内
            float clipTop = s.ScrollOffset <= 0.5f ? Math.Max(0f, extY - 8f * scale) : extY;
            dc.PushAxisAlignedClip(new Vortice.RawRectF(extX, clipTop, extX + gridW, extY + gridH), AntialiasMode.Aliased);

            if (total > 0)
            {
                int totalRows = (total + cols - 1) / cols;
                int firstRow = Math.Max(0, (int)Math.Floor(s.ScrollOffset / cellH));
                int lastRow = Math.Min(totalRows - 1, (int)Math.Ceiling((s.ScrollOffset + gridH) / cellH));

                using var hoverBrush = dc.CreateSolidColorBrush(s.IsLight ? C(0, 0, 0, 15) : C(255, 255, 255, 24));
                using var selBrush = dc.CreateSolidColorBrush(C(s.AccentR, s.AccentG, s.AccentB, (byte)(s.IsLight ? 40 : 56)));
                using var selBorderBrush = dc.CreateSolidColorBrush(C(s.AccentR, s.AccentG, s.AccentB, 190));
                using var loadingBrush = dc.CreateSolidColorBrush(s.IsLight ? C(0, 0, 0, 16) : C(255, 255, 255, 20));

                for (int row = firstRow; row <= lastRow; row++)
                {
                    for (int col = 0; col < cols; col++)
                    {
                        int index = row * cols + col;
                        if (index >= total) break;
                        var item = s.Items[index];

                        float cellX = extX + col * cellW;
                        float cellY = extY + row * cellH - s.ScrollOffset;
                        if (cellY + cellH < extY - 1f || cellY > extY + gridH + 1f) continue;

                        // 与 Windows 桌面图标垂直节奏一致：图标盒相对单元格略微上探，使图标字形顶部与桌面图标行对齐
                        float iconTop = cellY - 5.1f * scale;
                        float iconLeft = cellX + (cellW - iconSize) / 2f;

                        float labelTop = iconTop + iconSize + 5.0f * scale;
                        float labelBottomLimit = cellY + cellH - 2f * scale;
                        float labelH = Math.Max(0f, labelBottomLimit - labelTop);

                        // 悬停/选中底色与图标盒、标签对齐：顶部覆盖到图标盒顶部（避免图标探出高亮底色之外），
                        // 底部贴齐该条目实际标签排版的底部（并留少量内边距），而不是固定拉到整格底部，
                        // 这样单行/多行标签下选中框都紧贴内容，也不会靠近下一行图标。
                        float frameBottom = labelBottomLimit;
                        bool highlight = index == s.SelectedIndex || index == s.HoverIndex;
                        if (highlight && labelH > 1f)
                        {
                            float textH = MeasureLabelHeight(item.Name, Math.Max(1f, cellW - 4f * scale));
                            frameBottom = textH > 0f
                                ? Math.Min(labelBottomLimit, labelTop + textH + 4f * scale)
                                : Math.Min(labelBottomLimit, labelTop + lineH + 4f * scale);
                        }
                        var cellRect = new System.Drawing.RectangleF(cellX + 2f * scale, iconTop,
                            Math.Max(1f, cellW - 4f * scale),
                            Math.Max(1f, frameBottom - iconTop));
                        float cellRadius = 7f * scale;

                        if (index == s.SelectedIndex)
                        {
                            dc.FillRoundedRectangle(new RoundedRectangle(cellRect, cellRadius, cellRadius), selBrush);
                            dc.DrawRoundedRectangle(new RoundedRectangle(cellRect, cellRadius, cellRadius), selBorderBrush, 1f * scale);
                        }
                        else if (index == s.HoverIndex)
                        {
                            dc.FillRoundedRectangle(new RoundedRectangle(cellRect, cellRadius, cellRadius), hoverBrush);
                        }

                        if (_bitmaps.TryGetValue(item.Path, out var bmp))
                        {
                            float bw = bmp.Size.Width, bh = bmp.Size.Height;
                            dc.DrawBitmap(bmp, new Rect(iconLeft, iconTop, iconSize, iconSize), 1f, BmpInterp.Linear, new Rect(0, 0, bw, bh));
                        }
                        else
                        {
                            float ph = iconSize * 0.72f;
                            var phRect = new System.Drawing.RectangleF(cellX + (cellW - ph) / 2f, iconTop + (iconSize - ph) / 2f, ph, ph);
                            dc.FillRoundedRectangle(new RoundedRectangle(phRect, 7f * scale, 7f * scale), loadingBrush);
                        }

                        if (labelH > 1f)
                        {
                            var labelRect = new Rect(cellX + 2f * scale, labelTop, cellW - 4f * scale, labelH);
                            dc.DrawText(item.Name, _labelFormat!, labelRect, textBrush);
                        }
                    }
                }
            }
            else if (_hintFormat != null)
            {
                using var emptyBrush = dc.CreateSolidColorBrush(s.IsLight ? C(0x5B, 0x5B, 0x5B, 200) : C(0xB0, 0xB0, 0xB0, 200));
                dc.DrawText(s.EmptyText, _hintFormat, new Rect(extX + 8f * scale, extY, Math.Max(1f, gridW - 16f * scale), gridH), emptyBrush);
            }

            dc.PopAxisAlignedClip();
        }

        // 存下与本帧绘制完全一致的布局（含标题实测宽度），输入命中检测必须以此为准
        var chrome = _chrome = TrayChrome.Compute(w, h, scale, extX, extY, gridH, titleTextW);

        // ---- 右侧滚动条（内容溢出时，仅此一条自绘滚动条）----
        if (s.MaxScroll > 0.5f && chrome.ScrollTrack.Height > 1f)
        {
            float trackW = chrome.ScrollTrack.Width;
            float trackH = chrome.ScrollTrack.Height;
            float trackR = trackW / 2f;
            using var trackBrush = dc.CreateSolidColorBrush(s.IsLight ? C(0, 0, 0, 26) : C(255, 255, 255, 30));
            using var thumbBrush = dc.CreateSolidColorBrush(s.IsLight ? C(0, 0, 0, 105) : C(255, 255, 255, 155));
            FillRound(dc, chrome.ScrollTrack, trackR, trackBrush);
            float contentH = trackH + s.MaxScroll;
            float thumbH = Math.Max(22f * scale, trackH * (trackH / Math.Max(1f, contentH)));
            float thumbY = chrome.ScrollTrack.Y + (s.ScrollOffset / s.MaxScroll) * (trackH - thumbH);
            var thumbRect = new System.Drawing.RectangleF(chrome.ScrollTrack.X, thumbY, trackW, thumbH);
            FillRound(dc, thumbRect, trackR, thumbBrush);
        }

        // ---- 外延工具区：顶部左标题 / 顶部右关闭 / 左下更改路径 / 右下透明度 ----
        using var hoverBg = dc.CreateSolidColorBrush(s.IsLight ? C(0, 0, 0, 15) : C(255, 255, 255, 26));
        using var pressBg = dc.CreateSolidColorBrush(s.IsLight ? C(0, 0, 0, 28) : C(255, 255, 255, 44));
        using var iconBrush = dc.CreateSolidColorBrush(s.IsLight ? C(0x2B, 0x31, 0x3C) : C(0xE6, 0xEA, 0xF2));
        float btnRadius = 7f * scale;

        void DrawButtonBg(System.Drawing.RectangleF rect, int id)
        {
            if (s.PressedButton == id)
                FillRound(dc, rect, btnRadius, pressBg);
            else if (s.HoverButton == id)
                FillRound(dc, rect, btnRadius, hoverBg);
        }

        // 底部三个图标（标题文件夹 / 更改路径 / 透明度）统一图标盒：同一尺寸、同一垂直中心，避免高低与大小不一。
        // 尺寸来源与 TrayChrome.Compute 共用常量，保证标题阴影框宽度与文字排版严格一致、不截断。
        float iconBox = TrayChrome.IconBoxFactor * scale;
        // 三个底部按钮高度相同（btn），用同一公式求图标盒顶边，保证严格落在同一水平线。
        float IconTop(System.Drawing.RectangleF r) => r.Y + (r.Height - iconBox) / 2f;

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
            dc.DrawText("\uE8B7", _titleGlyphFormat!, new Rect(startX, IconTop(chrome.Title), iconBox, iconBox), iconBrush);
            if (showText)
            {
                // 留 1px 余量，避免实测宽度与 rect 宽度相等时浮点误差触发末字省略号截断；
                // 右侧有 padX 内边距空间，不影响整体居中与阴影框贴合。
                dc.DrawText(s.Title, _titleFormat!, new Rect(startX + iconBox + gap, chrome.Title.Y, tw + 1f * scale, chrome.Title.Height), textBrush);
            }
        }

        DrawButtonBg(chrome.Close, TrayButton.Close);
        dc.DrawText("\uE711", _btnGlyphFormat!, new Rect(chrome.Close.X, chrome.Close.Y, chrome.Close.Width, chrome.Close.Height), iconBrush);

        DrawButtonBg(chrome.Path, TrayButton.Path);
        dc.DrawText("\uE838", _btnGlyphFormat!, new Rect(chrome.Path.X + (chrome.Path.Width - iconBox) / 2f, IconTop(chrome.Path), iconBox, iconBox), iconBrush);
        // 角标收进主图标右下角，不越出按钮盒，避免视觉上比另外两个图标更大
        dc.DrawText("\uE70F", _btnGlyphSmallFormat!, new Rect(chrome.Path.X + (chrome.Path.Width - iconBox) / 2f + iconBox * 0.55f, IconTop(chrome.Path) + iconBox * 0.55f, iconBox * 0.5f, iconBox * 0.5f), iconBrush);

        DrawButtonBg(chrome.Opacity, TrayButton.Opacity);
        {
            float cx = chrome.Opacity.X + chrome.Opacity.Width / 2f;
            float cy = chrome.Opacity.Y + chrome.Opacity.Height / 2f;
            float r = iconBox / 2f;
            var circleRect = new System.Drawing.RectangleF(cx - r, cy - r, r * 2f, r * 2f);
            dc.DrawRoundedRectangle(new RoundedRectangle(circleRect, r, r), iconBrush, 1.5f * scale);
            dc.PushAxisAlignedClip(new Vortice.RawRectF(cx, cy - r, cx + r, cy + r), AntialiasMode.Aliased);
            dc.FillRoundedRectangle(new RoundedRectangle(circleRect, r, r), iconBrush);
            dc.PopAxisAlignedClip();
        }

        // ---- 透明度气泡（默认 80%，20%–100%）----
        if (s.OpacityPopoverOpen)
        {
            var pop = chrome.Popover;
            using var popShadow = dc.CreateSolidColorBrush(C(0, 0, 0, (byte)(s.IsLight ? 28 : 55)));
            var shadowRect = new System.Drawing.RectangleF(pop.X - 1f * scale, pop.Y + 2f * scale, pop.Width + 2f * scale, pop.Height + 1f * scale);
            dc.FillRoundedRectangle(new RoundedRectangle(shadowRect, 11f * scale, 11f * scale), popShadow);
            using var popBg = dc.CreateSolidColorBrush(s.IsLight ? C(250, 251, 253, 248) : C(32, 34, 42, 248));
            FillRound(dc, pop, 10f * scale, popBg);
            using var popBorder = dc.CreateSolidColorBrush(s.IsLight ? C(0, 0, 0, 30) : C(255, 255, 255, 46));
            dc.DrawRoundedRectangle(new RoundedRectangle(pop, 10f * scale, 10f * scale), popBorder, 1f * scale);

            int percent = (int)Math.Round(Math.Clamp(s.BackgroundOpacity, WidgetLimits.MinBackgroundOpacity, WidgetLimits.MaxBackgroundOpacity) * 100.0);
            float padX = 12f * scale;
            dc.DrawText("背景不透明度", _popLabelFormat!, new Rect(pop.X + padX, pop.Y + 10f * scale, pop.Width - padX * 2f - 40f * scale, 18f * scale), textBrush);
            dc.DrawText(percent + "%", _popValueFormat!, new Rect(pop.X + pop.Width - padX - 44f * scale, pop.Y + 10f * scale, 44f * scale, 18f * scale), textBrush);

            var track = chrome.SliderTrack;
            float trackR = track.Height / 2f;
            using var trackBg = dc.CreateSolidColorBrush(s.IsLight ? C(0, 0, 0, 34) : C(255, 255, 255, 52));
            FillRound(dc, track, trackR, trackBg);

            float t = (float)((Math.Clamp(s.BackgroundOpacity, WidgetLimits.MinBackgroundOpacity, WidgetLimits.MaxBackgroundOpacity) - WidgetLimits.MinBackgroundOpacity)
                / (WidgetLimits.MaxBackgroundOpacity - WidgetLimits.MinBackgroundOpacity));
            using var accentBrush = dc.CreateSolidColorBrush(C(s.AccentR, s.AccentG, s.AccentB));
            using var knobBrush = dc.CreateSolidColorBrush(s.IsLight ? C(0x14, 0x18, 0x1F) : C(0xF5, 0xF7, 0xFA));
            float knobR = 6f * scale;
            float knobX = track.X + t * track.Width;
            float knobY = track.Y + track.Height / 2f;
            if (t > 0.001f)
            {
                var fillRect = new System.Drawing.RectangleF(track.X, track.Y, Math.Max(track.Height, knobX - track.X), track.Height);
                FillRound(dc, fillRect, trackR, accentBrush);
            }
            var knobRect = new System.Drawing.RectangleF(knobX - knobR, knobY - knobR, knobR * 2f, knobR * 2f);
            FillRound(dc, knobRect, knobR, knobBrush);
            using var knobRing = dc.CreateSolidColorBrush(C(s.AccentR, s.AccentG, s.AccentB));
            float ringR = 2.2f * scale;
            FillRound(dc, new System.Drawing.RectangleF(knobX - ringR, knobY - ringR, ringR * 2f, ringR * 2f), ringR, knobRing);
        }

        // ---- 拖拽文件经过时的落点高亮 ----
        if (s.DropHighlight)
        {
            using var dropFill = dc.CreateSolidColorBrush(C(s.AccentR, s.AccentG, s.AccentB, (byte)26));
            using var dropBorder = dc.CreateSolidColorBrush(C(s.AccentR, s.AccentG, s.AccentB, 220));
            float inset = 1.5f * scale;
            var dropRect = new System.Drawing.RectangleF(inset, inset, Math.Max(1f, w - inset * 2f), Math.Max(1f, h - inset * 2f));
            dc.FillRoundedRectangle(new RoundedRectangle(dropRect, radius, radius), dropFill);
            dc.DrawRoundedRectangle(new RoundedRectangle(dropRect, radius, radius), dropBorder, 3f * scale);
        }

        dc.EndDraw();
        _swapChain!.Present(1, PresentFlags.None);

        RenderCount++;
        RenderMsTotal += frameWatch.Elapsed.TotalMilliseconds;
    }

    public void Dispose()
    {
        DisposeTextFormats();
        ClearIcons();
        _targetBitmap?.Dispose();
        _swapChain?.Dispose();
        _visual?.Dispose();
        _dcompTarget?.Dispose();
        _dc?.Dispose();
        _d2dDevice?.Dispose();
        _d2dFactory?.Dispose();
        _dwrite?.Dispose();
        _dcompDevice?.Dispose();
        _dxgiDevice?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
    }
}
