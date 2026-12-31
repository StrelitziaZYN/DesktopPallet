# DesktopPallet 官方插件规范 v2.1

> 适用版本：core ABI v4（DesktopPallet V0.3.0 起）。演进：v1.1 新增 `media-control` 原语与 `zones.top.buttons` 按钮组；v1.2 增补 §11 后续机制；v1.3 新增 `ui.titleCommand` / `ui.emptyTextHidden` / `items.hiddenField` / `settings.fields[].type="folder"`；**v2.0 为破坏性版本：插件仅支持纯声明式（`ui` 必填、`entry` 必须为空），脚本入口（QuickJS）已从核心移除**；**v2.1 只增不改：单元格 / 元素双层模型、`dialogs[]` 声明式对话框与 `showDialogSpec`（§12）**。

> 规范由 `DesktopPallet.Core.Widgets.WidgetSpec`（模型 + 校验器）实现，`DesktopPallet.exe --lint` 与组件加载期共用同一套规则；  
> JSON Schema 见 [`docs/schema/widget-manifest.schema.json`](schema/widget-manifest.schema.json)（`$id: widget-manifest-v2.json`）。

## 1. 设计取向

1. **声明式 + 自带 provider**：插件在 `manifest.json` 里声明 `ui` / `settings` / `zones`；宿主把声明编译为 display-list 帧并用统一渲染器绘制。旧脚本入口（`entry`）已移除，`entry` 必须为 `""`（或省略）。数据来源类能力（文件投影、媒体会话、性能指标等）由插件**自带的 provider** 实现（`manifest.provider`：`native` 独立进程 + IPC 桥，`declarative` 走进程内通用声明式引擎）；宿主只保留舞台与冻结契约，不内置任何具体能力。
2. **官方插件与第三方同构**：内建三插件与第三方插件一样从 `widgets/` 加载、实现全部随包分发（`provider.exe` 打进 zip），没有「内建」特权分支；「新增功能 = 改插件或写新插件，不改宿主」。
3. **`capabilities` 仅作能力预览**：`capabilities` 位掩码保留为组件管理里展示「该插件涉及的功能/能力」的预览字段（`WidgetCapabilityPolicy.Describe`），**不做运行时门控**，也不再要求显式声明才授予；`--lint` 不再做能力位联动报错。未知能力位在管理中按十六进制显示，不报错。
4. **规范版本**：v1.x 只增不改；v2.0 移除脚本入口属破坏性变更，已另开 v2 文档（本文件）；v2.5（widget-evo）为 provider 化增量：`provider` 字段、`capabilities` 降级为预览、通用 `shell.open` 开放 `provider` 进程桥接。

## 2. 包格式

```
media-control.zip
└── manifest.json      # 唯一必需且唯一的入口文件：清单 + 声明式 UI
```

- 组件包内只读取 `manifest.json`（`--pack` 会忽略目录中的其它文件，如遗留的 `widget.js`）；`assets/` 等附加文件不再被脚本入口引用。
- 打包：`DesktopPallet.exe --pack --dir <发布目录> --out <x.zip> [--id … --name … --version … --kind … --caps … --columns … --rows … --interval … --min-abi …]`；`--dir` 含 `manifest.json` 时以清单为准并先执行 lint。`--entry` 参数已移除。
- 校验：`DesktopPallet.exe --lint <manifest.json | 插件目录 | .zip>`，通过输出 `lint ok: …`，否则逐条列出错误并返回非零退出码。
- 不做签名/信任校验：`widgets/` 目录即授权（开放分发，无审核/无审计/无 consent 门控）；运行期由契约与 `--lint` 形式校验约束行为，`capabilities` 仅作能力预览。
- provider 声明（可选）：`"provider": { "kind": "native", "file": "provider.exe" }`；`--pack` 把实现文件与 `manifest.json` 一并打进 zip，宿主解包到 `<Root>/providers/<safeId>/` 后按需启动。

## 3. manifest.json 字段

| 字段 | 类型 | 必填 | 说明 |
| --- | --- | --- | --- |
| `id` | string | 是 | `^[A-Za-z0-9][A-Za-z0-9._-]*$`，如 `dp.media-control` |
| `name` | string | 是 | 显示名 |
| `description` | string | 否 | 一句话说明（组件管理列表展示） |
| `author` | string | 否 | 作者 / 来源 |
| `version` | string | 是 | `x.y.z`（可带 `-pre` / `+build`） |
| `kind` | string | 否 | 旧版内置映射键（如 `folder-tray` / `media-control`）；新插件可省略，使用 `id` |
| `icon` | string | 否 | 标题图标别名（见 §7） |
| `entry` | string | 否 | **必须为空串（或省略）**；保留字段仅用于识别旧脚本包，非空时 `--lint` 报错「本版本核心不支持脚本入口」 |
| `minCoreAbi` | int | 是 | 最低 ABI；v1 规范与 `media` 能力要求 `>= 4`，取值 `[1, 4]` |
| `capabilities` | int(位掩码) | 是 | 能力预览位（§6）：仅用于组件管理展示涉及的功能/能力，**不做运行时门控** |
| `columns` / `rows` | int | 是 | 建议初始尺寸（格）：`columns ∈ [1,12]`，`rows ∈ [1,16]` |
| `intervalMs` | int | 否 | 刷新间隔毫秒（`>= 0`） |
| `ui` | object | 是 | 声明式 UI（§4）；v2.0 起必填 |
| `settings` | object | 否 | 设置表单 schema（§5），界面由宿主统一渲染 |
| `zones` | object | 否 | 插件开放区槽位声明（§5.2） |
| `dialogs` | array | 否 | 声明式对话框（v2.1，§12）：与托盘共用「格 + 元素」双层语义 |
| `showDialogSpec` | string | 否 | 默认对话框 id（v2.1），须指向 `dialogs[].id`；由 `--lint` 校验 |

> `isolation` 为历史兼容字段（v2 原生 DLL 沙箱）；v3/v4 曾有脚本宿主，v2.0 起脚本引擎与 `--host` 进程已从核心移除，组件一律由宿主进程内声明式引擎渲染（隔离档位 `declarative-host`）。`memoryLimitMb` 字段随脚本 runtime 一并移除。

## 4. `ui` —— 声明式 UI

```jsonc
"ui": {
  "title": "系统资源",            // 默认标题；空则取 name
  "icon": "perf",               // 标题图标别名（可选）
  "status": "单击查看详情 · 设置内可排序/开关", // 常态帧默认状态栏文案（v2.0，可选）
  "emptyText": "系统指标暂不可用", // 无内容占位文案
  "primitives": [ /* 内容原语，按顺序铺入功能区网格，每项占一格 */ ]
}
```

### 4.1 内容原语

