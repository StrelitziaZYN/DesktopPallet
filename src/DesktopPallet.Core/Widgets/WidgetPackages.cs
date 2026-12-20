using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DesktopPallet.Core.Widgets;

/// <summary>
/// 封闭组件包（.dpwpkg）的清单。包布局：
///   manifest.json    本清单（含 entry 与 dllSha256）
///   publisher.pub    发布者 ECDSA P-256 公钥（SPKI, Base64）
///   signature.txt    对 manifest.json 原始字节的 ECDSA P-256(SHA-256) 签名（Base64）
///   widget.dll       组件原生库（entry 字段指定；哈希必须与 dllSha256 一致）
///   assets/...       可选资源
///
/// 信任模型：签名保证「来源可信 + 未被篡改」；是否信任由 trusted-keys.json
/// （按公钥指纹）决定，首次遇到未知公钥时由宿主提示指纹并由用户确认。
/// </summary>
public sealed class WidgetPackageManifest
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "1.0.0";
    public string Kind { get; set; } = "generic";
    /// <summary>v3 入口脚本名（默认 widget.js）。旧包为 widget.dll，v3 不再加载。</summary>
    public string Entry { get; set; } = "widget.js";
    /// <summary>v3 入口脚本的 SHA-256（取代 v2 的 DllSha256）。</summary>
    public string EntrySha256 { get; set; } = "";
    public int MinCoreAbi { get; set; } = WidgetAbi.Version;
    public string Publisher { get; set; } = "";
    /// <summary>
    /// 运行隔离级别：固定为 appcontainer（独立进程 + Job Object + AppContainer SID）。
    /// 兼容读取历史值 sandbox / strict（等价于 appcontainer）；第三方包声明 inproc 会被宿主拒绝。
    /// </summary>
    public string Isolation { get; set; } = WidgetIsolation.AppContainer;
    /// <summary>声明能力位（与 dpw_describe 一致；用于未启动前即可注册与权限裁决）。</summary>
    public WidgetCapability Capabilities { get; set; } = WidgetCapability.Render | WidgetCapability.Interact | WidgetCapability.Timer | WidgetCapability.Theme;
    /// <summary>建议初始列数/行数/刷新间隔（与 dpw_describe 一致）。</summary>
    public int Columns { get; set; } = 3;
    public int Rows { get; set; } = 2;
    public int IntervalMs { get; set; } = 2000;
    /// <summary>v2 遗留字段：widget.dll 的 SHA-256。v3 读取时兼容但不作为校验依据。</summary>
    [Obsolete("v3 uses EntrySha256 for widget.js")]
    public string DllSha256 { get; set; } = "";
}

/// <summary>信任列表中的一条发布者公钥记录。</summary>
public sealed class TrustedKeyEntry
{
    public string Fingerprint { get; set; } = "";
    public string PublicKey { get; set; } = "";
    public string Publisher { get; set; } = "";
    public string AddedUtc { get; set; } = "";
}

public sealed class WidgetTrustStoreFile
{
    public List<TrustedKeyEntry> Trusted { get; set; } = new();
}

/// <summary>封闭包的 JSON 源生成上下文（AOT 友好，无反射）。</summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(WidgetPackageManifest))]
[JsonSerializable(typeof(WidgetTrustStoreFile))]
public partial class PackageJsonContext : JsonSerializerContext
{
}

