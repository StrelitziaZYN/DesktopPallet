using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Rendering;
using DesktopPallet.ProviderSdk;

namespace DesktopPallet.Host.Widgets;

/// <summary>
/// 组件管理内置声明式组件（宿主内建、不落盘、随启动默认加载）：
/// 与插件同构——以代码构造的声明式 manifest 描述自身，通过 <see cref="DeclarativeFrameEngine"/>
/// 的帧契约产出组件管理内容（左栏组件行 + 右栏实例行，行内用通用控件元素表达）。
/// 框架只负责渲染这些内容；本组件只提供自己的数据与命令，不认识其他业务能力。
/// </summary>
internal sealed class WidgetManagerComponent : DeclarativeFrameEngine
{
    private readonly WidgetManagerContext? _manager;
    private long _seq;

    public WidgetManagerComponent(WidgetManagerContext? manager, string theme, double dpiScale, Action<string>? log = null)
        : base(BuildManifest(), null, log)
    {
        _manager = manager;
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
        if (items.Count == 0)
        {
            frame.Items.Add(new WidgetFrameItem { Text = "未检测到已安装的组件", Icon = "settings" });
            return frame;
        }
        // 左栏：每个组件一行（名称/副文本 + 行内控件元素）。
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            frame.Items.Add(new WidgetFrameItem
            {
                Text = it.Name,
                SubText = $"{(string.IsNullOrEmpty(it.Version) ? "v?" : "v" + it.Version)} · {TierText(it.IsolationTier)}",
                Tooltip = it.DetailTip,
                SpanCols = 3,
                SpanRows = 1,
                CellAnchor = "centerLeft",
                Elements = BuildComponentRowElements(it),
            });
        }
        return frame;
    }

    private static string TierText(string tier) => tier.ToLowerInvariant() switch
    {
        "inproc" => "内置",
        "declarative-host" => "声明式",
        "native-provider" => "插件 provider",
        "script" => "脚本",
        _ => tier,
    };

    private static List<WidgetFrameElement> BuildComponentRowElements(WidgetManagerItem it) => new()
    {
        new WidgetFrameElement
        {
            CommandId = "mgr:detail:" + it.Id,
            IconOnly = true,
            Icon = "glyph:E946", // 圆形感叹号（详情/能力提示）
            CellAnchor = "centerRight",
            Units = "cell", X = 0.62f, Y = 0.28f, W = 0.08f, H = 0.22f,
        },
        new WidgetFrameElement
        {
            Control = "status",
            Text = it.RunningCount > 0 ? "运行中" : "已关闭",
            Value = it.RunningCount > 0 ? 1 : 0,
            CommandId = "",
            CellAnchor = "centerRight",
            Units = "cell", X = 0.70f, Y = 0.06f, W = 0.28f, H = 0.24f,
        },
        new WidgetFrameElement
        {
            Control = "toggle",
            Value = it.Enabled ? 1 : 0,
            CommandId = "mgr:switch:" + it.Id,
            CellAnchor = "centerRight",
            Units = "cell", X = 0.88f, Y = 0.34f, W = 0.10f, H = 0.28f,
        },
        new WidgetFrameElement
        {
            Control = "button",
            Text = "增加托盘",
            CommandId = "mgr:add:" + it.Id,
            CellAnchor = "centerRight",
            Units = "cell", X = 0.80f, Y = 0.66f, W = 0.18f, H = 0.28f,
        },
    };
}