| `type` | 用途 | 必需/关键字段 | 数据来源与能力要求 |
| --- | --- | --- | --- |
| `items` | 条目网格（每格一个条目） | `source`（`fs` 可配 `hiddenField`，见 §11.5；`perf` 可配 `orderField` / `enabledField`，见 §4.4） | `fs`（作用域文件）需 `File`；`perf`（系统指标）需 `Performance`；`media`（媒体会话）需 `Media`；`static`（内联条目）需 `items[]` |
| `media` | 当前媒体摘要（单块） | — | 需 `Media` |
| `media-control` | 媒体控制复合布局（黑胶封面 + 歌曲信息 + 进度条，见 §4.3） | — | 需 `Media` |
| `button` | 单按钮 | `command`（命令 id） | 点击回传 `command` |
| `value` | 单数值 | `field`（perf 字段路径） | 需 `Performance`，如 `cpuPercent`、`memory.usedPercent` |
| `progress` | 进度条 | `field`（perf 字段路径） | 需 `Performance`；`value` 可作静态 0..1 值 |
| `text` | 纯文本 | `text` | 无 |

通用可选字段：`icon`（图标别名）、`tooltip`、`text`、`unit`（数值/进度单位后缀）、`value`（静态 0..1 或数值）、`action`（仅 `items.fs`，v1 仅 `open`）、`hiddenField`（仅 `items.fs`，隐藏过滤开关键，v1.3）、`orderField` / `enabledField`（仅 `items.perf`，v2.0，见 §4.4）、`items`（`items.static` 的内联条目）、`spanCols` / `spanRows` / `cellAnchor`（功能区标准单元格布局声明，见 §4.2）。

`ui` 另有可选字段：`titleCommand`（点击标题回传给插件 provider 的通用命令 id；以 `shell.open:` 开头时目标须为已存在的本地绝对路径或受支持的 URI）、`emptyTextHidden`（v1.3，条目全部被隐藏过滤跳过时的占位文案，为空回退 `emptyText`）、`status`（v2.0，常态帧状态栏默认文案，为空则状态栏留空）；有实例时标题优先取实例显示名（如文件夹名），否则回退 `ui.title` / `name` 与 `ui.icon`。

### 4.2 功能区标准单元格与布局声明

托盘工作区预先划分为 `columns × rows` 个**标准单元格**，只显示整数行列的单元格：

- **单元格尺寸与对齐**：单元格宽高严格等于桌面图标网格单元（`DesktopMetrics.CellWidth × CellHeight`），显示区原点与桌面图标网格原点对齐；桌面网格度量（图标尺寸/间距/DPI/分辨率）变化时宿主实时重算，插件不接触像素坐标。
- **插件声明**：每个元素通过 `spanCols`（占列数，默认 `1`，范围 `[1,12]`）、`spanRows`（占行数，默认 `1`，范围 `[1,16]`）声明占用格子数量，通过 `cellAnchor` 声明内容框在其所占单元格区域内的九宫格锚点（默认 `topCenter`，取值 `topLeft/topCenter/topRight/centerLeft/center/centerRight/bottomLeft/bottomCenter/bottomRight`）。
- **宿主落位与绘制**：宿主按声明顺序从左上起行优先寻找首个可容纳的连续空格，跨格元素按二维占位表避让不重叠；元素内容（图标 + 名称 + 可选副文本/进度条）先按所占单元格实际大小适配（必要时缩小图标或文本区），再按 `cellAnchor` 放入单元格，并在单元格矩形内裁剪，保证图标与文本不溢出、不被裁切、不压到相邻单元格或外延工具区。`1×1` + `topCenter` 为默认，与单格网格逐项一致。
- **声明位置**：`ui.primitives[]` 上的布局字段作用于该原语产生的全部条目（`items.fs/perf/media`、`button`、`value`、`progress`、`text`）；`items.static` 的内联条目可在条目对象上单独声明 `spanCols` / `spanRows` / `cellAnchor` 覆盖原语级声明（未声明的字段继承原语级声明）。

```jsonc
"primitives": [
  { "type": "button", "text": "打开设置", "command": "openSettings", "spanCols": 2, "spanRows": 1, "cellAnchor": "center" }
]
```

`items.static` 的条目对象：

```json
{ "text": "打开文档", "subText": "说明", "icon": "folder", "value": -1, "commandId": "openDoc", "tooltip": "提示" }
```

`items.media` 由宿主从系统媒体会话（GSMTC）读取，每格一个应用：主文本为应用短名（Edge / Chrome / 媒体播放器 / 原始名），副文本为正在播放的标题；`playpause` 图标按播放状态动态切换（播放中显示暂停 `pause`，否则显示播放 `play`）。

### 4.3 `media-control` —— 媒体控制复合布局（v1.1，v2.4 起占格由组件声明）

> **v2.4**：封面/信息条的占用单元格不再由宿主矩阵推导，改由组件以**元素占位**声明
> （`elements[].col/row/spanCols/spanRows`，相对条目合并矩形；`w/h ≤ 0` 仍表示占满剩余）。
> **元素级交互**：`elements[].commandId` 非空表示该元素可交互——命中它回传该命令，
> 且**悬停高光只落在声明了交互的元素上**（纯展示元素不画高光）。宿主只做通用落位与
> 悬停透镜（透镜按「指针所在的可交互元素矩形」计算，跨格条目只描那一个元素）。
> **v0.4.0**：媒体控制的封面与信息条为**纯展示元素**（不声明 `commandId`），功能区不响应
> 点击与悬停高光；播放控制只通过顶部 `zones.top.buttons`（上一首 / 播放暂停 / 下一首）进行。
> **v2.5（widget-evo）**：媒体源切换改为外延区左中 / 右中两个箭头按钮（`zones.left` / `zones.right`），
> 命令 `media.cycle:prev` / `media.cycle:next`，到首尾回绕；**仅存在多个媒体会话时下发并显示箭头**，
> 0/1 个会话时不下发（不绘制、不命中）。媒体源弹窗（`dialogs["mediaSource"]`）与 `selectMediaSource` 效果已下线；
> `ui.showSettingsButton: false` 隐藏无用的设置入口。

单个原语即生成完整媒体控制界面，宿主按实例实际 `columns × rows` 决定布局，无需脚本：

