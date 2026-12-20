# widgets/ —— 外部组件目录约定

> **V2.0 已实施（2026-12-20）**：组件模型已切换为 Core / Host / Widget 三层，第三方组件是 `manifest.json + widget.js + assets/` 的 `.zip` 脚本包（V2.0 起不做签名/信任校验），在 Host 子进程的 QuickJS 中运行、能力逐项门控，**不再使用原生 DLL 与 AppContainer 沙箱**。**下方「组件要求（C ABI v1）」与「隔离模型（统一 AppContainer）」两节描述的是已退役的 v2 代码，仅作历史参考，不再适用。** 现行规则以 [v3 架构文档](../docs/widget-architecture-v3.md) 与 [框架文档](../docs/widget-framework.md) 为准。

DesktopPallet 启动时会自动扫描**与本 exe 同目录**的 `widgets/` 文件夹，加载其中所有符合约定的组件。放入即生效，无需安装、无需注册到系统、无需接触源码目录。

## v3 快速上手

- 包内容：`manifest.json`（`entry: "widget.js"`、`capabilities`、`minCoreAbi` 等）+ `widget.js` + 可选 `assets/`，打包为普通 `.zip`。
- 脚本是 IIFE，返回 `{ init, onTick, onCommand }`；`onTick()` 返回 display-list 帧（title/status/items/slots），`dp` 为宿主注入的只读能力快照（`dp.sys` / `dp.theme` / `dp.metrics` / `dp.grant` / `dp.perf`；按能力授予 `dp.store` / `dp.fs` / `dp.shell` / `dp.fileOps`）。
- 基础能力 + System + Performance 合计 831；`dp.folder-tray` 额外声明 `File(1<<10) / Shell(1<<11) / FileOps(1<<12)`，能力位合计 7999，`minCoreAbi = 3`。
- **实例存储（`dp.store`）**：`get(key)` / `set(key, value)` / `remove(key)` / `keys()`，`set` 先记入 pending，帧返回时由 Core 校验配额后原子写入 `config\widgets\<widgetId>\<instanceId>.json`，下次上下文经 `init(env)`（含 `storeData`）恢复。每个实例一份文件，多实例互不干扰。
- **文件能力（`dp.fs`，需 `File` 能力）**：`dp.fs.list()` 返回作用域（实例 `folderPath`）一级条目只读快照 `{ path, entries:[{ name, ref, isDirectory }], truncated }`；帧条目用 `target: e.ref`、`action: "open"` 映射为真实文件，图标/双击/右键菜单/拖放由 Core 执行。
- **Shell / 文件操作（仅用户手势时允许，`onTick` 中调用会被拒绝并写审计日志）**：`dp.shell.openFolder()`、`dp.shell.pickFolder()`（Core 弹出更改路径对话框并重建实例）。
- 打包：`DesktopPallet.exe --pack --dir publish/widget-v3 --out <x.zip> --entry widget.js --caps 831 --min-abi 3 ...`；文件夹托盘用 `--dir publish/widget-v3/folder-tray --caps 7999 --min-abi 3`。
- 示例：`publish/widget-v3/widget.js`（系统资源 1.3.0，已在仓库跟踪）与 `publish/widget-v3/folder-tray/widget.js`（`dp.folder-tray` 1.0.0）；打包产物不入库。
- `--list-widgets` 输出隔离档位 `quickjs-vm`；`--purge-widget <id>` 删除 `config\widgets\<id>\` 与旧缓存目录，不再有 ACL 撤销。

## 目录结构

```
DesktopPallet.exe                  <- core 框架（NativeAOT 单文件）
widgets/
  <组件Id>.zip                     <- 组件包：manifest.json + widget.js + 可选 assets/
  <组件Id>/widget.js               <- 开发目录形态（可选 manifest.json），始终加载
  config/<组件Id>/<实例id>.json    <- 实例私有存储（dp.store 落盘，自动生成）
