using System.Runtime.InteropServices;
using System.Text.Json;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.ProviderProtocol;
using DesktopPallet.ProviderSdk;

namespace DesktopPallet.Providers.FocusTimer;

/// <summary>
/// 番茄钟插件自带 provider：专注/短休/长休计时、状态持久化（实例存储）、到期提示音与状态栏文案。
/// 计时以 UTC 截止时刻为准，托盘关闭或宿主重启后可按剩余时间恢复；宿主只负责渲染通用文本/进度条。
/// </summary>
internal sealed class FocusTimerProvider : DeclarativeFrameEngine, IWidgetProvider, IProviderEvents
{
    private const string KeyMode = "mode";
    private const string KeyRunning = "running";
    private const string KeyEndAt = "endAtUtcMs";
    private const string KeyRemaining = "remainingMs";
    private const string KeyFocusMin = "focusMin";
    private const string KeyShortMin = "shortMin";
    private const string KeyLongMin = "longMin";
    private const string KeyCompleted = "completedFocus";

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool MessageBeep(uint uType);

    public override string Kind => "native";

    public FocusTimerProvider(ProviderRequest init)
        : base(ParseManifest(init), ParseInstance(init), null)
    {
        EmitLog($"provider started: {Descriptor.Id} instance={InstanceId}");
    }

    private static WidgetPackageManifest ParseManifest(ProviderRequest init)
        => JsonSerializer.Deserialize(init.Manifest, PackageJsonContext.Default.WidgetPackageManifest)
           ?? throw new InvalidOperationException("invalid manifest");

    private static WidgetInstanceConfig? ParseInstance(ProviderRequest init)
        => string.IsNullOrWhiteSpace(init.Instance)
            ? null : JsonSerializer.Deserialize(init.Instance, SdkJsonContext.Default.WidgetInstanceConfig);

    private string Mode
    {
        get
        {
            string m = _store.GetString(KeyMode, "focus").Trim().ToLowerInvariant();
            return m is "short" or "long" ? m : "focus";
        }
        set => _store.SetString(KeyMode, value);
    }

    private bool Running => _store.GetBool(KeyRunning, false);

    private int Minutes(string key, int fallback)
    {
        // 选项值为纯数字（单位「分钟」由字段 valueSuffix 单独声明、仅用于显示），
        // 这里仍兼容历史上可能带单位的存储值（如 "25 分钟"）。
        string raw = _store.GetString(key, "").Trim();
        int start = 0;
        while (start < raw.Length && !char.IsAsciiDigit(raw[start])) start++;
        int end = start;
        while (end < raw.Length && char.IsAsciiDigit(raw[end])) end++;
        return end > start && int.TryParse(raw.AsSpan(start, end - start), out int v) && v is >= 1 and <= 180
            ? v : fallback;
    }

    private int TotalMinutes => Mode switch
    {
        "short" => Minutes(KeyShortMin, 5),
        "long" => Minutes(KeyLongMin, 15),
        _ => Minutes(KeyFocusMin, 25),
    };

    private long TotalMs => (long)TotalMinutes * 60_000L;

