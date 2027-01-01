# manifest 字段速查

> 本文件由 `tools/SpecCheck --write` 根据 `docs/schema/widget-manifest.schema.json` 生成，请勿手改。
> 语义与示例见 `docs/plugin-spec-v1.md`；错误码见 `docs/errors.md`。

## 顶层字段

| 字段 | 类型 | 必填 | 约束 | 说明 |
| ---- | ---- | ---- | ---- | ---- |
| `texts` | object | 否 |  | 规范 v2.2 增量：插件声明式文案表（状态词、模板与应用显示名），核心只保留结构化 key 与中性兜底；值支持 {var} 占位符 |
| `icons` | object | 否 |  | R1 增量：图标别名表（别名 → 包内 assets/ 图片路径）；插件可声明自有别名，内置图标包同样以此提供通用图标 |
| `id` | string | 是 | pattern `^[A-Za-z0-9][A-Za-z0-9._-]*$` | 组件唯一 id，例如 dp.media-control |
| `name` | string | 是 | minLength 1 |  |
| `description` | string | 否 |  |  |
| `author` | string | 否 |  |  |
| `version` | string | 是 | pattern `^\d+\.\d+(\.\d+)?([-+][0-9A-Za-z.-]+)?$` |  |
| `kind` | string | 否 |  | 旧版内置映射键（folder-tray / media-control 等） |
| `icon` | iconAlias | 否 |  |  |
| `minCoreAbi` | integer | 是 | min 1；max 4 |  |
| `provider` | object | 否 |  | widget-evo / EV-20：插件自带 provider 声明；省略走默认声明式路径，官方与第三方同构 |
| `columns` | integer | 是 | min 1；max 12 |  |
| `rows` | integer | 是 | min 1；max 16 |  |
| `intervalMs` | integer | 否 | min 0 |  |
| `ui` | ui | 是 |  |  |
| `settings` | settings | 否 |  |  |
| `dialogs` | array<dialog> | 否 |  | 声明式对话框（规范 v2.1）：cells + elements 双层语义 |
| `showDialogSpec` | string | 否 |  | 默认对话框 id，须指向 dialogs[].id（由 --lint 校验） |

## `settings`

| 字段 | 类型 | 必填 | 约束 | 说明 |
| ---- | ---- | ---- | ---- | ---- |
| `fields` | array<settingField> |  |  |  |
| `status` | string |  |  | v2.0：设置页状态栏文案（可选） |

## `settingField`

| 字段 | 类型 | 必填 | 约束 | 说明 |
| ---- | ---- | ---- | ---- | ---- |
| `key` | string |  | minLength 1 |  |
| `type` | enum |  | 取值：toggle / select / multiSelect / number / text / folder / sourcedItems / perfItems |  |
| `label` | string |  | minLength 1 |  |
| `help` | string |  |  |  |
| `default` | string |  |  |  |
| `options` | array<string> |  |  |  |
| `optionsSource` | string |  | pattern `^[A-Za-z][A-Za-z0-9]*(\.[A-Za-z0-9]+)*$` | 选项源标识（点分标识符，如 media.apps）；由插件 provider 提供候选项，未知源运行时返回空列表 |
| `valueSuffix` | string |  |  | v2.1：值的常驻单位后缀（如「分钟」），宿主拼接在数值字段之后显示，选项值保持纯数值 |
| `orderField` | string |  | minLength 1 | v2.0：perfItems 对应的排序存储键 |
| `enabledField` | string |  | minLength 1 | v2.0：perfItems 对应的显隐存储键 |

## `dialog`

| 字段 | 类型 | 必填 | 约束 | 说明 |
| ---- | ---- | ---- | ---- | ---- |
| `id` | string |  | pattern `^[A-Za-z0-9][A-Za-z0-9._-]*$` |  |
| `title` | string |  |  |  |
| `status` | string |  |  |  |
| `columns` | integer |  | min 1；max 12 |  |
| `rows` | integer |  | min 1；max 16 |  |
| `elements` | array<dialogElement> |  |  |  |

## `dialogElement`

| 字段 | 类型 | 必填 | 约束 | 说明 |
| ---- | ---- | ---- | ---- | ---- |
| `type` | enum |  | 取值：text / list / button / input / toggle / progress / image |  |
| `col` | integer |  | min 0 |  |
| `row` | integer |  | min 0 |  |
| `spanCols` | integer |  | min 1；max 12 |  |
| `spanRows` | integer |  | min 1；max 16 |  |
| `key` | string |  |  |  |
| `bind` | enum |  | 取值： / media.sessions / selectedApp / folderPath / showHidden / perf.items |  |
| `action` | string |  |  |  |
| `text` | string |  |  |  |
| `help` | string |  |  |  |
| `icon` | iconAlias |  |  |  |
| `x` | number |  |  |  |
| `y` | number |  |  |  |
| `w` | number |  |  |  |
| `h` | number |  |  |  |

## `ui`

