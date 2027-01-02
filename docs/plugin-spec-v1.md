# DesktopPallet 官方插件规范 v3.1

> 适用版本：core ABI v4（DesktopPallet V0.3.0 起）。
> 演进：v1.x 为原语式声明 UI（`ui.primitives`）与 `zones`；v2.0 移除脚本入口（QuickJS）；v2.1 增设 `dialogs[]`；v2.5 增设 provider 载体。
> **v3.0 为破坏性收敛：单一画面模型 —— `manifest.ui` 与运行期 `WidgetFrame` 同型（静态基础帧）；删除 `ui.primitives` 原语词汇、`zones`、`capabilities`、`entry`、`isolation` 与 `script` 载体。**
> **v3.1（R1–R3）：资源打包（zip 内 `assets/` + `icons` 别名）、图片元素、元素级变换/过渡/稳定 `key`、矢量图元与序列帧；图标不再使用字形码点，宿主与核心不含任何图标/字体内容。**
> 规范由 `DesktopPallet.Core.Widgets.WidgetSpecLinter` 实现，`DesktopPallet.exe --lint`、`dp lint` 与组件加载期共用同一套规则；
> JSON Schema 见 [`docs/schema/widget-manifest.schema.json`](schema/widget-manifest.schema.json)（`$id: widget-manifest-v3.0.json`）。

## 1. 设计取向

1. **单一画面模型**：一帧画面只有一种定义 —— `WidgetFrame`。`manifest.ui` 是一张**静态基础帧**（与运行期帧同型），宿主原样克隆为首帧；需要动态内容的插件由自带 provider 在 `BuildFrame` 中改写同一张帧。
2. **声明式 + 自带 provider**：插件在 `manifest.json` 中声明 `ui`（静态帧）/ `settings` / `dialogs` / `texts` / `icons`；数据来源类能力（文件投影、媒体会话、性能指标等）由插件自带 provider 实现（`manifest.provider`：`native` 独立进程 + IPC 桥，`module` 由共享底座 `provider-host.exe` 指派，`declarative` 走共享声明式模块 `@declarative`）。
3. **宿主只留舞台**：宿主与 Core 是纯执行器——不认识任何具体能力，也不内置图标、字体、图片或文案；只有一张画布、一个渲染器、一套帧模型。官方插件与第三方同构，从 `widget/packages/` 加载、视觉资源随 zip 分发。
4. **零门控**：没有能力位；宿主只做形式校验。规范 v3.0 之后只增不改。
5. **资源即包内容**：图标/位图/序列帧等素材一律放 zip 的 `assets/`；内置图标包 `widget/builtin/dp.chrome-icons/` 与普通包同构（manifest `icons` + assets），宿主只负责解析与渲染。缺省字体为 Noto Sans（未安装时按 Noto Sans SC/JP → Segoe UI Variable Text → Segoe UI 回退）。

## 2. 包格式

```
<id>.zip
└── manifest.json      # 唯一必需入口：清单 + 静态基础帧
```

- 打包：`DesktopPallet.exe --pack --dir <发布目录>`（或 `dp pack`）先 lint 后打包；`assets/` 下的资源一并进入 zip，数量与大小受 §4.8 配额约束。
- 内置图标包：`widget/builtin/dp.chrome-icons/`（发行随附、只读），提供 `chrome.*` 语义键与常用别名；图标素材为 Material Symbols Outlined（Google，Apache-2.0，与 Noto Sans 视觉体系配套）栅格化的单色蒙版 PNG（`tools/gen-chrome-icons.py` 离线生成、子集字体与许可证在 `tools/fonts/`），运行期不依赖图标字体；插件可用自身 `icons` 覆盖同名别名。
- 校验：`DesktopPallet.exe --lint <manifest.json | 插件目录 | .zip>`，通过输出 `lint ok: …`，否则逐条列出错误并返回非零退出码。
- 不做签名/信任校验：`widgets/` 目录即授权；运行期由契约与 `--lint` 形式校验约束行为。
- provider 声明（可选）：`"provider": { "kind": "native", "file": "provider.exe" }`；`--pack` 把实现文件与 `manifest.json` 一并打进 zip。

## 3. manifest.json 字段

| 字段 | 类型 | 必填 | 说明 |
| --- | --- | --- | --- |
| `id` | string | 是 | `^[A-Za-z0-9][A-Za-z0-9._-]*$`，如 `dp.media-control` |
| `name` | string | 是 | 显示名 |
| `description` | string | 否 | 一句话说明（组件管理列表展示） |
| `author` | string | 否 | 作者 / 来源 |
| `version` | string | 是 | `x.y.z`（可带 `-pre` / `+build`） |
| `kind` | string | 否 | 旧版内置映射键（如 `folder-tray` / `media-control`）；`settings` = 设置页插件；新插件可省略 |
| `tab` | string | 否 | 标签页分组（v3.2 增量，可选）：声明同一个值（如 `config`）的插件归入同一组设置页签；空/省略表示普通组件 |
| `icon` | string | 否 | 标题图标别名（见 §7），`ui.icon` 为空时的回退 |
| `minCoreAbi` | int | 是 | 最低 ABI，取值 `[1, 4]` |
| `columns` / `rows` | int | 是 | 建议初始尺寸（格）：`columns ∈ [1,12]`，`rows ∈ [1,16]` |
| `intervalMs` | int | 否 | 刷新间隔毫秒（`>= 0`） |
| `ui` | object | 是 | 静态基础帧（§4），与 `WidgetFrame` 同型 |
| `settings` | object | 否 | 设置表单 schema（§5），界面由共享引擎统一渲染 |
| `dialogs` | array | 否 | 声明式对话框（§12）：与托盘帧共用「格 + 元素」模型 |
| `showDialogSpec` | string | 否 | 默认对话框 id，须指向 `dialogs[].id`；由 `--lint` 校验 |
| `texts` | object | 否 | 声明式文案表：`{ "<key>": "<text>" }`，支持 `{var}` 占位符 |
| `icons` | object | 否 | 图标别名表（R1）：`{ "<alias>": "assets/..." }`，插件自有图标与内置图标包共用此结构 |
| `provider` | object | 否 | 自带 provider 声明（附录 A）：`kind` / `file` / `minRuntimeVersion` |

