# DesktopPallet 架构入口

> 本页是**阅读代码的导航图**：项目分层、关键契约所在位置、改动常落点。  
> 首次接手 / AI 助手先读根目录 [AGENTS.md](../AGENTS.md)（4 KB 内）与 [llms.txt](../llms.txt)；随后按需求查 [docs/ai/change-map.md](ai/change-map.md)（需求 → 必改文件 → 联动 → 验证）；概念与编写手册见 [docs/ai/](ai/concepts.md)。  
> 插件格式与资源/变换/图元规范见 [plugin-spec-v1.md](plugin-spec-v1.md) 与 [schema/widget-manifest.schema.json](schema/widget-manifest.schema.json)，变更历史见 [CHANGELOG.md](CHANGELOG.md)。研究类与历史路线文档已清理，结论收敛到本页与规范。

## 1. 分层一览

| 层 | 项目 | 职责 | 规模 |
| -- | ---- | ---- | ---- |
| 契约/几何 | `src/DesktopPallet.Core` | 配置模型、布局几何、插件契约 DTO（ABI 与单一画面模型 `WidgetFrame`）、`WidgetSpecLinter` 与错误码目录、资源/图标/变换契约 | 14 个 `.cs` |
| 框架 SDK | `src/DesktopPallet.ProviderSdk` | `ProviderRunner`（4 op 管道循环）、`Shared/DeclarativeFrameEngine`（声明式引擎唯一实现，宿主不再编入副本） | 3 个 `.cs`（+ 共享源码链接） |
| 舞台 | `src/DesktopPallet.Host` | 组件框架、Direct2D/DComp 渲染、窗口/托盘元素化、Shell 交互、设置与对话框、资源存储/图标注册/过渡调度 | 58 个 `.cs` |
| 模块宿主 | `src/DesktopPallet.ProviderHost` | 共享底座 `provider-host.exe`：`ModuleRegistry` 静态注册官方模块与 `@declarative` 通用声明式模块，按 `--module <id>` 分发 | 3 个 `.cs` |
| 插件 provider | `src/DesktopPallet.Providers.*` | 进程外 `provider.exe` 业务源码（随 `provider-host.exe` 编入镜像，亦可独立构建），经 `Providers/ProviderProtocol.cs`（`ProviderPipe`）与宿主 `ExternalProvider` 通信 | 3–8 个 `.cs`/项 |
| 命令行 | `src/DesktopPallet.Cli` | 独立 `dp`（`lint` / `pack`，JSON 信封与稳定退出码），只引 `Core`，不引 `Host` | 3 个 `.cs` |
| 插件声明 | `publish/widget-v3/<name>/manifest.json` | 纯声明式 UI/设置/对话框/文本；无脚本 | — |

宿主**只留舞台 + provider 契约**，不含任何插件业务代码；插件业务全部在 `Providers.*` 进程外实现。

## 2. 代码导览

### Host（`src/DesktopPallet.Host`）

| 路径 | 内容 |
| ---- | ---- |
| `Framework/` | 宿主内组件框架：`IWidgetComponent.cs`、`IWidgetProvider.cs`、`WidgetContracts.cs`、`WidgetProviderAdapter.cs`、`WidgetRegistry.cs`、`InstanceStore.cs`、`WidgetBlobStore.cs`、`PackageAssetStore.cs`（R1 包内资源根）、`IconRegistry.cs`（R1b 图标别名解析） |
| `Providers/` | 进程外 provider 宿主侧：`ProviderProtocol.cs`（长度前缀 JSON 管道协议）、`ExternalProvider.cs`（拉起并转发给 `provider.exe`） |
| `Rendering/` | `WidgetRenderer.cs` / `.Controls.cs` / `.Elements.cs`（唯一渲染器：DisplayList 帧命令表、通用控件、矢量图元/序列帧、元素级变换）、`WidgetScene.cs` / `WidgetSceneBuilder.cs`、`TransitionScheduler.cs`（R2 过渡插值）、`RenderFrame.cs`、`HoverHighlight.cs`、`LiquidGlass.cs`、`DisplayList.cs`、`TrayChrome.cs`、`Fluent2.cs` |
| `Widgets/` | `WidgetWindow.cs`（托盘元素化画布）、`ResidentHost.cs`、`DialogWindow*.cs`（纯自绘对话框：`Frame` 统一帧入口 / `Calendar` / `Manager` / `About`）、`WidgetManager*.cs`（组件管理与实例监控）、`FileMover.cs`、`ShellWindow.cs` |
| `Native/` · `Interop/` | Win32 / Direct2D / DirectComposition / Shell P/Invoke 与封装 |
| `Services/` | 配置、开机启动、主题等宿主服务 |
| `Probe/` | 命令行工具面（`--lint` / `--pack` / `--list-widgets` / `--purge-widget` 等） |
| `Program.cs` | 入口与模式分发 |

