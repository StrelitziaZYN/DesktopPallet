# DesktopPallet 框架 + 组件架构

> 本文档描述框架分层、注册加载、渲染接入与扩展方式。组件模型与安全设计已按 **v3（Core / Host / Widget 三层极简架构）** 修订，安全论证与完整设计见 [widget-architecture-v3.md](widget-architecture-v3.md)。v2 的 AppContainer 子进程、路径 ACL 授权与第三方原生 DLL 直接加载方案已废止。代码迁移对照见 v3 文档 §12。
>
> **过时说明（2026-12-24）**：本文 §1–§10 描述 V2.0–V0.3.0 的 QuickJS 脚本宿主模型（`--host` 子进程 / `widget.js`）；**QuickJS 引擎、`ScriptHost*` 与 `--host` 已从代码与构建中彻底移除**，组件一律为纯声明式 `manifest.json`（规范 v2.0，见 [plugin-spec-v1.md](plugin-spec-v1.md)）。本文仅作历史参考。
>
> **V0.3.0 起**新增官方插件规范（声明式 UI；v2.0 起仅声明式）：manifest 的 `ui` / `settings` / `zones` 字段、内容原语、设置表单 schema、能力位与校验规则见 [plugin-spec-v1.md](plugin-spec-v1.md)；架构更新见 [widget-architecture-v3.md](widget-architecture-v3.md) §14。

## 1. 目标与约束

把"托盘化"外壳（窗口嵌入、桌面网格对齐、几何互斥、渲染、主题、配置热更新、生命周期）留在 **Core**，把具体内容下沉到 **Widget**，两者之间由 **Host** 做脚本执行与权限管控。

受 NativeAOT 单文件发布约束，主程序无法方便地托管任意运行时扩展；第三方组件因此以**脚本包**形式提供：`.zip` 包（`manifest.json` + `widget.js` + 可选 `assets/`）或开发目录，放入 `widgets/` 即生效、无需安装（V2.0 起不做签名/信任校验，操作者自行承担放入内容的风险），脚本逻辑运行在 Host 子进程的 QuickJS runtime 中，core 只负责装载决策、渲染与受控系统操作。

## 2. 分层与边界

```
┌───────────────────────────────────────────────┐
│ Core = DesktopPallet.exe (NativeAOT 单文件)    │
│  Host 宿主层   Program / ResidentHost / TrayIcon│
│  渲染与窗口    WidgetWindow / WidgetRenderer    │
│  组件框架      WidgetRegistry / ScriptHostClient│
│  能力执行器    File / System / Network / Storage│
└───────────────┬───────────────────────────────┘
                │ 命名管道 JSON（长度前缀）+ Job Object
┌───────────────▼───────────────────────────────┐
│ Host 子进程 = DesktopPallet.exe --host         │
│  QuickJS runtime × N（每组件一个）              │
│  权限门控 / 资源限额 / 熔断 / 审计              │
└───────────────┬───────────────────────────────┘
                │ 仅注入获准的冻结桥对象 dp.*
┌───────────────▼───────────────────────────────┐
│ widget 包 = widgets/<id>.zip                    │
│   manifest.json / widget.js / assets/（可选）   │
└───────────────────────────────────────────────┘
```

职责边界：

| 层 | 负责 | 不负责 |
| --- | --- | --- |
| Core · 框架 | 发现、装载决策、能力执行器、Host 生命周期 | 执行第三方代码、解析脚本、解释权限策略 |
| Core · 宿主 | 托盘窗口、几何、渲染、配置、输入、图标 | 组件内部逻辑 |
| Host | 运行脚本、逐调用门控、限额与熔断、审计日志 | 窗口句柄、渲染、直接系统调用、保存配置 |
| Widget | 产出内容帧、处理命令 | 任何 ambient authority（未注入即不存在） |

> 注：v2 文档中称为「Host 宿主层」的窗口/渲染代码，v3 中归入 Core；本文档以下「Host」均指 `--host` 子进程。

## 3. 核心抽象与契约