静态基础帧（v3.0）：与运行期 WidgetFrame 同型。宿主原样克隆为首帧；自带 provider 的插件在 BuildFrame 中改写。字段与 WidgetFrame 一一对应。

| 字段 | 类型 | 必填 | 约束 | 说明 |
| ---- | ---- | ---- | ---- | ---- |
| `title` | string |  |  | 默认标题；为空取 manifest.name；实例有显示名时优先实例显示名 |
| `icon` | iconAlias / const "" |  |  |  |
| `status` | string |  |  | 状态栏文案（可选） |
| `emptyText` | string |  |  | 空列表占位文案（可选） |
| `titleCommandId` | string |  |  | 点击标题栏回传的命令 id（框架中立）；shell.open: 目标须合法 |
| `showSettingsButton` | boolean |  |  | 区 7 左下角设置入口是否显示（默认 true） |
| `settingsButtonIcon` | string |  |  | 左下角入口的图标覆盖 |
| `settingsButtonCommandId` | string |  |  | 左下角入口的命令覆盖 |
| `settingsButtonInteractive` | boolean |  |  | 左下角入口是否参与命中（默认 true） |
| `scrollMode` | string |  |  | 滚动模式：空 / content / none |
| `contentHeight` | number |  |  | 可滚动内容总高（物理像素，0 由宿主自然排布） |
| `fontScale` | fontScale |  |  |  |
| `scrollbars` | array<scrollbar> |  |  |  |
| `extensionButtons` | array<extensionButton> |  |  |  |
| `items` | array<frameItem> |  |  |  |
| `slots` | array<frameSlot> |  |  |  |
| `topButtons` | array<frameSlot> |  |  |  |
| `iconBadges` | object |  |  | 图标内嵌角标（键为图标别名） |
| `sequence` | integer |  |  | 帧序号：运行期由宿主分配，清单中忽略 |

## `frameItem`

内容区条目（WidgetFrameItem）：图标 + 主文本 + 副文本 + 可选数值/元素层。

| 字段 | 类型 | 必填 | 约束 | 说明 |
| ---- | ---- | ---- | ---- | ---- |
| `text` | string |  |  |  |
| `subText` | string |  |  |  |
| `valueSuffix` | string |  |  | 数值常驻单位后缀（与 SubText 同行显示） |
| `icon` | iconAlias / const "" |  |  |  |
| `value` | number |  |  | 0..1 进度；-1 不显示进度条 |
| `commandId` | string |  |  | 点击回传的命令 id |
| `tooltip` | string |  |  |  |
| `target` | string |  |  | 作用域内条目引用（真实路径映射，用于图标/Shell 菜单/拖放） |
| `action` | string |  |  | 声明式双击动作（open） |
| `spanCols` | spanCols |  |  |  |
| `spanRows` | spanRows |  |  |  |
| `gridCol` | integer |  | min -1 | 显式格位列（0 基）；-1 由宿主行优先装箱 |
| `gridRow` | integer |  | min -1 | 显式格位行（0 基）；-1 由宿主行优先装箱 |
| `coverPath` | string |  |  | 封面缓存文件路径（统一图标管线加载） |
| `anim` | animDef |  |  |  |
| `cellAnchor` | cellAnchor / const "" |  |  |  |
| `elements` | array<frameElement> |  |  |  |

## `frameElement`

条目内元素层（WidgetFrameElement）：相对合并矩形的坐标/单元格偏移；w/h <= 0 表示占满剩余。

| 字段 | 类型 | 必填 | 约束 | 说明 |
| ---- | ---- | ---- | ---- | ---- |
| `text` | string |  |  |  |
| `subText` | string |  |  |  |
| `icon` | iconAlias / const "" |  |  |  |
| `value` | number |  |  | 0..1 进度；-1 不显示 |
| `anim` | animDef |  |  |  |
| `col` | integer |  | min 0 | 相对条目合并矩形的列偏移 |
| `row` | integer |  | min 0 | 相对条目合并矩形的行偏移 |
| `spanCols` | integer |  | min 1；max 12 |  |
| `spanRows` | integer |  | min 1；max 16 |  |
| `commandId` | string |  |  | 非空表示可交互：命中回传该命令并绘制悬停高光 |
| `units` | enum |  | 取值： / px / cell | 坐标单位：空/px 逻辑像素；cell 为合并矩形分数 0..1 |
| `x` | number |  |  |  |
| `y` | number |  |  |  |
| `w` | number |  |  |  |
| `h` | number |  |  |  |
| `iconOnly` | boolean |  |  | 仅绘制图标，不继承条目文本/副文本/数值 |
| `cellAnchor` | cellAnchor / const "" |  |  |  |
| `contentWidthRatio` | number |  |  | 内容框占自身矩形宽度比例（0..1，默认 1） |
| `fontScale` | number |  |  | 元素文本字号比例（默认 1） |
| `listRowHeight` | number |  |  | 清单行固定高度（字号倍数，0 不启用） |
| `textOverflow` | string |  |  | 清单行溢出策略：空/grow 撑高；ellipsis 固定行高省略 |
| `textStyles` | array<textStyle> |  |  |  |
| `block` | string |  |  | 通用块级语义（paragraph/heading/list/quote/code/rule/task） |
| `level` | integer |  | min 0 | 块级层级（0 基） |
| `control` | string |  |  | 通用控件语义：toggle/button/status/radio/input/date/label/dropdown |
| `options` | array<string> |  |  | dropdown 候选项 |
| `valueSuffix` | string |  |  | 值字段常驻后缀 |
| `type` | enum |  | 取值： / auto / image | 元素视觉类型（R1）：空/auto 为原有语义元素；image 为图片元素（声明 asset 时缺省亦按 image 解释） |
| `asset` | string |  | pattern `^assets/` | 图片元素引用的包内图片资源相对路径（R1，如 assets/face.png） |
| `fit` | enum |  | 取值： / contain / cover / stretch | 图片适配方式（R1）：contain 等比完整可见（默认）/ cover 等比裁切填满 / stretch 拉伸填满 |
| `tint` | enum |  | 取值： / text / muted / accent / error | 图片着色令牌（R1）：按宿主主题语义色对图片做正片叠底着色，随主题切换重新取图 |
| `opacity` | number |  | min 0；max 1；默认 1 | 元素不透明度（R1，0..1，默认 1） |

