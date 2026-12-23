# DesktopPallet 迁移与重构路线图（WinUI 3 / MSIX / 组件合并）

> 状态：**规划稿，长期指引**（2026-12-23 定稿；D1–D7 已全部落定）。修订已并入正文，不再保留“原/修订/备选”痕迹。配套：`docs/plugin-spec-v1.md`、`docs/schema/widget-manifest.schema.json`、`docs/widget-architecture-v3.md`。
> 基线与行号来自 2026-12-23 代码盘点（23:13 复查）；实施时以当前源码为准。`⚠`= 尚未完成，`✅`= 已落地。

---

## 0. 原则（第一性原理：按“输出产物”归类）

产品所有内容只产生三类输出：**画面**（条目 → 矩形 → 绘制/命中）、**动作**（找组件 → 改配置 → 重载）、**数据**（存储 / 探测 / 文件）。精简的检验标准：**一类输出只有一处实现**。

1. **先合并宿主、再换壳**：不先合并重复就迁 WinUI 3，会把重复放大一倍。
2. **迁移只换加载机制，不重写插件**：ABI v4 / `WidgetFrame` / `WidgetSpecLinter` / 声明式引擎 / D2D 托盘与 WinUI 3 无关，现有 `dp.folder-tray` 1.1.0、`dp.media-control` 2.0.0 迁移零改动。
3. **不拆安全层**：能力位 + 作用域校验挡不住恶意插件，但它是“防误用 + 审计”的兜底（见 §3.1）；功能天花板是宿主暴露的**原语 / 数据 / 缓存 API**。
4. **窗口按行为统一**：对话框与托盘共用外延几何、chrome、命中与条目绘制 → 一个 `ShellWindow` 基类 + 一个 `DisplayList` 内容层。
5. **动作接口只有一个 `HostActions`**：CLI / 托盘 / 组件管理 / 媒体源 / 导入器共用。
6. **插件 UI 与宿主 UI 同一种语言**：`settings.fields` → `DialogSpec` → `DisplayList`；WinUI 3 只做“可选后端”。
7. **数据三形态统一**：`InstanceStore` 唯一存储、`WidgetSpecLinter` 唯一校验、`JsonText` 唯一转义、`Catalog` 唯一数据源清单。
8. **子进程与文件作用域同源**：`--host` 从同一 `ConfigPaths` 取数据（MSIX 下不依赖包内只读目录）。

## 0.1 分支与版本划分（17:16 确认）

| 分支 | 版本 | 阶段 | 内容 | 里程碑 |
|---|---|---|---|---|
| `rebuild-r1`（当前 HEAD） | **不改版本号**（csproj / README 保持 V0.3.0；合并 main + 打 tag 时才定，建议 `v0.3.x`） | **W0 · W1** + T3.4 QuickJS 修复 | 纯重构：只合并/复用/去重、不改行为、不引入 WASDK/MSIX。**保留 QuickJS**（只修 `Dispose` 泄漏、`OnInterrupt` 每 runtime deadline）。**T3.1 导入器不属 r1** | **M0b**：组件合并完成、插件零改动、10–12 MB |
| `rebuild-r2`（r1 到 M0b 后再 `git switch -c rebuild-r2`） | 同上，合并 main + tag 时再定（建议 `v0.4.0`） | **W2 · W3 · W4** | MSIX 自包含化、导入器、混合架构对话框、全局控制、删脚本引擎 + `folder-tray` 声明式验收 | **M1**（W2 末）→ **M2**（W3 末） |

- r2 以 r1 的 W1 成果为地基；不得反向修改 r1 的合并结果。
- 版本号规则：**未合并 main / 未打 release tag 前不改**（`DesktopPallet.Host.csproj` `0.3.0`、README `V0.3.0` 静默不动）；合并发布按 SemVer 打 tag（x 产品 / y 架构能力 / z 修复）。

## 1. 现状与结构诊断（23:13 复查）

### 1.1 基线

