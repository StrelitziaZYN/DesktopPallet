# 模型概念速览（docs/ai/concepts.md）

> 目标：用最短篇幅建立 DesktopPallet 的心智模型。字段细节见 [../spec-fields.md](../spec-fields.md)，规范语义见 [../plugin-spec-v1.md](../plugin-spec-v1.md)。

## 1. 系统分层

| 层 | 工程 | 职责 |
| ---- | ---- | ---- |
| 契约层 | `DesktopPallet.Core` | manifest 模型、`WidgetSpecLinter` 校验、布局/几何、错误码目录、配置存储 |
| Provider SDK | `DesktopPallet.ProviderSdk` | 共享底座协议、`ProviderRunner`、`DeclarativeFrameEngine`、`PreviewFixture`/`PreviewClock` |
| 舞台 | `DesktopPallet.Host` | 桌面嵌入、托盘窗口、Direct2D/DComp 渲染、Shell 交互、设置与对话框 |
| 模块 provider | `DesktopPallet.Providers.*` | 进程外能力模块（clipboard / media / system-resource / notes / focus-timer / folder-tray / shiji） |
| 离屏工具 | `DesktopPallet.Render` + `DesktopPallet.Cli` | 无头取帧、PNG 光栅、快照比对，输出独立 CLI `dp`（不引用 `Host`） |

数据流：`manifest.json` → lint → 载体出帧（进程内声明式引擎或 `provider-host` / `native provider.exe`）→ `WidgetFrame` → `DisplayList` → 渲染文档（JSON）或离屏 PNG。

## 2. 组件与载体

- 一个组件 = 一个 `manifest.json`（可另带 provider 实现文件）。`id` 全局唯一、`version` 为 `x.y.z`。
- 载体由 `provider.kind` 决定（省略 = `declarative`）：

| kind | 含义 | 何时选 |
| ---- | ---- | ---- |
| `declarative` | 仅清单，宿主通用原语渲染 | 静态文本、条目、进度、按钮等纯展示/轻交互 |
| `module` | 清单 + 模块文件，由 `provider-host.exe --module <id>` 承载 | 官方/内置能力，可声明 `minRuntimeVersion` |
| `native` | 清单 + 自带 `provider.exe`（任意语言），走长度前缀 JSON 管道协议 | 第三方需要逻辑/外部数据，零框架锁定 |
| `script` | 预留，lint 可过但运行期拒绝 | 不要使用 |

## 3. 声明式 UI 的层次

1. **外框（8+1 区）**：宿主固定提供 1 返回、3 关闭、4 滚动条、6 状态栏、7 设置；插件可声明 `zones` 的 `top`(2)、`bottomRight`(5)、`left`(8)、`right`(9)。
2. **功能格矩阵**：`columns × rows` 个标准单元格（与桌面图标网格同度量）。每个原语默认占 1×1，可用 `spanCols` / `spanRows` 跨格，`cellAnchor` 指定在所占区域内的九宫格落点（默认 `topCenter`）；宿主按声明顺序行优先寻找首个可用连续区域，避免重叠。
3. **原语（`ui.primitives[]`）**：`items`、`text`、`button`、`value`、`progress`、`media`、`media-control`。每个原语产出一组格子内容（图标 + 主文本 + 副文本 + 进度值）。
4. **条目**：`items.source=static` 内联条目；`fs`/`perf`/`media` 由宿主读真实数据。条目字段：`text`、`subText`、`icon`、`value`（0..1 进度，`-1` 不显示）、`commandId`、`tooltip`、布局覆盖。

交互：`button.command`、条目/覆盖层 `commandId`、`zones.*.commandId` 回传给 provider；`shell.open:` 前缀由宿主直接执行（仅 `https?://`、`ms-settings:`、`explorer.exe` 或已存在的绝对路径）。`capabilities` 只用于组件管理的能力预览，不做运行时门控。

## 4. 镜像与无头验证

- **deterministic by default**：`dp render` / `dp test` 不创建窗口、不接触桌面；`system-resource` / `clipboard` / `media-control` 默认返回空夹具，`--fixture <json>` 注入数据（`perf` / `clipboard` / `media.sessions`），`--live` 才读真实数据。
- **固定时钟**：默认 `2026-01-02T12:00:00+08:00`（`DESKTOPPALLET_NOW`），`--now <ISO8601>` 覆盖，provider 的 `PreviewClock` 时间调用随此变化。
- **两套输出**：`--out x.json` 是渲染文档（`schemaVersion`、`manifest`、`viewport`、`fixtureMode`、`frame`、`displayList`，几何结构可断言）；`--out x.png` 是软件光栅（D2D + DWrite，96 DPI）。**以 DisplayList 结构为主门禁，PNG 辅助**：离屏 PNG 不复刻 Liquid Glass/动画/封面位图，不承诺与宿主逐像素一致（规则见 [../HEADLESS_RENDER.md](../HEADLESS_RENDER.md) §7）。
- **快照回归**：`dp test` 读取 `preview/cases.json`，先比 JSON 结构（JSON Pointer 差异），再比 PNG（单通道容差默认 8、允许差异像素占比默认 0.002，失败产出 `.diff.png`）。

## 5. 不变量与禁区

- 规范与 provider 契约**只增不改**：新字段带默认值，旧 manifest 不失效。
- 无头渲染器不引用 `DesktopPallet.Host`，也不改动宿主渲染路径；渲染差异在 `DesktopPallet.Render` 内消化。
- 纯声明式组件不得依赖脚本；需要逻辑时走 `provider` 契约，不要试图绕过 lint 或宿主校验。
- 部署与安装约定见 [../CONFIGURATION.md](../CONFIGURATION.md) 与 [../../widgets/README.md](../../widgets/README.md)。