## 4. `ui` —— 静态基础帧（与 `WidgetFrame` 同型）

```jsonc
"ui": {
  "title": "系统资源",              // 默认标题；空则取 name；实例有显示名时优先实例显示名
  "icon": "perf",                  // 标题图标别名（内置图标包或本清单 icons；可选）
  "status": "单击查看详情",          // 默认状态栏文案（可选）
  "emptyText": "系统指标暂不可用",   // 空列表占位文案（可选）
  "titleCommandId": "openFolder",  // 点击标题回传的命令 id（可选）
  "showSettingsButton": false,     // 左下角设置入口是否显示（默认 true）
  "items": [ /* 静态条目（WidgetFrameItem） */ ],
  "slots": [ /* 外延槽位（WidgetFrameSlot） */ ],
  "topButtons": [ /* 顶中按钮组（WidgetFrameSlot，最多 5 项） */ ],
  "iconBadges": { "gpu": { "icon": "perf", "textKey": "perf.gpu.label" } }
}
```

### 4.1 帧字段（WidgetFrame）

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `title` | string | 默认标题；空则取 `name`；实例有显示名时优先实例显示名 |
| `icon` | string | 标题图标别名（§7）；空时回退 `manifest.icon` |
| `status` | string | 状态栏文案（可选）；插件可用临时状态覆盖约 3 秒 |
| `emptyText` | string | 空列表占位文案（可选） |
| `titleCommandId` | string | 点击标题栏回传的命令 id（框架中立）；`shell.open:` 目标须合法 |
| `showSettingsButton` | boolean | 区 7 左下角设置入口是否显示（默认 `true`） |
| `settingsButtonIcon` | string | 左下角入口的图标覆盖（可选） |
| `settingsButtonCommandId` | string | 左下角入口的命令覆盖（可选） |
| `settingsButtonInteractive` | boolean | 左下角入口是否参与命中（默认 `true`） |
| `scrollMode` | string | 滚动模式：空 / `content` / `none` |
| `contentHeight` | number | 可滚动内容总高（物理像素，0 由宿主自然排布） |
| `scrollTarget` | string | 滚动路径：空 / `page` = 整页（全部单元格）滚动；`cell` = 逐格（每个占用单元格）滚动：内容高度超出所占单元格显示上限（`spanRows × CellH`）的条目各自独立滚动，分别计算滚动进度与外延滚动条位置 |
| `fontScale` | object | 字号调节声明（§4.5） |
| `scrollbars` | array | 纵向滚动条声明（§4.5） |
| `extensionButtons` | array | 左外延区按行按钮（§4.5） |
| `items` | array | 内容条目列表（§4.2），按顺序装入标准单元格 |
| `slots` | array | 外延槽位声明（§4.4） |
| `topButtons` | array | 顶中按钮组（§4.4），最多 5 项 |
| `iconBadges` | object | 图标内嵌角标（§4.5），键为图标别名 |
| `sequence` | integer | 帧序号：运行期由宿主分配，清单中忽略 |

### 4.2 条目（WidgetFrameItem）

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `text` | string | 主文本 |
| `subText` | string | 副文本 |
| `valueSuffix` | string | 数值常驻单位后缀（与 `subText` 同行显示） |
| `icon` | string | 图标别名（内置图标包或本清单 `icons`）；空串表示无图标 |
| `value` | number | 0..1 进度；`-1` 不显示进度条 |
| `commandId` | string | 点击回传的命令 id |
| `tooltip` | string | 悬停提示 |
| `target` | string | 作用域内条目引用（映射真实路径：图标 / Shell 菜单 / 拖放） |
| `action` | string | 声明式双击动作：`open` |
| `spanCols` | int | 占用列数 `[1,12]`（默认 1） |
| `spanRows` | int | 占用行数 `[1,16]`（默认 1） |
| `gridCol` | int | 显式格位列（0 基）；`-1` 由宿主行优先装箱 |
| `gridRow` | int | 显式格位行（0 基）；`-1` 由宿主行优先装箱 |
| `coverPath` | string | 封面缓存文件路径（统一图标管线加载） |
| `anim` | object | 动画声明（§4.5，`animDef`） |
| `cellAnchor` | string | 内容九宫格锚点（默认 `topCenter`） |
| `elements` | array | 元素层（§4.3）：复合布局的最小视觉单位 |

### 4.3 元素（WidgetFrameElement）