| 项 | 值 |
|---|---|
| 发布产物 | 原生 AOT 单 exe **10.1 MB**（含静态链接 QuickJS 2.75 MB，仅依赖系统 DLL） |
| 官方插件 | `dp.folder-tray` 1.1.0（脚本，caps 7999 偏宽）；`dp.media-control` 2.0.0（纯声明式，8247） |
| 依赖 | Vortice D2D/D3D11/DXGI/DComp 3.9.0 + CsWin32 0.3.382 + QuickJS + .NET 8 NativeAOT；**无 WinRT / WASDK 依赖** |
| exe 目录硬依赖 | `Core/ConfigStore.cs:79`（`ResolveRoot`）、`Program.cs:515`、`DialogWindow.cs:1250` |
| 构建环境 | 离线 NuGet 缓存无 WASDK / Runtime 包；WinSDK 10.0.26100 含 `makeappx.exe`；AOT 需手动 MSVC `link.exe @link.rsp` |
| 历史遗留 | `publish/widget-v3/widget.js` 已删（D5）；`widget-architecture-v3.md` 为 V2.0 历史设计；无 `DESKTOPALLET_PRODUCT_RETHINK.md` |

### 1.2 重复清单（唯一实现目标）

| 输出类 | 现状（处数 / 位置） | 唯一实现 |
|---|---|---|
| 画面·条目渲染 | **4**：`WidgetRenderer`(914)、`DialogRenderer`(623, 含 DrawManager)、`MediaSourceDialog` 自绘、声明式设置页 | `DisplayList`（T1.7） |
| 画面·外延 chrome | **2**：`DialogRenderer.DrawExtChrome`(L341–402)、`MediaSourceDialog.Draw`(L409–451) | `ShellWindow`（T1.6） |
| 画面·外延几何 | 硬编码 112/147/45/59 × 各自 `scale`（与 `MetricsResolver` 运行时 112×147 双写） | `ExtWindowLayout` 读 `DesktopMetrics`（T1.4） |
| 画面·着色 | `Color4 C()` **4 份**：Fluent2:55 / DialogRenderer:130 / WidgetRenderer:310 / MediaSourceDialog:417 | `Fluent2.C`（T1.9） |
| 画面·光照/悬停 | ✅ `GlassLight` 唯一原语 | 保留 |
| 动作·宿主操作 | `WidgetManagerContext`(8 Func)、`OnWidgetEffect`、CLI 分支、`OnDialogSaved` 各写“找组件→处理” | `HostActions`（T1.8） |
| 动作·窗口壳/NC/指针 | 三窗口各自（`WidgetWindow` 2518 / `DialogWindow` 1391 / `MediaSourceDialog` 454 行，各含类注册、`Instances`、`StaticWndProc`、`NC*`、`EnsureMouseLeaveTracking`） | `ShellWindow`（T1.6） |
| 数据·实例存储 | **3**：Script ✅已迁 / Declarative ⚠自带 / `ResidentHost.ApplyMediaSource` ⚠JsonObject | `InstanceStore`（T1.1） |
| 数据·JSON 转义 | **4**：Declarative:1175 / Script:460 / MediaProbe:597 / SystemPerformanceProbe:279 | `JsonText`（T1.3） |
| 数据·能力白名单 | ✅ 2→1：`WidgetCapabilityPolicy` | 保留 |
| 数据·主题/度量 | 三窗口各自读 + 两份度量解析（`ResidentHost.ResolveDesktop` / `WidgetWindow.QueryMetrics`） | `ThemeService`+`DesktopMetricsService`（T1.5）→ `Catalog`（T1.11） |
| 数据·性能指标 | 2：C# `AppendPerfItems` + JS `buildMetas`（JS 示例已删，只剩 C# 侧待抽） | `PerfPresenter`（T1.10） |
| 数据·媒体选择 | `selectedApp` 键名 3 处硬编码；`items.media` 与 `media-control` 语义不一致 | `MediaSelection` + 声明化（T3.3） |

### 1.3 完成状态（23:13 实测）

- ✅ 已建：`WidgetCapabilityPolicy`、`InstanceStore`、`JsonText`；`ScriptWidgetComponent` 已全部改调三者；8 区外延化 + 光照精简已落地；`dotnet build` 0 错误。
- ⚠ 未完成：`DeclarativeWidgetComponent` 仍自带 `LoadStore/SaveStore/AppendJsonString`（T1.1/T1.3 另一半）；`ResidentHost.ApplyMediaSource` 仍 `JsonObject`；`AppendJsonString` 仍 4 份、`Color4 C()` 仍 4 份；`ShellWindow`/`HostActions`/`DisplayList`/`DialogSpec`/`ThemeService`/`DesktopMetricsService`/`PerfPresenter`/`Catalog`/`MediaSelection` 均未创建；`GlassTitleBar.cs` 无引用、`Isolation.cs` 无调用方。

### 1.4 体积预期（估算，非实测）

