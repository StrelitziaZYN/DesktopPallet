# DesktopPallet 迁移与重构路线图（WinUI 3 / MSIX / 组件合并）

> 状态：**规划稿**（2026-12-23 定稿，尚未实施）。本文件是后续改造的长期指引，与 `docs/plugin-spec-v1.md`（插件规范）、`docs/widget-architecture-v3.md`（架构）并列。  
> 基线与结论来自 2026-12-23 的只读代码盘点、体积估算与迁移兼容性分析；所有“文件级任务”均标注了证据行号，实施时以当前源码为准重新定位。

---

## 0. 一句话原则（第一性原理：按“输出产物”归类，不按“界面”归类）

产品里所有东西最终只产生三种输出：**画面**（条目/控件 → 矩形 → 绘制/命中）、**宿主动作**（找组件 → 改配置 → 重载）、**数据**（实例存储 / 探测快照 / 文件）。精简的检验标准是：一类输出只有一处实现；不是就合并。

1. **先合并宿主、再换壳**：不先合并重复实现就迁 WinUI 3，会把重复放大一倍。
2. **迁移是“换加载机制”，不是“重写插件”**：manifest / ABI v4 / `WidgetFrame` / `WidgetSpecLinter` / 声明式引擎 / D2D 托盘渲染与 WinUI 3 无关，**现有 `dp.folder-tray` 1.1.0 与 `dp.media-control` 2.0.0 迁移后无需改一行代码**。
3. **不拆安全层**：能力位 + 作用域校验挡不住恶意插件（`widgets/` 目录即授权），但它是“防误用 + 进程隔离”的兜底。真正的功能天花板是宿主暴露的**原语/数据/缓存 API**；剪枝应删“脚本引擎”而不是“安全层”。
4. **窗口统一看“行为输出”，不统一看“实现类”**：对话框与托盘不是两套产品——同一个外延几何、同一套关闭/标题/拖拽/命中、同一种条目绘制；差别只在内容区（托盘=插件帧网格，对话框=表单/列表）。因此应有一个 `ShellWindow` 基类 + 一个 `DisplayList` 内容层，而不是三套渲染器 + 两套窗口壳。
5. **动作接口只有一个 `HostActions`**：CLI、托盘、组件管理、媒体源弹窗都在重复“找组件实例 → 替它做某事”；应全部落到 `HostActions`，导入器的 `Inspect/Import/Uninstall` 也长在它上面。
6. **插件的 UI 与宿主的 UI 是同一种语言**：`settings.fields` 既然能渲染成表单，就能渲染对话框内容——三窗口（创建托盘/更改路径/组件管理/媒体源）的内容改成 `DialogSpec` 声明，`DialogWindow` 只做壳 + 编译 spec 为 DisplayList；WinUI 3 则退为“可选换壳”，不再是重写三窗口的理由（见 D7）。
7. **子进程与文件作用域同源**：`ScriptHostClient` 按“同 exe + 环境变量 + 最小路径集”复制一份文件系统给子进程（而不是只认 `AppContext.BaseDirectory`）——这一步同时解决 MSIX 下 `widgets/` 不在包内、子进程与主程序目录不一致的问题。
8. **数据三形态统一为“写入校验过的 JSON 文本”**：`InstanceStore` 是唯一存储；`WidgetSpecLinter` 是唯一校验；`JsonText` 是唯一转义；`Catalog`（待建）是唯一数据源清单——不再在窗口/组件里各读一遍 DPI/主题/媒体/性能。

## 0.1 版本划分与分支映射（2026-12-23 17:16 用户确认）

> 两个长生命周期分支承载路线图，互不混杂：**r1 = 代码重构与合并（行为不变）**，**r2 = WinUI 3 / MSIX 自包含化改造**。**规则：未合并到 main 并打 release tag 之前，不改版本号**（csproj/README 的 `V0.3.0` 在 r1、r2 期间均保持不变；版本号仅在合并发布时由 tag 决定）。

| 分支 | 版本 | 承载的路线图阶段 | 内容 | 出口里程碑 |
|---|---|---|---|---|
| `rebuild-r1`（已有，当前 HEAD） | **不变（V0.3.0）**——合并 main + tag 时才定版本 | **W0 · W1**（纯重构；不引入 WASDK/MSIX 依赖、不改行为） | W0 文档/决策（T0.1–T0.5）；W1 全部 T1.1–T1.11（InstanceStore / 能力策略 / JsonText / 度量同源 / ThemeService / ShellWindow / DisplayList / HostActions / 清理 / PerfPresenter / Catalog）；T3.4 QuickJS 修复（**保留 QuickJS**，r1 不删脚本） | **M0b**（W1 末：组件合并完成、插件零改动、10–12 MB） |
| `rebuild-r2`（从 r1 完成后分叉） | **不变（V0.3.0）**，合并 main + tag 时再定（建议 `V0.4.0`，y=架构能力） | **W2 · W3 · W4** | W2 MSIX 自包含化（T2.1–T2.8）；W3 全部：T3.1 导入器、T3.2 混合架构对话框（DialogSpec + XAML 容器 + 自绘 DisplayList）、T3.3 全局控制升级、T3.4/T3.5 WASDK；W4 删 QuickJS + `folder-tray` 声明式等价验收（D4） | **M1**（W2 末：自包含 MSIX 可安装）→ **M2**（W3 末） |

**边界规则**：
- r1 只合并/复用/去重、**不改行为**、不引入 WASDK/MSIX 依赖；r2 才做 UI 框架与打包形态变更。
- **T3.1 导入器整块归 r2**（含 `WidgetPackageReader.Inspect/Install` 数据层，17:16 确认）。
- **r1 期间保留 QuickJS**（只修 `ScriptRuntime.Dispose` 泄漏与 `OnInterrupt` 每 runtime 独立 deadline；删引擎 + `folder-tray` 改声明式放 r2 验收）。
- **等 r1 完成（M0b）再建 `rebuild-r2`**（`git switch -c rebuild-r2`）；r1 的 W1 成果是 r2 的地基，r2 不得反向修改 r1 的合并结果。
- 版本号：**未合并到 main / 未打 release tag 前不改**（`DesktopPallet.Host.csproj` 的 `Version 0.3.0`、README 的 `V0.3.0` 在 r1/r2 期间保持不动）；合并发布时按 SemVer 打 tag（r1 → `v0.3.x`，r2 → `v0.4.0`）。

## 1. 现状基线（已核实）

| 项          | 值 / 位置                                                                                                                                                                  |
| ---------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| 发布产物       | 原生 AOT 单 exe **10.1 MB**（`src/DesktopPallet.Host/bin/Release/net8.0-windows10.0.19041.0/win-x64/native/DesktopPallet.exe`，10,108,416 B），含静态链接 QuickJS 2.75 MB，仅依赖系统 DLL |
| 部署目录       | `E:\系统工具\DesktopPallet` ≈ 59 MB，其中大头是 `backup/`、旧 exe、`host.log`，非运行时                                                                                                   |
| 官方插件       | `dp.folder-tray` 1.1.0（脚本，caps **7999** 过宽）、`dp.media-control` 2.0.0（纯声明式，caps 8247）                                                                                    |
| 示例脚本       | `publish/widget-v3/widget.js`（系统资源）**无 manifest、未打包、组件管理不可见**                                                                                                           |
| 依赖         | `Vortice.Direct2D1/Direct3D11/DXGI/DirectComposition` 3.9.0 + CsWin32 0.3.382 + QuickJS 静态库 + .NET 8 NativeAOT；无 WinRT / Windows App SDK 依赖                             |
| exe 目录硬依赖  | `ConfigPaths.ResolveRoot()`（`Core/ConfigStore.cs:79`）、`Program.cs:515`、`DialogWindow.cs:1250`                                                                           |
| 主要重复       | 实例存储 3 处；能力白名单 2 处；ExtChrome 2 处（将变 3 处）；对话框窗口壳 2 处；性能指标 C#/JS 两份；`AppendJsonString` 4 处                                                                                |
| QuickJS 问题 | `--host` 是同一 exe 再起进程（不能独立裁剪）；`ScriptRuntime.Dispose` 空实现致 JS 堆泄漏；单进程 256 MB Job 上限；`OnInterrupt` 静态 `_currentDeadline`；P/Invoke 靠魔法 tag 常量                             |
| 构建环境       | 离线 NuGet 缓存无 `Microsoft.WindowsAppSDK` / Runtime 包；Windows SDK 10.0.26100 含 `makeappx.exe`；AOT 需手动 MSVC `link.exe @link.rsp`                                            |

