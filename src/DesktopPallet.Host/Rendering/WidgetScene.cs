using System.Drawing;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;

namespace DesktopPallet.Host.Rendering;

internal sealed class WidgetSceneItem
{
    public string Name { get; init; } = "";
    public string Path { get; init; } = "";
    public bool IsDirectory { get; init; }
    /// <summary>作用域内真实条目元数据（内置文件夹托盘 / 外部组件带合法 target）；普通展示项为 null。</summary>
    public FolderEntry? Entry { get; init; }
    /// <summary>外部组件条目是否带合法 target（映射为真实路径，复用图标/选中/Shell 菜单/拖放）。</summary>
    public bool HasTarget { get; init; }
    /// <summary>外部组件声明式双击动作（当前仅 "open"）。</summary>
    public string Action { get; init; } = "";

    // ---- 外部组件（WidgetFrame）扩展字段；文件夹托盘保持默认值，绘制行为不变 ----
    public string SubText { get; init; } = "";
    /// <summary>值字段的常驻后缀（如「分钟」）：与数值字段拼接显示，插件选项值保持纯数值。</summary>
    public string ValueSuffix { get; init; } = "";
    public string IconKey { get; init; } = "";
    public double Value { get; init; } = -1;
    public string CommandId { get; init; } = "";
    /// <summary>悬停提示文本（悬浮时由渲染端绘制浮动提示框）。</summary>
    public string Tooltip { get; init; } = "";
    /// <summary>占用功能区标准单元格列数（默认 1）。</summary>
    public int SpanCols { get; init; } = 1;
    /// <summary>占用功能区标准单元格行数（默认 1）。</summary>
    public int SpanRows { get; init; } = 1;
    /// <summary>显式格位（列/行，0 基）；-1 表示未指定，由 ApplyGrid 行优先 Pack。</summary>
    public int GridCol { get; init; } = -1;
    public int GridRow { get; init; } = -1;
    /// <summary>内容框在所占单元格区域内的九宫格锚点（默认 topCenter）。</summary>
    public string CellAnchor { get; init; } = WidgetLayoutSpec.DefaultCellAnchor;
    /// <summary>音视频封面缓存文件路径（非空时宿主按该路径加载图片作图标）。</summary>
    public string CoverPath { get; init; } = "";
    /// <summary>纯文本元素：未声明图标/封面且无 target 映射，不预留图标盒、不绘制灰色占位方块。</summary>
    public bool Iconless { get; init; }
    /// <summary>条目声明的动画类型（rotate / marquee / pulse …，为空表示无动画）；由组件声明，宿主只按此取相位。</summary>
    public string Anim { get; init; } = "";
    /// <summary>该条目的动画序号（对应 WidgetScene.Animations 下标）；无动画时为 -1。</summary>
    public int AnimId { get; init; } = -1;
    /// <summary>
    /// Elements 层（规范 v2.1）：相对所占格合并矩形的逻辑像素元素列表。
    /// null / 空表示退化为「1 格 1 元素」（占满合并矩形），与 v2.0 逐项绘制完全等价。
    /// 宿主内部场景结构，不进 WidgetFrame ABI。
    /// </summary>
    public List<WidgetSceneElement>? Elements { get; init; }
}

