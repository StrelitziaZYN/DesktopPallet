<p align="center">  
  <img src="preview/desktop-pallet-icon.png" width="120" alt="Desktop Pallet" />  
</p>

<h1 align="center">Desktop Pallet</h1>

<p align="center">把桌面文件夹平铺成对齐桌面网格的半透明托盘 —— 不用打开文件管理器，就能像在桌面上一样快速访问指定文件夹。</p>

<p align="center">**当前版本：V0.3.4**</p>

---

## 特性

- **桌面托盘**：选定文件夹后，其内容按桌面网格平铺（图标尺寸、间距、排列跟随系统实时桌面网格与 DPI）；只保存路径引用，不修改原文件夹。
- **原生交互**：双击/右键系统菜单打开条目、拖出或拖入真实移动文件、拖动移动与整格缩放（平滑吸附）、滚动整格 + 缓动动画、悬停提示遵循系统 UI 规范。
- **外延工具区（8 区模型）**：宿主占 1 左上返回、3 右上关闭、4 右滚动条、6 下边标题、7 左下设置；2 上边、5 右下、8 左边为插件开放区（透明度按钮已取消）。返回/关闭与底部按钮左右边缘严格对齐。
- **互斥与边界**：托盘互斥显示、不越出工作区；多显示器 / 高 DPI（Per-Monitor V2）自动适配。
- **原生 Win32 对话框与 Shell 菜单**：系统文件夹选择器；条目右键为完整 Windows 资源管理器菜单，空白处为文件夹背景菜单。
- **主题与开机启动**：深色 / 浅色 / 跟随系统；通知区托盘菜单一键开关开机启动。
- **轻量单文件**：NativeAOT 编译（约 10 MB exe），不依赖 .NET / WinUI 运行时。
- **组件框架（Core / Host / Widget，仅声明式）**：`widgets/` 下的 `.zip` 组件包（仅含 `manifest.json`）或开发目录（含 `manifest.json`）放入即生效（V0.3.0 起不做签名/信任校验，`widgets/` 目录即授权）；宿主进程内声明式引擎把 `ui` 原语编译为帧并渲染，能力逐项门控。v2.0 已彻底移除 QuickJS 脚本引擎与 `--host` 子进程，不再加载 `entry` 非空的旧脚本包。当前官方插件（均为纯声明式）：文件夹托盘 `dp.folder-tray` 1.2.0、媒体控制 `dp.media-control` 2.0.0、系统资源 `sample.system-resource` 1.4.0。
- **官方插件规范 v2.1（纯声明式）**：manifest 必须声明 `ui` 内容原语（items / media / media-control / button / value / progress / text）、`settings` 宿主统一渲染的表单 schema（含 `perfItems` 指标排序/显隐）、`zones` 插件开放区槽位；v2.1 新增「格 + 元素」双层模型与 `dialogs[]` 声明式对话框（text / list / button / input / toggle / progress / image）；`--lint` 静态校验、`--pack` 打包。[规范文档](docs/plugin-spec-v1.md) · [JSON Schema](docs/schema/widget-manifest.schema.json)
- **媒体控制（ABI v4 / Media 能力位）**：经系统媒体会话（GSMTC）枚举全部正在播放媒体的应用（第三方音乐软件、浏览器网页等），设置中多选要显示的应用；上边播放/暂停（按播放态切换图标）、右下下一首、左边上一首。
- **自绘 Liquid Glass 材质**：Direct2D 自绘（基底渐变 + 强调色/冷色光晕 + 指针跟随高光 + 噪点 + 底部内阴影 + 棱镜描边），令牌集中在 `Fluent2`；不再接入系统 Mica/Acrylic。
- **创建托盘**：在 **组件管理…** 中为组件点 **增加托盘**（文件夹托盘先选文件夹），自动按桌面网格选空位并写入配置热重载。（原 `NewTrayDialog` 三步向导已移除，`--new-tray` 不再存在。）
- **显示桌面（Win+D）常驻**：托盘以子窗口嵌入桌面层（Progman/WorkerW），显示桌面后保持可见；嵌入不可用时回退置底工具窗口。
- **组件管理**：每个组件可开关、可「新建托盘」（每次新增并启动一个独立实例）；右侧实例管理显示状态、内存与占用资源，支持快速关闭 / 启动。

