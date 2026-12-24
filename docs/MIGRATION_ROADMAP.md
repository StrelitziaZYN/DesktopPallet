# DesktopPallet 迁移与重构路线图（WinUI 3 / MSIX / 组件合并）

> 状态：**规划稿，长期指引**（2026-12-23 定稿；D1–D7 已全部落定；2026-12-24 18:46 按 `rebuild-r1` HEAD `a425245` 复核并统一口径）。修订已并入正文，不再保留“原/修订/备选”痕迹。配套：`docs/plugin-spec-v1.md`、`docs/schema/widget-manifest.schema.json`、`docs/widget-architecture-v3.md`。
> 行号与基线来自 2026-12-23 代码盘点（23:13 复查），**保留为基线对照**；实施时以当前源码为准。`⚠`= 尚未完成，`✅`= 已落地。

### 0.2 进展快照（2026-12-24 18:46 复核，HEAD `a425245`）

- ✅ **W0 · W1 全部落地**（`c365733`）：`ShellWindow`、`HostActions`、`DisplayList`、`ThemeService`、`DesktopMetricsService`、`PerfPresenter`、`Catalog`、`InstanceStore`、`JsonText`、`WidgetCapabilityPolicy`、`ExtWindowLayout` 已建；三窗口均继承 `ShellWindow`；`GlassTitleBar.cs`、`Isolation.cs` 已删；私有 `Color4 C()`、`AppendJsonString`、`FmtRate` 副本归零；T3.4（QuickJS 修复）随引擎删除免做。
- ✅ **W4 提前落地（规范 v2.0，`a425245`）**：QuickJS 引擎、`ScriptHost*`、`--host` 子进程、`vendor/quickjs-ng`、`WidgetIpc` 全部删除；`WidgetSpecLinter` 拒绝非空 `entry` 并要求 `ui` 必填；`WidgetRegistry` 仅加载声明式插件（隔离档位统一 `declarative-host`）；`--pack` 只读 `manifest.json`；schema 升 v2.0（`widget-manifest-v2.json`）；对话框改为**纯自绘**（`DialogWindow`/`MediaSourceDialog` 无 GDI 原生子窗口）。
- ✅ **三个官方插件全声明式**：`dp.folder-tray` 1.2.0、`dp.media-control` 2.0.0、`sample.system-resource` 1.4.0（`items.source=perf` + `orderField`/`enabledField` + `settings.fields[].type="perfItems"`，实例存储格式与 1.3.0 脚本版兼容）。
- ✅ **r1 收尾 T1.12–T1.15 全部落地（规范 v2.1）**：`WidgetGrid.Cells`/`WidgetGridElement`/`ElementPlacement`、`WidgetSceneItem.Elements[]`、`Widgets/DialogSpec.cs`、`WidgetSpec.dialogs[]`/`showDialogSpec`、`ValidateDialogs`、`RenderFrame`（共用面板/chrome/DisplayList）、`DialogControlPainter` 七类控件；`folder-tray` 设置页与 `media-control` 媒体源弹窗由 `dialogs[]` 驱动文案/顺序/绑定，绘制几何不回归；规范文档 §12、schema v2.1、README 同步。
- ✅ **AOT 实测**：`DesktopPallet.exe` **8,699,392 B（8.3 MiB）**（v2.0 为 8,605,696 B，新增 dialogs 代码约 94 KB），较 10.1 MB 减约 1.4 MB；三 manifest `--lint ok`、非法 dialog（越界/未知控件/悬空 showDialogSpec）明确拒绝；`--pack` 三包仅含 `manifest.json`；`--list-widgets` 三组件均 `declarative-host`（system-resource items=9）；部署目录 exe（SHA256 `01001B97…D143`）与三份 zip 与构建/仓库一致，`host.log` 19:05 无新增错误。
- ⚠ **未完成**：W1 出口的 `WidgetWindow` 行数降 ≥30% 与 T1.7 全量 DisplayList 化（含 `MediaSourceDialog` 手写布局，现仅登记条目表）未彻底达成；W2（MSIX 自包含）、T3.1 导入器、T3.2 混合 UI 后端（WinUI 3 XAML）未开始；仅剩用户目视验收（对话框不透底、输入/IME、系统资源排序/显隐、dialogs 文案）。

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
| `rebuild-r1`（当前 HEAD） | **不改版本号**（csproj / README 保持 V0.3.0；合并 main + 打 tag 时才定，建议 `v0.3.x`） | **W0 · W1** + ~~T3.4 QuickJS 修复~~ + **W4 提前落地（删脚本，规范 v2.0）** + **§0.3 收尾 T1.12–T1.15（规范 v2.1）** | 纯重构与去脚本：合并/复用/去重；**QuickJS 已删除**（2026-12-24，早于 r2 计划）、三插件均已声明式；r1 收尾把 UI 声明统一为「格 + 元素」双层模型（`dialogs[]`），**T3.1 导入器不属 r1** | **M0b′（✅ 达成）**：组件合并完成、插件声明式等价、`dialogs[]` 落地、AOT exe 实测 8.3 MiB |
| `rebuild-r2`（r1 到 M0b′ 后再 `git switch -c rebuild-r2`） | 同上，合并 main + tag 时再定（建议 `v0.4.0`） | **W2 · W3** | MSIX 自包含化、导入器、混合架构对话框的 WinUI 3 后端（前端 `DialogSpec`/`DisplayList` 已在 r1 落地）、全局控制 | **M1**（W2 末）→ **M2**（W3 末） |

