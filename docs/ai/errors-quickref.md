# 错误码速查（docs/ai/errors-quickref.md）

> 全表（86 个 lint 码 + 5 个 CLI 码）见 [../errors.md](../errors.md)，由 `src/DesktopPallet.Core/Widgets/LintIssue.cs` 生成；`tools/SpecCheck` 保证两者一致。本页只列分组、高频码与排查路径。

## 1. 输出模型

- `dp lint` / `dp pack` / `dp render` / `dp test` 的 `--json` 均输出信封：
  `{ schemaVersion, ok, command, subject, issues[], data{} }`，每条 issue：`{ code, severity, path, message, hint }`；人类可读文本走 stderr。
- 退出码：`0` 成功 / `1` 校验或快照失败 / `2` 用法错误（`CLI001`/`CLI002`）/ `4` 环境错误（`CLI004` 等）。

| CLI 码 | 含义 | 处置 |
| ---- | ---- | ---- |
| `CLI001` | 未知命令 | `dp help` 查看可用命令 |
| `CLI002` | 用法/参数错误 | 检查拼写、必填值、互斥组合（如 `--json` 与 `.png`） |
| `CLI004` | 环境错误 | 路径不存在、缺 `provider-host.exe`/native、夹具非法等 |
| `CLI005` | 无头渲染失败 | 看 `issues[].message` 或 `--verbose` 的 provider 日志 |
| `CLI006` | 快照回归失败 | 看 JSON Pointer 差异或 `__snapshots__/<case>.diff.png`；确认有意变更再 `--update` |

## 2. lint 错误分组

| 分组 | 数量 | 范围 | 典型码 |
| ---- | ---- | ---- | ---- |
| `DP1xx` manifest 顶层 | 13 | id/name/version/ABI/columns/rows/intervalMs/entry/ui/showDialogSpec | `DP101` id 缺失、`DP104` version 缺失、`DP110` entry 非空、`DP111` ui 缺失 |
| `DP2xx` ui 与原语 | 26 | 原语 type/必需字段/图标/`items.source`/布局/命令/hiddenField | `DP203` primitives 为空、`DP205` type 未知、`DP213` commandId 非法、`DP217` source 未知、`DP218` static 缺 items、`DP221` hiddenField 数据源不符 |
| `DP3xx` settings | 9 | 设置项 key/type/label/options | `DP302` key 重复、`DP303` type 未知、`DP307` select 缺 options |
| `DP4xx` dialogs | 18 | 对话框与元素定位/类型/绑定 | `DP404` id 重复、`DP409` 元素 type 未知、`DP413` 元素越出功能格、`DP414` bind 未知 |
| `DP5xx` zones | 11 | 开放区键/槽位/按钮组 | `DP501` 未知开放区、`DP503` buttons 仅 top、`DP504` 超过 5 个、`DP510` commandId 缺失 |
| `DP6xx` provider | 4 | kind/file/minRuntimeVersion | `DP601` kind 未知、`DP603` file 必须为包内相对路径 |
| `DP7xx` 文件与解析 | 5 | 目录/路径/JSON 解析 | `DP701` 缺 manifest.json、`DP702` 路径不存在、`DP704` JSON 语法错 |

## 3. 高频问题与修复

1. **`DP110` entry 非空**：删除 `entry` 或置 `""`；声明式组件没有脚本入口。
2. **`DP203` / `DP111`**：`ui.primitives` 至少声明一项，且 `ui` 必填。
3. **`DP218`**：`items.source=static` 必须在原语上提供非空 `items[]`。
4. **`DP213` / `DP207`**：`commandId`/`command` 不能为空；`shell.open:` 目标仅限 `https?://`、`ms-settings:`、`explorer.exe` 或已存在的绝对路径。
5. **`DP222` / `DP223`**：`hiddenField` 只能用于 `items.fs`，且必须引用 `settings.fields[]` 中 `type=toggle` 的 `key`。
6. **`DP413`**：对话框元素满足 `col + spanCols <= columns` 且 `row + spanRows <= rows`，`col/row >= 0`。
7. **`DP501` / `DP503`**：`zones` 仅允许 `top` / `bottomRight` / `left` / `right`；`buttons` 仅 `top` 且最多 5 项。
8. **`CLI004` 渲染 module 组件失败**：先构建 `provider-host.exe`（`bash ../environments/build.sh Debug`），再用 `--provider-host` 显式指定；native 组件检查包内 `provider.exe` 是否存在。
9. **`CLI006` 仅像素不同**：确认是主题/字体/DPI 变化还是误改 manifest；结构差异看 `issues[].path` 指向的 JSON Pointer（如 `/displayList/entries/5/spanCols`）。

## 4. 定位顺序

1. `"$DP" lint <dir> --json` → 按 `issues[].code` 查 [../errors.md](../errors.md)；全部修复后再继续。
2. `"$DP" render <dir> --out out.json` → 对照 `frame.items` 与 `displayList.entries`（`chrome`/`item`/`emptyText` 等 kind）。
3. `"$DP" test <dir> --json` → 先看结构差异，再看 `pixels` 与 `diff.pixelDiffImage`；必要时 `--verbose` 查看 provider 日志。
4. 涉及规范/错误码变更：`dotnet tools/SpecCheck/bin/Debug/net8.0/SpecCheck.dll`（必要时 `--write` 重新生成 `docs/errors.md`、`docs/spec-fields.md`）。