/// <summary>
/// 场景元素：由一个条目派生出的一个视觉元素（文本/图标/数值/动画可独立于所在条目）。
/// 落位矩形来自元素声明的逻辑像素，渲染器按矩形裁剪并对元素自身内容绘制。
/// </summary>
internal sealed class WidgetSceneElement
{
    public float X { get; init; }
    public float Y { get; init; }
    public float W { get; init; }
    public float H { get; init; }
    /// <summary>true = 坐标是合并矩形的分数（0..1）；false = 逻辑像素。</summary>
    public bool Fractional { get; init; }
    /// <summary>true = 物理像素坐标（相对合并矩形，不随 scale 缩放）：声明 Units="px" 时使用。</summary>
    public bool PhysicalPx { get; init; }
    /// <summary>元素占用的单元格（相对条目合并矩形）：Col/Row 为偏移，SpanCols/SpanRows 为跨度；
    /// 均为 0 表示占满整个合并矩形。</summary>
    public int Col { get; init; }
    public int Row { get; init; }
    public int SpanCols { get; init; }
    public int SpanRows { get; init; }
    /// <summary>元素自身内容（空串/-1/空图标表示沿用所在条目的默认内容）；内联编辑期由宿主就地更新。</summary>
    public string Text { get; set; } = "";
    public string SubText { get; init; } = "";
    public string Icon { get; init; } = "";
    public double Value { get; init; } = -1;
    public string Anim { get; init; } = "";
    public int AnimId { get; init; } = -1;
    /// <summary>元素级交互声明：非空表示该元素可交互（命中回传此命令 id、悬停高光只落在它上面）。</summary>
    public string CommandId { get; init; } = "";
    /// <summary>仅绘制图标、不继承条目文本/副文本/数值。</summary>
    public bool IconOnly { get; init; }
    /// <summary>元素内容在自身矩形内的九宫格锚点；空时沿用所在条目。</summary>
    public string CellAnchor { get; init; } = "";
    /// <summary>元素内容框占自身矩形宽度的比例（0..1，默认 1）。</summary>
    public float ContentWidthRatio { get; init; } = 1f;
    /// <summary>元素文本字号比例（默认 1）。</summary>
    public float FontScale { get; init; } = 1f;
    /// <summary>清单行固定高度（字号倍数，0 = 普通元素）：宿主按此顺序自动紧挨排列。</summary>
    public float ListRowHeight { get; init; }
    /// <summary>清单行文本溢出策略：空/grow = 按换行结果撑高；ellipsis = 固定行高、居中换行、末行省略。</summary>
    public string TextOverflow { get; init; } = "";
    /// <summary>组件声明的通用行内样式段（字号/粗体/斜体/等宽/删除线），只读渲染。</summary>
    public List<WidgetTextStyle>? TextStyles { get; init; }
    /// <summary>通用块级语义（paragraph/heading/list/quote/code/rule/task 等），宿主只按枚举排版。</summary>
    public string Block { get; init; } = "";
    /// <summary>块级层级（0 基）：标题级别、列表嵌套、引用深度等通用缩进依据。</summary>
    public int Level { get; init; }
    /// <summary>通用控件语义（toggle / button / status / radio / input / dropdown）；空表示按通用元素渲染。</summary>
    public string Control { get; init; } = "";
    /// <summary>通用语义色调（error / accent / muted，空 = 默认）：只影响文本控件颜色。</summary>
    public string Tone { get; init; } = "";
    /// <summary>dropdown 控件的候选项。</summary>
    public List<string>? Options { get; init; }
    /// <summary>值字段的常驻后缀（如「分钟」）：与文本字段（数值）在同一行拼接显示，插件选项值保持纯数值。</summary>
    public string ValueSuffix { get; init; } = "";

    // ---- 图片元素（R1）----
    /// <summary>元素视觉类型（空/auto = 语义元素；image = 图片元素）。</summary>
    public string Type { get; init; } = "";
    /// <summary>图片元素引用的包内资源（规范化后的 assets/ 相对路径；为空表示引用无效）。</summary>
    public string Asset { get; init; } = "";
    /// <summary>图片适配方式：contain / cover / stretch（空按 contain）。</summary>
    public string Fit { get; init; } = "";
    /// <summary>图片着色令牌：空 / text / muted / accent / error。</summary>
    public string Tint { get; init; } = "";
    /// <summary>元素不透明度（0..1，默认 1）。</summary>
    public float Opacity { get; init; } = 1f;
    /// <summary>是否图片元素（type=image 或声明了 asset 的 auto 元素）。</summary>
    public bool IsImage => string.Equals(Type, "image", StringComparison.Ordinal)
        || (Type.Length == 0 && Asset.Length > 0);

