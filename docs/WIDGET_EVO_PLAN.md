# widget-evo · 丰富插件任务表

> **23:05 目标收敛（用户定稿）**：widget-evo 只做**提高桌面体验与工作效率**的插件；**系统监控与控制类不再关注**。据此裁剪任务集，见 §0.2｜范围收敛。
>
> 状态：**已发布 V0.5.0，已合并 main**（2026-12-27）。分支 `widget-evo` 与 `main` 均指向 `8324db2`（tag `v0.5.0`）；下一阶段工作从 `e128799` 之后继续（EV-05/06 等插件项）。  
> 配套：`docs/plugin-spec-v1.md`（v2.1，已含 v2.2 iconBadges / v2.3 anim / v2.4 elements[].commandId）、`docs/schema/widget-manifest.schema.json`、`docs/MIGRATION_ROADMAP.md`。  
>
> **2026-12-27 进展（widget-evo 已落地）**：✅ EV-01/03/04（命令路由、命名空间文档、插件模板）；✅ EV-21（媒体源箭头 + 三段式展示，已验收）；✅ EV-17（provider 契约 + 进程外 IPC 桥 + 通用二进制附件通道）；✅ EV-18（三能力全部下放插件包：`MediaProbe`/`NpsmProbe` → `dp.media-control`，`SystemPerformanceProbe`/`PerfPresenter` → `sample.system-resource`，fs 投影 + `openFolder` → `dp.folder-tray`；宿主 `Interop/` 只剩舞台不变量）；✅ EV-20（统一加载路径 + native 样例 `_sample-native` 可出帧，script 形态预留不启用）；✅ EV-19（未匹配命令记录 `widget-invoke-unknown` 并返回 `handled=false`）；✅ 能力位去门控（`capabilities` 仅作组件管理的能力预览）。P1/P2/P3 的插件项（EV-05/06/09–13/16）仍未开工。
>
> **2026-12-27 16:00–17:20 V0.5.0 发布与收尾（已完成）**：  
> - ✅ 移除全部探针/诊断程序（宿主 `--probe`/`--probe-grid`/`--spike`/`--screenshot`、媒体 provider `--probe-media*`）。  
> - ✅ 组件管理：加载/卸载插件按钮、`widgets/` 监视热插拔、每行垃圾桶——**均已实现后整体回退**（用户反馈按钮无用；回退提交 `73b2530`）。  
> - ✅ 组件管理实例管理行：**关闭 = 挂起**（仅关闭托盘，保留实例记录与本地设置，可再次启动）；新增**清除缓存**（删除该实例记录并清除该实例本地设置：`config/widgets/<widgetId>/<instanceId>.json`、`widget-data/<instanceId>/`、`widget-cache/<instanceId>*`）；通用 `button` 标签改用独立单行居中格式（`e128799`）。  
> - ✅ 代码：`docs/CHANGELOG.md` V0.5.0 段；AOT 宿主 6,652,928 B（SHA256 `1f877bc5…`）。  
> - ✅ 发布：tag `v0.5.0` 重打至 `8324db2`，GitHub Release V0.5.0 撤回后重新发布（5 附件：整合包 `DesktopPallet-V0.5.0-win-x64.zip` + exe + 三插件 zip）。  
> - ✅ 合并：`main` 快进合并至 `8324db2`（与 `widget-evo` 同一指向），已推 origin。  
> - ✅ 部署：`E:/系统工具/DesktopPallet/DesktopPallet.exe` = AOT `1f877bc5…`；`widgets/` 三插件 zip 与 `publish/widget-v3/` 哈希一致。  
> - ⏭️ **下一步**：从 P1 插件项开始（EV-05 文件速览 / EV-06 快捷启动器），再 P2（EV-09–13）、P3（EV-16）；每项沿用零审核/零内建与「画面归舞台、数据来源归插件 provider」判据。
> 定位：把「桌面托盘常用功能」整合为可发布的插件集。宿主侧只补**通用原语/命令**，插件侧只写 `manifest.json`，严守 `MIGRATION_ROADMAP.md` §0 第一性原理（一类输出只有一处实现）。  
> **22:45 / 22:49 方向确认（零审核 / 零维护 / 零内建）**：本项目为开放分发，平台不为第三方插件的系统安全负责（无审核、无审计、无 consent 门）；**连官方三插件也不内建**——能力实现全部独立到插件内，宿主只留舞台 + 冻结契约，core/host 最小化、最大化兼容性，**谁想改这三个插件都可以自己改**（见 §0.1）。

## 0.0 完成态总览（2026-12-27 收尾）

