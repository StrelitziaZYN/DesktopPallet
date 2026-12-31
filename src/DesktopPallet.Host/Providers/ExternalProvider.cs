using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.ProviderProtocol;

namespace DesktopPallet.Host.Providers;

/// <summary>
/// 进程外 provider 的宿主桥（EV-20）：启动插件包自带的 provider 实现，
/// 经命名管道长度前缀 JSON 转发 IWidgetProvider 的四个方法与舞台级效果。
/// 不含任何具体业务能力分支，官方插件与第三方走同一条路径。
/// </summary>
internal sealed class ExternalProvider : IWidgetProvider, IWidgetCommandProvider, IDisposable
{
    private readonly Process _process;
    private readonly NamedPipeClientStream _pipe;
    private readonly string _pipeName;
    /// <summary>实例作用域：附件按实例 id 隔离存储，清理互不干扰。</summary>
    public string InstanceId { get; }
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private bool _disposed;

    /// <summary>provider 发起的舞台级效果（pickFolder / shell.open 等），由宿主转发给组件。</summary>
    public event Action<WidgetEffect>? EffectRequested;

    public string Kind { get; }

    /// <summary>provider 子进程 PID；进程已退出或未启动时为 0（供实例资源占用展示用）。</summary>
    public int ProcessId
    {
        get
        {
            try { return _process.Id; }
            catch { return 0; }
        }
    }

    /// <summary>provider 子进程当前常驻工作集（字节）；读取失败为 0。</summary>
    public long WorkingSetBytes
    {
        get
        {
            try { return _process.WorkingSet64; }
            catch { return 0; }
        }
    }

