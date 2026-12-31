namespace DesktopPallet.Core.Widgets;

/// <summary>
/// 一条结构化校验问题（--lint --json、加载期与 SpecCheck 共用）。
/// Path 使用可读的字段路径（点 + 下标，如 ui.primitives[0].type）；空串表示整体性错误。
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
/// 校验错误码目录（唯一真相源）。分段：DP1xx manifest 顶层｜DP2xx ui/原语｜DP3xx settings｜
/// DP4xx dialogs｜DP5xx zones｜DP6xx provider｜DP7xx 文件读取与解析。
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
        new("DP110", "entry 非空", "本版本已移除脚本入口，entry 必须为空串或省略"),
        new("DP111", "ui 缺失", "声明式组件必须提供 ui 与 ui.primitives"),
        new("DP112", "showDialogSpec 未指向已声明对话框", "令 showDialogSpec 等于某个 dialogs[].id"),

        new("DP201", "ui.icon 未知", "使用规范图标别名或 glyph:XXXX 形式"),
        new("DP202", "ui.titleCommand 非法", "shell.open: 仅支持 https?://、ms-settings:、explorer.exe 或已存在的绝对路径"),
        new("DP203", "ui.primitives 为空", "至少声明一个内容原语"),
        new("DP204", "原语为空", "删除 null 原语或补全声明"),
        new("DP205", "原语 type 未知", "使用规范原语类型"),
        new("DP206", "原语 icon 未知", "使用规范图标别名或 glyph:XXXX 形式"),
        new("DP207", "原语 command 非法", "shell.open: 目标形式不合法"),
        new("DP208", "overlay 元素为空", "删除 null 元素或补全声明"),
        new("DP209", "overlay.icon 未知", "使用规范图标别名或 glyph:XXXX 形式"),
        new("DP210", "overlay.cellAnchor 未知", "使用规范九宫格锚点"),
        new("DP211", "overlay.units 非法", "units 仅支持 cell 或 px"),
        new("DP212", "overlay.commandId 非法", "shell.open: 目标形式不合法"),
        new("DP213", "条目 commandId 非法", "shell.open: 目标形式不合法"),
        new("DP214", "spanCols 越界", "spanCols 取值 [1, 12]"),
        new("DP215", "spanRows 越界", "spanRows 取值 [1, 16]"),
        new("DP216", "cellAnchor 未知", "使用规范九宫格锚点（topCenter 等）"),
        new("DP217", "items.source 未知", "使用规范数据源（fs/sourced/perf/media/static）"),
        new("DP218", "static 数据源缺少 items", "items.source=static 时必须提供 items 数组"),
        new("DP219", "action 非法", "v1 仅支持 action=open"),
        new("DP220", "orderField/enabledField 用于不支持的数据源", "仅 items.source=sourced（或旧值 perf）支持"),
        new("DP221", "hiddenField 用于不支持的数据源", "hiddenField 仅 items.source=fs 支持"),
        new("DP222", "hiddenField 引用不存在的设置键", "在 settings.fields 中声明对应 key"),
        new("DP223", "hiddenField 引用的设置项类型错误", "hiddenField 必须引用 type=toggle 的设置项"),
        new("DP224", "button 缺少 command", "button 原语必须声明 command"),
        new("DP225", "value/progress 缺少 field", "value/progress 必须声明 field"),
        new("DP226", "text 原语缺少 text", "text 原语必须提供非空 text"),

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
        new("DP418", "对话框元素 icon 未知", "使用规范图标别名或 glyph:XXXX 形式"),

        new("DP501", "zones 声明了未知开放区", "允许 top/bottomRight/left/right（对应 2/5/8/9 区）"),
        new("DP502", "zones.<key> 为空", "补全槽位声明或删除该键"),
        new("DP503", "buttons 仅支持 top 区", "把按钮组移到 zones.top 或改用单按钮槽位"),
        new("DP504", "按钮组超过 5 个", "最多声明 5 个按钮"),
        new("DP505", "按钮项为空", "删除 null 按钮或补全声明"),
        new("DP506", "按钮 icon 非法", "使用规范图标别名"),
        new("DP507", "按钮 commandId 缺失", "为按钮声明 commandId"),
        new("DP508", "按钮 commandId 非法", "shell.open: 目标形式不合法"),
        new("DP509", "zone.icon 非法", "使用规范图标别名"),
        new("DP510", "zone.commandId 缺失", "为槽位声明 commandId"),
        new("DP511", "zone.commandId 非法", "shell.open: 目标形式不合法"),

        new("DP601", "provider.kind 未知", "允许 declarative / native / module / script"),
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
        new("CLI005", "无头渲染失败", "查看 issues[].message 或 --verbose 的 provider 日志，确认 manifest 与载体可用"),
        new("CLI006", "快照回归失败", "查看差异明细（结构 JSON Pointer 或像素差异图 __snapshots__/<case>.diff.png）；确认是有意变更后运行 dp test --update 更新基线"),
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
    public static readonly string[] PrimitiveTypes =
        { "items", "media", "media-control", "button", "value", "progress", "text" };

    /// <summary>sourced / sourcedItems 为中性别名；perf 旧值保留兼容（只增不改）。</summary>
    public static readonly string[] ItemSources = { "fs", "sourced", "perf", "media", "static" };

    public static readonly string[] SettingTypes =
        { "toggle", "select", "multiSelect", "number", "text", "folder", "sourcedItems", "perfItems" };

    public static readonly string[] ZoneKeys = { "top", "bottomRight", "left", "right" };

    public static readonly string[] DialogElementTypes =
        { "text", "list", "button", "input", "toggle", "progress", "image" };

    public static readonly string[] DialogBinds =
        { "media.sessions", "selectedApp", "folderPath", "showHidden", "perf.items" };

    public static readonly string[] ProviderKinds = { "declarative", "native", "module", "script" };

    /// <summary>optionsSource 合法形式（点分标识符）。</summary>
    public const string OptionSourcePattern = "^[A-Za-z][A-Za-z0-9]*(\\.[A-Za-z0-9]+)*$";
}
