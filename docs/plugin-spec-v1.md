# DesktopPallet 官方插件规范 v1.2

> 适用版本：core ABI v4（DesktopPallet V0.3.0 起）；v1.1 新增 `media-control` 原语与 `zones.top.buttons` 按钮组；v1.2 增补 §11 后续机制（原语新增机制、`settings.fields` 对脚本生效、`widget-data/` 缓存 API、Canvas 通道），只增不改。  

> 规范由 `DesktopPallet.Core.Widgets.WidgetSpec`（模型 + 校验器）实现，`DesktopPallet.exe --lint` 与组件加载期共用同一套规则；  
> JSON Schema 见 [`docs/schema/widget-manifest.schema.json`](schema/widget-manifest.schema.json)。

## 1. 设计取向

1. **声明式为主**：绝大多数插件（媒体控制、系统指标、静态条目）只需在 `manifest.json` 里声明 `ui` / `settings` / `zones`，**不需要入口脚本**；宿主把声明编译为 display-list 帧，用统一渲染器绘制（含 Liquid Glass 面板）。
2. **脚本为扩展**：需要动态逻辑时再提供 `entry`（`widget.js`，QuickJS），与 `ui` 不冲突；`ui` + `entry` 并存时，脚本可覆盖/补充条目。
3. **能力显式声明**：凡触及敏感数据（文件作用域、Shell 动作、媒体会话、性能快照）的能力位必须在 `capabilities` 中声明并通过校验，否则 `--lint` 报错、加载期拒绝。
4. **向后兼容**：规范只增不改。新增字段/原语/选项源属于小版本更新（`y+1`）；破坏性变更新开 `v2` 文档。

## 2. 包格式

```
media-control.zip
├── manifest.json      # 必需：清单
├── widget.js          # 可选：入口脚本（entry 指向；纯声明式插件可省略）
└── assets/            # 可选：脚本资源
```

- 打包：`DesktopPallet.exe --pack --dir <发布目录> --out <x.zip> [--id … --name … --version … --kind … --caps … --columns … --rows … --interval … --min-abi … --entry …]`；`--dir` 含 `manifest.json` 时以清单为准并先执行 lint。
- 校验：`DesktopPallet.exe --lint <manifest.json | 插件目录 | .zip>`，通过输出 `lint ok: …`，否则逐条列出错误并返回非零退出码。
- 不做签名/信任校验：`widgets/` 目录即授权，运行期由能力门控与作用域校验约束行为。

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
| `entry` | string | 条件 | 入口脚本名（默认 `widget.js`）；有 `ui` 且纯声明式时为 `""`；无 `ui` 时必填且以 `.js` 结尾 |
| `minCoreAbi` | int | 是 | 最低 ABI；v1 规范与 `media` 能力要求 `>= 4`，取值 `[1, 4]` |
| `capabilities` | int(位掩码) | 是 | 能力位集合（§6），不得含未定义位 |
| `columns` / `rows` | int | 是 | 建议初始尺寸（格）：`columns ∈ [1,12]`，`rows ∈ [1,16]` |
| `intervalMs` | int | 否 | 刷新间隔毫秒（`>= 0`） |
| `memoryLimitMb` | int | 否 | v1.2 可选：脚本 runtime 内存上限 MB（`[4,256]`）；未声明时宿主取默认 16 MB |
| `ui` | object | 否 | 声明式 UI（§4） |
| `settings` | object | 否 | 设置表单 schema（§5），界面由宿主统一渲染 |
| `zones` | object | 否 | 插件开放区槽位声明（§5.2） |

> `isolation` 为历史兼容字段（v2 原生 DLL 沙箱），v3/v4 脚本统一在宿主 `--host` 进程内 QuickJS 运行，插件无需声明。

## 4. `ui` —— 声明式 UI

```jsonc
"ui": {
  "title": "媒体控制",          // 默认标题；空则取 name
  "icon": "media",             // 标题图标别名（可选）
  "emptyText": "当前没有正在播放媒体的应用",  // 无内容占位文案
  "primitives": [ /* 内容原语，按顺序铺入功能区网格，每项占一格 */ ]
}
```

### 4.1 内容原语

