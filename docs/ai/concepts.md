# 模型概念速览（docs/ai/concepts.md）

> 目标：用最短篇幅建立 DesktopPallet 的心智模型。字段细节见 [../spec-fields.md](../spec-fields.md)，规范语义见 [../plugin-spec-v1.md](../plugin-spec-v1.md)，需求落点见 [change-map.md](change-map.md)。

## 1. 系统分层

| 层 | 工程 | 职责 |
| ---- | ---- | ---- |
| 契约层 | `DesktopPallet.Core` | manifest 模型、`WidgetSpecLinter` 校验、布局/几何、错误码目录、配置存储 |
| Provider SDK | `DesktopPallet.ProviderSdk` | `ProviderRunner`（provider 进程入口）、`DeclarativeFrameEngine`（声明式出帧）、管道协议读写 |
| 舞台 | `DesktopPallet.Host` | 桌面嵌入、托盘窗口、Direct2D/DComp 渲染、Shell 交互、设置与对话框 |
| 模块宿主 | `DesktopPallet.ProviderHost` | 共享底座 `provider-host.exe`，`ModuleRegistry` 静态注册官方模块与 `@declarative` 通用声明式模块 |
| 模块 provider | `DesktopPallet.Providers.*` | 进程外能力模块（clipboard / media / system-resource / notes / focus-timer / folder-tray / shiji） |
| 命令行 | `DesktopPallet.Cli` | 独立 CLI `dp`（`lint` / `pack`，只引 `Core`，不引 `Host`） |

数据流：`manifest.json` → `dp lint` → 进程外载体出帧（`provider-host --module <id | @declarative>` / 原生 `provider.exe`）→ `WidgetFrame` → `DisplayList` → 宿主渲染。宿主进程内不保留声明式引擎副本。

## 2. 组件与载体

- 一个组件 = 一个 `manifest.json`（可另带 provider 实现文件）。`id` 全局唯一、`version` 为 `x.y.z`。
- 载体由 `provider.kind` 决定（省略 = `declarative`）：

| kind | 含义 | 何时选 |
| ---- | ---- | ---- |
| `declarative` | 仅清单，由 `provider-host.exe --module @declarative` 的通用声明式引擎按其静态基础帧出帧 | 静态文本、条目、进度、按钮等纯展示/轻交互 |
| `module` | 清单 + 模块文件，由 `provider-host.exe --module <id>` 承载（官方模块静态注册在 `ProviderHost/ModuleRegistry.cs`） | 官方/内置能力，可声明 `minRuntimeVersion` |
| `native` | 清单 + 自带 `provider.exe`（任意语言），走长度前缀 JSON 管道协议 | 第三方需要逻辑/外部数据，零框架锁定 |

## 3. 单一画面模型

1. **一帧只有一种定义**：`WidgetFrame`。`manifest.ui` 就是一张静态基础帧（与运行期帧同型）；声明式引擎克隆它作首帧，插件 provider 在 `BuildFrame` 中改写它（改 `items`/`slots`/`topButtons`/`status`）。不再有 `primitives`/`zones` 等第二套词汇。
2. **外框（8+1 区）**：宿主固定提供 1 返回、3 关闭、4 滚动条、6 状态栏、7 设置；插件经帧的 `slots` 声明 `top`(2)、`bottomRight`(5)、`left`(8)、`right`(9) 槽位，经 `topButtons` 声明区 2 顶中按钮组（最多 5 个）。
3. **功能格矩阵**：`columns × rows` 个标准单元格（与桌面图标网格同度量）。每个条目默认占 1×1，可用 `spanCols` / `spanRows` 跨格，`cellAnchor` 指定九宫格落点（默认 `topCenter`）；宿主按声明顺序行优先装箱，避免重叠。
4. **条目与元素**：条目字段 `text`/`subText`/`icon`/`value`/`commandId`/`tooltip`/`target`/`action`/`anim`；需要复合布局时条目声明 `elements[]`（相对合并矩形的坐标或格偏移 + 文本/图标/控件语义，`commandId` 非空即可交互）。
5. **资源与表现力（R1–R3）**：图标/图片/序列帧一律来自 zip 的 `assets/`（内置图标包 `dp.chrome-icons` 提供别名与单色蒙版，宿主按主题着色）；元素支持 `image` 图片、`rect`/`ellipse`/`line`/`polyline`/`arc` 矢量图元与 `sprite` 序列帧；`key`/`pivot`/`transform`/`transition`/`hit` 提供元素级变换、帧间平滑过渡与命中控制。核心与宿主不含图标、字体、位图或文案内容。

交互：条目/元素 `commandId`、`slots`/`topButtons` 的 `commandId` 回传给 provider；`shell.open:` 前缀由宿主直接执行（仅 `https?://`、`ms-settings:`、`explorer.exe` 或已存在的绝对路径）。

## 4. 校验工具链

- **单一校验器**：`dp lint` 与宿主加载期共用 `Core/Widgets/WidgetSpecLinter.cs` 同一套规则，错误码 `DPxxx` 来自 `Core/Widgets/LintIssue.cs` 的 `LintIssueCatalog`。
- **机器可读输出**：`--json` 输出统一信封 `{ schemaVersion, ok, command, subject, issues[], data{} }`，每条 issue 为 `{ code, severity, path, message, hint }`；人类文本走 stderr；退出码 `0` 成功 / `1` 校验失败 / `2` 用法错误 / `4` 环境错误。
- **打包**：`dp pack --dir <dir> --out <x.zip>` 先 lint 后打包，同输入 zip 字节一致。
- **文档不漂移**：`tools/SpecCheck` 校验 schema 枚举 ↔ C# 枚举、spec 字段名、错误码目录；`--write` 重生成 `docs/spec-fields.md`、`docs/errors.md`。
- **画面效果不在自动断言内**：部署后由用户目视验收；写代码时不要为“预览”在宿主之外再造渲染路径。

## 5. 不变量与禁区

- 契约 v3 起允许破坏性变更（已收敛为单一画面模型、4 op 管道、响应只写 `frameData`）；此后新增字段仍带默认值，旧 manifest 不失效；UI 语义扩展（如 `ListRowHeight`、`ValueSuffix`、`FontScale`）同样带默认。
- 对话框纯自绘（`WS_EX_NOREDIRECTIONBITMAP` + DComp），禁止 GDI 子窗口。
- 纯声明式组件不得依赖脚本；需要逻辑时走 `provider` 契约，不要试图绕过 lint 或宿主校验。
- 部署与安装约定见 [../CONFIGURATION.md](../CONFIGURATION.md) 与 [../../widgets/README.md](../../widgets/README.md)。
