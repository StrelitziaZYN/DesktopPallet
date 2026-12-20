using System.Diagnostics;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Native;

namespace DesktopPallet.WinUI;

/// <summary>
/// 常驻宿主（V3 WinUI 3）：配置驱动的托盘窗口集合 + 任务栏托盘图标（XAML MenuFlyout）+ 配置热同步 + 桌面图标度量轮询。
/// 与 V2.0 ResidentHost 同语义：组件实例、移动/缩放提交、关闭/更改路径对话框、组件管理与资源统计。
/// </summary>
internal sealed class ResidentManager : IDisposable
{
    private readonly ConfigStore _store = new();
    private readonly WidgetRegistry? _registry;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _dq;
    private readonly Dictionary<string, TrayWindow> _windows = new(StringComparer.OrdinalIgnoreCase);
    private TrayIconHost? _tray;
    private TrayMenuWindow? _menuWindow;
    private FileSystemWatcher? _configWatcher;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _reloadTimer;
    private long _ignoreWatcherUntilTick;

    /// <summary>本宿主自身写入配置：短暂忽略配置文件监听触发的重载，避免缩放/移动提交后重建窗口闪烁。</summary>
    private void SaveAppConfig(AppConfig cfg)
    {
        _ignoreWatcherUntilTick = Environment.TickCount64 + 600;
        _store.Save(cfg);
    }
    private System.Threading.Timer? _metricsPoll;
    private readonly object _iconSigGate = new();
    private string _iconSig = "";
    private int _reloadGeneration;
    private int _pollTicks;
    private bool _reloading;
    private bool _disposed;
    private ManagerDialog? _managerDialog;
    private PathDialog? _pathDialog;

