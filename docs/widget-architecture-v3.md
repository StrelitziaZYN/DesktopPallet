# DesktopPallet 组件架构设计（v3 · 极简三层）

- 状态：**历史设计稿（V2.0 已实施）**——后续变更（官方插件规范 v1/v2、声明式引擎、ABI v4、Media 能力、8 区开放区、Liquid Glass、路线图）以 `docs/plugin-spec-v1.md` 与 `docs/MIGRATION_ROADMAP.md` 为准；本文 §1–§13 描述 V2.0 脚本模型，§14 为 V0.3.0 增补。**2026-12-24：QuickJS 脚本引擎与 `--host` 子进程已彻底移除，核心仅加载声明式插件（规范 v2.0）。**

## 1. 背景

v2 把组件放进 AppContainer 子进程，并配套了档案注册、路径 ACL 授权、管道 SDDL、低完整性标签、localhost 不可用等一整套工程，复杂度远超收益。

真实需求只有一条：**组件不得成为系统被攻击的入口，也不得成为被利用的肉鸡**——不能任意读写文件、写自启动、派生进程、私自出网、窃取数据。本设计以极简为第一目标，用最小的概念集合满足该需求。

## 2. 目标与非目标

**目标**

- 概念少：只有包、脚本、帧、桥四样
- 新增组件不改 Core 代码，打包分发（`.zip` 或开发目录）、放入即生效、无需安装
- 第三方代码永不进入 Core 进程；组件默认零系统权限
- 轻量：运行态只有 Core 主进程 + 一个 Host 子进程

**非目标**

- 不做每组件独立进程、不做 AppContainer / LPAC、不做 WASM、不做声明式 DSL
- 不承诺解释器零逃逸的强隔离（详见 §10）

## 3. 术语与角色

| 角色         | 一句话职责                                            | 信任级别          | 运行位置                       |
| ---------- | ------------------------------------------------ | ------------- | -------------------------- |
| **Core**   | 装卸组件、渲染内容、执行受控系统操作                               | 可信、有权限        | 主进程 `DesktopPallet.exe`    |
| **Host**   | 运行组件脚本，逐次管控权限与资源                                 | 不可信逻辑容器、无自带权限 | 同一 exe 的 `--host` 子进程，全局单例 |
| **Widget** | 托盘内容本身：`manifest.json` + `widget.js` + `assets/` | 不可信           | Host 内一个 QuickJS runtime   |

说明：v2 文档中的「Host 宿主层」（窗口、托盘、网格、主题、配置、渲染）整体并入 **Core**；`ResidentHost` / `TrayIcon` / `WidgetWindow` / `WidgetRenderer` 均属 Core。本文档的 **Host** 仅指脚本执行与权限管控子进程。

## 4. 总体架构

```
┌──────────────── Core 主进程（可信）─────────────────────┐
│ 包校验/装卸 · 窗口/网格/主题/配置 · 渲染 display-list      │
│ 系统能力执行器（文件枚举 / 指标 / HTTP / storage）          │
│ Host 生命周期（Job Object、崩溃重启）                      │
│                     ▲  命名管道 IPC（长度前缀 + JSON）      │
└─────────────────────┼──────────────────────────────────┘
                      │ load/unload · tick/command · frame · cap.*
┌─────────────────────▼──────────────────────────────────┐
│ Host 子进程（--host，全局单例，懒启动，Job 托管）            │
│ QuickJS runtime × N（每组件一个，全局对象不共享）           │
│ 权限门控：grant = manifest ∩ policy ∩ 用户同意             │
│ 资源限额：内存 / 栈 / 执行预算 / 帧大小 / 熔断              │
└─────────────────────┬──────────────────────────────────┘
                      │ 仅注入获准的冻结桥对象 dp.*
┌─────────────────────▼──────────────────────────────────┐
│ Widget（脚本）: init(env) / onTick() → frame / onCommand  │
└─────────────────────────────────────────────────────────┘
```

**根本约束**

1. 不可信代码永远不进 Core 进程。
2. Host 不持有任何系统句柄，所需数据一律经 IPC 向 Core 请求。
3. Core 只接受结构化帧与请求，不接收也不执行代码。

### 4.1 职责矩阵

