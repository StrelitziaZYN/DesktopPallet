namespace DesktopPallet.Core.Widgets;

/// <summary>
/// provider-host 共享运行时的契约常量（单一来源：宿主与 provider-host 共同引用 Core）。
/// 历史上该版本号在 csproj、ProviderHost/Program.cs、Host/WidgetRegistry.cs 三处手写，已收敛到这里。
/// </summary>
public static class ProviderHostContract
{
    /// <summary>
    /// provider-host 运行时版本（三段式），与 manifest.provider.minRuntimeVersion 比对。
    /// 1.1.0：新增内置页面模块（kind=page）与宿主服务上下文（ProviderContext.hostState）。
    /// </summary>
    public const string RuntimeVersion = "1.1.0";

    /// <summary>
    /// 声明式插件的通用承载模块 id：manifest 未声明 provider（或 kind=declarative）时，
    /// 宿主以 --module @declarative 拉起 provider-host，由通用 DeclarativeFrameEngine 按清单出帧。
    /// </summary>
    public const string DeclarativeModuleId = "@declarative";
}
