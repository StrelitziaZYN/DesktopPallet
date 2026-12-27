using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;

namespace DesktopPallet.Host.Interop;

/// <summary>
/// 系统媒体会话探针（Windows.Media.Control GSMTC）：
/// 枚举所有向系统注册媒体会话的应用（第三方音乐软件、浏览器网页媒体等），
/// 读取播放状态/曲目信息，并经用户手势执行播放控制。
/// 仅在 Host 侧调用；脚本与声明式插件只拿到只读快照与受控动作。
/// 刷新在后台线程以 1.2s 周期进行，读快照不阻塞 UI 线程。
/// </summary>
internal static class MediaProbe
{
    internal sealed class Session
    {
        public string AppId { get; init; } = "";
        public string AppName { get; init; } = "";
        public string Title { get; init; } = "";
        public string Artist { get; init; } = "";
        public bool Playing { get; init; }
        public bool CanToggle { get; init; }
        public bool CanNext { get; init; }
        public bool CanPrev { get; init; }
        /// <summary>播放进度（秒，GSMTC TimelineProperties.Position）。</summary>
        public double PositionSec { get; init; }
        /// <summary>总时长（秒，GSMTC TimelineProperties.EndTime）；未知为 0。</summary>
        public double DurationSec { get; init; }
        /// <summary>音视频封面内存内容键（无封面为空串；不落盘，字节由 <see cref="MediaProbe.GetCoverBytes"/> 提供）。</summary>
        public string CoverPath { get; set; } = "";

        /// <summary>
        /// 会话稳定标识：同一 appId 的 GSMTC 会话被系统回收后重建（新 Session 对象、同一 appId）时，
        /// 用这个标识判断是否仍是同一会话；内容变化会改变该值。
        /// </summary>
        public string StableId => AppId + "|" + Title + "|" + Artist + "|" + (Playing ? "1" : "0");
    }

    private static readonly object Gate = new();
    private static readonly List<Session> Cache = new();
    /// <summary>内存态会话登记顺序（按 AppId 首次被观测到的次序；不落盘，宿主重启后重建）。</summary>
    private static readonly List<string> RegistrationOrder = new();
    /// <summary>封面只驻留内存（不解码、不落盘）：内容键（SHA-256 前 8 字节十六进制 + 扩展名）→ 原始图片字节。</summary>
    private static readonly Dictionary<string, byte[]> MemoryCovers = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>进程级一次性守卫：仅本次进程首次初始化托盘时清理历史封面缓存，运行期不再清理。</summary>
    private static int _startupCleanupDone;
    private static System.Threading.Timer? _timer;
    private static int _started;
    private static string _lastError = "";
    private static long _lastRefreshTick;
    private static string _source = "gsm-tc";
    /// <summary>当前仍在执行的 GSMTC 读取任务；系统媒体服务无响应时保持挂起，后续刷新跳过而不堆叠新任务。</summary>
    private static Task<List<Session>>? _inflight;
    private static long _inflightStartedTick;
    /// <summary>最近一次成功刷新后会话摘要（AppId|Title|Artist|Playing 排序），仅在变化时广播 SnapshotChanged。</summary>
    private static string _lastSignature = "";
    public static event Action<string>? Log;
    /// <summary>会话集合内容变化（新增/移除/切歌/播放状态变化）时在后台线程触发；订阅方自行切回 UI 线程。</summary>
    public static event Action? SnapshotChanged;

    /// <summary>封面只驻留内存：返回内容键对应的原始图片字节；不存在/已释放返回 null。</summary>
    public static byte[]? GetCoverBytes(string key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        lock (Gate) return MemoryCovers.TryGetValue(key, out var bytes) ? bytes : null;
    }

