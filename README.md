<p align="center">
  <img src="preview/desktop-pallet-icon.png" width="120" alt="Desktop Pallet" />
</p>

<h1 align="center">Desktop Pallet</h1>

<p align="center">把桌面文件夹平铺成对齐桌面网格的半透明托盘 —— 不用打开文件管理器，就能像在桌面上一样快速访问指定文件夹。</p>

<p align="center"><b>当前版本：V3.0（WinUI 3 版）</b></p>

---

## 特性

- **WinUI 3 界面**：托盘、组件实例视图、组件管理、路径对话框与通知区菜单全部 XAML 化；遵循 WinUI 3 材质标准 —— 托盘用桌面亚克力（`DesktopAcrylicController`）、组件管理与设置用 Mica、对话框用桌面亚克力、托盘图标菜单用 `MenuFlyout`；Windows 10 / 不支持材质的环境自动回退纯色。
- **标准顶层窗口**：无边框、置底、不抢焦点；不再嵌入 WorkerW 子窗口、不再使用逐像素分层透明；Win+D「显示桌面」时托盘保持可见。
- **桌面托盘**：内容按桌面网格平铺（图标尺寸、间距、排列跟随系统实时桌面网格与 DPI）；只保存路径引用，不修改原文件夹。
- **原生交互**：真实 Shell 图标/缩略图、文件夹优先 + 自然排序、双击打开、条目与背景的原生 Shell 右键菜单、拖入/拖出/托盘间拖动真实移动文件、拖动移动与四边整格缩放（平滑吸附）、滚轮整格滚动 + 180 ms 缓动动画 + 自绘滚动条、标准 ToolTip 锚定条目、拖动时清空悬停。
- **外延工具区**：底部居中标题（打开文件夹）、左下设置/更改路径、右上关闭、左上槽位按钮；返回/关闭与底部按钮左右边缘对齐；无操作效果的位置不显示悬停反馈、不响应点击。
- **互斥与边界**：托盘互斥显示、不越出工作区；多显示器 / 高 DPI（Per-Monitor V2）自动适配。
- **主题与开机启动**：深色 / 浅色 / 跟随系统；通知区托盘菜单一键开关开机启动。
- **轻量便携**：核心交付为 **NativeAOT 目录版**（`DesktopPallet.exe` 约 9.3 MB + Windows App SDK 运行库同目录，解压后约 129 MB），插件按需增删；不依赖系统安装的 .NET / WinUI 运行时，也无首次启动自解压开销；可按需自行构建官方 WinUI 3 单文件版。
- **三层组件框架（Core / Host / Widget）**：`widgets/` 下的 `.zip` 脚本包（`manifest.json` + `widget.js`）或开发目录放入即生效，不做签名/信任校验（`widgets/` 目录即授权）；QuickJS 子进程运行脚本、帧协议 ABI 3、能力逐项门控、`dp.store` 每实例持久化；脚本帧由 XAML 控件渲染而不是自绘。随附「文件夹托盘」`dp.folder-tray` 与「系统资源」组件（V1.3）。
- **组件管理**：左栏组件开关 + 「增加托盘」，右栏实例管理（名称、详情、资源、状态、关闭/启动），1 s 定时刷新；Mica 材质。

**与 V2.0 的差异**：界面由自绘 D2D/SwapCanvas 迁移到 WinUI 3 XAML，材质按 WinUI 3 标准处理；因此**取消透明度滑杆与相关设置**，Core 配置中的 `backgroundOpacity` 字段已删除；透明度由系统材质与主题决定。`src/DesktopPallet.Host`（V2.0 的 NativeAOT + 原生 Win32 宿主）源码保留作对照与回退，不再参与 V3.0 发布。

## 下载

