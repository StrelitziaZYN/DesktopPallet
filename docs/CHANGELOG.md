# 版本命名规则与更新日志

## 版本命名规则

版本号采用 `V x.y.z`（SemVer 三段，与 git tag 一致）：

| 位 | 含义 | 触发场景 |
| -- | ---- | -------- |
| `x` | 大版本号 | 产品逻辑变动 |
| `y` | 小版本号 | 架构更新、接口和能力更新 |
| `z` | patch | UI 小改动、修复问题 |

- 提交标题不写版本号，版本交给 tag；历史 tag 不改写，产品展示名与 tag 解耦。
- 当前版本为 `V0.6.2`（主题包管理 + 设置中心标签页 + 逐格/整页双路径滚动 + 托盘 tooltip 修复）。

## 更新日志

### V0.6.2（2027-01-02）

- **主题管理（图标包 / 背景包）**：新增 `theme-spec-v1.md` 与 `ThemePackages.cs`，主题包为 `<Root>/theme/icons`、`theme/backgrounds` 下的 zip（`manifest.kind` 声明用途，背景支持 `fit`/`align`/`opacity`/`dim` 与 `light`/`dark` 明暗变体）；`ThemePackageService` 扫描/选择/热更新，配置新增 `IconPackId`/`BackgroundPackId`（默认 `dp.fluent-ui-icons`/`dp.fluent-ui-background`）；`ThemeBackgroundBinder` + `WidgetRenderer.DrawSceneBackground` 把背景图按圆角面板裁剪绘制在基底与描边之间，按“基底 alpha=(A−p)/(1−p)、背景 alpha=p”合成保持面板整体不透明度；托盘与对话框共用；`IconResolver` 改为「插件自有图标 → 当前图标包 → 内置包 `dp.chrome-icons` → fallback」；随附 6 个主题包（fluent icons/background、chrome-icons(Material Symbols)、liquid-glass、pure-color 黑/白明暗变体，背景 opacity 0.90），`tools/gen-theme-packs.py` 生成。
- **管理中心统一为「设置」对话框标签页**：任务栏右键菜单合并为「设置」；`manifest.tab = "config"`（新字段 + DP114 校验）的插件由宿主底部区 6 标签组展示、点击时懒加载 `ExternalProvider`（`WidgetRegistry.DiscoverSettingsTab` 扫 `widget/builtin` 与 `widget/packages`）；三页改为独立插件包 `publish/builtin/dp.page.{widgets,theme,about}`（`kind:"settings"`、`tab:"config"`、`provider.kind:"module"`、`minRuntimeVersion:"1.1.0"`），页面内容与交互全部在 `ProviderHost/Modules/Pages/`，宿主只保留通用外壳（`DialogWindow.Settings.cs`、`PageServices`/`PageContracts`）；取帧与命令全部后台线程异步往返（`WM_SETTINGS_REFRESH` + `_settingsEpoch` 丢弃迟到帧），消除切换标签卡顿；`ProviderHostContract.RuntimeVersion` 1.1.0、`ProviderSdk` 新增 `IProviderAttachments` 与 `ProviderContext.HostState`。
- **通用滚动机制：两条路径（整页 / 逐格）**：`WidgetFrame.ScrollTarget`（只增不改）由组件声明——`"page"`/缺省为整页（全部单元格）滚动，`"cell"` 为逐格（每个占用单元格）独立滚动；逐格按“内容高度超出所占单元格显示上限（`SpanRows × CellH`）”判定可滚动条目，滚轮只作用于指针所在的可滚动条目，键盘上下/翻页同步；滚动条绘制在对话框右外延区中部（多条横向并排、满高），仅滚动动画期间可见、不常驻不交互（`WidgetScene.Scrollbars` 增 `Opacity`/`Interactive`，`DisplayList` 增 `ScrollbarVisual`）；渲染器按 `ItemScrolls` 逐条目偏移平移与裁剪（条目矩形按网格落位、元素 `ey = ry + uY − 偏移`），`PickElementRect` 命中带为条目矩形 ∩ 显示区；`WidgetRenderer` 标签格式统一 `WordWrapping.Character`（居中/左对齐一致按字符换行，修复长文件名换行不一致），`MeasureLabelHeight` 与绘制同源；逐格动画目标/偏移在帧内容变化（如关闭实例）后正确保留与夹紧，命令完成后主动重取帧并沿用上一帧避免空帧清空滚动状态。
- **托盘与界面修复**：`NOTIFYICONDATAW` 补 `CharSet.Unicode`、`Shell_NotifyIconW` 补 `ExactSpelling`（修复 NativeAOT 下任务栏悬浮提示只显示首字母「D」）；关于页顶部改用应用标识 `dp.app`（蓝色底文件夹原色图标，`dp.chrome-icons` 增加 `publish/builtin/dp.chrome-icons/assets/icons/dp.app.png`）；`TrayIcon.AddIcon` 置 `NOTIFYICON_VERSION_4` 刷新 `szTip`；外延图标按按钮区 80% 居中缩小（`TrayChrome.ExtIconRatio`）。

