# DesktopPallet 结构与占用优化清单

> 审查基线：2026-12-29，`widget-evo` 分支 HEAD `44b456d`。执行状态见各表「状态」列（更新于 2026-12-29 晚）。所有条目基于**静态代码审查**，未做运行时测量；
> 收益量为静态估算，落地前需用 `--diag` 或性能计数器实测确认。
>
> 分级：**S** 无业务风险、收益确定；**A** 需小范围验证；**B** 需设计讨论或影响面较大；**C** 仅清理，按需再做。
> 标注「疑似缺陷」的条目超出纯优化范围，建议先确认行为再改。

## 一、结构合并与清理

| 编号 | 等级 | 位置 | 现状 | 建议 | 预期收益 | 状态 |
| ---- | ---- | ---- | ---- | ---- | ---- | ---- |
| S1 | C | `publish/widget-v4-templates/` | 仍跟踪 `_sample-script/logic.js` + `manifest.json`（`kind=script`）与 `_sample-native/provider.exe`（约 3.2 MB 二进制入库）；QuickJS 已移除且 `ARCHITECTURE.md` 声明仅为参考 | 删除脚本样例与入库的 `provider.exe`；模板目录保留 `_template/manifest.json` 即可，或整体迁入 `publish/widget-v3/` 之外的 `examples/` | 仓库减约 3.2 MB，消除与「零脚本」口号的矛盾 | ✅ 已处理（`3cf9fbb`） |
| S2 | A | `src/DesktopPallet.Host/Widgets/WidgetWindow.cs`（3130 行） | 单一类承载：窗口区域虚拟化、主题、几何动画/自由拖拽（~550 行）、Refresh/签名、图标回调、文件拖入、滚动、鼠标输入、DPI/显示变化 | 用 `partial class WidgetWindow` 按「几何拖拽 / 输入 / 刷新」拆成 3 个文件；或至少按方法分组排序 | 单文件阅读与改动定位成本下降；不改行为 | ✅ 已处理 partial（`9c7087e`） |
| S3 | A | `DialogWindow.cs`（1698 行） | 会话对话框 + 组件管理（`WidgetManager*`）+ 无边框拖动 + 内联编辑共用 | 把纯组件管理路径（Manager 计时、`RefreshManagerLive`、`DrawManagerUnified`）独立为 `WidgetManagerView` 或 partial | 同上 | ✅ 已处理 partial（`24c8cef`） |
| S4 | A | `Rendering/WidgetRenderer.cs`（1697 行） | 托盘绘制 + 通用控件 + 圆盘 + 浮层 + 提示全部在内 | 按「条目绘制 / 通用控件 / 浮层」partial 拆分；`DrawGenericControl`、`DrawDisc` 可独立文件 | 同上 | ✅ 已处理 partial（`9c7087e`） |
| S5 | B | `src/DesktopPallet.Core/Widgets/WidgetSpec.cs`（679 行） | 10+ 个 `Widget*Spec/Def` 记录类型集中一个文件 | 拆为 `WidgetSpec.cs` / `WidgetDialogSpec.cs` / `WidgetSettingSpec.cs`（仅移动，不改命名空间） | 降低 Core 契约文件阅读成本 | ✅ 已处理（`6dafaae`） |
| S6 | B | `src/DesktopPallet.Host/Providers/ProviderProtocol.cs` 与 `Host/Framework/IWidgetProvider.cs` 等 4 个文件 | ProviderSdk 通过 `Compile Include` 反向引用 Host 源码（Host→SDK 方向的链接） | 新增 `DesktopPallet.Contracts`（纯类型 + 管道协议 + 声明式引擎）供 Host 与 SDK 双向引用；彻底消除链接式共享 | 编译依赖方向清晰，可被独立单测；改动面中等、需整体构建验证 | ⏸ 未做（改动面大，另立计划） |
| S7 | A | `src/DesktopPallet.Host/Widgets/WidgetManager.cs` / `WidgetManagerComponent.cs` / `DialogWindow.cs` | 组件管理逻辑分三处：布局计算（`WidgetManagerLayoutCalc`）、执行（`Component`）、视图状态（`DialogWindow`） | 合并为 `WidgetManager/` 目录内内聚模块 | 组件管理改动不再跨文件跳转 | ⏸ 未做（并入 S6 评估） |
| S8 | B | 各 provider 的 `Program.cs` | 7 个近乎相同的 `Main`（`try { ProviderRunner.Run(args, static init => new XxxProvider(init)); } catch ...`） | 在 SDK 增加 `ProviderHost.Run<T>(args)` 泛型入口，各 `Program.cs` 收敛为一行 | 7 个文件各减约 15 行；新增插件模板更简洁 | ✅ 已处理（`2da459d`） |
| S9 | A | `Directory.Build.props` vs `DesktopPallet.Host.csproj` | `InvariantGlobalization` 在 props 中为 `false`，Host/ProviderSdk/各 provider 重复覆盖 `true`；各 provider 的 `TargetFramework`/`RID`/`Platforms`/`IsAotCompatible` 完全重复 | 新建 `Directory.Build.targets` 或 `src/Directory.Build.props` 统一 provider 公共属性；项目文件只留 `RootNamespace`/`AssemblyName`/`AllowUnsafeBlocks` | 减少重复样板与新增插件时的遗漏 | ✅ 已处理（显式 `src/DesktopPallet.Providers.props`） |
| S10 | C | `src/DesktopPallet.Host/Native/Win32.cs`（1018 行，已入库生成文件） | CsWin32 生成源码被直接提交到仓库 | 由源码生成改为构建时生成并加入 `.gitignore`；调试时才使用 `EmitCompilerGeneratedFiles` | 仓库体积与 diff 噪音下降；需确认 `NativeMethods.txt` 已覆盖全部符号 | ⏸ 未做（实为手写 P/Invoke 文件，非生成源码） |