| 项 | 状态 | 落点 / 备注 |
|---|---|---|
| EV-01 / EV-03 / EV-04 | ✅ 完成 | 命令路由、命令命名空间文档、插件模板（`publish/widget-v4-templates/_template`） |
| EV-17 ~ EV-21（P0′ 全部） | ✅ 完成 | provider 契约、能力/命令下放插件包、统一加载路径、媒体源箭头（EV-21 已验收）；宿主 `Interop/` 仅留舞台不变量 |
| 能力位去门控 | ✅ 完成 | `capabilities` 仅保留为组件管理的能力预览（`WidgetCapabilityPolicy.Describe`） |
| 组件管理统一管線 | ✅ 完成 | `WidgetManagerComponent` + `WidgetRenderer` + 通用控件原语（toggle/button/status），两栏清单、分页、行高 68、标题左对齐 |
| 组件管理「加载/卸载插件」 | ⏪ 已回退 | 原计划 v0.5.1 特性；用户确认无用，整体回退到 V0.5.0 基线（`73b2530`） |
| 实例管理「关闭 = 挂起」+「清除缓存」 | ✅ 完成 | `e128799`：关闭只挂起托盘（实例记录与本地设置保留）；清除缓存删实例记录 + 实例本地设置 |
| V0.5.0 发布 / main 合并 / 本地部署 | ✅ 完成 | tag `v0.5.0`@`8324db2`，Release 重新发布；`main` = `widget-evo` = `8324db2`；线上 exe `1f877bc5…` |
| EV-05 / EV-06（P1 插件） | ⏳ 未开工 | 明日起点（见 P1 节；EV-05 的计数/进度原语受当前声明式能力限制，落地时需按需补插件 provider） |
| EV-09 ~ EV-13（P2） | ⏳ 未开工 | 依赖 EV-12 通知原语 |
| EV-16（P3 天气） | ⏳ 未开工 | 效率信息类，排最后 |
| EV-02 扩展 / EV-07 概览卡 / EV-08 / EV-14 / EV-15 | ⛔ 裁撤·降级·移出 | 见 §0.2 范围收敛 |

> 来源：`docs/CHANGELOG.md` V0.5.0 段；git 历史 `c59620d..8324db2`；`.workbuddy/memory/2026-12-27.md`。

## 0.1 零审核 · 零维护 · 零内建架构（22:49 定稿）

```
┌────────────────────────── 宿主：只剩舞台与接口（最小化 core/host） ──────────┐
│  舞台：8 区外延 chrome（返回/关闭/标题/滚动/设置）+ 网格 + 拖拽/吸附/命中     │
│  接口：provider 契约（getFrame / invoke / onTick / getConfig）——冻结，只增不改 │
│  桥：  IPC 桥（命名管道 · 长度前缀 JSON），对接进程外 provider                  │
│  加载：WidgetRegistry 只做「发现 → 实例化 → 订阅」；不认识任何具体能力         │
└──────────────────────────────────────────────────────────────────────────┘
        ↑ 三者都只认接口；宿主文档里没有「媒体 / 性能 / 剪贴板」这些能力名
┌────────────────────────── provider：能力实现全部在插件内 ────────────────────┐
│  官方三插件 = 三个普通 provider 插件（与第三方同构、同一加载路径、同样可改）    │
│  第三方 provider：任意语言 / 独立进程 / 原生 DLL / 脚本；不经过审核             │
│  脚本 provider（可选）：仅当插件自带 logic.js 时加载 QuickJS 宿主               │
└──────────────────────────────────────────────────────────────────────────┘
                            ↓
┌────────────────────────── 插件侧：自排摆与自交互 ────────────────────────────┐
│  manifest（声明式 ui.primitives / dialogs / zones）+ Σ 自带 provider          │
│  业务功能：每个功能区 / 开放区独立控件，位置与交互由插件自己声明               │
└──────────────────────────────────────────────────────────────────────────┘
```

**四条铁律**：① 宿主文档里不出现任何具体能力名（没有 `media.*`/`perf.*` 分支）；② **官方插件不享有内核特权**——它们和第三方一样从 `widgets/` 加载，所有实现都在插件包里；③ 加功能 = 改插件（或写一个新插件），不改宿主；④ 接口只增不改，兼容性最大化，第三方不依赖审核即可分发。

### 最小 core/host 与最大兼容性怎么同时成立

| 原则         | 做法                                                                                                  |
| ---------- | --------------------------------------------------------------------------------------------------- |
| core 只留舞台  | 舞台 = 窗口外壳 + 8 区 chrome + 网格 + 命中 + **通用**渲染管线（`DisplayList`）+ 加载/存储；不含任何业务能力                        |
| 官方插件与第三方同构 | 三插件各自带 provider 实现（不再挂宿主内置）；`widgets/` 里一视同仁，没有「官方 = 内建」这一档                                         |
| 接口零变化      | `WidgetFrame` / `WidgetCommand` / `WidgetResult` / `WidgetEffect`（ABI v4 字段）只增不改，第三方旧 manifest 继续可用 |
| 能力包边界      | 插件包 = `manifest.json` + 自带实现（DLL/exe/logic.js/数据文件）；包内自洽，换机器只需拷目录                                   |
| 谁都能改       | 插件源码开放，改完重新 `--pack` 分发即可；宿主不锁定版本、不做签名强制                                                            |

### 现有插件的 provider 归类（22:49 修订：全部「插件自带」）

| 插件                                               | 当前实现（宿主侧）                                 | 重构后归属                     | 说明                                                                |
| ------------------------------------------------ | ----------------------------------------- | ------------------------- | ----------------------------------------------------------------- |
| `dp.folder-tray` 1.2.0                           | 声明式 `items.fs` + `ui.titleCommand`        | **插件自带 provider** · 声明式   | `File` 投影实现随包走，宿主只留 interface                                     |
| `dp.media-control` 2.0.0                         | 声明式 `media-control` + `zones.top.buttons` | **插件自带 provider** · 含媒体实现 | `Interop/MediaProbe`（757 行）-> media 插件自带                          |
| `sample.system-resource` 1.4.0                   | 声明式 `items.perf` + `perfItems` 设置页        | **插件自带 provider** · 含性能实现 | `Interop/SystemPerformanceProbe`（389 行）+ `PerfPresenter` -> 该插件自带 |
| 舞台必需（**不**下放）`DesktopProbe` / `ShellBridge` 度量部分 | 桌面层级探测 / 桌面视图度量 / 图标                      | **保留在宿主舞台**               | 见下「必须留」清单                                                         |