|        | 负责                                                             | 明确不做                              |
| ------ | -------------------------------------------------------------- | --------------------------------- |
| Core   | 发现与装卸、配置、窗口与渲染、能力执行器、Host 生命周期管理                            | 执行第三方代码、解析脚本、解释权限策略               |
| Host   | 创建/销毁 QuickJS runtime、调度 tick、把 `dp.*` 调用门控为 IPC 请求、限额与熔断、审计日志 | 操作窗口/渲染设备、直接做文件/网络/注册表调用、保存配置     |
| Widget | 拼帧、响应命令                                                        | 无 ambient authority：未注入的能力在脚本里不存在 |

## 5. 组件包

### 5.1 格式 `.zip`（普通 zip 组件包）

```
manifest.json       # 元数据与能力声明
widget.js           # 入口脚本（entry 指定，默认 widget.js）
assets/…            # 可选静态资源（图标等）
```

V2.0 起不做签名/信任校验：`widgets/` 目录内即视为操作者自行安装的本地内容，操作者自行承担风险；约束由运行期能力门控与 Core/Host 接口提供。旧包中的 `publisher.pub`、`signature.txt` 会被忽略。

### 5.2 manifest 字段

| 字段                                      | 说明                        |
| --------------------------------------- | ------------------------- |
| `id` / `name` / `version`               | 标识与展示                     |
| `kind`                                  | 托盘类型（如 `system-resource`） |
| `entry`                                 | 入口脚本名，默认 `widget.js`        |
| `minCoreAbi`                            | 最低 ABI 版本（沿用）             |
| `capabilities`                          | 能力声明（位掩码，见 §6）            |
| `intervalMs` / `columns` / `rows`       | 默认刷新间隔与建议布局               |

V2.0 已移除：`publisher`、`entrySha256`、`dllSha256`；`isolation` 仅作历史兼容字段保留，不再参与调度。

## 6. 能力模型

- 计算规则：`grant = manifest 声明 ∩ hostPolicy ∩ 用户同意`；作用域（文件根目录、HTTP 域名白名单）来自**组件配置**，不来自 manifest。
- 注入方式：Host 按 `grant` 生成桥对象，只注入获准成员——未获准的能力在脚本里不存在，而不是调用时才报错。
- 每次调用复检作用域与配额，防止脚本篡改自己持有的对象；桥对象冻结、无原型链；跨边界只传原始值与 JSON，不传指针或句柄。
- 敏感能力（`File` / `Network` / `System` / `Performance`）按 manifest 显式声明授予，能力授予与审计记录随配置落在程序目录（无独立 `grants.json`）。

### 6.1 能力原语

| 能力                         | 脚本侧 API                                          | Core 执行器行为与约束                                       |
| -------------------------- | ------------------------------------------------ | --------------------------------------------------- |
| `Render`                   | `onTick()` 返回帧对象                                 | 结构校验、条目数/文本长度上限；复用 `WidgetFrame` + `WidgetRenderer` |
| `Interact`                 | `onCommand(id)`                                  | 点击转命令，命令白名单、节流                                      |
| `Timer`                    | 框架调度 `onTick()`                                  | 间隔由 Core 管理，设最小间隔                                   |
| `Theme` / `DesktopMetrics` | `dp.theme()` / `dp.metrics()`                    | 只读快照                                                |
| `Storage`                  | `dp.store.get(key)` / `dp.store.set(key, value)` | 仅读写 `widget-data/<id>`，限键数、值大小、总量                   |
| `File`                     | `dp.fs.list(pattern)`                            | 仅配置根目录、只读元数据、路径规范化后锁死在允许根内                          |
| `System`                   | `dp.sys.metrics()` / `dp.sys.services()`         | 只读指标/状态，不暴露句柄与 PID 操作                               |
| `Performance`              | `dp.perf.snapshot()`                             | 系统级 CPU/内存/磁盘/网络快照；Core 侧节流采集（默认 500ms）后注入 `dp.perfData`，脚本只读取用，无系统句柄；首帧 CPU 为 0（需两次采样） |
| `Network`                  | `dp.http.get(url, opts)`                         | 域名白名单、方法限制、超时、响应体上限、频率与并发限制；默认不含内网与 loopback        |

**扩展一个新能力 = 一个能力位 + 一条 Host 绑定 + 一个 Core 执行器**，互不牵连。

> 说明：`Performance` 采用「Core 节流采集 + 注入快照 + 脚本函数包装」实现，而非脚本→Core 反向 IPC 调用——后者在单管道串行模型下会死锁。脚本侧仍是 `dp.perf.snapshot()` 的主动调用形态，但实际取数发生在 tick 边界，符合极简架构。