| 阶段 | 应用包 | 说明 |
|---|---|---|
| M0b（W1 末） | 10–12 MB | 纯重构，体积基本不变 |
| M1（W2 末，D3 自包含） | **~150–250 MB** | WinUI 必需组件约 170 MB 级（公开资料）；Store + GitHub Release 双轨 |
| M2（W3 末） | 同上（自包含决定） | 混合架构不改变包体量级 |
| 去 QuickJS（W4） | 再减 **3–4 MB** | 删静态库 + 脚本宿主 |

## 2. 决策表（D1–D7 全部落定）

| # | 决策 |
|---|---|
| D1 | **仅支持 Windows 11**（放弃 Win10）；TFM 可升 `net8.0-windows10.0.22621.0`，manifest `MinVersion 10.0.22000.0` |
| D2 | **Store + GitHub Release 双轨**：同一 manifest/产物，两套签名配置（Store 微软签名；Release 自签 + 证书/指纹说明） |
| D3 | **MSIX 自包含**（`WindowsAppSDKSelfContained=true`，~150–250 MB）；不引 WASDK 元包，用组件子包 |
| D4 | **不保留脚本引擎**：W4 删 QuickJS / `ScriptHost*` / `--host`；`folder-tray` 改声明式；`entry` 包 `--lint` 报错。**r1 期间保留 QuickJS** |
| D5 | **删除** `publish/widget-v3/widget.js`（已执行）；`PerfPresenter` 只服务声明式 `items.source=perf` |
| D6 | **开放信任**（不设来源白名单）+ 对系统访问做风险管控（§2.1） |
| D7 | **混合架构**：前端 `DialogSpec`/`DisplayList` 声明式，后端 `ShellWindow` 自绘 + WinUI 3 XAML 容器/原生输入控件（T3.2） |

### 2.1 风险管控（D6 落地项，必须随 T3.1/T3.3 实现）

| 面 | 措施 | 归属 |
|---|---|---|
| 知情 | 导入/启用确认框展示权限清单（可读文案：File=读取指定文件夹、Shell=打开文件/程序、Media=控制媒体播放…）+ 来源 + `author/description` | T3.1 |
| 信任分级 | `standard`（数据 + 打开文件） vs `elevated`（Shell 打开任意路径 / 写系统位置 / 网络）；`elevated` 首次启用需勾选同意，写入实例存储 `consent`；未同意时禁止启用 | T3.1 / T3.3 |
| 最小权限默认 | 新插件默认 `standard`；能力位保留为过滤层 | `WidgetCapabilityPolicy` |
| 可审计 | 每次 `effect` 写 `host.log` 的 `[audit]` 行（实例、动作、目标摘要、结果） | T3.3 |
| 可撤销 | 卸载/禁用即失效；可“撤销权限”（重置 `consent`）；`--purge-widget` 清 `widget-data/`、`config/widgets/<id>/` | T3.1 |
| 作用域不放松 | `File` 只读 `folderPath` 一层；`Shell` 目标必须命中 `ValidateScopeRef`；手势门保留 | 现有代码 |
| 爆炸半径 | 声明式数据/命令仍受 `Interact/Timer` 门控；未来执行器须独立进程 + Job 上限 | 现有代码 |
| 来源完整性 | Store 微软签名；Release 自签附指纹；插件 zip 可选 `sha256` 并在导入时显示 | T2.4/T2.6 + T3.1 |

不做：不恢复签名强制；不为“开放信任”放开 `ValidateScopeRef` / 手势门 / 能力位。

---

## W0 · 校正（r1，无代码）

| # | 文件 | 操作 | 验收 |
|---|---|---|---|
| T0.1 | `docs/plugin-spec-v1.md` | 新增 §11：原语新增机制、`settings.fields` 对脚本生效、`widget-data/` 缓存 API、Canvas 通道；升 v1.2（只增不改） | 文档评审通过 |
| T0.2 | `docs/schema/widget-manifest.schema.json` | 同步 schema；`zones.*.buttons` 泛化加兼容约束 | `--lint` 旧 manifest 仍通过 |
| T0.3 | `publish/widget-v3/` | ✅ D5 已删 `widget.js`；文档引用已清理。保留 `folder-tray`、`media-control` 两个官方插件 | `--list-widgets` 无系统资源 |
| T0.4 | `publish/widget-v3/folder-tray/manifest.json` | `capabilities` 收紧到实际位（Render1\|Interact2\|Timer4\|LocalStorage16\|Theme32\|File1024\|Shell2048\|FileOps4096 = **7223**；T1.2 后用 `DescribeCaps` 复核） | `--lint`/`--list-widgets` 通过 |
| T0.5 | 本文件 §2 | ✅ D1–D7 记录（决策表 + §2.1） | 代码阶段可开工 |

