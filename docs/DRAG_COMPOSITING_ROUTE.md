# 托盘拖动合成链路改造方案（Drag Compositing Route）

> 定位：本文评估「扩大画布裁切/外扩 `SetWindowRgn`」为何无法解决低性能设备拖动不跟手与被裁切，并给出更底层的替代方案。
> 状态：**方案 A 已证伪；方案 B（局部窗口 + 静态区域 + DWM 原子平移）已实施并部署**（2026-12-30，AOT SHA256 `b9f4254d…861c2`）。基线为 V0.5.2 代码树（`c6f9bd3`）。
> 方案 A 备份：`E:/系统工具/DesktopPallet/backup/pre-dcomp-offset/f90dfae4…94ed2`；方案 A 失败备份：`backup/fullscreen-dcomp-offset`。结论与落地见 §6。

## 0. 结论先行

扩大裁切区（`SyncWindowRegion` 中的 `grow`，上限 24px）只能对冲**固定幅度**的边缘裁切，而低性能设备的问题由两条与幅度无关的机制决定：

1. **两条独立提交通道仍在**：Win32 窗口区域（`SetWindowRgn`）与 DComp 交换链帧（`Present(1)`）不处于同一个 DWM 合成事务。两者相位错开时，无论区域放大多少，都可能出现「区域已到新位置、画面仍是旧位置」的硬切。
2. **拖动帧的端到端延迟随设备性能线性放大**：每帧 `WM_MOUSEMOVE` 都在 UI 线程同步执行全屏 D2D 清屏 + 场景签名拼串 + `CreateRoundRectRgn`/`SetWindowRgn` + `Present(1)`；无硬件 D3D11 时 `RenderDevicePool` 回退 WARP 软渲染，单帧耗时可轻易超过 16.7ms，鼠标消息被合并，托盘视觉位置滞后光标 `v × 延迟`。放大裁切区对此毫无作用。

**更底层的方向**：把「移动托盘」从「逐帧 CPU 重绘全屏画布 + 重建窗口区域」降为「DComp 视觉层 `SetOffsetX/Y` 的原子合成属性更新」——窗口矩形与窗口区域都不再逐帧变动，交换链缩到托盘尺寸，移动过程零 D2D 重绘、零 `Present`、零 `SetWindowRgn`，裁切外扩 `grow` 一并取消。

---

## 1. 根因分解（代码位置与量化）

### 1.1 元素化之后残留的第二条通道

`WidgetWindow.Create`（`WidgetWindow.cs:369-375`）创建主屏全屏窗口（`WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_NOREDIRECTIONBITMAP`），`Initialize`（`:483`）以 `_canvasW × _canvasH` 建全屏交换链，创建后永不 `SetWindowPos`。托盘矩形只是画布内元素 `_curX/_curY/_curW/_curH`。

为避免全屏画布盖住桌面图标/右键，`SyncWindowRegion()`（`:228-257`）用 `CreateRoundRectRgn` + `SetWindowRgn(_hwnd, rgn, true)` 把窗口可见/命中区限定为托盘矩形；`RenderNow`（`:1159`）在绘制前调用它，而 `_renderer.Draw(_scene)` → `RenderFrame.End` → `GlassSurface.EndFrame()`（`GlassSurface.cs:113-117`）才执行 `_swapChain.Present(1, None)`。

| 通道 | 提交对象 | 提交时机 | 是否事务一致 |
| ---- | -------- | -------- | ------------ |
| Win32 窗口区域 | `SetWindowRgn`（`NtUserSetWindowRgn`，窗口管理器侧 region） | `RenderNow` 开头 / `ApplyContinuousGeometry` 末尾 | 否 |
| 合成内容 | DComp visual 的 `IDXGISwapChain1` + `Present(1)` | `WidgetRenderer.Draw` 末尾 | 否 |

