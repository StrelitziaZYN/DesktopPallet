# 为什么改插件常要动 Core/Host：原因分析与避免过度编辑的清单

> 2026-12-24 复盘（基于 rebuild-r1 HEAD `a07bd1f` 与本次媒体控制 / 系统资源 / 对话框修复）。
> 目的：说明“改一个声明式插件却要改 Core 或 Host 架构内代码”的系统性原因，并给出可执行的收敛清单。

## 一、直接原因（本次复盘实证）

| # | 现象 | 根因 | 证据（文件:行） |
| --- | --- | --- | --- |
| 1 | 系统资源设置页只剩一个齿轮行 | 宿主 `BuildSettingsFrame` 先 `f.Type.ToLowerInvariant()`，但 switch 用了驼峰 `case "perfItems"` / `case "multiSelect"` → 永远落 `default` | `DeclarativeWidgetComponent.cs`（已改为 `perfitems`/`multiselect`） |
| 2 | 媒体源切换后仍控制旧源 | 宿主直接写实例存储文件，但组件内 `InstanceStore` 只在构造时读盘；`SelectedSession()` 找不到 `selectedApp` 又静默回退“正在播放” → 永远 MSEdge | `InstanceStore.cs`（新增 `TryReloadIfChanged`/`LastWriteUtc`）、`DeclarativeWidgetComponent.SelectedSession` |
| 3 | 媒体源弹窗数据不刷新、选中不生效 | 弹窗是宿主手写自绘窗口 + 复用旧窗口不刷新；会话变化无订阅；宿主 `ApplyMediaSource` 整机 `Reload()` | 已改为统一声明式 `DialogWindow(MediaSource)` + `DialogRenderer.DrawSpec`，删除 `MediaSourceDialog.cs` |
| 4 | 媒体控制出现灰框 / 封面不随格变化 | `WidgetRenderer.DrawElement` 固定给图标盒留高并画灰色占位；封面尺寸取 `IconSize` 而非格矩形 | `WidgetRenderer.cs`、`WidgetScene.Iconless`、`WidgetGrid.FitCellContent(hasIcon)` |
| 5 | 对话框透底 / 原生子控件不可见 | `WS_EX_NOREDIRECTIONBITMAP` + DComp 下 GDI 原生子窗口不可靠 → 全部自绘 | `DialogWindow`/`DialogRenderer` 无原生子窗口 |
| 6 | 声明式对话框 `dialogs[]` 写了但没真正用上 | `DialogRenderer.DrawSpec` 无调用方（死代码），弹窗只拿它取文案；控件绘制能力（列表悬停/滚动/选中/按钮状态）缺失 | 现 `DrawSpec` 为完整帧入口，`DialogControlData` 补齐列表/按钮状态 |

**结论：插件能声明什么，宿主就必须有对应的“通用执行器”。** 只要插件的某个 UI/行为在宿主里没有通用实现，agent 就只能去 Host 里加分支、改窗口、改渲染器——这就是“改插件要动架构”的结构性来源。

## 二、结构性原因（为什么容易过度编辑）

