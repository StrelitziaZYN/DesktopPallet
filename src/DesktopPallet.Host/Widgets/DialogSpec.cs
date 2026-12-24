using System.Drawing;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Rendering;

namespace DesktopPallet.Host.Widgets;

/// <summary>
/// 对话框元素（规范 v2.1）：格层落位 + 元素层逻辑像素，二者共用 WidgetGridLayout 的换算。
/// Def 为 manifest 原始声明；Rect 为最近一次 Layout 后的物理像素矩形（相对窗口原点）。
/// </summary>
internal sealed class DialogSpecElement
{
    public required WidgetDialogElement Def { get; init; }
    public required WidgetGridPlacement Placement { get; init; }
    public required WidgetGridElement GridElement { get; init; }
    public int DisplayId { get; init; }
    public RectangleF Rect { get; set; }

    public string Type => (Def.Type ?? "").Trim().ToLowerInvariant();
    public string Bind => (Def.Bind ?? "").Trim();
    public string Key => (Def.Key ?? "").Trim();
    public string Action => (Def.Action ?? "").Trim();
    public string Text => Def.Text ?? "";
    public string Icon => (Def.Icon ?? "").Trim().ToLowerInvariant();
    public string Help => Def.Help ?? "";
}

/// <summary>
/// 声明式对话框（规范 v2.1）：把 manifest.dialogs[] 编译为宿主可绘制的「格 + 元素」帧。
/// 与托盘 ui.primitives 共用 WidgetGridLayout（RectOf / ElementPlacement / Cells），
/// 不合并窗口外壳与生命周期；字段语义复用 WidgetSettingField / HostActions。
/// 组件管理（宿主编辑器）不声明化，仍走 DialogRenderer.DrawManager。
/// </summary>
internal sealed class DialogSpec
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Status { get; init; }
    public int Columns { get; init; }
    public int Rows { get; init; }
    public required WidgetPackageManifest Manifest { get; init; }
    public required WidgetDialogSpec Def { get; init; }
    public required WidgetGridLayout Grid { get; init; }
    public required List<DialogSpecElement> Elements { get; init; }
    public List<WidgetSettingField> Fields { get; init; } = new();

    /// <summary>按 id 从 manifest 编译对话框；未声明返回 null（调用方回退手写布局）。</summary>
    public static DialogSpec? FromManifest(WidgetPackageManifest? m, string id)
    {
        if (m?.Dialogs == null) return null;
        WidgetDialogSpec? def = null;
        foreach (var d in m.Dialogs)
            if (d != null && string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase))
            { def = d; break; }
        if (def == null || def.Elements == null || def.Elements.Count == 0) return null;

        var placements = new List<WidgetGridPlacement>(def.Elements.Count);
        var elements = new List<DialogSpecElement>(def.Elements.Count);
        for (int i = 0; i < def.Elements.Count; i++)
        {
            var e = def.Elements[i];
            if (e == null) continue;
            var p = new WidgetGridPlacement(i, Math.Max(0, e.Col), Math.Max(0, e.Row),
                Math.Max(1, e.SpanCols), Math.Max(1, e.SpanRows));
            placements.Add(p);
            elements.Add(new DialogSpecElement
            {
                Def = e,
                Placement = p,
                GridElement = new WidgetGridElement(e.X, e.Y, e.W, e.H),
                DisplayId = DisplayIds.DialogElementBase + i,
            });
        }
        return new DialogSpec
        {
            Id = def.Id,
            Title = string.IsNullOrWhiteSpace(def.Title) ? m.Name : def.Title,
            Status = def.Status ?? "",
            Columns = Math.Max(1, def.Columns),
            Rows = Math.Max(1, def.Rows),
            Manifest = m,
            Def = def,
            Grid = WidgetGridLayout.FromPlacements(Math.Max(1, def.Columns), placements),
            Elements = elements,
            Fields = m.Settings?.Fields ?? new List<WidgetSettingField>(),
        };
    }

    /// <summary>取 manifest.showDialogSpec 指向的对话框；未声明返回 null。</summary>
    public static DialogSpec? DefaultFor(WidgetPackageManifest? m)
        => string.IsNullOrWhiteSpace(m?.ShowDialogSpec) ? null : FromManifest(m, m.ShowDialogSpec);

    /// <summary>
    /// 把全部元素按格层布局换算为物理像素矩形（相对功能区原点，随 scale 缩放）。
    /// 与托盘共用 WidgetGridLayout.ElementPlacement，保证 DPI/度量变化时同一次变换。
    /// </summary>
    public void Layout(float cellW, float cellH, float originX, float originY, float scale)
    {
        foreach (var e in Elements)
        {
            var ep = WidgetGridLayout.ElementPlacement(
                e.Placement, e.GridElement, cellW, cellH, originX, originY, 0f, scale);
            e.Rect = new RectangleF(ep.X, ep.Y, ep.W, ep.H);
        }
    }

    public DialogSpecElement? ElementOf(string action)
    {
        foreach (var e in Elements)
            if (e.Action.Length > 0 && string.Equals(e.Action, action, StringComparison.OrdinalIgnoreCase))
                return e;
        return null;
    }
}