条目声明 `elements` 后，一个条目可包含多个视觉/交互元素：每个元素在条目合并矩形内按坐标或单元格偏移落位；`elements[].commandId` 非空表示该元素可交互（命中回传命令，悬停高光只落在声明交互的元素上）。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `text` | string | 元素文本（覆盖条目 `text`）；空时沿用条目 |
| `subText` | string | 元素副文本（覆盖条目 `subText`） |
| `icon` | string | 元素图标别名（覆盖条目 `icon`） |
| `value` | number | 元素数值 0..1；`-1` 不显示进度条 |
| `anim` | object | 元素动画（覆盖条目 `anim`） |
| `col` | int | 相对条目合并矩形的列偏移 |
| `row` | int | 相对条目合并矩形的行偏移 |
| `spanCols` | int | 元素占据列数 |
| `spanRows` | int | 元素占据行数 |
| `commandId` | string | 非空表示可交互：命中回传该命令 |
| `units` | string | 坐标单位：空 / `px` 逻辑像素；`cell` 为合并矩形分数 0..1 |
| `x` / `y` / `w` / `h` | number | 元素矩形（`w`/`h <= 0` 表示占满剩余） |
| `iconOnly` | boolean | 仅绘制图标，不继承条目文本/副文本/数值 |
| `cellAnchor` | string | 元素内容在自身矩形内的九宫格锚点；空沿用条目 |
| `contentWidthRatio` | number | 内容框占自身矩形宽度比例（0..1，默认 1） |
| `fontScale` | number | 元素文本字号比例（默认 1） |
| `listRowHeight` | number | 清单行固定高度（字号倍数，0 不启用） |
| `textOverflow` | string | 清单行溢出策略：空/`grow` 撑高；`ellipsis` 固定行高省略 |
| `textStyles` | array | 行内样式段（§4.5，`textStyle`） |
| `block` | string | 通用块级语义：`paragraph` / `heading` / `list` / `quote` / `code` / `rule` / `task` |
| `level` | int | 块级层级（0 基） |
| `control` | string | 通用控件语义：`toggle` / `button` / `status` / `radio` / `input` / `date` / `label` / `dropdown` |
| `options` | array | `dropdown` 候选项 |
| `valueSuffix` | string | 值字段常驻后缀 |
| `type` | string | 元素视觉类型：空/`auto` 语义元素；`image` 图片（R1）；`rect`/`ellipse`/`line`/`polyline`/`arc` 矢量图元（R3）；`sprite` 序列帧（R3） |
| `asset` | string | 图片元素引用的包内资源（`assets/...`，R1：`.png/.jpg/.jpeg/.bmp/.webp`） |
| `fit` | string | 图片适配：空/`contain` 等比完整可见、`cover` 等比裁切填满、`stretch` 拉伸填满 |
| `tint` | string | 图片着色令牌：空/`text`/`muted`/`accent`/`error`，按宿主主题语义色正片叠底并随主题刷新 |
| `opacity` | number | 元素不透明度 0..1（默认 1） |
| `key` | string | 元素稳定标识（R2）：跨帧对齐同一元素用于过渡/序列帧；省略时按 `i<条目>:e<元素>` 索引路径 |
| `pivot` | object | 变换轴心 `{ "x", "y" }`（归一化 0..1，默认 0.5/0.5） |
| `transform` | object | 元素级变换（R2）：`rotate`（度，顺时针）/ `scale` / `translateX` / `translateY`（逻辑像素）/ `opacity` |
| `transition` | object | 帧间过渡（R2）：`ms` / `easing`（linear/easeIn/easeOut/easeInOut）/ `wrap`（角度周期，通常 360） |
| `hit` | string | 命中规则：空/`rect` 按布局矩形；`none` 不参与命中与悬停（命中不随旋转变形） |
| `fill` | string | 图元填充色（R3）：空不填充；`text`/`muted`/`accent`/`error`/`danger` 或 `#RRGGBB` / `#AARRGGBB` |
| `stroke` | string | 图元描边色（R3），取值同 `fill` |
| `strokeWidth` | number | 描边宽度（逻辑像素，默认 1） |
| `radius` | number | 圆角半径（`rect` 图元，逻辑像素，默认 0） |
| `points` | array | 折线/多边形顶点 `[{ "x", "y" }]`（归一化 0..1，相对元素矩形，最多 256 点） |
| `startAngle` | number | 圆弧起始角（度，0 = 3 点钟方向，顺时针为正） |
| `sweepAngle` | number | 圆弧扫过角（度，顺时针为正；360 为整圆） |
| `lineCap` | string | 线帽：`round`（默认）/ `flat` / `square` |
| `sprite` | object | 序列帧（R3，`type: "sprite"` 必填）：`asset` / `frameW` / `frameH` / `frameCount` / `fps` / `loop` / `playing` |

### 4.4 外延槽位与顶中按钮（WidgetFrameSlot）

托盘外框由 8+1 区组成：宿主占 1 左上返回、3 右上关闭、4 右滚动条、6 下边标题、7 左下设置；**2 上边、5 右下、8 左边**开放给插件，v2.5 追加 **9 右外延中部**。

| `slot` | 区 | 位置 |
| --- | --- | --- |
| `topLeft` | 1 | 左上角返回位（也可由插件声明） |
| `top` | 2 | 上外延带顶部中央（按钮组） |
| `bottomRight` | 5 | 右下角（与左下设置水平镜像） |
| `left` | 8 | 左外延带纵向居中 |
| `right` | 9 | 右外延带纵向居中（与区 8 镜像） |

`slots[]` 与 `topButtons[]` 的元素字段相同：`slot`（槽位名）、`icon`（图标别名，必填且合法）、`commandId`（必填）、`tooltip`（可选）。`topButtons` 最多 5 项，按列表顺序水平居中固定在区 2 顶部中央；点击时宿主把 `commandId` 作为命令回传给插件 provider。需要按运行态切换图标或按条件隐藏槽位（如仅多会话时显示左右切源箭头）的插件，在自己的 `BuildFrame` 中修改克隆帧的 `slots` / `topButtons`。

