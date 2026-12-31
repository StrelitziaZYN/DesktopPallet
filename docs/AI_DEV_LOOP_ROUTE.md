# AI 开发闭环（D1）与契约单一真相源（D2）任务拆解

> **2026-12-31 范围收敛（以本注为准）**：只保留「为 AI 开发提供清晰指引、降上下文成本」的部分——M1（`dp lint`/`pack` 与 JSON 信封、`LintIssue` 结构化错误码、SpecCheck 一致性与文档生成、`widgets/README.md` 重写）与 D2-05（`AGENTS.md`、`llms.txt`、`docs/ai/*`），并新增 `docs/ai/change-map.md` 作为需求到文件的落点表。D1-04/05/06（无头取帧、离屏 PNG、`dp test` 快照）已回退；D1-07/08/09、D2-06/07 暂缓。新需求先查 `docs/ai/change-map.md`，不要按本文件重做已回退项。

> 日期：2026-12-31｜基线：DesktopPallet V0.6.0（`5df3d31`）｜范围：仅 D1（自动验证闭环）与 D2（契约真相源 + 面向模型分发），不含 D3–D7（表达力 / 脚本载体 / 宿主通用性 / 分发信任 / 度量）。
> 上游：`docs/FRAMEWORK_RESEARCH.md`；约束：`docs/ARCHITECTURE.md` §4 不变量、`docs/plugin-spec-v1.md`「只增不改」。
> 验收约定：CLI 产物（快照 PNG / DisplayList JSON）用于自动断言，**不替代**用户对部署后 UI 的目视验收。

## 0. 结论摘要

1. D1 的目标是让第三方（或 AI Agent）在**不启动常驻宿主、不靠肉眼**的前提下完成「写 manifest → 结构化校验 → 无头出图 → 快照对比 → 打包/安装」的闭环。
2. D2 的目标是让「规范」只有一处事实源：schema 定义结构、spec 解释语义、lint catalog 定义错误、示例演示用法，四者由自动化校验保持一致，并给模型提供一份低 token 的入口文档（`AGENTS.md` / `llms.txt`）。
3. 两个方向可以并行：D2 的文档与一致性校验不依赖 D1 代码；只有「示例带快照」依赖 D1 的无头渲染。
4. 最大技术风险是 D1-05（把渲染抽成可离屏复用、结果确定）；先用 spike 验证，失败则降级为「DisplayList 结构断言为主、软件光栅 PNG 为辅」。

---

## 1. 现状基线与缺口

| 能力 | 现状（证据） | 缺口 |
| ---- | ---- | ---- |
| 校验 | `Program.cs:28-39` 调 `WidgetSpecLinter.LintPath`，返回 `List<string>`，输出 `lint ok: …` / `lint failed: …` 人类文本 | 无错误码、无 JSON Pointer 路径、无修复建议、无 `--json` |
| 打包 | `Program.cs:41,277-313` → `WidgetPackageReader.Pack` | 编在 GUI 宿主 exe 内；第三方需拿完整宿主程序 |
| 列表 | `Program.cs:129` → `HostActions.ListWidgets` | 同上；输出人类文本 |
| 无头取帧 | V0.5.0 已移除 `--probe` / `--screenshot`（`WIDGET_EVO_PLAN.md` 头部记录） | **完全没有**，Agent 写完无法自检画面 |
| 开发目录 | `WidgetRegistry.cs:148 LoadDevDirectory`，仅启动时扫描 | 无 watch / 热重载 / 浏览器预览 |
| 安装 | 无安装命令，手动拷 zip 到 `widgets/` | `dp install/remove/list` 缺失 |
| CI | 仓库无 `.github/workflows` | 无自动 lint / 快照 / 协议回归门禁 |
| Schema | `docs/schema/widget-manifest.schema.json`（1094 行）`$id` 与 `title` 仍写 v2.1，但已含 `module` / `minRuntimeVersion` 等 v2.5 字段 | 版本标识与内容不一致；与 `WidgetSpecLinter` 的枚举（`PrimitiveTypes`/`ItemSources`/`SettingTypes`/`ZoneKeys`/`DialogElementTypes`/`DialogBinds`）靠手工同步 |
| 外部文档 | `widgets/README.md` 仍为 v2.1 口径（纯声明式 / 能力位门控 / 审计），与 v2.5 产线相反 | 必须重写；否则污染模型与新人 |
| 面向模型 | 无 `AGENTS.md` / `llms.txt` / 错误目录 | 模型需整读 50 KB spec 才能写对 |

