using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.ProviderProtocol;

namespace DesktopPallet.ProviderSdk;

/// <summary>拉起 provider 子进程所需的参数（无头渲染 / 工具复用；宿主有自己的 ExternalProvider 桥）。</summary>
public sealed class ProviderLaunchOptions
{
    /// <summary>provider 可执行文件路径（module 载体 = provider-host.exe；native 载体 = 包内 provider.exe）。</summary>
    public string ExePath { get; set; } = "";
    /// <summary>module 载体的模块 id（传给 --module）；native 载体留空。</summary>
    public string ModuleId { get; set; } = "";
    public string Version { get; set; } = "";
    public string IsolationTier { get; set; } = "";
    public double DpiScale { get; set; } = 1.0;
    public string Theme { get; set; } = "light";
    /// <summary>追加/覆盖到子进程的环境变量（如 DESKTOPPALLET_HOME / DESKTOPPALLET_FIXTURE）。</summary>
    public Dictionary<string, string> Environment { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>建管道连接与单次请求的超时（毫秒）。</summary>
    public int TimeoutMs { get; set; } = 15000;
}

/// <summary>
/// 无头 provider 进程客户端（D1-04）：与宿主 <c>ExternalProvider</c> 走同一份管道协议
/// （<see cref="ProviderPipe"/> + <see cref="ProviderRequest"/>/<see cref="ProviderResponse"/>），
/// 但不依赖宿主 GUI / 舞台 / 日志；
/// 用途：<c>dp render</c> 等命令行工具在不起常驻宿主的前提下对 module / native 载体取帧。
/// 与宿主的差异：出错直接抛出（不静默返回空帧），便于 CLI 把 provider 错误暴露给调用方。
/// </summary>
public sealed class ProviderProcessClient : IDisposable
{
    private readonly Process _process;
    private readonly NamedPipeClientStream _pipe;
    private readonly Action<string>? _log;
    private readonly int _timeoutMs;
    private readonly object _gate = new();
    private bool _disposed;

    private ProviderProcessClient(Process process, NamedPipeClientStream pipe, Action<string>? log, int timeoutMs)
    {
        _process = process;
        _pipe = pipe;
        _log = log;
        _timeoutMs = timeoutMs;
    }

    /// <summary>启动 provider 子进程并完成 init 握手；失败时抛出异常（已清理子进程）。</summary>
    public static ProviderProcessClient Start(ProviderLaunchOptions options, string manifestJson, string instanceJson,
        Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(options.ExePath) || !File.Exists(options.ExePath))
            throw new FileNotFoundException("provider executable not found: " + options.ExePath, options.ExePath);

        string pipeName = "DesktopPallet.Provider." + Guid.NewGuid().ToString("N");
        var psi = new ProcessStartInfo
        {
            FileName = options.ExePath,
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(options.ExePath)) ?? "",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardError = true,
        };
        foreach (var kv in options.Environment)
            psi.Environment[kv.Key] = kv.Value ?? "";
        psi.ArgumentList.Add("--pipe");
        psi.ArgumentList.Add(pipeName);
        psi.ArgumentList.Add("--host-pid");
        psi.ArgumentList.Add(Environment.ProcessId.ToString());
        if (!string.IsNullOrEmpty(options.ModuleId))
        {
            psi.ArgumentList.Add("--module");
            psi.ArgumentList.Add(options.ModuleId);
        }

