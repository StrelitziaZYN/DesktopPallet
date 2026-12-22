<p align="center">
  <img src="preview/desktop-pallet-icon.png" width="120" alt="Desktop Pallet" />
</p>

<h1 align="center">Desktop Pallet</h1>

<p align="center">把桌面文件夹平铺成对齐桌面网格的半透明托盘 —— 不用打开文件管理器，就能像在桌面上一样快速访问指定文件夹。</p>

<p align="center"><b>当前版本：V0.2.0</b></p>

---

## 特性

- **桌面托盘**：选定文件夹后，其内容按桌面网格平铺（图标尺寸、间距、排列跟随系统实时桌面网格与 DPI）；只保存路径引用，不修改原文件夹。
- **原生交互**：双击/右键系统菜单打开条目、拖出或拖入真实移动文件、拖动移动与整格缩放（平滑吸附）、滚动整格 + 缓动动画、悬停提示位于光标正上方。
- **外延工具区**：底部居中标题（打开文件夹）、左下设置/更改路径、右下透明度（默认 80%，滑杆 20%–100%）、右上关闭；返回/关闭与底部按钮左右边缘严格对齐。
- **互斥与边界**：托盘互斥显示、不越出工作区；多显示器 / 高 DPI（Per-Monitor V2）自动适配。
- **原生 Win32 对话框与 Shell 菜单**：系统文件夹选择器；条目右键为完整 Windows 资源管理器菜单，空白处为文件夹背景菜单。
- **主题与开机启动**：深色 / 浅色 / 跟随系统；通知区托盘菜单一键开关开机启动。
- **轻量单文件**：NativeAOT 编译（约 7 MB exe），不依赖 .NET / WinUI 运行时。
- **三层组件框架（Core / Host / Widget）**：`widgets/` 下的 `.zip` 脚本包（`manifest.json` + `widget.js`）或开发目录放入即生效，不做签名/信任校验（`widgets/` 目录即授权）；Host 子进程运行 QuickJS 脚本，能力逐项门控。内置「系统资源」组件（V1.3）与文件夹托盘组件 `dp.folder-tray`。
- **组件管理**：每个组件可开关、可「增加托盘」（每次新增并启动一个独立实例）；右侧实例管理显示状态、内存与占用资源，支持快速关闭 / 启动。

## 下载