---

## 2. 目标与非目标

**目标**
- `dp` 独立命令行（`lint` / `pack` / `render` / `test` / `dev` / `new` / `install` / `remove` / `list`），所有子命令支持 `--json`，退出码稳定。
- 无头渲染在固定环境（固定 DPI / 尺寸 / 主题 / 假时钟 / 隔离 `DESKTOPPALLET_HOME`）下确定性出 PNG + DisplayList JSON。
- 规范结构（schema）、语义（spec）、错误（catalog）、用法（examples）、模型入口（AGENTS.md）五者由校验工具守护一致性。

**非目标**
- 不改宿主窗口/渲染不变量（托盘元素化、DialogWindow 自绘、DisplayList 同源）。
- 不新增声明式原语或数据源（属 D3）；不引入脚本载体（D4）；不做自由摆放（D5）。
- 不追求离屏 PNG 与屏上 DComp/毛玻璃逐像素一致；快照门禁以「布局/几何/文本/颜色 + DisplayList 结构」为准。

---

## 3. D1 设计要点

### 3.1 命令面

| 命令 | 作用 | 关键参数 |
| ---- | ---- | ---- |
| `dp lint <path>` | 校验 manifest / 目录 / zip | `--json` |
| `dp pack --dir <dir> --out <zip>` | 校验后打包 | `--json` |
| `dp render <path>` | 无头出帧 | `--size 4x4` `--theme light\|dark` `--scale 1` `--out a.png` `--dump a.json` `--instance-config f.json` |
| `dp test <dir>` | 快照回归 | `--update` `--json` |
| `dp dev <dir>` | 监听重渲染 | `--port 9310` `--out preview/last.png` |
| `dp new <id>` | 从模板生成可跑目录 | `--template declarative\|native-python\|native-csharp` |
| `dp install\|remove\|list` | 组件生命周期（作用于 `ConfigPaths.RootDirectory`，可用 `DESKTOPPALLET_HOME` 重定向到沙箱） | `--json` |

输出信封（所有 `--json`）：`{ "schemaVersion": 1, "ok": bool, "command": "lint", "subject": "...", "issues": [ ... ], "data": { ... } }`；机器输出走 stdout，人类可读文本走 stderr。退出码：`0` 成功｜`1` 校验/测试失败｜`2` 用法错误｜`4` 环境错误（目录不可写、底座缺失等）。

### 3.2 结构化校验

- `WidgetSpecLinter` 内部改为产出 `LintIssue { Code, Severity, Path, Message, Hint }`，保留现有 `List<string>` 包装以兼容调用方。
- 错误码分段：`DP1xx` manifest 顶层、`DP2xx` ui 静态帧（items/elements/slots/topButtons）、`DP3xx` settings、`DP4xx` dialogs、`DP6xx` provider、`DP7xx` 文件与解析；`Path` 可读字段路径（如 `ui.items[0].elements[0].units`）。
- `docs/errors.md` 由错误码目录生成（D2-03），含含义、触发条件、最小修复示例。

### 3.3 无头渲染与确定性

- 管线：`manifest` → `DeclarativeFrameEngine`（**与产线同一实现**，provider 类载体在临时 `DESKTOPPALLET_HOME` 下拉起）→ `WidgetScene` / `DisplayList` → 离屏光栅（D2D + WIC，CI 无 GPU 用 WARP）→ PNG。
- 固定夹具：96 DPI、单元格 96×96（参数可覆盖）、主题只取 light/dark 两套色板、动画采样 t=0、无 hover/focus、附件由 manifest 同目录 `preview/assets/` 提供。
- 降级规则须写进 spec：毛玻璃背景用主题表面纯色近似；系统图标以内置占位或 `preview/assets/` 替代；不读取真实桌面/媒体/性能数据。
- 快照格式：`preview/cases.json` 声明用例（`size`/`theme`/`instanceConfig`/`dataFixtures`），基线存 `__snapshots__/<case>.png` 与 `<case>.json`；`dp test` 先比对 DisplayList（结构断言），再比对像素（容差 + 差异图 `__snapshots__/<case>.diff.png`）。

