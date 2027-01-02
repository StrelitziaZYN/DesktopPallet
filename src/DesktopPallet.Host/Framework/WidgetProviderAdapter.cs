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
        string version, string isolationTier, int columns, int rows, double dpiScale, string theme,
        PackageAssetStore? assets = null, IReadOnlyDictionary<string, string>? icons = null)
    {
        _provider = provider;
        Descriptor = descriptor;
        Version = version;
        IsolationTier = isolationTier;
        _columns = columns;
        _rows = rows;
        DpiScale = dpiScale;
        Theme = theme;
        Assets = assets;
        PackageIcons = icons;
    }

    public WidgetDescriptor Descriptor { get; }
    public string IsolationTier { get; }
    public string Version { get; }
    public long MemoryBytes => _provider is ExternalProvider ep ? ep.WorkingSetBytes : 0;
    /// <summary>底层 provider（退出期需要并发关闭时由宿主读取）。</summary>
    public IWidgetProvider Provider => _provider;
    public double DpiScale { get; }
    public string Theme { get; }
    public PackageAssetStore? Assets { get; }
    public IReadOnlyDictionary<string, string>? PackageIcons { get; }

    public event Action<WidgetEffect>? EffectRequested;

    /// <summary>桥/宿主请求舞台级效果（EffectRequested 的唯一触发入口）。</summary>
    public void RequestEffect(WidgetEffect effect) => EffectRequested?.Invoke(effect);

    public WidgetFrame GetFrame() => GetFrame("");

    public WidgetFrame GetFrame(string hostState) => _provider.GetFrame(new ProviderContext
    {
        InstanceId = Descriptor.Id,
        Columns = _columns,
        Rows = _rows,
        DpiScale = DpiScale,
        Theme = Theme,
        ConfigJson = "",
        HostState = hostState ?? "",
    });

    public WidgetResult Invoke(WidgetCommand command) =>
        _provider is IWidgetCommandProvider cp
            ? cp.Invoke(command)
            : _provider.Invoke(command?.Id ?? "");

    public void StopWorker() { }

    public void SetGridSize(int columns, int rows)
    {
        _columns = columns;
        _rows = rows;
    }

    public void Dispose()
    {
        if (_provider is IDisposable d) d.Dispose();
    }
}
