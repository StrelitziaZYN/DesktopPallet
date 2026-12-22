using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Native;
using DesktopPallet.Host.Probe;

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
    private readonly object _iconSigGate = new();
    private string _iconSig = "";
    private int _reloadGeneration;
    private int _pollTicks;
    private bool _reloading;
    private bool _reloadPending;
    private bool _disposed;

    public ResidentHost(Stopwatch processWatch, WidgetRegistry? registry = null)
    {
        _processWatch = processWatch;
        _registry = registry;
        try
        {
            _tray = new TrayIcon("Desktop Pallet");
            _tray.WidgetManagerRequested += ShowWidgetManager;
            _tray.BootToggleRequested += OnBootToggleRequested;
            _tray.ThemeRequested += OnThemeRequested;
            _tray.ExitRequested += () => Win32.PostQuitMessage(0);
            _tray.ConfigChanged += Reload;
        }
        catch (Exception ex)
        {
            WriteLog("tray-init: " + ex.Message);
        }

        MigrateFolderTraysToWidget();
        StartConfigWatcher();
        StartMetricsPoll();
        Reload();
    }

    /// <summary>
    /// 旧内置文件夹托盘（kind=folder）一次性自动迁移为 dp.folder-tray 组件实例：
    /// 仅当组件包已加载且完整授予 File/Shell/FileOps 能力时迁移；包缺失时保持内置实现运行。
    /// </summary>
    private void MigrateFolderTraysToWidget()
    {
        try
        {
            if (_registry == null || !_registry.HasPackage("dp.folder-tray") || !_registry.TryGet("dp.folder-tray", out var comp))
                return;
            var caps = comp.Descriptor.Capabilities;
            var needed = WidgetCapability.File | WidgetCapability.Shell | WidgetCapability.FileOps;
            if ((caps & needed) != needed)
            {
                WriteLog($"migrate-skip: folder-tray caps incomplete ({caps})");
                return;
            }
            var cfg = _store.Load();
            int migrated = 0;
            foreach (var w in cfg.Widgets)
            {
                if (!w.IsFolder || string.IsNullOrWhiteSpace(w.FolderPath)) continue;
                w.Kind = "folder-tray";
                w.WidgetId = "dp.folder-tray";
                migrated++;
            }
            if (migrated > 0)
            {
                _store.Save(cfg);
                WriteLog($"migrate folder -> dp.folder-tray: {migrated} instance(s)");
            }
        }
        catch (Exception ex)
        {
            WriteLog("migrate-folder-fail: " + ex.Message);
        }
    }

    /// <summary>轮询桌面实时视图度量签名（图标尺寸/间距/视图标志），桌面图标大小变化（右键视图或 Ctrl+滚轮）时自动重建/重排托盘。</summary>
    private void StartMetricsPoll()
    {
        try
        {
            _iconSig = MetricsResolver.ReadDesktopIconSignature();
            _metricsPoll = new System.Threading.Timer(OnMetricsPoll, null, 1000, 1000);
        }
        catch (Exception ex)
        {
            WriteLog("metrics-poll-init: " + ex.Message);
        }
    }

    private void OnMetricsPoll(object? _)
    {
        if (_disposed) return;
        try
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
            // 防抖：连续调整（如 Ctrl+滚轮）只保留最后一次，等 Explorer 把新尺寸/间距稳定应用后再由 UI 线程重载托盘
            int gen = Interlocked.Increment(ref _reloadGeneration);
            Task.Delay(350).ContinueWith(_ =>
            {
                if (!_disposed && Volatile.Read(ref _reloadGeneration) == gen) _tray?.PostConfigReload();
            }, TaskScheduler.Default);
        }
        catch
        {
            // 后台轮询失败不影响宿主
        }
    }

    /// <summary>任务栏菜单「组件管理…」：列出已检测到的组件，支持开关、增加托盘与实例管理。</summary>
    private void ShowWidgetManager()
    {
        try
        {
            DialogWindow.Open(DialogMode.WidgetManager, null, quitOnDestroy: false, onSaved: null, manager: BuildManagerContext());
        }
        catch (Exception ex)
        {
            WriteLog("widget-manager-fail: " + ex.Message);
        }
    }

    private WidgetManagerContext BuildManagerContext() => new()
    {
        LoadItems = LoadManagerItems,
        LoadInstances = LoadManagerInstances,
        Toggle = ToggleManagerItem,
        AddInstance = AddManagerInstance,
        CloseInstance = CloseManagerInstance,
        StartInstance = StartManagerInstance,
        RuntimeSummary = GetRuntimeSummary,
        RejectedCount = () => _registry?.LoadErrors.Count ?? 0,
    };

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
                    ? $"内存 {FormatBytes(memBytes)} · {w.Columns}×{w.Rows} · 脚本 runtime"
                    : $"{w.Columns}×{w.Rows} · 配置保留（可重新启动）";
                result.Add(new WidgetManagerInstance
                {
                    Id = w.Id,
                    Name = name,
                    Detail = detail,
                    Resource = resource,
                    Running = running,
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
            bool needsFolder = string.Equals(item.Kind, "folder-tray", StringComparison.OrdinalIgnoreCase);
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

    /// <summary>快速关闭实例：置 Visible=false 并移除窗口/实例 runtime（配置与实例存储文件保留，可再启动）。</summary>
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

    private static string GetRuntimeSummary()
    {
        try
        {
            long ws = ScriptHostClient.Shared?.ProcessWorkingSetBytes ?? 0;
            if (ws <= 0) return "";
            return $"脚本宿主占用 {FormatBytes(ws)}";
        }
        catch
        {
            return "";
        }
    }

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
        foreach (var kv in _registry.Components)
        {
            var d = kv.Value.Descriptor;
            var entries = cfg.Widgets
                .Where(w => !w.IsFolder && string.Equals(w.WidgetId, kv.Key, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var entry = entries.FirstOrDefault(w => w.Visible) ?? entries.FirstOrDefault();
            items.Add(new WidgetManagerItem
            {
                Id = kv.Key,
                Name = string.IsNullOrWhiteSpace(d.DisplayName) ? kv.Key : d.DisplayName,
                Kind = d.Kind,
                Version = kv.Value.Version,
                IsolationTier = kv.Value.IsolationTier,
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
            else if (string.Equals(item.Kind, "folder-tray", StringComparison.OrdinalIgnoreCase))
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
        var (metrics, _, _) = ResolveDesktop();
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
        var (metrics, _, _) = ResolveDesktop();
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

    private void OnDialogSaved()
    {
        // 对话框与宿主同进程：保存后立即按最新配置重建/更新托盘
        Reload();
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
        if (_reloading) { _reloadPending = true; return; }
        _reloading = true;
        try
        {
            int guard = 0;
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
        }
    }

    private void ReloadCore()
    {
        try
        {
            var config = _store.Load();
            if (_tray != null)
            {
                _tray.BootEnabled = config.StartWithWindows;
                _tray.ThemeMode = config.ThemeMode;
            }
            var (metrics, snap, dpi) = ResolveDesktop();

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
                    if (_registry == null || string.IsNullOrWhiteSpace(w.WidgetId) || !_registry.TryGet(w.WidgetId, out _))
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
                        existing.MoveTo(w.X, w.Y);
                        continue;
                    }
                    RemoveWindow(w.Id);
                }
                TryCreateWindow(w, config.ThemeMode, metrics, snap, dpi);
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
                external = _registry.CreateInstance(cfg, WriteLog, OnWidgetEffect);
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

    private void RemoveWindow(string id)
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
        if (external != null)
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

    /// <summary>脚本效果（dp.shell）：当前仅 pickFolder 需要宿主 UI 弹窗；open/openFolder 已由组件校验后执行。</summary>
    private void OnWidgetEffect(WidgetEffect effect)
    {
        if (string.Equals(effect.Type, "pickFolder", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                DialogWindow.Open(DialogMode.ChangePath,
                    string.IsNullOrEmpty(effect.InstanceId) ? null : effect.InstanceId,
                    quitOnDestroy: false, onSaved: OnDialogSaved);
            }
            catch (Exception ex)
            {
                WriteLog("pick-folder-dialog-fail: " + ex.Message);
            }
            return;
        }
        if (string.Equals(effect.Type, "selectMediaSource", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var sources = new List<(string AppId, string Label)>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var s in MediaProbe.GetSessions())
                {
                    if (string.IsNullOrWhiteSpace(s.AppId) || !seen.Add(s.AppId)) continue;
                    string label = s.AppName;
                    if (!string.IsNullOrWhiteSpace(s.Title)) label += " — " + s.Title;
                    if (s.Playing) label += "（正在播放）";
                    sources.Add((s.AppId, label));
                }
                // 始终弹窗：0/1 个源时也给出明确状态与"重新检测"入口，避免点击设置按钮无反馈
                WriteLog($"media-source-dialog: sources={sources.Count}");
                string instanceId = effect.InstanceId ?? "";
                MediaSourceDialog.Open(sources, effect.Ref ?? "",
                    appId => ApplyMediaSource(instanceId, appId), WriteLog,
                    () => MediaProbe.Kick());
            }
            catch (Exception ex)
            {
                WriteLog("media-source-dialog-fail: " + ex.Message);
            }
            return;
        }
        WriteLog($"widget-effect-unhandled: {effect.Type}");
    }

    /// <summary>弹窗选中媒体源后写回实例私有存储 selectedApp，并重载托盘使新源生效。</summary>
    private void ApplyMediaSource(string instanceId, string appId)
    {
        try
        {
            var cfg = _store.Load();
            var w = cfg.Widgets.FirstOrDefault(x => string.Equals(x.Id, instanceId, StringComparison.OrdinalIgnoreCase));
            if (w == null || string.IsNullOrWhiteSpace(w.WidgetId))
            {
                WriteLog($"media-source: instance not found ({instanceId})");
                return;
            }
            string path = ConfigPaths.WidgetConfigFile(w.WidgetId, w.Id);
            JsonObject obj;
            if (File.Exists(path))
            {
                try { obj = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject(); }
                catch { obj = new JsonObject(); }
            }
            else obj = new JsonObject();
            obj["schemaVersion"] = 1;
            obj["selectedApp"] = appId;
            ConfigStore.WriteAtomic(path, obj.ToJsonString());
            WriteLog($"media-source selected: {instanceId} -> {appId}");
            Reload();
        }
        catch (Exception ex)
        {
            WriteLog("media-source-apply-fail: " + ex.Message);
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

    private void OnChangePathRequested(string id)
    {
        try
        {
            DialogWindow.Open(DialogMode.ChangePath, id, quitOnDestroy: false, onSaved: OnDialogSaved);
        }
        catch (Exception ex)
        {
            WriteLog("change-path-dialog-fail: " + ex.Message);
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

    private static (DesktopMetrics metrics, DesktopProbe.DesktopLayerSnapshot snap, uint dpi) ResolveDesktop()
    {
        var snap = DesktopProbe.Capture(prepareWorkerW: true);
        uint dpi = Win32.GetDpiForSystem();
        DesktopProbe.TryGetListViewOrigin(snap, out var ox, out var oy);
        var live = ShellBridge.QueryDesktopViewMetrics(snap.DefViewHwnd);
        var reg = MetricsResolver.ReadRegistryMetrics();
        var spi = MetricsResolver.ReadSpi();
        var metrics = MetricsResolver.Resolve(dpi, live, reg, spi, ox, oy);
        return (metrics, snap, dpi);
    }

    private static void WriteLog(string message)
    {
        try
        {
            Directory.CreateDirectory(ConfigPaths.RootDirectory);
            File.AppendAllText(ConfigPaths.HostLogFile,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
            // 日志失败不影响主流程
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _metricsPoll?.Dispose(); } catch { }
        try
        {
            if (_configWatcher != null)
            {
                _configWatcher.EnableRaisingEvents = false;
                _configWatcher.Dispose();
            }
        }
        catch { }
        foreach (var id in _windows.Keys.ToList())
        {
            RemoveWindow(id);
        }
        _tray?.Dispose();
        _tray = null;
    }
}