    private long RemainingMs()
    {
        if (Running)
        {
            long endAt = ReadLong(KeyEndAt, 0);
            if (endAt > 0) return Math.Max(0, endAt - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            return TotalMs;
        }
        long rem = ReadLong(KeyRemaining, -1);
        return rem >= 0 ? Math.Min(rem, TotalMs) : TotalMs;
    }

    private long ReadLong(string key, long fallback)
        => long.TryParse(_store.GetString(key, ""), out long v) ? v : fallback;

    private void SaveRemaining(long ms) => _store.SetString(KeyRemaining, ms.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private void SaveEndAt(long utcMs) => _store.SetString(KeyEndAt, utcMs.ToString(System.Globalization.CultureInfo.InvariantCulture));

    protected override WidgetFrame BuildFrame()
    {
        var frame = base.BuildFrame();
        long rem = RemainingMs();
        bool running = Running;
        if (running && rem <= 0)
        {
            // 到期：停止计时，提示下一阶段，播放一次系统提示音（EV-12 通知原语未落地前的降级路径）。
            _store.SetBool(KeyRunning, false);
            SaveRemaining(0);
            running = false;
            string done = Mode == "focus" ? "专注完成，休息一下" : "休息结束，开始下一轮专注";
            if (Mode == "focus")
            {
                int doneCount = (int)ReadLong(KeyCompleted, 0) + 1;
                _store.SetString(KeyCompleted, doneCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            SetStatusOverride(done);
            try { MessageBeep(0x40); } catch { }
            EmitLog($"timer-complete: mode={Mode} completed={ReadLong(KeyCompleted, 0)}");
        }

        int cols = Math.Max(1, _liveCols > 0 ? _liveCols : (_instance?.Columns ?? Descriptor.Columns));
        int rows = Math.Max(1, _liveRows > 0 ? _liveRows : (_instance?.Rows ?? Descriptor.Rows));
        long total = Math.Max(1L, TotalMs);
        long left = Math.Min(total, RemainingMs());
        string phase = Mode switch
        {
            "short" => Manifest.Text("timer.short", "短休"),
            "long" => Manifest.Text("timer.long", "长休"),
            _ => Manifest.Text("timer.focus", "专注"),
        };
        string clock = $"{left / 60_000:D2}:{(left / 1000) % 60:D2}";
        string suffix = running
            ? Manifest.Text("timer.running", "计时中")
            : (left == 0 ? Manifest.Text("timer.done", "已到期") : Manifest.Text("timer.paused", "已暂停"));

        frame.Items.Clear();
        frame.Items.Add(new WidgetFrameItem
        {
            Text = phase,
            SubText = clock + " · " + suffix,
            Value = (double)left / total,
            Tooltip = $"{phase} · {clock}（{suffix}）",
            SpanCols = cols,
            SpanRows = rows,
            CellAnchor = "center",
            // 中央专注信息与计时放大 1.5×：单一铺满元素声明字号，宿主按 FontScale 同步缩放主/副文本与行高。
            Elements = new List<WidgetFrameElement>
            {
                new WidgetFrameElement
                {
                    Text = phase,
                    SubText = clock + " · " + suffix,
                    Value = (double)left / total,
                    CellAnchor = "center",
                    FontScale = 1.5,
                }
            },
        });
        // 顶中按钮组第 1 项动态反映运行态（play / pause）；其余按钮保持 manifest 声明。
        if (frame.TopButtons.Count > 0)
            frame.TopButtons[0].Icon = running ? "pause" : "play";
        return frame;
    }

    public override WidgetResult Invoke(WidgetCommand command)
    {
        string id = command?.Id ?? "";
        if (id == "timer.toggle")
        {
            if (Running)
            {
                long left = RemainingMs();
                _store.SetBool(KeyRunning, false);
                SaveRemaining(left);
            }
            else
            {
                long left = RemainingMs();
                if (left <= 0) left = TotalMs;
                SaveRemaining(left);
                SaveEndAt(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + left);
                _store.SetBool(KeyRunning, true);
            }
            EmitLog($"timer-toggle: mode={Mode} running={Running} remaining={RemainingMs()}ms");
            return new WidgetResult { Handled = true };
        }
        if (id == "timer.reset")
        {
            _store.SetBool(KeyRunning, false);
            SaveRemaining(TotalMs);
            EmitLog($"timer-reset: mode={Mode} total={TotalMs}ms");
            return new WidgetResult { Handled = true };
        }
        if (id == "timer.mode")
        {
            Mode = Mode switch { "focus" => "short", "short" => "long", _ => "focus" };
            _store.SetBool(KeyRunning, false);
            SaveRemaining(TotalMs);
            EmitLog($"timer-mode: {Mode} total={TotalMs}ms");
            return new WidgetResult { Handled = true };
        }
        return base.Invoke(command ?? new WidgetCommand());
    }
}