- **播放控制**：由 `zones.top.buttons` 声明，按列表顺序**水平居中固定在上外延区（区 2）顶部中央**（见 §5.2）。
- **音视频封面**：正方形占格（`spanCols == spanRows`，至少 1×1，网格足够大时为 2×2），采用**黑胶唱片式缓慢旋转**效果 —— 圆形裁剪 + 同心纹路 + 中心标签孔，封面取 GSMTC 缩略图；**播放时旋转，暂停时停止**。封面缓存文件由宿主统一图标管线加载。
- **歌曲信息（名称、作者）**：正常至少占**一行三列**（`spanCols=3, spanRows=1`），与**进度条共享该单元格**（名称 + 作者 + 0..1 进度条，数据来自 GSMTC TimelineProperties）。
- **空间不足时的退化**：当三列信息区无法放入可见网格时，歌曲信息移入**封面悬停提示**（鼠标悬停封面显示名称与作者），进度条改为**显示在封面下方**（挂在封面条目的 `Value` 上）。
- **媒体源选择（三段式，v2.6）**：以 GSMTC 全部会话（包含暂停 / 停止会话）为准，按插件 provider（`MediaProbe`，随 `dp.media-control` 包分发）首次观测到的先后顺序在进程内存中维护**虚拟清单**（不落盘、不显示列表，进程重启后重建）：
  1. **无会话**：显示静止的空黑胶唱片封面 + `ui.emptyText` / `texts["media.empty"]` 文案（默认「没有正在播放的媒体」）+ 空进度条（`Value=0`，不填充、不前进）。
  2. **单一会话**：自动跟随该会话，按现有代码显示封面、信息与进度条，不显示切换箭头。
  3. **多个会话**：默认跟随虚拟清单首项；点击**外延区左中 / 右中箭头按钮**（`zones.left` / `zones.right`，命令 `media.cycle:prev` / `media.cycle:next`，图标 `glyph:E76B` / `glyph:E76C`）按清单方向选上一个 / 下一个，首尾回绕。选中态仅驻留组件内存，不写 `InstanceStore`；选中源消失时自动回退清单首项。不再使用 `selectedApp` 持久化键。

宿主落位使用与 §4.2 相同的标准单元格 `Pack` 判定，保证封面、信息区与外延工具区不重叠、不溢出。

### 4.4 `items.source=perf` —— 系统指标排序与显隐（v2.0）

`items.source=perf` 由插件自带 provider（`system-resource` 的 `PerfPresenter`）输出系统指标条目（CPU / 内存 / GPU / 各磁盘分区 / 网络 / 音量 / 电池 / 运行时间），每条带稳定且跨 tick 不变的指标 id（provider 写入条目的 `CommandId`：`cpu`、`mem`、`gpu`、`disk:<挂载点>`、`net`、`volume`、`battery`、`uptime`）。原语可声明两个实例存储键（均为可选，由插件 provider 提供数据）：

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `orderField` | string | 实例存储中保存指标 id 顺序的 JSON 数组（如 `["cpu","mem","gpu"]`）。声明后渲染按该顺序排列，新增而未记录的指标按原顺序追加到末尾；设置页 `perfItems` 拖拽排序（命令 `reorder:<from>:<to>`）写回该键。 |
| `enabledField` | string | 实例存储中保存 `{ "<指标 id>": true/false }` 的 JSON 对象。值为 `false` 的指标不显示；缺省视为显示。 |

与 `settings.fields[].type="perfItems"`（§5.1）配合时：设置页把每个指标渲染成一行可点击、可拖拽的条目，单击切换 `enabledField` 对应布尔值，拖动调整并写回 `orderField`。常态帧点击任意指标条目则退出设置并在约 3 秒内以该指标的 tooltip 作为状态栏文案（覆盖 `ui.status`）。

```jsonc
"ui": {
  "title": "系统资源",
  "icon": "perf",
  "status": "单击查看详情 · 设置内可排序/开关",
  "emptyText": "系统指标暂不可用",
  "primitives": [
    { "type": "items", "source": "perf", "orderField": "order", "enabledField": "enabled" }
  ]
},
"settings": {
  "status": "单击切换显示/隐藏 · 拖动排序",
  "fields": [
    { "key": "perfItems", "type": "perfItems", "label": "监控项",
      "orderField": "order", "enabledField": "enabled", "help": "单击切换显示/隐藏 · 拖动排序" }
  ]
}
```

> 存储格式为普通 JSON：顺序键为字符串数组、显隐键为布尔映射，直接兼容旧版脚本插件写入的 `{"order":[...],"enabled":{"uptime":false}}`，无需迁移。`orderField` / `enabledField` 仅允许出现在 `source=perf` 的原语上。

## 5. 设置与槽位

### 5.1 `settings.fields[]`

```jsonc
"settings": {
  "status": "单击切换显示/隐藏 · 拖动排序",  // 设置页状态栏文案（v2.0，可选；为空用宿主默认文案）
  "fields": [
    {
      "key": "visibleApps",          // 实例存储键（同一 manifest 内唯一），必填
      "type": "multiSelect",         // toggle | select | multiSelect | number | text | folder | sourcedItems | perfItems，必填
      "label": "显示的应用",          // 必填
      "help": "说明文案",
      "default": "",
      "options": [],                 // select 必填；multiSelect 可与 optionsSource 二选一
      "optionsSource": "media.apps"  // 动态选项源：点分标识符（如 media.apps），由插件 provider 提供候选，未知源运行时返回空列表
    }
  ]
}
```

- 表单由宿主统一渲染（`BuildSettingsFrame`），插件不写 UI 代码。
- `type: "folder"`（v1.3）：显示实例 `folderPath`（空则显示实例显示名或「未设置」），点击由宿主弹出更改路径对话框，选中后写回实例配置并重载；不读写实例存储键。
- `type: "perfItems"`（v2.0，由系统资源 provider 提供）：必须同时声明 `orderField` 与 `enabledField`（语义及存储格式见 §4.4）。设置页为每个系统指标生成一行（`setting:perf-toggle:<id>` 切换显隐、`reorder:<from>:<to>` 拖拽排序），行副文本显示「已显示 / 已隐藏」，tooltip「单击隐藏/显示 · 拖动排序」。
- `type: "sourcedItems"`（v2.5，中性名，与 `perfItems` 等价，只增不改）：同样必须声明 `orderField` 与 `enabledField`，供非系统指标类数据源复用同一套排序/显隐设置界面。
- `valueSuffix`（v2.1，可选）：值的常驻单位后缀（如「分钟」），宿主拼接在数值字段后显示，存储值仍保持纯数值。
- `optionsSource`（点分标识符，如 `media.apps`）取该源提供的候选项（由插件 provider 注入），设置页按类型渲染为单选/多选；未选择时默认显示全部。
- 选择结果保存在实例私有存储（`config/widgets/<widgetId>/<instanceId>.json`），键即 `key`。

### 5.2 `zones` —— 8 区模型中的插件开放区

托盘外框由 8 个区组成；宿主占用 1 左上返回、3 右上关闭、4 右滚动条、6 下边标题、7 左下设置，**2 上边、5 右下、8 左边** 开放给插件；v2.5 追加 **9 右外延中部**（`right`，与区 8 水平镜像，位于右外延带中段）：