- `WidgetDescriptor`：Id（唯一，去重键）、DisplayName、Kind、Capabilities、Columns/Rows、IntervalMs。
- `WidgetFrame`：**display-list**——Title/Status + `Items[]`（Text/SubText/Icon/Value/CommandId）。组件只提供数据，Core 负责绘制。
- `WidgetCapability`：Render / Interact / Timer / DesktopMetrics / LocalStorage / Theme / Canvas / Network，以及 v3 新增的 File / System 位；`grant = manifest 声明 ∩ hostPolicy ∩ 用户同意`。
- 脚本接口：`init(env)`、`onTick() -> frame`、可选 `onCommand(id) -> frame`。
- IPC 消息：`load / unload / tick / command / frame / cap / capResult / capError / log`，均为长度前缀（4 字节小端）+ UTF-8 JSON，编解码复用 `WidgetIpcChannel`。
- 第一方内置组件（如文件夹托盘）仍可走进程内实现；第三方一律走脚本路径。

## 4. 注册与加载机制

1. `WidgetRegistry.DiscoverAndLoad()` 扫描 `widgets/*.zip` 与开发目录 `widgets/<id>/widget.js`（跳过 `config/`）。
2. 对每个包：读 `manifest.json` → 校验 `id` 非空与 `minCoreAbi` → 检查入口为存在的 `.js` → 登记 manifest 与脚本文本。不做签名/信任/哈希校验，也不做解包缓存。
3. 按 `Descriptor.Id` 去重注册；任一环节失败即记录错误并跳过，不影响其它组件。**此阶段只登记，不启动 Host、不执行脚本。**
4. 配置中出现外部组件时，Core 懒启动单个 Host 子进程（`DesktopPallet.exe --host --pipe <name>`，加入 Job Object：`KILL_ON_JOB_CLOSE`、单进程上限），逐个下发 `load`，Host 为每个组件建立独立 QuickJS runtime。
5. 宿主持有 registry 生命周期，退出时统一 `Dispose()`（通知 Host `unload` 并关闭，Job 回收进程）；Host 崩溃由 Core 重启并按配置重载。

## 5. 组件协作关系

```
Core 启动 → registry.DiscoverAndLoad()（读取 manifest 与校验形式，不执行任何组件代码）
          → 每个包: 登记描述符（Host 未启动时零进程零占用）
常驻期    → 宿主按配置 Kind/WidgetId 创建托盘窗口
          → Host 懒启动后，Core 按 IntervalMs 发 tick → Host 调 onTick() → 回 frame
          → Core 校验帧并适配为 WidgetScene 条目 → 渲染
交互      → 条目点击 CommandId → Core 发 command → onCommand → 新帧
          → 脚本内 dp.* 调用 → Host 门控 → IPC cap 请求 → Core 执行器校验并执行 → capResult
退出      → Dispose → unload + 关闭 Host / Job 回收进程树
```

> 组件帧已经接入渲染管线：`WidgetSceneItem` 支持 SubText / IconKey / Value（进度条）/ CommandId，
> `WidgetRenderer.Draw` 按这些字段绘制副文本、进度条与系统字形图标；文件夹模式下这些字段为空，绘制行为完全不变。

## 6. 新增托盘类型的扩展点

以"本地服务托盘"为例：

1. 编写 `manifest.json`：`id`、`kind:"local-service"`、`capabilities`（如 `Render`、`Interact`、`Timer`、`System`、`Theme`）、`intervalMs`、建议行列数。
2. 编写 `widget.js`：`onTick()` 用 `dp.sys.services()` 拼出服务状态帧；`onCommand()` 处理点击。
3. 打包为 `.zip`（见 §8），放入 `widgets/`。
4. 运行 `--list-widgets` 验证加载；无需改 Core 代码、无需安装、无需签名或信任配置。
5. 在 `config.json` 增加条目：`"kind":"local-service"`、`"widgetId":"<descriptor.Id>"`（其余列/行/位置同文件夹托盘），需要时配置 `File`/`Network` 作用域。
6. 运行宿主即可显示；四边工具区（8 区模型）、关闭按钮由 Core 框架统一提供，组件只产出内容帧。

