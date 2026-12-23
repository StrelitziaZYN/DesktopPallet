# DesktopPallet 右键菜单全部原生 Win32 化 · 改造规划

- 状态：规划稿（待评审；未改代码）
- 日期：2026-12-22
- 基线：`rebuild-r1` @ `83c0e06`（V0.3.0）；范围同时覆盖内核内置 `folder` 与 `dp.folder-tray`（含当前工作区 1.1.0 的单元格网格改动）
- 关联：[widget-architecture-v3.md](widget-architecture-v3.md)、[folder-tray-widget-design.md](folder-tray-widget-design.md)、`docs/DESKTOPALLET_PRODUCT_RETHINK.md`（§2.3 交互基线、§7.2 Shell 宿主）

---

## 0. 目标（用户需求原文口径）

1. **DesktopPallet 所有右键菜单都建成原生（Win32 `HMENU`）菜单界面**：统一入口、统一 UI 结构（PopupMenu + TrackPopupMenuEx + owner-draw 转发），不引入第三方菜单框架、不改成自绘 D2D 菜单。
2. **任务栏通知区域图标右键菜单：内容不变**——`组件管理…` / `开机启动`（勾选）/ `主题`（禁用标签）/ `深色`·`浅色`·`跟随系统`（单选）/ `退出`。只升级为共用原生菜单实现，不增删条目、不改文案与顺位。
3. **文件夹托盘（一切「文件夹托盘」类实例）右键菜单只提供三个功能：`打开`、`复制到`、`移动到`**。不再出现系统 `IContextMenu` 完整菜单（剪切/粘贴/属性/发送到/压缩/第三方 Shell 扩展等），不再有"在资源管理器中显示/刷新/退出"等内置条目。

非目标：不改动左键行为、拖放语义、外延工具区（标题/关闭/设置/透明度/滚动条）、主题切换逻辑；不改变 `FileMover` 的重名 `(2)` 语义；不引入签名/信任链；不改变 11 区外延布局。

---

## 1. 现状扫描（代码事实）

### 1.1 `ShellContextMenu.cs`（209 行，唯一 Shell 菜单实现）

| 方法 | 行为 | 调用方 |
| --- | --- | --- |
| `ShowForItem(hwnd, path, x, y)` | `SHCreateItemFromParsingName` → `BindToHandler(BHID_SFUIObject)` → `IContextMenu.QueryContextMenu` → `TrackPopupMenuEx`（`TPM_RETURNCMD`）→ `InvokeCommand` | `WidgetWindow.OnRButtonUp` 条目分支 / 背景失败回退 |
| `ShowForFolderBackground(hwnd, folderPath, x, y)` | `SHCreateFolderView(SFV_CREATE)` → `GetItemObject(SVGIO_BACKGROUND)` → 同上 | 背景分支 / 条目失败回退 |
| `ForwardMenuMessage(msg, wParam, lParam, out result)` | 把 `WM_DRAWITEM/WM_MEASUREITEM/WM_INITMENUPOPUP/WM_MENUCHAR` 转给活动 `IContextMenu2/3` | `WidgetWindow.WndProc` L1484-1493 |

要点：菜单内容 100% 来自 Shell 扩展（`CMF_NORMAL|CMF_EXPLORE`），没有可配置项；`ShowAndInvoke` 用 `TrackPopupMenuEx` 返回命令 id 后再 `InvokeCommand`；`Info.hwnd = HWND.Null`（注：托盘窗口是 WorkerW 子窗口，传它时部分「打开 exe/文档」命令会被 Shell 丢弃）；owner-draw 消息靠静态 `_activeMenu3/2` 字段 + `ForwardMenuMessage` 转发，存在 **跨窗口共享** 隐患（多实例同时弹菜单时是同一组字段）。

### 1.2 `TrayIcon.cs`（216 行，任务栏通知区图标）

- WndProc：`WM_TRAY` 的 `WM_LBUTTONUP / WM_RBUTTONUP / WM_CONTEXTMENU` 都走 `ShowMenu()`（L111）。
- `ShowMenu()`（L165-198）：手工 `CreatePopupMenu` + 7 次 `AppendMenuW`（含 2 处 `MF_SEPARATOR`、1 处 `MF_DISABLED|MF_GRAYED` 的「主题」标签、3 处 `MF_CHECKED` 的 radio 组），`GetCursorPos` + `SetForegroundWindow` + `TrackPopupMenuEx(TPM_RETURNCMD|TPM_RIGHTBUTTON)` + `DestroyMenu` + `PostMessage(hwnd, 0, 0, 0)`，再按命令号 `switch` 发 `WidgetManagerRequested / BootToggleRequested / ThemeRequested / ExitRequested`。
- 菜单**内容**必须逐字保持：`组件管理…` ─ `开机启动 ☑` ─ `主题`(灰) `深色 ✓` `浅色 ✓` `跟随系统 ✓` ─ `退出`；`BootEnabled/ThemeMode` 由 `ResidentHost.Reload` 同步（L526-527）。

