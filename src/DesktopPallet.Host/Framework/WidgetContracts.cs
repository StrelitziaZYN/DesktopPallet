namespace DesktopPallet.Host.Framework;

/// <summary>声明式组件通过宿主动作队列提出的效果请求（pickFolder / selectMediaSource）。</summary>
internal sealed class WidgetEffect
{
    public string InstanceId { get; set; } = "";
    public string Type { get; set; } = "";
    public string Ref { get; set; } = "";
}

/// <summary>声明式组件实例配置（由 WidgetConfig 投影，供声明式引擎读取作用域/布局）。</summary>
internal sealed class WidgetInstanceConfig
{
    public string InstanceId { get; set; } = "";
    public string FolderPath { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public int Columns { get; set; } = 3;
    public int Rows { get; set; } = 2;
}
