using System.Text.Json.Serialization;

namespace DesktopPallet.Core.Widgets;

/// <summary>
/// widget 自描述信息（dpw_describe 返回）。core 据此注册、去重、决定几何默认值。
/// </summary>
public sealed class WidgetDescriptor
{
    /// <summary>稳定唯一 id，建议反向域名式，如 "sample.clock"。</summary>
    public string Id { get; set; } = "";

    /// <summary>展示名称。</summary>
    public string DisplayName { get; set; } = "";

    /// <summary>组件类型标签：system-resource / local-service / folder 等。</summary>
    public string Kind { get; set; } = "generic";

    /// <summary>实现者声明的 ABI 版本。</summary>
    public int AbiVersion { get; set; } = WidgetAbi.Version;

    /// <summary>建议初始列数。</summary>
    public int Columns { get; set; } = 3;

    /// <summary>建议初始行数。</summary>
    public int Rows { get; set; } = 2;

    /// <summary>建议刷新间隔毫秒；0 表示不自动刷新。</summary>
    public int IntervalMs { get; set; } = 0;

    public WidgetDescriptor Normalize()
    {
        if (string.IsNullOrWhiteSpace(Id)) Id = "widget." + Guid.NewGuid().ToString("N")[..8];
        if (string.IsNullOrWhiteSpace(DisplayName)) DisplayName = Id;
        Columns = Math.Clamp(Columns, 1, 12);
        Rows = Math.Clamp(Rows, 1, 16);
        IntervalMs = Math.Max(0, IntervalMs);
        return this;
    }
}

/// <summary>
/// 画面唯一模型（规范 v3.0）：既是插件在运行期返回的帧（dpw_frame），也是 manifest.ui 的静态基础帧。
/// 宿主把 Items 绘制成对齐桌面网格的内容区；插件只提供数据，不依赖任何渲染实现或窗口句柄。
/// </summary>
public sealed class WidgetFrame
{
    /// <summary>标题栏文本；为空则使用 descriptor.DisplayName。</summary>
    public string Title { get; set; } = "";

    /// <summary>
    /// 标题栏图标别名（由 widget 声明，Core 解析为字形）。为空时 folder 托盘显示文件夹、外部组件显示默认图形。
    /// 例如 "perf" / "monitor" → 性能监视器折线图。
    /// </summary>
    public string Icon { get; set; } = "";

    /// <summary>状态摘要（可选），显示在标题下。</summary>
    public string Status { get; set; } = "";

    /// <summary>内容项列表，按 display-list 顺序绘制。</summary>
    public List<WidgetFrameItem> Items { get; set; } = new();

    /// <summary>
    /// 外框槽位声明（可选）：widget 按 Core 的布局规范（dp.layout）指定某个槽位显示的图标与命令。
    /// Core 只接受规范内槽位（当前仅 "topLeft"），未知槽位忽略；folder 托盘不传。
    /// </summary>
    public List<WidgetFrameSlot> Slots { get; set; } = new();

    /// <summary>
    /// 上外延区「按钮组」声明（可选）：按列表顺序水平居中固定在上外延带顶部中央。
    /// 每项含图标别名、点击回传命令与悬停提示；由宿主统一绘制、命中与提示。
    /// </summary>
    public List<WidgetFrameSlot> TopButtons { get; set; } = new();

    /// <summary>非空时点击标题栏向 widget 回传该命令（例如文件夹托盘用 "openFolder"）。</summary>
    public string TitleCommandId { get; set; } = "";

    /// <summary>区 7 左下角设置入口是否显示（v2.5，可选）；默认 true，插件无设置项时可声明 false 隐藏。</summary>
    public bool ShowSettingsButton { get; set; } = true;

    /// <summary>
    /// 区 7 左下角入口的通用图标与命令覆盖（只增不改，框架中立）：非空时宿主以该图标绘制，
    /// 点击回传 SettingsButtonCommandId 而非固定 "settings"（如设置页把左下入口变为保存）。
    /// </summary>
    public string SettingsButtonIcon { get; set; } = "";
    public string SettingsButtonCommandId { get; set; } = "";

    /// <summary>
    /// 区 7 左下角入口是否参与命中与命令回传（只增不改，默认 true）；
    /// 声明 false 时图标照常绘制但为静态装饰（如设置页左下显示设置图标、不响应点击）。
    /// </summary>
    public bool SettingsButtonInteractive { get; set; } = true;

    /// <summary>
    /// 功能区预览字号调节声明（框架中立，可选）：非空时宿主在右下外延区（区 5）提供入口与浮动拖拉条，
    /// 拖动实时作用于预览区通用样式排版；值由组件自行持久化（每实例隔离），宿主在值稳定后回传 CommandId。
    /// 宿主只解释「字号倍率」这一通用显示参数，不认识任何组件业务语义。
    /// </summary>
    public WidgetFontScaleSpec? FontScale { get; set; }