1. **声明式是“解释器”，扩展点写在宿主 switch 里**：`DeclarativeWidgetComponent.AppendPrimitive / BuildSettingsFrame` 用类型字符串 switch；新增控件/字段类型必须改 Host 与 Core 校验器（`WidgetSpecLinter` 枚举、schema、文档）→ 一次插件需求牵动 4 处。
2. **“数据面”语义分散**：媒体、性能、文件夹、设置存储分别由 `MediaProbe`、`SystemPerformanceProbe`、`FolderReader`、`InstanceStore` 提供；插件只声明 `bind: media.sessions` 之类的名字，但解析、缓存、刷新、持久化都在 Host 各写一份。
3. **存储没有单一真源同步**：宿主直接写实例存储文件，组件自身缓存 `InstanceStore` 内存副本 → 外部写回不可见（本次 bug 2）。
4. **弹窗/对话框历史上是手写窗口，没有统一引擎**：声明式对话框规范（v2.1）只做了一半（`DialogSpec` 对象存在但 `DrawSpec` 无调用方），所以媒体源弹窗只能手写 `MediaSourceDialog`（835 行自绘），一改就要动窗口和渲染。
5. **宿主 UI 与插件 UI 两套绘制原语**：托盘走 `WidgetRenderer`+`DisplayList`，对话框走 `DialogRenderer`，组件管理又一套 `WidgetManagerLayoutCalc`——同类控件（列表/按钮/开关/滚动条）各画一遍，插件要统一风格就得改多处。
6. **规范字段枚举与校验硬编码**：`DialogElementTypes`/`DialogBinds`/`SettingTypes`/schema/文档/`WidgetLayoutSpec.AllowedIcons` 都是并列清单，加一个字段要同步 5~6 处，漏一处就是“静默不生效”（bug 1 的根因类型）。
7. **没有“插件可观测性/回归测试”**：`--lint` 只校验 JSON 形状，不校验“宿主是否真的按声明渲染/响应”；声明与实现漂移只能靠用户截图发现。
8. **AOT/单文件约束与 COM/Win32 细节集中**：窗口壳（DPI、主题、DWM、输入法、消息循环）都在 `DialogWindow`/`WidgetWindow`，任何对话框需求都会碰这些大文件（1900+/2500+ 行），agent 很容易顺手改到无关逻辑。

## 三、避免过度编辑的清单（按优先级）

### P0 机制层（收益最大，防下次再“改插件动架构”）

- [ ] **把宿主 switch 变成“声明→通用执行器”映射表**：`WidgetPrimitiveRegistry`（type → 处理器）、`DialogControlRegistry`（type → painter/interactive）、`SettingFieldRegistry`（type → 渲染器）。新增插件特性只注册新处理器，不动已有窗口/渲染器。
- [ ] **类型名统一规范**：枚举字符串全部小写（`perfitems`/`multiselect`），或统一用 `StringComparer.OrdinalIgnoreCase` 比较；Core 校验与 Host 执行读同一常量表，禁止两处各写一份字符串。
- [ ] **数据源 `bind` 单一实现**：新建 `HostDataSources`（`media.sessions` / `selectedApp` / `folderPath` / `showHidden` / `perf.items`），弹窗、设置页、托盘共用；新增 bind 只加一个 provider。
- [ ] **存储单一真源**：`InstanceStore` 对外写回后广播（`Changed` 事件或时间戳检测），组件不再依赖“自身只构造一次”；宿主写回必须走 `InstanceStore` 而不是裸写文件（本次已补 `TryReloadIfChanged`，建议升级为事件）。
- [ ] **声明式对话框成为唯一弹窗引擎**：`DialogWindow` 只保留窗口壳 + 输入；所有弹窗（创建托盘 / 更改路径 / 媒体源 / 将来导入器 / 全局设置）都由 `DialogSpec → DialogRenderer.DrawSpec → DialogControlPainter → DisplayList` 渲染，不再新增手写对话框类。
- [ ] **删除/合并重复绘制原语**：`WidgetRenderer` 与 `DialogRenderer` 的列表行、按钮、开关、滚动条收敛到一个 `ControlPainter`（同一 `DisplayEntryState`、同一 `Fluent2` 色板），插件视觉规则只改一处。

### P1 工程层（限制 AI agent 改动面）

