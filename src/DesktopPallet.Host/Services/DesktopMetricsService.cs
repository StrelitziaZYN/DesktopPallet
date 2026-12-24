using DesktopPallet.Core;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Native;

namespace DesktopPallet.Host.Services;

/// <summary>
/// 桌面度量的唯一解析实现：抽自 ResidentHost.ResolveDesktop / Program.ResolveDesktop /
/// WidgetWindow.QueryMetrics 三份等价逻辑。快照采集 → Shell 视图/注册表/SPI → MetricsResolver.Resolve
/// 只在此处串联；调用方只拿结果，不各自拼装度量。
/// </summary>
internal static class DesktopMetricsService
{
    /// <summary>宿主启动/重载用：可选准备 WorkerW，同时返回桌面层快照与系统 DPI。</summary>
    public static (DesktopMetrics Metrics, DesktopProbe.DesktopLayerSnapshot Snap, uint Dpi)
        ResolveDesktop(bool prepareWorkerW = true)
    {
        var snap = DesktopProbe.Capture(prepareWorkerW);
        uint dpi = Win32.GetDpiForSystem();
        return (ResolveMetrics(snap, dpi), snap, dpi);
    }

    /// <summary>托盘窗口在 DPI / 显示器变化后重算度量（不准备 WorkerW）。</summary>
    public static DesktopMetrics QueryMetrics(uint dpi)
    {
        var snap = DesktopProbe.Capture(prepareWorkerW: false);
        return ResolveMetrics(snap, dpi);
    }

    private static DesktopMetrics ResolveMetrics(DesktopProbe.DesktopLayerSnapshot snap, uint dpi)
    {
        DesktopProbe.TryGetListViewOrigin(snap, out var ox, out var oy);
        var live = ShellBridge.QueryDesktopViewMetrics(snap.DefViewHwnd);
        var reg = MetricsResolver.ReadRegistryMetrics();
        var spi = MetricsResolver.ReadSpi();
        return MetricsResolver.Resolve(dpi, live, reg, spi, ox, oy);
    }
}
