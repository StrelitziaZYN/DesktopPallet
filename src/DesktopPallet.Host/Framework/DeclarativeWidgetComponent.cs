using DesktopPallet.Core.Widgets;
using DesktopPallet.ProviderProtocol;
using DesktopPallet.ProviderSdk;

namespace DesktopPallet.Host.Framework;

/// <summary>
/// 宿主进程内声明式插件组件：<see cref="DeclarativeFrameEngine"/>（ProviderSdk，与各 provider 共用的唯一实现）
/// 的薄适配层。宿主只保留舞台与通用声明式引擎，不认识任何具体业务能力——媒体、性能、文件投影等能力
/// 全部由插件包自带的 provider 提供。
/// </summary>
internal sealed class DeclarativeWidgetComponent : DeclarativeFrameEngine, IWidgetComponent
{
    private readonly string _version;
    private string _theme;
    private double _dpiScale;

    public DeclarativeWidgetComponent(WidgetPackageManifest manifest, WidgetDescriptor descriptor,
        WidgetInstanceConfig? instance, string theme, double dpiScale, Action<string>? log)
        : base(manifest, instance, log, descriptor)
    {
        _version = manifest.Version;
        _theme = theme;
        _dpiScale = dpiScale;
    }

    public string IsolationTier => "declarative-host";
    public long MemoryBytes => 0;

    // IWidgetComponent 的 EffectRequested 是宿主舞台级效果（WidgetEffect），
    // 声明式引擎产出 ProviderEffect（同字段），订阅时桥接转发；取消订阅需持有同一委托。
    private Action<WidgetEffect>? _effectHandlers;

    public new event Action<WidgetEffect>? EffectRequested
    {
        add
        {
            if (value == null) return;
            _effectHandlers += value;
            if (_effectHandlers == value)
                base.EffectRequested += OnEngineEffect;
        }
        remove
        {
            if (value == null) return;
            _effectHandlers -= value;
            if (_effectHandlers == null) base.EffectRequested -= OnEngineEffect;
        }
    }

    private void OnEngineEffect(ProviderEffect e)
        => _effectHandlers?.Invoke(new WidgetEffect { Type = e.Type, Ref = e.Ref });

    public void StopWorker() { }

    public override bool UpdateConfig(string configJson) => true;

    public new void SetGridSize(int columns, int rows) => base.SetGridSize(columns, rows);

    public static DeclarativeWidgetComponent? TryCreate(WidgetPackageManifest m,
        WidgetHostContext hostContext, Action<string>? log = null)
        => Create(m, hostContext, null, log);

    public static DeclarativeWidgetComponent? TryCreateInstance(WidgetPackageManifest m,
        WidgetHostContext hostContext, WidgetInstanceConfig instance, Action<string>? log = null)
        => Create(m, hostContext, instance, log);

    private static DeclarativeWidgetComponent? Create(WidgetPackageManifest m, WidgetHostContext hostContext,
        WidgetInstanceConfig? instance, Action<string>? log)
    {
        try
        {
            var descriptor = new WidgetDescriptor
            {
                Id = m.Id,
                DisplayName = string.IsNullOrWhiteSpace(m.Name) ? m.Id : m.Name,
                Kind = string.IsNullOrWhiteSpace(m.Kind) ? "generic" : m.Kind,
                AbiVersion = WidgetAbi.Version,
                Capabilities = m.Capabilities,
                Columns = m.Columns,
                Rows = m.Rows,
                IntervalMs = m.IntervalMs,
            }.Normalize();
            var cmp = new DeclarativeWidgetComponent(m, descriptor, instance, hostContext.Theme, hostContext.DpiScale, log);
            log?.Invoke($"declarative widget created: {descriptor.Id} instance={cmp.InstanceId} caps={descriptor.Capabilities} " +
                        $"primitives={m.Ui?.Primitives.Count ?? 0} settings={m.Settings?.Fields.Count ?? 0}");
            return cmp;
        }
        catch (Exception ex)
        {
            log?.Invoke($"declarative widget create failed: {ex.Message}");
            return null;
        }
    }
}
