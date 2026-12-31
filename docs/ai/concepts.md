# 模型概念速览（docs/ai/concepts.md）

> 目标：用最短篇幅建立 DesktopPallet 的心智模型。字段细节见 [../spec-fields.md](../spec-fields.md)，规范语义见 [../plugin-spec-v1.md](../plugin-spec-v1.md)，需求落点见 [change-map.md](change-map.md)。

## 1. 系统分层

| 层 | 工程 | 职责 |
| ---- | ---- | ---- |
| 契约层 | `DesktopPallet.Core` | manifest 模型、`WidgetSpecLinter` 校验、布局/几何、错误码目录、配置存储 |
| Provider SDK | `DesktopPallet.ProviderSdk` | `ProviderRunner`（provider 进程入口）、`DeclarativeFrameEngine`（声明式出帧）、管道协议读写 |
| 舞台 | `DesktopPallet.Host` | 桌面嵌入、托盘窗口、Direct2D/DComp 渲染、Shell 交互、设置与对话框 |
| 模块宿主 | `DesktopPallet.ProviderHost` | 共享底座 `provider-host.exe`，`ModuleRegistry` 静态注册官方模块 |
| 模块 provider | `DesktopPallet.Providers.*` | 进程外能力模块（clipboard / media / system-resource / notes / focus-timer / folder-tray / shiji） |
| 命令行 | `DesktopPallet.Cli` | 独立 CLI `dp`（`lint` / `pack`，只引 `Core`，不引 `Host`） |

数据流：`manifest.json` → `dp lint` → 载体出帧（进程内声明式引擎 / `provider-host --module <id>` / 原生 `provider.exe`）→ `WidgetFrame` → `DisplayList` → 宿主渲染。

## 2. 组件与载体

- 一个组件 = 一个 `manifest.json`（可另带 provider 实现文件）。`id` 全局唯一、`version` 为 `x.y.z`。
- 载体由 `provider.kind` 决定（省略 = `declarative`）：

| kind | 含义 | 何时选 |
| ---- | ---- | ---- |
| `declarative` | 仅清单，宿主通用原语渲染 | 静态文本、条目、进度、按钮等纯展示/轻交互 |
| `module` | 清单 + 模块文件，由 `provider-host.exe --module <id>` 承载（官方模块静态注册在 `ProviderHost/ModuleRegistry.cs`） | 官方/内置能力，可声明 `minRuntimeVersion` |
| `native` | 清单 + 自带 `provider.exe`（任意语言），走长度前缀 JSON 管道协议 | 第三方需要逻辑/外部数据，零框架锁定 |
| `script` | 预留，lint 可过但运行期拒绝 | 不要使用 |

## 3. 声明式 UI 的层次

1. **外框（8+1 区）**：宿主固定提供 1 返回、3 关闭、4 滚动条、6 状态栏、7 设置；插件可声明 `zones` 的 `top`(2)、`bottomRight`(5)、`left`(8)、`right`(9)。
2. **功能格矩阵**：`columns × rows` 个标准单元格（与桌面图标网格同度量）。每个原语默认占 1×1，可用 `spanCols` / `spanRows` 跨格，`cellAnchor` 指定在所占区域内的九宫格落点（默认 `topCenter`）；宿主按声明顺序行优先寻找首个可用连续区域，避免重叠。
3. **原语（`ui.primitives[]`）**：`items`、`text`、`button`、`value`、`progress`、`media`、`media-control`。每个原语产出一组格子内容（图标 + 主文本 + 副文本 + 进度值）。
4. **条目**：`items.source=static` 内联条目；`fs`/`perf`/`media` 由宿主读真实数据。条目字段：`text`、`subText`、`icon`、`value`（0..1 进度，`-1` 不显示）、`commandId`、`tooltip`、布局覆盖。

交互：`button.command`、条目/覆盖层 `commandId`、`zones.*.commandId` 回传给 provider；`shell.open:` 前缀由宿主直接执行（仅 `https?://`、`ms-settings:`、`explorer.exe` 或已存在的绝对路径）。`capabilities` 只用于组件管理的能力预览，不做运行时门控。

## 4. 校验工具链

- **单一校验器**：`dp lint` 与宿主加载期共用 `Core/Widgets/WidgetSpecLinter.cs` 同一套规则，错误码 `DPxxx` 来自 `Core/Widgets/LintIssue.cs` 的 `LintIssueCatalog`。
- **机器可读输出**：`--json` 输出统一信封 `{ schemaVersion, ok, command, subject, issues[], data{} }`，每条 issue 为 `{ code, severity, path, message, hint }`；人类文本走 stderr；退出码 `0` 成功 / `1` 校验失败 / `2` 用法错误 / `4` 环境错误。
- **打包**：`dp pack --dir <dir> --out <x.zip>` 先 lint 后打包，同输入 zip 字节一致。
- **文档不漂移**：`tools/SpecCheck` 校验 schema 枚举 ↔ C# 枚举、spec 字段名、错误码目录；`--write` 重生成 `docs/spec-fields.md`、`docs/errors.md`。
- **画面效果不在自动断言内**：部署后由用户目视验收；写代码时不要为“预览”在宿主之外再造渲染路径。

## 5. 不变量与禁区

- 规范与 provider 契约**只增不改**：新字段带默认值，旧 manifest 不失效；UI 语义扩展（如 `ListRowHeight`、`ValueSuffix`、`FontScale`）同样带默认。
- 对话框纯自绘（`WS_EX_NOREDIRECTIONBITMAP` + DComp），禁止 GDI 子窗口。
- 纯声明式组件不得依赖脚本；需要逻辑时走 `provider` 契约，不要试图绕过 lint 或宿主校验。
- 部署与安装约定见 [../CONFIGURATION.md](../CONFIGURATION.md) 与 [../../widgets/README.md](../../widgets/README.md)。