    public ExternalProvider(string exePath, string manifestJson, string instanceJson,
        string version, string isolationTier, double dpiScale, string theme, Action<string>? log = null,
        string instanceId = "", string moduleId = "")
    {
        _log = log;
        InstanceId = instanceId ?? "";
        Kind = string.IsNullOrEmpty(moduleId) ? "native" : "module";
        _pipeName = "DesktopPallet.Provider." + Guid.NewGuid().ToString("N");
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? "",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        // provider 位于 widget\providers\ 下，其进程目录不再是部署根；
        // 显式注入与宿主一致的根目录，保证 provider 侧 ConfigPaths 读写同一份 config\。
        psi.Environment[ConfigPaths.HomeEnvVar] = ConfigPaths.RootDirectory;
        string metaJson = JsonSerializer.Serialize(new ProviderMeta
        {
            Version = version, IsolationTier = isolationTier, DpiScale = dpiScale, Theme = theme,
        }, ExternalProviderJsonContext.Default.ProviderMeta);
        psi.ArgumentList.Add("--pipe");
        psi.ArgumentList.Add(_pipeName);
        // 宿主 PID：provider 侧看门狗据此在宿主被强杀/崩溃时自行退出，避免孤儿进程占用安装目录。
        psi.ArgumentList.Add("--host-pid");
        psi.ArgumentList.Add(Environment.ProcessId.ToString());
        // 方案 A：共享底座 provider-host.exe 按 module id 指派业务模块（与 native 载体同一套管道协议）。
        if (!string.IsNullOrEmpty(moduleId))
        {
            psi.ArgumentList.Add("--module");
            psi.ArgumentList.Add(moduleId);
        }
        _process = Process.Start(psi) ?? throw new InvalidOperationException("provider process start failed");
        _pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            _pipe.Connect(10000);
            var init = RoundTrip(new ProviderRequest
            {
                Op = "init",
                Manifest = manifestJson,
                Instance = instanceJson,
                Meta = metaJson,
            });
            if (!init.Ok) throw new InvalidOperationException("provider init: " + init.Error);
            Drain(init);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public WidgetFrame GetFrame(ProviderContext ctx)
    {
        var r = RoundTrip(new ProviderRequest
        {
            Op = "frame",
            Context = JsonSerializer.Serialize(ctx, ExternalProviderJsonContext.Default.ProviderContext),
        });
        if (!r.Ok) { _log?.Invoke($"provider-frame-error: {r.Error}"); return new WidgetFrame(); }
        Drain(r);
        if (r.Attachments is { Count: > 0 })
        {
            foreach (var a in r.Attachments)
            {
                if (a != null && !string.IsNullOrEmpty(a.Key) && a.Bytes.Length > 0)
                    WidgetBlobStore.Set(InstanceId, a.Key, a.Bytes);
            }
        }
        // 方案 A §4 项 6：优先读取紧凑帧（直嵌对象，省一次反序列化）；旧 Frame 文本字段作回退（向后兼容）。
        if (r.FrameData != null) return r.FrameData;
        return JsonSerializer.Deserialize(r.Frame, WidgetJsonContext.Default.WidgetFrame) ?? new WidgetFrame();
    }

    public WidgetResult Invoke(string command) => Invoke(new WidgetCommand { Id = command ?? "" });

    public WidgetResult Invoke(WidgetCommand command)
    {
        var r = RoundTrip(new ProviderRequest
        {
            Op = "invoke",
            Command = command?.Id ?? "",
            CommandArgs = command?.Args ?? "",
        });
        if (!r.Ok) { _log?.Invoke($"provider-invoke-error: {r.Error}"); return new WidgetResult { Handled = false }; }
        Drain(r);
        return JsonSerializer.Deserialize(r.Result, WidgetJsonContext.Default.WidgetResult)
            ?? new WidgetResult { Handled = false };
    }

    public void OnTick()
    {
        var r = RoundTrip(new ProviderRequest { Op = "tick" });
        Drain(r);
    }

    public string GetConfig()
    {
        var r = RoundTrip(new ProviderRequest { Op = "config" });
        return r.Ok ? r.Config : "";
    }

    public bool UpdateConfig(string configJson)
    {
        var r = RoundTrip(new ProviderRequest { Op = "updateConfig", Config = configJson });
        return r.Ok;
    }

    private void Drain(ProviderResponse r)
    {
        foreach (var line in r.Logs) _log?.Invoke(line);
        foreach (var e in r.Effects)
        {
            try
            {
                EffectRequested?.Invoke(new WidgetEffect
                {
                    InstanceId = "", // 由 WidgetRegistry 在订阅处补齐实例 id
                    Type = e.Type,
                    Ref = e.Ref,
                });
            }
            catch (Exception ex) { _log?.Invoke($"provider-effect-fail: {ex.Message}"); }
        }
    }

    private ProviderResponse RoundTrip(ProviderRequest req)
    {
        lock (_gate)
        {
            if (_disposed) return new ProviderResponse { Ok = false, Error = "provider disposed" };
            long start = Environment.TickCount64;
            try
            {
                using var cts = new CancellationTokenSource(15000);
                ProviderPipe.WriteRequestAsync(_pipe, req, cts.Token).GetAwaiter().GetResult();
                return ProviderPipe.ReadResponseAsync(_pipe, cts.Token).GetAwaiter().GetResult()
                    ?? new ProviderResponse { Ok = false, Error = "provider pipe closed" };
            }
            catch (Exception ex)
            {
                Program.AppendHostLog($"provider-roundtrip-fail: op={req.Op} {Environment.TickCount64 - start}ms err={ex.Message}");
                throw;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (!_process.HasExited)
            {
                // 短超时：shutdown 回包由 provider 先写再释放，正常路径 <10 ms 返回；
                // 异常时最多等 400 ms 后直接强杀，避免退出被单个 provider 拖慢。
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

internal sealed class ProviderMeta
{
    public string Version { get; set; } = "";
    public string IsolationTier { get; set; } = "";
    public double DpiScale { get; set; } = 1.0;
    public string Theme { get; set; } = "";
}

[JsonSourceGenerationOptions(WriteIndented = false, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ProviderContext))]
[JsonSerializable(typeof(ProviderMeta))]
[JsonSerializable(typeof(WidgetInstanceConfig))]
internal partial class ExternalProviderJsonContext : JsonSerializerContext
{
}
