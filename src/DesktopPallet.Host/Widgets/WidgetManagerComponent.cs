using System.Drawing;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Rendering;
using DesktopPallet.ProviderSdk;

namespace DesktopPallet.Host.Widgets;

/// <summary>
/// 组件管理内置声明式组件（宿主内建、不落盘、随启动默认加载）：
/// 与插件同构——以代码构造的声明式 manifest 描述自身，通过 <see cref="DeclarativeFrameEngine"/>
/// 的帧契约产出组件管理内容：左栏 3 列×3 行 = 组件行，右栏 4 列×3 行 = 当前选中组件的实例行。
/// 行内用通用控件元素（toggle / button / status）表达；框架只负责渲染，本组件只提供数据与命令。
/// </summary>
internal sealed class WidgetManagerComponent : DeclarativeFrameEngine
{
    private readonly WidgetManagerContext? _manager;
    private long _seq;

    /// <summary>左栏 / 右栏清单的首行索引（窗口滚轮维护）。</summary>
    public int ComponentScroll { get; set; }
    public int InstanceScroll { get; set; }
    /// <summary>每栏可显示的行数（窗口按区域高度测算，默认 7）。</summary>
    public int VisibleComponentRows { get; set; } = 6;
    public int VisibleInstanceRows { get; set; } = 6;

    /// <summary>清单行高（物理像素，不随 chrome scale）。</summary>
    public const float RowH = 68f;
    /// <summary>标题行高度：清单整体从标题行下沿开始（下移一个标题行高度），不留额外空行。</summary>
    public const float HeaderH = 30f;
    /// <summary>清单左右内边距（物理像素）。</summary>
    public const float PadX = 14f;

    private readonly float _cellW;
    private readonly float _cellH;

    public WidgetManagerComponent(WidgetManagerContext? manager, string theme, double dpiScale, Action<string>? log = null)
        : base(BuildManifest(), null, log)
    {
        _manager = manager;
        var m = CatalogMetrics();
        _cellW = Math.Max(1, m.CellWidth);
        _cellH = Math.Max(1, m.CellHeight);
    }

    /// <summary>内置声明式清单（代码构造，不读磁盘、不参与 --lint 的包扫描）。</summary>
    private static WidgetPackageManifest BuildManifest() => new()
    {
        Id = "host.widget-manager",
        Name = "组件管理",
        Description = "宿主内置组件管理窗口（声明式组件，随启动默认加载）",
        Author = "DesktopPallet",
        Version = "1.0.0",
        Kind = "widget-manager",
        Icon = "settings",
        Entry = "",
        MinCoreAbi = WidgetAbi.Version,
        Columns = 7,
        Rows = 3,
        IntervalMs = 500,
        Ui = new WidgetUiSpec
        {
            Title = "组件管理",
            Primitives = new List<WidgetPrimitiveDef>(),
            ShowSettingsButton = false,
        },
    };

    private static DesktopMetrics CatalogMetrics()
    {
        try { return Host.Services.Catalog.Shared.Metrics; } catch { return new DesktopMetrics(48, 112, 147, "default"); }
    }

    /// <summary>左栏清单区域宽（3 列）/ 右栏（4 列）与高（3 行），物理像素。</summary>
    public float LeftW => 3f * _cellW;
    public float RightW => 4f * _cellW;
    public float AreaH => 3f * _cellH;

    public override WidgetFrame GetFrame()
    {
        var frame = new WidgetFrame
        {
            Title = "组件管理",
            Icon = "settings",
            Sequence = ++_seq,
            ShowSettingsButton = false,
        };

        // 内容由组件管理上下文（宿主注入）提供；无上下文时给空态。
        var items = _manager?.LoadItems() ?? (IReadOnlyList<WidgetManagerItem>)Array.Empty<WidgetManagerItem>();

        // 左栏：整个 3 列×3 行 = 一个合并单元格区域（清单容器）。
        int visibleRows = Math.Max(1, VisibleComponentRows);
        var left = new WidgetFrameItem
        {
            SpanCols = 3, SpanRows = 3, GridCol = 0, GridRow = 0,
            Elements = new List<WidgetFrameElement>(),
        };
        BuildListHeader(left.Elements, LeftW, "已检测到的组件", items.Count, ComponentScroll, visibleRows);
        if (items.Count == 0)
        {
            left.Elements.Add(new WidgetFrameElement
            {
                Units = "px", Control = "status", Text = "未检测到已安装的组件", Value = -1, CommandId = "",
                CellAnchor = "centerLeft", X = PadX, Y = HeaderH + 8f, W = 220f, H = 18f,
            });
        }
        else
        {
            int compFirst = Math.Clamp(ComponentScroll, 0, Math.Max(0, items.Count - visibleRows));
            for (int r = 0; r < visibleRows; r++)
            {
                int idx = compFirst + r;
                if (idx >= items.Count) break;
                AppendComponentRow(left.Elements, items[idx], LeftW, r);
            }
        }
        frame.Items.Add(left);

        // 右栏：4 列×3 行合并区域，展示全部「正在运行」的实例（跨组件汇总）。
        var running = new List<WidgetManagerInstance>();
        foreach (var it in items)
        {
            try
            {
                var list = _manager?.LoadInstances(it.Id) ?? Array.Empty<WidgetManagerInstance>();
                foreach (var inst in list)
                    if (inst.Running) running.Add(inst);
            }
            catch { /* 单个组件读取失败不影响其它行 */ }
        }
        var right = new WidgetFrameItem
        {
            SpanCols = 4, SpanRows = 3, GridCol = 3, GridRow = 0,
            Elements = new List<WidgetFrameElement>(),
        };
        int instVisible = Math.Max(1, VisibleInstanceRows);
        BuildListHeader(right.Elements, RightW, "正在运行的实例", running.Count, InstanceScroll, instVisible);
        if (running.Count == 0)
        {
            right.Elements.Add(new WidgetFrameElement
            {
                Units = "px", Control = "status", Text = "暂无正在运行的实例", Value = -1, CommandId = "",
                CellAnchor = "centerLeft", X = PadX, Y = HeaderH + 8f, W = 220f, H = 18f,
            });
        }
        else
        {
            int instFirst = Math.Clamp(InstanceScroll, 0, Math.Max(0, running.Count - instVisible));
            for (int r = 0; r < instVisible; r++)
            {
                int idx = instFirst + r;
                if (idx >= running.Count) break;
                AppendInstanceRow(right.Elements, running[idx], RightW, r);
            }
        }
        frame.Items.Add(right);
        return frame;
    }

