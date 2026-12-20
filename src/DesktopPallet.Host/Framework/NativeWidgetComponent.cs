using System.Runtime.InteropServices;
using System.Text;
using DesktopPallet.Core.Widgets;

namespace DesktopPallet.Host.Framework;

/// <summary>
/// 外部原生 widget 的托管适配器：把稳定的 C ABI 函数指针包装成 IWidgetComponent。
/// 字符串统一走"调用方提供缓冲区"约定（UTF-8），JSON 走源生成上下文。
/// </summary>
internal sealed unsafe class NativeWidgetComponent : IWidgetComponent
{
    private readonly nint _lib;
    private readonly WidgetDescriptor _descriptor;
    private readonly WidgetCapability _granted;

    // dpw_init(const char* ctx, int len) -> int（0 成功，负错误）
    private readonly delegate* unmanaged[Cdecl]<byte*, int, int> _init;
    // dpw_frame(char* buf, int cap) -> int（写入字节数或负错误）
    private readonly delegate* unmanaged[Cdecl]<byte*, int, int> _frame;
    // dpw_invoke(const char* cmd, int len, char* buf, int cap) -> int
    private readonly delegate* unmanaged[Cdecl]<byte*, int, byte*, int, int> _invoke;
    // dpw_config(const char* cfg, int len) -> int
    private readonly delegate* unmanaged[Cdecl]<byte*, int, int> _config;
    private readonly nint _shutdown;
    // dpw_canvas_draw(const char* req, int len, char* out, int cap) -> int（ABI 2 可选导出）
    private readonly delegate* unmanaged[Cdecl]<byte*, int, byte*, int, int> _canvasDraw;

    private readonly object _gate = new();
    private bool _disposed;

    public WidgetDescriptor Descriptor => _descriptor;
    public bool SupportsCanvas => _canvasDraw != null && (_granted & WidgetCapability.Canvas) != 0;

    public string IsolationTier => WidgetIsolation.InProc;
    public string Publisher => "";
    public string Fingerprint => "";
    public string Version => "";

    private NativeWidgetComponent(
        nint lib,
        WidgetDescriptor descriptor,
        WidgetCapability granted,
        delegate* unmanaged[Cdecl]<byte*, int, int> init,
        delegate* unmanaged[Cdecl]<byte*, int, int> frame,
        delegate* unmanaged[Cdecl]<byte*, int, byte*, int, int> invoke,
        delegate* unmanaged[Cdecl]<byte*, int, int> config,
        nint shutdown,
        delegate* unmanaged[Cdecl]<byte*, int, byte*, int, int> canvasDraw)
    {
        _lib = lib;
        _descriptor = descriptor;
        _granted = granted;
        _init = init;
        _frame = frame;
        _invoke = invoke;
        _config = config;
        _shutdown = shutdown;
        _canvasDraw = canvasDraw;
    }

    /// <summary>
    /// 从已加载动态库创建组件：绑定导出、校验 ABI 版本区间、读取描述、授予能力并初始化。
    /// 任一环节失败返回 null 并确保不泄漏库句柄。
    /// </summary>
    public static NativeWidgetComponent? TryCreate(nint lib, WidgetHostContext hostContext, Action<string>? log = null)
    {
        try
        {
            var abiFn = (delegate* unmanaged[Cdecl]<int>)NativeLibrary.GetExport(lib, WidgetAbi.ExportAbiVersion);
            int abi = abiFn();
            if (abi < WidgetAbi.MinSupportedVersion || abi > WidgetAbi.Version)
            {
                log?.Invoke($"widget ABI unsupported: {abi} not in [{WidgetAbi.MinSupportedVersion}, {WidgetAbi.Version}]");
                return null;
            }

            var describeFn = (delegate* unmanaged[Cdecl]<byte*, int, int>)NativeLibrary.GetExport(lib, WidgetAbi.ExportDescribe);
            string describeJson = WidgetJson.InvokeBuffer(describeFn);
            var descriptor = WidgetJson.Deserialize(describeJson, WidgetJsonContext.Default.WidgetDescriptor);
            if (descriptor == null || string.IsNullOrWhiteSpace(descriptor.Id))
            {
                log?.Invoke("widget describe invalid: empty descriptor");
                return null;
            }
            descriptor.Normalize();

            var initFn = (delegate* unmanaged[Cdecl]<byte*, int, int>)NativeLibrary.GetExport(lib, WidgetAbi.ExportInit);
            var frameFn = (delegate* unmanaged[Cdecl]<byte*, int, int>)NativeLibrary.GetExport(lib, WidgetAbi.ExportFrame);
            var invokeFn = (delegate* unmanaged[Cdecl]<byte*, int, byte*, int, int>)NativeLibrary.GetExport(lib, WidgetAbi.ExportInvoke);
            var configFn = (delegate* unmanaged[Cdecl]<byte*, int, int>)NativeLibrary.GetExport(lib, WidgetAbi.ExportConfig);

            nint shutdownFn = 0;
            try
            {
                shutdownFn = NativeLibrary.GetExport(lib, WidgetAbi.ExportShutdown);
            }
            catch (EntryPointNotFoundException)
            {
                // dpw_shutdown 为可选导出
            }

            // dpw_canvas_draw 为 ABI 2 可选导出：缺失即视为仅支持 display-list
            delegate* unmanaged[Cdecl]<byte*, int, byte*, int, int> canvasDraw = null;
            if (NativeLibrary.TryGetExport(lib, WidgetAbi.ExportCanvasDraw, out nint canvasAddr))
            {
                canvasDraw = (delegate* unmanaged[Cdecl]<byte*, int, byte*, int, int>)canvasAddr;
            }

            // 能力取交集：widget 声明 ∩ core 授予，防止越权
            var granted = descriptor.Capabilities & hostContext.GrantedCapabilities;
            var effectiveHost = new WidgetHostContext
            {
                AbiVersion = WidgetAbi.Version,
                DataDirectory = hostContext.DataDirectory,
                Theme = hostContext.Theme,
                DpiScale = hostContext.DpiScale,
                GrantedCapabilities = granted,
            };

            var component = new NativeWidgetComponent(lib, descriptor, granted, initFn, frameFn, invokeFn, configFn, shutdownFn, canvasDraw);

            string ctxJson = WidgetJson.Serialize(effectiveHost, WidgetJsonContext.Default.WidgetHostContext);
            byte[] ctxBytes = Encoding.UTF8.GetBytes(ctxJson);
            int initResult;
            fixed (byte* p = ctxBytes)
            {
                initResult = initFn(p, ctxBytes.Length);
            }
            if (initResult < 0)
            {
                log?.Invoke($"widget {descriptor.Id} init failed: {initResult}");
                component.Dispose();
                return null;
            }
            return component;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or BadImageFormatException or DllNotFoundException)
        {
            log?.Invoke("widget bind failed: " + ex.Message);
            return null;
        }
    }