- r2 以 r1 的 W1 成果为地基；不得反向修改 r1 的合并结果。
- 版本号规则：**未合并 main / 未打 release tag 前不改**（`DesktopPallet.Host.csproj` `0.3.0`、README `V0.3.0` 静默不动）；合并发布按 SemVer 打 tag（x 产品 / y 架构能力 / z 修复）。
- **落地注记（2026-12-24 22:50）**：`rebuild-r1` 已合并 `main` 并合并回 `main`，版本号由 `0.3.0` 递增 z 至 `0.3.1`（`V0.3.1`）；上表为 17:16 决策时的历史口径。

### 0.3 rebuild-r1 收尾任务表 · 单元格 / 元素双层模型与对话框统一（2026-12-24 16:41 定稿；✅ 19:05 全部落地）

> **定位**：r1 收尾的追加工作，**在 r2 分支创建之前完成**（不改版本号、不引入 WASDK/MSIX）。决策：①格 = 物理/动画单位、元素 = 相对所占格的视觉单位（同意）；②元素像素坐标用逻辑像素并随 `scale` 缩放（同意）；③对话框与托盘共享渲染帧，**不共享**窗口外壳与生命周期（同意）；④**S3（WorkerW 内嵌对话框）不做**。

**模型（规范 v2.1，只增不改；现状 v2.0 为破坏性版本）**

```
cell   = 物理/动画单位：整数格坐标（col,row,spanCols,spanRows → 物理像素），唯一由 WidgetGridLayout.RectOf 换算
element = 视觉/交互单位：相对“所占格矩形”的逻辑像素 x,y,w,h + type + bind/action，可一格式多元素或零元素
```

- **格坐标只表达占用与合并**；元素坐标**锚定到所占单元格/合并矩形**（不锚定窗口），随 DPI、桌面图标尺寸、滚动偏移、外延宽度自动走同一次变换。
- **格级动画保持**：悬停/拖动透镜仍按 `1×1` 逐格取 `HoverState`（`cell:index:dr:dcl`），跨格元素不合并格→透镜动画不丢；元素只是叠在格上的视觉层。
- **1 格 = 1 元素** 时退化为现有条目（`ui.primitives` 现有字段映射），视觉零回归。
- **对话框与托盘同模型**：托盘入口 `ui.primitives[]`，对话框入口 `dialogs[]`（同一份 `cells + elements` 语义）；宿主只提供功能区画布、不决策插件内容。

**任务表（r1 收尾，串行 T1.12 → T1.13 → T1.14；T1.15 并行收尾）**