    /// <summary>
    /// 一次性清理历史封面缓存目录（启动时旧版本落盘的 config/media-covers）：
    /// 无条件删除目录下全部封面文件，不读取会话快照、不设置待办标记。仅在进程首次初始化托盘时执行一次，
    /// 运行期间不再清理。返回删除的文件数。
    /// </summary>
    public static int CleanupCoverCacheNow()
    {
        int removed = 0;
        try
        {
            string dir = Path.Combine(ConfigPaths.ConfigDirectory, "media-covers");
            if (!Directory.Exists(dir)) return 0;
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                // 跳过占位文件（以 . 开头），其余一律删除
                if (Path.GetFileName(file).StartsWith(".", StringComparison.Ordinal)) continue;
                try
                {
                    File.Delete(file);
                    removed++;
                }
                catch
                {
                    // 单个文件被占用/删除失败不影响其余
                }
            }
        }
        catch
        {
            // 清理失败不影响启动
        }
        return removed;
    }

    /// <summary>托盘初始化时调用的一次性封面清理入口（进程级守卫，仅执行一次）。</summary>
    public static void CleanupCoverCacheOnce()
    {
        if (Interlocked.Exchange(ref _startupCleanupDone, 1) != 0) return;
        try { CleanupCoverCacheNow(); }
        catch { }
    }

    /// <summary>释放不在当前封面键集合中的内存封面字节（切歌/换应用后旧封面立即退出内存）。</summary>
    private static void ReleaseCoversExcept(HashSet<string> keep)
    {
        lock (Gate)
        {
            if (MemoryCovers.Count == 0) return;
            foreach (var key in MemoryCovers.Keys.ToArray())
                if (!keep.Contains(key)) MemoryCovers.Remove(key);
        }
    }

    /// <summary>启动后台刷新计时器（幂等）。</summary>
    public static void EnsureStarted()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        // 仅启动后台计时器，不在调用线程（通常是 UI 线程）同步执行 GSMTC：
        // 系统媒体服务（GSMTC）异常无响应时，同步 RequestAsync 会永久卡死调用方。
        _timer = new System.Threading.Timer(_ => SafeRefresh(2000), null, 0, 1200);
    }

    private static void SafeRefresh(int waitMs)
    {
        try
        {
            Refresh(waitMs);
        }
        catch (Exception ex)
        {
            lock (Gate) { _lastError = ex.GetBaseException().GetType().Name + ": " + ex.GetBaseException().Message; }
        }
    }

    /// <summary>返回当前缓存的会话快照（不阻塞：首次调用只启动后台刷新，立即返回现有缓存）。</summary>
    public static IReadOnlyList<Session> GetSessions()
    {
        EnsureStarted();
        lock (Gate) return Cache.ToArray();
    }

    public static string Status => $"source={_source}; sessions={GetSessions().Count}; lastError={_lastError}";

    /// <summary>最近一次刷新/控制的错误信息（供声明式插件显示降级状态）。</summary>
    public static string LastError { get { lock (Gate) return _lastError; } }

    /// <summary>立即触发一次后台刷新（用户手势"重新检测"，不阻塞调用线程）。</summary>
    public static void Kick()
    {
        EnsureStarted();
        _timer?.Change(0, 1200);
    }

    /// <summary>构造注入脚本/声明式引擎的只读 JSON 快照。</summary>
    public static string BuildJson()
    {
        var list = GetSessions();
        var sb = new StringBuilder(256);
        sb.Append('[');
        for (int i = 0; i < list.Count; i++)
        {
            if (i > 0) sb.Append(',');
            var s = list[i];
            sb.Append("{\"appId\":");
            JsonText.AppendString(sb, s.AppId);
            sb.Append(",\"appName\":");
            JsonText.AppendString(sb, s.AppName);
            sb.Append(",\"title\":");
            JsonText.AppendString(sb, s.Title);
            sb.Append(",\"artist\":");
            JsonText.AppendString(sb, s.Artist);
            sb.Append(",\"playing\":").Append(s.Playing ? "true" : "false");
            sb.Append(",\"canToggle\":").Append(s.CanToggle ? "true" : "false");
            sb.Append(",\"canNext\":").Append(s.CanNext ? "true" : "false");
            sb.Append(",\"canPrev\":").Append(s.CanPrev ? "true" : "false");
            sb.Append(",\"position\":").Append(s.PositionSec.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
            sb.Append(",\"duration\":").Append(s.DurationSec.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
            sb.Append(",\"coverPath\":");
            JsonText.AppendString(sb, s.CoverPath);
            sb.Append('}');
        }
        sb.Append(']');
        return sb.ToString();
    }

    /// <summary>分步诊断 GSMTC 枚举（仅供 --probe-media-deep），定位挂起发生在哪一层。</summary>
    internal static void DeepProbe()
    {
        // 同时写 stderr 与文件：脱离会话（explorer/计划任务启动）时 stdout/stderr 不可见。
        // 落盘优先级：DP_PROBE_OUT 环境变量 > exe 同目录 dp-probe-deep.log > %TEMP%。
        string probeOut = Environment.GetEnvironmentVariable("DP_PROBE_OUT") ?? "";
        if (probeOut.Length == 0)
        {
            string exeDir = System.IO.Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? "";
            probeOut = exeDir.Length > 0
                ? System.IO.Path.Combine(exeDir, "dp-probe-deep.log")
                : System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dp-probe-deep.txt");
        }
        try { System.IO.File.WriteAllText(probeOut, ""); } catch { }
        void L(string s)
        {
            Console.Error.WriteLine("[deep] " + s);
            try { System.IO.File.AppendAllText(probeOut, "[deep] " + s + "\n"); } catch { }
        }
        L($"caller apartment={Thread.CurrentThread.GetApartmentState()}");

        var t1 = Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            var op = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            L($"MTA RequestAsync returned {sw.ElapsedMilliseconds}ms status={op.Status}");
            var mgr = op.AsTask().GetAwaiter().GetResult();
            L($"MTA AsTask completed {sw.ElapsedMilliseconds}ms");
            var ss = mgr.GetSessions();
            return (ss, sw.ElapsedMilliseconds);
        });
        if (!t1.Wait(3000)) L("MTA AsTask TIMEOUT >3000ms");
        else
        {
            var (ss, ms) = t1.Result;
            L($"MTA AsTask mgr ok {ms}ms sessions={ss?.Count ?? -1}");
        }

        // 2) 轮询 IAsyncOperation.Status（完全不依赖 CsWinRT 回调调度）
        string PollOnThread(ApartmentState apt)
        {
            string? outcome = null;
            var th = new Thread(() =>
            {
                var sw = Stopwatch.StartNew();
                var op = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                while (op.Status == Windows.Foundation.AsyncStatus.Started && sw.ElapsedMilliseconds < 2500)
                    Thread.Sleep(20);
                if (op.Status != Windows.Foundation.AsyncStatus.Completed)
                {
                    outcome = $"{apt}-poll: status={op.Status} after {sw.ElapsedMilliseconds}ms";
                    return;
                }
                var mgr = op.GetResults();
                outcome = $"{apt}-poll: completed {sw.ElapsedMilliseconds}ms sessions={mgr.GetSessions().Count}";
            });
            th.SetApartmentState(apt);
            th.IsBackground = true;
            th.Start();
            th.Join(3500);
            return outcome ?? $"{apt}-poll: THREAD TIMEOUT";
        }
        L(PollOnThread(ApartmentState.MTA));
        L(PollOnThread(ApartmentState.STA));

        // 2b) STA 线程 + Win32 消息泵：验证 WinRT 完成回调是否需要泵送消息队列
        string? pumpOutcome = null;
        var pumpThread = new Thread(() =>
        {
            var sw = Stopwatch.StartNew();
            var op = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            op.Completed = (o, status) =>
                Console.Error.WriteLine($"[deep] pump-STA Completed handler: status={status} at {sw.ElapsedMilliseconds}ms");
            while (op.Status == Windows.Foundation.AsyncStatus.Started && sw.ElapsedMilliseconds < 3500)
            {
                while (DesktopPallet.Host.Native.Win32.PeekMessageW(out var msg, IntPtr.Zero, 0, 0, 1))
                {
                    DesktopPallet.Host.Native.Win32.TranslateMessage(ref msg);
                    DesktopPallet.Host.Native.Win32.DispatchMessageW(ref msg);
                }
                Thread.Sleep(10);
            }
            pumpOutcome = op.Status == Windows.Foundation.AsyncStatus.Completed
                ? $"STA-pump: completed {sw.ElapsedMilliseconds}ms sessions={op.GetResults().GetSessions().Count}"
                : $"STA-pump: status={op.Status} after {sw.ElapsedMilliseconds}ms";
        });
        pumpThread.SetApartmentState(ApartmentState.STA);
        pumpThread.IsBackground = true;
        pumpThread.Start();
        pumpThread.Join(4000);
        L(pumpOutcome ?? "STA-pump: THREAD TIMEOUT");

        // 2c) DispatcherQueue 专用线程：WinRT RemoteAsync 完成回调可能需要 DispatcherQueue 队列
        try
        {
            string? dqOutcome = null;
            var dq = Windows.System.DispatcherQueueController.CreateOnDedicatedThread();
            using var done = new ManualResetEventSlim(false);
            dq.DispatcherQueue.TryEnqueue(() =>
            {
                _ = RunAsync();
                async Task RunAsync()
                {
                    var sw = Stopwatch.StartNew();
                    try
                    {
                        var mgr = await Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                        dqOutcome = $"DispatcherQueue: completed {sw.ElapsedMilliseconds}ms sessions={mgr.GetSessions().Count}";
                    }
                    catch (Exception ex) { dqOutcome = "DispatcherQueue: " + ex.GetType().Name + ": " + ex.Message; }
                    finally { done.Set(); }
                }
            });
            done.Wait(6000);
            L(dqOutcome ?? "DispatcherQueue: TIMEOUT >6000ms");
        }
        catch (Exception ex) { L("DispatcherQueue setup fail: " + ex.GetType().Name + ": " + ex.Message); }

        // 3) 用成功的路径枚举会话，逐项测属性读取
        Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager? manager = null;
        var t3 = Task.Run(() =>
        {
            var op = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            var sw = Stopwatch.StartNew();
            while (op.Status == Windows.Foundation.AsyncStatus.Started && sw.ElapsedMilliseconds < 2500)
                Thread.Sleep(20);
            return op.Status == Windows.Foundation.AsyncStatus.Completed ? op.GetResults() : null;
        });
        if (t3.Wait(3000)) manager = t3.Result;
        if (manager == null) { L("no manager, skip session probe"); return; }
        var sessions = manager.GetSessions();
        L($"session probe: count={sessions.Count}");
        int idx = 0;
        foreach (var s in sessions)
        {
            if (idx >= 8) break;
            idx++;
            int n = idx;
            var t2 = Task.Run(() =>
            {
                var sw = Stopwatch.StartNew();
                string info;
                try { info = "playbackInfo=" + (s.GetPlaybackInfo() != null ? "ok" : "null"); }
                catch (Exception ex) { info = "playbackInfo-fail=" + ex.GetType().Name; }
                var pop = s.TryGetMediaPropertiesAsync();
                while (pop.Status == Windows.Foundation.AsyncStatus.Started && sw.ElapsedMilliseconds < 1200)
                    Thread.Sleep(10);
                string propInfo = pop.Status == Windows.Foundation.AsyncStatus.Completed
                    ? $"props='{pop.GetResults()?.Title}' thumb={(pop.GetResults()?.Thumbnail != null ? "yes" : "no")}"
                    : $"props-status={pop.Status}";
                string tl;
                try { tl = "timeline=" + (s.GetTimelineProperties() != null ? "ok" : "null"); }
                catch (Exception ex) { tl = "timeline-fail=" + ex.GetType().Name; }
                return $"  session#{n} {info} {propInfo} {tl} ({sw.ElapsedMilliseconds}ms)";
            });
            L(t2.Wait(2000) ? t2.Result : $"  session#{n} TIMEOUT >2000ms");
        }
    }

    /// <summary>同步刷新一次（仅供 --probe-media 诊断）；有界等待，GSMTC 无响应时不无限阻塞。</summary>
    public static void RefreshNow()
    {
        try { Refresh(4000); }
        catch (Exception ex) { lock (Gate) { _lastError = ex.GetBaseException().GetType().Name + ": " + ex.GetBaseException().Message; } }
    }

    /// <summary>
    /// 后台刷新实现：最多等待 waitMs 毫秒；若上一次读取仍未返回（GSMTC 无响应），
    /// 直接跳过并保留旧缓存，绝不阻塞调用方，也不重复堆积后台读取任务。
    /// </summary>
    private static void Refresh(int waitMs)
    {
        Task<List<Session>>? previous;
        lock (Gate)
        {
            if (_inflight != null && !_inflight.IsCompleted)
            {
                if (Environment.TickCount64 - _inflightStartedTick < 10000)
                {
                    _lastError = "timeout: GSMTC service did not respond; keeping last snapshot";
                    return;
                }
                // 兜底：后台任务异常挂起超过 10s 时丢弃引用，允许重新发起读取
                _inflight = null;
            }
            previous = _inflight;
            _inflight = null;
        }
        // 上一次读取此时已完成：回收其结果（成功则更新快照，失败记录错误）
        if (previous != null) ApplyCompleted(previous);

        var task = Task.Run(() => ReadSessionsAsync());
        lock (Gate) { _inflight = task; _inflightStartedTick = Environment.TickCount64; }
        if (task.Wait(waitMs))
        {
            bool own;
            lock (Gate) { own = ReferenceEquals(_inflight, task); if (own) _inflight = null; }
            if (own) ApplyCompleted(task);
        }
        else
        {
            lock (Gate)
            {
                if (ReferenceEquals(_inflight, task))
                    _lastError = $"timeout: GSMTC service did not respond (>{waitMs}ms); keeping last snapshot";
            }
        }
    }

    private static void ApplyCompleted(Task<List<Session>> task)
    {
        try
        {
            var list = task.GetAwaiter().GetResult();
            string signature = BuildSignature(list);
            bool changed = false;
            lock (Gate)
            {
                Cache.Clear();
                Cache.AddRange(OrderByRegistration(list));
                _lastError = "";
                _lastRefreshTick = Environment.TickCount64;
                if (!string.Equals(signature, _lastSignature, StringComparison.Ordinal))
                {
                    _lastSignature = signature;
                    changed = true;
                }
            }
            if (changed)
            {
                try { SnapshotChanged?.Invoke(); }
                catch (Exception ex) { Log?.Invoke("[media] snapshot-handler-fail: " + ex.Message); }
            }
            // 会话内容切换（切歌/换应用/播放态变化）：只保留当前快照引用的内存封面字节，其余立即释放。
            // 放在快照更新之后独立判断（含首次快照与空快照），避免上一首封面失去引用后仍驻留内存。
            if (changed || list.Count == 0)
            {
                var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var s in list)
                    if (!string.IsNullOrEmpty(s.CoverPath)) keep.Add(s.CoverPath);
                ReleaseCoversExcept(keep);
            }
        }
        catch (Exception ex)
        {
            var inner = ex.GetBaseException();
            lock (Gate) { _lastError = inner.GetType().Name + ": " + inner.Message; }
        }
    }

    /// <summary>
    /// 按会话被宿主观测到的先后顺序排列：新 AppId 追加到末尾，消失的移除，已有保持原位。
    /// 仅驻留内存（不写入磁盘），为插件的虚拟媒体源清单提供稳定的「登记时间」顺序。
    /// </summary>
    private static List<Session> OrderByRegistration(List<Session> list)
    {
        var byId = new Dictionary<string, List<Session>>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in list)
        {
            if (!byId.TryGetValue(s.AppId, out var bucket))
            {
                bucket = new List<Session>();
                byId[s.AppId] = bucket;
            }
            bucket.Add(s);
        }
        RegistrationOrder.RemoveAll(id => !byId.ContainsKey(id));
        foreach (var id in byId.Keys)
            if (!RegistrationOrder.Contains(id)) RegistrationOrder.Add(id);
        var ordered = new List<Session>(list.Count);
        foreach (var id in RegistrationOrder)
            if (byId.TryGetValue(id, out var bucket)) ordered.AddRange(bucket);
        return ordered;
    }

    /// <summary>会话集合摘要（按 AppId+标题+作者+播放态排序），用于仅在内容变化时通知订阅方。</summary>
    private static string BuildSignature(List<Session> list)
    {
        if (list.Count == 0) return "";
        var parts = new List<string>(list.Count);
        foreach (var s in list)
            parts.Add(s.AppId + "|" + s.Title + "|" + s.Artist + "|" + (s.Playing ? "1" : "0"));
        parts.Sort(StringComparer.Ordinal);
        return string.Join("\n", parts);
    }

    /// <summary>
    /// 有界完成 WinRT 异步操作：轮询 IAsyncOperation.Status，而非同步阻塞 AsTask().GetResult()。
    /// GSMTC 的 RequestAsync 带 RemoteAsync 属性，在系统媒体服务的完成回调无法投递回本进程时，
    /// AsTask().GetResult() 会永久挂起后台线程并让后续刷新全部跳过（缓存永远为空）；
    /// 轮询保证后台任务在有限时间内结束，服务恢复后可自动重试成功。
    /// </summary>
    private static T? Complete<T>(Windows.Foundation.IAsyncOperation<T> op, int timeoutMs) where T : class
    {
        var sw = Stopwatch.StartNew();
        while (op.Status == Windows.Foundation.AsyncStatus.Started && sw.ElapsedMilliseconds < timeoutMs)
            Thread.Sleep(10);
        return op.Status == Windows.Foundation.AsyncStatus.Completed ? op.GetResults() : null;
    }

    private static bool CompleteBool(Windows.Foundation.IAsyncOperation<bool> op, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (op.Status == Windows.Foundation.AsyncStatus.Started && sw.ElapsedMilliseconds < timeoutMs)
            Thread.Sleep(10);
        return op.Status == Windows.Foundation.AsyncStatus.Completed && op.GetResults();
    }

    private static bool CompleteLoad(Windows.Foundation.IAsyncOperation<uint> op, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (op.Status == Windows.Foundation.AsyncStatus.Started && sw.ElapsedMilliseconds < timeoutMs)
            Thread.Sleep(10);
        return op.Status == Windows.Foundation.AsyncStatus.Completed;
    }

    private static List<Session> ReadSessionsAsync()
    {
        var result = new List<Session>();
        var mgr = Complete(Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager.RequestAsync(), 1500);
        if (mgr == null) throw new TimeoutException("GSMTC request timed out (RemoteAsync did not complete)");
        foreach (var s in mgr.GetSessions())
        {
            try
            {
                var info = s.GetPlaybackInfo();
                var props = Complete(s.TryGetMediaPropertiesAsync(), 700);
                string appId = s.SourceAppUserModelId ?? "";
                var status = info?.PlaybackStatus;
                bool playing = status == Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                var c = info?.Controls;
                double position = 0, duration = 0;
                try
                {
                    var timeline = s.GetTimelineProperties();
                    if (timeline != null)
                    {
                        duration = Math.Max(0, timeline.EndTime.TotalSeconds);
                        // GSMTC 的 timeline.Position 是最近一次「系统更新」时的快照（LastUpdatedTime），
                        // 浏览器等播放器不会持续推送时间轴，直接读 Position 会长期不动。
                        // 播放中按「快照位置 + 快照至今的流逝时间」外推，才能让进度条实时前进。
                        double basePos = Math.Max(0, timeline.Position.TotalSeconds);
                        if (playing && duration > 0)
                        {
                            double elapsed = 0;
                            try
                            {
                                var updated = timeline.LastUpdatedTime;
                                var now = DateTimeOffset.UtcNow;
                                if (updated > DateTimeOffset.MinValue && updated < now)
                                    elapsed = (now - updated).TotalSeconds;
                                // 时钟回拨/跨设备偏差：限制外推上限（不超过一个窗口时长），避免进度条瞬间跳到底
                                elapsed = Math.Clamp(elapsed, 0, Math.Min(3600, Math.Max(1, duration - basePos)));
                            }
                            catch { elapsed = 0; }
                            position = Math.Min(duration, basePos + elapsed);
                        }
                        else
                        {
                            position = basePos;
                        }
                    }
                }
                catch { /* 时间轴不可用时进度条退化为隐藏 */ }
                // 封面缩略图：有界读取并落盘为缓存文件，供宿主统一图标管线加载；失败不影响会话信息。
                string coverPath = "";
                if (props?.Thumbnail != null)
                {
                    try
                    {
                        var coverTask = Task.Run(() => TryCacheCover(appId, props.Thumbnail!));
                        if (coverTask.Wait(800)) coverPath = coverTask.Result;
                    }
                    catch { }
                }
                result.Add(new Session
                {
                    AppId = appId,
                    AppName = FriendlyAppName(appId),
                    Title = props?.Title ?? "",
                    Artist = props?.Artist ?? "",
                    Playing = playing,
                    CanToggle = c == null || c.IsPlayPauseToggleEnabled,
                    CanNext = c != null && c.IsNextEnabled,
                    CanPrev = c != null && c.IsPreviousEnabled,
                    PositionSec = position,
                    DurationSec = duration,
                    CoverPath = coverPath,
                });
            }
            catch
            {
                // 单个会话读取失败不影响其余会话
            }
        }
        // 顺序由 ApplyCompleted 按内存登记顺序统一排定（播放态/应用名不再参与排序）
        return result;
    }

    /// <summary>
    /// 执行媒体控制动作。appId 为空时作用于首个“正在播放”的会话（否则第一个会话）；
    /// resetMs 为请求前的硬性时长上限（0 表示沿用默认 1200ms），返回 (是否成功, 实际作用会话 AppId, 失败原因)。
    /// action: toggle / play / pause / next / prev。调用方负责能力位与用户手势门控。
    /// </summary>
    public static bool Control(string appId, string action, out string actualAppId, out string error, int timeoutMs = 1200)
    {
        actualAppId = "";
        error = "";
        action = (action ?? "").Trim().ToLowerInvariant();
        if (action.Length == 0) { error = "empty-action"; return false; }
        try
        {
            // 有界等待：GSMTC 无响应时不让宿主 UI 线程无限期卡住；读取结果由后台刷新循环异步更新
            var task = Task.Run(() => ControlAsync(appId ?? "", action));
            int wait = Math.Clamp(timeoutMs, 300, 3000);
            if (!task.Wait(wait))
            {
                lock (Gate) { _lastError = "control-timeout: GSMTC service did not respond"; }
                error = "control-timeout";
                return false;
            }
            var (ok, used) = task.GetAwaiter().GetResult();
            actualAppId = used;
            if (!ok && error.Length == 0) error = used.Length == 0 ? "no-session" : "control-rejected";
            return ok;
        }
        catch (Exception ex)
        {
            lock (Gate) { _lastError = "control: " + ex.GetBaseException().Message; }
            error = ex.GetBaseException().GetType().Name + ": " + ex.GetBaseException().Message;
            return false;
        }
    }

    private static (bool Ok, string ActualAppId) ControlAsync(string appId, string action)
    {
        var mgr = Complete(Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager.RequestAsync(), 900);
        if (mgr == null) return (false, "");
        var sessions = mgr.GetSessions();
        Windows.Media.Control.GlobalSystemMediaTransportControlsSession? target = null;
        if (appId.Length > 0)
        {
            foreach (var s in sessions)
            {
                if (string.Equals(s.SourceAppUserModelId, appId, StringComparison.OrdinalIgnoreCase)) { target = s; break; }
            }
        }
        if (target == null)
        {
            foreach (var s in sessions)
            {
                try
                {
                    if (s.GetPlaybackInfo()?.PlaybackStatus
                        == Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                    {
                        target = s;
                        break;
                    }
                }
                catch { }
            }
        }
        target ??= sessions.Count > 0 ? sessions[0] : null;
        if (target == null) return (false, "");

        bool ok;
        switch (action)
        {
            case "toggle": ok = CompleteBool(target.TryTogglePlayPauseAsync(), 900); break;
            case "play": ok = CompleteBool(target.TryPlayAsync(), 900); break;
            case "pause": ok = CompleteBool(target.TryPauseAsync(), 900); break;
            case "next": ok = CompleteBool(target.TrySkipNextAsync(), 900); break;
            case "prev": ok = CompleteBool(target.TrySkipPreviousAsync(), 900); break;
            default: return (false, "");
        }
        Log?.Invoke($"[media] control requestedAppId={appId} actualAppId={target.SourceAppUserModelId} action={action} ok={ok}");
        return (ok, target.SourceAppUserModelId ?? "");
    }

    private const long MaxCoverBytes = 2 * 1024 * 1024;

    /// <summary>
    /// 读取 GSMTC 缩略图流并把原始图片字节驻留内存（不落盘），返回内容键（哈希 + 扩展名），
    /// 供统一图标管线按内容键从内存解码。只在后台刷新任务中调用，失败返回空串。
    /// </summary>
    private static string TryCacheCover(string appId, Windows.Storage.Streams.IRandomAccessStreamReference thumb)
    {
        using var stream = Complete(thumb.OpenReadAsync(), 600);
        if (stream == null) return "";
        ulong size64 = stream.Size;
        if (size64 == 0 || size64 > (ulong)MaxCoverBytes) return "";
        uint size = (uint)size64;
        using var reader = new Windows.Storage.Streams.DataReader(stream);
        if (!CompleteLoad(reader.LoadAsync(size), 600)) return "";
        byte[] bytes = new byte[size];
        reader.ReadBytes(bytes);

        string type = (stream.ContentType ?? "").ToLowerInvariant();
        string ext = type.Contains("jpeg") || type.Contains("jpg") ? ".jpg"
            : type.Contains("webp") ? ".webp"
            : type.Contains("bmp") ? ".bmp"
            : ".png";
        string key = "mem:" + Convert.ToHexString(SHA256.HashData(bytes), 0, 8).ToLowerInvariant() + ext;
        lock (Gate) MemoryCovers[key] = bytes;
        return key;
    }

    /// <summary>当前会话中按 appId 查封面内存内容键；无会话/无封面返回空串。</summary>
    public static string CoverPathFor(string appId)
    {
        lock (Gate)
        {
            foreach (var s in Cache)
                if (string.Equals(s.AppId, appId, StringComparison.OrdinalIgnoreCase)) return s.CoverPath;
        }
        return "";
    }

    /// <summary>插件 manifest.texts["media.app.*"] 注入的应用显示名片段映射（小写片段 → 显示名）。</summary>
    private static Dictionary<string, string>? _aliasMap;
    private static string _unknownApp = "Unknown app";
    private static string _shortEdge = "Edge";
    private static string _shortChrome = "Chrome";

    /// <summary>由插件注册表在加载 manifest 时注入应用别名与短名，核心不内嵌插件显示名。</summary>
    internal static void ApplyManifestAliases(WidgetPackageManifest? manifest)
    {
        var texts = manifest?.Texts;
        if (texts == null || texts.Count == 0) return;
        _shortEdge = manifest.Text("media.short.edge", "Edge");
        _shortChrome = manifest.Text("media.short.chrome", "Chrome");
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        const string prefix = "media.app.";
        foreach (var kv in texts)
        {
            if (kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && kv.Key.Length > prefix.Length)
                map[kv.Key[prefix.Length..].ToLowerInvariant()] = kv.Value;
        }
        if (map.Count > 0) _aliasMap = map;
        _unknownApp = manifest.Text("media.app.unknown", "Unknown app");
    }

    internal static string FriendlyAppName(string appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return _unknownApp;
        string k = appId.ToLowerInvariant();
        var aliases = _aliasMap;
        if (aliases != null)
        {
            string? bestKey = null;
            foreach (var key in aliases.Keys)
                if (k.Contains(key) && (bestKey == null || key.Length > bestKey.Length)) bestKey = key;
            if (bestKey != null) return aliases[bestKey];
        }
        // 取最后一段并去掉 .exe
        string name = appId;
        int slash = Math.Max(name.LastIndexOf('\\'), name.LastIndexOf('/'));
        if (slash >= 0 && slash + 1 < name.Length) name = name[(slash + 1)..];
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        // 未命中的 UWP 包标识（如 AppleInc.AppleMusicWin_xxx!App）：取包名段、去哈希后缀。
        int bang = name.IndexOf('!');
        if (bang > 0) name = name[..bang];
        int lastDot = name.LastIndexOf('.');
        if (lastDot >= 0 && lastDot + 1 < name.Length) name = name[(lastDot + 1)..];
        int underscore = name.IndexOf('_');
        if (underscore > 0) name = name[..underscore];
        return string.IsNullOrWhiteSpace(name) ? appId : name;
    }

    /// <summary>托盘网格条目用的短应用名（桌面网格单元格宽约 1 格，需单行可读）；完整名称见 FriendlyAppName。</summary>
    internal static string ShortAppName(string appId)
    {
        string full = FriendlyAppName(appId);
        return full switch
        {
            "Microsoft Edge" => _shortEdge,
            "Google Chrome" => _shortChrome,
            _ => full,
        };
    }

}