### V0.6.1（2027-01-01）

- **开放源代码协议变更为 GPL-3.0**：`LICENSE` 替换为 GNU General Public License v3 全文（保留版权声明）；README、关于对话框与 CLI 同步；随包附带的 Material Symbols Outlined 子集字体及其生成的图标 PNG 仍为 Apache-2.0（见 `tools/fonts/NOTICE.txt`），组件包与宿主为独立作品，不因分发而改变各自许可。

- **R1 包内资源与图片元素**：`assets/` 资源统一打包（`manifest.icons`、图片元素 `type: "image"` + `asset`/`fit`/`tint`/`opacity`）；`PackageAssetStore` 对 zip 与开发目录同构；WIC 通用解码与主题着色；DP501–DP510 校验/配额；插件缺省字体改为 **Noto Sans**（候选链 Noto Sans SC/JP → Segoe UI）。
- **R1b 内置图标包与纯执行器**：新增 `publish/builtin/dp.chrome-icons`（`chrome.*` 与常用别名 + 单色蒙版 PNG，含 `@2x`/`@3x`，由 `tools/gen-chrome-icons.py` 从随仓库保存的 Material Symbols Outlined 子集（Google，Apache-2.0，与 Noto Sans 配套）离线栅格化生成）；`IconRegistry` 解析别名（插件 `icons` 优先、内置回退、未知回退 `chrome.fallback`）；核心删除 `AllowedIcons`/`TryResolveGlyph`，宿主删除 `GlyphForIcon` 与图标字体全部字形码位，对话框/外延/控件/官方插件全部改为别名；`iconBadges.glyph` 改为 `icon`。
- **R2 变换、过渡与稳定 key**：元素 `key`/`pivot`/`transform`/`transition`/`hit`；`TransitionScheduler` 按 key 跨帧插值（新目标从当前值重新瞄准、`wrap` 取最短路径、首帧直达）；16ms 过渡节拍、收敛/隐藏停表；命中不随旋转变形；矢量/文本/图片/控件统一走元素级矩阵与不透明度层。
- **R3 矢量图元与序列帧**：图元 `rect`/`ellipse`/`line`/`polyline`/`arc`（`fill`/`stroke`/`strokeWidth`/`radius`/`points`/`startAngle`/`sweepAngle`/`lineCap`）；序列帧 `type: "sprite"` + `sprite { asset, frameW, frameH, frameCount, fps, loop, playing }`；DP511–DP516 校验；schema/spec/SpecCheck（88 码/9 枚举）同步。
- **文档清理**：删除 10 份研究/历史路线文档（`FRAMEWORK_RESEARCH`、`MIGRATION_ROADMAP`、`WIDGET_EVO_PLAN`、`SIMPLIFY_ROUTE`、`*_ROUTE`、`OPTIMIZATION_CHECKLIST`、`OUTREACH_FRAMEWORK`），结论收敛到 `ARCHITECTURE.md`、`plugin-spec-v1.md` 与 `CHANGELOG.md`。

### V0.6.0（2026-12-30）

