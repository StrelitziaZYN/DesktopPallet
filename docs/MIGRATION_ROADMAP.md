# DesktopPallet 迁移与重构路线图（WinUI 3 / MSIX / 组件合并）

> 状态：**规划稿**（2026-12-23 定稿，尚未实施）。本文件是后续改造的长期指引，与 `docs/plugin-spec-v1.md`（插件规范）、`docs/widget-architecture-v3.md`（架构）并列。
> 基线与结论来自 2026-12-23 的只读代码盘点、体积估算与迁移兼容性分析；所有“文件级任务”均标注了证据行号，实施时以当前源码为准重新定位。

---

## 0. 一句话原则

1. **先合并宿主、再换壳**：不先合并重复实现就迁 WinUI 3，会把重复放大一倍。
2. **迁移是“换加载机制”，不是“重写插件”**：manifest / ABI v4 / `WidgetFrame` / `WidgetSpecLinter` / 声明式引擎 / D2D 托盘渲染与 WinUI 3 无关，**现有 `dp.folder-tray` 1.1.0 与 `dp.media-control` 2.0.0 迁移后无需改一行代码**。
3. **不拆安全层**：能力位 + 作用域校验挡不住恶意插件（`widgets/` 目录即授权），但它是“防误用 + 进程隔离”的兜底。真正的功能天花板是宿主暴露的**原语/数据/缓存 API**；剪枝应删“脚本引擎”而不是“安全层”。

## 1. 现状基线（已核实）

| 项 | 值 / 位置 |
|---|---|
| 发布产物 | 原生 AOT 单 exe **10.1 MB**（`src/DesktopPallet.Host/bin/Release/net8.0-windows10.0.19041.0/win-x64/native/DesktopPallet.exe`，10,108,416 B），含静态链接 QuickJS 2.75 MB，仅依赖系统 DLL |
| 部署目录 | `E:\系统工具\DesktopPallet` ≈ 59 MB，其中大头是 `backup/`、旧 exe、`host.log`，非运行时 |
| 官方插件 | `dp.folder-tray` 1.1.0（脚本，caps **7999** 过宽）、`dp.media-control` 2.0.0（纯声明式，caps 8247） |
| 示例脚本 | `publish/widget-v3/widget.js`（系统资源）**无 manifest、未打包、组件管理不可见** |
| 依赖 | `Vortice.Direct2D1/Direct3D11/DXGI/DirectComposition` 3.9.0 + CsWin32 0.3.382 + QuickJS 静态库 + .NET 8 NativeAOT；无 WinRT / Windows App SDK 依赖 |
| exe 目录硬依赖 | `ConfigPaths.ResolveRoot()`（`Core/ConfigStore.cs:79`）、`Program.cs:515`、`DialogWindow.cs:1250` |
| 主要重复 | 实例存储 3 处；能力白名单 2 处；ExtChrome 2 处（将变 3 处）；对话框窗口壳 2 处；性能指标 C#/JS 两份；`AppendJsonString` 4 处 |
| QuickJS 问题 | `--host` 是同一 exe 再起进程（不能独立裁剪）；`ScriptRuntime.Dispose` 空实现致 JS 堆泄漏；单进程 256 MB Job 上限；`OnInterrupt` 静态 `_currentDeadline`；P/Invoke 靠魔法 tag 常量 |
| 构建环境 | 离线 NuGet 缓存无 `Microsoft.WindowsAppSDK` / Runtime 包；Windows SDK 10.0.26100 含 `makeappx.exe`；AOT 需手动 MSVC `link.exe @link.rsp` |

## 2. 目标形态与体积预期

| 里程碑 | 应用包体积 | 相对 10.1 MB 增量 |
|---|---|---|
| M1：W1 组件合并 + W2 MSIX 打包（保留现有前端） | 10–12 MB | +1~2 MB |
| M2：W3 WinUI 3 对话框层（托盘仍 D2D）+ QuickJS 独立宿主进程 | 11–15 MB（+ 用户机 WinAppSDK Runtime ~50 MB，框架依赖） | +1~5 MB |
| M3（可选）：去 QuickJS（声明式替代脚本） | 再减 3–4 MB | — |
| 自包含（`WindowsAppSDKSelfContained=true`） | 150–250 MB | 不推荐，仅备选 |

