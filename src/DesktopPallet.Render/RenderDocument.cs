using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using DesktopPallet.Core.Widgets;

namespace DesktopPallet.Render;

/// <summary>画布坐标矩形（物理像素，相对托盘面板左上角）。</summary>
public readonly record struct RenderRect(float X, float Y, float Width, float Height);

/// <summary>被渲染 manifest 的身份信息（不含本机绝对路径，保证输出可复现）。</summary>
public sealed class RenderManifestInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string Kind { get; set; } = "";
    /// <summary>载体档位：declarative | module | native。</summary>
    public string Carrier { get; set; } = "";
    /// <summary>manifest.provider.kind 原值（缺省 declarative）。</summary>
    public string ProviderKind { get; set; } = "declarative";
    public string ProviderFile { get; set; } = "";
}

/// <summary>固定夹具下的视口参数（96 DPI 基准、中等桌面图标 48px；单元格按宿主 DesktopMetrics 公式取 75×98，可由 --scale 等比放大）。</summary>
public sealed class RenderViewport
{
    public int Columns { get; set; }
    public int Rows { get; set; }
    public string Theme { get; set; } = "light";
    /// <summary>渲染缩放（1 = 96 DPI 基准；同时作为 provider 的 DpiScale 上下文与 chrome 缩放）。</summary>
    public double Scale { get; set; } = 1.0;
    public double DpiScale { get; set; } = 1.0;
    public int CellWidth { get; set; } = 75;
    public int CellHeight { get; set; } = 98;
    public int IconSize { get; set; } = 48;
    /// <summary>四边 2/5 格外延（物理像素，WidgetGeometry.ExtX/ExtY 同源）。</summary>
    public int ExtX { get; set; }
    public int ExtY { get; set; }
    /// <summary>托盘面板宽高（= 列/行 × 整格 + 两侧外延，WidgetGeometry.PanelWidth/Height 同源）。</summary>
    public int Width { get; set; }
    public int Height { get; set; }
}

/// <summary>帧条目内一个元素（对应 WidgetFrameElement 的通用布局投影，几何已解析为画布坐标）。</summary>
public sealed class RenderElement
{
    public int Index { get; set; }
    public RenderRect Rect { get; set; }
    public string Text { get; set; } = "";
    public string SubText { get; set; } = "";
    public string Icon { get; set; } = "";
    public double Value { get; set; } = -1;
    public string Anchor { get; set; } = "";
    public string Units { get; set; } = "";
    public string CommandId { get; set; } = "";
    public bool IconOnly { get; set; }
    public double FontScale { get; set; } = 1;
    public double ContentWidthRatio { get; set; } = 1;
    public double ListRowHeight { get; set; }
    public string TextOverflow { get; set; } = "";
    public string Block { get; set; } = "";
    public int Level { get; set; }
    public string Control { get; set; } = "";
    public List<string>? Options { get; set; }
    public string ValueSuffix { get; set; } = "";
    public string Anim { get; set; } = "";
    public List<RenderTextStyle>? TextStyles { get; set; }
    public int Col { get; set; }
    public int Row { get; set; }
    public int SpanCols { get; set; }
    public int SpanRows { get; set; }
}

public sealed class RenderTextStyle
{
    public int Start { get; set; }
    public int Length { get; set; }
    public double FontScale { get; set; } = 1;
    public bool Bold { get; set; }
    public bool Italic { get; set; }
    public bool Code { get; set; }
    public bool Strike { get; set; }
}

/// <summary>
/// 无头 DisplayList 条目：结构化、可序列化、与设备无关的绘制/断言单元。
/// Kind 取值：panel｜display｜chrome｜slot｜topButton｜extensionButton｜scrollbar｜emptyText｜item。
/// 坐标一律为托盘面板内物理像素（与宿主局部交换链同一坐标系，但不含 TrayPad 留白）。
/// </summary>
public sealed class RenderEntry
{
    public string Kind { get; set; } = "";
    /// <summary>子角色（如 panel / chrome.title / chrome.settings / scrollbar.tray 等）。</summary>
    public string Role { get; set; } = "";
    public RenderRect Rect { get; set; }

    public string? Text { get; set; }
    public string? SubText { get; set; }
    public string? Icon { get; set; }
    public string? CommandId { get; set; }
    public string? Tooltip { get; set; }
    public string? Anchor { get; set; }
    public string? Zone { get; set; }
    public string? Action { get; set; }
    public string? Target { get; set; }
    public string? CoverPath { get; set; }
    public string? Tone { get; set; }
    public string? Anim { get; set; }
    public double? Value { get; set; }
    public bool? Interactive { get; set; }
    public bool? Visible { get; set; }
    public int? Index { get; set; }
    public int? Col { get; set; }
    public int? Row { get; set; }
    public int? SpanCols { get; set; }
    public int? SpanRows { get; set; }
    public float? Radius { get; set; }
    public float? ThumbLength { get; set; }
    public List<RenderElement>? Elements { get; set; }
}