### 1.1 结构诊断（第一性原理：按产物归类的重复清单，2026-12-23 复查）

> “画面 / 动作 / 数据”三类输出各自的实现数量。目标：每类只保留一处，其余变成它的参数或视图。

| 输出类          | 现有实现（处数）                                                                                                                                                                  | 位置                                                                                                                                                                                | 归并后的唯一实现                                                 |
| ------------ | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | -------------------------------------------------------- |
| 画面·条目渲染      | **4 处**：托盘帧网格、对话框表单+组件管理列表、媒体源列表、设置面板                                                                                                                                     | `WidgetRenderer.cs`（914 行）、`DialogRenderer.cs`（623 行，含 `DrawManager`）、`MediaSourceDialog.cs` 自绘、`DeclarativeWidgetComponent.BuildSettingsFrame`（设置页走 `WidgetRenderer` 的 items 绘制） | `DisplayList`（T1.7）统一条目模型 + 绘制/命中；各窗口只提供“内容 spec → 条目列表” |
| 画面·外延 chrome | **2 处**（将变 3 处）：`DialogRenderer.DrawExtChrome`、`MediaSourceDialog.Draw` 的标题胶囊+关闭按钮                                                                                        | `DialogRenderer.cs:341–402`、`MediaSourceDialog.cs:409–451`                                                                                                                        | `ShellWindow`（T1.6）绘制一次；三窗口与托盘共用                         |
| 画面·外延几何      | 硬编码常量 + 每处各自乘 `scale`                                                                                                                                                     | `ExtWindowLayout.CellW/CellH/ExtX/ExtY`（112/147/45/59）vs `MetricsResolver` 运行时 112×147；`ExtX*scale` 与 `round(0.4*Cell)` 半像素误差                                                     | `ExtWindowLayout` 改读 `DesktopMetrics`（T1.4），全产品唯一缩放      |
| 画面·着色/金属色    | `Color4 C()` **4 份**                                                                                                                                                      | `Fluent2.cs:55`、`DialogRenderer.cs:130`、`WidgetRenderer.cs:310`、`MediaSourceDialog.cs:417`                                                                                        | `Fluent2.C` 一处（T1.9）                                     |
| 画面·悬停/白光/rim | 已收口 `GlassLight` 唯一光照原语                                                                                                                                                   | `GlassLight.cs`、`HoverHighlight.cs`、`LiquidGlass.cs`                                                                                                                              | 保留；删除已无引用的 `GlassTitleBar.cs`（T1.9）                      |
| 动作·宿主操作      | `WidgetManagerContext`（8 个 Func）、`ResidentHost.OnWidgetEffect`、`Program.cs` CLI 分支、`DialogWindow.OnDialogSaved` 各自“找组件→处理”                                                | `WidgetManager.cs:40–54`、`ResidentHost.cs:727–772`、`Program.cs:349–353`                                                                                                           | `HostActions`（T1.8）一次实现，其余是它的视图                          |
| 动作·事件分发      | 窗口壳/NC 处理/指针跟踪/关闭按钮/命中各写一套：`WidgetWindow`（2518 行）、`DialogWindow`（1391 行）、`MediaSourceDialog`（454 行）                                                                       | 三文件顶部 ~300 行各自重复（类注册、`Instances`、`StaticWndProc`、`WM_NCCALCSIZE/NCHITTEST/NCACTIVATE/ERASEBKGND`、`EnsureMouseLeaveTracking`）                                                      | `ShellWindow`（T1.6）基类                                    |
| 数据·实例存储      | **3 处**：`ScriptWidgetComponent`（已迁 `InstanceStore`）、`DeclarativeWidgetComponent`（仍自带 `LoadStore/SaveStore/GetRaw/…` 未迁）、`ResidentHost.ApplyMediaSource`（`JsonObject` 读改写） | `DeclarativeWidgetComponent.cs:119–252`、`ResidentHost.cs:786–796`                                                                                                                 | `InstanceStore` 唯一（T1.1，**当前未完成，见 §1.2 阻塞**）             |
| 数据·JSON 转义   | **4 份** `AppendJsonString` 私有副本                                                                                                                                           | `DeclarativeWidgetComponent.cs:1175`、`ScriptWidgetComponent.cs:460`、`MediaProbe.cs:597`、`SystemPerformanceProbe.cs:279`                                                           | `JsonText` 一处（T1.3）                                      |
| 数据·能力白名单     | 2 份（已收口）                                                                                                                                                                  | `WidgetCapabilityPolicy.cs`（新增）；`ScriptWidgetComponent.Create` 已调用                                                                                                                | 保留                                                       |
| 数据·主题/度量     | 三窗口各自 `ReadAppsUseLightTheme/ReadAccentColor/GetDpiForSystem` + `ResidentHost.ResolveDesktop` 与 `WidgetWindow.QueryMetrics` 两份解析                                          | `DialogWindow.cs:110–133`、`MediaSourceDialog.cs:96–104`、`WidgetWindow.cs:2493`、`ResidentHost.cs:914–924`                                                                          | `ThemeService` + `DesktopMetricsService`（T1.5）           |
| 数据·性能指标      | **2 份**：C# `AppendPerfItems` + JS `buildMetas`                                                                                                                            | `DeclarativeWidgetComponent.cs:512–605`、`publish/widget-v3/widget.js:94–172`（**D5：将删除，不再迁移**）                                                                                                      | 单一 `PerfPresenter`（T1.10）                                     |
| 数据·媒体源选择     | `selectedApp` 键名 3 处硬编码；`items.media` 与 `media-control` 解析不一致                                                                                                             | `DeclarativeWidgetComponent.cs:729/1006`、`ResidentHost.cs:795`                                                                                                                    | `MediaSelection.Resolve` + 设置入口声明化（T3.3）                 |
| 数据·窗口数据读取    | 每窗口各自读 DPI/主题/配置/媒体/性能，缺统一缓存                                                                                                                                              | 同上                                                                                                                                                                                | `Catalog`（T1.11，轻量：快照 + 订阅失效）                            |

### 1.2 工作树状态（2026-12-23 16:22 复查）

- 另一会话（rebuild-r1）已提交 3 个 commit：`282d613`（统一绘制引擎与外延布局，收口实例存储与能力策略）、`58ac5be`、`200dc76`（第一性原理与结构诊断路线图更新）。
- 已完成：`WidgetCapabilityPolicy`、`InstanceStore`、`JsonText` 已建；`ScriptWidgetComponent` 全部改调三者（16:21 的 CS0103 `BuildStoreDataJson` 已修为 `_store.ToJsonObjectText()`，当前 `dotnet build` 0 错误）；`DialogRenderer`/`WidgetRenderer`/`LiquidGlass`/`HoverHighlight`/`DialogWindow`/`MediaSourceDialog`/`WidgetManager` 已做 8 区外延化与光照精简。
- **仍未完成**（16:22 实测）：
  - `DeclarativeWidgetComponent` 仍自带 `LoadStore/SaveStore/GetRaw/…/AppendJsonString`（3 处私有存储/JSON 方法，T1.1/T1.3 只做了脚本侧）；
  - `AppendJsonString` 副本仍 4 份（Declarative、Script、MediaProbe:597、SystemPerformanceProbe:279）；
  - `Color4 C()` 私有副本仍 3 份（DialogRenderer/WidgetRenderer/MediaSourceDialog）；
  - `HostActions`、`DisplayList`、`DialogSpec`、`ShellWindow`、`ThemeService`、`DesktopMetricsService`、`PerfPresenter`、`Catalog` **均尚未创建**；
  - `ResidentHost.ApplyMediaSource` 仍走 `JsonObject` 读改写。
- 待确认清理：`GlassTitleBar.cs` 无引用（已改外延模型）；`Isolation.cs` 无调用方。

