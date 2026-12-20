using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DesktopPallet.Core.Widgets;

/// <summary>
/// 宿主与沙箱组件子进程之间的命名管道消息（长度前缀：4 字节小端长度 + UTF-8 JSON）。
/// 控制面与数据面共用该通道；数据为 JSON display-list 帧，由 core 代理渲染。
/// </summary>
public sealed class WidgetIpcMessage
{
    public string Op { get; set; } = "";
    public string Payload { get; set; } = "";
    public bool Ok { get; set; } = true;
    public string Error { get; set; } = "";
    /// <summary>
    /// 子进程诊断日志（多行以 \n 分隔）。沙箱/Host 子进程无权写宿主目录，
    /// 诊断信息必须随回复回传，由宿主写入 host.log。
    /// </summary>
    public string Log { get; set; } = "";

    // ---- v3 脚本组件字段 ----
    /// <summary>操作的目标组件实例 id（load/tick/command/unload；每实例独立 runtime）。</summary>
    public string Id { get; set; } = "";
    /// <summary>load：脚本源码或脚本文件路径。</summary>
    public string Script { get; set; } = "";
    /// <summary>load：manifest JSON（id/kind/caps/interval 等）。</summary>
    public string Manifest { get; set; } = "";
    /// <summary>load：init(env) 的环境 JSON（实例 id/widgetId/config/locale）。</summary>
    public string Env { get; set; } = "";
    /// <summary>tick/command：宿主注入的只读能力上下文 JSON（dp.sys/dp.theme/dp.metrics/dp.storeData/dp.fsData）。</summary>
    public string Context { get; set; } = "";
    /// <summary>command：交互命令 id。</summary>
    public string CommandId { get; set; } = "";
    /// <summary>load：每组件内存上限（字节）。</summary>
    public int MemoryLimit { get; set; } = 16 * 1024 * 1024;
    /// <summary>load：单次调用执行预算（毫秒）。</summary>
    public int BudgetMs { get; set; } = 30;

    // ---- v3.1 持久化与效果回传（脚本调用结束后回传，避免反向 IPC）----
    /// <summary>回复：本次调用中 dp.store 的变更补丁 JSON 对象（键 → 新值，null 表示删除）。</summary>
    public string StorePatch { get; set; } = "";
    /// <summary>回复：本次调用中 dp.shell 排队的动作 JSON 数组（[{type,ref}]）。</summary>
    public string Effects { get; set; } = "";
    /// <summary>回复：该实例 QuickJS runtime 当前占用内存（字节），供组件管理展示实例资源。</summary>
    public long MemBytes { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(WidgetIpcMessage))]
public partial class WidgetIpcJsonContext : JsonSerializerContext
{
}

public static class WidgetIpcChannel
{
    private const int MaxMessageBytes = 8 * 1024 * 1024;

    public static void WriteMessage(Stream stream, WidgetIpcMessage message)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, WidgetIpcJsonContext.Default.WidgetIpcMessage);
        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        stream.Write(header);
        stream.Write(payload, 0, payload.Length);
        stream.Flush();
    }

    public static WidgetIpcMessage? ReadMessage(Stream stream)
    {
        Span<byte> header = stackalloc byte[4];
        if (!ReadExact(stream, header)) return null;
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > MaxMessageBytes) return null;
        byte[] payload = new byte[length];
        if (!ReadExact(stream, payload)) return null;
        try
        {
            return JsonSerializer.Deserialize(payload, WidgetIpcJsonContext.Default.WidgetIpcMessage);
        }
        catch
        {
            return null;
        }
    }

    private static bool ReadExact(Stream stream, Span<byte> buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = stream.Read(buffer[offset..]);
            if (n <= 0) return false;
            offset += n;
        }
        return true;
    }
}