## W1 · 宿主组件合并（r1，纯重构，不改行为）

> 串行：T1.1 → T1.2 → T1.3 → T1.5 → T1.4 → T1.6 → T1.7 → T1.8；T1.9 / T1.10 / T1.11 并行收尾。

| # | 任务 | 文件与改动 | 验收 / 风险 |
|---|---|---|---|
| T1.1 | 实例存储合并 | ✅ `Host/Framework/InstanceStore.cs` 已建。⚠ **补** `DeclarativeWidgetComponent`：删 `LoadStore/SaveStore/GetRaw/GetBool/SetRaw/GetStringList/SerializeStringList/SerializeString/TrimJsonString/AppendJsonString`（L119–252, L1175），`_store` 改 `InstanceStore`，删 L19–22 常量；⚠ `ResidentHost.ApplyMediaSource`（L786–796）改 `InstanceStore` | `--list-widgets` 一致；`showHidden`、`selectedApp` 读写正常。**先定表示**：值一律 JSON 文本；`SetStringList` 写数组文本；`["*"]` 哨兵由 `IsAllApps` 解释 |
| T1.2 | 能力白名单 | ✅ `Core/Widgets/WidgetCapabilityPolicy.cs`（`Grant`/`DescribeCaps`）；Script 已调，⚠ Declarative L81–97 改调 `Grant` | 两组件 `caps=` 日志一致 |
| T1.3 | JSON 工具 | ✅ `Host/Framework/JsonText.cs`。⚠ 删 Script:460 私有 `AppendJsonString`；`MediaProbe:597`、`SystemPerformanceProbe:279` 改调 `JsonText`；`BuildContext` 继续用 `JsonText` 或 `Utf8JsonWriter` | `grep AppendJsonString` 仅剩定义处或 0 |
| T1.4 | 外延几何同源 | `ExtWindowLayout` 去掉硬编码 `CellW/CellH/ExtX/ExtY`，改读 `DesktopMetrics` + `ChromeScale`；外延 = `WidgetGeometry.ExtX/ExtY`（`round(0.4×Cell)`）；只保留一处缩放。调用方（`WidgetManagerLayoutCalc`、`DialogLayoutCalculator`、`MediaSourceDialog`、`DialogWindow._titleBarH`）改签 `DesktopMetrics`；对话框 `_scale = dpi/96` → `ChromeScale` | 100/125/150% 下三窗口外框与 `TrayChrome.Compute` 一致；关闭按钮贴 `w−4−32`；与托盘外延逐像素同值 |
| T1.5 | 全局服务 | 新建 `Services/ThemeService.cs`（`Current{IsLight,Accent}`、`Resolve(themeMode)`、`event Changed`）与 `Services/DesktopMetricsService.cs`（抽 `ResidentHost.ResolveDesktop` L914–924）；`DialogWindow` L110–122、`MediaSourceDialog` L98–100 改读 `ThemeService`；`OnThemeRequested` 广播 `Changed`；`WidgetWindow.QueryMetrics` L2493 改调服务 | 切换主题后已打开对话框同步变色；度量解析一处 |
| T1.6 | 窗口壳统一 | 新建 `Widgets/ShellWindow.cs`：类注册/实例表/`StaticWndProc`、`NCCALCSIZE/NCHITTEST(HTCAPTION)/NCACTIVATE/ERASEBKGND`、指针跟踪、`WM_MOUSELEAVE`；**一份外延 chrome**（区 3 关闭、区 6 标题胶囊、区 1 返回、拖拽、`LiquidGlass` 背景）；`TrayChrome.HitButton` 统一命中；钩子 `ContentRect/OnClick/OnHover/OnKey/OnCommand`。`DialogWindow`/`MediaSourceDialog` 继承；`WidgetWindow` 继承并删 `HitChromeButton`（L1650），保留网格/拖拽/滚动/帧渲染 | 三窗口行为不变；`WidgetWindow` 行数降 ≥30%；托盘右键/拖入/滚动/插件按钮不回归。风险：`_edit` 焦点、`TopGroupBase` 透传 |
| T1.7 | DisplayList | 新建 `Rendering/DisplayList.cs`：条目 `Text/Icon/Image/Progress/Input/Toggle/Button/ListRow` + `Id/Rect/状态`；命中与悬停按 `Id` 查表（替 `HoverHighlight` Entry 与 `DrawButtonBg/Hover` 重复）；`WidgetRenderer`/`DialogRenderer`/`WidgetManager` 场景/`MediaSourceDialog` 全部改为帧→DisplayList→绘制。**`WidgetFrame` ABI 不动** | 三窗口+托盘视觉无差异（像素对比）；`--probe-grid` 通过；两插件零改动。风险：托盘的 lens/拖拽落点/滚动条/网格对齐须在 DisplayList 外叠加，不得被吞 |
| T1.8 | `HostActions` | 新建 `Widgets/HostActions.cs`：提升 `WidgetManagerContext`（`LoadItems/LoadInstances/Toggle/AddInstance/Close/Start/RuntimeSummary/RejectedCount`）；`WidgetWindow` 的 `settings` 命令、`DialogWindow.OnDialogSaved`、`Program.cs` CLI 分支改共用；`WidgetManagerContext` 变其视图；T3.1 的 `Inspect/Import/Uninstall` 挂其上 | CLI/托盘/组件管理三路径一致。风险：`OnWidgetEffect` 的媒体源语义与 T3.3 同批 |
| T1.9 | 死代码与着色 | 删 `Rendering/GlassTitleBar.cs`（无引用）；删 `Framework/Isolation.cs`（AppContainer 遗留；`WidgetPackages.Isolation` 仅引用 `WidgetIsolation` 常量类，可标 obsolete 保留解析兼容）；`DialogRenderer:130`、`WidgetRenderer:310`、`MediaSourceDialog:417` 的私有 `C()` 改调 `Fluent2.C`；`WidgetWindow` 的 `EnsureMouseLeaveTracking` 走 `ShellWindow` | 0 警告；`Color4 C()` 私有副本 0；无未引用文件 |
| T1.10 | 性能指标单一源 | 新建 `Interop/PerfPresenter.cs`：`BuildItems(perfJson)`（CPU/内存/GPU/磁盘/网络/音量/电池/运行时间 + `FmtRate/FmtUptime*` + tooltip）；`DeclarativeWidgetComponent.AppendPerfItems`（L512–605）改调，删 L1144–1173 副本 | `--list-widgets` 帧一致；`FmtRate` 仅一处 |
| T1.11 | `Catalog` 数据目录 | 新建 `Services/Catalog.cs`：`Metrics/Theme/PerfSamples/MediaSessions/Config/InstalledWidgets` 只读快照 + 订阅失效（复用 T1.5、`SystemPerformanceProbe`、`MediaProbe`、`ConfigStore`、`WidgetRegistry`）；窗口与 `WidgetManager` 一律从它取；UI 线程事件驱动，不引入新线程模型 | 窗口不再直调 `MetricsResolver.ReadAppsUseLightTheme/ReadAccentColor/GetDpiForSystem`；主题/度量/媒体变化同步 |

