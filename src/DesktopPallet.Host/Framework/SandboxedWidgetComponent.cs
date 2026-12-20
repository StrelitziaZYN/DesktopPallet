using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Native;

namespace DesktopPallet.Host.Framework;

/// <summary>
/// 沙箱组件的宿主侧代理：组件（原生 DLL）运行在独立的 AppContainer 子进程中，
/// 由 Job Object 限制资源与生命周期（父进程退出/关闭句柄即整树终止），
/// 通过命名管道交换 JSON 消息（init/frame/invoke/config/canvas/shutdown）。
/// 组件进程不接触窗口与桌面；display-list 帧由 core 渲染代理绘制，自绘帧经共享内存画布回传。
///
/// 隔离：统一 AppContainer（按组件专属 SID），网络仅在清单声明且宿主授予 Network 能力时附加 internetClient。
///
/// 懒启动：构造时仅依据签名清单建立描述符，不创建子进程；
/// 只有首次取帧/交互/绘制时才真正启动隔离进程，未被配置使用的组件零资源占用；
/// StopWorker 可在关闭组件时回收子进程，再次使用时自动重启。
/// </summary>
internal sealed class SandboxedWidgetComponent : IWidgetComponent
{
    private readonly string _dllPath;
    private readonly WidgetHostContext _hostContext;
    private readonly WidgetPackageManifest _manifest;
    private readonly string _appContainerSid;
    private readonly bool _networkGranted;
    private readonly string _fingerprint;
    private readonly string _publisher;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private Process? _process;
    private NamedPipeServerStream? _pipe;
    private IntPtr _job;
    private WidgetDescriptor _descriptor;
    private CanvasSurface? _canvas;
    private int _childLogOffset;
    private bool _started;
    private bool _disposed;

    public WidgetDescriptor Descriptor
    {
        get { lock (_gate) { return _descriptor; } }
    }

    public string IsolationTier => WidgetIsolation.AppContainer;
    public string Publisher => _publisher;
    public string Fingerprint => _fingerprint;
    public string Version => _manifest.Version;

    public bool SupportsCanvas
    {
        get
        {
            lock (_gate)
            {
                return (_descriptor.Capabilities & WidgetCapability.Canvas) != 0;
            }
        }
    }

    private SandboxedWidgetComponent(string dllPath, WidgetHostContext hostContext, WidgetPackageManifest manifest,
        string appContainerSid, string fingerprint, string publisher, Action<string>? log)
    {
        _dllPath = dllPath;
        _hostContext = hostContext;
        _manifest = manifest;
        _appContainerSid = appContainerSid;
        _fingerprint = fingerprint;
        _publisher = publisher;
        _log = log;
        // 网络：清单声明 + 宿主授予，二者缺一不可（未声明即零网络出口）
        _networkGranted = (manifest.Capabilities & WidgetCapability.Network) != 0
                          && (hostContext.GrantedCapabilities & WidgetCapability.Network) != 0;
        _descriptor = FromManifest(manifest, hostContext);
    }

    public static SandboxedWidgetComponent? TryCreate(string dllPath, WidgetHostContext hostContext,
        WidgetPackageManifest manifest, string fingerprint, string publisher, Action<string>? log = null)
    {
        try
        {
            if (!Isolation.TryGetAppContainerSidString(manifest.Id, out string sid, out string sidError))
            {
                log?.Invoke($"appcontainer unavailable for {manifest.Id}: {sidError}");
                return null;
            }
            return new SandboxedWidgetComponent(dllPath, hostContext, manifest, sid, fingerprint, publisher, log);
        }
        catch (Exception ex)
        {
            log?.Invoke($"sandbox create failed: {ex.Message}");
            return null;
        }
    }