### 6.1.1 标题图标、外框槽位与拖动排序（widget 承载）

- **标题图标**：`WidgetFrame.Icon` 由 widget 声明别名（如 `perf` → 性能监视器折线图），Core 解析为 Segoe 字形；folder 托盘无此字段时保持文件夹图标。标题栏路径按钮对外部组件渲染为设置齿轮，点击向 widget 发 `settings` 命令，设置页面由 widget 自行绘制。
- **外框槽位规范（8 区模型）**：Core 定义固定 chrome 布局，宿主保留 1 左上返回、3 右上关闭、4 右滚动条、6 下边标题、7 左下设置，2 上边 / 5 右下 / 8 左边开放给插件；透明度按钮已取消（原区 5）。Core 通过 `dp.layout = { slots, icons }` 把规范只读注入脚本；widget 在 `WidgetFrame.Slots` 中声明 `{ slot, icon, commandId, tooltip }`，Core 仅接受 `WidgetLayoutSpec` 内的槽位与图标别名（`back`/`chevron`/`cpu`/`mem`/`disk`/`net`/`time`/`perf`/`settings`/`service`/`gear`），未知声明忽略；点击槽位时 Core 把 `commandId` 原样回传 widget（`InvokeWidgetCommand`）。未声明时左上角不显示、不参与命中。folder 托盘不传 Slots，行为不变。
- **拖动排序**：Core 只做命中检测，把条目拖放转成通用命令 `reorder:<from>:<to>` 回传 widget；顺序状态与重排逻辑完全在 widget 闭包内维护，Core 不持有也不解释
- **统一监控项布局**：所有监控项保持“图标 - 名称 - 数据”基础网格；`Value >= 0` 绘制进度条，`Value < 0` 只显示名称与数据两行文字（网络、运行时间）。不再用 `Layout="text"` 纯文字卡片替换整项。GPU 复用 CPU 芯片字形 `\uE950`（芯片轮廓 + 四边引脚，中心留白），在芯片正中央叠加粗体 `GPU` 字样（Segoe UI Bold，随图标尺寸缩放）；不使用显示器字形 `\uE7F4`，也不再使用自绘显卡或风扇轮廓。界面文字只保留最关键的短数值（如 `34%`、`↓3.4 ↑4.9`、`2天21时`），完整信息由 widget 写入 `WidgetFrameItem.Tooltip`，Core 在鼠标悬浮条目或左上角槽位（`WidgetFrameSlot.Tooltip`）时绘制深色浮层提示；悬浮状态在周期刷新时保留，避免提示每帧闪烁消失。
- **条目双击**：托盘窗口类带 `CS_DBLCLKS`，鼠标快速第二击会被系统转换为 `WM_LBUTTONDBLCLK` 而不再派发 `WM_LBUTTONDOWN/UP`。Core 在 `OnLButtonDblClk` 中命中组件条目时补发一次同一 `CommandId`（`InvokeWidgetItem`），widget 在 `onCommand` 内用 `Date.now()` 做同命令 900ms 内的双击判定（`toggle:<id>`），用于设置页显示/隐藏监控项；单击仍立即回传一次。
- **监控项扩展**：`dp.perf.snapshot()` 在原有 CPU/内存/系统盘/网络之外新增 `gpu.percent`（PDH `\GPU Engine(*)\Utilization Percentage` 求和，不可用为 -1）、`disks[]`（`DriveInfo` 枚举固定/可移动盘，含 `mount/label/totalGb/freeGb/usedPercent`）、`volume.percent`（Core Audio `IAudioEndpointVolume::GetMasterVolumeLevelScalar`，修复旧 `waveOutGetVolume(NULL)` 固定返回 100% 的问题；不可用为 -1）、`battery{present,percent,acOnline}`（`GetSystemPowerStatus`）。

### 6.2 脚本接口（示意）

```js
// widget.js
export function init(env) { /* env = { id, config, locale } */ }

export function onTick() {
  const m = dp.sys.metrics();
  return {
    title: "系统资源",
    items: [{ text: "CPU", value: m.cpuPercent, icon: "cpu" }]
  };
}

export function onCommand(id) {
  // 可选：返回新帧或 undefined
}
```

## 7. 运行流程与生命周期

