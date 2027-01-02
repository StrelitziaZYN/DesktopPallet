using System.Diagnostics;
using System.Text;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Native;
using DesktopPallet.Host.Providers;
using DesktopPallet.Host.Probe;
using DesktopPallet.Host.Services;

namespace DesktopPallet.Host.Widgets;

/// <summary>
/// 常驻宿主：配置驱动的托盘集合 + 单托盘（任务栏）图标 + 配置热同步。
/// 任务栏菜单：组件管理（各组件可开关/增加托盘，右侧实例管理）、开机启动、主题（深色/浅色/跟随系统）、退出；
/// 托盘内设置（路径/尺寸/关闭/拖放）全部由托盘自身外延工具区与直接操作承担。
/// </summary>
internal sealed class ResidentHost : IDisposable
{
    private readonly ConfigStore _store = new();
    private readonly Stopwatch _processWatch;
    private readonly WidgetRegistry? _registry;
    private readonly Dictionary<string, WidgetWindow> _windows = new(StringComparer.OrdinalIgnoreCase);
    private readonly WidgetDiag _diag = new();
    private TrayIcon? _tray;
    private FileSystemWatcher? _configWatcher;
    private System.Threading.Timer? _metricsPoll;
    private System.Threading.Timer? _shellRestartTimer;
    private const int ShellRestartMaxAttempts = 3;
    private int _shellRestartAttempts;
    private readonly object _iconSigGate = new();
    private string _iconSig = "";
    private int _pollTicks;
    private uint _shellNotifyReg;
    private long _lastShellNotifyTick;
    private int _iconCheckInFlight;
    private bool _reloading;
    private bool _reloadPending;
    private bool _disposed;
    /// <summary>宿主动作唯一门面：组件管理、对话框保存重载、脚本效果、托盘更改路径共用。</summary>
    private readonly HostActions _actions;

    public ResidentHost(Stopwatch processWatch, WidgetRegistry? registry = null)
    {
        _processWatch = processWatch;
        _registry = registry;
        _actions = new HostActions
        {
            LoadItems = LoadManagerItems,
            LoadInstances = LoadManagerInstances,
            Toggle = ToggleManagerItem,
            AddInstance = AddManagerInstance,
            CloseInstance = CloseManagerInstance,
            StartInstance = StartManagerInstance,
            ClearInstance = ClearManagerInstance,
            RuntimeSummary = GetRuntimeSummary,
            RejectedCount = () => _registry?.LoadErrors.Count ?? 0,
            Log = WriteLog,
            Reload = Reload,
        };
        PageServices.Configure(_actions, WriteLog);
        try
        {
            _tray = new TrayIcon("Desktop Pallet");
            _tray.SettingsRequested += ShowSettings;
            _tray.BootToggleRequested += OnBootToggleRequested;
            _tray.ThemeRequested += OnThemeRequested;
            _tray.ExitRequested += () => Win32.PostQuitMessage(0);
            _tray.ConfigChanged += OnTrayConfigChanged;
            _tray.ShellNotify += OnShellNotify;
            _tray.ShellRestarted += OnShellRestarted;
            _tray.DebugLogToggleRequested += OnDebugLogToggleRequested;
        }
        catch (Exception ex)
        {
            WriteLog("tray-init: " + ex.Message);
        }

        // 主题包服务：启动扫描 theme/icons 与 theme/backgrounds 并按配置解析当前包；
        // 对话框内切换主题包后经 Changed 事件原地刷新全部托盘与已打开对话框。
        try
        {
            ThemePackageService.Shared.Changed += OnThemePacksChanged;
            ThemePackageService.Shared.Initialize();
        }
        catch (Exception ex)
        {
            WriteLog("theme-init: " + ex.Message);
        }

        MigrateFolderTraysToWidget();
        StartConfigWatcher();
        StartMetricsPoll();
        Reload();
    }

    /// <summary>
    /// 旧内置文件夹托盘（kind=folder）一次性自动迁移为已声明 folder-tray 作用域的插件实例：
    /// 仅当该插件已加载且完整授予 File/Shell/FileOps 能力时迁移；包缺失时保持内置实现运行。
    /// </summary>
    private void MigrateFolderTraysToWidget()
    {
        try
        {
            if (_registry == null) return;
            var folderWidget = _registry.FindByKind(WidgetFolderScope.Kind);
            if (folderWidget == null || !_registry.HasPackage(folderWidget.Id)) return;
            var cfg = _store.Load();
            int migrated = 0;
            foreach (var w in cfg.Widgets)
            {
                if (!w.IsFolder || string.IsNullOrWhiteSpace(w.FolderPath)) continue;
                w.Kind = folderWidget.Kind;
                w.WidgetId = folderWidget.Id;
                migrated++;
            }
            if (migrated > 0)
            {
                _store.Save(cfg);
                WriteLog($"migrate folder -> {folderWidget.Id}: {migrated} instance(s)");
            }
        }
        catch (Exception ex)
        {
            WriteLog("migrate-folder-fail: " + ex.Message);
        }
    }

    /// <summary>
    /// 桌面视图度量变化监听（图标尺寸/间距/视图标志）：桌面图标大小变化（右键视图或 Ctrl+滚轮）时自动重建/重排托盘。
    /// 主通道为 Shell 登记变更通知（SHChangeNotifyRegister，空闲零唤醒）；30s 低频轮询兜底覆盖通知丢失（如 Explorer 重启期间）。
    /// </summary>
    private void StartMetricsPoll()
    {
        try
        {
            _iconSig = MetricsResolver.ReadDesktopIconSignature();
            RegisterShellNotify();
            _metricsPoll = new System.Threading.Timer(OnMetricsPoll, null, 30_000, 30_000);
        }
        catch (Exception ex)
        {
            WriteLog("metrics-poll-init: " + ex.Message);
        }
    }