| `type` | 用途 | 必需/关键字段 | 数据来源与能力要求 |
| --- | --- | --- | --- |
| `items` | 条目网格（每格一个条目） | `source` | `fs`（作用域文件）需 `File`；`perf`（系统指标）需 `Performance`；`media`（媒体会话）需 `Media`；`static`（内联条目）需 `items[]` |
| `media` | 当前媒体摘要（单块） | — | 需 `Media` |
| `media-control` | 媒体控制复合布局（黑胶封面 + 歌曲信息 + 进度条，见 §4.3） | — | 需 `Media` |
| `button` | 单按钮 | `command`（命令 id） | 点击回传 `command` |
| `value` | 单数值 | `field`（perf 字段路径） | 需 `Performance`，如 `cpuPercent`、`memory.usedPercent` |
| `progress` | 进度条 | `field`（perf 字段路径） | 需 `Performance`；`value` 可作静态 0..1 值 |
| `text` | 纯文本 | `text` | 无 |

通用可选字段：`icon`（图标别名）、`tooltip`、`text`、`unit`（数值/进度单位后缀）、`value`（静态 0..1 或数值）、`action`（仅 `items.fs`，v1 仅 `open`）、`items`（`items.static` 的内联条目）、`spanCols` / `spanRows` / `cellAnchor`（功能区标准单元格布局声明，见 §4.2）。

### 4.2 功能区标准单元格与布局声明

托盘工作区预先划分为 `columns × rows` 个**标准单元格**，只显示整数行列的单元格：

- **单元格尺寸与对齐**：单元格宽高严格等于桌面图标网格单元（`DesktopMetrics.CellWidth × CellHeight`），显示区原点与桌面图标网格原点对齐；桌面网格度量（图标尺寸/间距/DPI/分辨率）变化时宿主实时重算，插件不接触像素坐标。
- **插件声明**：每个元素通过 `spanCols`（占列数，默认 `1`，范围 `[1,12]`）、`spanRows`（占行数，默认 `1`，范围 `[1,16]`）声明占用格子数量，通过 `cellAnchor` 声明内容框在其所占单元格区域内的九宫格锚点（默认 `topCenter`，取值 `topLeft/topCenter/topRight/centerLeft/center/centerRight/bottomLeft/bottomCenter/bottomRight`）。
- **宿主落位与绘制**：宿主按声明顺序从左上起行优先寻找首个可容纳的连续空格，跨格元素按二维占位表避让不重叠；元素内容（图标 + 名称 + 可选副文本/进度条）先按所占单元格实际大小适配（必要时缩小图标或文本区），再按 `cellAnchor` 放入单元格，并在单元格矩形内裁剪，保证图标与文本不溢出、不被裁切、不压到相邻单元格或外延工具区。`1×1` + `topCenter` 为默认，与单格网格逐项一致。
- **声明位置**：`ui.primitives[]` 上的布局字段作用于该原语产生的全部条目（`items.fs/perf/media`、`button`、`value`、`progress`、`text`）；`items.static` 的内联条目可在条目对象上单独声明 `spanCols` / `spanRows` / `cellAnchor` 覆盖原语级声明（未声明的字段继承原语级声明）。脚本插件直接在帧条目上返回同名字段。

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

### 4.3 `media-control` —— 媒体控制复合布局（v1.1）

单个原语即生成完整媒体控制界面，宿主按实例实际 `columns × rows` 决定布局，无需脚本：

- **播放控制**：由 `zones.top.buttons` 声明，按列表顺序**水平居中固定在上外延区（区 2）顶部中央**（见 §5.2）。
- **音视频封面**：正方形占格（`spanCols == spanRows`，至少 1×1，网格足够大时为 2×2），采用**黑胶唱片式缓慢旋转**效果 —— 圆形裁剪 + 同心纹路 + 中心标签孔，封面取 GSMTC 缩略图；**播放时旋转，暂停时停止**。封面缓存文件由宿主统一图标管线加载。
- **歌曲信息（名称、作者）**：正常至少占**一行三列**（`spanCols=3, spanRows=1`），与**进度条共享该单元格**（名称 + 作者 + 0..1 进度条，数据来自 GSMTC TimelineProperties）。
- **空间不足时的退化**：当三列信息区无法放入可见网格时，歌曲信息移入**封面悬停提示**（鼠标悬停封面显示名称与作者），进度条改为**显示在封面下方**（挂在封面条目的 `Value` 上）。
- **媒体源选择**：实例私有存储键 `selectedApp` 记录用户选定的媒体源；未设置时自动跟随正在播放的应用。存在多个媒体源时，点击左下角设置按钮（区 7）由宿主**弹出窗口**供用户选择，选中后写回 `selectedApp` 并重载托盘。