```json
"topButtons": [
  { "icon": "prev", "commandId": "media.prev", "tooltip": "上一首" },
  { "icon": "play", "commandId": "media.toggle", "tooltip": "播放 / 暂停" },
  { "icon": "next", "commandId": "media.next", "tooltip": "下一首" }
],
"slots": [
  { "slot": "left", "icon": "chevronLeft", "commandId": "media.cycle:prev", "tooltip": "上一个媒体源" },
  { "slot": "right", "icon": "chevronRight", "commandId": "media.cycle:next", "tooltip": "下一个媒体源" }
]
```

### 4.5 支持型声明

- `fontScale`（`WidgetFontScaleSpec`）：`value` / `default` / `min` / `max` / `commandId` / `icon` / `tooltip` / `label`。宿主在区 5 提供入口与浮动拖拉条，拖动作用于通用排版，稳定后回传 `commandId`。
- `scrollbars`（`WidgetFrameScrollbar`）：`id` / `x` / `y` / `width` / `height` / `thumbLength` / `value`。几何由声明者给出，外观与命中由宿主统一处理。
- `extensionButtons`（`WidgetFrameExtensionButton`）：`slot` / `row` / `anchorY` / `icon` / `commandId` / `tooltip` / `tone`。左外延区按行按钮，`row >= 0` 时按内容行自动对齐，`tone: "danger"` 为红底提醒态。
- `anim`（`WidgetAnimDef`）：`type`（`rotate` / `marquee` / `pulse`）、`speed`（每拍推进量；rotate 默认 0.6 度/拍，其余默认 1/240 相位/拍）、`running`（`false` 相位冻结）。
- `textStyles`（`WidgetTextStyle`）：`start` / `length`（`text` 的 UTF-16 下标与长度）、`fontScale`、`bold`、`italic`、`code`、`strike`。
- `iconBadges`（`WidgetIconBadgeSpec`）：`icon`（图标别名，空串仅显示文字）、`textKey`（`texts` 键，优先于 `text`）、`text`（直接文本）。

### 4.6 标准单元格与布局声明

- **单元格**：托盘工作区划分为 `columns × rows` 个标准单元格（尺寸等于桌面图标网格单元，随 DPI/图标尺寸变化重算）；插件不接触像素坐标。
- **声明**：条目通过 `spanCols`（默认 1）、`spanRows`（默认 1）、`cellAnchor`（默认 `topCenter`，取值 `topLeft/topCenter/topRight/centerLeft/center/centerRight/bottomLeft/bottomCenter/bottomRight`）声明占格与内容对齐；`gridCol` / `gridRow` 可指定显式格位（`-1` 由宿主行优先装箱）。
- **落位**：宿主按声明顺序从左上起行优先寻找首个可容纳区域，跨格条目按二维占位表避让；内容先按所占区域适配再按 `cellAnchor` 放入并裁剪。
- **合并区域 = 自由画布**：条目一旦声明合并区域，区域内元素可自由排布（配合 `elements`、`units`、`col/row/spanCols/spanRows`），格只是占用与透镜单位。

### 4.7 动态内容：provider 在 `BuildFrame` 中出同一张帧

静态帧只声明不随数据变化的骨架（标题、图标、空态、槽位、静态条目）。动态内容不下沉到新词汇，而是由插件 provider 重写 `BuildFrame`：先调用 `base.BuildFrame()` 得到克隆后的静态帧，再改写 `items` / `slots` / `topButtons` / `status` 等字段。例如系统资源 provider 读取性能快照并按其设置页保存的顺序/显隐填充 `items`；媒体控制 provider 填充封面与信息元素并切换播放按钮图标；文件夹托盘 provider 枚举目录填充条目。`declarative` 插件不写代码，直接使用静态帧。

## 4.8 资源与图片元素（R1）

- 包内资源统一放在 `assets/` 下，清单顶层 `icons` 可声明「图标别名 → `assets/...`」映射；插件自有图标别名可在 `icon` 字段直接引用，与内置别名并存。
- 图片元素：在条目的 `elements[]` 中声明 `type: "image"` 与 `asset`（声明 `asset` 且省略 `type` 时等价），可配 `fit`、`tint`、`opacity` 与通用坐标/命中字段；图片缺失或解码失败时宿主绘制占位并记日志，不崩溃。
- 资源约束：单包最多 128 个资源文件、单文件 ≤ 8 MB、总量 ≤ 32 MB；路径必须以 `assets/` 开头、使用正斜杠，不得包含 `..`、
  空段或盘符；`--lint` 校验引用是否存在、扩展名、配额与路径形式。
- 变体约定：宿主按 DPI 优先选取 `name@2x.ext` / `name@3x.ext`，按主题选取 `name.dark.ext` / `name.light.ext`（可组合为 `name.dark@2x.ext`），缺失时回退基础文件。

## 4.9 变换、过渡与稳定标识（R2）

