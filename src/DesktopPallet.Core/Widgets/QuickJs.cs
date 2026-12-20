using System.Runtime.InteropServices;
using System.Text;

namespace DesktopPallet.Core.Widgets;

/// <summary>
/// QuickJS-ng 的最小 P/Invoke 绑定（NativeAOT 静态链接）。
/// JSValue 在 quickjs-ng 中是 16 字节结构体：8 字节 union + 8 字节 tag。
/// 只暴露 v3 脚本宿主所需的操作：runtime/context 生命周期、求值、属性读取、调用、JSON 解析/序列化、限额与中断。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct JsValue
{
    public ulong U;
    public long Tag;
}

/// <summary>QuickJS JS_ComputeMemoryUsage 输出（与 quickjs.h 的 JSMemoryUsage 布局一致）。</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct JsMemoryUsage
{
    public long MallocSize, MallocLimit, MemoryUsedSize, MallocCount, MemoryUsedCount;
    public long AtomCount, AtomSize, StrCount, StrSize, ObjCount, ObjSize;
    public long PropCount, PropSize, ShapeCount, ShapeSize;
    public long JsFuncCount, JsFuncSize, JsFuncCodeSize, JsFuncPc2lineCount, JsFuncPc2lineSize;
    public long CFuncCount, ArrayCount, FastArrayCount, FastArrayElements;
    public long BinaryObjectCount, BinaryObjectSize;
}

/// <summary>QuickJS 原生绑定。所有指针均为 IntPtr，字符串用 UTF-8 非托管内存传递。</summary>
internal static class QuickJs
{
    internal const int EvalTypeGlobal = 0;
    internal const int EvalFlagPromise = 1 << 3;

    [DllImport("quickjs", EntryPoint = "JS_NewRuntime")]
    internal static extern IntPtr NewRuntime();

    [DllImport("quickjs", EntryPoint = "JS_FreeRuntime")]
    internal static extern void FreeRuntime(IntPtr rt);

    [DllImport("quickjs", EntryPoint = "JS_SetMemoryLimit")]
    internal static extern void SetMemoryLimit(IntPtr rt, nuint limit);

    [DllImport("quickjs", EntryPoint = "JS_SetMaxStackSize")]
    internal static extern void SetMaxStackSize(IntPtr rt, nuint size);

    [DllImport("quickjs", EntryPoint = "JS_SetInterruptHandler")]
    internal static extern void SetInterruptHandler(IntPtr rt, IntPtr handler, IntPtr opaque);

    [DllImport("quickjs", EntryPoint = "JS_ComputeMemoryUsage")]
    internal static extern void ComputeMemoryUsage(IntPtr rt, out JsMemoryUsage usage);

    [DllImport("quickjs", EntryPoint = "JS_NewContext")]
    internal static extern IntPtr NewContext(IntPtr rt);

    [DllImport("quickjs", EntryPoint = "JS_FreeContext")]
    internal static extern void FreeContext(IntPtr ctx);

    [DllImport("quickjs", EntryPoint = "JS_Eval")]
    internal static extern JsValue Eval(IntPtr ctx, IntPtr input, nuint len, IntPtr filename, int flags);

    [DllImport("quickjs", EntryPoint = "JS_GetPropertyStr")]
    internal static extern JsValue GetPropertyStr(IntPtr ctx, JsValue obj, IntPtr name);

    [DllImport("quickjs", EntryPoint = "JS_Call")]
    internal static extern JsValue Call(IntPtr ctx, JsValue func, JsValue thisVal, int argc, IntPtr argv);

    [DllImport("quickjs", EntryPoint = "JS_ParseJSON")]
    internal static extern JsValue ParseJson(IntPtr ctx, IntPtr input, nuint len, IntPtr filename);

    [DllImport("quickjs", EntryPoint = "JS_JSONStringify")]
    internal static extern JsValue JsonStringify(IntPtr ctx, JsValue obj, JsValue replacer, JsValue space);