    /// <summary>向 Shell 登记桌面项变更通知（UPDATEDIR/UPDATEITEM/ASSOCCHANGED），回调为托盘窗口消息 WM_APP_SHELLNOTIFY。</summary>
    private void RegisterShellNotify()
    {
        try
        {
            if (_tray == null) return;
            var entry = new Win32.SHChangeNotifyEntry { pidl = IntPtr.Zero, fRecursive = 1 };
            uint events = Win32.SHCNE_UPDATEDIR | Win32.SHCNE_UPDATEITEM | Win32.SHCNE_ASSOCCHANGED;
            _shellNotifyReg = Win32.SHChangeNotifyRegister(_tray.Hwnd,
                Win32.SHCNRF_ShellLevel | Win32.SHCNRF_InterruptLevel, events, Win32.WM_APP_SHELLNOTIFY, 1, ref entry);
            WriteLog(_shellNotifyReg != 0 ? "shell-notify: registered" : "shell-notify: register failed, fallback to poll");
        }
        catch (Exception ex)
        {
            WriteLog("shell-notify: " + ex.Message);
        }
    }

    private void OnShellNotify()
    {
        if (_disposed) return;
        // 通知常成簇到达（一次操作触发多条）：250ms 内只校验一次签名。
        long now = Environment.TickCount64;
        if (now - _lastShellNotifyTick < 250) return;
        _lastShellNotifyTick = now;
        ScheduleIconSignatureCheck();
    }

    /// <summary>
    /// explorer.exe 重启（TaskbarCreated）：旧 Progman/WorkerW 销毁会连带销毁所有托盘子窗口，
    /// 且 SHChangeNotifyRegister 注册随旧 Shell 失效。重新登记通知，并以 0.5s/1.2s/2.4s 退避重试
    /// 等待新桌面层就绪后由 ReloadCore 重建窗口（全部恢复后自动停止重试）。
    /// </summary>
    private void OnShellRestarted()
    {
        if (_disposed) return;
        WriteLog("shell-restart: begin");
        if (_shellNotifyReg != 0)
        {
            try { Win32.SHChangeNotifyDeregister(_shellNotifyReg); } catch { }
            _shellNotifyReg = 0;
        }
        RegisterShellNotify();
        Interlocked.Exchange(ref _shellRestartAttempts, 0);
        _shellRestartTimer?.Dispose();
        _shellRestartTimer = new System.Threading.Timer(OnShellRestartTick, null, 500, System.Threading.Timeout.Infinite);
    }

    private void OnShellRestartTick(object? _)
    {
        if (_disposed) return;
        var timer = _shellRestartTimer;
        if (timer == null) return;
        int attempt = Interlocked.Increment(ref _shellRestartAttempts);
        WriteLog($"shell-restart: recover attempt {attempt}/{ShellRestartMaxAttempts}");
        // 经托盘窗口定时器回 UI 线程去抖重载；补加图标与补登记通知均在 UI 线程执行
        _tray?.PostReloadDebounce();
        if (attempt < ShellRestartMaxAttempts)
        {
            int delay = attempt == 1 ? 1200 : 2400;
            try { timer.Change(delay, System.Threading.Timeout.Infinite); } catch { }
        }
        else
        {
            WriteLog("shell-restart: attempts exhausted");
        }
    }

    /// <summary>恢复成功后停止退避重试（在 UI 线程调用）。</summary>
    private void StopShellRestartRecovery(string reason)
    {
        var timer = _shellRestartTimer;
        if (timer == null) return;
        _shellRestartTimer = null;
        try { timer.Dispose(); } catch { }
        WriteLog("shell-restart: " + reason);
    }

    private void OnMetricsPoll(object? _) => ScheduleIconSignatureCheck();