    // ---- 变换、过渡与稳定标识（R2）----
    /// <summary>元素稳定标识（运行时；为空时由构建器按索引路径补齐）。</summary>
    public string Key { get; init; } = "";
    /// <summary>元素是否声明了变换/过渡（调度器只跟踪这类元素）。</summary>
    public bool HasTransform { get; init; }
    public float PivotX { get; init; } = 0.5f;
    public float PivotY { get; init; } = 0.5f;
    public float Rotate { get; init; }
    public float Scale { get; init; } = 1f;
    public float TranslateX { get; init; }
    public float TranslateY { get; init; }
    public float TransformOpacity { get; init; } = 1f;
    public int TransitionMs { get; init; }
    public string Easing { get; init; } = "linear";
    public float Wrap { get; init; }
    public bool HitDisabled { get; init; }
    /// <summary>过渡调度器写入的本帧插值结果（渲染器读取）。</summary>
    public float RuntimeRotate { get; set; }
    public float RuntimeScale { get; set; } = 1f;
    public float RuntimeTranslateX { get; set; }
    public float RuntimeTranslateY { get; set; }
    public float RuntimeOpacity { get; set; } = 1f;

    // ---- 矢量图元（R3）----
    public string Fill { get; init; } = "";
    public string Stroke { get; init; } = "";
    public float StrokeWidth { get; init; } = 1f;
    public float Radius { get; init; }
    public List<WidgetPoint>? Points { get; init; }
    public float StartAngle { get; init; }
    public float SweepAngle { get; init; }
    public string LineCap { get; init; } = "round";
    /// <summary>是否矢量图元元素（rect / ellipse / line / polyline / arc）。</summary>
    public bool IsShape => Type is "rect" or "ellipse" or "line" or "polyline" or "arc";

    // ---- 序列帧（R3）----
    /// <summary>是否序列帧元素（type=sprite）。</summary>
    public bool IsSprite => string.Equals(Type, "sprite", StringComparison.Ordinal);
    public string SpriteAsset { get; init; } = "";
    public int SpriteFrameW { get; init; }
    public int SpriteFrameH { get; init; }
    public int SpriteFrameCount { get; init; } = 1;
    public float SpriteFps { get; init; } = 8f;
    public bool SpriteLoop { get; init; } = true;
    public bool SpritePlaying { get; init; } = true;
    /// <summary>窗口解析后的序列帧位图缓存键与实际资源路径（与图片元素同一套变体/缓存规则）。</summary>
    public string SpriteKey { get; set; } = "";
    public string SpriteResolvedAsset { get; set; } = "";
    /// <summary>窗口解析后的位图缓存键（含包、变体、主题与着色；空 = 未解析/失败）。</summary>
    public string AssetKey { get; set; } = "";
    /// <summary>窗口解析后的实际包内资源路径（含 DPI/主题变体；空 = 未解析/失败）。</summary>
    public string ResolvedAsset { get; set; } = "";
    /// <summary>窗口解析后的着色 RGB（0xRRGGBB，0 = 不着色），供资源请求使用。</summary>
    public uint AssetTintRgb { get; set; }
}

/// <summary>控件原位编辑态（框架中立）：宿主直接接收键盘输入并回传命令，不打开独立对话框。</summary>
internal sealed class WidgetInlineEdit
{
    public int ItemIndex { get; init; } = -1;
    public int ElIndex { get; init; } = -1;
    public string CommandId { get; init; } = "";
    public string Text { get; set; } = "";
    public int Caret { get; set; }
    /// <summary>选区锚点（-1 = 无选区）；与 Caret 构成 [min,max) 选区高亮。</summary>
    public int SelectionStart { get; set; } = -1;
    public bool CaretVisible { get; set; } = true;
    public int MaxChars { get; init; } = 64;
    /// <summary>编辑区命中矩形（画布坐标），用于判定点击是否移出本控件。</summary>
    public System.Drawing.RectangleF Rect { get; init; }
}

/// <summary>左外延按行按钮（场景态）：绘制与命中由 DisplayList 统一登记。</summary>
internal sealed class WidgetSceneExtensionButton
{
    public int Row { get; init; } = -1;
    public double AnchorY { get; init; }
    public string Icon { get; init; } = "";
    public string CommandId { get; init; } = "";
    public string Tooltip { get; init; } = "";
    public string Tone { get; init; } = "";
}

/// <summary>下拉控件浮层状态（框架中立）：锚点元素矩形 + 候选项 + 回传命令。</summary>
internal sealed class WidgetDropdownPopover
{
    public System.Drawing.RectangleF Anchor { get; init; }
    public List<string> Options { get; init; } = new();
    public string CommandId { get; init; } = "";
    public List<System.Drawing.RectangleF> OptionRects { get; } = new();
    public System.Drawing.RectangleF Panel { get; set; }
}

