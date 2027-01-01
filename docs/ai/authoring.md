# 组件编写手册（docs/ai/authoring.md）

> 适用于纯声明式组件（`provider` 省略）。先读 [../../AGENTS.md](../../AGENTS.md) 的最小模板；本页补齐字段要点、布局、设置/槽位/对话框与验证流程。精确字段表见 [../spec-fields.md](../spec-fields.md)。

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
  "columns": 3,
  "rows": 2,
  "intervalMs": 0,
  "ui": { "title": "我的组件", "emptyText": "暂无内容", "items": [ /* 静态条目，可为空 */ ] }
}
```

| 字段 | 要点 |
| ---- | ---- |
| `id` | `^[A-Za-z0-9][A-Za-z0-9._-]*$`，建议 `dp.` / `sample.` 前缀 |
| `version` | `x.y.z`（可带 `-pre` / `+build`） |
| `minCoreAbi` | 现行填 `4`（范围 `[1,4]`） |
| `columns`/`rows` | 初始格数：`[1,12]` / `[1,16]` |
| `intervalMs` | 刷新间隔，`>=0`；静态组件填 `0` |
| `ui` | 必填；**静态基础帧**（与 `WidgetFrame` 同型）：`title`/`icon`/`status`/`emptyText`/`titleCommandId`/`showSettingsButton`/`items`/`slots`/`topButtons`/`iconBadges` 等；不再有 `primitives` |
| `provider` | 可选；`{ "kind": "module"|"native", "file": "相对路径", "minRuntimeVersion": "1.0.0" }` |

## 2. 帧与条目速查

`ui` 是一张静态帧；不写代码的组件只声明它。动态内容由插件 provider 在 `BuildFrame` 中先 `base.BuildFrame()`（克隆静态帧）再改写 `items`/`slots`/`topButtons`/`status`。

条目（`ui.items[]`）：

| 字段 | 说明 |
| ---- | ---- |
| `text` / `subText` | 主文本 / 副文本 |
| `icon` | 图标别名（内置图标包或本清单 `icons`） |
| `value` | `0..1` 进度条；`-1` 不显示 |
| `commandId` | 点击回传命令 |
| `tooltip` | 悬停提示 |
| `spanCols` / `spanRows` / `cellAnchor` | 占格与九宫格锚点（默认 1/1/`topCenter`） |
| `gridCol` / `gridRow` | 显式格位（0 基，`-1` 自动装箱） |
| `elements[]` | 元素层：复合布局（`text`/`icon`/`units`/`x`/`y`/`w`/`h`/`col`/`row`/`spanCols`/`spanRows`/`commandId`/`control` 等） |
| `anim` | 动画：`{ "type": "rotate"|"marquee"|"pulse", "speed", "running" }` |

```json
"items": [
  { "text": "文档", "subText": "只读", "icon": "folder", "commandId": "openDocs" },
  { "text": "下载", "subText": "3 项", "icon": "folder", "value": 0.5, "commandId": "openDownloads", "spanCols": 2 }
]
```

## 3. 布局与图标

- 单元格与桌面图标网格同度量，插件不写像素坐标；`spanCols ∈ [1,12]`、`spanRows ∈ [1,16]`。
- `cellAnchor`：`topLeft` `topCenter`（默认）`topRight` `centerLeft` `center` `centerRight` `bottomLeft` `bottomCenter` `bottomRight`。
- 图标别名：内置图标包 `dp.chrome-icons` 提供 `chrome.*` 与常用别名（`folder` `perf` `time` `media` `play` `pause` `prev` `next` `settings` `gear` `service` `cpu` `mem` `gpu` `disk` `net` `volume` `battery` `back` `chevronLeft` `chevronRight` `chevronDown` `calendar` `add` `delete` `save` `edit` `copy` `paste` `refresh` `note` 等）；`glyph:XXXX` 已删除。插件自备图标用 `icons: { "别名": "assets/x.png" }`；未知别名运行时回退 `chrome.fallback`。
- `ui.iconBadges` 可按图标别名声明内嵌角标（`icon`/`textKey`/`text`）；复合布局用条目 `elements[]`。
- 视觉资源：图片 `type: "image"` + `asset`（`assets/...`）+ `fit`/`tint`/`opacity`；矢量图元 `rect`/`ellipse`/`line`/`polyline`/`arc`（`fill`/`stroke`/`strokeWidth`/`radius`/`points`/`startAngle`/`sweepAngle`/`lineCap`）；序列帧 `type: "sprite"` + `sprite { asset, frameW, frameH, frameCount, fps, loop, playing }`。
- 变换与过渡：元素 `key`/`pivot`/`transform { rotate, scale, translateX, translateY, opacity }`/`transition { ms, easing, wrap }`/`hit: "none"`；同 key 目标变化时宿主从当前值平滑过渡（`wrap: 360` 取最短路径）。
- 缺省字体：Noto Sans（未安装回退 Noto Sans SC/JP → Segoe UI）。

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

外延槽位与顶中按钮组直接写在 `ui` 里（点击回传 `commandId`；`topButtons` 最多 5 个）：

```json
"ui": {
  "slots": [
    { "slot": "left", "icon": "chevronLeft", "commandId": "item.prev" },
    { "slot": "right", "icon": "chevronRight", "commandId": "item.next" }
  ],
  "topButtons": [
    { "icon": "prev", "commandId": "media.prev" },
    { "icon": "play", "commandId": "media.toggle" },
    { "icon": "next", "commandId": "media.next" }
  ]
}
```

`dialogs[]`（声明式对话框，至少 1 个元素）：`id` 唯一、`columns`/`rows` 合法、元素类型 `text|list|button|input|toggle|progress|image`；元素用 `col/row/spanCols/spanRows` 定位且不得越界；`list` 必带 `bind`（白名单：`media.sessions`/`selectedApp`/`folderPath`/`showHidden`/`perf.items`），`button` 必带 `action`，`toggle`/`input` 需 `key` 或 `bind`。`showDialogSpec` 须指向已声明 `id`。

## 5. 校验与打包

```bash
DP=src/DesktopPallet.Cli/bin/Debug/net8.0/dp.exe
"$DP" lint my-widget                       # 人类文本输出；--json 为统一信封
"$DP" lint my-widget --json                # {schemaVersion, ok, command, subject, issues[], data{}}
"$DP" pack --dir my-widget --out my-widget.zip   # 先 lint 后打包，同输入字节一致
```

- 错误定位看 `issues[].code`（查 `../errors.md`）与 `issues[].path`（字段路径，如 `ui.items[0].elements[0].units`）。
- 改完 manifest 以 `dp lint` 0 错误为准；**画面效果由部署后目视验收**，不要为“预览样式”去改宿主或另建渲染路径。
- 涉及 schema / 错误码 / 规范改动：跑 `dotnet tools/SpecCheck/bin/Debug/net8.0/SpecCheck.dll`，需要时加 `--write` 重生成 `docs/spec-fields.md`、`docs/errors.md`。

## 6. 常见坑

- 忘记 `ui` → `DP111`；`ui` 为空对象是合法的（空静态帧），但需要 provider 才有内容。
- 条目 `icon` 非法（`DP204`）、`commandId` 非法（`DP205`）、`spanCols`/`spanRows` 越界（`DP206`/`DP207`）、`cellAnchor` 未知（`DP208`）。
- 槽位 `slot` 非开放槽位（`DP215`）、`icon` 非法（`DP216`）、`commandId` 缺失（`DP217`）；`topButtons` 超过 5 个（`DP219`）。
- 对话框元素 `col+spanCols > columns` 或 `row+spanRows > rows` → `DP413`。
- `shell.open:` 只接受 `https?://`、`ms-settings:`、`explorer.exe` 或已存在的绝对路径。
- `settings.fields[].default` 必须是字符串：number 写 `"30"`、toggle 写 `"true"`，否则 `DP704` 解析失败。
- 不为“修显示效果”改 `src/DesktopPallet.Host/**`；需求确实要动宿主时按 [change-map.md](change-map.md) 命中行走。