### 1.3 `WidgetWindow.OnRButtonUp` 与回退菜单（2510 行文件内）

- L2307-2373：外部组件无 `Shell` 能力 → 直接 `context-menu-ignored` 返回（L2309-2314）；外部组件 `hasFile = index >= 0 && item.HasTarget`；内置（`_external == null`）直接 `ShowForItem(itemPath)`，失败回退 `ShowForFolderBackground(_folderPath)`；外部同理（背景用 `_folderPath`，失败回退 `ShowForItem(_folderPath)`）。显示成功后 `RequestVisibleIcons()` + `RenderNow("menu-close")`。
- L2376-2417：`ShowFallbackMenu` = 内置精简 `HMENU`：`打开 / 在资源管理器中显示 / ─ / 打开文件夹 / 刷新 / ─ / 退出`。
- L1484-1493：`WM_DRAWITEM/MEASUREITEM/INITMENUPOPUP/MENUCHAR` → `ShellContextMenu.ForwardMenuMessage`，未命中走 `DefWindowProcW`。
- 窗口类 `WidgetWindow` 带 `CS_DBLCLKS`（0x0008），`WS_EX_TOOLWINDOW|WS_EX_NOACTIVATE|WS_EX_NOREDIRECTIONBITMAP`，`WS_POPUP|WS_CLIPSIBLINGS`（L258-260、L280）。

### 1.4 能力与插件侧

- 能力位（`WidgetAbi.cs`）：`File=1<<10`、`Shell=1<<11`、`FileOps=1<<12`；`dp.folder-tray` manifest `capabilities=7999`（= `831|File|Shell|FileOps`），`minCoreAbi:4`，`intervalMs=0`。
- `ScriptWidgetComponent.ApplyEffects`（L432-461）目前只做「能力位 + 手势 + 作用域」校验后执行 `open/openFolder/pickFolder`；`FileOps` 仅存在于 Core 的拖放路径（`WidgetWindow.WM_DROPFILES` / `PressMode.DragItem` → `FileMover.MoveInto`）。
- `ResidentHost`：`_tray` 事件接线在 ctor L38-50；`Reload` 同步 `BootEnabled/ThemeMode`；`OnWidgetEffect` 只处理 `pickFolder`。
- 现有 `--list-widgets`、`--probe`、`--pack`、`--purge-widget` 等 CLI 分支在 `Program.cs`；`--pack` 走 `WidgetPackages`。

### 1.5 相关但不在本次改造面

- `DialogWindow` 的组件管理/更改路径对话框是**控件窗口**而非右键菜单，不动。
- 桌面（资源管理器）自身的右键菜单不受本改造影响；`FileMover` 语义保持。

---

## 2. 总体架构

```
                    ┌──────────── Host 进程（唯一入口）────────────┐
                    │  NativeMenu（新，Interop/NativeMenu.cs）      │
   TrayIcon.ShowMenu ─┤   静态构建器：TrayMenu / FolderItemMenu /     │
   WidgetWindow.OnRB ─┤   FolderBackgroundMenu / FallbackMenu         │
                    │   → 统一次序：显示→Track→命令分派→清理          │
                    └───────────────┬────────────────────────────────┘
                                    │ 创建/销毁 + TrackPopupMenuEx + 消息转发
                    ┌───────────────▼────────────────────────────────┐
                    │ 每个弹出窗口一个 NativeMenuSession             │
                    │  hMenu / owner hwnd / ForwardMenuMessage(实例)  │
                    └───────────────┬────────────────────────────────┘
                                    │ 命中命令：lambda 或 (kind, payload)
        ┌───────────────────────────┼───────────────────────────────┐
        ▼                           ▼                               ▼
  TrayIcon 事件            FolderMenuActions（新）          FallbackMenu 动作
  （内容不变）              打开 / 复制到 / 移动到            （非文件夹且无 Shell 能力）
                           → ShellBridge / FileMover /      → ShellOpen / OpenFolder
                             FileCopy（新增）
```

**六个设计决策（D1–D6）**

