# 托盘锚定 + 四边缩放无跳变：专题研究与验证方案

> 创建：2026-12-25　分支：rebuild-r2（HEAD 8811106）　状态：研究稿 + 验证计划
>
> 关联：`docs/MIGRATION_ROADMAP.md`（r1 双层模型：格=物理单位、元素=视觉单位）、
> `.workbuddy/memory/2026-12-25.md`（11:04 撤销的 S1 拆提交实验记录）。

---

## 0. 结论摘要

这不是单点 bug，而是 **Windows 8+ DWM 对“同时移动原点 + 改变尺寸”的窗口矩形缺乏原子合成能力** 的结构性问题，已被大量 Win32 自绘窗口（尤其 DirectComposition + `WS_EX_NOREDIRECTIONBITMAP`）公开先例证实：

- 拖右/下（窗口左上角不动，只改尺寸）基本无跳变；
- 拖左/上（左上角与宽/高同时变化）时，旧客户区位图被 DWM 平移一格、再由新帧拉回，即“平移—瞬间变大—弹回”。

**核心主张**：不能继续在“每 tick 一次 Present + SetWindowPos + DwmFlush”的提交模型里调参（已被社区与自身实验证明无效甚至放大）；应从两层重新设计：

1. **定位层**：锚定对象从“窗口外框边”改为“桌面网格单元（显示区）”，统一到网格坐标系。
2. **尺寸变化层**：缩小时不改内容重排，改为**固定逻辑画布 + 相机裁剪**；窗口矩形变化只改变裁剪视口。

---

## 1. 问题模型

设托盘外框 \(R=(x,y,w,h)\)，桌面网格原点 \(O\)，外延 \(extX/extY\)，当前列/行 \(c,r\)。

- 拖右/下：\(x,y\) 不动，只改 \(w,h\)。
- 拖左：锚定右边 \(Right=x+w\) 不变，\(x'=Right-w'\)；拖上：锚定底边 \(Bottom=y+h\)，\(y'=Bottom-h'\)。
- 拖左/上时 `SetWindowPos` 同时执行“移动 + 改尺寸”；DWM 的旧客户区 BitBlt 默认以左上角为基准，与新内容以右/下为锚相反，故出现错位帧。

### 1.1 DesktopPallet 现状映射（rebuild-r2 @ 8811106）

| 位置 | 现状 | 风险 |
|---|---|---|
| `WidgetWindow.SetWindowGeometry` L723–740 | 缩放路径加 `SWP_NOCOPYBITS` | 只压住 Win32 层 BitBlt，压不住 DWM 层 |
| `WidgetWindow.OnSnapAnimTick` L2296–2325 | 15ms 定时器，每 tick `RenderNow → SetWindowPos → DwmFlush`；拖左/上时原点与尺寸同时变 | **放大源**：把一次整格跳变拆成多帧“移动+放大”动画，每帧踩 DWM 左/上补偿 |
| `WidgetWindow.ApplyAnimatedGeometry` L846–871 | `AnimCellWidth = GridWidth / Columns`，窗口每动画一像素格子尺寸就变一次 | 网格整体重排，与 DWM 补偿叠加成“平移+瞬间变大” |
| `WidgetWindow.ApplyResizeFromDrag` L2156–2232 | 锚定边取 `start.Right / start.Left`（外框屏幕坐标） | 锚定坐标系 ≠ 放置坐标系 |
| `TrayLayoutGuard.ResolvePlacement` L77–88 | 外框 = 网格点 − 外延 | 与外框边锚定存在 2/5 格外延错位 |
| `ShellWindow` WM_NCCALCSIZE L55 / `WidgetWindow` L1754 | 托盘 `UsesShellChrome=false`，不接管 WM_NCCALCSIZE，无 `WVR_VALIDRECTS` | 失去“原地保留旧客户区像素”的自动保护 |
| `GlassSurface` L73–89 / L138–156 | `CreateSwapChainForComposition` + flip 模型；`Present(1)` 与 `SetWindowPos` 两个异步提交 | 二者可能落在不同合成周期 |

---

## 2. 同类案例与公开实现（检索结果）