1. **发现**：Core 启动扫描 `widgets/*.zip` 与 `widgets/<id>/widget.js` 开发目录 → 检查 `id` 非空、`minCoreAbi`、入口为存在 `.js` → 登记 manifest 与脚本文本。不做签名/哈希校验，不启动任何进程。
2. **按需启动 Host**：配置里出现外部组件时懒启动 `DesktopPallet.exe --host --pipe <name>`，加入 Job Object（`KILL_ON_JOB_CLOSE`、单进程上限）。
3. **加载**：Core 发 `load{id, manifest, script, grant, scopes}` → Host 建独立 QuickJS runtime 并调用 `init(env)`。
4. **刷新**：Core 按 `intervalMs` 发 `tick{id}` → Host 调 `onTick()` → 校验帧大小/结构 → 回 `frame{id, seq, data}` → Core 渲染。
5. **交互**：Core 发 `command{id, commandId}` → `onCommand` → 返回新帧。
6. **卸载**：`unload{id}` 销毁 runtime；无已加载组件时关闭 Host。
7. **退出 / 故障**：Core 退出 → Job 回收 Host；管道断开 → Core 重启 Host 并按当前配置重载，期间窗口显示占位状态；单个脚本异常只销毁该 runtime 并上报，不影响其它组件。

## 8. IPC 协议

沿用现有长度前缀（4 字节小端）+ UTF-8 JSON 的 `WidgetIpcChannel`；取消 AppContainer 相关的安全描述符，管道仅当前用户可访问。

| 方向        | 消息                       | 载荷要点                                     |
| --------- | ------------------------ | ---------------------------------------- |
| Core→Host | `load` / `unload`        | id、manifest、script、grant、scopes          |
| Core→Host | `tick`                   | id、序号、时间戳                                |
| Core→Host | `command`                | id、commandId                             |
| Host→Core | `frame`                  | id、seq、display-list 帧                    |
| Host→Core | `cap`                    | id、调用序号、能力名、参数                           |
| Core→Host | `capResult` / `capError` | 调用序号、结果或错误码                              |
| 双向        | `log`                    | 级别、消息（Host 审计与诊断统一回传，由 Core 写入 host.log） |

## 9. 资源与可用性

| 约束  | 机制                                                             |
| --- | -------------------------------------------------------------- |
| 内存  | `JS_SetMemoryLimit`，每组件 16–32MB（待定）                            |
| 栈   | `JS_SetMaxStackSize`，防深递归                                      |
| CPU | `JS_SetInterruptHandler` + 每次回调 20–50ms 执行预算；超时中断并计数，连续超限熔断该组件 |
| 阻塞  | 脚本同步执行，桥调用不做长阻塞 I/O，长任务异步化到后续 tick 交付                          |
| 输出  | 单帧字节数、条目数、文本长度上限                                               |
| 派生  | 脚本无进程创建能力；Host 本身在单进程上限的 Job 内                                 |
| 隔离域 | 每组件独立 runtime，不共享全局对象                                          |

## 10. 安全分析

### 10.1 威胁与缓解

| 威胁                            | 缓解                                                                                |
| ----------------------------- | --------------------------------------------------------------------------------- |
| 被篡改 / 来源不明的脚本               | 不设来源信任（操作者自行承担放入 `widgets/` 的风险）；靠运行期能力门控、作用域校验、手势门与审计把破坏面限制在 Core/Host 提供的接口内 |
| 插件读写任意文件 / 写自启动 / 启动进程 / 私自出网 | 在 Core 进程外执行；默认无能力；作用域在 Core 侧二次收紧；无进程创建能力                                        |
| 脚本死循环 / 内存炸弹                  | 内存、栈、执行预算三重限额 + 熔断                                                                |
| 原型污染 / 路径穿越 / SSRF            | 冻结桥对象且无原型链；Core 侧路径规范化与根目录锁定；HTTP 域名白名单默认不含内网                                     |
| Host 被攻破后冒充 Host 发请求          | Core 不信任 Host 传来的作用域，每条能力调用按自身白名单与配置根目录独立校验 |
| 解释器或桥接层内存漏洞                   | 残余风险，不承诺零逃逸；靠能力门控与接口白名单限制可达面、绑定层最小化并审计、Core 崩溃自动重启缓解                                     |

### 10.2 安全分层

