namespace DesktopPallet.Core.Widgets;

/// <summary>
/// Core 与外部 widget 之间的稳定二进制契约（C ABI）。
///
/// 设计约束（来自 NativeAOT 单文件发布）：
/// 1. AOT 进程无法用反射加载托管程序集，因此外部 widget 以【原生动态库】形式提供。
/// 2. 字符串一律 UTF-8，缓冲区由调用方（core）提供，避免跨模块堆内存所有权问题；
///    函数返回值为写入字节数（&gt;=0 成功）或负错误码。
/// 3. 结构化数据用 JSON 承载，字段可向后增补而不破坏 ABI（未知字段忽略）。
/// 4. 每个导出函数都有版本号前缀 dpw_（Desktop Pallet Widget）。
///
/// 该类型是 core 与 widget 的唯一契约真相源；widget 作者按此实现同名导出即可，
/// 无需引用 core 的程序集或源码目录。
/// </summary>
public static class WidgetAbi
{
    /// <summary>
    /// 当前 ABI 版本。core 接受 [MinSupportedVersion, Version] 区间内的 widget：
    /// v2 新增可选导出 dpw_canvas_draw（内容区自绘）；v1 组件（仅 display-list）继续按原路径运行。
    /// v3 新增帧字段 Target/Action/TitleCommandId/EmptyText 与 File/Shell/FileOps 能力位（脚本组件）。
    /// v4 新增 Media 能力位（系统媒体会话 GSMTC）、规范 v1 声明式 UI（manifest.ui/settings/zones）、
    ///    插件开放区槽位 top/bottomRight/left（8 区模型 2/5/8）与 Liquid Glass 自绘材质。
    /// </summary>
    public const int Version = 4;

    /// <summary>core 仍兼容的最低 ABI 版本。</summary>
    public const int MinSupportedVersion = 1;

    /// <summary>历史目录常量（保留兼容）；实际目录布局以 ConfigPaths.WidgetPackagesDirectory 为准。</summary>
    public const string WidgetsDirectory = "widgets";

    /// <summary>每个 widget 一个子目录，内含一个原生动态库与可选的 widget.json。</summary>
    public const string ManifestFileName = "widget.json";

    public const string LibraryFileName = "widget.dll";

    // ---- 导出符号名（widget 必须导出）----
    public const string ExportAbiVersion = "dpw_abi_version";
    public const string ExportDescribe = "dpw_describe";
    public const string ExportInit = "dpw_init";
    public const string ExportFrame = "dpw_frame";
    public const string ExportInvoke = "dpw_invoke";
    public const string ExportConfig = "dpw_config";
    public const string ExportShutdown = "dpw_shutdown";
    /// <summary>可选导出（ABI 2+）：内容区自绘画布。签名同 dpw_invoke：int(const char*, int, char*, int)。</summary>
    public const string ExportCanvasDraw = "dpw_canvas_draw";

    // ---- 返回值约定 ----
    /// <summary>操作成功，但未写入任何数据。</summary>
    public const int Ok = 0;

    // 负值为错误码：abs(code) 可用于诊断日志
    public const int ErrNotImplemented = -1;
    public const int ErrBufferTooSmall = -2;
    public const int ErrInvalidArgument = -3;
    public const int ErrInternal = -9;

    /// <summary>判断函数返回值是否表示成功（写入字节数或 0）。</summary>
    public static bool IsSuccess(int result) => result >= 0;
}

/// <summary>宿主在 dpw_init 时传给 widget 的能力上下文（JSON 序列化）。</summary>
public sealed class WidgetHostContext
{
    public int AbiVersion { get; set; } = WidgetAbi.Version;
    public string DataDirectory { get; set; } = "";
    public string Theme { get; set; } = "system";
    public double DpiScale { get; set; } = 1.0;
}
