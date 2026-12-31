# 架构减法路线（契约 v3 提案）

> 2026-12-31。状态：**已拍板执行**（全量契约 v3 / 允许破坏性变更）。目标：同时给框架与插件开发过程做减法。
> 判据来自 `MIGRATION_ROADMAP.md` §0 的修正：不是「一类部件一处实现」，而是「一类机制只有一个承载点」。
> 进度：S1 / S2 / S3 已完成并提交；S4 待做。

## 1. 账本（基线 2026-12-31 → S3 后实测）

| 项 | 基线 | S3 后 |
| -- | ---- | ---- |
| 全部 C#（不含 obj/bin） | 26,502 行 | **25,561 行** |
| Host | 18,105 行（68%） | 17,877 行（55 个 `.cs`，70%） |
| Core / ProviderSdk / ProviderHost / Cli | 3,152 / 1,366 / 122 / 255 | 2,881 / 1,000 / 134 / 255 |
| 7 个官方 provider 合计 | 2,700 行 | 3,380 行（`SampleNative` 另 34 行） |
| 契约 DTO 属性（WidgetModels + WidgetSettingsSpec） | 206 | 未变（S2 只删了 `WidgetSpec` 原语词汇） |
| 宿主场景模型属性（WidgetScene） | 146 | 未变 |
| 清单词汇 | 7 原语 · 4 数据源 · 6 设置类型 · 8 控件 · 8 对话框元素类型 · 86 条 lint 错误码 · 4 种 provider kind | 原语/数据源词汇已删；6 设置类型 · 8 控件 · 7 对话框元素类型 · 72 条 lint 错误码 · 3 种 provider kind |
| 规范文档 | `plugin-spec-v1.md` 535 行 + schema 1,096 行 | 400 行 + 1,038 行 |
| 声明式引擎 | 926 行，21 个可重写/扩展点 | 574 行；8 个 virtual（4 个 provider 扩展点：`BuildFrame` / `BuildSettingsFrame` / `ResolveOptionSource` / `CollectAttachments`） |
| 管道 op | 7 个（宿主实际驱动 4 个） | 4 个（`init` / `frame` / `invoke` / `shutdown`），响应只写 `frameData` |
| 手写同步的版本常量 | 3 处（ProviderHost.csproj / Program.cs / WidgetRegistry.cs） | 1 处（`ProviderHostContract.RuntimeVersion`） |

## 2. 根因：同一画面有 4 套定义、2 条开发路径

**四套定义**（同义字段成对存在）：

1. `manifest.ui`（WidgetPrimitiveDef / WidgetDeclarativeItem / WidgetPrimitiveOverlay）
2. `WidgetFrame`（WidgetFrameItem / WidgetFrameElement）
3. `WidgetScene`（宿主几何解析结果，146 属性）
4. `WidgetDialogSpec` / `WidgetDialogElement`（对话框另起一套节点与坐标）

**两条开发路径**：7 个官方插件里 4 个（clipboard / focus-timer / notes / shiji）清单只声明一个满格 `text` 占位、全部 UI 在 C# `BuildFrame` 里做；另 3 个各用 1 个原语（fs / perf / media-control）。两套词汇各自只服务一半插件。

**`只增不改` 把临时方案固化成长期契约**：`WidgetFrameItem.Layout`（预留未用）、`Clickable`（只写不读）、`capabilities`（只做预览）、`entry`（恒空）、`isolation`（未读）即为例证。

## 3. 目标形态：契约 v3（单一画面模型）

**以 `WidgetFrame` 为唯一画面模型**（不再另造第三套 `WidgetNode`）：