1. **准入**：`widgets/` 目录内即授权（无签名/信任链）；软件不阻止操作者放入的任意包，但包只能通过 Core/Host 接口行事。
2. **执行**：第三方代码只存在于 Host；Core 不加载、不解析、不执行它。
3. **权限**：默认零能力；逐项声明、逐次门控；作用域与 `ref` 由 Core 再次校验；效果仅允许用户手势触发。
4. **进程**：Host 在 Job 内，崩溃、被杀、泄漏均被回收。

## 11. 性能预期

| 项            | 量级                        | 说明                   |
| ------------ | ------------------------- | -------------------- |
| Host 进程      | 懒启动，未使用为 0；启动后几 MB        | 全局单例，所有组件共享          |
| 每组件追加        | QuickJS runtime 几百 KB–1MB | 首次加载时创建              |
| tick + 帧 IPC | 0.05–0.2ms / 次            | 2s 间隔下 CPU 占比 <0.01% |
| 脚本执行         | 微秒级                       | 拼帧、格式化类逻辑            |
| 首帧延迟         | 亚毫秒级 runtime 创建 + 一次往返    | 无进程创建等待              |
| Core 主进程     | 不因组件模型变化                  | 渲染设备池结论不变            |

对比 v2：由每活跃组件一个子进程（30–80ms 首帧、数 MB 私有内存、沙箱准备开销）降为全局一个 Host；删除全部 ACL / AppContainer 工程代码；exe 因静态链接 QuickJS 增加约几百 KB，与删除量大致相抵。

## 12. 与现有代码的映射（迁移对照）

| 现有模块                                                                                 | 处置                                               |
| ------------------------------------------------------------------------------------ | ------------------------------------------------ |
| `WidgetPackageReader`                                                                | 保留读取/打包；无签名 `.zip`，包格式按 §5                          |
| `WidgetIpcChannel`                                                                   | 保留，长度前缀 + UTF-8 JSON，无安全描述符                       |
| `WidgetRegistry`                                                                     | 保留发现与登记（`.zip` + 开发目录），加载改为向 Host 下发                     |
| `SandboxedWidgetComponent`、`WidgetSandboxPrep`、`WidgetAclJournal`、`WidgetHostRunner`、`NativeWidgetComponent`、`CanvasSurface` | 已从仓库删除，由 `ScriptHostClient` + `ScriptHostRunner` 取代 |
| `WidgetRenderer` / `RenderDevicePool` / `WidgetWindow` / `ResidentHost` / `TrayIcon` | 原样保留，归入 Core                                     |
| `DesktopPallet.Widget.Sample`（C ABI 示例）                                          | 已从仓库删除；第一方示例改由 `publish/widget-v3/*.js` 承载            |

## 13. 待拍板事项

1. 帧的产出方式：`onTick()` 直接返回帧对象（推荐），还是提供 `dp.frame.set()` 命令式 API；
2. 每组件内存上限与单次执行预算的初始值；
3. `File` / `Network` / `System` 的默认策略：默认拒绝 + 首次弹窗，还是仅信任发布者时免提示；
4. Host 是否默认以 stripped token 启动（建议是）；
5. 单 Host 进程下所有组件同命运，是否需要保留「组件级隔离进程」作为未来扩展位（倾向暂不做）。

## 14. V0.3.0 架构更新（官方插件规范 v1 落地）

> 规范全文见 [`plugin-spec-v1.md`](plugin-spec-v1.md) 与 [`schema/widget-manifest.schema.json`](schema/widget-manifest.schema.json)。

### 14.1 声明式 UI 引擎（声明式为主，脚本为扩展）

- manifest 新增 `ui`（`title` / `icon` / `emptyText` / `primitives[]`）、`settings`（`fields[]` 表单 schema）、`zones`（插件开放区槽位）。
- `DeclarativeWidgetComponent`（`isolation=declarative-host`）：不启动脚本进程、不需要 `entry`；宿主按 `WidgetPrimitiveDef` 把声明编译为 display-list 帧，渲染走既有 `WidgetRenderer`。
- 内容原语：`items`（`fs` / `perf` / `media` / `static`）、`media`、`button`、`value`、`progress`、`text`。
- 设置表单由宿主统一渲染（`BuildSettingsFrame`）：`toggle` / `select` / `multiSelect`（`optionsSource: media.apps`）/ `number` / `text`；值按 `key` 存实例私有存储。
- 校验：`WidgetSpecLinter` 在加载期与 `--lint` 共用；`--pack` 从源目录打包并自动先 lint。

