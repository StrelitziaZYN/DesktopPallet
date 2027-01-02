using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using DesktopPallet.Core;

namespace DesktopPallet.Core.Widgets;

/// <summary>
/// 组件包（.zip）的清单。包布局：
///   manifest.json    本清单（含 ui / settings / zones / texts 与 optional provider 声明）
///   assets/...       可选资源
///   provider 文件    provider.kind 非 declarative 时由 provider.file 指定的实现文件
/// </summary>
public sealed class WidgetPackageManifest
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Author { get; set; } = "";
    public string Version { get; set; } = "1.0.0";
    public string Kind { get; set; } = "generic";
    /// <summary>标题图标别名（规范图标集，见 WidgetLayoutSpec.AllowedIcons）。</summary>
    public string Icon { get; set; } = "";
    public int MinCoreAbi { get; set; } = WidgetAbi.Version;
    /// <summary>建议初始列数/行数/刷新间隔（与 dpw_describe 一致）。</summary>
    public int Columns { get; set; } = 3;
    public int Rows { get; set; } = 2;
    public int IntervalMs { get; set; } = 2000;
    // ---- 官方插件规范 v3（单一画面模型）----
    /// <summary>
    /// 静态基础帧（规范 v3.0）：与运行期 WidgetFrame 同型，宿主原样作为首帧；
    /// 自带 provider 的插件在 BuildFrame 中改写它。必填（--lint 与 --pack 均校验）。
    /// </summary>
    public WidgetFrame? Ui { get; set; }
    /// <summary>设置表单 schema：字段与校验规则由插件声明，界面由宿主统一渲染。</summary>
    public WidgetSettingsSchema? Settings { get; set; }
    /// <summary>声明式对话框（规范 v2.1）：格 + 元素双层语义，与托盘帧共用网格模型。</summary>
    public List<WidgetDialogSpec>? Dialogs { get; set; }
    /// <summary>默认使用的对话框 id（规范 v2.1，可选）；非空时须指向 dialogs[] 中已声明的 id。</summary>
    public string ShowDialogSpec { get; set; } = "";
    /// <summary>
    /// 声明式文案表（规范 v2.2 增量，可选）：插件自有文案、状态词、模板与应用显示名全部在此声明；
    /// 核心只保留结构化 key 与中性兜底，按 key 读取（{var} 占位符由宿主替换）。
    /// </summary>
    public Dictionary<string, string>? Texts { get; set; }

    /// <summary>
    /// 图标别名表（R1，可选）：别名 → 包内资源路径（assets/...）。
    /// 插件可声明自有图标别名，宿主按别名解析为包内图片；内置图标包也使用同一字段提供通用图标。
    /// </summary>
    public Dictionary<string, string>? Icons { get; set; }

    /// <summary>
    /// 自带 provider 声明（widget-evo / EV-20）：宿主不认识任何具体能力，
    /// 只按 kind 选择加载路径（declarative 进程内 / native|script 独立进程 + IPC 桥）。
    /// </summary>
    public WidgetProviderSpec? Provider { get; set; }

    /// <summary>
    /// 标签页分组声明（v3.2 增量，可选）：声明同一个值（如 "config"）的插件会被宿主识别为同一组设置页签，
    /// 由宿主的「设置」对话框以标签页形式并排展示，点击标签时才按需创建该插件的实例并加载其帧。
    /// 空串表示普通组件（不参与任何标签组）。
    /// </summary>
    public string Tab { get; set; } = "";
}

/// <summary>插件自带 provider 的声明（无审核、无能力位门控，仅做形式校验）。</summary>
public sealed class WidgetProviderSpec
{
    /// <summary>"declarative" | "native" | "module"；省略时按 declarative 处理（旧 manifest 兼容）。</summary>
    public string Kind { get; set; } = "declarative";
    /// <summary>包内实现文件相对路径（如 "provider.exe"）；非 declarative 时必填。</summary>
    public string File { get; set; } = "";
    /// <summary>
    /// 最低 provider-host 运行时版本（方案 A，只增不改、可省略）：provider-host 共享底座版本不足时明确报错，
    /// 不静默回落声明式；空串表示不约束。
    /// </summary>
    public string MinRuntimeVersion { get; set; } = "";
}