> 均为估算，非实测：本机离线缓存无 WASDK 包，结论依赖公开资料（WASDK 1.8 框架依赖“小包 AOT”约 6 MB 级；WinUI 必需组件自包含实测约 170 MB）。实际以 `dotnet publish` 产物为准。

## 3. 决策点（未定即阻塞对应任务）

| # | 决策 | 阻塞 | 影响 |
|---|---|---|---|
| D1 | 是否必须支持 Win10 1809/19041 | T3.2 | WinUI 3 版本与 XAML 对话框风险（XAML Islands 在 Win10 资源管理器深色模式等有已知限制） |
| D2 | 分发渠道：Store 还是自签 MSIX | T2.4、T2.6 | 签名/证书与更新链路 |
| D3 | 能否接受用户机预装 Windows App Runtime（框架依赖） | T3.2、T3.5 | **15 MB 与 200 MB 的分水岭** |
| D4 | 是否保留第三方脚本插件生态 | T4 | 是否删 QuickJS |
| D5 | `publish/widget-v3/widget.js`（系统资源）是示例还是第一方插件 | T0.3 | 补 manifest / 改声明式 / 删除 |
| D6 | 全信任模式是否仅限“自写插件目录” | T3.3 | 是否保留能力位门控 |

---

## W0 · 校正与决策（无代码）

| # | 文件 | 操作 | 验收 |
|---|---|---|---|
| T0.1 | `docs/plugin-spec-v1.md` | 新增 §11「扩展点路线」：原语新增机制、`settings.fields` 对脚本生效、`widget-data/` 缓存 API、Canvas 通道；版本升至 v1.2（只增不改） | 文档评审通过 |
| T0.2 | `docs/schema/widget-manifest.schema.json` | 同步 schema 说明；如需 `zones.*.buttons` 泛化，加兼容约束 | `--lint` 对旧 manifest 仍通过 |
| T0.3 | `publish/widget-v3/widget.js` | ⚠ D5：补 `manifest.json`（如 `id: dp.system-resource`，capabilities 取实际所需位）并 `--pack`；或改声明式后从 `publish/` 删除 | `--list-widgets` 可见 / 目录清理干净 |
| T0.4 | `publish/widget-v3/folder-tray/manifest.json` | `capabilities` 收紧：按 `BuildContext` 实际使用位核算（Render 1 \| Interact 2 \| Timer 4 \| LocalStorage 16 \| Theme 32 \| File 1024 \| Shell 2048 \| FileOps 4096 = **7223**，勿漏；当前 7999 含未用的 Performance/System/Media 等） | `--lint` + `--list-widgets` 通过，文件夹托盘功能不退化 |
| T0.5 | — | ⚠ D1–D6 决策记录写入 `docs/`（或 CONTRIBUTING） | 决策定稿，解除阻塞 |

## W1 · 宿主组件合并（纯重构，不改行为）

### T1.1 实例存储合并（最大收益，先做）
- **新建** `src/DesktopPallet.Core/Widgets/InstanceStore.cs`
  - `Load(widgetId, instanceId)` / `TryPatch(patchJson, out reason)` / `GetRaw/GetBool/GetStringList/SetRaw` + `Snapshot`
  - 统一表示：值一律 JSON 文本；`schemaVersion` 跳过；64 键 / 8 KB 值 / 32 KB 总量限额（常量从两组件抽出）
  - `ResidentHost.ApplyMediaSource` 的 `JsonObject` 读改写改为调 `InstanceStore.TryPatch`
- **改** `src/DesktopPallet.Host/Framework/ScriptWidgetComponent.cs`
  - 删 `LoadStoreLocked/ApplyStorePatch/BuildStoreDataJson/BuildStoreFile/AppendJsonString`（L164–266, L560–579），改调 `InstanceStore`；删 `StoreKeyLimit` 等常量（L39–42）