        Process? process = null;
        NamedPipeClientStream? pipe = null;
        try
        {
            process = Process.Start(psi) ?? throw new InvalidOperationException("provider process start failed");
            var stderr = new StringBuilder();
            process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) lock (stderr) stderr.AppendLine(e.Data); };
            process.BeginErrorReadLine();

            pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                pipe.Connect(options.TimeoutMs);
            }
            catch (Exception ex)
            {
                string detail = "";
                lock (stderr) detail = stderr.ToString().Trim();
                throw new InvalidOperationException(
                    "provider pipe connect failed (" + ex.GetType().Name + ")" + (detail.Length > 0 ? ": " + detail : ""), ex);
            }

            var client = new ProviderProcessClient(process, pipe, log, options.TimeoutMs);
            string metaJson = JsonSerializer.Serialize(new ProviderClientMeta
            {
                Version = options.Version,
                IsolationTier = options.IsolationTier,
                DpiScale = options.DpiScale,
                Theme = options.Theme,
            }, ProviderClientJsonContext.Default.ProviderClientMeta);
            var init = client.RoundTrip(new ProviderRequest
            {
                Op = "init",
                Manifest = manifestJson,
                Instance = instanceJson,
                Meta = metaJson,
            });
            client.Drain(init);
            if (!init.Ok)
            {
                string error = init.Error;
                lock (stderr)
                {
                    string detail = stderr.ToString().Trim();
                    if (detail.Length > 0) error = error.Length > 0 ? error + " | " + detail : detail;
                }
                throw new InvalidOperationException("provider init failed: " + error);
            }
            return client;
        }
        catch
        {
            try { if (process != null && !process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            try { pipe?.Dispose(); } catch { }
            try { process?.Dispose(); } catch { }
            throw;
        }
    }

    /// <summary>取一帧（与宿主同一协议：frame op + 紧凑 FrameData，回退旧 Frame 文本）。provider 报错时抛出。</summary>
    public WidgetFrame GetFrame(ProviderContext ctx)
    {
        var r = RoundTrip(new ProviderRequest
        {
            Op = "frame",
            Context = JsonSerializer.Serialize(ctx, SdkJsonContext.Default.ProviderContext),
        });
        Drain(r);
        if (!r.Ok) throw new InvalidOperationException("provider frame failed: " + r.Error);
        if (r.FrameData != null) return r.FrameData;
        if (string.IsNullOrEmpty(r.Frame)) return new WidgetFrame();
        return JsonSerializer.Deserialize(r.Frame, WidgetJsonContext.Default.WidgetFrame) ?? new WidgetFrame();
    }

    /// <summary>转发交互命令（无头渲染暂不使用，供后续 dp 工具复用）。</summary>
    public WidgetResult Invoke(WidgetCommand command)
    {
        var r = RoundTrip(new ProviderRequest
        {
            Op = "invoke",
            Command = command?.Id ?? "",
            CommandArgs = command?.Args ?? "",
        });
        Drain(r);
        if (!r.Ok) throw new InvalidOperationException("provider invoke failed: " + r.Error);
        return JsonSerializer.Deserialize(r.Result, WidgetJsonContext.Default.WidgetResult)
            ?? new WidgetResult { Handled = false };
    }

    private ProviderResponse RoundTrip(ProviderRequest req)
    {
        lock (_gate)
        {
            if (_disposed) return new ProviderResponse { Ok = false, Error = "provider client disposed" };
            try
            {
                using var cts = new CancellationTokenSource(_timeoutMs);
                ProviderPipe.WriteRequestAsync(_pipe, req, cts.Token).GetAwaiter().GetResult();
                return ProviderPipe.ReadResponseAsync(_pipe, cts.Token).GetAwaiter().GetResult()
                    ?? new ProviderResponse { Ok = false, Error = "provider pipe closed" };
            }
            catch (Exception ex) when (ex is not InvalidOperationException)
            {
                return new ProviderResponse { Ok = false, Error = ex.GetType().Name + ": " + ex.Message };
            }
        }
    }

    private void Drain(ProviderResponse r)
    {
        if (r.Logs != null)
            foreach (var line in r.Logs) _log?.Invoke(line);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (!_process.HasExited)
            {
                try
                {
                    using var cts = new CancellationTokenSource(400);
                    ProviderPipe.WriteRequestAsync(_pipe, new ProviderRequest { Op = "shutdown" }, cts.Token)
                        .GetAwaiter().GetResult();
                }
                catch { /* 管道已断或超时：走强制结束 */ }
                if (!_process.WaitForExit(400)) _process.Kill(entireProcessTree: true);
            }
        }
        catch { try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch { } }
        try { _pipe.Dispose(); } catch { }
        try { _process.Dispose(); } catch { }
    }
}

/// <summary>init 元数据（与宿主 ExternalProvider 的 ProviderMeta 同构，字段名保持一致）。</summary>
public sealed class ProviderClientMeta
{
    public string Version { get; set; } = "";
    public string IsolationTier { get; set; } = "";
    public double DpiScale { get; set; } = 1.0;
    public string Theme { get; set; } = "";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ProviderClientMeta))]
internal partial class ProviderClientJsonContext : JsonSerializerContext
{
}
