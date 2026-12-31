using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.ProviderProtocol;
using DesktopPallet.ProviderSdk;

namespace DesktopPallet.Providers.Clipboard;

/// <summary>
/// 剪贴板历史插件自带 provider：轮询系统剪贴板的 CF_UNICODETEXT，去重后保留最近 N 条文本，
/// 点击某条写回剪贴板。能力完全在插件包内（宿主只给通用的清单行排版与命令回传，不新增能力位/门控）。
/// 图片、文件等非文本内容因为没有 CF_UNICODETEXT 格式，不会进入历史。
/// 历史以实例存储持久化（每实例隔离），AOT 友好：不依赖反射 JSON 源生成。
/// </summary>
internal sealed class ClipboardProvider : DeclarativeFrameEngine, IWidgetProvider, IProviderEvents
{
    private const int MaxEntries = 20;
    private const int MaxTextLength = 1024;
    /// <summary>实例存储单值限额 8192 字节（JSON 字面量），留余量后按 UTF-8 字节裁剪最旧条目。</summary>
    private const int MaxStoredBytes = 7500;
    /// <summary>单条清单行高（字号倍数）：2.0 × 12 = 24px，均高且紧密排列。</summary>
    private const double RowHeight = 2.0;
    private const string KeyHistory = "clipboard.history";
    private const string CopyCommandPrefix = "clipboard.copy:";

    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint uFormat);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetClipboardSequenceNumber();
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    private readonly List<string> _history = new();
    private uint _lastSequence;
    private bool _polledOnce;

    public override string Kind => "native";

    public ClipboardProvider(ProviderRequest init)
        : base(ParseManifest(init), ParseInstance(init), null)
    {
        Load();
        if (PreviewFixture.Active)
        {
            // 无头预览夹具模式（D1-04）：不读取系统剪贴板，历史只来自夹具 clipboard 段。
            LoadFixtureHistory();
        }
        else
        {
            // 启动时把当前剪贴板文本纳入历史（去重会挡住重启后的重复插入）。
            PollClipboard();
        }
        EmitLog($"provider started: {Descriptor.Id} instance={InstanceId} history={_history.Count}");
    }

    private static WidgetPackageManifest ParseManifest(ProviderRequest init)
        => JsonSerializer.Deserialize(init.Manifest, PackageJsonContext.Default.WidgetPackageManifest)
           ?? throw new InvalidOperationException("invalid manifest");

    private static WidgetInstanceConfig? ParseInstance(ProviderRequest init)
        => string.IsNullOrWhiteSpace(init.Instance)
            ? null : JsonSerializer.Deserialize(init.Instance, SdkJsonContext.Default.WidgetInstanceConfig);

    // ---------------- 剪贴板轮询（仅文本，图片/文件不加入） ----------------

    /// <summary>宿主按 intervalMs 下发 tick；出帧前再兜底一次，保证与帧内容同批。</summary>
    public override void OnTick() => PollClipboard();

    private void PollClipboard()
    {
        if (PreviewFixture.Active) return;
        try
        {
            uint seq = GetClipboardSequenceNumber();
            if (_polledOnce && seq == _lastSequence) return;
            _polledOnce = true;
            _lastSequence = seq;
            // 只认 Unicode 文本格式：纯图片 / 文件列表 / 位图等不会进入历史。
            if (!IsClipboardFormatAvailable(CF_UNICODETEXT)) return;
            string text = ReadClipboardText();
            if (string.IsNullOrWhiteSpace(text)) return;
            if (text.Length > MaxTextLength) text = text[..MaxTextLength];
            if (_history.Count > 0 && string.Equals(_history[0], text, StringComparison.Ordinal)) return;
            // 重复内容移到最前（不产生第二条），超出上限丢弃最旧的一条。
            _history.Remove(text);
            _history.Insert(0, text);
            if (_history.Count > MaxEntries) _history.RemoveRange(MaxEntries, _history.Count - MaxEntries);
            Save();
            EmitLog($"clipboard-added: length={text.Length} history={_history.Count}");
        }
        catch (Exception ex)
        {
            EmitLog($"clipboard-poll-fail: {ex.Message}");
        }
    }

    /// <summary>夹具历史（D1-04）：按数组顺序作为显示顺序（第一条在最上），不写回实例存储。</summary>
    private void LoadFixtureHistory()
    {
        _history.Clear();
        foreach (string text in PreviewFixture.StringArray("clipboard"))
        {
            if (string.IsNullOrEmpty(text)) continue;
            _history.Add(text.Length > MaxTextLength ? text[..MaxTextLength] : text);
            if (_history.Count >= MaxEntries) break;
        }
    }

    private static string ReadClipboardText()
    {
        try
        {
            if (!OpenClipboard(IntPtr.Zero)) return "";
            try
            {
                IntPtr h = GetClipboardData(CF_UNICODETEXT);
                if (h == IntPtr.Zero) return "";
                IntPtr p = GlobalLock(h);
                if (p == IntPtr.Zero) return "";
                try { return Marshal.PtrToStringUni(p) ?? ""; }
                finally { GlobalUnlock(h); }
            }
            finally { CloseClipboard(); }
        }
        catch { return ""; }
    }

    /// <summary>写回系统剪贴板；成功后系统接管 hMem 所有权，不可 GlobalFree。</summary>
    private static bool WriteClipboardText(string text)
    {
        try
        {
            int bytes = (text.Length + 1) * 2;
            IntPtr h = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes);
            if (h == IntPtr.Zero) return false;
            IntPtr p = GlobalLock(h);
            if (p == IntPtr.Zero) { GlobalFree(h); return false; }
            try
            {
                Marshal.Copy(text.ToCharArray(), 0, p, text.Length);
                Marshal.WriteInt16(p, text.Length * 2, 0);
            }
            finally { GlobalUnlock(h); }
            if (!OpenClipboard(IntPtr.Zero)) { GlobalFree(h); return false; }
            bool ok;
            try
            {
                EmptyClipboard();
                ok = SetClipboardData(CF_UNICODETEXT, h) != IntPtr.Zero;
            }
            finally { CloseClipboard(); }
            if (!ok) GlobalFree(h);
            return ok;
        }
        catch { return false; }
    }

    // ---------------- 实例存储（base64 行分隔，避免 JSON 源生成与分隔符冲突） ----------------

    private void Load()
    {
        string raw = _store.GetString(KeyHistory, "");
        if (raw.Length == 0) return;
        foreach (string line in raw.Split('\n'))
        {
            string s = line.Trim();
            if (s.Length == 0) continue;
            try
            {
                string text = Encoding.UTF8.GetString(Convert.FromBase64String(s));
                _history.Add(text.Length > MaxTextLength ? text[..MaxTextLength] : text);
            }
            catch { /* 跳过损坏的行 */ }
            if (_history.Count >= MaxEntries) break;
        }
    }

    private static string EncodeHistory(List<string> items)
    {
        var sb = new StringBuilder();
        foreach (string s in items)
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(s)));
        }
        return sb.ToString();
    }

    /// <summary>
    /// 实例存储单值有 8192 字节限额：长文本会从最旧条目开始裁剪，保证写入不被拒绝。
    /// 短文本可保留满 20 条，长文本自动减少条数；base64 全 ASCII，仅分隔符 '\n' 在 JSON 中转义为 2 字节。
    /// </summary>
    private void Save()
    {
        while (_history.Count > 0)
        {
            string payload = EncodeHistory(_history);
            int bytes = 2 + payload.Length + Math.Max(0, _history.Count - 1);
            if (bytes <= MaxStoredBytes) break;
            _history.RemoveAt(_history.Count - 1);
        }
        if (!_store.SetString(KeyHistory, EncodeHistory(_history)))
            EmitLog("clipboard-save-fail: " + _store.LastRejectReason);
    }

    // ---------------- 帧：每条历史一行清单行 ----------------

    protected override WidgetFrame BuildFrame()
    {
        PollClipboard();
        var frame = base.BuildFrame();
        int cols = Math.Max(1, _liveCols > 0 ? _liveCols : (_instance?.Columns ?? Descriptor.Columns));
        int rows = Math.Max(1, _liveRows > 0 ? _liveRows : (_instance?.Rows ?? Descriptor.Rows));
        // 单个整区 item 承载全部历史：功能区内按清单行自然定位与滚动，
        // 宿主把外延滚动条映射到同一内容偏移（不按单元格分组、不强行均分）。
        frame.Items.Clear();
        frame.Status = $"{_history.Count}/{MaxEntries} · {Manifest.Text("clipboard.status", "点击写回")}";
        if (_history.Count == 0)
        {
            frame.EmptyText = Manifest.Text("clipboard.empty", "复制文本后在此显示历史");
            return frame;
        }
        var item = new WidgetFrameItem
        {
            Text = InstanceTitle,
            SpanCols = cols,
            SpanRows = rows,
            CellAnchor = "topLeft",
            Elements = new List<WidgetFrameElement>(_history.Count),
        };
        for (int i = 0; i < _history.Count; i++)
        {
            item.Elements.Add(new WidgetFrameElement
            {
                Text = _history[i],
                // 固定行高 + 左对齐垂直居中自动换行 + 显示不下在文末省略号（宿主通用排版原语）。
                ListRowHeight = RowHeight,
                TextOverflow = "ellipsis",
                CellAnchor = "centerLeft",
                CommandId = CopyCommandPrefix + i.ToString(CultureInfo.InvariantCulture),
            });
        }
        frame.Items.Add(item);
        frame.ScrollMode = "content";
        frame.ContentHeight = _history.Count * RowHeight * 12.0;
        return frame;
    }

    // ---------------- 命令 ----------------

    public override WidgetResult Invoke(WidgetCommand command)
    {
        string id = command?.Id ?? "";
        if (id.StartsWith(CopyCommandPrefix, StringComparison.Ordinal))
        {
            string tail = id.Substring(CopyCommandPrefix.Length);
            if (int.TryParse(tail, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx)
                && idx >= 0 && idx < _history.Count)
            {
                bool ok = WriteClipboardText(_history[idx]);
                if (ok)
                {
                    // 写回会改变剪贴板序列号：同步到最新，避免下一次轮询把自己写回的内容当成新条目。
                    _lastSequence = GetClipboardSequenceNumber();
                    SetStatusOverride(Manifest.Text("clipboard.copied", "已写回剪贴板"));
                }
                EmitLog($"clipboard-copy: index={idx} ok={ok}");
                return new WidgetResult { Handled = true, Message = ok ? "复制成功" : "" };
            }
            return new WidgetResult { Handled = true };
        }
        if (id == "clipboard.clear")
        {
            _history.Clear();
            Save();
            SetStatusOverride(Manifest.Text("clipboard.cleared", "已清空历史"));
            EmitLog("clipboard-clear");
            return new WidgetResult { Handled = true };
        }
        return base.Invoke(command ?? new WidgetCommand());
    }
}