**归类结论**：三个现有插件**全部为「自带 provider 的插件」**——没有「官方内建」与「第三方」的区分，也没有一个是脚本 provider。重构只把宿主里的能力实现搬进对应插件包，manifest 不变。

### 必须留在宿主的能力（舞台不变量，不下放）

以下三类是**渲染/命中/几何**本身依赖的，移出会让插件与舞台耦合断裂，故保留（22:49 盘点）：

| 能力                      | 宿主内位置                                                                                                    | 为什么留                                                  |
| ----------------------- | -------------------------------------------------------------------------------------------------------- | ----------------------------------------------------- |
| 桌面层级探测（WorkerW / 图标网格）  | `Interop/DesktopProbe.cs`（321 行；`ResidentHost`、`WidgetWindow`、`DesktopMetricsService` 引用）                | 托盘「元素化」几何不变量（`_curX/FrameLeft`、`SyncWindowRegion`）依赖它 |
| Shell 图标 / 缩略图 / 桌面视图度量 | `Interop/ShellBridge.cs`（335 行；`WidgetWindow`、`IconLoader`、`DesktopMetricsService`、`MetricsResolver` 引用） | 条目绘制与命中；属「画面」而非「能力」                                   |
| 字体 / 主题 / DPI 度量        | `Services/ThemeService.cs`、`Services/DesktopMetricsService.cs`、`Interop/MetricsResolver.cs`              | 舞台绘制的基础量                                              |

> 判据：**「画面」需要的就是舞台的一部分；「数据来源」就是插件能力。** 图标属于画面（留），媒体会话属于数据来源（下放）。

### 契约草案（待定，属 EV-17；EV-18 改为「插件自带 provider」）

```csharp
interface IWidgetProvider {
    string Kind { get; }                       // "declarative" | "native" | "script"
    WidgetFrame GetFrame(ProviderContext ctx); // 画面：只返回条目/元素，不绘制
    WidgetResult Invoke(string command);       // 交互：插件声明的动作在此执行
    void OnTick();                             // 定时：周期由插件声明
    string GetConfig();                        // 数据：实例存储键值
}
```

### 重构方向（与 §1 的关系）

- **宿主剥离**：`Interop/MediaProbe`（757）→ media 插件自带；`Interop/SystemPerformanceProbe`（389）+ `PerfPresenter` → system-resource 插件自带；`File` 投影 → folder-tray 插件自带；`HostActions` 的能力分支移出核心。`DesktopProbe`/`ShellBridge` 度量部分保留（见上表）。
- **命令分发**：`DeclarativeWidgetComponent.Invoke` 的硬编码 `if (id.StartsWith("media."))` 改为「查 provider 表转发」；未匹配命令不再静默返回。
- **规模收益**：`Interop` 2579 行中约 1146 行能力实现迁出宿主核心，加上 `HostActions`/`Invoke` 分支；宿主核心收敛到舞台 + 加载 + 存储 + 契约。
- **对 §1–§3 的影响**：P0–P3 仍有效（它们是「让官方三 provider 长出新能力」），但能力实现**写在对应插件包内**而非宿主；P3 的「能力位评审」门槛随零审核政策取消，仅保留 `--lint` 规范校验。

## 0.2 范围收敛（23:05 定稿，取代此前全部宽口径）

**一句话目标**：widget-evo 专注**提高桌面体验与工作效率**的插件；系统监控（监控自身）与系统控制（改电源/硬件/性能语义）**退出范围**。

### 判定规则

| 类别          | 处置      | 说明                                                        |
| ----------- | ------- | --------------------------------------------------------- |
| 桌面体验 / 工作效率 | ✅ 保留    | 时钟日历、待办便签、文件速览、快捷启动、剪贴板、番茄专注、天气（效率信息）、媒体控制、系统资源**既有插件不动** |
| 系统监控（新增）    | ❌ 不做    | 系统资源 Plus（EV-08）、系统传感器（EV-15）、GPU 显存/磁盘读写指标采集（EV-02 扩展部分） |
| 系统控制        | ❌ 不做    | 电源控制（EV-14）、亮度、音量控制、硬件/传感器读写                              |
| 效率信息类联网     | ⚠ 保留但降级 | 天气/汇率走「轻量效率信息」定位，**不归监控/控制**；排名靠后                         |

### 范围收敛的结果（逐项处置）

| 原 #                                        | 内容                | 处置         | 理由                                                                |
| ------------------------------------------ | ----------------- | ---------- | ----------------------------------------------------------------- |
| EV-02                                      | perf 字段扩展         | **裁撤扩展部分** | 属性：系统监控数据源；既有 perf 逻辑随 EV-18 下放 `sample.system-resource` 包，不再新增指标 |
| EV-07                                      | 概览卡 `dp.overview` | **降级/待定**  | 混有监控数据（流量/音量）；改为**纯效率版概览**（今日进度 + 待办计数 + 最近文件），去掉监控项后再评估          |
| EV-08                                      | 系统资源 Plus         | **移出**     | 系统监控类                                                             |
| EV-14                                      | 电源控制              | **移出**     | 系统控制类                                                             |
| EV-15                                      | 系统传感器             | **移出**     | 系统监控类                                                             |
| EV-16                                      | 天气信息              | **保留但降级**  | 效率信息；排在效率插件之后                                                     |
| 其余（EV-01/03/04/05/06/09/10/11/12/13/17–21） | —                 | **保留**     | 桌面体验/效率 + 舞台通用能力                                                  |

