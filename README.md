<p align="center">
  <img src="preview/desktop-pallet-icon.png" width="120" alt="Desktop Pallet" />
</p>

<h1 align="center">Desktop Pallet</h1>

<p align="center">把桌面文件夹平铺成对齐桌面网格的半透明托盘 —— 不用打开文件管理器，就能像在桌面上一样快速访问指定文件夹。</p>

<p align="center"><b>当前版本：V0.3.4</b> · <a href="docs/CHANGELOG.md">更新日志</a></p>

---

## 软件定位

Desktop Pallet 是面向 Windows 桌面的轻量文件夹平铺工具：选定文件夹后，将其内容按系统桌面网格原样铺开为半透明托盘，直接双击、拖拽、右键操作，不必打开文件管理器窗口。它只保存文件夹路径引用，不复制、不修改原目录内容。

托盘与桌面图标共用同一套网格尺寸与 DPI，支持多显示器、显示桌面（Win+D）常驻与主题切换；程序以 NativeAOT 单文件分发，不依赖 .NET 或 WinUI 运行时。

## 构建思路

1. **三层组件架构（Core / Host / Widget）**：`Core` 定义配置模型、布局几何与组件契约（ABI / 能力位 / DTO）；`Host` 是唯一的 NativeAOT 宿主进程，负责桌面层嵌入、渲染、输入与动作调度；组件以纯声明式 `manifest.json` 放入 `widgets/` 即生效，无脚本引擎，能力逐项门控。
2. **统一帧命令表（DisplayList）**：托盘与三类对话框（创建/更改路径、组件管理、媒体源）的可交互条目、外延按钮和滚动条，统一由 `DisplayList` 登记命中与输出绘制命令；绘制与命中坐标同源，宿主壳与插件内容共用同一条 Direct2D / DirectComposition 帧路径。
3. **托盘元素化**：托盘窗口是一张固定全屏透明画布，托盘矩形退化为画布内元素属性；拖动、缩放与吸附只改元素几何并重绘同一画布，避免 `SetWindowPos` 与画布内容分属两条 DWM 通道造成的批次错位；再用 `SetWindowRgn` 将窗口可见与命中区域限定为元素矩形，不遮挡桌面图标和右键菜单。
4. **桌面层嵌入**：托盘以 `WS_CHILD` 子窗口嵌入 `Progman`/`WorkerW`，在 Win+D 后保持可见；嵌入受完整性级别限制时自动回退置底工具窗口（详见 [配置与运行](docs/CONFIGURATION.md)）。
5. **自绘材质与原生交互**：Liquid Glass 材质由 Direct2D 自绘（基底渐变、光晕、指针跟随高光、噪点、内阴影、棱镜描边），设计令牌集中在 `Fluent2`；条目操作复用系统 Shell 菜单与原生文件夹选择器，不另造交互体系。

## 特色

- **原生桌面体验**：图标尺寸、间距与排列跟随系统实时网格和 DPI；双击或右键打开条目、拖入拖出真实移动文件、整格吸附缩放、缓动滚动、遵循系统规范的悬停提示。
- **8 区外延工具区**：宿主占用左上返回（1）、右上关闭（3）、右侧滚动条（4）、下边标题（6）、左下设置（7）；上边（2）、右下（5）、左边（8）开放给插件声明槽位。
- **声明式插件生态**：官方组件规范 v2.1，manifest 声明 `ui` 原语、`settings` 表单、`dialogs[]` 对话框、`zones` 槽位与 `texts` 文案；`--lint` 静态校验、`--pack` 打包。内置三个官方插件：文件夹托盘 `dp.folder-tray`、媒体控制 `dp.media-control`（经 GSMTC 枚举多应用媒体会话）、系统资源 `sample.system-resource`（指标排序与显隐）。
- **开箱即用**：深色 / 浅色 / 跟随系统主题、开机启动、组件管理与实例状态监控；配置随程序目录便携迁移。
- **轻量单文件**：NativeAOT 约 8.4 MiB，无第三方原生静态库，不依赖 .NET / WinUI 运行时。

## 快速开始

1. 从 [Releases](https://github.com/StrelitziaZYN/DesktopPallet/releases/latest) 下载整合包，或下载 `DesktopPallet.exe` 并将插件 zip 放入 exe 同目录 `widgets\`。
2. 运行 `DesktopPallet.exe`，通知区出现托盘图标 → **组件管理…** → **增加托盘** → 选择文件夹，桌面即出现对齐网格的托盘。
3. 托盘图标菜单提供 **组件管理…**、**开机启动**、**主题**、**退出**；托盘内支持拖动条目、拖动空白处/四边移动与整格缩放、滚轮滚动、左下设置与右上关闭。

## 文档

| 文档 | 内容 |
| ---- | ---- |
| [配置与运行](docs/CONFIGURATION.md) | 目录布局、`config.json`、插件部署、命令行参数、Win+D 常驻与完整性级别 |
| [构建指南](docs/BUILDING.md) | 环境要求、NativeAOT 构建与链接、组件打包、发布产物与项目结构 |
| [更新日志与版本规则](docs/CHANGELOG.md) | V0.1–V0.3.4 变更记录与 `V x.y.z` 命名规则 |
| [官方插件规范 v2.1](docs/plugin-spec-v1.md) | `ui` / `settings` / `dialogs[]` / `zones` / `texts` 契约 |
| [JSON Schema](docs/schema/widget-manifest.schema.json) | manifest 静态校验 |
| [迁移路线图](docs/MIGRATION_ROADMAP.md) | r1 / r2 架构演进与关键决策 |

## 许可

[MIT](LICENSE)
