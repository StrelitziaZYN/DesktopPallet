using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Native;

namespace DesktopPallet.Host.Services;

/// <summary>
/// 宿主数据的唯一只读目录：度量 / 主题 / 性能样本 / 媒体会话 / 配置 / 已装组件。
/// 窗口与组件管理一律经此取快照，不再各自直调注册表、DPI 或探针；
/// 复用 ThemeService、DesktopMetricsService、SystemPerformanceProbe、MediaProbe、ConfigStore、WidgetRegistry。
/// UI 线程事件驱动（Changed 表示快照失效），不引入新线程模型。
/// </summary>
internal sealed class Catalog
{
    public static Catalog Shared { get; } = new();

    private readonly object _gate = new();
    private DesktopMetrics _metrics;
    private uint _dpi;
    private bool _metricsValid;
    // 弱引用：Catalog 是单例，不得因持有注册表而阻止其释放。
    private WeakReference<WidgetRegistry>? _registryRef;

    private Catalog()
    {
        ThemeService.Shared.Changed += _ => Invalidate();
    }

    /// <summary>任一数据源变化后广播，订阅方按需重取快照。</summary>
    public event Action? Changed;

    public uint Dpi { get { EnsureMetrics(); return _dpi; } }

    public DesktopMetrics Metrics { get { EnsureMetrics(); return _metrics; } }

    public ThemeService.ThemeState Theme => ThemeService.Shared.Current;

    public string PerfSamples(int minIntervalMs = 500) => SystemPerformanceProbe.Shared.TryGetSnapshot(minIntervalMs);

    public IReadOnlyList<MediaProbe.Session> MediaSessions => MediaProbe.GetSessions();

    public AppConfig Config => new ConfigStore().Load();

    public IReadOnlyList<WidgetPackageManifest> InstalledWidgets
        => _registryRef != null && _registryRef.TryGetTarget(out var r)
            ? r.GetPackageManifests()
            : Array.Empty<WidgetPackageManifest>();

    /// <summary>由 Program 在创建组件注册表后注入，供 Catalog 提供已装组件快照。</summary>
    public void SetRegistry(WidgetRegistry registry)
    {
        _registryRef = new WeakReference<WidgetRegistry>(registry);
        Invalidate();
    }

    /// <summary>DPI / 显示器 / 主题 / 媒体源变化后使度量缓存失效并广播。</summary>
    public void Invalidate()
    {
        lock (_gate) { _metricsValid = false; }
        Changed?.Invoke();
    }

    private void EnsureMetrics()
    {
        lock (_gate)
        {
            if (_metricsValid) return;
            _dpi = Win32.GetDpiForSystem();
            if (_dpi == 0) _dpi = 96;
            _metrics = DesktopMetricsService.QueryMetrics(_dpi);
            _metricsValid = true;
        }
    }
}
