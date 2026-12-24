# widgets/ —— 外部组件目录约定

> **规范 v2.1（纯声明式）**：V0.3.0 后组件一律为声明式 `manifest.json`（`ui` 必填、`entry` 必须为空）；QuickJS 脚本引擎、`--host` 子进程与 `entry: "widget.js"` 入口已从代码、构建与仓库中彻底移除，不再加载旧脚本包。v2.1 只增不改：可选 `dialogs[]`（格 + 元素双层声明）与 `showDialogSpec`，未声明时行为不变。现行规则以 [官方插件规范](../docs/plugin-spec-v1.md)（v2.1）、[JSON Schema](../docs/schema/widget-manifest.schema.json) 与 [迁移路线图](../docs/MIGRATION_ROADMAP.md) 为准；v3 脚本架构文档仅作历史参考。

DesktopPallet 启动时会自动扫描**与本 exe 同目录**的 `widgets/` 文件夹，加载其中所有符合约定的组件。放入即生效，无需安装、无需注册到系统、无需接触源码目录；不做签名/信任校验，`widgets/` 目录即授权。

## v2 快速上手

- 包内容：`manifest.json`（`id`、`version`、`entry: ""`、`minCoreAbi`、`capabilities`、`columns/rows`、`ui`、可选 `settings` / `zones`），打包为普通 `.zip`。不需要也不允许任何脚本文件。
- 数据由宿主提供：`ui.primitives[].type=items` 的 `source` 可选 `fs`（实例文件夹一级内容）/ `perf`（系统指标）/ `media`（GSMTC 媒体会话）/ `static`（内联条目）；`value` / `progress` 读 `field`（如 `cpuPercent`、`memory.usedPercent`）。
- 能力位显式声明（见规范 §6）：基础能力 + System + Performance = 831；`dp.folder-tray` 另含 `File` / `Shell` / `FileOps` = 7223；`dp.media-control` 含 `Media` = 8247；`sample.system-resource` = 831。
- 实例存储：`config\widgets\<widgetId>\<instanceId>.json`，由宿主声明式引擎按 `settings.fields[].key` 读写；`items.fs` 的 `hiddenField`、`items.perf` 的 `orderField` / `enabledField`、`settings.fields[].type="perfItems"` 都直接映射为其中的 JSON 键。
- 打包：`DesktopPallet.exe --pack --dir <插件目录> --out <x.zip>`（`--dir` 须含 `manifest.json`，打包前自动 lint；`--entry` 已移除，其它 `--id/--name/...` 覆盖参数可省略，以清单为准）。
- `--list-widgets` 输出隔离档位统一为 `declarative-host`（宿主进程内声明式引擎），并实际取一帧验证数据面；`--purge-widget <id>` 删除 `config\widgets\<id>\` 与旧缓存目录，不再有 ACL 撤销。

## 目录结构

```
DesktopPallet.exe                  <- core 框架（NativeAOT 单文件）
widgets/
  <组件Id>.zip                     <- 组件包：仅 manifest.json
  <组件Id>/manifest.json           <- 开发目录形态（直接读取该清单）
  config/<组件Id>/<实例id>.json    <- 实例私有存储（自动生成）
```

- **组件包 `.zip`**：普通 zip 文件，放入 `widgets/` 即加载；不做签名/信任/哈希校验，包内只需 `manifest.json`（目录中的其它文件在 `--pack` 时被忽略）。
- **开发目录**：`widgets/<id>/manifest.json` 直接加载（跳过 `config/`）；缺少 `manifest.json` 的目录会被拒绝并提示「本版本核心不支持脚本入口（仅支持声明式插件的 manifest.json 目录）」。
- core 只读取 `widgets/` 这一层与其中的 `<id>/manifest.json` 子目录，不递归、不扫描其它路径。操作者放进 `widgets/` 的内容即视为自行安装并承担风险。

## 加载检查与运行期约束

加载与 `--lint` 共用 `WidgetSpecLinter` 同一套规则：

1. `manifest.id` 非空且格式合法；`name` / `version` 合法；`minCoreAbi ∈ [1, 4]`；`capabilities` 不含未定义位。
2. `entry` 必须为空（非空即拒绝旧脚本包）；`ui` 必须声明且 `ui.primitives` 非空。
3. 原语 / 数据源 / 设置项与能力位联动校验（如 `source=perf` 需 `Performance`、`source=fs` 需 `File`、`type=perfItems` 需 `Performance` 且声明 `orderField` + `enabledField`）。

运行期约束由宿主提供：能力位门控（未声明的数据源在 lint 与加载期即拒绝）、作用域校验（`items.fs` 只枚举实例 `folderPath` 一级内容）、手势门（Shell 动作仅用户手势触发）、审计日志（`host.log` 中 `[audit]` 行）。组件不携带可执行代码，不存在脚本运行时隔离问题。

卸载清理（删除组件实例配置与缓存目录）：

```
DesktopPallet.exe --purge-widget <id>
```

## 打包与验证

```text
# 三个官方组件均为纯声明式：仅读取各目录下的 manifest.json
DesktopPallet.exe --pack --dir publish/widget-v3/folder-tray    --out widgets/folder-tray.zip
DesktopPallet.exe --pack --dir publish/widget-v3/media-control  --out widgets/media-control.zip
DesktopPallet.exe --pack --dir publish/widget-v3/system-resource --out widgets/system-resource.zip

# 校验清单 / 验证加载
DesktopPallet.exe --lint publish/widget-v3/system-resource/manifest.json
DesktopPallet.exe --list-widgets
```

`--list-widgets` 会列出发现的组件 Id、Kind、能力位、ABI 版本与隔离档位，并实际取一帧验证数据面；加载失败会显示具体原因（manifest 缺 id、ABI 过高、entry 非空等）。运行日志见 `<exeDir>\host.log`。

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

`kind` 缺省或为 `"folder"` 即传统内置文件夹托盘；`"folder-tray"` + `"widgetId": "dp.folder-tray"` 为组件化文件夹托盘（旧 `folder` 条目在组件可用时启动自动迁移）；`widgetId` 对应组件 `manifest.id`（V0.3.0 起一律为声明式 manifest）。

## 官方插件

- `publish/widget-v3/folder-tray/manifest.json`：`dp.folder-tray` 1.2.0（纯声明式，`items.source=fs` + `hiddenField` + `settings.fields`：`folderPath` / `showHidden`）。
- `publish/widget-v3/media-control/manifest.json`：`dp.media-control` 2.0.0（纯声明式，`media-control` 原语 + `zones.top.buttons` + `settings.fields`）。
- `publish/widget-v3/system-resource/manifest.json`：`sample.system-resource` 1.4.0（纯声明式，`items.source=perf` + `orderField`/`enabledField` + `settings.fields[].type="perfItems"`；1.3.0 QuickJS 脚本版已移除，实例存储格式兼容）。
- 已退役的旧原生 DLL 组件示例（`src/DesktopPallet.Widget.Sample`）、v2 沙箱实现与 v3 QuickJS 脚本宿主均已从仓库移除。
