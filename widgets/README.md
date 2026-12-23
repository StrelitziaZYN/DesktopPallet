# widgets/ —— 外部组件目录约定

> **V2.0 已实施（2026-12-20）**：组件模型已切换为 Core / Host / Widget 三层；**说明**：本文件中的脚本规则在 V0.3.0 后已由 `docs/plugin-spec-v1.md`（声明式为主）补充，系统资源示例脚本已按 D5 删除。，第三方组件是 `manifest.json + widget.js + assets/` 的 `.zip` 脚本包（V2.0 起不做签名/信任校验），在 Host 子进程的 QuickJS 中运行、能力逐项门控，**不再使用原生 DLL 与 AppContainer 沙箱**；v2 的 C ABI 示例与沙箱实现代码已从仓库移除。现行规则以 [v3 架构文档](../docs/widget-architecture-v3.md) 与 [框架文档](../docs/widget-framework.md) 为准。

DesktopPallet 启动时会自动扫描**与本 exe 同目录**的 `widgets/` 文件夹，加载其中所有符合约定的组件。放入即生效，无需安装、无需注册到系统、无需接触源码目录。

## v3 快速上手

- 包内容：`manifest.json`（`entry: "widget.js"`、`capabilities`、`minCoreAbi` 等）+ `widget.js` + 可选 `assets/`，打包为普通 `.zip`。
- 脚本是 IIFE，返回 `{ init, onTick, onCommand }`；`onTick()` 返回 display-list 帧（title/status/items/slots），`dp` 为宿主注入的只读能力快照（`dp.sys` / `dp.theme` / `dp.metrics` / `dp.grant` / `dp.perf`；按能力授予 `dp.store` / `dp.fs` / `dp.shell` / `dp.fileOps`）。
- 基础能力 + System + Performance 合计 831；`dp.folder-tray` 额外声明 `File(1<<10) / Shell(1<<11) / FileOps(1<<12)`，能力位合计 7999，`minCoreAbi = 3`。
- **实例存储（`dp.store`）**：`get(key)` / `set(key, value)` / `remove(key)` / `keys()`，`set` 先记入 pending，帧返回时由 Core 校验配额后原子写入 `config\widgets\<widgetId>\<instanceId>.json`，下次上下文经 `init(env)`（含 `storeData`）恢复。每个实例一份文件，多实例互不干扰。
- **文件能力（`dp.fs`，需 `File` 能力）**：`dp.fs.list()` 返回作用域（实例 `folderPath`）一级条目只读快照 `{ path, entries:[{ name, ref, isDirectory }], truncated }`；帧条目用 `target: e.ref`、`action: "open"` 映射为真实文件，图标/双击/右键菜单/拖放由 Core 执行。
- **Shell / 文件操作（仅用户手势时允许，`onTick` 中调用会被拒绝并写审计日志）**：`dp.shell.openFolder()`、`dp.shell.pickFolder()`（Core 弹出更改路径对话框并重建实例）。
- 打包：`DesktopPallet.exe --pack --dir publish/widget-v3 --out <x.zip> --entry widget.js --caps 831 --min-abi 3 ...`；文件夹托盘用 `--dir publish/widget-v3/folder-tray --caps 7999 --min-abi 3`。
- 官方插件源码：`publish/widget-v3/folder-tray/widget.js`（`dp.folder-tray` 1.1.0，脚本）与 `publish/widget-v3/media-control/manifest.json`（`dp.media-control` 2.0.0，纯声明式）。系统资源示例脚本已删除；打包产物 `*.zip` 见 `publish/widget-v3/`。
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

## 运行隔离（Host 子进程 + QuickJS）

外部组件脚本运行在单一 Host 子进程（`DesktopPallet.exe --host`）的 QuickJS runtime 中，每组件独立 runtime；Core 以 Job Object 约束（单进程上限、256MB 内存、`KILL_ON_JOB_CLOSE`），并把获准能力以只读 `dp.*` 快照注入脚本。默认不联网、不直接访问文件系统；作用域、手势门与审计由 Core 侧执行。

卸载清理（删除组件实例配置与缓存目录）：

```
DesktopPallet.exe --purge-widget <id>
```

## 打包与验证

```text
# 文件夹托盘组件（脚本形态，1.1.0）
DesktopPallet.exe --pack --dir publish/widget-v3/folder-tray --out widgets/folder-tray.zip --entry widget.js --id dp.folder-tray --name "文件夹托盘" --kind folder-tray --version 1.1.0 --caps 7999 --min-abi 4 --columns 4 --rows 4 --interval 0

# 媒体控制组件（纯声明式，无脚本，manifest 驱动）
DesktopPallet.exe --pack --dir publish/widget-v3/media-control --out widgets/media-control.zip

# 验证加载
DesktopPallet.exe --list-widgets
```

`--list-widgets` 会列出发现的组件 Id、Kind、能力位、ABI 版本，并实际取一帧验证数据面；加载失败会显示具体原因（manifest 缺 id、ABI 过高、缺入口脚本等）。运行日志见 `<exeDir>\host.log`。

## 在宿主中使用

在 `<exeDir>\config\config.json`（首次启动自动生成）的 `widgets` 数组增加条目：

```json
{
  "id": "my-folder-tray",
  "kind": "folder-tray",
  "widgetId": "dp.folder-tray",
  "folderPath": "D:////SomeFolder",
  "displayName": "SomeFolder",
  "columns": 4,
  "rows": 4,
  "x": 160,
  "y": 160,
  "visible": true
}
```

`kind` 缺省或为 `"folder"` 即传统内置文件夹托盘；`"folder-tray"` + `"widgetId": "dp.folder-tray"` 为组件化文件夹托盘（旧 `folder` 条目在组件可用时启动自动迁移）；`widgetId` 对应组件 `manifest.id`（V0.3.0 起可为脚本包或纯声明式 manifest）。

## 官方插件

- `publish/widget-v3/folder-tray/widget.js`：`dp.folder-tray` 1.1.0（脚本，参考 `dp.fs.list` 只读快照、`target`/`action` 帧条目、`dp.shell` 效果与设置页槽位；路线图计划迁为声明式）。
- `publish/widget-v3/media-control/manifest.json`：`dp.media-control` 2.0.0（纯声明式，`media-control` 原语 + `zones.top.buttons` + `settings.fields`）。
- 系统资源示例脚本（`sample.system-resource`）已按路线图 D5 删除；系统指标改由声明式 `items.source=perf` 承载。
- 已退役的旧原生 DLL 组件示例（`src/DesktopPallet.Widget.Sample`）与 v2 沙箱实现代码已从仓库移除。
