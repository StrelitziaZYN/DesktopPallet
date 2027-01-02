namespace DesktopPallet.Core.Widgets;

/// <summary>
/// 一条结构化校验问题（--lint --json、加载期与 SpecCheck 共用）。
/// Path 使用可读的字段路径（点 + 下标，如 ui.items[0].elements[1].units）；空串表示整体性错误。
/// </summary>
public sealed class LintIssue
{
    public string Code { get; set; } = "";
    public string Severity { get; set; } = "error";
    public string Path { get; set; } = "";
    public string Message { get; set; } = "";
    public string Hint { get; set; } = "";

    public override string ToString() => Path.Length > 0 ? $"{Path}: {Message}" : Message;
}

/// <summary>错误码目录条目：docs/errors.md 由本目录生成（勿手改该文档）。</summary>
public sealed record LintIssueInfo(string Code, string Title, string Hint);

/// <summary>
/// 校验错误码目录（唯一真相源）。分段：DP1xx manifest 顶层｜DP2xx ui 静态帧（items/elements/slots/topButtons）｜
/// DP3xx settings｜DP4xx dialogs｜DP5xx 资源与图片元素｜DP6xx provider｜DP7xx 文件读取与解析。
/// 新增规则必须同时在此登记，SpecCheck 会校验 linter 中出现的每个 DP 码都在目录内。
/// </summary>
public static class LintIssueCatalog
{
    public static readonly IReadOnlyList<LintIssueInfo> All = new LintIssueInfo[]
    {
        new("DP100", "manifest 为空", "检查 manifest.json 是否为合法 JSON 对象"),
        new("DP101", "id 缺失", "填写唯一 id，如 dp.my-widget"),
        new("DP102", "id 格式非法", "仅允许字母/数字/点/下划线/连字符，且以字母或数字开头"),
        new("DP103", "name 缺失", "填写显示名 name"),
        new("DP104", "version 缺失", "填写 version，如 1.0.0"),
        new("DP105", "version 格式非法", "使用 x.y.z 或 x.y 形式，可带 -pre/+build"),
        new("DP106", "minCoreAbi 越界", "取值须在 [1, 当前 ABI 版本] 内"),
        new("DP107", "columns 越界", "columns 取值 [1, 12]"),
        new("DP108", "rows 越界", "rows 取值 [1, 16]"),
        new("DP109", "intervalMs 为负", "intervalMs 须 >= 0，或省略"),
        new("DP111", "ui 缺失", "manifest 必须提供 ui（与 WidgetFrame 同型的静态基础帧）"),
        new("DP112", "showDialogSpec 未指向已声明对话框", "令 showDialogSpec 等于某个 dialogs[].id"),
        new("DP113", "规范 v3.0 已移除的旧字段", "删除 ui.primitives / ui.titleCommand / ui.emptyTextHidden / zones / capabilities / entry / isolation；ui 改为静态基础帧（items/slots/topButtons）"),
        new("DP114", "tab 非法", "tab 声明须为 [a-z0-9._-] 形式的标识符，或省略"),

        new("DP201", "ui.icon 未知", "使用图标别名（内置图标包或清单 icons 声明）"),
        new("DP202", "ui.titleCommandId 非法", "shell.open: 仅支持 https?://、ms-settings:、explorer.exe 或已存在的绝对路径"),
        new("DP203", "ui.items[i] 为空", "删除 null 条目或补全声明"),
        new("DP204", "ui.items[i].icon 未知", "使用图标别名（内置图标包或清单 icons 声明）"),
        new("DP205", "ui.items[i].commandId 非法", "shell.open: 目标形式不合法"),
        new("DP206", "ui.items[i].spanCols 越界", "spanCols 取值 [1, 12]"),
        new("DP207", "ui.items[i].spanRows 越界", "spanRows 取值 [1, 16]"),
        new("DP208", "ui.items[i].cellAnchor 未知", "使用规范九宫格锚点（topCenter 等）"),
        new("DP209", "ui.items[i].elements[j] 为空", "删除 null 元素或补全声明"),
        new("DP210", "元素 icon 未知", "使用图标别名（内置图标包或清单 icons 声明）"),
        new("DP211", "元素 cellAnchor 未知", "使用规范九宫格锚点"),
        new("DP212", "元素 units 非法", "units 仅支持 cell 或 px"),
        new("DP213", "元素 commandId 非法", "shell.open: 目标形式不合法"),
        new("DP214", "ui.slots[i] 为空", "删除 null 槽位或补全声明"),
        new("DP215", "ui.slots[i].slot 未知", "允许 topLeft/top/bottomRight/left/right"),
        new("DP216", "ui.slots[i].icon 非法", "使用图标别名（内置图标包或清单 icons 声明）"),
        new("DP217", "ui.slots[i].commandId 缺失", "为槽位声明 commandId"),
        new("DP218", "ui.slots[i].commandId 非法", "shell.open: 目标形式不合法"),
        new("DP219", "ui.topButtons 超过 5 个", "顶中按钮组最多声明 5 个按钮"),
        new("DP220", "ui.topButtons[i] 为空", "删除 null 按钮或补全声明"),
        new("DP221", "ui.topButtons[i].icon 非法", "使用图标别名（内置图标包或清单 icons 声明）"),
        new("DP222", "ui.topButtons[i].commandId 缺失", "为按钮声明 commandId"),
        new("DP223", "ui.topButtons[i].commandId 非法", "shell.open: 目标形式不合法"),

        new("DP301", "settings.fields[].key 缺失", "每个设置项必须声明唯一 key"),
        new("DP302", "settings.fields[].key 重复", "同一 manifest 内设置键不得重复"),
        new("DP303", "settings.fields[].type 未知", "使用规范设置类型"),
        new("DP304", "settings.fields[].label 缺失", "为设置项填写显示标签 label"),
        new("DP305", "sourcedItems 缺少 orderField", "type=sourcedItems 必须声明 orderField"),
        new("DP306", "sourcedItems 缺少 enabledField", "type=sourcedItems 必须声明 enabledField"),
        new("DP307", "select 缺少 options", "type=select 必须提供 options"),
        new("DP308", "multiSelect 缺少选项来源", "type=multiSelect 需要 options 或 optionsSource"),
        new("DP309", "optionsSource 格式非法", "应为点分标识符，如 media.apps"),

        new("DP401", "对话框为空", "删除 null 对话框或补全声明"),
        new("DP402", "对话框 id 缺失", "每个对话框必须声明 id"),
        new("DP403", "对话框 id 格式非法", "仅允许字母/数字/点/下划线/连字符"),
        new("DP404", "对话框 id 重复", "同一 manifest 内对话框 id 不得重复"),
        new("DP405", "对话框 columns 越界", "columns 取值 [1, 12]"),
        new("DP406", "对话框 rows 越界", "rows 取值 [1, 16]"),
        new("DP407", "对话框 elements 为空", "至少声明一个元素"),
        new("DP408", "对话框元素为空", "删除 null 元素或补全声明"),
        new("DP409", "对话框元素 type 未知", "使用规范控件类型"),
        new("DP410", "对话框元素 col/row 为负", "col/row 须 >= 0"),
        new("DP411", "对话框元素 spanCols 越界", "spanCols 取值 [1, 12]"),
        new("DP412", "对话框元素 spanRows 越界", "spanRows 取值 [1, 16]"),
        new("DP413", "对话框元素越出功能格", "满足 col+spanCols<=columns 且 row+spanRows<=rows"),
        new("DP414", "对话框元素 bind 未知", "使用规范绑定源"),
        new("DP415", "list 控件缺少 bind", "list 控件必须声明数据源绑定"),
        new("DP416", "button 控件缺少 action", "button 控件必须声明 action 命令"),
        new("DP417", "toggle/input 控件缺少 key 或 bind", "声明 key 或 bind 其一"),
        new("DP418", "对话框元素 icon 未知", "使用图标别名（内置图标包或清单 icons 声明）"),

        new("DP501", "资源路径非法", "引用 assets/ 下的相对路径（正斜杠、无 ..、无盘符），扩展名在图片白名单内"),
        new("DP502", "资源文件不存在", "在包内 assets/ 下补齐该文件，或修正引用路径"),
        new("DP503", "资源类型不支持", "R1 仅支持 .png/.jpg/.jpeg/.bmp/.webp 图片资源"),
        new("DP504", "元素 type 未知", "元素 type 仅支持空 / auto / image / rect / ellipse / line / polyline / arc / sprite"),
        new("DP505", "image 元素缺少 asset", "type=image 时必须声明 asset（assets/ 下的图片路径），非 image 元素不得声明 asset"),
        new("DP506", "图片 fit 取值非法", "fit 仅支持空 / contain / cover / stretch"),
        new("DP507", "图片 tint 令牌未知", "tint 仅支持空 / text / muted / accent / error"),
        new("DP508", "元素 opacity 越界", "opacity 取值 [0, 1]（默认 1）"),
        new("DP509", "包内资源超过配额", "资源数量 ≤128、单文件 ≤8MB、总计 ≤32MB，精简资源"),
        new("DP510", "icons 键非法", "icons 的别名键须满足 ^[A-Za-z0-9][A-Za-z0-9._-]*$"),
        new("DP511", "变换字段非法", "pivot 在 [0,1]，scale>0，opacity 在 [0,1]，数值有限"),
        new("DP512", "过渡字段非法", "ms 为 [0,60000] 整数，easing 为 linear/easeIn/easeOut/easeInOut，wrap 为 [0,360]"),
        new("DP513", "元素 key 非法", "key 须为 1..64 字符的标识符（字母/数字/点/下划线/连字符），且同一帧内唯一"),
        new("DP514", "命中规则非法", "hit 仅支持空 / rect / none"),
        new("DP515", "图元字段非法", "颜色为令牌或 #RRGGBB/#AARRGGBB；points 每点 0..1；strokeWidth/radius 有限且非负；角度有限；lineCap 为 round/flat/square"),
        new("DP516", "序列帧字段非法", "sprite 需声明 asset（assets/ 图片）、frameCount>=1、fps 在 [0.1,60]、frameW/H>=0"),

        new("DP601", "provider.kind 未知", "允许 declarative / native / module"),
        new("DP602", "provider.file 缺失", "kind 非 declarative 时必须声明包内实现文件路径"),
        new("DP603", "provider.file 路径非法", "必须是包内相对路径，不得包含 .. 或绝对路径"),
        new("DP604", "provider.minRuntimeVersion 格式非法", "须为形如 1.0.0 的三段式版本号"),

        new("DP701", "目录缺少 manifest.json", "在组件目录下提供 manifest.json"),
        new("DP702", "路径不存在", "检查传入的 manifest / 目录 / zip 路径"),
        new("DP703", "读取失败", "检查文件权限与编码"),
        new("DP704", "manifest.json 解析失败", "修正 JSON 语法"),
        new("DP705", "manifest.json 无法解析", "确认顶层为 JSON 对象"),

        new("CLI001", "未知命令", "运行 dp --help 查看可用命令"),
        new("CLI002", "命令行用法错误", "检查参数拼写与必填参数（dp --help）"),
        new("CLI004", "命令行环境错误", "检查路径、权限与运行环境"),
    };

