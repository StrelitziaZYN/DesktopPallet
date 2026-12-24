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

    /// <summary>约定目录：widgets/ 位于 core 可执行文件同目录。</summary>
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

/// <summary>
/// widget 声明的能力位。core 依据该集合决定授予哪些宿主服务与交互通道，
/// 与 DesktopPallet 整体的 capability-gate 设计一致。
/// </summary>
[Flags]
public enum WidgetCapability : int
{
    None = 0,
    /// <summary>提供可渲染内容帧。</summary>
    Render = 1 << 0,
    /// <summary>可接收交互命令（点击/按键/菜单）。</summary>
    Interact = 1 << 1,
    /// <summary>需要定时刷新（core 按 interval 调用 dpw_frame）。</summary>
    Timer = 1 << 2,
    /// <summary>需要桌面网格度量（图标尺寸/间距/DPI/原点）。</summary>
    DesktopMetrics = 1 << 3,
    /// <summary>需要配置文件目录读写。</summary>
    LocalStorage = 1 << 4,
    /// <summary>需要主题信息（深色/浅色/系统）。</summary>
    Theme = 1 << 5,
    /// <summary>内容区自绘（ABI 2）：core 提供共享内存画布，widget 写入预乘 BGRA 位图与热点。</summary>
    Canvas = 1 << 6,
    /// <summary>网络访问（v3 默认不授予；门控实现保留但不放行）。</summary>
    Network = 1 << 7,
    /// <summary>只读系统指标（v3 首批授予：CPU/内存/运行时间/逻辑核心，由 Core 侧读取）。</summary>
    System = 1 << 8,
    /// <summary>
    /// 系统级性能快照：dp.perf.snapshot() 按需取数（CPU/内存/磁盘/网络），
    /// 由 Core 侧执行采集、节流，脚本无系统句柄。敏感能力，需用户同意。
    /// </summary>
    Performance = 1 << 9,
    /// <summary>
    /// 只读文件作用域（ABI 3）：Core 枚举实例 folderPath 一层并注入 dp.fsData；
    /// 脚本经 dp.fs.list() 读取快照，不能指定路径、不读文件内容。敏感能力，须 manifest 显式声明。
    /// </summary>
    File = 1 << 10,
    /// <summary>
    /// Shell 动作（ABI 3）：dp.shell.open(ref) / openFolder() / pickFolder() 只在用户手势（onCommand）中执行；
    /// Core 校验 ref 必须精确命中当前作用域一级条目。敏感能力，须 manifest 显式声明。
    /// </summary>
    Shell = 1 << 11,
    /// <summary>
    /// 文件拖放语义（ABI 3，无脚本 API）：仅由 Core 在用户拖放手势中执行真实移动文件（拖出到桌面/其它托盘、
    /// 资源管理器拖入）；沿用 FileMover 重名 (2) 规则。敏感能力，须 manifest 显式声明。
    /// </summary>
    FileOps = 1 << 12,
    /// <summary>
    /// 系统媒体会话（ABI 4，P1）：dp.media.list() 只读枚举所有向系统注册媒体会话的应用
    /// （第三方音乐软件、浏览器网页媒体等）；dp.media.control(action, appId) 仅在用户手势中执行
    /// 播放/暂停/上一首/下一首，由 Core 校验后经 GSMTC 下达。敏感能力，须 manifest 显式声明。
    /// </summary>
    Media = 1 << 13,
}

/// <summary>
/// 组件运行隔离档位的字符串约定（manifest.isolation）。
///
/// 现行模型：所有外部组件一律运行在 AppContainer 子进程中（独立进程 + Job Object + AppContainer SID）。
/// 历史取值 sandbox / strict 仅作兼容别名保留，语义与 appcontainer 相同；
/// inproc 仅供宿主内置受信组件使用，脚本包声明 inproc 会被拒绝。
/// </summary>
public static class WidgetIsolation
{
    /// <summary>与宿主同进程加载（仅宿主内置受信组件；第三方包禁止声明）。</summary>
    public const string InProc = "inproc";
    /// <summary>独立子进程 + Job Object + AppContainer（唯一档位）。</summary>
    public const string AppContainer = "appcontainer";
    /// <summary>兼容别名：历史 sandbox（低完整性）档，现等价于 AppContainer。</summary>
    public const string Sandbox = "sandbox";
    /// <summary>兼容别名：历史 strict 档，现等价于 AppContainer。</summary>
    public const string Strict = "strict";

    /// <summary>归一化：除 inproc 外一律为 AppContainer。</summary>
    public static string Normalize(string? value)
    {
        string v = (value ?? "").Trim().ToLowerInvariant();
        return v == InProc ? InProc : AppContainer;
    }

    /// <summary>是否为宿主认识的取值（空串视为未声明，按 AppContainer 处理）。</summary>
    public static bool IsKnown(string? value)
    {
        string v = (value ?? "").Trim().ToLowerInvariant();
        return v.Length == 0 || v == InProc || v == AppContainer || v == Sandbox || v == Strict;
    }
}

/// <summary>宿主在 dpw_init 时传给 widget 的能力上下文（JSON 序列化）。</summary>
public sealed class WidgetHostContext
{
    public int AbiVersion { get; set; } = WidgetAbi.Version;
    public string DataDirectory { get; set; } = "";
    public string Theme { get; set; } = "system";
    public double DpiScale { get; set; } = 1.0;
    public WidgetCapability GrantedCapabilities { get; set; } = WidgetCapability.Render;
}
