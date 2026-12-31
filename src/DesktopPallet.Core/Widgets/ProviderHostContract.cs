namespace DesktopPallet.Core.Widgets;

/// <summary>
/// provider-host 共享运行时的契约常量（单一来源：宿主与 provider-host 共同引用 Core）。
/// 历史上该版本号在 csproj、ProviderHost/Program.cs、Host/WidgetRegistry.cs 三处手写，已收敛到这里。
/// </summary>
public static class ProviderHostContract
{
    /// <summary>provider-host 运行时版本（三段式），与 manifest.provider.minRuntimeVersion 比对。</summary>
    public const string RuntimeVersion = "1.0.0";
}
