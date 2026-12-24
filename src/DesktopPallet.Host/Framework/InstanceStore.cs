using System.Text;
using System.Text.Json;
using DesktopPallet.Core;

namespace DesktopPallet.Host.Framework;

/// <summary>
/// 实例级键值存储（`config/widgets/&lt;widgetId&gt;/&lt;instanceId&gt;.json`）的唯一实现。
/// 脚本组件、声明式组件与宿主（媒体源写回）共用：值一律以 JSON 文本保存；
/// 限额常量唯一；原子落盘走 <see cref="ConfigStore.WriteAtomic"/>。
/// </summary>
internal sealed class InstanceStore
{
    internal const int KeyLimit = 64;
    internal const int ValueLimitBytes = 8 * 1024;
    internal const int TotalLimitBytes = 32 * 1024;

    private readonly string? _path;
    private readonly Dictionary<string, string> _data = new(StringComparer.Ordinal);

    public InstanceStore(string? path, Action<string>? log = null)
    {
        _path = path;
        Log = log ?? (_ => { });
        Load();
    }

    public Action<string> Log { get; }

    public bool HasPath => _path != null;

    public IReadOnlyDictionary<string, string> Snapshot => _data;

    /// <summary>最近一次写入/加载被拒的原因（成功为空串），供调用方审计。</summary>
    public string LastRejectReason { get; private set; } = "";

    /// <summary>
    /// 重新从磁盘加载（不丢弃内存写回结果：仅当文件确实变化时替换）。
    /// 宿主（如媒体源选择）会直接写本实例存储文件；若组件内 _store 只在构造时读盘，
    /// 已运行中的组件会一直持有旧值（selectedApp 永不生效）。写回方调用后组件即可读到新值。
    /// </summary>
    public void Reload()
    {
        Load();
    }