## 2. 目标形态与体积预期

| 里程碑                                         | 应用包体积                                         | 相对 10.1 MB 增量 |
| ------------------------------------------- | --------------------------------------------- | ------------- |
| M1：W1 组件合并 + W2 MSIX 打包（保留现有前端）             | 10–12 MB                                      | +1~2 MB       |
| M2：W3 WinUI 3 对话框层（托盘仍 D2D）+ QuickJS 独立宿主进程 | 11–15 MB（+ 用户机 WinAppSDK Runtime ~50 MB，框架依赖） | +1~5 MB       |
| M3（可选）：去 QuickJS（声明式替代脚本）                   | 再减 3–4 MB                                     | —             |
| 自包含（`WindowsAppSDKSelfContained=true`）      | 150–250 MB                                    | 不推荐，仅备选       |

> 均为估算，非实测：本机离线缓存无 WASDK 包，结论依赖公开资料（WASDK 1.8 框架依赖“小包 AOT”约 6 MB 级；WinUI 必需组件自包含实测约 170 MB）。实际以 `dotnet publish` 产物为准。

## 3. 决策点（未定即阻塞对应任务）

| #  | 决策                                                | 阻塞                       | 影响                                                                                                                        |
| -- | ------------------------------------------------- | ------------------------ | ------------------------------------------------------------------------------------------------------------------------- |
| D1 | 是否必须支持 Win10 1809/19041                           | T3.2                     | **已定（17:08）：放弃 Windows 10，仅支持 Windows 11**（TFM 可升 `net8.0-windows10.0.22621.0` 及以上；XAML 控件、Mica/亚克力、`DesktopWindowXamlSource` 等不再受 19041 限制） |
| D2 | 分发渠道：Store 还是自签 MSIX                              | T2.4、T2.6                | **已定（17:08）：Store + GitHub Release 双轨并行**——Store 走微软签名与自动更新，GitHub Release 附自签 MSIX + 证书说明；同一产物、同一 `Package.appxmanifest`，两套签名配置 |
| D3 | 能否接受用户机预装 Windows App Runtime（框架依赖）               | T3.2、T3.5                | **已定（2026-12-23 17:03）：选自包含（`WindowsAppSDKSelfContained=true`），MSIX 包体 ~150–250 MB，换取离线/受限环境“装上即跑”，版本自控**                 |
| D4 | 是否保留第三方脚本插件生态                                     | T4                       | **已定（17:03）：不保留脚本引擎**——W4 提前并入 W3/W4 主线（删 QuickJS/ScriptHost/`--host`），`dp.folder-tray` 改声明式；`entry` 包在 `--lint` 直接报错     |
| D5 | `publish/widget-v3/widget.js`（系统资源）是示例还是第一方插件     | T0.3                     | **已定（17:10）：删除**。系统资源不再作为插件保留；`PerfPresenter`（T1.10）只服务声明式 `items.source=perf` 与设置表单 |
| D6 | 全信任模式是否仅限“自写插件目录”                                 | T3.3                     | **已定（17:08）：开放信任**——任何来源的插件都可能进入分发；但**保留对“访问系统”的风险管控**（见 §3.1，不再以能力位为唯一门控） |
| D7 | 三窗口内容是否改为**声明式 spec**（内容声明、`DialogWindow` 调用路径不变） | T1.4、T1.6、T1.7、T3.2、T3.3 | **已定（17:03）：混合架构**——前端 `DialogSpec`/`DisplayList` 声明式，后端 `ShellWindow` 自绘 + WinUI 3 XAML 容器/Custom XAML 控件做宿主（见 T3.2 C 案） |

### 3.1 风险管控（D6 已定：开放信任 + 对系统访问做管控）

> 17:08 决策：**插件来源不设白名单（开放信任）**，但插件对系统的访问仍须受控。目标不是“拦恶意插件”（挡不住），而是：**把可审计、可撤销、用户可知情**做成产品能力，同时不阻碍插件功能丰富度。

| 风险面 | 管控手段 | 归属 |
|---|---|---|
| **知情** | 导入/启用时显示“权限清单”（可读文案：File=读取指定文件夹、Shell=打开文件/程序、Media=控制媒体播放…）+ 来源（本地文件/包内/Store）；`manifest` 记录 `author/description` 并展示 | T3.1 导入器（确认框）；组件管理行内标签 |
| **信任分级** | 两档：`standard`（只读数据 + 打开文件）与 `elevated`（Shell 打开任意路径 / 写系统位置 / 网络）；`elevated` 每项操作二次确认或首次启用时显式同意，结果记入实例存储 `consent` | T3.3 `settings.action` / 能力位之上再加一层 |
| **最小权限默认** | 新插件默认 `standard`；`elevated` 需用户在导入确认框勾选；能力位仍是过滤层（不删） | `WidgetCapabilityPolicy` 保留 + consent 判定 |
| **可审计** | 每次 `effect`（open/openFolder/pickFolder/media）写 `host.log` 的 `[audit]` 行：实例 id、动作、目标摘要、结果；`--audit` 或组件管理可看最近 N 条 | 现有 `ApplyEffects`/`ExecuteEffect` 加审计落盘（当前只写内存日志） |
| **可撤销** | 卸载/禁用即失效；`consent` 可重置（设置里“撤销权限”）；`--purge-widget` 清理 `widget-data/` 与 `config/widgets/<id>/` | `HostActions.Uninstall`（T3.1） |
| **文件作用域** | 声明式只读 `folderPath` 一层（`File`）；`Shell` 打开目标必须命中作用域校验 `ValidateScopeRef`（**不因开放信任移除**） | 保留 `ValidateScopeRef` + `FileOps` 校验 |
| **爆炸半径** | 进程隔离保留：即使删脚本引擎，声明式插件的数据/命令仍在 `DeclarativeWidgetComponent` 内受 `Interact/Timer` 门控；未来若引入其他执行器，必须独立进程/Job 上限 | `WidgetCapabilityPolicy` + `Interact`/`Timer` 门控 |
| **更新与来源完整性** | Store 分发由微软签名；GitHub Release 自签 MSIX 附公钥指纹与签名说明；插件 zip 校验 SHA-256（`manifest` 可选 `sha256` 或发布清单）并在导入时显示 | T2.4/T2.6 + T3.1 |

**明确不做的**：不恢复签名强制（V0.3.0 已定“`widgets/` 目录即授权”）；不因为开放信任就放开 `ValidateScopeRef`/手势门/能力位——它们已从“安全墙”降级为“防误用 + 审计点”，保留成本极低。

---

## W0 · 校正与决策（无代码）

| #    | 文件                                            | 操作                                                                                                                                                                                                     | 验收                                        |
| ---- | --------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ | ----------------------------------------- |
| T0.1 | `docs/plugin-spec-v1.md`                      | 新增 §11「扩展点路线」：原语新增机制、`settings.fields` 对脚本生效、`widget-data/` 缓存 API、Canvas 通道；版本升至 v1.2（只增不改）                                                                                                           | 文档评审通过                                    |
| T0.2 | `docs/schema/widget-manifest.schema.json`     | 同步 schema 说明；如需 `zones.*.buttons` 泛化，加兼容约束                                                                                                                                                             | `--lint` 对旧 manifest 仍通过                  |
| T0.3 | `publish/widget-v3/widget.js`                 | **已定（D5）：删除** `publish/widget-v3/widget.js`（`git rm`）；`publish/widget-v3/` 只保留 `folder-tray`、`media-control` 两个官方插件目录与 zip；相关文档引用（`docs/widget-framework.md`、`docs/widget-architecture-v3.md` 等）标注“脚本示例已移除” | 目录无残留；`--list-widgets` 不出现系统资源 |
| T0.4 | `publish/widget-v3/folder-tray/manifest.json` | `capabilities` 收紧：按 `BuildContext` 实际使用位核算（Render 1 | Interact 2 | Timer 4 | LocalStorage 16 | Theme 32 | File 1024 | Shell 2048 | FileOps 4096 = **7223**，勿漏；当前 7999 含未用的 Performance/System/Media 等） | `--lint` + `--list-widgets` 通过，文件夹托盘功能不退化 |
| T0.5 | —                                             | **D1–D7 已全部落定（17:03/17:08/17:10）**，记录写入本文件 §3/§3.1：D1 仅 Win11、D2 Store+GitHub Release 双轨、D3 自包含、D4 删脚本引擎、D5 删除 widget.js、D6 开放信任+系统访问风险管控、D7 混合架构。同步落 CONTRIBUTING 规范条目 | 代码阶段可开工 |

