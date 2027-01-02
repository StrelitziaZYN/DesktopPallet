using System.Text;
using System.Text.Json;

namespace DesktopPallet.Core;

/// <summary>程序目录不可写 / 配置无法落盘时抛出；入口处捕获后提示用户并退出（不做静默回退）。</summary>
public sealed class ConfigAccessException : Exception
{
    public string Directory { get; }

    public ConfigAccessException(string directory, string message, Exception? inner = null)
        : base(message, inner)
    {
        Directory = directory;
    }
}

/// <summary>
/// 便携式目录布局（三分类）：
///   &lt;RootDirectory&gt;\widget\packages\     组件包（*.zip 与开发目录）
///   &lt;RootDirectory&gt;\widget\providers\    provider-host.exe 与 native provider 解包目录
///   &lt;RootDirectory&gt;\config\              主配置、实例设置与组件持久化数据/缓存
///     ├─ config.json
///     ├─ widgets\&lt;widgetId&gt;\&lt;instanceId&gt;.json
///     ├─ widget-data\
///     └─ widget-cache\
/// 运行日志为 &lt;RootDirectory&gt;\host.log；DESKTOPPALLET_HOME 可覆盖根目录。
/// 首次启动自动迁移旧布局（根目录/config.json、widgets/、providers/、provider-host.exe、widget-data/、
/// widget-cache/ 以及 providers/&lt;id&gt;/ 下的历史配置与数据副本）；程序目录不可写时直接报错，不做回退。
/// </summary>
public static class ConfigPaths
{
    public const string HomeEnvVar = "DESKTOPPALLET_HOME";
    private const string ConfigDirName = "config";
    private const string WidgetDirName = "widget";
    private const string PackagesDirName = "packages";
    private const string ProvidersDirName = "providers";
    private const string ThemeDirName = "theme";
    private const string ThemeIconsDirName = "icons";
    private const string ThemeBackgroundsDirName = "backgrounds";
    private const string BuiltinDirName = "builtin";
    private const string BuiltinIconsId = "dp.chrome-icons";
    private const string WidgetsDirName = "widgets";
    private const string WidgetDataDirName = "widget-data";
    private const string WidgetCacheDirName = "widget-cache";
    private const string ProviderHostExeName = "provider-host.exe";
    private const string OldProvidersDirName = "providers";

    private static readonly object Gate = new();
    private static bool _initialized;

    /// <summary>可执行文件所在目录。</summary>
    public static string AppDirectory { get; } = ResolveAppDirectory();

    /// <summary>配置根目录：DESKTOPPALLET_HOME 或程序目录。</summary>
    public static string RootDirectory { get; } = ResolveRoot();

    /// <summary>配置文件夹：&lt;RootDirectory&gt;\config（所有持久化设置与数据的唯一位置）。</summary>
    public static string ConfigDirectory => Path.Combine(RootDirectory, ConfigDirName);

    public static string ConfigFile => Path.Combine(ConfigDirectory, "config.json");

    /// <summary>Widget 功能根目录：&lt;RootDirectory&gt;\widget（组件包与 provider 全部在内）。</summary>
    public static string WidgetDirectory => Path.Combine(RootDirectory, WidgetDirName);

    /// <summary>组件包目录：&lt;RootDirectory&gt;\widget\packages（*.zip 与开发目录）。</summary>
    public static string WidgetPackagesDirectory => Path.Combine(WidgetDirectory, PackagesDirName);

    /// <summary>主题素材根目录：&lt;RootDirectory&gt;\theme（与 widget 同级；图标包与背景包全部在内）。</summary>
    public static string ThemeDirectory => Path.Combine(RootDirectory, ThemeDirName);

    /// <summary>图标包目录：&lt;RootDirectory&gt;\theme\icons（*.zip，manifest.kind = icons）。</summary>
    public static string ThemeIconsDirectory => Path.Combine(ThemeDirectory, ThemeIconsDirName);

    /// <summary>背景包目录：&lt;RootDirectory&gt;\theme\backgrounds（*.zip，manifest.kind = background）。</summary>
    public static string ThemeBackgroundsDirectory => Path.Combine(ThemeDirectory, ThemeBackgroundsDirName);

    /// <summary>内置组件目录：&lt;RootDirectory&gt;\widget\builtin（随发行部署、只读，不作为可管理组件扫描）。</summary>
    public static string WidgetBuiltinDirectory => Path.Combine(WidgetDirectory, BuiltinDirName);