从 [Releases](https://github.com/StrelitziaZYN/DesktopPallet/releases/latest) 下载 `DesktopPallet.exe`（Windows 10 / 11 x64）。将同页的 `system-resource.zip`、`folder-tray.zip` 放入 exe 同目录 `widgets\` 文件夹即可启用「系统资源」与「文件夹托盘」组件（首次启动会自动创建 `config\` 目录）。

## 使用

1. 运行 `DesktopPallet.exe`，任务栏通知区出现托盘图标。
2. 单击或右键托盘图标 → **组件管理…** → 在组件（如「文件夹托盘」）上点 **增加托盘** → 选择文件夹 → 桌面上出现新的托盘实例。
3. 托盘操作：
   - 双击条目 / 右键 → 打开（系统原生菜单）；拖动条目 → 移动到其它托盘；拖动空白处 / 四边 → 移动 / 整格缩放。
   - 底部标题、左下设置、右下透明度、右上关闭；滚轮整格滚动（带缓动动画）或拖动右侧滚动条。
   - 无操作效果的位置（如没有命令的组件标题/展示项）不显示悬停反馈、不响应点击。
4. 托盘图标菜单：**组件管理…**、**开机启动**、**主题**（深色 / 浅色 / 跟随系统）、**退出**。

## 配置

所有配置位于**程序所在目录**（或 `DESKTOPPALLET_HOME`）的 `config` 文件夹内，首次启动自动生成；整个目录拷走即可迁移：

```
<exeDir>\
  DesktopPallet.exe
  host.log                           运行与审计日志
  config\
    config.json                      托盘实例、几何、主题、开机启动
    widgets\<widgetId>\<instanceId>.json   组件实例私有存储（dp.store）
  widgets\
    *.zip                            组件包（manifest.json + widget.js + 可选 assets/）
```

- 旧版 `<exeDir>\config.json`、`<exeDir>\widgets\config\...` 与 `%LOCALAPPDATA%\DesktopPallet\config.json` 首次启动自动迁移并改名留底。
- 程序目录不可写时弹窗报错并退出；`config\config.json` 修改后自动热更新。

```jsonc
{
  "schemaVersion": 2,
  "startWithWindows": true,
  "themeMode": "system",         // system | dark | light
  "widgets": [
    {
      "id": "…",                 // 32 位十六进制
      "kind": "folder-tray",     // folder-tray | system-resource | folder（旧内置）
      "widgetId": "dp.folder-tray",
      "folderPath": "D:\\SomeFolder",
      "displayName": "SomeFolder",
      "columns": 3, "rows": 4,
      "x": 515, "y": 691,
      "visible": true,
      "backgroundOpacity": 0.8
    }
  ]
}
```

## 构建

需要 Windows 10/11 x64、.NET 8 SDK、Visual Studio 2022 Build Tools（MSVC + Windows SDK）。QuickJS-ng 静态库先按 `widgets/README.md` 编译一次到 `vendor/quickjs-ng/build/quickjs.lib`。

```powershell
dotnet publish src/DesktopPallet.Host/DesktopPallet.Host.csproj -c Release -r win-x64 -p:PublishAot=true -p:IlcUseEnvironmentalTools=true -o dist
```

## 命令行

| 参数 | 说明 |
| --- | --- |
| （无参数） / `--resident` | 常驻宿主（托盘图标 + 所有托盘窗口） |
| `--change-path <id>` | 打开指定托盘的“更改路径”对话框 |
| `--list-widgets` / `--purge-widget <id>` | 列出已加载组件 / 清理组件实例配置 |
| `--pack --dir <dir> --out <x.zip> [--id --name --kind --version --caps --columns --rows --interval --min-abi]` | 打包组件为 `.zip` |
| `--probe` / `--screenshot <bmp>` | 诊断与截图（开发用） |

## 项目结构

```
src/DesktopPallet.Core/      配置模型、布局几何、组件契约（ABI/能力/DTO）
src/DesktopPallet.Host/      NativeAOT 宿主：Framework / Interop / Native / Rendering / Widgets / Probe
widgets/                     组件包目录（见 widgets/README.md）
publish/widget-v3/           系统资源与 folder-tray 组件脚本源码
vendor/quickjs-ng/           QuickJS-ng 源码
docs/                        架构、框架与组件设计文档
```

## 版本命名规则

版本号采用 `V x.y.z`（SemVer 三段，与 git tag 一致）：

| 位 | 含义 | 触发场景 |
| -- | ---- | -------- |
| `x` | 大版本号 | 产品逻辑变动 |
| `y` | 小版本号 | 架构更新、接口和能力更新 |
| `z` | patch | UI 小改动、修复问题 |

- 标题不写版本号，版本交给 tag；历史 tag 不改写，产品展示名与 tag 解耦。
- `main` 当前为 `V0.2.0`；`rebuild-r1` 分支为 `V0.3.0`（架构与能力更新，由 `V0.2.0` 递增 y）。

## 更新日志

### V0.2.0（2026-12-20）

- 三层组件架构（Core / Host / Widget）落地：QuickJS-ng 脚本组件、`.zip` 组件包、能力位逐项门控、`dp.store` 每实例持久化；「系统资源」组件 V1.3；新增 `dp.folder-tray` 组件，旧文件夹托盘自动迁移。
- 配置统一至程序目录 `config\`，自动迁移旧布局；`host.log` 留在根层。
- 组件管理升级：组件开关、「增加托盘」、实例管理区（状态 / 内存 / 快速关闭与启动）；通知区托盘菜单将「创建托盘」与「组件管理」合并。
- Core 图形规则：滚动整格 + 180 ms 缓动动画；tooltip 位于光标正上方 10×缩放；无效果位置不做交互；去除条目选中框；透明度图标与设置图标等大；返回/关闭与底部按钮对齐。
- 修复双击 / 右键菜单无法打开 exe、xlsx 等文件（ShellExecute / 菜单命令 owner 由托盘窗口改为空）。

### V0.1

- 首个公开版本。

## 许可

[MIT](LICENSE)
