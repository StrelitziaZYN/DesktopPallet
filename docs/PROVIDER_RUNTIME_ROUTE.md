# provider 运行时轻量化路线研究

> 基线：2026-12-29，`widget-evo` 分支（V0.5.0 已合并 `main`），部署目录 `E:/系统工具/DesktopPallet`。  
> 性质：**方案 A 第一阶段已切产线**（见 §3.5）；基线采集按 `OPTIMIZATION_CHECKLIST.md` §五补。  
> 关联文档：`ARCHITECTURE.md`、`docs/plugin-spec-v1.md`（附录 A）、`docs/WIDGET_EVO_PLAN.md` §0.1、`docs/OPTIMIZATION_CHECKLIST.md` S6/S24、§六。

## 0. 结论摘要

1. **provider 分离这个架构决策是对的，但「每个插件一个独立 NativeAOT `provider.exe`」这一承载形态，在轻量化目标下不是好选择。**
2. **体积膨胀与「能力位」无关**。`WidgetCapability` 只是 manifest 中的 4 字节整数位掩码，且已降级为组件管理的能力预览字段，不参与任何运行时门控（`WidgetCapabilityPolicy.cs:6-7`）。膨胀来自 6 个插件各自重复打包了一整套 NativeAOT 运行时、`Core`、`ProviderSdk` 与 `DeclarativeFrameEngine`。
3. **推荐形态**：提炼一份所有插件共用的 `provider-host.exe` 运行时底座，能力实现仍以 provider 形式随包携带；`manifest.provider` 扩展为**纯 manifest / 原生能力 DLL / 自带 provider.exe** 三档长期并存。
4. **兼容性锚点是冻结契约而非二进制**：`manifest` v2.5、`IWidgetProvider` IPC 协议、`provider` 载体描述均「只增不改」。provider-host 必须是**通用运行时加载器**，不能变成按 `pluginId` 分派的能力容器。
5. **第三方不会被框架锁定**：`kind: "native"` 自带 `provider.exe` 永久是一等公民，任意语言、任意依赖，不经过 provider-host；真正的风险在文档过时、调试链路、升级纪律与进程隔离红线。

## 1. 现状基线与归因

### 1.1 实测体积

| 项                              | 体积                      | 说明                                                        |
| ------------------------------ | ----------------------- | --------------------------------------------------------- |
| `DesktopPallet.exe`            | 6,802,432 B（6.49 MiB）   | AOT 单文件宿主                                                 |
| 6 个 `providers/*/provider.exe` | 26,999,296 B（25.75 MiB） | 5 个为 4.07–4.17 MiB；`media-control` 6.46 MiB（WinRT/GS MTC） |
| 6 个 `widgets/*.zip`            | 12,160,281 B（11.60 MiB） | 每包含 `manifest.json` + `provider.exe`                      |
| 全部 provider 业务源码               | 129,681 B（≈127 KiB）     | 含 `_sample-native` 共 7 个项目                                |
| **承载 / 业务比**                   | **≈ 208 : 1**           | 固定底座占 99% 以上                                              |

历史整合包对照：V0.4.1（无 provider）3.80 MiB → V0.5.0（3 个 provider）8.94 MiB → V0.5.1（6 个 provider）约 14.5 MiB（15.2 MB）。业务代码几乎未增长，体积随插件数**线性叠加底座**。`OPTIMIZATION_CHECKLIST.md` S24 已记录该问题，状态「未做（架构级）」。

### 1.2 架构错配与硬约束

- **隔离成本与威胁模型不匹配**：`WidgetIsolation` 规定所有外部组件一律 AppContainer 子进程，而「零审核 / 零维护」路线已取消能力位评审、consent 门与审计。进程隔离当前提供的是故障隔离、Job Object 生命周期、宿主看门狗与实例工作集统计，而非安全门控；为这三项收益支付 6 份 CLR 运行时不划算。
- **NativeAOT 是轻量化方案的分水岭**：`WidgetAbi.cs:6-7` 明确「AOT 进程无法用反射加载托管程序集」。因此「共享宿主 + 每插件轻量托管 DLL」无法直接在 AOT 下成立。`WidgetAbi` 的 `dpw_*` C ABI 目前仅剩版本常量用途，无实际 DLL 加载实现。
- **文档漂移**：`docs/BUILDING.md` 仍称「`--pack` 产出的 `.zip` 仅包含 `manifest.json`」，与当前 6 个 zip 均含 `provider.exe` 的实际产线不符；`widgets/README.md` 仍停留在 v2.1「纯声明式 / 无可执行代码 / 能力位门控 / 审计日志」，详见 §6.2。

