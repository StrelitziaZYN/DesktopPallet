# 文件夹托盘 Widget 化与配置路径迁移方案（V2.0）

- 状态：已拍板并实施（2026-12-20 完成 P0–P3，已部署到 `E:\系统工具\DesktopPallet` 并完成实机验收；拍板结论与实施口径见 §8、§9）
- 日期：2026-12-20
- 关联：[widget-architecture-v3.md](widget-architecture-v3.md)、[widget-framework.md](widget-framework.md)
- 范围：① 修复重启后系统资源图标显隐/排序丢失；② Core/Host 与 Widget 配置文件迁到程序/组件目录并首次自动生成；③ 文件夹托盘拆成独立 Widget（Core 提供能力，Widget 提供脚本与资源）
- **过时说明（2026-12-24）**：本文为 V2.0/V0.3.0 的设计与验收记录；系统资源示例脚本已移除，文件夹托盘已迁为纯声明式（`dp.folder-tray` 1.2.0），QuickJS 脚本引擎与 `widget.js` 已从核心移除（规范 v2.0），现行规则看 `docs/plugin-spec-v1.md` 与 `docs/MIGRATION_ROADMAP.md`。

---

## 1. 结论摘要

1. **重启丢显隐不是保存时序问题，而是从未持久化**。`publish/widget-v3/widget.js` 的 `order` / `enabled` 只存在 QuickJS 闭包里；Core 虽然把 `LocalStorage` 放进授予位，但既没有注入 `dp.store`，也没有任何 `widget-data` 写入代码（仅 v2 遗留的 `WidgetSandboxPrep` 字符串）。修复 = 落地 LocalStorage 能力（§3）。
2. **配置改为便携式布局**：所有 config 放程序目录 `config\` 文件夹——Core/Host 配置 `config\config.json`，Widget 实例配置 `config\widgets\<widgetId>\<instanceId>.json`，日志 `host.log` 仍在程序目录根层；首次启动 / 首次启用自动生成默认文件，旧 `%LOCALAPPDATA%\DesktopPallet\config.json` 与程序目录旧布局一次性迁移（§2）。
3. **文件夹托盘改为 `dp.folder-tray` widget**：Core 保留通用托盘外壳，新增 `File` / `Shell` / `FileOps` 三个能力执行器；widget 脚本负责列表策略、帧拼装、设置页与命令；图标/缩略图、打开、右键菜单、拖放移动、目录监听、外框槽位仍由 Core 统一执行（§4–§6）。
4. **前置改造：组件运行态由「每包一个」改为「每实例一个」**。当前 `WidgetRegistry` 每个包只创建一个 `ScriptWidgetComponent`，Host runtime 以 `descriptor.Id` 为键，同包多实例（两个文件夹托盘、两个系统资源）会共用同一 runtime 与上下文。新的 scope/store 必须按实例隔离，这是 P1 的第一步（§3.4）。

---

## 2. 配置路径迁移

### 2.1 目标布局

```
<exeDir>\                              例：E:\系统工具\DesktopPallet
  DesktopPallet.exe
  host.log                             运行/审计日志
  config\                              所有 config 的唯一位置
    config.json                        Core/Host 配置（AppConfig，schema 仍为 2）
    widgets\                           Widget 实例配置根
      <widgetId>\
        <instanceId>.json              Widget 实例配置（dp.store 落盘文件）
  widgets\
    <id>.zip                           组件包
    <id>\widget.js                     开发目录形态
