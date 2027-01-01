# 错误码速查（docs/ai/errors-quickref.md）

> 全表（72 个 lint 码 + 3 个 CLI 码）见 [../errors.md](../errors.md)，由 `src/DesktopPallet.Core/Widgets/LintIssue.cs` 生成；`tools/SpecCheck` 保证两者一致。本页只列分组、高频码与排查路径。

## 1. 输出模型

- `dp lint` / `dp pack` 的 `--json` 均输出信封：
  `{ schemaVersion, ok, command, subject, issues[], data{} }`，每条 issue：`{ code, severity, path, message, hint }`；人类可读文本走 stderr。
- 退出码：`0` 成功 / `1` 校验失败 / `2` 用法错误（`CLI001`/`CLI002`）/ `4` 环境错误（`CLI004`）。

| CLI 码 | 含义 | 处置 |
| ---- | ---- | ---- |
| `CLI001` | 未知命令 | `dp --help` 查看可用命令 |
| `CLI002` | 用法/参数错误 | 检查拼写与必填参数 |
| `CLI004` | 环境错误 | 路径不存在、目录不可写、zip/IO 异常等 |

## 2. lint 错误分组

| 分组 | 数量 | 范围 | 典型码 |
| ---- | ---- | ---- | ---- |
| `DP1xx` manifest 顶层 | 13 | id/name/version/ABI/columns/rows/intervalMs/ui/showDialogSpec/已移除字段 | `DP101` id 缺失、`DP104` version 缺失、`DP111` ui 缺失、`DP113` 旧字段（zones/primitives 等） |
| `DP2xx` ui 静态帧 | 23 | 帧图标/命令、条目与元素布局/命令、槽位与顶中按钮组 | `DP201` ui.icon 未知、`DP205` 条目 commandId 非法、`DP208` cellAnchor 未知、`DP215` 槽位未知、`DP219` topButtons 超过 5 个 |
| `DP3xx` settings | 9 | 设置项 key/type/label/options | `DP302` key 重复、`DP303` type 未知、`DP307` select 缺 options |
| `DP4xx` dialogs | 18 | 对话框与元素定位/类型/绑定 | `DP404` id 重复、`DP409` 元素 type 未知、`DP413` 元素越出功能格、`DP414` bind 未知 |
| `DP6xx` provider | 4 | kind/file/minRuntimeVersion | `DP601` kind 未知、`DP603` file 必须为包内相对路径 |
| `DP7xx` 文件与解析 | 5 | 目录/路径/JSON 解析 | `DP701` 缺 manifest.json、`DP702` 路径不存在、`DP704` JSON 语法错 |

## 3. 高频问题与修复

1. **`DP111` ui 缺失**：`manifest.ui` 必填（与 `WidgetFrame` 同型的静态基础帧；空对象 `{}` 合法）。
2. **`DP113` 已移除字段**：`zones` / `capabilities` / `entry` / `isolation` / `ui.primitives` / `ui.titleCommand` / `ui.emptyTextHidden` 均为 v2.x 旧词汇；改 `ui.items`、`ui.slots`、`ui.topButtons`、`ui.titleCommandId`，隐藏态文案移到 provider `BuildFrame` 写 `frame.EmptyText`。
3. **`DP201` / `DP204` / `DP216` / `DP221`**：图标须为合法别名（字母/数字/点/下划线/连字符）；`glyph:` 已删除；别名由内置图标包或清单 `icons` 提供。
4. **`DP206` / `DP207` / `DP208`**：条目 `spanCols ∈ [1,12]`、`spanRows ∈ [1,16]`、`cellAnchor` 为九宫格规范取值。
5. **`DP215` / `DP217`**：`slots[].slot` 须为开放槽位（`topLeft/top/bottomRight/left/right`），且 `commandId` 必填并满足 `shell.open:` 目标形式。
6. **`DP413`**：对话框元素满足 `col + spanCols <= columns` 且 `row + spanRows <= rows`，`col/row >= 0`。
7. **`DP704` 但 JSON 肉眼合法**：多为类型不符，如 `settings.fields[].default` 写了数字/布尔（必须写 `"30"`/`"true"` 字符串）。

## 4. 定位顺序

1. `"$DP" lint <dir> --json` → 按 `issues[].code` 查 [../errors.md](../errors.md)、按 `issues[].path` 定位字段；全部修复后再继续。
2. 涉及规范/错误码变更：`dotnet tools/SpecCheck/bin/Debug/net8.0/SpecCheck.dll`（必要时加 `--write` 重生成 `docs/errors.md`、`docs/spec-fields.md`）。
3. 需要看画面：部署后由用户目视描述问题，按 [change-map.md](change-map.md) 定位到渲染落点，不要在宿主之外另建预览渲染。
