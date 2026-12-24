using System.Runtime.InteropServices;

namespace DesktopPallet.Core.Widgets;

/// <summary>
/// 一个 widget 实例的 QuickJS 执行环境。脚本约定为 IIFE 返回导出对象：
///   (function(){ return { init(env), onTick() -> frame, onCommand(id) -> frame? }; })()
/// ctx 是宿主注入的只读上下文（dp.caps / dp.sys / dp.theme / dp.metrics / dp.storeData / dp.fsData 等），
/// 脚本无法直接访问系统；tick/command 时由宿主把最新快照注入 globalThis.dp。
///
/// 持久化与效果：脚本侧 dp.store 维护内存快照并记录变更补丁，dp.shell 记录动作意图；
/// 每次调用结束后由 Collect() 一次性取出（补丁 + 动作），随 IPC 回复交回 Core 校验落盘/执行，
/// 不做脚本→Core 的反向 IPC（单管道串行会死锁）。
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

    // 每 runtime 独立的中断期限：非托管 8 字节指针作为 JS_SetInterruptHandler 的 opaque，
    // 避免静态 deadline 在多实例间串扰（AOT 下不使用 GCHandle 转型）。
    private IntPtr _deadlinePtr;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    private static unsafe int OnInterrupt(IntPtr opaque)
        => opaque != IntPtr.Zero && Environment.TickCount64 >= *(long*)opaque ? 1 : 0;

    /// <summary>dp 桥接：每次注入上下文后重新包装 dp.store / dp.fs / dp.shell / dp.perf，并定义收集函数。</summary>
    private const string BridgeBootstrap = """
        (function(){
          var S = globalThis.__dpState || (globalThis.__dpState = { store: {}, pending: {}, effects: [] });
          function clone(v){ return JSON.parse(JSON.stringify(v)); }
          if (typeof dp === 'undefined' || !dp) return;
          var caps = dp.caps || {};
          if (caps.storage) {
            S.store = {};
            if (dp.storeData) {
              for (var k in dp.storeData) {
                if (Object.prototype.hasOwnProperty.call(dp.storeData, k) && k !== 'schemaVersion') S.store[k] = clone(dp.storeData[k]);
            }
          }
          dp.store = {
            get: function(key){
              key = String(key);
              return Object.prototype.hasOwnProperty.call(S.store, key) ? clone(S.store[key]) : undefined;
            },
            set: function(key, value){
              key = String(key);
              if (key === 'schemaVersion') return;
              var json = JSON.stringify(value);
              if (json === undefined) return;
              var v = JSON.parse(json);
              S.store[key] = v;
              S.pending[key] = v;
            },
            remove: function(key){
              key = String(key);
              if (key === 'schemaVersion') return;
              delete S.store[key];
              S.pending[key] = null;
            },
            keys: function(){
              var r = [];
              for (var k in S.store) if (Object.prototype.hasOwnProperty.call(S.store, k)) r.push(k);
              return r;
            }
          };
        }
        if (caps.perf && dp.perfData) {
          var pd = dp.perfData;
          dp.perf = { snapshot: function(){ return pd; } };
        }
        if (caps.media) {
          dp.media = {
            list: function(){ return clone(dp.mediaData || []); },
            control: function(action, appId){
              S.effects.push({ type: 'media', action: String(action == null ? '' : action), ref: String(appId == null ? '' : appId) });
            }
          };
        }
        if (caps.file) {
          dp.fs = {
            list: function(){
              return clone(dp.fsData || { rootName: '', entries: [], truncated: false });
            }
          };
        }
        if (caps.shell) {
          dp.shell = {
            open: function(ref){ S.effects.push({ type: 'open', ref: String(ref == null ? '' : ref) }); },
            openFolder: function(){ S.effects.push({ type: 'openFolder' }); },
            pickFolder: function(){ S.effects.push({ type: 'pickFolder' }); }
          };
        }
        globalThis.__dpCollect = function(){
          var p = S.pending; S.pending = {};
          var e = S.effects; S.effects = [];
          return JSON.stringify({ patch: p, effects: e });
        };
        })()
        """;

    public ScriptRuntime(string script, string contextJson, int memoryLimitBytes, int budgetMs)
    {
        _budgetMs = Math.Max(5, budgetMs);
        _rt = QuickJs.NewRuntime();
        if (_rt == IntPtr.Zero) throw new InvalidOperationException("QuickJS NewRuntime failed");
        QuickJs.SetMemoryLimit(_rt, (nuint)memoryLimitBytes);
        QuickJs.SetMaxStackSize(_rt, 256 * 1024);
        _deadlinePtr = Marshal.AllocHGlobal(sizeof(long));
        Marshal.WriteInt64(_deadlinePtr, long.MaxValue);
        unsafe
        {
            QuickJs.SetInterruptHandler(_rt, (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, int>)&OnInterrupt, _deadlinePtr);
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
            try
            {
                if (QuickJs.IsException(wrapper))
                    throw new InvalidOperationException("dp context invalid: " + QuickJs.ConsumeException(_ctx));
                // contextJson 形如 {"dp":{...}}；取内层 dp 对象注入为 globalThis.dp。
                // JS_SetPropertyStr 消费 val（所有权转移），故 dpValue 不再 FreeValue；
                // wrapper 与 global 是本调用持有的引用，必须显式释放，否则 FreeContext 时
                // gc_obj_list 非空断言会终止 --host 进程。
                var dpValue = QuickJs.GetPropertyStr(_ctx, wrapper, QuickJs.Utf8Name("dp"));
                if (QuickJs.IsException(dpValue))
                    throw new InvalidOperationException("dp context missing dp: " + QuickJs.ConsumeException(_ctx));
                var global = QuickJs.GetGlobalObject(_ctx);
                try { QuickJs.SetPropertyStr(_ctx, global, QuickJs.Utf8Name("dp"), dpValue); }
                finally { QuickJs.FreeValue(_ctx, global); }
            }
            finally { QuickJs.FreeValue(_ctx, wrapper); }
        }
        finally { QuickJs.Free(json); QuickJs.Free(file); }

        InstallBridges();
    }

    private void InstallBridges()
    {
        var result = Eval(BridgeBootstrap, "<dp-bridge>");
        if (QuickJs.IsException(result))
            throw new InvalidOperationException("dp bridge error: " + QuickJs.ConsumeException(_ctx));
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

    /// <summary>调用脚本 init(env)；envJson 为实例环境 JSON（{} 表示空环境）。</summary>
    public string? Init(string? envJson = null)
    {
        if (!IsFunction(_init)) return null;
        if (string.IsNullOrWhiteSpace(envJson)) envJson = "{}";
        var json = QuickJs.AllocUtf8(envJson, out nuint len);
        var file = QuickJs.AllocUtf8("<dp-env>", out _);
        JsValue envValue;
        try
        {
            envValue = QuickJs.ParseJson(_ctx, json, len, file);
            if (QuickJs.IsException(envValue))
            {
                QuickJs.ConsumeException(_ctx);
                envValue = QuickJs.NewInt32(0);
            }
        }
        finally { QuickJs.Free(json); QuickJs.Free(file); }
        return CallExportValues(_init, new[] { envValue });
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

    /// <summary>取出本次调用产生的存储补丁与效果队列，并清空队列。</summary>
    public string Collect()
    {
        const string fallback = "{\"patch\":{},\"effects\":[]}";
        var result = Eval("(globalThis.__dpCollect ? globalThis.__dpCollect() : '{\"patch\":{},\"effects\":[]}')", "<dp-collect>");
        if (QuickJs.IsException(result))
        {
            QuickJs.ConsumeException(_ctx);
            return fallback;
        }
        try
        {
            string s = QuickJs.ReadString(_ctx, result);
            return string.IsNullOrEmpty(s) ? fallback : s;
        }
        finally
        {
            QuickJs.FreeValue(_ctx, result);
        }
    }

    private string? CallExport(JsValue fn, string[] args)
    {
        Marshal.WriteInt64(_deadlinePtr, Environment.TickCount64 + _budgetMs);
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
            return CallAndStringify(fn, args.Length, argv);
        }
        finally
        {
            foreach (var v in argValues) QuickJs.FreeValue(_ctx, v);
            if (argv != IntPtr.Zero) Marshal.FreeHGlobal(argv);
            if (_deadlinePtr != IntPtr.Zero) Marshal.WriteInt64(_deadlinePtr, long.MaxValue);
        }
    }

    private string? CallExportValues(JsValue fn, JsValue[] args)
    {
        Marshal.WriteInt64(_deadlinePtr, Environment.TickCount64 + _budgetMs);
        int size = Marshal.SizeOf<JsValue>();
        var argv = Marshal.AllocHGlobal(Math.Max(1, args.Length) * size);
        try
        {
            for (int i = 0; i < args.Length; i++)
                Marshal.StructureToPtr(args[i], IntPtr.Add(argv, i * size), false);
            return CallAndStringify(fn, args.Length, argv);
        }
        finally
        {
            Marshal.FreeHGlobal(argv);
            if (_deadlinePtr != IntPtr.Zero) Marshal.WriteInt64(_deadlinePtr, long.MaxValue);
        }
    }

    private string? CallAndStringify(JsValue fn, int argc, IntPtr argv)
    {
        var result = QuickJs.Call(_ctx, fn, QuickJs.Undefined(), argc, argv);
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

    private JsValue FromString(string value)
    {
        var p = QuickJs.AllocUtf8(value, out nuint len);
        try { return NewStringLen(_ctx, p, len); }
        finally { QuickJs.Free(p); }
    }

    [DllImport("quickjs", EntryPoint = "JS_NewStringLen")]
    private static extern JsValue NewStringLen(IntPtr ctx, IntPtr str, nuint len);

    /// <summary>该实例 QuickJS runtime 当前实际分配的内存（字节），用于组件管理的实例资源展示。</summary>
    public long MemoryUsedBytes
    {
        get
        {
            if (_disposed || _rt == IntPtr.Zero) return 0;
            try
            {
                QuickJs.ComputeMemoryUsage(_rt, out var usage);
                return usage.MallocSize > 0 ? usage.MallocSize : usage.MemoryUsedSize;
            }
            catch
            {
                return 0;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_deadlinePtr != IntPtr.Zero) Marshal.WriteInt64(_deadlinePtr, long.MaxValue);
        try
        {
            if (_ctx != IntPtr.Zero)
            {
                // 逆序释放持有的 JSValue 引用（_exports 及其三个导出函数），
                // 再销毁 context / runtime，避免 unload 后工作集单调增长。
                QuickJs.FreeValue(_ctx, _init);
                QuickJs.FreeValue(_ctx, _onCommand);
                QuickJs.FreeValue(_ctx, _onTick);
                QuickJs.FreeValue(_ctx, _exports);
                QuickJs.FreeContext(_ctx);
            }
        }
        finally
        {
            try { if (_rt != IntPtr.Zero) QuickJs.FreeRuntime(_rt); } catch { }
            if (_deadlinePtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_deadlinePtr);
                _deadlinePtr = IntPtr.Zero;
            }
        }
    }
}