/// <summary>ECDSA P-256 签名与公钥指纹。</summary>
public static class WidgetPackageCrypto
{
    /// <summary>生成发布者密钥对：私钥 PKCS#8 / 公钥 SPKI，均为 Base64。</summary>
    public static (string privateKeyBase64, string publicKeyBase64) GenerateKeyPair()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (
            Convert.ToBase64String(ecdsa.ExportPkcs8PrivateKey()),
            Convert.ToBase64String(ecdsa.ExportSubjectPublicKeyInfo()));
    }

    /// <summary>公钥指纹：SHA-256 的前 32 个十六进制字符，按 4 位分组（共 8 组）。</summary>
    public static string Fingerprint(string publicKeyBase64)
    {
        byte[] raw = Convert.FromBase64String(publicKeyBase64);
        byte[] hash = SHA256.HashData(raw);
        string hex = Convert.ToHexString(hash)[..32];
        var sb = new StringBuilder(39);
        for (int i = 0; i < 8; i++)
        {
            if (i > 0) sb.Append('-');
            sb.Append(hex, i * 4, 4);
        }
        return sb.ToString();
    }

    public static string Sign(byte[] data, string privateKeyBase64)
    {
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportPkcs8PrivateKey(Convert.FromBase64String(privateKeyBase64), out _);
        return Convert.ToBase64String(ecdsa.SignData(data, HashAlgorithmName.SHA256));
    }

    public static bool Verify(byte[] data, string signatureBase64, string publicKeyBase64)
    {
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeyBase64), out _);
            return ecdsa.VerifyData(data, Convert.FromBase64String(signatureBase64), HashAlgorithmName.SHA256);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>已读取但尚未解包的组件包内容。</summary>
public sealed class WidgetPackageContents
{
    public required string PackagePath { get; init; }
    public required WidgetPackageManifest Manifest { get; init; }
    public required byte[] ManifestBytes { get; init; }
    public required string PublicKeyBase64 { get; init; }
    public required string SignatureBase64 { get; init; }
    public required string Fingerprint { get; init; }

    /// <summary>校验签名：manifest.json 原始字节 + 包内公钥。</summary>
    public bool VerifySignature() =>
        WidgetPackageCrypto.Verify(ManifestBytes, SignatureBase64, PublicKeyBase64);

    /// <summary>从包中读取一个条目；不存在返回空数组。</summary>
    public byte[] ReadEntryBytes(string entryName)
    {
        try
        {
            using var fs = File.OpenRead(PackagePath);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
            var entry = zip.GetEntry(entryName.Replace('\\', '/'));
            if (entry == null) return Array.Empty<byte>();
            using var s = entry.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }
        catch
        {
            return Array.Empty<byte>();
        }
    }
}

/// <summary>组件包读取与打包。</summary>
public static class WidgetPackageReader
{
    public const string Extension = ".dpwpkg";
    public const string ManifestEntry = "manifest.json";
    public const string PublicKeyEntry = "publisher.pub";
    public const string SignatureEntry = "signature.txt";

    public static WidgetPackageContents Read(string packagePath)
    {
        using var fs = File.OpenRead(packagePath);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
        byte[] manifestBytes = ReadEntry(zip, ManifestEntry);
        if (manifestBytes.Length == 0) throw new InvalidDataException("package missing manifest.json");
        var manifest = JsonSerializer.Deserialize(manifestBytes, PackageJsonContext.Default.WidgetPackageManifest)
            ?? throw new InvalidDataException("manifest.json invalid");
        string pub = Encoding.UTF8.GetString(ReadEntry(zip, PublicKeyEntry)).Trim();
        if (pub.Length == 0) throw new InvalidDataException("package missing publisher.pub");
        string sig = Encoding.UTF8.GetString(ReadEntry(zip, SignatureEntry)).Trim();
        if (sig.Length == 0) throw new InvalidDataException("package missing signature.txt");
        return new WidgetPackageContents
        {
            PackagePath = packagePath,
            Manifest = manifest,
            ManifestBytes = manifestBytes,
            PublicKeyBase64 = pub,
            SignatureBase64 = sig,
            Fingerprint = WidgetPackageCrypto.Fingerprint(pub),
        };
    }