    /// <summary>内置图标包目录：&lt;RootDirectory&gt;\widget\builtin\dp.chrome-icons。</summary>
    public static string BuiltinIconsDirectory => Path.Combine(WidgetBuiltinDirectory, BuiltinIconsId);

    /// <summary>provider 目录：&lt;RootDirectory&gt;\widget\providers（共享底座与 native provider 解包目录）。</summary>
    public static string WidgetProvidersDirectory => Path.Combine(WidgetDirectory, ProvidersDirName);

    /// <summary>共享底座 provider-host.exe：&lt;RootDirectory&gt;\widget\providers\provider-host.exe。</summary>
    public static string ProviderHostFile => Path.Combine(WidgetProvidersDirectory, ProviderHostExeName);

    /// <summary>Widget 实例配置根：&lt;RootDirectory&gt;\config\widgets\&lt;widgetId&gt;\&lt;instanceId&gt;.json。</summary>
    public static string WidgetConfigRoot => Path.Combine(ConfigDirectory, WidgetsDirName);

    /// <summary>Widget 持久化数据根：&lt;RootDirectory&gt;\config\widget-data。</summary>
    public static string WidgetDataDirectory => Path.Combine(ConfigDirectory, WidgetDataDirName);

    /// <summary>Widget 缓存根：&lt;RootDirectory&gt;\config\widget-cache。</summary>
    public static string WidgetCacheDirectory => Path.Combine(ConfigDirectory, WidgetCacheDirName);

    /// <summary>旧组件包目录（仅用于一次性迁移旧布局）。</summary>
    public static string LegacyWidgetsDirectory => Path.Combine(RootDirectory, WidgetsDirName);

    /// <summary>旧 provider 解包目录（仅用于一次性迁移旧布局）。</summary>
    public static string LegacyProvidersDirectory => Path.Combine(RootDirectory, OldProvidersDirName);

    public static string WidgetConfigDirectory(string widgetId) =>
        Path.Combine(WidgetConfigRoot, SafeDirName(widgetId));

    public static string WidgetConfigFile(string widgetId, string instanceId) =>
        Path.Combine(WidgetConfigDirectory(widgetId), SafeDirName(instanceId) + ".json");

    /// <summary>
    /// 运行日志：&lt;RootDirectory&gt;\host.log（日志不是 config，保留在根目录）。
    /// 发布版默认不写日志：仅当环境变量 DESKTOPPALLET_LOG=1 或存在 &lt;RootDirectory&gt;\host.log.debug 标记时启用。
    /// </summary>
    public static string HostLogFile => Path.Combine(RootDirectory, "host.log");

    /// <summary>运行日志开关：默认关闭（发布版不产生 host.log）。
    /// 启动时可由环境变量 DESKTOPPALLET_LOG=1 或 &lt;RootDirectory&gt;\host.log.debug 标记开启；
    /// 运行期由任务栏右键菜单「调试日志」即时切换，状态持久化到 host.log.debug 标记。</summary>
    private static int _hostLogEnabled = ResolveHostLogEnabled() ? 1 : 0;

    public static bool HostLogEnabled => Volatile.Read(ref _hostLogEnabled) != 0;

    private static bool ResolveHostLogEnabled()
    {
        var env = Environment.GetEnvironmentVariable("DESKTOPPALLET_LOG");
        if (string.Equals(env, "1", StringComparison.Ordinal)
            || string.Equals(env, "true", StringComparison.OrdinalIgnoreCase)) return true;
        try { return File.Exists(Path.Combine(RootDirectory, "host.log.debug")); }
        catch { return false; }
    }

    /// <summary>运行期切换调试日志并持久化标记，返回切换后的状态。</summary>
    public static bool SetHostLogEnabled(bool enabled)
    {
        try
        {
            string marker = Path.Combine(RootDirectory, "host.log.debug");
            if (enabled) File.WriteAllText(marker, "");
            else if (File.Exists(marker)) File.Delete(marker);
        }
        catch
        {
            // 标记写入失败不影响内存开关
        }
        Volatile.Write(ref _hostLogEnabled, enabled ? 1 : 0);
        return enabled;
    }