- **改** `src/DesktopPallet.Host/Framework/DeclarativeWidgetComponent.cs`
  - 删 `LoadStore/SaveStore/GetRaw/GetBool/SetRaw/GetStringList/SerializeStringList/SerializeString/TrimJsonString/AppendJsonString`（L119–252, L1175–1194），改调 `InstanceStore`；删 L19–22 常量
- **改** `src/DesktopPallet.Host/Widgets/ResidentHost.cs` L786–796（`ApplyMediaSource`）
- **验收**：`--list-widgets` 输出与改前一致；`folder-tray` 的 `showHidden`、`media-control` 的 `selectedApp` 读写正常；`--lint` 通过
- **风险**：`ApplyStorePatch`（Script）是“透传原文”，`GetStringList` 是“解析 JSON 数组”。**先定表示再写**：`SetStringList` 必须写 `SerializeStringList` 产生的 JSON 数组文本；`["*"]` 哨兵由 `IsAllApps` 解释，不属存储层职责。

### T1.2 能力白名单合并
- **新建** `src/DesktopPallet.Core/Widgets/WidgetCapabilityPolicy.cs`
  - `static WidgetCapability Grant(declared, hostGranted)`（白名单 `Render|Interact|Timer|DesktopMetrics|Theme|LocalStorage|System|Performance|File|Shell|FileOps|Media`）
  - `static string DescribeCaps(WidgetCapability)` → `{"storage":true,…}` 片段
- **改** `ScriptWidgetComponent.cs` L112–131 与 `DeclarativeWidgetComponent.cs` L81–97 → 调 `Grant`
- **改** `ScriptWidgetComponent.cs` L279–284（`caps:{…}` 手工拼）→ `DescribeCaps`
- **验收**：两组件 `caps=` 日志值一致；无新警告

### T1.3 JSON 工具统一
- **新建** `src/DesktopPallet.Host/Framework/JsonText.cs`：`AppendString(StringBuilder, string)`（合并 4 份 `AppendJsonString`）
- **改** `ScriptWidgetComponent.cs`、`DeclarativeWidgetComponent.cs`（随 T1.1 删除）；`BuildContext()`（L270–360）改 `Utf8JsonWriter` 或复用 `JsonText`
- **验收**：`host.log` 中 `widget create` 字段一致；`--probe-*` 不变

### T1.4 ExtChrome 合并（标题胶囊 + 关闭按钮）
- **新建** `src/DesktopPallet.Host/Rendering/ExtChromeRenderer.cs`
  - `Draw(rt, ChromeLayout chrome, string title, string glyph, bool light, float scale, int px, int py, byte accentR/G/B, bool closeHover, bool closePressed, Measure)`；逻辑取自 `DialogRenderer.DrawExtChrome`（L341–402）+ `MediaSourceDialog.Draw`（L409–451）
- **改** `DialogRenderer.cs` L341–402 → 调 `ExtChromeRenderer`
- **改** `MediaSourceDialog.cs` L409–451 → 调 `ExtChromeRenderer`；`MeasureTitle`（L383–392）下沉；`DialogRenderer.MeasureTitleWidth` 保留
- **验收**：两窗口视觉无差异（像素对比）；`MediaSourceDialog` 无 `_titleFormat` 重复构造

### T1.5 全局服务：主题与桌面度量
- **新建** `src/DesktopPallet.Host/Services/ThemeService.cs`：`Current{IsLight, AccentR/G/B}`、`Resolve(themeMode)`、`event Changed`；底层复用 `MetricsResolver.ReadAppsUseLightTheme/ReadAccentColor`
- **新建** `src/DesktopPallet.Host/Services/DesktopMetricsService.cs`：`Resolve()`（抽自 `ResidentHost.ResolveDesktop` L914–924，供 `WidgetWindow.QueryMetrics` L2493 复用）
- **改** `DialogWindow.cs` L110–122、`MediaSourceDialog.cs` L98–100 → `ThemeService.Current`
- **改** `ResidentHost.cs` L893–912（`OnThemeRequested`）→ 广播 `ThemeService.Changed`，对话框同步刷新
- **改** `WidgetWindow.cs` `QueryMetrics` L2493 → `DesktopMetricsService.Resolve`
- **验收**：切换主题后打开着的对话框同步变色；度量解析两处结果一致