> 口径说明：EV-02 的「字段解析器留舞台」不变（`value`/`progress` 的通用字段读取是舞台原语）；裁掉的只是「为系统资源新增指标」这一目标。

## 0. 结论与排序原则

**排序三原则**：① 零宿主改动、插件自带 provider 的优先做（可立刻验证价值）；② 宿主只提供接口/原语市场，每加一个接口至少支撑 2 个插件；③ 能力类型本身不再做安全分档——**按 provider 的实现成熟度排序**（声明式先行，native/script 需 EV-20 的加载路径）。

> **22:53 口径更新**：本文原「能力位」表述已过时。现在按 provider 思路：**「能力由谁提供」**（插件自带 provider）取代**「宿主授予哪个能力位」**；`capabilities` 位掩码降级为旧 manifest 的兼容字段，不再是门控。下表 P2/P3 的「新原语/位」改为「需要的能力」——是**插件自己实现**的能力，不是宿主授予的权限位。

**任务分五层，共 21 项**（23:05 收敛后：**保留 16 项、裁撤/移出 4 项、降级 1 项**）：

| 层       | 内容                            | 项数    | 目标                       | 23:05 处置                        |
| ------- | ----------------------------- | ----- | ------------------------ | ------------------------------- |
| P0      | 宿主前置（命令路由 + 数据源缺口）            | 4     | 打通插件可用的「动作」通路            | EV-02 裁撤扩展部分；其余 3 项保留           |
| **P0′** | **provider 化重构（零审核 / 零维护路线）** | **5** | **宿主退回舞台，能力下放 provider** | 全部保留（含 EV-21 媒体箭头）              |
| P1      | 纯声明式 / 插件自带 provider 的插件      | 4     | 验证模板与清单规范                | EV-07 降级待定、EV-08 移出；EV-05/06 保留 |
| P2      | 需插件自带 1 个能力实现（前端 + provider）  | 5     | 覆盖高频效率场景                 | 全部保留                            |
| P3      | 需插件自带外部能力（联网/电源/传感器/音频）       | 3     | 按实现成熟度排后                 | EV-14/15 移出；EV-16 降级保留          |

---


## P0 · 宿主前置任务（阻塞 P1/P2，必须先做）

| #             | 任务                                                                                                                                                                                                                                                                                                                                             | 改动                                                                                                                                                                 | 验收 / 风险                                                                                                               |
| ------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------ | --------------------------------------------------------------------------------------------------------------------- |
| **EV-01**     | **通用命令路由**：`DeclarativeWidgetComponent.Invoke` 目前把未匹配的 `commandId` 直接返回 `Handled=true`（L1145），`items.static` 声明 `commandId` 点击无效果。新增 `shell.open:<target>` 分支 → `EffectRequested(new WidgetEffect{Type="shell.open", Ref=target})`，由 `HostActions.DispatchEffect` 执行（`ShellExecuteW` 打开 URL/`ms-settings:`）——**这是舞台提供的通用动作原语，任何插件可用，不再按能力位门控** | `DeclarativeWidgetComponent.cs`（Invoke 增分支）；`WidgetContracts.cs`/`HostActions.cs`（DispatchEffect 增 `shell.open` 分支，仅做形式校验）；`WidgetSpecLinter` 增 `shell.open:` 前缀校验 | 点击 `ms-settings:network-wifi` 能打开设置页；`--lint` 校验 target 形式（URL/`ms-settings:`/`explorer.exe` 三类）；**不再检查 `Shell` 能力位** |
| ~~**EV-02**~~ | ~~**暴露 perf 字段给 `value`/`progress` 原语**~~ → **23:05 裁撤「新增指标」目标**：系统监控类不再扩展，`SystemPerformanceProbe` 的字段集冻结（随 EV-18 下放 `sample.system-resource` 包，仅保持既有 8 项）                                                                                                                                                                                    | 无新增字段；`value`/`progress` 的字段解析器仍留舞台（通用原语，不受影响）                                                                                                                     | 不适用（已裁撤）                                                                                                              |
| **EV-03**     | **命令命名空间文档化**：在 `plugin-spec-v1.md` §4/§6 增「命令命名空间」表：`setting:*` / `reorder:*` / `media.*` / `shell.open:*` / `timer.*`；每条标注**由宿主舞台处理还是由插件 provider 处理**（取代「所需能力位」一列）                                                                                                                                                                          | 纯文档                                                                                                                                                                | 文档与 `Invoke` 分支一一对应；`--lint` 前缀校验同步                                                                                   |
| **EV-04**     | **插件模板 + 脚手架**：新增 `publish/widget-v4-templates/` 下 `_template/manifest.json`（含 `ui.primitives` 空壳 + 注释键说明）与 `docs/WIDGET_EVO_PLAN.md` §2 对照表，作为新插件起点                                                                                                                                                                                           | 新目录（不参与构建）                                                                                                                                                         | 模板 `--lint` 通过；复制改名即可产出新插件                                                                                            |

---

## P0′ · provider 化重构（零审核 / 零维护路线，与 P0 并行）

> 依据 §0.1：宿主只保留舞台 + 冻结契约；能力实现（`Interop/*`、`HostActions` 分支）下放到 provider。**这四个任务不改变现有三插件的 manifest**，只改宿主的「能力归属」。