| 键 | 区 | 位置 | 尺寸规则 |
| --- | --- | --- | --- |
| `top` | 2 | 上外延带内水平居中 | 按钮盒 `32×ChromeScale`，内边距 4 逻辑像素；过窄时收起 |
| `bottomRight` | 5 | 右下角（与左下设置水平镜像） | 同上 |
| `left` | 8 | 左外延带内纵向居中 | 同上 |
| `right` | 9 | 右外延带内纵向居中（与区 8 镜像） | 同上 |

```jsonc
"zones": {
  "top":         { "icon": "playpause",  "commandId": "media.toggle",     "tooltip": "播放 / 暂停（当前媒体）" },
  "bottomRight": { "icon": "next",       "commandId": "media.next",       "tooltip": "下一首" },
  "left":        { "icon": "glyph:E76B", "commandId": "media.cycle:prev", "tooltip": "上一个媒体源" },
  "right":       { "icon": "glyph:E76C", "commandId": "media.cycle:next", "tooltip": "下一个媒体源" }
}
```

- `icon` 必填且必须是图标别名；`commandId` 必填；`tooltip` 可选。
- 点击槽位时宿主把 `commandId` 作为命令交给声明式引擎执行（媒体类由宿主直接执行 `media.toggle/next/prev`，其余 `commandId` 回传为交互事件，由声明式组件按命令处理）。
- **`top.buttons`（v1.1）**：上边区可改为声明**按钮组**（最多 5 个），每项含 `icon` / `commandId` / `tooltip`；按钮作为整体**水平居中固定在上外延带顶部中央**，不受内容变化影响。声明 `buttons` 后该区忽略单槽位的 `icon/commandId/tooltip`。`playpause` 在按钮组中按当前媒体源播放状态动态切换为 `pause` / `play`。

```jsonc
"zones": {
  "top": {
    "buttons": [
      { "icon": "prev", "commandId": "media.prev", "tooltip": "上一首" },
      { "icon": "playpause", "commandId": "media.toggle", "tooltip": "播放 / 暂停" },
      { "icon": "next", "commandId": "media.next", "tooltip": "下一首" }
    ]
  }
}
```

## 6. 能力位（`capabilities`，仅作能力预览）

| 位 | 值 | 名称 | 授予内容 |
| --- | --- | --- | --- |
| 0 | 1 | `Render` | 可渲染内容帧 |
| 1 | 2 | `Interact` | 可接收交互命令 |
| 2 | 4 | `Timer` | 定时刷新 |
| 3 | 8 | `DesktopMetrics` | 桌面网格度量（图标尺寸/间距/DPI/原点） |
| 4 | 16 | `LocalStorage` | 实例配置目录读写 |
| 5 | 32 | `Theme` | 深/浅色主题信息 |
| 6 | 64 | `Canvas` | 内容区位图画布的自绘能力（保留，当前核心未启用） |
| 7 | 128 | `Network` | 默认不授予（保留） |
| 8 | 256 | `System` | 只读系统指标 |
| 9 | 512 | `Performance` | 系统性能快照（CPU/内存/磁盘/网络） |
| 10 | 1024 | `File` | 作用域文件枚举（实例 folderPath 一层） |
| 11 | 2048 | `Shell` | 用户手势内的 Shell 动作（打开/选目录） |
| 12 | 4096 | `FileOps` | 拖放文件移动语义 |
| 13 | 8192 | `Media` | 系统媒体会话枚举与播放控制（GSMTC） |

声明式媒体插件的最小组合：`Render|Interact|Timer|LocalStorage|Theme|Media` = `1+2+4+16+32+8192 = 8247`。

> **widget-evo 口径（已生效）**：`capabilities` 位掩码仅作**能力预览字段**——宿主在组件管理中按 `WidgetCapabilityPolicy.Describe` 显示「该插件涉及的功能/能力」，
> **不做任何运行时门控**（宿主不再有 `GrantedCapabilities` / `WidgetCapabilityPolicy.Grant` / `--lint` 位联动报错）。
> 数据来源类能力一律由插件自带 provider 实现（`manifest.provider`），官方三插件与第三方同构，见附录 A。

### 6.1 命令命名空间（EV-03）

命令 id 由「处理方」路由，宿主只分发舞台级通用动作，不认识插件业务语义。

| 命名空间 / 命令 | 示例 | 处理方 | 说明 |
| --- | --- | --- | --- |
| `back` / `settings` / `openFolder` / `pickFolder` / `shell.pickFolder` | `settings` | 宿主舞台 | 8 区 chrome、设置表单与文件夹选择对话框 |
| `setting:*` | `setting:toggle:showHidden` / `setting:perf-toggle:cpu` | 宿主舞台（通用字段）或插件 provider（业务字段） | 设置字段读写（toggle / cycle / multi / pick / perf-toggle） |
| `reorder:<from>:<to>` | `reorder:0:2` | 插件 provider | 声明 `perfItems` 的 provider 处理设置页拖拽排序 |
| `shell.open:<target>` | `shell.open:ms-settings:network-wifi` | 宿主舞台 | 通用动作原语，形式校验允许 `https?://`、`ms-settings:`、`explorer.exe` 与**已存在的本地文件夹路径**（如文件夹托盘「打开文件夹」）；不检查能力位 |
| `media.*` | `media.toggle`、`media.cycle:prev` / `media.cycle:next` | 插件 provider | 由声明该命名空间的插件处理（当前为 `dp.media-control`） |
| `timer.*` | `timer.toggle` / `timer.reset` | 插件 provider | 预留给计时类效率插件 |
| `notes.*` | `notes.toggle:<id>` | 插件 provider | 预留给待办/便签类插件 |

> `--lint` 对 `shell.open:` 的 target 做形式校验，其余前缀只做字段合法性校验；未匹配任何处理的命令在运行时由 provider 记录 `widget-invoke-unknown` 日志并返回 `handled=false`，不再静默落空。

## 7. 图标别名

`back`、`chevron`、`cpu`、`mem`、`gpu`、`disk`、`net`、`time`、`volume`、`battery`、`perf`、`settings`、`service`、`gear`、`folder`、`prev`、`next`、`play`、`pause`、`playpause`、`media`。

渲染映射（Segoe Fluent Icons / 回退 Segoe MDL2 Assets）：`prev`=`E892`、`next`=`E893`、`play`=`E768`、`pause`=`E769`、`media`/`playpause` 默认=`E8D6`（`playpause` 在媒体条目上按播放状态切换 `E768`/`E769`）。未知别名会被 lint 拒绝。

## 8. 第一方插件示例

### 8.1 声明式媒体控制插件 `dp.media-control`（2.0.0）

源码见 `publish/widget-v3/media-control/manifest.json` 与 `src/DesktopPallet.Providers.MediaControl`（自带 native provider，打包后为 `manifest.json` + `provider.exe`）。
用 `media-control` 原语生成黑胶封面 / 歌曲信息 / 进度条，播放控制固定在上外延区顶部中央按钮组；
无媒体源时显示空黑胶与「没有正在播放的媒体」，仅多个媒体源时显示外延区左中 / 右中切换箭头。
媒体会话（GSMTC）、播放控制、封面字节与多源登记顺序由插件自带 provider 进程实现，宿主只接收帧并经通用附件通道接收封面字节。