    public WidgetFrame GetFrame()
    {
        lock (_gate)
        {
            if (_disposed) return new WidgetFrame { Title = _descriptor.DisplayName };
            try
            {
                string json = WidgetJson.InvokeBuffer(_frame);
                var frame = WidgetJson.Deserialize(json, WidgetJsonContext.Default.WidgetFrame);
                return frame ?? new WidgetFrame { Title = _descriptor.DisplayName };
            }
            catch
            {
                return new WidgetFrame { Title = _descriptor.DisplayName, Status = "frame error" };
            }
        }
    }

    public WidgetResult Invoke(WidgetCommand command)
    {
        lock (_gate)
        {
            if (_disposed) return new WidgetResult { Handled = false };
            if ((_granted & WidgetCapability.Interact) == 0)
                return new WidgetResult { Handled = false, Message = "interaction not granted" };
            try
            {
                string cmdJson = WidgetJson.Serialize(command, WidgetJsonContext.Default.WidgetCommand);
                string outJson = WidgetJson.InvokeBufferIn(_invoke, cmdJson);
                if (outJson.Length == 0) return new WidgetResult { Handled = true };
                var result = WidgetJson.Deserialize(outJson, WidgetJsonContext.Default.WidgetResult);
                return result ?? new WidgetResult { Handled = true };
            }
            catch (Exception ex)
            {
                return new WidgetResult { Handled = false, Message = ex.Message };
            }
        }
    }

    public bool UpdateConfig(string configJson)
    {
        lock (_gate)
        {
            if (_disposed) return false;
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(configJson ?? "{}");
                fixed (byte* p = bytes)
                {
                    return _config(p, bytes.Length) >= 0;
                }
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 直接调用 dpw_canvas_draw（不做共享内存管理）：请求中的 MapName 由调用方填好。
    /// 沙箱子进程（WidgetHostRunner）与 inproc 路径共用。
    /// </summary>
    public WidgetCanvasReply? InvokeCanvasRaw(WidgetCanvasRequest request)
    {
        lock (_gate)
        {
            if (_disposed || !SupportsCanvas) return null;
            try
            {
                string reqJson = WidgetJson.Serialize(request, WidgetJsonContext.Default.WidgetCanvasRequest);
                string outJson = WidgetJson.InvokeBufferIn(_canvasDraw, reqJson);
                if (outJson.Length == 0) return null;
                return WidgetJson.Deserialize(outJson, WidgetJsonContext.Default.WidgetCanvasReply);
            }
            catch
            {
                return null;
            }
        }
    }

    public CanvasRenderResult? RenderCanvas(int width, int height, double dpiScale, string theme, long sequence)
    {
        lock (_gate)
        {
            if (_disposed || !SupportsCanvas) return null;
            CanvasSurface? surface = null;
            try
            {
                // 进程内自绘（仅宿主内置/子进程内绑定路径）：无 AppContainer SID，仅宿主自身可访问
                surface = CanvasSurface.Create(width, height, "");
                var request = new WidgetCanvasRequest
                {
                    Width = width,
                    Height = height,
                    DpiScale = dpiScale,
                    Theme = theme,
                    MapName = surface.Name,
                    Sequence = sequence,
                };
                var reply = InvokeCanvasRaw(request);
                if (reply == null) return new CanvasRenderResult { Reply = new WidgetCanvasReply { Ok = false, Message = "canvas call failed" } };
                if (!reply.Ok || reply.Unchanged)
                {
                    return new CanvasRenderResult { Reply = reply, Pixels = null };
                }
                var pixels = new byte[width * height * 4];
                surface.CopyTo(pixels);
                return new CanvasRenderResult { Reply = reply, Pixels = pixels };
            }
            catch (Exception ex)
            {
                return new CanvasRenderResult { Reply = new WidgetCanvasReply { Ok = false, Message = ex.Message } };
            }
            finally
            {
                surface?.Dispose();
            }
        }
    }

    public void StopWorker()
    {
        // inproc 组件无法安全卸载原生库（静态回调可能残留），仅保持常驻
    }

    public void Dispose()
    {
        if (_disposed) return;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_shutdown != 0)
            {
                try { ((delegate* unmanaged[Cdecl]<void>)_shutdown)(); } catch { }
            }
            try { NativeLibrary.Free(_lib); } catch { }
        }
    }
}