| # | 任务 | 文件与改动 | 验收 / 风险 |
|---|---|---|---|
| T1.12 | 单元格/元素双层模型 | `Core/Widgets/WidgetGrid.cs`：`WidgetGridLayout` 增 `Cells` 层（`col/row/span` 显式占用 + 合并矩形）与 `ElementPlacement`（相对合并矩形的逻辑像素 → 物理像素）；`WidgetRenderer.Draw` 绘制循环改为“每 placement 先画格级透镜 → 再按 `elements[]` 画元素”；`WidgetSceneItem` 增 `Elements[]`，`ui.primitives` 现有 `spanCols/spanRows/cellAnchor` 映射为 1 格 1 元素 | 1×1 视觉零回归（截图对比）；`--probe-grid` 通过；跨格仍逐格透镜；越界 lint 报错。风险：`EnsureGrid` 缓存失效路径 |
| T1.13 | 声明式对话框 | 新建 `Widgets/DialogSpec.cs`（`cells` + `elements[]`，字段复用 `WidgetSettingField`）；`WidgetSpec` 增 `dialogs[]` + `ShowDialogSpec`；`WidgetSpecLinter` 增 `ValidateDialogs`（`col+span<=cols` 等，越出功能格报错）；`DialogRenderer` 增通用控件绘制（text / list / button / input / toggle / progress / image），与托盘共用面板 + 外延 chrome | `--lint` 覆盖越界用例；`MediaSourceDialog`（4×3）与 `folder-tray` 设置页改为 `dialogs[]`；无原生子窗口（纯自绘）；键盘/IME/焦点由 `ShellWindow` 承接。风险：现有 `MediaSourceDialog` 550 行自绘替换为通用控件 |
| T1.14 | 复用渲染路径 | `RenderFrame` 抽象：托盘与对话框共用 `GlassSurface` + `RenderDevicePool` + `LiquidGlass.DrawPanel` + `TrayChrome` + `DisplayList`；**不合并**窗口外壳、WndProc、生命周期（`DialogWindow.Open` 触发/回收不变）；`ShellWindow` 保留各自 NC/指针/消息；托盘仍 WorkerW 子窗口，对话框仍顶层 `WS_POPUP` | 无视觉回归；两窗口消息面零合并（拖放/Shell 菜单在托盘；键盘/IME/焦点/捕获在对话框）；`DialogWindow.Open` / `MediaSourceDialog.Select` 签名语义不变 |
| T1.15 | 对话框数据接入 + 规范 v2.1 | `folder-tray` 设置页、`media-control` 媒体源各自 `dialogs[]` 声明 `cells + elements`（`bind: media.sessions / selectedApp / folderPath / showHidden`）；`docs/plugin-spec-v1.md` 升 v2.1（新增 §12 双层模型与 `dialogs` 段、控件枚举、`bind/action` 清单；§4.4 已由 v2.0 perf 排序/显隐占用）；`docs/schema/widget-manifest.schema.json` 同步；`--pack` 不收非法 dialog | 两份官方 manifest `--lint`/`--pack` 通过；组件管理（宿主编辑器）不声明化；`WidgetFrame` / ABI v4 字段不变（只增） |

**r1 出口（M0b′，✅ 达成）**：T1.12–T1.15 完成、`--lint`/`--list-widgets` 通过、两插件视觉无回归；**S3 不做**；随后才合并 main / 打 tag、`git switch -c rebuild-r2` 进入 W2。若工期冲突，优先 T1.12/T1.13（模型与对话框），T1.14 可顺延至 r2 首步。

## 1. 现状与结构诊断（23:13 复查）

### 1.1 基线

