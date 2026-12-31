# 桌面开发框架研究与 DesktopPallet 平台化可行性评估

> 日期：2026-12-31｜基线：DesktopPallet V0.6.0（`5df3d31`）、`docs/ARCHITECTURE.md`、`docs/plugin-spec-v1.md`（v2.5 口径）、`docs/PROVIDER_RUNTIME_ROUTE.md`、`docs/WIDGET_EVO_PLAN.md`、`docs/OUTREACH_FRAMEWORK.md`。
> 性质：外部调研 + 内部条件评估；不改动代码，结论供路线决策。

## 0. 结论摘要

1. **桌面开发「框架」是一个被混用的词**，至少包含四类产品：UI 工具包/渲染引擎（Qt、WPF、Avalonia、Flutter）、应用外壳/运行时（Electron、Tauri）、系统级桌面小组件宿主（Rainmeter、WidgetKit、Windows 小组件板）、扩展/插件平台（VS Code 扩展 API、Obsidian、Raycast）。DesktopPallet 目前属于第三类的形态、第四类的机制。
2. **DesktopPallet 不具备成为通用桌面应用开发框架的条件，也不应朝这个方向走**：没有任意布局/自定义绘制/多窗口/跨平台，与「只做桌面体验与效率、最小宿主」的产品边界直接冲突；该赛道被 Qt/Electron/Tauri/.NET/Flutter 占据，机会成本极高。
3. **具备成为「Windows 桌面小组件平台 / 插件 SDK」的架构条件**，且骨架已经成立：冻结契约（manifest v2.5 + IPC + ABI v4）、宿主只留舞台、官方与第三方同构、三档载体（纯声明式 / module / 任意语言 provider.exe）、`--lint`/`--pack`、AOT 零依赖分发。架构不是瓶颈。
4. **真正缺的是开发者侧产品化与生态**：无独立 SDK/脚手架（样例依赖宿主源码才能编译）、第三方文档停留在 v2.1、无本地联调与协议自测工具、无 CI 与兼容性回归线、无分发索引与社区、单一维护者。这些缺口按严重度排序，详见 §4。
5. **建议定位措辞**：对外称「桌面小组件平台 / 插件开发套件（Platform / Plugin SDK）」，不称「框架」；用 Rainmeter 的生态量表（20 年、十万级皮肤）对齐自身位置，先补齐 P0 开发者通路，再谈平台化。

---

## 1. 桌面软件开发框架全景

### 1.1 分类与代表

| 类别 | 代表 | 语言 / 渲染 | 典型体积 | 知名产物 | 核心取舍 |
| ---- | ---- | ---- | ---- | ---- | ---- |
| Web 外壳（自带内核） | Electron（约 125k★） | JS/TS + Chromium/Node | 80–150 MB | VS Code、Slack、Discord、Obsidian | 生态与一致性最好；体积与内存成本最高，Chromium 安全面随包 |
| Web 外壳（系统 WebView） | Tauri 2（约 114k★）、Wails（约 37k★）、NW.js、Neutralino | Rust/Go + 系统 WebView | 数 MB–20 MB | 大量中小工具 | 小体积；依赖 WebView2/WebKitGTK，跨平台行为差异与 Rust 门槛 |
| 跨平台原生 / 自绘 | Qt 6（C++/QML，商业 + LGPL）、Flutter Desktop（Dart）、Avalonia（.NET）、.NET MAUI、Uno、Compose Multiplatform、Slint、egui/iced | 各自 | 30–70 MB | Telegram Desktop、OBS、VLC、KDE | Qt 原生能力与性能最强；Flutter/Avalonia 自绘一致性强，桌面细节（输入法、无障碍、多窗口、打印）需自行补课 |
| Windows 原生 | Win32/MFC、WinForms、WPF、WinUI 3 / Windows App SDK | C++/C#/XAML | 小–中 | Visual Studio 外壳、大量企业客户端 | 系统保真度最高；仅 Windows；WinUI 3 仍在追赶 WPF 的成熟度 |
| 平台原生 | SwiftUI/AppKit、GTK | Swift / C | 小 | macOS / Linux 原生应用 | 单平台最优；不跨平台 |
| 系统级小组件宿主 | Rainmeter（GPL-2.0，约 6k★，2026-12 发布 5.0.3）、Windows 11 小组件板（Adaptive Cards，Win+W 面板）、macOS WidgetKit、KDE Plasma 小组件、GNOME Shell 扩展、Seelen UI / Zebar / DeskDash（HTML 或配置驱动） | INI + Lua + C++ 插件 / 声明式卡片 / SwiftUI / QML | 常驻 15–30 MB 级 | Rainmeter 十余年皮肤生态（社区称十万级，近 100 个版本累计下载约 7,500 万次） | 不与通用应用框架竞争；比拼的是**皮肤/组件生态、安装即用、资源占用** |
| 扩展/插件平台（横切） | VS Code 扩展 API、Obsidian 插件、Raycast Extensions、Figma Plugins | 宿主定义 API + 进程内外沙箱 | — | 各自生态 | 关键成功变量是**API 稳定性、脚手架、调试链路、分发与审核模型** |