| # | 决策 | 理由 |
| --- | --- | --- |
| D1 | `NativeMenu` 是**静态构建器 + 实例会话**的组合：构建函数返回 `NativeMenuSession { HMENU Handle, Action<int>? Invoke, bool OwnsNative }`；`Track()` 静态方法完成 `SetForegroundWindow → TrackPopupMenuEx(TPM_RETURNCMD|TPM_RIGHTBUTTON) → PostMessage(owner, 0) → 派发 → DestroyMenu` | 把「创建→显示→命中→清理」收敛为唯一路径，三处菜单不再各写一遍；session 需在 `WM_DRAWITEM` 等消息到达时仍存活（见 D2） |
| D2 | `IContextMenu2/3` 的 owner-draw 转发改为**按窗口实例注册**：`NativeMenu.ForwardForHwnd(hwnd, msg, wParam, lParam, out result)`；会话打开时按 owner hwnd 存入 `ConcurrentDictionary<IntPtr, NativeMenuSession>`，关闭移除 | 修掉当前 `ShellContextMenu._activeMenu3/2` 静态单例在多托盘并发弹菜单时互相覆盖的问题 |
| D3 | 文件夹托盘三个动作走**独立 Action 层** `FolderMenuActions`（不混进 Shell 扩展）：`Open(item)` = `ShellBridge.ShellOpenPath`；`复制到(CopyTo)` / `移动到(MoveTo)` 先弹一次原生目录选择器，再执行 | 三个动作都是 Core 可信实现，可单测、可审计；与 `WidgetWindow` 解耦 |
| D4 | 目录选择用一个新的小方法 `ShellBridge.PickDestinationFolder(ownerHwnd, title, out string folder)`（`IFileOpenDialog` + `FOS_PICKFOLDERS|FOS_FORCEFILESYSTEM`，`NativeMethods.txt` 现有 `IFileOpenDialog`/`IModalWindow` 可复用，`FOS_*` 由 CsWin32 生成） | 与「复制到/移动到」的语义一一对应；标题区分「复制到」「移动到」 |
| D5 | 「复制到」「移动到」共用 `FileOps` 能力语义的写操作：源必须精确命中当前实例作用域一级条目（复用 `ref` 校验口径：无 `/ \ :`、非 `.`/`..`、≤255、逐项名匹配）；目标为任意可写目录（用户经系统选择器选择，Core 侧校验非空且 `Directory.Exists`）；目录移入自身子树拒绝 | 保持「作用域 = 配置里的 folderPath、只有 Core 能改」的既有安全模型；用户选的目标目录属于用户手势授权的写作用域 |
| D6 | 不新增能力位、**不改 manifest 能力授权口径**；`dp.folder-tray` 1.1.0 的 `manifest.json` 与 `widget.js` 无需变更，重新打包（`--pack`）即可 | 菜单是 Core 侧行为，不是插件脚本行为（插件脚本的 `Shell` 能力仍用于 `open/openFolder` 手势）；零插件 API 破坏 |

> 备选方案（记录，不采纳）：在新 `HMENU` 里嵌入 `IContextMenu` 的 `CopyTo/MoveTo` 标准命令 → 仍会把第三方扩展、属性页、「发送到」等带回来，违背「只提供三个功能」；且依赖用户机器上的 Shell 扩展行为，不可控。

---

## 3. 原生菜单模型（`NativeMenu`）

### 3.1 数据结构

```csharp
// Host/Interop/NativeMenu.cs（新）
internal sealed class NativeMenuSession : IDisposable
{
    public IntPtr Handle { get; }          // HMENU
    public IntPtr OwnerHwnd { get; }
    public IContextMenu2* Pcm2 { get; private set; }
    public IContextMenu3* Pcm3 { get; private set; }
    public Action<int>? OnCommand { get; } // 命令号 → 动作；null 表示无动作（仅展示）
    public void Dispose();                 // Release 2/3 + DestroyMenu
}

internal enum NativeMenuIcon { None, Check, Radio, Icon } // 视觉模型（非自绘）

internal static class NativeMenu
{
    // 构建
    public static NativeMenuSession Create(IntPtr ownerHwnd, Action<int>? onCommand = null);
    public static void AppendItem(NativeMenuSession m, int id, string text, NativeMenuItemState state = default);
    public static void AppendSeparator(NativeMenuSession m);
    public static int  AppendSubmenu(NativeMenuSession m, string text, out NativeMenuSession child); // 预留
    // 显示（阻塞直到选择/取消）
    public static int Track(NativeMenuSession m, int screenX, int screenY);
    // owner-draw 转发（按 owner hwnd 查会话）
    public static bool ForwardForHwnd(IntPtr ownerHwnd, uint msg, IntPtr wParam, IntPtr lParam, out IntPtr result);
}
```