```json
{
  "id": "dp.media-control",
  "name": "媒体控制",
  "description": "黑胶唱片式音视频封面（播放时缓慢旋转）+ 顶部中央播放控制 + 歌曲信息与进度条；无媒体源时显示空黑胶唱片与空进度条，仅多个媒体源时显示外延区左中/右中切换箭头。",
  "author": "DesktopPallet",
  "version": "2.0.0",
  "kind": "media-control",
  "icon": "media",
  "entry": "",
  "minCoreAbi": 4,
  "capabilities": 8247,
  "columns": 3,
  "rows": 2,
  "intervalMs": 1000,
  "ui": {
    "title": "媒体控制",
    "icon": "media",
    "emptyText": "没有正在播放的媒体",
    "showSettingsButton": false,
    "primitives": [ { "type": "media-control" } ]
  },
  "zones": {
    "top": {
      "buttons": [
        { "icon": "prev", "commandId": "media.prev", "tooltip": "上一首" },
        { "icon": "playpause", "commandId": "media.toggle", "tooltip": "播放 / 暂停" },
        { "icon": "next", "commandId": "media.next", "tooltip": "下一首" }
      ]
    },
    "left":  { "icon": "glyph:E76B", "commandId": "media.cycle:prev", "tooltip": "上一个媒体源" },
    "right": { "icon": "glyph:E76C", "commandId": "media.cycle:next", "tooltip": "下一个媒体源" }
  }
}
```

### 8.2 声明式文件夹托盘 `dp.folder-tray`（1.2.0）

`publish/widget-v3/folder-tray`（`kind: "folder-tray"`，`entry: ""`，`minCoreAbi: 4`，`capabilities: 7223` = Render|Interact|Timer|LocalStorage|Theme|File|Shell|FileOps）自带 `native` provider：`items.source=fs` 目录枚举与隐藏过滤、`openFolder` 均由插件包内 provider 实现（宿主不再持有文件投影），`settings.fields` 由通用声明式引擎持久化与渲染。v1.1 脚本版（`widget.js`）已删除。

```json
{
  "ui": {
    "title": "文件夹", "icon": "folder",
    "emptyText": "此文件夹为空", "emptyTextHidden": "此文件夹仅包含隐藏项目",
    "titleCommand": "openFolder",
    "primitives": [{ "type": "items", "source": "fs", "action": "open", "hiddenField": "showHidden" }]
  },
  "settings": { "fields": [
    { "key": "folderPath", "type": "folder", "label": "更改文件夹路径…", "help": "选择要显示的新文件夹路径（立即生效）" },
    { "key": "showHidden", "type": "toggle", "label": "显示隐藏文件", "default": "false",
      "help": "切换是否显示具有隐藏属性的文件和文件夹（立即生效并持久保存）" }
  ] }
}
```

- 条目 `target` = 枚举名（与旧脚本 `ref` 一致），图标/缩略图/双击打开/Shell 右键菜单/拖放沿用宿主作用域管线；`1×1` + `topCenter` 为默认布局。
- `showHidden` 开关为关时跳过含 `Hidden` 属性的条目（现有实例存储 `showHidden` 布尔值可直接复用，无需迁移）；标题取实例显示名（文件夹名），点击标题回传 `openFolder`。
- 「更改文件夹路径…」触发宿主更改路径对话框（`pickFolder` 效果），保存后写回实例配置并重载。

### 8.3 声明式系统资源 `sample.system-resource`（1.4.0）

`publish/widget-v3/system-resource`（`kind: "system-resource"`，`entry: ""`，`minCoreAbi: 4`，`capabilities: 831` = Render|Interact|Timer|LocalStorage|Theme|System|Performance）为自带 `native` provider（v2.0）：`items.source=perf` + `settings.fields[].type="perfItems"` 的交互面不变，性能采集（`SystemPerformanceProbe`）与指标投影（`PerfPresenter`）随插件包分发。原 1.3.0 QuickJS 脚本版已随脚本引擎一并移除，部署包 `widgets/system-resource.zip` 为 `manifest.json` + `provider.exe`。

- 指标显隐开关、拖拽排序：`enabled` / `order` 实例存储键（与旧脚本版存储兼容）。
- 点击指标条目查看详情：退出设置并以指标 tooltip 作为状态栏文案约 3 秒。
- 状态栏文案：常态 `ui.status`，设置页 `settings.status`。

> 版本沿革：v1.x 曾支持 `entry` 指向的 `widget.js`（宿主 `--host` 进程内 QuickJS 运行）；v2.0 起 QuickJS 引擎、`ScriptHost*` 与 `--host` 子进程已从代码与构建中彻底移除，核心仅加载声明式插件（`--list-widgets` 隔离档位统一为 `declarative-host`）。现有旧脚本包（`entry` 非空）会被 `--lint` 与加载期拒绝并给出明确提示。

## 9. 校验规则（`--lint`）

`WidgetSpecLinter.Validate` 当前规则：

1. 基础：`id` 格式；`name` 非空；`version` 形如 `x.y.z`；`minCoreAbi ∈ [1, 4]`；`columns ∈ [1,12]`；`rows ∈ [1,16]`；`intervalMs >= 0`；`provider`（可选）的 `kind` ∈ {declarative, native, script} 且非 declarative 时 `file` 为包内相对路径。
2. 入口（v2.0）：`entry` 必须为空，非空报「本版本核心不支持脚本入口（仅支持声明式插件，entry 必须为空）」；`ui` 必填，缺失报「声明式插件必须声明 ui.primitives」；`ui.primitives` 至少一项。
3. `ui`：`icon` 合法；`titleCommand` 为通用命令 id（`shell.open:` 前缀目标须合法）；原语 `type ∈ {items, media, media-control, button, value, progress, text}`（`media`/`media-control` 需 `Media` 位）；`items.source ∈ {fs, perf, media, static}`；`fs` 需 `File`、`perf` 需 `Performance`、`media` 需 `Media`；`static` 必须有 `items`；`button` 必须有 `command`；`value`/`progress` 必须有 `field` 且需 `Performance`；`text` 必须有 `text`；`action` 仅 `open`；`hiddenField` 仅 `items.fs` 可声明，且必须引用 `settings.fields[]` 中 `type=toggle` 的键（v1.3）；`orderField` / `enabledField` 仅 `items.source=perf` 支持（v2.0）；布局字段 `spanCols ∈ [1,12]`、`spanRows ∈ [1,16]`、`cellAnchor` 为九宫格规范取值（或空串按默认 `topCenter`），原语及其 `items` 条目均校验。`ui.status` / `settings.status` 为自由文本。
4. `settings`：`key` 非空且唯一；`type ∈ {toggle, select, multiSelect, number, text, folder, perfItems}`（`folder` 需 `File` 位，v1.3；`perfItems` 需 `Performance` 位且必须声明 `orderField` 与 `enabledField`，v2.0）；`label` 非空；`select` 必须有 `options`；`multiSelect` 需 `options` 或 `optionsSource`；`optionsSource` 仅 `media.apps` 且需 `Media`。
5. `zones`：键 ∈ `{top, bottomRight, left, right}`；`icon` 合法；`commandId` 必填。声明 `buttons` 时：仅 `top` 区允许、最多 5 项、逐项校验 `icon`（合法别名）与 `commandId`（必填），且忽略单槽位字段。
6. `dialogs`（v2.1，`ValidateDialogs`）：`id` 格式合法且唯一；`columns ∈ [1,12]`、`rows ∈ [1,16]`；`elements` 至少一项；逐元素 `type ∈ {text, list, button, input, toggle, progress, image}`、`col/row >= 0`、`spanCols ∈ [1,12]`、`spanRows ∈ [1,16]`、`col+spanCols <= columns` 且 `row+spanRows <= rows`（越出功能格报错）；`bind ∈ {media.sessions, selectedApp, folderPath, showHidden, perf.items}`；`list` 必须有 `bind`、`button` 必须有 `action`、`toggle` / `input` 需要 `key` 或 `bind`；`icon` 合法。`showDialogSpec` 非空时必须指向已声明 id。**一格式允许多元素或零元素，不做格占用互斥**。
7. `--pack` 复用同一套 `Validate`（含 `ValidateDialogs`）：非法 dialog 不落位成包。

