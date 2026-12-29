# 网格规范改造方案（Grid Protocol Route）

> 定位：本文是后续实施的**改造规格与验收依据**，与 `PROVIDER_RUNTIME_ROUTE.md`（provider 承载轻量化）正交。  
> 状态：待实施，未改动代码。基线为 V0.5.1 代码树。

## 0. 目标与判据

**目标**：把网格从宿主内部排版算法升级为对外契约，形同「在 Windows 桌面上再造一个桌面」。组件声明占用哪些格，并在所占格内给出每个元素的最终大小与位置；托盘只做格位校验、坐标换算、命中登记与绘制，**不识别内容、不计算格内排布**。

三项第一性原理判据：

1. **一类输出只有一处实现**：格坐标换算唯一入口 `RectOf`，命中、绘制、透镜、滚动读同一份矩形表。
2. **常驻托盘只携带运行时必需项**：不携带「图标-名称-数据」这类内容排版算法。
3. **每新增一个插件，宿主与网格规范增量 ≈ 0**：插件的表达自由由格内矩形声明提供，不需宿主认识业务语义。

## 1. 现状核对

### 1.1 已经达成的部分

| 维度     | 现状                                                                                                                               | 代码位置                                                                                |
| ------ | -------------------------------------------------------------------------------------------------------------------------------- | ----------------------------------------------------------------------------------- |
| 三层网格模型 | `WidgetGridCell`（1×1 格，注释明确「格是物理/动画单位」）、`WidgetGridPlacement`（合并矩形）、`WidgetGridElement`（相对合并矩形逻辑像素）                              | `Core/Widgets/WidgetGrid.cs:15-39, 61-201`                                          |
| 元素矩形来源 | `WidgetFrameElement` 可声明 `X/Y/W/H`、`Units=px\|cell`、`Col/Row/SpanCols/SpanRows`、`CommandId`；宿主换算后 `Math.Clamp` 限界并登记 DisplayList | `Core/Widgets/WidgetModels.cs:220-300`；`Host/Rendering/WidgetRenderer.cs:1086-1135` |
| 通用元素语义 | `Control`（toggle/button/status）、`Block`、`TextStyles`、`Anim`、`FontScale`、`ValueSuffix` 均为框架中立枚举，宿主不认识插件业务名                        | `Core/Widgets/WidgetModels.cs:282-300`                                              |
| 格与桌面对齐 | 单元格尺寸严格等于 `DesktopMetrics.CellWidth × CellHeight`，原点与桌面图标网格对齐；拖左/上边缘按锚定边反向贴齐                                                     | `WidgetGrid.cs:159-186`；`Host/Widgets/WidgetWindow.cs:943-948`                      |

### 1.2 与目标的三处差距（宿主残留排版）

| 编号 | 现状                                                                                                                                | 代码位置                                                                    |
| -- | --------------------------------------------------------------------------------------------------------------------------------- | ----------------------------------------------------------------------- |
| G1 | 组件给出元素矩形后，宿主仍在矩形内跑 `FitCellContent` + `PlaceContent` + `CellAnchor` 九宫格锚点，按「图标-名称-副文本-进度条」模板适配。矩形归组件，**矩形内的排布仍归宿主**               | `WidgetRenderer.cs:926-939`；`WidgetGrid.cs:248-317`                     |
| G2 | `WidgetGridLayout.Pack` 行优先寻找首个连续空格；组件只声明尺寸、由宿主找位，而非声明占用格集合。`GridCol/GridRow` 是局部补丁，仅用于少数内置组件                                     | `WidgetGrid.cs:86-137`；`Host/Rendering/WidgetSceneBuilder.cs:ApplyGrid` |
| G3 | 元素矩形存在四条计算分支（逻辑像素 / `Units="cell"` 分数 / `Units="px"` 物理像素 / 格偏移），外加 `ListRowHeight` 自动排列。`PhysicalPx` 不随 `scale` 缩放，拖动缩放期与格坐标可能脱节 | `WidgetRenderer.cs:1086-1124`                                           |

伴随问题：`WidgetGridCell` 的注释已声明「格是物理/动画单位，元素只是叠在格上的视觉/交互单位」，但 `lensTargets` 按元素矩形计算，滚动偏移存在 `ScrollOffset` 与 `ContentScroll ? 0f : ScrollOffset` 两套口径（`WidgetRenderer.cs:821, 1074, 1100`），格与元素职责尚未真正分离。

## 2. 目标形态与职责边界