- 条目状态：`Enabled`、`Checked`（`MF_CHECKED`）、`Disabled`（`MF_DISABLED|MF_GRAYED`，保留「主题」标签的现有样式）、`Radio`（`CheckMenuRadioItem` 用来把 `深色/浅色/跟随系统` 归成单选组，或保持与现状一致的三个独立 `MF_CHECKED`——**保持现状行为与渲染**，不引入新视觉）。
- 命令号方案：`const int CmdBase = 1;`，每个 session 内部顺序分配；会话结束即失效，避免跨窗口命令号冲突（现 `ShellContextMenu` 用 `CMD_FIRST=1..0x7FFF` 直接映射 `InvokeCommand` 偏移，新方案保留该映射仅在 `Shell` 回退路径）。
- P/Invoke：全部走 `Native/Win32.cs` 现有声明（`CreatePopupMenu`、`AppendMenuW`、`DestroyMenu`、`TrackPopupMenuEx`、`SetForegroundWindow`、`PostMessageW`、`MF_STRING/MF_SEPARATOR/MF_CHECKED/MF_DISABLED/MF_GRAYED`、`TPM_RETURNCMD/TPM_RIGHTBUTTON`）；需补齐 `DeleteMenu`/`CheckMenuRadioItem`（仅当采用 radio 组时）、`EnableMenuItem`。
- `Track()` 细节：`TrackPopupMenuEx(..., TPM_RETURNCMD|TPM_RIGHTBUTTON, x, y, ownerHwnd, 0)` 在 owner 线程阻塞；返回后立刻 `PostMessageW(ownerHwnd, 0, 0, 0)`（沿用现有做法，使菜单在点击外部时能正常关闭）；`OnCommand?.Invoke(cmd)` 在 `DestroyMenu` 之后执行（避免动作内再次打开菜单时旧句柄未释放）；`OnCommand` 抛异常时写 `host.log`（`menu-action-fail`）并吞掉，不崩溃。

### 3.2 消息转发

- `WidgetWindow.WndProc` L1484-1493 改为 `NativeMenu.ForwardForHwnd(hwnd, msg, wParam, lParam, out var result)`，未命中再 `DefWindowProcW`。
- `TrayIcon` 的 WndProc 增加同一分支（任务栏菜单本身没有 owner-draw 项，但转发对所有菜单一致；若未来加入图标项即自动生效）。
- `ShellContextMenu` 内部旧静态 `_activeMenu2/_activeMenu3` 删除，统一走 `NativeMenu` 注册表。

---

## 4. 三套菜单的条目定义（规范表）

### 4.1 任务栏通知区图标（内容不变）

| 序 | 文本 | 样式 | 行为（现有事件） |
| --- | --- | --- | --- |
| 1 | `组件管理…` | 普通 | `WidgetManagerRequested` |
| 2 | —（分隔） | `MF_SEPARATOR` | — |
| 3 | `开机启动` | `MF_CHECKED` 当 `BootEnabled` | `BootToggleRequested(!BootEnabled)` |
| 4 | —（分隔） | `MF_SEPARATOR` | — |
| 5 | `主题` | `MF_DISABLED|MF_GRAYED` | 无（分组标签） |
| 6 | `深色` | `MF_CHECKED` 当 `theme==dark` | `ThemeRequested("dark")` |
| 7 | `浅色` | `MF_CHECKED` 当 `theme==light` | `ThemeRequested("light")` |
| 8 | `跟随系统` | `MF_CHECKED` 当 `theme==system` | `ThemeRequested("system")` |
| 9 | —（分隔） | `MF_SEPARATOR` | — |
| 10 | `退出` | 普通 | `ExitRequested` |

实现：`TrayIcon.ShowMenu()` 只换成 `NativeMenu.Create → AppendItem(10项) → Track → switch`；触发路径（左键/右键/键盘上下文）与 `GetCursorPos` 定位不变；`BootEnabled/ThemeMode` 每次显示时读取，与现值一致。

### 4.2 文件夹托盘：条目与背景，统一三功能

适用对象：内核内置 `kind:"folder"` 与 `dp.folder-tray` 实例（`cfg.IsFolder || cfg.Kind=="folder-tray"`；判定函数落在 `ResidentHost`/`WidgetWindow.Args`，见 §6.2）。

