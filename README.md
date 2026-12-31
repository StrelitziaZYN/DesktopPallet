<p align="center">
  <img src="preview/desktop-pallet-icon.png" width="96" alt="Desktop Pallet" />
</p>

<h1 align="center">Desktop Pallet</h1>

<p align="center">将桌面文件夹平铺成对齐系统网格的半透明托盘，不打开文件管理器即可直接访问。</p>

<p align="center"><b>V0.6.0</b> · <a href="docs/CHANGELOG.md">更新日志</a></p>

---

## 定位

Windows 桌面文件夹平铺工具：只保存路径引用，不复制或修改原目录；托盘与桌面图标共用实时网格与 DPI，Win+D 后常驻，NativeAOT 单文件（约 8.4 MiB）不依赖 .NET / WinUI 运行时。

## 构建思路

- **三层声明式架构**：`Core` 定义契约与几何，`Host` 统一承载桌面嵌入、渲染与动作调度；插件仅凭 `manifest.json` 放入 `widgets/` 即生效，无脚本引擎、能力位门控。
- **DisplayList 帧命令表**：托盘与三类对话框的命中、绘制与坐标同源，共用一条 Direct2D / DirectComposition 帧路径。
- **托盘元素化**：固定全屏透明画布 + `SetWindowRgn` 区域虚拟化，拖动/缩放只改元素几何并重绘同一画布，消除 DWM 双通道错位且不遮挡桌面图标。
- **桌面层与材质**：`WS_CHILD` 嵌入 `Progman`/`WorkerW`（Win+D 常驻）；Direct2D 自绘 Liquid Glass，条目操作复用系统 Shell 菜单与原生对话框。

## 特色

- 原生桌面交互：双击/右键打开、拖入拖出移动文件、整格吸附缩放、缓动滚动、系统规范提示。
- 8 区外延工具区：宿主占 1/3/4/6/7，插件开放 2/5/8。
- 官方插件 v2.1：`dp.folder-tray`（文件夹托盘）、`dp.media-control`（GSMTC 多应用媒体）、`sample.system-resource`、`dp.clipboard`、`dp.focus-timer`、`dp.notes`（Markdown 便签），支持 `ui`/`settings`/`dialogs[]`/`zones`/`texts` 声明与 `--lint`/`--pack`。
- 主题、开机启动、组件管理与实例监控；配置随程序目录便携迁移。

## 快速开始

从 [Releases](https://github.com/StrelitziaZYN/DesktopPallet/releases/latest) 下载整合包（或 exe + `widgets/` 插件包）→ 运行 → 通知区 **组件管理…** → **增加托盘** → 选择文件夹。

## 文档

**建议阅读顺序**：架构入口 → 当前路线 → 按需查规范。

| 文档 | 用途 | 何时读 |
| ---- | ---- | ---- |
| [AGENTS.md](AGENTS.md) | 模型/开发入口：约束、命令、最小可 lint 组件、工作流（≤4 KB） | **最先读**（AI 助手/首次贡献） |
| [llms.txt](llms.txt) | 机器可读文档索引（llms.txt 约定） | 工具索引/按需跳转 |
| [架构入口](docs/ARCHITECTURE.md) | 分层、代码导览、关键不变量、按任务找入口 | **先读**（约 6 KB） |
| [widget-evo 任务表](docs/WIDGET_EVO_PLAN.md) | 当前路线、范围收敛、EV 任务状态 | 判断需求是否在路线内；只读 §0.0–0.2、§0、§2 |
| [组件编写手册](docs/ai/authoring.md) | 声明式组件步骤、字段要点、设置/区/对话框、校验与快照；配套 [概念](docs/ai/concepts.md)、[错误码速查](docs/ai/errors-quickref.md) | 写/改组件时先看 |
| [官方插件规范 v2.1](docs/plugin-spec-v1.md) | manifest 字段、`ui`/`settings`/`dialogs[]`、lint 规则 | 写/改插件时按章节查 |
| [无头渲染](docs/HEADLESS_RENDER.md) · [快照回归](docs/SNAPSHOT_TESTING.md) | `dp render`（JSON/PNG）与 `dp test`（结构/像素基线） | 预览与回归 |
| [JSON Schema](docs/schema/widget-manifest.schema.json) | 结构约束（`$id` = `widget-manifest-v2.1.json`） | 校验字段 |
| [配置与运行](docs/CONFIGURATION.md) | 目录、`config.json`、命令行、Win+D | 部署/排障 |
| [构建指南](docs/BUILDING.md) | 构建、AOT 链接、打包 | 构建发布 |
| [更新日志与版本规则](docs/CHANGELOG.md) | 版本规则、V0.1 起历史 | 发版 |
| [结构与占用优化清单](docs/OPTIMIZATION_CHECKLIST.md) | 结构合并/清理候选、常驻占用优化项、疑似缺陷 | 准备做重构或性能优化时 |
| [迁移路线图](docs/MIGRATION_ROADMAP.md) | 历史重构记录（r1 归档） | 仅当需要回溯历史决策 |

## 许可

[MIT](LICENSE)