## 2. 承载形态方案对比

| 方案                                                                                                                | 磁盘/内存收益                                                   | 隔离性       | 与现有铁律的冲突                                                                       | 判断                  |
| ----------------------------------------------------------------------------------------------------------------- | --------------------------------------------------------- | --------- | ------------------------------------------------------------------------------ | ------------------- |
| **A. 共享镜像 + 统一模块注册**：官方 6 个 provider 编入单一 AOT `provider-host.exe`，以 `ModuleDescriptor{Id, Factory}` 注册表分派，仍每实例一进程 | 6 份 exe → 1 份（约 6–7 MiB），部署约 32.2 → 13 MiB；OS 共享只读镜像页     | 完全保留      | 官方模块随 provider-host 发版，与第三方打包形态不同，弱化「完全同构」的表述                                  | **推荐第一步**，收益确定、风险最低 |
| **B. 启用 `dpw_*` 原生能力 DLL**：provider-host 退化为纯加载器，官方与第三方同构                                                         | 插件按能力大小线性增长，DLL 为数十～数百 KB                                 | 可配置，按档位选择 | C# 在 NativeAOT 下编 DLL 仍静态链接 CLR（约 4 MiB），无收益；GSMTC/WinRT 与 PDH 需 C/C++/Rust 重写 | 长期目标，按插件逐个迁移        |
| **C. 放弃 AOT，改 framework-dependent 共享 CLR 宿主**                                                                     | 现有 C# provider 几乎零改写，每插件仅几十 KB                            | 保留        | 失去「单文件零依赖」分发；需预装或随包携带数十 MB 级 .NET 运行时；启动与内存上升                                  | 与免安装定位冲突            |
| **D. 将简单能力回收为舞台通用原语 + 纯 manifest**                                                                                | 可去掉 3 份 exe（clipboard / focus-timer / notes 逻辑仅 10–17 KB） | 无额外进程     | 直接违反「宿主不含业务能力」「零内建」；每加原语都要发宿主版                                                 | 仅可作个别插件的局部选择        |
| **0. 维持现状**                                                                                                       | 无                                                         | 保留        | 无                                                                              | 随插件数线性膨胀            |

## 3. 推荐形态：共享运行时底座 + 三档能力载体

### 3.1 分层与双层契约

```
┌ 冻结契约边界（只增不改） ───────────────────────────────────┐
│  宿主舞台 DesktopPallet.exe                                  │
│    8 区 / 网格 / 命中 / DisplayList / WidgetRegistry          │
│  契约层：manifest v2.5 + IWidgetProvider IPC                │
│    （4 字节小端长度前缀 UTF-8 JSON，见 plugin-spec-v1.md 附录 A）│
│  共享运行时底座 provider-host.exe（每实例一进程）             │
│    CLR · ProviderRunner · ProviderProtocol ·                │
│    DeclarativeFrameEngine · InstanceStore · DTO/JSON 上下文  │
└──────────────────────┬──────────────────────────────────────┘
                       ↓  manifest.provider 三档载体（长期并存）
      纯 manifest   |   原生能力 DLL (dpw_*)   |   自带 provider.exe
```

两条契约各司其职：宿主 ↔ 运行时沿用现有管道 JSON 协议；运行时 ↔ 能力模块可复用 `WidgetAbi.cs` 已定义的 `dpw_abi_version` / `dpw_describe` / `dpw_init` / `dpw_frame` / `dpw_invoke` / `dpw_config` / `dpw_shutdown`（UTF-8 字符串、调用方提供缓冲区、返回写入字节数或负错误码）。

### 3.2 可提炼底座 vs 必须随包携带

**通用底座（1 份）**：NativeAOT CLR/GC/BCL；`ProviderRunner`（管道循环、宿主看门狗、shutdown）；`ProviderProtocol`；`Core/Widgets` DTO 与源生成 JSON 上下文；`DeclarativeFrameEngine`；`InstanceStore` / `JsonText` / `MarkdownParser` / `WidgetBlobStore`。

