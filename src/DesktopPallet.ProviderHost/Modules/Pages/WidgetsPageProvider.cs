using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.ProviderProtocol;

namespace DesktopPallet.ProviderHost.Pages;

/// <summary>
/// 内置页面包「组件管理」（manifest.kind = page，module dp.page.widgets）的 provider。
/// 左栏 4×3 格 = 已检测到的组件（开关 / 增加托盘），右栏 4×3 格 = 正在运行的实例（状态 / 清除缓存 / 关闭·启动）；
/// 数据来自宿主服务快照 state.widgets；交互以 PageEffects.widgets.* 请求宿主执行，宿主是唯一数据写入方。
/// 滚动位置 / 键盘选择为本进程内视图状态（每页一个常驻 provider 进程）。
/// </summary>
internal sealed class WidgetsPageProvider : PageProviderBase
{
    public const float RowH = 68f;
    public const float HeaderH = 30f;
    public const float PadX = 14f;
    public const int RightCol = 4;

    private const string CmdSwitch = "mgr:switch:";
    private const string CmdAdd = "mgr:add:";
    private const string CmdInstance = "mgr:inst:";
    private const string CmdClear = "mgr:clear:";

    private int _selected;

    public WidgetsPageProvider(ProviderRequest init) : base(init) { }

    private IReadOnlyList<PageWidgetItem> Items => State.Widgets.Items;

    private List<PageWidgetInstance> RunningInstances()
    {
        var list = new List<PageWidgetInstance>();
        foreach (var inst in State.Widgets.Instances)
            if (inst.Running) list.Add(inst);
        return list;
    }

    protected override WidgetFrame BuildFrame()
    {
        var items = Items;
        var running = RunningInstances();

        float cellW = Math.Max(1f, M.CellWidth);
        float cellH = Math.Max(1f, M.CellHeight);
        float areaW = 4f * cellW;
        _selected = Math.Clamp(_selected, 0, Math.Max(0, items.Count - 1));

        // 一次性输出全部行（不按可见行切片）：声明 ScrollTarget = "cell"（逐格滚动模式），
        // 由宿主按「每个占用单元格」判断左栏（4×3 格）/ 右栏（4×3 格）的内容高度是否超出显示上限，
        // 超出则各自独立滚动并显示外延滚动条（仅滚动动画期间出现；不常驻、不交互）。
        var frame = new WidgetFrame
        {
            Title = PageTitle,
            Icon = "settings",
            Sequence = ++Seq,
            ShowSettingsButton = false,
            ScrollTarget = "cell",
        };

        // ---- 左栏：组件清单 ----
        var left = new WidgetFrameItem
        {
            SpanCols = RightCol, SpanRows = 3, GridCol = 0, GridRow = 0,
            Elements = new List<WidgetFrameElement>(),
        };
        BuildListHeader(left.Elements, "已检测到的组件", items.Count);
        if (items.Count == 0)
        {
            left.Elements.Add(EmptyHint("未检测到已安装的组件"));
        }
        else
        {
            for (int r = 0; r < items.Count; r++)
                AppendComponentRow(left.Elements, items[r], areaW, r);
        }
        frame.Items.Add(left);

        // ---- 右栏：正在运行的实例 ----
        var right = new WidgetFrameItem
        {
            SpanCols = 8 - RightCol, SpanRows = 3, GridCol = RightCol, GridRow = 0,
            Elements = new List<WidgetFrameElement>(),
        };
        BuildListHeader(right.Elements, "正在运行的实例", running.Count);
        if (running.Count == 0)
        {
            right.Elements.Add(EmptyHint("暂无正在运行的实例"));
        }
        else
        {
            for (int r = 0; r < running.Count; r++)
                AppendInstanceRow(right.Elements, running[r], areaW, r);
        }
        frame.Items.Add(right);

        return frame;
    }

    private static WidgetFrameElement EmptyHint(string text) => new()
    {
        Units = "px", Control = "status", Text = text, Value = -1, CommandId = "",
        CellAnchor = "centerLeft", X = PadX, Y = HeaderH + 8f, W = 220f, H = 18f,
    };

    private static void BuildListHeader(List<WidgetFrameElement> els, string title, int total)
    {
        string text = $"{title} · {total}";
        els.Add(new WidgetFrameElement
        {
            Units = "px", Control = "status", Text = text, Value = -1, CommandId = "",
            CellAnchor = "centerLeft", X = PadX, Y = 8f, W = 260f, H = 18f,
        });
    }