从 [Releases](https://github.com/StrelitziaZYN/DesktopPallet/releases/latest) 下载 `DesktopPallet-V3.0-win-x64-aot.zip`（Windows 10 / 11 x64），**整包解压到任意目录**，运行其中的 `DesktopPallet.exe`；运行库 DLL 与 `.pri` 资源必须与 exe 保持在同一目录，不要只拷 exe。把同页的 `system-resource.zip`、`folder-tray.zip` 放进 exe 同目录的 `widgets\` 即可启用「系统资源」与「文件夹托盘」组件（首次启动自动创建 `config\` 目录）。核心程序与组件包互相独立，可按需增删。

当前 Release 的核心交付为 **NativeAOT 目录版**：exe 由 ILCompiler 编译为本机代码并静态链接 QuickJS，无 JIT、无首次启动自解压，换取更低的运行时开销与更快冷启动。.NET 10 的单文件 bundler 与 `PublishAot` 互斥，官方单文件不作为默认交付，需要时可按下方命令自行构建。

## 使用

1. 运行 `DesktopPallet.exe`，任务栏通知区出现托盘图标。
2. 单击或右键托盘图标 → **组件管理…** → 在组件（如「文件夹托盘」）上点 **增加托盘** → 选择文件夹 → 桌面上出现新的托盘实例。
3. 托盘操作：
   - 双击条目 / 右键 → 打开（系统原生菜单）；拖动条目 → 移动到其它托盘或桌面；拖动空白处 / 四边 → 移动 / 整格缩放。
   - 底部标题、左下设置（或更改路径）、左上槽位、右上关闭；滚轮整格滚动（带缓动动画）或拖动右侧滚动条。
4. 托盘图标菜单：**组件管理…**、**开机启动**、**主题**（深色 / 浅色 / 跟随系统）、**退出**。

## 配置

所有配置位于**程序所在目录**（或 `DESKTOPPALLET_HOME`）的 `config` 文件夹内，首次启动自动生成；整个目录拷走即可迁移：

```
<exeDir>\
  DesktopPallet.exe                  NativeAOT 本机代码主程序
  *.dll / *.pri / *.winmd           Windows App SDK 运行库（须与 exe 同目录）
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
      "visible": true
    }
  ]
}
```

## 构建

需要 Windows 10/11 x64、.NET 10 SDK、Windows App SDK 2.7.2、Visual Studio 2022 Build Tools（MSVC + Windows SDK）。QuickJS-ng 先按 `widgets/README.md` 编译：`build-dll/quickjs.dll`（开发/单文件发布用）与 `build/quickjs.lib`（NativeAOT 静态链接用）。

```powershell
# 默认交付：NativeAOT 目录版（exe + WinAppSDK 运行库同目录）
dotnet publish src/DesktopPallet.WinUI/DesktopPallet.WinUI.csproj -c Release -r win-x64 -o dist

# 可选：官方 WinUI 3 单文件（与 NativeAOT 互斥，首次启动自解压到 %TEMP%\.net）
dotnet publish src/DesktopPallet.WinUI/DesktopPallet.WinUI.csproj -c Release -r win-x64 -p:PublishAot=false -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o dist-single
```

NativeAOT 发布需要 MSVC 工具链在 PATH/LIB/INCLUDE 中。发布属性：Release 下 `PublishAot=true`、`PublishSingleFile=false`（默认交付）、`WindowsAppSDKSelfContained` / `SelfContained` / `WindowsPackageType=None` / `EnableMsixTooling`（Release）/ `IncludeAllContentForSelfExtract`；`IsAotCompatible=true`，XAML 自定义面板需标 `partial` 以兼容 CsWinRT 裁剪。Release 资产由 AOT 目录版排除 `*.pdb` 后打包为 zip，另附 `folder-tray.zip` 与 `system-resource.zip`。

## 命令行

| 参数 | 说明 |
| --- | --- |
| （无参数） / `--resident` | 常驻宿主（托盘图标 + 所有托盘窗口） |
| `--host <pipeName>` | 内部模式：作为 QuickJS 脚本宿主子进程运行 |
| `--change-path <id>` / `--create-tray` | 打开「更改路径」/「创建托盘」对话框（独立窗口，保存后通知或拉起常驻宿主） |
| `--list-widgets` / `--purge-widget <id>` | 列出已加载组件 / 清理组件实例配置 |
| `--pack --dir <dir> --out <x.zip> [--entry --id --name --kind --version --caps --columns --rows --interval --min-abi]` | 打包组件为 `.zip` |
| `--launch <exe>` / `--open <target>` | 启动助手（诊断）/ 打开目标 |
| `--desktop-toggle` | 诊断用：模拟 Win+D 显示桌面切换 |

## 验证

```bash
python verification/verify.py                          # winapp run + winapp ui (UIA) 断言
python verification/verify.py --exe <DesktopPallet.exe>
```

以 WinApp CLI 的 `winapp run` / `winapp ui` 为主，控件使用稳定 `AutomationId`，UIA 覆盖不到的真实鼠标输入用 `verification/mouse.py` 补测；测试在临时 `DESKTOPPALLET_HOME` 中隔离，不向产品注入测试代码。详见 `verification/README.md`。

## 项目结构

```
src/DesktopPallet.Core/      配置模型、布局几何、组件契约（ABI/能力/DTO）
src/DesktopPallet.WinUI/     V3.0 宿主：WinUI 3 XAML 界面 + 组件框架/Interop/Win32 共享源码
src/DesktopPallet.Host/      V2.0 NativeAOT + D2D 宿主（保留对照，不参与 V3.0 发布）
widgets/                     组件包说明（见 widgets/README.md）
publish/widget-v3/           系统资源与 folder-tray 组件包源码/产物
verification/                WinApp CLI + UIA 回归验证脚本
vendor/quickjs-ng/           QuickJS-ng 源码
docs/                        架构、框架与组件设计文档
```

## 更新日志

### V3.0（2026-12-20）

- 界面整体迁移到 WinUI 3 / Windows App SDK：托盘、脚本组件实例视图、组件管理、路径对话框、托盘图标菜单全部 XAML 化；`DesktopPallet.WinUI` 单进程宿主替代 Host 的 UI 层，Core 契约保持不变。
- 材质按 WinUI 3 标准处理：托盘桌面亚克力控制器（非激活窗口仍呈现亚克力）、组件管理 Mica、路径对话框桌面亚克力、菜单 `MenuFlyout`；Windows 10 纯色回退；取消透明度滑杆与 `backgroundOpacity` 配置字段。
- 顶层无边框置底窗口取代 WorkerW 子窗口嵌入与逐像素透明；单独处理 Win+D 显示桌面例外，托盘不被最小化。
- 保留完整交互与脚本组件框架：Shell 图标/缩略图、原生右键菜单、拖放、四边整格缩放、整格滚动与缓动、互斥、多显示器/DPI；QuickJS 帧协议 → XAML 渲染，能力门控与 `dp.store` 不变，V2.0 组件包直接兼容。
- 新增 `verification/` 回归脚本（`winapp run` + `winapp ui` UIA 断言 + 真实鼠标补测），支持临时 HOME 隔离。
- 交付形态改为 **NativeAOT 目录版**（exe + Windows App SDK 运行库同目录），Release 以单个 zip 分发；官方单文件降级为可选构建。

### V2.0（2026-12-20）

- 三层组件架构（Core / Host / Widget）落地：QuickJS-ng 脚本组件、`.zip` 组件包、能力位逐项门控、`dp.store` 每实例持久化；「系统资源」组件 V1.3；新增 `dp.folder-tray` 组件，旧文件夹托盘自动迁移。
- 配置统一至程序目录 `config\`，自动迁移旧布局；`host.log` 留在根层。
- 组件管理升级：组件开关、「增加托盘」、实例管理区；通知区托盘菜单将「创建托盘」与「组件管理」合并。
- Core 图形规则：滚动整格 + 180 ms 缓动动画；tooltip 位于光标正上方 10×缩放；无效果位置不做交互；去除条目选中框；透明度图标与设置图标等大；返回/关闭与底部按钮对齐。
- 修复双击 / 右键菜单无法打开 exe、xlsx 等文件（ShellExecute / 菜单命令 owner 由托盘窗口改为空）。

### V1.0

- 首个公开版本。

## 许可

[MIT](LICENSE)