| #         | 任务                                                                                                                                                                                                                                                                                                              | 改动                                                                                                                                                          | 验收 / 风险                                                                                                                                    |
| --------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------ |
| **EV-17** | **定义 provider 契约**：新建 `Framework/IWidgetProvider.cs`（`Kind` / `GetFrame` / `Invoke` / `OnTick` / `GetConfig`），`IWidgetComponent` 改为其薄适配层；契约文档化到 `plugin-spec-v1.md` 附录                                                                                                                                          | `Framework/IWidgetProvider.cs`（新）；`IWidgetComponent.cs`（适配）；契约只增不改                                                                                          | 三个现有插件经适配层跑通零回归；契约字段表进规范附录；**不出现任何具体能力名**（无 `media.`/`perf.` 字样）                                                                           |
| **EV-18** | **能力实现下放到插件包（零内建）**：把宿主 `Interop` 里的**数据来源类**能力实现搬进对应插件包——`MediaProbe`（757）→ media 插件、`SystemPerformanceProbe`（389）+ `PerfPresenter` → system-resource 插件、`File` 投影 → folder-tray 插件；`DesktopProbe`/`ShellBridge` 的**度量与图标部分保留在宿主舞台**（见 §0.1「必须留」清单）；`Program.CreateRegistry` 的 `GrantedCapabilities` 硬编码收敛到加载器 | `Interop/MediaProbe.cs`、`Interop/SystemPerformanceProbe.cs`、`Interop/PerfPresenter.cs` 移除出宿主编译；插件包内新增各自实现（`publish/widget-v4/<id>/…`）；`WidgetRegistry` 加载变更 | 三插件**不享内核特权**：从 `widgets/` 加载、实现全在包内；宿主编译不含上述类；`--probe` 通过；宿主核心约减 1146 行                                                                  |
| **EV-19** | **命令分派 provider 化**：`DeclarativeWidgetComponent.Invoke` 的 `media.*`/`setting:*`/`reorder`/`openFolder` 硬编码分支改为「查 provider 表转发」；未匹配命令不再静默 `Handled=true`；`zones`/`dialogs` 命令走同一路由                                                                                                                               | `DeclarativeWidgetComponent.cs`（Invoke 重构）；`HostActions.cs`（DispatchEffect 收窄为舞台级效果）；`WidgetSpecLinter` 同步                                                  | 三插件现有命令全部经 provider 路由可达；未知命令有明确日志而非落空；`--lint` 通过                                                                                         |
| **EV-20** | **插件自带 provider 的加载路径**：`WidgetRegistry` 支持 manifest 声明 `provider: { kind: "native" \| "script" \| "declarative" }` 与对应实现文件（DLL / 独立 exe / `logic.js`）；**没有 builtin 分支**——声明式、官方、第三方走同一条加载路径；进程内只跑声明式，native/script 走独立进程 + IPC 桥（复用既有命名管道路径）；**不做审核、不做能力位门控、不做审计**——只做规范校验（`--lint`）                           | `WidgetRegistry.cs`（发现与加载）；新 `Providers/external/`（native 加载 + 进程桥）；`WidgetSpec` 增 `provider` 字段；`--lint` 校验                                                | 官方三插件与第三方在 `widgets/` 中行为一致；一个样例 `kind: "native"` 可加载出帧；一个 `kind: "script"` 经 IPC 出帧；无 provider 声明的旧插件走默认声明式路径零回归；**不出现 consent/audit 逻辑** |

### 能力位 → provider 对照（22:53 重写）

旧规范里「能力位」（`Render`/`Interaction`/`File`/`Shell`/`Media`/`Performance`/`Network`/`System`…）回答的是「宿主授不授予」，这个模型随零审核退出。新模型下每项能力都有明确**提供方**：

| 能力（业务域）                       | 谁提供                                          | 落点                                                                        | 说明                          |
| ----------------------------- | -------------------------------------------- | ------------------------------------------------------------------------- | --------------------------- |
| 文件投影（fs）                      | **插件 provider**（`dp.folder-tray` 自带）         | 插件包内                                                                      | 宿主只留 `items.fs` 的通用解析接口     |
| 媒体会话（GSMTC）                   | **插件 provider**（`dp.media-control` 自带）       | 插件包内（`MediaProbe` 迁入）                                                     | 含 `media.cycle:*` 切源（EV-21） |
| 系统性能（perf）                    | **插件 provider**（`sample.system-resource` 自带） | 插件包内（`SystemPerformanceProbe` + `PerfPresenter` 迁入）                       | 含 EV-02 新字段                 |
| 通用动作原语（打开链接/设置页、通知、计时）        | **宿主舞台**                                     | `HostActions` / `DeclarativeWidgetComponent`                              | 与插件的具体能力无关，舞台级副作用，任何插件可声明调用 |
| 画面必需（桌面层级 / 图标 / 主题 / DPI 度量） | **宿主舞台**                                     | `DesktopProbe` / `ShellBridge` / `ThemeService` / `DesktopMetricsService` | 舞台不变量，不下放（见 §0.1）           |
| 平台能力（剪贴板 / 电源 / 传感器 / 网络）     | **插件 provider**（各自插件自带）                      | 插件包内                                                                      | 不再是「需宿主新增能力位」，而是「插件自己实现」    |