| 命中位置 | 条目 | 行为 |
| --- | --- | --- |
| 条目（`HasTarget` 且目标存在） | `打开` | `ShellBridge.ShellOpenPath(path)`：`ShellExecuteW(IntPtr.Zero, "open", path, null, null, SW_SHOWNORMAL)`；目录以资源管理器打开，文件走关联程序。 |
| 条目 | `复制到…` | `PickDestinationFolder` → `FileCopy.CopyInto(source, dest)`（重名追加 ` (2)`…，见 §5.2） |
| 条目 | `移动到…` | `PickDestinationFolder` → `FileMover.MoveInto(source, dest)`（重名 ` (2)`…，`into-self`/`target-missing` 拒绝） |
| 空白处（背景） | `打开` | `ShellBridge.ShellOpenPath(_folderPath)`（等价于打开当前文件夹） |
| 空白处 | `复制到…` | `PickDestinationFolder` → `FileCopy.CopyInto(_folderPath, dest)`（整夹复制） |
| 空白处 | `移动到…` | `PickDestinationFolder` → `FileMover.MoveInto(_folderPath, dest)`（整夹移动） |

- 三项永远全部呈现；无目标的条目（`HasTarget == false`，例如纯展示项）不弹菜单（维持 `HitTestItem` 的「无交互项不响应」规则）；`_folderPath` 为空或不存在时背景不弹（维持现状）。
- **不再调用** `IContextMenu`（`ShowForItem/ShowForFolderBackground`）给文件夹托盘；`ShellContextMenu` 仅作为「非文件夹外部组件/内置且无 `Shell` 能力」时的兼容路径保留（§4.3）。
- 选择取消（`IDCANCEL`/`E_FAIL`/用户空选区）= 无操作；不写日志错误级，只 `Log("folder-menu-cancel")`。
- 执行失败（`source-missing`/`target-missing`/`into-self`/`IO`/`UnauthorizedAccess`）保持 `FileMover` 语义：**不静默**，写 `host.log`（`folder-menu-op-fail op=move src=… dst=… err=…`）并刷新窗口状态（文件可能已被移动或未动）。是否需要 MessageBox 提示留给评审：建议**不做模态弹窗**（拖放同语义的移动当前也不弹窗），只记日志 + `RenderNow("menu-close")`。
- 执行成功且为「移动到」：触发一次 `RefreshContent()`（与现有 `menu-close` 后刷新一致）；「复制到」源列表不变，也做一次 `RenderNow("menu-close")` 以关闭菜单后的悬停/选中态清理。

### 4.3 非文件夹组件（外部组件/其他）——兼容路径

本次需求只约束「任务栏图标」与「文件夹托盘」；其他插件（如 `media-control`、第三方组件）的右键现状是「有 `Shell` 能力 → Shell 菜单；无 → 忽略/回退」，不在用户三功能约束内。规划口径：

1. 有 `Shell` 能力的外部组件：保留走 `ShellContextMenu.ShowForItem/ShowForFolderBackground`（经 `NativeMenu` 的会话与转发实现，不再自有静态字段）；`ShellContextMenu` 的 `ShowAndInvoke` 改为调用 `NativeMenu.Track`，`IContextMenu2/3` 句柄挂在 session 上。
2. 无 `Shell` 能力的外部组件：`context-menu-ignored` 不变。
3. 内置 `_external == null` 的实例只有 `cfg.IsFolder`（`kind` 为空或 `folder`）一种，全部归入 §4.2 三功能分支；不存在「内置非文件夹」实例，无需额外分支。判定建议落在 `WidgetWindow` 的 `IsFolderTray`：`_external == null`（内置文件夹）或 `_args.Kind == "folder-tray"`（外部插件实例），与 `ResidentHost.MigrateFolderTraysToWidget` 的迁移口径一致。
4. `ShowFallbackMenu`（内置精简菜单）仅保留给「`ShellContextMenu` 返回失败」的兜底，同样用 `NativeMenu` 构建；若评审认为文件夹托盘不应再出现 `在资源管理器中显示/刷新/退出`，兜底也改为三功能菜单（与 §4.2 同构）。**建议：兜底统一改为三功能**，让文件夹托盘的右键只有一种外观。

---

## 5. 三个动作的实现细则

### 5.1 打开（`Open`）

- `ShellBridge.ShellOpenPath(string path)`（新方法，`Interop/ShellBridge.cs`）：`Win32.ShellExecuteW(IntPtr.Zero, "open", path, null, null, Win32.SW_SHOWNORMAL)`；返回 `bool`（`ShellExecuteW` 返回 >32 视作成功）并写日志。
- 目录与文件的差异由 Shell 处理；无需 `CMF_EXPLORE` 语义。
- 替代原 `InvokeCommand` 路径（`info.hwnd = HWND.Null` 的既有坑点随之消失，因为不再走 `IContextMenu.InvokeCommand`）。