- 元素可声明 `key`（同帧内唯一）、`pivot`、`transform` 与 `transition`。变换顺序固定：平移到轴心 → 缩放 → 旋转 → 平移回轴心并叠加位移 → 不透明度。
- 过渡：同一 `key` 的 `transform` 目标值变化且 `transition.ms > 0` 时，宿主在 `ms` 毫秒内从**当前插值位置**过渡到新目标；新帧到达时从当前值重新瞄准。`wrap: 360` 表示旋转按最短路径跨 0°。首帧直接到位，无入场动画。
- 节拍：过渡进行中宿主以 16ms 节拍重绘；全部收敛、窗口隐藏或无可过渡元素时停表；无过渡时回退到 `intervalMs` 轮询并按帧签名跳过绘制。除过渡外，`hit: "none"` 使元素不参与命中与悬停。
- 典型用法（模拟钟）：三根指针各是一个 `image` 元素，`pivot` 设在针轴处，provider 每 250ms 只改 `transform.rotate`，`transition: { ms: 1000, easing: "linear", wrap: 360 }`，即得平滑扫秒；无需新增管道 op。

```jsonc
{ "key": "sec", "type": "image", "asset": "assets/hand_s.png", "x": 0.47, "y": 0.30, "w": 0.06, "h": 0.20, "units": "cell",
  "pivot": { "x": 0.5, "y": 0.9 }, "hit": "none",
  "transform": { "rotate": 27.6 }, "transition": { "ms": 250, "easing": "linear", "wrap": 360 } }
```

## 4.10 矢量图元与序列帧（R3）

- 图元元素：`type` 为 `rect` / `ellipse` / `line` / `polyline` / `arc`；`fill` / `stroke` / `strokeWidth` / `radius` / `points` / `startAngle` / `sweepAngle` / `lineCap`。坐标归一化到元素矩形（`points` 为 0..1），颜色取主题令牌或十六进制；`arc` 为非整圆且声明 `fill` 时按扇形填充。
- 序列帧：`type: "sprite"` + `sprite { asset, frameW, frameH, frameCount, fps, loop, playing }`；图集按帧格切分（`frameW/H <= 0` 时横向等分 / 用全高），宿主按时间与 fps 切帧，隐藏或 `playing: false` 时停在首帧；图片配合 `fit`（contain/cover/stretch）。
- 图元与序列帧同样支持 R2 的变换/过渡/命中字段和 `opacity`。

## 5. 设置与文本

### 5.1 `settings.fields[]`

```jsonc
"settings": {
  "status": "单击切换显示/隐藏 · 拖动排序",  // 设置页状态栏文案（可选）
  "fields": [
    {
      "key": "visibleApps",          // 实例存储键（同一 manifest 内唯一），必填
      "type": "multiSelect",         // toggle | select | multiSelect | number | text | folder | sourcedItems | perfItems，必填
      "label": "显示的应用",          // 必填
      "help": "说明文案",
      "default": "",
      "options": [],                 // select 必填；multiSelect 可与 optionsSource 二选一
      "optionsSource": "media.apps", // 动态选项源：点分标识符，由插件 provider 提供候选
      "valueSuffix": "分钟",         // 值的常驻单位后缀（可选）
      "orderField": "order",         // sourcedItems/perfItems 必填
      "enabledField": "enabled"      // sourcedItems/perfItems 必填
    }
  ]
}
```

- 表单由共享引擎统一渲染（`BuildSettingsFrame`），插件不写 UI 代码。
- `type: "folder"`：显示实例 `folderPath`，点击由宿主弹出更改路径对话框。
- `type: "sourcedItems"` / `"perfItems"`：必须同时声明 `orderField` 与 `enabledField`；每个候选项渲染为一行（`setting:*` 切换显隐、`reorder:<from>:<to>` 拖动排序），候选项由插件 provider 覆写 `BuildSettingsFrame` 追加。
- `optionsSource` 为点分标识符；候选项由插件 provider 覆写 `ResolveOptionSource` 返回，未覆写时运行时为空列表。
- 选择结果保存在实例私有存储 `config/widgets/<widgetId>/<instanceId>.json`，键即 `key`。

### 5.2 `texts` 文案表

插件自有文案（状态词、提示模板、指标名、应用显示名等）由顶层 `texts` 声明，核心只保留结构化 key 与中性兜底。读取用 `WidgetPackageManifest.Text(key, fallback[, args])`，缺键回退 `fallback`。`iconBadges[].textKey` 引用该表。

## 6. 命令命名空间

| 命名空间 / 命令 | 示例 | 处理方 | 说明 |
| --- | --- | --- | --- |
| `back` / `settings` / `openFolder` / `pickFolder` / `shell.pickFolder` | `settings` | 宿主舞台 | 8 区 chrome、设置表单与文件夹选择对话框 |
| `setting:*` | `setting:toggle:showHidden` | 宿主舞台或插件 provider | 设置字段读写 |
| `reorder:<from>:<to>` | `reorder:0:2` | 插件 provider | 设置页拖拽排序 |
| `shell.open:<target>` | `shell.open:ms-settings:network-wifi` | 宿主舞台 | 允许 `https?://`、`ms-settings:`、`explorer.exe` 与已存在本地路径 |
| `media.*` / `timer.*` / `notes.*` | `media.toggle` | 插件 provider | 由声明该命名空间的插件处理 |

> `--lint` 对 `shell.open:` 的 target 做形式校验；未匹配任何处理的命令由 provider 记录 `widget-invoke-unknown` 并返回 `handled=false`。

## 7. 图标与资源（R1b）