- `manifest.ui` 的类型直接是 `WidgetFrame` 的静态形态（title / status / emptyText / items / zones / …），与 provider 返回的帧同型。
- 删除 `WidgetSpec.cs` 的原语词汇：`WidgetUiSpec`、`WidgetPrimitiveDef`、`WidgetDeclarativeItem`、`WidgetPrimitiveOverlay`、`WidgetAnimSpec`、`WidgetZoneSpec`、`WidgetZoneButton`。
- 声明式引擎的基线帧 = 清单 `ui`；插件 `BuildFrame` 在基线帧上做增量（或整帧自建）。
- linter 改为对「帧形状的节点」做校验；删除原语相关错误码。
- 布局语义收敛为 `cell(span/anchor)` 为默认可选，元素自由矩形为 `rect(x/y/w/h/unit)` 可选；`gridCol/gridRow` 显式格位并入 cell。
- `settings` 表单与 `dialogs` 暂保持现有模型（S3 之后视使用面再决定是否并入帧）。
- 运行时收尾（S3，已完成）：数据源语义（sourced / static 等）已随 S2 退出引擎（仅剩 `sourcedItems`/`perfItems` 设置类型由 SystemResource 覆写 `BuildSettingsFrame` 自行渲染）；3 个单插件钩子已删；宿主已去掉 `Compile Include` 的引擎副本，声明式插件经 `provider-host.exe --module @declarative` 出帧。

## 4. 插件开发减法

- 一个插件 = `manifest.json`（身份 + 网格 + 设置 + 可选静态帧）+ 一个类（`BuildFrame / Invoke / OnTick`）。
- 只有一套字段要学：帧/节点模型；不再出现「清单原语 vs 帧字段」的选择。
- 工具（S4）：`dp init` 脚手架；schema 由 C# 类型生成；文档规范压到一页。
- 结果目标：契约属性 206 → 约 70；lint 错误码 86 → 约 40；引擎钩子 21 → 约 5；作者字段面约 40 → 约 15。

## 5. 切片（每片独立提交、独立部署验收）

| 切片 | 内容 | 状态 | 预估净变化 |
| ---- | ---- | ---- | ---------- |
| S1 无损清理 | 删 `capabilities` / `entry` / `isolation` / `script` 载体、只写不读 `Clickable` 与预留 `Layout`；`ProviderHostContract.RuntimeVersion` 单一来源；7 官方清单与两个模板清单同步；schema/spec/衍生文档再生成 | ✅ 2026-12-31 完成（构建 + SpecCheck + 7 包 lint 通过） | −316 行（删除为主） |
| S2 单一画面模型 | `manifest.ui` 改为帧同型；删原语词汇与引擎原语解释；3 个插件改 `BuildFrame`、4 个插件删占位；linter 改为节点校验；schema/spec 同步 | ✅ 2026-12-31 完成（`68b95ea`；构建 + SpecCheck 通过） | −800 ~ −1,200 行（实测 37 文件 +1,392/−2,098） |
| S3 引擎去业务与运行时收敛 | 删单插件钩子；宿主删引擎副本（声明式由 provider-host 出帧）；协议 7→4 op、响应只写 `frameData`；`settings/dialogs` 去留评估 | ✅ 2026-12-31 完成（`ac67b7f` / `bcbad5d` / `b66dd4b` / `cc13c5d`；构建 + SpecCheck 通过） | −400 ~ −600 行（实测 −224 行，25,785 → 25,561） |
| S4 文档与工具 | spec 压到 ≤150 行；schema 改生成；`dp init`；删过期 ai 文档 | 待做 | −1,200 行文档 |

**S3 的 `settings/dialogs` 评估结论**：两者暂保留独立模型（`WidgetSettingsSpec` 由引擎统一渲染设置表单；`WidgetDialogSpec` 为独立声明式对话框节点）。它们描述的是「表单/对话框」而非托盘画面，强行并入帧只会把 146 属性的场景解析再膨胀一轮，收益为负；后续若要减，方向是删未用字段而不是并模型。

## 6. 不做的事

- 不处理 Grid Protocol（S1–S4 不含格内排版重写）。
- 不引入脚本层；不重造「能力位」类门控字段。
- 不迁 WinUI / MSIX。
