using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Native;

namespace DesktopPallet.Host.Framework;

/// <summary>
/// Core 侧 ScriptHost 子进程管理器（全局单例）：懒启动一个 --host 进程托管所有脚本组件，
/// 通过命名管道收发 load/unload/tick/command/shutdown；Host 崩溃后自动重启并重建已加载组件。
/// 进程受 Job Object 约束（KILL_ON_JOB_CLOSE + 单进程 + 256MB 内存），父进程退出即整树终止。
/// </summary>
internal sealed class ScriptHostClient : IDisposable
{
    private readonly object _gate = new();
    private readonly string _exePath;
    private readonly Action<string> _log;
    private readonly Dictionary<string, (string script, string context, int memory, int budget)> _loaded = new(StringComparer.OrdinalIgnoreCase);
    private Process? _process;
    private NamedPipeServerStream? _pipe;
    private IntPtr _job;
    private string? _pipeName;
    private bool _disposed;
    private int _restarts;

    public static ScriptHostClient? Shared { get; private set; }

    public static ScriptHostClient Initialize(string exePath, Action<string> log)
    {
        Shared?.Dispose();
        Shared = new ScriptHostClient(exePath, log);
        return Shared;
    }

    private ScriptHostClient(string exePath, Action<string> log)
    {
        _exePath = exePath;
        _log = log;
    }

    internal Action<string> Log => _log;

    private bool EnsureStartedLocked()
    {
        if (_pipe != null && _pipe.IsConnected && _process != null && !_process.HasExited) return true;
        if (_disposed) return false;

        try
        {
            StopProcessLocked();
            _pipeName = "DesktopPallet.ScriptHost." + Guid.NewGuid().ToString("N");
            _pipe = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte);

            var psi = new ProcessStartInfo(_exePath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(_exePath)!,
            };
            psi.ArgumentList.Add("--host");
            psi.ArgumentList.Add(_pipeName);
            _process = Process.Start(psi);
            if (_process == null) throw new InvalidOperationException("spawn script host failed");

            _job = CreateJob(_process);

            var connect = _pipe.WaitForConnectionAsync();
            if (!connect.Wait(10_000)) throw new TimeoutException("script host pipe connect timeout");

            _log($"script-host started pid={_process.Id} restarts={_restarts}");
            // 重建已加载组件
            foreach (var kv in _loaded.ToArray())
            {
                LoadLocked(kv.Key, kv.Value.script, kv.Value.context, kv.Value.memory, kv.Value.budget);
            }
            return true;
        }
        catch (Exception ex)
        {
            _log($"script-host start failed: {ex.Message}");
            StopProcessLocked();
            return false;
        }
    }

    private static IntPtr CreateJob(Process process)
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
            info.ProcessMemoryLimit = (nuint)(256UL * 1024 * 1024);
            int size = Marshal.SizeOf<Win32.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                Win32.SetInformationJobObject(job, Win32.JobObjectExtendedLimitInformation, ptr, (uint)size);
            }
            finally { Marshal.FreeHGlobal(ptr); }
            Win32.AssignProcessToJobObject(job, process.Handle);
            return job;
        }
        catch
        {
            Win32.CloseJobHandle(job);
            return IntPtr.Zero;
        }
    }

    private void LoadLocked(string id, string script, string context, int memory, int budget)
    {
        var msg = new WidgetIpcMessage
        {
            Op = "load", Id = id, Script = script, Context = context,
            MemoryLimit = memory, BudgetMs = budget,
        };
        var reply = SendLocked(msg);
        if (reply == null || !reply.Ok) throw new InvalidOperationException($"load {id} failed: {reply?.Error ?? "no reply"}");
    }

    private WidgetIpcMessage? SendLocked(WidgetIpcMessage msg)
    {
        if (_pipe == null || !_pipe.IsConnected) return null;
        try
        {
            WidgetIpcChannel.WriteMessage(_pipe, msg);
            var reply = WidgetIpcChannel.ReadMessage(_pipe);
            if (!string.IsNullOrEmpty(reply?.Log))
            {
                foreach (var line in reply.Log.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    _log($"[script-host] {line.TrimEnd('\r')}");
            }
            return reply;
        }
        catch (Exception ex)
        {
            _log($"script-host request {msg.Op} failed: {ex.Message}");
            _restarts++;
            StopProcessLocked();
            return null;
        }
    }

    public bool Load(string id, string script, string context, int memory, int budget)
    {
        lock (_gate)
        {
            if (_disposed) return false;
            _loaded[id] = (script, context, memory, budget);
            try
            {
                if (!EnsureStartedLocked()) return false;
                LoadLocked(id, script, context, memory, budget);
                return true;
            }
            catch (Exception ex)
            {
                _log($"script-host load {id} error: {ex.Message}");
                return false;
            }
        }
    }

    public void Unload(string id)
    {
        lock (_gate)
        {
            _loaded.Remove(id);
            if (_pipe != null && _pipe.IsConnected)
                SendLocked(new WidgetIpcMessage { Op = "unload", Id = id });
        }
    }

    public string? Tick(string id, string context)
    {
        lock (_gate)
        {
            if (!EnsureStartedLocked()) return null;
            if (_loaded.TryGetValue(id, out var rec)) _loaded[id] = (rec.script, context, rec.memory, rec.budget);
            var reply = SendLocked(new WidgetIpcMessage { Op = "tick", Id = id, Context = context });
            if (reply == null || !reply.Ok)
            {
                _log($"script-host tick {id} error: {reply?.Error ?? "no reply"}");
                return null;
            }
            return reply.Payload;
        }
    }

    public string? Command(string id, string commandId, string context)
    {
        lock (_gate)
        {
            if ((_loaded[id].script).Length == 0) return null;
            if (!EnsureStartedLocked()) return null;
            var reply = SendLocked(new WidgetIpcMessage { Op = "command", Id = id, CommandId = commandId, Context = context });
            if (reply == null || !reply.Ok)
            {
                _log($"script-host command {id} error: {reply?.Error ?? "no reply"}");
                return null;
            }
            return reply.Payload;
        }
    }

    private void StopProcessLocked()
    {
        try
        {
            if (_pipe != null && _pipe.IsConnected)
            {
                try { WidgetIpcChannel.WriteMessage(_pipe, new WidgetIpcMessage { Op = "shutdown" }); } catch { }
            }
        }
        catch { }
        try { _pipe?.Dispose(); } catch { }
        _pipe = null;
        try
        {
            if (_process != null && !_process.HasExited && !_process.WaitForExit(1000))
                _process.Kill();
        }
        catch { }
        try { _process?.Dispose(); } catch { }
        _process = null;
        if (_job != IntPtr.Zero) { Win32.CloseJobHandle(_job); _job = IntPtr.Zero; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        lock (_gate)
        {
            _disposed = true;
            StopProcessLocked();
            _loaded.Clear();
            if (ReferenceEquals(Shared, this)) Shared = null;
        }
    }
}
