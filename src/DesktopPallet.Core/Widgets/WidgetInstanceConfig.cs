namespace DesktopPallet.Core.Widgets;

/// <summary>声明式组件实例配置（由 WidgetConfig 投影，供宿主与 provider 共享）。</summary>
public sealed class WidgetInstanceConfig
{
    public string InstanceId { get; set; } = "";
    public string FolderPath { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public int Columns { get; set; } = 3;
    public int Rows { get; set; } = 2;
}
