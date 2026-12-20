using System.Runtime.InteropServices;

namespace DesktopPallet.Core.Widgets;

/// <summary>
/// 一个 widget 的 QuickJS 执行环境。脚本约定为 IIFE 返回导出对象：
///   (function(){ return { init(ctx), onTick(ctx) -> frame, onCommand(id, ctx) -> frame? }; })()
/// ctx 是宿主注入的只读上下文（dp.sys / dp.theme / dp.metrics 等能力数据），
/// 脚本无法直接访问系统；tick 时由宿主把最新快照注入 globalThis.dp。
/// </summary>
public sealed class ScriptRuntime : IDisposable
{
    private const long JsTagObject = -1;

    private readonly IntPtr _rt;
    private readonly IntPtr _ctx;
    private readonly JsValue _exports;
    private readonly JsValue _onTick;
    private readonly JsValue _onCommand;
    private readonly JsValue _init;
    private readonly int _budgetMs;
    private bool _disposed;
    private JsValue _dpRef;      // 当前注入的 dp 对象引用（每次更新前释放旧值）
    private bool _hasDpRef;

    // Host 单线程串行处理请求，中断回调用静态 deadline 即可（AOT 下避免 GCHandle 转型）。
    private static long _currentDeadline = long.MaxValue;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    private static int OnInterrupt(IntPtr opaque)
        => Environment.TickCount64 >= _currentDeadline ? 1 : 0;