只有当需要**新的宿主能力**（如剪贴板、原生菜单）时才扩展能力位与绑定：一个能力位 + 一条 Host 绑定 + 一个 Core 执行器——这属于框架演进，不是单个组件的事。

### 6.1 渲染设备共享池（轻量化）

`Host/Rendering/RenderDevicePool.cs` 是进程级共享的重量级渲染设备池：

- **问题**：改造前每个 `WidgetRenderer`（= 每个托盘窗口）各自创建整套 D3D11/DXGI/DComp/D2D/DWrite 设备，实测单个托盘 +55~60MB，多托盘线性叠加。
- **方案**：设备本身与窗口无关，抽出为进程级单例，`Acquire()` 懒创建、`Release()` 引用计数；最后一个渲染器释放时销毁全部设备，资源真正归零。
- **每窗口保留**：交换链、目标位图、D2D DeviceContext（绑定各自 target）、DComp target/visual、文本格式、图标位图——这些必须与窗口一一对应，代价很轻。
- **线程**：D2D `SingleThreaded` 工厂要求同一线程；宿主窗口创建/销毁/绘制均在主 UI 消息循环（FileSystemWatcher 事件经 `PostConfigReload` → `PostMessageW` 回到 UI 线程），满足约束。
- **健壮性**：构造函数在 `Acquire()` 后若初始化失败会 `Release()`，不泄漏引用。
- **收益**：N 个托盘只付一次设备成本；无托盘时零设备、零占用。

## 7. 兼容性

- 文件夹托盘 behaviour 不变；`config.json` schema 1→2 为纯增量（新增 `kind`/`widgetId` 字段，缺省即 `folder`，旧配置自动兼容）。
- 组件 ABI 带版本号（`minCoreAbi`），未来升级时 Core 可保留旧分支兼容加载。
- JSON 字段向后兼容（未知字段忽略），组件与 Core 可独立演进。
- v2 → v3 包格式不兼容：`widget.dll`/`dllSha256`/`isolation` 字段废弃，需按脚本模型重新打包；旧包被明确拒绝并记录原因。
- V2.0 起组件包为普通无签名 `.zip`（旧 `.dpwpkg` 不再扫描）；旧 manifest 中的 `publisher`/`entrySha256` 字段在读取时被忽略。

## 8. 构建与打包组件

1. 准备组件目录：`manifest.json` + `widget.js` + 可选 `assets/`。

2. 打包为 `.zip`（无签名，V2.0 起无需密钥）：

```powershell
DesktopPallet.exe --pack --dir publish/widget-v3/folder-tray --entry widget.js `
  --out widgets/folder-tray.zip --id dp.folder-tray --name "文件夹托盘" `
  --kind folder-tray --version 1.1.0 --caps 7999 --min-abi 4 `
  --columns 4 --rows 4 --interval 0