### 5.2 复制到 / 移动到

- `ShellBridge.PickDestinationFolder(IntPtr ownerHwnd, string title, out string selected)`：
  `SHCreateItemFromParsingName` 不需要以文件夹为参数；`IFileOpenDialog`（`CoCreateInstance`）→ `SetOptions(FOS_PICKFOLDERS|FOS_FORCEFILESYSTEM|FOS_PATHMUSTEXIST|FOS_NOCHANGEDIR)` → `SetTitle(title)` → `Show(ownerHwnd)` → `GetResult` → `GetDisplayName(SIGDN_FILESYSPATH)` → 校验 `Directory.Exists`。
  `IFileOpenDialog` 已列 `NativeMethods.txt`（L9）、`IModalWindow` L10、`SIGDN` L12、`FILEOPENDIALOGOPTIONS` L13 —— 通常无需新增 CsWin32 条目；若 `FOS_PICKFOLDERS` 未生成则补 `NativeMethods.txt`。
- `FileCopy.CopyInto(string sourcePath, string destFolder, out string destination, out string error)`（新，与 `FileMover` 同目录、同**同构**实现，作为独立文件 `Widgets/FileCopy.cs`，避免改动已验收的 `FileMover`）：
  - 与 `FileMover` 相同的路径规范化、`source-missing`/`target-missing`/`no-name`/`into-self` 检查、重名命名循环（`{stem} ({n}){ext}`，`n<=9999`）。
  - 复制实现：文件 → `File.Copy(src, dst)`；目录 → 递归复制（`Directory.CreateDirectory` + 枚举子项）；任何 IO/权限异常返回 `false` + `error`，**不回滚已复制内容**（与系统行为一致）；默认不保留源属性（不设只读），时间戳保留可用 `File.SetLastWriteTimeUtc`（可选，v1 不做）。
- 校验来源：菜单构建时已用 `HitTestItem` 得 `index` 与 `item.Path`；执行前再确认 `File.Exists(item.Path) || Directory.Exists(item.Path)`（目标可能已被别的进程改名/删除）→ 若消失，记日志并 `RenderNow`，不弹错。
- 审计：`host.log` 写 `folder-menu-op op=copy|move src=… dst=… result=ok|fail error=…`（含实例 id）。

### 5.3 与拖放 `FileMover` 的复用边界

- 「移动到」与拖放共用 `FileMover.MoveInto`（不重写逻辑）；
- 「复制到」不复用 `FileMover`（其语义是移动），但共享重名规则与错误码。可在 `FileMover` 抽出 `ResolveDestination(src, dstDir, out candidate, out error)` 给两者共用（**建议**，减少规则漂移；改动面小）。

---

## 6. 代码改造点清单（文件级）

| 文件 | 改动 | 阶段 |
| --- | --- | --- |
| `Interop/NativeMenu.cs` | **新**：`NativeMenu` + `NativeMenuSession` + `AppendItem/Separator/Track/ForwardForHwnd` + 会话注册表 | P1 |
| `Interop/ShellContextMenu.cs` | `ShowAndInvoke` 改用 `NativeMenu.Track` 与会话转发（删除 `_activeMenu2/3`）；`ShowForItem/ShowForFolderBackground` 签名保持；新增 `ShellOpenPath` 归属 `ShellBridge` | P1/P2 |
| `Interop/ShellBridge.cs` | + `ShellOpenPath`、`PickDestinationFolder` | P2 |
| `Widgets/FileCopy.cs` | **新**：`CopyInto`（与 `FileMover` 同构）；`FileMover` 可选抽出 `ResolveDestination` | P2 |
| `Widgets/FolderMenuActions.cs` | **新**：`ShowItemMenu(hwnd, owner, fullPath, screenX, screenY)`、`ShowBackgroundMenu(hwnd, folderPath, screenX, screenY)`，内部构建三功能菜单并执行 | P2 |
| `Widgets/WidgetWindow.cs` | `OnRButtonUp`（L2307-2373）分支：文件夹类（内置 `_external==null` 或外部 `Kind=="folder-tray"`）→ `FolderMenuActions.ShowItem/Background`；非文件夹外部 → 原 `ShellContextMenu`；`WndProc` L1484-1493 → `NativeMenu.ForwardForHwnd`；`ShowFallbackMenu` 视评审改为三功能或保留 | P1/P3 |
| `Widgets/TrayIcon.cs` | `ShowMenu()` L165-198 改用 `NativeMenu`；WndProc 加 `ForwardForHwnd` 分支；条目/文案/事件/命令号语义逐项保持 | P1 |
| `Native/Win32.cs` | 视需要补 `TMENU` 常量（`MF_*` 已有） | P1 |
| `NativeMethods.txt` | 若 `FOS_*`/`IFileOpenDialog` 相关符号未生成则补 | P2 |
| `publish/widget-v3/folder-tray/*` | **不改源码**；如后续 adopt「三功能」中的扩展（如「复制到」支持多选），再评估 | — |
| 文档 | `docs/context-menu-native-plan.md`（本文）、`docs/folder-tray-widget-design.md` §5.3 右键行、根 `docs/DESKTOPALLET_PRODUCT_RETHINK.md` §2.3 交互基线（右键条目的「插件可追加菜单项」是否保留需拍板，见 §9） | P0/P4 |