**能力差异（随包）**：`MediaProbe`（33 KB，GSMTC/WinRT）、`SystemPerformanceProbe` + `PerfPresenter`（27 KB，PDH）、`FolderTrayProvider` / `ClipboardProvider` / `FocusTimerProvider` / `NotesProvider`（合计约 42 KB），以及第三方任意语言实现。

### 3.3 三档载体与兼容规则

| 载体              | 声明                                    | 体积                      | 约束                           |
| --------------- | ------------------------------------- | ----------------------- | ---------------------------- |
| 纯声明式            | 省略 `provider` 或 `kind: "declarative"` | 仅 `manifest.json`（数 KB） | 通用原语范围内                      |
| 原生能力 DLL        | `kind: "module"` + `file`             | 数十～数百 KB                | 实现 `dpw_*` 或等价模块 ABI；每实例独立进程 |
| 自带 provider.exe | 现有 `kind: "native"` + `file`          | 自含运行时                   | 任意语言/依赖；逃生舱，能力等价、零回归         |

兼容性保障机制：

1. **契约冻结而非二进制冻结**：`manifest`、IPC、`provider` 字段只增不改，新字段带默认值，未知字段忽略。
2. **版本协商显式化**：复用 `minCoreAbi`，新增 `minRuntimeVersion`；版本不足明确报错，不静默回落声明式（沿用 EV-20 策略）。
3. **新官方需求**：新增模块或注册表项，宿主舞台零改动；走 DLL 形态连 provider-host 都不必重发。
4. **第三方需求**：三档任选；特殊语言/依赖沿用 `native` 路径，不经审核、不降级。
5. **进程模型不变**：每实例一进程，AppContainer、Job Object、看门狗、`WorkingSet` 统计、退出并发收敛全部保留。

**不可突破的设计红线**：provider-host 不得成为 `switch(pluginId)` 的能力容器；官方模块与第三方模块须通过同一抽象接入，否则等于把 §0.1 已拆掉的「内核」装回去。

### 3.4 落地路径权衡

建议先做方案 A 兑现体积收益，同时把 `manifest.provider` 的 `kind` / `minRuntimeVersion` 按「只增不改」定下来；待有第三方轻量模块诉求时再按方案 B 启用 `dpw_*` ABI，不必提前为全部官方插件做 C++ 重写。


## 4. core/host 配合清单（第一性原理）

三条判据：**① 一类输出只有一处实现；② 常驻进程只携带运行时必需项；③ 每新增插件，宿主与底座增量 ≈ 0。**

