using DesktopPallet.Core.Widgets;

namespace DesktopPallet.Host.Framework;

/// <summary>
/// provider 契约（widget-evo / EV-17，冻结只增不改）：
/// 宿主只保留舞台与接口，业务能力实现全部下放插件包。
/// 契约本身不出现任何具体业务能力名，官方插件与第三方同构。
/// </summary>
internal interface IWidgetProvider
{
    /// <summary>实现形态："declarative" | "native" | "script"。</summary>
    string Kind { get; }

    /// <summary>画面：只返回条目/元素数据，不绘制、不接触窗口句柄。</summary>
    WidgetFrame GetFrame(ProviderContext ctx);

    /// <summary>交互：执行插件自己声明的命令。</summary>
    WidgetResult Invoke(string command);

    /// <summary>定时：周期由插件声明，宿主只提供节拍。</summary>
    void OnTick();

    /// <summary>数据：实例存储键值（JSON 字符串）。</summary>
    string GetConfig();
}

/// <summary>宿主下发给 provider 的只读舞台上下文（仅几何/主题/实例元数据，无业务能力）。</summary>
internal sealed class ProviderContext
{
    public string InstanceId { get; init; } = "";
    public int Columns { get; init; } = 3;
    public int Rows { get; init; } = 2;
    public double DpiScale { get; init; } = 1.0;
    public string Theme { get; init; } = "";
    public string ConfigJson { get; init; } = "";
}

/// <summary>
/// <see cref="IWidgetProvider"/> → <see cref="IWidgetComponent"/> 的宿主薄适配层：
/// 舞台元数据由宿主注入，取帧/命令/配置一律转发 provider，不含任何业务分支。
/// </summary>
internal sealed class WidgetProviderAdapter : IWidgetComponent
{
    private readonly IWidgetProvider _provider;
    private int _columns;
    private int _rows;

    public WidgetProviderAdapter(IWidgetProvider provider, WidgetDescriptor descriptor,
        string version, string isolationTier, int columns, int rows, double dpiScale, string theme)
    {
        _provider = provider;
        Descriptor = descriptor;
        Version = version;
        IsolationTier = isolationTier;
        _columns = columns;
        _rows = rows;
        DpiScale = dpiScale;
        Theme = theme;
    }

    public WidgetDescriptor Descriptor { get; }
    public string IsolationTier { get; }
    public string Version { get; }
    public long MemoryBytes => 0;
    public double DpiScale { get; }
    public string Theme { get; }
    private string ConfigJson { get; set; } = "";

    public event Action<WidgetEffect>? EffectRequested;

    /// <summary>桥/宿主请求舞台级效果（EffectRequested 的唯一触发入口）。</summary>
    public void RequestEffect(WidgetEffect effect) => EffectRequested?.Invoke(effect);

    public WidgetFrame GetFrame() => _provider.GetFrame(new ProviderContext
    {
        InstanceId = Descriptor.Id,
        Columns = _columns,
        Rows = _rows,
        DpiScale = DpiScale,
        Theme = Theme,
        ConfigJson = ConfigJson,
    });

    public WidgetResult Invoke(WidgetCommand command) =>
        _provider.Invoke(command?.Id ?? "");

    public void OnTick() => _provider.OnTick();

    public bool UpdateConfig(string configJson)
    {
        ConfigJson = configJson ?? "";
        return true;
    }

    public void StopWorker() { }

    public void SetGridSize(int columns, int rows)
    {
        _columns = columns;
        _rows = rows;
    }

    public string GetConfig() => _provider.GetConfig();

    public void Dispose() { }
}
