<p align="center">
  <img src="preview/desktop-pallet-icon.png" width="120" alt="Desktop Pallet" />
</p>

<h1 align="center">Desktop Pallet</h1>

<p align="center">把桌面文件夹平铺成对齐桌面网格的半透明托盘 —— 不用打开文件管理器，就能像在桌面上一样快速访问指定文件夹。</p>

<p align="center"><b>当前版本：V0.3.3</b></p>

---

## 特性

- **桌面托盘**：选定文件夹后按桌面网格平铺（图标尺寸/间距/排列跟随系统实时网格与 DPI）；只存路径引用，不改原文件夹。
- **原生交互**：双击/右键系统菜单、拖出/拖入真实移动、拖动移动与整格缩放（平滑吸附）、整格滚动 + 缓动、系统规范 tooltip。
- **外延工具区（8 区模型）**：宿主占 1 返回 / 3 关闭 / 4 滚动条 / 6 标题 / 7 设置；2 上边、5 右下、8 左边为插件开放区。
- **互斥与边界**：托盘互斥显示、不越出工作区；多显示器 / 高 DPI（Per-Monitor V2）自适配。
- **Win+D 常驻**：托盘以子窗口嵌入桌面层（Progman/WorkerW），显示桌面后保持可见。
- **主题与开机启动**：深色 / 浅色 / 跟随系统；通知区菜单一键开关开机启动。
- **轻量单文件**：NativeAOT 编译（约 8.7 MB exe），不依赖 .NET / WinUI 运行时。
- **自绘 Liquid Glass**：Direct2D 自绘材质（渐变 + 高光 + 噪点 + 棱镜描边），不接入系统 Mica/Acrylic。
- **纯声明式组件框架**：`widgets/*.zip`（仅 manifest.json）放入即生效，`ui` 原语由宿主编译渲染、能力逐项门控；v2.0 已移除 QuickJS 脚本引擎。
- **官方插件（纯声明式）**：文件夹托盘 `dp.folder-tray` 1.2.0、媒体控制 `dp.media-control` 2.0.0、系统资源 `sample.system-resource` 1.4.0；[规范](docs/plugin-spec-v1.md) · [Schema](docs/schema/widget-manifest.schema.json)。
- **媒体控制（GSMTC）**：枚举所有正在播放的应用（第三方音乐软件/浏览器网页），设置中多选要显示的应用；上边播放/暂停、右下下一首、左边上一首。

## 下载

从 [Releases](https://github.com/StrelitziaZYN/DesktopPallet/releases/latest) 下载 `DesktopPallet.exe`（Windows 11 x64），并把同页的 `folder-tray.zip`、`media-control.zip` 放入同目录 `widgets\`。

## 使用

1. 运行 `DesktopPallet.exe` → 通知区托盘图标 → **组件管理…** → **增加托盘** → 选文件夹。
2. 托盘操作：双击/右键打开；拖条目到其它托盘 = 移动文件；拖空白处/四边 = 移动/整格缩放；滚轮整格滚动；下边标题、左下设置、右上关闭。
3. 通知区菜单：组件管理… / 开机启动 / 主题 / 退出。

## 配置

配置在**程序所在目录**（或 `DESKTOPPALLET_HOME`）的 `config\` 下，首次启动自动生成，整目录拷走即可迁移：

```
<exeDir>\
  DesktopPallet.exe / host.log（运行与审计日志）
  config\config.json                    托盘实例、几何、主题、开机启动
  config\widgets\<widgetId>\<id>.json   组件实例私有存储
  widgets\*.zip                         组件包（仅 manifest.json）
```

## 构建

需要 Windows 11 x64、.NET 8 SDK、VS 2022 Build Tools（MSVC + Windows SDK）：

```powershell
dotnet publish src/DesktopPallet.Host/DesktopPallet.Host.csproj -c Release -r win-x64 -p:PublishAot=true -p:IlcUseEnvironmentalTools=true -o dist
```

## 命令行

| 参数 | 说明 |
| --- | --- |
| （无参数）/ `--resident` | 常驻宿主 |
| `--change-path <id>` / `--create-tray` | 更改路径 / 创建托盘对话框 |
| `--lint <manifest\|目录\|zip>` | 按插件规范 v2.1 校验组件包 |
| `--pack --dir <dir> --out <x.zip>` | 打包组件为 zip（先 lint） |
| `--list-widgets` / `--purge-widget <id>` | 列出已加载组件 / 清理组件实例配置 |
| `--probe` / `--probe-grid` / `--probe-media` | 诊断：桌面探针 / 网格核查 / 媒体会话 |

## 显示桌面常驻（Win+D）

托盘窗口以 `WS_CHILD` 子窗口嵌入 `Progman`/`WorkerW`（`host.log` 记 `embed: mode=workerw-desktop`）。跨进程 `SetParent` 受完整性级别限制：位于 **Low 强制标签** 目录（如沙箱）会回退置底工具窗口（`bottom-most`），Win+D 后被隐藏；放在常规目录以普通 Medium IL 运行即可正常嵌入。

## 项目结构

```
src/DesktopPallet.Core/   配置模型、布局几何、组件契约（ABI/能力/DTO）
src/DesktopPallet.Host/   NativeAOT 宿主：Framework / Interop / Native / Rendering / Widgets / Probe
publish/widget-v3/        三个官方声明式插件源码
docs/                     规范（plugin-spec-v1.md，v2.1）、JSON Schema、路线图
```

## 版本命名规则

`V x.y.z`（SemVer 三段，与 git tag 一致）：`x` 产品逻辑、`y` 架构/能力、`z` 修复与 UI 小改动；标题不写版本号，历史 tag 不改写。

## 更新日志

- **V0.3.3（2026-12-25）** 修复多托盘虚假占位/拖不动（互斥改读当前几何）；修复拖动不跟手（移动路径补重绘）；调慢跑马灯（4s→8s 一圈）。
- **V0.3.2（2026-12-25）** 托盘元素化重构（固定全屏画布 + 托盘为画布内元素，根治拖左/上边缘跳变）；窗口区域虚拟化（不遮桌面图标/右键）；死代码清理。
- **V0.3.1（2026-12-24）** 插件规范 v2.1（`dialogs[]` + 格/元素双层模型）；声明式对话框统一渲染；单边整格吸附重写；条目渲染增强。
- **V0.3.0（2026-12-22）** 声明式 UI 引擎 + 插件规范 v1；媒体控制（GSMTC）+ 8 区开放区；新建托盘流程；自绘 Liquid Glass；Win+D 常驻。

## 许可

[MIT](LICENSE)
