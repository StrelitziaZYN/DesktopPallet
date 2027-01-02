using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DesktopPallet.Core.Widgets;

namespace DesktopPallet.Core;

/// <summary>主题包（图标包 / 背景包）公共常量与默认选择。</summary>
public static class ThemePacks
{
    public const string KindIcons = "icons";
    public const string KindBackground = "background";

    /// <summary>默认图标包：随发行附带的 Fluent UI 图标包。</summary>
    public const string DefaultIconPackId = "dp.fluent-ui-icons";
    /// <summary>默认背景包：随发行附带的 Fluent UI 背景包。</summary>
    public const string DefaultBackgroundPackId = "dp.fluent-ui-background";
    /// <summary>纯色明暗背景包 id（纯白 / 纯黑双变体，由明暗模式自动切换）。</summary>
    public const string PureColorBackgroundPackId = "dp.pure-color";

    public const int SchemaVersion = 1;

    public static readonly string[] Fits = { "cover", "contain", "stretch", "tile" };
    public static readonly string[] Aligns =
    {
        "center", "top-left", "top", "top-right", "left", "right", "bottom-left", "bottom", "bottom-right",
    };
}

/// <summary>背景包 manifest.background 渲染参数（语义见 docs/theme-spec-v1.md §5）。</summary>
public sealed class ThemeBackgroundSpec
{
    public string Asset { get; set; } = "";
    /// <summary>cover | contain | stretch | tile。</summary>
    public string Fit { get; set; } = "cover";
    /// <summary>center | top-left | top | top-right | left | right | bottom-left | bottom | bottom-right。</summary>
    public string Align { get; set; } = "center";
    /// <summary>背景图不透明度 0..1。</summary>
    public double Opacity { get; set; } = 1.0;
    /// <summary>遮罩强度 0..1（背景之上叠面板基底色）。</summary>
    public double Dim { get; set; } = 0.35;
    /// <summary>浅色变体资源（包内 基础名.light.ext 存在时由读取器填入；空串回退 asset）。只读派生，不参与清单序列化。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string LightAsset { get; set; } = "";
    /// <summary>深色变体资源（包内 基础名.dark.ext 存在时由读取器填入；空串回退 asset）。只读派生，不参与清单序列化。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string DarkAsset { get; set; } = "";
}

/// <summary>主题包 zip 内 manifest.json 的结构（图标包与背景包共用，kind 声明用途）。</summary>
public sealed class ThemePackManifest
{
    public int SchemaVersion { get; set; } = 1;
    public string Kind { get; set; } = "";
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "1.0.0";
    public string Description { get; set; } = "";
    public string Author { get; set; } = "";
    /// <summary>图标包：别名 → 包内资源（assets/...）。</summary>
    public Dictionary<string, string>? Icons { get; set; }
    /// <summary>背景包：背景渲染参数。</summary>
    public ThemeBackgroundSpec? Background { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(ThemePackManifest))]
internal partial class ThemePackJsonContext : JsonSerializerContext
{
}

/// <summary>主题包 zip 的读取与形式校验（独立于组件包 WidgetPackageReader，不复用组件 lint 规则）。</summary>
public static class ThemePackReader
{
    public const string ManifestEntry = "manifest.json";
    public const int MaxManifestBytes = 256 * 1024;