## W1 · 宿主组件合并（纯重构，不改行为）


### T1.1 实例存储合并（最大收益，先做；**当前只完成了 1/3，见 §1.2**）

- **新建** `src/DesktopPallet.Host/Framework/InstanceStore.cs`（已由另一会话新建）
  - `Load(widgetId, instanceId)` / `TryPatch(patchJson, out reason)` / `GetRaw/GetBool/GetStringList/SetRaw` + `Snapshot`
  - 统一表示：值一律 JSON 文本；`schemaVersion` 跳过；64 键 / 8 KB 值 / 32 KB 总量限额（常量从两组件抽出）
  - `ResidentHost.ApplyMediaSource` 的 `JsonObject` 读改写改为调 `InstanceStore.TryPatch`
- **改** `src/DesktopPallet.Host/Framework/ScriptWidgetComponent.cs`（已迁大半）
  - 删 `LoadStoreLocked/ApplyStorePatch/BuildStoreDataJson/BuildStoreFile/AppendJsonString`（L164–266, L460），改调 `InstanceStore`；删 `StoreKeyLimit` 等常量（L39–42）
  - **立即修复**：`BuildContext` 的 `storeData` 仍调已删除的 `BuildStoreDataJson` → 改 `_store.ToJsonObjectText()`（CS0103）
- **改** `src/DesktopPallet.Host/Framework/DeclarativeWidgetComponent.cs`（**未完成**）
  - 删 `LoadStore/SaveStore/GetRaw/GetBool/SetRaw/GetStringList/SerializeStringList/SerializeString/TrimJsonString/AppendJsonString`（L119–252, L1175–1194），字段 `_store` 改 `InstanceStore`；删 L19–22 常量
- **改** `src/DesktopPallet.Host/Widgets/ResidentHost.cs` L786–796（`ApplyMediaSource`，**未完成**）
- **验收**：`dotnet build` 0 错误 0 警告；`--list-widgets` 输出与改前一致；`folder-tray` 的 `showHidden`、`media-control` 的 `selectedApp` 读写正常；`--lint` 通过
- **风险**：`ApplyStorePatch`（Script）是“透传原文”，`GetStringList` 是“解析 JSON 数组”。**先定表示再写**：`SetStringList` 必须写 `SerializeStringList` 产生的 JSON 数组文本；`["*"]` 哨兵由 `IsAllApps` 解释，不属存储层职责。

### T1.2 能力白名单合并

- **新建** `src/DesktopPallet.Core/Widgets/WidgetCapabilityPolicy.cs`  
  |  |  |  |  |  |  |  |  |  |  |  |  |  
  | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
  - `static WidgetCapability Grant(declared, hostGranted)`（白名单 `Render|Interact|Timer|DesktopMetrics|Theme|LocalStorage|System|Performance|File|Shell|FileOps|Media`）
  - `static string DescribeCaps(WidgetCapability)` → `{"storage":true,…}` 片段
- **改** `ScriptWidgetComponent.cs` L112–131 与 `DeclarativeWidgetComponent.cs` L81–97 → 调 `Grant`
- **改** `ScriptWidgetComponent.cs` L279–284（`caps:{…}` 手工拼）→ `DescribeCaps`
- **验收**：两组件 `caps=` 日志值一致；无新警告

### T1.3 JSON 工具统一

- **新建** `src/DesktopPallet.Host/Framework/JsonText.cs`（已建）：`AppendString/String/Quote/QuoteList`
- **改** `ScriptWidgetComponent.cs`（已改用 `JsonText`，但 L460 的私有 `AppendJsonString` 未删）、`DeclarativeWidgetComponent.cs`（随 T1.1 删除 L1175 副本）；`MediaProbe.cs:597`、`SystemPerformanceProbe.cs:279` 的 `AppendJsonString` 改调 `JsonText`；`BuildContext()` 改 `Utf8JsonWriter` 或继续用 `JsonText`
- **验收**：`grep -rn "AppendJsonString" src/ --include=*.cs` 只剩定义处（或 0）；`host.log` 中 `widget create` 字段一致；`--probe-*` 不变

### T1.4 外延几何统一：`ExtWindowLayout` 跟随 `_metrics`（原 ExtChrome 合并，已按新方案修订）

> 原计划新建 `ExtChromeRenderer` 合并三处标题胶囊/关闭按钮绘制。**修订**：绘制合并并入 T1.6 的 `ShellWindow`（三窗口共用一份 chrome 绘制），本任务只做几何来源统一，不再单独建渲染器。

- **三步完成（由三方讨论并入：度量同源 + 对话框声明式 + 窗口基类）**：
  1. 度量：`ExtWindowLayout` 去掉硬编码 `CellW/CellH/ExtX/ExtY`，改为接收 `DesktopMetrics`（`metrics.CellWidth/CellHeight`）与 `ChromeScale`；外延取 `WidgetGeometry.ExtX/ExtY`（`round(0.4×Cell, AwayFromZero)`）同式；**只保留一处缩放**（度量值已是物理像素，勿再乘 `_scale`，修掉当前 `round(0.4×112)×scale` 的半像素误差）。
  2. 调用方接宿主当前度量快照：`WidgetManagerLayoutCalc.LogicalWidth/LogicalHeight`（`WidgetManager.cs:70–71`）、`DialogLayoutCalculator.LogicalWidth/LogicalHeight`（`DialogRenderer.cs:37–38`）、`MediaSourceDialog`（`:102–104, 148`）全部改签 `DesktopMetrics`；对话框 `_scale = dpi/96` 改 `ChromeScale(_dpiScale)`。
  3. 浏览器/`--lint` 复核：本机 112×147 → 45/59，外框 cols×112+90 / rows×147+118，与 Ardot 画板 02/03 一致。
- **改** `Rendering/ExtWindowLayout.cs`、`Widgets/WidgetManager.cs`、`Rendering/DialogRenderer.cs`、`Widgets/MediaSourceDialog.cs`、`Widgets/DialogWindow.cs`（`_titleBarH` L133 等）、`Interop/MetricsResolver.cs`（复用 T1.5 的 `DesktopMetricsService`）
- **验收**：100%/125%/150% 缩放下三窗口外框与 `TrayChrome.Compute` 结果一致；关闭按钮贴 `w−4−32`；与托盘在同一度量下外延逐像素同值；两窗口视觉与当前无差异
- **风险**：`DialogWindow._titleBarH`、拖拽热区与 `ExtWindowLayout` 常量耦合，需一并改；若 D7 选 XAML，本任务仍需先完成（XAML 窗口也读同一度量）

### T1.5 全局服务：主题与桌面度量

- **新建** `src/DesktopPallet.Host/Services/ThemeService.cs`：`Current{IsLight, AccentR/G/B}`、`Resolve(themeMode)`、`event Changed`；底层复用 `MetricsResolver.ReadAppsUseLightTheme/ReadAccentColor`
- **新建** `src/DesktopPallet.Host/Services/DesktopMetricsService.cs`：`Resolve()`（抽自 `ResidentHost.ResolveDesktop` L914–924，供 `WidgetWindow.QueryMetrics` L2493 复用）
- **改** `DialogWindow.cs` L110–122、`MediaSourceDialog.cs` L98–100 → `ThemeService.Current`
- **改** `ResidentHost.cs` L893–912（`OnThemeRequested`）→ 广播 `ThemeService.Changed`，对话框同步刷新
- **改** `WidgetWindow.cs` `QueryMetrics` L2493 → `DesktopMetricsService.Resolve`
- **验收**：切换主题后打开着的对话框同步变色；度量解析两处结果一致
- **补充（并入 T1.7）**：本服务同时是 T1.4 的度量来源，所有窗口只读它，不再各自读 DPI 再乘倍率