宿主落位使用与 §4.2 相同的标准单元格 `Pack` 判定，保证封面、信息区与外延工具区不重叠、不溢出。

## 5. 设置与槽位

### 5.1 `settings.fields[]`

```jsonc
"settings": {
  "fields": [
    {
      "key": "visibleApps",          // 实例存储键（同一 manifest 内唯一），必填
      "type": "multiSelect",         // toggle | select | multiSelect | number | text，必填
      "label": "显示的应用",          // 必填
      "help": "说明文案",
      "default": "",
      "options": [],                 // select 必填；multiSelect 可与 optionsSource 二选一
      "optionsSource": "media.apps"  // 动态选项源：v1 仅支持 media.apps（需 Media 能力位）
    }
  ]
}
```

- 表单由宿主统一渲染（`BuildSettingsFrame`），插件不写 UI 代码。
- `optionsSource: "media.apps"` 取当前存在媒体会话的全部应用（第三方音乐软件、浏览器网页媒体等），设置页多选；未选择时默认显示全部。
- 选择结果保存在实例私有存储（`config/widgets/<widgetId>/<instanceId>.json`），键即 `key`。

### 5.2 `zones` —— 8 区模型中的插件开放区

托盘外框由 8 个区组成；宿主占用 1 左上返回、3 右上关闭、4 右滚动条、6 下边标题、7 左下设置，**2 上边、5 右下、8 左边** 开放给插件：

| 键 | 区 | 位置 | 尺寸规则 |
| --- | --- | --- | --- |
| `top` | 2 | 上外延带内水平居中 | 按钮盒 `32×ChromeScale`，内边距 4 逻辑像素；过窄时收起 |
| `bottomRight` | 5 | 右下角（与左下设置水平镜像） | 同上 |
| `left` | 8 | 左外延带内纵向居中 | 同上 |

```jsonc
"zones": {
  "top":         { "icon": "playpause", "commandId": "media.toggle", "tooltip": "播放 / 暂停（当前媒体）" },
  "bottomRight": { "icon": "next",      "commandId": "media.next",   "tooltip": "下一首" },
  "left":        { "icon": "prev",      "commandId": "media.prev",   "tooltip": "上一首" }
}
```

- `icon` 必填且必须是图标别名；`commandId` 必填；`tooltip` 可选。
- 点击槽位时宿主把 `commandId` 作为命令交给插件执行（脚本插件在 `onCommand` 中处理；声明式媒体命令由宿主直接执行 `media.toggle/next/prev`）。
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

## 6. 能力位（`capabilities`）

| 位 | 值 | 名称 | 授予内容 |
| --- | --- | --- | --- |
| 0 | 1 | `Render` | 可渲染内容帧 |
| 1 | 2 | `Interact` | 可接收交互命令 |
| 2 | 4 | `Timer` | 定时刷新 |
| 3 | 8 | `DesktopMetrics` | 桌面网格度量（图标尺寸/间距/DPI/原点） |
| 4 | 16 | `LocalStorage` | 实例配置目录读写 |
| 5 | 32 | `Theme` | 深/浅色主题信息 |
| 6 | 64 | `Canvas` | 内容区位图画布的自绘能力（脚本扩展仍可使用） |
| 7 | 128 | `Network` | 默认不授予（保留） |
| 8 | 256 | `System` | 只读系统指标 |
| 9 | 512 | `Performance` | 系统性能快照（CPU/内存/磁盘/网络） |
| 10 | 1024 | `File` | 作用域文件枚举（实例 folderPath 一层） |
| 11 | 2048 | `Shell` | 用户手势内的 Shell 动作（打开/选目录） |
| 12 | 4096 | `FileOps` | 拖放文件移动语义 |
| 13 | 8192 | `Media` | 系统媒体会话枚举与播放控制（GSMTC） |

