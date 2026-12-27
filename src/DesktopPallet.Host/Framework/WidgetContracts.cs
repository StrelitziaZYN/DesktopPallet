namespace DesktopPallet.Host.Framework;

/// <summary>声明式组件通过宿主动作队列提出的效果请求（pickFolder / shell.open）。</summary>
internal sealed class WidgetEffect
{
    public string InstanceId { get; set; } = "";
    public string Type { get; set; } = "";
    public string Ref { get; set; } = "";
}
