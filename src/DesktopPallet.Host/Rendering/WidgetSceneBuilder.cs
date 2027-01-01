using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;

namespace DesktopPallet.Host.Rendering;

/// <summary>
/// 通用内容帧 → 托盘场景映射（唯一实现）：外部组件帧与内置内容组件（如组件管理）共用这一条路径，
/// 统一生成 <see cref="WidgetSceneItem"/> / <see cref="WidgetSceneElement"/> 并进入 display-list。
/// </summary>
internal static class WidgetSceneBuilder
{
    /// <summary>把一帧 <see cref="WidgetFrameItem"/> 列表转换为场景条目，并累积动画状态。</summary>
    public static List<WidgetSceneItem> FromFrameItems(
        IReadOnlyList<WidgetFrameItem> frameItems,
        IReadOnlyDictionary<string, FolderEntry>? scopeMap,
        Dictionary<string, float> prevAnimPhases,
        List<AnimState> animations)
    {
        var items = new List<WidgetSceneItem>(frameItems.Count);
        for (int i = 0; i < frameItems.Count; i++)
        {
            var fi = frameItems[i];
            if (fi == null) continue;
            FolderEntry? scopeEntry = null;
            if (scopeMap != null && !string.IsNullOrEmpty(fi.Target)
                && scopeMap.TryGetValue(fi.Target, out var matched))
            {
                scopeEntry = matched;
            }
            int animId = -1;
            string animType = "";
            if (fi.Anim != null && !string.IsNullOrEmpty(fi.Anim.Type))
            {
                animId = animations.Count;
                animType = fi.Anim.Type;
                string akey = "i:" + i + ":" + animType;
                prevAnimPhases.TryGetValue(akey, out float prevPhase);
                animations.Add(new AnimState
                {
                    Type = fi.Anim.Type,
                    Speed = (float)fi.Anim.Speed,
                    Running = fi.Anim.Running,
                    Phase = prevPhase,
                    Key = akey,
                });
            }
            // 元素层：条目声明了 elements[] 时逐个转为场景元素（各自可带内容与动画），
            // 否则退化为单个占满合并矩形的元素（与 1 格 1 元素的旧行为一致）。
            List<WidgetSceneElement>? sceneElements = null;
            if (fi.Elements is { Count: > 0 } els)
            {
                sceneElements = new List<WidgetSceneElement>(els.Count);
                foreach (var fe in els)
                {
                    if (fe == null) continue;
                    int eAnimId = -1;
                    string eAnimType = "";
                    if (fe.Anim != null && !string.IsNullOrEmpty(fe.Anim.Type))
                    {
                        eAnimId = animations.Count;
                        eAnimType = fe.Anim.Type;
                        string ekey = "e:" + i + ":" + eAnimId + ":" + eAnimType;
                        prevAnimPhases.TryGetValue(ekey, out float ePrevPhase);
                        animations.Add(new AnimState
                        {
                            Type = fe.Anim.Type,
                            Speed = (float)fe.Anim.Speed,
                            Running = fe.Anim.Running,
                            Phase = ePrevPhase,
                            Key = ekey,
                        });
                    }
                    string units = (fe.Units ?? "").Trim().ToLowerInvariant();
                    bool frac = units == "cell";
                    bool physPx = units == "px";
                    string etype = (fe.Type ?? "").Trim().ToLowerInvariant();
                    string rawAsset = (fe.Asset ?? "").Trim();
                    string asset = WidgetAssetRef.TryNormalize(rawAsset, out string normalizedAsset, out _) ? normalizedAsset : "";
                    bool isImage = etype == "image" || ((etype.Length == 0 || etype == "auto") && asset.Length > 0);
                    // 稳定标识：显式 key 优先；缺省按「条目索引:元素索引」生成，同一顺序跨帧保持稳定。
                    string runtimeKey = string.IsNullOrWhiteSpace(fe.Key) ? $"i{i}:e{sceneElements.Count}" : fe.Key.Trim();
                    var tr = fe.Transform;
                    var trans = fe.Transition;
                    string easing = (trans?.Easing ?? "").Trim();
                    if (easing.Length == 0) easing = "linear";
                    string hit = (fe.Hit ?? "").Trim().ToLowerInvariant();
                    var sprite = fe.Sprite;
                    string spriteAsset = sprite != null && WidgetAssetRef.TryNormalize(sprite.Asset, out string sa, out _) ? sa : "";
                    float opacity = (float)Math.Clamp(double.IsFinite(fe.Opacity) ? fe.Opacity : 1.0, 0.0, 1.0);
                    float tOpacity = tr != null && double.IsFinite(tr.Opacity) ? (float)Math.Clamp(tr.Opacity, 0.0, 1.0) : 1f;
                    sceneElements.Add(new WidgetSceneElement
                    {
                        X = fe.X, Y = fe.Y, W = fe.W, H = fe.H,
                        Fractional = frac,
                        PhysicalPx = physPx,
                        Col = fe.Col, Row = fe.Row, SpanCols = fe.SpanCols, SpanRows = fe.SpanRows,
                        Text = fe.Text ?? "",
                        SubText = fe.SubText ?? "",
                        Icon = fe.Icon ?? "",
                        Value = fe.Value,
                        Anim = eAnimType,
                        AnimId = eAnimId,
                        CommandId = fe.CommandId ?? "",
                        IconOnly = fe.IconOnly,
                        CellAnchor = fe.CellAnchor ?? "",
                        ContentWidthRatio = fe.ContentWidthRatio is > 0 and <= 1 ? (float)fe.ContentWidthRatio : 1f,
                        FontScale = fe.FontScale is > 0 and <= 3 ? (float)fe.FontScale : 1f,
                        ListRowHeight = fe.ListRowHeight is > 0 and <= 6 ? (float)fe.ListRowHeight : 0f,
                        TextOverflow = fe.TextOverflow ?? "",
                        TextStyles = fe.TextStyles,
                        Block = fe.Block ?? "",
                        Level = Math.Clamp(fe.Level, 0, 6),
                        Control = fe.Control ?? "",
                        Tone = fe.Tone ?? "",
                        Options = fe.Options,
                        ValueSuffix = fe.ValueSuffix ?? "",
                        // 图片元素统一记为 image；图元与 sprite 保留其类型；空/auto 原样保留。
                        Type = isImage ? "image" : etype,
                        Asset = asset,
                        Fit = NormalizeFit(fe.Fit),
                        Tint = NormalizeTint(fe.Tint),
                        Opacity = opacity,
                        // ---- R2 ----
                        Key = runtimeKey,
                        HasTransform = tr != null || (trans != null && trans.Ms > 0),
                        PivotX = fe.Pivot != null ? (float)Math.Clamp(fe.Pivot.X, 0, 1) : 0.5f,
                        PivotY = fe.Pivot != null ? (float)Math.Clamp(fe.Pivot.Y, 0, 1) : 0.5f,
                        Rotate = tr != null && double.IsFinite(tr.Rotate) ? (float)tr.Rotate : 0f,
                        Scale = tr != null && double.IsFinite(tr.Scale) && tr.Scale > 0 ? (float)Math.Clamp(tr.Scale, 0.01, 16.0) : 1f,
                        TranslateX = tr != null && double.IsFinite(tr.TranslateX) ? (float)tr.TranslateX : 0f,
                        TranslateY = tr != null && double.IsFinite(tr.TranslateY) ? (float)tr.TranslateY : 0f,
                        TransformOpacity = tOpacity,
                        TransitionMs = trans != null ? Math.Clamp(trans.Ms, 0, 60000) : 0,
                        Easing = easing,
                        Wrap = trans != null && double.IsFinite(trans.Wrap) ? (float)Math.Clamp(trans.Wrap, 0, 360) : 0f,
                        HitDisabled = hit == "none",
                        RuntimeRotate = tr != null && double.IsFinite(tr.Rotate) ? (float)tr.Rotate : 0f,
                        RuntimeScale = tr != null && double.IsFinite(tr.Scale) && tr.Scale > 0 ? (float)Math.Clamp(tr.Scale, 0.01, 16.0) : 1f,
                        RuntimeTranslateX = tr != null && double.IsFinite(tr.TranslateX) ? (float)tr.TranslateX : 0f,
                        RuntimeTranslateY = tr != null && double.IsFinite(tr.TranslateY) ? (float)tr.TranslateY : 0f,
                        RuntimeOpacity = tOpacity,
                        // ---- R3 ----
                        Fill = fe.Fill ?? "",
                        Stroke = fe.Stroke ?? "",
                        StrokeWidth = double.IsFinite(fe.StrokeWidth) ? (float)Math.Clamp(fe.StrokeWidth, 0, 256) : 1f,
                        Radius = double.IsFinite(fe.Radius) ? (float)Math.Clamp(fe.Radius, 0, 4096) : 0f,
                        Points = fe.Points,
                        StartAngle = double.IsFinite(fe.StartAngle) ? (float)fe.StartAngle : 0f,
                        SweepAngle = double.IsFinite(fe.SweepAngle) ? (float)fe.SweepAngle : 0f,
                        LineCap = NormalizeLineCap(fe.LineCap),
                        SpriteAsset = spriteAsset,
                        SpriteFrameW = sprite != null ? Math.Max(0, sprite.FrameW) : 0,
                        SpriteFrameH = sprite != null ? Math.Max(0, sprite.FrameH) : 0,
                        SpriteFrameCount = sprite != null ? Math.Clamp(sprite.FrameCount, 1, 512) : 1,
                        SpriteFps = sprite != null && double.IsFinite(sprite.Fps) ? (float)Math.Clamp(sprite.Fps, 0.1, 60.0) : 8f,
                        SpriteLoop = sprite?.Loop ?? true,
                        SpritePlaying = sprite?.Playing ?? true,
                    });
                }
            }
            items.Add(new WidgetSceneItem
            {
                Name = fi.Text ?? "",
                // target 合法时映射为真实路径（图标/选中/Shell 菜单/拖放管线直接复用）；
                // 声明封面的条目以封面缓存路径为图标键，交给统一图标管线加载
                Path = scopeEntry != null ? scopeEntry.FullPath
                    : (!string.IsNullOrEmpty(fi.CoverPath) ? fi.CoverPath : "widget:" + i),
                IsDirectory = scopeEntry?.IsDirectory ?? false,
                Entry = scopeEntry,
                HasTarget = scopeEntry != null,
                Action = fi.Action ?? "",
                SubText = fi.SubText ?? "",
                ValueSuffix = fi.ValueSuffix ?? "",
                IconKey = fi.Icon ?? "",
                Value = fi.Value,
                CommandId = fi.CommandId ?? "",
                Tooltip = fi.Tooltip ?? "",
                SpanCols = fi.SpanCols,
                SpanRows = fi.SpanRows,
                GridCol = fi.GridCol,
                GridRow = fi.GridRow,
                CellAnchor = string.IsNullOrWhiteSpace(fi.CellAnchor) ? WidgetLayoutSpec.DefaultCellAnchor : fi.CellAnchor,
                CoverPath = fi.CoverPath ?? "",
                // 未声明图标/封面、且无真实 target 的纯文本条目（如媒体控制信息区）：
                // 不应出现灰色占位图标，也不应占用图标高度。
                Iconless = scopeEntry == null && string.IsNullOrEmpty(fi.Icon) && string.IsNullOrEmpty(fi.CoverPath),
                Anim = animType,
                AnimId = animId,
                Elements = sceneElements,
            });
        }
        return items;
    }