声明式媒体插件的最小组合：`Render|Interact|Timer|LocalStorage|Theme|Media` = `1+2+4+16+32+8192 = 8247`。

## 7. 图标别名

`back`、`chevron`、`cpu`、`mem`、`gpu`、`disk`、`net`、`time`、`volume`、`battery`、`perf`、`settings`、`service`、`gear`、`folder`、`prev`、`next`、`play`、`pause`、`playpause`、`media`。

渲染映射（Segoe Fluent Icons / 回退 Segoe MDL2 Assets）：`prev`=`E892`、`next`=`E893`、`play`=`E768`、`pause`=`E769`、`media`/`playpause` 默认=`E8D6`（`playpause` 在媒体条目上按播放状态切换 `E768`/`E769`）。未知别名会被 lint 拒绝。

## 8. 第一方插件示例

### 8.1 声明式媒体控制插件 `dp.media-control`（2.0.0）

源码见 `publish/widget-v3/media-control/manifest.json`（无脚本，打包后仅 `manifest.json` 一个条目）。
用 `media-control` 原语生成黑胶封面 / 歌曲信息 / 进度条，播放控制固定在上外延区顶部中央按钮组，
多媒体源时左下角设置按钮弹出选择窗口。

```json
{
  "id": "dp.media-control",
  "name": "媒体控制",
  "description": "黑胶唱片式音视频封面（播放时缓慢旋转）+ 顶部中央播放控制 + 歌曲信息与进度条；多媒体源时左下角设置按钮弹出选择窗口。",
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
    "emptyText": "当前没有正在播放媒体的应用",
    "primitives": [ { "type": "media-control" } ]
  },
  "settings": {
    "fields": [
      { "key": "selectedApp", "type": "text", "label": "当前媒体源",
        "help": "存在多个媒体源时，点击左下角设置按钮在弹出窗口中选择；未选择时自动跟随正在播放的应用" }
    ]
  },
  "zones": {
    "top": {
      "buttons": [
        { "icon": "prev", "commandId": "media.prev", "tooltip": "上一首" },
        { "icon": "playpause", "commandId": "media.toggle", "tooltip": "播放 / 暂停" },
        { "icon": "next", "commandId": "media.next", "tooltip": "下一首" }
      ]
    }
  }
}
```

### 8.2 脚本插件（`entry` 存在）

`publish/widget-v3/folder-tray`（manifest `dp.folder-tray` 1.1.0，`minCoreAbi: 4`，`entry = "widget.js"`）维持脚本路径；脚本可见能力仍由 `capabilities` 白名单逐项门控（含 `dp.store` / `dp.fs` / `dp.shell`）。文件夹托盘的每个条目在帧中显式声明 `spanCols/spanRows/cellAnchor`（`1×1` + `topCenter`），并利用 `dp.fsData.entries[].hidden` 与 `dp.store` 实现「显示/隐藏隐藏文件」设置；设置页的「更改文件夹路径…」通过 `dp.shell.pickFolder()` 由 Core 弹原生选择器、写回实例配置并重载实例。

> 迁移说明：系统资源示例脚本（原 `publish/widget-v3/widget.js`）已按路线图 D5 删除；`folder-tray` 计划在 `rebuild-r2` 迁为声明式（`items.source=fs` + `settings.fields`）。规范本身按 §1.4 “只增不改”维持，脚本扩展位保留。

## 9. 校验规则（`--lint`）

`WidgetSpecLinter.Validate` 当前规则：