/// <summary>manifest 文案表读取助手：缺键时回退中性兜底，保证核心不内嵌插件专属文案。</summary>
public static class WidgetTexts
{
    public static string Text(this WidgetPackageManifest? m, string key, string fallback)
        => m?.Texts != null && m.Texts.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v)
            ? v : fallback;

    public static string Text(this WidgetPackageManifest? m, string key, string fallback,
        params (string Key, string Value)[] args)
    {
        string s = m.Text(key, fallback);
        for (int i = 0; i < args.Length; i++)
            s = s.Replace("{" + args[i].Key + "}", args[i].Value, StringComparison.Ordinal);
        return s;
    }
}

/// <summary>组件包的 JSON 源生成上下文（AOT 友好，无反射）。</summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(WidgetPackageManifest))]
public partial class PackageJsonContext : JsonSerializerContext
{
}

/// <summary>已读取但尚未解包的组件包内容。</summary>
public sealed class WidgetPackageContents
{
    public required string PackagePath { get; init; }
    public required WidgetPackageManifest Manifest { get; init; }
}

/// <summary>组件包读取与打包（.zip：manifest.json + 入口脚本 + 可选 assets/）。</summary>
public static class WidgetPackageReader
{
    public const string Extension = ".zip";
    public const string ManifestEntry = "manifest.json";

    public static WidgetPackageContents Read(string packagePath)
    {
        using var fs = File.OpenRead(packagePath);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
        byte[] manifestBytes = ReadEntry(zip, ManifestEntry);
        if (manifestBytes.Length == 0) throw new InvalidDataException("package missing manifest.json");
        var manifest = JsonSerializer.Deserialize(manifestBytes, PackageJsonContext.Default.WidgetPackageManifest)
            ?? throw new InvalidDataException("manifest.json invalid");
        return new WidgetPackageContents
        {
            PackagePath = packagePath,
            Manifest = manifest,
        };
    }

    /// <summary>把发布目录（manifest + 可选 assets/）打包为 .zip；仅接受声明式插件（manifest.ui 必填）。</summary>
    public static WidgetPackageManifest Pack(
        string inputDir,
        WidgetPackageManifest manifest,
        string outputPath,
        Action<string>? log = null)
    {
        if (manifest.Ui == null)
            throw new InvalidOperationException("manifest.ui 必填（静态基础帧，与 WidgetFrame 同型）");

        // 方案 A：module 载体（原生能力 DLL，随 provider-host 共享底座运行）与 native 同构打包，
        // 仅打包清单 + 模块文件；kind 允许取值由 WidgetSpecLinter 统一校验，此处只做载体语义校验。
        string providerKind = (manifest.Provider?.Kind ?? "").Trim().ToLowerInvariant();
        if (providerKind == "module" && string.IsNullOrWhiteSpace(manifest.Provider?.File))
            throw new InvalidOperationException("module 载体必须声明 provider.file（包内模块相对路径）");
        byte[] manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, PackageJsonContext.Default.WidgetPackageManifest);

        Directory.CreateDirectory(Path.GetDirectoryName(System.IO.Path.GetFullPath(outputPath))!);
        if (File.Exists(outputPath)) File.Delete(outputPath);
        int entries = 0;
        using (var fs = File.Create(outputPath))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            AddEntry(zip, ManifestEntry, manifestBytes);
            entries++;