```

> 系统资源示例脚本（`sample.system-resource`）已按路线图 D5 删除；系统指标改由声明式 `items.source=perf` 承载。

3. 验证加载：

```powershell
DesktopPallet.exe --list-widgets
```

**构建前置条件**：NativeAOT 链接需要 Visual Studio 2022 Build Tools 与 Windows SDK，并使用已初始化 LIB/PATH 的 MSVC 环境（见根目录 README 的"构建"章节）；QuickJS 以静态库方式链接进主程序。

## 9. 组件包（.zip）与安全口径

包内布局：`manifest.json`、`widget.js`、可选 `assets/`；旧包中的 `publisher.pub`/`signature.txt` 会被忽略。

V2.0 起不做签名/信任校验，`widgets/` 目录内即视为操作者自行安装的本地内容（操作者自行承担风险）。加载只做必要的形式检查：
1. `manifest.id` 非空
2. `manifest.minCoreAbi <= 当前 Core ABI`
3. 入口为 `.js` 脚本且包内存在

安全边界完全由运行期提供（见第 10 节）：能力门控（manifest 显式声明 + Host 授予）、作用域校验（`ref` 必须精确命中实例 `folderPath` 一级条目）、手势门（`onTick` 只产帧，效果仅允许用户手势命令触发）与审计日志（`host.log` 的 `[audit]` 行）。软件层面保证组件不越过 Core/Host 提供的接口。开发目录 `widgets/<id>/widget.js` 始终加载（有 `manifest.json` 则读取，否则用默认值）。

## 10. 执行与权限（Host 子进程 + QuickJS）

所有第三方组件由 `ScriptHostClient` 托管，脚本运行在单一 Host 子进程内的 QuickJS runtime 中：

- **懒启动**：Core 只在配置真正用到外部组件时才启动 Host；未使用零进程、零内存占用。
- **进程边界**：Host 由 Core 以 `DesktopPallet.exe --host --pipe <name>` 启动，加入 Job Object（`KILL_ON_JOB_CLOSE`、单进程上限），Core 退出或释放即整树终止；可选以 stripped token 启动作为加固开关。不再使用 AppContainer、路径 ACL 授权、管道 SDDL 或低完整性标签。
- **无自带权限**：Host 不直接访问文件、网络或注册表；脚本中只有被注入的 `dp.*` 桥对象，能力由 `grant = manifest ∩ hostPolicy ∩ 用户同意` 决定，未获准时该成员在脚本里根本不存在；每次调用复检作用域与配额。
- **受控执行器**：`File`（配置根目录内只读枚举）、`System`（只读指标/服务状态）、`Network`（域名白名单、超时与体积上限，不默认放行内网/loopback）、`Storage`（`widget-data/<id>`）均由 Core 侧执行器完成并做路径规范化、配额与二次校验。`Network` 能力默认不含 loopback，组件配置可显式放行。
- **资源限额**：`JS_SetMemoryLimit`（每组件上限）、`JS_SetMaxStackSize`、`JS_SetInterruptHandler` 执行预算（超时中断，连续超限熔断）、帧字节数/条目数上限。
- **隔离域**：每组件独立 runtime，不共享全局对象；单脚本异常只销毁该 runtime。
- **渲染代理**：脚本不接触窗口/桌面；只返回 display-list 帧，由 Core 的 `WidgetRenderer` 统一绘制。
- **IPC**：长度前缀（4 字节小端）+ UTF-8 JSON 的命名管道消息（`load/unload/tick/command/frame/cap/capResult/capError/log`）；Host 诊断日志随 `log` 回传并写入 `host.log`。
- **故障恢复**：管道断开时 Core 重启 Host 并按当前配置重新加载，窗口显示占位状态。

安全分层与威胁分析的完整论证见 [widget-architecture-v3.md](widget-architecture-v3.md) §10。

## 11. 外部组件渲染接入（阶段 2，沿用）

- `WidgetConfig` 新增 `Kind`（默认 `folder`）与 `WidgetId`；`ResidentHost.Reload` 按 `Kind` 对文件夹/外部组件分流，外部组件通过 `registry.TryGet(widgetId)` 解析。
- `WidgetArgs.External` 注入 `IWidgetComponent`；`WidgetWindow` 进入外部模式时：
  - 内容来自 `WidgetFrame`（Title/Status/Items → `WidgetScene`/`WidgetSceneItem`），不走文件夹读取与 `FileSystemWatcher`；
  - 定时器 `TIMER_WIDGET` 按 `IntervalMs`（需 `Timer` 能力位）刷新并重绘；
  - 单击条目回传 `WidgetCommand{Id=CommandId}`（需 `Interact` 能力位），能力门拒绝时记录拒绝日志；
  - 跳过文件夹专属语义：`DragAcceptFiles`/`WM_DROPFILES`、Shell 原生右键菜单、标题打开文件夹、更改路径按钮、双击打开文件。
- `WidgetRenderer` 新增副文本第二行（`_subFormat`）、`Value` 进度条、`IconKey` → Segoe MDL2 字形映射；文件夹条目这些字段为空，绘制路径不变。