```
组件提交：占用格集合 + 每格内元素（最终矩形 + 样式 + CommandId）
    ↓
网格规范（托盘）：冲突/越界校验 → RectOf 格换算 → 限界 → DisplayList 登记
    ↓
托盘渲染：按 DisplayList 绘制、命中、透镜、拖动落点、滚动
```

| 层                 | 归属   | 职责                             | 禁止              |
| ----------------- | ---- | ------------------------------ | --------------- |
| 格（Cells）          | 规范   | 定义尺寸/原点；承载命中、悬停透镜、拖动落点、滚动位移    | 不解释格内内容         |
| 占用（Placements）    | 组件声明 | 声明占用哪些格（合并矩形）                  | 不提交绝对像素坐标       |
| 元素（Elements）      | 组件声明 | 给出格内最终矩形、内容、样式、动画与 `CommandId` | 不提供可执行绘制代码      |
| 坐标换算与 DisplayList | 托盘   | 唯一换算入口、限界、命中登记、绘制合成            | 不计算格内排版，不识别业务语义 |

## 3. 五项改动

### 3.1 元素最终矩形直通（G1，核心）

- **改动**：元素声明最终矩形后，宿主不再调用 `FitCellContent` / `PlaceContent` / `CellAnchor`，直接使用该矩形（限界在所占合并矩形内）作为绘制与命中矩形。
- **代码落点**：`WidgetRenderer.cs:926-960`（删除或绕过内容适配分支）、`WidgetRenderer.cs:1086-1135`（矩形直通）、`WidgetGrid.cs:248-317`（降级为默认模板后端，见 3.5）。
- **契约增量（只增不改）**：`WidgetFrameElement` 新增可选标志 `AbsoluteLayout: bool`（默认 `false` 保持旧路径；`true` 时启用直通）。既有 `X/Y/W/H` 语义不变。
- **收益**：托盘彻底退出格内排版；组件可不依赖「图标-名称-数据」模板表达任意布局。

### 3.2 显式格位集合取代装箱（G2）

- **改动**：`WidgetFrameItem` 支持声明占用格集合 `cells: [{col, row, spanCols, spanRows}]`；宿主只做越界裁剪与冲突检测（冲突策略需在规范中明确：默认拒绝并裁剪，不静默叠放），不再执行行优先搜索。
- **代码落点**：`WidgetGrid.cs:86-157`（新增 `FromCellClaims`，`Pack` 保留为省略时的默认规则）、`WidgetSceneBuilder.cs:ApplyGrid`（优先走显式格位）。
- **契约增量**：`WidgetFrameItem.Cells` 可选数组；沿用现有 `GridCol/GridRow` 作为单格简写，不删不改。
- **收益**：与「桌面指定坐标」的类比成立；跨格元素不再产生不可控空洞，局部调整不引发整片跳动。

### 3.3 坐标单位归一（G3）

- **改动**：规范基准收敛为**相对占用格的归一化坐标** `(u, v, du, dv)`，由 `RectOf` 一次换算成物理矩形，随 `scale`、DPI、拖动缩放、滚动同步变化。
- **代码落点**：`WidgetRenderer.cs:1086-1124` 四分支收敛为单分支；`WidgetGrid.cs:188-200` `ElementPlacement` 统一口径；`WidgetModels.cs:229-235` `Units` 保留解析但折算到归一化基准。
- **契约增量**：`Units="norm"` 为新增可选值；旧 `px` / `cell` / 逻辑像素与 `Col/Row/SpanCols/SpanRows` 全部保留并在入口折算，零回归。
- **收益**：消除 `PhysicalPx` 与格坐标在拖动期脱节的风险，宿主排版代码显著收缩。

### 3.4 格/元素职责定型与 DisplayList 同源

- **改动**：将 `WidgetGridCell` 注释声明的不变量落实到代码——格负责命中、悬停透镜、拖动落点、滚动位移；元素负责绘制内容与 `CommandId` 回传。滚动偏移统一为单一口径，禁用 `ContentScroll ? 0f : ScrollOffset` 双轨。
- **代码落点**：`WidgetRenderer.cs:821` `lensTargets`、`WidgetRenderer.cs:1062-1135` `_display.Add` 与 `_elRects`、`WidgetRenderer.cs:1074/1100` 滚动偏移、`WidgetWindow.cs:1379-1385` 命中映射。
- **约束**：元素级 `CommandId` 命中优先级高于格级命中；无命令的纯展示元素不参与命中、不画高光（沿用 v2.4 规则）。命中、绘制、透镜必须读同一份已换算矩形表。

