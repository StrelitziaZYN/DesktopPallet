using System.IO.Compression;
using DesktopPallet.Core.Widgets;

namespace DesktopPallet.Host.Framework;

/// <summary>
/// 组件包只读资源存储（R1）：把 .zip 包或开发目录下的 assets/ 映射为统一资源根。
/// 宿主渲染器与 provider 都不直接接触文件系统路径；只按已规范化的包内相对路径（assets/...）取字节。
/// 不缓存解码结果（由渲染器位图缓存负责），只索引 zip 条目名并在需要时按条目读取。
/// </summary>
internal sealed class PackageAssetStore
{
    private readonly string _packagePath;
    private readonly string? _zipPath;
    private readonly string? _rootDir;
    private readonly HashSet<string> _entries = new(StringComparer.Ordinal);

    private PackageAssetStore(string packagePath, string id, string? zipPath, string? rootDir)
    {
        _packagePath = packagePath;
        Id = id;
        _zipPath = zipPath;
        _rootDir = rootDir;
        if (_zipPath != null)
        {
            try
            {
                using var zip = ZipFile.OpenRead(_zipPath);
                foreach (var e in zip.Entries)
                {
                    string name = e.FullName.Replace('\\', '/');
                    if (name.StartsWith(WidgetAssetRef.RootPrefix, StringComparison.Ordinal) && !name.EndsWith('/'))
                        _entries.Add(name);
                }
            }
            catch
            {
                // 损坏包在加载期已由读取/校验路径拒绝；这里保留空索引，运行时按资源缺失降级。
            }
        }
    }

    /// <summary>zip 包（.zip）作为资源源。</summary>
    public static PackageAssetStore ForZip(string zipPath, string id) => new(zipPath, id, zipPath, null);

    /// <summary>开发目录（含 manifest.json 与 assets/）作为资源源。</summary>
    public static PackageAssetStore ForDirectory(string dir, string id) => new(dir, id, null, dir);

    /// <summary>资源源标识（包 id；内置图标包为 dp.chrome-icons），用于位图缓存键前缀。</summary>
    public string Id { get; }
    public string PackagePath => _packagePath;
    public bool IsZip => _zipPath != null;

    public bool Exists(string normalizedAsset)
    {
        if (string.IsNullOrEmpty(normalizedAsset)) return false;
        if (_zipPath != null) return _entries.Contains(normalizedAsset);
        try
        {
            string full = Path.GetFullPath(Path.Combine(_rootDir!, normalizedAsset));
            return full.StartsWith(Path.GetFullPath(_rootDir!) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && File.Exists(full);
        }
        catch { return false; }
    }

    public byte[]? Read(string normalizedAsset)
    {
        if (!Exists(normalizedAsset)) return null;
        try
        {
            if (_zipPath != null)
            {
                using var fs = File.OpenRead(_zipPath);
                using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
                var entry = zip.GetEntry(normalizedAsset);
                if (entry == null) return null;
                using var s = entry.Open();
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                return ms.ToArray();
            }
            string full = Path.GetFullPath(Path.Combine(_rootDir!, normalizedAsset));
            return File.ReadAllBytes(full);
        }
        catch { return null; }
    }

    /// <summary>
    /// 解析资源变体：按 DPI（@2x / @3x）与主题（.dark / .light）依次尝试组合名，最后回退基础文件。
    /// 约定：name.dark@2x.ext（主题在前、倍率在后），缺失任一变体时逐级回退；基础文件也不存在时返回 null。
    /// </summary>
    public string? ResolveVariant(string normalizedAsset, double dpiScale, bool isLight)
    {
        if (!Exists(normalizedAsset)) return null;
        int dot = normalizedAsset.LastIndexOf('.');
        if (dot <= 0) return normalizedAsset;
        string stem = normalizedAsset[..dot];
        string ext = normalizedAsset[dot..];
        string theme = isLight ? ".light" : ".dark";
        var scales = new List<string>(2);
        if (dpiScale >= 2.5) scales.Add("@3x");
        if (dpiScale >= 1.5) scales.Add("@2x");
        foreach (var sc in scales)
        {
            string c = stem + theme + sc + ext;
            if (Exists(c)) return c;
        }
        string themeOnly = stem + theme + ext;
        if (Exists(themeOnly)) return themeOnly;
        foreach (var sc in scales)
        {
            string c = stem + sc + ext;
            if (Exists(c)) return c;
        }
        return normalizedAsset;
    }
}