- **provider-host 共享运行时底座（方案 A，§4 项 1–6 全部落地）**：新增 `DesktopPallet.ProviderHost`（AOT 单文件 `provider-host.exe`，`ModuleDescriptor{Id, Factory}` 注册表编入 7 个官方模块）；`manifest.provider` 扩展 `kind: "module"` 与 `minRuntimeVersion`；`WidgetRegistry` 对 module 载体不解包、直接拉起 `provider-host --module <id>`，底座缺失或版本不足显式报错拒绝（不静默回落）；`ExternalProvider` 支持 `--module`；官方 7 个 zip 切 `module` 载体；`provider-host.exe` 随宿主部署，`providers/` 下 7 份 `provider.exe` 副本删除（30 M → 29 K）。
- **通用声明式引擎去业务命名（§4 项 5）**：`AppendPerfPrimitive`→`AppendSourcedPrimitive`（`source=sourced`）、`AppendPerfItemsSettings`→`AppendSourcedItemsSettings`（`type=sourcedItems`）、`IsPlaying`→`IsRunning`+`PlayAlias`/`PauseAlias`+`ResolveDynamicIcon`、`DistinctOptions`→`GetSourceOptions(sourceName)`+`ResolveOptionSource`、`HasMultiSource`→`HasMultiOption`、`IsAllApps`/`IsAppVisible`/`ToggleApp`→`IsAllSelected`/`IsOptionSelected`/`ToggleOption`；旧值（`perf`/`perfItems`/`playpause`）保留兼容，`optionsSource` 改为点分标识符形式校验。
- **IPC 紧凑帧字段（§4 项 6，只增不改）**：`ProviderResponse` 新增 `FrameData`（`WidgetFrame` 对象直嵌，一次序列化）；旧 `Frame` 文本字段保留；宿主优先读 `FrameData`，为空回退 `Frame`。
- **时记插件 `dp.shiji` 1.0.0**：倒计时日；主界面整行合并、名称左对齐 /「还有 N 天」右对齐、大字号、剩余天数升序；设置页上中「+」、左中按行两击删除、名称右侧可改开始日期、上下两类单选项（自由每 N 天 / 每 X 年·月·日，按月取月末）；8 区外延声明（`ExtensionButtons` 左外延按行按钮列、`SettingsButtonIcon`/`SettingsButtonCommandId` 覆盖区 7）；`WidgetFrameElement.Control` 增 `radio`/`input`/`dropdown`/`date` + `Options`；宿主通用自绘文本输入框与日历对话框（`DialogMode.Calendar`）。
- **托盘合成下沉（方案 B）**：局部窗口 + 静态区域 + DWM 原子平移——窗口矩形 = 托盘矩形 + 四周 `TrayPad`，`SetWindowRgn` 为紧贴面板轮廓的静态区域（首次/尺寸变化重建），平移拖动只发一次 `SetWindowPos(SWP_NOSIZE)`，DComp 偏移恒为 0、交换链铺满窗口客户区；解决全屏画布遮挡桌面图标与多托盘互相遮挡问题。
- **调试日志常驻化 + 任务栏右键菜单开关**：`ConfigStore.HostLogEnabled` 运行期可切换（`SetHostLogEnabled`，持久化到 `host.log.debug` 标记，启动初值由 `DESKTOPPALLET_LOG`/标记决定）；`UiThreadWatchdog` 常驻看门狗（日志开启时记录 `ui-slow-msg`/`ui-stall`/`ui-stall-still`）；`TrayIcon` 新增「调试日志」勾选菜单项；`HostActions` 补 `ShellExecuteW` 返回值判错（`ret<=32` 记 `shell-open-fail`）。
- **基线（部署目录，10 s 空闲采样，6 module 实例）**：宿主 CPU 46.9 ms/10s、私有工作集 88.2 MB、句柄 668；6 个 provider-host 各 0 ms/10s、16.7–21.5 MB、157–248 句柄。
- **文档**：`docs/PROVIDER_RUNTIME_ROUTE.md` §3.5 记录方案 A 全量落地；`docs/BUILDING.md` 同步 `--pack` 描述；`docs/plugin-spec-v1.md` 附录 A 同步 `module` 载体与 `minRuntimeVersion`；`docs/schema/widget-manifest.schema.json` 同步；新增 `docs/DRAG_COMPOSITING_ROUTE.md`、`docs/OUTREACH_FRAMEWORK.md`。

### V0.5.2（2026-12-29）