| 来源 | 结论/证据 | 启示 |
|---|---|---|
| Stack Overflow：《How to smooth ugly jitter/flicker/jumping when resizing windows, especially dragging left/top border》（53000291 / 65522932） | 拆成 Win32 `SetWindowPos` 内部 BitBlt 与 **DWM 层 BitBlt** 两层根因；DWM 层无 100% 方案 | `SWP_NOCOPYBITS` / `WVR_VALIDRECTS` 只解决第一层 |
| Rune issue #2113《Windows: steady live resize by syncing each drag frame with the window's size step》 | DComp flip swapchain 帧与窗口新尺寸落在不同合成；`Present(1)`/DwmFlush 时序调整无效，偏移 DComp root 更糟；可行路径是 redirection surface（WM_PAINT 内绘制）或私有 resize synchronization。实测普通路径左/上拖锚定边稳定帧仅 55–61% | 证明 `DwmFlush`/每 tick 提交方向错误 |
| Electron 2025《Tech talk: window resize behavior》（Chromium crrev 7115438 / 7156576） | `IDXGISwapChain1::Present1` 与 `IDCompositionDevice::Commit` 独立异步，旧 viewport 会在一帧内露出旧像素；修复是裁剪/视口逻辑 | 画布比窗口大只做裁剪本身会带来旧区域暴露 |
| Magpie issue #1071（窗口化缩放） | `EnableResizeLayoutSynchronization` + `GetResizeDCompositionSynchronizationObject` + `IDCompositionDesktopDevicePartner6::SynchronizedCommit` 可让 DWM 等布局完成；Win10 不可靠、Win11 22H2+ 稳定；混合 GPU 下 GDI 仍闪 | 私有接口违反 COM IID 约定、版本敏感，不作产品依赖 |
| MS Learn Q&A《Live resize of transparent D3D11/WUC window causes swap chain content to stretch/shrink from left/top edges》（2026） | 合成器先应用 visual 新尺寸，交换链旧缓冲未 Present，`Stretch=Fill` 把旧 buffer 拉伸一帧；建议 `Stretch=None`+左上对齐、`SetSourceSize` | 与本案“瞬间变大”同构 |
| WinUI 3 issue #5148《How to remove the flickering of WinUI3 Window on resizing》 | 长期问题；WinUI 3“独立 swapchain 丢给 DWM”；微软 2026-05 确认平台层修复 WinUI 3 平滑缩放 | 官方框架都依赖平台级 resize sync |
| Flutter Windows embedder / Raph Levien “A smooth resize test” | 引擎层走 redirection surface 同步绘制，拖左/上稳定 | 支持“窗口当作重定向表面”路线 |

**结论**：社区对“与 DWM 硬碰时序”基本放弃；可行的只有三类——(1) 改定位与内容模型让 DWM 补偿无关紧要（本案首选），(2) 改 redirection surface（性能/混色代价），(3) 私有同步接口（版本/稳定性代价）。

---

## 3. 第一性原理重构

### 3.1 洞察：把「窗口矩形变化」与「内容变化」解耦

现状把“拖边”翻译成窗口几何变化并由窗口驱动画布重绘，二者绑死才要抢同一合成帧。托盘内容本就由宿主自绘（`WidgetRenderer` / `DisplayList` / `GlassSurface`），可改为：

- 窗口始终保留预留画布（`EnsureCanvas` 按档位预留，`WidgetWindow.cs:771–800`）；
- 内容绘制在**固定逻辑坐标空间**（以桌面网格原点 + 显示区左上角为原点）；
- 四边缩放只改**相机矩形**：被拖边决定相机宽高，锚定边决定相机在逻辑画布中的偏移；画面只是“平移 + 裁剪”，不重新排布图标/不重算格子。

窗口矩形仍会随拖左/上位移，但旧客户区“错位的旧内容”不再出现——被拖出的区域是透明或被新帧覆盖，DWM 的几何补偿失去可视后果。

### 3.2 定位模型：锚定网格单元，而非窗口外框

- 显示区左上角 \(D_x=O+c\cdot Cell\)；拖左/上锚定显示区右/下边；窗口外框 = 显示区 ± 外延，仅是渲染包装。
- 统一在**网格原点坐标系**做锚定（现状 `TrayLayoutGuard.MakeLatticeRect` 是外框 = 网格点 − 外延，与外框边锚定差 2/5 格外延）。

### 3.3 三类策略对比

| 策略 | 做法 | 对 DWM 暴露 | 代价 |
|---|---|---|---|
| A 锚定边改造 | 拖左/上不改窗口原点：外延固定、显示区内部裁剪/相机平移 | 只剩单向尺寸变化（同拖右/下） | 外延 2/5 格随内容裁移，外框贴网格语义变弱 |
| B 固定画布+相机 | 窗口按最大档位预留；行列改为相机视口；拖边只更新相机 rect | 窗口矩形仍动，但内容为同一画布裁剪，旧帧不错位 | 需把 `AnimCellWidth/Height` 从“重排”改为“相机裁剪” |
| C 提交/同步层 | redirection surface（WM_PAINT 内 BitBlt）或 `SynchronizedCommit` | 真正消除异步 | C1 失去 flip 性能/需 GDI 混合；C2 未文档化、版本敏感 |

