using System.Text;
using System.Text.Json;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.ProviderProtocol;
using DesktopPallet.ProviderSdk;

namespace DesktopPallet.Providers.MediaControl;

/// <summary>
/// 媒体控制插件自带 provider：GSMTC 媒体会话、播放控制、封面字节与多源登记顺序全部在本进程内；
/// 通用声明式引擎来自 ProviderSdk（与宿主共用的唯一实现），本类只负责媒体数据源与命令。
/// </summary>
internal sealed class MediaControlProvider : DeclarativeFrameEngine, IWidgetProvider, IProviderEvents
{
    private string _selectedAppId = "";
    private readonly Dictionary<string, string> _coverRequests = new(StringComparer.OrdinalIgnoreCase);

    public override string Kind => "native";

    public MediaControlProvider(ProviderRequest init)
        : base(ParseManifest(init), ParseInstance(init), null)
    {
        MediaProbe.ApplyManifestAliases(Manifest);
        MediaProbe.EnsureStarted();
        MediaProbe.Log += m => EmitLog(m);
        EmitLog($"provider started: {Descriptor.Id} instance={InstanceId}");
    }

    private static WidgetPackageManifest ParseManifest(ProviderRequest init)
        => JsonSerializer.Deserialize(init.Manifest, PackageJsonContext.Default.WidgetPackageManifest)
           ?? throw new InvalidOperationException("invalid manifest");

    private static WidgetInstanceConfig? ParseInstance(ProviderRequest init)
        => string.IsNullOrWhiteSpace(init.Instance)
            ? null : JsonSerializer.Deserialize(init.Instance, SdkJsonContext.Default.WidgetInstanceConfig);

    // ---------------- 媒体数据源（provider 自有能力） ----------------

    private MediaProbe.Session? SelectedSession()
    {
        var sessions = MediaProbe.GetSessions();
        if (sessions.Count == 0) { _selectedAppId = ""; return null; }
        if (_selectedAppId.Length > 0)
            foreach (var s in sessions)
                if (string.Equals(s.AppId, _selectedAppId, StringComparison.OrdinalIgnoreCase)) return s;
        _selectedAppId = "";
        return sessions[0];
    }

    protected override bool IsRunning() => SelectedSession()?.Playing == true;

    protected override List<(string Key, string Name)> GetSourceOptions(string sourceName) => DistinctOptions();

    protected override bool HasMultiOption() => DistinctOptions().Count > 1;