    public ScriptRuntime(string script, string contextJson, int memoryLimitBytes, int budgetMs)
    {
        _budgetMs = Math.Max(5, budgetMs);
        _rt = QuickJs.NewRuntime();
        if (_rt == IntPtr.Zero) throw new InvalidOperationException("QuickJS NewRuntime failed");
        QuickJs.SetMemoryLimit(_rt, (nuint)memoryLimitBytes);
        QuickJs.SetMaxStackSize(_rt, 256 * 1024);
        unsafe
        {
            QuickJs.SetInterruptHandler(_rt, (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, int>)&OnInterrupt, IntPtr.Zero);
        }

        _ctx = QuickJs.NewContext(_rt);
        if (_ctx == IntPtr.Zero) throw new InvalidOperationException("QuickJS NewContext failed");

        try
        {
            InjectContext(contextJson);
            var value = Eval(script, "<widget>");
            if (QuickJs.IsException(value))
                throw new InvalidOperationException("script error: " + QuickJs.ConsumeException(_ctx));
            _exports = value;

            _onTick = GetFunction(_exports, "onTick");
            _onCommand = GetFunction(_exports, "onCommand");
            _init = GetFunction(_exports, "init");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private JsValue Eval(string source, string filename)
    {
        var src = QuickJs.AllocUtf8(source, out nuint len);
        var file = QuickJs.AllocUtf8(filename, out _);
        try { return QuickJs.Eval(_ctx, src, len, file, QuickJs.EvalTypeGlobal); }
        finally { QuickJs.Free(src); QuickJs.Free(file); }
    }

    private void InjectContext(string contextJson)
    {
        var json = QuickJs.AllocUtf8(contextJson, out nuint len);
        var file = QuickJs.AllocUtf8("<dp-context>", out _);
        try
        {
            var wrapper = QuickJs.ParseJson(_ctx, json, len, file);
            if (QuickJs.IsException(wrapper))
                throw new InvalidOperationException("dp context invalid: " + QuickJs.ConsumeException(_ctx));
            // contextJson 形如 {"dp":{...}}；取内层 dp 对象注入为 globalThis.dp。
            // 中间值不 FreeValue：交给 runtime 销毁时统一回收（见 Dispose 说明）。
            var dpValue = QuickJs.GetPropertyStr(_ctx, wrapper, QuickJs.Utf8Name("dp"));
            if (QuickJs.IsException(dpValue))
                throw new InvalidOperationException("dp context missing dp: " + QuickJs.ConsumeException(_ctx));
            var global = QuickJs.GetGlobalObject(_ctx);
            QuickJs.SetPropertyStr(_ctx, global, QuickJs.Utf8Name("dp"), dpValue);
        }
        finally { QuickJs.Free(json); QuickJs.Free(file); }

        // Performance 能力：Core 已把节流后的系统快照放入 dp.perfData，
        // 这里包一层 dp.perf.snapshot() 函数，脚本以"主动调用"形态读取，
        // 不做脚本→Core 的反向 IPC（单管道串行会死锁）。
        InstallPerfBridge();
    }

    private void InstallPerfBridge()
    {
        const string bootstrap =
            "(function(){if(typeof dp!=='undefined'&&dp&&dp.perfData){" +
            "var d=dp.perfData;dp.perf={snapshot:function(){return d;}};" +
            "}})()";
        var result = Eval(bootstrap, "<dp-perf-bridge>");
        if (QuickJs.IsException(result))
            throw new InvalidOperationException("perf bridge error: " + QuickJs.ConsumeException(_ctx));
        QuickJs.FreeValue(_ctx, result);
    }

    private JsValue GetFunction(JsValue obj, string name)
    {
        var fn = QuickJs.GetPropertyStr(_ctx, obj, QuickJs.Utf8Name(name));
        if (QuickJs.IsException(fn)) { QuickJs.ConsumeException(_ctx); return QuickJs.Undefined(); }
        return fn; // 保留引用，生命周期与 runtime 相同
    }

    private bool IsFunction(JsValue v) => v.Tag == JsTagObject;

    public void UpdateContext(string contextJson) => InjectContext(contextJson);

    public string? Init()
    {
        if (!IsFunction(_init)) return null;
        return CallExport(_init, Array.Empty<string>());
    }

    public string Tick()
    {
        if (!IsFunction(_onTick)) return "{\"title\":\"\",\"items\":[]}";
        return CallExport(_onTick, Array.Empty<string>()) ?? "{\"title\":\"\",\"items\":[]}";
    }

    public string? Command(string id)
    {
        if (!IsFunction(_onCommand)) return null;
        return CallExport(_onCommand, new[] { id });
    }

    private string? CallExport(JsValue fn, string[] args)
    {
        _currentDeadline = Environment.TickCount64 + _budgetMs;
        var argv = IntPtr.Zero;
        var argValues = new JsValue[args.Length];
        if (args.Length > 0)
        {
            int size = Marshal.SizeOf<JsValue>();
            argv = Marshal.AllocHGlobal(args.Length * size);
            for (int i = 0; i < args.Length; i++)
            {
                argValues[i] = FromString(args[i]);
                Marshal.StructureToPtr(argValues[i], IntPtr.Add(argv, i * size), false);
            }
        }
        try
        {
            var result = QuickJs.Call(_ctx, fn, QuickJs.Undefined(), args.Length, argv);
            if (QuickJs.IsException(result))
                throw new InvalidOperationException("script call error: " + QuickJs.ConsumeException(_ctx));
            try
            {
                var json = QuickJs.JsonStringify(_ctx, result, QuickJs.Undefined(), QuickJs.Undefined());
                if (QuickJs.IsException(json))
                    throw new InvalidOperationException("json stringify error: " + QuickJs.ConsumeException(_ctx));
                try { return QuickJs.ReadString(_ctx, json); }
                finally { QuickJs.FreeValue(_ctx, json); }
            }
            finally { QuickJs.FreeValue(_ctx, result); }
        }
        finally
        {
            foreach (var v in argValues) QuickJs.FreeValue(_ctx, v);
            if (argv != IntPtr.Zero) Marshal.FreeHGlobal(argv);
            _currentDeadline = long.MaxValue;
        }
    }

    private JsValue FromString(string value)
    {
        var p = QuickJs.AllocUtf8(value, out nuint len);
        try { return NewStringLen(_ctx, p, len); }
        finally { QuickJs.Free(p); }
    }

    [DllImport("quickjs", EntryPoint = "JS_NewStringLen")]
    private static extern JsValue NewStringLen(IntPtr ctx, IntPtr str, nuint len);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _currentDeadline = long.MaxValue;
        // 注意：QuickJS 的引用计数与 GC 断言对跨 P/Invoke 的手动管理极敏感。
        // 采用"由进程退出统一回收"策略：宿主子进程生命周期短，unload 仅丢弃托管引用，
        // 不显式 FreeContext/FreeRuntime，避免 gc_obj_list 非空断言导致进程崩溃。
        // 内存上限仍由 JS_SetMemoryLimit 约束，不会无界增长。
    }
}