- 图标一律是**别名**，语法为 `^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$`；`glyph:XXXX` 与核心内置别名表已删除。别名由运行期图标注册表解析：优先插件清单 `icons`，其次内置图标包 `dp.chrome-icons`，未知别名回退 `chrome.fallback`；lint 只校验别名语法与 `icons` 的映射路径。
- 内置图标包提供（均在 `assets/icons/*.png`，含 `@2x`/`@3x` 变体，单色透明蒙版由宿主按主题着色）：`chrome.back/close/settings/edit/browse/save/calendar/chevronDown/chevronLeft/chevronRight/fallback`，以及 `back`、`chevron`、`chevronLeft`、`chevronRight`、`chevronDown`、`close`、`edit`、`save`、`folder`、`browse`、`calendar`、`settings`、`gear`、`service`、`cpu`、`mem`、`gpu`、`disk`、`net`、`time`、`volume`、`battery`、`perf`、`media`、`play`、`pause`、`playpause`、`prev`、`next`、`copy`、`paste`、`add`、`delete`、`refresh`、`note`。
- 插件自有素材：`icons: { "<alias>": "assets/icons/x.png" }` 或图片元素/序列帧的 `asset` 直接引用 `assets/...`。单包配额：≤128 文件、单文件 ≤8 MB、总量 ≤32 MB。
- 变体：DPI 选 `name@2x.png` / `name@3x.png`，主题选 `name.dark.png` / `name.light.png`（可组合 `name.dark@2x.png`），缺失逐级回退基础文件。
- 图标着色令牌：`text`（主文本）、`muted`（次要）、`accent`（强调）、`error`（错误），图片元素用 `tint` 字段声明；宿主按当前主题色正片叠底。

## 8. 第一方插件示例

### 8.1 `dp.media-control`

```json
"provider": { "kind": "module", "file": "provider.exe" },
"ui": {
  "title": "媒体控制", "icon": "media", "emptyText": "没有正在播放的媒体",
  "showSettingsButton": false,
  "topButtons": [
    { "icon": "prev", "commandId": "media.prev", "tooltip": "上一首" },
    { "icon": "play", "commandId": "media.toggle", "tooltip": "播放 / 暂停" },
    { "icon": "next", "commandId": "media.next", "tooltip": "下一首" }
  ],
  "slots": [
    { "slot": "left", "icon": "chevronLeft", "commandId": "media.cycle:prev", "tooltip": "上一个媒体源" },
    { "slot": "right", "icon": "chevronRight", "commandId": "media.cycle:next", "tooltip": "下一个媒体源" }
  ]
}
```

provider 的 `BuildFrame` 填充黑胶封面与信息/进度元素，按播放态切换 `media.toggle` 图标（`play`/`pause`），并在媒体源不超过 1 个时移除左右切源槽位。

### 8.2 `dp.folder-tray`

```json
"ui": {
  "title": "文件夹", "icon": "folder",
  "emptyText": "此文件夹为空",
  "titleCommandId": "openFolder"
},
"settings": { "fields": [
  { "key": "folderPath", "type": "folder", "label": "更改文件夹路径…" },
  { "key": "showHidden", "type": "toggle", "label": "显示隐藏文件", "default": "false" }
] },
"texts": { "tray.emptyHidden": "此文件夹仅包含隐藏项目" }
```

provider 的 `BuildFrame` 枚举文件夹并按 `showHidden` 过滤隐藏项（跳过全部隐藏项时改用 `texts["tray.emptyHidden"]` 作空态）；条目 `target` 为枚举名，复用宿主作用域管线。

### 8.3 `sample.system-resource`

```json
"ui": {
  "title": "系统资源", "icon": "perf",
  "status": "单击查看详情 · 设置内可排序/开关",
  "emptyText": "系统指标暂不可用",
  "iconBadges": { "gpu": { "icon": "perf", "textKey": "perf.gpu.label" } }
},
"settings": { "fields": [
  { "key": "perfItems", "type": "perfItems", "label": "监控项",
    "orderField": "order", "enabledField": "enabled" }
] }
```

provider 的 `BuildFrame` 由 `PerfPresenter` 输出指标条目，并按 `order`/`enabled` 实例存储键排序与过滤。

## 9. 校验规则（`--lint`）

1. 基础：`id` 格式；`name` 非空；`version` 形如 `x.y.z`；`minCoreAbi ∈ [1, 4]`；`columns ∈ [1,12]`；`rows ∈ [1,16]`；`intervalMs >= 0`；`provider`（可选）`kind ∈ {declarative, native, module}`，非 declarative 时 `file` 为包内相对路径，`minRuntimeVersion` 为三段式。
2. `ui` 必填（`DP111`），按静态帧节点校验：
   - `ui.icon` 合法（`DP201`）；`titleCommandId` 的 `shell.open:` 目标合法（`DP202`）。
   - `items[]`：条目非空（`DP203`）、`icon` 合法（`DP204`）、`commandId` 合法（`DP205`）、`spanCols ∈ [1,12]`（`DP206`）、`spanRows ∈ [1,16]`（`DP207`）、`cellAnchor` 合法（`DP208`）。
   - `items[].elements[]`：元素非空（`DP209`）、`icon` 合法（`DP210`）、`cellAnchor` 合法（`DP211`）、`units ∈ {cell, px}`（`DP212`）、`commandId` 合法（`DP213`）。
   - `slots[]`：槽位非空（`DP214`）、`slot` 为开放槽位（`DP215`）、`icon` 合法（`DP216`）、`commandId` 必填（`DP217`）且目标合法（`DP218`）。
   - `topButtons[]`：最多 5 项（`DP219`）、按钮非空（`DP220`）、`icon` 合法（`DP221`）、`commandId` 必填（`DP222`）且目标合法（`DP223`）。
