using System.Diagnostics;
using System.Text;
using DeskWidgets.Core;
using DeskWidgets.Host.Interop;
using DeskWidgets.Host.Native;
using DeskWidgets.Host.Probe;

namespace DeskWidgets.Host.Widgets;

/// <summary>
/// 常驻宿主：配置驱动的托盘集合 + 单托盘（任务栏）图标 + 配置热同步。
/// 任务栏菜单仅四项：创建托盘（弹出 Run 风格对话框）、开机启动、主题（深色/浅色/跟随系统）、退出；
/// 托盘内设置（路径/透明度/尺寸/关闭/拖放）全部由托盘自身外延工具区与直接操作承担。
/// </summary>
internal sealed class ResidentHost : IDisposable
{
    private readonly ConfigStore _store = new();
    private readonly Stopwatch _processWatch;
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
    private bool _disposed;

    public ResidentHost(Stopwatch processWatch)
    {
        _processWatch = processWatch;
        try
        {
            _tray = new TrayIcon("Desktop Pallet");
            _tray.CreateTrayRequested += ShowCreateDialog;
            _tray.BootToggleRequested += OnBootToggleRequested;
            _tray.ThemeRequested += OnThemeRequested;
            _tray.ExitRequested += () => Win32.PostQuitMessage(0);
            _tray.ConfigChanged += Reload;
        }
        catch (Exception ex)
        {
            WriteLog("tray-init: " + ex.Message);
        }

        StartConfigWatcher();
        StartMetricsPoll();
        Reload();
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

    private void ShowCreateDialog()
    {
        try
        {
            DialogWindow.Open(DialogMode.CreateTray, null, quitOnDestroy: false, onSaved: OnDialogSaved);
        }
        catch (Exception ex)
        {
            WriteLog("create-dialog-fail: " + ex.Message);
        }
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
            Directory.CreateDirectory(ConfigPaths.RootDirectory);
            _configWatcher = new FileSystemWatcher(ConfigPaths.RootDirectory, "config.json")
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
            var (metrics, snap, dpi) = ResolveDesktop();

            var wanted = new List<WidgetConfig>();
            foreach (var w in config.Widgets)
            {
                if (!w.Visible) continue;
                if (string.IsNullOrWhiteSpace(w.FolderPath) || !Directory.Exists(w.FolderPath)) continue;
                wanted.Add(w);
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
                    bool structural = !existing.Matches(w.FolderPath, w.Columns, w.Rows);
                    bool metricsChanged = em.SnapToGrid != metrics.SnapToGrid
                        || em.IconSize != metrics.IconSize
                        || em.CellWidth != metrics.CellWidth
                        || em.CellHeight != metrics.CellHeight
                        || em.GridOriginX != metrics.GridOriginX
                        || em.GridOriginY != metrics.GridOriginY;
                    if (!structural && !metricsChanged)
                    {
                        if (Math.Abs(existing.Opacity - w.BackgroundOpacity) >= 0.0005)
                        {
                            WriteLog($"opacity {w.Id} {existing.Opacity:0.00} -> {w.BackgroundOpacity:0.00}");
                        }
                        existing.SetOpacity(w.BackgroundOpacity);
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
        finally
        {
            _reloading = false;
        }
    }

    private void TryCreateWindow(WidgetConfig cfg, string themeMode, DesktopMetrics metrics, DesktopProbe.DesktopLayerSnapshot snap, uint dpi)
    {
        try
        {
            var args = new WidgetArgs
            {
                Id = cfg.Id,
                FolderPath = cfg.FolderPath,
                Title = string.IsNullOrWhiteSpace(cfg.DisplayName) ? Path.GetFileName(cfg.FolderPath) : cfg.DisplayName,
                Columns = cfg.Columns,
                Rows = cfg.Rows,
                X = cfg.X,
                Y = cfg.Y,
                BackgroundOpacity = cfg.BackgroundOpacity,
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
            win.OpacityCommitted += OnOpacityCommitted;
            win.CloseRequested += OnCloseRequested;
            win.ChangePathRequested += OnChangePathRequested;
            _windows[cfg.Id] = win;
            WriteLog($"create {cfg.Id} folder={cfg.FolderPath} cols={args.Columns} rows={args.Rows} pos={args.X},{args.Y} opacity={cfg.BackgroundOpacity:0.00} theme={themeMode}");
        }
        catch (Exception ex)
        {
            WriteLog($"create-fail {cfg.Id}: {ex.Message}");
        }
    }

    private void RemoveWindow(string id)
    {
        if (!_windows.Remove(id, out var win)) return;
        try
        {
            win.Dispose();
        }
        catch (Exception ex)
        {
            WriteLog($"remove-fail {id}: {ex.Message}");
        }
        WriteLog("remove " + id);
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

    private void OnOpacityCommitted(string id, double opacity)
    {
        try
        {
            opacity = Math.Clamp(opacity, WidgetLimits.MinBackgroundOpacity, WidgetLimits.MaxBackgroundOpacity);
            var cfg = _store.Load();
            var widget = cfg.Widgets.FirstOrDefault(w => string.Equals(w.Id, id, StringComparison.OrdinalIgnoreCase));
            if (widget == null) return;
            if (Math.Abs(widget.BackgroundOpacity - opacity) < 0.0005) return;
            widget.BackgroundOpacity = opacity;
            _store.Save(cfg);
            WriteLog($"opacity-save {id} -> {opacity:0.00}");
        }
        catch (Exception ex)
        {
            WriteLog("opacity-save-fail: " + ex.Message);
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
            File.AppendAllText(Path.Combine(ConfigPaths.RootDirectory, "host.log"),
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
