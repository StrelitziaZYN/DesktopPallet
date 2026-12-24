using DesktopPallet.Core.Widgets;

namespace DesktopPallet.Host.Framework;

/// <summary>一次内容区自绘的结果：回复元数据 +（画面变化时）预乘 BGRA 像素缓冲。</summary>
internal sealed class CanvasRenderResult
{
    public WidgetCanvasReply Reply { get; init; } = new();
    /// <summary>BGRA 预乘像素（width*height*4）；unchanged 或失败时为 null。</summary>
    public byte[]? Pixels { get; init; }
}

/// <summary>
/// 宿主内部统一看到的组件视图。内置组件（文件夹托盘）与外部原生 widget
/// 都实现该接口，使宿主可以一致地注册、取帧、分发命令与释放。
/// </summary>
internal interface IWidgetComponent : IDisposable
{
    WidgetDescriptor Descriptor { get; }
    WidgetFrame GetFrame();
    WidgetResult Invoke(WidgetCommand command);
    bool UpdateConfig(string configJson);

    /// <summary>需要由宿主 UI 处理的效果（如 pickFolder：弹文件夹选择/更改路径对话框）。</summary>
    event Action<WidgetEffect>? EffectRequested;

    /// <summary>是否支持内容区自绘（声明 Canvas 能力位且导出 dpw_canvas_draw）。</summary>
    bool SupportsCanvas { get; }

    /// <summary>
    /// 请求绘制一帧内容区。core 负责创建共享内存画布（按隔离档位设置安全描述符），
    /// 通过 request.MapName 下发给组件；返回像素（unchanged 时为 null 表示复用上一帧）。
    /// </summary>
    CanvasRenderResult? RenderCanvas(int width, int height, double dpiScale, string theme, long sequence);

    /// <summary>停止后台工作进程（关闭组件时回收资源），之后再次取帧/绘制会自动重启。</summary>
    void StopWorker();

    // ---- 配置界面展示用的元数据 ----
    /// <summary>隔离档位（规范 v2.0 外部组件均为 declarative-host；内置组件为 inproc）。</summary>
    string IsolationTier { get; }
    string Version { get; }
    /// <summary>该实例当前占用的脚本 runtime 内存（字节）；内置/非脚本组件为 0。</summary>
    long MemoryBytes { get; }
}