## 二、系统占用优化

| 编号 | 等级 | 位置 | 现状 | 建议 | 预期收益 | 状态 |
| ---- | ---- | ---- | ---- | ---- | ---- | ---- |
| S11 | A | `Widgets/ResidentHost.cs:114,122-151` | 每秒 `Threading.Timer` 轮询 `ReadDesktopIconSignature()`：每次 `CoInitializeEx` + `QueryDesktopViewMetrics`，失败再读注册表；仅当签名变化才做后续动作 | 改用 `Shell`/注册表变更通知（`SHChangeNotifyRegister` 或 `SystemEvents`）替代 1 Hz 轮询；至少降频到 3–5 s | 常驻 CPU 唤醒由 60 次/分降至接近 0 | ✅ 已处理（`c6f7b61`） |
| S12 | A | `Providers.MediaControl/MediaProbe.cs:133` | provider 启动即 `new Timer(..., 0, 1200)`，每 1.2 s 重新 `RequestAsync` + 遍历全部会话 + 读取封面（含最多 800 ms `Wait`） | 改为事件驱动：首次读取后订阅 `MediaManager.CurrentSessionChanged` / `SessionsChanged` / 播放状态变化；无会话时降频到 5 s | 空闲时子进程 CPU/IO 从每 1.2 s 一次降到事件触发 | ✅ 已处理（`2da459d` 自适应单次定时器） |
| S13 | A | 同上 `MediaProbe.cs:274-291` | 即使内容未变，每 1.2 s 仍执行 `Cache.Clear()/AddRange` 与 `OrderByRegistration()` 重建快照 | 签名未变时直接 `return`（保留 `MemoryCovers` 引用清理） | 减少每拍分配与锁竞争 | ✅ 已处理（`2da459d`） |
| S14 | A | 同上 `MediaProbe.cs:375-376,502-519` | 每个会话每次刷新都重新 `OpenReadAsync` + 读入最多 2 MB 封面字节 + `MemoryCovers[key] = bytes` | 封面按当前会话 AppId + 标题/播放态缓存字节；内容未变不重复读取；`HashData` 可复用 | 播放中每秒 2 MB 级拷贝的内存带宽消失 | ✅ 已处理（`2da459d` 封面键缓存） |
| S15 | A | 同上 `MediaProbe.cs:300-318` | `Complete*` 对 WinRT `IAsyncOperation` 用 `Thread.Sleep(10)` 总线轮询，最长 1.5 s | 改用 `AsTask().Wait(timeout)` 或 `Task.Delay` 异步等待；保留「不阻塞 UI 线程」约束 | 每次阻塞等待的线程唤醒从 150 次降到 1 次；远程卡死时不再空转 | ✅ 已处理（`AsTask().Wait(timeout)`） |
| S16 | B | 同上 `MediaProbe.cs:196-210` | 每次刷新在池线程上 `Task.Run(...).Wait(waitMs)` 同步等任务 | 改为「首次完成回调里触发下一拍/让 provider 拉取」的异步流水线；`Frame` 读取始终取最近缓存 | 消除后台线程阻塞，避免 WinRT 无响应时线程堆积 | ✅ 已处理（`e76bc3b` 异步完成回调） |
| S17 | S | `WidgetWindow.cs:1204-1213,1260-1267` | 空闲降载用 `BuildExternalSignature()` 每次 `RenderNow` 重建整串（标题、状态、所有条目/元素字段 `ToString("0.##")`），并持有上一份字符串 | 按需要重算：只在帧内容/交互状态改变时置 `_sigDirty` 再重建；或把 `StringBuilder` 缓存为字段并清空复用 | 每 tick（1200/1000/500/250 ms 级）与悬停/动画帧的分配与字符串格式化显著下降 | ✅ 已处理（`3cf9fbb`） |
| S18 | S | `Rendering/WidgetRenderer.cs`、`DialogRenderer.cs` | 每次 `Draw` 新建数十个 `ID2D1SolidColorBrush`、`CreateLayer()`、`CreateEllipseGeometry`，帧结束释放 | 引入按 `(ARGB, isLight)` 或语义色名缓存的画刷池（每帧仅 `SetColor` 复用），几何/图层跨帧复用；至少把圆盘、控件等稳定颜色的画刷缓存到字段 | 每帧 COM 分配从几十次降到个位数；动画/悬停帧直接受益 | ✅ 已处理（`b7f1239`、`4356ac5`） |
| S19 | S | `WidgetRenderer.cs:1180` | 每帧每个未声明 elements 的条目都 `new[] { new WidgetSceneElement() }` | 提升为静态只读单例（`SingleElement`）或 `Array.Empty` 分支 | 每帧分配归零；低风险 | ✅ 已处理（`3cf9fbb`） |
| S20 | A | `Rendering/GlassSurface.cs:63,104-136` + `RenderFrame.cs:34` | 每个 `GlassSurface` 初始化都生成 64×64 噪声位图并传入 `DrawPanel`，但 `LiquidGlass.DrawPanel` 已不使用 `noise` | 删除噪声生成与参数（或保留默认参数、传 `null`） | 去掉无用的 16 KB 分配/次及死代码；需确认无其它调用点依赖 | ✅ 已处理（`3cf9fbb`） |
| S21 | C | `Widgets/WidgetWindow.cs:1274`、`manifest.intervalMs` | `intervalMs` 决定固定 `SetTimer` 重拉帧，与 S17 叠加后存在「数据未变仍按最小 250 ms 唤醒」 | 无统一调度；可对已知 `intervalMs=0`/无变化的场景停表（文件夹类靠 `FileSystemWatcher`）；为外部组件提供「无变化退避」策略 | 少量 CPU/唤醒下降；需逐插件核对实时性 | ⏸ 未做（需逐插件核对实时性） |
| S22 | C | `Rendering/AnimClock.cs:28` | 通用动画时钟固定 33 ms（约 30 fps），仅用于持��动画 | 对低频动画（媒体旋转、跑马灯）按需以 16 ms 或 33 ms 拨档；无运行中动画时已停表 | 播放媒体时 CPU 下降（当前 30 fps 维持） | ⏸ 未做（需画质评估） |
| S23 | C | `Widgets/ResidentHost.cs:142-145` | 防抖用 `Task.Delay(350).ContinueWith(...)` 每次分配闭包/Task | 用宿主窗口的 `SetTimer` + `KillTimer` 复现防抖相同 | 极小；属整洁度优化 | ✅ 已处理（`c6f7b61` 窗口定时器去抖） |
| S24 | C | 部署目录 `E:\系统工具\DesktopPallet` | 6 个官方插件各带独立 `provider.exe`（约 3.9–6.2 MB × 6），各自带一份共享 SDK/声明式引擎 | 合并为单 provider 宿主进程按插件加载（省内存/VirtualAlloc）；保留每插件独立进程的隔离能力可配置 | 若 6 个插件常驻，可能减少数十 MB 私有工作集；属架构级改动 | ⏸ 未做（架构级） |

