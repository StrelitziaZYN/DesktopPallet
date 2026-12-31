# 校验错误码目录

> 本文件由 `tools/SpecCheck --write` 根据 `src/DesktopPallet.Core/Widgets/LintIssue.cs` 的 `LintIssueCatalog` 生成，请勿手改。
> `dp lint --json` 的每个 issue 形如 `{ code, severity, path, message, hint }`；`path` 为字段路径（如 `ui.primitives[0].type`）。

## manifest 顶层（DP1xx）

| 错误码 | 含义 | 修复提示 |
| ---- | ---- | ---- |
| `DP100` | manifest 为空 | 检查 manifest.json 是否为合法 JSON 对象 |
| `DP101` | id 缺失 | 填写唯一 id，如 dp.my-widget |
| `DP102` | id 格式非法 | 仅允许字母/数字/点/下划线/连字符，且以字母或数字开头 |
| `DP103` | name 缺失 | 填写显示名 name |
| `DP104` | version 缺失 | 填写 version，如 1.0.0 |
| `DP105` | version 格式非法 | 使用 x.y.z 或 x.y 形式，可带 -pre/+build |
| `DP106` | minCoreAbi 越界 | 取值须在 [1, 当前 ABI 版本] 内 |
| `DP107` | columns 越界 | columns 取值 [1, 12] |
| `DP108` | rows 越界 | rows 取值 [1, 16] |
| `DP109` | intervalMs 为负 | intervalMs 须 >= 0，或省略 |
| `DP110` | entry 非空 | 本版本已移除脚本入口，entry 必须为空串或省略 |
| `DP111` | ui 缺失 | 声明式组件必须提供 ui 与 ui.primitives |
| `DP112` | showDialogSpec 未指向已声明对话框 | 令 showDialogSpec 等于某个 dialogs[].id |

## ui 与内容原语（DP2xx）

| 错误码 | 含义 | 修复提示 |
| ---- | ---- | ---- |
| `DP201` | ui.icon 未知 | 使用规范图标别名或 glyph:XXXX 形式 |
| `DP202` | ui.titleCommand 非法 | shell.open: 仅支持 https?://、ms-settings:、explorer.exe 或已存在的绝对路径 |
| `DP203` | ui.primitives 为空 | 至少声明一个内容原语 |
| `DP204` | 原语为空 | 删除 null 原语或补全声明 |
| `DP205` | 原语 type 未知 | 使用规范原语类型 |
| `DP206` | 原语 icon 未知 | 使用规范图标别名或 glyph:XXXX 形式 |
| `DP207` | 原语 command 非法 | shell.open: 目标形式不合法 |
| `DP208` | overlay 元素为空 | 删除 null 元素或补全声明 |
| `DP209` | overlay.icon 未知 | 使用规范图标别名或 glyph:XXXX 形式 |
| `DP210` | overlay.cellAnchor 未知 | 使用规范九宫格锚点 |
| `DP211` | overlay.units 非法 | units 仅支持 cell 或 px |
| `DP212` | overlay.commandId 非法 | shell.open: 目标形式不合法 |
| `DP213` | 条目 commandId 非法 | shell.open: 目标形式不合法 |
| `DP214` | spanCols 越界 | spanCols 取值 [1, 12] |
| `DP215` | spanRows 越界 | spanRows 取值 [1, 16] |
| `DP216` | cellAnchor 未知 | 使用规范九宫格锚点（topCenter 等） |
| `DP217` | items.source 未知 | 使用规范数据源（fs/sourced/perf/media/static） |
| `DP218` | static 数据源缺少 items | items.source=static 时必须提供 items 数组 |
| `DP219` | action 非法 | v1 仅支持 action=open |
| `DP220` | orderField/enabledField 用于不支持的数据源 | 仅 items.source=sourced（或旧值 perf）支持 |
| `DP221` | hiddenField 用于不支持的数据源 | hiddenField 仅 items.source=fs 支持 |
| `DP222` | hiddenField 引用不存在的设置键 | 在 settings.fields 中声明对应 key |
| `DP223` | hiddenField 引用的设置项类型错误 | hiddenField 必须引用 type=toggle 的设置项 |
| `DP224` | button 缺少 command | button 原语必须声明 command |
| `DP225` | value/progress 缺少 field | value/progress 必须声明 field |
| `DP226` | text 原语缺少 text | text 原语必须提供非空 text |

## settings（DP3xx）

| 错误码 | 含义 | 修复提示 |
| ---- | ---- | ---- |
| `DP301` | settings.fields[].key 缺失 | 每个设置项必须声明唯一 key |
| `DP302` | settings.fields[].key 重复 | 同一 manifest 内设置键不得重复 |
| `DP303` | settings.fields[].type 未知 | 使用规范设置类型 |
| `DP304` | settings.fields[].label 缺失 | 为设置项填写显示标签 label |
| `DP305` | sourcedItems 缺少 orderField | type=sourcedItems 必须声明 orderField |
| `DP306` | sourcedItems 缺少 enabledField | type=sourcedItems 必须声明 enabledField |
| `DP307` | select 缺少 options | type=select 必须提供 options |
| `DP308` | multiSelect 缺少选项来源 | type=multiSelect 需要 options 或 optionsSource |
| `DP309` | optionsSource 格式非法 | 应为点分标识符，如 media.apps |