| # | 位置                                                                                                       | 现状                                                                                                                                       | 配合改动                                                                                                                                                                   | 收益                                                                    |
| - | -------------------------------------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------- | --------------------------------------------------------------------- |
| 1 | `WidgetRegistry.cs:105,161,233-253` / `WidgetProviderAdapter.cs`                                         | `ExtractProviderExe` 读 4–6 MB `provider.exe` 到 `byte[]` 再写 `providers/<id>/`；zip 与 dev 目录两套 ~45 行重复加载逻辑；`CreateInstance` 每次重序列化 manifest | `provider.module` 分支跳过解包；合并 `LoadPackage` / `LoadDevDirectory`；加载时缓存 manifest JSON 字符串                                                                                 | 省 25.75 MiB 磁盘副本；根治退出后 exe 被占用导致目录删不掉（`OPTIMIZATION_CHECKLIST.md` §六） |
| 2 | `WidgetProviderSpec`（`WidgetPackages.cs:64-70`）/ `WidgetSpecLinter.cs:358-375` / `Program.cs --pack`     | `kind` 仅 `{declarative, native, script}`；`--pack` 把 `provider.exe` 打进 zip                                                                | 只增不改扩展 `kind: "module"`、`file`、`minRuntimeVersion`；`--lint` 仅形式校验；`--pack` 对 module 只打清单 + DLL                                                                         | 纯模块 zip 由 ≈1.85 MiB 降至数 KB；产线与加载器一致                                   |
| 3 | `ExternalProvider.cs:52-97`                                                                              | 启动参数 `--pipe` / `--host-pid`，文件固定 `exePath`                                                                                              | 增 `--module <id>`，IPC 与看门狗不动；旧 `native` 路径保留                                                                                                                           | 宿主不认识任何具体能力名                                                          |
| 4 | `ProviderSdk.csproj` / `Host.csproj`（S6）                                                                 | Host 与 ProviderSdk 双向 `Compile Include`：SDK 引 Host 4 个文件，Host 引 SDK 的 `DeclarativeFrameEngine.cs`                                        | 抽出 `DesktopPallet.Contracts`（纯模型 + 协议 + 声明式引擎）供双方引用                                                                                                                    | 消除循环源码链接；契约版本单一                                                       |
| 5 | `DeclarativeWidgetComponent.cs`（95 行）/ `DeclarativeFrameEngine.cs`（891 行）                                | 宿主为进程内声明式留存整套引擎；provider-host 也带一份                                                                                                       | 所有插件统一经 provider-host IPC 出帧，宿主去掉引擎副本；通用引擎去业务命名（`AppendPerfPrimitive`、`IsPlaying()`、`HasMultiSource()`、`DistinctOptions()`、`optionsSource="media.apps"` 收敛为 2–3 个泛型钩子） | 「一处实现」真正成立；宿主镜像减小；引擎不再含业务词汇（§0.1 铁律①）                                 |
| 6 | `ProviderProtocol.cs:81-92` / `WidgetSpecLinter.cs`（426 行）/ `WidgetCapabilityPolicy.cs` / `WidgetAbi.cs` | `ProviderResponse.Frame` 是「JSON 字符串嵌 JSON 文本」，每帧两次序列化；`--lint`/`--pack` 编进常驻宿主；能力位与历史 ABI 死代码仍在                                          | IPC 按只增不改新增紧凑帧字段并保留旧 `frame`；Probe 工具可独立 CLI；`capabilities` 仅兼容解析，组件管理改显「载体类型 + 运行时版本」；清理 `DescribeCaps`、`WidgetIsolation` 别名等                                         | 每帧 CPU/延迟下降；常驻镜像与契约面收敛                                                |

**实施顺序**：先做 1–3 使方案 A 可运行 → 做 4 锁定单一契约 → 再按收益逐项推进 5、6。其中 5 与 6 影响面最大，建议在基线测量后单独提交。

**不可突破的约束**：`manifest`、IPC 与 `provider` 字段只增不改；`native` 逃生舱与旧 `capabilities` 字段长期兼容；无审核、无能力位门控、无审计。

### 3.5 实施状态（方案 A 第一阶段，2026-12-30）

已落地（构建通过、沙箱静态验证通过、**已切产线 2026-12-30**）：

- 新增 `src/DesktopPallet.ProviderHost`：共享底座 `provider-host.exe`，以 `ModuleDescriptor{Id, Factory}` 注册表编入 7 个官方模块（`dp.media-control`、`dp.folder-tray`、`sample.system-resource`、`dp.clipboard`、`dp.focus-timer`、`dp.notes`、`dp.shiji`）；`--module <id>` 给定时按注册表分派工厂，`--pipe / --host-pid` 与 native 载体完全一致，运行时版本常量 `RuntimeVersion = 1.0.0`；
- `WidgetProviderSpec`（`WidgetPackages.cs`）扩展 `kind: "module"` 与 `minRuntimeVersion`（三段式，可省略）；`WidgetSpecLinter` 校验 `module` 与版本号形式；`--pack` 接受 `module` 载体（清单 + 模块文件同构打包）；
- `WidgetRegistry`：`ResolveProvider` 取代 `ExtractProviderExe` 分支——`module` 不解包、直接拉起共享底座 `provider-host.exe --module <id>`；底座缺失或 `minRuntimeVersion` 高于运行时版本时**显式报错并拒绝加载**（不静默回落声明式/native）；`ExternalProvider` 增加 `moduleId` 形参并追加 `--module` 启动参数；`PackageTemplate` 增加 `ModuleId`，管理预览 tier 增加 `module-provider`；
- 沙箱验证：7 个官方模块经 `provider-host --module` 出帧成功（含 9 项系统指标的 PDH 采集）；`--lint` 对 `module` 载体通过；缺 `provider-host.exe` 与 `minRuntimeVersion 2.0.0` 两种场景均按预期显式拒绝。

