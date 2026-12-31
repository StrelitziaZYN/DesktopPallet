using System.Text;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;

namespace DesktopPallet.Render;

/// <summary>
/// 无头布局投影（D1-04）：把引擎产出的 <see cref="WidgetFrame"/> 按固定度量（96 DPI 基准、
/// 单元格默认 96×96、四边 2/5 格外延）投影为与设备无关的 <see cref="RenderDisplayList"/>。
///
/// 几何来源：
///  - 面板 / 显示区 / 条目网格 / 元素落位：复用 Core 的 <see cref="WidgetGeometry"/> 与
///    <see cref="WidgetGridLayout"/>（与宿主同源）；
///  - 8 区外延 chrome：按宿主 TrayChrome 的同一组公式与常量计算（本类不引用 Host，常量镜像于此）；
///    标题文字宽度在无头环境下用 <see cref="EstimateTextWidth"/> 估算（D1-05 接入文字测量后统一）。
/// 不读取真实桌面、不创建窗口、不依赖 D2D。
/// </summary>
internal static class HeadlessLayout
{
    // ---- 与宿主 Fluent2 / TrayChrome / WidgetRenderer 保持一致的布局常量（逻辑像素 @96 DPI）----
    private const float CornerPanel = 16f;
    private const float FontSizeBody = 12f;
    private const float InlineEditPad = 2f;
    private const float IconBoxFactor = 20f;
    private const float IconGapFactor = 6f;
    private const float TitlePadFactor = 7f;
    private const float ZoneButtonSize = 32f;
    private const float ZoneInset = 4f;

    private readonly record struct ChromeRects(
        RenderRect Title, RenderRect Close, RenderRect Settings, RenderRect ScrollTrack,
        RenderRect TopLeft, RenderRect Top, RenderRect BottomRight, RenderRect Left, RenderRect Right,
        RenderRect[] TopButtons);