### T1.6 窗口壳统一：`ShellWindow`（原 ExtWindowBase，扩展为全产品共用窗口基类）

> 原计划只合并两对话框窗口壳；三窗口现状是 `WidgetWindow` 2518 行、`DialogWindow` 1391 行各写一套事件分发，应以同一基类收口。

- **新建** `src/DesktopPallet.Host/Widgets/ShellWindow.cs`：
  - 类注册/实例表/`StaticWndProc`、`NCCALCSIZE/NCHITTEST(HTCAPTION)/NCACTIVATE/ERASEBKGND`、`WM_MOUSEMOVE` 指针跟踪 + `WM_MOUSELEAVE`
  - **外延 chrome 绘制一份**：区 3 关闭、区 6 标题胶囊、区 1 返回、拖拽移动、Liquid Glass 背景（委托 `LiquidGlass.DrawPanel` + `GlassLight`），几何来自 `TrayChrome.Compute` / T1.4 的 `ExtWindowLayout`
  - `ChromeLayout` 统一命中（`TrayChrome.HitButton`），不再由各窗口各写
  - 暴露钩子：`ContentRect`、`OnClick/OnHover/OnKey/OnCommand`；子类只实现内容
- **改** `DialogWindow.cs`、`MediaSourceDialog.cs` → 组合/继承 `ShellWindow`；删重复类注册与 NC 处理、`DialogRenderer.DrawExtChrome`（L341–402）、`MediaSourceDialog.Draw`（L409–451）
- **改** `WidgetWindow.cs` → 继承 `ShellWindow`，自己的 `HitChromeButton`（L1650）删去，改走基类 + 插件区2/5/8指令表；保留 `WidgetGrid` 布局、拖拽吸附、滚动、插件帧渲染
- **验收**：三窗口拖动、关闭、DPI 行为不变；`WidgetWindow` 行数下降 ≥30%（删 chrome/事件）；托盘右键菜单、拖入文件、滚动、插件按钮均不回归
- **风险**：`DialogWindow` 保留 `_edit` 子窗口与焦点逻辑；`WidgetWindow` 的按钮编号（`TrayButton.TopGroupBase`）与插件槽位需在基类留出“非宿主槽位”透传

### T1.7 通用条目模型 + DisplayList 渲染器（新增，吸收原 W3 对话框绘制相关工作量）

> 现状：内容绘制四份——`WidgetRenderer.cs`（914 行）、`DialogRenderer.cs`（623 行）、`WidgetManager.cs` 场景（`WidgetManagerLayoutCalc`/`WidgetManagerScene`）、`MediaSourceDialog.cs` 自绘。它们做的是同一件事：把一组条目画成矩形并判定命中。

- **新建** `src/DesktopPallet.Host/Rendering/DisplayList.cs`：
  - 条目模型：`Text / Icon / Image / Progress / Input / Toggle / Button / ListRow`，每条目带 `Id`、`Rect`、状态（默认/悬停/按下/禁用）
  - 统一生成一次 `DisplayList`，命中与悬停高亮按 `Id` 查表（替代 `HoverHighlight` 各自持有的 `Entry`、`DialogRenderer.DrawButtonBg/DrawButtonHover` 的多份 box 绘制）
  - 视觉基础件（圆角/描边/rimlight/白光层）仍走 `Fluent2` + `GlassLight`，不新造材质
- **改** `WidgetRenderer.cs`（914 行）→ 帧 → DisplayList → 绘制/命中；`WidgetManager.cs` 场景 → DisplayList；`DialogRenderer.cs` → 只保留“对话框字号/密度”参数；`MediaSourceDialog` 自绘 → DisplayList
- **约束**：`WidgetFrame`（ABI v4 契约）不动，DisplayList 是宿主内部表示；声明式组件的 `Frame` 输出仍是原契约
- **验收**：三窗口 + 托盘在 DisplayList 下视觉无差异（与改造前截图像素对比）；沙箱 Medium IL 下 `--probe-grid` 通过；`folder-tray` 1.1.0 与 `media-control` 2.0.0 零改动运行
- **风险**：`WidgetRenderer` 的 lens/拖拽落点/滚动条/网格对齐属托盘特有逻辑，不得被“通用条目”吞掉，应在 DisplayList 之外按槽位叠加

### T1.8 `HostActions` 提升（新增，吸收 T3.1 的 `WidgetManagerContext` 部分）

- **新建** `src/DesktopPallet.Host/Widgets/HostActions.cs`：把 `WidgetManagerContext`（8 个 `Func`：`LoadItems/LoadInstances/Toggle/AddInstance/Close/Start/RuntimeSummary/RejectedCount`）提升为宿主操作接口，由 `ResidentHost` 实现一次
- **改** `WidgetWindow.cs` 的 `InvokeWidgetCommand("settings")`、`DialogWindow.cs` 的 `OnDialogSaved`、`Program.cs` CLI 分支（L353 等）→ 共用 `HostActions`，不再三处各写“找组件 → 处理操作”
- **改** `WidgetManager.cs` → `WidgetManagerContext` 变为 `HostActions` 的视图，删重复委托定义
- **验收**：CLI、托盘右键、组件管理三条路径效果一致；T3.1 导入器回调（`Inspect/Import/Uninstall`）直接挂到 `HostActions` 上
- **风险**：`OnWidgetEffect`（L727–772）的“选择媒体源”语义与 T3.3 设置入口声明化耦合，需 T3.3 同批改

### T1.9 死代码清理与着色统一（新增，第一性原理“不留第二份”）

- **删** `src/DesktopPallet.Host/Rendering/GlassTitleBar.cs`（无引用；`DialogWindow`/`MediaSourceDialog` 已改外延模型）
- **删/改** `src/DesktopPallet.Host/Framework/Isolation.cs`（AppContainer 遗留，无调用方；先 `grep -rn "Isolation" src/` 确认 `WidgetPackages.Isolation` 仅引用 `WidgetIsolation` 常量类，可一并删字段或标 obsolete，保持 manifest 读取兼容——若旧包仍带 `isolation` 字段则保留解析、仅删执行代码）
- **改** `DialogRenderer.cs:130`、`WidgetRenderer.cs:310`、`MediaSourceDialog.cs:417` 的私有 `Color4 C()` → 调 `Fluent2.C`（删 3 份副本）
- **改** `WidgetWindow.cs` 中与 `DialogWindow`/`MediaSourceDialog` 同名的 `EnsureMouseLeaveTracking` → T1.6 的 `ShellWindow` 提供基类实现
- **验收**：`dotnet build` 0 警告；`grep -c "private static Color4 C(" src/ = 1`；无未引用文件

### T1.10 性能指标呈现单一数据源（新增，数据类双份实现）

- **新建** `src/DesktopPallet.Host/Interop/PerfPresenter.cs`：`BuildItems(perfJson)` 产出 `WidgetFrameItem` 列表（CPU/内存/GPU/各磁盘/网络/音量/电池/运行时间，含 `FmtRate/FmtUptime*` 与 tooltip 文案）
- **改** `DeclarativeWidgetComponent.AppendPerfItems`（L512–605）→ 调 `PerfPresenter.BuildItems`；删 `FmtRate/FmtUptime/FmtUptimeShort/Fmt`（L1144–1173）副本
- **删** `publish/widget-v3/widget.js`（D5 已定）：系统资源示例移除；`PerfPresenter` 只服务声明式 `items.source=perf` 与设置表单，不再有 JS 侧 `buildMetas` 对照
- **验收**：`--list-widgets` 帧条目与改造前一致（对比 `host.json`/探针输出）；C# 侧 `FmtRate` 仅一处
- **风险**：JS 侧的排序/显隐状态 (`order`/`enabled`) 依赖 `dp.store`，改声明式后由 `settings.fields` 承接（T3.3）

### T1.11 数据目录 `Catalog`（新增，轻量；如时间紧可并入 T1.5）

