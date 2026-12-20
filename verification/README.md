# 界面回归验证（V3.0 / WinUI 3）

以 **WinApp CLI** 为主：

- `winapp run src/DesktopPallet.WinUI/DesktopPallet.WinUI.csproj --detach` 构建并启动宿主；
- `winapp ui list-windows / inspect / invoke` 用 UI Automation 断言窗口、稳定 `AutomationId` 和按钮行为；
- UIA 覆盖不到的真实输入（双击打开、滚轮整格滚动、空区拖动、右键原生菜单）用 `mouse.py`（ctypes `SetCursorPos` + `mouse_event`，Per-Monitor V2 DPI 感知）补测；
- 全部测试在临时 `DESKTOPPALLET_HOME` 下进行，组件包从 `publish/widget-v3/*.zip` 复制，配置只写在临时目录，不触碰真实部署。

## 运行

```bash
python verification/verify.py                       # winapp run 项目模式（默认）
python verification/verify.py --exe <DesktopPallet.exe>   # 直接指定已发布 exe
python verification/verify.py --widgets <dir> --keep      # 指定组件包目录 / 保留临时 HOME
```

需要 Python 3、WinApp CLI 0.8+、.NET 10 SDK（脚本自动把 `DOTNET_ROOT`/`PATH` 指向工作区 `.tools/dotnet10`）。
退出码 0 表示全部断言通过；输出以 `[PASS]` / `[FAIL]` / `[WARN]` 标注。

## 覆盖项

| 类别 | 断言 |
| --- | --- |
| 启动 | `winapp run` 成功、出现两个 `DesktopPallet Tray` 窗口 |
| UIA | 文件夹托盘 `tray-item-0..2` / `tray-close` / `tray-settings` / `tray-title`；系统资源托盘条目、关闭、设置；标题文本与 Shell 图标 Image |
| UIA 命令 | `invoke tray-settings` → 设置帧左上返回槽位 `tray-slot-topLeft`；`invoke tray-close` → 窗口消失 |
| 组件管理 | 托盘菜单 → `组件管理`；两栏 `manager-components` / `manager-instances`；`instance-action:<id>` 关闭后仍显示「启动」与「配置保留」，`visible=false`；再启动恢复 `visible=true` 并重建托盘 |
| 真实鼠标 | 双击条目 → `tray-open-item`；滚轮整格 → 条目位置变化；空区拖动 → `tray-move-commit` |
| 日志 | 组件加载 2 个、`backdrop-support acrylic=True mica=True`、无 `unhandled:` / `widget-load-error:` |

控件 `AutomationId` 定义在产品代码中（`AutomationProperties.SetAutomationId`），测试不向产品注入任何测试专用代码。
