# 组件编写手册（docs/ai/authoring.md）

> 适用于纯声明式组件（`provider` 省略）。先读 [../../AGENTS.md](../../AGENTS.md) 的最小模板；本页补齐字段要点、布局、设置/区/对话框与验证流程。精确字段表见 [../spec-fields.md](../spec-fields.md)。

## 1. 目录与最小清单

```
my-widget/
├── manifest.json
└── README.md            # 可选：一行说明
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

## 5. 校验与打包

```bash
DP=src/DesktopPallet.Cli/bin/Debug/net8.0/dp.exe
"$DP" lint my-widget                       # 人类文本输出；--json 为统一信封
"$DP" lint my-widget --json                # {schemaVersion, ok, command, subject, issues[], data{}}
"$DP" pack --dir my-widget --out my-widget.zip   # 先 lint 后打包，同输入字节一致
```

- 错误定位看 `issues[].code`（查 `../errors.md`）与 `issues[].path`（字段路径，如 `ui.primitives[0].type`）。
- 改完 manifest 以 `dp lint` 0 错误为准；**画面效果由部署后目视验收**，不要为“预览样式”去改宿主或另建渲染路径。
- 涉及 schema / 错误码 / 规范改动：跑 `dotnet tools/SpecCheck/bin/Debug/net8.0/SpecCheck.dll`，需要时加 `--write` 重生成 `docs/spec-fields.md`、`docs/errors.md`。

## 6. 常见坑

- `entry` 非空 → `DP110`；忘记 `ui` 或 `primitives` 为空 → `DP111`/`DP203`。
- 写了 `button` 却没有 `command`、`value`/`progress` 没有 `field`、`items.static` 没有 `items` → 分别见 `DP2xx`。
- `fs`/`perf`/`media` 数据源与 provider 能力不匹配、`hiddenField` 没有对应的 toggle 设置键 → `DP217`/`DP222` 等。
- 对话框元素 `col+spanCols > columns` 或 `row+spanRows > rows` → `DP413`。
- `shell.open:` 只接受 `https?://`、`ms-settings:`、`explorer.exe` 或已存在的绝对路径。
- `settings.fields[].default` 必须是字符串：number 写 `"30"`、toggle 写 `"true"`，否则 `DP704` 解析失败。
- 不为“修显示效果”改 `src/DesktopPallet.Host/**`；需求确实要动宿主时按 [change-map.md](change-map.md) 命中行走。
