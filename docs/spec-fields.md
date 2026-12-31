# manifest 字段速查

> 本文件由 `tools/SpecCheck --write` 根据 `docs/schema/widget-manifest.schema.json` 生成，请勿手改。
> 语义与示例见 `docs/plugin-spec-v1.md`；错误码见 `docs/errors.md`。

## 顶层字段

| 字段 | 类型 | 必填 | 约束 | 说明 |
| ---- | ---- | ---- | ---- | ---- |
| `texts` | object | 否 |  | 规范 v2.2 增量：插件声明式文案表（状态词、模板与应用显示名），核心只保留结构化 key 与中性兜底；值支持 {var} 占位符 |
| `id` | string | 是 | pattern `^[A-Za-z0-9][A-Za-z0-9._-]*$` | 组件唯一 id，例如 dp.media-control |
| `name` | string | 是 | minLength 1 |  |
| `description` | string | 否 |  |  |
| `author` | string | 否 |  |  |
| `version` | string | 是 | pattern `^\d+\.\d+(\.\d+)?([-+][0-9A-Za-z.-]+)?$` |  |
| `kind` | string | 否 |  | 旧版内置映射键（folder-tray / media-control 等） |
| `icon` | iconAlias | 否 |  |  |
| `entry` | const "" | 否 | = "" | 规范 v2.0 仅支持声明式插件：entry 必须为空或省略；非空将被 --lint 拒绝 |
| `minCoreAbi` | integer | 是 | min 1；max 4 |  |
| `provider` | object | 否 |  | widget-evo / EV-20：插件自带 provider 声明；省略走默认声明式路径，官方与第三方同构 |
| `capabilities` | integer | 是 | min 0；max 32767 | 能力位：Render=1, Interact=2, Timer=4, DesktopMetrics=8, LocalStorage=16, Theme=32, Canvas=64, Network=128, System=256, Performance=512, File=1024, Shell=2048, FileOps=4096, Media=8192 |
| `columns` | integer | 是 | min 1；max 12 |  |
| `rows` | integer | 是 | min 1；max 16 |  |
| `intervalMs` | integer | 否 | min 0 |  |
| `isolation` | enum | 否 | 取值：appcontainer / sandbox / strict / inproc | 历史兼容字段；v3+ 组件统一由宿主声明式引擎渲染（declarative-host） |
| `ui` | ui | 是 |  |  |
| `settings` | settings | 否 |  |  |
| `zones` | zones | 否 |  |  |
| `dialogs` | array<dialog> | 否 |  | 声明式对话框（规范 v2.1）：cells + elements 双层语义 |
| `showDialogSpec` | string | 否 |  | 默认对话框 id，须指向 dialogs[].id（由 --lint 校验） |

## `ui`

| 字段 | 类型 | 必填 | 约束 | 说明 |
| ---- | ---- | ---- | ---- | ---- |
| `title` | string |  |  | 默认标题；为空时取 manifest.name（有实例时宿主优先实例显示名） |
| `icon` | iconAlias |  |  |  |
| `emptyText` | string |  |  |  |
| `emptyTextHidden` | string |  |  | v1.3：全部条目被隐藏过滤跳过时的占位文案；为空回退 emptyText |
| `titleCommand` | string |  |  | 点击标题栏回传给插件 provider 的通用命令 id（框架中立）；以 shell.open: 开头时目标须为已存在的本地绝对路径或受支持的 URI |
| `showSettingsButton` | boolean |  |  | v2.5：区 7 左下角设置入口是否显示（默认 true）；无设置项时声明 false 隐藏 |
| `primitives` | array<primitive> |  |  |  |
| `status` | string |  |  | v2.0：常态帧默认状态栏文案（可选）；单击指标条目时会短暂显示该项详情 |
| `iconBadges` | object |  |  | v2.2：图标内嵌角标声明（键为图标别名），宿主按表渲染，不内置插件专属图标逻辑 |
| `animations` | object |  |  | v2.3：动画声明容器（保留字段）。具体动画由原语/条目上的 anim 声明（type + speed + running），宿主只做通用几何变换。 |

## `primitive`

| 字段 | 类型 | 必填 | 约束 | 说明 |
| ---- | ---- | ---- | ---- | ---- |
| `type` | enum |  | 取值：items / media / media-control / button / value / progress / text |  |
| `source` | enum |  | 取值：fs / sourced / perf / media / static |  |
| `text` | string |  |  |  |
| `icon` | iconAlias |  |  |  |
| `tooltip` | string |  |  |  |
| `command` | string |  |  |  |
| `field` | string |  |  |  |
| `unit` | string |  |  |  |
| `action` | enum |  | 取值：open |  |
| `hiddenField` | string |  | minLength 1 | v1.3：items.source=fs 的隐藏过滤开关键，引用 settings.fields[] 中 type=toggle 的 key |
| `value` | number |  |  |  |
| `spanCols` | spanCols |  |  |  |
| `spanRows` | spanRows |  |  |  |
| `cellAnchor` | cellAnchor |  |  |  |
| `items` | array<declarativeItem> |  |  |  |
| `orderField` | string |  | minLength 1 | v2.0：items.source=perf 的排序存储键（实例存储中保存指标 id JSON 数组） |
| `enabledField` | string |  | minLength 1 | v2.0：items.source=perf 的显隐存储键（实例存储中保存 {指标id:bool} 对象，false 隐藏） |
| `anim` | anim |  |  |  |
| `elements` | array<frameElement> |  |  |  |
| `overlay` | array<primitiveOverlay> |  |  | v2.5：叠加在原语产出条目之上的通用浮层元素（相对合并矩形定位） |