Windows 不提供把 `SetWindowRgn` 与 DComp `Present` 合并为同一 DWM 帧的原子接口。历史上尝试过的 `DwmFlush`（12-25）只做等待，不能消除相位差，已回退。当前 `grow = ceil(clamp(10 × uiScale, 4, 24))`（`:234`）是给这个相位差加容差，不是消除它。

**定量判据**：拖动速度 `v`（px/s）、实际合成帧率 `F`，相邻两帧托盘位移 `Δ = v / F`。弱设备上 `F` 降到 15–20 fps 时，以 `v = 800 px/s` 计 `Δ ≈ 40–53px`，已远超 `grow ≤ 24px`；`v` 再快或 `F` 再低，被裁切必然复现。

### 1.2 逐帧 UI 线程关键路径

`PressMode.MoveTray` 每收到一次 `WM_MOUSEMOVE`（`WidgetWindow.Input.cs:274-300`）同步执行：

1. `GetCursorPos` + `TrayLayoutGuard.ClampMove`（`TrayLayoutGuard.cs:164-204`，每次分配 `List<TrayRect>` 并做最多 3 轮互斥迭代）；
2. `ApplyAnimatedGeometry()` → `ApplyContinuousGeometry(false)`（`WidgetWindow.cs:960-1027`）：置 `_sigDirty`、`TrayChrome.Compute`、`SyncWindowRegion()`；
3. `RenderNow("move-drag")`（`:1151-1216`）：再次 `SyncWindowRegion()`、`BuildExternalSignature()`（`:1084-1149`，逐字段拼整份场景字符串）、`_renderer.Draw(_scene)`；
4. `RenderFrame.Begin` → `GlassSurface.BeginFrame()` 执行 `Dc.Clear(0,0,0,0)` **清空整张主屏交换链**；D2D 绘制托盘；`RenderFrame.End` → `Present(1)`。

固定 `Present(1)` 把可见时刻钉在下一个 VSync/DWM 合成；DWM 队列积压或 2-buffer FlipSequential 缓冲未回收时，呈现线程反压 UI 线程，出现丢帧与 `WM_MOUSEMOVE` 合并（`GetCursorPos` 直读最新光标，因此表现为「跳着跟、慢半拍」而非累积漂移）。

### 1.3 全屏交换链在低性能设备上的放大效应

- `GlassSurface.CreateSwapChain`（`GlassSurface.cs:69-85`）：BGRA8 预乘 alpha、2 buffer、主屏尺寸。2560×1440 约 14.7 MB/缓冲、29.5 MB/托盘；4K 约 66 MB/托盘；6 个托盘合计 177–396 MB 仅交换链缓冲。
- 每帧 `Clear` 覆盖全屏像素（2560×1440 ≈ 3.7M px/托盘），实际托盘通常只占其中 5%–15%。
- `RenderDevicePool`（`RenderDevicePool.cs:41-50`）在 `D3D11CreateDevice(Hardware)` 失败时回退 `Warp` 软渲染。一旦落到 WARP，全屏清屏 + DComp 合成 + 每帧 region 重算足以把拖动帧率压到个位数。`_diag.RendererInit` 已记录 `d3d=hardware|warp`，可直接用于现场判据。

### 1.4 症状与机制的对应关系

| 用户可见症状 | 直接机制 | `grow` 是否有效 |
| ------------ | -------- | --------------- |
| 拖动时托盘滞后光标、一顿一顿 | UI 线程逐帧全屏重绘 + `SetWindowRgn` + `Present(1)` 反压，鼠标消息合并 | 无效 |
| 托盘边缘/内容被一条硬边切掉 | 区域与交换链帧不同 DWM 批次；或新位置位移 `Δ > grow` | 仅在 `Δ ≤ grow` 时缓解，弱设备失效 |
| 贴边高亮框被裁 | 原 `SetWindowRgn` 不含 lens 外扩余量（`9000317` 引入 `grow`） | 仅此一项有效 |

---

## 2. 候选底层方案对比