            string assetsDir = Path.Combine(inputDir, "assets");
            if (Directory.Exists(assetsDir))
            {
                long totalAssetBytes = 0;
                int assetCount = 0;
                foreach (var file in Directory.EnumerateFiles(assetsDir, "*", SearchOption.AllDirectories)
                             .OrderBy(f => f, StringComparer.Ordinal))
                {
                    if (++assetCount > WidgetAssetLimits.MaxFiles)
                        throw new InvalidOperationException($"package assets exceed {WidgetAssetLimits.MaxFiles} files");
                    string rel = "assets/" + Path.GetRelativePath(assetsDir, file).Replace('\\', '/');
                    if (!WidgetAssetRef.TryNormalize(rel, out string normalized, out string reason))
                        throw new InvalidOperationException($"asset '{rel}' invalid: {reason}");
                    var info = new FileInfo(file);
                    if (info.Length > WidgetAssetLimits.MaxFileBytes)
                        throw new InvalidOperationException($"asset '{rel}' exceeds {WidgetAssetLimits.MaxFileBytes} bytes");
                    totalAssetBytes += info.Length;
                    if (totalAssetBytes > WidgetAssetLimits.MaxTotalBytes)
                        throw new InvalidOperationException($"package assets exceed {WidgetAssetLimits.MaxTotalBytes} bytes");
                    entries++;
                    AddEntry(zip, normalized, File.ReadAllBytes(file));
                }
            }

            // 插件自带 provider 实现文件（与第三方同构、同一打包路径）。
            string? providerFile = manifest.Provider?.File;
            if (!string.IsNullOrWhiteSpace(providerFile))
            {
                string rel = providerFile.Replace('\\', '/').TrimStart('/');
                string full = Path.GetFullPath(Path.Combine(inputDir, rel));
                string root = Path.GetFullPath(inputDir) + Path.DirectorySeparatorChar;
                if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
                    throw new InvalidOperationException($"provider file missing or outside package: {providerFile}");
                AddEntry(zip, rel, File.ReadAllBytes(full));
                entries++;
            }
        }
        log?.Invoke($"packed {manifest.Id} {manifest.Version} -> {outputPath} ({entries} entries, {manifest.Provider?.Kind ?? "declarative"})");
        return manifest;
    }

    private static byte[] ReadEntry(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name.Replace('\\', '/'));
        if (entry == null) return Array.Empty<byte>();
        using var s = entry.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    private static void AddEntry(ZipArchive zip, string name, byte[] bytes)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        // 固定条目时间戳：同输入产出字节级一致的 zip（可复现构建与快照/哈希比对）。
        entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var s = entry.Open();
        s.Write(bytes, 0, bytes.Length);
    }
}

/// <summary>
/// 宿主内置文件夹作用域与插件之间的契约：manifest.kind 声明 "folder-tray" 且具备所需能力位，
/// 即由该插件接管文件夹托盘；核心不绑定具体插件 id。
/// </summary>
public static class WidgetFolderScope
{
    public const string Kind = "folder-tray";

    private static readonly Lazy<WidgetPackageManifest?> Cached = new(
        () => FindIn(ConfigPaths.WidgetPackagesDirectory),
        LazyThreadSafetyMode.PublicationOnly);

    /// <summary>已安装的文件夹作用域插件清单（进程内缓存一次，与插件加载时机一致）。</summary>
    public static WidgetPackageManifest? Manifest => Cached.Value;

    public static bool Supports(WidgetPackageManifest? m) => m != null
        && string.Equals(m.Kind, Kind, StringComparison.OrdinalIgnoreCase);

    private static WidgetPackageManifest? FindIn(string widgetsRoot)
    {
        try
        {
            if (!Directory.Exists(widgetsRoot)) return null;
            foreach (var pkg in Directory.EnumerateFiles(widgetsRoot, "*" + WidgetPackageReader.Extension)
                         .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var m = WidgetPackageReader.Read(pkg).Manifest;
                    if (Supports(m)) return m;
                }
                catch { /* 忽略损坏的包 */ }
            }
            foreach (var dir in Directory.EnumerateDirectories(widgetsRoot)
                         .OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    string manifestPath = Path.Combine(dir, "manifest.json");
                    if (!File.Exists(manifestPath)) continue;
                    var m = JsonSerializer.Deserialize(File.ReadAllText(manifestPath),
                        PackageJsonContext.Default.WidgetPackageManifest);
                    if (Supports(m)) return m;
                }
                catch { /* 忽略损坏的开发目录 */ }
            }
        }
        catch { /* 探测失败时回退内置实现 */ }
        return null;
    }
}