```

- **组件包 `.zip`**：普通 zip 文件，放入 `widgets/` 即加载；不做签名/信任/哈希校验，包内只需 `manifest.json`、入口脚本（默认 `widget.js`）与可选 `assets/`。
- **开发目录**：`widgets/<id>/widget.js` 始终加载（跳过 `config/`）；目录内有 `manifest.json` 时读取其 id/能力/尺寸/ABI，否则使用默认值（id=目录名、基础能力 + System）。
- core 只读取 `widgets/` 这一层与其中的 `<id>/widget.js` 子目录，不递归、不扫描其它路径。操作者放进 `widgets/` 的内容即视为自行安装并承担风险。

## 加载检查与运行期约束

加载只做必要的形式检查：

1. `manifest.id` 非空
2. `manifest.minCoreAbi <= 当前 core ABI`
3. 入口为 `.js` 脚本且存在（v2 原生 DLL 包拒绝）

安全约束由运行期提供：能力门控（manifest 显式声明 + Host 授予，默认不联网/不触达文件系统）、作用域校验（`ref` 必须精确命中实例 `folderPath` 一级条目）、手势门（`onTick` 只产帧，效果只能在用户手势命令中触发）、审计日志（`host.log` 中 `[audit]` 行）。软件层面保证组件不越过 Core/Host 提供的接口。

## 组件要求（C ABI v1）

原生 DLL 必须导出以下符号（Cdecl 调用约定）：

| 导出 | 签名 | 说明 |
| --- | --- | --- |
| `dpw_abi_version` | `int ()` | 返回 `1`，与 core ABI 版本一致 |
| `dpw_describe` | `int (char* buf, int cap)` | 写入描述 JSON，返回字节数；不足返回 `-2` |
| `dpw_init` | `int (char* ctx, int len)` | 初始化，入参为宿主上下文 JSON；`0` 成功 |
| `dpw_frame` | `int (char* buf, int cap)` | 写入一帧内容 JSON |
| `dpw_invoke` | `int (char* cmd, int len, char* out, int cap)` | 处理交互命令 |
| `dpw_config` | `int (char* cfg, int len)` | 配置热更新 |
| `dpw_shutdown` | `void ()` | 可选，释放资源 |

所有字符串为 UTF-8，缓冲区由 core 分配（避免跨模块堆所有权问题）；结构化数据用 JSON，字段可向后增补。

契约的托管真相源位于 `src/DesktopPallet.Core/Widgets/WidgetAbi.cs`、`WidgetModels.cs`、`WidgetPackages.cs`。组件可用任意语言实现（C/C++/Rust/C# NativeAOT），**不依赖 core 程序集**。

## 隔离模型（统一 AppContainer）

所有外部组件一律运行在 **AppContainer 子进程**中，`manifest.isolation` 不再有档位区分：

- 独立进程 + Job Object（内存 ≤512MB、单进程、父退出整树终止）+ 按组件专属 AppContainer SID（`DesktopPallet.<id>`）的受限令牌；
- 通过命名管道 IPC 与 core 通信，**懒启动**（首次取帧/交互才启动，未使用零占用）；组件进程不接触窗口，帧由 core 代理渲染；
- 默认无网络：仅当清单声明 `Network` 能力且宿主授予时才附加 `internetClient`；**环回（localhost）不可用**（已知限制）；
- 文件系统只放行三处：宿主 exe（读执行）、组件缓存目录（读执行）、组件数据目录 `widget-data/<id>`（仅 `LocalStorage` 能力时，修改权限）；其余一律拒绝；
- 管道与共享画布的安全描述符只授予 SYSTEM / Administrators / 当前用户 / 本组件 AppContainer SID，**组件之间互相不可见**；
- `manifest.isolation` 兼容读取历史值 `sandbox` / `strict`（等价于 `appcontainer`）；第三方包声明 `inproc` 会被宿主拒绝。

卸载清理（撤销授权 + 删除 AppContainer 档案 + 删除数据/缓存目录）：

```
DesktopPallet.exe --purge-widget <id>
```

## 打包与验证

```powershell
# 打包为 .zip 组件包
DesktopPallet.exe --pack --dir publish/widget-v3 --out widgets/system-resource.zip `
  --entry widget.js --id sample.system-resource --name "系统资源" `
  --kind system-resource --version 1.3.0 --caps 831 --min-abi 3 `
  --columns 3 --rows 3 --interval 2000

# 文件夹托盘组件
DesktopPallet.exe --pack --dir publish/widget-v3/folder-tray --out widgets/folder-tray.zip `
  --entry widget.js --id dp.folder-tray --name "文件夹托盘" `
  --kind folder-tray --version 1.0.0 --caps 7999 --min-abi 3 --columns 4 --rows 4 --interval 0

# 验证加载
DesktopPallet.exe --list-widgets
```

`--list-widgets` 会列出发现的组件 Id、Kind、能力位、ABI 版本，并实际取一帧验证数据面；加载失败会显示具体原因（manifest 缺 id、ABI 过高、缺入口脚本等）。运行日志见 `<exeDir>\host.log`。

## 在宿主中使用

在 `<exeDir>\config\config.json`（首次启动自动生成）的 `widgets` 数组增加条目：

```json
{
  "id": "my-system-resource",
  "kind": "system-resource",
  "widgetId": "sample.system-resource",
  "folderPath": "",
  "displayName": "系统资源",
  "form": 0,
  "columns": 3,
  "rows": 3,
  "x": 160,
  "y": 160,
  "visible": true,
  "backgroundOpacity": 0.8
}
```

`kind` 缺省或为 `"folder"` 即传统内置文件夹托盘；`"folder-tray"` + `"widgetId": "dp.folder-tray"` 为组件化文件夹托盘（旧 `folder` 条目在组件可用时启动自动迁移）；`widgetId` 对应组件 `manifest.id`（v3 脚本包，不再使用 `dpw_describe`）。

## 内置示例

- `publish/widget-v3/widget.js`：`sample.system-resource`（系统资源 1.3.0，参考 `dp.store` / `dp.perf` 用法）。
- `publish/widget-v3/folder-tray/widget.js`：`dp.folder-tray` 1.0.0（参考 `dp.fs.list` 只读快照、`target`/`action` 帧条目、`dp.shell` 效果与设置页槽位）。
- 旧 `src/DesktopPallet.Widget.Sample` 为已退役的原生 DLL 组件，仅作历史参考。
