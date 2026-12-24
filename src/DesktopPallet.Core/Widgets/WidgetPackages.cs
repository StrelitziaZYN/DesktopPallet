using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DesktopPallet.Core.Widgets;

/// <summary>
/// 组件包（.zip）的清单。规范 v2.0 仅支持声明式插件（无入口脚本），包布局：
///   manifest.json    本清单（含 ui / settings / zones 与能力声明）
///   assets/...       可选资源
///
/// 安全模型：不做签名/信任校验，<c>widgets/</c> 目录内即视为用户自行安装的本地内容；
/// 运行期由宿主声明式引擎按能力位与作用域约束行为。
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
    /// <summary>历史兼容字段：v3 脚本入口名。规范 v2.0 仅支持声明式插件，必须为空（非空会被校验拒绝）。</summary>
    public string Entry { get; set; } = "";
    public int MinCoreAbi { get; set; } = WidgetAbi.Version;
    /// <summary>历史兼容字段：v2 原生 DLL 的隔离级别声明；v3+ 统一由宿主渲染（declarative-host）。</summary>
    public string Isolation { get; set; } = WidgetIsolation.AppContainer;
    /// <summary>声明能力位（与 dpw_describe 一致；用于未启动前即可注册与权限裁决）。</summary>
    public WidgetCapability Capabilities { get; set; } = WidgetCapability.Render | WidgetCapability.Interact | WidgetCapability.Timer | WidgetCapability.Theme;
    /// <summary>建议初始列数/行数/刷新间隔（与 dpw_describe 一致）。</summary>
    public int Columns { get; set; } = 3;
    public int Rows { get; set; } = 2;
    public int IntervalMs { get; set; } = 2000;
    // ---- 官方插件规范 v2（纯声明式）----
    /// <summary>声明式 UI 布局（内容原语）。规范 v2.0 必填，由宿主直接渲染。</summary>
    public WidgetUiSpec? Ui { get; set; }
    /// <summary>设置表单 schema：字段与校验规则由插件声明，界面由宿主统一渲染。</summary>
    public WidgetSettingsSchema? Settings { get; set; }
    /// <summary>插件开放区（8 区模型中的 2 上边 / 5 右下 / 8 左边）声明；键：top / bottomRight / left。</summary>
    public Dictionary<string, WidgetZoneSpec>? Zones { get; set; }
    /// <summary>声明式对话框（规范 v2.1）：格 + 元素双层语义，与托盘 ui 共用模型。</summary>
    public List<WidgetDialogSpec>? Dialogs { get; set; }
    /// <summary>默认使用的对话框 id（规范 v2.1，可选）；非空时须指向 dialogs[] 中已声明的 id。</summary>
    public string ShowDialogSpec { get; set; } = "";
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
            throw new InvalidOperationException("仅支持声明式插件：manifest.ui 必填（不再支持脚本入口）");
        manifest.Entry = "";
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
                foreach (var file in Directory.EnumerateFiles(assetsDir, "*", SearchOption.AllDirectories))
                {
                    string rel = "assets/" + Path.GetRelativePath(assetsDir, file).Replace('\\', '/');
                    AddEntry(zip, rel, File.ReadAllBytes(file));
                    entries++;
                }
            }
        }
        log?.Invoke($"packed {manifest.Id} {manifest.Version} -> {outputPath} ({entries} entries, declarative)");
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
        using var s = entry.Open();
        s.Write(bytes, 0, bytes.Length);
    }
}