/// <summary>插件开放区槽位（8 区模型 2/5/8）：由 widget 通过 frame.Slots 声明，宿主绘制并回传命令。</summary>
internal sealed class WidgetSceneSlot
{
    public string Icon { get; init; } = "";
    public string CommandId { get; init; } = "";
    public string Tooltip { get; init; } = "";
}

/// <summary>一帧托盘绘制所需的全部状态（物理像素坐标）。</summary>
internal sealed class WidgetScene
{
    public int Width { get; set; }
    public int Height { get; set; }
    public float Scale { get; set; } = 1f;
    public bool IsLight { get; set; } = true;
    public byte AccentR { get; set; } = 0;
    public byte AccentG { get; set; } = 0x67;
    public byte AccentB { get; set; } = 0xC0;

    public string Title { get; set; } = "";
    /// <summary>标题栏图标别名（widget 声明），Core 解析为 Segoe 字形；空串表示文件夹托盘。</summary>
    public string TitleIcon { get; set; } = "";
    /// <summary>是否外部组件托盘（与 WidgetWindow.FilterChromeButton / HitTestItem 交互规则同源）。</summary>
    public bool IsExternal { get; set; }
    /// <summary>不绘制面板基底/边框（透明背景清单窗口，如组件管理）；内容/外延 chrome 照常绘制。</summary>
    public bool NoPanel { get; set; }
    /// <summary>面板背景层（背景包）：null 表示无背景（仅 Liquid Glass 面板）。</summary>
    public WidgetBackgroundSpec? Background { get; set; }
    /// <summary>面板基底不透明度：0 表示沿用托盘默认（LiquidGlass.PanelAlpha）；对话框等不允许透出桌面的窗口传 LiquidGlass.DialogPanelAlpha。</summary>
    public byte PanelAlpha { get; set; }
    /// <summary>外部组件标题栏命令；为空时标题按钮不做交互。</summary>
    public string TitleCommandId { get; set; } = "";
    /// <summary>底部外延标题区的标签页（非空时渲染器改为绘制标签组，取代单标题胶囊）。</summary>
    public List<WidgetSceneTitleTab> TitleTabs { get; } = new();
    /// <summary>区 7 左下角设置入口是否显示（插件 manifest.ui.showSettingsButton 声明）。</summary>
    public bool SettingsButtonVisible { get; set; } = true;
    /// <summary>区 7 左下入口图标与命令覆盖（frame.SettingsButtonIcon/CommandId）。</summary>
    public string SettingsIcon { get; set; } = "";
    public string SettingsCommandId { get; set; } = "";
    /// <summary>区 7 左下入口是否可交互；false 时仅绘制静态图标（与命中过滤同源）。</summary>
    public bool SettingsButtonInteractive { get; set; } = true;
    /// <summary>左上角槽位（widget 通过 frame.Slots 声明）：图标别名、回传命令；空图标表示不显示。</summary>
    public string TopLeftIcon { get; set; } = "";
    public string TopLeftCmd { get; set; } = "";
    public string TopLeftTooltip { get; set; } = "";
    public bool TopLeftVisible { get; set; }
    /// <summary>插件开放区槽位：键为 TrayZone.Top / BottomRight / Left；未声明则无对应按钮。</summary>
    public Dictionary<int, WidgetSceneSlot> PluginSlots { get; } = new();
    /// <summary>上外延区按钮组（播放控制）：按列表顺序水平居中固定在上外延带顶部中央。</summary>
    public List<WidgetSceneSlot> TopButtons { get; } = new();
    /// <summary>左外延区按行按钮列（frame.ExtensionButtons）。</summary>
    public List<WidgetSceneExtensionButton> ExtensionButtons { get; } = new();
    /// <summary>当前展开的通用下拉控件浮层；空表示无浮层。</summary>
    public WidgetDropdownPopover? DropdownPopover { get; set; }
    /// <summary>当前原位编辑的 input 控件；空表示无编辑态。</summary>
    public WidgetInlineEdit? InlineEdit { get; set; }
    /// <summary>外部组件状态摘要（可选）；文件夹托盘为空。</summary>
    public string Status { get; set; } = "";