## 下载

从 [Releases](https://github.com/StrelitziaZYN/DesktopPallet/releases/latest) 下载 `DesktopPallet.exe`（Windows 10 / 11 x64；路线图已决定后续版本仅支持 Windows 11）。将同页的 `folder-tray.zip`、`media-control.zip` 放入 exe 同目录 `widgets\` 文件夹即可启用「文件夹托盘」「媒体控制」组件（首次启动会自动创建 `config\` 目录）。

## 使用

1. 运行 `DesktopPallet.exe`，任务栏通知区出现托盘图标。
2. 单击或右键托盘图标 → **组件管理…** → 为组件点 **增加托盘** → 选择文件夹（文件夹托盘）→ 桌面上出现新的托盘实例。
3. 托盘操作：
   - 双击条目 / 右键 → 打开（系统原生菜单）；拖动条目 → 移动到其它托盘；拖动空白处 / 四边 → 移动 / 整格缩放。
   - 下边标题、左下设置、右上关闭；滚轮整格滚动（带缓动动画）或拖动右侧滚动条；插件开放区（上边 / 右下 / 左边）按钮由插件声明。
   - 媒体控制托盘：齿轮进入设置可多选要显示的应用；条目显示 应用 + 当前媒体标题。
   - 无操作效果的位置（如没有命令的组件标题/展示项）不显示悬停反馈、不响应点击。
4. 托盘图标菜单：**组件管理…**、**开机启动**、**主题**（深色 / 浅色 / 跟随系统）、**退出**。
5. 显示桌面（Win+D）后托盘仍保持可见（需从常规目录以普通完整性级别运行，见下文“显示桌面常驻”）。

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
    *.zip                            组件包（仅 manifest.json）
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

需要 Windows 10/11 x64、.NET 8 SDK、Visual Studio 2022 Build Tools（MSVC + Windows SDK）。无需任何第三方原生静态库（QuickJS 已移除）。

```powershell
dotnet publish src/DesktopPallet.Host/DesktopPallet.Host.csproj -c Release -r win-x64 -p:PublishAot=true -p:IlcUseEnvironmentalTools=true -o dist
```

## 命令行

| 参数                                           | 说明                                             |
| -------------------------------------------- | ---------------------------------------------- |
| （无参数） / `--resident`                         | 常驻宿主（托盘图标 + 所有托盘窗口）                            |
| `--change-path <id>`（或 `--create-tray`）      | 打开“更改路径”/“创建托盘”对话框                             |
| `--lint <manifest.json \| 插件目录 \| .zip>`     | 按官方插件规范 v2.1 校验组件包（含 `dialogs[]` 格越界）          |
| `--pack --dir <dir> --out <x.zip> […]`       | 打包组件为 `.zip`（读取 `--dir/manifest.json` 并先 lint） |
| `--list-widgets` / `--purge-widget <id>`     | 列出已加载组件 / 清理组件实例配置                             |
| `--probe` / `--probe-grid` / `--probe-media` | 诊断：桌面探针 / 网格核查（尺寸与对齐） / 媒体会话                   |
| `--screenshot <bmp>` / `--desktop-toggle`    | 截屏 / 切换显示桌面（开发验证 Win+D 常驻）                     |

## 显示桌面常驻（Win+D）

托盘窗口在创建时以 `WS_CHILD` 子窗口嵌入承载桌面图标的 `Progman`/`WorkerW`（`host.log` 记录 `embed: mode=workerw-desktop; …`），显示桌面后仍随桌面层可见。跨进程 `SetParent` 受 Windows 完整性级别限制：若程序所在目录带有 **Low 强制标签**（如沙箱工作区），进程以 Low IL 运行会得到 `ERROR_ACCESS_DENIED (5)`，此时自动回退置底工具窗口（`embed: mode=bottom-most; …`），Win+D 后托盘会被隐藏。将程序放在常规目录（桌面、`C:\Program Files\…`、用户目录）以普通 Medium IL 运行即可正常嵌入。

## 项目结构

```
src/DesktopPallet.Core/      配置模型、布局几何、组件契约（ABI/能力/DTO）
src/DesktopPallet.Host/      NativeAOT 宿主：Framework / Interop / Native / Rendering / Widgets / Probe
widgets/                     组件包目录（见 widgets/README.md）
publish/widget-v3/           三个官方声明式插件源码：folder-tray / media-control / system-resource（各含 manifest.json）
docs/                        架构、框架、官方插件规范（plugin-spec-v1.md，v2.1）、JSON Schema（schema/）、迁移路线图（MIGRATION_ROADMAP.md）
```

## 版本命名规则

版本号采用 `V x.y.z`（SemVer 三段，与 git tag 一致）：

| 位   | 含义    | 触发场景         |
| --- | ----- | ------------ |
| `x` | 大版本号  | 产品逻辑变动       |
| `y` | 小版本号  | 架构更新、接口和能力更新 |
| `z` | patch | UI 小改动、修复问题  |

- 标题不写版本号，版本交给 tag；历史 tag 不改写，产品展示名与 tag 解耦。
- 当前 main 为 `V0.3.4`；由 `V0.3.3` 递增 z（DisplayList 全量接管绘制与命中、对话框标题修复、插件文案与图标自声明）。

## 更新日志

### V0.3.4（2026-12-26）

- **修复对话框标题不显示**：`DialogRenderer.BuildExtChrome` 生成标题绘制命令时漏传 `Text: s.Title`，导致创建/更改路径、组件管理、媒体源选择三类对话框标题缺失；已补回，标题恢复。
- **DisplayList 全量接管绘制与命中**：新增帧命令表（`DisplayPaint` / `DisplayLayer` / `DisplayPainter.DrawFrame`），四类窗口（托盘、组件管理、更改路径、媒体源）的可交互条目与外延按钮、滚动条命中统一由 `DisplayList` 登记与命中；拆分 `ClearEntries()` 与 `ClearPaints()`，避免重建命中表误清绘制命令（修复媒体源设置对话框图标丢失）。
- **插件文案自声明**：manifest 新增 `texts` 表与 `{var}` 占位替换，系统资源指标、媒体状态/别名/降级、媒体源弹窗、设置页状态词及文件夹托盘壳（标题、主按钮、提示、标签、占位、错误与空态）全部由插件声明，核心仅保留中性英文兜底；核心非注释中文仅余宿主自身菜单、组件管理与开发诊断。  
  |  |  |  |  
  | --- | --- | --- |
- **插件身份与图标去核心硬编码**：新增 `WidgetFolderScope` 契约（manifest 声明 `kind: "folder-tray"` 且具 `File|Shell|FileOps` 能力即接管文件夹托盘），核心不再绑定 `dp.folder-tray` 插件 ID；支持 `iconAlias: "glyph:XXXX"` 自声明 Segoe MDL2 码点，无需扩充核心图标别名表；清理 `WidgetJson.cs` 等死代码。规范 §12.6 与 JSON Schema 同步。

### V0.3.3（2026-12-25）

- **修复多托盘缩放时的虚假占位/拖不动**：几何互斥（`GetOtherTargetRects`）改为读各托盘当前实际几何，不再读缩放吸附路径不更新的旧动画目标（过期占位挡路，导致拖动被驳回、像假死）；同时在启动整格吸附时同步动画目标，避免两套目标不一致。新建托盘落位与拖动移动的避让一并受益。
- **修复托盘拖动移动不跟手**：元素化后拖动移动（`PressMode.MoveTray`）只改 `_curX/_curY` 却未重绘（原 `SetWindowGeometry` 已改为空实现），画面停在原处；改为每次移动后 `ApplyAnimatedGeometry()` + `RenderNow("move-drag")`，与缩放/动画路径一致，托盘与鼠标同步跟手。
- **调慢媒体控制跑马灯**：相位步进 1/120 → 1/240（约 4 秒一圈 → 约 8 秒一圈）。
- **修复条目命中坐标错位（托盘点不动）**：`HitTestItem` 入参是元素内坐标、却与画布坐标（`DisplayLeft/Top`、`GridPackLeft/Top`）比较，元素不在画布原点时命中恒失败；统一为画布坐标语义（新增 `ElemToCanvas` 换算），并修正 `WM_SETCURSOR` 光标的坐标换算。
- **修复鼠标捕获泄漏导致的“拖动/改大小无响应”**：左键异步判定松开时走 `FinalizePress(skipReleaseCapture: true)` 未释放捕获，且下一次 `WM_LBUTTONUP` 因 `_pressMode == None` 提前返回也不释放 → 捕获残留、`SetCapture` 重复触发 `WM_CAPTURECHANGED(lParam=自己)` → 有效按压被误判取消；改为放开时释放捕获、`FinalizePress` 兜底释放、`WM_CAPTURECHANGED` 仅在 `lParam != _hwnd`（真被抢走）时取消按压。

### V0.3.2（2026-12-25）

- **托盘元素化重构（根治拖左/上边缘跳变）**：托盘窗口改为「固定全屏透明画布」，托盘矩形退化为画布内元素属性；拖动/移动/吸附只改元素几何并重绘同一张画布，`SetWindowPos` 与画布内容不再分属两条 DWM 通道，批次错位物理消除。拖动期格数固定、标准格尺寸恒定，消除跨格阶跃与元素重排；`FrameLeft/Top` 成为渲染/命中/chrome 统一坐标基准。
- **窗口区域虚拟化**：用 `SetWindowRgn` 把全屏画布的可见/命中区域限定为托盘元素矩形，避免遮挡桌面图标与桌面右键菜单；显示 DPI/分辨率变化时自动重同步画布矩形。
- **死代码清理**：移除已失效的 `DwmFlush` 限频、`EnsureCanvasFor` 空链路、画布档位容量、测试开关与只写字段。

### V0.3.1（2026-12-24）

- **官方插件规范 v2.1（只增不改）**：单元格 / 元素双层模型与 `dialogs[]` 声明式对话框（text / list / button / input / toggle / progress / image），`showDialogSpec` 与 `dialogs[]` 接入；`--lint` 与 JSON Schema 同步。
- **声明式对话框统一渲染**：`DialogWindow` 由 `DialogSpec` 驱动，媒体源选择改用声明式 `MediaSourcePicker`，删除旧 `MediaSourceDialog`；对话框与托盘复用同一 D2D / DComp 渲染路径。
- **托盘缩放重写**：单边整格吸附、其余三边严格固定；吸附动画只让被拖边单调逼近整格目标（无过冲 / 无橡皮筋），按 VSync 原子提交（`Present(1)` → `SetWindowPos(SWP_NOCOPYBITS)` → `DwmFlush`），消除慢拖与快拖时的边缘 / 关闭按钮错位闪烁；清理 `TrayLayoutGuard.ResolveResize` 死代码与调试期诊断日志。
- **条目渲染增强**：跑马灯长文本循环滚动、黑胶封面纯封面居中、无图标元素布局与位图就绪签名。

### V0.3.0（2026-12-22）

- **声明式 UI 引擎**：`WidgetUiSpec` / `WidgetPrimitiveDef`（items·media·button·value·progress·text）/ `WidgetSettingsSchema`（toggle·select·multiSelect·number·text，`optionsSource: media.apps`）/ `WidgetZoneSpec` + `DeclarativeWidgetComponent`（无脚本、宿主统一渲染与设置表单）。
- **官方插件规范 v1**：`WidgetSpecLinter` 加载期与 `--lint` 共用；`--pack` 读源目录清单并先 lint；JSON Schema 与规范文档（`docs/plugin-spec-v1.md`、`docs/schema/widget-manifest.schema.json`）；第一方示例 `publish/widget-v3/media-control`。
- **媒体 / 第三方控制（ABI v4，`Media = 1<<13`）**：Windows GSMTC 枚举所有媒体会话（第三方音乐软件、浏览器网页媒体等）；`dp.media-control` 插件：条目（应用短名 + 标题）、上边播放/暂停（按播放态切换图标）、右下下一首、左边上一首；设置多选要显示的应用。
- **8 区插件开放区**：2 上边（`top`）、5 右下（`bottomRight`）、8 左边（`left`）声明式槽位；`ChromeLayout.RectForZone`；按钮盒 `32×ChromeScale`、内边距 4；外墙外延 2/5 格。
- **“新建托盘”完整流程**：`NewTrayDialog` 三步向导（选插件 → 目录/配置 → 建议落位），`SuggestFreeSlots` 按桌面网格选空位，写入 config 并热重载。
- **材质改为自绘 Liquid Glass**：取消 Mica/Acrylic 接入；`LiquidGlass.DrawPanel` 多层 Direct2D 自绘；`Fluent2` 令牌（颜色/圆角/字阶/动效，Segoe UI Variable / Segoe Fluent Icons 优先）。
- **Win+D 常驻**：托盘窗口先嵌入桌面层（Progman/WorkerW）再绑定渲染器；桌面图标网格实时度量（`IFolderView2`）优先、SPI/注册表回退；`--probe-grid` 输出尺寸匹配与网格对齐核查。
- 核查：面板显示区 `cols×CellWidth × rows×CellHeight` 与桌面网格一致，外框吸附在网格整格上；DPI 144 下（实测 2×2 / 3×2 / 3×4 / 4×4 `sizeMatch=True`、`onGrid=True`）。

### V0.2.1（2026-12-22）

- 移除外延区背景透明度滑杆：`BackgroundOpacity` 配置字段、`WidgetLimits` 透明度常量、滑杆命中/绘制/提交与气泡 UI 全部删除；底板改为固定 alpha。
- 外延工具区改用 8 区模型：宿主占 1 返回 / 3 关闭 / 4 滚动条 / 6 标题 / 7 设置，2 / 5 / 8 开放给插件；原透明度位置（区 5）不再绘制标准控件。
- tooltip 取消「光标正上方 10×缩放」自定规则，改为遵循系统 UI 规范的右下锚定与边界夹取。
- 仓库清理：删除 v2 AppContainer 沙箱 6 个文件、C ABI 示例项目 `DesktopPallet.Widget.Sample` 及相应文档段落。
- 版本命名规则改为 `V x.y.z`（x 产品 / y 架构接口 / z UI 修复）。


### V0.2（2026-12-20）

- 三层组件架构（Core / Host / Widget）落地：QuickJS-ng 脚本组件、`.zip` 组件包、能力位逐项门控、`dp.store` 每实例持久化；「系统资源」组件 V1.3；新增 `dp.folder-tray` 组件，旧文件夹托盘自动迁移。
- 配置统一至程序目录 `config\`，自动迁移旧布局；`host.log` 留在根层。
- 组件管理升级：组件开关、「增加托盘」、实例管理区（状态 / 内存 / 快速关闭与启动）；通知区托盘菜单将「创建托盘」与「组件管理」合并。
- Core 图形规则：滚动整格 + 180 ms 缓动动画；无效果位置不做交互；去除条目选中框；返回/关闭与底部按钮对齐。
- 修复双击 / 右键菜单无法打开 exe、xlsx 等文件（ShellExecute / 菜单命令 owner 由托盘窗口改为空）。

### V0.1

- 首个公开版本。

## 许可

[MIT](LICENSE)
