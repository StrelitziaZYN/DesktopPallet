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
/// 便携式配置路径：所有 config（Core/Host 的 config.json 与各组件实例配置）都位于程序目录下的 config 文件夹：
///   &lt;exeDir&gt;\config\config.json
///   &lt;exeDir&gt;\config\widgets\&lt;widgetId&gt;\&lt;instanceId&gt;.json
/// 组件包仍在 &lt;exeDir&gt;\widgets\，运行日志为 &lt;exeDir&gt;\host.log；DESKTOPPALLET_HOME 可覆盖根目录。
/// 首次启动自动生成并迁移旧布局（&lt;exeDir&gt;\config.json、&lt;exeDir&gt;\widgets\config、旧 LocalAppData）；
/// 程序目录不可写时直接报错，不做回退。
/// </summary>
public static class ConfigPaths
{
    public const string HomeEnvVar = "DESKTOPPALLET_HOME";
    private const string ConfigDirName = "config";
    private const string WidgetsDirName = "widgets";

    private static readonly object Gate = new();
    private static bool _initialized;

    /// <summary>可执行文件所在目录。</summary>
    public static string AppDirectory { get; } = ResolveAppDirectory();

    /// <summary>配置根目录：DESKTOPPALLET_HOME 或程序目录。</summary>
    public static string RootDirectory { get; } = ResolveRoot();

    /// <summary>配置文件夹：&lt;RootDirectory&gt;\config（所有 config 文件的唯一位置）。</summary>
    public static string ConfigDirectory => Path.Combine(RootDirectory, ConfigDirName);

    public static string ConfigFile => Path.Combine(ConfigDirectory, "config.json");

    /// <summary>组件包目录：&lt;RootDirectory&gt;\widgets（*.zip 与开发目录）。</summary>
    public static string WidgetsDirectory => Path.Combine(RootDirectory, WidgetsDirName);

    /// <summary>Widget 实例配置根：&lt;RootDirectory&gt;\config\widgets\&lt;widgetId&gt;\&lt;instanceId&gt;.json。</summary>
    public static string WidgetConfigRoot => Path.Combine(ConfigDirectory, WidgetsDirName);

    public static string WidgetConfigDirectory(string widgetId) =>
        Path.Combine(WidgetConfigRoot, SafeDirName(widgetId));

    public static string WidgetConfigFile(string widgetId, string instanceId) =>
        Path.Combine(WidgetConfigDirectory(widgetId), SafeDirName(instanceId) + ".json");

    /// <summary>
    /// 清理某插件（按 widgetId）的全部运行时痕迹：实例配置 config/widgets/&lt;id&gt;/、
    /// 数据 widget-data/&lt;id&gt;/、缓存 widget-cache/&lt;id&gt;/、provider 缓存 providers/&lt;id&gt;/。
    /// 不触碰 plugins 存根与任何 .zip 包（发布包由用户自行保管）。
    /// </summary>
    public static void PurgeWidgetArtifacts(string widgetId)
    {
        if (string.IsNullOrWhiteSpace(widgetId)) return;
        string safe = SafeDirName(widgetId);
        string[] dirs =
        {
            Path.Combine(ConfigDirectory, "widgets", safe),
            Path.Combine(RootDirectory, "widget-data", safe),
            Path.Combine(RootDirectory, "widget-cache", safe),
            Path.Combine(RootDirectory, "providers", safe),
        };
        foreach (var dir in dirs)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch { /* 清理失败不影响卸载主流程 */ }
        }
    }

    /// <summary>
    /// 运行日志：&lt;RootDirectory&gt;\host.log（日志不是 config，保留在根目录）。
    /// 发布版默认不写日志：仅当环境变量 DESKTOPPALLET_LOG=1 或存在 &lt;RootDirectory&gt;\host.log.debug 标记时启用。
    /// </summary>
    public static string HostLogFile => Path.Combine(RootDirectory, "host.log");

    /// <summary>运行日志开关：默认关闭（发布版不产生 host.log）；需排查时设环境变量 DESKTOPPALLET_LOG=1。</summary>
    public static bool HostLogEnabled =>
        string.Equals(Environment.GetEnvironmentVariable("DESKTOPPALLET_LOG"), "1", StringComparison.Ordinal)
        || string.Equals(Environment.GetEnvironmentVariable("DESKTOPPALLET_LOG"), "true", StringComparison.OrdinalIgnoreCase);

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
    /// 入口处调用：探测程序目录可写 → 建 config / config\widgets / widgets → 迁移旧布局 →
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
                Directory.CreateDirectory(WidgetsDirectory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new ConfigAccessException(RootDirectory,
                    $"无法在程序目录创建 config 文件夹：{ConfigDirectory}\n{ex.Message}", ex);
            }

            try
            {
                // 旧布局（<exeDir>\config.json、<exeDir>\widgets\config）先归位到 config 文件夹，
                // 再迁移旧 LocalAppData 的 config.json，最后补齐默认配置。
                MigrateInPlaceLayout();
                Directory.CreateDirectory(WidgetConfigRoot);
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
    /// 把旧版放在程序目录根层的配置搬进 config 文件夹（只迁移一次）：
    ///   &lt;exeDir&gt;\config.json            → &lt;exeDir&gt;\config\config.json
    ///   &lt;exeDir&gt;\widgets\config\...     → &lt;exeDir&gt;\config\widgets\...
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

            string legacyWidgetCfg = Path.Combine(WidgetsDirectory, "config");
            if (Directory.Exists(legacyWidgetCfg))
            {
                if (!Directory.Exists(WidgetConfigRoot))
                {
                    Directory.Move(legacyWidgetCfg, WidgetConfigRoot);
                }
                else
                {
                    MergeDirectory(legacyWidgetCfg, WidgetConfigRoot);
                    TryDeleteEmptyTree(legacyWidgetCfg);
                }
                AppendLog("widget-config-moved-to-config-dir");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppendLog("config-move-fail: " + ex.Message);
        }
    }

    /// <summary>把 source 下缺失的文件移动到 target（target 已有同名文件时保留 target，删除 source 旧文件避免双份）。</summary>
    private static void MergeDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            string dest = Path.Combine(target, Path.GetFileName(file));
            if (!File.Exists(dest)) File.Move(file, dest);
            else File.Delete(file);
        }
        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            string dest = Path.Combine(target, Path.GetFileName(dir));
            if (!Directory.Exists(dest)) Directory.Move(dir, dest);
            else MergeDirectory(dir, dest);
        }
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