    /// <summary>
    /// 功能区滚动内容声明（框架中立，可选）：组件声明「可滚动内容的布局尺寸」等通用参数，
    /// 宿主据此在功能区内自行定位与滚动内容，并把它映射到外延区滚动条上。
    /// ScrollMode：content（功能区自身内容滚动，默认）/ none。
    /// ContentHeight：内容总高（物理像素，0 表示由组件不声明、宿主按内容自然排布）。
    /// 组件只声明「内容多大」，滚动位置与滚动条映射由宿主统一完成。
    /// </summary>
    public string ScrollMode { get; set; } = "";
    public double ContentHeight { get; set; }
    /// <summary>
    /// 滚动模式声明（框架中立，可选，只增不改）：区分两条滚动路径——
    /// "page"（缺省）= 整页（全部单元格）滚动：内容在整块功能区（含全部单元格）内整体平移，一条外延滚动条；
    /// "cell" = 逐格（每个占用单元格）滚动：每个合并条目各含一份纵向内容坐标，内容高度是否超出所占单元格
    /// 显示上限（SpanRows × CellH）由宿主逐条目判定，分别计算滚动进度与外延滚动条位置，鼠标滚轮控制指针所在条目。
    /// 逐格模式下每个可滚动条目的滚动条位于对话框右外延区、仅滚动动画期间淡入淡出、不常驻不参与命中。
    /// </summary>
    public string ScrollTarget { get; set; } = "";
    /// <summary>本帧声明的纵向滚动条（通用声明，可选）：宿主按内容帧给定几何以统一外观绘制并登记命中。</summary>
    public List<WidgetFrameScrollbar> Scrollbars { get; set; } = new();

    /// <summary>
    /// 左外延区「按行按钮列」（框架中立，可选）：组件为每一行声明一个按钮锚点 Y（相对功能区内容顶部，
    /// 随滚动偏移同步平移），宿主在左外延带按该锚点垂直居中绘制并按 DisplayList 同源命中。
    /// 典型用途为逐行删除/操作按钮；宿主只解释通用几何与危险态外观，不认识业务语义。
    /// </summary>
    public List<WidgetFrameExtensionButton> ExtensionButtons { get; set; } = new();

    /// <summary>空列表文案（可选）；为空时外部组件显示中性英文兜底。</summary>
    public string EmptyText { get; set; } = "";

    /// <summary>已解析的图标内嵌角标（键为图标别名），由 plugin manifest.ui.iconBadges 声明。</summary>
    public Dictionary<string, WidgetIconBadgeSpec> IconBadges { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>帧序号，core 可用于去重/节流。</summary>
    public long Sequence { get; set; }

    /// <summary>深拷贝：manifest.ui 是静态基础帧，每次出帧克隆一份，插件改写不会污染清单。</summary>
    public WidgetFrame Clone()
    {
        var copy = new WidgetFrame
        {
            Title = Title,
            Icon = Icon,
            Status = Status,
            EmptyText = EmptyText,
            TitleCommandId = TitleCommandId,
            ShowSettingsButton = ShowSettingsButton,
            SettingsButtonIcon = SettingsButtonIcon,
            SettingsButtonCommandId = SettingsButtonCommandId,
            SettingsButtonInteractive = SettingsButtonInteractive,
            ScrollMode = ScrollMode,
            ContentHeight = ContentHeight,
            ScrollTarget = ScrollTarget,
            Sequence = Sequence,
            FontScale = FontScale?.Clone(),
        };
        foreach (var it in Items) copy.Items.Add(it?.Clone() ?? new WidgetFrameItem());
        foreach (var s in Slots) if (s != null) copy.Slots.Add(s.Clone());
        foreach (var b in TopButtons) if (b != null) copy.TopButtons.Add(b.Clone());
        foreach (var sb in Scrollbars) if (sb != null) copy.Scrollbars.Add(sb.Clone());
        foreach (var eb in ExtensionButtons) if (eb != null) copy.ExtensionButtons.Add(eb.Clone());
        foreach (var kv in IconBadges)
            copy.IconBadges[kv.Key] = kv.Value == null
                ? new WidgetIconBadgeSpec()
                : new WidgetIconBadgeSpec { Icon = kv.Value.Icon, TextKey = kv.Value.TextKey, Text = kv.Value.Text };
        return copy;
    }
}

/// <summary>图标内嵌角标：图标别名 + 文字（或 texts 键）。manifest.ui.iconBadges 与帧同型。</summary>
public sealed class WidgetIconBadgeSpec
{
    /// <summary>角标图标别名（内置图标包或包 icons 映射）；空串表示仅显示文字。</summary>
    public string Icon { get; set; } = "";
    /// <summary>角标文字在 manifest.texts 中的键（优先于 Text）。</summary>
    public string TextKey { get; set; } = "";
    /// <summary>角标直接文本（TextKey 为空时使用）。</summary>
    public string Text { get; set; } = "";
}

/// <summary>
/// 内容帧声明的纵向滚动条（框架中立）：轨道与滑块，几何由声明者按自身内容区域给出，
/// 外观与命中由宿主统一处理；滚动位置由声明者按自身语义映射。
/// </summary>
public sealed class WidgetFrameScrollbar
{
    /// <summary>标识（帧内唯一，如 left / right），供窗口命中与滚动映射。</summary>
    public string Id { get; set; } = "";
    /// <summary>轨道左边界 / 顶边 / 宽度 / 高度（物理像素，画布坐标）。</summary>
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    /// <summary>滑块长度（物理像素，0 表示由宿主按比例估算）。</summary>
    public double ThumbLength { get; set; }
    /// <summary>滑块位置比例 0..1（0 = 顶部，1 = 底部）。</summary>
    public double Value { get; set; }