## `frameSlot`

外延槽位/顶中按钮（WidgetFrameSlot）：宿主统一绘制、命中与提示。

| 字段 | 类型 | 必填 | 约束 | 说明 |
| ---- | ---- | ---- | ---- | ---- |
| `slot` | enum |  | 取值：topLeft / top / bottomRight / left / right | 槽位名（8 区模型开放位） |
| `icon` | iconAlias / const "" |  |  |  |
| `commandId` | string |  |  | 点击回传的命令 id |
| `tooltip` | string |  |  |  |

## `fontScale`

功能区预览字号调节声明（WidgetFontScaleSpec）。

| 字段 | 类型 | 必填 | 约束 | 说明 |
| ---- | ---- | ---- | ---- | ---- |
| `value` | number |  |  |  |
| `default` | number |  |  |  |
| `min` | number |  |  |  |
| `max` | number |  |  |  |
| `commandId` | string |  |  |  |
| `icon` | string |  |  |  |
| `tooltip` | string |  |  |  |
| `label` | string |  |  |  |

## `scrollbar`

纵向滚动条声明（WidgetFrameScrollbar）：几何由声明者给出，外观与命中由宿主统一处理。

| 字段 | 类型 | 必填 | 约束 | 说明 |
| ---- | ---- | ---- | ---- | ---- |
| `id` | string |  |  |  |
| `x` | number |  |  |  |
| `y` | number |  |  |  |
| `width` | number |  |  |  |
| `height` | number |  |  |  |
| `thumbLength` | number |  |  |  |
| `value` | number |  |  |  |

## `extensionButton`

左外延区按行按钮声明（WidgetFrameExtensionButton）。

| 字段 | 类型 | 必填 | 约束 | 说明 |
| ---- | ---- | ---- | ---- | ---- |
| `slot` | string |  |  | 外延区键（当前 left） |
| `row` | integer |  |  | 0 基行号（含滚动行对齐）；-1 用 anchorY |
| `anchorY` | number |  |  | 行中心 Y（物理像素） |
| `icon` | iconAlias / const "" |  |  |  |
| `commandId` | string |  |  |  |
| `tooltip` | string |  |  |  |
| `tone` | string |  |  | 外观色调：空中性 / danger |

## `animDef`

元素/条目动画声明（WidgetAnimDef）：宿主只按 type 套通用变换（rotate/marquee/pulse）。

| 字段 | 类型 | 必填 | 约束 | 说明 |
| ---- | ---- | ---- | ---- | ---- |
| `type` | enum |  | 取值：rotate / marquee / pulse |  |
| `speed` | number |  |  | 每拍推进量（rotate 度，其余相位） |
| `running` | boolean |  |  | 是否运行；false 相位冻结 |

## `textStyle`

行内样式段（WidgetTextStyle）：按字符区间应用通用字号/字形。

| 字段 | 类型 | 必填 | 约束 | 说明 |
| ---- | ---- | ---- | ---- | ---- |
| `start` | integer |  | min 0 |  |
| `length` | integer |  | min 0 |  |
| `fontScale` | number |  |  |  |
| `bold` | boolean |  |  |  |
| `italic` | boolean |  |  |  |
| `code` | boolean |  |  |  |
| `strike` | boolean |  |  |  |

## `iconBadge`

图标内嵌角标（WidgetIconBadgeSpec）。

| 字段 | 类型 | 必填 | 约束 | 说明 |
| ---- | ---- | ---- | ---- | ---- |
| `glyph` | string |  |  | Segoe MDL2 十六进制码点（如 E950 或 glyph:E950） |
| `textKey` | string |  |  | 角标文字在 texts 中的键 |
| `text` | string |  |  | 直接文本 |