    private static string ResolveAppDirectory()
    {
        var self = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(self))
        {
            try
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(self));
                if (!string.IsNullOrWhiteSpace(dir)) return dir;
            }
            catch
            {
                // 取不到进程路径时退回 AppContext.BaseDirectory
            }
        }
        return AppContext.BaseDirectory;
    }

    private static string ResolveRoot()
    {
        var over = Environment.GetEnvironmentVariable(HomeEnvVar);
        if (!string.IsNullOrWhiteSpace(over))
        {
            try { return Path.GetFullPath(over.Trim()); }
            catch
            {
                // 覆盖路径非法时使用程序目录
            }
        }
        return AppDirectory;
    }

    /// <summary>
    /// 入口处调用：探测程序目录可写 → 建 config / widget\packages / widget\providers → 迁移旧布局 →
    /// 缺失则生成默认 config.json。不可写时抛出 <see cref="ConfigAccessException"/>。
    /// </summary>
    public static void EnsureInitialized()
    {
        lock (Gate)
        {
            if (_initialized) return;

            EnsureWritableDirectory(RootDirectory);
            try
            {
                Directory.CreateDirectory(ConfigDirectory);
                Directory.CreateDirectory(WidgetPackagesDirectory);
                Directory.CreateDirectory(WidgetProvidersDirectory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new ConfigAccessException(RootDirectory,
                    $"无法在程序目录创建 config / widget 文件夹：{RootDirectory}\n{ex.Message}", ex);
            }

            try
            {
                // 旧布局（根目录 config.json、widgets/、providers/、provider-host.exe、widget-data/）
                // 先归位到 config 与 widget 文件夹，再迁移旧 LocalAppData 的 config.json，最后补齐默认配置。
                MigrateInPlaceLayout();
                Directory.CreateDirectory(WidgetConfigRoot);
                Directory.CreateDirectory(WidgetDataDirectory);
                Directory.CreateDirectory(WidgetCacheDirectory);
                MigrateLegacyLayout();
                if (!File.Exists(ConfigFile))
                {
                    var json = JsonSerializer.Serialize(new AppConfig().Normalize(), CoreJsonContext.Default.AppConfig);
                    ConfigStore.WriteAtomic(ConfigFile, json);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new ConfigAccessException(RootDirectory,
                    $"无法写入配置文件：{ConfigFile}\n{ex.Message}", ex);
            }

            _initialized = true;
        }
    }

    /// <summary>
    /// 把旧布局一次性归位到新目录（幂等，源目录不存在即跳过）：
    ///   &lt;Root&gt;\config.json                    → &lt;Root&gt;\config\config.json
    ///   &lt;Root&gt;\widgets\*                       → &lt;Root&gt;\widget\packages\
    ///   &lt;Root&gt;\widgets\config\...              → &lt;Root&gt;\config\widgets\...
    ///   &lt;Root&gt;\provider-host.exe               → &lt;Root&gt;\widget\providers\
    ///   &lt;Root&gt;\providers\&lt;id&gt;\*             → &lt;Root&gt;\widget\providers\&lt;id&gt;\
    ///   &lt;Root&gt;\providers\&lt;id&gt;\config\widgets\ → &lt;Root&gt;\config\widgets\...
    ///   &lt;Root&gt;\providers\&lt;id&gt;\widget-data\  → &lt;Root&gt;\config\widget-data\
    ///   &lt;Root&gt;\widget-data\                    → &lt;Root&gt;\config\widget-data\
    ///   &lt;Root&gt;\widget-cache\                   → &lt;Root&gt;\config\widget-cache\
    /// </summary>
    private static void MigrateInPlaceLayout()
    {
        try
        {
            string legacyConfig = Path.Combine(RootDirectory, "config.json");
            if (File.Exists(legacyConfig))
            {
                if (!File.Exists(ConfigFile))
                {
                    File.Move(legacyConfig, ConfigFile);
                }
                else
                {
                    ArchiveLegacyFile(legacyConfig, ".migrated-root");
                }
                AppendLog("config-moved-to-config-dir");
            }

            string legacyWidgetCfg = Path.Combine(LegacyWidgetsDirectory, "config");
            MoveOrMergeDirectory(legacyWidgetCfg, WidgetConfigRoot);
            if (Directory.Exists(legacyWidgetCfg)) AppendLog("widget-config-moved-to-config-dir");

            // 组件包归位到 widget\packages（跳过已迁移的 config 子目录）
            MoveOrMergeDirectory(LegacyWidgetsDirectory, WidgetPackagesDirectory, "config");
            TryDeleteEmptyTree(LegacyWidgetsDirectory);

            string legacyProviderHost = Path.Combine(RootDirectory, ProviderHostExeName);
            if (File.Exists(legacyProviderHost))
            {
                string targetHost = ProviderHostFile;
                if (!File.Exists(targetHost)) File.Move(legacyProviderHost, targetHost);
                else File.Delete(legacyProviderHost);
                AppendLog("provider-host-moved-to-widget-providers");
            }

            if (Directory.Exists(LegacyProvidersDirectory))
            {
                foreach (var dir in Directory.EnumerateDirectories(LegacyProvidersDirectory))
                {
                    string id = Path.GetFileName(dir);
                    // 历史残留：provider 工作目录下误写的配置与数据副本，合并到 config（保留现有权威文件）
                    MoveOrMergeDirectory(Path.Combine(dir, "config", "widgets"), WidgetConfigRoot);
                    MoveOrMergeDirectory(Path.Combine(dir, "widget-data"), WidgetDataDirectory);
                    // native provider 解包文件归位到 widget\providers\<id>\
                    MoveOrMergeDirectory(dir, Path.Combine(WidgetProvidersDirectory, SafeDirName(id)),
                        "config", "widget-data");
                    TryDeleteEmptyTree(dir);
                }
                TryDeleteEmptyTree(LegacyProvidersDirectory);
            }

            MoveOrMergeDirectory(Path.Combine(RootDirectory, WidgetDataDirName), WidgetDataDirectory);
            MoveOrMergeDirectory(Path.Combine(RootDirectory, WidgetCacheDirName), WidgetCacheDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppendLog("config-move-fail: " + ex.Message);
        }
    }

    /// <summary>把 source 下缺失的文件移动到 target（target 已有同名文件时保留 target，删除 source 旧副本避免双份）。</summary>
    private static void MoveOrMergeDirectory(string source, string target, params string[] skipNames)
    {
        if (!Directory.Exists(source)) return;
        bool created = false;
        foreach (var file in Directory.EnumerateFiles(source))
        {
            if (!created) { Directory.CreateDirectory(target); created = true; }
            string dest = Path.Combine(target, Path.GetFileName(file));
            if (!File.Exists(dest)) File.Move(file, dest);
            else File.Delete(file);
        }
        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            string name = Path.GetFileName(dir);
            if (skipNames.Any(s => string.Equals(s, name, StringComparison.OrdinalIgnoreCase))) continue;
            if (!created) { Directory.CreateDirectory(target); created = true; }
            string dest = Path.Combine(target, name);
            if (!Directory.Exists(dest)) Directory.Move(dir, dest);
            else MoveOrMergeDirectory(dir, dest);
        }
        TryDeleteEmptyTree(source);
    }

    private static void TryDeleteEmptyTree(string dir)
    {
        try
        {
            foreach (var sub in Directory.EnumerateDirectories(dir)) TryDeleteEmptyTree(sub);
            if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
        catch
        {
            // 清理失败不影响主流程
        }
    }

    private static void AppendLog(string message)
    {
        if (!HostLogEnabled) return;
        try
        {
            Directory.CreateDirectory(RootDirectory);
            File.AppendAllText(HostLogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
            // 日志失败不影响迁移
        }
    }

    private static void EnsureWritableDirectory(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            string probe = Path.Combine(dir, ".dp-write-probe-" + Environment.ProcessId);
            File.WriteAllText(probe, "probe");
            File.Delete(probe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ConfigAccessException(dir,
                $"程序目录不可写：{dir}\n\nDesktopPallet 需要在程序所在目录保存配置、组件数据与日志。" +
                $"请将程序移动到可写目录（例如 D:\\Tools\\DesktopPallet）后重新运行，或调整该目录权限。\n\n{ex.Message}", ex);
        }
    }

    /// <summary>
    /// 把旧版 %LocalAppData%\DesktopPallet（及更早的 DeskWidgets）中的 config.json
    /// 复制到程序目录 config 文件夹，并把旧文件改名为 *.migrated-localappdata 留底（只迁移一次）。
    /// </summary>
    private static void MigrateLegacyLayout()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local)) return;
        string rootFull;
        try { rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(RootDirectory)); }
        catch { return; }

        string[] legacyDirs =
        {
            Path.Combine(local, "DesktopPallet"),
            Path.Combine(local, "DeskWidgets"),
        };

        foreach (var dir in legacyDirs)
        {
            string dirFull;
            try { dirFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)); }
            catch { continue; }
            if (string.Equals(dirFull, rootFull, StringComparison.OrdinalIgnoreCase)) continue;
            if (!Directory.Exists(dir)) continue;

            bool copied = false;
            if (!File.Exists(ConfigFile))
            {
                var legacyConfig = Path.Combine(dir, "config.json");
                if (File.Exists(legacyConfig))
                {
                    File.Copy(legacyConfig, ConfigFile, overwrite: false);
                    ArchiveLegacyFile(legacyConfig, ".migrated-localappdata");
                    copied = true;
                }
            }
            if (copied)
            {
                AppendLog($"config-migrated from {dir}");
            }
        }
    }

    private static void ArchiveLegacyFile(string path, string suffix = ".migrated-localappdata")
    {
        try
        {
            var archived = path + suffix;
            if (File.Exists(archived))
            {
                // 已有留底时避免旧文件被再次读取：改名带时间戳
                archived = path + $"{suffix}-{DateTime.Now:yyyyMMddHHmmss}";
            }
            File.Move(path, archived);
        }
        catch
        {
            // 改名失败时尽量删除旧文件，防止双份配置被同时读取
            try { File.Delete(path); } catch { }
        }
    }

    /// <summary>文件名安全化：只保留字母/数字/./-/_，其余替换为下划线。</summary>
    public static string SafeDirName(string? name)
    {
        var src = (name ?? "").Trim();
        if (src.Length == 0) return "_";
        var sb = new StringBuilder(src.Length);
        foreach (char ch in src)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch == '.' || ch == '-' || ch == '_' ? ch : '_');
        }
        string result = sb.ToString().Trim('.', ' ');
        if (result.Length == 0) return "_";
        return result.Length > 120 ? result[..120] : result;
    }
}