### Provider SDK（`src/DesktopPallet.ProviderSdk`）

- `ProviderRunner.cs`：provider 进程通用入口（管道循环，仅 `init` / `frame` / `invoke` / `shutdown` 四个 op）。
- `Shared/DeclarativeFrameEngine.cs`：声明式引擎的唯一物理副本（宿主不再通过 `Compile Include` 编入）；manifest 未声明 provider 的插件由宿主指派 `provider-host.exe --module @declarative` 调它出帧。插件 provider 覆写 `BuildFrame` / `BuildSettingsFrame` / `ResolveOptionSource` / `Invoke` 等扩展点。
- `Shared/MarkdownParser.cs` 供便签解析 Markdown。
- 插件 provider 入口：`src/DesktopPallet.Providers.<Name>/Program.cs` + `<Name>Provider.cs`（如 `FolderTrayProvider.cs`、`NotesProvider.cs`）。

### Core（`src/DesktopPallet.Core`）

- `Widgets/WidgetGrid.cs`（网格几何）、`WidgetModels.cs` / `WidgetInstanceConfig.cs`（单一画面模型 `WidgetFrame` 与配置）、`WidgetAbi.cs` / `ProviderHostContract.cs`（ABI 与共享运行时版本）、`WidgetPackages.cs`（包读取）；另有 `Models.cs`、`Layout.cs`、`ConfigStore.cs`、`ToolPaths.cs`。

## 3. 官方插件现状（`publish/widget-v3/`）

| 插件 | 版本 | 类型 |
| ---- | ---- | ---- |
| `dp.folder-tray` | 1.3.0 | 文件夹托盘 |
| `dp.media-control` | 2.1.0 | GSMTC 媒体控制 |
| `sample.system-resource` | 1.5.0 | 系统指标 |
| `dp.clipboard` | 1.0.0 | 剪贴板列表 |
| `dp.focus-timer` | 1.0.0 | 番茄钟（效率） |
| `dp.notes` | 1.2.0 | Markdown 便签（效率；4×4 默认、单一 `Editable` + `EditableStyles`） |
| `dp.shiji` | 1.0.0 | 时记倒计时日（效率；整行合并、自由每 N 天 / 每 X 年·月·日、设置页按行删除） |

`publish/widget-v4-templates/` 为 v4 模板（`_template`；`_sample-native` 仅保留源码与 manifest），不参与构建、未进入产线清单；脚本样例与编译产物不入库。

`publish/builtin/dp.chrome-icons/` 是**内置图标包**源（manifest `icons` + `assets/icons/*.png`，含 `@2x`/`@3x` 单色蒙版；由 `tools/gen-chrome-icons.py` 从 `tools/fonts/MaterialSymbolsOutlined-subset.ttf`（Google Material Symbols Outlined，Apache-2.0，与 Noto Sans 风格配套）离线栅格化生成，字体仅作生成源、不随运行期分发）。发行时原样部署到 `widget/builtin/dp.chrome-icons/`，不作为可管理组件扫描；宿主与核心不含任何图标、字体、位图或文案内容。

## 4. 关键不变量（改动前先读）