    public WidgetFrameScrollbar Clone() => new()
    {
        Id = Id, X = X, Y = Y, Width = Width, Height = Height, ThumbLength = ThumbLength, Value = Value,
    };
}

/// <summary>左外延区按行按钮声明（框架中立）：按锚点 Y 与功能区内容行对齐。</summary>
public sealed class WidgetFrameExtensionButton
{
    /// <summary>外延区键（当前支持 "left"；其它值忽略）。</summary>
    public string Slot { get; set; } = "left";
    /// <summary>0 基行号：≥0 时宿主按内容行几何（含滚动）自动对齐行中心，无需组件感知像素。</summary>
    public int Row { get; set; } = -1;
    /// <summary>行内容中心相对功能区显示区顶部的物理像素 Y（Row &lt; 0 时使用，未扣滚动偏移）。</summary>
    public double AnchorY { get; set; }
    /// <summary>图标别名（运行期由图标注册表解析到包内图片资源）。</summary>
    public string Icon { get; set; } = "";
    /// <summary>点击回传给组件的命令 id；为空表示不参与命中。</summary>
    public string CommandId { get; set; } = "";
    /// <summary>可选悬停提示。</summary>
    public string Tooltip { get; set; } = "";
    /// <summary>通用外观色调："danger" 为红底提醒态（如二次确认删除）；空为中性。</summary>
    public string Tone { get; set; } = "";

    public WidgetFrameExtensionButton Clone() => new()
    {
        Slot = Slot, Row = Row, AnchorY = AnchorY, Icon = Icon, CommandId = CommandId, Tooltip = Tooltip, Tone = Tone,
    };
}

/// <summary>外框槽位声明：由 widget 指定槽位图标与点击回传命令，Core 负责定位与绘制。</summary>
public sealed class WidgetFrameSlot
{
    /// <summary>槽位名（Core 布局规范内）：topLeft / topRight / bottomLeft / bottomCenter / bottomRight。</summary>
    public string Slot { get; set; } = "";
    /// <summary>图标别名（运行期图标注册表解析）：back / settings / close / perf 等。</summary>
    public string Icon { get; set; } = "";
    /// <summary>点击槽位时回传给 widget 的命令 id。</summary>
    public string CommandId { get; set; } = "";
    /// <summary>可选的悬停提示文本。</summary>
    public string Tooltip { get; set; } = "";

    public WidgetFrameSlot Clone() => new()
    {
        Slot = Slot, Icon = Icon, CommandId = CommandId, Tooltip = Tooltip,
    };
}

/// <summary>内容区一个条目：图标 + 主文本 + 副文本 + 可选数值（或元素层）。</summary>
public sealed class WidgetFrameItem
{
    public string Text { get; set; } = "";
    public string SubText { get; set; } = "";
    /// <summary>
    /// 数值字段的常驻单位字段（只增不改，框架中立）：非空时宿主把条目的数值（SubText）
    /// 与本字段拼接为同一行显示（如「25」+「分钟」），选项值本身保持纯数值。
    /// </summary>
    public string ValueSuffix { get; set; } = "";
    /// <summary>可选图标资源标识（文件名或系统图标别名）；core 解析，widget 不接触 HWND。</summary>
    public string Icon { get; set; } = "";
    /// <summary>可选数值（0..1），用于进度类组件。</summary>
    public double Value { get; set; } = -1;
    /// <summary>点击该条目时回传给 widget 的命令标识。</summary>
    public string CommandId { get; set; } = "";
    /// <summary>悬停提示（可选）：内容区条目在鼠标悬浮时以浮动提示显示详细信息，界面只展示关键数值。</summary>
    public string Tooltip { get; set; } = "";
    /// <summary>
    /// 作用域内条目引用（ABI 3，来自 dp.fs.list() 的 ref）。合法时 Core 将场景条目映射为真实路径，
    /// 复用图标/缩略图、悬停选中、Shell 菜单与文件拖放管线；不合法/缺失则按普通展示项处理。
    /// </summary>
    public string Target { get; set; } = "";

    /// <summary>
    /// 声明式双击动作（ABI 3）：v1 仅 "open"（Core 在 Shell 能力下打开 target 对应真实路径）。
    /// 无 Action 且有 CommandId 的条目维持单击回调语义。
    /// </summary>
    public string Action { get; set; } = "";

    /// <summary>
    /// 功能区标准单元格占用列数（默认 1）：元素横向占用的标准单元格数，宿主按标准网格落位。
    /// </summary>
    public int SpanCols { get; set; } = 1;

    /// <summary>功能区标准单元格占用行数（默认 1）。</summary>
    public int SpanRows { get; set; } = 1;

    /// <summary>
    /// 可选显式格位（列/行，单元格坐标，0 基）。-1 表示由宿主按行优先 Pack 自动排布；
    /// ≥0 时该条目落在此合并单元格区域，供需要多栏布局的内置组件（如组件管理两栏）声明占用格。
    /// </summary>
    public int GridCol { get; set; } = -1;
    public int GridRow { get; set; } = -1;

    /// <summary>
    /// 音视频封面缓存文件路径（可选）：非空时宿主用统一图标管线加载该图片作为条目图标。
    /// </summary>
    public string CoverPath { get; set; } = "";

    /// <summary>
    /// 声明式动画（可选）：由组件声明「这个条目怎么动」，宿主只维护相位并做通用几何变换；
    /// 为空表示无动画。type 取值见 AnimType（rotate / marquee / pulse），由宿主渲染原语解释。
    /// </summary>
    public WidgetAnimDef? Anim { get; set; }