### T1.6 对话框窗口壳抽象（可后置到 W3 前）
- **新建** `src/DesktopPallet.Host/Widgets/ExtWindowBase.cs`：`EnsureClass/Instances/StaticWndProc`、`NCCALCSIZE/NCHITTEST(HTCAPTION)/NCACTIVATE/ERASEBKGND`、指针跟踪、`EnsureMouseLeaveTracking`
- **改** `DialogWindow.cs`、`MediaSourceDialog.cs` 继承/组合；删重复的类注册与 NC 处理
- **验收**：两窗口拖动、关闭、DPI 行为不变
- **风险**：`DialogWindow` 有 `_edit` 子窗口与焦点逻辑，保留在其子类内

### W1 出口标准
`dotnet build` 0 警告；exe 10.0–10.6 MB；`--lint`/`--list-widgets`/`--probe-grid` 全通过；现有两插件运行正常。

## W2 · MSIX 化（不改前端）

| # | 文件 | 操作 | 风险 |
|---|---|---|---|
| T2.1 | `src/DesktopPallet.Core/ConfigStore.cs` | `ResolveRoot()`（L79–91）加打包态分支：`GetCurrentPackageFamilyName` 成功 → `RootDirectory = %LOCALAPPDATA%\DesktopPallet`；`EnsureInitialized()` 的“程序目录可写”检查仅对未打包态执行；`MigrateLegacyLayout()` 反向：打包态首启把 `AppDirectory\config`、`AppDirectory\widgets\*.zip` 复制到 `RootDirectory`（只一次，带 `.migrated-to-package` 留底，marker 防重） | 迁移重复执行 |
| T2.2 | `src/DesktopPallet.Host/Program.cs:515` | `new WidgetRegistry(AppContext.BaseDirectory, …)` → `WidgetRegistry(ConfigPaths.RootDirectory, …)` | — |
| T2.3 | `src/DesktopPallet.Host/Widgets/DialogWindow.cs:1250` | `Path.Combine(ConfigPaths.AppDirectory, "widgets")` → `ConfigPaths.WidgetsDirectory` | — |
| T2.4 | 新建 `src/DesktopPallet.Host/Package.appxmanifest` | `<Application Id="App" Executable="DesktopPallet.exe" EntryPoint="Windows.FullTrustApplication">`；`<Capabilities>` 仅 `runFullTrust`；`<StartupTask>` 声明 | D2/D3 未定 → 先做未打包验证 |
| T2.5 | `src/DesktopPallet.Host/Widgets/TrayIcon.cs` + `src/DesktopPallet.Core/ToolPaths.cs`（`AutoStart`） | 开机启动：打包态走 `Windows.ApplicationModel.StartupTask.RequestEnableAsync`，未打包保持 HKCU `Run` | 需 WASDK 引用或 P/Invoke |
| T2.6 | `src/DesktopPallet.Host/DesktopPallet.Host.csproj` | 若走单项目 MSIX：`<WindowsPackageType>MSIX</WindowsPackageType>`、`<EnableMsixTooling>true</EnableMsixTooling>`、`<AppxManifest>`、`<PublishProfile>` 自签 | — |
| T2.7 | `src/DesktopPallet.Host/Framework/ScriptHostClient.cs` L71 | 命名管道加 `PipeSecurity`（当前用户 ReadWrite）；MSIX 下实测 `--host` 子进程连接 | **W2 最大不确定点**：失败则 W3 拆独立 exe |
| T2.8 | `src/DesktopPallet.Host/Interop/DesktopProbe.cs`（`Embed`） | 实测 MSIX 全信任进程下 `SetParent(hwnd, WorkerW)` 返回值与 `WorkerW` 定位（完整性级别） | 失败则托盘退回 `bottom-most` 回退路径 |

**W2 出口标准**：自签 MSIX 安装 → 启动 → 两插件零改动加载 → `config.json` 在 `%LOCALAPPDATA%\DesktopPallet\config` 生成 → 文件夹托盘能列目录、打开文件。

## W3 · WinUI 3 对话框层 + 插件导入器 + 全局设置 + QuickJS 修复