**W1 出口（M0b）**：`dotnet build` 0 警告；exe 10.0–10.6 MB；`--lint`/`--list-widgets`/`--probe-grid` 通过；两插件运行正常；三窗口与托盘外延同源（T1.4）；`WidgetWindow` 行数降 ≥30%（T1.6）；DisplayList 无视觉回归（T1.7）；`AppendJsonString`/`Color4 C()`/`FmtRate` 副本各 ≤1；窗口不直读 DPI/主题。**严禁破坏 ABI v4 / `WidgetFrame` / manifest**。

## W2 · MSIX 自包含化（r2，不改前端）

| # | 文件 | 操作 | 风险 / 验收 |
|---|---|---|---|
| T2.1 | `Core/ConfigStore.cs` | `ResolveRoot()` 加打包态分支：`GetCurrentPackageFamilyName` 成功 → `RootDirectory = %LOCALAPPDATA%\DesktopPallet`；“程序目录可写”检查仅未打包态；首启把 `<AppDir>\config`、`<AppDir>\widgets\*.zip` 迁入（`.migrated-to-package` 留底 + marker 防重） | 迁移重复执行 |
| T2.2 | `Program.cs:515` | `WidgetRegistry(AppContext.BaseDirectory)` → `ConfigPaths.RootDirectory` | — |
| T2.3 | `DialogWindow.cs:1250` | `ConfigPaths.AppDirectory + "widgets"` → `ConfigPaths.WidgetsDirectory` | — |
| T2.4 | 新建 `Package.appxmanifest` | `<Application Executable="DesktopPallet.exe" EntryPoint="Windows.FullTrustApplication">`；`<Capabilities>` 仅 `runFullTrust`；`<StartupTask>`；`<TargetDeviceFamily MinVersion="10.0.22000.0">`（Win11）；Store + 自签两套 `PublishProfile` | D2 双轨 |
| T2.5 | `TrayIcon.cs` + `Core/ToolPaths.cs`（`AutoStart`） | 打包态开机启动走 `StartupTask.RequestEnableAsync`；未打包保持 HKCU `Run` | 需 WASDK 引用（随 T3.2） |
| T2.6 | `DesktopPallet.Host.csproj` | 单项目 MSIX：`<WindowsPackageType>MSIX</WindowsPackageType>`、`<EnableMsixTooling>true</EnableMsixTooling>`、`<AppxManifest>`、`<PublishProfile>` ×2；`<WindowsAppSDKSelfContained>true</WindowsAppSDKSelfContained>`（D3） | 包体 ~150–250 MB |
| T2.7 | `ScriptHostClient.cs:71` | 命名管道加 `PipeSecurity`（当前用户 RW）；MSIX 下实测 `--host` 子进程连接 | **W2 最大不确定点**：失败则拆独立 `DesktopPallet.ScriptHost.exe`（r1 已删脚本时此条免做） |
| T2.8 | `DesktopProbe.cs`（`Embed`） | 实测 MSIX 全信任进程下 `SetParent(hwnd, WorkerW)` 与 `WorkerW` 定位 | 失败退回 `bottom-most` |