- **假死修复（待机唤醒 / Explorer 无响应）**：桌面图标度量签名校验从托盘 UI 线程移出，由 Shell 通知与低频兜底统一投递后台线程，同一时刻最多一个校验在飞；`ShellBridge.QueryDesktopViewMetrics` 改为独立 MTA 后台线程执行并设 1500 ms 超时与 60 s 在飞替换阈值，超时或 Explorer 僵死时回退注册表签名，不再阻塞单线程消息泵；`TrayIcon._reloadTimerPending` 改 `volatile` 保证跨线程可见性。
- **悬停高光响应修复**：鼠标移动、鼠标离开与 toast 入口补置帧签名脏标记，越过空闲降载的快速跳过分支，使静止的外部组件托盘立即绘制高光与清除光晕；空闲帧按需重建的降载优化与动画参数保持不变。

### V0.5.1（2026-12-29）

- **新增效率插件**：`dp.clipboard`（剪贴板历史，最近 20 条文本、点击写回剪贴板）、`dp.notes`（Markdown 便签，4×4 默认，内联只读预览 + 外部编辑器打开，右下字号浮动条每实例持久化）。到此官方插件共六个。
- **声明式 UI 能力增强**：清单行自动换行按实际排版高度撑高、`ellipsis` 溢出策略；功能区内容滚动映射到外延滚动条；命令反馈浮窗（1 秒后淡出）；组件管理左右两栏纵向滚动条、功能区扩为 8 列、无滚动时隐藏滚动条、实例内存占用读取 provider 工作集。
- **渲染性能**：托盘与对话框画刷按颜色跨帧复用（每帧 COM 画刷分配从数十次降到个位数）；圆盘封面图层与椭圆遮罩跨帧复用；空闲帧签名按需重建；单格元素单例；移除已废弃的 64×64 噪声位图生成。
- **常驻占用与媒体探测**：桌面图标度量监听由 1 Hz 轮询改为 Shell 变更通知（30 s 低频兜底）；媒体插件 GSMTC 刷新改异步完成回调、内容未变不重建快照、封面按曲目缓存、定时器随会话数自适应（空闲 1.5 s / 播放 0.5 s）；播放进度在两次刷新之间按时间外推。
- **退出与 provider 生命周期**：退出时并发、短超时关闭所有 provider（单实例 400 ms + 400 ms 后强杀），`shutdown` 回包先于释放；provider 新增 `--host-pid` 看门狗，宿主被强杀后 2 s 内自退出，不再占用安装目录；托盘窗口响应 `WM_QUERYENDSESSION`，关机/注销预收敛；修复 `ProviderRunner.Run<T>` 自递归导致的 provider 栈溢出崩溃。
- **架构与构建整理**：`WidgetBlobStore` 按实例隔离（多实例不再互逐封面）；provider 入口收敛为 `ProviderRunner.Run<T>`，公共属性抽取到 `src/DesktopPallet.Providers.props`；`WidgetWindow`/`DialogWindow`/`WidgetRenderer` 按职责拆为 partial 分部；`WidgetSpec` 拆出设置 schema 与静态校验器；清理入库的 v4 模板脚本样例与二进制。
- **文档**：新增 `docs/ARCHITECTURE.md`（架构阅读入口）与 `docs/OPTIMIZATION_CHECKLIST.md`（结构与占用优化清单及执行状态）；README 文档索引改为按用途/时机查找。

### V0.5.0（2026-12-27，重新发布）

- **组件管理：实例「清除缓存」+ 回退插件加载/卸载按钮**：此前组件管理的加载/卸载插件按钮与 widgets 热插拔已整体回退到 V0.5.0 基线；实例管理行的「关闭」改为**仅关闭托盘、实例挂起**（实例记录与本地设置保留，可再次启动），并在「关闭」左侧新增「清除缓存」按钮——点击后删除该实例记录（配置条目与窗口）并清除该实例的本地设置（`config/widgets/<widgetId>/<instanceId>.json`、`widget-data/<instanceId>/`、`widget-cache/<instanceId>*`）。通用控件 `button` 的标签改用独立的单行居中格式（超长省略）。

### V0.5.0（2026-12-27，原发布）

