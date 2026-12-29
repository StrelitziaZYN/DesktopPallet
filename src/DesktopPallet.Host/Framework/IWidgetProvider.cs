using DesktopPallet.Core.Widgets;

namespace DesktopPallet.Host.Framework;

/// <summary>
/// provider 契约（widget-evo / EV-17，冻结只增不改）：
/// 宿主只保留舞台与接口，业务能力实现全部下放插件包。
/// 契约本身不出现任何具体业务能力名，官方插件与第三方同构。
/// </summary>
public interface IWidgetProvider
{
    /// <summary>实现形态："declarative" | "native" | "script"。</summary>
    string Kind { get; }

    /// <summary>画面：只返回条目/元素数据，不绘制、不接触窗口句柄。</summary>
    WidgetFrame GetFrame(ProviderContext ctx);

    /// <summary>交互：执行插件自己声明的命令。</summary>
    WidgetResult Invoke(string command);

    /// <summary>定时：周期由插件声明，宿主只提供节拍。</summary>
    void OnTick();

    /// <summary>数据：实例存储键值（JSON 字符串）。</summary>
    string GetConfig();
}

/// <summary>
/// 可选扩展契约：支持带参数的交互命令（如内联编辑回传完整文本）。
/// 不修改冻结的 <see cref="IWidgetProvider"/>；未实现者仍走无参 Invoke(string)。
/// </summary>
public interface IWidgetCommandProvider
{
    WidgetResult Invoke(WidgetCommand command);
}

/// <summary>宿主下发给 provider 的只读舞台上下文（仅几何/主题/实例元数据，无业务能力）。</summary>
public sealed class ProviderContext
{
    public string InstanceId { get; init; } = "";
    public int Columns { get; init; } = 3;
    public int Rows { get; init; } = 2;
    public double DpiScale { get; init; } = 1.0;
    public string Theme { get; init; } = "";
    public string ConfigJson { get; init; } = "";
}
