using System.Collections.Concurrent;

namespace DesktopPallet.Host.Framework;

/// <summary>
/// 宿主通用二进制附件库（不落盘）：provider 回传的附件（如内存封面字节）按内容键缓存，
/// 舞台渲染按 key 取用。不含任何具体业务语义。
/// 存储键为「实例 id + '|' + 内容键」：不同实例的同名内容键互不覆盖，
/// 清理按实例作用域（<see cref="RetainOnly(string, HashSet{string})"/>），不会把其它实例仍在用的封面逐出。
/// </summary>
internal static class WidgetBlobStore
{
    private readonly record struct Entry(byte[] Bytes, string Scope);
    private static readonly ConcurrentDictionary<string, Entry> Blobs = new(StringComparer.OrdinalIgnoreCase);

    private static string Composite(string instanceId, string key) => instanceId + "|" + key;

    public static void Set(string instanceId, string key, byte[] bytes)
    {
        if (string.IsNullOrEmpty(instanceId) || string.IsNullOrEmpty(key) || bytes == null || bytes.Length == 0) return;
        Blobs[Composite(instanceId, key)] = new Entry(bytes, instanceId);
    }

    public static byte[]? Get(string instanceId, string key)
    {
        if (string.IsNullOrEmpty(instanceId) || string.IsNullOrEmpty(key)) return null;
        return Blobs.TryGetValue(Composite(instanceId, key), out var e) ? e.Bytes : null;
    }

    /// <summary>释放该实例不再被引用的附件（按该实例当前存活键集合清理；不触碰其它实例）。</summary>
    public static void RetainOnly(string instanceId, HashSet<string> liveKeys)
    {
        if (string.IsNullOrEmpty(instanceId)) return;
        foreach (var kv in Blobs)
        {
            if (!string.Equals(kv.Value.Scope, instanceId, StringComparison.OrdinalIgnoreCase)) continue;
            // 复合键 = 实例 id + '|' + 内容键
            var key = kv.Key.Length > instanceId.Length + 1 ? kv.Key[(instanceId.Length + 1)..] : "";
            if (!liveKeys.Contains(key)) Blobs.TryRemove(kv.Key, out _);
        }
    }
}
