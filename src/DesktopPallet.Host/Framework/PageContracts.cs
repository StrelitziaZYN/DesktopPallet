using System.Text.Json.Serialization;

namespace DesktopPallet.Host.Framework;

/// <summary>
/// 页面包（kind=page）宿主服务契约：宿主 → provider 的只读服务快照（ProviderContext.hostState 的 JSON 形态）。
/// 只包含通用的宿主服务数据（应用信息 / 舞台度量 / 组件与实例 / 主题包），不含任何页面布局语义；
/// 宿主与 provider 共享同一份源码编译（ProviderSdk Compile Link），保证只存在一套契约。
/// </summary>
public sealed class PageHostState
{
    /// <summary>应用版本号（三段式，如 0.6.1）。</summary>
    public string Version { get; set; } = "";
    /// <summary>当前是否浅色主题。</summary>
    public bool IsLight { get; set; } = true;
    /// <summary>主题模式：system / light / dark。</summary>
    public string ThemeMode { get; set; } = "";
    /// <summary>当前页面包 id（打开本页面时宿主传入）。</summary>
    public string PageId { get; set; } = "";
    /// <summary>对话框客户区尺寸（物理像素）。</summary>
    public PageWindowInfo Window { get; set; } = new();
    /// <summary>舞台度量（物理像素 / chrome 缩放），与宿主 8 区外延模型同源。</summary>
    public PageMetricsInfo Metrics { get; set; } = new();
    /// <summary>组件服务：已加载组件与实例运行状态。</summary>
    public PageWidgetsState Widgets { get; set; } = new();
    /// <summary>主题服务：图标包 / 背景包列表与生效项。</summary>
    public PageThemesState Themes { get; set; } = new();
}

public sealed class PageWindowInfo
{
    public float Width { get; set; }
    public float Height { get; set; }
}

public sealed class PageMetricsInfo
{
    /// <summary>单格宽 / 高（物理像素）。</summary>
    public float CellWidth { get; set; }
    public float CellHeight { get; set; }
    /// <summary>四边外延带宽度（物理像素，分别对应 x / y 方向）。</summary>
    public float ExtX { get; set; }
    public float ExtY { get; set; }
    /// <summary>chrome 缩放系数（按钮 / 标题 / 内边距基准）。</summary>
    public float ChromeScale { get; set; } = 1f;
}

public sealed class PageWidgetsState
{
    public List<PageWidgetItem> Items { get; set; } = new();
    public List<PageWidgetInstance> Instances { get; set; } = new();
}

public sealed class PageWidgetItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Version { get; set; } = "";
    /// <summary>载体档位标识（module-provider / native-provider / declarative-provider / inproc）。</summary>
    public string Tier { get; set; } = "";
    public bool Enabled { get; set; }
    public int Columns { get; set; }
    public int Rows { get; set; }
    public int InstanceCount { get; set; }
    public int RunningCount { get; set; }
}

public sealed class PageWidgetInstance
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Detail { get; set; } = "";
    public string Resource { get; set; } = "";
    public bool Running { get; set; }
    public string WidgetId { get; set; } = "";
}

public sealed class PageThemesState
{
    public string ActiveIconId { get; set; } = "";
    public string ActiveBackgroundId { get; set; } = "";
    public List<PageThemePack> IconPacks { get; set; } = new();
    public List<PageThemePack> BackgroundPacks { get; set; } = new();
}

/// <summary>一个主题包（图标包或背景包）的公开元数据与预览资源定位。</summary>
public sealed class PageThemePack
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>zip 文件名（不含目录）。</summary>
    public string File { get; set; } = "";
    /// <summary>zip 本地完整路径（provider 读取预览资源用）。</summary>
    public string Path { get; set; } = "";
    /// <summary>内容戳（文件长度 ^ 修改时间）；包被替换后变大，用于预览缓存键失效。</summary>
    public long Stamp { get; set; }
    /// <summary>图标包：图标数量；背景包：0。</summary>
    public int IconCount { get; set; }
    /// <summary>预览资源在包内的 assets/ 路径（图标包为首个图标，背景包为 background.asset）。</summary>
    public string PreviewAsset { get; set; } = "";
    /// <summary>背景参数（图标包为空串）。</summary>
    public string Fit { get; set; } = "";
    public string Align { get; set; } = "";
    public double Opacity { get; set; }
    public double Dim { get; set; }
}

/// <summary>页面外壳转发给页面 provider 的通用输入事件参数（@wheel / @scroll / @key / @dblclick 的 commandArgs）。</summary>
public sealed class PageCommandArgs
{
    /// <summary>指针 x / y（客户区物理像素）。</summary>
    public float X { get; set; }
    public float Y { get; set; }
    /// <summary>滚轮增量（原始 wheel delta，一格 = ±120）。</summary>
    public int Delta { get; set; }
    /// <summary>滚动条键：left / right。</summary>
    public string Id { get; set; } = "";
    /// <summary>滚动条目标比例 0..1。</summary>
    public float Value { get; set; }
    /// <summary>按键名：up / down / pageUp / pageDown / space / return / f5。</summary>
    public string Key { get; set; } = "";
}

/// <summary>页面外壳保留命令（宿主 → provider 的 invoke 命令名；页面 provider 自行决定是否处理）。</summary>
public static class PageCommands
{
    /// <summary>滚轮：args = PageCommandArgs{x,y,delta}。</summary>
    public const string Wheel = "@wheel";
    /// <summary>拖动滚动条：args = PageCommandArgs{id,value}。</summary>
    public const string Scroll = "@scroll";
    /// <summary>键盘：args = PageCommandArgs{key}。</summary>
    public const string Key = "@key";
    /// <summary>双击内容空白处：args = PageCommandArgs{x,y}。</summary>
    public const string DoubleClick = "@dblclick";
    /// <summary>页面被切换到前台 / 窗口重新激活：args 为空。</summary>
    public const string Activate = "@activate";
}

/// <summary>
/// 页面 provider 可请求的宿主服务动作（ProviderEffect.type；ref 为动作参数）。
/// 宿主 PageServices 统一分发，执行后刷新页面数据与全部托盘。
/// </summary>
public static class PageEffects
{
    /// <summary>切换组件启用态：ref = 组件 id。</summary>
    public const string WidgetsToggle = "widgets.toggle";
    /// <summary>为组件新增实例并启动：ref = 组件 id（文件夹类由宿主弹出目录选择框）。</summary>
    public const string WidgetsAddInstance = "widgets.addInstance";
    /// <summary>关闭（挂起）实例：ref = 实例 id。</summary>
    public const string WidgetsCloseInstance = "widgets.closeInstance";
    /// <summary>重新启动已关闭实例：ref = 实例 id。</summary>
    public const string WidgetsStartInstance = "widgets.startInstance";
    /// <summary>清除实例缓存并删除实例：ref = 实例 id。</summary>
    public const string WidgetsClearInstance = "widgets.clearInstance";
    /// <summary>选择主题包：ref = "icons:{id}" 或 "background:{id}"。</summary>
    public const string ThemeSelect = "theme.select";
    /// <summary>重新扫描 theme/icons 与 theme/backgrounds：ref 为空。</summary>
    public const string ThemeRescan = "theme.rescan";
}

/// <summary>页面契约的 JSON 源生成上下文（AOT 友好，宿主与 provider 共用）。</summary>
[JsonSourceGenerationOptions(WriteIndented = false, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(PageHostState))]
[JsonSerializable(typeof(PageCommandArgs))]
public partial class PageJsonContext : JsonSerializerContext
{
}