- **新建** `src/DesktopPallet.Host/Services/Catalog.cs`：只读快照 + 订阅失效，包含 `Metrics/Theme/PerfSamples/MediaSessions/Config/InstalledWidgets` 六项；底层复用 `DesktopMetricsService`、`ThemeService`、`SystemPerformanceProbe.Shared`、`MediaProbe`、`ConfigStore`、`WidgetRegistry`
- **改** `WidgetWindow.QueryMetrics`、`DialogWindow`/`MediaSourceDialog` 的主题/度量读取、`WidgetManager.LoadItems/LoadManagerInstances`、`ResidentHost.BuildManagerContext` → 一律从 `Catalog` 取
- **验收**：各窗口不再直接调用 `MetricsResolver.ReadAppsUseLightTheme/ReadAccentColor/GetDpiForSystem`（`grep` 可验）；切换主题/度量/媒体源后已打开窗口同步
- **约束**：`Catalog` 不引入新的线程模型；仍由 UI 线程事件驱动（`ThemeService.Changed` 等已有事件转订阅）

### W1 出口标准

`dotnet build` 0 警告；exe 10.0–10.6 MB；`--lint`/`--list-widgets`/`--probe-grid` 全通过；现有两插件运行正常；**新增**：三窗口外延与托盘在 100%/125%/150% 下同源（T1.4）；`WidgetWindow` 行数降 ≥30%（T1.6）；DisplayList 下三窗口与托盘无视觉回归（T1.7）；`AppendJsonString`/`Color4 C()`/`FmtRate` 副本数各 ≤1（T1.9/T1.10）；窗口不直接读 DPI/主题（T1.11）。**严禁**：任何一步破坏插件契约（ABI v4 / `WidgetFrame` / manifest）。


## W2 · MSIX 化（不改前端）

| #    | 文件                                                                                                | 操作                                                                                                                                                                                                                                                                                                            | 风险                           |
| ---- | ------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ---------------------------- |
| T2.1 | `src/DesktopPallet.Core/ConfigStore.cs`                                                           | `ResolveRoot()`（L79–91）加打包态分支：`GetCurrentPackageFamilyName` 成功 → `RootDirectory = %LOCALAPPDATA%\DesktopPallet`；`EnsureInitialized()` 的“程序目录可写”检查仅对未打包态执行；`MigrateLegacyLayout()` 反向：打包态首启把 `AppDirectory\config`、`AppDirectory\widgets\*.zip` 复制到 `RootDirectory`（只一次，带 `.migrated-to-package` 留底，marker 防重） | 迁移重复执行                       |
| T2.2 | `src/DesktopPallet.Host/Program.cs:515`                                                           | `new WidgetRegistry(AppContext.BaseDirectory, …)` → `WidgetRegistry(ConfigPaths.RootDirectory, …)`                                                                                                                                                                                                            | —                            |
| T2.3 | `src/DesktopPallet.Host/Widgets/DialogWindow.cs:1250`                                             | `Path.Combine(ConfigPaths.AppDirectory, "widgets")` → `ConfigPaths.WidgetsDirectory`                                                                                                                                                                                                                          | —                            |
| T2.4 | 新建 `src/DesktopPallet.Host/Package.appxmanifest`                                                  | `<Application Id="App" Executable="DesktopPallet.exe" EntryPoint="Windows.FullTrustApplication">`；`<Capabilities>` 仅 `runFullTrust`；`<StartupTask>` 声明；**`<TargetDeviceFamily MinVersion="10.0.22000.0">`（Win11，D1 已定）**；**D2 双轨**：Store 提交用 Store 签名配置、GitHub Release 用自签配置（同一 manifest，两套 `PublishProfile`/证书） | — |
| T2.5 | `src/DesktopPallet.Host/Widgets/TrayIcon.cs` + `src/DesktopPallet.Core/ToolPaths.cs`（`AutoStart`） | 开机启动：打包态走 `Windows.ApplicationModel.StartupTask.RequestEnableAsync`，未打包保持 HKCU `Run`                                                                                                                                                                                                                          | 需 WASDK 引用或 P/Invoke         |
| T2.6 | `src/DesktopPallet.Host/DesktopPallet.Host.csproj`                                                | 单项目 MSIX：`<WindowsPackageType>MSIX</WindowsPackageType>`、`<EnableMsixTooling>true</EnableMsixTooling>`、`<AppxManifest>`、`<PublishProfile>`（Store + 自签两套）；**D3 自包含：`<WindowsAppSDKSelfContained>true</WindowsAppSDKSelfContained>`**（包体 ~150–250 MB） | — |
| T2.7 | `src/DesktopPallet.Host/Framework/ScriptHostClient.cs` L71                                        | 命名管道加 `PipeSecurity`（当前用户 ReadWrite）；MSIX 下实测 `--host` 子进程连接                                                                                                                                                                                                                                                  | **W2 最大不确定点**：失败则 W3 拆独立 exe |
| T2.8 | `src/DesktopPallet.Host/Interop/DesktopProbe.cs`（`Embed`）                                         | 实测 MSIX 全信任进程下 `SetParent(hwnd, WorkerW)` 返回值与 `WorkerW` 定位（完整性级别）                                                                                                                                                                                                                                            | 失败则托盘退回 `bottom-most` 回退路径   |

**W2 出口标准**：自签 MSIX 安装 → 启动 → 两插件零改动加载 → `config.json` 在 `%LOCALAPPDATA%\DesktopPallet\config` 生成 → 文件夹托盘能列目录、打开文件。

## W3 ·（全部属 `rebuild-r2`）对话框层（混合架构 C）+ 插件导入器 + 全局设置 + QuickJS 修复/删除

### T3.1 插件导入器（**归 r2**：含 `WidgetPackageReader.Inspect/Install` 数据层，17:16 确认；不依赖 WinUI 3）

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
  - 确认框展示 `id/name/version/capabilities`（可读文案：File=读取指定文件夹、Shell=打开文件/程序、Media=控制媒体播放…）+ **风险管控（§3.1）**：来源、权限清单、**信任分级（standard/elevated）勾选**、SHA-256（若 manifest 带 `sha256`）、同 id 新旧版本对比；`elevated` 未勾选时禁止启用；写入实例存储 `consent`
- **改** `src/DesktopPallet.Host/Rendering/DialogRenderer.cs`（`DrawManager`）绘制入口按钮
- **验收**：导入 `media-control.zip` → 列表出现 → 启用 → 运行；损坏 zip 明确报错且不落位；覆盖同 id 保留实例配置；**导入带 Shell 能力的包时出现权限清单与信任勾选**；`host.log` 出现对应 `[audit]` 行；卸载后 `consent`/`widget-data/` 清理

### T3.2 对话框内容声明化 + 混合渲染（D7 已定 C 案：spec 前端 + XAML 容器/自绘混合后端）

> **修订（17:03）**：原方案是 XAML 重写三窗口。W1 的 T1.6/T1.7 已把窗口壳与内容渲染统一到 `ShellWindow` + DisplayList；D7 已定为 **C 案（混合）**：A 的 spec 作前端、B 的 XAML 控件作后端输入层，二者分层共存而非二选一。保留 A/B 描述供对照。

- **备选 A（建议，D7 选“声明式内容”）**：内容改声明式，调用路径不变
  - 新建 `src/DesktopPallet.Host/Widgets/DialogSpec.cs`（或 `Core/Widgets/DialogSpec.cs`）：`DialogSpec { Title, Cells, Fields[], Actions[], List?, Footer? }`，字段复用 `WidgetSettingField`；三窗口各一份 spec：`CreateTray`（4×1）、`ChangePath`（同布局、初值/错误文案）、`WidgetManager`（7×2）、`MediaSource`（3×2，来自 T3.3 的 `mediaSourcePicker`）
  - `DialogWindow` 改为 `ShellWindow` 子类，内部把 spec 编译为 DisplayList（T1.7）并渲染；`DialogWindow.Open(mode, …)`、`MediaSourceDialog.Select(…)` 入口与返回值语义不变
  - 宿主数据适配层：`DialogSpec` 的字段由 `HostActions`（T1.8）注入 context（列表/校验/回调），spec 本身不碰文件系统
  - 新增输入原语（`Input` 文本/光标/IME、`Toggle`、`ListRow` 选择与滚动）到 DisplayList 的条目模型；现有 `DialogRenderer` 的字号/密度参数保留
  - 模态与键盘规则（回车确认、Esc 取消、Tab 顺序、焦点陷阱）留在 `ShellWindow`，不进 spec
  - **可删/保留**：`DialogRenderer` 的 `DrawManager` 与三套手写布局在 spec 等价后删除；`MediaSourceDialog` 并入 `DialogWindow`
  - **收益**：改布局只改 spec；外延/命中/悬停自动复用；T3.1 导入器、T3.3 设置入口直接加字段/动作即可