    private static string NormalizeFit(string? fit)
    {
        string s = (fit ?? "").Trim().ToLowerInvariant();
        return s is "contain" or "cover" or "stretch" ? s : "contain";
    }

    private static string NormalizeLineCap(string? cap)
    {
        string s = (cap ?? "").Trim().ToLowerInvariant();
        return s is "flat" or "square" ? s : "round";
    }

    private static string NormalizeTint(string? tint)
    {
        string s = (tint ?? "").Trim().ToLowerInvariant();
        return s is "text" or "muted" or "accent" or "error" ? s : "";
    }

    /// <summary>
    /// 把内容帧声明的纵向滚动条映射为场景滚动条（几何原样传递，画布坐标由调用方按 FrameLeft/FrameTop 偏移）。
    /// 外观、命中与绘制由渲染器统一处理；滚动位置由声明者按自身语义映射。
    /// </summary>
    public static void ApplyScrollbars(WidgetScene scene, WidgetFrame frame, float originX = 0f, float originY = 0f)
    {
        scene.Scrollbars.Clear();
        if (frame.Scrollbars is not { Count: > 0 }) return;
        foreach (var fb in frame.Scrollbars)
        {
            if (fb == null || string.IsNullOrWhiteSpace(fb.Id)) continue;
            scene.Scrollbars.Add(new WidgetScrollbarSpec
            {
                Id = MapScrollbarId(fb.Id),
                TrackX = (float)fb.X + originX,
                TrackY = (float)fb.Y + originY,
                TrackW = Math.Max(1f, (float)fb.Width),
                TrackH = Math.Max(1f, (float)fb.Height),
                ThumbH = (float)fb.ThumbLength,
                Value = (float)fb.Value,
            });
        }
    }