- **宿主退为纯舞台（provider 化重构）**：能力全部下放插件包自带 provider 进程，宿主不再内建业务能力、不再做能力位门控（`capabilities` 仅作组件管理的能力预览）。官方三插件与第三方走同一条 `widgets/` 加载路径（`provider: { kind: "native", file: "provider.exe" }` + 命名管道长度前缀 JSON 协议，含二进制附件通道）；新增 native 样例 provider 模板，script 形态预留不启用。
  - **媒体控制插件**（dp.media-control）：`MediaProbe` / NPSM 探测迁入插件包；新增 `media.cycle:*` 切源与外延区左中/右中单尖括号箭头（`‹`/`›`）；源选择改为**内存登记顺序 + 三段式展示**（空源：空黑胶 +「没有正在播放的媒体」+ 空进度条；单源正常显示；多源显示箭头按登记顺序在后台虚拟清单切换、不落盘）；来源含暂停/停止会话。
  - **文件夹托盘插件**（dp.folder-tray）：fs 投影 + `openFolder` 下放插件 provider。
  - **系统资源插件**（sample.system-resource）：`SystemPerformanceProbe` / `PerfPresenter` 下放插件 provider；交互面不变；修复设置页显隐/排序不生效（enabled/order JSON 对象格式 + 字段透传）。
- **命令路由与命令命名空间**：`shell.open:` 等命令统一路由；未匹配命令记录 `widget-invoke-unknown` 并返回 `handled=false`；`plugin-spec-v1.md` 同步 provider 模型与命令命名空间附录。
- **组件管理统一到统一渲染/交互管线**：新增内置声明式组件 `WidgetManagerComponent`（宿主 AOT 本体内，代码构造 manifest，随启动默认加载）；保留对话框外观，组件管理窗口独占一个绘制表面（消除同 hwnd 双 DComp 表面冲突导致的空白窗）；新增通用控件原语 `control`（`toggle`/`button`/`status`）与场景构建器 `WidgetSceneBuilder`；内容改用「声明合并单元格区域 + 区域内自由排布元素」模型（左 3×3 / 右 3×4 合并区域为清单容器），行高 68px、标题下偏移一个标题行、每页 6 行，栏目标题左对齐；右栏改为汇总**全部正在运行的实例**，实例行「运行中」在上、「关闭」在下右对齐（左栏组件行「增加托盘」在下、「开关」在上右对齐，移除详情图标与左栏「运行中」）；无面板透明清单记忆保留白色面板基底，滚轮滚动 / PageUp·PageDown 翻页 + 页码指示。
- **媒体探测健壮性**：`MediaProbe` 刷新改为单飞（同一时刻只允许一个读取任务在飞，GSMTC 无响应时不重复堆积、保留旧快照）；控制操作同样单飞；仅挂起超过 60s 才允许替换一次；避免系统媒体服务被淹后无法恢复。
- **移除探针与诊断程序**：删除宿主 `--probe` / `--probe-grid` / `--spike` / `--screenshot` 诊断分支与 `Probe/` 目录（保留运行期 `WidgetDiag` 数据对象）；删除媒体 provider 的 `--probe-media` / `--probe-media-deep` 诊断入口与 `NpsmProbe` / `DeepProbe` / `BuildJson` 等诊断实现。
- **其他**：`Docs/CONFIGURATION.md` 命令行表同步；`docs/WIDGET_EVO_PLAN.md` 进展更新（EV-01/03/04/17/18/19/20/21 已落地）。

### V0.4.1（2026-12-26）

- **封面改为纯内存缓存（不落盘）**：媒体封面缩略图（`MediaProbe.MemoryCovers` 驻留原始图片字节）不再写入 `config/media-covers` 磁盘文件；`IconLoader` 用 WIC 从内存字节直接解码为预乘 BGRA 位图（`DecodeCoverBytes`，超出目标尺寸时等比缩放）。
- **切换媒体自动释放封面**：切歌/换应用（会话签名变化）或会话清空时，旧封面内存字节与位图立即释放；`WidgetWindow.ReleaseStaleCovers` 只清理封面，不影响文件夹图标。
- **一次性清理历史封面**：`config/media-covers` 中的旧文件仅在托盘实例首次初始化时清空一次（`MediaProbe.CleanupCoverCacheOnce`，进程级守卫），运行期不再清理；宿主的启动清理入口已移除。

### V0.4.0（2026-12-26）