**W2 出口（M1）**：自签 MSIX 安装 → 启动 → 两插件零改动加载 → `config.json` 在 `%LOCALAPPDATA%\DesktopPallet\config` → 文件夹托盘列目录、打开文件；Store 配置同样构建成功。

## W3 · 对话框 / 导入器 / 全局控制 / 删脚本（r2）

### T3.1 插件导入器（含 `WidgetPackageReader` 数据层）

- `Core/Widgets/WidgetPackages.cs`：`Inspect(zipPath) → ImportPlan{Manifest, Errors, TotalBytes, EntryNames}`（路径规范化禁 `..`/绝对路径/盘符/ADS；解压 ≤16 MB；条目数上限；`WidgetSpecLinter.Validate`）；`Install(zipPath, targetRoot) → InstallResult`（解压 `.staging/<uuid>` → 目标 `.old` rename → staging rename → 删 `.old`；旧包备份 `backup/plugins/<id>-<version>/`；保留 `config/widgets/<id>/`、`widget-data/<id>/`）。
- `Widgets/WidgetManager.cs`：`WidgetManagerContext` 增 `Inspect`/`Import`/`Uninstall`；`WidgetManagerLayoutCalc` 增 `ImportButtonRect`。
- `ResidentHost`：注入回调；导入成功刷新注册表 + `Reload()`；处理 zip 与开发目录同 id 冲突（二选一）。
- `DialogWindow`：`DialogMode.WidgetManager` 左栏列表头「导入插件…」；新增 `PickOpenFile`（复用 `PickFolderPath` 的 `IFileOpenDialog`）；确认框按 §2.1 展示权限清单/来源/信任分级勾选/`sha256`/新旧版本对比，`elevated` 未勾选禁止启用，同意写 `consent`。
- `DialogRenderer.DrawManager` 绘制入口按钮。
- **验收**：导入 `media-control.zip` → 出现 → 启用 → 运行；损坏 zip 明确报错不落位；覆盖同 id 保留实例配置；`host.log` 有 `[audit]`；卸载清 `consent`/`widget-data/`。

### T3.2 混合架构对话框（D7，C 案）

**前端（唯一声明层）**：新建 `Widgets/DialogSpec.cs`（`Title/Cells/Fields[]/Actions[]/List?/Footer?`，字段复用 `WidgetSettingField`）——`CreateTray`(4×1)、`ChangePath`(同布局)、`WidgetManager`(7×2)、`MediaSource`(3×2)；宿主数据由 `HostActions` 注入，spec 不碰文件系统。`DialogWindow` 改为 `ShellWindow` 子类，内部 `DialogSpec → DisplayList` 渲染；`DialogWindow.Open(...)`、`MediaSourceDialog.Select(...)` 签名与返回语义不变；模态/键盘规则（回车/Esc/Tab/焦点陷阱）留在 `ShellWindow`。