### 14.2 媒体 / 第三方控制（P1）

- 能力位 `WidgetCapability.Media = 1 << 13`，ABI v4；Core 侧 `MediaProbe` 用 GSMTC 枚举全部注册媒体会话（第三方音乐软件、浏览器网页媒体等）。
- 声明式命令：`media.toggle` / `media.next` / `media.prev`，`playpause` 图标按播放态动态切换 `play`/`pause`。
- 第一方插件 `dp.media-control`：`items(media)` + `settings(visibleApps, multiSelect, media.apps)` + 三槽位（top=`playpause`、bottomRight=`next`、left=`prev`）。
- 脚本桥：`dp.media.list()` / `dp.media.control(action, appId)`（仅用户手势内）。

### 14.3 8 区开放区与规范尺寸

- 宿主占 1 左上（返回）/ 3 右上（关闭）/ 4 右（滚动条）/ 6 下（标题）/ 7 左下（设置）；插件开放 2 上边（`top`）、5 右下（`bottomRight`）、8 左边（`left`）。
- 槽位按钮盒 `32 × ChromeScale` 逻辑像素、内边距 4；8 区外延模型：外延 = 2/5 格（`ExtX/ExtY = round(cell × 2/5)`）；`ChromeLayout` 提供 `RectForZone(zone)`。
- 工作区显示区尺寸 = `cols × CellWidth` × `rows × CellHeight`，与桌面网格同尺寸；窗口外框 = 显示区 + 两侧外延，左上角落在网格整格上（`TrayLayoutGuard.MakeLatticeRect`）。

### 14.4 “新建托盘”完整流程

- **现状（V0.3.0）**：通知区 / 托盘菜单的“新建托盘…”三步向导（`NewTrayDialog`）已移除；创建实例入口为 **组件管理… → 增加托盘**（文件夹托盘先选目录）→ 写 config → 热重载。
- **历史**：`NewTrayDialog` 三步向导（选插件 → 选目录/配置 → 建议落位并确认）曾在早期设计中出现，未有对应源码；位次计算仍由 `ResidentHost.SuggestFreeSlots` 按桌面网格找空位。

### 14.5 材质路线：自绘 Liquid Glass（取代 Mica/Acrylic）

- 取消系统 DWM 背景特效（Mica / Acrylic）接入；`LiquidGlass.DrawPanel` 用 Direct2D 自绘：基底渐变 → 强调色光晕 → 冷色光晕 → 指针跟随镜面高光 → 噪点平铺 → 底部内阴影 → 顶部高光 → 棱镜描边 → 外描边。
- 颜色/圆角/字阶/动效令牌集中在 `Fluent2`；字体优先 `Segoe UI Variable Text` / `Segoe Fluent Icons`（回退 `Segoe MDL2 Assets`，由 DirectWrite 字体存在性检查决定）。

### 14.6 Win+D 显示桌面常驻（R1/M0）

- `DesktopProbe.Embed`：在绑定 DComp 渲染器之前把托盘窗口 `SetParent` 到承载 `SHELLDLL_DefView` 的 Progman/WorkerW（`WS_CHILD | WS_CLIPSIBLINGS`），使其成为桌面层子窗口，Win+D 后保持可见；失败时回退 `bottom-most` 工具窗口。
- 注意：跨进程 `SetParent` 受完整性级别限制——宿主进程为 Low IL（例如从带有 Low 强制标签的目录启动）时返回 `ERROR_ACCESS_DENIED (5)`，自动回退 `bottom-most`；从常规目录以 Medium IL 启动即嵌入成功（`host.log` 的 `embed:` 行记录 `workerw-desktop` / `embed-fail`）。

### 14.7 网格度量来源

- 实时优先：`IFolderView2::GetSpacing` / `GetViewModeAndIconSize`（`shell-live`），`IFolderView2::GetCurrentFolderFlags` 判定吸附；
- 实时不可用（如低完整性下 `CoCreateInstance(ShellWindows)` 返回 `E_ACCESSDENIED`）时回退 `SPI_GETICONMETRICS` + 注册表 FFlags（`fallback-registry-spi`），并继续用 `SysListView32` 客户区左上角作为网格原点；
- 运行期 `MetricsResolver.ReadDesktopIconSignature()` 轮询，桌面图标尺寸/间距变化时重载托盘并按新网格重排。