- **动画引擎通用化（AnimClock + 声明式 anim）**：新增 `AnimClock`（按组件声明的 `anim.type/speed/running` 每拍推进相位，无活动动画自动停表）；`WidgetFrameItem` 删除 `Vinyl/Spin/Marquee` 专属字段，由 `WidgetFrameItem.Anim`（`rotate/marquee/pulse`）通用声明替代；封面旋转换算改为通用几何（`DrawDisc`），渲染器不再识别插件语义。
- **元素级交互与元素占位**：`WidgetFrameElement` 新增 `col/row/spanCols/spanRows`（单元格占位）与 `commandId`（交互声明）；`DrawElement` 按元素自身内容绘制（封面与信息条互不继承），内容框按声明的 `cellAnchor` 锚点落位（默认 `topCenter`：图标贴顶固定对齐、文字从其下方自动换行，不溢出单元格）；悬停高光按「指针所在的可交互元素矩形」计算，跨格条目只描那一个元素，纯展示元素不画高光。
- **修复托盘条目图标与文字错位**：`DrawElement` 曾把九宫格锚点一律折成水平居中的 `centerLeft/center/centerRight` 做垂直居中，导致同一行内文本行数不同的条目（1 行 / 2 行）图标顶相差约 12px（文本越多整体越上移）。恢复 `cellAnchor` 的九宫格语义（`topCenter` 贴顶），同一行图标顶固定对齐、文字自图标下方固定起点起排并自动换行。
- **媒体控制功能区改为纯展示**：封面与信息条不声明 `commandId`，功能区不响应点击与悬停高光；播放控制只通过顶部 `zones.top.buttons`（上一首 / 播放暂停 / 下一首）。
- **封面渲染与缓存**：黑胶封面改为等比填充（cover）居中裁剪，不再被拉伸失真；封面改为纯内存缓存（`MediaProbe.MemoryCovers` 驻留原始图片字节，`IconLoader` 用 WIC 从内存解码，不再写 `config/media-covers` 磁盘文件），切歌/换应用后旧封面立即释放；`config/media-covers` 中的历史旧文件仅在托盘启动时一次性清空（`MediaProbe.CleanupCoverCacheOnce`，进程级守卫）。
- **运行日志默认关闭**：发布版不再产生 `host.log`（仅设 `DESKTOPPALLET_LOG=1` 时写入），部署目录清理了残留日志。
- **窗口区域圆角与自检**：`SyncWindowRegion` 改为圆角区域（与面板同半径）并每 500ms 轻量自检，区域被系统重置时自动重建。
- **插件包重新打包**：三个官方插件 zip 与 manifest 同步重出；规范 §4.3、§12.6 与 JSON Schema 更新（元素占位、元素交互、anim）。

### V0.3.4（2026-12-26）

- **修复对话框标题不显示**：`DialogRenderer.BuildExtChrome` 生成标题绘制命令时漏传 `Text: s.Title`，导致创建/更改路径、组件管理、媒体源选择三类对话框标题缺失；已补回，标题恢复。
- **DisplayList 全量接管绘制与命中**：新增帧命令表（`DisplayPaint` / `DisplayLayer` / `DisplayPainter.DrawFrame`），四类窗口（托盘、组件管理、更改路径、媒体源）的可交互条目与外延按钮、滚动条命中统一由 `DisplayList` 登记与命中；拆分 `ClearEntries()` 与 `ClearPaints()`，避免重建命中表误清绘制命令（修复媒体源设置对话框图标丢失）。
- **插件文案自声明**：manifest 新增 `texts` 表与 `{var}` 占位替换，系统资源指标、媒体状态/别名/降级、媒体源弹窗、设置页状态词及文件夹托盘壳（标题、主按钮、提示、标签、占位、错误与空态）全部由插件声明，核心仅保留中性英文兜底；核心非注释中文仅余宿主自身菜单、组件管理与开发诊断。
- **插件身份与图标去核心硬编码**：新增 `WidgetFolderScope` 契约（manifest 声明 `kind: "folder-tray"` 且具 `File|Shell|FileOps` 能力即接管文件夹托盘），核心不再绑定 `dp.folder-tray` 插件 ID；支持 `iconAlias: "glyph:XXXX"` 自声明 Segoe MDL2 码点，无需扩充核心图标别名表；清理 `WidgetJson.cs` 等死代码。规范 §12.6 与 JSON Schema 同步。