| 方案 | 核心机制 | 消除区域/内容双通道 | 消除逐帧全屏重绘 | 改动量 | 主要风险 |
| ---- | -------- | ------------------- | ---------------- | ------ | -------- |
| **A（推荐）** | DComp 视觉层承载托盘，`SetOffsetX/Y` 移动；取消逐帧 `SetWindowRgn`；交换链缩至托盘尺寸 | ✅ | ✅（移动拖动） | 中 | 需先验证 WorkerW 子窗口无区域时 alpha 能否透出桌面图标 |
| B | 在 A 基础上用 `IDCompositionAnimation` / 合成线程驱动偏移插值 | ✅ | ✅ | 中+ | 动画插值会引入额外延迟，仅适合松手吸附，不适合光标直跟 |
| C | 回到托盘大小窗口 + `SetWindowPos` 移动 | 部分（窗口矩形即内容边界，但两通道重现） | ❌ | 大 | 12-25 已证伪：窗口矩形与画布内容批次错位，拖左/上跳变 |
| D | 保守止血：`Present(0)`、拖动态跳过签名、交换链缩小、`SetWindowRgn(..., false)`、限频拖帧 | ❌（只缩短延迟） | 部分 | 小 | 仍非原子提交，极低帧率下仍可能裁切，属缓解非根治 |
| E | 全部托盘共享 1 个全屏窗口 + 1 个交换链 + 多 DComp visual | ✅ | ✅ | 很大 | 生命周期/输入路由/互斥/命中体系整体重写 |

### 方案 A 详细设计（推荐）

**窗口层**：保持「窗口矩形固定为主屏、永不 `SetWindowPos`」；**移除 `SyncWindowRegion`、`_rgn*`、`RegionWasReset`、`_rgnProbe` 及 `grow`**。可见边界由托盘 D2D 面板自身的圆角 alpha 与 lens 覆盖层决定，不再有外部 GDI 区域裁剪——`grow` 所解决的问题从根上消失。输入边界仍由 `WM_NCHITTEST` 返回 `HTTRANSPARENT` 控制（`:1635-1643`）。

**视觉树与交换链**（`GlassSurface.cs`）：
- `CreateTargetForHwnd(hwnd, true)` 的 root visual 下挂一个托盘 visual（`IDCompositionVisual`），承载交换链；
- 交换链尺寸从「主屏全屏」缩为「托盘最大外接尺寸」（如 `WidgetGeometry.PanelWidth/Height(metrics, maxCols/maxRows)` + lens 外扩余量），`ResizeBuffers` 仅在 DPI/网格度量变化时发生；
- `WidgetRenderer.Draw` 改为在**托盘局部坐标**绘制（`FrameLeft/Top` 从绘制偏移退化为命中换算偏移），`Dc.Clear` 只清小尺寸缓冲区。

**移动拖动路径**（`WidgetWindow.Input.cs:274-300`）：
- `_curX/_curY` 更新后调用 `_trayVisual.SetOffsetX((_curX - CanvasOffsetX) / dipScale)`、`SetOffsetY(...)`、`DcompDevice.Commit()`；
- **不调用 `RenderNow`、不调 `Present`、不调 `SetWindowRgn`**；`SetCursor` 与 `ClampMove` 保留；
- DComp 属性提交是单一事务，由 DWM 在下一合成帧原子落地，端到端延迟约等于一次 `WM_MOUSEMOVE` → `Commit()` IPC + 1 个 DWM 帧，与 D2D 耗时、WARP 性能解耦。

**缩放拖动路径**（`ApplyFreeResizeFromDrag`，`WidgetWindow.Input.cs:394+`）：
- 尺寸变化时仍需 D2D 重绘小尺寸交换链 + `Present`，但无 `SetWindowRgn`；若交换链本身按最大托盘尺寸预留，拖动期不触发 `ResizeBuffers`；
- 圆角由 D2D 面板 alpha 保证，不需区域圆角；溢出 lens 在缓冲区余量内绘制，不被裁切。

