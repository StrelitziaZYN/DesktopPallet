# 把 HID Battery Hub 做成 DesktopPallet Widget 的可行性研究

> 研究对象：`E:\Program Files\Workbuddy Files\个人vibe\HIDBattery`（HID Battery Hub v1.6.2，Python + PySide6 + hidapi）
> 部署副本：`E:\系统工具\HID Battery`
>
> **过时说明（2026-12-24）**：可行性结论仍有效（能力执行器在 Core 侧），但 QuickJS 脚本引擎已从核心移除，`Battery` 能力需以声明式原语/数据源承载（规范 v2.0，见 `docs/plugin-spec-v1.md` 与 `docs/MIGRATION_ROADMAP.md`）；文中 `widget.js` 描述为历史模型。

## 1. 结论（TL;DR）

**可以做，但不能把 Python 项目原样"全量塞进一个 QuickJS widget"。**
正确形态是：**Core 侧新增受信的 `Battery` 能力执行器（HID 读取 + 协议 + 历史持久化），widget 只做展示与纯计算**——这正好符合 v3 架构"敏感面留在 Core/Host，widget 只产出 display-list"的边界。

- 约 80% 的用户价值（多设备电量、充电/连接状态、历史与续航估算、低电量提醒）**可以**落地；
- 100% 复刻（Python 动态协议插件、任意 PNG 设备图标、Mica/Acrylic 材质、曲线图表、AI 提示词生成接入包）**不建议也不必要**，其中一部分由 DesktopPallet 宿主天然替代，其余受 widget 显示模型限制。

## 2. HID Battery Hub 现状

| 维度 | 现状 |
|---|---|
| 技术栈 | Python 3 + PySide6（Qt）+ hidapi + SQLite；PyInstaller 打成单文件 `HIDBatteryHub.exe`（约 26 MB） |
| 源码规模 | ~8 450 行（`main.py` 452、`app/*.py` 约 7 700、`app/protocols/*.py` 约 334） |
| 数据读取 | `app/hid_core.py`（枚举 HID 接口 / 开集合 / 读写报告，215 行）+ `app/scanner.py`（按 profile 匹配 VID/PID/usage_page 并查询，287 行） |
| 协议 | 内置 3 个：`mchose_v2`、`mchose_classic`、`flydigi_newxinput`；用户可通过 `protocols/*.py` 动态加载（`plugin_store.py` 用 `exec` 执行 Python 源码，支持 AI 生成的"接入包"JSON） |
| 配置 | `config/profiles.json`：声明式参数（report_id/size、命令码、回包偏移、电量/充电/连接下标、校验等） |
| 数据存储 | `data/history.db`（SQLite）：`samples(id, uid, name, percent, charging, ts, did, conn)` 与 `devices(uid, name, vendor, first_ts, last_ts, last_percent, did)`；默认 300s 记录一次、保留 30 天 |
| 核心算法 | `history.py`（518 行）：`record / points / stats / spans / predict`（剩余可用时间）/ `endurance`（满电最长可用），按中位数与充放电分段估算 |
| 界面 | 托盘图标 + 悬浮面板（设备卡片：图标/名称/连接方式/电量/更新时间）+ 设置窗口（通用/电量统计/接口设置）+ 提示词生成页 |
| 调度 | `main.py` 用 `QThread` 跑一次全量扫描（`scan_devices`），硬超时 15s（设备休眠/接收器半掉线会阻塞 hidapi），刷新间隔默认 300s |

功能特性详见其 `README.md`：托盘电量、悬浮面板、24h/7d/30d 历史、续航估算、低电量提醒、多品牌协议、图标自备、Mica/Acrylic 与动效、中英双语、开机自启、单实例。

## 3. 与 DesktopPallet v3 架构的对照

v3 三层边界（历史模型；现行边界见 `docs/plugin-spec-v1.md` 与 `docs/MIGRATION_ROADMAP.md`）：