## 10. JSON Schema

完整机器可读 schema 见 [`schema/widget-manifest.schema.json`](schema/widget-manifest.schema.json)（JSON Schema Draft 2020-12，v2.1：`$id` = `widget-manifest-v2.1.json`，新增 `$defs/dialog` 与 `$defs/dialogElement`）。注意：schema 负责结构与枚举约束，格越界与 `showDialogSpec` 指向由 `--lint` 负责（能力位联动校验已随能力位预览化移除）。

## 11. 后续机制（v1.2 增补，只增不改）

本章记录已在迁移路线图定稿、由宿主分阶段落地的扩展位。v1.2 只固化契约与登记位置，不改变 §1–§10 的任何既有字段语义，不要求现有插件包改动；`--lint` 对 v1 / v1.1 的 manifest 保持通过。

### 11.1 原语新增机制

新增 `ui.primitives[].type` 属于小版本更新（`y+1`），必须四处同源登记，缺一处即视为未完成、`--lint` 拒绝：

1. `DesktopPallet.Core.Widgets.WidgetSpec` 的原语枚举与校验规则；
2. `DeclarativeWidgetComponent` 的帧构建（原语 → `WidgetFrameItem`）；
3. `docs/schema/widget-manifest.schema.json` 的 `$defs/primitive.type` 枚举；
4. `WidgetSpecLinter.Validate` 的跨字段结构校验（能力位联动已移除）。

新原语只描述「数据 → 条目」，不得携带插件自带的绘制代码；画面、动作、数据三类输出各只保留一处宿主实现。

### 11.2 `settings.fields` 对脚本生效（v2.0 起废止）

原计划让脚本插件也声明 `settings.fields`；v2.0 已移除脚本引擎，所有插件均为声明式，设置表单由宿主统一渲染（§5.1）。本条仅保留为历史记录。

### 11.3 `widget-data/` 缓存 API

实例级缓存目录 `widget-data/<widgetId>/<instanceId>/` 由宿主提供，供插件存放派生数据（封面缩略图、图标缓存、索引等），与 `config/widgets/<id>/<id>.json` 的实例键值存储分离：

- 插件只通过宿主原语按相对键读写，不接触绝对路径、不遍历宿主目录；
- 写入受与 `InstanceStore` 同源的限额与原子落盘约束；卸载 / 禁用实例时由宿主按 `--purge-widget` 清理；
- 该 API 是宿主暴露的缓存原语，不构成能力位，也不放宽作用域限制。

### 11.4 Canvas 通道

`Canvas` 位（`1<<6`）保留为内容区自绘通道，未来经共享内存位图（预乘 BGRA + 热点）在宿主进程内交换；v1.2 仅记录通道位置与登记要求，不改变 §6 中「默认不授予」的状态，也不纳入 `WidgetCapabilityPolicy.Allowed`。宿主 WinUI 3 / MSIX 化后，该通道的完整性级别与 DirectComposition 截图限制须重新实测。

### 11.5 v1.3 声明式增量（文件夹托盘声明化）

v1.3 只增不改，旧 manifest 仍通过 `--lint`；四处同源登记（§11.1）：

1. `ui.titleCommand`（通用命令 id）：声明式组件写入帧的 `TitleCommandId`，点击标题栏回传该命令，由插件 provider 在 `invoke` 中处理（如 `openFolder` 打开实例文件夹、`notes.openExternal` 由系统默认编辑器打开 `.md` 文件）。
2. `ui.emptyTextHidden`：条目全部被隐藏过滤跳过时的占位文案；为空回退 `ui.emptyText`。实例标题优先取实例显示名（如文件夹名），设置页标题/图标同源。
3. `items.hiddenField`：仅 `items.source=fs`，引用 `settings.fields[]` 中 `type=toggle` 的键；开关为关/缺省时跳过 `FileAttributes.Hidden` 条目。实现位于 `DeclarativeWidgetComponent.AppendItemsSource`。
4. `settings.fields[].type = "folder"`：设置表单显示实例 `folderPath`（空则实例显示名或「未设置」），命令 `setting:pick:<key>` 由宿主派发 `pickFolder` 效果弹出更改路径对话框。

## 12. 双层模型与声明式对话框（v2.1，只增不改）

v2.1 在 v2.0 纯声明式基础上统一「格 + 元素」模型；旧 manifest 不声明 `dialogs` 时行为完全不变。

### 12.1 模型

```
cell    = 物理/动画单位：整数格坐标（col, row, spanCols, spanRows → 物理像素），唯一由 WidgetGridLayout.RectOf 换算
element = 视觉/交互单位：相对「所占格合并矩形」的逻辑像素 x/y/w/h + type + bind/action，随 scale 缩放
```

