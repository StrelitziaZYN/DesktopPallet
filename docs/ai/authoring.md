# 组件编写手册（docs/ai/authoring.md）

> 适用于纯声明式组件（`provider` 省略）。先读 [../../AGENTS.md](../../AGENTS.md) 的最小模板；本页补齐字段要点、布局、设置/区/对话框与验证流程。精确字段表见 [../spec-fields.md](../spec-fields.md)。

## 1. 目录与最小清单

```
my-widget/
├── manifest.json
├── README.md            # 一行说明（示例库要求）
├── preview/cases.json   # 可选：快照用例
└── __snapshots__/       # 由 dp test --update 生成
```

```json
{
  "id": "dp.my-widget",
  "name": "我的组件",
  "description": "一句话说明",
  "author": "Your Name",
  "version": "1.0.0",
  "minCoreAbi": 4,
  "capabilities": 55,
  "columns": 3,
  "rows": 2,
  "intervalMs": 0,
  "entry": "",
  "ui": { "title": "我的组件", "emptyText": "暂无内容", "primitives": [ /* 至少 1 项 */ ] }
}
```

| 字段 | 要点 |
| ---- | ---- |
| `id` | `^[A-Za-z0-9][A-Za-z0-9._-]*$`，建议 `dp.` / `sample.` 前缀 |
| `version` | `x.y.z`（可带 `-pre` / `+build`） |
| `minCoreAbi` | 现行填 `4`（范围 `[1,4]`） |
| `capabilities` | 位掩码（如 55 = Render\|Interact\|Timer\|LocalStorage\|Theme），仅能力预览，不做门控 |
| `columns`/`rows` | 初始格数：`[1,12]` / `[1,16]` |
| `intervalMs` | 刷新间隔，`>=0`；静态组件填 `0` |
| `entry` | 必须为空串或省略（脚本入口已移除） |
| `ui` | 必填；`primitives` 至少 1 项；可选 `title`/`icon`/`status`/`emptyText`/`emptyTextHidden`/`titleCommand` |
| `provider` | 可选；`{ "kind": "module"|"native", "file": "相对路径", "minRuntimeVersion": "1.0.0" }` |

## 2. 原语速查

| `type` | 必填/关键字段 | 说明 |
| ---- | ---- | ---- |
| `text` | `text` | 纯文本块 |
| `button` | `command` | 点击回传命令 id |
| `items` | `source` | `static` 需 `items[]`；`fs` 读实例文件夹一级内容；`perf` 读系统指标；`media` 读媒体会话 |
| `value` | `field` | 读 perf 字段并以数值显示（需 provider 能力），可配 `unit` |
| `progress` | `field`（或静态 `value` 0..1） | 进度条 |
| `media` / `media-control` | — | 媒体摘要 / 复合媒体控制布局 |

通用字段：`icon`、`tooltip`、`text`、`unit`、`value`、`spanCols`、`spanRows`、`cellAnchor`、`anim`、`overlay`。
`items.static` 条目：`{ "text", "subText", "icon", "value" (0..1 进度或 -1), "commandId", "tooltip", "spanCols", "spanRows", "cellAnchor" }`。
条目级布局字段覆盖原语级声明，未声明则继承。

示例：

```json
{ "type": "items", "source": "static", "items": [
  { "text": "文档", "subText": "只读", "icon": "folder", "commandId": "openDocs" },
  { "text": "下载", "subText": "3 项", "icon": "folder", "value": 0.5, "commandId": "openDownloads", "spanCols": 2 }
]},
{ "type": "progress", "field": "memory.usedPercent", "unit": "%", "spanCols": 2 }
```

## 3. 布局与图标