| 项 | 值 |
|---|---|
| 发布产物 | 原生 AOT 单 exe：基线 **10.1 MB**（含静态链接 QuickJS 2.75 MB）；✅ 删 QuickJS 后 8,605,696 B、v2.1 后实测 **8,699,392 B（8.3 MiB）**，仅依赖系统 DLL |
| 官方插件 | ✅ 均为纯声明式：`dp.folder-tray` 1.2.0（7223）、`dp.media-control` 2.0.0（8247）、`sample.system-resource` 1.4.0（831） |
| 依赖 | Vortice D2D/D3D11/DXGI/DComp 3.9.0 + CsWin32 0.3.382 + .NET 8 NativeAOT；**无 QuickJS、无 WinRT / WASDK 依赖** |
| exe 目录硬依赖 | `Core/ConfigStore.cs:79`（`ResolveRoot`）、`Program.cs:515`、`DialogWindow.cs:1250` |
| 构建环境 | 离线 NuGet 缓存无 WASDK / Runtime 包；WinSDK 10.0.26100 含 `makeappx.exe`；AOT 需手动 MSVC `link.exe @link.rsp` |
| 历史遗留 | `publish/widget-v3/widget.js` 已删（D5）；`widget-architecture-v3.md` 为 V2.0 历史设计；无 `DESKTOPALLET_PRODUCT_RETHINK.md` |

### 1.2 重复清单（唯一实现目标）

> **状态备注（2026-12-24 16:41）**：本表为 12-23 23:13 代码盘点基线，下表多数 ⚠ 项已在 `c365733`（W1 完成）落地、且工作树已删除 QuickJS（W4 提前）。见 §1.3 的补充说明与 §0.2 的后续任务；本表保留作为基线对照，不再逐格改写。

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

> **补充（2026-12-24 18:46 实测）**：`c365733` 已落地 W1 全部组件（`ShellWindow` / `DisplayList` / `HostActions` / `Catalog` / `ThemeService` / `DesktopMetricsService` / `ExtWindowLayout` / `PerfPresenter` / `InstanceStore` / `JsonText` / `WidgetCapabilityPolicy`；T1.9 删除 `GlassTitleBar.cs`、`Isolation.cs`）；`a425245` 已删除 QuickJS 与脚本宿主（`QuickJs.cs` / `ScriptRuntime.cs` / `WidgetIpc.cs` / `ScriptHost*` / `ScriptWidgetComponent.cs` / `vendor/quickjs-ng/`）、升规范 v2.0、三插件全声明式、对话框纯自绘（无原生子窗口）。**均已 commit 并 push**（HEAD `a425245` = `origin/rebuild-r1`，工作树干净）；`DialogSpec` 与 §0.3 T1.12–T1.15 现已落地（规范 v2.1，19:05 部署）。下方 ⚠ 清单保留为 23:13 基线对照。

- ✅ 已建：`WidgetCapabilityPolicy`、`InstanceStore`、`JsonText`；`ScriptWidgetComponent` 已全部改调三者；8 区外延化 + 光照精简已落地；`dotnet build` 0 错误。
- ⚠ 未完成：`DeclarativeWidgetComponent` 仍自带 `LoadStore/SaveStore/AppendJsonString`（T1.1/T1.3 另一半）；`ResidentHost.ApplyMediaSource` 仍 `JsonObject`；`AppendJsonString` 仍 4 份、`Color4 C()` 仍 4 份；`ShellWindow`/`HostActions`/`DisplayList`/`DialogSpec`/`ThemeService`/`DesktopMetricsService`/`PerfPresenter`/`Catalog`/`MediaSelection` 均未创建；`GlassTitleBar.cs` 无引用、`Isolation.cs` 无调用方。

### 1.4 体积预期（估算，非实测）

| 阶段 | 应用包 | 说明 |
|---|---|---|
| M0b（W1 末） | 10–12 MB | 纯重构，体积基本不变 |
| M1（W2 末，D3 自包含） | **~150–250 MB** | WinUI 必需组件约 170 MB 级（公开资料）；Store + GitHub Release 双轨 |
| M2（W3 末） | 同上（自包含决定） | 混合架构不改变包体量级 |
| 去 QuickJS（W4，✅ 实测） | **8,605,696 B（8.2 MiB）**，较 10.1 MB 减约 **1.5 MB**（原估 3–4 MB 偏高）；v2.1 双层模型后 **8,699,392 B（8.3 MiB）** | 删静态库 + 脚本宿主；`a425245` / `bcd9a95` 后实测 |