    private static WidgetDescriptor FromManifest(WidgetPackageManifest m, WidgetHostContext ctx) => new WidgetDescriptor
    {
        Id = m.Id,
        DisplayName = string.IsNullOrWhiteSpace(m.Name) ? m.Id : m.Name,
        Kind = string.IsNullOrWhiteSpace(m.Kind) ? "generic" : m.Kind,
        AbiVersion = WidgetAbi.Version,
        Capabilities = m.Capabilities & ctx.GrantedCapabilities,
        Columns = m.Columns,
        Rows = m.Rows,
        IntervalMs = m.IntervalMs,
    }.Normalize();

    /// <summary>启动子进程并完成握手；调用方必须持有 _gate。</summary>
    private bool EnsureStartedLocked()
    {
        if (_started) return true;
        if (_disposed) return false;

        Process? process = null;
        NamedPipeServerStream? pipe = null;
        IntPtr job = IntPtr.Zero;
        try
        {
            string exe = Environment.ProcessPath ?? throw new InvalidOperationException("cannot resolve current executable path");

            string logDir = WidgetSandboxPrep.LogDirectory(_manifest.Id);
            if (!WidgetSandboxPrep.EnsureReady(_manifest.Id, exe, _dllPath, _hostContext.DataDirectory, logDir, _log, out _, out string prepError))
            {
                throw new InvalidOperationException("sandbox prep failed: " + prepError);
            }
            string logFile = Path.Combine(logDir, "widget-host.log");

            string pipeName = "DesktopPallet.Widget." + Guid.NewGuid().ToString("N");
            pipe = Isolation.CreateSecurePipeServer(pipeName, _appContainerSid);

            process = Isolation.SpawnWidgetHost(exe, _dllPath, pipeName, _manifest.Id, _networkGranted, logFile, out string spawnError);
            if (process == null)
            {
                throw new InvalidOperationException("spawn failed: " + spawnError);
            }

            job = TryCreateJob(process);

            var connect = pipe.WaitForConnectionAsync();
            if (connect.Wait(10_000))
            {
                _log?.Invoke($"widget host connected: {_manifest.Id}");
            }
            else
            {
                string state;
                try { state = process.HasExited ? $"exited code={process.ExitCode}" : "still running"; }
                catch { state = "unknown"; }
                throw new TimeoutException($"widget host pipe connect timeout ({state})");
            }

            string ctxJson = WidgetJson.Serialize(_hostContext, WidgetJsonContext.Default.WidgetHostContext);
            WidgetIpcChannel.WriteMessage(pipe, new WidgetIpcMessage { Op = "init", Payload = ctxJson });
            var reply = WidgetIpcChannel.ReadMessage(pipe);
            DrainChildLog(reply);
            if (reply == null || !reply.Ok)
            {
                throw new InvalidOperationException("widget host init failed: " + (reply?.Error ?? "no reply"));
            }
            // 以组件自描述为准（清单字段仅用于启动前注册/权限裁决）
            try
            {
                var actual = WidgetJson.Deserialize(reply.Payload, WidgetJsonContext.Default.WidgetDescriptor);
                if (actual != null && !string.IsNullOrWhiteSpace(actual.Id))
                {
                    actual.Normalize();
                    // 能力取交集，避免清单与自描述不一致导致越权
                    actual.Capabilities &= _manifest.Capabilities;
                    _descriptor = actual;
                }
            }
            catch { /* 保留清单描述符 */ }

            _process = process;
            _pipe = pipe;
            _job = job;
            _started = true;
            _log?.Invoke($"sandbox ready: {_descriptor.Id} pid={process.Id} tier={WidgetIsolation.AppContainer} network={_networkGranted}");
            return true;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"sandbox start failed for {_manifest.Id}: {ex.Message}");
            DumpChildTempLog();
            try { if (pipe != null) pipe.Dispose(); } catch { }
            try { if (process != null && !process.HasExited) process.Kill(); } catch { }
            try { if (process != null) process.Dispose(); } catch { }
            if (job != IntPtr.Zero) Win32.CloseJobHandle(job);
            return false;
        }
    }

    /// <summary>启动失败时读取子进程写在每组件日志目录里的兜底日志，按偏移只读增量。</summary>
    private void DumpChildTempLog()
    {
        try
        {
            string path = Path.Combine(WidgetSandboxPrep.LogDirectory(_manifest.Id), "widget-host.log");
            if (!File.Exists(path)) return;
            string all = File.ReadAllText(path);
            int skip = _childLogOffset;
            if (all.Length <= skip) return;
            foreach (string line in all[skip..].Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                _log?.Invoke($"[widget-host {_manifest.Id}] {line.TrimEnd('\r')}");
            }
            _childLogOffset = all.Length;
        }
        catch { }
    }

    /// <summary>把子进程随回复回传的诊断日志写入宿主日志。</summary>
    private void DrainChildLog(WidgetIpcMessage? message)
    {
        if (message == null || string.IsNullOrEmpty(message.Log)) return;
        foreach (string line in message.Log.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            _log?.Invoke($"[widget-host {_manifest.Id}] {line.TrimEnd('\r')}");
        }
    }

    private static IntPtr TryCreateJob(Process process)
    {
        IntPtr job = Win32.CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return IntPtr.Zero;
        try
        {
            var info = new Win32.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags =
                Win32.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                | Win32.JOB_OBJECT_LIMIT_ACTIVE_PROCESS
                | Win32.JOB_OBJECT_LIMIT_PROCESS_MEMORY;
            info.BasicLimitInformation.ActiveProcessLimit = 1;
            info.ProcessMemoryLimit = (nuint)(512UL * 1024 * 1024);
            int size = Marshal.SizeOf<Win32.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                Win32.SetInformationJobObject(job, Win32.JobObjectExtendedLimitInformation, ptr, (uint)size);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
            Win32.AssignProcessToJobObject(job, process.Handle);
            return job;
        }
        catch
        {
            Win32.CloseJobHandle(job);
            return IntPtr.Zero;
        }
    }

    private WidgetIpcMessage? Request(string op, string payload = "")
    {
        try
        {
            if (_pipe == null) return new WidgetIpcMessage { Ok = false, Error = "pipe not connected" };
            WidgetIpcChannel.WriteMessage(_pipe, new WidgetIpcMessage { Op = op, Payload = payload });
            var reply = WidgetIpcChannel.ReadMessage(_pipe);
            DrainChildLog(reply);
            return reply;
        }
        catch (Exception ex)
        {
            return new WidgetIpcMessage { Ok = false, Error = "widget tool call failed: " + ex.Message };
        }
    }

    public WidgetFrame GetFrame()
    {
        lock (_gate)
        {
            if (_disposed) return new WidgetFrame { Title = _descriptor.DisplayName };
            if (!EnsureStartedLocked())
                return new WidgetFrame { Title = _descriptor.DisplayName, Status = "sandbox unavailable" };
            var reply = Request("frame");
            if (reply == null || !reply.Ok)
                return new WidgetFrame { Title = _descriptor.DisplayName, Status = reply?.Error ?? "frame error" };
            var frame = WidgetJson.Deserialize(reply.Payload, WidgetJsonContext.Default.WidgetFrame);
            return frame ?? new WidgetFrame { Title = _descriptor.DisplayName };
        }
    }

    public WidgetResult Invoke(WidgetCommand command)
    {
        lock (_gate)
        {
            if (_disposed) return new WidgetResult { Handled = false };
            if ((_descriptor.Capabilities & WidgetCapability.Interact) == 0)
                return new WidgetResult { Handled = false, Message = "interaction not granted" };
            if (!EnsureStartedLocked())
                return new WidgetResult { Handled = false, Message = "sandbox unavailable" };
            string payload = WidgetJson.Serialize(command, WidgetJsonContext.Default.WidgetCommand);
            var reply = Request("invoke", payload);
            if (reply == null || !reply.Ok)
                return new WidgetResult { Handled = false, Message = reply?.Error ?? "invoke failed" };
            if (string.IsNullOrEmpty(reply.Payload)) return new WidgetResult { Handled = true };
            var result = WidgetJson.Deserialize(reply.Payload, WidgetJsonContext.Default.WidgetResult);
            return result ?? new WidgetResult { Handled = true };
        }
    }

    public bool UpdateConfig(string configJson)
    {
        lock (_gate)
        {
            if (_disposed) return false;
            if (!EnsureStartedLocked()) return false;
            var reply = Request("config", configJson ?? "{}");
            return reply != null && reply.Ok;
        }
    }

    public CanvasRenderResult? RenderCanvas(int width, int height, double dpiScale, string theme, long sequence)
    {
        lock (_gate)
        {
            if (_disposed || !SupportsCanvas) return null;
            if (!EnsureStartedLocked())
                return new CanvasRenderResult { Reply = new WidgetCanvasReply { Ok = false, Message = "sandbox unavailable" } };
            try
            {
                if (_canvas == null || _canvas.Width != width || _canvas.Height != height)
                {
                    _canvas?.Dispose();
                    _canvas = CanvasSurface.Create(width, height, _appContainerSid);
                }
                var request = new WidgetCanvasRequest
                {
                    Width = width,
                    Height = height,
                    DpiScale = dpiScale,
                    Theme = theme,
                    MapName = _canvas.Name,
                    Sequence = sequence,
                };
                string payload = WidgetJson.Serialize(request, WidgetJsonContext.Default.WidgetCanvasRequest);
                var reply = Request("canvas", payload);
                if (reply == null || !reply.Ok)
                {
                    return new CanvasRenderResult { Reply = new WidgetCanvasReply { Ok = false, Message = reply?.Error ?? "canvas failed" } };
                }
                var canvasReply = string.IsNullOrEmpty(reply.Payload)
                    ? null
                    : WidgetJson.Deserialize(reply.Payload, WidgetJsonContext.Default.WidgetCanvasReply);
                if (canvasReply == null)
                {
                    return new CanvasRenderResult { Reply = new WidgetCanvasReply { Ok = false, Message = "empty canvas reply" } };
                }
                if (!canvasReply.Ok || canvasReply.Unchanged)
                {
                    return new CanvasRenderResult { Reply = canvasReply, Pixels = null };
                }
                var pixels = new byte[width * height * 4];
                _canvas.CopyTo(pixels);
                return new CanvasRenderResult { Reply = canvasReply, Pixels = pixels };
            }
            catch (Exception ex)
            {
                return new CanvasRenderResult { Reply = new WidgetCanvasReply { Ok = false, Message = ex.Message } };
            }
        }
    }

    /// <summary>停止组件工作进程并释放 Job/管道/画布；之后再次取帧会自动重启（保留描述符）。</summary>
    public void StopWorker()
    {
        lock (_gate)
        {
            StopWorkerLocked();
        }
    }

    private void StopWorkerLocked()
    {
        if (!_started) return;
        _started = false;
        try
        {
            if (_pipe != null)
            {
                WidgetIpcChannel.WriteMessage(_pipe, new WidgetIpcMessage { Op = "shutdown" });
                _ = WidgetIpcChannel.ReadMessage(_pipe);
            }
        }
        catch { }
        try { _pipe?.Dispose(); } catch { }
        _pipe = null;
        try
        {
            if (_process != null && !_process.WaitForExit(1000))
            {
                _process.Kill();
            }
        }
        catch { }
        if (_job != IntPtr.Zero)
        {
            Win32.CloseJobHandle(_job);
            _job = IntPtr.Zero;
        }
        try { _process?.Dispose(); } catch { }
        _process = null;
        try { _canvas?.Dispose(); } catch { }
        _canvas = null;
        _log?.Invoke($"sandbox stopped: {_manifest.Id}");
    }

    public void Dispose()
    {
        if (_disposed) return;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            StopWorkerLocked();
        }
    }
}