public sealed class RenderDisplayList
{
    public int Columns { get; set; }
    public int Rows { get; set; }
    /// <summary>条目网格实际占用的整格行数（= WidgetGridLayout.TotalRows）。</summary>
    public int TotalRows { get; set; }
    public List<RenderEntry> Entries { get; set; } = new();
}

/// <summary>
/// 无头渲染输出文档（dp render --dump / --json 的 data）：
/// manifest 身份 + 视口夹具 + 引擎产出的原始 WidgetFrame + 布局投影后的 DisplayList。
/// 文档不包含时间戳、本机绝对路径、进程号等易变字段，同输入逐字节一致。
/// </summary>
public sealed class RenderDocument
{
    public const int SchemaVersion = 1;
    public string Generator { get; set; } = "dp render";
    public RenderManifestInfo Manifest { get; set; } = new();
    public RenderViewport Viewport { get; set; } = new();
    /// <summary>数据夹具模式：offline（空夹具，不读真实系统数据）｜fixture（读取指定夹具）｜live（读取真实数据，不保证复现）。</summary>
    public string FixtureMode { get; set; } = "offline";
    public WidgetFrame Frame { get; set; } = new();
    public RenderDisplayList DisplayList { get; set; } = new();
}

/// <summary>确定性 JSON 输出（Utf8JsonWriter，属性顺序与浮点格式固定）。</summary>
public static class RenderDocumentJson
{
    public static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static byte[] ToUtf8Bytes(RenderDocument doc)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, WriterOptions))
        {
            w.WriteStartObject();
            w.WriteNumber("schemaVersion", RenderDocument.SchemaVersion);
            WriteBody(w, doc);
            w.WriteEndObject();
        }
        ms.WriteByte((byte)'\n');
        return ms.ToArray();
    }

    /// <summary>写入文档主体（不含 schemaVersion 外壳）；--json 信封的 data 对象复用同一实现。</summary>
    public static void WriteBody(Utf8JsonWriter w, RenderDocument doc)
    {
        w.WriteString("generator", doc.Generator);

        w.WritePropertyName("manifest");
        w.WriteStartObject();
        w.WriteString("id", doc.Manifest.Id);
        w.WriteString("name", doc.Manifest.Name);
        w.WriteString("version", doc.Manifest.Version);
        w.WriteString("kind", doc.Manifest.Kind);
        w.WriteString("carrier", doc.Manifest.Carrier);
        w.WriteString("providerKind", doc.Manifest.ProviderKind);
        w.WriteString("providerFile", doc.Manifest.ProviderFile);
        w.WriteEndObject();

        var vp = doc.Viewport;
        w.WritePropertyName("viewport");
        w.WriteStartObject();
        w.WriteNumber("columns", vp.Columns);
        w.WriteNumber("rows", vp.Rows);
        w.WriteString("theme", vp.Theme);
        w.WriteNumber("scale", vp.Scale);
        w.WriteNumber("dpiScale", vp.DpiScale);
        w.WriteNumber("cellWidth", vp.CellWidth);
        w.WriteNumber("cellHeight", vp.CellHeight);
        w.WriteNumber("iconSize", vp.IconSize);
        w.WriteNumber("extX", vp.ExtX);
        w.WriteNumber("extY", vp.ExtY);
        w.WriteNumber("width", vp.Width);
        w.WriteNumber("height", vp.Height);
        w.WriteEndObject();

        w.WriteString("fixtureMode", doc.FixtureMode);

        // 原始帧：直接复用 Core 的 AOT 源生成序列化（WidgetJsonContext），保持与管道/宿主同一字段口径。
        w.WritePropertyName("frame");
        JsonSerializer.Serialize(w, doc.Frame, WidgetJsonContext.Default.WidgetFrame);

        var dl = doc.DisplayList;
        w.WritePropertyName("displayList");
        w.WriteStartObject();
        w.WriteNumber("columns", dl.Columns);
        w.WriteNumber("rows", dl.Rows);
        w.WriteNumber("totalRows", dl.TotalRows);
        w.WritePropertyName("entries");
        w.WriteStartArray();
        foreach (var e in dl.Entries) WriteEntry(w, e);
        w.WriteEndArray();
        w.WriteEndObject();
    }

    private static void WriteRect(Utf8JsonWriter w, RenderRect r)
    {
        w.WriteStartObject();
        w.WriteNumber("x", r.X);
        w.WriteNumber("y", r.Y);
        w.WriteNumber("w", r.Width);
        w.WriteNumber("h", r.Height);
        w.WriteEndObject();
    }

    private static void WriteEntry(Utf8JsonWriter w, RenderEntry e)
    {
        w.WriteStartObject();
        w.WriteString("kind", e.Kind);
        if (e.Role.Length > 0) w.WriteString("role", e.Role);
        if (e.Zone != null) w.WriteString("zone", e.Zone);
        if (e.Index.HasValue) w.WriteNumber("index", e.Index.Value);
        w.WritePropertyName("rect");
        WriteRect(w, e.Rect);
        if (e.Radius.HasValue) w.WriteNumber("radius", e.Radius.Value);
        if (e.Col.HasValue) w.WriteNumber("col", e.Col.Value);
        if (e.Row.HasValue) w.WriteNumber("row", e.Row.Value);
        if (e.SpanCols.HasValue) w.WriteNumber("spanCols", e.SpanCols.Value);
        if (e.SpanRows.HasValue) w.WriteNumber("spanRows", e.SpanRows.Value);
        if (e.Anchor != null) w.WriteString("anchor", e.Anchor);
        if (e.Text != null) w.WriteString("text", e.Text);
        if (e.SubText != null) w.WriteString("subText", e.SubText);
        if (e.Icon != null) w.WriteString("icon", e.Icon);
        if (e.Value.HasValue) w.WriteNumber("value", e.Value.Value);
        if (e.CommandId != null) w.WriteString("commandId", e.CommandId);
        if (e.Tooltip != null) w.WriteString("tooltip", e.Tooltip);
        if (e.Action != null) w.WriteString("action", e.Action);
        if (e.Target != null) w.WriteString("target", e.Target);
        if (e.CoverPath != null) w.WriteString("coverPath", e.CoverPath);
        if (e.Tone != null) w.WriteString("tone", e.Tone);
        if (e.Anim != null) w.WriteString("anim", e.Anim);
        if (e.Visible.HasValue) w.WriteBoolean("visible", e.Visible.Value);
        if (e.Interactive.HasValue) w.WriteBoolean("interactive", e.Interactive.Value);
        if (e.ThumbLength.HasValue) w.WriteNumber("thumbLength", e.ThumbLength.Value);
        if (e.Elements != null)
        {
            w.WritePropertyName("elements");
            w.WriteStartArray();
            foreach (var el in e.Elements) WriteElement(w, el);
            w.WriteEndArray();
        }
        w.WriteEndObject();
    }

    private static void WriteElement(Utf8JsonWriter w, RenderElement el)
    {
        w.WriteStartObject();
        w.WriteNumber("index", el.Index);
        w.WritePropertyName("rect");
        WriteRect(w, el.Rect);
        if (el.Text.Length > 0) w.WriteString("text", el.Text);
        if (el.SubText.Length > 0) w.WriteString("subText", el.SubText);
        if (el.Icon.Length > 0) w.WriteString("icon", el.Icon);
        if (el.Value >= 0) w.WriteNumber("value", el.Value);
        if (el.Anchor.Length > 0) w.WriteString("anchor", el.Anchor);
        if (el.Units.Length > 0) w.WriteString("units", el.Units);
        if (el.CommandId.Length > 0) w.WriteString("commandId", el.CommandId);
        if (el.IconOnly) w.WriteBoolean("iconOnly", true);
        if (Math.Abs(el.FontScale - 1) > 0.0001) w.WriteNumber("fontScale", el.FontScale);
        if (Math.Abs(el.ContentWidthRatio - 1) > 0.0001) w.WriteNumber("contentWidthRatio", el.ContentWidthRatio);
        if (el.ListRowHeight > 0) w.WriteNumber("listRowHeight", el.ListRowHeight);
        if (el.TextOverflow.Length > 0) w.WriteString("textOverflow", el.TextOverflow);
        if (el.Block.Length > 0) w.WriteString("block", el.Block);
        if (el.Level != 0) w.WriteNumber("level", el.Level);
        if (el.Control.Length > 0) w.WriteString("control", el.Control);
        if (el.Options is { Count: > 0 })
        {
            w.WritePropertyName("options");
            w.WriteStartArray();
            foreach (var o in el.Options) w.WriteStringValue(o);
            w.WriteEndArray();
        }
        if (el.ValueSuffix.Length > 0) w.WriteString("valueSuffix", el.ValueSuffix);
        if (el.Anim.Length > 0) w.WriteString("anim", el.Anim);
        if (el.Col != 0 || el.Row != 0 || el.SpanCols != 0 || el.SpanRows != 0)
        {
            w.WritePropertyName("cell");
            w.WriteStartObject();
            w.WriteNumber("col", el.Col);
            w.WriteNumber("row", el.Row);
            w.WriteNumber("spanCols", el.SpanCols);
            w.WriteNumber("spanRows", el.SpanRows);
            w.WriteEndObject();
        }
        if (el.TextStyles is { Count: > 0 })
        {
            w.WritePropertyName("textStyles");
            w.WriteStartArray();
            foreach (var st in el.TextStyles)
            {
                w.WriteStartObject();
                w.WriteNumber("start", st.Start);
                w.WriteNumber("length", st.Length);
                if (Math.Abs(st.FontScale - 1) > 0.0001) w.WriteNumber("fontScale", st.FontScale);
                if (st.Bold) w.WriteBoolean("bold", true);
                if (st.Italic) w.WriteBoolean("italic", true);
                if (st.Code) w.WriteBoolean("code", true);
                if (st.Strike) w.WriteBoolean("strike", true);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        w.WriteEndObject();
    }

    public static string ToIndentedString(RenderDocument doc) => Encoding.UTF8.GetString(ToUtf8Bytes(doc));
}
