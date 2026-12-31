using System.Text.Json;

namespace DesktopPallet.Render;

/// <summary>一处结构差异（期望 = 基线快照，实际 = 当前渲染；路径为 JSON Pointer 风格）。</summary>
public sealed class SnapshotFieldDiff
{
    public string Path { get; set; } = "";
    public string Expected { get; set; } = "";
    public string Actual { get; set; } = "";
}

/// <summary>渲染文档（结构 + 关键几何）对比结果。</summary>
public sealed class SnapshotStructureResult
{
    public bool Ok { get; set; }
    /// <summary>检测到的差异总数（超过明细上限后仍计数，计数自身封顶）。</summary>
    public int DiffCount { get; set; }
    /// <summary>前 N 条差异明细（按路径确定顺序）。</summary>
    public List<SnapshotFieldDiff> Diffs { get; set; } = new();
    /// <summary>差异数超过明细上限（Diffs 未包含全部差异）。</summary>
    public bool Truncated { get; set; }
}

/// <summary>像素比对容差：单通道绝对差 ≤ ChannelTolerance 视为同色；差异像素占比 ≤ MaxDiffPixelRatio 视为通过。</summary>
public sealed class SnapshotPixelOptions
{
    public int ChannelTolerance { get; set; } = 8;
    public double MaxDiffPixelRatio { get; set; } = 0.002;
}

/// <summary>PNG 像素对比结果与差异图（仅失败时生成）。</summary>
public sealed class SnapshotPixelResult
{
    public bool Ok { get; set; }
    public bool SizeMismatch { get; set; }
    public int BaselineWidth { get; set; }
    public int BaselineHeight { get; set; }
    public int ActualWidth { get; set; }
    public int ActualHeight { get; set; }
    /// <summary>差异图画布宽高（= 两图宽高最大值）。</summary>
    public int Width { get; set; }
    public int Height { get; set; }
    public int ChannelTolerance { get; set; }
    public double MaxDiffPixelRatio { get; set; }
    public long DifferingPixels { get; set; }
    public long TotalPixels { get; set; }
    public double DiffRatio { get; set; }
    public int MaxChannelDelta { get; set; }
    /// <summary>差异图 PNG（灰度底图 + 红色差异像素）；通过时为 null。</summary>
    public byte[]? DiffPng { get; set; }
}

/// <summary>
/// 快照比对器（D1-06）：先比对渲染文档 JSON（结构 + 关键几何），再比对 PNG 像素（容差 + 差异图）。
/// 纯函数、无 IO，便于复用与单测；IO 与基线读写由 CLI 的 dp test 负责。
/// </summary>
public static class SnapshotComparer
{
    private const int MaxValueDisplay = 160;
    private const int HardDiffCap = 5000;

    /// <summary>比对两份渲染文档 JSON，返回带 JSON Pointer 的差异明细（对象键按序号排序，输出确定）。</summary>
    public static SnapshotStructureResult CompareJson(string expectedJson, string actualJson, int maxDiffs = 25)
    {
        if (maxDiffs < 0) maxDiffs = 0;
        if (string.Equals(expectedJson, actualJson, StringComparison.Ordinal))
            return new SnapshotStructureResult { Ok = true };

        using var ed = JsonDocument.Parse(expectedJson, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        using var ad = JsonDocument.Parse(actualJson, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });

        var result = new SnapshotStructureResult();
        int count = 0;
        bool stop = false;

        void Add(string path, string expected, string actual)
        {
            if (stop) return;
            count++;
            if (result.Diffs.Count < maxDiffs)
                result.Diffs.Add(new SnapshotFieldDiff { Path = path, Expected = expected, Actual = actual });
            else
                result.Truncated = true;
            if (count >= HardDiffCap) stop = true;
        }

        void Walk(JsonElement e, JsonElement a, string path)
        {
            if (stop) return;
            if (e.ValueKind != a.ValueKind)
            {
                Add(path.Length == 0 ? "/" : path, Display(e), Display(a));
                return;
            }
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                {
                    var ep = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    var ap = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    foreach (var p in e.EnumerateObject()) ep[p.Name] = p.Value;
                    foreach (var p in a.EnumerateObject()) ap[p.Name] = p.Value;
                    var keys = new SortedSet<string>(ep.Keys, StringComparer.Ordinal);
                    foreach (var k in ap.Keys) keys.Add(k);
                    foreach (var k in keys)
                    {
                        string child = path + "/" + EscapePointer(k);
                        bool he = ep.TryGetValue(k, out var ev);
                        bool ha = ap.TryGetValue(k, out var av);
                        if (he && ha) Walk(ev, av, child);
                        else if (he) Add(child, Display(ev), Absent);
                        else Add(child, Absent, Display(av));
                        if (stop) return;
                    }
                    break;
                }
                case JsonValueKind.Array:
                {
                    int ec = e.GetArrayLength(), ac = a.GetArrayLength();
                    int n = Math.Min(ec, ac);
                    var el = e.EnumerateArray().ToList();
                    var al = a.EnumerateArray().ToList();
                    for (int i = 0; i < n; i++)
                    {
                        Walk(el[i], al[i], path + "/" + i);
                        if (stop) return;
                    }
                    if (ec != ac)
                        Add(path, $"array(length={ec})", $"array(length={ac})");
                    break;
                }
                default:
                    if (!JsonElementEquals(e, a))
                        Add(path.Length == 0 ? "/" : path, Display(e), Display(a));
                    break;
            }
        }