- 单元格与桌面图标网格同度量，插件不写像素坐标；`spanCols ∈ [1,12]`、`spanRows ∈ [1,16]`。
- `cellAnchor`：`topLeft` `topCenter`（默认）`topRight` `centerLeft` `center` `centerRight` `bottomLeft` `bottomCenter` `bottomRight`。
- 图标别名：`back` `chevron` `cpu` `mem` `gpu` `disk` `net` `time` `volume` `battery` `perf` `settings` `service` `gear` `folder` `prev` `next` `play` `pause` `playpause` `media`；或 `glyph:EXXX`（如 `glyph:E76B`）。未知别名会被 lint 拒绝。
- `ui.iconBadges` 可按图标别名声明内嵌角标；`overlay[]` 在原语产出条目上追加相对浮层元素（`icon`/`text`/`cellAnchor`/`units`）。

## 4. 设置、外延区与对话框

`settings.fields[]`（宿主渲染表单，存储键唯一）：

```json
"settings": { "fields": [
  { "key": "visibleApps", "type": "multiSelect", "label": "显示的应用", "optionsSource": "media.apps" },
  { "key": "refresh", "type": "number", "label": "刷新间隔", "default": "30", "valueSuffix": "分钟" },
  { "key": "folder", "type": "folder", "label": "文件夹" }
]}
```

`type`：`toggle` `select` `multiSelect` `number` `text` `folder` `sourcedItems`（perfItems 等价，须配 `orderField`/`enabledField`）。`select` 必带 `options`；`multiSelect` 需 `options` 或 `optionsSource`。

`zones`（仅开放区；点击回传 `commandId`；`top.buttons` 最多 5 个）：

```json
"zones": { "top": { "buttons": [
  { "icon": "prev", "commandId": "media.prev" },
  { "icon": "playpause", "commandId": "media.toggle" },
  { "icon": "next", "commandId": "media.next" }
]}}
```

`dialogs[]`（声明式对话框，至少 1 个元素）：`id` 唯一、`columns`/`rows` 合法、元素类型 `text|list|button|input|toggle|progress|image`；元素用 `col/row/spanCols/spanRows` 定位且不得越界；`list` 必带 `bind`（白名单：`media.sessions`/`selectedApp`/`folderPath`/`showHidden`/`perf.items`），`button` 必带 `action`，`toggle`/`input` 需 `key` 或 `bind`。`showDialogSpec` 须指向已声明 `id`。

## 5. 校验、渲染与快照

```bash
DP=src/DesktopPallet.Cli/bin/Debug/net8.0-windows/dp.exe
"$DP" lint my-widget                       # 人类输出；--json 为统一信封
"$DP" render my-widget --out out.json      # DisplayList 结构
"$DP" render my-widget --out out.png       # 离屏 PNG（--theme dark / --scale 1.5 / --size 4x3）
```

`my-widget/preview/cases.json`：

```json
{ "version": 1, "cases": [
  { "name": "light", "theme": "light", "size": "3x2" },
  { "name": "dark", "theme": "dark", "scale": 1.25 }
]}
```

用例字段：`name`（必填、唯一）、`widget`（可选，缺省为组件目录）、`size`、`theme`、`scale`、`instanceConfig`、`dataFixtures`、`now`、`pixelTolerance`、`maxDiffPixelRatio`；未知字段报错。`"$DP" test my-widget --update` 写基线 `__snapshots__/<case>.json|.png`，随后 `"$DP" test my-widget` 必须通过。基线变化须为有意变更；详见 [../SNAPSHOT_TESTING.md](../SNAPSHOT_TESTING.md)。

## 6. 常见坑

- `entry` 非空 → `DP110`；忘记 `ui` 或 `primitives` 为空 → `DP111`/`DP203`。
- 写了 `button` 却没有 `command`、`value`/`progress` 没有 `field`、`items.static` 没有 `items` → 分别见 `DP2xx`。
- `fs`/`perf`/`media` 数据源与 provider 能力不匹配、`hiddenField` 没有对应的 toggle 设置键 → `DP217`/`DP222` 等。
- 对话框元素 `col+spanCols > columns` 或 `row+spanRows > rows` → `DP413`。
- `shell.open:` 只接受 `https?://`、`ms-settings:`、`explorer.exe` 或已存在的绝对路径。
- 不改 `src/DesktopPallet.Host/**` 来“修”预览效果；显示差异先看 `dp render --out x.json` 的结构，再看 PNG 降级规则。