    private static readonly Dictionary<string, LintIssueInfo> ByCode =
        All.ToDictionary(i => i.Code, StringComparer.Ordinal);

    public static bool TryGet(string code, out LintIssueInfo info) => ByCode.TryGetValue(code, out info!);

    public static string HintOf(string code) => ByCode.TryGetValue(code, out var info) ? info.Hint : "";
}

/// <summary>
/// 规范词汇表唯一真相源：WidgetSpecLinter 校验与 tools/SpecCheck 对比 schema 共用。
/// 修改任一数组必须同步 docs/schema/widget-manifest.schema.json。
/// </summary>
public static class WidgetSpecVocabulary
{
    public static readonly string[] SettingTypes =
        { "toggle", "select", "multiSelect", "number", "text", "folder", "sourcedItems", "perfItems" };

    public static readonly string[] DialogElementTypes =
        { "text", "list", "button", "input", "toggle", "progress", "image" };

    public static readonly string[] DialogBinds =
        { "media.sessions", "selectedApp", "folderPath", "showHidden", "perf.items" };

    public static readonly string[] ProviderKinds = { "declarative", "native", "module" };

    /// <summary>元素视觉类型（R1）：空 / auto = 原有语义元素；image = 图片元素。</summary>
    public static readonly string[] ElementTypes = { "", "auto", "image", "rect", "ellipse", "line", "polyline", "arc", "sprite" };

    /// <summary>过渡缓动取值（R2）。</summary>
    public static readonly string[] TransitionEasings = { "linear", "easeIn", "easeOut", "easeInOut" };

    /// <summary>矢量图元线帽（R3）。</summary>
    public static readonly string[] LineCaps = { "round", "flat", "square" };

    /// <summary>图片元素的适配方式（R1）。</summary>
    public static readonly string[] ImageFits = { "", "contain", "cover", "stretch" };

    /// <summary>图片元素的着色令牌（R1，对应宿主主题语义色）。</summary>
    public static readonly string[] ImageTintTokens = { "", "text", "muted", "accent", "error" };

    /// <summary>optionsSource 合法形式（点分标识符）。</summary>
    public const string OptionSourcePattern = "^[A-Za-z][A-Za-z0-9]*(\\.[A-Za-z0-9]+)*$";
}