## `declarativeItem`

| 字段 | 类型 | 必填 | 约束 | 说明 |
| ---- | ---- | ---- | ---- | ---- |
| `text` | string |  |  |  |
| `subText` | string |  |  |  |
| `icon` | iconAlias |  |  |  |
| `value` | number |  |  |  |
| `commandId` | string |  |  |  |
| `tooltip` | string |  |  |  |
| `spanCols` | spanCols |  |  |  |
| `spanRows` | spanRows |  |  |  |
| `cellAnchor` | cellAnchor |  |  |  |
| `anim` | anim |  |  |  |
| `elements` | array<frameElement> |  |  |  |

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

## `zones`

| 字段 | 类型 | 必填 | 约束 | 说明 |
| ---- | ---- | ---- | ---- | ---- |
| `top` | zoneSlot |  |  |  |
| `bottomRight` | zoneSlot |  |  |  |
| `left` | zoneSlot |  |  |  |
| `right` | zoneSlot |  |  |  |

## `zoneSlot`

| 字段 | 类型 | 必填 | 约束 | 说明 |
| ---- | ---- | ---- | ---- | ---- |
| `icon` | iconAlias |  |  |  |
| `commandId` | string |  | minLength 1 |  |
| `tooltip` | string |  |  |  |
| `buttons` | array<zoneButton> |  |  | 外延区按钮组（v1.2 泛化到 top / bottomRight / left）：按列表顺序水平居中固定在上外延带顶部中央；宿主当前仅渲染 top 区按钮组，非 top 区按兼容约束退化为单槽位 |

## `zoneButton`

| 字段 | 类型 | 必填 | 约束 | 说明 |
| ---- | ---- | ---- | ---- | ---- |
| `icon` | iconAlias |  |  |  |
| `commandId` | string |  | minLength 1 |  |
| `tooltip` | string |  |  |  |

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

## `anim`

v2.3：元素级动画声明。宿主只按 type 套用通用几何变换（rotate 绕中心旋转、marquee 横向循环、pulse 呼吸），不含插件专属语义。

| 字段 | 类型 | 必填 | 约束 | 说明 |
| ---- | ---- | ---- | ---- | ---- |
| `type` | enum |  | 取值：rotate / marquee / pulse |  |
| `speed` | number |  |  | 每拍推进量：rotate 为度（默认 0.6），marquee/pulse 为相位 0..1（默认 1/240） |
| `running` | boolean |  |  | 是否运行；false 时相位冻结（组件按自身状态给出） |

## `frameElement`

v2.3：元素层声明（相对条目所占合并矩形）。units=cell 时为 0..1 分数；否则为逻辑像素随 scale 缩放。w/h <= 0 表示占满剩余。

| 字段 | 类型 | 必填 | 约束 | 说明 |
| ---- | ---- | ---- | ---- | ---- |
| `units` | enum |  | 取值：px / cell | 坐标单位：px（默认，逻辑像素）或 cell（合并矩形分数 0..1） |
| `col` | integer |  | min 0 | v2.4：元素相对条目合并矩形的列偏移（单元格） |
| `row` | integer |  | min 0 | v2.4：元素相对条目合并矩形的行偏移（单元格） |
| `spanCols` | integer |  | min 1；max 12 | v2.4：元素占据的列数（单元格） |
| `spanRows` | integer |  | min 1；max 16 | v2.4：元素占据的行数（单元格） |
| `commandId` | string |  |  | v2.4：元素级交互声明；非空表示该元素可交互（命中回传此命令 id，悬停高光只落在声明交互的元素上） |
| `x` | number |  |  |  |
| `y` | number |  |  |  |
| `w` | number |  |  |  |
| `h` | number |  |  |  |
| `text` | string |  |  |  |
| `subText` | string |  |  |  |
| `icon` | iconAlias |  |  |  |
| `value` | number |  |  |  |
| `anim` | anim |  |  |  |
| `iconOnly` | boolean |  |  | v2.5：仅绘制图标、不继承条目文本/副文本/数值 |
| `cellAnchor` | cellAnchor |  |  |  |

## `primitiveOverlay`

v2.5：原语浮层元素（units=cell 时 x/y/w/h 为 0..1 分数，否则为逻辑像素）

| 字段 | 类型 | 必填 | 约束 | 说明 |
| ---- | ---- | ---- | ---- | ---- |
| `icon` | iconAlias |  |  |  |
| `text` | string |  |  |  |
| `commandId` | string |  |  | 非空表示该浮层元素可交互，命中回传此命令 id |
| `cellAnchor` | cellAnchor |  |  |  |
| `units` | enum |  | 取值：cell / px |  |
| `x` | number |  |  |  |
| `y` | number |  |  |  |
| `w` | number |  |  |  |
| `h` | number |  |  |  |