> **判据**：一项能力属于「舞台」还是「插件」——**画面需要它（图标/几何/度量）就是舞台；数据来源或系统副作用就是插件 provider**。  
> **`capabilities` 位掩码**：保留字段用于旧 manifest 兼容与 `--lint` 的字段联动校验（例如声明 `File` 位时组件管理器可提示「读文件夹」），**不再做运行时门控**。  
> |  |  |  |  |  
> | --- | --- | --- | --- |  
> | **EV-21** | **媒体源切换改为功能区箭头按钮（废弃媒体源弹窗）**：`dp.media-control` 的 `dialogs["mediaSource"]` + `showDialogSpec` 删除；改为**功能区左中、右中**的两个箭头按钮——`ui.primitives` 增 `button` 项（`‹` 上一个媒体源 / `›` 下一个媒体源），`commandId` 走已有 `media.select:` 或新增 `media.cycle:prev` / `media.cycle:next`；宿主 `HostActions.OpenMediaSource` / `DialogWindow.MediaSource` 模式与 `dialogs` 声明同步下线（见 §附：媒体弹窗下线清单） | `publish/widget-v3/media-control/manifest.json`（删 `dialogs`/`showDialogSpec`，`texts` 增 `mediaSource.*` 改按钮文案；`ui.primitives` 加两个 `button` 并声明左中/右中锚点）；`DeclarativeWidgetComponent.HandleMediaCommand` 增 `media.cycle:*`；`HostActions.cs` 删 `selectMediaSource` 效果分支；`DialogWindow` 删 `MediaSource` 模式；`plugin-spec-v1.md` §12 同步（`dialogs` 仍通用，只是本插件不用） | 点击左/右按钮在多个媒体源间循环切换并即时重绘（封面/曲名/进度随之变）；仅 1 个或 0 个会话时不报错（按钮禁用/无效果）；`--lint`/`--pack` 通过；弹窗相关静态路径无残留引用。**风险**：`media.cycle` 的循环语义（到末尾是否回绕）需定；`selectedApp` 仍在实例存储沿用 |

---


## P1 · 纯声明式插件（零新权限，建议首批）

> 依赖：EV-01（仅 P1-2 启动器需要）、EV-02（仅 P1-3 系统资源需要）。P1-1 文件速览、P1-4 概览卡无阻塞。

| #         | 插件（id）                                  | 整合功能                                   | 实现要点                                                                                                                                                      | 依赖             | 验收                                                                   |
| --------- | --------------------------------------- | -------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------- | -------------- | -------------------------------------------------------------------- |
| **EV-05** | **文件速览** `dp.file-peek`                 | D3 文件计数/最近打开 + B8 今日进度                 | `items.fs` 只读投影（复用 folder-tray 的 fs 原语，`action: open`、`hiddenField` 可选）+ `text` 行显示计数 + `progress` 行显示今日进度；`settings.fields` 用 `folder` 类型选路径             | 无（File 位已有）    | `--lint`/`--pack` 通过；指向含 50 文件的目录时显示前 N 条 + 计数；空目录显示 `emptyText`     |
| **EV-06** | **快捷启动器** `dp.launcher`                 | D1 固定应用/网址 + D4 打开系统面板（`ms-settings:`） | `items.static` 多格按钮（`text`/`icon`/`commandId`），`commandId` 形如 `shell.open:https://…`、`shell.open:ms-settings:network-wifi`；`ui.zones.top.buttons` 放常用 3 个 | EV-01          | 点击打开系统设置/浏览器；10 个按钮不溢出（按 `spanCols` 排布）；`--lint` 校验 `shell.open:` 前缀 |
| ~~**EV-07**~~ | ~~**概览卡** `dp.overview`~~ → **23:05 降级/待定**：改为**纯效率版概览**（今日进度 + 待办计数 + 最近文件），去掉流量/音量等监控项；去掉后只剩「今日进度」一项价值，**待 EV-09/EV-10 落地后再评估是否合并进日历/待办** | — | 不单列插件；若做，形态为「效率概览卡」，不含监控数值 | — | 不适用（降级） |
| ~~**EV-08**~~ | ~~**系统资源 Plus** `dp.system-resource-plus`~~ → **23:05 移出（系统监控类）**；`sample.system-resource` 既有 8 项随 EV-18 原样下放，不再扩展 | — | — | — | 不适用（移出） |

---


## P2 · 需插件自带 1 个能力实现（中优先级）

| # | 插件（id） | 整合功能 | 需要的能力（**插件自带 provider 实现**） | 实现要点 | 验收 / 风险 |
|---|---|---|---|---|---|
| **EV-09** | **日历时钟** `dp.calendar` | B1 时钟/世界时钟 + B2 日历农历 + B3 倒计时 | 时间提供（插件自带 `clock` provider，按 `intervalMs` 出帧；宿主只做通用 `text`/`progress` 渲染） | 插件 provider 产 `text`（时间/日期/农历）；`items.static` 排月历；农历 1900–2100 查表放在插件包内（不占宿主体积） | 时间每秒/每分刷新；农历离线可用；`--lint` 旧 manifest 通过（只增不改） |
| **EV-10** | **待办便签** `dp.notes` | B5 待办 + B6 便签 | 状态存储 = 舞台的 `InstanceStore`（通用，任何插件可用）+ 插件 provider 做列表管理 | `items.static` 多格文本 + 勾选命令 `notes.toggle:<id>`；设置页 `text` 字段新增条目；持久化走 `InstanceStore` | 新增 3 条待办重启后仍在；勾选后划线/消失；`--lint` 对超长文本截断 |
| **EV-11** | **番茄专注** `dp.focus-timer` | B4 番茄钟 + B7 久坐/饮水提醒 | 插件自带 `timer` provider（计时状态写实例存储）+ 到期调舞台的通用 `notify` 原语（EV-12） | `progress` 显示剩余时间（`value` 0..1）；`zones.top.buttons` 起停（`timer.toggle`/`timer.reset`） | 计时精度 ±1s；最小化/重启后状态恢复；到期有提示。**风险**：无 Notify 时降级为状态栏文案闪烁 |
| **EV-12** | **通知原语**（舞台级通用动作，非插件） | 番茄钟到期、待办到期、阈值告警共用 | **宿主舞台**提供 `Notify`（`WidgetEffect{Type="notify"}` 统一入口；`TrayIcon` 已有气泡/系统 toast） | 任何插件 provider 可声明调用；**不做能力位门控**；限频防刷屏（1 次/5s） | 连续触发 10 次不刷屏；参数（标题/正文）来自 provider；无审计日志要求 |
| **EV-13** | **剪贴板历史** `dp.clipboard` | D2 最近 N 条文本 | 插件自带 `clipboard` provider（宿主**只给**极薄的 Win32 P/Invoke 直通，**不做能力位、不做门控**；`OpenClipboard/GetClipboardData`/`SetClipboardData` 由插件 provider 调） | 实例存储保留最近 20 条，脱敏（密码/卡号不落盘）；点击条目写回剪贴板；宿主消息循环不接 `WM_CLIPBOARDUPDATE`（由插件 provider 轮询） | 复制 3 条文本按序显示；点击写回；敏感内容不持久化。**风险**：剪贴板轮询周期需定（建议 500 ms） |