## 2. 决策表（D1–D7 全部落定）

| # | 决策 |
|---|---|
| D1 | **仅支持 Windows 11**（放弃 Win10）；TFM 可升 `net8.0-windows10.0.22621.0`，manifest `MinVersion 10.0.22000.0` |
| D2 | **Store + GitHub Release 双轨**：同一 manifest/产物，两套签名配置（Store 微软签名；Release 自签 + 证书/指纹说明） |
| D3 | **MSIX 自包含**（`WindowsAppSDKSelfContained=true`，~150–250 MB）；不引 WASDK 元包，用组件子包 |
| D4 | **不保留脚本引擎**：删 QuickJS / `ScriptHost*` / `--host`；`folder-tray` 改声明式；`entry` 包 `--lint` 报错。**✅ 已提前于 2026-12-24 落地（规范 v2.0，含 `system-resource` 声明式迁移）** |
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

**W1 出口（M0b，✅ 已达成核心项）**：`dotnet build` 0 警告；`--lint`/`--list-widgets`/`--probe-grid` 通过；三插件运行正常；三窗口与托盘外延同源（T1.4）；`AppendJsonString`/`Color4 C()`/`FmtRate` 副本归零；窗口不直读 DPI/主题。体积口径随 W4 提前落地改为实测 **8.3 MiB（v2.1）**；⚠ T1.6 的 `WidgetWindow` 行数降 ≥30% 与 T1.7 全量 DisplayList 化（含 `MediaSourceDialog`/`WidgetManager`）未达成，并入 §0.3 收尾。**严禁破坏 ABI v4 / `WidgetFrame` / manifest**。

## W2 · MSIX 自包含化（r2，不改前端）

| # | 文件 | 操作 | 风险 / 验收 |
|---|---|---|---|
| T2.1 | `Core/ConfigStore.cs` | `ResolveRoot()` 加打包态分支：`GetCurrentPackageFamilyName` 成功 → `RootDirectory = %LOCALAPPDATA%\DesktopPallet`；“程序目录可写”检查仅未打包态；首启把 `<AppDir>\config`、`<AppDir>\widgets\*.zip` 迁入（`.migrated-to-package` 留底 + marker 防重） | 迁移重复执行 |
| T2.2 | `Program.cs:515` | `WidgetRegistry(AppContext.BaseDirectory)` → `ConfigPaths.RootDirectory` | — |
| T2.3 | `DialogWindow.cs:1250` | `ConfigPaths.AppDirectory + "widgets"` → `ConfigPaths.WidgetsDirectory` | — |
| T2.4 | 新建 `Package.appxmanifest` | `<Application Executable="DesktopPallet.exe" EntryPoint="Windows.FullTrustApplication">`；`<Capabilities>` 仅 `runFullTrust`；`<StartupTask>`；`<TargetDeviceFamily MinVersion="10.0.22000.0">`（Win11）；Store + 自签两套 `PublishProfile` | D2 双轨 |
| T2.5 | `TrayIcon.cs` + `Core/ToolPaths.cs`（`AutoStart`） | 打包态开机启动走 `StartupTask.RequestEnableAsync`；未打包保持 HKCU `Run` | 需 WASDK 引用（随 T3.2） |
| T2.6 | `DesktopPallet.Host.csproj` | 单项目 MSIX：`<WindowsPackageType>MSIX</WindowsPackageType>`、`<EnableMsixTooling>true</EnableMsixTooling>`、`<AppxManifest>`、`<PublishProfile>` ×2；`<WindowsAppSDKSelfContained>true</WindowsAppSDKSelfContained>`（D3） | 包体 ~150–250 MB |
| T2.7 | ~~`ScriptHostClient.cs:71`~~ | **免做**（脚本宿主已删除，无命名管道/子进程） | — |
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