```

| 文件 | 位置 | 生成时机 | 说明 |
| --- | --- | --- | --- |
| Core/Host 配置 | `<exeDir>\config\config.json` | 首次启动（`ConfigPaths.EnsureInitialized`） | 托盘实例列表、几何、主题、开机启动；原子写不变 |
| Widget 实例配置 | `<exeDir>\config\widgets\<widgetId>\<instanceId>.json` | 实例首次加载（启用时） | 初始内容 `{"schemaVersion":1}`；`dp.store` 唯一落盘文件 |
| 日志 | `<exeDir>\host.log` | 首次写入 | 运行/审计日志（`[audit]`） |
| 包解包缓存 | `<exeDir>\widget-cache\`（旧版遗留于 LocalAppData 时可重建） | 包加载时 | 缓存可随时重建 |

> V2.0 起组件包为普通无签名 `.zip`（`manifest.json` + `widget.js` + 可选 `assets/`），签名/信任列表/哈希校验已删除，`widgets/` 目录内即视为操作者自行安装。所有 config 集中在 `config\` 文件夹内，与组件包目录 `widgets\` 分离。

### 2.2 解析规则与不可写处理（已拍板）

- `ConfigPaths` 拆成：`AppDirectory`（`Path.GetDirectoryName(Environment.ProcessPath)`）、`RootDirectory`（配置根 = `DESKTOPPALLET_HOME` 或程序目录）、`ConfigDirectory`（`RootDirectory\config`）、`WidgetsDirectory`（`RootDirectory\widgets`，组件包）、`WidgetConfigRoot`（`RootDirectory\config\widgets`，实例配置）、`HostLogFile`（`RootDirectory\host.log`）。整个程序目录拷走即可迁移。
- 支持 `DESKTOPPALLET_HOME` 环境变量覆盖根目录（测试/多份安装用）。
- 可写探测：对 `RootDirectory` 尝试创建并删除探针文件 `.dp-write-probe-<pid>`；不可写（如安装在 `Program Files`）时**直接抛出 `ConfigAccessException` 报错**——常驻入口弹 MessageBox 并退出（退出码 4），不做 LocalAppData 静默回退。
- `ConfigStore.WriteAtomic`、`FileSystemWatcher`、`WriteLog` 等统一走新路径；watcher 只看 `config\config.json`。

### 2.3 首次启动与旧配置迁移

`ConfigPaths.EnsureInitialized()` 在 resident / 对话框 / `--list-widgets` 等入口最早执行：

1. 解析配置根（`DESKTOPPALLET_HOME` 或程序目录），探测可写，不可写抛 `ConfigAccessException`。
2. 创建 `config\`、`widgets\`。
3. 程序目录旧布局一次性归位：`<exeDir>\config.json` → `config\config.json`；`<exeDir>\widgets\config\...` → `config\widgets\...`（合并搬迁，旧空目录清理；已有新文件时旧文件改名 `.migrated-root` 留底）。
4. 创建 `config\widgets\`；`config\config.json` 不存在时：
   - 若 `%LOCALAPPDATA%\DesktopPallet\config.json`（或更早的 `DeskWidgets`）存在 → 复制为 `config\config.json`，并把旧文件改名为 `config.json.migrated-localappdata`（不删除，防止双份配置被同时读取）；
   - 否则用 `new AppConfig().Normalize()` 生成默认文件（`schemaVersion:2`、`themeMode:"system"`、空 `widgets`）。
5. Widget 实例配置：`ScriptWidgetComponent` 加载实例时读取 `config\widgets\<widgetId>\<instanceId>.json`，缺文件则先生成 `{"schemaVersion":1}` 并纳入本次上下文。
6. 迁移只做一次：`config\config.json` 已存在后不再读取旧布局与 LocalAppData 的旧配置。
7. `--purge-widget <id>` 同步删除 `config\widgets\<id>\` 与旧缓存目录。

### 2.4 代码影响点

- `Core/ConfigStore.cs`：`ConfigPaths` 重构 + 新增 `WidgetConfigPaths`（实例配置文件路径、`SafeDirName` 复用 `WidgetRegistry` 规则）。
- `Host/Program.cs`：所有 `ConfigPaths.RootDirectory` 处的日志/数据路径按用途改到 `RootDirectory` 或 `StateDirectory`；`--purge-widget`。
- `Host/Widgets/ResidentHost.cs`：watcher 根目录、`WriteLog` 目标（日志保持 `StateDirectory`）。
- `Host/Widgets/DialogWindow.cs`、`Interop/ShellContextMenu.cs`：日志路径改 `StateDirectory`。
- `Core/Widgets/WidgetPackages.cs`：组件包读取/打包（V2.0 起为无签名 `.zip`）。

---

## 3. 修复：Widget 持久化（LocalStorage 能力）

### 3.1 根因定位

| 证据 | 说明 |
| --- | --- |
| `publish/widget-v3/widget.js` L5–L6 | `order = null; enabled = {};` 只在闭包内存；`init` 为空并注释「可在此读取 ctx.config 恢复…当前用默认值」 |
| `ScriptWidgetComponent.BuildContext()` | 只拼 `grant/layout/theme/perfData/sys/metrics`，没有 `storeData` 或实例配置 |
| `ScriptRuntime.Init()` | 以空参数调用 `init()`，脚本拿不到 `env`；每次 tick/command 用 `InjectContext` 重建 `dp` |
| `WidgetCapability.LocalStorage` | 位已定义且在授予白名单内（831 含 16），但 `Program.cs` / `ScriptWidgetComponent` 只做位运算，无任何存储执行器 |
| 仓库全文检索 `widget-data` | 仅出现在 v2 遗留的 `WidgetSandboxPrep.cs` 与 `Program.cs --purge-widget`，v3 路径未使用 |

因此现在无论正常退出、进程被杀还是关机重启，系统资源的排序与显隐都会恢复默认；重启只是最容易观察到的场景。

### 3.2 执行模型：输入快照 + 输出补丁（不引入反向 IPC）

Host 是单线程串行循环（`ScriptHostRunner.Run` 读一条 JSON 请求、回一条），脚本执行期间无法回调 Core（v3 文档 §6.1 已注明单管道反向调用会死锁）。沿用 `perfData` 的思路：

```
Core 构建上下文            Host 注入 dp             脚本执行                Host 返回            Core 落盘
storeData(整份JSON)  ──▶  dp.store.get/set  ──▶  set() 记入 pending  ──▶  storePatch(变更键) ──▶ 校验配额+原子写
fsData / perfData         dp.fs.list / dp.perf      onTick / onCommand      frame + storePatch     合并内存快照
```

- **脚本侧 API**（仅在 `LocalStorage` 授予时存在，未授予则 `dp.store === undefined`）：
  - `dp.store.get(key)` 返回快照中的深拷贝，缺失返回 `undefined`；
  - `dp.store.set(key, value)` 更新内存快照并记入变更集（value 必须可 JSON 序列化）；
  - `dp.store.remove(key)`；`dp.store.keys()`。
  - 由 `ScriptRuntime` 的 JS bootstrap 在注入 `dp` 后包一层，与 `dp.perf.snapshot` 同一手法，不新增 P/Invoke。
- **IPC**：`WidgetIpcMessage` 新增 `StorePatch`（JSON 对象：键 → 新值，`null` 表示删除）与 `Effects`（§5.2）；`load/tick/command` 的回复都携带本次调用产生的补丁。
- **Core 侧**：`ScriptWidgetComponent`（重构为实例对象后，见 §3.4）在每次 Tick/Invoke 后：
  1. 解析 `StorePatch`，按配额校验（键数 ≤ 64、单值 JSON ≤ 8 KB、总量 ≤ 32 KB），超限整包拒绝并写日志；
  2. 与内存快照合并，调用 `ConfigStore.WriteAtomic` 写 `<RootDirectory>\config\widgets\<widgetId>\<instanceId>.json`；
  3. 写失败保留旧文件与旧快照，在下一次上下文里继续注入旧值（脚本不会假装成功）。
- **落盘时机**：`onCommand` 返回后立即写盘（在窗口刷新前），保证「切换后立刻关机」也不丢；`onTick` 产生补丁同样写。
- **上下文注入**：`BuildContext` 增加 `"storeData":{...}`（当前实例完整存储对象）。

### 3.3 实例隔离

- 文件路径由 Core 生成，脚本无法指定路径或读取其它实例/其它组件的数据；键空间按实例文件天然隔离。
- 同一个包的两个实例（两个系统资源、两个文件夹托盘）各有自己的 JSON 文件与 `dp.storeData`。
- 文件格式：顶层即键值对象 + `schemaVersion`（Core 保留键，脚本不可写）。

### 3.4 前置改造：每实例一个 Host runtime

现状与问题：

- `WidgetRegistry` 按包创建**一个** `ScriptWidgetComponent`，注册键与 Host runtime 键都是 `descriptor.Id`；
- `ScriptHostClient.Load/Tick/Command/Unload` 与 `ScriptHostRunner.Runtimes` 均以该 Id 为键；
- 同包多实例会共用同一个闭包状态、同一个 scope 与 store，且一个窗口释放时 `StopWorker/Unload` 会卸载掉其它窗口还在用的 runtime。

目标拆分：

| 对象 | 生命周期 | 职责 |
| --- | --- | --- |
| `WidgetRegistry` + `WidgetPackage` | 进程级，启动时 | 发现与形式检查（id / ABI / 入口）；保存 manifest 与脚本文本（V2.0 起无签名/哈希校验） |
| `WidgetInstance`（新，实现 `IWidgetComponent`） | 每个 `WidgetConfig` 实例一个 | 持有 `instanceId`、scope（folderPath）、store 文件路径、store 快照、手势上下文；以 `instanceId` 与 Host 通信 |
| Host `Runtimes` | 每实例一个 QuickJS runtime | 闭包状态互不共享 |

- Host 消息 `Id` 改为 `instanceId`；`ScriptHostClient` 的 `_loaded`、重连重载、`Unload` 同步换键。
- `WidgetWindow` 持有的 `_external` 改为对应实例对象；`ResidentHost.Reload` 按 `w.Id` 解析/创建实例，`RemoveWindow` 只卸载自己的实例。
- 构造实例时 Core 组装实例上下文：`env = { id: instanceId, widgetId, config: { folderPath, displayName, columns, rows }, locale }`；`ScriptRuntime.Init(envJson)` 以该环境调用 `init(env)`，且脚本 eval 前已注入含 `dp.store` 的全局 `dp`，所以 `init` 里就能 `dp.store.get(...)`。
- `WidgetHostContext` 里按实例变化的字段（`DataDirectory`、scope 等）不再放注册表级单例。

### 3.5 系统资源组件修复（`sample.system-resource` v1.2 → v1.3）

- `init(env)`：从 `dp.store.get("order")` / `dp.store.get("enabled")` 读取并用类型校验兜底；`ensureOrder` 把已保存顺序与当前可用项（含动态磁盘、GPU、电池）合并——保留已有相对顺序，新出现的项按默认位置追加。
- `onCommand`：`reorder:*` 与双击 `toggle:*` 生效后立即 `dp.store.set("order", order)`、`dp.store.set("enabled", enabled)`（在返回帧之前调用，Host 随回复带出补丁）。
- 版本号 `v1.3`，重新打包部署；manifest 能力位保持 `831`（LocalStorage 已包含）。
- 验收：
  1. 首次启动启用组件 → 自动生成 `config\widgets\sample.system-resource\<实例id>.json`（`{}` 或仅 `schemaVersion`）；
  2. 设置页隐藏 GPU/电池、拖动调序 → 文件内容出现 `enabled` / `order`，时间戳即时更新；
  3. 杀掉 resident（模拟关机）再启动 → 显隐与顺序与关闭前一致；
  4. 删除该 JSON 再启动 → 恢复默认且文件重新自动生成；
  5. 两个同包实例互不覆盖对方的 JSON。

---

## 4. 文件夹托盘 Widget 化：职责划分

原则不变（沿用 v3）：**Core 可信、有权限，只做通用外壳与受控执行；Widget 不可信、无 ambient authority，只产出帧与命令**。现有文件夹托盘 11k 行 C# 中与「文件夹内容」有关的策略下沉，与「托盘/窗口/Shell」有关的能力保留在 Core 并做成可授权能力。

| 现有文件夹托盘功能 | V2.0 归属 | 说明 |
| --- | --- | --- |
| 窗口、WorkerW 嵌入/置底回退、DComp/D2D 渲染、主题、DPI | Core 外壳（已有） | 不变 |
| 桌面网格度量、四边外延工具区、整格缩放、拖动吸附、互斥守卫、滚动条、悬停/选中 | Core 外壳（已有） | 不变；外框槽位/标题/关闭/设置入口复用现有规范 |
| 文件夹枚举：文件夹优先 + `StrCmpLogicalW` 自然序 | Core `File` 能力 | 快照注入，沿用 `FolderReader` 排序保证与内置版顺序逐项一致（QuickJS 是否带 Intl 不确定，不把自然排序放脚本里） |
| 隐藏项过滤 / 排序策略 / 空态 / 条目排序调整 | Widget 脚本 | 默认隐藏 `FileAttributes.Hidden` 条目；设置页「显示隐藏文件」开关状态经 `dp.store` 持久化到实例配置，切换后立即生效（仅保留隐藏项时显示「此文件夹仅包含隐藏项目」） |
| 条目在标准单元格内的布局 | Widget 帧字段 `spanCols/spanRows/cellAnchor` + Core 网格 | 脚本为每个条目显式声明 `1×1` 单元格 + `topCenter` 锚点；Core 将功能区预划分为与桌面网格同尺寸的标准单元格并整格显示，按声明落位、图标/文本尺寸适配并逐格裁剪，图标与文本不会溢出或被裁切 |
| 图标/缩略图（`IShellItemImageFactory`、E_PENDING 重试、缩略图回退图标、异步队列） | Core（已有 `IconLoader` / `ShellBridge`） | 帧条目带 `target` 后走现有图标管线，键为真实路径 |
| 双击打开、标题打开文件夹 | Widget 命令 + Core `Shell` 能力 | 帧条目声明 `action:"open"`；标题点击回传 `titleCommandId`，脚本调 `dp.shell.openFolder()` |
| 更改文件夹路径 | Widget 设置页 + Core `Shell` 能力 | `dp.shell.pickFolder()`：Core 弹原生选择器并写回 Core 配置后重载实例 |
| 原生右键菜单（文件项 / 文件夹背景） | Core `Shell` 能力 | 带 `target` 的条目与背景由 Core 直接调 `ShellContextMenu`，菜单命令由 Shell 执行，关闭后触发刷新 |
| 拖动图标到桌面/其它托盘 = 真实移动；资源管理器拖入 = 移入文件夹 | Core `FileOps` 能力 | 仅由 Core 在用户拖放手势中执行，沿用 `FileMover`（重名 `(2)`） |
| 文件夹变化自动刷新 | Core `File` 能力（自动监听） | `FileSystemWatcher` + 300 ms 防抖 → 触发该实例 tick，脚本无需轮询 |
| 标题图标 | Widget 帧字段 + Core 字形 | 允许图标别名新增 `folder`（映射 `\uE8B7`） |
| 设置页（外框左下按钮 = 齿轮，发 `settings`） | Widget 脚本 | 帧拼装：更改文件夹… / 刷新 / 返回（`topLeft` 槽位 `back`） |
| 位置/尺寸/开关/文件夹路径 | Core `config.json`（权威） | 几何由 Core 落盘；`folderPath` 同时是能力作用域根 |

结论：Widget 的 `widget.js` 只做「把 `dp.fs.list()` 变成帧、处理设置与命令」；所有碰系统的东西都是 Core 执行器。`folderPath` 仍由 Core 持有，是可信作用域，脚本不能自选根目录。

---

## 5. Core 新增能力与契约

### 5.1 能力位（建议编号，ABI 2 → 3）

| 能力 | 位 | 脚本可见 API | Core 执行器行为 | 约束 |
| --- | --- | --- | --- | --- |
| `LocalStorage`（已有位，本次落地） | `1<<4` | `dp.store.get/set/remove/keys` | 读快照 / 收补丁 / 原子写实例配置文件 | 每实例一份文件；§3.2 配额 |
| `File` | `1<<10` | `dp.fs.list()`（只读快照） | 枚举作用域根一层，注入 `dp.fsData`；监听变化触发 tick | 根 = 实例 `folderPath`（Core 规范化并校验存在）；最多 2000 项，超出置 `truncated`；不递归；不读文件内容 |
| `Shell` | `1<<11` | `dp.shell.open(ref)`、`dp.shell.openFolder()`、`dp.shell.pickFolder()` | 校验 ref → `ShellExecute`；原生文件夹选择器 → 更新实例配置并重载 | 只在用户手势（`onCommand`）中允许；`onTick`/`init` 中调用的效果被拒绝并写审计日志；不传 HWND/进程给脚本 |
| `FileOps` | `1<<12` | v1 无脚本 API（仅 Core 拖放语义） | 条目拖出到桌面/另一文件夹托盘 = 移动；资源管理器拖入 = 移入根目录 | 源/目标都必须是已授权作用域；仅用户手势；沿用 `FileMover` 语义；禁止把目录移入自身子目录 |

- 授予策略：`hostPolicy` 白名单加入 `File` / `Shell` / `FileOps`；它们属敏感能力，仅当 manifest 显式声明才授予，首次启用写审计日志（V2.0 起无签名/用户确认环节，依据为「目录即授权」）。
- `dp.folder-tray` 的 manifest 能力位 = `831 | File | Shell | FileOps` = **7999**；`sample.system-resource` 仍为 831。
- 旧包 `minCoreAbi:2` 继续加载；新能力/帧字段要求 `minCoreAbi:3`（`WidgetAbi.Version` 升到 3，`MinSupportedVersion` 保持 1/2 兼容）。

### 5.2 上下文与效果回传（快照进、效果出）

- `dp.fsData`（仅 `File` 授予）：
  ```json
  {
    "rootName": "个人vibe",
    "entries": [
      { "ref": "DesktopPallet", "name": "DesktopPallet", "isDir": true, "hidden": false, "size": 0, "modifiedUtc": "2026-12-20T08:00:00Z" },
      { "ref": "README.md", "name": "README.md", "isDir": false, "hidden": false, "size": 13978, "modifiedUtc": "..." }
    ],
    "truncated": false
  }
  ```
  `dp.fs.list()` 返回深拷贝；`ref` 在 v1 就是一级子项名字（作用域只枚举一层），Core 执行前按「当前作用域枚举结果精确匹配」校验，不通过即忽略。
- 效果队列：`dp.shell.*` / `dp.shell.pickFolder()` /（预留的 `FileOps` 脚本调用）在 JS 侧只记录意图到 pending 队列；Host 在调用结束后把队列作为 `WidgetIpcMessage.Effects` 返回；Core 检查「本次调用是否来自用户手势 + 能力位 + 作用域」后依次执行。不在脚本调用中途做反向 IPC。
- `pickFolder` 流程：Core 弹 `IFileOpenDialog` → 用户选定 → Core 更新该实例 `WidgetConfig.FolderPath` / `DisplayName` → `ConfigStore.Save` → 重载该实例（新作用域、重新生成/加载实例上下文、widget 重新 `init`）。
- 帧尺寸/条目上限沿用现有校验并明确：单帧 `items ≤ 2000`、单条文本 ≤ 256 字符。

### 5.3 帧扩展（`WidgetFrame` / `WidgetFrameItem`）

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `WidgetFrameItem.Target` | string | 作用域内条目引用（来自 `dp.fs.list()` 的 `ref`）。合法时 Core 将场景条目映射为真实路径，复用图标、悬停、选中、滚动、Shell 菜单、文件拖放管线；不合法/缺失则该条目按普通展示项处理 |
| `WidgetFrameItem.Action` | string | 可选的声明式双击动作；v1 仅 `"open"`（由 Core 在 Shell 能力下执行）。无 `Action`、有 `CommandId` 的条目维持现有单击回调语义（兼容系统资源组件） |
| `WidgetFrame.TitleCommandId` | string | 非空时点击标题栏向 widget 发该命令（文件夹托盘用 `openFolder`） |
| `WidgetFrame.EmptyText` | string | 空列表文案，默认「组件暂无内容」；文件夹托盘用「此文件夹为空」 |
| 图标别名 `folder` | — | `WidgetLayoutSpec.AllowedIcons` 与 `GlyphForIcon` 新增 `folder` → `\uE8B7` |
| `WidgetFrameItem.SpanCols / SpanRows` | int | 占用功能区标准单元格列数/行数（默认 1×1）；宿主按二维占位表行优先落位 |
| `WidgetFrameItem.CellAnchor` | string | 内容框在所占单元格内的九宫格锚点（默认 `topCenter`）；未知值回退默认 |
| `dp.fsData.entries[].hidden` | bool | 条目是否具有 `FileAttributes.Hidden` 属性，供脚本实现「显示/隐藏隐藏文件」 |

`WidgetWindow` 外部模式适配要点：

- 带合法 `target` 的条目：`WidgetSceneItem.Path = scopeRoot + ref`（真实全路径）、`IsDirectory` 由 Core 按作用域元数据填入；图标加载仍走 `RequestVisibleIcons` / `IconLoader`，缩略图回退与失败记录不变；
- 右键：有 `target` → `ShellContextMenu.ShowForItem`；空白 → 对作用域根 `ShowForFolderBackground`（需 `Shell`）；菜单关闭后刷新；
- 拖放：带 `target` 且 `FileOps` 授予 → 拖动进入现有 `PressMode.DragItem`（真实文件拖动）；`WM_DROPFILES` → 移入作用域根；否则维持现有 `WidgetItem` 重排语义；
- 双击：条目 `Action=="open"` 且 `Shell` 授予 → 直接打开目标（与内置版一致，不再依赖两次命令的时间窗判定）；
- 标题点击：`TitleCommandId` 非空 → `InvokeWidgetCommand(TitleCommandId)`；
- 监听：实例有 `File` 能力且 `folderPath` 有效 → 启动 `FileSystemWatcher`，防抖后 `RefreshExternal()`（触发一次 tick 拉新帧）；`folder-tray` 的 `intervalMs = 0`，不做周期刷新；
- `ResidentHost.Reload`：非 folder 实例若带 `folderPath`（即文件夹类 widget）同样校验目录存在，跳过不存在者并记日志；`MatchesExternal` 增加 `FolderPath` 比较，作用域变化时重建窗口。

### 5.4 安全校验清单（folder-tray widget 相关）

1. **作用域**：根 = 配置里的 `folderPath`，只有 Core 能改（原生选择器 + 用户手势）；脚本拿不到绝对路径也能不依赖它。
2. **ref 校验**：`target` / `dp.shell.open(ref)` 的 `ref` 必须精确等于当前作用域枚举结果中的一级名字（拒绝 `/ \ ..`、盘符、ADS `:`、设备名、空串、超长）；即使 JSON 帧来自被篡改的脚本，Core 也只认当前目录真实存在的直接子项。
3. **手势门**：`Shell` 效果只在 `onCommand`（用户点击/双击/槽位/标题）路径执行；`onTick`/`init` 中排队的 open / pickFolder 一律丢弃并写 `host.log`。
4. **写操作**：`FileOps` 的源必为当前实例条目，目标必为桌面或另一个已授权文件夹托盘实例的根；重名、占用、权限错误沿用 `FileMover` 的跳过/报错语义，不吞错。
5. **审计**：`host.log` 记录 `instanceId`、效果类型、目标 ref、结果（成功/拒绝原因）。
6. **配额**：§3.2 存储配额 + §5.1 枚举上限 + 现有帧上限；脚本死循环仍由 30 ms 预算中断。

---

## 6. `dp.folder-tray` Widget 包

### 6.1 包结构

```
publish/widget-v3/folder-tray/
  manifest.json      id=dp.folder-tray, kind=folder-tray, version=1.1.0,
                     entry=widget.js, minCoreAbi=4, capabilities=7999,
                     icon=folder, columns=4, rows=4, intervalMs=0
  widget.js          列表 → 帧；设置页；命令处理
  assets/            v1 可空；预留给 widget 私有资源（自定义图标/文案文件）
