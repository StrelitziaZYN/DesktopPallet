# 组件包目录与开发入口（规范 v2.5）

> 开发入口：[AGENTS.md](../AGENTS.md)（最小组件与命令）、[组件编写手册](../docs/ai/authoring.md)、[概念速览](../docs/ai/concepts.md)。
> 现行规范：[官方插件规范](../docs/plugin-spec-v1.md)（语义）、[JSON Schema](../docs/schema/widget-manifest.schema.json)（结构唯一真相源）、[字段速查](../docs/spec-fields.md)（生成）、[错误码目录](../docs/errors.md)（生成）。
> 规范「只增不改」；`capabilities` 仅作组件管理的能力预览，不做运行时门控；不做签名/审计/consent，组件目录即授权。

## 目录布局（便携三分类）

```
<Root>/DesktopPallet.exe
<Root>/widget/packages/            <- 组件包：<id>.zip 或开发目录 <id>/manifest.json
<Root>/widget/providers/           <- provider-host.exe 与 native provider 解包目录
<Root>/config/                     <- config.json、实例设置、widget-data、widget-cache
```

`<Root>` 默认为程序目录，可用环境变量 `DESKTOPPALLET_HOME` 重定向（沙箱/测试用）。旧布局（根目录 `widgets/`、`providers/`、`config.json`）首次启动自动迁移。便携迁移只需拷整个目录。

## 三种载体（`manifest.provider`，省略即 declarative）

| kind | 包内容 | 适合 |
| ---- | ---- | ---- |
| `declarative`（或省略） | 仅 `manifest.json` | 通用原语可表达的纯声明组件 |
| `module` | `manifest.json` + 模块文件（`file`，由共享底座 `provider-host.exe --module <id>` 承载） | 官方/内置能力模块，可声明 `minRuntimeVersion` |
| `native` | `manifest.json` + 自带 `provider.exe`（`file`，任意语言实现管道协议） | 第三方带逻辑组件，零框架锁定 |

`script` 为预留形态：通过 lint，运行时明确拒绝（不回落 declarative）。第三方最小路径：先写纯声明 manifest；不够时再选 `native`（不依赖任何 DesktopPallet 源码）。

## 命令行（独立 CLI `dp`）

```
dp lint <manifest.json | 目录 | .zip> [--json]     # 结构化校验，错误码见 docs/errors.md
dp pack --dir <目录> --out <x.zip> [--json]        # 打包（先 lint；同输入 zip 字节一致）
dp version
```

`--json` 输出统一信封 `{ schemaVersion, ok, command, subject, issues[], data{} }`，人类文本写 stderr；退出码 `0` 成功 / `1` 校验失败 / `2` 用法错误 / `4` 环境错误。宿主 `DesktopPallet.exe --lint / --pack / --list-widgets / --purge-widget` 保留等价旧入口。

## 加载与运行期约束

- 校验：`dp lint` 与宿主加载期共用 `WidgetSpecLinter`（`Core/Widgets/WidgetSpecLinter.cs`）同一套规则，错误以 `DPxxx` 编号。
- 作用域：`items.fs` 只枚举实例 `folderPath` 一级内容；`shell.open:` 目标仅允许 https?://、ms-settings:、explorer.exe 或已存在的绝对路径。
- 隔离：`native` / `module` 组件每实例一进程，保留 Job Object 与看门狗；`native` 解包到 `widget/providers/<id>/`。
- 卸载清理：`DesktopPallet.exe --purge-widget <id>`（删除 `config/widgets/<id>/`、`widget-data/<id>/`、`widget-cache/<id>-*`）；`dp remove` 随 M2 提供。

## 在 `config/config.json` 中挂载实例

首次启动自动生成；在 `widgets` 数组增加条目：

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

`kind` 缺省或 `"folder"` 为传统内置文件夹托盘；`"folder-tray"` + `"widgetId": "dp.folder-tray"` 为组件化文件夹托盘（旧 `folder` 条目在组件可用时自动迁移）；`widgetId` 对应 `manifest.id`。实例设置存于 `config/widgets/<widgetId>/<instanceId>.json`，组件持久化数据/缓存分别在 `config/widget-data/` 与 `config/widget-cache/`。

## 官方插件（`publish/widget-v3/`）

| 插件 | 版本 | 载体 | 说明 |
| ---- | ---- | ---- | ---- |
| `dp.folder-tray` | 1.3.0 | module | 文件夹托盘（fs 投影） |
| `dp.media-control` | 2.1.0 | module | GSMTC 媒体控制 |
| `sample.system-resource` | 1.5.0 | module | 系统指标 |
| `dp.clipboard` | 1.0.0 | module | 剪贴板列表 |
| `dp.focus-timer` | 1.0.0 | module | 番茄钟 |
| `dp.notes` | 1.2.0 | module | Markdown 便签 |
| `dp.shiji` | 1.0.0 | module | 时记倒计时（Markdown 表格持久化） |

第三方自定义组件放 `widget/packages/`；`publish/widget-v4-templates/` 为模板源目录，不参与构建。

## 开发文档

- 写组件：先读 `docs/plugin-spec-v1.md` §3–§5；字段查 `docs/spec-fields.md`；报错查 `docs/errors.md`。
- 路线与任务：`docs/FRAMEWORK_RESEARCH.md`（平台定位）、`docs/AI_DEV_LOOP_ROUTE.md`（AI 开发闭环 D1/D2）。