### 1.2 从全景可提炼的规律

1. **框架的护城河是「生态 × 时间」而非架构**。Electron 体积长期被诟病仍稳居第一，靠的是 Web 人才池与 npm 生态；Rainmeter 技术上远不如 Qt，仍靠 20 年皮肤库占据 Windows 桌面小组件。
2. **框架卖的是「开发者的确定性」**：可编译的 SDK、可本地调试、版本兼容承诺、文档与样例。缺一项，第三方第一步就会流失。
3. **小组件赛道的分化点**：Rainmeter 可编程但无隔离、无权限模型；Windows 小组件板有商店分发但只能在面板内、保真度受限；HTML 系（Seelen UI/Zebar）表达力强但缺成文的安全模型。**「声明式 + 可编程且带进程隔离 + 轻量原生」这个位置目前是空的。**
4. **系统自带不等于替代**：Windows 11 小组件板 2026 重建后开放 200+ 组件，但仍不能放桌面；桌面内嵌托盘与图标网格对齐是第三方产品的生存空间。

---

## 2. DesktopPallet 已具备的条件（架构资产）

| 资产 | 事实依据 | 对平台化的意义 |
| ---- | ---- | ---- |
| 三层边界清晰 | `Core`（契约/几何）→ `ProviderSdk`（`ProviderRunner` + `DeclarativeFrameEngine`）→ `Host`（舞台） | 宿主可被替换/收敛，插件不依赖宿主实现细节 |
| 冻结契约只增不改 | manifest v2.5、`IWidgetProvider` 管道协议（长度前缀 JSON，7 个 op）、ABI v4、`minRuntimeVersion` | 已有「第三方不被升级破坏」的规则基础 |
| 官方与第三方同构 | 8 个官方插件全部走 `widgets/` 同一加载路径，无内建特权分支 | 平台公平性的证明，而非口号 |
| 三档载体、语言无关逃生舱 | `declarative` / `module`（`provider-host --module`）/ `native`（自带 `provider.exe`，任意语言实现管道协议） | 不与框架锁定；第三方可用 Go/Rust/Python 接入 |
| 声明式 UI + 统一帧路径 | 网格单元格/占格/九宫格锚点、8 区外延、DisplayList 命中/绘制/坐标同源、D2D/DComp 自绘 | 「零代码组件」与统一视觉的前提 |
| 工具链雏形 | `--lint`、`--pack`、`--list-widgets`、`--purge-widget`、`widget-manifest.schema.json`、`--lint` 与加载期共用 `WidgetSpecLinter` | 已有平台该有的校验入口 |
| 极轻分发 | 宿主 AOT 约 6.9 MB + `provider-host.exe` 约 6.8 MB，零运行时依赖、便携目录 | 相比 Electron/Tauri 的差异化卖点 |
| 理念与传播框架已立项 | `docs/OUTREACH_FRAMEWORK.md`：三类受众、统一口径、官网/社区/视频 | 平台化需要的外部叙事已备好 |

**判断**：从「宿主只留舞台 + 可冻结契约 + 进程外 provider」出发，DesktopPallet 的**平台内核已经成立**，这在同类个人项目中并不常见。

---

## 3. 成为「开发框架」还缺什么（差距与硬约束）

### 3.1 「通用桌面应用框架」方向：不具备条件

| 框架核心能力 | DesktopPallet 现状 | 差距性质 |
| ---- | ---- | ---- |
| 任意布局与自定义绘制 | 声明式原语封闭（`items`/`media`/`media-control`/`button`/`value`/`progress`/`text`）；图标仅别名表 + `glyph:`；动画仅 rotate/marquee/pulse；`dpw_canvas_draw` ABI 有定义但未启用 | 模块级缺失，非补丁可解 |
| 窗口/多窗口/菜单/输入控件 | 仅托盘元素化画布 + 纯自绘对话框；无独立窗口、文本框、下拉框、滚动容器等通用控件语义 | 舞台定位决定 |
| 平台覆盖 | Windows 11 专用（Win32/D2D/DComp/Progman/WorkerW/Shell） | 与跨平台框架不在同一竞争面 |
| 开发者分发物 | 无 NuGet/独立 SDK，样例依赖 `Core`/`ProviderSdk`/`Host` 源码；无 CI | 工程投入问题 |
| 生态与治理 | 单一维护者、无社区、无索引/市场、无更新渠道 | 时间问题 |

结论：转通用应用框架等于重做 Qt/WPF/Electron 的子集，且违反 `WIDGET_EVO_PLAN.md` §0.1「最小宿主、零内建」与 §0.2「只做桌面体验与效率」的范围收敛。**否决。**