- **Core**：包管理、渲染、能力执行器、窗口/托盘；**唯一能碰系统资源的地方**。
- **Host**：全局单例 QuickJS 子进程，只跑 `widget.js`，注入只读 `dp` 快照，无任何系统句柄。
- **Widget**：`manifest.json + widget.js + assets/` 组件包（`.zip`，V2.0 起无签名），只产出 display-list 帧（`title / icon / slots / items`）。

HID Battery Hub 的能力绝大部分落在"敏感面"：

- 打开 HID 接口、发 Output/Feature Report、读回包 → **必须 Core**；
- 访问 `history.db` / `profiles.json` / `assets/icons` → **必须 Core**；
- 低电量系统通知、托盘图标 → **必须 Core**（widget 无窗口/通知能力）；
- 曲线图 → 当前 display-list 只能画图标/文字/进度条（Canvas 能力存在但 v3 首批未开放）；
- 只有"把设备列表拼成展示帧"和"按历史样本做纯数学估算"适合放在 widget。

## 4. 功能映射表

| HID Battery Hub 功能 | 落到哪层 | 可行性 | 说明 / 代价 |
|---|---|---|---|
| HID 枚举与电量读取（3 个内置协议） | Core 新增 `Battery` 能力（如 `1<<10`） | ✅ 可行 | 用 Win32 `SetupAPI`（`SetupDiGetClassDevs` 枚举 HID）+ `hid.dll`（`HidD_GetAttributes` / `HidD_GetPreparsedData` / `HidP_GetCaps` / `HidD_GetFeature` / `WriteFile` / `ReadFile`）实现，纯 P/Invoke、AOT 友好；`profiles.json` 的声明式参数可直接复用（report_id/size、命令码、偏移、校验）。需在后台线程带超时（对标原项目 15s 硬超时），不能阻塞 UI 线程 |
| 协议解析（MCHOSE v2/classic、Flydigi） | Core | ✅ 可行 | 每个协议约 100~130 行 Python，C# 重写量相当（约 400 行） |
| 用户自装 Python 协议插件 / AI 接入包 | Core（需重新设计） | ⚠️ 需变通 | QuickJS/Host 不能跑 Python，也没有文件/HID 访问。建议：能力位先只开放"声明式 JSON profile"（匹配 VID/PID/usage_page + 偏移 + 缩放/异或/校验类型枚举），覆盖大多数只读协议；代码级自定义协议留作后续"C# 内置"或 Core 侧受限脚本（不建议） |
| 设备电量 / 充电 / 连接方式展示 | Widget | ✅ 可行 | display-list 现有能力（图标+两行文字/进度条，以及 `layout:"text"` 文本卡片）；多设备一屏用网格 + 滚动，设置页排序/开关可复用本次"双击切换"模式 |
| 设备图标（用户上传 PNG） | Core 资源 | ⚠️ 部分 | 当前 widget 图标只支持 Core 的字形别名表；要做自定义图标需给 Core 增加 `assets` 资源加载（widget 包内引用 + 资源加载），或先用设备类型字形（鼠标/键盘/耳机/手柄）近似 |
| 电量历史记录（30 天）与曲线 | Core 存储 + Widget 展示 | ⚠️ 简化 | 存储可放 `%LOCALAPPDATA%\DesktopPallet\`（JSON 或 Core 内置 SQLite）；曲线图需 Canvas 能力（v3 首批未开放）或降级为"最近 24h 最高/最低/当前 + 趋势箭头"的文字摘要 |
| 剩余时间 / 满电最长可用估算 | Widget（纯计算） | ✅ 可行 | `predict/endurance` 逻辑（中位数斜率、充放电分段）可移植到 `widget.js`，数据由 Core 注入历史样本摘要（样本量大时做降采样） |
| 低电量提醒 / 托盘图标 | Core | ✅ 可行（新增能力） | Core 侧已有托盘/窗口体系，可加"通知"能力或壳层气泡；壁纸告警阈值配置由 widget 设置页回传 → Core 存储 |
| 设置页（阈值、刷新间隔、语言） | Widget + Core 存储 | ✅ 可行 | 现成设置页模式可复用；语言/主题遵循 Core 下发（`dp.theme`），不需要独立 i18n 引擎 |
| Mica/Acrylic 材质、动效、不透明度滑块 | Core 渲染 | 不移植 | 宿主底板为固定半透明材质，透明度滑杆已取消，无需移植 |
| 开机自启、单实例、托盘菜单 | Core 宿主统一提供 | 已由宿主替代 | 不需要在 widget 里重复实现 |
| AI 提示词生成接入包 | 不移植 | ❌ 不建议 | 是围绕 Python 插件生态的运维工具；改为声明式 profile 后由配置文件/文档替代 |

## 5. 推荐落地路线

**Phase 1 — 设备电量 MVP（建议先做）**

1. `WidgetAbi` 新增 `Battery = 1 << 10`（敏感能力，manifest 显式声明才授予；首次启用按现有约定走用户确认/`grants.json`）。
2. Core 新增 `BatteryProbe`（`src/DesktopPallet.Host/Interop/BatteryProbe.cs`）：后台线程按间隔枚举 HID，按内置协议读取；结果快照注入 `dp.batteryData`（对应 `dp.battery.devices()` 只读函数，方式同 `dp.perf.snapshot()`，避免反向 IPC 死锁）。
3. 新增 widget 包 `device-battery`：普通视图显示设备卡片（名称/电量/充电/连接/更新时间，电量 ≥0 用进度条，其余文字），设置页双击开关、拖动排序（可直接复用 `system-resource` 的模式）。
4. 验证：`--list-widgets` 检查 frame；Node 模拟协议解析与列表逻辑；实机用一个受支持设备（如 MCHOSE A7 V3 Pro）核对读数。

**Phase 2 — 历史与续航**

- Core 增加轻量持久化（`%LOCALAPPDATA%\DesktopPallet\battery-history.json` 或 SQLite 包），每 N 秒记录样本、保留 30 天；
- 注入降采样后的历史给 widget，`predict/endurance` 在脚本内计算；
- 设置页展示"当前 / 24h 最低 / 预计可用"。

**Phase 3 — 提醒与协议配置**

- Core 增加低电量通知（阈值可配），widget 设置页回传阈值；
- 声明式协议配置界面（对应原"接口设置"），替代 Python 插件导入。

## 6. 风险与注意点

- **阻塞与超时**：原项目特意用线程 + 15s 硬超时应对设备休眠/接收器半掉线；Core 执行器必须异步轮询，不能拖慢渲染/窗口消息循环。
- **设备独占**：厂商驱动（G HUB 等）可能独占接口，读取失败要静默重试并保留上次值；这点原项目已有成熟做法，可直接照搬语义。
- **能力模型扩展**：`Battery` 属敏感能力（能枚举 HID 设备），必须走 manifest 声明 + Host 授予交集 + 用户确认，并在 v3 文档 §6.1 能力表登记。
- **插件生态不可平移**：`protocols/*.py` 的动态 `exec` 模型与 v3 脚本包模型冲突，不能直接搬运——这是"全量"最大的缺口。建议明确接受"内置协议 + 声明式 profile"的收敛方案。
- **图表/图标**：曲线图依赖 Canvas（未开放）或降级；自定义 PNG 图标需要 Core 资源加载扩展。这两项不影响 Phase 1。

## 7. 工作量粗估

| 项目 | 估算 |
|---|---|
| Core `BatteryProbe`（HID P/Invoke + 3 协议 + 超时调度） | 约 600~800 行 C#，1~2 个工作日 |
| `Battery` 能力位 + 上下文注入 + 打包配置 | 约 100 行 |
| `device-battery` widget（展示 + 设置 + 双击开关 + 排序） | 约 300 行 JS，复用本次 `system-resource` 模式 |
| Phase 2 历史 + 续航 | 约 400~600 行（Core 存储 + JS 计算） |
| Phase 3 提醒 + 协议配置 | 视 UI 范围另估 |