> **能力编号不再新增**：旧 `WidgetCapability` 位掩码（0–13）只作兼容；新能力一律「插件自带 provider」，**不向宿主申请**。

---

## P3 · 需插件自带外部能力（联网 / 电源 / 传感器 / 音频）

| # | 插件（id） | 整合功能 | 需要的能力（**插件自带 provider 实现**） | 实现要点 | 验收 |
|---|---|---|---|---|---|
| ~~**EV-14**~~ | ~~**电源控制** `dp.power-tools`~~ → **23:05 移出（系统控制类）**；关机/休眠/锁定/重启与亮度控制不做 | — | — | — | 不适用（移出） |
| ~~**EV-15**~~ | ~~**系统传感器** `dp.sensor-monitor`~~ → **23:05 移出（系统监控类）**；温度/风扇/显存温度不做 | — | — | — | 不适用（移出） |
| **EV-16** | **天气信息** `dp.weather` | E1 天气 + E2 汇率（二选一） | 插件自带 `weather` provider（HTTP 请求在插件内，宿主不代发） | 超时 5s、失败静默降级、无 key 存储；**不再需要宿主 `Network` 位** | 断网显示缓存/`--`；请求由插件发出；不写宿主日志。**23:05 定位调整**：归「效率信息」而非监控，排在全部效率插件之后 |

---

## 依赖关系图

```
EV-01 命令路由 ──┬── EV-06 启动器
                 └── EV-03 命令文档
EV-05 文件速览（独立）
EV-11 番茄钟 ──── EV-12 通知原语（否则降级状态栏）
EV-13 剪贴板（独立）
EV-09/EV-10（独立）
EV-16 天气（效率信息，靠后）
~~EV-02/07/08/14/15 已裁撤/移出/降级，不在依赖图内~~

── provider 化（零审核 / 零维护）──
EV-17 契约 ── EV-18 能力实现下放插件包 ── EV-19 命令分派 provider 化
EV-20 自带 provider 加载路径 ── 依赖 EV-17；EV-19 之后启用 EV-06/EV-11 的通用命令
EV-21 媒体源箭头按钮（废弃弹窗）── 依赖 EV-19（media.cycle 走 provider 路由）；与 EV-18 的 MediaProbe 下放同批
```

## 里程碑

| 里程碑 | 内容 | 出口标准 |
|---|---|---|
| **M-E1** | P0 完成（EV-01–04） | `--lint` 通过新命令前缀；AOT 构建 0 警告；`host.log` 无未处理效果 |
| **M-E2** | P1 完成（EV-05、EV-06；EV-07/08 已降级/移出） | 2 个新 zip 产出；`--lint`/`--pack` 全通过；目视验收 2 个真机实例。**进度**：EV-05/EV-06 曾落地后回退，当前未开工 |
| **M-E3** | P2 完成（EV-09–13） | 5 个插件各有自带 provider 实现；4 个 zip 产出；`--lint` 通过 |
| **M-E4** | P3 完成（仅 EV-16；EV-14/15 已移出） | 天气插件自带 provider 实现（联网）；无宿主门控依赖 |
| **M-E0** | **P0′ 完成（EV-17–20）** | provider 契约冻结；宿主核心只含舞台 + 加载 + 存储（**无内建能力**）；官方三插件与第三方走同一加载路径；第三方 native/script 插件可加载出帧（无审计门） |
| **M-E0.1** | EV-21 完成（媒体源箭头按钮） | 媒体源弹窗下线；功能区左中/右中箭头可切换媒体源；`host.log` 无 `selectMediaSource` 残留 |

## 风险与待定