- 格坐标只表达占用与合并；元素坐标锚定到所占格合并矩形（不锚定窗口），随 DPI、桌面图标尺寸、滚动偏移、外延宽度走同一次变换。
- **合并区域 = 自由画布**：一旦条目声明了占用的合并单元格区域（`spanCols × spanRows`，如「3 列 × 1 行」= 336×147），**区域内元素不必按格尺寸等分/拉伸**；可像普通列表行一样紧凑排布（行内容垂直居中、文本在左、状态与控件在右对齐成一列）。格只是占用与透镜单位，不是元素必须填满的容器。
- **元素单位 `units`**（`elements[]` 可选字段，v2.7）：
  - 省略 / `""`：逻辑像素，随 chrome `scale` 缩放（默认，兼容旧 manifest）；
  - `"px"`：**物理像素**，相对合并区域左上角，**不随 `scale` 缩放**（适合合并区域内的固定尺寸列表行：按钮 76×22、开关 36×20、行内容带宽 66 等）；
  - `"cell"`：合并区域的比例（0..1，宽/高各自归一化），随区域大小自适应。
  > 注意：合并区域宽高本身已是物理像素（标准格 × DPI），若在该区域内用默认逻辑像素，会再乘一次 `scale`，在 125%/150% DPI 下易越出区域边界被裁剪——固定尺寸请用 `"px"`，随区域伸缩请用 `"cell"`。
- **列表行排版范例**（组件管理内置组件即按此实现）：整栏声明为一个合并区域（左 3×3 列 = 336×441、右 4×3 列 = 448×441），区域内按清单行高 68px、栏目标题 30px 排布：标题右对齐（`cellAnchor: centerRight`）带分页指示（当前/总页，6 行一页，滚轮滚动 / PageUp·PageDown 翻页）；组件行 = 名称+副文本块（左，宽 225、高 60）+ 开关（右对齐、上 36×18）+ 增加托盘（右对齐、下 76×24）；实例行 = 名称+副文本块（左，宽 358、高 60）+ 运行中（右对齐、上）+ 关闭/启动（右对齐、下 56×24）。全部 `units: "px"`。行高须保证名称/副文本两行与右侧两行控件互不重叠。
- 格级动画保持：悬停 / 拖动透镜仍按 `1×1` 逐格取 `HoverState`（`cell:index:dr:dcl`），跨格元素不合并格，透镜动画不丢。
- `1 格 = 1 元素` 时退化为 v2.0 的 `ui.primitives` 条目（`spanCols/spanRows/cellAnchor` 映射），视觉零回归。
- 对话框与托盘同模型：托盘入口 `ui.primitives[]`，对话框入口 `dialogs[]`；宿主只提供功能区画布，不决策插件内容。**窗口外壳、WndProc 与生命周期不合并**，共用 `GlassSurface` / `RenderDevicePool` / `LiquidGlass.DrawPanel` / `TrayChrome` / `DisplayList`（`RenderFrame`）。

### 12.2 `dialogs[]` 字段

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `id` | string | 同一 manifest 内唯一，如 `settings` / `confirm` |
| `title` / `status` | string | 对话框标题与状态栏文案 |
| `columns` / `rows` | int | 功能区格数（`[1,12]` / `[1,16]`） |
| `elements[]` | array | 元素声明（至少一项），字段见下 |

`elements[]`：`type`（控件枚举）、`col` / `row` / `spanCols` / `spanRows`（显式格占用与合并）、`x` / `y` / `w` / `h`（相对合并矩形的逻辑像素，`w/h <= 0` 表示铺满剩余）、`key`（复用 `settings.fields[].key` 语义）、`bind`（数据源）、`action`（点按命令）、`text` / `icon` / `help`。

### 12.3 控件、绑定源与动作

| `type` | 绘制 | 必需字段 |
| --- | --- | --- |
| `text` | 单行文本 | — |
| `list` | 圆角列表 + 选中 / 悬停行 + 滚动 | `bind` |
| `button` | 圆角按钮（强调色 / 次按钮）+ 按下悬停反馈 | `action` |
| `input` | 圆角输入框 + 占位提示 | `key` 或 `bind` |
| `toggle` | 轨道 + 滑块 | `key` 或 `bind` |
| `progress` | 轨道 + 填充 | — |
| `image` | 圆角占位 + 图标字形 | — |

`bind` 白名单：`media.sessions`（当前媒体会话）、`folderPath`（实例文件夹路径）、`showHidden`（隐藏项开关）、`perf.items`（系统指标列表）。`action` 为回传宿主的命令 id；`button` 的 `ok` / `cancel` 由弹窗默认动作解释，其余按 `setting:*` 等既有命令派发。

**按钮样式与动作**：对话框所有按钮（含 `ok` / `cancel`）统一为普通按钮效果（中性表面 + 1px 中性描边 + 悬浮/按下反馈），不再使用强调色衬底；外延动作与「更改路径」对话框同源——**区 1（左下）取消、区 5（右下）保存/确定**，由宿主按 `DialogWindow` 的 chrome 统一提供，无需在 `elements` 中声明。

### 12.4 官方插件接入

- `dp.folder-tray`：`dialogs["settings"]`（4×3）声明 `text` / `button`（`setting:folder:folderPath`）/ `toggle`（`showHidden`）；`showDialogSpec: "settings"`。设置页状态栏文案与字段顺序由声明驱动，命令 id 与 `InstanceStore` 语义不变。
- `dp.media-control`：媒体源切换已由弹窗改为外延区左中 / 右中箭头按钮（`zones.left` / `zones.right`，`media.cycle:prev` / `media.cycle:next`），仅在多会话时下发；无会话显示空黑胶与「没有正在播放的媒体」+ 空进度条，单会话自动跟随，选源状态仅内存态、不再落盘 `selectedApp`。`dialogs` / `showDialogSpec` 与宿主 `DialogWindow.MediaSource` 模式同步下线，`ui.showSettingsButton: false` 隐藏设置入口。`dialogs[]` 机制本身保留，供其它插件使用。
- 组件管理（宿主编辑器）不声明化；`WidgetFrame` / ABI v4 字段不变（只增）。

### 12.5 校验与打包

`WidgetSpecLinter.ValidateDialogs` 与 `--lint` / `--pack` 共用同一套规则（§9 第 6 条）；`--pack` 只把合法 `manifest.json` 写入 zip，非法 dialog 明确报错且不落位。

### 12.6 `texts` 声明式文案表（v2.2 增量，只增不改）

插件自有文案（状态词、提示模板、指标名称、应用显示名等）统一由顶层可选 `texts` 对象声明；核心只保留结构化 key 与中性英文兜底，不内嵌插件专属中文。