**后端（混合）**：
- `csproj`：`<UseWinUI>true</UseWinUI>`、组件子包（`Microsoft.WindowsAppSDK.WinUI/Foundation/InteractiveExperiences/Base`，**不引元包**）、TFM `net8.0-windows10.0.22621.0`、`Platforms=x64`。
- `Program.cs`：STA 线程先起 `DispatcherQueueController` + XAML `Application`（无主窗口）；`GetMessageW` 循环保留。
- 新建 `Ui/Xaml/`：`CreateTrayDialogView`、`ChangePathDialogView`、`WidgetManagerView`、`MediaSourceDialogView`（只做宿主，布局来自 spec）。
- **分工**：XAML 负责窗口生命周期、DPI/焦点/键盘 IME、`TextBox`/`ToggleSwitch`/`ListView`/`ContentDialog`、无障碍；自绘（`ShellWindow` + `LiquidGlass`/`GlassLight`/`TrayChrome`）负责外延 chrome 与面板背景；`DisplayList` 输出内容矩形，XAML 自定义控件映射为元素或 `ItemsRepeater` 虚拟化；两后端共用同一 `DisplayList` 几何（A vs C 截图断言防漂移）。
- 可删：spec 等价且双后端验收后删 `DialogRenderer.DrawManager` 与三套手写布局；`MediaSourceDialog` 并入 `DialogWindow`。
- **验收**：三窗口外观与 Ardot 画板 02/03（`761071212560936`）一致；组件管理可开关/增加托盘/导入；媒体源弹窗选择写回 `selectedApp`；键盘/IME/焦点正常。
- **风险**：`WS_EX_NOREDIRECTIONBITMAP` 与 XAML 窗口/`DesktopWindowXamlSource` 组合需早测（圆角/透明/DComp）；两后端一致性。

### T3.3 全局控制升级

- `ScriptWidgetComponent`：`BuildSettingsFrame` 对脚本插件生效（`_settingsMode` 时宿主渲染 `manifest.settings.fields`，`setting:*` 走 `InstanceStore`）——**仅在脚本存在时**（r1 保留 QuickJS）。
- `folder-tray/widget.js` + `manifest.json`：删 `settingsFrame()`/`inSettings`/`toggleHidden`/`changeFolder`；manifest 补 `settings.fields`（`showHidden` toggle、`folderPath` 文本）。
- `DeclarativeWidgetComponent`：`Invoke` 设置入口按 manifest 声明（新增 `settings.action: "inline|dialog|mediaSourcePicker"`）；`selectedApp` 键名由 `settings.fields[].key + optionsSource` 推导；`AppendMediaItems` 与 `SelectedSession` 共用 `Framework/MediaSelection.cs`。
- `MediaProbe`：加 `event SessionsChanged`；`MediaSourceDialog` 订阅实时刷新，取代快照。
- `ResidentHost.OnWidgetEffect`：`selectMediaSource` 由 `settings.action` 驱动；**`[audit]` 落盘**；**`consent` 门**（`elevated` 未同意拒绝 `Shell` 并提示；可“撤销权限”）；与 `HostActions` 共用操作。
- **验收**：`folder-tray` 设置页宿主渲染且等价；`media-control` 弹窗不变；`items.media` 与 `media-control` 选中源一致；媒体切换列表实时刷新。

### T3.4 QuickJS 修复（r1 可先修，脚本引擎 r1 保留）

- `Core/Widgets/ScriptRuntime.cs`：`Dispose` 复位 `_currentDeadline` 后 `FreeContext` + `FreeRuntime` + 补 `FreeValue`（`_exports/_onTick/_onCommand/_init`、中间 `dpValue/global`）；`OnInterrupt` 静态 `_currentDeadline` → 每 runtime 独立 `opaque`（`GCHandle`/deadline 指针）；替代方案 unload 时销毁整个 `--host` 进程重启。
- `ScriptHostRunner`：`unload` 清 `PendingLogs`；`MemoryLimit/BudgetMs` 从 manifest 读取（`WidgetSpec` 加可选 `memoryLimitMb`）。
- `ScriptHostClient`：若 T2.7 实测失败则拆独立 exe（csproj 第二输出 + manifest 独立 `<Application>`）。
- **验收**：反复「关闭/启动」实例 20 次后 `ProcessWorkingSetBytes` 不单调增长；单实例超时不影响其它实例。

### T3.5 WASDK 准备 + 文档

- `DesktopPallet.Host.csproj`：`Microsoft.WindowsAppSDK.*` 组件包、`<WindowsPackageType>MSIX</WindowsPackageType>`（若 T2.6 未做）。
- `docs/plugin-spec-v1.md`：记录 UI 层与插件层边界。

**W3 出口（M2）**：混合对话框 + 导入器 + 全局设置可用；`elevated` consent 与 `[audit]` 生效；脚本泄漏修复（或已删）。