3. R2/R3 元素校验：`DP511` 变换字段（pivot/scale/opacity 越界）、`DP512` 过渡字段（ms/easing/wrap）、`DP513` key 非法、`DP514` hit 非法、`DP515` 图元字段（颜色/点/宽度/角度/线帽）、`DP516` 序列帧字段（asset/frameCount/fps/frameW/H）；资源引用同样审计是否存在与配额（`DP501`–`DP510`）。
4. `settings`：`key` 非空且唯一；`type ∈ {toggle, select, multiSelect, number, text, folder, sourcedItems, perfItems}`；`label` 非空；`select` 必须有 `options`；`multiSelect` 需 `options` 或 `optionsSource`，`optionsSource` 须为点分标识符；`sourcedItems`/`perfItems` 必须声明 `orderField` 与 `enabledField`。
5. `dialogs`：`id` 合法且唯一；`columns ∈ [1,12]`、`rows ∈ [1,16]`；`elements` 至少一项；逐元素校验 `type`、`col/row >= 0`、`span` 范围与不越出功能格、`bind` 白名单、`list` 必填 `bind`、`button` 必填 `action`、`toggle/input` 需 `key` 或 `bind`、`icon` 合法。`showDialogSpec` 非空时必须指向已声明 id。
6. `--pack` 复用同一套校验；非法清单不落位成包。

## 10. JSON Schema

完整机器可读 schema 见 [`schema/widget-manifest.schema.json`](schema/widget-manifest.schema.json)（JSON Schema Draft 2020-12，`$id` = `widget-manifest-v3.0.json`）。schema 负责结构与枚举约束，跨字段联动与业务规则由 `--lint` 负责。

## 11. 历史与保留机制

- **原语新增机制（v1.2）已废止**：v3.0 不再有 `ui.primitives` 词汇；新增表现力 = 扩展 `WidgetFrame` 字段（只增不改）或由插件 provider 出帧，不再需要四处登记新原语类型。
- **`widget-data/` 缓存目录**（保留）：实例级缓存 `widget-data/<widgetId>/<instanceId>/` 与实例键值存储分离；卸载/禁用实例时由 `--purge-widget` 清理。
- **Canvas 通道**：随能力位删除，内容区只经 `WidgetFrame` 描述。
- **脚本入口**：QuickJS 引擎与 `--host` 子进程已移除；`entry` 字段被忽略。

## 12. 双层模型与声明式对话框

### 12.1 模型

```
cell    = 占用/动画单位：整数格坐标（col, row, spanCols, spanRows → 物理像素），由 WidgetGridLayout 换算
element = 视觉/交互单位：相对「所占格合并矩形」的坐标 + 文本/图标/数值/控件语义
```

- 格坐标只表达占用与合并；元素坐标锚定到所占格合并矩形，随 DPI、桌面图标尺寸、滚动偏移走同一次变换。
- 合并区域 = 自由画布：区域内元素不必按格等分；可紧凑排布（行内容垂直居中、左右对齐）。
- 元素坐标单位 `units`：省略/`""` 逻辑像素随 scale 缩放；`"px"` 物理像素；`"cell"` 合并区域比例 0..1。
- 托盘帧条目与对话框 `dialogs[]` 共用同一模型；宿主只提供画布，不决策插件内容。窗口外壳、WndProc 与生命周期不合并。

### 12.2 `dialogs[]` 字段

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `id` | string | 同一 manifest 内唯一，如 `settings` / `confirm` |
| `title` / `status` | string | 对话框标题与状态栏文案 |
| `columns` / `rows` | int | 功能区格数（`[1,12]` / `[1,16]`） |
| `elements[]` | array | 元素声明（至少一项） |

`elements[]`：`type`（控件枚举）、`col` / `row` / `spanCols` / `spanRows`（格占用）、`x` / `y` / `w` / `h`（相对合并矩形的逻辑像素，`w/h <= 0` 铺满剩余）、`key`（复用 `settings.fields[].key`）、`bind`（数据源）、`action`（点按命令）、`text` / `icon` / `help`。

### 12.3 控件、绑定源与动作

| `type` | 绘制 | 必需字段 |
| --- | --- | --- |
| `text` | 单行文本 | — |
| `list` | 圆角列表 + 选中/悬停行 + 滚动 | `bind` |
| `button` | 圆角按钮 + 悬停反馈 | `action` |
| `input` | 圆角输入框 | `key` 或 `bind` |
| `toggle` | 轨道 + 滑块 | `key` 或 `bind` |
| `progress` | 轨道 + 填充 | — |
| `image` | 圆角占位 + 图标字形 | — |

`bind` 白名单：`media.sessions`、`selectedApp`、`folderPath`、`showHidden`、`perf.items`。按钮统一为普通按钮效果；外延动作（取消/确定）由宿主 chrome 提供。

### 12.4 官方插件接入

- `dp.folder-tray` 的 `dialogs["settings"]`（4×3）声明设置页字段顺序与状态栏文案，`showDialogSpec: "settings"`。
- `dp.media-control` 不声明对话框：`ui.showSettingsButton: false`。
- 组件管理（宿主编辑器）不声明化。

## 13. 元素级命令与设置入口

- `elements[].commandId` 非空表示元素可交互：命中回传命令，悬停高光只画在声明交互的元素上；元素按声明顺序绘制、命中逆序（最上层优先），未命中任何元素时回退条目自身 `commandId`。
- `ui.showSettingsButton`（可选，默认 `true`）控制区 7 左下角设置入口是否绘制与响应；无设置项的插件声明 `false` 隐藏。