1. 基础：`id` 格式；`name` 非空；`version` 形如 `x.y.z`；`minCoreAbi ∈ [1, 4]`；`columns ∈ [1,12]`；`rows ∈ [1,16]`；`intervalMs >= 0`；`capabilities` 无未定义位。
2. 入口：无 `ui` 时 `entry` 必填且以 `.js` 结尾；有 `ui` 时校验 `primitives` 非空。
3. `ui`：`icon` 合法；原语 `type ∈ {items, media, media-control, button, value, progress, text}`（`media`/`media-control` 需 `Media` 位）；`items.source ∈ {fs, perf, media, static}`；`fs` 需 `File`、`perf` 需 `Performance`、`media` 需 `Media`；`static` 必须有 `items`；`button` 必须有 `command`；`value`/`progress` 必须有 `field` 且需 `Performance`；`text` 必须有 `text`；`action` 仅 `open`；布局字段 `spanCols ∈ [1,12]`、`spanRows ∈ [1,16]`、`cellAnchor` 为九宫格规范取值（或空串按默认 `topCenter`），原语及其 `items` 条目均校验。
4. `settings`：`key` 非空且唯一；`type ∈ {toggle, select, multiSelect, number, text}`；`label` 非空；`select` 必须有 `options`；`multiSelect` 需 `options` 或 `optionsSource`；`optionsSource` 仅 `media.apps` 且需 `Media`。
5. `zones`：键 ∈ `{top, bottomRight, left}`；`icon` 合法；`commandId` 必填。声明 `buttons` 时：仅 `top` 区允许、最多 5 项、逐项校验 `icon`（合法别名）与 `commandId`（必填），且忽略单槽位字段。

## 10. JSON Schema

完整机器可读 schema 见 [`schema/widget-manifest.schema.json`](schema/widget-manifest.schema.json)（JSON Schema Draft 2020-12）。注意：schema 负责结构与枚举约束，跨字段能力位联动（如 `source=media` 需 `Media` 位）由 `--lint` 负责。

## 11. 后续机制（v1.2 增补，只增不改）

本章记录已在迁移路线图定稿、由宿主分阶段落地的扩展位。v1.2 只固化契约与登记位置，不改变 §1–§10 的任何既有字段语义，不要求现有插件包改动；`--lint` 对 v1 / v1.1 的 manifest 保持通过。

### 11.1 原语新增机制

新增 `ui.primitives[].type` 属于小版本更新（`y+1`），必须四处同源登记，缺一处即视为未完成、`--lint` 拒绝：

1. `DesktopPallet.Core.Widgets.WidgetSpec` 的原语枚举与校验规则；
2. `DeclarativeWidgetComponent` 的帧构建（原语 → `WidgetFrameItem`）；
3. `docs/schema/widget-manifest.schema.json` 的 `$defs/primitive.type` 枚举；
4. `WidgetSpecLinter.Validate` 的跨字段能力位联动（如 `source` / `field` 所需能力位）。

新原语只描述「数据 → 条目」，不得携带插件自带的绘制代码；画面、动作、数据三类输出各只保留一处宿主实现。

### 11.2 `settings.fields` 对脚本生效

`settings.fields[]` 不再限于纯声明式插件：脚本插件（`entry` 存在）也可声明，设置表单由宿主统一渲染（`DialogSpec → DisplayList`），脚本不再自行拼装设置帧。

- 命令前缀 `setting:toggle:` / `setting:cycle:` / `setting:multi-all:` / `setting:multi:` 由宿主解释，读写统一走 `InstanceStore`（值一律 JSON 文本）；
- `type` 取值与校验规则同 §5.1；`multiSelect` 的 `optionsSource` 仍仅 `media.apps` 且需 `Media`；
- 落地阶段：`rebuild-r2`（T3.3）。v1.2 仅声明契约，当前脚本插件的 `settingsFrame()` 仍按 §8.2 工作。

### 11.3 `widget-data/` 缓存 API

实例级缓存目录 `widget-data/<widgetId>/<instanceId>/` 由宿主提供，供插件存放派生数据（封面缩略图、图标缓存、索引等），与 `config/widgets/<id>/<id>.json` 的实例键值存储分离：

- 插件只通过宿主原语按相对键读写，不接触绝对路径、不遍历宿主目录；
- 写入受与 `InstanceStore` 同源的限额与原子落盘约束；卸载 / 禁用实例时由宿主按 `--purge-widget` 清理；
- 该 API 是宿主暴露的缓存原语，不构成能力位，也不放宽 `File` 只读作用域。

### 11.4 Canvas 通道

`Canvas` 位（`1<<6`）保留为内容区自绘通道，未来经共享内存位图（预乘 BGRA + 热点）在宿主进程内交换；v1.2 仅记录通道位置与登记要求，不改变 §6 中「默认不授予」的状态，也不纳入 `WidgetCapabilityPolicy.Allowed`。宿主 WinUI 3 / MSIX 化后，该通道的完整性级别与 DirectComposition 截图限制须重新实测。