1. **`shell.open:` 目标范围**（EV-01）：舞台通用动作只做**形式校验**——允许 `https?://`、`ms-settings:`、`explorer.exe` 三类；`.exe/.bat` 不在首期（需要时由插件自带 provider 处理，或后续放宽）。
2. **计时/通知**（EV-11/12）：舞台没有跨实例的持久计时器，番茄钟状态放 `InstanceStore` 并在重启时恢复；若不做 EV-12，番茄钟降级为「无到期提示的计时显示」。
3. **农历**（EV-09）：查表 1900–2100 放**插件包内**（不占宿主体积）；需引用标准农历表作为数据来源。
4. **字体与图标**（P1 全部）：`icon` 必须是 §7 别名，新增别名需同源登记（`WidgetSpecLinter` 校验）；启动器按钮的 `icon` 只能从现有限定集合选。
5. **版本号**：`DesktopPallet.Host.csproj` 的 `Version` 当前为 `0.5.0`（与 tag `v0.5.0` 对齐）；插件各自独立版本号，新插件从 `1.0.0` 起。
6. **旧 manifest 兼容**：`capabilities` 位掩码成为「兼容字段 + lint 提示」；旧插件不声明 `provider` 时走默认声明式路径，行为不变。

## 零审核 · provider 化的直接影响（22:45 立，22:53 重写）

- **取消**：能力位评审门槛、`consent` 门、`host.log [audit]` 记录、事件频次限制。P3 不再「先过评审」——改为「按插件实现成熟度排序」。
- **能力位的去向**：`capabilities` 位掩码只保留为**旧 manifest 兼容字段 + `--lint` 字段联动校验**（如声明 `File` 位时组件管理器可提示「读文件夹」），**不再做运行时门控**；新能力一律「插件自带 provider」。
- **舞台保留的只有通用原语与画面不变量**：`shell.open:` 通用动作、`Notify` 通知原语（EV-12）、`InstanceStore` 状态存储、`DesktopProbe`/`ShellBridge`/主题/DPI 度量。
- **保留**：`--lint` 规范校验（字段/布局/图标别名/`provider` 字段联动）；`Plugin-spec` 的声明契约仍要冻结，否则第三方没有稳定接口可用。
- **新增**：EV-17–21（provider 契约、**能力实现下放插件包（零内建）**、命令分派 provider 化、自带 provider 加载路径、媒体源箭头按钮）。
- **未决**：第三方 provider 的**进程模型**（进程内 / 独立进程）需 EV-20 时定；QuickJS 回归与否推迟到有插件实际以 `kind: "script"` 声明时再决定（宿主不预置）。

### 附：媒体源弹窗下线清单（22:51 确认，随 EV-21）

用户确认：**媒体源弹窗后续不需要**，改为功能区**左中 / 右中**两个箭头按钮（上一个 / 下一个媒体源）。下线范围：

| 位置 | 现状 | 处置 |
|---|---|---|
| `publish/widget-v3/media-control/manifest.json` | `dialogs:[{id:"mediaSource"}]` + `showDialogSpec:"mediaSource"` + `settings.fields[selectedApp]` 的 text/help 指向弹窗 | 删 `dialogs`/`showDialogSpec`；`settings` 保留 `selectedApp`（存储键沿用，只是不再通过弹窗选）；`texts` 的 `mediaSource.*` 改为箭头按钮 tooltip |
| `HostActions.cs` | `DispatchEffect("selectMediaSource")` → `OpenMediaSource` → `DialogWindow.OpenMediaSource` → `BuildMediaSourceList(MediaProbe.GetSessions())` | 删 `selectMediaSource` 分支与 `OpenMediaSource`/`BuildMediaSourceList`；`MediaKick` 仅在确有重试入口时保留 |
| `DialogWindow.cs` | `DialogMode.MediaSource` 模式 + `OpenMediaSource(spec, host)` | 删该模式；`MediaSourceDialogHost` 一并移除 |
| `DeclarativeWidgetComponent.cs` | `Invoke("settings")` 在 `Media` 位下弹窗；`SelectedSession()` 读 `selectedApp` | `settings` 改走设置页（或 no-op）；`selectedApp` 继续作为当前选中媒体的存储键；`HandleMediaCommand` 增 `media.cycle:prev/next` |
| `plugin-spec-v1.md` §12 / §4.3 | §12.2 示例 `dialogs["mediaSource"]`；§4.3 写「多媒体源时弹选择窗口」 | 文档改为箭头按钮语义；`dialogs[]` 机制本身保留（供其它插件用），只是媒体插件不再使用 |
| `publish/widget-v3/media-control/manifest.json` 的 `ui.primitives` | 只有 `media-control` | 增两个 `button`：左中锚点（`cellAnchor` 指向左侧、纵向居中）、右中锚点；`command` 分别为 `media.cycle:prev` / `media.cycle:next`，`icon` 用现有别名 `prev` / `next` |

**交互语义（22:53 定稿，按建议采纳）**：① `media.cycle` **到首/尾回绕**（`prev` 在首个时跳到最后一个，`next` 在末个时跳回第一个）；② 仅 1 个或 0 个会话时按钮**无效果且不报错**（不灰显——当前 8 区 chrome 无禁用态渲染）。

## 本表未纳入（该清单中明确不做或后置）

- **系统监控/控制类（23:05 移出范围）**：A2 温度/风扇、A3 进程 Top N、A4 磁盘读写、A5 显存/网卡、A6 系统信息、A7 阈值告警、C1 音量控制、C2 音频设备切换、D5 电源操作、D6 屏幕亮度 —— 不做；系统资源插件 `sample.system-resource` 维持既有 8 项，不再扩展。
- **D7 截图/取色器**、**D8 Everything 搜索**、**D9 网络测速**、**C3 歌词**、**C4 会话列表增强**：依赖外部进程或系统级交互，超出声明式原语边界，归入后续独立评估。
- **E3 RSS/头条**、**E2 股票/加密货币**：与 EV-16 同属联网类，且时效性/误报成本高，待 EV-16 落地后再评估。