**推荐：B 为主 + A 约束**。明确**不做**：继续加 `DwmFlush`、缩短定时器、只靠 `SWP_NOCOPYBITS`。

---

## 4. 验证计划（按步骤执行，每步给出观察点与判定）

> 执行约定：每步先改代码 → 构建（`environments/build.sh Debug`）→ 部署到 `E:\系统工具\DesktopPallet`（先 `Get-Process DesktopPallet | Stop-Process -Force`，备份再覆盖）→ 真机手拖四边并录屏/逐步反馈 → 结论写入本节「结果」。失败则按判定回退该步。

### 步骤 0：基线复现
- 操作：不改代码，手拖四个方向（左/上/右/下）各增、各减一次，录屏。
- 观察：左/上是否出现“整体平移一格再弹回/瞬间变大”；右/下是否正常。
- 判定：确认左/上异常存在，作为对照基线。
- 结果（2026-12-25 11:23，用户反馈）：**拖左/上有，拖右/下没有；现象是跨格瞬间出现**（拖动过程中的连续动画无异常，仅跨格瞬间出现）。
- 结论：问题发生在 `OnSnapAnimTick` 起始跨格 tick 的“原子提交”帧；右/下锚定边（左/上）不动、仅尺寸变，同帧合成正常，证明不是 D2D/DComp 整体问题，而是 DWM 对“原点+尺寸同时变”的补偿/帧对齐问题。
- 状态：☑ 已执行

### 步骤 1：关闭 DWM 旧客户区位图补偿（最直接命中 DWM 层根因）
- 改动：`OnSnapAnimTick`（L2312–2319）每帧绘制前加 `InvalidateRect(_hwnd, IntPtr.Zero, false)`（不擦背景），让 `SetWindowPos` 前客户区无有效区域，DWM 无可补偿的旧像素；该路径已 `WM_ERASEBKGND` 返回 1。同批另加 `_snapInvalidateBeforeResize` 开关（=1 启用）。
- 预期：若“平移”来自 DWM 层旧客户区 BitBlt，本步即可显著消除或减弱（仅跨格瞬间）。
- 观察：拖左/上跨格瞬间是否仍有整体平移或错位帧；右/下是否保持正常。
- 判定：明显改善 → 保留并继续步骤 2（根治重排）；无改善 → 回退本步，进入步骤 2/3 排除内容重排。
- 状态：☐ 待执行（已改代码并构建，待部署真机验证；因当前部署目录非自包含部署如何替换待确认）

### 步骤 2：固定逻辑格，缩放动画不重排（B 前奏，最小改动）
- 改动：`ApplyAnimatedGeometry` 与 `UpdateLayout`（L858–861、L673–676 附近）把 `AnimCellWidth/Height` 恢复为常量 `CellWidth/CellHeight`；`GridWidth/Height` 仍随窗口裁剪。
- 预期：缩放动画期间图标格子不再被连续拉伸，若“瞬间变大”来自格子重排则症状应消失或显著减弱。
- 观察：拖左/上时图标是否仍等比变形；外框是否仍跳。
- 判定：若“瞬间变大”消失而“平移”仍在 → 说明重排是放大源，进入步骤 3；均未变 → 重排不是主因，直接进入步骤 4。
- 状态：☐ 待执行

### 步骤 3：拖左/上期间拆分“移动”与“尺寸”提交
- 改动：`OnSnapAnimTick` 中当 `_snapAnimEdges & (EdgeLeft|EdgeTop)` 且本帧原点与尺寸同时变化时，先仅提交原点（`SetWindowPos` 带新 `x,y` + 旧 `w,h` + `SWP_NOCOPYBITS`，并重绘），再提交尺寸（新 `w,h`）；两次之间不做额外 `DwmFlush` 或仅保留一次。
- 注意：12-25 11:04 撤销过一版 S1（受沙箱无法实测），本次以真机录屏为准。
- 预期：若“平移”来自单次 `SetWindowPos` 的双维度变化，拆分后应减轻。
- 判定：明显改善 → 保留但继续步骤 4（根治）；无改善/更差 → 回退本步，确认问题在提交模型而非拆分。
- 状态：☐ 待执行

### 步骤 4：锚定边改到网格坐标系（A 的定位改造）
- 改动：`ApplyResizeFromDrag` 锚定边改为显示区右/下边（网格点坐标）：拖左时 `newX = oldRight - w` 且 `oldRight = GridOrigin + (startCol + startCols) * CellWidth`；拖上同理。外框坐标由显示区派生。
- 预期：拖左/上锚定严格落在网格线上，消除“外框边 vs 网格点”的 2/5 格外延错位抖动。
- 观察：松手后显示区是否严格贴网格、跨格瞬间是否仍跳。
- 判定：对齐问题若与跳变无关则本步仅作为正确性修正保留。
- 状态：☐ 待执行