### T3.1 插件导入器（可先行，不依赖 WinUI 3）
- **改** `src/DesktopPallet.Core/Widgets/WidgetPackages.cs`
  - 新增 `WidgetPackageReader.Inspect(zipPath) → ImportPlan{ Manifest, Errors, TotalBytes, EntryNames }`：路径规范化（禁 `..`/绝对路径/盘符/ADS）、解压总量 ≤ 16 MB、条目数上限、`WidgetSpecLinter.Validate`
  - 新增 `Install(zipPath, targetRoot) → InstallResult`：解压 `.staging/<uuid>` → 目标 `.old` rename → staging rename → 删 `.old`；旧包备份 `backup/plugins/<id>-<version>/`；保留 `config/widgets/<id>/`、`widget-data/<id>/`
- **改** `src/DesktopPallet.Host/Widgets/WidgetManager.cs`
  - `WidgetManagerContext` 增 `Func<string, ImportPlan> Inspect`、`Func<ImportPlan, bool> Import`、可选 `Func<string, bool> Uninstall`
  - `WidgetManagerLayoutCalc` 增 `ImportButtonRect(...)`
- **改** `src/DesktopPallet.Host/Widgets/ResidentHost.cs`
  - `BuildManagerContext()` 注入回调；导入成功后刷新注册表（`DiscoverAndLoad` 前清空或增量注册）+ `Reload()`；处理同 id 冲突（zip 与开发目录二选一）
- **改** `src/DesktopPallet.Host/Widgets/DialogWindow.cs`
  - `DialogMode.WidgetManager` 左栏列表头部加「导入插件…」；新增 `PickOpenFile`（复用 `PickFolderPath` 的 `IFileOpenDialog` COM 路径）
  - 确认框展示 `id/name/version/capabilities`（可读文案：File=读取指定文件夹、Shell=打开文件/程序、Media=控制媒体播放…），同 id 展示新旧版本并要求确认
- **改** `src/DesktopPallet.Host/Rendering/DialogRenderer.cs`（`DrawManager`）绘制入口按钮
- **验收**：导入 `media-control.zip` → 列表出现 → 启用 → 运行；损坏 zip 明确报错且不落位；覆盖同 id 保留实例配置

### T3.2 WinUI 3 对话框层
- **改** `src/DesktopPallet.Host/DesktopPallet.Host.csproj`
  - `<UseWinUI>true</UseWinUI>`、`<WindowsAppSDKVersion>`、组件子包引用（`Microsoft.WindowsAppSDK.WinUI/Foundation/InteractiveExperiences/Base`，**不引元包**）；TFM 升 `net8.0-windows10.0.22621.0`；`Platforms=x64` 显式
- **改** `Program.cs`
  - STA 线程先起 `DispatcherQueueController`，创建 XAML `Application`（无主窗口）；`GetMessageW` 循环保留
- **新写** `src/DesktopPallet.Host/Ui/Xaml/`（替换现有渲染）：
  - `CreateTrayDialogView`（`DialogLayoutCalculator`：4×1 格 + 外延）
  - `ChangePathDialogView`（同布局，初值/错误文案）
  - `WidgetManagerView`（7×2 格：左 3 列组件列表 + 右 4 列实例区；行高 72、开关 36×20、「增加托盘」62×22、「导入插件…」）
  - `MediaSourceDialogView`（3×2 格：列表 + 确定/取消）
  - `ExtWindowShell`：无标题栏、区 6 标题胶囊、区 3 关闭、顶部外延拖动、`DWMWCP_DONOTROUND`、`WS_EX_NOREDIRECTIONBITMAP`（XAML 窗口需 `ExtendsContentIntoTitleBar` + 自绘标题区的等效实现）
  - 数据绑定到现有 `WidgetManagerContext` / `WidgetEffect` / `WidgetScene` 模型，不直接碰文件系统
- **保留** `WidgetWindow`（D2D 托盘）与 `WidgetRenderer` 不动
- **可删/保留**：`DialogRenderer`、`DialogWindow` 切换完成后标记 obsolete 或删除
- **验收**：三窗口外观与 Ardot 画板 02/03（文件 `761071212560936`）一致；组件管理能开关/增加托盘/导入；媒体源弹窗能选择并写回 `selectedApp`
- **风险**：XAML 窗口圆角/背景与 `LiquidGlass` 自绘同心路径的兼容性；XAML Islands 与 `WS_EX_NOREDIRECTIONBITMAP` 的组合