```

打包产物 `widgets\folder-tray.zip`，与 `system-resource.zip` 同目录部署；使用 `--pack --dir ... --caps 7999 --min-abi 3`（V2.0 起无需密钥与信任链）。

### 6.2 `widget.js` 行为（v1）

- `init(env)`：保存 `env.config.displayName` / `folderPath`；从 `dp.store.get("showHidden")` 读取隐藏文件显示开关（默认 `false`，即默认不显示隐藏项）。
- `onTick()`：`entries = dp.fs.list()`；默认跳过 `hidden === true` 的条目；逐项映射为
  `{ text: e.name, target: e.ref, action: "open", tooltip: e.name, spanCols: 1, spanRows: 1, cellAnchor: "topCenter" }`
  （显式声明标准单元格占格与锚点）；返回 `{ title: displayName || "文件夹", icon: "folder", emptyText, items, slots: [] }`。
  当目录仅有被过滤的隐藏项时 `emptyText = "此文件夹仅包含隐藏项目"`；排序与图标不在脚本里做（Core 快照已按内置版顺序给出；图标由 Core 按 `target` 加载）。
- `onCommand(cmd)`：
  - `openFolder` → `dp.shell.openFolder()`，返回当前帧；
  - `settings` → 设置页帧：`title: "文件夹 · 设置"`、`icon: "settings"`、`slots: [{ slot:"topLeft", icon:"back", commandId:"back", tooltip:"返回" }]`，两个选项：
    1. 「更改文件夹路径…」(`changeFolder`，副文本显示当前路径)；
    2. 「显示隐藏文件」(`toggleHidden`，副文本显示 开/关)。
  - `toggleHidden` → 切换 `showHidden` 并 `dp.store.set("showHidden", showHidden)` 持久化到实例配置（`config\widgets\dp.folder-tray\<instanceId>.json`），立即返回更新后的设置页帧；
  - `changeFolder` → `dp.shell.pickFolder()`（由 Core 弹选择器、更新实例 `folderPath/displayName` 并保存后重载实例，立即生效）；
  - `back` → 普通帧；`refresh` 保留为返回当前帧；其它命令返回当前帧。
- 状态：`inSettings` 等仅存在于闭包；Core 在目录变化时 tick 时保持设置页/普通页选择（脚本自持）；`showHidden` 跨重启由 `dp.store` 恢复。
- 文案/图标属资源：标题图标用 Core 字形别名 `folder`（不把系统 Shell 图标打包进资源）；`assets/` 不参与渲染主链路。

### 6.3 配置与创建流程

- 实例条目：
  ```json
  {
    "id": "…", "kind": "folder-tray", "widgetId": "dp.folder-tray",
    "folderPath": "D:\\SomeFolder", "displayName": "SomeFolder",
    "form": 0, "columns": 4, "rows": 4, "x": 3203, "y": 1279,
    "visible": true
  }
  ```
- 旧 `kind:"folder"` 继续走内置实现，行为不变；「创建托盘」对话框在 `folder-tray.zip` 已加载且开关开启时创建 `kind:"folder-tray"` 实例，否则回退内置。
- 组件管理（`WidgetManager`）：左侧列出组件，支持开关与「增加托盘」（folder-tray 会先选择文件夹，每个新实例启动独立 runtime），右侧实例管理区显示实例状态、脚本 runtime 内存与脚本宿主占用并提供快速关闭 / 启动。

---

## 7. 实施阶段与验收

| 阶段 | 内容 | 主要文件 | 验收 |
| --- | --- | --- | --- |
| **P0 配置迁移** | `ConfigPaths` 拆分（AppDirectory / WidgetConfigRoot / StateDirectory）、可写探测与回退、`EnsureInitialized`、旧配置一次性迁移 | `Core/ConfigStore.cs`、`Host/Program.cs`、`Host/Widgets/ResidentHost.cs`、`DialogWindow.cs`、`ShellContextMenu.cs`、`WidgetPackages.cs` | 删除程序目录 `config.json` 后启动：从 LocalAppData 复制生成且旧文件改名；全新机器启动自动生成默认 `config.json`；原有 3 个托盘、主题、自启动设置无丢失；只读目录模拟触发回退并有日志 |
| **P1 实例会话 + 持久化** | `WidgetInstance` 按 `instanceId` 通信与 Host runtime 键迁移；`ScriptRuntime` 注入 `dp.store` 与 `init(env)`；`StorePatch` IPC 与原子写、配额；`system-resource` v1.3 | `ScriptRuntime.cs`、`ScriptHostRunner.cs`、`ScriptHostClient.cs`、`ScriptWidgetComponent.cs`、`WidgetRegistry.cs`、`ResidentHost.cs`、`WidgetIpc.cs`、`publish/widget-v3/widget.js` | §3.5 五条；`--list-widgets` 仍正常；双实例互不串状态；kill/重启恢复显隐与排序 |
| **P2 Core 能力扩展** | ABI 3；`File/Shell/FileOps` 能力位与执行器；`dp.fsData` 注入 + watcher 触发 tick；`Effects` 回传与手势门；帧字段 `Target/Action/TitleCommandId/EmptyText` 与图标 `folder`；外部模式接入图标/右键菜单/双击/拖放/标题命令 | `WidgetAbi.cs`、`WidgetModels.cs`、`WidgetIpc.cs`、`ScriptRuntime.cs`、`ScriptWidgetComponent.cs`、`WidgetWindow.cs`、`ResidentHost.cs`、`WidgetRenderer.cs`、`Program.cs`（grant 白名单） | 诊断包（开发目录或 `.zip` 包）验证：只读列表帧、`target` 条目图标加载、右键原生菜单、标题命令、越界 `ref`/非手势 open 被拒并审计、拖放移动沿用重名 `(2)`、目录变化 300 ms 内刷新 |
| **P3 folder-tray 包与切换** | 新建 `publish/widget-v3/folder-tray/`（manifest + widget.js + assets）并打包；创建对话框按开关生成 widget 实例；旧 `kind:"folder"` 保持内置 | `publish/widget-v3/folder-tray/*`、`DialogWindow.cs`、`ResidentHost.cs`、`Models.cs`（kind 说明） | 与内置版逐项回归（见下） |
| **P4 默认切换与清理** | 默认新建走 `folder-tray`；开关保留回退；确认稳定后评估内置 folder 专有代码（拖放/右键/图标路径）是否收敛进能力执行器 | 同上 | 旧配置零改动可运行；卸载/删除 widget 包时回退内置 folder 或明确提示 |

**P3 回归清单（widget 版 vs 内置版逐项对照）**：网格对齐与图标尺寸跟随、缩放/移动/吸附/互斥/工作区约束、外延工具区（8 区模型：标题/关闭/设置/滚动条，透明度按钮已取消）、滚动条与滚轮、悬停/选中、缩略图与 E_PENDING 重试及回退图标、双击打开、Shell 原生菜单（条目/背景）、拖出到桌面/另一托盘移动文件、资源管理器拖入、重名 `(2)`、目录监听刷新、空文件夹文案、主题热更新、多显示器/DPI 变化、缺失/无权限目录的占位与日志。

---

## 8. 已拍板结论（2026-12-20）

1. **Widget 配置粒度**：每实例一份 → `config\widgets\<widgetId>\<instanceId>.json`；同一包多实例各自独立 runtime 与独立文件。
2. **程序目录不可写时**：直接报错退出（`ConfigAccessException` → 入口 MessageBox + 退出码 4），不做 LocalAppData 回退。
3. **信任列表 / 缓存 / 日志**：全部放程序目录（`host.log`、`config\widgets\\...`），旧 LocalAppData 的 `config.json` 一次性迁移并改名备份；~~信任列表~~ 已在 V2.0 随签名校验一并删除。
4. **文件夹托盘切换策略**：旧 `kind:"folder"` 自动迁移为 `kind:"folder-tray", widgetId:"dp.folder-tray"`（包加载且授予 `File|Shell|FileOps` 时启动即迁移并写日志）；新建托盘优先创建 `folder-tray` 实例，包不可用时回退内置 folder；组件管理里的「增加托盘」对 folder-tray 先选择文件夹再新建实例（后续交互已补齐）。
5. **`FileOps` 纳入 v1**：拖出/拖入真实移动文件沿用 `FileMover` 重名 `(2)`，且受作用域与用户手势门约束。
6. **Core 图形规则新增（滚动整格）**：滚动偏移始终为单元格高度的整数倍（`SnapScroll(offset) = clamp(round(offset/cellH)*cellH, 0, MaxScroll)`，`MaxScroll` 亦按整格计算）；滚轮每次固定滚动一格 ±`cellH`；滚动条拖动同样吸附整格；命中测试与可见图标请求均使用取整后的偏移，保证视口内单元格完整且对齐桌面网格。

---

## 9. 实施记录（V2.0，已完成）

- **P0**：`ConfigPaths` 便携式布局 + 可写探针 + `EnsureInitialized()` + 旧配置迁移（`config.json` → 程序目录，旧文件改名 `.migrated-localappdata`；`trusted-keys.json` 迁移已在 V2.0 随信任链一并移除）；入口失败弹窗。
- **P1**：`WidgetRegistry` 增加 `PackageTemplate` + `CreateInstance`（每实例独立 `ScriptWidgetComponent` / Host runtime，键为 `instanceId`，模板为 `template:<id>`）；`ScriptRuntime` 注入 `dp.store`（get/set/remove/keys）与 `init(env)`；`StorePatch` 经 IPC 回传，Core 做配额校验（键名 ≤64、单值 ≤8KB、总量 ≤32KB）后原子写入实例 JSON；`system-resource` 升 v1.3（`loadState`/`saveState`，顺序合并保留旧相对顺序、新项按默认顺序追加）。
- **P2**：ABI 3；新增能力位 `File=1<<10`、`Shell=1<<11`、`FileOps=1<<12`；帧字段 `Target/Action/TitleCommandId/EmptyText` 与图标别名 `folder`；`ref` 严格校验为作用域一级条目名；执行类效果（`open/openFolder/pickFolder`）仅允许用户手势（`Invoke`）触发，`Tick` 侧被拒并审计；外部条目接入图标/缩略图、悬停选中、Shell 原生菜单、拖放移动、标题命令。
- **P3**：新增 `publish/widget-v3/folder-tray/`（manifest `dp.folder-tray` 1.0.0，abi 3，caps 7999，4×4，intervalMs=0）并打包为 `folder-tray.zip`（V2.0 前为 `folder-tray.dpwpkg`）；`ResidentHost.MigrateFolderTraysToWidget()` 自动迁移旧文件夹托盘；创建对话框优先创建 `folder-tray` 实例；`DialogWindow` 更改路径与 `pickFolder` 效果联动重建实例。
- **构建/测试**：`dotnet build` 0 错误 0 警告；`--host` 管道测试（load/tick/command/unload、store 往返、效果回传）通过；Node 模拟 `dp` 的 widget 脚本测试通过；隔离目录 e2e 启动 6s 验证自动迁移与实例配置生成。
- **部署验收（`E:\系统工具\DesktopPallet`，实机）**：
  - 首启：`config-migrated`、`migrate folder -> dp.folder-tray: 2 instance(s)`、3 个实例配置 `{"schemaVersion":1}` 生成、旧 LocalAppData 文件已改名 `*.migrated-localappdata`；
  - 真实 UI 操作：系统资源设置页双击隐藏 CPU → JSON 立即写入 `"enabled":{"cpu":false}`；拖动重排 → `order` 更新；杀进程重启后顺序与显隐完整恢复（截图验证）；随后恢复默认状态重新生成；
  - 文件夹托盘 `dp.folder-tray` 两个实例正常渲染（图标/缩略图/滚动条/空文案槽位），设置页（更改文件夹…/刷新/返回槽位）可用，目录内容变化自动刷新；
  - 资源：常驻进程工作集约 88 MB，Host 子进程约 19 MB（1 套 Host 服务全部 widget 实例）。

### V2.0 追加（同日）：移除组件签名与信任链

- 删除 `WidgetPackageCrypto` / `WidgetTrustStore` / `trusted-keys.json` / 信任弹框 / `entrySha256` 校验 / `--make-key` / `--trust-key` / `--allow-unsigned` 与 `DESKPALLET_ALLOW_UNSIGNED`。
- 组件包改用普通 `.zip`（`manifest.json` + 入口脚本 + 可选 `assets/`）；开发目录 `widgets/<id>/widget.js` 始终加载并支持可选 `manifest.json`。
- 安全口径：操作者自行承担放入 `widgets/` 的风险；软件层面保证组件不越过 Core/Host 接口（能力门控、作用域校验、手势门、审计日志）。
- 组件管理界面去除发布者/指纹展示，改为「版本 · 隔离 · 尺寸」。