    private static readonly Regex IdPattern = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.Compiled);
    private static readonly Regex VersionPattern = new(@"^\d+\.\d+(\.\d+)?([-+][0-9A-Za-z.-]+)?$", RegexOptions.Compiled);

    /// <summary>
    /// 读取并校验主题包 zip：expectedKind 必须与 manifest.kind 一致（icons / background）。
    /// 校验通过返回 true 并输出规范化后的清单（资源路径已校验为 assets/... 且包内存在）。
    /// </summary>
    public static bool TryRead(string zipPath, string expectedKind, out ThemePackManifest manifest, out string error)
    {
        manifest = new ThemePackManifest();
        error = "";
        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
        {
            error = "zip 不存在";
            return false;
        }
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
            long totalBytes = 0;
            int fileCount = 0;
            foreach (var e in zip.Entries)
            {
                string name = e.FullName.Replace('\\', '/');
                if (name.EndsWith('/')) continue;
                if (name.Contains("..", StringComparison.Ordinal) && !name.StartsWith("assets/", StringComparison.Ordinal))
                {
                    error = $"非法条目路径：{name}";
                    return false;
                }
                if (name.StartsWith("assets/", StringComparison.Ordinal))
                {
                    fileCount++;
                    totalBytes += e.Length;
                    if (fileCount > WidgetAssetLimits.MaxFiles)
                    {
                        error = $"资源文件数超过上限 {WidgetAssetLimits.MaxFiles}";
                        return false;
                    }
                    if (e.Length > WidgetAssetLimits.MaxFileBytes)
                    {
                        error = $"单个资源超过上限：{name}";
                        return false;
                    }
                }
                else if (name != ManifestEntry
                         && (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                             || name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                             || name.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)
                             || name.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                             || name.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)
                             || name.EndsWith(".js", StringComparison.OrdinalIgnoreCase)))
                {
                    error = $"包内不允许可执行/脚本条目：{name}";
                    return false;
                }
                entries[name] = e;
            }
            if (totalBytes > WidgetAssetLimits.MaxTotalBytes)
            {
                error = "包内资源总量超过配额";
                return false;
            }
            if (!entries.TryGetValue(ManifestEntry, out var manifestEntry))
            {
                error = "缺少 manifest.json";
                return false;
            }
            if (manifestEntry.Length > MaxManifestBytes)
            {
                error = "manifest.json 过大";
                return false;
            }
            ThemePackManifest? m;
            using (var ms = new MemoryStream())
            {
                using (var s = manifestEntry.Open()) s.CopyTo(ms);
                m = JsonSerializer.Deserialize(ms.ToArray(), ThemePackJsonContext.Default.ThemePackManifest);
            }
            if (m == null)
            {
                error = "manifest.json 无法解析";
                return false;
            }
            if (!Validate(m, expectedKind, entries, out error)) return false;
            manifest = m;
            return true;
        }
        catch (Exception ex)
        {
            error = "读取失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>在包条目中查找 asset 的明暗变体（基础名.light.ext / 基础名.dark.ext）；不存在返回空串。</summary>
    private static string FindVariantEntry(Dictionary<string, ZipArchiveEntry> entries, string asset, string suffix)
    {
        int dot = asset.LastIndexOf('.');
        if (dot <= 0) return "";
        string candidate = asset[..dot] + suffix + asset[dot..];
        return entries.ContainsKey(candidate) ? candidate : "";
    }

    private static bool Validate(ThemePackManifest m, string expectedKind, Dictionary<string, ZipArchiveEntry> entries, out string error)
    {
        error = "";
        if (m.SchemaVersion != ThemePacks.SchemaVersion)
        {
            error = $"schemaVersion 必须为 {ThemePacks.SchemaVersion}";
            return false;
        }
        if (!string.Equals(m.Kind, expectedKind, StringComparison.Ordinal))
        {
            error = $"kind={m.Kind} 与所在目录用途 {expectedKind} 不一致";
            return false;
        }
        if (string.IsNullOrEmpty(m.Id) || !IdPattern.IsMatch(m.Id))
        {
            error = "id 非法";
            return false;
        }
        if (string.IsNullOrWhiteSpace(m.Name))
        {
            error = "name 不能为空";
            return false;
        }
        if (string.IsNullOrEmpty(m.Version) || !VersionPattern.IsMatch(m.Version))
        {
            error = "version 非法（需 x.y.z）";
            return false;
        }

        if (expectedKind == ThemePacks.KindIcons)
        {
            if (m.Icons == null || m.Icons.Count == 0)
            {
                error = "icons 图标别名表不能为空";
                return false;
            }
            var normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in m.Icons)
            {
                string alias = (kv.Key ?? "").Trim();
                if (!WidgetIconRef.IsValid(alias))
                {
                    error = $"图标别名非法：{kv.Key}";
                    return false;
                }
                if (!WidgetAssetRef.TryNormalize(kv.Value, out string asset, out string reason))
                {
                    error = $"图标资源路径非法（{alias}）：{reason}";
                    return false;
                }
                if (!entries.ContainsKey(asset))
                {
                    error = $"图标资源不存在（{alias}）：{asset}";
                    return false;
                }
                normalized[alias] = asset;
            }
            m.Icons = normalized;
            m.Background = null;
            return true;
        }

        if (m.Background == null)
        {
            error = "缺少 background 参数";
            return false;
        }
        var bg = m.Background;
        if (!WidgetAssetRef.TryNormalize(bg.Asset, out string bgAsset, out string bgReason))
        {
            error = $"background.asset 非法：{bgReason}";
            return false;
        }
        if (!entries.ContainsKey(bgAsset))
        {
            error = $"background.asset 不存在：{bgAsset}";
            return false;
        }
        // 背景包按明暗切换的可选变体：asset 约定为 基础名.ext，浅色变体 = 基础名.light.ext、深色变体 = 基础名.dark.ext
        // （与 PackageAssetStore.ResolveVariant 的命名约定一致）；包内存在时随清单返回，缺失则回退基础 asset。
        bg.LightAsset = FindVariantEntry(entries, bgAsset, ".light");
        bg.DarkAsset = FindVariantEntry(entries, bgAsset, ".dark");
        bg.Asset = bgAsset;
        bg.Fit = string.IsNullOrWhiteSpace(bg.Fit) ? "cover" : bg.Fit.Trim().ToLowerInvariant();
        if (Array.IndexOf(ThemePacks.Fits, bg.Fit) < 0)
        {
            error = $"background.fit 非法：{bg.Fit}";
            return false;
        }
        bg.Align = string.IsNullOrWhiteSpace(bg.Align) ? "center" : bg.Align.Trim().ToLowerInvariant();
        if (Array.IndexOf(ThemePacks.Aligns, bg.Align) < 0)
        {
            error = $"background.align 非法：{bg.Align}";
            return false;
        }
        if (!double.IsFinite(bg.Opacity) || bg.Opacity < 0 || bg.Opacity > 1)
        {
            error = "background.opacity 必须在 [0,1]";
            return false;
        }
        if (!double.IsFinite(bg.Dim) || bg.Dim < 0 || bg.Dim > 1)
        {
            error = "background.dim 必须在 [0,1]";
            return false;
        }
        m.Icons = null;
        return true;
    }
}
