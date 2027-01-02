using DesktopPallet.Core.Widgets;

namespace DesktopPallet.Host.Framework;

/// <summary>
/// 宿主内部统一看到的组件视图，是 <see cref="IWidgetProvider"/> 契约的薄适配层
/// （见 <see cref="WidgetProviderAdapter"/>）：舞台可以一致地注册、取帧、分发命令与释放，
/// 不认识任何具体业务能力。
/// </summary>
internal interface IWidgetComponent : IDisposable
{
    WidgetDescriptor Descriptor { get; }
    WidgetFrame GetFrame();
    /// <summary>带宿主服务快照的取帧（只增不改默认转发 GetFrame；设置页 kind=settings 插件用 hostState 读取宿主状态）。</summary>
    WidgetFrame GetFrame(string hostState) => GetFrame();
    WidgetResult Invoke(WidgetCommand command);

    /// <summary>需要由宿主 UI 处理的效果（如 pickFolder：弹文件夹选择/更改路径对话框）。</summary>
    event Action<WidgetEffect>? EffectRequested;

    /// <summary>停止后台工作进程（关闭组件时回收资源），之后再次取帧/绘制会自动重启。</summary>
    void StopWorker();

    /// <summary>
    /// 宿主下发当前窗口网格尺寸（托盘被拖动 resize / 配置变更重建后调用）：
    /// 组件的自适应布局（如媒体控制封面 span 是否放大）必须按实时网格而非创建时配置判断。
    /// 默认空实现（不关心尺寸的组件忽略即可）。
    /// </summary>
    void SetGridSize(int columns, int rows) { }

    // ---- 配置界面展示用的元数据 ----
    /// <summary>隔离档位（规范 v2.0 外部组件均为 declarative-host；内置组件为 inproc）。</summary>
    string IsolationTier { get; }
    string Version { get; }
    /// <summary>该实例当前占用的脚本 runtime 内存（字节）；内置/非脚本组件为 0。</summary>
    long MemoryBytes { get; }

    /// <summary>组件所属包（zip 或开发目录）的只读资源存储（R1）；图片元素按 asset 引用从中取图。</summary>
    PackageAssetStore? Assets { get; }

    /// <summary>组件清单自身声明的图标别名映射（manifest.icons，R1b）；未命中回退内置图标包。</summary>
    IReadOnlyDictionary<string, string>? PackageIcons { get; }
}