    public DesktopMetrics Metrics { get; set; } = new(48, 112, 147, "default");
    public int Columns { get; set; } = 3;
    public int Rows { get; set; } = 4;

    /// <summary>
    /// 拖动缩放动画中的「当前帧」格宽/格高（物理像素）：0 表示用桌面度量默认值。
    /// 由 WidgetWindow.ApplyAnimatedGeometry 按窗口动画当前尺寸插值写入，
    /// 渲染器用它排布元素，使元素随拖动行列数平滑变形而非瞬间跳变。
    /// </summary>
    public float AnimCellWidth { get; set; }
    public float AnimCellHeight { get; set; }

    public float CellW => AnimCellWidth > 0.5f ? AnimCellWidth : Metrics.CellWidth;
    public float CellH => AnimCellHeight > 0.5f ? AnimCellHeight : Metrics.CellHeight;

    /// <summary>显示区（文件夹内容网格）在窗口内的左上角 = 四边 2/5 格外延。</summary>
    public int ExtX { get; set; }
    public int ExtY { get; set; }

    /// <summary>
    /// 托盘在局部交换链内的原点（物理像素）：交换链 = 托盘尺寸 + 四周 TrayPad 留白，
    /// 屏幕位置由 DComp 视觉层 SetOffsetX/Y 承担，本值恒为 TrayPad（不随托盘屏幕移动变化）。
    /// 渲染器以它作为整个托盘（面板 / 外延 chrome / 内容网格）的根，全部相对它绘制。
    /// -1 哨兵表示回退到 ExtX/ExtY 的旧布局。
    /// </summary>
    public float FrameLeft { get; set; } = -1f;
    public float FrameTop { get; set; } = -1f;

    /// <summary>整托盘（含外延）在局部交换链内的左上角：帧根 origin；-1 哨兵回退 0。</summary>
    public float ElementLeft => FrameLeft >= 0f ? FrameLeft : 0f;
    public float ElementTop => FrameTop >= 0f ? FrameTop : 0f;

    /// <summary>
    /// 铺格原点（画布内物理像素）：WidgetGridLayout.RectOf 的唯一 extX/extY 实参来源。
    /// 静止期 = 显示区左上；拖左/上时按「锚定边反向贴齐固定格数网格」，使已有元素屏幕位置恒定、
    /// 新长出的空列/空行落在被拖的左/上侧（四角网格模型）。-1 哨兵表示 = DisplayLeft/DisplayTop。
    /// </summary>
    public float PackLeft { get; set; } = -1f;
    public float PackTop { get; set; } = -1f;

    /// <summary>外延 chrome 居中基准（画布内物理像素）：标题、上按钮组、左区等居中元素的参照中心。
    /// 拖动期取锚定框架中心，使这些元素屏幕位置恒定；-1 表示用 (Width/2, Height/2) 常规居中。</summary>
    public float ChromeCenterX { get; set; } = -1f;
    public float ChromeCenterY { get; set; } = -1f;

    public float DisplayLeft => ElementLeft + ExtX;
    public float DisplayTop => ElementTop + ExtY;
    public float DisplayRight => DisplayLeft + GridWidth;
    public float DisplayBottom => DisplayTop + GridHeight;
    public float GridPackLeft => PackLeft >= 0f ? PackLeft : DisplayLeft;
    public float GridPackTop => PackTop >= 0f ? PackTop : DisplayTop;

    /// <summary>显示区网格矩形（物理像素）：从帧基准原点起，尺寸为连续的 GridWidth×GridHeight。</summary>
    public RectangleF DisplayRect => new(DisplayLeft, DisplayTop, GridWidth, GridHeight);

    public int GridWidth { get; set; }
    public int GridHeight { get; set; }
    public int IconSize { get; set; } = 48; // 物理像素