### 步骤 5：固定画布 + 相机裁剪（B 完整版，架构级）
- 改动：`WidgetScene` 增加相机矩形（逻辑画布偏移 + 视口），`WidgetRenderer` 按相机裁剪绘制而非重排列；`OnSnapAnimTick` 拖左/上时只更新相机 rect，窗口位置与内容同帧提交。
- 预期：拖左/上时窗口位移与内容裁剪同批，无错位旧帧；内容（图标/外延）只做裁剪不做重排。
- 判定：录屏帧级检查锚定边保持不动的帧比例（目标 ≥95%）。
- 状态：☐ 待执行

### 步骤 6（可选、需先确认）：拖动期临时切 redirection surface
- 改动：`WM_ENTERSIZEMOVE` 起在 `WM_PAINT` 内用 BitBlt 绘制到重定向表面，`WM_EXITSIZEMOVE` 恢复 DComp swapchain；或评估私有同步接口（不建议上生产）。
- 预期：最接近零跳变，但有性能/混色/版本风险。
- 判定：仅当步骤 5 仍不达标且用户接受代价时执行；默认不启用。
- 状态：☐ 待执行

---

## 5. 验证记录模板（每步填写）

```
步骤 N：标题
- 改动文件/行：
- 构建结果：0 警告 0 错误（是/否）
- 录屏/观察：
- 现象：左拖（增/减）＝……；上拖（增/减）＝……；右/下＝……
- 判定：通过 / 部分 / 失败
- 去留：保留 / 回退
```

---

## 6. 局限

- 根因判断基于源码与公开证据推断；沙箱无法做真机拖拽与帧级录屏，步骤 1–4 必须真机验证。
- 策略 A 牵动“外延 2/5 格贴网格”的产品定义，执行前需产品确认外框贴边 vs 显示区贴边。
- 私有 `SynchronizedCommit` 仅 Win11 22H2+ 且接口布局随版本变化，不应作为默认路径。

---

## 7. 方案变更（2026-12-25 11:29）：拖动期自由缩放 + 松手吸附

用户提出的替代方案：**取消拖动过程中的整格吸附动画，改为拖动期平滑跟手；松手时再做吸附判定并执行吸附动画**。已按此实现并部署到 `debug-step1`（`_resizeFreeDuringDrag = true`）。

### 7.1 行为
- **拖动期**（`ApplyFreeResizeFromDrag`）：被拖边连续跟手、锚定边固定；窗口矩形直接更新为连续值（钳制在 `MinColumns..MaxColumns × MinRows..MaxRows` 及工作区/互斥约束内，越界时朝按下尺寸收紧）；`cols/rows = round(连续尺寸/格)`，尺寸变化时 `UpdateLayout`，`ApplyAnimatedGeometry` 以连续格宽/格高绘制（`AnimCellWidth = GridWidth/Columns`）；每帧 `RenderNow`（连续格尺寸内容）→ `InvalidateRect(全部, 不擦背景)` → `SetWindowPos(新矩形, SWP_NOCOPYBITS)`。
- **松手**（`FinalizePress` → `BuildSnapTargetFromRect`）：由当前窗口矩形反解整格目标（锚定边取 `_pressStartRect` 的锚定边，被拖边取最近整格；受工作区/互斥/最小最大约束逐格收紧），更新 `cols/rows` 并启动既有 `OnSnapAnimTick` 平滑吸附动画；随后 `CommitGeometry` 写回最终整格状态。
- 开关：`_resizeFreeDuringDrag=false` 即回退为原“拖动中整格吸附”行为。

### 7.2 与步骤 1 的关系
- 步骤 1 的 `InvalidateRect` 仍保留在 `OnSnapAnimTick` 与自由拖动每帧提交中。
- 预期：拖动期不再有“原点+尺寸同时跳整格”，跨格瞬间变成连续移动；松手吸附动画可能仍有拖左/上的瞬态（待观察）。

### 7.3 验证记录（待用户反馈）
- 构建：0 警告 0 错误；部署 `E:\系统工具\DesktopPallet\debug-step1`，进程 PID `46260`（workerw-desktop 嵌入正常）。
- 观察项：拖左/上跨格是否仍有“平移/瞬间变大”；拖动期图标是否平滑跟手/不过度变形；松手吸附动画是否正常收敛且不越界/不重叠；拖右/下是否正常。