## dialogs（DP4xx）

| 错误码 | 含义 | 修复提示 |
| ---- | ---- | ---- |
| `DP401` | 对话框为空 | 删除 null 对话框或补全声明 |
| `DP402` | 对话框 id 缺失 | 每个对话框必须声明 id |
| `DP403` | 对话框 id 格式非法 | 仅允许字母/数字/点/下划线/连字符 |
| `DP404` | 对话框 id 重复 | 同一 manifest 内对话框 id 不得重复 |
| `DP405` | 对话框 columns 越界 | columns 取值 [1, 12] |
| `DP406` | 对话框 rows 越界 | rows 取值 [1, 16] |
| `DP407` | 对话框 elements 为空 | 至少声明一个元素 |
| `DP408` | 对话框元素为空 | 删除 null 元素或补全声明 |
| `DP409` | 对话框元素 type 未知 | 使用规范控件类型 |
| `DP410` | 对话框元素 col/row 为负 | col/row 须 >= 0 |
| `DP411` | 对话框元素 spanCols 越界 | spanCols 取值 [1, 12] |
| `DP412` | 对话框元素 spanRows 越界 | spanRows 取值 [1, 16] |
| `DP413` | 对话框元素越出功能格 | 满足 col+spanCols<=columns 且 row+spanRows<=rows |
| `DP414` | 对话框元素 bind 未知 | 使用规范绑定源 |
| `DP415` | list 控件缺少 bind | list 控件必须声明数据源绑定 |
| `DP416` | button 控件缺少 action | button 控件必须声明 action 命令 |
| `DP417` | toggle/input 控件缺少 key 或 bind | 声明 key 或 bind 其一 |
| `DP418` | 对话框元素 icon 未知 | 使用规范图标别名或 glyph:XXXX 形式 |

## zones（DP5xx）

| 错误码 | 含义 | 修复提示 |
| ---- | ---- | ---- |
| `DP501` | zones 声明了未知开放区 | 允许 top/bottomRight/left/right（对应 2/5/8/9 区） |
| `DP502` | zones.<key> 为空 | 补全槽位声明或删除该键 |
| `DP503` | buttons 仅支持 top 区 | 把按钮组移到 zones.top 或改用单按钮槽位 |
| `DP504` | 按钮组超过 5 个 | 最多声明 5 个按钮 |
| `DP505` | 按钮项为空 | 删除 null 按钮或补全声明 |
| `DP506` | 按钮 icon 非法 | 使用规范图标别名 |
| `DP507` | 按钮 commandId 缺失 | 为按钮声明 commandId |
| `DP508` | 按钮 commandId 非法 | shell.open: 目标形式不合法 |
| `DP509` | zone.icon 非法 | 使用规范图标别名 |
| `DP510` | zone.commandId 缺失 | 为槽位声明 commandId |
| `DP511` | zone.commandId 非法 | shell.open: 目标形式不合法 |

## provider（DP6xx）

| 错误码 | 含义 | 修复提示 |
| ---- | ---- | ---- |
| `DP601` | provider.kind 未知 | 允许 declarative / native / module / script |
| `DP602` | provider.file 缺失 | kind 非 declarative 时必须声明包内实现文件路径 |
| `DP603` | provider.file 路径非法 | 必须是包内相对路径，不得包含 .. 或绝对路径 |
| `DP604` | provider.minRuntimeVersion 格式非法 | 须为形如 1.0.0 的三段式版本号 |

## 文件读取与解析（DP7xx）

| 错误码 | 含义 | 修复提示 |
| ---- | ---- | ---- |
| `DP701` | 目录缺少 manifest.json | 在组件目录下提供 manifest.json |
| `DP702` | 路径不存在 | 检查传入的 manifest / 目录 / zip 路径 |
| `DP703` | 读取失败 | 检查文件权限与编码 |
| `DP704` | manifest.json 解析失败 | 修正 JSON 语法 |
| `DP705` | manifest.json 无法解析 | 确认顶层为 JSON 对象 |

## 命令行（CLIxxx）

| 错误码 | 含义 | 修复提示 |
| ---- | ---- | ---- |
| `CLI001` | 未知命令 | 运行 dp --help 查看可用命令 |
| `CLI002` | 命令行用法错误 | 检查参数拼写与必填参数（dp --help） |
| `CLI004` | 命令行环境错误 | 检查路径、权限与运行环境 |
| `CLI005` | 无头渲染失败 | 查看 issues[].message 或 --verbose 的 provider 日志，确认 manifest 与载体可用 |
| `CLI006` | 快照回归失败 | 查看差异明细（结构 JSON Pointer 或像素差异图 __snapshots__/<case>.diff.png）；确认是有意变更后运行 dp test --update 更新基线 |