**命中与坐标同源**：`WM_MOUSEMOVE`/`WM_LBUTTONDOWN` 的 `lParam` 是画布坐标，换算成托盘局部坐标需减去 `_curX - CanvasOffsetX`、`_curY - CanvasOffsetY`；DisplayList 全部登记在局部坐标，命中/绘制/高亮仍读同一张表，满足 `ARCHITECTURE.md` §4 不变量 4。

**需清理的现有代码**：`SyncWindowRegion`、`RegionWasReset`、`_regionSynced/_rgnL/T/R/B/_rgnRad/_regionCheckAt/_rgnProbe`、`grow` 注释与计算；`RenderNow` 开头与 `ApplyContinuousGeometry` 末尾的 `SyncWindowRegion()` 调用；`WM_WINDOWPOSCHANGED`/`WM_STYLECHANGED` 中强制重应用区域的处理（2026-12-26 引入）。

### 关键前置验证（决定方案 A 能否直接落地）

2026-12-25 的记录显示：全屏画布窗口作为 WorkerW 子窗口排在 `SHELLDLL_DefView` 之上时，曾出现「看不到桌面图标、唤不出右键菜单」，当时归因于 z 序并引入 `SetWindowRgn` 解决。但按 DComp 原理，`WS_EX_NOREDIRECTIONBITMAP` + 预乘 alpha 交换链的透明像素应可透出下层图标；该现象是否确由「无 Win32 区域时 DWM 对 WorkerW 子窗口做不透明合成」导致，**尚未用受控实验证实**。

**30 分钟最小 spike**：只改一个托盘，临时移除 `SyncWindowRegion` 调用与 `grow`，其余不动，检查透明区域桌面图标是否可见、桌面右键是否可用。
- **通过** → 直接实施方案 A，彻底删除区域虚拟化。
- **不通过** → 说明该宿主层级下 DWM 必须有 Win32 区域才能透出桌面；此时有两条退路：
  1. **A′（低性能设备模式）**：保留 `SetWindowRgn`，但改为「按下时设一次覆盖拖动范围的矩形、松手时收窄为托盘矩形」，拖动期不逐帧重建区域。代价是拖动期间该矩形内的桌面图标被短暂遮挡，但裁切与跟手问题解决；
  2. **D（保守止血）**：维持现有区域机制，落地 §2 方案 D 的延迟削减项，并把「低性能设备」检测（`d3d=warp` 或拖动帧 >20ms）作为降级触发条件。

---

## 3. 取证与验收判据

改造前先补测量，避免把症状误判为根因：

| 测项 | 落点 | 判据 |
| ---- | ---- | ---- |
| 渲染后端 | `_diag.RendererInit`（已有） | 是否 `d3d=warp`；WARP 下问题应显著更重 |
| 拖动帧耗时分解 | `WM_MOUSEMOVE` 入口、`SyncWindowRegion`、`BuildExternalSignature`、`Draw`、`EndFrame` 打点（可挂现有 `host.log` 开关） | 弱设备上单帧是否 >16.7ms，瓶颈落在 region / Draw / Present 哪一项 |
| 区域与内容相位 | 拖动中定期 `GetWindowRgn` + 读回 `_curX/_curY` 与画面实际位置 | 是否存在区域领先/落后内容 1 帧以上 |
| 输入延迟 | `UiThreadWatchdog` 扩展拖动帧 >16ms / >33ms 统计 | 改造后慢帧占比与 P95 延迟显著下降 |

**方案 A 验收**：
1. 移动拖动全程只调用 `SetOffsetX/Y` + `Commit()`，`RenderNow` 调用次数为 0（日志/计数器可证）；
2. 无 `grow`、无 `SetWindowRgn` 逐帧调用，贴边 lens 与圆角不再被切；
3. 桌面图标可见、桌面右键可用、托盘外点击穿透正常；
4. 拖动过程中 `WM_MOUSEMOVE` → 视觉位置更新的 P95 延迟 ≤ 1 个 DWM 帧（60Hz 下约 16.7ms），WARP 软渲染下仍能连续跟手；
5. 命中/绘制/高亮同源与 `GRID_PROTOCOL_ROUTE.md` §4 红线保持兼容。