### T3.3 全局控制升级
- **改** `ScriptWidgetComponent.cs`
  - 让 `BuildSettingsFrame` 对脚本插件生效：`_settingsMode` 时由宿主渲染 `manifest.settings.fields`，`Invoke("setting:*")` 走 `InstanceStore`
- **改** `publish/widget-v3/folder-tray/widget.js` + `manifest.json`
  - 删 `settingsFrame()`、`inSettings`、`toggleHidden`、`changeFolder` 手写逻辑；`manifest.json` 补 `settings.fields`（`showHidden` toggle、`folderPath` 文本）
- **改** `DeclarativeWidgetComponent.cs`
  - `Invoke` L981–1001 设置入口按 manifest 声明（新增 `settings.action: "inline|dialog|mediaSourcePicker"`）；`selectedApp` 键名从 `settings.fields[].key` + `optionsSource: "media.apps"` 推导，不再硬编码
  - `AppendMediaItems`（L607）与 `SelectedSession`（L725）共用 `MediaSelection.Resolve(store)`（新建 `Framework/MediaSelection.cs`）
- **改** `MediaSourceDialog.cs` + `Interop/MediaProbe.cs`
  - `MediaProbe` 加 `event SessionsChanged`（或刷新回调）；弹窗订阅后实时刷新列表，取代快照
- **改** `ResidentHost.cs` L727–772（`OnWidgetEffect`）
  - `selectMediaSource` 处理改为“由插件 `settings.action` 驱动”，而非“有 Media 能力即弹窗”
- **验收**：`folder-tray` 设置页改由宿主渲染且功能等价；`media-control` 设置弹窗不变；`items.media` 与 `media-control` 选中源一致；媒体切换时列表实时刷新

### T3.4 QuickJS 修复
- **改** `src/DesktopPallet.Core/Widgets/ScriptRuntime.cs`
  - `Dispose`（L336–345）：`_currentDeadline` 复位后 `FreeContext(_ctx)` + `FreeRuntime(_rt)`；补 `FreeValue`（`_exports/_onTick/_onCommand/_init`、中间 `dpValue/global`）
  - `OnInterrupt`（L29–34）静态字段 → 每 runtime 独立 `opaque`（`GCHandle` 或 deadline 指针）
  - 替代方案：unload 时不 Dispose runtime，改销毁整个 `--host` 子进程重启（一次性清空所有 JS 堆）
- **改** `ScriptHostRunner.cs`
  - `unload` 后清理 `PendingLogs`；`MemoryLimit/BudgetMs` 从 manifest 读取（`WidgetSpec` 可加 `memoryLimitMb` 可选字段）
- **改** `ScriptHostClient.cs`
  - 若 W2 管道实测失败：拆独立 `DesktopPallet.ScriptHost.exe`（csproj 第二输出，`Package.appxmanifest` 单独 `<Application>` 条目）；否则保持
- **验收**：反复「关闭/启动」实例 20 次后 `ProcessWorkingSetBytes` 不单调增长；单实例超时不影响其它实例

### T3.5 WASDK 准备（若 W3 采用 WinUI 3）
- **改** `DesktopPallet.Host.csproj`：`Microsoft.WindowsAppSDK.*` 组件包引用、`<WindowsPackageType>MSIX</WindowsPackageType>`（若 T2.6 未做）
- **改** `docs/plugin-spec-v1.md`：记录 UI 层与插件层边界

**W3 出口标准**：WinUI 3 对话框层 + 导入器 + 全局设置可用；现有两插件零改动；脚本泄漏修复；exe 11–15 MB（框架依赖）。