- **格式**：`"texts": { "<key>": "<text>" }`，值为字符串；支持 `{var}` 占位符，由宿主按 key 语义替换。
- **读取**：`WidgetPackageManifest.Text(key, fallback[, args])`；缺键或空串回退 `fallback`。未声明 `texts` 的旧 manifest 行为不变（仅回退英文兜底）。
- **key 分组**：`perf.*`（系统指标，`PerfPresenter`）、`media.*`（媒体状态/降级/应用别名，`MediaControlProvider` + `MediaProbe`）、`mediaSource.*`（媒体源切换箭头按钮文案）、`settings.*`（设置页状态词与字段提示）、`folder.*`（文件夹托盘宿主壳对话框的标签/占位/标题/按钮/选文件夹标题/校验错误）、`tray.empty`（内置文件夹兜底空态）。
- **应用别名**：`media.app.<小写匹配片段>` 由 `MediaControlProvider` 启动时注入 `MediaProbe`（最长片段优先）；`media.short.edge` / `media.short.chrome` 覆盖短名；`media.app.unknown` 覆盖未知应用名。
- **文件夹作用域契约**：manifest 声明 `"kind": "folder-tray"` 即接管文件夹托盘（自带 provider 实现文件投影）；核心不绑定具体插件 id。创建托盘实例的默认列/行数也取自该 manifest。
- **自声明字形**：`icon` 字段除规范别名外，支持 `"glyph:E8B7"`（4–6 位十六进制 Segoe MDL2 码点），插件无需扩充核心别名表。
- **自声明图标角标**：`ui.iconBadges` 以图标别名为键声明 `{ "glyph": "E950", "textKey": "perf.gpu.label" }`（或 `"text": "GPU"`），宿主按表在图标中央叠加字形与角标文字；核心不内置任何插件专属图标绘制分支。`textKey` 优先于 `text`，字形省略时沿用图标别名解析。
- **自声明动画（v2.3）**：原语/条目级 `anim` 声明 `{ "type": "rotate" | "marquee" | "pulse", "speed": <每拍推进量>, "running": <bool> }`；宿主 `AnimClock` 统一维护相位并按 `type` 套用通用几何变换（rotate 绕中心、marquee 横向循环、pulse 呼吸），**不识别任何插件语义**。`rotate` 默认 `0.6` 度/拍，`marquee`/`pulse` 默认 `1/240` 相位/拍。原 `ui.animations` 的专属速率键已废除。
- 三个官方插件已在 `publish/widget-v3/*/manifest.json` 中声明各自 `texts` 与视觉参数，实现「插件内容归插件、核心零插件专属内容」。

## 13. 原语浮层元素与元素级命令（v2.5，只增不改）

`ui.primitives[].overlay[]` 在原语产出条目之上叠加通用浮层元素；宿主只做通用落位与命令回传，不识别插件语义。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `icon` | string | 图标别名（§7）或 `glyph:XXXX` |
| `text` | string | 可选文本；为空时为纯图标元素（`iconOnly`，不继承条目文本/副文本/数值） |
| `commandId` | string | 非空表示可交互；命中回传此命令，悬停高光只落在声明交互的元素上 |
| `cellAnchor` | string | 自身矩形内的九宫格锚点（默认 `center`） |
| `units` | string | `cell`（相对条目合并矩形 0..1 分数，默认）或 `px`（逻辑像素） |
| `x` / `y` / `w` / `h` | number | 元素矩形；`w/h <= 0` 表示占满剩余 |

元素按声明顺序绘制，命中按逆序（最上层优先）；未命中任何浮层元素时回退条目自身 `commandId`。

纯图标浮层（`text` 为空）走独立的图标居中布局：图标按元素矩形短边自适应，不预留文本行高，配通用半透明圆形底衬；因此小尺寸浮层按钮不会因文本预留被压缩。

`ui.showSettingsButton`（v2.5，可选，默认 `true`）：控制区 7 左下角设置入口是否绘制与响应；插件无设置项时声明 `false` 彻底隐藏该入口。

## 附录 A · provider 契约（EV-17，冻结只增不改）

宿主只保留舞台与冻结契约；业务能力实现全部下放插件包，官方插件与第三方同构、走同一加载路径。

```csharp
internal interface IWidgetProvider
{
    string Kind { get; }                       // "declarative" | "native" | "module" | "script"
    WidgetFrame GetFrame(ProviderContext ctx); // 画面：只返回条目/元素，不绘制
    WidgetResult Invoke(string command);       // 交互：插件声明的动作在此执行
    void OnTick();                             // 定时：周期由插件声明
    string GetConfig();                        // 数据：实例存储键值
}
```

`IWidgetComponent` 是该契约在宿主内的薄适配层；`WidgetFrame` / `WidgetCommand` / `WidgetResult` / `WidgetEffect`（ABI v4 字段）只增不改。

### 自带 provider 声明与加载路径（EV-20）

manifest 顶层可选 `provider` 字段（省略时按 `declarative` 处理，旧 manifest 零回归）：

```json
"provider": { "kind": "native", "file": "provider.exe" }
```

- `kind`: `declarative`（进程内通用声明式）| `native`（包内自带独立进程实现）| `module`（方案 A：交由共享底座 `provider-host.exe` 按模块 id 指派，不解包 `provider.exe`）| `script`（预留，本阶段不启用 QuickJS；声明 script 的包通过 `--lint`，但运行时会被明确拒绝，不回落声明式/builtin）；
- `file`: 包内实现文件相对路径，`native`/`module` 必填；`--pack` 将它与 `manifest.json` 一并打进 zip；`native` 由 `WidgetRegistry` 解包到 `<Root>/providers/<safeId>/` 并按需启动，`module` 不解包、直接拉起共享底座 `provider-host.exe --module <id>`；
- `minRuntimeVersion`（可选，三段式 `x.y.z`）: 最低 provider-host 运行时版本；provider-host 版本不足时明确报错并拒绝加载，不静默回落声明式或 native；
- 进程外桥：命名管道 + 4 字节小端长度前缀 UTF-8 JSON（`init` / `frame` / `invoke` / `tick` / `config` / `updateConfig` / `shutdown`），`IWidgetProvider` 四个方法逐帧转发，舞台级效果经响应回传宿主；
- 通用二进制附件：`frame` 响应可附带 `attachments[]`（`{key, bytes}`，HTTP 传输 Base64），宿主按内容键存入内存附件库供舞台绘制（如内存封面 `mem:…`）；不含业务语义；
- 官方三插件与第三方同构：`dp.media-control`（`MediaProbe` 迁入）、`dp.folder-tray`（fs 投影与 `openFolder` 迁入）、`sample.system-resource`（`SystemPerformanceProbe`/`PerfPresenter` 迁入）全部为 `kind: native` 自带 provider，随包分发；无 `builtin` 分支、无审核、无能力位门控、无审计与 consent，仅保留 `--lint` 形式校验；
- 通用声明式引擎（`DeclarativeFrameEngine`）位于 ProviderSdk，宿主与各 provider 共用同一份实现；`DeclarativeWidgetComponent` 是宿主侧薄子类，不再含业务分支。

四条铁律：① 宿主核心与契约文档不出现任何具体业务能力名；② 官方插件不享有内核特权，与第三方同从 `widgets/` 加载；③ 新增功能 = 改插件或写新插件，不改宿主；④ 接口只增不改，开放分发、无审核、无审计、无 consent 门控，仅保留 `--lint` 规范校验。