---

## 4. 与现有路线的一致性

- 不破坏 `ARCHITECTURE.md` §4 不变量 2（托盘元素化）：窗口仍固定全屏、托盘仍是元素，只是把「元素的位置实现」从 CPU 重绘下沉到 DComp 视觉属性；`GetOtherTargetRects` 仍读 `_cur*`。
- 与 `GRID_PROTOCOL_ROUTE.md`（网格规范）正交：本文只改合成与坐标原点，不改格模型与 DisplayList 同源口径；局部坐标转换集中在一处即可。
- 与 `PROVIDER_RUNTIME_ROUTE.md`（provider 承载）正交。
- 风险边界：方案 A 涉及窗口层级与 DWM 合成行为；已按用户拍板直接全量替换，保留旧宿主备份供即时回退。

## 5. 实施记录（2026-12-30）

| 文件 | 改动 |
| ---- | ---- |
| `Rendering/GlassSurface.cs` | 新增 `SetVisualOffset(x, y)`：`IDCompositionVisual.SetOffsetX/Y` + `Commit()`，去重跳过重复偏移；对话框恒为 0 偏移 |
| `Rendering/WidgetRenderer.cs` | 转发 `SetVisualOffset`；更新局部坐标注释 |
| `Widgets/WidgetWindow.cs` | 删除 `SyncWindowRegion` / `RegionWasReset` / `_rgn*` / `grow`；新增 `TrayPad` 与 `SyncTrayVisualOffset`；交换链由全屏缩为 `_curW/H + 2×TrayPad` 并在 `RenderNow` 按需 `EnsureCanvas`；`FrameLeft/Top = TrayPad`；坐标换算拆为 `CanvasToElem`（窗口客户区→元素内）、`ElemToCanvas`（元素内→局部交换链）、`ClientToSurface`（窗口客户区→局部交换链）；移动拖动/纯位移动画改走 `SyncTrayVisualOffset` |
| `Widgets/WidgetWindow.Input.cs` | `OnLButtonDown` / `OnMouseMove` / `OnLButtonDblClk` / `OnRButtonUp` 中渲染/命中/浮层坐标统一经 `ClientToSurface`；移动拖动分支只调 `SyncTrayVisualOffset` |
| `Rendering/WidgetScene.cs`、`TrayChrome.cs` | 注释口径同步为局部交换链坐标 |
| `docs/ARCHITECTURE.md` | §4 不变量 2 更新为「合成下沉」 |

验证：Debug / Release 均 0 警告 0 错误；NativeAOT 产物 6,815,744 B（`f90dfae4…94ed2`）；6 个官方插件 `--lint` 全过；部署后宿主 PID 16264 与 6 个 provider 均 `Responding=True`。

**目视结果（用户反馈）：失败** —— "看不到桌面图标，甚至每次只能看到一个托盘窗口"。证实 DWM 对 `WS_EX_NOREDIRECTIONBITMAP` 全屏 WorkerW 子窗口的遮挡判定基于 Win32 窗口矩形/区域，而非 DComp 像素 alpha：N 个全屏窗口在 `SHELLDLL_DefView` 之上层层全屏遮挡，既盖住图标，也让最上层托盘盖住其余全部托盘。§2 的 spike 假设不成立。

---

## 6. 方案 B：局部窗口 + 静态区域 + DWM 原子平移（已实施）

### 6.1 原理

把「窗口矩形」从主屏全屏缩为托盘自身矩形 + 四周 `TrayPad`，并让 `SetWindowRgn` 从「逐帧随元素矩形动态重建」变为「紧贴托盘面板完整圆角轮廓的静态区域」（`(TrayPad−1, TrayPad−1, TrayPad+_curW+1, TrayPad+_curH+1)`，半径 `Fluent2.CornerPanel×uiScale+1`，仅 1px 抗锯齿余量；首次初始化或尺寸变化时重建）。三条关键性质同时成立：