    /// <summary>
    /// 元素内容在其所占单元格区域内的位置（九宫格锚点）：
    /// topLeft / topCenter / topRight / centerLeft / center / centerRight / bottomLeft / bottomCenter / bottomRight；
    /// 默认 topCenter（水平居中、贴单元格顶部，对应桌面条目“图标在上、名称在下”）。未知值回退默认。
    /// </summary>
    public string CellAnchor { get; set; } = WidgetLayoutSpec.DefaultCellAnchor;

    /// <summary>
    /// 元素层（v2.3，可选）：一个条目可声明多个视觉元素，各自在所占格合并矩形内的相对位置
    /// （逻辑像素 x/y/w/h，w/h ≤ 0 表示占满剩余宽/高）。为空时退化为「1 格 1 元素」占满整个合并矩形。
    /// 使「封面 + 信息」「图标 + 文字分栏」等复合布局由数据自身声明，宿主只做通用落位。
    /// </summary>
    public List<WidgetFrameElement>? Elements { get; set; }

    public WidgetFrameItem Clone()
    {
        var copy = new WidgetFrameItem
        {
            Text = Text,
            SubText = SubText,
            ValueSuffix = ValueSuffix,
            Icon = Icon,
            Value = Value,
            CommandId = CommandId,
            Tooltip = Tooltip,
            Target = Target,
            Action = Action,
            SpanCols = SpanCols,
            SpanRows = SpanRows,
            GridCol = GridCol,
            GridRow = GridRow,
            CoverPath = CoverPath,
            Anim = Anim?.Clone(),
            CellAnchor = CellAnchor,
        };
        if (Elements != null)
        {
            copy.Elements = new List<WidgetFrameElement>(Elements.Count);
            foreach (var e in Elements) if (e != null) copy.Elements.Add(e.Clone());
        }
        return copy;
    }
}

/// <summary>帧条目内的元素层声明（相对合并矩形的逻辑像素；w/h ≤ 0 表示占满剩余宽/高）。</summary>
public sealed class WidgetFrameElement
{
    /// <summary>元素文本（覆盖条目的 Text）；空时沿用条目内容。</summary>
    public string Text { get; set; } = "";
    /// <summary>元素副文本（覆盖条目的 SubText）。</summary>
    public string SubText { get; set; } = "";
    /// <summary>元素图标别名（覆盖条目的 Icon）；空时沿用条目图标。</summary>
    public string Icon { get; set; } = "";
    /// <summary>元素数值（0..1）；-1 表示不显示进度条。</summary>
    public double Value { get; set; } = -1;
    /// <summary>元素声明式动画（覆盖条目的 Anim）；为空沿用条目。</summary>
    public WidgetAnimDef? Anim { get; set; }
    /// <summary>
    /// 元素占据的单元格区域（v2.4）：相对于条目所占合并矩形的单元格偏移与跨度。
    /// 声明后该元素落在「这些单元格」的合并矩形内绘制与响应悬停（省略 0/1 时退化为整个合并矩形）。
    /// </summary>
    public int Col { get; set; }
    public int Row { get; set; }
    public int SpanCols { get; set; }
    public int SpanRows { get; set; }
    /// <summary>
    /// 元素级交互声明（v2.4）：非空表示该元素可交互——命中它时回传此命令 id，
    /// 且悬停高光只在「声明了交互」的元素上出现。空表示纯展示元素（不参与命中、不画高光）。
    /// </summary>
    public string CommandId { get; set; } = "";
    /// <summary>
    /// 坐标单位：空/ "px" = 逻辑像素（随 scale 缩放）；"cell" = 以合并矩形为 1 的分数（0..1）。
    /// "cell" 下 x/y/w/h 是相对合并矩形的比例，w/h ≤ 0 仍表示占满剩余。
    /// </summary>
    public string Units { get; set; } = "";
    public float X { get; set; }
    public float Y { get; set; }
    public float W { get; set; }
    public float H { get; set; }
    /// <summary>仅绘制图标、不继承条目文本/副文本/数值（通用浮层按钮元素）。</summary>
    public bool IconOnly { get; set; }
    /// <summary>元素内容在自身矩形内的九宫格锚点；空时沿用所在条目。</summary>
    public string CellAnchor { get; set; } = "";
    /// <summary>元素内容框（文本/副文本/进度条）占自身矩形宽度的比例（0..1，默认 1）：居中收窄，不改变元素占位与命中区。</summary>
    public double ContentWidthRatio { get; set; } = 1;
    /// <summary>元素文本字号比例（默认 1）：按元素独立放大/缩小正文，不改变单元格占位与命中区。</summary>
    public double FontScale { get; set; } = 1;
    /// <summary>
    /// 清单行固定高度（字号倍数，默认 0 = 不启用）：&gt;0 时本元素作为清单行，
    /// 高度 = ListRowHeight × 该元素字号 X（X = 基准字号 × FontScale × DPI），
    /// 宿主按声明顺序从所在条目顶部起紧挨自动排列、文本垂直居中；忽略 X/Y/W/H 与格坐标。
    /// 例：ListRowHeight=2、FontScale=1.45 时每行高度恰为 2X，两项上下紧贴。
    /// </summary>
    public double ListRowHeight { get; set; }
    /// <summary>
    /// 清单行文本溢出策略（框架中立，仅 ListRowHeight &gt; 0 时生效）：
    /// 空 / "grow"（默认）= 行矩形按自动换行后的实际高度撑高，完整显示、不省略；
    /// "ellipsis" = 行高固定为 ListRowHeight 声明值，文本左对齐垂直居中自动换行，
    /// 超出可用高度时在末行末尾显示省略号。宿主只解释「撑高 / 固定 + 省略」这一通用排版行为。
    /// </summary>
    public string TextOverflow { get; set; } = "";
    /// <summary>
    /// 通用行内样式段（框架中立、只读）：组件按自身语法声明字符区间的字号与通用字形样式，
    /// 宿主只按段应用通用样式、不认识任何插件语义。Start/Length 为元素 Text 的 UTF-16 下标。
    /// </summary>
    public List<WidgetTextStyle>? TextStyles { get; set; }
    /// <summary>
    /// 通用块级语义（框架中立）：paragraph / heading / list / quote / code / rule / task 等，
    /// 宿主只按枚举套用通用排版与外观、不认识 Markdown 等业务语义；空表示普通元素。
    /// </summary>
    public string Block { get; set; } = "";
    /// <summary>块级层级（0 基）：标题级别、列表嵌套、引用深度等通用缩进/缩放依据。</summary>
    public int Level { get; set; }
    /// <summary>
    /// 通用控件语义（只增不改，框架中立）：元素按控件的通用外观绘制，框架只按枚举解释、不认识业务语义。
    /// 取值："toggle"（开关：Value≥0.5 为开）、"button"（按钮：Text 为标签）、"status"（纯状态标签：Text 为文本）、
    /// "radio"（单选框：Value≥0.5 为选中，Text 为标签）、"input"（原位编辑文本：点击由宿主就地接收键盘输入，
    /// Enter 提交后以 CommandId 携带新值回传）、"date"（日期：点击打开宿主八区日历对话框，选日期后以 CommandId
    /// 携带 yyyy-MM-dd 回传）、"label"（垂直居中静态文本）、"dropdown"（下拉选择：Options 列出候选项，
    /// 选择后以 CommandId 携带选中项回传）；
    /// 空/省略时沿用原有「文本 + 图标 + 数值」渲染。
    /// </summary>
    public string Control { get; set; } = "";

