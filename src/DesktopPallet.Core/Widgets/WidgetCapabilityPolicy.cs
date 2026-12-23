namespace DesktopPallet.Core.Widgets;

/// <summary>
/// 能力位授予策略（宿主与插件规范之间的唯一交点）：
/// 授予 = manifest 声明 ∩ 宿主上下文已授予；脚本组件与声明式组件共用，避免两份白名单分叉。
/// </summary>
public static class WidgetCapabilityPolicy
{
    /// <summary>宿主当前允许授予的全部能力位（Network / Canvas 仍不在此列）。</summary>
    public const WidgetCapability Allowed =
        WidgetCapability.Render | WidgetCapability.Interact | WidgetCapability.Timer
        | WidgetCapability.DesktopMetrics | WidgetCapability.Theme | WidgetCapability.LocalStorage
        | WidgetCapability.System | WidgetCapability.Performance
        | WidgetCapability.File | WidgetCapability.Shell | WidgetCapability.FileOps
        | WidgetCapability.Media;

    /// <summary>授予插件的能力位集合。</summary>
    public static WidgetCapability Grant(WidgetCapability declared, WidgetCapability hostGranted)
        => declared & hostGranted & Allowed;

    /// <summary>脚本桥接的 `caps` 布尔段（`{"storage":…,"file":…}`，不含首尾花括号）。</summary>
    public static string DescribeCaps(WidgetCapability caps)
    {
        var sb = new System.Text.StringBuilder(96);
        sb.Append("\"storage\":").Append((caps & WidgetCapability.LocalStorage) != 0 ? "true" : "false");
        sb.Append(",\"file\":").Append((caps & WidgetCapability.File) != 0 ? "true" : "false");
        sb.Append(",\"shell\":").Append((caps & WidgetCapability.Shell) != 0 ? "true" : "false");
        sb.Append(",\"fileOps\":").Append((caps & WidgetCapability.FileOps) != 0 ? "true" : "false");
        sb.Append(",\"perf\":").Append((caps & WidgetCapability.Performance) != 0 ? "true" : "false");
        sb.Append(",\"media\":").Append((caps & WidgetCapability.Media) != 0 ? "true" : "false");
        return sb.ToString();
    }
}
