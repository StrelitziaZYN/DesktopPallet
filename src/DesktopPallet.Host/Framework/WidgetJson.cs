using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using DesktopPallet.Core.Widgets;

namespace DesktopPallet.Host.Framework;

/// <summary>
/// 跨 C ABI 的 UTF-8 编解码与缓冲区写入助手。
/// 所有 JSON 序列化走源生成上下文，NativeAOT 下无反射。
/// </summary>
internal static class WidgetJson
{
    public static string Serialize<T>(T value, JsonTypeInfo<T> typeInfo) =>
        JsonSerializer.Serialize(value, typeInfo);

    public static T? Deserialize<T>(string json, JsonTypeInfo<T> typeInfo) =>
        JsonSerializer.Deserialize(json, typeInfo);

    /// <summary>
    /// 调用形如 int fn(byte* buf, int cap) 的导出函数：先探测所需容量，再取回 UTF-8 文本。
    /// 缓冲区由调用方（core）分配，规避跨模块堆所有权问题。
    /// </summary>
    public static unsafe string InvokeBuffer(delegate* unmanaged[Cdecl]<byte*, int, int> fn)
    {
        const int initial = 512;
        var buffer = new byte[initial];
        fixed (byte* p = buffer)
        {
            int written = fn(p, buffer.Length);
            if (written < 0)
            {
                if (written == WidgetAbi.ErrBufferTooSmall)
                {
                    // 约定：容量不足时允许更大缓冲区重试一次（上限 1MB）
                    var bigger = new byte[1024 * 1024];
                    fixed (byte* q = bigger)
                    {
                        int w2 = fn(q, bigger.Length);
                        return w2 < 0 ? string.Empty : Decode(q, w2);
                    }
                }
                return string.Empty;
            }
            return Decode(p, written);
        }
    }

    private static unsafe string Decode(byte* p, int len) =>
        len <= 0 ? string.Empty : Encoding.UTF8.GetString(p, len);

    /// <summary>
    /// 调用形如 int fn(const char* in, int inLen, char* out, int outCap) 的导出函数（dpw_invoke / dpw_canvas_draw）。
    /// 输入 UTF-8 由调用方固定，输出缓冲区由调用方分配，容量不足时用更大缓冲区重试一次。
    /// </summary>
    public static unsafe string InvokeBufferIn(delegate* unmanaged[Cdecl]<byte*, int, byte*, int, int> fn, string inputJson)
    {
        byte[] input = Encoding.UTF8.GetBytes(inputJson ?? "");
        fixed (byte* inPtr = input)
        {
            var buffer = new byte[4096];
            fixed (byte* outPtr = buffer)
            {
                int written = fn(inPtr, input.Length, outPtr, buffer.Length);
                if (written >= 0) return Decode(outPtr, written);
                if (written != WidgetAbi.ErrBufferTooSmall) return string.Empty;
            }
            var bigger = new byte[1024 * 1024];
            fixed (byte* outPtr = bigger)
            {
                int written = fn(inPtr, input.Length, outPtr, bigger.Length);
                return written < 0 ? string.Empty : Decode(outPtr, written);
            }
        }
    }
}
