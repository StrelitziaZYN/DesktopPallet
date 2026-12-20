using System.Text.Json;

namespace DesktopPallet.Core;

public static class ConfigPaths
{
    public static string RootDirectory { get; } = ResolveRoot();

    public static string ConfigFile => Path.Combine(RootDirectory, "config.json");

    private static string ResolveRoot()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var target = Path.Combine(local, "DesktopPallet");
        // 从旧名称 DeskWidgets 平滑迁移一次配置（不移动旧目录，仅复制配置）
        try
        {
            var legacy = Path.Combine(local, "DeskWidgets");
            if (!Directory.Exists(target) && Directory.Exists(legacy))
            {
                Directory.CreateDirectory(target);
                var oldConfig = Path.Combine(legacy, "config.json");
                if (File.Exists(oldConfig))
                {
                    File.Copy(oldConfig, Path.Combine(target, "config.json"), overwrite: false);
                }
            }
        }
        catch
        {
            // 迁移失败时使用全新目录
        }
        return target;
    }

    public static string EnsureRootDirectory()
    {
        Directory.CreateDirectory(RootDirectory);
        return RootDirectory;
    }
}

/// <summary>配置读写：唯一权威数据源是本机 config.json；写入采用临时文件 + 原子替换。</summary>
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