---

## 7. 安全与权限

1. **作用域**：不再依赖 `IContextMenu`，菜单构建前对 `item.Path` 做「必须等于当前实例作用域一级目名」校验（`item.Path` 来自 Core 的 `_scene.Items`，本身已是可信映射；仍再验存在性）。
2. **用户手势门**：菜单点击本身即用户手势（`TrackPopupMenuEx` 返回命中命令）；「复制到/移动到」的目标目录由系统选择器产生，属于用户显式授权。
3. **禁止范围**：不允许把目录移入/复制到自身子树（`into-self`）；目标不可写、源消失等返回失败不崩溃。
4. **不新增能力位、不改 `capabilities` 数值**；`FileOps` 能力在 Core 的菜单路径中作为「实例具备文件写语义」的前提（文件夹托盘已授予；若某实例未授予 `FileOps`，则不提供复制/移动项——见 §9 决策 D-2）。
5. **审计**：所有操作写 `host.log`（`folder-menu-op` / `menu-action-fail`）；不记录目标目录完整路径以外的敏感信息。

---

## 8. 实施阶段与验收

| 阶段 | 内容 | 验收 |
| --- | --- | --- |
| **P0 评审定稿** | 本文档过评审；拍板 §9 的 4 个开放项 | 决策记录回填本文 §9 |
| **P1 菜单基础设施** | `NativeMenu`；`TrayIcon` 迁移（内容逐字不变）；`WidgetWindow` 消息转发迁移；`ShellContextMenu` 会话化 | 任务栏图标菜单 10 项与现截图逐项一致（含勾选/禁用/分隔）；多次连续打开关闭无句柄泄漏；双托盘并发弹菜单 owner-draw 正常；`WM_DRAWITEM` 覆盖验证 |
| **P2 三功能动作** | `ShellOpenPath`、`PickDestinationFolder`、`FileCopy`、`FolderMenuActions` | 单测（零依赖 runner，Core/Host 现有测试风格）：`CopyInto` 重名 `(2)`/目录/文件/`into-self`/源缺失；`MoveInto` 复用回归；`FolderMenuActions` 构建的菜单恰好 3 项且文案=`打开`/`复制到…`/`移动到…`；选择器取消不产生副作用 |
| **P3 文件夹托盘接线** | `WidgetWindow.OnRButtonUp` 分支；兜底菜单统一 | 内置 `folder` 与 `dp.folder-tray` 两种实例：条目右键/空白右键均只出现三项；`打开` 对文件/文件夹/空白分别正确；`复制到`/`移动到` 后目标目录出现同名项（重名追加 `(2)`）、源位置按语义变化；目标选择取消无变化；`host.log` 有 `folder-menu-op` 记录 |
| **P4 收尾** | 文档同步（`folder-tray-widget-design.md` §5.3、重思 §2.3）、重新 `--pack`（如 manifest 未变可跳过）、AOT 发布脚本校验 | 构建 0 警告；已部署自检（`--list-widgets`、`--probe`）；回归清单全过 |

**回归清单（P3 必须逐项）**：双击打开、左键选中/拖拽、拖出到桌面/另一托盘（`FileMover`）、资源管理器拖入、整格滚动、外延工具区（标题/关闭/设置/透明度/缩放）、主题切换热更新、透明度滑条、多显示器/DPI、`WM_CONTEXTMENU`（Shift+F10/键盘菜单键）与右键同一菜单、菜单打开期间窗口不重绘错位、关闭菜单后悬停态清理（`RenderNow("menu-close")`）。

**构建/发布提示**（沿用现有链路）：`source environments/activate.sh` + 重定向 `DOTNET_CLI_HOME/NUGET_PACKAGES/TEMP`；`dotnet build DesktopPallet.sln -c Debug`；NativeAOT 需 `publish` 后手动 MSVC `link.exe @link.rsp`，并注意工作区 Low IL 限制（嵌入/Win+D 验证需复制到 `%LOCALAPPDATA%`，Medium IL）。