### 3.2 「桌面小组件平台 / 插件 SDK」方向：有条件成立，缺口在开发者侧

| 维度 | 现状证据 | 成熟度（1–5） |
| ---- | ---- | ---- |
| 架构与契约设计 | 三层分层、冻结契约、只增不改、同构加载 | 4 |
| 运行时承载与隔离 | 三档载体、每实例一进程、Job Object/看门狗 | 4 |
| 声明式表达力（组件域） | v2.5 已覆盖列表/值/进度/按钮/浮层/对话框/设置表单/动效；仍受原语封闭限制 | 3 |
| 开发者工具链 | `--lint`/`--pack` 在宿主 exe 内；无脚手架、无独立 CLI、无本地调试与协议自测 | 1.5 |
| 外部文档 | `widgets/README.md` 仍停在 v2.1（纯声明式/能力位门控/审计），与 v2.5 产线相反；官网/开发页未上线 | 2 |
| 兼容性记录 | v2.0 破坏性移除脚本、v2.5 provider 化、`provider-host` 方案 A 与 IPC 紧凑化均在数周内完成；「只增不改」尚未经长时间验证 | 2 |
| 质量保障 | 仓库无 `.github/workflows`；无第三方兼容回归线（文档已列为待办） | 1.5 |
| 分发与发现 | 无组件索引/展厅/更新机制；零审核下用户自担风险已写明 | 1 |
| 社区与治理 | 单人维护；Discussions 未建；无贡献指南 | 1 |

> 表中 1–5 为基于仓库事实的定性评分，非行业基准。

---

## 4. 若要走平台化，建议路径（按依赖顺序）

### P0 · 让第三方「明天就能写出并跑通一个组件」（阻塞一切）

1. **独立 SDK 与契约包**：抽出 `DesktopPallet.Contracts`（模型 + 协议 + `DeclarativeFrameEngine` 最小面），以 NuGet 或单文件源码包分发；明确「实现管道 JSON 协议不需要引用任何 DesktopPallet 程序集」。
2. **脚手架与模板**：`_template`（纯声明式）与 `_sample-native`（自带 provider）补齐为可独立编译的最小工程；提供 `dotnet new` 模板或直接可拷贝目录；至少给出 **C# + Python（或 Go）两个与宿主源码零耦合** 的 hello-world。
3. **独立 CLI**：把 `--lint`/`--pack`/`--list-widgets` 从常驻宿主拆出为 `dp-cli`（或单文件工具），第三方无需运行宿主即可校验与打包。
4. **本地联调与协议自测**：dev 目录加载说明、宿主/ provider 日志开关、管道协议自测脚本（不依赖 GUI 断言 7 个 op 正确应答）。
5. **重写 `widgets/README.md` 至 v2.5 口径**，以 `plugin-spec-v1.md` 附录 A 为唯一真相源。

### P1 · 把「契约稳定」从口号变成制度

- 将 manifest 与 IPC 冻结为 **Platform SDK v1.0**，写清 semver 与废弃策略；`minRuntimeVersion` / `minCoreAbi` 双向校验。
- 建立**兼容性回归线**：一个不引用任何 DesktopPallet 项目、用 Go/Rust/Python 写的 `provider.exe`，在每次宿主发布前自动 `--lint` 并出帧（`PROVIDER_RUNTIME_ROUTE.md` §5.2 已提出，未落地）。
- 补最小 CI（构建 + lint + 协议回归），这是外部开发者评估项目可信度的第一信号。

### P2 · 提升组件域表达力（按真实插件诉求驱动，不预支）

- 在「只增不改」下评估高频缺口：列表/输入/图片/图标集扩展、键盘与无障碍、`dpw_canvas_draw` 是否有限启用（明确「自定义绘制」的安全与责任边界）。
- 每加一个接口至少支撑 2 个插件（沿用既有排序原则）。

### P3 · 生态与分发（在 P0–P1 之后）

- 组件索引（GitHub Topic / 静态 JSON 索引 + 官网展厅），不设审核与官方认证；沿用 `OUTREACH_FRAMEWORK.md` 的责任边界措辞。
- 官网「插件与开发」页、GitHub Discussions 板块、组件模板库、教程视频。
- 用 Rainmeter 对照审视自身：生态量级差异是数量级，短期目标应是「可被第三方独立完成并分享第一个组件」，而非下载量。

### 不建议做的事

- 不新增「通用应用框架」定位、不引入 WebView、不做跨平台。
- 不在契约仍高频变动时大规模招商/推广；先让开发链路闭环。

---

## 5. 一句话回答

**DesktopPallet 有条件成为「Windows 桌面小组件平台 / 插件 SDK」，但不具备也不应成为「通用桌面应用开发框架」；当前瓶颈不在架构，而在开发者通路（SDK、脚手架、CLI、文档、兼容性验证）与生态，按 P0→P3 补齐即可从「有插件系统的应用」跨到「可被第三方依赖的平台」。**