1. **可见性**：窗口只覆盖自身托盘范围，桌面图标与其他托盘窗口均不被遮挡；圆角外与 `TrayPad` 留白内 `HTTRANSPARENT` 穿透点击。
2. **零相位差**：平移时区域作为窗口固有属性随 `SetWindowPos` 由 DWM 原子携带，不再存在「独立 SetWindowRgn 通道 vs DComp Present 通道」的错拍；缩放时窗口尺寸、区域、交换链同批提交。
3. **零重绘移动**：`PressMode.MoveTray` 与纯位移动画只发一次 `SetWindowPos(SWP_NOSIZE | SWP_NOCOPYBITS | SWP_NOZORDER | SWP_NOACTIVATE)`，无 D2D 绘制、无 `Present`、无 `SetWindowRgn`、无签名拼串；DComp 视觉偏移恒为 0。

### 6.2 坐标与几何

- `TrayPad = ceil(clamp(28 × uiScale, 12, 56))`，覆盖 lens 外扩与贴边高亮描边；交换链 = 窗口客户区 = `_curW/H + 2×TrayPad`。
- `_scene.FrameLeft/Top = TrayPad` 恒定；`CanvasToElem(cx,cy) = (cx − TrayPad, cy − TrayPad)`，`ClientToSurface(cx,cy) = (cx, cy)`，绘制/命中/DisplayList/FontPopover 全部同源。
- 窗口屏幕位置 = `(_curX − TrayPad, _curY − TrayPad)`；WorkerW 子窗口模式下经 `ScreenToClient(_embedParent)` 实时换算为父窗口客户区坐标。

### 6.3 改动清单

| 文件 | 改动 |
| ---- | ---- |
| `Widgets/WidgetWindow.cs` | 窗口创建与 `DesktopProbe.Embed` 改为局部矩形；新增 `CalcTrayPad` / `SyncWindowPosition` / `SyncWindowRegion`（静态圆角）；`SyncTrayVisualOffset` 全量替换为 `SyncWindowPosition`；`ResyncCanvasRect` 不再重设全屏窗口；DPI 变化同步 `_trayPad` |
| `Widgets/WidgetWindow.Input.cs` | 移动拖动改走 `SyncWindowPosition`；坐标换算注释更新 |
| `Rendering/GlassSurface.cs`、`WidgetRenderer.cs` | 移除不再需要的 `SetVisualOffset`（DComp 视觉偏移恒为 0） |
| `docs/ARCHITECTURE.md` | §4 不变量 2 更新为「局部窗口 + 静态区域 + DWM 原子平移」 |

### 6.4 验证

Debug / Release 0 警告 0 错误；NativeAOT 产物 6,816,256 B（`b9f4254d…861c2`）；6 个官方插件 `--lint` 全过；宿主 PID 21056 与 5 个已配置托盘的 provider 均 `Responding=True`。**待用户目视验收**：桌面图标可见性、桌面右键、多个托盘同时可见、拖动跟手与边缘裁切、点击/悬停/字号浮层/缩放吸附。

### 6.5 裁切范围收紧（2026-12-30 13:50）

用户反馈截图存在托盘外的多余裁切区。将 `SyncWindowRegion` 从整个窗口 `(0,0,_winW,_winH)` 收紧为紧贴托盘面板轮廓的圆角矩形（1px 抗锯齿余量）；同时以 `_regionSynced` 保证首次初始化必设区域（此前若初始化尺寸恰好未变会漏设，导致矩形白块）。仅改裁切区域，窗口几何、渲染与交互不变。AOT SHA256 `b35bf098…5d322`，旧宿主备份 `backup/pre-tight-clip/`；Debug/Release 0 警告 0 错误，6 个插件 `--lint` 全过，宿主 PID 4260 + 5 个 provider 均 `Responding=True`。**待用户目视验收**：裁切边界是否紧贴托盘轮廓且托盘本体与边缘完整。