    /// <summary>
    /// 通用语义色调（只增不改，框架中立，可选）：用于 status / label 一类文本控件的语义着色，
    /// 空 = 默认（status 次要色 / label 主色）；"error" = 错误色、"accent" = 强调色、"muted" = 次要色。
    /// 只影响颜色，不改变布局与命中；插件可省略。
    /// </summary>
    public string Tone { get; set; } = "";

    /// <summary>dropdown 控件的候选项列表（框架中立）。</summary>
    public List<string>? Options { get; set; }
    /// <summary>
    /// 值字段的常驻后缀（只增不改，框架中立）：非空时该数值元素（如设置页的 select 当前值）
    /// 渲染为「数值字段 + 单位字段」的组合——本元素文本为数值字段，本属性为紧随其后固定不变的
    /// 单位字段（如「分钟」），运行期与插件选项值解耦，插件只维护纯数值。
    /// </summary>
    public string ValueSuffix { get; set; } = "";

    // ---- 图片元素（R1，只增不改）----

    /// <summary>
    /// 元素视觉类型（可选）：空 / "auto" = 原有语义元素（文本/图标/进度/控件）；
    /// "image" = 图片元素（按 Asset 引用包内图片，Fit/Tint/Opacity 生效）。
    /// 声明了 Asset 且 Type 为空/auto 时也按 image 解释。
    /// </summary>
    public string Type { get; set; } = "";

    /// <summary>图片元素引用的包内资源（assets/ 相对路径，例如 "assets/face.png"）。</summary>
    public string Asset { get; set; } = "";

    /// <summary>图片适配方式（image 元素）：空/contain（等比完整可见）、cover（等比裁切填满）、stretch（拉伸填满）。</summary>
    public string Fit { get; set; } = "";

    /// <summary>
    /// 图片着色令牌（可选）：空 = 不着色；"text" / "muted" / "accent" / "error" 按宿主主题令牌
    /// 对图片做正片叠底着色（适用于单色透明蒙版图标/指针），随主题切换自动重取。
    /// </summary>
    public string Tint { get; set; } = "";

    /// <summary>元素不透明度（0..1，默认 1）。</summary>
    public double Opacity { get; set; } = 1;

    // ---- 变换、过渡与稳定标识（R2，只增不改）----

    /// <summary>元素稳定标识（可选）：跨帧按 key 对齐同一元素，用于过渡插值与序列帧状态延续；空时用索引路径。</summary>
    public string Key { get; set; } = "";

    /// <summary>变换轴心（归一化 0..1，相对元素矩形）；省略时为中心 (0.5, 0.5)。</summary>
    public WidgetPivot? Pivot { get; set; }

    /// <summary>元素级变换（旋转/缩放/位移/不透明度）；由 provider 给出目标值，宿主只做几何与插值。</summary>
    public WidgetTransformSpec? Transform { get; set; }

    /// <summary>帧间过渡声明；ms 为 0 或省略时直接跳变。</summary>
    public WidgetTransitionSpec? Transition { get; set; }

    /// <summary>命中规则：空 / "rect"（默认，按布局矩形）；"none"（不参与命中与悬停）。</summary>
    public string Hit { get; set; } = "";

    // ---- 矢量图元与序列帧（R3，只增不改）----

    /// <summary>填充颜色：空 = 不填充；主题令牌 text / muted / accent / error / danger，或 #RRGGBB / #AARRGGBB。</summary>
    public string Fill { get; set; } = "";

