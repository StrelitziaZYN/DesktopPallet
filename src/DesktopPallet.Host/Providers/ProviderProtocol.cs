using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace DesktopPallet.ProviderProtocol;

/// <summary>
/// 进程外 provider 的命名管道协议（长度前缀 JSON，UTF-8）：
/// 4 字节小端长度 + 1 帧 JSON；宿主与 provider 共享同一份源码，不产生第二套契约。
/// </summary>
public static class ProviderPipe
{
    public const int MaxFrameBytes = 64 * 1024 * 1024;

    public static Task<ProviderRequest?> ReadRequestAsync(Stream stream, CancellationToken ct)
        => ReadAsync(stream, ProviderJsonContext.Default.ProviderRequest, ct);

    public static Task<ProviderResponse?> ReadResponseAsync(Stream stream, CancellationToken ct)
        => ReadAsync(stream, ProviderJsonContext.Default.ProviderResponse, ct);

    public static Task WriteRequestAsync(Stream stream, ProviderRequest value, CancellationToken ct)
        => WriteAsync(stream, value, ProviderJsonContext.Default.ProviderRequest, ct);

    public static Task WriteResponseAsync(Stream stream, ProviderResponse value, CancellationToken ct)
        => WriteAsync(stream, value, ProviderJsonContext.Default.ProviderResponse, ct);

    private static async Task<T?> ReadAsync<T>(Stream stream, JsonTypeInfo<T> info, CancellationToken ct)
    {
        byte[] head = new byte[4];
        if (!await ReadExactAsync(stream, head, ct).ConfigureAwait(false)) return default;
        int len = BinaryPrimitives.ReadInt32LittleEndian(head);
        if (len <= 0 || len > MaxFrameBytes) throw new InvalidDataException($"invalid provider frame length {len}");
        byte[] body = new byte[len];
        if (!await ReadExactAsync(stream, body, ct).ConfigureAwait(false)) return default;
        return JsonSerializer.Deserialize(body, info);
    }

    private static async Task WriteAsync<T>(Stream stream, T value, JsonTypeInfo<T> info, CancellationToken ct)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(value, info);
        byte[] head = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(head, body.Length);
        await stream.WriteAsync(head, ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n <= 0) return false;
            read += n;
        }
        return true;
    }
}

public sealed class ProviderRequest
{
    public string Op { get; set; } = "";
    public string Command { get; set; } = "";
    /// <summary>交互命令可选参数（WidgetCommand.Args），随命令原样转发。</summary>
    public string CommandArgs { get; set; } = "";
    public string Config { get; set; } = "";
    public string Context { get; set; } = "";
    public string Manifest { get; set; } = "";
    public string Instance { get; set; } = "";
    public string Meta { get; set; } = "";
}

public sealed class ProviderEffect
{
    public string Type { get; set; } = "";
    public string Ref { get; set; } = "";
}

public sealed class ProviderResponse
{
    public bool Ok { get; set; }
    public string Error { get; set; } = "";
    /// <summary>
    /// 帧的 JSON 文本（旧字段，保留兼容）：provider 侧把 WidgetFrame 再序列化为字符串嵌入响应，
    /// 宿主收到后再反序列化一次（「JSON 字符串嵌 JSON 文本」的两次序列化）。
    /// </summary>
    public string Frame { get; set; } = "";
    /// <summary>
    /// 紧凑帧（方案 A §4 项 6，只增不改）：直嵌的 WidgetFrame 对象，省去二次序列化；
    /// 宿主优先读取本字段，为空时回退旧 <see cref="Frame"/>（向后兼容）。
    /// </summary>
    public DesktopPallet.Core.Widgets.WidgetFrame? FrameData { get; set; }
    public string Result { get; set; } = "";
    public string Config { get; set; } = "";
    public List<ProviderEffect> Effects { get; set; } = new();
    public List<string> Logs { get; set; } = new();
    /// <summary>通用二进制附件（如内存封面字节）：随帧回传给宿主，按 key 取用。</summary>
    public List<ProviderAttachment> Attachments { get; set; } = new();
}

/// <summary>provider 回传的二进制附件：key 为内容键（如 "mem:…"），bytes 为原始字节（HTTP 传输时 Base64）。</summary>
public sealed class ProviderAttachment
{
    public string Key { get; set; } = "";
    public byte[] Bytes { get; set; } = Array.Empty<byte>();
}

[JsonSourceGenerationOptions(WriteIndented = false, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ProviderRequest))]
[JsonSerializable(typeof(ProviderResponse))]
[JsonSerializable(typeof(ProviderEffect))]
[JsonSerializable(typeof(ProviderAttachment))]
[JsonSerializable(typeof(List<ProviderAttachment>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(DesktopPallet.Core.Widgets.WidgetFrame))]
public partial class ProviderJsonContext : JsonSerializerContext
{
}