- **备选 B（原方案，D7 选“XAML”）**：本项保持原 WinUI 3 计划不变——
  - **改** `src/DesktopPallet.Host/DesktopPallet.Host.csproj`：`<UseWinUI>true</UseWinUI>`、`<WindowsAppSDKVersion>`、组件子包引用（`Microsoft.WindowsAppSDK.WinUI/Foundation/InteractiveExperiences/Base`，**不引元包**）；TFM 升 `net8.0-windows10.0.22621.0`；`Platforms=x64` 显式
  - **改** `Program.cs`：STA 线程先起 `DispatcherQueueController`，创建 XAML `Application`（无主窗口）；`GetMessageW` 循环保留
  - **新写** `src/DesktopPallet.Host/Ui/Xaml/`：`CreateTrayDialogView`、`ChangePathDialogView`、`WidgetManagerView`、`MediaSourceDialogView`、`ExtWindowShell`（无标题栏、区 6 标题胶囊、区 3 关闭、顶部外延拖动、`DWMWCP_DONOTROUND`、`WS_EX_NOREDIRECTIONBITMAP`）
  - **保留** `WidgetWindow`（D2D 托盘）与 `WidgetRenderer` 不动；`DialogRenderer`、`DialogWindow` 切换完成后标记 obsolete 或删除
  - **风险**：XAML 窗口圆角/背景与 `LiquidGlass` 自绘同心路径的兼容性；XAML Islands 与 `WS_EX_NOREDIRECTIONBITMAP` 的组合；与 T1.6/T1.7 的工作量重叠
- **验收**（A/B 同）：三窗口外观与 Ardot 画板 02/03（文件 `761071212560936`）一致；组件管理能开关/增加托盘/导入；媒体源弹窗能选择并写回 `selectedApp`
- **备选 C（已定，17:03）：混合架构——前端声明式 spec、后端 XAML 容器 + 自绘 DisplayList**
  - **拆两层**：
    - **前端（数据/声明层，唯一）**：`DialogSpec`（T3.2-A 的 spec）+ `DisplayList`（T1.7 条目模型）→ 渲染无关的“内容树”；宿主数据由 `HostActions`（T1.8）注入
    - **后端（绘制层，可替换）**：`ShellWindow`（T1.6）保留为“8 区外延 + 玻璃 + 命中”的统一窗口壳；WinUI 3 只提供**容器**（`Window`/`DesktopWindowXamlSource`/自定义 `UserControl` 画布）与**输入控件**（`TextBox`/`ToggleSwitch`/`ListView`/`ContentDialog`），把输入事件与数据源接到同一份 `DisplayList` 上
  - **职责边界（关键）**：
    - XAML 负责：窗口生命周期、DPI/焦点/键盘与 IME、文本框/选择器/滚动等原生交互控件、可访问性（AutomationPeer/高对比度）——这些是自绘方案最费力的部分
    - 自绘/D2D 负责：与外延几何同源的 chrome（标题胶囊/关闭/rimlight/玻璃面板），可直接用现有 `LiquidGlass`/`GlassLight`/`TrayChrome`，保证三窗口与托盘外观逐像素一致
    - 两层的缝：`DisplayList` 输出“内容矩形 + 条目”；XAML 自定义控件把这些矩形映射为 XAML 元素的 `Canvas.Left/Top`（或 `ItemsRepeater` 虚拟化）；命中/悬停仍可查同一份 `Id` 表
  - **推荐分工**（不要全 XAML 也不要全自绘）：
    - 文本输入（创建/更改路径的 `TextBox`）、列表（媒体源/组件/实例 = `ListView`）、开关/按钮 → **XAML 原生控件**（拿 IME、Tab、无障碍）
    - 面板背景、外延 chrome、图标/进度/文本条目 → **自绘**（沿用 `WidgetRenderer`/`DisplayList` 的 D2D 路径）
    - 这就是“前端声明式、后端混合”的落点：spec 描述“有哪些控件”，渲染器按控件类型分派到“自绘画”或“XAML 控件”
  - **改动范围**：
    - `T3.2-A` 的 `DialogSpec` 仍要做，但**编译器有两套后端**：`SelfDrawnRenderer`（现有 DisplayList）与 `XamlHost`（新建 `Ui/Xaml/`，`CreateTrayDialogView`/`WidgetManagerView`/`MediaSourceDialogView` 只做宿主，不含布局计算）
    - `T1.6` 的 `ShellWindow` 仍是统一样式/命中来源；XAML 窗口需等效实现区 6 标题胶囊 + 区 3 关闭（可用 `ExtChromeRenderer` 同源绘制或 XAML 重绘）
    - `T1.7` 的 `DisplayList` 保留（XAML 后端也可把它当“内容树”输入；托盘本体仍只走它）
  - **验收**（与 A/B 同）：三窗口外观与画板 02/03 一致；组件管理可开关/增加托盘/导入；媒体源弹窗可选择并写回 `selectedApp`；键盘/IME/焦点在三窗口正常；XAML 后端与自绘后端切换渲染同一 spec 时几何一致
  - **风险**：`WS_EX_NOREDIRECTIONBITMAP` 与 XAML 窗口/`DesktopWindowXamlSource` 的组合需实测（圆角、透明、DComp）；两套后端要防“spec 漂移”（用同一 `DisplayList` 断言几何，A vs C 截图对比）；XAML 追加体积/依赖（自包含下已掏了 150–250 MB，增量相对小）
  - **与 D3 的关系**：D3 已选自包含，XAML 后端依赖的 Windows App Runtime 随包携带，不再有“用户机没 Runtime”的前置条件；但“框架依赖时 XAML 体积增量”的顾虑也不再有约束意义（体积已由自包含决定，约 150–250 MB）
- **注意**：无论 A/B/C，T1.4（度量同源）与 T1.6（ShellWindow）都必须先做——A/C 用 DisplayList，B 的 XAML 窗口也读同一份 `DesktopMetrics`；**C 案 = A 的 spec + B 的 XAML 控件，二者不择一而是分层**

### T3.3 全局控制升级

- **改** `ScriptWidgetComponent.cs`
  - 让 `BuildSettingsFrame` 对脚本插件生效：`_settingsMode` 时由宿主渲染 `manifest.settings.fields`，`Invoke("setting:*")` 走 `InstanceStore`
- **改** `publish/widget-v3/folder-tray/widget.js` + `manifest.json`
  - 删 `settingsFrame()`、`inSettings`、`toggleHidden`、`changeFolder` 手写逻辑；`manifest.json` 补 `settings.fields`（`showHidden` toggle、`folderPath` 文本）
- **改** `DeclarativeWidgetComponent.cs`  
  |  |  |  |  
  | --- | --- | --- |
  - `Invoke` L981–1001 设置入口按 manifest 声明（新增 `settings.action: "inline|dialog|mediaSourcePicker"`）；`selectedApp` 键名从 `settings.fields[].key` + `optionsSource: "media.apps"` 推导，不再硬编码
  - `AppendMediaItems`（L607）与 `SelectedSession`（L725）共用 `MediaSelection.Resolve(store)`（新建 `Framework/MediaSelection.cs`）
- **改** `MediaSourceDialog.cs` + `Interop/MediaProbe.cs`
  - `MediaProbe` 加 `event SessionsChanged`（或刷新回调）；弹窗订阅后实时刷新列表，取代快照
  - **并入 T3.2-A**：`MediaSourceDialog`（原生控件窗口 + 自绘 + 自命中，454 行）由 `DialogSpec` + `ShellWindow` 替代，`Select(…)` 仅作薄壳保留调用路径