> **前置依赖（2026-12-24 增补，见 §0.2）**：r1 收尾的 T1.12–T1.14 已把「cells + elements 双层模型」与「对话框 `dialogs[]` → 共用渲染帧」落到 r1；本节只需在 r1 成果上叠加 WinUI 3 容器/原生输入控件（后端为可选），**不再从零设计 DialogSpec**。§0.2 的 S3（WorkerW 内嵌对话框）不做。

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

- ~~`ScriptWidgetComponent` 的 `BuildSettingsFrame` 脚本分支~~：**免做**（脚本引擎已删，设置页统一由 `DeclarativeWidgetComponent.BuildSettingsFrame` 渲染 `manifest.settings.fields`）。
- ~~`folder-tray/widget.js` 删 `settingsFrame()`~~：**已完成**（`dp.folder-tray` 1.2.0 已声明式，`settings.fields` 含 `showHidden` toggle 与 `folderPath` folder 字段）。
- `DeclarativeWidgetComponent`：`Invoke` 设置入口按 manifest 声明（新增 `settings.action: "inline|dialog|mediaSourcePicker"`）；`selectedApp` 键名由 `settings.fields[].key + optionsSource` 推导；`AppendMediaItems` 与 `SelectedSession` 共用 `Framework/MediaSelection.cs`。
- `MediaProbe`：加 `event SessionsChanged`；`MediaSourceDialog` 订阅实时刷新，取代快照。
- `ResidentHost.OnWidgetEffect`：`selectMediaSource` 由 `settings.action` 驱动；**`[audit]` 落盘**；**`consent` 门**（`elevated` 未同意拒绝 `Shell` 并提示；可“撤销权限”）；与 `HostActions` 共用操作。
- **验收**：`folder-tray` 设置页宿主渲染且等价；`media-control` 弹窗不变；`items.media` 与 `media-control` 选中源一致；媒体切换列表实时刷新。

### T3.4 QuickJS 修复（**免做**）

- `c365733` 曾实现每 runtime 独立 deadline 与 `Dispose` 释放顺序修复；`a425245` 已随脚本引擎整体删除 `ScriptRuntime.cs` / `ScriptHost*` / `memoryLimitMb`，本节连同 T2.7 命名管道实测一并作废。

### T3.5 WASDK 准备 + 文档

- `DesktopPallet.Host.csproj`：`Microsoft.WindowsAppSDK.*` 组件包、`<WindowsPackageType>MSIX</WindowsPackageType>`（若 T2.6 未做）。
- `docs/plugin-spec-v1.md`：记录 UI 层与插件层边界。

**W3 出口（M2）**：混合对话框 + 导入器 + 全局设置可用；`elevated` consent 与 `[audit]` 生效；脚本泄漏修复（或已删）。

## W4 · 删脚本引擎 + 声明式等价（✅ 2026-12-24 提前完成）

- ✅ 删 `Core/Widgets/QuickJs.cs`、`ScriptRuntime.cs`、`WidgetIpc.cs`；删 `ScriptHostClient.cs`、`ScriptHostRunner.cs`、`ScriptWidgetComponent.cs`（共享契约迁至 `Framework/WidgetContracts.cs`）；`WidgetRegistry` 仅声明式分支；`Program.cs` 删 `--host`。
- ✅ `DesktopPallet.Host.csproj` 删 QuickJS 静态链接（`DirectPInvoke` / `LinkerArg` / `QuickJsLib`）；`vendor/` 清空。
- ✅ `publish/widget-v3/folder-tray`（1.2.0）与 `publish/widget-v3/system-resource`（`sample.system-resource` 1.4.0）均为纯声明式 `manifest.json`（`entry: ""`），脚本文件删除。
- ✅ 脚本类包在 `--lint` 报错（“本版本核心不支持脚本入口”），`WidgetPackageReader.Pack` 忽略除 `manifest.json` 外内容。
- ✅ 规范 v2.0（`docs/plugin-spec-v1.md`）、schema v2.0、`widgets/README.md`、`README.md` 同步。
- ✅ 余项已完成：AOT 实测 **8,699,392 B（8.3 MiB，v2.1）**；部署目录 exe 与 `widgets/system-resource.zip` 已替换为新包（SHA256 与构建/仓库一致），`host.log` 三组件 `declarative widget created` 无新增错误。⚠ 仅剩用户目视验收（对话框不透底、输入/IME、系统资源排序/显隐）。