    /// <summary>统一后台签名校验：含跨进程 Shell COM 查询，绝不在托盘 UI 线程同步执行（待机唤醒时 Explorer 可能无响应）；
    /// 校验完只经 PostReloadDebounce 回 UI 线程重载，同一时刻最多一个校验在飞。</summary>
    private void ScheduleIconSignatureCheck()
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _iconCheckInFlight, 1) != 0) return;
        _ = Task.Run(() =>
        {
            long start = Environment.TickCount64;
            Program.AppendHostLog("icon-check-begin");
            try { CheckIconSignature(); }
            catch (Exception ex) { Program.AppendHostLog("icon-check-fail: " + ex.Message); }
            finally
            {
                Program.AppendHostLog($"icon-check-end: {Environment.TickCount64 - start}ms");
                Interlocked.Exchange(ref _iconCheckInFlight, 0);
            }
        });
    }

    /// <summary>读取桌面图标度量签名，变化时才触发去抖重载（通知与低频兜底共用）。</summary>
    private void CheckIconSignature()
    {
        var sig = MetricsResolver.ReadDesktopIconSignature();
        if (Interlocked.Increment(ref _pollTicks) == 1) WriteLog("metrics-poll-first: " + sig);
        bool changed = false;
        lock (_iconSigGate)
        {
            if (!string.Equals(sig, _iconSig, StringComparison.Ordinal))
            {
                _iconSig = sig;
                changed = true;
            }
        }
        if (!changed) return;
        WriteLog("desktop-icon-size-changed: " + sig);
        // 去抖：连续调整（如 Ctrl+滚轮）只保留最后一次，等 Explorer 把新尺寸/间距稳定应用后再由 UI 线程重载托盘。
        _tray?.PostReloadDebounce();
    }

    /// <summary>托盘配置变更/去抖重载统一入口（配置 watcher、图标度量去抖与 Shell 重启恢复共用）。</summary>
    private void OnTrayConfigChanged()
    {
        if (_disposed) return;
        // 新 explorer 可能尚未就绪导致首次 NIM_ADD / 通知登记失败，恢复期内每轮补做（UI 线程）
        if (_shellRestartTimer != null)
        {
            _tray?.EnsureIconAdded();
            if (_shellNotifyReg == 0) RegisterShellNotify();
        }
        Reload();
    }

    /// <summary>任务栏菜单「组件管理…」：统一由 HostActions 打开，视图来自动作门面。</summary>
    private void ShowWidgetManager() => DialogWindow.OpenSettings();

    /// <summary>任务栏菜单「设置」：打开设置对话框（组件管理 / 主题管理 / 关于 标签页）。</summary>
    private void ShowSettings() => DialogWindow.OpenSettings();

    /// <summary>主题包选择变化（主题管理插件「使用」）：原地刷新全部托盘实例与已打开对话框。</summary>
    private void OnThemePacksChanged()
    {
        try
        {
            foreach (var win in _windows.Values.ToArray())
            {
                try { win.RefreshThemePacks(); } catch { }
            }
            DialogWindow.NotifyThemePacksChanged();
            WriteLog($"theme-packs: icons={ThemePackageService.Shared.ActiveIconId}; background={ThemePackageService.Shared.ActiveBackgroundId}");
        }
        catch (Exception ex)
        {
            WriteLog("theme-pack-apply-fail: " + ex.Message);
        }
    }

    /// <summary>组件管理右侧实例列表：列出该组件的全部配置实例（含已关闭）及其运行状态与占用资源。</summary>
    private IReadOnlyList<WidgetManagerInstance> LoadManagerInstances(string widgetId)
    {
        var result = new List<WidgetManagerInstance>();
        try
        {
            var cfg = _store.Load();
            foreach (var w in cfg.Widgets)
            {
                if (w.IsFolder || !string.Equals(w.WidgetId, widgetId, StringComparison.OrdinalIgnoreCase)) continue;
                bool running = w.Visible && _windows.TryGetValue(w.Id, out var win);
                long memBytes = 0;
                if (running && _windows.TryGetValue(w.Id, out var rw) && rw.External != null)
                {
                    try { memBytes = rw.External.MemoryBytes; } catch { }
                }
                string name = !string.IsNullOrWhiteSpace(w.DisplayName)
                    ? w.DisplayName
                    : (!string.IsNullOrWhiteSpace(w.FolderPath) ? Path.GetFileName(w.FolderPath.TrimEnd('\\', '/')) : "实例");
                if (string.IsNullOrWhiteSpace(name)) name = "实例";
                string detail = !string.IsNullOrWhiteSpace(w.FolderPath)
                    ? w.FolderPath
                    : "实例 " + (w.Id.Length > 8 ? w.Id[..8] : w.Id);
                string resource = running
                    ? $"内存 {FormatBytes(memBytes)} · {w.Columns}×{w.Rows} · 声明式宿主"
                    : $"{w.Columns}×{w.Rows} · 配置保留（可重新启动）";
                result.Add(new WidgetManagerInstance
                {
                    Id = w.Id,
                    Name = name,
                    Detail = detail,
                    Resource = resource,
                    Running = running,
                    WidgetId = w.WidgetId,
                });
            }
        }
        catch (Exception ex)
        {
            WriteLog("manager-instances: " + ex.Message);
        }
        return result;
    }

    /// <summary>为组件新增一个实例并立即启动（每次调用生成新的实例 id，独立 runtime 与配置文件）。</summary>
    private bool AddManagerInstance(WidgetManagerItem item, string? folderPath)
    {
        try
        {
            var cfg = _store.Load();
            bool needsFolder = string.Equals(item.Kind, WidgetFolderScope.Kind, StringComparison.OrdinalIgnoreCase);
            if (needsFolder)
            {
                if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
                {
                    WriteLog($"widget-add-instance {item.Id}: folder required/missing");
                    return false;
                }
                var dup = cfg.Widgets.FirstOrDefault(w =>
                    !w.IsFolder
                    && string.Equals(w.WidgetId, item.Id, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(w.FolderPath, folderPath, StringComparison.OrdinalIgnoreCase));
                if (dup != null)
                {
                    if (!dup.Visible)
                    {
                        dup.Visible = true;
                        _store.Save(cfg);
                        Reload();
                    }
                    WriteLog($"widget-add-instance {item.Id}: existing {dup.Id} reused");
                    return true;
                }
            }
            var entry = new WidgetConfig
            {
                Id = Guid.NewGuid().ToString("N"),
                Kind = item.Kind,
                WidgetId = item.Id,
                FolderPath = needsFolder ? folderPath! : "",
                DisplayName = needsFolder
                    ? FolderNameOf(folderPath!)
                    : item.Name,
                Columns = item.Columns,
                Rows = item.Rows,
                Visible = true,
            };
            if (string.IsNullOrWhiteSpace(entry.DisplayName)) entry.DisplayName = item.Name;
            var (x, y) = FindFreeSlot(cfg, entry.Columns, entry.Rows);
            entry.X = x;
            entry.Y = y;
            cfg.Widgets.Add(entry);
            _store.Save(cfg);
            WriteLog($"widget-add-instance {item.Id} -> {entry.Id} pos={x},{y} {entry.Columns}x{entry.Rows}");
            Reload();
            return true;
        }
        catch (Exception ex)
        {
            WriteLog("widget-add-instance-fail: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 关闭实例（挂起）：置 Visible=false 并移除窗口/实例 runtime，实例记录与本地设置（config 条目、
    /// 实例存储文件、数据、缓存）全部保留，可再次启动。
    /// </summary>
    private bool CloseManagerInstance(string instanceId)
    {
        try
        {
            var cfg = _store.Load();
            var w = cfg.Widgets.FirstOrDefault(x => string.Equals(x.Id, instanceId, StringComparison.OrdinalIgnoreCase));
            if (w == null) return false;
            if (!w.Visible) return true;
            w.Visible = false;
            _store.Save(cfg);
            WriteLog($"widget-instance-close {instanceId}");
            Reload();
            return true;
        }
        catch (Exception ex)
        {
            WriteLog("widget-instance-close-fail: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 清除缓存：删除该实例记录（config 条目 + 窗口）并清除实例本地设置——
    /// config/widgets/&lt;widgetId&gt;/&lt;instanceId&gt;.json、config/widget-data/&lt;instanceId&gt;/、config/widget-cache/&lt;instanceId&gt;*。
    /// </summary>
    private bool ClearManagerInstance(string instanceId)
    {
        try
        {
            var cfg = _store.Load();
            var w = cfg.Widgets.FirstOrDefault(x => string.Equals(x.Id, instanceId, StringComparison.OrdinalIgnoreCase));
            if (w == null) return false;
            string widgetId = w.WidgetId;
            if (cfg.Widgets.RemoveAll(x => string.Equals(x.Id, instanceId, StringComparison.OrdinalIgnoreCase)) > 0)
                _store.Save(cfg);
            RemoveWindow(instanceId);
            // 实例本地设置：实例级配置文件 / 数据目录 / 缓存目录（仅针对该实例 id）
            try
            {
                if (!string.IsNullOrWhiteSpace(widgetId))
                {
                    string file = ConfigPaths.WidgetConfigFile(widgetId, instanceId);
                    if (File.Exists(file)) File.Delete(file);
                }
            }
            catch (Exception ex) { WriteLog("instance-clear-config-fail: " + ex.Message); }
            try
            {
                string dataDir = Path.Combine(ConfigPaths.WidgetDataDirectory, ConfigPaths.SafeDirName(instanceId));
                if (Directory.Exists(dataDir)) Directory.Delete(dataDir, recursive: true);
            }
            catch (Exception ex) { WriteLog("instance-clear-data-fail: " + ex.Message); }
            try
            {
                string cacheRoot = ConfigPaths.WidgetCacheDirectory;
                if (Directory.Exists(cacheRoot))
                {
                    foreach (var d in Directory.EnumerateDirectories(cacheRoot)
                        .Where(d => Path.GetFileName(d).StartsWith(instanceId, StringComparison.OrdinalIgnoreCase)))
                        Directory.Delete(d, recursive: true);
                    foreach (var f in Directory.EnumerateFiles(cacheRoot)
                        .Where(f => Path.GetFileName(f).StartsWith(instanceId, StringComparison.OrdinalIgnoreCase)))
                        File.Delete(f);
                }
            }
            catch (Exception ex) { WriteLog("instance-clear-cache-fail: " + ex.Message); }
            WriteLog($"widget-instance-clear {instanceId} widget={widgetId}");
            Reload();
            return true;
        }
        catch (Exception ex)
        {
            WriteLog("widget-instance-clear-fail: " + ex.Message);
            return false;
        }
    }

    /// <summary>重新启动已关闭的实例（Visible=true 并按配置原位置重建窗口）。</summary>
    private bool StartManagerInstance(string instanceId)
    {
        try
        {
            var cfg = _store.Load();
            var w = cfg.Widgets.FirstOrDefault(x => string.Equals(x.Id, instanceId, StringComparison.OrdinalIgnoreCase));
            if (w == null) return false;
            if (w.Visible && _windows.ContainsKey(instanceId)) return true;
            w.Visible = true;
            _store.Save(cfg);
            WriteLog($"widget-instance-start {instanceId}");
            Reload();
            return true;
        }
        catch (Exception ex)
        {
            WriteLog("widget-instance-start-fail: " + ex.Message);
            return false;
        }
    }

    /// <summary>规范 v2.0 已移除脚本宿主子进程，无跨实例共享运行时的资源摘要。</summary>
    private static string GetRuntimeSummary() => "";

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 KB";
        double kb = bytes / 1024.0;
        return kb >= 1024.0 ? $"{kb / 1024.0:0.0} MB" : $"{kb:0.0} KB";
    }

    private static string FolderNameOf(string path)
    {
        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? path : name;
    }

    /// <summary>列表数据来自注册表（已加载组件），启用状态对照 config 中同 WidgetId 的非 folder 条目。</summary>
    private IReadOnlyList<WidgetManagerItem> LoadManagerItems()
    {
        var items = new List<WidgetManagerItem>();
        if (_registry == null) return items;
        var cfg = _store.Load();
        foreach (var (d, version, tier) in _registry.GetTemplateDescriptors())
        {
            var entries = cfg.Widgets
                .Where(w => !w.IsFolder && string.Equals(w.WidgetId, d.Id, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var entry = entries.FirstOrDefault(w => w.Visible) ?? entries.FirstOrDefault();
            items.Add(new WidgetManagerItem
            {
                Id = d.Id,
                Name = string.IsNullOrWhiteSpace(d.DisplayName) ? d.Id : d.DisplayName,
                Kind = d.Kind,
                Version = version,
                IsolationTier = tier,
                Enabled = entries.Any(w => w.Visible),
                Columns = entry?.Columns ?? (d.Columns > 0 ? d.Columns : WidgetLimits.DefaultColumns),
                Rows = entry?.Rows ?? (d.Rows > 0 ? d.Rows : WidgetLimits.DefaultRows),
                InstanceCount = entries.Count,
                RunningCount = entries.Count(w => w.Visible && _windows.ContainsKey(w.Id)),
            });
        }
        return items
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// 双击切换启用状态并即时写 config + Reload：
    /// enabled→关闭（Visible=false，保留位置与尺寸）；未启用→复用旧条目置 Visible=true，
    /// 无条目则新建（列/行取组件描述符）并自动落位（主显示器工作区网格空位，找不到则 24px 级联）。
    /// </summary>
    private bool ToggleManagerItem(WidgetManagerItem item)
    {
        try
        {
            var cfg = _store.Load();
            var entries = cfg.Widgets
                .Where(w => !w.IsFolder && string.Equals(w.WidgetId, item.Id, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (entries.Any(w => w.Visible))
            {
                foreach (var e in entries) e.Visible = false;
                _store.Save(cfg);
                WriteLog($"widget-disable {item.Id} ({entries.Count})");
                Reload();
                return false;
            }

            if (entries.Count > 0)
            {
                foreach (var e in entries) e.Visible = true;
            }
            else if (string.Equals(item.Kind, WidgetFolderScope.Kind, StringComparison.OrdinalIgnoreCase))
            {
                // 文件夹托盘实例必须绑定文件夹：通过托盘菜单「创建托盘」创建，组件管理器不凭空建空实例
                WriteLog("widget-enable-skip folder-tray: create via tray menu");
                return false;
            }
            else
            {
                var entry = new WidgetConfig
                {
                    Kind = item.Kind,
                    WidgetId = item.Id,
                    DisplayName = item.Name,
                    Columns = item.Columns,
                    Rows = item.Rows,
                    Visible = true,
                };
                var (x, y) = FindFreeSlot(cfg, entry.Columns, entry.Rows);
                entry.X = x;
                entry.Y = y;
                cfg.Widgets.Add(entry);
            }
            _store.Save(cfg);
            WriteLog($"widget-enable {item.Id} ({entries.Count})");
            Reload();
            return true;
        }
        catch (Exception ex)
        {
            WriteLog("widget-toggle-fail: " + ex.Message);
            return item.Enabled;
        }
    }

    /// <summary>为主显示器工作区找一个不与现有条目重叠的网格空位（显示区左上角严格对齐桌面图标网格）；找不到则按 24px 级联偏移兜底。</summary>
    private (int x, int y) FindFreeSlot(AppConfig cfg, int cols, int rows)
    {
        var slots = SuggestFreeSlots(cfg, cols, rows, 1);
        if (slots.Count > 0) return slots[0];
        var (metrics, _, _) = DesktopMetricsService.ResolveDesktop();
        int w = WidgetGeometry.PanelWidth(metrics, cols);
        int h = WidgetGeometry.PanelHeight(metrics, rows);
        GetWorkArea(out int left, out int top, out int right, out int bottom);
        int cascade = 24 * (cfg.Widgets.Count % 8);
        int fx = Math.Clamp(left + 8 + cascade, left, Math.Max(left, right - w));
        int fy = Math.Clamp(top + 8 + cascade, top, Math.Max(top, bottom - h));
        return (fx, fy);
    }

    /// <summary>主显示器工作区内的可用网格空位候选：显示区左上角落到桌面图标网格点，窗口坐标 = 网格点 − 2/5 格外延。</summary>
    private List<(int X, int Y)> SuggestFreeSlots(AppConfig cfg, int cols, int rows, int maxCount)
    {
        var result = new List<(int X, int Y)>();
        var (metrics, _, _) = DesktopMetricsService.ResolveDesktop();
        int cw = Math.Max(32, metrics.CellWidth);
        int ch = Math.Max(32, metrics.CellHeight);
        int panelW = WidgetGeometry.PanelWidth(metrics, cols);
        int panelH = WidgetGeometry.PanelHeight(metrics, rows);
        int ex = WidgetGeometry.ExtX(metrics);
        int ey = WidgetGeometry.ExtY(metrics);
        GetWorkArea(out int left, out int top, out int right, out int bottom);

        // 保留所有条目（含隐藏条目）的占位，避免再次启用/新建时相互覆盖
        var occupied = new List<(int X, int Y, int W, int H)>();
        foreach (var e in cfg.Widgets)
            occupied.Add((e.X, e.Y, WidgetGeometry.PanelWidth(metrics, e.Columns), WidgetGeometry.PanelHeight(metrics, e.Rows)));

        // 显示区左上角 = 网格原点 + (col,row)*格尺寸；窗口原点 = 显示区 − 外延
        int firstCol = (int)Math.Floor((left + ex - metrics.GridOriginX) / (double)cw);
        int firstRow = (int)Math.Floor((top + ey - metrics.GridOriginY) / (double)ch);
        int maxCols = (right - left) / cw + 2;
        int maxRows = (bottom - top) / ch + 2;

        for (int r = 0; r <= maxRows; r++)
        {
            int y = metrics.GridOriginY + (firstRow + r) * ch - ey;
            if (y + panelH > bottom) break;
            if (y < top) continue;
            for (int c = 0; c <= maxCols; c++)
            {
                int x = metrics.GridOriginX + (firstCol + c) * cw - ex;
                if (x + panelW > right) break;
                if (x < left) continue;
                bool hit = false;
                for (int o = 0; o < occupied.Count; o++)
                {
                    var oc = occupied[o];
                    if (x < oc.X + oc.W && oc.X < x + panelW && y < oc.Y + oc.H && oc.Y < y + panelH) { hit = true; break; }
                }
                if (hit) continue;
                result.Add((x, y));
                occupied.Add((x, y, panelW, panelH));
                if (result.Count >= maxCount) return result;
            }
        }
        return result;
    }

    private static void GetWorkArea(out int left, out int top, out int right, out int bottom)
    {
        left = 0; top = 0; right = Win32.GetSystemMetrics(0); bottom = Win32.GetSystemMetrics(1);
        try
        {
            var mon = Win32.MonitorFromPoint(new Win32.POINT(8, 8), Win32.MONITOR_DEFAULTTONEAREST);
            var mi = new Win32.MONITORINFO { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Win32.MONITORINFO>() };
            if (mon != IntPtr.Zero && Win32.GetMonitorInfoW(mon, ref mi))
            {
                left = mi.rcWork.Left; top = mi.rcWork.Top; right = mi.rcWork.Right; bottom = mi.rcWork.Bottom;
            }
        }
        catch { }
    }

    private void StartConfigWatcher()
    {
        try
        {
            Directory.CreateDirectory(ConfigPaths.ConfigDirectory);
            _configWatcher = new FileSystemWatcher(ConfigPaths.ConfigDirectory, "config.json")
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
                IncludeSubdirectories = false,
            };
            _configWatcher.Changed += OnConfigFileEvent;
            _configWatcher.Created += OnConfigFileEvent;
            _configWatcher.Renamed += OnConfigRenamed;
            _configWatcher.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            WriteLog("config-watcher: " + ex.Message);
        }
    }

    private void OnConfigFileEvent(object sender, FileSystemEventArgs e) => _tray?.PostConfigReload();

    private void OnConfigRenamed(object sender, RenamedEventArgs e) => _tray?.PostConfigReload();

    public void Reload()
    {
        if (_disposed) return;
        // 重入（例如重载期间的嵌套消息/配置保存再次请求重载）不直接丢弃，而是置 pending 等当前轮结束后补跑
        if (_reloading) { _reloadPending = true; Program.AppendHostLog("reload-reentrant: pending=true"); return; }
        _reloading = true;
        long start = Environment.TickCount64;
        int guard = 0;
        Program.AppendHostLog("reload-begin");
        try
        {
            do
            {
                _reloadPending = false;
                ReloadCore();
            }
            while (_reloadPending && !_disposed && ++guard < 8);
            _reloadPending = false;
        }
        finally
        {
            _reloading = false;
            Program.AppendHostLog($"reload-end: {Environment.TickCount64 - start}ms rounds={guard}");
        }
    }

    private void ReloadCore()
    {
        try
        {
            var config = _store.Load();
            bool themePacksChanged = false;
            try { themePacksChanged = ThemePackageService.Shared.SyncFromConfig(config); }
            catch (Exception ex) { WriteLog("theme-sync: " + ex.Message); }
            if (_tray != null)
            {
                _tray.BootEnabled = config.StartWithWindows;
                _tray.ThemeMode = config.ThemeMode;
            }
            var (metrics, snap, dpi) = DesktopMetricsService.ResolveDesktop();

            var wanted = new List<WidgetConfig>();
            foreach (var w in config.Widgets)
            {
                if (!w.Visible) continue;
                if (w.IsFolder)
                {
                    if (string.IsNullOrWhiteSpace(w.FolderPath) || !Directory.Exists(w.FolderPath)) continue;
                    wanted.Add(w);
                }
                else
                {
                    // 外部组件托盘：按 Kind/WidgetId 从已加载组件注册表解析（不存在则跳过，不崩溃）；
                    // 文件夹类组件（folder-tray）要求作用域目录存在，缺失时跳过并记日志
                    if (_registry == null || string.IsNullOrWhiteSpace(w.WidgetId) || !_registry.HasPackage(w.WidgetId))
                    {
                        WriteLog($"skip {w.Id}: external widget not found kind={w.Kind} id={w.WidgetId}");
                        continue;
                    }
                    if (!string.IsNullOrWhiteSpace(w.FolderPath) && !Directory.Exists(w.FolderPath))
                    {
                        WriteLog($"skip {w.Id}: folder missing {w.FolderPath}");
                        continue;
                    }
                    wanted.Add(w);
                }
            }

            var wantedIds = new HashSet<string>(wanted.Select(w => w.Id), StringComparer.OrdinalIgnoreCase);
            foreach (var id in _windows.Keys.Where(id => !wantedIds.Contains(id)).ToList())
            {
                RemoveWindow(id);
            }

            foreach (var w in wanted)
            {
                if (_windows.TryGetValue(w.Id, out var existing))
                {
                    // explorer 重启销毁桌面层父窗口时，子窗口被连带销毁；失效窗口必须走完整重建（含 provider），
                    // 不能落到 MoveTo 对无效句柄调用 SetWindowPos/ScreenToClient。
                    if (!existing.IsEmbedAlive)
                    {
                        WriteLog($"embed-lost {w.Id}: rebuilding");
                        RemoveWindow(w.Id);
                    }
                    else
                    {
                        var em = existing.Metrics;
                        bool structural = w.IsFolder
                            ? !existing.Matches(w.FolderPath, w.Columns, w.Rows)
                            : !existing.MatchesExternal(w.Kind, w.WidgetId, w.FolderPath, w.Columns, w.Rows);
                        bool metricsChanged = em.SnapToGrid != metrics.SnapToGrid
                            || em.IconSize != metrics.IconSize
                            || em.CellWidth != metrics.CellWidth
                            || em.CellHeight != metrics.CellHeight
                            || em.GridOriginX != metrics.GridOriginX
                            || em.GridOriginY != metrics.GridOriginY;
                        if (!structural && !metricsChanged)
                        {
                            existing.SetThemePreference(config.ThemeMode);
                            if (themePacksChanged) existing.RefreshThemePacks();
                            existing.MoveTo(w.X, w.Y);
                            continue;
                        }
                        RemoveWindow(w.Id);
                    }
                }
                TryCreateWindow(w, config.ThemeMode, metrics, snap, dpi);
            }

            // Shell 重启恢复判定：所有期望窗口均已重新挂回桌面层才停止退避重试
            if (_shellRestartTimer != null
                && _windows.Count == wanted.Count
                && _windows.Values.All(win => win.IsDesktopEmbedded))
            {
                StopShellRestartRecovery("recovered");
            }
        }
        catch (Exception ex)
        {
            WriteLog("reload: " + ex);
        }
    }

    private void TryCreateWindow(WidgetConfig cfg, string themeMode, DesktopMetrics metrics, DesktopProbe.DesktopLayerSnapshot snap, uint dpi)
    {
        try
        {
            IWidgetComponent? external = null;
            if (!cfg.IsFolder)
            {
                if (_registry == null)
                {
                    WriteLog($"create-fail {cfg.Id}: widget registry missing kind={cfg.Kind}");
                    return;
                }
                // 每实例独立组件：独立 Host runtime、独立作用域与存储文件
                external = _registry.CreateInstance(cfg, WriteLog, _actions.DispatchEffect);
                if (external == null)
                {
                    WriteLog($"create-fail {cfg.Id}: widget missing id={cfg.WidgetId}");
                    return;
                }
            }
            var args = new WidgetArgs
            {
                Id = cfg.Id,
                Kind = cfg.Kind,
                External = external,
                FolderPath = cfg.FolderPath,
                Title = cfg.IsFolder
                    ? (string.IsNullOrWhiteSpace(cfg.DisplayName) ? Path.GetFileName(cfg.FolderPath) : cfg.DisplayName)
                    : (string.IsNullOrWhiteSpace(cfg.DisplayName) ? external!.Descriptor.DisplayName : cfg.DisplayName),
                Columns = cfg.Columns,
                Rows = cfg.Rows,
                X = cfg.X,
                Y = cfg.Y,
                ThemeMode = themeMode,
                Metrics = metrics,
                Dpi = dpi,
                RequestedMode = "auto",
                Snap = snap,
                EnableAcrylicProbe = true,
            };
            var win = WidgetWindow.Create(args, _diag, _processWatch);
            win.PositionCommitted += OnPositionCommitted;
            win.GeometryCommitted += OnGeometryCommitted;
            win.CloseRequested += OnCloseRequested;
            win.ChangePathRequested += OnChangePathRequested;
            _windows[cfg.Id] = win;
            WriteLog($"create {cfg.Id} kind={cfg.Kind} folder={cfg.FolderPath} widgetId={cfg.WidgetId} cols={args.Columns} rows={args.Rows} pos={args.X},{args.Y} theme={themeMode}");
        }
        catch (Exception ex)
        {
            WriteLog($"create-fail {cfg.Id}: {ex.Message}");
        }
    }

    private void RemoveWindow(string id, bool alreadyStoppedProvider = false)
    {
        if (!_windows.Remove(id, out var win)) return;
        var external = win.External;
        try
        {
            win.Dispose();
        }
        catch (Exception ex)
        {
            WriteLog($"remove-fail {id}: {ex.Message}");
        }
        WriteLog("remove " + id);
        // 每实例独立组件：窗口回收时卸载并释放该实例的 runtime（不影响同包其它实例）
        if (external != null && !alreadyStoppedProvider)
        {
            try
            {
                external.Dispose();
                WriteLog($"stop-worker {external.Descriptor.Id}");
            }
            catch (Exception ex)
            {
                WriteLog($"stop-worker-fail {external.Descriptor.Id}: {ex.Message}");
            }
        }
    }

    private void OnPositionCommitted(string id, int x, int y)
    {
        try
        {
            var cfg = _store.Load();
            var widget = cfg.Widgets.FirstOrDefault(w => string.Equals(w.Id, id, StringComparison.OrdinalIgnoreCase));
            if (widget == null) return;
            if (widget.X == x && widget.Y == y) return;
            widget.X = x;
            widget.Y = y;
            _store.Save(cfg);
            WriteLog($"position {id} -> {x},{y}");
        }
        catch (Exception ex)
        {
            WriteLog("position-save: " + ex.Message);
        }
    }

    private void OnGeometryCommitted(string id, int x, int y, int cols, int rows)
    {
        try
        {
            var cfg = _store.Load();
            var widget = cfg.Widgets.FirstOrDefault(w => string.Equals(w.Id, id, StringComparison.OrdinalIgnoreCase));
            if (widget == null) return;
            if (widget.X == x && widget.Y == y && widget.Columns == cols && widget.Rows == rows) return;
            widget.X = x;
            widget.Y = y;
            widget.Columns = Math.Clamp(cols, WidgetLimits.MinColumns, WidgetLimits.MaxColumns);
            widget.Rows = Math.Clamp(rows, WidgetLimits.MinRows, WidgetLimits.MaxRows);
            _store.Save(cfg);
            WriteLog($"geometry {id} -> pos={x},{y} {widget.Columns}x{widget.Rows}");
        }
        catch (Exception ex)
        {
            WriteLog("geometry-save: " + ex.Message);
        }
    }

    private void OnCloseRequested(string id)
    {
        try
        {
            var cfg = _store.Load();
            if (cfg.Widgets.RemoveAll(w => string.Equals(w.Id, id, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                _store.Save(cfg);
                WriteLog($"close-tray {id}: removed from config");
            }
            RemoveWindow(id);
        }
        catch (Exception ex)
        {
            WriteLog("close-tray-fail: " + ex.Message);
        }
    }

    /// <summary>托盘设置入口「更改路径」：与 pickFolder 效果共用 HostActions.OpenDialog。</summary>
    private void OnChangePathRequested(string id) => _actions.OpenDialog(DialogMode.ChangePath, id);

    /// <summary>任务栏右键菜单「关于」：打开内置声明式关于对话框（与组件管理同源渲染）。</summary>

    /// <summary>任务栏右键菜单「调试日志」：即时切换运行状态并持久化标记，重启后沿用。</summary>
    private void OnDebugLogToggleRequested()
    {
        if (ConfigPaths.HostLogEnabled)
        {
            Program.AppendHostLog("debug-log: disabled");
            ConfigPaths.SetHostLogEnabled(false);
        }
        else
        {
            ConfigPaths.SetHostLogEnabled(true);
            UiThreadWatchdog.Reset();
            Program.AppendHostLog("debug-log: enabled");
        }
    }

    private void OnBootToggleRequested(bool enabled)
    {
        try
        {
            var cfg = _store.Load();
            cfg.StartWithWindows = enabled;
            _store.Save(cfg);
            if (_tray != null) _tray.BootEnabled = enabled;
            AutoStart.Apply(enabled, ToolLocator.FindHostExe());
            WriteLog($"boot-toggle: {enabled}");
        }
        catch (Exception ex)
        {
            WriteLog("boot-toggle-fail: " + ex.Message);
        }
    }

    private void OnThemeRequested(string mode)
    {
        try
        {
            mode = ThemeModes.Normalize(mode);
            var cfg = _store.Load();
            cfg.ThemeMode = mode;
            _store.Save(cfg);
            if (_tray != null) _tray.ThemeMode = mode;
            // 广播主题变化：已打开的对话框/弹窗订阅后同步变色
            ThemeService.Shared.SetMode(mode);
            foreach (var win in _windows.Values)
            {
                win.SetThemePreference(mode);
            }
            WriteLog($"theme-mode: {mode}");
        }
        catch (Exception ex)
        {
            WriteLog("theme-mode-fail: " + ex.Message);
        }
    }

    private static void WriteLog(string message)
    {
        // 发布版默认不写 host.log；由任务栏右键菜单「调试日志」、DESKTOPPALLET_LOG=1 或 host.log.debug 标记开启。
        Program.AppendHostLog(message);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _metricsPoll?.Dispose(); } catch { }
        try { _shellRestartTimer?.Dispose(); _shellRestartTimer = null; } catch { }
        try { if (_shellNotifyReg != 0) Win32.SHChangeNotifyDeregister(_shellNotifyReg); _shellNotifyReg = 0; } catch { }
        try
        {
            if (_configWatcher != null)
            {
                _configWatcher.EnableRaisingEvents = false;
                _configWatcher.Dispose();
            }
        }
        catch { }
        // 先短暂处理消息清空已投递队列：退出前各窗口可能有待处理的 PostMessage（图标就绪/刷新/防抖），
        // 避免它们落到已销毁的窗口或绘制阶段。
        try
        {
            while (Win32.PeekMessageW(out var pending, IntPtr.Zero, 0, 0, Win32.PM_REMOVE))
            {
                Win32.TranslateMessage(ref pending);
                Win32.DispatchMessageW(ref pending);
            }
        }
        catch { }
        // 退出收敛：先停所有窗口的绘制/刷新定时器与图标队列，再并发销毁窗口与外部 provider。
        // 原实现逐个 RemoveWindow → external.Dispose（每次 shutdown 1500ms + WaitForExit 1500ms），
        // N 个实例串行可达 N×3s；改为并发后退出耗时为 max(各实例)，且每实例超时 400ms。
        var ids = _windows.Keys.ToList();
        var externals = new List<ExternalProvider>();
        foreach (var id in ids)
        {
            if (!_windows.TryGetValue(id, out var w)) continue;
            try { w.PrepareForExit(); } catch { }
            if (w.External is WidgetProviderAdapter adapter && adapter.Provider is ExternalProvider ep)
                externals.Add(ep);
        }
        // 并发关闭 provider：先于窗口销毁，使窗口销毁期间不再有 provider 管道写入。
        if (externals.Count > 0)
        {
            var tasks = new Task[externals.Count];
            for (int i = 0; i < externals.Count; i++)
            {
                var ep = externals[i];
                tasks[i] = Task.Run(() => { try { ep.Dispose(); } catch { } });
            }
            try { Task.WaitAll(tasks, 1500); } catch { }
        }
        foreach (var id in ids)
        {
            RemoveWindow(id, alreadyStoppedProvider: true);
        }
        _tray?.Dispose();
        _tray = null;
    }
}