    /// <summary>描边颜色：空 = 不描边；取值同 Fill。</summary>
    public string Stroke { get; set; } = "";

    /// <summary>描边宽度（逻辑像素，随 scale 缩放，默认 1）。</summary>
    public double StrokeWidth { get; set; } = 1;

    /// <summary>圆角半径（rect 图元，逻辑像素；默认 0）。</summary>
    public double Radius { get; set; }

    /// <summary>折线/多边形顶点（归一化 0..1，相对元素矩形）。</summary>
    public List<WidgetPoint>? Points { get; set; }

    /// <summary>圆弧起始角（度，0 = 3 点钟方向，顺时针为正）。</summary>
    public double StartAngle { get; set; }

    /// <summary>圆弧扫过角（度，顺时针为正；360 表示整圆）。</summary>
    public double SweepAngle { get; set; }

    /// <summary>线帽：round（默认）/ flat / square。</summary>
    public string LineCap { get; set; } = "";

    /// <summary>序列帧声明（type = "sprite" 时必填）。</summary>
    public WidgetSpriteSpec? Sprite { get; set; }

    public WidgetFrameElement Clone()
    {
        var copy = new WidgetFrameElement
        {
            Text = Text,
            SubText = SubText,
            Icon = Icon,
            Value = Value,
            Anim = Anim?.Clone(),
            Col = Col,
            Row = Row,
            SpanCols = SpanCols,
            SpanRows = SpanRows,
            CommandId = CommandId,
            Units = Units,
            X = X,
            Y = Y,
            W = W,
            H = H,
            IconOnly = IconOnly,
            CellAnchor = CellAnchor,
            ContentWidthRatio = ContentWidthRatio,
            FontScale = FontScale,
            ListRowHeight = ListRowHeight,
            TextOverflow = TextOverflow,
            Block = Block,
            Level = Level,
            Control = Control,
            Tone = Tone,
            ValueSuffix = ValueSuffix,
            Type = Type,
            Asset = Asset,
            Fit = Fit,
            Tint = Tint,
            Opacity = Opacity,
            Key = Key,
            Pivot = Pivot?.Clone(),
            Transform = Transform?.Clone(),
            Transition = Transition?.Clone(),
            Hit = Hit,
            Fill = Fill,
            Stroke = Stroke,
            StrokeWidth = StrokeWidth,
            Radius = Radius,
            StartAngle = StartAngle,
            SweepAngle = SweepAngle,
            LineCap = LineCap,
            Sprite = Sprite?.Clone(),
        };
        if (Points != null)
        {
            copy.Points = new List<WidgetPoint>(Points.Count);
            foreach (var p in Points) if (p != null) copy.Points.Add(p.Clone());
        }
        if (TextStyles != null)
        {
            copy.TextStyles = new List<WidgetTextStyle>(TextStyles.Count);
            foreach (var t in TextStyles) if (t != null) copy.TextStyles.Add(t.Clone());
        }
        if (Options != null) copy.Options = new List<string>(Options);
        return copy;
    }
}

/// <summary>归一化锚点/轴心（0..1，相对元素矩形）。</summary>
public sealed class WidgetPivot
{
    public double X { get; set; } = 0.5;
    public double Y { get; set; } = 0.5;

    public WidgetPivot Clone() => new() { X = X, Y = Y };
}

/// <summary>
/// 元素级变换（R2）：旋转（度，顺时针为正）、缩放、位移（逻辑像素）与不透明度。
/// 变换顺序固定：平移到轴心 → 缩放 → 旋转 → 平移回轴心并叠加位移 → 应用不透明度。
/// 数值全部由 provider 给出，宿主只做几何变换与过渡插值。
/// </summary>
public sealed class WidgetTransformSpec
{
    public double Rotate { get; set; }
    public double Scale { get; set; } = 1;
    public double TranslateX { get; set; }
    public double TranslateY { get; set; }
    public double Opacity { get; set; } = 1;

    public WidgetTransformSpec Clone() => new()
    {
        Rotate = Rotate, Scale = Scale, TranslateX = TranslateX, TranslateY = TranslateY, Opacity = Opacity,
    };
}

/// <summary>
/// 帧间过渡声明（R2）：同一 key 元素的变换值变化时，在 ms 毫秒内按 easing 从当前插值位置过渡到新目标。
/// wrap &gt; 0（通常为 360）表示角度环绕：取最短路径；首帧无入场动画，直接到位。
/// </summary>
public sealed class WidgetTransitionSpec
{
    public int Ms { get; set; }
    /// <summary>缓动：linear（默认）/ easeIn / easeOut / easeInOut。</summary>
    public string Easing { get; set; } = "linear";
    /// <summary>角度环绕周期（度）；0 = 不环绕，直接线性插值。</summary>
    public double Wrap { get; set; }

    public WidgetTransitionSpec Clone() => new() { Ms = Ms, Easing = Easing, Wrap = Wrap };
}

/// <summary>归一化坐标点（0..1，相对元素矩形），用于折线与多边形。</summary>
public sealed class WidgetPoint
{
    public double X { get; set; }
    public double Y { get; set; }