    public ResidentManager(Microsoft.UI.Dispatching.DispatcherQueue dq, WidgetRegistry? registry)
    {
        _dq = dq;
        _registry = registry;
        try
        {
            _tray = new TrayIconHost("Desktop Pallet");
            _tray.MenuRequested += OnTrayMenuRequested;
            _tray.ConfigChanged += ScheduleReloadFromAnyThread;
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

    public event Action? ExitRequested;

    private static void WriteLog(string message) => AppLog.Write(message);

    /// <summary>旧内置文件夹托盘（kind=folder）一次性自动迁移为 dp.folder-tray 组件实例。</summary>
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
                SaveAppConfig(cfg);
                WriteLog($"migrate folder -> dp.folder-tray: {migrated} instance(s)");
            }
        }
        catch (Exception ex)
        {
            WriteLog("migrate-folder-fail: " + ex.Message);
        }
    }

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
            int gen = Interlocked.Increment(ref _reloadGeneration);
            Task.Delay(350).ContinueWith(_ =>
            {
                if (!_disposed && Volatile.Read(ref _reloadGeneration) == gen)
                {
                    try { _dq.TryEnqueue(ScheduleReloadOnUi); } catch { }
                }
            }, TaskScheduler.Default);
        }
        catch
        {
        }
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
            _configWatcher.Changed += (_, _) => ScheduleReloadFromAnyThread();
            _configWatcher.Created += (_, _) => ScheduleReloadFromAnyThread();
            _configWatcher.Renamed += (_, _) => ScheduleReloadFromAnyThread();
            _configWatcher.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            WriteLog("config-watcher: " + ex.Message);
        }
    }

    private void ScheduleReloadFromAnyThread()
    {
        if (_disposed) return;
        try { _dq.TryEnqueue(ScheduleReloadOnUi); } catch { }
    }

    private void ScheduleReloadOnUi()
    {
        if (_disposed) return;
        if (_reloadTimer == null)
        {
            _reloadTimer = _dq.CreateTimer();
            _reloadTimer.Interval = TimeSpan.FromMilliseconds(150);
            _reloadTimer.IsRepeating = false;
            _reloadTimer.Tick += (_, _) =>
            {
                if (!_disposed && Environment.TickCount64 >= _ignoreWatcherUntilTick) Reload();
            };
        }
        _reloadTimer.Stop();
        _reloadTimer.Start();
    }

    // ---------------- 托盘图标菜单 ----------------

    private void OnTrayMenuRequested()
    {
        if (_disposed) return;
        try
        {
            _menuWindow ??= new TrayMenuWindow();
            _menuWindow.ShowMenu(
                _tray?.BootEnabled ?? false,
                _tray?.ThemeMode ?? ThemeModes.System,
                onManager: ShowWidgetManager,
                onBoot: OnBootToggleRequested,
                onTheme: OnThemeRequested,
                onExit: () => ExitRequested?.Invoke());
        }
        catch (Exception ex)
        {
            WriteLog("tray-menu-fail: " + ex.Message);
        }
    }

    private void OnBootToggleRequested(bool enabled)
    {
        try
        {
            var cfg = _store.Load();
            cfg.StartWithWindows = enabled;
            SaveAppConfig(cfg);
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
            SaveAppConfig(cfg);
            if (_tray != null) _tray.ThemeMode = mode;
            foreach (var win in _windows.Values) win.SetThemeMode(mode);
            WriteLog($"theme-mode: {mode}");
        }
        catch (Exception ex)
        {
            WriteLog("theme-mode-fail: " + ex.Message);
        }
    }

    // ---------------- 组件管理 ----------------

    private void ShowWidgetManager()
    {
        try
        {
            if (_managerDialog != null)
            {
                _managerDialog.BringToFront();
                return;
            }
            var dlg = new ManagerDialog(BuildManagerContext());
            dlg.Closed += () =>
            {
                if (ReferenceEquals(_managerDialog, dlg)) _managerDialog = null;
            };
            _managerDialog = dlg;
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
                SaveAppConfig(cfg);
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
                var (metrics, _, _) = DesktopState.ResolveDesktop();
                var (x, y) = DesktopState.FindFreeSlot(cfg, metrics, entry.Columns, entry.Rows);
                entry.X = x;
                entry.Y = y;
                cfg.Widgets.Add(entry);
            }
            SaveAppConfig(cfg);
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
                        SaveAppConfig(cfg);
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
                DisplayName = needsFolder ? FolderNameOf(folderPath!) : item.Name,
                Columns = item.Columns,
                Rows = item.Rows,
                Visible = true,
            };
            if (string.IsNullOrWhiteSpace(entry.DisplayName)) entry.DisplayName = item.Name;
            var (metrics, _, _) = DesktopState.ResolveDesktop();
            var (x, y) = DesktopState.FindFreeSlot(cfg, metrics, entry.Columns, entry.Rows);
            entry.X = x;
            entry.Y = y;
            cfg.Widgets.Add(entry);
            SaveAppConfig(cfg);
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

    private bool CloseManagerInstance(string instanceId)
    {
        try
        {
            var cfg = _store.Load();
            var w = cfg.Widgets.FirstOrDefault(x => string.Equals(x.Id, instanceId, StringComparison.OrdinalIgnoreCase));
            if (w == null) return false;
            if (!w.Visible) return true;
            w.Visible = false;
            SaveAppConfig(cfg);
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

    private bool StartManagerInstance(string instanceId)
    {
        try
        {
            var cfg = _store.Load();
            var w = cfg.Widgets.FirstOrDefault(x => string.Equals(x.Id, instanceId, StringComparison.OrdinalIgnoreCase));
            if (w == null) return false;
            if (w.Visible && _windows.ContainsKey(instanceId)) return true;
            w.Visible = true;
            SaveAppConfig(cfg);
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

    // ---------------- 主同步循环 ----------------

    public void Reload()
    {
        if (_reloading || _disposed) return;
        _reloading = true;
        try
        {
            var config = _store.Load();
            if (_tray != null)
            {
                _tray.BootEnabled = config.StartWithWindows;
                _tray.ThemeMode = config.ThemeMode;
            }
            var (metrics, snap, dpi) = DesktopState.ResolveDesktop();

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
                        ? !existing.MatchesFolder(w.FolderPath, w.Columns, w.Rows)
                        : !existing.MatchesExternal(w.Kind, w.WidgetId, w.FolderPath, w.Columns, w.Rows);
                    bool metricsChanged = em.SnapToGrid != metrics.SnapToGrid
                        || em.IconSize != metrics.IconSize
                        || em.CellWidth != metrics.CellWidth
                        || em.CellHeight != metrics.CellHeight
                        || em.GridOriginX != metrics.GridOriginX
                        || em.GridOriginY != metrics.GridOriginY;
                    if (!structural && !metricsChanged)
                    {
                        existing.SetThemeMode(config.ThemeMode);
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
        finally
        {
            _reloading = false;
        }
    }

    private void TryCreateWindow(WidgetConfig cfg, string themeMode, DesktopMetrics metrics,
        DesktopProbe.DesktopLayerSnapshot snap, uint dpi)
    {
        IWidgetComponent? external = null;
        try
        {
            if (!cfg.IsFolder)
            {
                if (_registry == null)
                {
                    WriteLog($"create-fail {cfg.Id}: widget registry missing kind={cfg.Kind}");
                    return;
                }
                external = _registry.CreateInstance(cfg, WriteLog, OnWidgetEffect);
                if (external == null)
                {
                    WriteLog($"create-fail {cfg.Id}: widget missing id={cfg.WidgetId}");
                    return;
                }
            }
            var args = new TrayArgs
            {
                Id = cfg.Id,
                Kind = cfg.Kind,
                External = external,
                FolderPath = cfg.FolderPath,
                Title = cfg.IsFolder
                    ? (string.IsNullOrWhiteSpace(cfg.DisplayName) ? FolderNameOf(cfg.FolderPath) : cfg.DisplayName)
                    : (string.IsNullOrWhiteSpace(cfg.DisplayName) ? external!.Descriptor.DisplayName : cfg.DisplayName),
                Columns = cfg.Columns,
                Rows = cfg.Rows,
                X = cfg.X,
                Y = cfg.Y,
                Metrics = metrics,
                Dpi = dpi,
                ThemeMode = themeMode,
            };
            var win = new TrayWindow(args);
            win.PositionCommitted += OnPositionCommitted;
            win.GeometryCommitted += OnGeometryCommitted;
            win.CloseRequested += OnCloseRequested;
            win.ChangePathRequested += OnChangePathRequested;
            _windows[cfg.Id] = win;
            WriteLog($"create {cfg.Id} kind={cfg.Kind} folder={cfg.FolderPath} widgetId={cfg.WidgetId} cols={cfg.Columns} rows={cfg.Rows} pos={cfg.X},{cfg.Y} theme={themeMode}");
        }
        catch (Exception ex)
        {
            try { external?.Dispose(); } catch { }
            WriteLog($"create-fail {cfg.Id}: {ex}");
        }
    }

    private void RemoveWindow(string id)
    {
        if (!_windows.Remove(id, out var win)) return;
        var external = win.External;
        try { win.Dispose(); } catch (Exception ex) { WriteLog($"remove-fail {id}: {ex.Message}"); }
        WriteLog("remove " + id);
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

    private void OnWidgetEffect(WidgetEffect effect)
    {
        if (string.Equals(effect.Type, "pickFolder", StringComparison.OrdinalIgnoreCase))
        {
            ShowChangePathDialog(string.IsNullOrEmpty(effect.InstanceId) ? null : effect.InstanceId);
            return;
        }
        WriteLog($"widget-effect-unhandled: {effect.Type}");
    }

    private void ShowChangePathDialog(string? instanceId)
    {
        if (_disposed) return;
        if (_pathDialog != null)
        {
            _pathDialog.BringToFront();
            return;
        }
        try
        {
            var dlg = new PathDialog(PathDialogMode.ChangePath, instanceId, onSaved: null, onClosed: () =>
            {
                _pathDialog = null;
            });
            _pathDialog = dlg;
        }
        catch (Exception ex)
        {
            WriteLog("change-path-dialog-fail: " + ex.Message);
        }
    }

    private void OnChangePathRequested(string id) => ShowChangePathDialog(id);

    private void OnCloseRequested(string id)
    {
        try
        {
            var cfg = _store.Load();
            if (cfg.Widgets.RemoveAll(w => string.Equals(w.Id, id, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                SaveAppConfig(cfg);
                WriteLog($"close-tray {id}: removed from config");
            }
            RemoveWindow(id);
        }
        catch (Exception ex)
        {
            WriteLog("close-tray-fail: " + ex.Message);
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
            SaveAppConfig(cfg);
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
            SaveAppConfig(cfg);
            WriteLog($"geometry {id} -> pos={x},{y} {widget.Columns}x{widget.Rows}");
        }
        catch (Exception ex)
        {
            WriteLog("geometry-save: " + ex.Message);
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
        try { _reloadTimer?.Stop(); } catch { }
        try { _pathDialog?.Window.Close(); } catch { }
        try { _managerDialog?.Window.Close(); } catch { }
        foreach (var id in _windows.Keys.ToList()) RemoveWindow(id);
        try { _menuWindow?.Dispose(); _menuWindow = null; } catch { }
        try { _tray?.Dispose(); _tray = null; } catch { }
    }
}