### V0.3.3（2026-12-25）

- **修复多托盘缩放时的虚假占位/拖不动**：几何互斥（`GetOtherTargetRects`）改为读各托盘当前实际几何，不再读缩放吸附路径不更新的旧动画目标（过期占位挡路，导致拖动被驳回、像假死）；同时在启动整格吸附时同步动画目标，避免两套目标不一致。新建托盘落位与拖动移动的避让一并受益。
- **修复托盘拖动移动不跟手**：元素化后拖动移动（`PressMode.MoveTray`）只改 `_curX/_curY` 却未重绘（原 `SetWindowGeometry` 已改为空实现），画面停在原处；改为每次移动后 `ApplyAnimatedGeometry()` + `RenderNow("move-drag")`，与缩放/动画路径一致，托盘与鼠标同步跟手。
- **调慢媒体控制跑马灯**：相位步进 1/120 → 1/240（约 4 秒一圈 → 约 8 秒一圈）。
- **修复条目命中坐标错位（托盘点不动）**：`HitTestItem` 入参是元素内坐标、却与画布坐标（`DisplayLeft/Top`、`GridPackLeft/Top`）比较，元素不在画布原点时命中恒失败；统一为画布坐标语义（新增 `ElemToCanvas` 换算），并修正 `WM_SETCURSOR` 光标的坐标换算。
- **修复鼠标捕获泄漏导致的“拖动/改大小无响应”**：左键异步判定松开时走 `FinalizePress(skipReleaseCapture: true)` 未释放捕获，且下一次 `WM_LBUTTONUP` 因 `_pressMode == None` 提前返回也不释放 → 捕获残留、`SetCapture` 重复触发 `WM_CAPTURECHANGED(lParam=自己)` → 有效按压被误判取消；改为放开时释放捕获、`FinalizePress` 兜底释放、`WM_CAPTURECHANGED` 仅在 `lParam != _hwnd`（真被抢走）时取消按压。

### V0.3.2（2026-12-25）

- **托盘元素化重构（根治拖左/上边缘跳变）**：托盘窗口改为「固定全屏透明画布」，托盘矩形退化为画布内元素属性；拖动/移动/吸附只改元素几何并重绘同一张画布，`SetWindowPos` 与画布内容不再分属两条 DWM 通道，批次错位物理消除。拖动期格数固定、标准格尺寸恒定，消除跨格阶跃与元素重排；`FrameLeft/Top` 成为渲染/命中/chrome 统一坐标基准。
- **窗口区域虚拟化**：用 `SetWindowRgn` 把全屏画布的可见/命中区域限定为托盘元素矩形，避免遮挡桌面图标与桌面右键菜单；显示 DPI/分辨率变化时自动重同步画布矩形。
- **死代码清理**：移除已失效的 `DwmFlush` 限频、`EnsureCanvasFor` 空链路、画布档位容量、测试开关与只写字段。

### V0.3.1（2026-12-24）

- **官方插件规范 v2.1（只增不改）**：单元格 / 元素双层模型与 `dialogs[]` 声明式对话框（text / list / button / input / toggle / progress / image），`showDialogSpec` 与 `dialogs[]` 接入；`--lint` 与 JSON Schema 同步。
- **声明式对话框统一渲染**：`DialogWindow` 由 `DialogSpec` 驱动，媒体源选择改用声明式 `MediaSourcePicker`，删除旧 `MediaSourceDialog`；对话框与托盘复用同一 D2D / DComp 渲染路径。
- **托盘缩放重写**：单边整格吸附、其余三边严格固定；吸附动画只让被拖边单调逼近整格目标（无过冲 / 无橡皮筋），按 VSync 原子提交（`Present(1)` → `SetWindowPos(SWP_NOCOPYBITS)` → `DwmFlush`），消除慢拖与快拖时的边缘 / 关闭按钮错位闪烁；清理 `TrayLayoutGuard.ResolveResize` 死代码与调试期诊断日志。
- **条目渲染增强**：跑马灯长文本循环滚动、黑胶封面纯封面居中、无图标元素布局与位图就绪签名。

### V0.3.0（2026-12-22）