        Walk(ed.RootElement, ad.RootElement, "");
        if (count > 0)
        {
            result.Ok = false;
            result.DiffCount = count;
        }
        else
        {
            result.Ok = true;
        }
        return result;
    }

    /// <summary>比对基线 PNG 与当前 PNG 的像素（容差 + 差异图）。解码失败抛 <see cref="InvalidDataException"/>。</summary>
    public static SnapshotPixelResult ComparePng(byte[] baselinePng, byte[] actualPng, SnapshotPixelOptions? options = null)
    {
        var o = options ?? new SnapshotPixelOptions();
        int tolerance = Math.Clamp(o.ChannelTolerance, 0, 255);
        double allowedRatio = double.IsNaN(o.MaxDiffPixelRatio) || o.MaxDiffPixelRatio < 0 ? 0 : o.MaxDiffPixelRatio;

        var b = PngReader.Decode(baselinePng);
        var a = PngReader.Decode(actualPng);
        int w = Math.Max(b.Width, a.Width);
        int h = Math.Max(b.Height, a.Height);
        bool sizeMismatch = b.Width != a.Width || b.Height != a.Height;
        long total = (long)w * h;
        long differing = 0;
        int maxDelta = 0;
        var diffRgb = new byte[checked(w * h * 3)];
        int di = 0;

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                bool hb = x < b.Width && y < b.Height;
                bool ha = x < a.Width && y < a.Height;
                int delta;
                int ar = 0, ag = 0, ab = 0, br = 0, bg = 0, bb = 0;
                if (hb)
                {
                    int bi = (y * b.Width + x) * 3;
                    br = b.Rgb[bi]; bg = b.Rgb[bi + 1]; bb = b.Rgb[bi + 2];
                }
                if (ha)
                {
                    int ai = (y * a.Width + x) * 3;
                    ar = a.Rgb[ai]; ag = a.Rgb[ai + 1]; ab = a.Rgb[ai + 2];
                }
                if (hb && ha)
                {
                    delta = Math.Max(Math.Abs(ar - br), Math.Max(Math.Abs(ag - bg), Math.Abs(ab - bb)));
                }
                else
                {
                    // 尺寸不一致时缺失区域一律视为差异像素
                    delta = 255;
                }
                if (delta > maxDelta) maxDelta = delta;
                bool differs = delta > tolerance;
                if (differs) differing++;

                if (differs)
                {
                    diffRgb[di++] = 255; diffRgb[di++] = 32; diffRgb[di++] = 32;
                }
                else
                {
                    // 未差异区域保留为浅灰底图（实际优先，缺失用基线），便于定位差异位置
                    int r = ha ? ar : br, g = ha ? ag : bg, bl = ha ? ab : bb;
                    int luma = (r * 299 + g * 587 + bl * 114) / 1000;
                    byte bgGray = (byte)((luma * 25) / 100 + 178);
                    diffRgb[di++] = bgGray; diffRgb[di++] = bgGray; diffRgb[di++] = bgGray;
                }
            }
        }

        double ratio = total > 0 ? (double)differing / total : 0;
        bool ok = !sizeMismatch && ratio <= allowedRatio;
        var result = new SnapshotPixelResult
        {
            Ok = ok,
            SizeMismatch = sizeMismatch,
            BaselineWidth = b.Width,
            BaselineHeight = b.Height,
            ActualWidth = a.Width,
            ActualHeight = a.Height,
            Width = w,
            Height = h,
            ChannelTolerance = tolerance,
            MaxDiffPixelRatio = allowedRatio,
            DifferingPixels = differing,
            TotalPixels = total,
            DiffRatio = ratio,
            MaxChannelDelta = maxDelta,
            DiffPng = ok ? null : PngWriter.EncodeRgb(w, h, diffRgb),
        };
        return result;
    }

    private const string Absent = "(absent)";

    private static bool JsonElementEquals(JsonElement a, JsonElement b)
    {
        if (a.ValueKind == JsonValueKind.Number && b.ValueKind == JsonValueKind.Number)
        {
            if (a.TryGetDecimal(out decimal da) && b.TryGetDecimal(out decimal db)) return da == db;
            if (a.TryGetDouble(out double xa) && b.TryGetDouble(out double xb)) return xa.Equals(xb);
        }
        return string.Equals(a.GetRawText(), b.GetRawText(), StringComparison.Ordinal);
    }

    private static string Display(JsonElement e)
    {
        string raw = e.GetRawText();
        return raw.Length <= MaxValueDisplay ? raw : raw[..MaxValueDisplay] + "…";
    }

    private static string EscapePointer(string token)
        => token.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
}
