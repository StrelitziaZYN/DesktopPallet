using DesktopPallet.Host.Framework;
using DesktopPallet.ProviderProtocol;

namespace DesktopPallet.ProviderHost;

/// <summary>
/// 官方 provider 业务模块的统一注册项（方案 A）：
/// 业务实现与 provider-host 共享底座编入同一 AOT 镜像，宿主只按 module id 指派，
/// 不认识任何具体能力名——新增官方模块 = 新增注册项，宿主舞台零改动。
///
/// 红线：不得按 pluginId 做 switch 分派能力；模块一律通过同一抽象
/// （<see cref="IWidgetProvider"/> 工厂）接入，与第三方 module/native 载体同构。
/// </summary>
internal sealed record ModuleDescriptor(string Id, Func<ProviderRequest, IWidgetProvider> Factory);

/// <summary>
/// provider-host 共享底座（方案 A）的初始参数：
/// 宿主经 --module &lt;id&gt; 指派具体业务模块；其余通道（--pipe / --host-pid）与 native 载体完全一致。
/// </summary>
internal sealed class HostBootstrap
{
    /// <summary>指派的模块 id（对应 manifest.provider.kind = "module" / 官方 provider 清单）。</summary>
    public string ModuleId { get; set; } = "";

    /// <summary>provider-host 运行时版本（三段式），供宿主按 minRuntimeVersion 做显式版本协商。</summary>
    public string RuntimeVersion { get; set; } = "";
}