产线切片（2026-12-30）：官方 7 个 `publish/widget-v3/*/manifest.json` 已改 `provider: { kind: "module", file: "provider.exe" }` 并重新 `--pack`；部署目录放置 `DesktopPallet.exe`（AOT 6,924,288 B）+ `provider-host.exe`（AOT 6,731,776 B）+ 7 个新 zip，`providers/` 下旧 7 份 `provider.exe` 副本已删除（实例 config/widget-data 保留，30 M → 29 K）；备份 `backup/pre-provider-host/`（旧宿主 + 旧 zip + 旧 providers）。宿主拉起 6 个 `provider-host.exe --module <id>` 实例（当前配置的 6 个），均 Responding=True。

### §4 项 5 落地：通用声明式引擎去业务命名（2026-12-30 晚）

`DeclarativeFrameEngine` 不再出现任何具体业务名，业务语义一律经泛型钩子注入：

| 旧（业务命名） | 新（中性钩子） | 兼容处理 |
| --- | --- | --- |
| `AppendPerfPrimitive` | `AppendSourcedPrimitive`（`items.source=sourced`） | `items.source=perf` 保留为别名分支 |
| `AppendPerfItemsSettings` | `AppendSourcedItemsSettings`（`type=sourcedItems`） | `type=perfItems` 保留为别名分支 |
| `IsPlaying()` | `IsRunning()` + `PlayAlias`/`PauseAlias` + `ResolveDynamicIcon()` | `playpause` 走通用别名表（运行中→pause，否则→play） |
| `DistinctOptions()` | `GetSourceOptions(sourceName)` + `ResolveOptionSource(field)` | `optionsSource` 不再硬编码 `media.apps` 校验，改为点分标识符形式校验 |
| `HasMultiSource()` | `HasMultiOption()` | left/right 槽位按通用候选项列表 ≥2 下发 |
| `IsAllApps` / `IsAppVisible` / `ToggleApp` | `IsAllSelected` / `IsOptionSelected` / `ToggleOption` | `setting:multi:*` 命令协议不变 |

子类同步：`MediaControlProvider`（`IsRunning`/`GetSourceOptions`/`HasMultiOption`）、`NotesProvider`（`HasMultiOption`）、`SystemResourceProvider`（`AppendSourcedPrimitive`/`AppendSourcedItemsSettings`/`FindSourcedItemsField` 兼容 `sourcedItems` 与旧 `perfItems`）。`WidgetSpecLinter` 的 `ItemSources` / `SettingTypes` 同时接受新旧值（只增不改）。

验证：Debug 构建 0 警告 0 错误；7 个官方 manifest `--lint` 全过；沙箱 `--list-widgets` 7 插件全部 `module-provider` 出帧（system-resource 9 项指标、media-control 1 项）；AOT 重发宿主 6,923,776 B（`110003db…0407`）+ provider-host 6,731,776 B（`ba8dc533…4f88`），重新部署后宿主 PID 37636 + 6 个 `provider-host --module <id>` 全部 Responding=True；备份 `backup/pre-rename/`。

### §4 项 6 落地：IPC 紧凑帧字段 + 基线测量（2026-12-30 晚）

**紧凑帧字段**（只增不改）：
- `ProviderResponse` 新增 `FrameData`（`WidgetFrame` 对象直嵌，一次序列化）；旧 `Frame` 文本字段保留（provider 侧继续填写，旧宿主仍可读取）；宿主 `ExternalProvider.GetFrame` 优先读 `FrameData`、为空时回退 `Frame`。`ProviderJsonContext` 注册 `WidgetFrame`。

**基线测量**（空闲态，部署目录，10 s 采样，6 个 module 实例）：
| 进程 | 空闲 CPU（10 s） | 私有工作集 | 句柄 |
| --- | --- | --- | --- |
| DesktopPallet（宿主，6 托盘） | 46.9 ms | 88.2 MB | 668 |
| provider-host × 6 | 0 ms（各） | 16.7–21.5 MB（各） | 157–248 |

**验证**：Debug 构建 0 警告 0 错误；沙箱 `--list-widgets` 7 插件全出帧；AOT 重发宿主 7,068,672 B（`67664e9c…0b0c`）+ provider-host 6,818,816 B（`37c636de…a465`），重新部署后宿主 PID 36292 + 6 个 `provider-host --module <id>` 全部 Responding=True；备份 `backup/pre-ipc/`。方案 A（§4 项 1–6）至此全部落地。

## 5. 第三方开发风险预判

### 5.1 自由度边界