1. **纯声明式 UI，单一承载点**：QuickJS 已移除；插件 = `manifest.json`（含可选静态基础帧 `ui`）+ 包内 `assets/` ± provider 实现，无脚本层、无能力位/`entry` 字段；`--lint` 校验、`--pack` 打包（先 lint）。声明式引擎只在 `ProviderSdk`，宿主不编入副本——声明式插件与 module/native 一样经进程外管道出帧。所有视觉素材（图标/图片/序列帧）随 zip 提供；图标一律是别名，由 `IconRegistry` 解析到内置图标包或插件 `icons`，核心无别名表、无 `glyph:`。
2. **局部窗口 + 静态区域 + DWM 原子平移**：每个托盘窗口矩形 = `_curX/_curY/_curW/_curH` + 四周 `TrayPad`，DComp 视觉偏移恒为 0、交换链铺满窗口客户区；窗口区域是紧贴托盘面板完整圆角轮廓的静态区域（仅 1px 抗锯齿余量，不含 `TrayPad` 多余区），首次初始化或尺寸变化（缩放/DPI）时重建，平移拖动只发一次 `SetWindowPos(SWP_NOSIZE)`（零重绘、零 Present、零 `SetWindowRgn`），区域随窗口由 DWM 原子携带，既无遮挡桌面/其他托盘也无两通道相位差；`TrayPad` 留白内命中由 `HTTRANSPARENT` 穿透，命中/绘制/DisplayList 同源；`GetOtherTargetRects` 必须读 `_cur*`。（历史路线文档已清理，结论即本条）
3. **对话框纯自绘且走统一帧管线**：`DialogWindow` 用 `WS_EX_NOREDIRECTIONBITMAP` + DComp，禁止 GDI 子窗口（会透出壁纸）；所有对话框模式（组件管理 / 关于 / 创建托盘 / 更改路径 / 插件输入 / 日历）都构建内置 `WidgetFrame` → `WidgetSceneBuilder` → `WidgetRenderer` → `DisplayList`，面板使用不透明基底 `LiquidGlass.DialogPanelAlpha`，不存在独立对话框渲染器。
4. **DisplayList 同源**：命中、绘制、坐标走同一帧命令表；hover 高亮与命中同源 `_elRects`。
5. **契约 v3 + R1–R3**：已删除能力位/`entry`/`isolation`、`manifest.ui` 原语词汇与 `zones`、`tick`/`config`/`updateConfig` 三个 op、响应 `frame` 文本字段，以及 `glyph:XXXX` 与核心图标别名表。R1–R3 新增均为只增字段：资源引用（`type`/`asset`/`fit`/`tint`/`opacity` + `manifest.icons`）、元素级变换/过渡（`key`/`pivot`/`transform`/`transition`/`hit`）、矢量图元（`rect`/`ellipse`/`line`/`polyline`/`arc`）与序列帧（`sprite`）。新字段必须带默认值，保证旧 manifest 零回归；插件缺省字体为 Noto Sans（候选链见 `Fluent2.TextFontCandidates`）。
6. **范围**：只做提高桌面体验与工作效率的插件；系统监控与控制类不再新增。

## 5. 按任务找入口

> 完整落点（含联动同步与验证命令）见 [docs/ai/change-map.md](ai/change-map.md)；本表只是速查。

| 想改什么 | 先看 |
| ---- | ---- |
| 新增/修改插件 | `docs/plugin-spec-v1.md`、`publish/widget-v3/<name>/manifest.json` |
| 插件业务逻辑 | `src/DesktopPallet.Providers.<Name>/<Name>Provider.cs`（进程外 provider） |
| 宿主渲染/元素样式 | `Rendering/WidgetRenderer.cs`、`WidgetScene.cs`、`Core/Widgets/WidgetGrid.cs` |
| 声明式场景构建 | `ProviderSdk/Shared/DeclarativeFrameEngine.cs`、`Rendering/WidgetSceneBuilder.cs` |
| provider 通信 | `Host/Providers/ProviderProtocol.cs`、`ExternalProvider.cs`、`ProviderSdk/ProviderRunner.cs`（4 op：`init`/`frame`/`invoke`/`shutdown`；帧只写 `frameData`） |
| 命令行工具 | `Probe/`（宿主内 `--lint` / `--pack` / `--list-widgets`）、`src/DesktopPallet.Cli`（独立 `dp`：`lint` / `pack`，JSON 信封） |
| 部署目录 | `E:/系统工具/DesktopPallet`（`widget/packages/*.zip`、`widget/builtin/dp.chrome-icons/`、`widget/providers/provider-host.exe`、`config/` 持久化设置与数据；路径真相源 `Core/ConfigStore.cs`） |
| 资源/图标/变换/图元/序列帧 | `docs/plugin-spec-v1.md` §4.8–4.10 与 §7、`Host/Framework/PackageAssetStore.cs`、`Host/Framework/IconRegistry.cs`、`Host/Rendering/TransitionScheduler.cs`、`Host/Rendering/WidgetRenderer.Elements.cs` |

## 6. 阅读顺序建议（省 token）

0. 新人/模型入口：根目录 [AGENTS.md](../AGENTS.md)（约束、命令、最小 manifest）→ [docs/ai/change-map.md](ai/change-map.md) 按需求取落点 → 只读 1–3 个目标文件；概念 [docs/ai/](../docs/ai/concepts.md)；机器索引 [llms.txt](../llms.txt)。
1. 本页 → 明确层次与不变量。
2. [plugin-spec-v1.md](plugin-spec-v1.md) 查字段语义；[CHANGELOG.md](CHANGELOG.md) 查版本历史。
3. 按上表只读 1–2 个目标文件；不要通读全仓库。