    public WidgetPoint Clone() => new() { X = X, Y = Y };
}

/// <summary>序列帧声明（R3）：按帧格从包内图片资源切帧播放，由宿主时钟推进，隐藏时暂停。</summary>
public sealed class WidgetSpriteSpec
{
    /// <summary>序列帧图集（assets/ 下的图片资源）。</summary>
    public string Asset { get; set; } = "";
    /// <summary>单帧宽（像素）；≤0 时按 frameCount 横向等分图集宽度。</summary>
    public int FrameW { get; set; }
    /// <summary>单帧高（像素）；≤0 时使用图集高度。</summary>
    public int FrameH { get; set; }
    /// <summary>帧数（≥1）。</summary>
    public int FrameCount { get; set; } = 1;
    /// <summary>每秒帧数（0.1..60）。</summary>
    public double Fps { get; set; } = 8;
    /// <summary>是否循环播放；false 时停在最后一帧。</summary>
    public bool Loop { get; set; } = true;
    /// <summary>是否播放；false 时停在当前帧（不推进）。</summary>
    public bool Playing { get; set; } = true;

    public WidgetSpriteSpec Clone() => new()
    {
        Asset = Asset, FrameW = FrameW, FrameH = FrameH, FrameCount = FrameCount,
        Fps = Fps, Loop = Loop, Playing = Playing,
    };
}

/// <summary>通用行内样式段（框架中立：只描述字号与通用字形，不解释 Markdown 等业务语义）。</summary>
public sealed class WidgetTextStyle
{
    /// <summary>起始字符下标（UTF-16，含）。</summary>
    public int Start { get; set; }
    /// <summary>字符长度。</summary>
    public int Length { get; set; }
    /// <summary>相对元素 FontScale 的字号倍数（默认 1）。</summary>
    public double FontScale { get; set; } = 1;
    /// <summary>是否加粗。</summary>
    public bool Bold { get; set; }
    /// <summary>是否斜体。</summary>
    public bool Italic { get; set; }
    /// <summary>是否等宽（行内代码）。</summary>
    public bool Code { get; set; }
    /// <summary>是否删除线。</summary>
    public bool Strike { get; set; }

    public WidgetTextStyle Clone() => new()
    {
        Start = Start, Length = Length, FontScale = FontScale, Bold = Bold, Italic = Italic, Code = Code, Strike = Strike,
    };
}

/// <summary>
/// 功能区预览字号调节声明（框架中立）：组件声明后宿主在右下外延区（区 5）提供入口图标与浮动拖拉条，
/// 拖动时实时作用于预览区通用样式排版；值由组件自行持久化（每实例隔离），宿主在值稳定后回传 CommandId。
/// 宿主只解释「字号倍率」这一通用显示参数，不认识任何组件业务语义。
/// </summary>
public sealed class WidgetFontScaleSpec
{
    /// <summary>当前字号倍率（组件持久化的值，宿主浮动条初值）。</summary>
    public double Value { get; set; } = 1;
    /// <summary>复位基准（同时作为浮动条倍率显示的 1.00× 基准）；缺省时回落 Value。</summary>
    public double Default { get; set; } = 1;
    /// <summary>最小倍率（浮动条下限）。</summary>
    public double Min { get; set; } = 0.8;
    /// <summary>最大倍率（浮动条上限）。</summary>
    public double Max { get; set; } = 1.8;
    /// <summary>值稳定后回传给组件的命令 id（Args 携带新倍率字符串，组件据此持久化）。</summary>
    public string CommandId { get; set; } = "";
    /// <summary>区 5 入口图标别名；空时宿主用默认图标。</summary>
    public string Icon { get; set; } = "";
    /// <summary>区 5 入口悬停提示。</summary>
    public string Tooltip { get; set; } = "";
    /// <summary>浮动条标题文字。</summary>
    public string Label { get; set; } = "";

    public WidgetFontScaleSpec Clone() => new()
    {
        Value = Value, Default = Default, Min = Min, Max = Max, CommandId = CommandId, Icon = Icon, Tooltip = Tooltip, Label = Label,
    };
}

/// <summary>
/// 组件声明的动画：类型 + 速率 + 是否运行。
/// 宿主不认识任何插件语义，只按 type 套用通用变换（rotate 绕中心旋转、marquee 横向循环、pulse 明暗/缩放呼吸）。
/// </summary>
public sealed class WidgetAnimDef
{
    /// <summary>动画类型（rotate / marquee / pulse …）。</summary>
    public string Type { get; set; } = "";
    /// <summary>每拍推进量：rotate 为度，其余为相位（0..1）。</summary>
    public double Speed { get; set; }
    /// <summary>当前是否运行（由组件按自身状态给出，如播放中为 true）；false 时相位冻结。</summary>
    public bool Running { get; set; } = true;

    public WidgetAnimDef Clone() => new() { Type = Type, Speed = Speed, Running = Running };
}

/// <summary>
/// Core 定义的外框布局规范：widget 只能通过 frame.Slots 声明规范内的槽位与图标别名，
/// Core 在注入上下文时以 dp.layout 只读下发，并在解析 frame 时据此校验。
/// </summary>
public static class WidgetLayoutSpec
{
    /// <summary>
    /// 外延区 8 区编号（模型 A）：宿主保留 1 返回 / 3 关闭 / 4 滚动条 / 6 标题 / 7 设置，
    /// 插件开放 2 上边 / 5 右下 / 8 左边。与宿主 TrayZone 编号一致。
    /// </summary>
    public const int ZoneBack = 1;
    public const int ZoneTop = 2;
    public const int ZoneClose = 3;
    public const int ZoneScroll = 4;
    public const int ZoneBottomRight = 5;
    public const int ZoneTitle = 6;
    public const int ZoneSettings = 7;
    public const int ZoneLeft = 8;
    public const int ZoneRightMiddle = 9;