- [ ] **改动面白名单（目录所有权）**：`publish/widget-v3/*/manifest.json` 的改动不允许触碰 `src/DesktopPallet.Core`；只有“规范演进”类任务才允许同时改 Core+Hook，并要求在 commit message 写明“规范变更 + 同步点清单”。
- [ ] **一份“声明字段 → 宿主实现”对照表**：新增 `docs/plugin-spec-v1.md` §12 的 `implemented-by` 列（如 `bind: media.sessions → HostDataSources.MediaSessions`），lint 文档生成时校验“声明已实现”。
- [ ] **`--lint --strict` 增加语义校验**：不仅校验形状，还调用宿主对应的解析器（如 `DialogControlData` 构造不抛异常、每个 `dialogs[].elements` 在 `DialogControlPainter` 有 case 分支）；新增控件必须同时更新 lint 与 painter，否则 CI 失败。
- [ ] **防止声明漂移的冒烟测试**：`--list-widgets` 增加“渲染一次每个 manifest 的 dialogs（offscreen / 1×N）并断言元素数与类型被处理”；零依赖 runner 即可。
- [ ] **交互状态机抽成可测模块**：`MediaSourceDialogHost`（本次已创建）就是样例——纯状态机、无 UI 依赖，单测覆盖键盘导航/滚动/选中；窗口壳不承担业务逻辑。
- [ ] **AGENTS / CODEOWNERS 风格约束**：给 repo 写一份 `AGENTS.md`，列出“改插件时禁止改动的文件/目录”“允许改动的入口文件”，让 agent 在计划阶段先对照。

### P2 规范与清理（防止再膨胀）

- [ ] **规范字段收敛**：`x/y/w/h` 元素层坐标（本次按钮用它缩到 92×34）应写进 §12 的示例，避免插件作者为了“按钮不像方块”去改宿主画法。
- [ ] **删死代码**：`DialogRenderer.DrawSpec` 之前的无调用状态、`ExtWindowLayout.MediaSourceFallbackCells`（若确认不再用）、`RenderFrame` 过时注释、`docs/MIGRATION_ROADMAP.md` 里“MediaSourceDialog 手写布局”的现状描述。
- [ ] **同步文档**：`docs/plugin-spec-v1.md` §12 补“mediaSource 弹窗走统一 DialogWindow + DrawSpec；按钮建议用 x/y/w/h 收缩”；`docs/de/` 无需。
- [ ] **提交规范**：Conventional Commits 前缀区分 `feat(plugin)`（只动 manifest）/ `feat(host)`/`feat(core)`/`feat(spec)`；revert 时优先 revert 宿主变更而不是插件。
- [ ] **避免大窗口文件继续膨胀**：`DialogWindow` 1900+ 行、`WidgetWindow` 2500+ 行是 agent 误改高发区；按功能拆 partial，只保留“壳/消息分发”。

## 四、本次“改插件→改 Host”清单（复盘对照）

| 需求 | 实际改动 | 若按新清单应只需 |
| --- | --- | --- |
| 系统资源设置页显示指标 | 修 `DeclarativeWidgetComponent` case 大小写 | 无需改 Host（修的是 bug；规范示例应覆盖） |
| 媒体源切换不生效 | `InstanceStore` 热读 + `SelectedSession` 不再静默回退 + `MediaProbe.Control` 返回实际目标 + `MediaProbe.Log` 接日志 | `HostDataSources` + `InstanceStore` 事件（一次性基建） |
| 媒体源弹窗 | 删除 `MediaSourceDialog`，接入 `DialogWindow(MediaSource)` + `DrawSpec` + `DialogControlPainter` 列表/按钮能力 | 仅 `dialogs["mediaSource"]` 声明（+ 宿主已有能力） |
| 媒体灰框/封面缩放 | `WidgetRenderer.DrawElement`、`WidgetGrid.FitCellContent`、`WidgetWindow.RequestVisibleIcons` | 插件声明 `icon` 或宿主统一条目渲染规则（一次性） |
| 更改路径 1×4 + 保存图标 | `ExtWindowLayout.CreateTrayCells`、`DialogLayoutCalculator`、`DialogRenderer.Draw` | 宿主编辑器对话框（非插件化，合理） |

## 五、结论

“改插件要改 Core/Host”不是个别 agent 的过度编辑，而是**声明式只覆盖了“数据形状”，没有覆盖“执行器”**：
只要宿主里没有通用执行器/数据源/状态同步，插件的每条新需求都会被翻译成宿主代码改动。
按 P0 的注册表 + 数据源 + 弹窗统一 + 存储单一真源做完，新增插件功能应主要落在 `manifest.json` 与“注册一项处理器”，把 AI agent 的改动面限制在可审的小范围。