## 3. 依赖与里程碑

```
T0 ─► T1.1 … T1.11（W1 ✅）─► W4 删脚本 + 声明式等价（✅ 提前）─► T1.12 … T1.15（§0.3）
                                                                      │
                                                        [r1 完 = M0b′] → 合并 main / tag v0.3.x
                                                                      ▼
                              r2: T2（MSIX 自包含，D3）──► M1 ──► T3.1 导入器 / T3.2 混合 UI 后端 / T3.3 全局控制 / T3.5 WASDK ──► M2
```

- **M0**（W0 末）：决策落定、规范 v1.2。
- **M0b**（W1 末，✅）：存储/能力/JSON/chrome/窗口壳/DisplayList/HostActions/着色/指标/Catalog 全部单份。
- **M0b′**（r1 出口，✅ 达成）：W4 提前（删脚本/规范 v2.0/三插件声明式）+ §0.3 T1.12–T1.15（双层模型 + `dialogs[]`，规范 v2.1）全部落地；AOT exe 实测 8.3 MiB。
- **M1**（W2 末）：**自包含 MSIX** 可安装（Store + GitHub Release 双轨）、插件零改动、包体 ~150–250 MB。
- **M2**（W3 末）：混合 UI 后端 + 导入器 + 全局设置（前端 `DialogSpec`/`DisplayList` 已在 r1 落地）。
- 分支：r1 到 M0b′ 后合并 main / 打 tag `v0.3.x`，再 `git switch -c rebuild-r2`；T3.1 整块归 r2；**r1 不再保留 QuickJS**（`a425245` 已删）。

## 4. 通用约束

1. **构建**：`source environments/activate.sh` + `DOTNET_CLI_HOME`/`NUGET_PACKAGES`/`TEMP`/`TMP` 重定向；`dotnet build DesktopPallet.sln -c Debug`；AOT 后手动 MSVC `link.exe @obj\Release\...\native\link.rsp`（LIB=MSVC14.44+SDK10.0.26100 um/ucrt）。
2. **部署前**：`Get-Process DesktopPallet | Stop-Process -Force`；备份 `backup/V0.3.0-pre-<阶段>/`。
3. **需实测**（MSIX/XAML）：`SetParent(WorkerW)` 完整性级别、`StartupTask`、XAML 窗口 × `WS_EX_NOREDIRECTIONBITMAP`、DirectComposition 截图限制；~~`--host` 管道~~ 随脚本引擎删除作废。
4. **规范演进**：v2.0 为破坏性版本（仅声明式），此后 **v2.1 起只增不改**；**不改插件契约**（ABI v4 / `WidgetFrame` / `IWidgetComponent`，及 `DialogWindow.Open` / `MediaSourceDialog.Select` 签名语义）。
5. **验收命令**：`--lint`、`--list-widgets`、`--probe-grid`、`--probe-media`、`--pack`；回归基准 `environments/.tmp/dp-*`。
6. **版本号**：未合并 main / 未打 tag 前不动；合并发布时打 tag（r1 `v0.3.x`，r2 `v0.4.0`）。

## 5. 相关文档

- `docs/plugin-spec-v1.md` + `docs/schema/widget-manifest.schema.json` — 插件规范 **v2.1**（纯声明式 + `dialogs[]` 双层模型，ABI v4；schema `$id` = `widget-manifest-v2.1.json`）
- `docs/widget-architecture-v3.md`、`docs/widget-framework.md` — 架构（V2.0 历史 + V0.3.0 增补）
- `docs/folder-tray-widget-design.md`、`docs/context-menu-native-plan.md`、`docs/hid-battery-widget-feasibility.md` — 组件设计 / 右键菜单计划 / 电池可行性
- Ardot 画板：文件 `761071212560936`（01 桌面总览 / 02 8 区模型与组件管理 / 03 创建托盘·媒体源·规范）