---

## 9. 待评审开放项（建议默认值）

| 编号 | 问题 | 建议默认 |
| --- | --- | --- |
| D-1 | 文案是否带省略号：`复制到` vs `复制到…`、`移动到` vs `移动到…`？系统规范上「打开对话框」应在文案带 `…` | 默认与系统一致：`打开`、`复制到…`、`移动到…`；若用户要求严格三字则去掉省略号（仅文案常量改动） |
| D-2 | 文件夹托盘**未授予** `FileOps` 的实例（理论上不存在，迁移后均已授予）或第三方 `folder-tray` 包只授 `File` 未授 `FileOps` 时，是否仍显示复制/移动？ | 建议：菜单**始终显示三项**，执行时若缺 `FileOps` 则「复制到/移动到」被禁用（`MF_GRAYED`）并记日志；避免出现「看起来有三项但点了没反应」 |
| D-3 | 空白处右键的三功能是否也完全替换「系统背景菜单」（刷新/新建/粘贴/属性）？ | 是——用户原文「文件夹插件的右键菜单只提供三个功能」，空白处同样只留三项；背景「打开」= 打开当前文件夹 |
| D-4 | 失败是否提示用户（MessageBox）？ | 建议不弹窗，仅 `host.log` + 状态刷新，与拖放失败语义一致；如需提示可后续在 `FolderMenuActions` 统一加 |
| D-5 | 其他插件（如 `media-control`）的右键是否也纳入「统一原生实现」？ | 文本已覆盖（走同一 `NativeMenu` 会话/转发），条目维持其现有 `Shell` 能力路径不变 |

---

## 10. 风险与回退

| 风险 | 缓解 |
| --- | --- |
| `TrackPopupMenuEx` 阻塞期间 owner 窗口收不到消息导致「点击外部不消失」 | 沿用现有 `PostMessage(hwnd, 0, 0, 0)` 手法；在 `Track` 的 `finally` 中保证 `DestroyMenu` |
| `IContextMenu2/3` 消息转发会话错配（多窗口并发） | 改为按 owner hwnd 的会话字典；菜单关闭即注销；`ForwardForHwnd` 未命中返回 false 走 `DefWindowProcW` |
| 长耗时复制/移动（大目录）阻塞 UI 线程（`Track` 返回后在 WndProc 内同步执行） | 与拖放 `FileMover` 现状同口径（同步执行）；若评审要求不阻塞，可在 `FolderMenuActions` 用 `Task.Run` 执行并在完成后 `PostMessage` 刷新（阶段 P4 可选增强） |
| `IFileOpenDialog` 在无激活上下文的 `WS_EX_NOACTIVATE` 窗口上 `Show(owner)` 表现异常 | `ShellBridge` 已有 `IFileOpenDialog` 成功用例（`pickFolder` 经 `DialogWindow`）；菜单动作上直接以 `WidgetWindow` hwnd 为 owner 传 `Show`，P2 先做 spike 验证；失败则回退 `SHBrowseForFolder` |
| 动态能力/旧包兼容（旧 `folder-tray.zip` 未重打包） | 菜单行为在 Core，与包版本无关；旧包同享三功能 |
| 回归遗漏（右键是高频交互） | §8 回归清单 + 临时 `--context-menu-dump` 诊断开关（可选，P4 前不进发布） |

**回退键**：`FolderMenuActions` 仅在 `WidgetWindow.OnRButtonUp` 一个分支被调用；如需临时回退到 Shell 菜单，在该分支恢复 `ShellContextMenu.ShowForItem/ShowForFolderBackground` 即可（`NativeMenu` 基础设施无破坏性，可保留）。

---

## 11. 参与文件一句话索引

- 菜单 UI：`src/DesktopPallet.Host/Interop/NativeMenu.cs`（新）、`ShellContextMenu.cs`
- 任务栏：`src/DesktopPallet.Host/Widgets/TrayIcon.cs`
- 文件夹托盘：`Widgets/WidgetWindow.cs`（L1484-1493、L2307-2373、L2376-2417）、`Widgets/FolderMenuActions.cs`（新）、`Widgets/FileCopy.cs`（新）、`Widgets/FileMover.cs`
- Shell/IO：`Interop/ShellBridge.cs`、`Native/Win32.cs`、`NativeMethods.txt`
- 文档：`docs/folder-tray-widget-design.md` §5.3、`docs/DESKTOPALLET_PRODUCT_RETHINK.md` §2.3