---

## 4. D2 设计要点

### 4.1 真相源分层

```
schema/widget-manifest.schema.json  ──结构（字段、类型、枚举、取值范围）── 唯一真相源
        │  自动校验（tools/SpecCheck）
        ├── C# 常量/枚举（WidgetSpecLinter / WidgetAbi / WidgetPackages） 双向一致
        ├── docs/spec-fields.md（生成：字段速查）
        ├── docs/plugin-spec-v1.md（语义/行为解释，引用 schema 字段名）
        ├── docs/errors.md（由 lint 错误码目录生成）
        └── examples/*（每个特性一个最小 manifest，CI 全量 lint + 快照）
```

- 版本标识：schema `$id` / `title` 升至 v2.5，与 `plugin-spec-v1.md`、`ProviderJsonContext` 同步；此后**契约变更 = 同一 PR 同时改 schema + spec + 错误目录 + `AGENTS.md`**。
- 面向模型：仓库根 `AGENTS.md`（人机共用入口，30 秒概念模型 → 5 步上手 → 硬规则 → 错误码速查 → 文件索引）；`llms.txt` 指向 `docs/ai/` 下的三份短文（`concepts.md`、`authoring.md`、`errors-quickref.md`），总量控制在 4 KB 以内。
- 示例：`examples/<name>/manifest.json`（10–40 行）+ `README.md` 一行说明 + `preview/cases.json`；`native-python` 示例自带 `provider.py`，不引用任何 DesktopPallet 项目，作为「无框架锁定」的活证据。

---

## 5. 任务表

### D1 · 自动验证闭环

| ID | 任务 | 改动落点 | 验收 | 依赖 |
| ---- | ---- | ---- | ---- | ---- |
| D1-01 | 独立 CLI 工程 `DesktopPallet.Cli`（`dp.exe`，AOT 单文件），子命令骨架 + 参数解析 + JSON 信封 + 退出码 | `src/DesktopPallet.Cli/`（只引 `Core`、`ProviderSdk`，**不引 `Host`**）；`Program.cs` 旧 `--lint/--pack/--list-widgets/--purge-widget` 保留为薄转发（只增不改） | `dp lint` 与宿主 `--lint` 同输入同结论；CLI 程序集不出现对 Host 的引用 | — |
| D1-02 | 结构化校验模型：`LintIssue` + 错误码分段 + `Path`；`--json` 输出；保留字符串包装 | `Core/Widgets/WidgetSpecLinter.cs`；新增 `Core/Widgets/LintIssue.cs` | 每条规则有唯一 code；`lint --json` 可被 `System.Text.Json` 直接解析且含 pointer | D1-01 |
| D1-03 | `dp pack` 接入 CLI（复用 `WidgetPackageReader.Pack`），错误统一走信封；打包前自动 lint | `Core/Widgets/WidgetPackages.cs`、CLI | 同一目录经 `dp pack` 与宿主 `--pack` 产出一致 zip（哈希相同） | D1-01/02 |
| D1-04 | 无头取帧核心（spike）：从 manifest 到 `DisplayList`，不创建宿主窗口；provider 类载体在临时 home 拉起或直接进程内调用引擎 | `ProviderSdk/Shared/DeclarativeFrameEngine.cs` 调用侧；新增 `Rendering/Headless`（落点见 D1-05） | 8 个官方 manifest 均能得到非空 DisplayList；连续两次运行 JSON 一致 | D1-01 |
| D1-05 | 离屏光栅器：DisplayList → PNG（D2D + WIC，WARP 回退）；固定度量/主题/假时钟；明确降级规则并写入 spec | 新增 `src/DesktopPallet.Render/`（DisplayList 类型下沉至 `Core` 或独立 `Contracts`，避免复制绘制逻辑） | `dp render --out a.png` 产出可解码 PNG；同输入两次哈希相同；不改变宿主 `WidgetRenderer` 行为 | D1-04 |
| D1-06 | `dp test` 快照回归：读 `preview/cases.json`，比对 DisplayList（结构 + 关键几何）与像素（容差 + 差异图），`--update` 生成基线 | CLI `test` 子命令；`docs/` 增快照格式说明 | 至少 2 个示例与 1 个官方插件可跑；改一格 `spanCols` 能触发失败 | D1-05 |
| D1-07 | `dp dev` 开发环：watch 目录（manifest / 资源 / provider 源码产物）→ lint → render → 输出结果；可选本地 HTTP（`/frame.png`、`/issues`）；失败不退出 | CLI `dev` 子命令 | 保存后 1 s 内产出新结果；lint 失败时输出结构化错误并继续监听 | D1-02,05 |
| D1-08 | `dp new` 模板生成 + `dp install/remove/list`：目录/zip/URL 安装到 `widgets/`；remove 复用 `--purge-widget` 清理逻辑；全部 `--json` | CLI `new/install/remove/list`；清理逻辑从 `Host/Program.cs` 抽到 `Core` | `DESKTOPPALLET_HOME=<tmp>` 下可完成 new → lint → render → pack → install → list → remove 全流程 | D1-01,02 |
| D1-09 | 最小 CI：`.github/workflows/ci.yml`（windows-latest）：构建；`dp lint` 覆盖 `publish/widget-v3/*` 与 `examples/*`；`dp test` 抽样；Python provider 协议回归；上传渲染产物 | `.github/workflows/ci.yml` | PR 必绿；失败时能下载 artifact 定位 | D1-02,06；交叉 D2-06 |

