using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Providers;

namespace DesktopPallet.Host.Framework;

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
    public long MemoryBytes => _provider is ExternalProvider ep ? ep.WorkingSetBytes : 0;
    /// <summary>底层 provider（退出期需要并发关闭时由宿主读取）。</summary>
    public IWidgetProvider Provider => _provider;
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
        _provider is IWidgetCommandProvider cp
            ? cp.Invoke(command)
            : _provider.Invoke(command?.Id ?? "");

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

    public void Dispose()
    {
        if (_provider is IDisposable d) d.Dispose();
    }
}