## 附录 A · provider 契约

宿主只保留舞台与冻结契约；业务能力实现全部下放插件包，官方插件与第三方同构、走同一加载路径。

```csharp
internal interface IWidgetProvider
{
    string Kind { get; }                       // "declarative" | "native" | "module"
    WidgetFrame GetFrame(ProviderContext ctx); // 画面：返回同一张帧模型
    WidgetResult Invoke(string command);       // 交互
}
```

`IWidgetComponent` 是该契约在宿主内的薄适配层；`WidgetFrame` / `WidgetCommand` / `WidgetResult` / `WidgetEffect`（ABI v4 字段）只增不改。管道 op 只有 `init` / `frame` / `invoke` / `shutdown` 四个：周期工作放 `frame`，配置读写走 `ConfigPaths`。

### 自带 provider 声明与加载路径

```json
"provider": { "kind": "native", "file": "provider.exe" }
```

- `kind`：`declarative` / 省略（由 `provider-host.exe --module @declarative` 的通用声明式引擎按清单出帧）| `native`（包内自带独立进程实现）| `module`（由共享底座 `provider-host.exe --module <id>` 指派，包内不解包 `provider.exe`）；
- `file`：包内实现文件相对路径，`native`/`module` 必填；`--pack` 与 `manifest.json` 一并打进 zip；
- `minRuntimeVersion`（可选，三段式 `x.y.z`）：最低 provider-host 运行时版本，不足时明确报错拒绝加载；
- 进程外桥：命名管道 + 4 字节小端长度前缀 UTF-8 JSON（`init`/`frame`/`invoke`/`shutdown`），`IWidgetProvider` 方法逐帧转发，舞台级效果经响应回传；
- 通用二进制附件：`frame` 响应可附带 `attachments[]`，宿主按内容键存入内存附件库（如内存封面），不含业务语义；
- 共享声明式引擎 `DeclarativeFrameEngine` 位于 ProviderSdk：`GetFrame` 默认返回 `manifest.ui` 克隆帧；插件 provider 重写 `BuildFrame` 改写帧、重写 `BuildSettingsFrame` 追加扩展设置行、重写 `Invoke` 处理交互。

四条铁律：① 宿主核心与契约文档不出现任何具体业务能力名；② 官方插件不享有内核特权，与第三方同从 `widgets/` 加载；③ 新增功能 = 改插件或写新插件，不改宿主；④ 接口只增不改，开放分发、无审核、无审计、无 consent 门控，仅保留 `--lint` 规范校验。

## 14. 设置页标签组（`tab` 声明）

- 托盘右键菜单「设置」打开宿主的设置对话框（`DialogMode.Settings`，8×3 格）；对话框收集 `tab = "config"` 的插件，按 `id` 字典序在底部外延区（区 6）并排显示为标签页，标签文本取 `name`。
- **发现范围（`WidgetRegistry.DiscoverSettingsTab`）**：`widget/builtin/` 下的内置页面包（目录 `manifest.json` 或 `.zip`，`kind = "settings"` 或声明 `tab`）＋ `widget/packages/` 中 `manifest.tab` 非空的已安装插件；同 id 以 `widget/builtin` 优先。内置页不进入组件管理列表。
- **懒加载**：只有首次点击某个标签时才为该插件创建 provider 进程（`module`/`declarative` 走 `provider-host.exe`，`native` 走包内 `provider.exe`，同一管道契约）；切到别的标签后进程保留，关闭对话框时统一释放；不预启动任何页面进程。
- **帧**：标签内容就是该插件帧（8×3 格），与托盘组件同一管线（`WidgetSceneBuilder` → `WidgetRenderer`）；`title` / `icon` 在设置对话框内不绘制（区 6 由标签组占据）；图片元素既可用包内 `asset`，也可用随帧附件 `key`（`IProviderAttachments`，如主题预览缩略图）。
- **输入转发**：点击元素命令原样回传当前 provider；滚轮 / 滚动条拖动 / 键盘以 `PageCommands` 命令 + `PageCommandArgs` JSON 下发（`@wheel` / `@scroll` / `@key` / `@dblclick` / `@activate`）；切换到某标签时下发一次 `@activate`，供插件重新扫描数据源（如主题管理重扫 `theme/`）。左右方向键切换标签页。
- **数据与动作**：宿主服务快照（应用版本、主题模式、舞台度量、组件与实例、主题包）经 `ProviderContext.hostState`（`PageHostState` JSON）随帧下发；插件以 `ProviderEffect`（`PageEffects.*`：`widgets.toggle` / `widgets.addInstance` / `widgets.closeInstance` / `widgets.startInstance` / `widgets.clearInstance` / `theme.select` / `theme.rescan`）请求宿主动作，由宿主 `PageServices.DispatchEffect` 分发并刷新快照。
- **内置设置插件**：`widget/builtin/dp.page.widgets`（组件管理）、`dp.page.theme`（主题管理）、`dp.page.about`（关于），manifest `kind = "settings"`、`tab = "config"`、`provider.kind = "module"`、`minRuntimeVersion = "1.1.0"`，provider 模块在 `ProviderHost/Modules/Pages/`。
- **构建/校验**：`tab` 非空时须符合 `[a-z0-9][a-z0-9._-]{0,63}`（`DP114`）；`provider-host` 运行时版本 1.1.0。诊断：`DesktopPallet.exe --list-widgets` 会在 `host.log` 写出 `settings-tabs:` 发现结果。