    /// <summary>把左外延按行按钮列映射为场景态（仅接受 left 槽位与带命令的声明）。</summary>
    public static void ApplyExtensionButtons(WidgetScene scene, WidgetFrame frame)
    {
        scene.ExtensionButtons.Clear();
        if (frame.ExtensionButtons is not { Count: > 0 }) return;
        foreach (var b in frame.ExtensionButtons)
        {
            if (b == null || !string.Equals((b.Slot ?? "left").Trim(), "left", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(b.CommandId)) continue;
            scene.ExtensionButtons.Add(new WidgetSceneExtensionButton
            {
                Row = b.Row,
                AnchorY = b.AnchorY,
                Icon = b.Icon ?? "",
                CommandId = b.CommandId,
                Tooltip = b.Tooltip ?? "",
                Tone = (b.Tone ?? "").Trim().ToLowerInvariant(),
            });
        }
    }

    /// <summary>帧声明滚动条 Id → 命中条目 Id：左栏 / 右栏固定两段，其余按序分配，避免与按钮/条目串号。</summary>
    public static int MapScrollbarId(string id)
    {
        string key = (id ?? "").Trim().ToLowerInvariant();
        return key switch
        {
            "left" or "components" => DisplayIds.ManagerScrollbarBase,
            "right" or "instances" => DisplayIds.ManagerScrollbarBase + 1,
            _ => DisplayIds.ManagerScrollbarBase + 2,
        };
    }

    /// <summary>
    /// 让场景网格与条目占用一致：条目声明了显式格位（GridCol/GridRow ≥ 0）时按其合并单元格区域落位；
    /// 否则按行优先 Pack（1×1 时与旧铺格逐项一致）。
    /// </summary>
    public static void ApplyGrid(WidgetScene scene, List<WidgetSceneItem> items)
    {
        int cols = Math.Max(1, scene.Columns);
        bool anyExplicit = false;
        for (int i = 0; i < items.Count; i++)
            if (items[i].GridCol >= 0 || items[i].GridRow >= 0) { anyExplicit = true; break; }
        if (anyExplicit)
        {
            var placements = new List<WidgetGridPlacement>(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                int c = it.GridCol >= 0 ? it.GridCol : 0;
                int r = it.GridRow >= 0 ? it.GridRow : i;
                int sc = Math.Clamp(it.SpanCols <= 0 ? 1 : it.SpanCols, 1, cols);
                int sr = Math.Clamp(it.SpanRows <= 0 ? 1 : it.SpanRows, 1, WidgetLimits.MaxRows);
                placements.Add(new WidgetGridPlacement(i, Math.Clamp(c, 0, cols - 1), Math.Max(0, r), sc, sr));
            }
            scene.Grid = WidgetGridLayout.FromPlacements(cols, placements);
            return;
        }
        var spans = new List<WidgetGridSpan>(items.Count);
        for (int i = 0; i < items.Count; i++)
            spans.Add(new WidgetGridSpan(items[i].SpanCols, items[i].SpanRows));
        scene.Grid = WidgetGridLayout.Pack(cols, spans);
    }
}
