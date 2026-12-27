using System.Collections.Concurrent;

namespace DesktopPallet.Host.Framework;

/// <summary>
/// 宿主通用二进制附件库（不落盘）：provider 回传的附件（如内存封面字节）按内容键缓存，
/// 舞台渲染按 key 取用。不含任何具体业务语义。
/// </summary>
internal static class WidgetBlobStore
{
    private static readonly ConcurrentDictionary<string, byte[]> Blobs = new(StringComparer.OrdinalIgnoreCase);

    public static void Set(string key, byte[] bytes)
    {
        if (string.IsNullOrEmpty(key) || bytes == null || bytes.Length == 0) return;
        Blobs[key] = bytes;
    }

    public static byte[]? Get(string key)
        => !string.IsNullOrEmpty(key) && Blobs.TryGetValue(key, out var b) ? b : null;

    /// <summary>释放不再被引用的附件（按当前存活键集合清理）。</summary>
    public static void RetainOnly(HashSet<string> liveKeys)
    {
        foreach (var key in Blobs.Keys)
            if (!liveKeys.Contains(key)) Blobs.TryRemove(key, out _);
    }
}