    /// <summary>可由 widget 声明的槽位：1 左上返回 topLeft、2 上边 top、5 右下 bottomRight、
    /// 8 左边 left、9 右外延中部 right；宿主保留区 3/4/6/7 固定，不由 widget 声明。</summary>
    public static readonly string[] DeclarableSlots = { "topLeft", "top", "bottomRight", "left", "right" };

    /// <summary>槽位名 → 8 区区号（与宿主 TrayZone 编号一致）。</summary>
    public static int ZoneForSlot(string slot) => (slot ?? "").Trim().ToLowerInvariant() switch
    {
        "topleft" => ZoneBack,
        "top" => ZoneTop,
        "close" => ZoneClose,
        "scroll" => ZoneScroll,
        "bottomright" => ZoneBottomRight,
        "title" => ZoneTitle,
        "settings" => ZoneSettings,
        "left" => ZoneLeft,
        "right" => ZoneRightMiddle,
        _ => 0,
    };

    /// <summary>8 区规范说明（与宿主 TrayChrome 计算一致）：宿主区 1/3/4/6/7，插件开放区 2/5/8。</summary>
    public static readonly (int Zone, string Name, string Owner, string Description)[] ZoneSpecs =
    {
        (ZoneBack, "左上角", "宿主", "返回按钮：左上角按钮盒，尺寸 = ChromeScale × 32 逻辑像素，左/上内边距 4 逻辑像素（槽位 topLeft）"),
        (ZoneTop, "上边", "插件", "开放区：上外延带内水平居中按钮盒（扣左右角区，过窄收起），槽位 top"),
        (ZoneClose, "右上角", "宿主", "关闭托盘按钮：右上角按钮盒，与区 1 同一顶边、右内边距 4 逻辑像素"),
        (ZoneScroll, "右边", "宿主", "滚动条：右外延带内纵向，与显示区等高上下内缩 10 逻辑像素，宽 4 逻辑像素"),
        (ZoneBottomRight, "右下角", "插件", "开放区：右下角按钮盒，与区 7 水平镜像（右内边距 4 逻辑像素），槽位 bottomRight"),
        (ZoneTitle, "下边", "宿主", "标题：底部居中，宽 = 图标盒 20 + 间距 6 + 实测文字宽 + 左右内边距 7，随内容自适应"),
        (ZoneSettings, "左下角", "宿主", "设置/更改路径按钮：左下角按钮盒，左内边距 4 逻辑像素（槽位 settings）"),
        (ZoneLeft, "左边", "插件", "开放区：左外延带内垂直居中按钮盒（扣上下角区，过窄收起），槽位 left"),
        (ZoneRightMiddle, "右外延中部", "插件", "开放区：右外延带内垂直居中按钮盒，与区 8 水平镜像，槽位 right"),
    };

    /// <summary>默认格内锚点：水平居中、贴单元格顶部（见 WidgetGridLayout.AllowedAnchors）。</summary>
    public const string DefaultCellAnchor = "topCenter";

    /// <summary>格内锚点合法取值（与 WidgetGridLayout.AllowedAnchors 一致）。</summary>
    public static readonly string[] AllowedCellAnchors = WidgetGridLayout.AllowedAnchors;

    public static bool IsAllowedCellAnchor(string? anchor)
    {
        if (string.IsNullOrWhiteSpace(anchor)) return false;
        string value = anchor.Trim();
        for (int i = 0; i < AllowedCellAnchors.Length; i++)
            if (string.Equals(AllowedCellAnchors[i], value, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>插件开放区按钮盒边长（逻辑像素，与 TrayChrome 的 32f × scale 一致）。</summary>
    public const float ZoneButtonLogicalSize = 32f;
    /// <summary>外延带内边距（逻辑像素，与 TrayChrome 的 4f × scale 一致）。</summary>
    public const float ZoneInsetLogical = 4f;

    public static bool IsDeclarableSlot(string slot)
    {
        if (string.IsNullOrWhiteSpace(slot)) return false;
        for (int i = 0; i < DeclarableSlots.Length; i++)
            if (string.Equals(DeclarableSlots[i], slot, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

}

/// <summary>core 发给 widget 的交互命令（dpw_invoke 入参）。</summary>
public sealed class WidgetCommand
{
    public string Id { get; set; } = "";
    public string Args { get; set; } = "";
}

/// <summary>dpw_invoke / dpw_config 的可选返回。</summary>
public sealed class WidgetResult
{
    public bool Handled { get; set; }
    public string Message { get; set; } = "";
}

/// <summary>
/// AOT 友好的 JSON 源生成上下文：所有跨 ABI 的 JSON 都在此登记，
/// 保证 NativeAOT 下无反射序列化。
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(WidgetDescriptor))]
[JsonSerializable(typeof(WidgetFrame))]
[JsonSerializable(typeof(WidgetFrameItem))]
[JsonSerializable(typeof(WidgetFrameSlot))]
[JsonSerializable(typeof(WidgetFrameExtensionButton))]
[JsonSerializable(typeof(WidgetTextStyle))]
[JsonSerializable(typeof(WidgetFontScaleSpec))]
[JsonSerializable(typeof(WidgetCommand))]
[JsonSerializable(typeof(WidgetResult))]
[JsonSerializable(typeof(WidgetHostContext))]
public partial class WidgetJsonContext : JsonSerializerContext
{
}