### 3.5 兼容默认模板（3.1 的必要配套）

- **做法**：`FitCellContent` / `PlaceContent` / `CellAnchor` 从「宿主内置排版算法」降级为**可选默认样式后端**——当元素省略最终矩形（或 `AbsoluteLayout=false`）时仍按通用模板排布；一旦声明最终矩形，宿主完全让位。
- **理由**：现有 6 个官方插件的帧依赖默认适配，一刀切会迫使全部插件重写坐标。默认模板是抵消组件作者坐标计算成本的便捷层，不构成宿主重新收回排版权。

## 4. 不变量与红线

1. **格与桌面网格严格对齐**：单元格尺寸等于 `DesktopMetrics.CellWidth × CellHeight`，原点对齐桌面图标网格（`WidgetGrid.cs:159-166`）。
2. **锚定边贴齐**：`AnchoredPackOrigin` 保证拖动左/上边缘时已有元素屏幕位置恒定，新长出的空格落在被拖一侧（`WidgetWindow.cs:943-948`）。
3. **禁止绝对像素坐标**：组件只能提交「占用格 + 格内相对坐标」。绝对坐标会破坏上述两条，使托盘不再像桌面。
4. **托盘元素化**：全屏透明画布永不 `SetWindowPos`；托盘矩形为画布内元素 `_curX/_curY/_curW/_curH`；`SetWindowRgn` + `HTTRANSPARENT`；`GetOtherTargetRects` 读 `_cur*`（`ARCHITECTURE.md` §4、`WidgetWindow.cs:102, 213-249`）。
5. **DisplayList 同源**：命中、绘制、坐标同源，不得出现第二套矩形计算。
6. **契约只增不改**：`manifest` v2.5、IPC 附录 A、`WidgetFrameElement` 字段只增不改，新字段带默认值、未知字段忽略；`native` 独立 exe 逃生舱与旧 `capabilities` 字段长期兼容。
7. **不引入可执行绘制代码**：组件只提交声明，不向宿主进程注入绘制逻辑；字体/图片等资源自携带作为后续独立议题，通过资源引用与元素矩形对接，不进入网格规范。

## 5. 迁移顺序

| 阶段 | 内容                                       | 兼容保障                                 | 回退        |
| -- | ---------------------------------------- | ------------------------------------ | --------- |
| P1 | 定稿规范字段（3.1/3.2/3.3 的契约增量）与 `--lint` 形式校验 | 全部可选、带默认值，旧包零回归                      | 移除新增字段解析  |
| P2 | 坐标单位归一 + 格/元素同源重构（3.3/3.4）               | 纯内部重构，外部帧逐像素等价                       | 按提交回退     |
| P3 | 元素最终矩形直通（3.1）+ 默认模板降级（3.5）               | `AbsoluteLayout=false` 走旧路径；逐插件迁移官方包 | 关闭标志即回旧路径 |
| P4 | 显式格位集合（3.2）                              | 省略 `cells` 时保留 `Pack` 默认规则           | 同上        |
| P5 | 评估是否移除宿主内残留排版分支                          | 仅在全部官方插件完成声明迁移后执行                    | 保留默认模板后端  |

## 6. 验收标准

1. **直通有效**：声明 `AbsoluteLayout=true` 与最终矩形的元素，宿主绘制与命中矩形与声明一致（限界于所占格内），不受 `FitCellContent` 缩放或 `CellAnchor` 位移影响。
2. **旧帧零回归**：省略新字段的旧帧，视觉与当前基线逐像素一致；`--lint` 通过。
3. **锚定不变量**：拖动托盘左/上边缘时，已有元素的屏幕坐标保持不变。
4. **同源一致**：格命中、悬停透镜、拖动落点、滚动偏移与 DisplayList 记录一致；元素 `CommandId` 命中优先级正确，纯展示元素不产生高光。
5. **扩展性**：新增一个纯声明插件，仅写占用格与元素矩形即可完成布局，宿主网格代码零改动。
6. **契约兼容**：旧版 `manifest` 与旧 `provider.exe` 在新宿主下 `--lint` 与出帧均正常。

## 7. 与 provider 运行时路线的关系

两项改造相互正交、可并行推进：`PROVIDER_RUNTIME_ROUTE.md` 解决承载体积（共享底座 + 三档载体），本文解决表达自由（网格规范 + 托盘退出排版）。网格规范本身只依赖帧模型与 DisplayList，不依赖 provider 的具体承载形态；反之，组件表达力提升后，轻量 `declarative` 与 `module` 载体的适用范围同步扩大。