    // JS_ToCStringLen2(JSContext*, size_t* plen, JSValueConst, bool cesu8)
    [DllImport("quickjs", EntryPoint = "JS_ToCStringLen2")]
    internal static extern IntPtr ToCStringLen(IntPtr ctx, out nuint len, JsValue val, [MarshalAs(UnmanagedType.I1)] bool cesu8);

    [DllImport("quickjs", EntryPoint = "JS_FreeCString")]
    internal static extern void FreeCString(IntPtr ctx, IntPtr ptr);

    [DllImport("quickjs", EntryPoint = "JS_FreeValue")]
    internal static extern void FreeValue(IntPtr ctx, JsValue val);

    /// <summary>JS_TAG_EXCEPTION = 6（JS_IsException 在新版 quickjs-ng 为内联函数）。</summary>
    internal static bool IsException(JsValue val) => val.Tag == 6;

    [DllImport("quickjs", EntryPoint = "JS_GetException")]
    internal static extern JsValue GetException(IntPtr ctx);

    [DllImport("quickjs", EntryPoint = "JS_GetGlobalObject")]
    internal static extern JsValue GetGlobalObject(IntPtr ctx);

    [DllImport("quickjs", EntryPoint = "JS_SetPropertyStr")]
    internal static extern int SetPropertyStr(IntPtr ctx, JsValue obj, IntPtr name, JsValue val);

    /// <summary>JS_TAG_UNDEFINED = 3。</summary>
    internal static JsValue Undefined() => new() { U = 0, Tag = 3 };

    /// <summary>JS_TAG_INT = 0，整数值直接在 union 的 uint64 低 32 位中。</summary>
    internal static JsValue NewInt32(int value) => new() { U = (uint)value, Tag = 0 };

    /// <summary>把托管 UTF-8 字符串复制到非托管内存；调用方负责 Free。</summary>
    internal static IntPtr AllocUtf8(string value, out nuint length)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        IntPtr ptr = Marshal.AllocHGlobal(bytes.Length + 1);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        Marshal.WriteByte(ptr, bytes.Length, 0);
        length = (nuint)bytes.Length;
        return ptr;
    }

    internal static void Free(IntPtr ptr)
    {
        if (ptr != IntPtr.Zero) Marshal.FreeHGlobal(ptr);
    }

    /// <summary>从 JSValue 读取 C 字符串（UTF-8）；失败返回空串。</summary>
    internal static string ReadString(IntPtr ctx, JsValue val)
    {
        IntPtr p = ToCStringLen(ctx, out nuint len, val, false);
        if (p == IntPtr.Zero) return "";
        try
        {
            int n = (int)Math.Min(len, int.MaxValue);
            byte[] bytes = new byte[n];
            Marshal.Copy(p, bytes, 0, n);
            return Encoding.UTF8.GetString(bytes);
        }
        finally { FreeCString(ctx, p); }
    }

    /// <summary>读取并清空 JS 异常，返回可读文本。</summary>
    internal static string ConsumeException(IntPtr ctx)
    {
        var exc = GetException(ctx);
        try
        {
            string msg = ReadString(ctx, exc);
            if (msg.Length > 0) return msg;
            var stack = GetPropertyStr(ctx, exc, Utf8Name("stack"));
            try { return ReadString(ctx, stack); }
            finally { FreeValue(ctx, stack); }
        }
        finally { FreeValue(ctx, exc); }
    }

    // 常用属性名缓存（避免重复分配）
    private static readonly IntPtr NameOnTick = AllocUtf8("onTick", out _);
    private static readonly IntPtr NameOnCommand = AllocUtf8("onCommand", out _);
    private static readonly IntPtr NameInit = AllocUtf8("init", out _);
    private static readonly IntPtr NameDp = AllocUtf8("dp", out _);
    private static readonly IntPtr NameStack = AllocUtf8("stack", out _);

    internal static IntPtr Utf8Name(string name) => name switch
    {
        "onTick" => NameOnTick,
        "onCommand" => NameOnCommand,
        "init" => NameInit,
        "dp" => NameDp,
        "stack" => NameStack,
        _ => AllocUtf8(name, out _),
    };
}