## 三、疑似缺陷（先确认行为，再决定是否修）

| 编号 | 位置 | 现象（静态推断） | 说明 | 状态 |
| ---- | ---- | ---- | ---- | ---- |
| S25 | `WidgetWindow.cs:1380-1395` | `ReleaseStaleCovers()` 调 `WidgetBlobStore.RetainOnly(live)`，`live` 只取**当前窗口**的 `CoverPath` | `WidgetBlobStore` 为宿主进程级静态存储；若同时存在多个媒体实例，一个窗口刷新就会把另一窗口的封面字节从全局字典移除（旧渲染器 `_bitmaps` 仍持有一份，但新窗口解码会 miss）。建议改为引用计数或按实例键隔离 | ✅ 已处理（`2da459d`：`WidgetBlobStore` 按实例 id 前缀存储，`RetainOnly(instanceId, …)` 仅清理本实例） |
| S26 | `Providers.MediaControl/MediaProbe.cs:52,133` | 定时器为 `static` 且 `EnsureStarted` 用 `Interlocked.Exchange(ref _started, 1)` 只启动一次，任何代码路径都不停止；窗口关闭/实例挂起后仍持续 1.2 s 轮询 | 进程退出前无法通过「无运行实例」降载；结合 S12 的降频可缓解，或提供 `Stop()` 由 provider 析构时调用 | ✅ 已缓解（`2da459d`：单次触发定时器，空会话 1.5s / 有会话 0.5s） |