    public float ScrollOffset { get; set; }
    public float MaxScroll { get; set; }
    /// <summary>功能区自身内容滚动（组件声明 ScrollMode=content / ContentHeight）：内容在显示区内平移，外延滚动条映射同一偏移。</summary>
    public bool ContentScroll { get; set; }
    /// <summary>内容总高（物理像素，来自组件声明 ContentHeight，0 表示未声明）。</summary>
    public float ContentHeight { get; set; }
    /// <summary>
    /// 按单元格（合并条目）独立滚动状态，按网格条目索引（placement.Index）取值。
    /// 由设置页宿主在绘制前按「内容高度是否超出所占单元格显示上限（SpanRows × CellH）」计算并写入；
    /// 渲染器在内容滚动模式下逐条目读取偏移做纵向平移与裁剪。
    /// </summary>
    public Dictionary<int, WidgetSceneCellScroll> ItemScrolls { get; set; } = new();
    /// <summary>本帧由内容帧声明、由渲染器按统一外观绘制的纵向滚动条（如组件管理左右两栏各自的滚动条）。</summary>
    public List<WidgetScrollbarSpec> Scrollbars { get; set; } = new();
    public int HoverIndex { get; set; } = -1;
    public int SelectedIndex { get; set; } = -1;
    /// <summary>最近一次鼠标在局部交换链内的位置（物理像素）；tooltip 以鼠标为锚点显示紧凑距离。</summary>
    public int PointerX { get; set; } = -1;
    public int PointerY { get; set; } = -1;
    /// <summary>外部组件条目拖动排序：源索引与目标索引（-1 表示未在拖动）。Core 只做命中检测，顺序由 widget 维护。</summary>
    public int DragFromIndex { get; set; } = -1;
    public int DragToIndex { get; set; } = -1;

    /// <summary>外延工具区交互状态：TrayButton 常量。</summary>
    public int HoverButton { get; set; } = TrayButton.None;
    public int PressedButton { get; set; } = TrayButton.None;

    /// <summary>
    /// 通用预览字号倍率（框架中立）：由组件通过 frame.FontScale 声明后，宿主右下外延区提供浮动拖拉条，
    /// 拖动时本值实时作用于预览区通用样式排版；1 = 基准字号。
    /// </summary>
    public float PreviewFontScale { get; set; } = 1f;
    /// <summary>组件声明的字号规格（null = 不显示右下字号入口与浮动条）。</summary>
    public WidgetFontScaleSpec? FontScaleSpec { get; set; }
    /// <summary>字号浮动条当前是否展开。</summary>
    public bool FontPopoverVisible { get; set; }

    /// <summary>拖拽文件经过本托盘时的落点高亮。</summary>
    public bool DropHighlight { get; set; }

    public bool IsEmpty { get; set; }
    public string EmptyText { get; set; } = "";

    /// <summary>是否存在仍在运行的动画（决定宿主是否需要开启动画定时器）。</summary>
    public bool HasActiveAnimations => AnimClock.AnyRunning(Animations);

    /// <summary>是否存在正在播放的序列帧元素（决定宿主是否需要开启时钟定时器）。</summary>
    public bool HasActiveSprites
    {
        get
        {
            foreach (var it in Items)
            {
                if (it.Elements == null) continue;
                foreach (var el in it.Elements)
                    if (el.IsSprite && el.SpritePlaying && el.SpriteFrameCount > 1) return true;
            }
            return false;
        }
    }

    public List<WidgetSceneItem> Items { get; set; } = new();

