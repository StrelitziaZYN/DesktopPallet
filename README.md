<p align="center">
  <img src="preview/desktop-pallet-icon.png" width="120" alt="Desktop Pallet" />
</p>

<h1 align="center">Desktop Pallet</h1>

<p align="center">把桌面文件夹平铺成对齐桌面网格的半透明托盘 —— 不用打开文件管理器，就能像在桌面上一样快速访问指定文件夹。</p>

<p align="center"><b>当前版本：V2.0</b></p>

---

## 特性

- **所见即所得的桌面托盘**：选定一个文件夹后，它的内容就像桌面图标一样平铺在托盘里；图标尺寸、间距、排列跟随当前系统桌面网格与 DPI。
- **非破坏性**：只保存文件夹路径引用，不移动、不复制、不修改原文件夹。
- **网格严格对齐**：桌面图标逻辑尺寸、间距与原点都以实时桌面视图 `IFolderView2::GetViewModeAndIconSize / GetSpacing` 为准（再乘显示器 DPI 得到实际显示像素），托盘按整格显示，拖动/缩放松手后吸附到桌面网格。右键“视图 → 大/中/小图标”或 Ctrl+滚轮调整时 Explorer 只更新内存中的视图状态（注册表 `Bags\1\Desktop\IconSize` 通常要到注销后才写回），因此运行期轮询实时视图签名，图标大小/间距变化后自动重建托盘；注册表 `IconSize` 仅在实时视图查询失败时兜底。
- **视觉比例自适应**：外延按钮、标题字号、圆角与图标间距统一按「DPI 缩放 × 桌面图标逻辑尺寸 / 48」缩放；悬停/选中底色覆盖到图标盒顶部，不同图标尺寸与分辨率下图标与高亮偏移稳定。
- **四边外延工具区**：显示区四边向外延伸 2/5 格宽，用于放置文件夹标题（底部水平居中，点击打开文件夹）、更改路径（左下）、背景透明度（右下，默认 80%，滑杆 20%–100%）、关闭托盘（右上）等快捷操作。
- **托盘互斥与桌面边界**：任意两个托盘互斥显示，不能叠放或占用同一区域，也不会超出所在显示器的工作区；拖动、整格缩放、创建托盘、配置热更新和 DPI/分辨率变化都经过统一的几何约束校验，贴近边界或其它托盘时贴边阻挡，松手后吸附回最近可用网格。
- **调整大小光标**：鼠标悬停在窗口可调整大小的边缘/四角时显示对应的系统双箭头光标（水平、垂直、两组对角箭头），提示可拖动缩放。
- **系统原生右键菜单**：右键条目弹出该文件/文件夹的 Windows Shell 右键菜单（打开、属性、剪切/复制、压缩、固定到快速访问等，并支持第三方 Shell 扩展及其子菜单）；右键空白处弹出当前文件夹的背景菜单（查看、排序、刷新、新建、粘贴、属性等）。菜单由 `IContextMenu / IContextMenu2 / IContextMenu3` 原生调用，支持 owner-draw 扩展项。
- **直接操作文件**：托盘里的图标可以拖到桌面其它位置或另一个托盘，对应真实移动文件（与资源管理器语义一致）。
- **自由缩放 + 过渡动画**：拖动四边按整格缩放，移动与缩放带平滑缓动动画；画布按档位预留，拖动缩放不闪烁。
- **原生 Win32 对话框**：创建托盘 / 更改路径为 Run 风格的原生对话框，内置系统文件夹选择器（`IFileOpenDialog`）。
- **主题**：深色 / 浅色 / 跟随系统，配置热更新实时生效。
- **极致轻量**：NativeAOT 编译为**单文件 exe**（V2.0 含 QuickJS 静态链接约 7 MB），不依赖 .NET 运行时或 WinUI 运行时；常驻内存约 80 MB（主要来自 D3D11 / Direct2D / DirectComposition 合成器）。
- **开机启动**：托盘右键菜单一键开关（写入 `HKCU\...\Run`）。
- **多显示器 / 高 DPI**：Per-Monitor V2，显示器或 DPI 变化时自动重置几何并适配。
- **框架 + 组件扩展**：core 启动时自动发现并校验同目录 `widgets/` 下的签名组件包（`.dpwpkg`，ECDSA P-256 + 信任列表）。组件按 **Core / Host / Widget** 三层模型设计（v3）：Core 负责装卸与渲染，Host 子进程运行组件脚本并逐次管控权限，Widget 只产出内容帧并直接接入托盘渲染（图标/名称/数据/进度条/悬浮 tooltip/点击与拖动排序命令）。内置「系统资源」组件（`widgets/system-resource`，脚本源码见 `publish/widget-v3/widget.js`）监控 CPU、内存、GPU、磁盘、网络、音量、电池、运行时间。放入即生效、无需安装；现有文件夹托盘行为完全不变。架构设计见 [docs/widget-architecture-v3.md](docs/widget-architecture-v3.md)，框架与扩展指南见 [docs/widget-framework.md](docs/widget-framework.md)。

## 下载