    private List<(string AppId, string AppName)> DistinctOptions()
    {
        var result = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in MediaProbe.GetSessions())
        {
            if (string.IsNullOrWhiteSpace(s.AppId)) continue;
            if (!seen.Add(s.AppId)) continue;
            result.Add((s.AppId, s.AppName));
        }
        return result;
    }

    protected override bool AppendPluginPrimitive(List<WidgetFrameItem> items, WidgetPrimitiveDef p)
    {
        string type = (p.Type ?? "").Trim().ToLowerInvariant();
        switch (type)
        {
            case "media":
                AppendMediaItems(items);
                return true;
            case "media-control":
                AppendMediaControl(items);
                return true;
            default:
                return false;
        }
    }

    private void AppendMediaItems(List<WidgetFrameItem> items)
    {
        var visibleField = FindVisibleAppsField();
        foreach (var s in MediaProbe.GetSessions())
        {
            if (visibleField != null && !IsOptionSelected(visibleField, s.AppId)) continue;
            string sub;
            if (!string.IsNullOrWhiteSpace(s.Title))
                sub = string.IsNullOrWhiteSpace(s.Artist) ? s.Title : s.Title + " · " + s.Artist;
            else
                sub = Manifest.Text(s.Playing ? "media.playing" : "media.paused", s.Playing ? "Playing" : "Paused");
            string state = Manifest.Text(s.Playing ? "media.playing" : "media.paused", s.Playing ? "Playing" : "Paused");
            var tipSb = new StringBuilder();
            tipSb.Append(s.AppName);
            if (!string.IsNullOrWhiteSpace(s.Title)) tipSb.Append(" · ").Append(s.Title);
            if (!string.IsNullOrWhiteSpace(s.Artist)) tipSb.Append(" · ").Append(s.Artist);
            tipSb.Append(Manifest.Text("media.item.suffix", "（{state}）· {hint}",
                ("state", state), ("hint", Manifest.Text("media.toggle.hint", "Click to play / pause"))));
            items.Add(new WidgetFrameItem
            {
                Text = MediaProbe.ShortAppName(s.AppId),
                SubText = sub,
                Icon = s.Playing ? "pause" : "play",
                CommandId = "media.toggle:" + s.AppId,
                Tooltip = tipSb.ToString(),
            });
        }
    }

    /// <summary>
    /// 媒体控制专用原语：封面为正方形黑胶（播放旋转/暂停静止）；信息条与进度条共享单元格；
    /// 无会话时显示空黑胶唱片 + 空态文案 + 空进度条，与有源共用同一布局。
    /// </summary>
    private void AppendMediaControl(List<WidgetFrameItem> items)
    {
        var s = SelectedSession();
        string? emptyTitle = Manifest.Ui?.EmptyText;
        if (string.IsNullOrWhiteSpace(emptyTitle))
            emptyTitle = Manifest.Text("media.empty", "没有正在播放的媒体");
        string title = s == null
            ? emptyTitle
            : (string.IsNullOrWhiteSpace(s.Title)
                ? Manifest.Text("media.unknownTitle", "Unknown title") : s.Title);
        string artist = s == null ? "" : (string.IsNullOrWhiteSpace(s.Artist)
            ? Manifest.Text("media.unknownArtist", "Unknown artist") : s.Artist);
        string tip = s == null ? title : Manifest.Text("media.tip", "{title}\n{artist} · {app}（{state}）",
            ("title", title), ("artist", artist), ("app", s.AppName),
            ("state", Manifest.Text(s.Playing ? "media.playing" : "media.paused", s.Playing ? "Playing" : "Paused")));
        string coverPath = s?.CoverPath ?? "";
        bool playing = s?.Playing == true;
        if (coverPath.Length > 0 && s != null)
        {
            // 封面字节随帧回传给宿主：provider 进程与宿主分离，字节经通用附件通道传递。
            var bytes = MediaProbe.GetCoverBytes(coverPath);
            if (bytes != null && bytes.Length > 0) _coverRequests[coverPath] = Convert.ToBase64String(bytes);
        }
        double progress = s != null && s.DurationSec > 0
            ? Math.Clamp(s.PositionSec / s.DurationSec, 0, 1) : 0;

        int cols = Math.Max(1, _liveCols > 0 ? _liveCols : (_instance?.Columns ?? Descriptor.Columns));
        int rows = Math.Max(1, _liveRows > 0 ? _liveRows : (_instance?.Rows ?? Descriptor.Rows));

        var elements = new List<WidgetFrameElement>();
        WidgetFrameItem item;
        if (rows == 1 && cols >= 3)
        {
            int infoCols = Math.Max(2, cols - 1);
            elements.Add(new WidgetFrameElement
            {
                Col = 0, Row = 0, SpanCols = 1, SpanRows = 1,
                Anim = new WidgetAnimDef { Type = "rotate", Speed = DefaultAnimSpeed("rotate"), Running = playing },
            });
            elements.Add(new WidgetFrameElement
            {
                Col = 1, Row = 0, SpanCols = infoCols, SpanRows = 1,
                Text = title, SubText = artist, Value = progress,
                ContentWidthRatio = 0.8,
                Anim = new WidgetAnimDef { Type = "marquee", Speed = DefaultAnimSpeed("marquee"), Running = true },
            });
            item = new WidgetFrameItem
            {
                Text = title, SubText = artist, Icon = "", CoverPath = coverPath,
                Tooltip = tip,
                SpanCols = Math.Max(1, cols), SpanRows = 1, CellAnchor = "center", Value = -1,
                Elements = elements,
            };
        }
        else
        {
            int coverN = Math.Max(1, Math.Min(rows, cols));
            bool stackedInfo = cols < rows;
            int itemCols = coverN;
            int itemRows = stackedInfo ? coverN + 1 : coverN;
            elements.Add(new WidgetFrameElement
            {
                Col = 0, Row = 0, SpanCols = coverN, SpanRows = coverN,
                Anim = new WidgetAnimDef { Type = "rotate", Speed = DefaultAnimSpeed("rotate"), Running = playing },
            });
            if (stackedInfo)
            {
                elements.Add(new WidgetFrameElement
                {
                    Col = 0, Row = coverN, SpanCols = coverN, SpanRows = 1,
                    Text = title, SubText = artist, Value = progress,
                    ContentWidthRatio = 0.8,
                    Anim = new WidgetAnimDef { Type = "marquee", Speed = DefaultAnimSpeed("marquee"), Running = true },
                });
            }
            item = new WidgetFrameItem
            {
                Text = title, SubText = artist, Icon = "", CoverPath = coverPath,
                Tooltip = tip,
                SpanCols = itemCols, SpanRows = itemRows, CellAnchor = "center", Value = -1,
                Elements = elements,
            };
        }
        items.Add(item);
    }

    private WidgetSettingField? FindVisibleAppsField()
    {
        var fields = Manifest.Settings?.Fields;
        if (fields == null) return null;
        foreach (var f in fields)
        {
            if (f != null && string.Equals(f.Type, "multiSelect", StringComparison.OrdinalIgnoreCase)
                && string.Equals(f.OptionsSource, "media.apps", StringComparison.OrdinalIgnoreCase))
                return f;
        }
        return null;
    }

    // ---------------- 命令（媒体专属部分） ----------------

    public override WidgetResult Invoke(WidgetCommand command)
    {
        string id = command?.Id ?? "";
        if (id.Length == 0) return new WidgetResult { Handled = false };
        if (id == "media.retry") { MediaProbe.Kick(); return new WidgetResult { Handled = true }; }
        if (id.StartsWith("media.", StringComparison.Ordinal))
        {
            HandleMediaCommand(id);
            return new WidgetResult { Handled = true };
        }
        return base.Invoke(command ?? new WidgetCommand());
    }

    private void HandleMediaCommand(string id)
    {
        if (id.StartsWith("media.cycle:", StringComparison.OrdinalIgnoreCase))
        {
            HandleMediaCycle(id.Substring("media.cycle:".Length).Trim().ToLowerInvariant());
            return;
        }
        string rest = id.Substring("media.".Length);
        int sep = rest.IndexOf(':');
        string action = sep >= 0 ? rest.Substring(0, sep) : rest;
        string appId = sep >= 0 ? rest.Substring(sep + 1) : "";
        if (appId.Length == 0) appId = SelectedSession()?.AppId ?? "";
        action = action.Trim().ToLowerInvariant();
        if (action == "playpause") action = "toggle";
        if (action is not ("toggle" or "play" or "pause" or "next" or "prev")) return;
        bool ok = MediaProbe.Control(appId, action, out string actualAppId, out string error);
        EmitLog($"media-command: {action} app={appId} actual={actualAppId} ok={ok}" + (error.Length > 0 ? " err=" + error : ""));
        if (!ok || !string.Equals(appId, actualAppId, StringComparison.OrdinalIgnoreCase))
        {
            SetStatusOverride(ok
                ? Manifest.Text("media.status.applied", "Media control applied to {app}",
                    ("app", MediaProbe.FriendlyAppName(actualAppId)))
                : Manifest.Text("media.status.failed", "Media control failed: {err}",
                    ("err", error.Length > 0 ? error : Manifest.Text("media.status.unknown", "Unknown reason"))));
        }
    }

    /// <summary>媒体源循环切换（外延区左右箭头）：按 MediaProbe 登记顺序选上一个/下一个，首尾回绕；仅内存态、不落盘。</summary>
    private void HandleMediaCycle(string direction)
    {
        if (direction != "prev" && direction != "next") return;
        var apps = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in MediaProbe.GetSessions())
            if (!string.IsNullOrWhiteSpace(s.AppId) && seen.Add(s.AppId)) apps.Add(s.AppId);
        if (apps.Count <= 1)
        {
            EmitLog($"media-cycle: {direction} ignored (sources={apps.Count})");
            return;
        }
        string current = SelectedSession()?.AppId ?? "";
        int idx = apps.FindIndex(a => string.Equals(a, current, StringComparison.OrdinalIgnoreCase));
        int next = idx < 0 ? 0
            : (direction == "next" ? (idx + 1) % apps.Count : (idx - 1 + apps.Count) % apps.Count);
        string target = apps[next];
        _selectedAppId = target;
        EmitLog($"media-cycle: {direction} {current} -> {target} (sources={apps.Count})");
    }

    /// <summary>随帧回传封面字节附件（内容键 → 原始字节），由宿主进程通用封面库接收。</summary>
    public override void CollectAttachments(List<ProviderAttachment> outAttachments)
    {
        if (_coverRequests.Count == 0) return;
        foreach (var kv in _coverRequests)
        {
            byte[] bytes = Convert.FromBase64String(kv.Value);
            outAttachments.Add(new ProviderAttachment { Key = kv.Key, Bytes = bytes });
        }
        _coverRequests.Clear();
    }
}