    private static void AppendComponentRow(List<WidgetFrameElement> els, PageWidgetItem it, float areaW, int row)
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
            CommandId = CmdSwitch + it.Id,
            X = rightEdge - 36f, Y = y + 8f, W = 36f, H = 18f,
        });
        els.Add(new WidgetFrameElement
        {
            Units = "px", Control = "button", Text = "增加托盘",
            CommandId = CmdAdd + it.Id,
            X = rightEdge - 76f, Y = y + 34f, W = 76f, H = 24f,
        });
    }

    private static void AppendInstanceRow(List<WidgetFrameElement> els, PageWidgetInstance inst, float areaW, int row)
    {
        float y = HeaderH + row * RowH;
        float rightEdge = areaW - PadX;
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
            CommandId = CmdClear + inst.Id,
            X = rightEdge - actionW - btnGap - clearW, Y = y + 34f, W = clearW, H = 24f,
        });
        els.Add(new WidgetFrameElement
        {
            Units = "px", Control = "button", Text = inst.Running ? "关闭" : "启动",
            CommandId = CmdInstance + inst.Id,
            X = rightEdge - actionW, Y = y + 34f, W = actionW, H = 24f,
        });
    }

    private static string TierText(string tier) => (tier ?? "").ToLowerInvariant() switch
    {
        "inproc" => "内置",
        "declarative-host" => "声明式",
        "declarative-provider" => "声明式",
        "module-provider" => "插件 provider",
        "native-provider" => "插件 provider",
        _ => tier ?? "",
    };

    private static string RowSubText(PageWidgetItem it) =>
        $"{(string.IsNullOrEmpty(it.Version) ? "v?" : "v" + it.Version)} · {TierText(it.Tier)} · 实例 {it.RunningCount}/{it.InstanceCount}";

    /* ---------------- 视图状态与命令 ---------------- */

    protected override WidgetResult Handle(string command, string args)
    {
        switch (command)
        {
            // 滚动由宿主统一完成（内容一次性全量输出，宿主按 ScrollMode=content 平移）：
            // 滚轮 / 滚动条拖动只作为宿主输入，不再改变 provider 视图状态。
            case PageCommands.Wheel:
            case PageCommands.Scroll:
                return Handled();
            case PageCommands.Key:
                return HandleKey(ParseArgs(args).Key);
            case PageCommands.DoubleClick:
            {
                // 双击的行号由宿主按内容滚动偏移换算到内容坐标后判定：
                // 这里以「当前可见区 → 内容坐标」近似沿用旧公式（宿主只传 x/y，不折算滚动偏移）。
                var a = ParseArgs(args);
                float leftW = RightCol * Math.Max(1f, M.CellWidth);
                if (a.X >= M.ExtX && a.X < M.ExtX + leftW)
                {
                    int row = (int)((a.Y - M.ExtY - HeaderH) / RowH);
                    if (row >= 0 && row < Items.Count)
                    {
                        _selected = row;
                        EmitEffect(PageEffects.WidgetsToggle, Items[row].Id);
                    }
                }
                return Handled();
            }
            case PageCommands.Activate:
                return Handled();
        }

        if (command.StartsWith(CmdSwitch, StringComparison.Ordinal))
        {
            EmitEffect(PageEffects.WidgetsToggle, command[CmdSwitch.Length..]);
            return Handled();
        }
        if (command.StartsWith(CmdAdd, StringComparison.Ordinal))
        {
            EmitEffect(PageEffects.WidgetsAddInstance, command[CmdAdd.Length..]);
            return Handled();
        }
        if (command.StartsWith(CmdInstance, StringComparison.Ordinal))
        {
            string id = command[CmdInstance.Length..];
            PageWidgetInstance? inst = null;
            foreach (var i in State.Widgets.Instances)
                if (string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase)) { inst = i; break; }
            if (inst == null) return Ignored();
            EmitEffect(inst.Running ? PageEffects.WidgetsCloseInstance : PageEffects.WidgetsStartInstance, inst.Id);
            return Handled();
        }
        if (command.StartsWith(CmdClear, StringComparison.Ordinal))
        {
            EmitEffect(PageEffects.WidgetsClearInstance, command[CmdClear.Length..]);
            return Handled();
        }
        return Ignored();
    }

    private WidgetResult HandleKey(string key)
    {
        switch ((key ?? "").Trim().ToLowerInvariant())
        {
            case "up":
                _selected = Math.Max(0, _selected - 1);
                return Handled();
            case "down":
                _selected = Math.Min(Math.Max(0, Items.Count - 1), _selected + 1);
                return Handled();
            case "pageup":
                _selected = Math.Max(0, _selected - 6);
                return Handled();
            case "pagedown":
                _selected = Math.Min(Math.Max(0, Items.Count - 1), _selected + 6);
                return Handled();
            case "space":
            case "return":
                if (_selected >= 0 && _selected < Items.Count)
                {
                    EmitEffect(PageEffects.WidgetsToggle, Items[_selected].Id);
                    return Handled();
                }
                return Ignored();
            default:
                return Ignored();
        }
    }
}