从 [Releases](https://github.com/StrelitziaZYN/DesktopPallet/releases/latest) 下载单文件 `DesktopPallet.exe` 即可直接运行（Windows 10 / 11 x64）。

## 使用

1. 运行 `DesktopPallet.exe`，任务栏通知区出现托盘图标。
2. 单击或右键通知区托盘图标 → **创建托盘** → 输入或选择文件夹路径 → **创建**。
3. 桌面上出现所选文件夹的平铺托盘：
   - 拖动图标到桌面其它位置或其它托盘 → 真实移动文件；双击图标 → 打开该项。
   - 拖动四边 → 按整格缩放托盘大小；松手后平滑吸附到网格。
   - 拖动空白处 → 移动托盘位置，松手后平滑吸附。
   - 底部居中标题（带文件夹图标）→ 打开该文件夹；右上角 `×` → 关闭该托盘；左下角图标 → 更改路径；右下角圆形图标 → 调节背景透明度（默认 80%，滑杆 20%–100%）。
   - 滚动鼠标滚轮或拖动右侧滚动条 → 文件夹内容超出显示区时滚动。
   - 托盘内右键 → 系统原生菜单：图标上为该文件/文件夹的完整资源管理器右键菜单（打开、属性、剪切/复制、压缩/扫描等，含第三方 Shell 扩展）；空白处为文件夹背景菜单（查看、排序、刷新、新建、粘贴、属性等）。Shell 菜单不可用时回退到内置精简菜单（打开 / 在资源管理器中显示 / 打开文件夹 / 刷新 / 退出）。
4. 托盘右键菜单：**创建托盘**、**开机启动**、**主题**（深色 / 浅色 / 跟随系统）、**退出**。

## 配置

配置文件位于 `%LOCALAPPDATA%\DesktopPallet\config.json`（从旧名称 `DeskWidgets` 首次启动时自动复制迁移一次）。文件被修改后会自动热更新。

```jsonc
{
  "schemaVersion": 1,
  "startWithWindows": true,      // 开机启动
  "hasCreatedWidget": true,      // 是否已创建过托盘
  "themeMode": "system",         // system | dark | light
  "widgets": [
    {
      "id": "…",                 // 32 位十六进制 id
      "folderPath": "D:\\SomeFolder",
      "displayName": "SomeFolder",
      "form": 0,                 // 0 = 桌面托盘
      "columns": 3,              // 显示区列数（1–12）
      "rows": 4,                 // 显示区行数（1–16）
      "x": 515, "y": 691,        // 托盘左上角（物理像素）
      "visible": true,
      "backgroundOpacity": 0.8,  // 0.2–1.0
      "isTray": false
    }
  ]
}
```

## 构建

需要：

- Windows 10 / 11 x64
- .NET 8 SDK
- Visual Studio 2022 Build Tools（MSVC 工具链 + Windows 10/11 SDK；NativeAOT 链接需要）

```powershell
dotnet publish src/DesktopPallet.Host/DesktopPallet.Host.csproj -c Release -r win-x64 -p:PublishAot=true -p:IlcUseEnvironmentalTools=true -o dist
```

产物为单文件 `dist\DesktopPallet.exe`（v3 含 QuickJS 静态链接，约 6.9 MB）。

v3 的 QuickJS-ng 静态库需先编译一次（详见 `widgets/README.md` 的「构建说明（QuickJS 静态库）」）：用 MSVC 以 `/MT /std:c11` 编译 `vendor/quickjs-ng` 的 `dtoa/libregexp/libunicode/quickjs.c` 为 `vendor/quickjs-ng/build/quickjs.lib`，csproj 通过 `DirectPInvoke` + `LinkerArg` 自动链接。发布时需设置 MSVC 的 `LIB`/`PATH`/`INCLUDE` 环境变量。

## 命令行

| 参数 | 说明 |
| --- | --- |
| （无参数） / `--resident` | 常驻宿主（托盘图标 + 所有托盘窗口） |
| `--create-tray` | 直接打开“创建托盘”对话框（独立进程模式） |
| `--change-path <id>` | 直接打开指定托盘的“更改路径”对话框 |
| `--probe` / `--screenshot <bmp> [x y w h]` | 本机诊断与屏幕抓取（开发调试用） |
| `--list-widgets` | 列出同目录 `widgets/` 下发现并加载的外部组件，并取一帧验证数据面 |
| `--purge-widget <id>` | 卸载清理：删除该组件的数据与缓存目录（v3 起不再涉及 ACL/AppContainer 撤销） |
| `--allow-unsigned` | 开发模式：允许加载传统裸目录 `widgets/<id>/widget.dll`（不跳过 `.dpwpkg` 验签） |
| `--make-key <dir>` / `--pack ...` / `--trust-key <pub>` | 生成发布者密钥 / 打包 `.dpwpkg` / 信任发布者公钥 |

## 项目结构

```
DesktopPallet.sln
Directory.Build.props
src/
  DesktopPallet.Core/            配置模型、布局几何、路径与开机启动
    Models.cs / Layout.cs / ConfigStore.cs / ToolPaths.cs
    Widgets/                     core↔widget 契约（ABI 常量、DTO、能力位）
  DesktopPallet.Host/            原生宿主（NativeAOT，输出 DesktopPallet.exe）
    Program.cs                 入口与命令行分发
    Framework/                  组件框架：注册表、签名包、脚本组件适配、Host 子进程调度
    Interop/                   桌面网格探测（IFolderView2）、Shell 桥接、系统性能采集
    Native/                    Win32 P/Invoke（含 CsWin32 NativeMethods.txt）
    Rendering/                 Direct2D 场景、托盘绘制、对话框渲染器、组件粒子/图标
    Widgets/                   托盘窗口、宿主、托盘图标、文件移动、图标加载、原生对话框
    Probe/                     诊断与截图
    app.ico / app.manifest
  DesktopPallet.Widget.Sample/   示例外部组件（系统资源托盘，可打包为单文件原生 DLL）
vendor/
  quickjs-ng/                    QuickJS-ng 源码（静态链接进 Host，构建产物 build/ 不入库）
widgets/                        外部组件目录（放入即加载，见 widgets/README.md）
preview/
  desktop-pallet-icon.png      应用图标
docs/
  widget-architecture-v3.md     v3 极简三层架构设计（Core/Host/Widget）
  widget-framework.md           框架分层、加载/渲染接入与扩展指南
  hid-battery-widget-feasibility.md  HID 电池组件可行性分析
```

## 技术说明

- **渲染**：Win32 窗口 + DirectComposition + Direct2D（D2D1 HwndRenderTarget）+ D3D11 swapchain（预乘 BGRA）。托盘窗口优先嵌入桌面图标层（`Progman` / `WorkerW` 下的 `SHELLDLL_DefView` 同级），嵌入失败时退化为置底工具窗兜底。
- **画布不闪烁**：交换链画布按列数档位（5 / 8 / 11 / 12）与行数档位（6 / 10 / 14 / 16）预留，同一档位内缩放只裁剪窗口而不重建交换链；跨档重建时先补画完整帧，再更新窗口区域。
- **动画**：15 ms 定时器，指数缓动（时间常数约 42 ms）；配置热更新不会打断进行中的动画。
- **图标对齐与缩放**：托盘图标绘制 Y 位置与桌面图标字形对齐（顶部为单元格顶部 - 5.1×scale，标签紧随图标下方）；`scale = DPI 缩放 × IconSize / 48`，图标盒、标签与悬停/选中底色统一按该系数缩放。悬停/选中框顶部覆盖到图标盒顶部，底部按条目实际标签排版高度贴齐标签底部（留少量内边距，不固定拉到整格底部），选中态为强调色填充 + 描边、悬停态仅填充；托盘整体材质统一，无额外顶部高光带或阴影接缝。运行期每秒轮询桌面实时视图签名（图标尺寸 + 间距 + 视图模式 + 对齐标志），连续调整时 350 ms 防抖后只重建一次。
- **自然排序与图标**：文件夹内容按资源管理器自然顺序排列；从 Shell 读取真实文件图标（大图标），异步加载并缓存。

## 已知限制

- 仅支持 Windows 10 / 11 x64。
- 托盘窗口作为桌面层子窗口存在，某些第三方桌面整理/壁纸软件可能影响其层级；此时会退化为置底工具窗。
- 右键菜单为 Windows Shell 原生菜单，具体条目由系统与已安装的 Shell 扩展决定；部分由 Shell 扩展提供的命令在资源管理器以外的宿主中可能不可用。
- 组件能力默认只开放渲染/交互/定时/桌面指标/主题/本地存储/系统/性能；网络与文件能力位保留但宿主默认关闭，组件无法自行联网或读写任意文件。
- 「系统资源」组件的排序与显示/隐藏状态目前保存在组件进程内存中，重启后恢复默认（持久化待 `Storage` 能力落地）。

## 更新日志

### V2.0（2026-12-20）

- 组件体系重构为 **Core / Host / Widget** 三层：Host 子进程内嵌 QuickJS-ng，组件改为签名脚本包（`.dpwpkg`），能力位逐项门控，默认不联网、不触达文件系统。
- 新增 **Performance** 能力位（`1<<9`）：CPU、内存、GPU、逐磁盘、网络、音量、电池、运行时间快照由 Core 节流采集后注入组件。
- 内置「系统资源」组件（v3.2.6）：统一「图标 - 名称 - 数据」布局，按监控项特性显示进度条；精简界面文字，详细信息通过悬浮 tooltip 展示。
- 组件交互：标题图标可配置、左上角槽位（返回/设置图标）、设置页双击显示/隐藏监控项、条目拖动排序（顺序与开关由组件闭包维护）。
- 修复音量恒为 100%（改用 Core Audio `IAudioEndpointVolume`）、GPU 首帧 -1、外部组件双击不触发命令等问题。
- GPU 图标复用 CPU 芯片轮廓并在中心叠加 `GPU` 字样。

### V1.0

- 首个公开版本：文件夹平铺托盘、桌面网格对齐、互斥边界、原生右键菜单、主题、开机启动、多显示器高 DPI。

## 许可

[MIT](LICENSE)