    /// <summary>栏目标题：右对齐（与行内右侧控件列同一边），超出可视行数时带分页指示（当前/总页）。</summary>
    private static void BuildListHeader(List<WidgetFrameElement> els, float areaW, string title, int total, int scroll, int visibleRows)
    {
        int pages = Math.Max(1, (total + visibleRows - 1) / visibleRows);
        int page = pages <= 1 ? 1 : Math.Clamp(scroll / visibleRows + 1, 1, pages);
        string text = pages > 1 ? $"{title}  {page}/{pages}" : title;
        els.Add(new WidgetFrameElement
        {
            Units = "px", Control = "status", Text = text, Value = -1, CommandId = "",
            CellAnchor = "centerLeft", X = PadX, Y = 8f, W = 260f, H = 18f,
        });
    }

    /// <summary>组件清单行（行高 56px）：名称+副文本在左；开关在上、增加托盘在下，右对齐；不显示运行中。</summary>
    private static void AppendComponentRow(List<WidgetFrameElement> els, WidgetManagerItem it, float areaW, int row)
    {
        float y = HeaderH + row * RowH;
        float rightEdge = areaW - PadX;
        float textW = Math.Max(40f, rightEdge - 76f - 10f - PadX);
        els.Add(new WidgetFrameElement
        {
            Units = "px", Text = it.Name, SubText = RowSubText(it), CellAnchor = "centerLeft",
            X = PadX, Y = y + 4f, W = textW, H = 60f,
        });
        els.Add(new WidgetFrameElement
        {
            Units = "px", Control = "toggle", Value = it.Enabled ? 1 : 0,
            CommandId = "mgr:switch:" + it.Id,
            X = rightEdge - 36f, Y = y + 8f, W = 36f, H = 18f,
        });
        els.Add(new WidgetFrameElement
        {
            Units = "px", Control = "button", Text = "增加托盘",
            CommandId = "mgr:add:" + it.Id,
            X = rightEdge - 76f, Y = y + 34f, W = 76f, H = 24f,
        });
    }

    /// <summary>实例清单行（行高 56px）：名称+副文本在左；运行中在上；关闭/启动与「清除缓存」在下并排右对齐。</summary>
    private static void AppendInstanceRow(List<WidgetFrameElement> els, WidgetManagerInstance inst, float areaW, int row)
    {
        float y = HeaderH + row * RowH;
        float rightEdge = areaW - PadX;
        // 底部按钮组：清除缓存（宽 72）在左、关闭/启动（宽 56）在最右，间距 6px。
        const float clearW = 72f;
        const float actionW = 56f;
        const float btnGap = 6f;
        float textW = Math.Max(40f, rightEdge - clearW - btnGap - actionW - 10f - PadX);
        els.Add(new WidgetFrameElement
        {
            Units = "px", Text = inst.Name, SubText = inst.Detail + " · " + inst.Resource,
            CellAnchor = "centerLeft",
            X = PadX, Y = y + 4f, W = textW, H = 60f,
        });
        els.Add(new WidgetFrameElement
        {
            Units = "px", Control = "status", Text = inst.Running ? "运行中" : "已关闭",
            Value = inst.Running ? 1 : 0, CommandId = "",
            CellAnchor = "centerRight",
            X = rightEdge - 60f, Y = y + 6f, W = 60f, H = 18f,
        });
        els.Add(new WidgetFrameElement
        {
            Units = "px", Control = "button", Text = "清除缓存",
            CommandId = "mgr:clear:" + inst.Id,
            X = rightEdge - actionW - btnGap - clearW, Y = y + 34f, W = clearW, H = 24f,
        });
        els.Add(new WidgetFrameElement
        {
            Units = "px", Control = "button", Text = inst.Running ? "关闭" : "启动",
            CommandId = "mgr:inst:" + inst.Id,
            X = rightEdge - actionW, Y = y + 34f, W = actionW, H = 24f,
        });
    }

    private static string TierText(string tier) => tier.ToLowerInvariant() switch
    {
        "inproc" => "内置",
        "declarative-host" => "声明式",
        "native-provider" => "插件 provider",
        "script" => "脚本",
        _ => tier,
    };

    private static string RowSubText(WidgetManagerItem it) =>
        $"{(string.IsNullOrEmpty(it.Version) ? "v?" : "v" + it.Version)} · {TierText(it.IsolationTier)} · 实例 {it.RunningCount}/{it.InstanceCount}";
}