    /// <summary>把发布目录（入口脚本 + 可选 assets/）打包为签名 .dpwpkg。</summary>
    public static WidgetPackageManifest Pack(
        string inputDir,
        string entryFileName,
        WidgetPackageManifest manifest,
        string privateKeyBase64,
        string publicKeyBase64,
        string outputPath,
        Action<string>? log = null)
    {
        string entryPath = Path.Combine(inputDir, entryFileName);
        if (!File.Exists(entryPath)) throw new FileNotFoundException("widget entry not found", entryPath);
        byte[] entryBytes = File.ReadAllBytes(entryPath);
        manifest.Entry = entryFileName;
        manifest.EntrySha256 = Convert.ToHexString(SHA256.HashData(entryBytes)).ToLowerInvariant();
        byte[] manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, PackageJsonContext.Default.WidgetPackageManifest);
        string signature = WidgetPackageCrypto.Sign(manifestBytes, privateKeyBase64);

        Directory.CreateDirectory(Path.GetDirectoryName(System.IO.Path.GetFullPath(outputPath))!);
        if (File.Exists(outputPath)) File.Delete(outputPath);
        using var fs = File.Create(outputPath);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        AddEntry(zip, ManifestEntry, manifestBytes);
        AddEntry(zip, PublicKeyEntry, Encoding.UTF8.GetBytes(publicKeyBase64));
        AddEntry(zip, SignatureEntry, Encoding.UTF8.GetBytes(signature));
        AddEntry(zip, entryFileName, entryBytes);

        string assetsDir = Path.Combine(inputDir, "assets");
        if (Directory.Exists(assetsDir))
        {
            foreach (var file in Directory.EnumerateFiles(assetsDir, "*", SearchOption.AllDirectories))
            {
                string rel = "assets/" + Path.GetRelativePath(assetsDir, file).Replace('\\', '/');
                AddEntry(zip, rel, File.ReadAllBytes(file));
            }
        }
        log?.Invoke($"packed {manifest.Id} {manifest.Version} -> {outputPath} (sha256={manifest.EntrySha256[..12]}…)");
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

/// <summary>
/// 信任列表：按公钥指纹记录受信任的组件发布者，持久化到 JSON（原子写入）。
/// 默认位于 %LocalAppData%\DesktopPallet\trusted-keys.json。
/// </summary>
public sealed class WidgetTrustStore
{
    private readonly string _path;

    public WidgetTrustStore(string path)
    {
        _path = path;
    }

    public string Path => _path;

    public static WidgetTrustStore Default => new(System.IO.Path.Combine(ConfigPaths.RootDirectory, "trusted-keys.json"));

    private WidgetTrustStoreFile Load()
    {
        try
        {
            if (!File.Exists(_path)) return new WidgetTrustStoreFile();
            var json = File.ReadAllText(_path);
            return JsonSerializer.Deserialize(json, PackageJsonContext.Default.WidgetTrustStoreFile) ?? new WidgetTrustStoreFile();
        }
        catch
        {
            return new WidgetTrustStoreFile();
        }
    }

    private void Save(WidgetTrustStoreFile file)
    {
        var json = JsonSerializer.Serialize(file, PackageJsonContext.Default.WidgetTrustStoreFile);
        ConfigStore.WriteAtomic(_path, json);
    }

    public IReadOnlyList<TrustedKeyEntry> List() => Load().Trusted;

    public bool IsTrusted(string publicKeyBase64)
    {
        string fp = WidgetPackageCrypto.Fingerprint(publicKeyBase64);
        return Load().Trusted.Any(t =>
            string.Equals(t.Fingerprint, fp, StringComparison.OrdinalIgnoreCase)
            || string.Equals(t.PublicKey, publicKeyBase64, StringComparison.Ordinal));
    }

    public TrustedKeyEntry AddTrusted(string publicKeyBase64, string publisher)
    {
        var file = Load();
        string fp = WidgetPackageCrypto.Fingerprint(publicKeyBase64);
        var existing = file.Trusted.FirstOrDefault(t => string.Equals(t.Fingerprint, fp, StringComparison.OrdinalIgnoreCase));
        if (existing != null) return existing;
        var entry = new TrustedKeyEntry
        {
            Fingerprint = fp,
            PublicKey = publicKeyBase64,
            Publisher = publisher ?? "",
            AddedUtc = DateTime.UtcNow.ToString("o"),
        };
        file.Trusted.Add(entry);
        Save(file);
        return entry;
    }
}