    /// <summary>
    /// 若存储文件被外部（宿主媒体源写回等）修改，重新从磁盘加载；未变化时零开销（仅一次 stat）。
    /// 单线程锁保护：GetFrame / Invoke 均在组件 _gate 内调用。
    /// </summary>
    public bool TryReloadIfChanged()
    {
        if (_path == null) return false;
        try
        {
            var stamp = File.GetLastWriteTimeUtc(_path);
            if (stamp == LastWriteUtc) return false;
            Load();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>磁盘文件修改时间戳（用于检测外部写回）。</summary>
    public DateTime LastWriteUtc { get; private set; }

    // ---------------- 读取 ----------------

    private void Load()
    {
        _data.Clear();
        if (_path == null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            if (!File.Exists(_path))
            {
                ConfigStore.WriteAtomic(_path, "{\"schemaVersion\":1}");
                return;
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(_path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name == "schemaVersion") continue;
                _data[prop.Name] = prop.Value.GetRawText();
            }
            try { LastWriteUtc = File.GetLastWriteTimeUtc(_path); } catch { }
        }
        catch (Exception ex)
        {
            Log($"store-load-fail: {ex.Message}");
        }
    }

    public string? GetRaw(string key) => _data.TryGetValue(key, out var v) ? v : null;

    public bool GetBool(string key, bool fallback)
    {
        var raw = GetRaw(key);
        return raw != null && bool.TryParse(raw, out var v) ? v : fallback;
    }

    /// <summary>读取以 JSON 字符串文本保存的值；非字符串或缺失时返回 fallback。</summary>
    public string GetString(string key, string fallback = "")
    {
        var raw = GetRaw(key);
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.String
                ? doc.RootElement.GetString() ?? fallback
                : fallback;
        }
        catch
        {
            return fallback;
        }
    }

    public List<string> GetStringList(string key)
    {
        var raw = GetRaw(key);
        if (string.IsNullOrWhiteSpace(raw)) return new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var list = new List<string>();
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in doc.RootElement.EnumerateArray())
                    if (el.ValueKind == JsonValueKind.String) list.Add(el.GetString() ?? "");
            }
            return list;
        }
        catch
        {
            return new List<string>();
        }
    }

    // ---------------- 写入（值一律 JSON 文本） ----------------

    public bool SetRaw(string key, string jsonLiteral)
    {
        var candidate = new Dictionary<string, string>(_data, StringComparer.Ordinal) { [key] = jsonLiteral };
        var reason = Validate(candidate);
        if (reason.Length > 0)
        {
            LastRejectReason = reason;
            Log("store-reject: " + reason);
            return false;
        }
        _data.Clear();
        foreach (var kv in candidate) _data[kv.Key] = kv.Value;
        return Persist();
    }

    public bool SetBool(string key, bool value) => SetRaw(key, value ? "true" : "false");

    public bool SetString(string key, string value) => SetRaw(key, JsonText.Quote(value));

    public bool SetStringList(string key, IReadOnlyList<string> values) => SetRaw(key, JsonText.QuoteList(values));

    /// <summary>脚本侧补丁：对象键 → 新值（JSON 文本），null 表示删除。</summary>
    public bool TryPatch(string patchJson, out string rejectReason)
    {
        rejectReason = "";
        try
        {
            using var doc = JsonDocument.Parse(patchJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) { rejectReason = "invalid"; return false; }
            var candidate = new Dictionary<string, string>(_data, StringComparer.Ordinal);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name == "schemaVersion" || prop.Name.Length == 0) continue;
                if (prop.Value.ValueKind == JsonValueKind.Null) candidate.Remove(prop.Name);
                else candidate[prop.Name] = prop.Value.GetRawText();
            }
            var reason = Validate(candidate);
            if (reason.Length > 0) { rejectReason = reason; Log("store-reject: " + reason); return false; }
            _data.Clear();
            foreach (var kv in candidate) _data[kv.Key] = kv.Value;
            return Persist();
        }
        catch (Exception ex)
        {
            rejectReason = "invalid:" + ex.Message;
            return false;
        }
    }

    /// <summary>宿主写回（例如媒体源选择）：与脚本侧同语义、同限额。</summary>
    public bool SetStringChecked(string key, string value, out string rejectReason)
    {
        rejectReason = "";
        return SetRaw(key, JsonText.Quote(value));
    }

    /// <summary>把当前内存状态落盘（写入失败时记录原因并返回 false）。</summary>
    private bool Persist()
    {
        if (_path == null) return true;
        try
        {
            ConfigStore.WriteAtomic(_path, BuildFileText(_data));
            try { LastWriteUtc = File.GetLastWriteTimeUtc(_path); } catch { }
            return true;
        }
        catch (Exception ex)
        {
            LastRejectReason = "write-fail";
            Log("store-write-fail: " + ex.Message);
            return false;
        }
    }

    private static string Validate(Dictionary<string, string> data)
    {
        if (data.Count > KeyLimit) return $"key-limit count={data.Count}";
        foreach (var kv in data)
        {
            if (Encoding.UTF8.GetByteCount(kv.Value) > ValueLimitBytes) return $"value-limit key={kv.Key}";
        }
        var sb = new StringBuilder(128);
        sb.Append("{\"schemaVersion\":1");
        foreach (var kv in data)
        {
            sb.Append(',').Append(JsonText.Quote(kv.Key)).Append(':').Append(kv.Value);
        }
        sb.Append('}');
        if (Encoding.UTF8.GetByteCount(sb.ToString()) > TotalLimitBytes) return "total-limit";
        return "";
    }

    private static string BuildFileText(Dictionary<string, string> data)
    {
        var sb = new StringBuilder(128);
        sb.Append("{\"schemaVersion\":1");
        foreach (var kv in data)
        {
            sb.Append(',');
            JsonText.AppendString(sb, kv.Key);
            sb.Append(':').Append(kv.Value);
        }
        sb.Append('}');
        return sb.ToString();
    }

    /// <summary>与脚本组件同文件格式的 JSON 对象文本（供 BuildContext 的 storeData 使用）。</summary>
    public string ToJsonObjectText()
    {
        var sb = new StringBuilder(128);
        sb.Append('{');
        bool first = true;
        foreach (var kv in _data)
        {
            if (!first) sb.Append(',');
            first = false;
            JsonText.AppendString(sb, kv.Key);
            sb.Append(':').Append(kv.Value);
        }
        sb.Append('}');
        return sb.ToString();
    }
}