- **声明式 UI 引擎**：`WidgetUiSpec` / `WidgetPrimitiveDef`（items·media·button·value·progress·text）/ `WidgetSettingsSchema`（toggle·select·multiSelect·number·text，`optionsSource: media.apps`）/ `WidgetZoneSpec` + `DeclarativeWidgetComponent`（无脚本、宿主统一渲染与设置表单）。
- **官方插件规范 v1**：`WidgetSpecLinter` 加载期与 `--lint` 共用；`--pack` 读源目录清单并先 lint；JSON Schema 与规范文档（`docs/plugin-spec-v1.md`、`docs/schema/widget-manifest.schema.json`）；第一方示例 `publish/widget-v3/media-control`。
- **媒体 / 第三方控制（ABI v4，`Media = 1<<13`）**：Windows GSMTC 枚举所有媒体会话（第三方音乐软件、浏览器网页媒体等）；`dp.media-control` 插件：条目（应用短名 + 标题）、上边播放/暂停（按播放态切换图标）、右下下一首、左边上一首；设置多选要显示的应用。
- **8 区插件开放区**：2 上边（`top`）、5 右下（`bottomRight`）、8 左边（`left`）声明式槽位；`ChromeLayout.RectForZone`；按钮盒 `32×ChromeScale`、内边距 4；外墙外延 2/5 格。
- **“新建托盘”完整流程**：`NewTrayDialog` 三步向导（选插件 → 目录/配置 → 建议落位），`SuggestFreeSlots` 按桌面网格选空位，写入 config 并热重载。
- **材质改为自绘 Liquid Glass**：取消 Mica/Acrylic 接入；`LiquidGlass.DrawPanel` 多层 Direct2D 自绘；`Fluent2` 令牌（颜色/圆角/字阶/动效，Segoe UI Variable / Segoe Fluent Icons 优先）。
- **Win+D 常驻**：托盘窗口先嵌入桌面层（Progman/WorkerW）再绑定渲染器；桌面图标网格实时度量（`IFolderView2`）优先、SPI/注册表回退；`--probe-grid` 输出尺寸匹配与网格对齐核查。
- 核查：面板显示区 `cols×CellWidth × rows×CellHeight` 与桌面网格一致，外框吸附在网格整格上；DPI 144 下（实测 2×2 / 3×2 / 3×4 / 4×4 `sizeMatch=True`、`onGrid=True`）。

### V0.2.1（2026-12-22）

- 移除外延区背景透明度滑杆：`BackgroundOpacity` 配置字段、`WidgetLimits` 透明度常量、滑杆命中/绘制/提交与气泡 UI 全部删除；底板改为固定 alpha。
- 外延工具区改用 8 区模型：宿主占 1 返回 / 3 关闭 / 4 滚动条 / 6 标题 / 7 设置，2 / 5 / 8 开放给插件；原透明度位置（区 5）不再绘制标准控件。
- tooltip 取消「光标正上方 10×缩放」自定规则，改为遵循系统 UI 规范的右下锚定与边界夹取。
- 仓库清理：删除 v2 AppContainer 沙箱 6 个文件、C ABI 示例项目 `DesktopPallet.Widget.Sample` 及相应文档段落。
- 版本命名规则改为 `V x.y.z`（x 产品 / y 架构接口 / z UI 修复）。

### V0.2（2026-12-20）

- 三层组件架构（Core / Host / Widget）落地：QuickJS-ng 脚本组件、`.zip` 组件包、能力位逐项门控、`dp.store` 每实例持久化；「系统资源」组件 V1.3；新增 `dp.folder-tray` 组件，旧文件夹托盘自动迁移。
- 配置统一至程序目录 `config\`，自动迁移旧布局；`host.log` 留在根层。
- 组件管理升级：组件开关、「增加托盘」、实例管理区（状态 / 内存 / 快速关闭与启动）；通知区托盘菜单将「创建托盘」与「组件管理」合并。
- Core 图形规则：滚动整格 + 180 ms 缓动动画；无效果位置不做交互；去除条目选中框；返回/关闭与底部按钮对齐。
- 修复双击 / 右键菜单无法打开 exe、xlsx 等文件（ShellExecute / 菜单命令 owner 由托盘窗口改为空）。

### V0.1

- 首个公开版本。