    public static RenderDisplayList Build(WidgetFrame frame, RenderViewport vp)
    {
        var items = frame.Items ?? new List<WidgetFrameItem>();
        var dl = new RenderDisplayList { Columns = vp.Columns, Rows = vp.Rows };

        var grid = BuildGrid(items, vp.Columns);
        dl.TotalRows = grid.TotalRows;

        float s = (float)Math.Max(0.5, vp.Scale);
        float w = vp.Width, h = vp.Height;
        float extX = vp.ExtX, extY = vp.ExtY;
        float cellW = vp.CellWidth, cellH = vp.CellHeight;
        float gridW = Math.Max(1, vp.Columns) * cellW;
        float gridH = Math.Max(1, vp.Rows) * cellH;

        var entries = dl.Entries;

        // 1) 面板基底与功能区显示区
        entries.Add(new RenderEntry
        {
            Kind = "panel",
            Role = "panel",
            Rect = new RenderRect(0, 0, w, h),
            Radius = CornerPanel * s,
        });
        entries.Add(new RenderEntry
        {
            Kind = "display",
            Role = "display",
            Rect = new RenderRect(extX, extY, gridW, gridH),
        });

        // 2) 外延 chrome（8 区模型）
        var chrome = ComputeChrome(frame, vp, s, w, h, extX, extY, gridH);

        var title = frame.Title ?? "";
        entries.Add(new RenderEntry
        {
            Kind = "chrome",
            Role = "title",
            Rect = chrome.Title,
            Text = title,
            Icon = frame.Icon ?? "",
            CommandId = string.IsNullOrWhiteSpace(frame.TitleCommandId) ? null : frame.TitleCommandId,
            Interactive = !string.IsNullOrWhiteSpace(frame.TitleCommandId),
        });
        entries.Add(new RenderEntry
        {
            Kind = "chrome",
            Role = "close",
            Rect = chrome.Close,
            Interactive = true,
        });

        // 2a) 左上返回槽位（frame.Slots 中 slot=topLeft）
        WidgetFrameSlot? backSlot = null;
        if (frame.Slots != null)
        {
            foreach (var slot in frame.Slots)
            {
                if (slot == null) continue;
                if (!string.Equals((slot.Slot ?? "").Trim(), "topLeft", StringComparison.OrdinalIgnoreCase)) continue;
                if (!WidgetLayoutSpec.IsAllowedIcon(slot.Icon)) continue;
                backSlot = slot;
                break;
            }
        }
        if (backSlot != null)
        {
            entries.Add(new RenderEntry
            {
                Kind = "chrome",
                Role = "back",
                Rect = chrome.TopLeft,
                Icon = backSlot.Icon,
                CommandId = backSlot.CommandId ?? "",
                Tooltip = backSlot.Tooltip ?? "",
                Interactive = !string.IsNullOrWhiteSpace(backSlot.CommandId),
            });
        }

        // 2b) 左下设置/宿主入口（manifest.ui.showSettingsButton 控制可见性）
        entries.Add(new RenderEntry
        {
            Kind = "chrome",
            Role = "settings",
            Rect = chrome.Settings,
            Icon = string.IsNullOrWhiteSpace(frame.SettingsButtonIcon) ? "settings" : frame.SettingsButtonIcon,
            CommandId = string.IsNullOrWhiteSpace(frame.SettingsButtonCommandId) ? "settings" : frame.SettingsButtonCommandId,
            Visible = frame.ShowSettingsButton,
            Interactive = frame.ShowSettingsButton && frame.SettingsButtonInteractive,
        });

        // 2c) 右下字号入口（frame.FontScale 声明启用）
        if (frame.FontScale != null && chrome.BottomRight.Width > 1f)
        {
            var fs = frame.FontScale;
            entries.Add(new RenderEntry
            {
                Kind = "chrome",
                Role = "fontScale",
                Rect = chrome.BottomRight,
                Text = fs.Label ?? "",
                Icon = fs.Icon ?? "",
                Tooltip = fs.Tooltip ?? "",
                CommandId = fs.CommandId ?? "",
                Value = fs.Value,
                Interactive = !string.IsNullOrWhiteSpace(fs.CommandId),
            });
        }

        // 2d) 插件开放区槽位（top / bottomRight / left / right）
        if (frame.Slots != null)
        {
            foreach (var slot in frame.Slots)
            {
                if (slot == null) continue;
                string name = (slot.Slot ?? "").Trim().ToLowerInvariant();
                if (name.Length == 0 || name == "topleft") continue;
                if (!WidgetLayoutSpec.IsDeclarableSlot(name) || !WidgetLayoutSpec.IsAllowedIcon(slot.Icon)) continue;
                var rect = name switch
                {
                    "top" => chrome.Top,
                    "bottomright" => chrome.BottomRight,
                    "left" => chrome.Left,
                    "right" => chrome.Right,
                    _ => default,
                };
                if (rect.Width <= 1f || rect.Height <= 1f) continue;
                // 同一开放区只取第一个声明（与宿主一致）
                bool exists = false;
                foreach (var e in entries)
                    if (e.Kind == "slot" && e.Zone == name) { exists = true; break; }
                if (exists) continue;
                entries.Add(new RenderEntry
                {
                    Kind = "slot",
                    Zone = name,
                    Rect = rect,
                    Icon = slot.Icon,
                    CommandId = slot.CommandId ?? "",
                    Tooltip = slot.Tooltip ?? "",
                    Interactive = !string.IsNullOrWhiteSpace(slot.CommandId),
                });
            }
        }

        // 2e) 上外延按钮组
        if (frame.TopButtons != null)
        {
            int count = frame.TopButtons.Count;
            for (int i = 0; i < count && i < chrome.TopButtons.Length; i++)
            {
                var b = frame.TopButtons[i];
                if (b == null) continue;
                var r = chrome.TopButtons[i];
                if (r.Width <= 1f || r.Height <= 1f) continue;
                entries.Add(new RenderEntry
                {
                    Kind = "topButton",
                    Index = i,
                    Rect = r,
                    Icon = b.Icon ?? "",
                    CommandId = b.CommandId ?? "",
                    Tooltip = b.Tooltip ?? "",
                    Interactive = !string.IsNullOrWhiteSpace(b.CommandId),
                });
            }
        }

        // 2f) 左外延按行按钮列（frame.ExtensionButtons）
        if (frame.ExtensionButtons != null)
        {
            float btn = ZoneButtonSize * s;
            float extMinY = chrome.TopLeft.Y + chrome.TopLeft.Height + 2f * s;
            float extMaxY = chrome.Settings.Y - 2f * s - chrome.TopLeft.Width;
            for (int i = 0; i < frame.ExtensionButtons.Count && i < 48; i++)
            {
                var eb = frame.ExtensionButtons[i];
                if (eb == null) continue;
                float centerY = eb.Row >= 0
                    ? extY + (eb.Row + 0.5f) * cellH
                    : extY + (float)eb.AnchorY;
                float by = centerY - btn / 2f;
                if (by < extMinY || by > extMaxY || btn <= 1f) continue;
                entries.Add(new RenderEntry
                {
                    Kind = "extensionButton",
                    Index = i,
                    Rect = new RenderRect(chrome.TopLeft.X, by, btn, btn),
                    Icon = eb.Icon ?? "",
                    CommandId = eb.CommandId ?? "",
                    Tooltip = eb.Tooltip ?? "",
                    Tone = string.IsNullOrWhiteSpace(eb.Tone) ? null : eb.Tone,
                    Interactive = !string.IsNullOrWhiteSpace(eb.CommandId),
                });
            }
        }

        // 2g) 滚动条：外延滚动条（内容溢出时）+ 帧声明的内容滚动条
        bool contentScroll = string.Equals(frame.ScrollMode, "content", StringComparison.OrdinalIgnoreCase)
            && frame.ContentHeight > 0;
        float maxScroll = contentScroll
            ? Math.Max(0f, (float)frame.ContentHeight - gridH)
            : Math.Max(0f, grid.TotalRows * cellH - vp.Rows * cellH);
        if (maxScroll > 0.5f && chrome.ScrollTrack.Height > 1f)
        {
            float trackH = chrome.ScrollTrack.Height;
            float contentH = trackH + maxScroll;
            float thumbH = Math.Max(22f * s, trackH * (trackH / Math.Max(1f, contentH)));
            entries.Add(new RenderEntry
            {
                Kind = "scrollbar",
                Role = "trayScrollbar",
                Rect = chrome.ScrollTrack,
                Value = 0,
                ThumbLength = thumbH,
            });
        }
        if (frame.Scrollbars != null)
        {
            foreach (var sb in frame.Scrollbars)
            {
                if (sb == null || string.IsNullOrWhiteSpace(sb.Id)) continue;
                float trackH = Math.Max(1f, (float)sb.Height);
                float thumbH = Math.Clamp(sb.ThumbLength <= 0 ? trackH : (float)sb.ThumbLength, 22f * s, trackH);
                entries.Add(new RenderEntry
                {
                    Kind = "scrollbar",
                    Role = "content",
                    Rect = new RenderRect((float)sb.X, (float)sb.Y, Math.Max(1f, (float)sb.Width), trackH),
                    Value = Math.Clamp(sb.Value, 0d, 1d),
                    ThumbLength = thumbH,
                });
            }
        }

        // 3) 空态文案
        if (items.Count == 0)
        {
            string empty = string.IsNullOrWhiteSpace(frame.EmptyText) ? "No items" : frame.EmptyText;
            entries.Add(new RenderEntry
            {
                Kind = "emptyText",
                Rect = new RenderRect(extX + 8f * s, extY, Math.Max(1f, gridW - 16f * s), gridH),
                Text = empty,
            });
        }

        // 4) 条目与元素（复用 WidgetGridLayout：与宿主渲染/命中同一几何）
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item == null) continue;
            var placement = grid.Placements[i];
            var (rx, ry, rw, rh) = WidgetGridLayout.RectOf(placement, cellW, cellH, extX, extY, 0f);
            var entry = new RenderEntry
            {
                Kind = "item",
                Index = i,
                Rect = new RenderRect(rx, ry, rw, rh),
                Col = placement.Col,
                Row = placement.Row,
                SpanCols = placement.SpanCols,
                SpanRows = placement.SpanRows,
                Anchor = string.IsNullOrWhiteSpace(item.CellAnchor) ? WidgetLayoutSpec.DefaultCellAnchor : item.CellAnchor,
                Text = item.Text ?? "",
                SubText = item.SubText ?? "",
                Icon = item.Icon ?? "",
                Value = item.Value,
                Tooltip = string.IsNullOrEmpty(item.Tooltip) ? null : item.Tooltip,
                CommandId = string.IsNullOrEmpty(item.CommandId) ? null : item.CommandId,
                Action = string.IsNullOrEmpty(item.Action) ? null : item.Action,
                Target = string.IsNullOrEmpty(item.Target) ? null : item.Target,
                CoverPath = string.IsNullOrEmpty(item.CoverPath) ? null : item.CoverPath,
                Anim = string.IsNullOrEmpty(item.Anim?.Type) ? null : item.Anim!.Type,
            };
            if (item.Elements is { Count: > 0 } srcElements)
                entry.Elements = ResolveElements(item, srcElements, placement, rx, ry, rw, rh, cellW, cellH, extX, extY, s, contentScroll);
            entries.Add(entry);
        }

        return dl;
    }

    /// <summary>与宿主 WidgetSceneBuilder.ApplyGrid 同口径：条目有显式格位时按格位，否则行优先 Pack。</summary>
    private static WidgetGridLayout BuildGrid(List<WidgetFrameItem> items, int columns)
    {
        int cols = Math.Max(1, columns);
        bool anyExplicit = false;
        for (int i = 0; i < items.Count; i++)
            if (items[i] != null && (items[i].GridCol >= 0 || items[i].GridRow >= 0)) { anyExplicit = true; break; }
        if (anyExplicit)
        {
            var placements = new List<WidgetGridPlacement>(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                int c = it != null && it.GridCol >= 0 ? it.GridCol : 0;
                int r = it != null && it.GridRow >= 0 ? it.GridRow : i;
                int sc = Math.Clamp(it != null && it.SpanCols > 0 ? it.SpanCols : 1, 1, cols);
                int sr = Math.Clamp(it != null && it.SpanRows > 0 ? it.SpanRows : 1, 1, WidgetLimits.MaxRows);
                placements.Add(new WidgetGridPlacement(i, Math.Clamp(c, 0, cols - 1), Math.Max(0, r), sc, sr));
            }
            return WidgetGridLayout.FromPlacements(cols, placements);
        }
        var spans = new List<WidgetGridSpan>(items.Count);
        for (int i = 0; i < items.Count; i++)
            spans.Add(items[i] == null ? WidgetGridSpan.Default : new WidgetGridSpan(items[i].SpanCols, items[i].SpanRows));
        return WidgetGridLayout.Pack(cols, spans);
    }

    /// <summary>
    /// 元素矩形解析：与宿主 WidgetRenderer.Draw 中的元素落位同口径（清单行紧挨排列 / 元素格坐标 /
    /// 相对合并矩形的分数或像素坐标）。不做文字换行测量：清单行 grow 模式按声明行高计（D1-05 接入测量）。
    /// </summary>
    private static List<RenderElement> ResolveElements(WidgetFrameItem item,
        List<WidgetFrameElement> srcElements, WidgetGridPlacement placement,
        float rx, float ry, float rw, float rh,
        float cellW, float cellH, float extX, float extY, float s, bool contentScroll)
    {
        var list = new List<RenderElement>(srcElements.Count);
        float listCursorY = 0f;
        string itemAnim = item.Anim?.Type ?? "";
        for (int elIndex = 0; elIndex < srcElements.Count; elIndex++)
        {
            var el = srcElements[elIndex];
            if (el == null) continue;
            string units = (el.Units ?? "").Trim().ToLowerInvariant();
            bool fractional = units == "cell";
            bool physicalPx = units == "px";

            float ex, ey, ew, eh;
            if (el.ListRowHeight > 0)
            {
                float fs = (float)Math.Clamp(el.FontScale > 0 ? el.FontScale : 1, 0.5, 3);
                float declaredH = (float)el.ListRowHeight * FontSizeBody * fs * s;
                float rowPadX = InlineEditPad * s;
                ex = rx + rowPadX;
                ew = Math.Max(0f, rw - rowPadX * 2f);
                float rowH = declaredH;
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
                    cellW, cellH, extX, extY, 0f);
                ex = erx; ey = ery; ew = erw; eh = erh;
            }
            else
            {
                float uX = fractional ? el.X * rw : physicalPx ? el.X : el.X * s;
                float uY = fractional ? el.Y * rh : physicalPx ? el.Y : el.Y * s;
                float uW = fractional ? el.W * rw : physicalPx ? el.W : el.W * s;
                float uH = fractional ? el.H * rh : physicalPx ? el.H : el.H * s;
                ex = rx + Math.Clamp(uX, 0f, rw);
                ey = ry + Math.Clamp(uY, 0f, rh);
                ew = el.W <= 0f ? Math.Max(0f, rx + rw - ex) : Math.Min(uW, Math.Max(0f, rx + rw - ex));
                eh = el.H <= 0f ? Math.Max(0f, ry + rh - ey) : Math.Min(uH, Math.Max(0f, ry + rh - ey));
            }

            string elAnim = !string.IsNullOrWhiteSpace(el.Anim?.Type) ? el.Anim!.Type : itemAnim;
            list.Add(new RenderElement
            {
                Index = elIndex,
                Rect = new RenderRect(ex, ey, ew, eh),
                Text = el.Text ?? "",
                SubText = el.SubText ?? "",
                Icon = el.Icon ?? "",
                Value = el.Value,
                Anchor = !string.IsNullOrWhiteSpace(el.CellAnchor) ? el.CellAnchor
                    : (string.IsNullOrWhiteSpace(item.CellAnchor) ? WidgetLayoutSpec.DefaultCellAnchor : item.CellAnchor),
                Units = units,
                CommandId = el.CommandId ?? "",
                IconOnly = el.IconOnly,
                FontScale = el.FontScale > 0 ? el.FontScale : 1,
                ContentWidthRatio = el.ContentWidthRatio is > 0 and <= 1 ? el.ContentWidthRatio : 1,
                ListRowHeight = el.ListRowHeight,
                TextOverflow = el.TextOverflow ?? "",
                Block = el.Block ?? "",
                Level = Math.Clamp(el.Level, 0, 6),
                Control = el.Control ?? "",
                Options = el.Options,
                ValueSuffix = el.ValueSuffix ?? "",
                Anim = elAnim,
                Col = el.Col,
                Row = el.Row,
                SpanCols = el.SpanCols,
                SpanRows = el.SpanRows,
                TextStyles = MapStyles(el.TextStyles),
            });
        }
        return list;
    }

    private static List<RenderTextStyle>? MapStyles(List<WidgetTextStyle>? styles)
    {
        if (styles is not { Count: > 0 }) return null;
        var result = new List<RenderTextStyle>(styles.Count);
        foreach (var st in styles)
        {
            if (st == null) continue;
            result.Add(new RenderTextStyle
            {
                Start = st.Start,
                Length = st.Length,
                FontScale = st.FontScale > 0 ? st.FontScale : 1,
                Bold = st.Bold,
                Italic = st.Italic,
                Code = st.Code,
                Strike = st.Strike,
            });
        }
        return result;
    }

    /// <summary>镜像宿主 TrayChrome.Compute 的 8 区外延矩形（面板局部坐标，原点 = 面板左上）。</summary>
    private static ChromeRects ComputeChrome(WidgetFrame frame, RenderViewport vp, float s, float w, float h,
        float extX, float extY, float gridHeight)
    {
        float btn = ZoneButtonSize * s;
        float cx = w / 2f;
        float cy = h / 2f;

        float topPad = Math.Max(2f * s, (extY - btn) / 2f);
        var closeRect = new RenderRect(w - ZoneInset * s - btn, topPad, btn, btn);
        var topLeftRect = new RenderRect(ZoneInset * s, topPad, btn, btn);

        float bottomPad = Math.Max(2f * s, (extY - btn) / 2f);
        float bottomY = h - bottomPad - btn;
        var settingsRect = new RenderRect(ZoneInset * s, bottomY, btn, btn);

        float iconBox = IconBoxFactor * s;
        float gap = IconGapFactor * s;
        float padX = TitlePadFactor * s;
        float sideReserve = ZoneInset * s + btn + 6f * s;
        float maxTitleW = Math.Max(0f, w - sideReserve * 2f);
        float titleTextW = EstimateTextWidth(frame.Title ?? "", FontSizeBody * s);
        float contentW = iconBox + gap + titleTextW;
        float titleW = Math.Clamp(contentW + padX * 2f, 0f, maxTitleW);
        var titleRect = new RenderRect(cx - titleW / 2f, bottomY, titleW, btn);

        float scrollW = 4f * s;
        float scrollX = w - 18f * s - scrollW;
        var scrollRect = new RenderRect(scrollX, extY + 10f * s, scrollW, Math.Max(1f, gridHeight - 20f * s));

        float topBandY = Math.Max(0f, (extY - btn) / 2f);
        float topMinX = ZoneInset * s + btn + 2f * s;
        float topMaxX = w - ZoneInset * s - btn - 2f * s - btn;
        int topCount = frame.TopButtons?.Count ?? 0;
        RenderRect topRect;
        var topButtonRects = Array.Empty<RenderRect>();
        if (topCount > 0)
        {
            float groupGap = 2f * s;
            float groupW = topCount * btn + (topCount - 1) * groupGap;
            float groupX = cx - groupW / 2f;
            if (topMaxX - groupW >= topMinX)
            {
                groupX = Math.Clamp(groupX, topMinX, topMaxX - groupW);
                topButtonRects = new RenderRect[topCount];
                for (int i = 0; i < topCount; i++)
                    topButtonRects[i] = new RenderRect(groupX + i * (btn + groupGap), topBandY, btn, btn);
                topRect = new RenderRect(groupX, topBandY, groupW, btn);
            }
            else
            {
                topRect = new RenderRect(0, 0, 0, 0);
            }
        }
        else
        {
            float topX = cx - btn / 2f;
            topRect = topMaxX >= topMinX
                ? new RenderRect(Math.Clamp(topX, topMinX, topMaxX), topBandY, btn, btn)
                : new RenderRect(0, 0, 0, 0);
        }

        var bottomRightRect = new RenderRect(w - ZoneInset * s - btn, bottomY, btn, btn);

        float leftMinY = topPad + btn + 2f * s;
        float leftMaxY = bottomY - 2f * s - btn;
        RenderRect leftRect, rightRect;
        float middleY = Math.Clamp(cy - btn / 2f, leftMinY, leftMaxY);
        if (leftMaxY >= leftMinY)
        {
            leftRect = new RenderRect(ZoneInset * s, middleY, btn, btn);
            rightRect = new RenderRect(w - ZoneInset * s - btn, middleY, btn, btn);
        }
        else
        {
            leftRect = new RenderRect(0, 0, 0, 0);
            rightRect = leftRect;
        }

        return new ChromeRects(titleRect, closeRect, settingsRect, scrollRect, topLeftRect, topRect,
            bottomRightRect, leftRect, rightRect, topButtonRects);
    }

    /// <summary>
    /// 无头标题宽度估算（无 DWrite 度量）：CJK/全角按 1em，其余按 0.56em，空白按 0.3em。
    /// 只影响标题点击/阴影框宽度（标题本身绘制仍按可用宽度截断），结果确定可复现。
    /// </summary>
    internal static float EstimateTextWidth(string text, float fontPx)
    {
        if (string.IsNullOrEmpty(text)) return 0f;
        float width = 0f;
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune)) width += fontPx * 0.3f;
            else if (rune.Value < 0x2E80) width += fontPx * 0.56f;
            else width += fontPx;
        }
        return width;
    }
}
