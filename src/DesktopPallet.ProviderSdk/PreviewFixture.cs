using System.Text;
using System.Text.Json;

namespace DesktopPallet.ProviderSdk;

/// <summary>
/// 无头预览夹具（D1-04 / D1-06）：环境变量 <see cref="EnvVar"/> 指向一个 JSON 文件时启用「离线夹具模式」。
///
/// 夹具模式下 provider 不再读取真实桌面/媒体/性能/剪贴板数据，只从夹具读取；
/// 夹具中缺失的字段一律按「空数据」处理（不回落真实采集），保证同一夹具 + 同一 manifest
/// 在任意机器、任意次运行得到逐字节一致的帧。
///
/// 夹具结构（全部可选，按 section 读取；未知字段忽略）：
/// <code>
/// {
///   "perf": { "cpuPercent": 12.5, "logicalCores": 8, "memory": { ... }, ... },   // items.source=perf / sourced 快照
///   "clipboard": ["最新一条", "更早一条"],                                         // 按显示顺序（第一条在最上）
///   "media": { "sessions": [ { "appId": "Spotify", "appName": "Spotify", "title": "Song",
///                              "artist": "Artist", "playing": true, "positionSec": 30, "durationSec": 180 } ] }
/// }
/// </code>
/// 环境变量已设置但文件缺失/非法时按空夹具处理（确定性优先，不静默读真实数据）。
/// </summary>
public static class PreviewFixture
{
    public const string EnvVar = "DESKTOPPALLET_FIXTURE";
    private static readonly Lazy<JsonDocument?> Document = new(Load, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>当前进程是否处于离线夹具模式（环境变量已设置，不校验文件内容）。</summary>
    public static bool Active => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EnvVar));

    /// <summary>夹具文件路径（未设置时为空串）。</summary>
    public static string FilePath => Environment.GetEnvironmentVariable(EnvVar) ?? "";

    private static JsonDocument? Load()
    {
        try
        {
            string path = FilePath;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
            string text = File.ReadAllText(path, Encoding.UTF8);
            return JsonDocument.Parse(text, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
        }
        catch
        {
            return null; // 非法夹具按空夹具处理
        }
    }

    /// <summary>取夹具中的一个顶层 section（对象/数组/标量均可）；不存在或文件不可读时返回 false。</summary>
    public static bool TryGetSection(string name, out JsonElement value)
    {
        value = default;
        var doc = Document.Value;
        if (doc == null) return false;
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return false;
        if (!root.TryGetProperty(name, out value)) return false;
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return false;
        return true;
    }

    /// <summary>取 section 的原始 JSON 文本；缺失时返回 <paramref name="fallbackJson"/>。</summary>
    public static string SectionRaw(string name, string fallbackJson = "{}")
    {
        return TryGetSection(name, out var value) ? value.GetRawText() : fallbackJson;
    }

    /// <summary>取字符串数组 section（非字符串项忽略）；缺失时返回空列表。</summary>
    public static IReadOnlyList<string> StringArray(string name)
    {
        var result = new List<string>();
        if (!TryGetSection(name, out var value) || value.ValueKind != JsonValueKind.Array) return result;
        foreach (var item in value.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String) result.Add(item.GetString() ?? "");
        return result;
    }
}