## 四、建议执行顺序

1. **先做 S1、S17、S18、S19、S20**（无风险、局部改动、收益明确）。
2. **再做 S11、S12、S13、S14、S15**（常驻占用，需先跑一次基线采集）。
3. **最后做 S2–S4、S6、S7、S8、S9**（结构合并，单独提交，不混功能改动）。
4. S24 属架构级，建议等 S12–S16 落地并复测后再评估是否需要；S25–S26 先确认行为再定性。

## 五、基线测量方法（建议在动手前做一次）

- 宿主 + 1–2 个典型插件实例空闲时，用任务管理器/`Get-Counter` 记录：CPU 时间增量、私有工作集、句柄数、GDI/USER 对象数。
- 打开托盘悬停、媒体播放、拖动一次，再次采样，对比动画/交互期间 CPU。
- 以「分钟级 CPU 增量 / 1000」作为主要对比指标，避免单点瞬时值误导。

## 六、退出慢与 provider 占用（2026-12-29 晚，用户反馈）

**问题**：退出 DesktopPallet 要等托盘一个个关闭；删除本地目录时 `providers/*/provider.exe` 仍被占用。

**根因**：
1. `ResidentHost.Dispose()` 在主消息线程**串行**遍历 `_windows` → 每个实例 `ExternalProvider.Dispose()`：`shutdown` 请求超时 1500 ms + `WaitForExit(1500)` → 最坏 N×3 s。
2. `ProviderRunner` 收到 `shutdown` 时先同步 `(provider as IDisposable)?.Dispose()` 再写回包；provider.Dispose 慢（如 MediaProbe 后台线程在 `Thread.Sleep(10)`/WinRT 等待）或管道读阻塞时，宿主必须等满 3 s。
3. 宿主被强杀/崩溃时（任务管理器结束任务、注销），provider 没有感知机制，成为孤儿进程继续占用 `providers/` 下的 exe，导致删除失败。
4. 退出期间窗口的刷新/动画定时器与 `IconLoader`（每窗口最多 3 个 MTA 线程调 Shell 取缩略图）仍在工作，延长 `_renderer.Dispose`。

**已修复**（提交 `1d3b3d4`、`e06438e`）：
| 措施 | 位置 |
| ---- | ---- |
| 退出时先 `PrepareForExit()`：停全部窗口定时器、关 `IconLoader` 队列（不再接单/清空排队、E_PENDING 重试遇关闭即止） | `WidgetWindow.PrepareForExit`、`IconLoader.Close` |
| 并发关闭所有 `ExternalProvider`（`Task.Run` × N，`Task.WaitAll(1500)`），再销毁窗口 | `ResidentHost.Dispose` |
| 单实例关闭超时缩短：shutdown 写 400 ms → `WaitForExit(400)` → `Kill` | `ExternalProvider.Dispose` |
| provider 收到 `shutdown` 先写回包，再在后台线程执行 Dispose 并退出 | `ProviderRunner.Run` |
| **宿主看门狗**：宿主启动 provider 时传 `--host-pid`；provider 每 2 s 检查宿主进程是否存活，不在则自退出（`Environment.Exit(0)`） | `ExternalProvider` 启动参数、`ProviderRunner.StartHostWatchdog` |
| `WM_QUERYENDSESSION`：托盘窗口预收敛并返回 TRUE、触发退出；主进程登记 `SetProcessShutdownParameters(0x3FF, 0)` 延后结束 | `TrayIcon`、`WidgetWindow`、`Program.RunResident` |
| 退出前先 `PeekMessage` 清空已投递的 `WM_APP_*` 队列，避免消息落到已销毁窗口 | `ResidentHost.Dispose` |

**验证建议**：4–6 个实例（含 `dp.media-control`）下测「点退出 → 宿主与全部 provider.exe 消失」耗时；退出后立即删除 `providers/` 与整个部署目录应成功；任务管理器强杀宿主后 2–4 s 内 provider 应全部消失。