### D2 · 契约单一真相源与面向模型分发

| ID | 任务 | 改动落点 | 验收 | 依赖 |
| ---- | ---- | ---- | ---- | ---- |
| D2-01 | Schema 升版与口径对齐：`$id`/`title` 改 v2.5，补齐与 v2.5 产线的字段说明（`provider.kind` 含 `module`、`minRuntimeVersion`、`capabilities` 仅预览） | `docs/schema/widget-manifest.schema.json` | schema 自校验通过（draft 2020-12）；`$id` 与 spec 声明版本号一致 | — |
| D2-02 | `tools/SpecCheck` 一致性校验工具并接入 CI：C# 常量（`PrimitiveTypes`/`ItemSources`/`SettingTypes`/`ZoneKeys`/`DialogElementTypes`/`DialogBinds`、`WidgetCapability`、provider kind）↔ schema enum 双向比对；spec 出现的字段名必须在 schema 中存在；lint 规则 code ↔ 错误目录一一对应 | 新增 `tools/SpecCheck/`（控制台工程，或测试项目） | 故意改一个枚举值或删一个错误目录条目时校验失败并指出差异 | D2-01（枚举比对待 D1-02） |
| D2-03 | 文档生成：由 schema 生成 `docs/spec-fields.md`，由错误码目录生成 `docs/errors.md`；文件头标注「生成，勿手改」 | `tools/SpecCheck --gen-docs` 或独立生成脚本 | 重新生成后 git 无差异（幂等）；CI 校验文档未漂移 | D2-01, D1-02 |
| D2-04 | 重写 `widgets/README.md` 至 v2.5：定位为「组件目录与安装」一页说明，删除能力位门控/审计/纯声明式等过时表述，链接 `AGENTS.md`、spec、examples | `widgets/README.md` | 全文无 v2.1 口径残留；每条命令均可在 `dp` 下实际执行 | D2-05 内容口径 |
| D2-05 | 模型入口文档：根 `AGENTS.md`、`llms.txt`、`docs/ai/{concepts,authoring,errors-quickref}.md` | 仓库根、`docs/ai/` | 新人/模型仅读 `AGENTS.md` 即可完成一个纯声明式组件并 lint 通过（以示例复现验证）；总 token 预算 ≤ 4 KB 文本 | D2-01,02 |
| D2-06 | 最小示例语料库 `examples/`（12–15 个）：覆盖静态 items/元素/elements/toggle/select/number/folder/九宫格占格/anim/iconBadge/texts/dialog 基本与输入/topButtons 按钮组/**native-python hello**；每个带一行 README | `examples/<name>/` | `dp lint` 全过；`dp test` 抽样通过；`native-python` 不引用任何 DesktopPallet 源码即可出帧 | D1-02, D1-06（快照） |
| D2-07 | 契约变更检查清单：`docs/spec/README.md`（当前版本、变更历史、同 PR 必须更新的文件清单） | `docs/spec/README.md` | 清单被 CI 注释或 PR 模板引用 | D2-02 |

---

## 6. 里程碑与依赖

| 里程碑 | 内容 | 出口条件 |
| ---- | ---- | ---- |
| M1 · 机器可读 | D1-01/02/03；D2-01/02/03/04 | `dp lint --json` 可用；schema/spec/错误目录一致性校验进入 CI；`widgets/README.md` 已重写 |
| M2 · 看得见 | D1-04/05/06；D2-05/06 | `dp render` 能出 PNG；`dp test` 快照门禁可跑；示例库与 AGENTS.md 完成 |
| M3 · 自己跑 | D1-07/08/09；D2-07 | `dp dev` / `dp new` / `dp install` 闭环；CI 覆盖 lint + 快照 + 跨语言 provider |

依赖关系：`D1-01 → D1-02 → D1-03`；`D1-01 → D1-04 → D1-05 → D1-06 → D1-07`；`D1-02 → D1-08`；`D1-02/06 → D1-09`；D2 组可全程与 D1 并行，仅 `D2-06` 的快照部分等 `D1-06`。

---

## 7. 风险与降级

| 风险 | 影响 | 缓解 / 降级 |
| ---- | ---- | ---- |
| D1-05 离屏渲染与屏上渲染（DComp 交换链、毛玻璃、系统图标）不一致 | 快照「看起来对」但真机不同 | 先把 **DisplayList 结构断言**作为主门禁（几何/文本/颜色），PNG 仅辅助；降级方案为仅支持原语 + 8 区 chrome 的软件光栅；降级规则写进 spec，不承诺像素级一致 |
| 抽取 `WidgetRenderer` 公共绘制逻辑波及宿主稳定性 | 宿主回归风险 | M2 内不改宿主渲染路径：离屏渲染器只消费 DisplayList；公共类型下沉用「复制类型到 Core + 编译期别名」或独立 `Contracts`，分批迁移 |
| Linter 从 `List<string>` 改结构化影响加载期调用 | 加载期行为回归 | 保留字符串包装；新模型并行引入；用 `--lint` 对 8 个官方 manifest 做前后输出快照对比 |
| Schema 与实现仍有手工同步盲区（条件约束、跨字段规则） | 文档写了但 lint 不查 | SpecCheck 只保证枚举/字段清单一致；跨字段规则以「错误目录 + 单元测试」为准，并在 spec 标注「由 --lint 校验」 |
| 无头渲染依赖 WARP/D2D 在 CI 可用 | CI 环境不可出图 | CI 任务拆两级：lint/SpecCheck 必跑；snapshot 任务允许在无 GPU runner 上用 WARP，失败仅告警并保留 artifact（后续再收紧） |
| 新增 CLI 工程与 Host↔ProviderSdk 双向 `Compile Include` 的既有耦合 | 引用循环 | CLI 只依赖 `Core` 与 `ProviderSdk`；DisplayList/Scene 类型下沉到 `Core`（与 `PROVIDER_RUNTIME_ROUTE.md` §4 项 4「抽出 Contracts」同向） |

## 8. 待用户拍板

1. D1-05 的落点：新建 `DesktopPallet.Render` 工程，还是先把离屏渲染器放进 CLI 内部、跑通后再抽库？（建议后者，减少前期工程改造）
2. `dp` 命令名与安装形态：`dp.exe` 独立下载，还是随整合包分发？
3. 快照基线是否入库（`__snapshots__/` 提交到 git）——建议入库，便于 CI 比对与评审。
4. `examples/` 是否需要配套 `native-csharp` 模板（依赖 NuGet SDK 发布，属 D4/SDK 问题）——建议 M2 先给 `declarative` 与 `native-python` 两种。