- **改** `ResidentHost.cs` L727–772（`OnWidgetEffect`）
  - `selectMediaSource` 处理改为“由插件 `settings.action` 驱动”，而非“有 Media 能力即弹窗”
  - **审计落盘**：每次 effect 结果写 `host.log` 的 `[audit]` 行（实例 id、动作、目标摘要、ok/fail）；组件管理可查看最近 N 条
  - **consent 门**：`elevated` 插件未获同意时拒绝 `Shell` 动作并提示；设置里可“撤销权限”（重置 `consent`）
  - `OnWidgetEffect` 与 `HostActions`（T1.8）共用同一组操作，不再在 `ResidentHost` 内重复分发
- **验收**：`folder-tray` 设置页改由宿主渲染且功能等价；`media-control` 设置弹窗不变；`items.media` 与 `media-control` 选中源一致；媒体切换时列表实时刷新

### T3.4 QuickJS 修复（**r1 可先修 `Dispose`/`OnInterrupt`**，脚本引擎在 r1 保留；删引擎在 W4/r2）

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


## W4 · 精简运行时（**D4 已定：不保留脚本引擎**——从“可选”升为主线的收尾阶段）

> 17:03 决策：D4=不保留脚本引擎、D3=自包含、D7=混合架构。
>
> - 删 QuickJS 与脚本宿主可作为 **W3 的最后一个任务（T3.6）** 先落地，不等 W4；W4 只剩“声明式等价迁移”验收。
> - `dp.folder-tray` 改声明式后需回归：`items.source=fs` 的 `hidden` 过滤读 `settings.fields.showHidden`、设置持久化、`titleCommandId:"openFolder"` 打开文件夹、`target` 拖放/Shell 菜单、空文件夹文案。
> - 脚本类包在 `--lint` 阶段应报错（“本版本核心不支持脚本入口”），不再静默加载。
> - `publish/widget-v3/widget.js`（D5 已定）：已删除，不再保留示例脚本。

- **改** `publish/widget-v3/folder-tray/manifest.json` + `widget.js` → 纯声明式（`ui.primitives: items.source=fs` + `settings.fields`），删除脚本
- **删** `src/DesktopPallet.Core/Widgets/QuickJs.cs`、`ScriptRuntime.cs`
- **删/改** `Framework/ScriptHostClient.cs`、`ScriptHostRunner.cs`、`ScriptWidgetComponent.cs`（`IWidgetComponent`/`WidgetRegistry` 去掉脚本分支或留空实现）
- **改** `DesktopPallet.Host.csproj`：删 `DirectPInvoke Include="quickjs"`、`LinkerArg`、`QuickJsLib` 属性
- **删** `vendor/quickjs-ng/build/*.lib`（已定：删除；源码是否保留由仓库策略决定）
- **验收**：exe 减约 3–4 MB；`--list-widgets` 只列声明式插件；`folder-tray` 功能等价

## 4. 任务依赖与里程碑

```
T0.1–T0.6 ──► T1.1 ─► T1.2 ─► T1.3 ─► T1.4 ─► T1.5 ─► T1.6 ─► T1.7 ─► T1.8 ─► T1.9 ─► T1.10 ─► T1.11
              (存储)  (能力)  (JSON) (度量同源)(服务) (ShellWindow)(DisplayList)(HostActions)(清理) (Perf)  (Catalog)
                                                │
                     ┌──────────────────────────┘
                     ▼
              T2.1–T2.8（MSIX） ──► 里程碑 M1：可安装 MSIX、插件零改动
                     │
                     ▼
        ┌────────────┴────────────┐
        ▼                         ▼
  T3.1 导入器（可提前）     T3.2 对话框内容声明化 + 混合渲染（C：spec + XAML 容器 + 自绘）
        │                         │
        └──────────► T3.3 全局设置 ─► T3.4 QuickJS 修复 ─► M2
                                                     │
                                                     ▼
                                              T3.5 / T4（视 D1–D6）
```

**依赖补充**：T1.9 可在 T1.5 后任意时刻做（独立）；T1.10 依赖 T1.3（`JsonText`）；T1.11 依赖 T1.5（`ThemeService` 事件）；T1.4 依赖 T1.5（度量服务）——所以 W1 的实际串行是 T1.1→T1.2→T1.3→T1.5→T1.4→T1.6→T1.7→T1.8，T1.9/T1.10/T1.11 并行收尾。

- **M0**（W0 末）：决策定稿，规范 v1.2。
- **M0b**（W1 末，新增）：组件合并完成——存储/能力/JSON/chrome/窗口壳/DisplayList/HostActions/着色/指标/Catalog 全部单份；exe 10.0–10.6 MB；三窗口与托盘同一外壳与度量；`WidgetWindow` 行数降 ≥30%。
- **M1**（W2 末）：**自包含 MSIX** 可安装（Store + GitHub Release 双轨）、现有插件零改动、包体 ~150–250 MB（D3）；**新增**：三窗口与托盘同一窗口壳与度量（T1.4/T1.6），DisplayList 渲染（T1.7），HostActions 单一路径（T1.8）。
- **M2**（W3 末）：对话框混合架构（C：DialogSpec + XAML 容器 + 自绘 DisplayList）+ 导入器 + 全局设置 + 删脚本引擎；**自包含 MSIX** 包体 ~150–250 MB（D3 已定）。
- **M3**（W4，可选）：去 QuickJS，再减 3–4 MB。

**阻塞项提醒（17:10 更新）**：**D1–D7 全部落定**（D5=删除 widget.js）。T2.4/T2.6 直接按 Win11 `MinVersion 10.0.22000.0` + 自包含 + 双签名配置做；T2.5（StartupTask）所需的 WASDK 引用随 T3.2-C 引入，开机启动改造可与 T3.2 同批；T3.6（删 QuickJS）可与 T3.2 并行先行；T3.1/T3.3 必须落实 §3.1 的知情/信任分级/同意/审计/撤销/作用域六项。T0.4 的精确位掩码在 T1.2 后用 `DescribeCaps` 复核。

## 5. 通用约束（每阶段都适用）

1. **构建**：`source environments/activate.sh` + `DOTNET_CLI_HOME`、`NUGET_PACKAGES`、`TEMP/TMP` 重定向（见项目记忆）；`dotnet build DesktopPallet.sln -c Debug`；AOT 发布后手动跑 MSVC `link.exe @obj\Release\...\native\link.rsp`（LIB=MSVC14.44+SDK10.0.26100 um/ucrt）。  
   |  |  |  
   | --- | --- |
2. **部署前**：`Get-Process DesktopPallet | Stop-Process -Force`；先备份到 `backup/V0.3.0-pre-<阶段>/`。
3. **MSIX 相关全部需实测**：`--host` 管道、`SetParent(WorkerW)` 完整性级别、`StartupTask`、XAML 窗口与 `WS_EX_NOREDIRECTIONBITMAP` 组合、DirectComposition 内容截图不可用的限制。
4. **规范只增不改**：新字段走小版本（`v1.2`），破坏性变更新开 `v2` 文档。
5. **不改插件契约**：ABI v4、`WidgetFrame`、`IWidgetComponent` 的公开语义在 W1–W3 保持不变；变化只在宿主实现层。**新增**：`DialogWindow.Open` / `MediaSourceDialog.Select` 的调用签名与返回语义在声明式化后也不变（仅内部实现换为 `ShellWindow` + `DialogSpec`）。
6. **验收用命令**：`--lint`、`--list-widgets`、`--probe-grid`、`--probe-media`、`--pack`；回归基准为 `environments/.tmp/dp-*` 部署产物。

## 6. 相关文档

- `docs/plugin-spec-v1.md` — 插件规范（ABI v4、原语、设置、区、能力位）
- `docs/schema/widget-manifest.schema.json` — manifest JSON Schema
- `docs/widget-architecture-v3.md`、`docs/widget-framework.md` — 架构与组件框架
- `docs/folder-tray-widget-design.md`、`docs/context-menu-native-plan.md` — 组件设计与右键菜单计划
- Ardot 设计稿：文件 `761071212560936`（《DesktopPallet V0.3.0 · 平面 UI 效果》，画板 01 桌面总览 / 02 8 区模型与组件管理 / 03 创建托盘·媒体源·规范）
