using System.Text;

namespace DesktopPallet.Core.Widgets;

/// <summary>
/// 能力位名称辅助：capabilities 仅作为组件管理里的“能力预览”字段展示，
/// 不再参与任何运行时门控或授予策略。
/// </summary>
public static class WidgetCapabilityPolicy
{
    /// <summary>把能力位映射为可读名称列表（用于组件管理的能力预览）。</summary>
    public static string Describe(WidgetCapability caps)
    {
        if (caps == WidgetCapability.None) return "无";
        var names = new List<string>(8);
        void Add(WidgetCapability bit, string label)
        {
            if ((caps & bit) != 0) names.Add(label);
        }
        Add(WidgetCapability.Render, "渲染");
        Add(WidgetCapability.Interact, "交互");
        Add(WidgetCapability.Timer, "定时");
        Add(WidgetCapability.DesktopMetrics, "桌面度量");
        Add(WidgetCapability.Theme, "主题");
        Add(WidgetCapability.LocalStorage, "本地存储");
        Add(WidgetCapability.File, "文件");
        Add(WidgetCapability.Shell, "Shell 动作");
        Add(WidgetCapability.FileOps, "文件操作");
        Add(WidgetCapability.Media, "媒体会话");
        Add(WidgetCapability.Performance, "性能指标");
        Add(WidgetCapability.System, "系统");
        Add(WidgetCapability.Network, "网络");
        Add(WidgetCapability.Canvas, "自绘画布");
        return string.Join(" · ", names);
    }

    /// <summary>旧脚本桥的 caps 布尔段（仅兼容保留，不再用于门控）。</summary>
    public static string DescribeCaps(WidgetCapability caps)
    {
        var sb = new StringBuilder(96);
        sb.Append("\"storage\":").Append((caps & WidgetCapability.LocalStorage) != 0 ? "true" : "false");
        sb.Append(",\"file\":").Append((caps & WidgetCapability.File) != 0 ? "true" : "false");
        sb.Append(",\"shell\":").Append((caps & WidgetCapability.Shell) != 0 ? "true" : "false");
        sb.Append(",\"fileOps\":").Append((caps & WidgetCapability.FileOps) != 0 ? "true" : "false");
        sb.Append(",\"perf\":").Append((caps & WidgetCapability.Performance) != 0 ? "true" : "false");
        sb.Append(",\"media\":").Append((caps & WidgetCapability.Media) != 0 ? "true" : "false");
        return sb.ToString();
    }
}