    /// <summary>插件声明的图标内嵌角标（键为图标别名，字形与文字均已解析）。</summary>
    public Dictionary<string, WidgetIconBadgeSpec> IconBadges { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>本帧全部活动动画（由条目/原语声明映射而来）；由 AnimClock 按拍推进相位。</summary>
    public List<AnimState> Animations { get; set; } = new();
    /// <summary>按条目动画序号取当前相位；无动画返回 0。</summary>
    public float AnimPhase(int animId) => animId >= 0 && animId < Animations.Count ? Animations[animId].Phase : 0f;

    /// <summary>按条目取相位（条目未声明该动画类型时返回 0）。</summary>
    public float AnimPhaseOf(WidgetSceneItem item, string type)
        => item.Anim == type ? AnimPhase(item.AnimId) : 0f;

    /// <summary>
    /// 功能区标准单元格网格布局（宿主按 Items 的 spanCols/spanRows 从左上起行优先落位）。
    /// 由 <see cref="EnsureGrid"/> 在条目/列数变化后重算；渲染、命中测试与图标请求共用同一份落位结果。
    /// </summary>
    public WidgetGridLayout Grid { get; set; } = WidgetGridLayout.Empty;

    /// <summary>确保 Grid 与当前 Items/Columns 一致（默认 1×1 铺格与旧行为完全一致）。</summary>
    public WidgetGridLayout EnsureGrid()
    {
        if (Grid.Placements.Count == Items.Count && Grid.Columns == Math.Max(1, Columns)) return Grid;
        var spans = new List<WidgetGridSpan>(Items.Count);
        for (int i = 0; i < Items.Count; i++)
            spans.Add(new WidgetGridSpan(Items[i].SpanCols, Items[i].SpanRows));
        Grid = WidgetGridLayout.Pack(Math.Max(1, Columns), spans);
        return Grid;
    }
}

/// <summary>底部外延标题区的标签页（管理中心：组件管理 / 主题管理 / 关于）。</summary>
internal sealed class WidgetSceneTitleTab
{
    public string Label { get; init; } = "";
    public bool Active { get; init; }
    public string CommandId { get; init; } = "";
}

/// <summary>面板背景渲染参数（来自背景包 manifest.background；位图已按缓存键注入渲染器）。</summary>
internal sealed class WidgetBackgroundSpec
{
    /// <summary>渲染器位图表键（asset:{storeId}:{resolved}:none）。</summary>
    public string Key { get; init; } = "";
    /// <summary>cover | contain | stretch | tile。</summary>
    public string Fit { get; init; } = "cover";
    /// <summary>九宫格对齐关键字。</summary>
    public string Align { get; init; } = "center";
    /// <summary>背景图不透明度 0..1。</summary>
    public float Opacity { get; init; } = 1f;
    /// <summary>遮罩强度 0..1（背景之上叠面板基底色）。</summary>
    public float Dim { get; init; } = 0.35f;
}

/// <summary>
/// 单个合并单元格条目的独立滚动状态（通用机制：内容超出所占单元格显示上限时由宿主写入）。
/// 渲染器按 Offset 对该条目的元素做纵向平移并按条目矩形裁剪，滚动条几何由宿主按同一条目计算。
/// </summary>
public sealed class WidgetSceneCellScroll
{
    /// <summary>条目在网格中的 placement 索引（与 WidgetScene.Items 下标一致）。</summary>
    public int Index { get; init; }
    /// <summary>内容总高（物理像素，绝对值 = 从条目顶部起算的纵向内容长度）。</summary>
    public float ContentHeight { get; init; }
    /// <summary>条目所占单元格的显示上限（SpanRows × CellH，物理像素）。</summary>
    public float ViewHeight { get; init; }
    /// <summary>可滚动范围 = max(0, ContentHeight - ViewHeight)。</summary>
    public float MaxScroll => Math.Max(0f, ContentHeight - ViewHeight);
    /// <summary>当前纵向滚动偏移（物理像素，0 = 顶部），[0, MaxScroll]。</summary>
    public float Offset { get; set; }
}

/// <summary>
/// 内容帧声明的纵向滚动条（框架中立）：轨道定位于声明者给定的区域，渲染器用与外延滚动条同一套
/// 外观（轨道 + 滑块）绘制并登记命中，实际滚动由声明者通过回调完成。
/// </summary>
public sealed class WidgetScrollbarSpec
{
    /// <summary>命中条目 Id（DisplayIds 段内唯一）。</summary>
    public int Id { get; init; }
    /// <summary>轨道矩形（画布坐标）。</summary>
    public float TrackX { get; init; }
    public float TrackY { get; init; }
    public float TrackW { get; init; }
    public float TrackH { get; init; }
    /// <summary>滑块长度（物理像素，已夹紧在轨道范围内）。</summary>
    public float ThumbH { get; init; }
    /// <summary>滑块位置比例 0..1（0 = 顶部，1 = 底部）。</summary>
    public float Value { get; init; }
    /// <summary>指针悬停/按下时的强调态（由窗口在计算场景前写入）。</summary>
    public bool Active { get; set; }
    /// <summary>不透明度 0..1：1 = 完全显示，0 = 完全隐藏（非交互滚动条在滚动动画期间的淡入淡出）。</summary>
    public float Opacity { get; set; } = 1f;
    /// <summary>是否登记命中条目（可拖动/悬停）；false = 仅视觉、不参与命中（设置页按单元格滚动条）。</summary>
    public bool Interactive { get; set; } = true;
}