/// <summary>配置读写：唯一权威数据源是 &lt;exeDir&gt;\config\config.json；写入采用临时文件 + 原子替换。</summary>
public sealed class ConfigStore
{
    private readonly string _path;

    public ConfigStore(string? path = null)
    {
        _path = path ?? ConfigPaths.ConfigFile;
    }

    public string Path => _path;

    public AppConfig Load()
    {
        try
        {
            if (!File.Exists(_path)) return new AppConfig();
            var json = File.ReadAllText(_path);
            var config = JsonSerializer.Deserialize(json, CoreJsonContext.Default.AppConfig) ?? new AppConfig();
            return config.Normalize();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new AppConfig();
        }
    }

    public void Save(AppConfig config)
    {
        config.Normalize();
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
        var json = JsonSerializer.Serialize(config, CoreJsonContext.Default.AppConfig);
        WriteAtomic(_path, json);
    }

    public static void WriteAtomic(string path, string content)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content);
        File.Move(tmp, path, overwrite: true);
    }
}

public sealed record DesktopFolderInfo(string Name, string FullPath);

public static class DesktopCatalog
{
    public static string DesktopDirectory => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

    /// <summary>列出桌面（含 OneDrive 重定向后的当前用户桌面）上的文件夹，名称自然升序。</summary>
    public static IReadOnlyList<DesktopFolderInfo> ListDesktopFolders()
    {
        var result = new List<DesktopFolderInfo>();
        var desktop = DesktopDirectory;
        if (!Directory.Exists(desktop)) return result;

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(desktop))
            {
                var info = new DirectoryInfo(dir);
                if (info.Attributes.HasFlag(FileAttributes.Hidden)) continue;
                result.Add(new DesktopFolderInfo(info.Name, info.FullName));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 忽略无法访问的桌面目录。
        }

        result.Sort((a, b) => FolderReader.NaturalCompare(a.Name, b.Name));
        return result;
    }

    public static string? FindDesktopFoldersForComparison(string path)
    {
        try
        {
            var desktop = DesktopDirectory;
            var full = System.IO.Path.GetFullPath(path);
            return full.StartsWith(desktop, StringComparison.OrdinalIgnoreCase) ? full : null;
        }
        catch
        {
            return null;
        }
    }
}