## W4 · 可选：精简运行时（D4 决策后）
- **改** `publish/widget-v3/folder-tray/manifest.json` + `widget.js` → 纯声明式（`ui.primitives: items.source=fs` + `settings.fields`），删除脚本
- **删** `src/DesktopPallet.Core/Widgets/QuickJs.cs`、`ScriptRuntime.cs`
- **删/改** `Framework/ScriptHostClient.cs`、`ScriptHostRunner.cs`、`ScriptWidgetComponent.cs`（`IWidgetComponent`/`WidgetRegistry` 去掉脚本分支或留空实现）
- **改** `DesktopPallet.Host.csproj`：删 `DirectPInvoke Include="quickjs"`、`LinkerArg`、`QuickJsLib` 属性
- **删** `vendor/quickjs-ng/build/*.lib`（保留源码？D4 决定）
- **验收**：exe 减约 3–4 MB；`--list-widgets` 只列声明式插件；`folder-tray` 功能等价

## 4. 任务依赖与里程碑

```
T0.1–T0.5 ──► T1.1 ─► T1.2 ─► T1.3 ─► T1.4 ─► T1.5 ─► T1.6
                                                     │
                     ┌───────────────────────────────┘
                     ▼
              T2.1–T2.8（MSIX） ──► 里程碑 M1：可安装 MSIX、插件零改动
                     │
                     ▼
        ┌────────────┴────────────┐
        ▼                         ▼
  T3.1 导入器（可提前）     T3.2 WinUI3 对话框层
        │                         │
        └──────────► T3.3 全局设置 ─► T3.4 QuickJS 修复 ─► M2
                                                     │
                                                     ▼
                                              T3.5 / T4（视 D1–D6）
```

- **M0**（W0 末）：决策定稿，规范 v1.2。
- **M1**（W2 末）：MSIX 可安装、现有插件零改动、10–12 MB。
- **M2**（W3 末）：WinUI 3 对话框层 + 导入器 + 全局设置 + 脚本稳定，11–15 MB。
- **M3**（W4，可选）：去 QuickJS，再减 3–4 MB。

**阻塞项提醒**：T3.2 依赖 D3（框架依赖）与 D1；T2.5 依赖 WASDK 引用（若 W3 才引入，则开机启动的 MSIX 改造顺延到 T3.5）；T4 依赖 D4；T0.3 依赖 D5；T0.4 的精确位掩码需在 T1.2 落地后用 `DescribeCaps` 复核。

## 5. 通用约束（每阶段都适用）

1. **构建**：`source environments/activate.sh` + `DOTNET_CLI_HOME`、`NUGET_PACKAGES`、`TEMP/TMP` 重定向（见项目记忆）；`dotnet build DesktopPallet.sln -c Debug`；AOT 发布后手动跑 MSVC `link.exe @obj\Release\...\native\link.rsp`（LIB=MSVC14.44+SDK10.0.26100 um/ucrt）。
2. **部署前**：`Get-Process DesktopPallet | Stop-Process -Force`；先备份到 `backup/V0.3.0-pre-<阶段>/`。
3. **MSIX 相关全部需实测**：`--host` 管道、`SetParent(WorkerW)` 完整性级别、`StartupTask`、XAML 窗口与 `WS_EX_NOREDIRECTIONBITMAP` 组合、DirectComposition 内容截图不可用的限制。
4. **规范只增不改**：新字段走小版本（`v1.2`），破坏性变更新开 `v2` 文档。
5. **不改插件契约**：ABI v4、`WidgetFrame`、`IWidgetComponent` 的公开语义在 W1–W3 保持不变；变化只在宿主实现层。
6. **验收用命令**：`--lint`、`--list-widgets`、`--probe-grid`、`--probe-media`、`--pack`；回归基准为 `environments/.tmp/dp-*` 部署产物。

## 6. 相关文档

- `docs/plugin-spec-v1.md` — 插件规范（ABI v4、原语、设置、区、能力位）
- `docs/schema/widget-manifest.schema.json` — manifest JSON Schema
- `docs/widget-architecture-v3.md`、`docs/widget-framework.md` — 架构与组件框架
- `docs/folder-tray-widget-design.md`、`docs/context-menu-native-plan.md` — 组件设计与右键菜单计划
- Ardot 设计稿：文件 `761071212560936`（《DesktopPallet V0.3.0 · 平面 UI 效果》，画板 01 桌面总览 / 02 8 区模型与组件管理 / 03 创建托盘·媒体源·规范）