## W4 · 删脚本引擎 + 声明式等价（r2）

- `publish/widget-v3/folder-tray/manifest.json` + `widget.js` → 纯声明式（`ui.primitives: items.source=fs` + `settings.fields`），删除脚本；回归：`hidden` 过滤读 `showHidden`、设置持久化、`titleCommandId:"openFolder"`、`target` 拖放/Shell 菜单、空文件夹文案。
- 删 `Core/Widgets/QuickJs.cs`、`ScriptRuntime.cs`；删/改 `ScriptHostClient.cs`、`ScriptHostRunner.cs`、`ScriptWidgetComponent.cs`（`IWidgetComponent`/`WidgetRegistry` 去脚本分支或留空）。
- `DesktopPallet.Host.csproj`：删 `DirectPInvoke Include="quickjs"`、`LinkerArg`、`QuickJsLib`；删 `vendor/quickjs-ng/build/*.lib`。
- 脚本类包在 `--lint` 报错（“本版本核心不支持脚本入口”）。
- **验收**：exe 再减 3–4 MB；`--list-widgets` 只列声明式插件；`folder-tray` 功能等价。

## 3. 依赖与里程碑

```
T0 ─► T1.1 ─► T1.2 ─► T1.3 ─► T1.5 ─► T1.4 ─► T1.6 ─► T1.7 ─► T1.8 ─► T1.9/T1.10/T1.11
                                                    │
                                              [r1 完 = M0b]
                                                    ▼
                            r2: T2（MSIX 自包含，D3）──► M1
                                    │
                T3.1 导入器 / T3.2 混合对话框 / T3.3 全局控制 / T3.4 QuickJS / T3.5 WASDK
                                    │
                                T4 删脚本 + 声明式等价 ──► M2
```

- **M0**（W0 末）：决策落定、规范 v1.2。
- **M0b**（W1 末）：存储/能力/JSON/chrome/窗口壳/DisplayList/HostActions/着色/指标/Catalog 全部单份；exe 10.0–10.6 MB。
- **M1**（W2 末）：**自包含 MSIX** 可安装（Store + GitHub Release 双轨）、插件零改动、包体 ~150–250 MB。
- **M2**（W3/W4 末）：混合对话框 + 导入器 + 全局设置 + 删脚本引擎；`folder-tray` 声明式等价。
- 分支：r1 到 M0b 后 `git switch -c rebuild-r2`；T3.1 整块归 r2；r1 保留 QuickJS。

## 4. 通用约束

1. **构建**：`source environments/activate.sh` + `DOTNET_CLI_HOME`/`NUGET_PACKAGES`/`TEMP`/`TMP` 重定向；`dotnet build DesktopPallet.sln -c Debug`；AOT 后手动 MSVC `link.exe @obj\Release\...\native\link.rsp`（LIB=MSVC14.44+SDK10.0.26100 um/ucrt）。
2. **部署前**：`Get-Process DesktopPallet | Stop-Process -Force`；备份 `backup/V0.3.0-pre-<阶段>/`。
3. **需实测**（MSIX/XAML）：`--host` 管道、`SetParent(WorkerW)` 完整性级别、`StartupTask`、XAML 窗口 × `WS_EX_NOREDIRECTIONBITMAP`、DirectComposition 截图限制。
4. **规范只增不改**（v1.2）；**不改插件契约**（ABI v4 / `WidgetFrame` / `IWidgetComponent`，及 `DialogWindow.Open` / `MediaSourceDialog.Select` 签名语义）。
5. **验收命令**：`--lint`、`--list-widgets`、`--probe-grid`、`--probe-media`、`--pack`；回归基准 `environments/.tmp/dp-*`。
6. **版本号**：未合并 main / 未打 tag 前不动；合并发布时打 tag（r1 `v0.3.x`，r2 `v0.4.0`）。

## 5. 相关文档

- `docs/plugin-spec-v1.md` + `docs/schema/widget-manifest.schema.json` — 插件规范 v1（ABI v4）
- `docs/widget-architecture-v3.md`、`docs/widget-framework.md` — 架构（V2.0 历史 + V0.3.0 增补）
- `docs/folder-tray-widget-design.md`、`docs/context-menu-native-plan.md`、`docs/hid-battery-widget-feasibility.md` — 组件设计 / 右键菜单计划 / 电池可行性
- Ardot 画板：文件 `761071212560936`（01 桌面总览 / 02 8 区模型与组件管理 / 03 创建托盘·媒体源·规范）