| 载体            | 第三方要满足什么                                        | 自由度                                     |
| ------------- | ----------------------------------------------- | --------------------------------------- |
| `declarative` | 仅 `manifest.json`                               | 在声明式框架内，零代码                             |
| `module`      | 导出 `dpw_*` 或等价 C ABI                            | 语言可选（能导出 C ABI 者），受 ABI 约束；每实例独立进程      |
| `native`      | 接受 `--pipe` / `--host-pid`，按管道 JSON 协议回应 7 个 op | **任意语言、框架、私有依赖**，不引用任何 DesktopPallet 项目 |

第三方决策路径：能否纯 manifest 表达 → 能否接受原生 DLL ABI → 否则自带 `provider.exe`。三条都不需要改宿主或接触 provider-host 源码。

### 5.2 四项风险（按严重度）

**风险 1（最高，当下即存在）：文档与调试链路脱节**  
`widgets/README.md` 停留在 v2.1「纯声明式 / 无可执行代码 / 能力位门控 / 审计日志」，与现行 v2.5 provider 化完全相反；`provider.exe` 由宿主后台拉起并通过隐藏管道对话，不能 `dotnet run` 直接调试；`_sample-native/example-src/ProviderSample.cs` 依赖 `Core` / `ProviderSdk` / `Host.Framework` 三个项目，第三方无宿主源码无法编译。  
→ 配套：以 `plugin-spec-v1.md` 附录 A 为唯一真相源重写 README；提供不依赖宿主源码的最小 SDK 包或脚手架；补管道协议自测工具与 dev 目录联调说明；若 Probe 工具剥离，需单独分发 CLI。

**风险 2：契约演进破坏旧第三方 exe**  
`minCoreAbi` 仅做上限校验（`<= 4`），需新增 `minRuntimeVersion`；IPC 紧凑化只能新增 op/字段，不得移除或改变既有 `frame` 字段语义。  
→ 配套：固化回归线——**一个不引用任何 DesktopPallet 项目、用 Go/Rust/Python 写的 `provider.exe` 在新版宿主下通过 `--lint` 并正常出帧**，以此证明无框架锁定。

**风险 3：进程隔离不变量被侵蚀**  
`module` DLL 与 provider-host 同地址空间；若为省内存让多个插件共进程，一个插件崩溃会带走全部插件。  
→ 红线：**每实例一进程**，第三方 DLL 绝不跨插件共享进程，保留 Job Object 与看门狗。另须在文档写明责任边界：零审核、零门控下第三方 exe 等同用户自行安装的可执行程序，宿主不提供沙箱保护。

**风险 4：画面语义由宿主舞台定义**  
`WidgetFrame` 的 display-list 词汇（原语类型、元素、图标别名、8 区布局、`--lint` 规则）由宿主定义，第三方不能自定义新画面原语；自定义绘制目前仅有 `attachments[]` 内存封面字节与未启用的 `dpw_canvas_draw` 语义。这是「宿主只留舞台」的分工结果，限制来自舞台契约而非 provider-host。

### 5.3 通俗版摘要

第三方写插件有三条路：只写配置清单（最省事，样式受限）、写小模块（轻，但要按插口形状）、自己写完整小程序（语言和依赖随便，宿主只用一根管道跟它说话）。第三条路一直保留，因此不存在「只能在框架里开发」。真正要担心的是四件配套：说明书还停在上一代（照着做第一步就撞墙，且不好独立调试）、升级不能弄坏已发布的老插件、别让多个插件挤在一个进程里互相带崩、界面样式得按宿主给的积木拼。

## 6. 验收与下一步

1. **基线测量**：按 `OPTIMIZATION_CHECKLIST.md` §五记录宿主 + 典型插件空闲及交互时的 CPU 增量、私有工作集、句柄数、退出耗时。
2. **方案 A 验证目标**：部署目录体积约 32.2 → 13 MiB；`providers/` 下不再出现 6 份 `provider.exe` 副本；退出耗时与孤儿进程行为不回退。
3. **第三方兼容验证**：旧版 `kind: "native"` 样例 + 不依赖本仓库的独立语言 provider 均通过 `--lint` 与出帧。
4. **文档同步**：`widgets/README.md`（最大缺口）、`docs/BUILDING.md` 的 `--pack` 描述、组件管理的能力预览口径。
