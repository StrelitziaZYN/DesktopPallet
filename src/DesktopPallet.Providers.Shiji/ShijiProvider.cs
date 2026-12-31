using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.ProviderProtocol;
using DesktopPallet.ProviderSdk;

namespace DesktopPallet.Providers.Shiji;

/// <summary>单条倒计时日：开始日期 + 两类提醒周期（自由每 N 天 / 每 X 年·月·日）。</summary>
internal sealed class ShijiItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string StartDate { get; set; } = "";
    /// <summary>0 = 自由日期提醒（每 N 天）；1 = 每 X 年/月/日提醒。</summary>
    public int Mode { get; set; }
    public int Days { get; set; } = 30;
    public int Every { get; set; } = 1;
    /// <summary>"年" / "月" / "日"。</summary>
    public string Unit { get; set; } = "月";
}

[JsonSerializable(typeof(List<ShijiItem>))]
internal partial class ShijiJsonContext : JsonSerializerContext { }

/// <summary>
/// 时记 provider：主界面每项占一整行合并单元格，按剩余天数升序显示「还有 N 天」；
/// 左下进入设置页，设置页上中新增、左中按行两击删除、名称右对齐「开始日期」可点击修改，
/// 每项上下两类提醒单选，右下保存后回主界面重算。
/// 数据以 Markdown 表格持久化：每个实例一份 config/widget-data/&lt;instanceId&gt;/shiji.md，
/// 保存该托盘的全部倒计时项；首次启动自动迁移旧 shiji.items JSON 数据。
/// </summary>
internal sealed class ShijiProvider : DeclarativeFrameEngine, IWidgetCommandProvider
{
    private const string KeyItems = "shiji.items";
    private const int MaxItems = 200;
    private const int MaxNameChars = 24;

    private readonly object _lock = new();
    private readonly string _mdPath;
    private List<ShijiItem> _items = new();
    private List<ShijiItem> _draft = new();
    private bool _settings;
    private string _armedDeleteId = "";
    private long _seq;

    public override string Kind => "native";

    public ShijiProvider(ProviderRequest init)
        : base(ParseManifest(init), ParseInstance(init))
    {
        string scope = InstanceId.Length > 0
            ? ConfigPaths.SafeDirName(InstanceId) : ConfigPaths.SafeDirName(Descriptor.Id);
        _mdPath = Path.Combine(ConfigPaths.WidgetDataDirectory, scope, "shiji.md");
        Load();
        EmitLog($"shiji provider started: items={_items.Count} md={_mdPath}");
    }

    private static WidgetPackageManifest ParseManifest(ProviderRequest init)
        => JsonSerializer.Deserialize(init.Manifest, PackageJsonContext.Default.WidgetPackageManifest)
           ?? throw new InvalidOperationException("invalid manifest");

    private static WidgetInstanceConfig? ParseInstance(ProviderRequest init)
        => string.IsNullOrWhiteSpace(init.Instance)
            ? null : JsonSerializer.Deserialize(init.Instance, SdkJsonContext.Default.WidgetInstanceConfig);

    private void Load()
    {
        string? existing = null;
        var list = new List<ShijiItem>();
        if (File.Exists(_mdPath))
        {
            try { existing = File.ReadAllText(_mdPath); list = ParseMarkdown(existing); }
            catch (Exception ex) { EmitLog($"shiji md read failed: {ex.Message}"); }
        }
        else
        {
            // 一次性迁移旧版实例级 JSON（shiji.items）；迁移后 md 为唯一真源。
            string raw = _store.GetString(KeyItems, "");
            if (!string.IsNullOrWhiteSpace(raw))
            {
                try { list = JsonSerializer.Deserialize(raw, ShijiJsonContext.Default.ListShijiItem) ?? new(); }
                catch { }
            }
        }
        _items = list;
        foreach (var it in _items)
        {
            if (!DateOnly.TryParseExact(it.StartDate, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out _))
                it.StartDate = PreviewClock.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            it.Days = Math.Clamp(it.Days, 1, 36500);
            it.Every = Math.Clamp(it.Every, 1, 1000);
            if (it.Mode != 0 && it.Mode != 1) it.Mode = 0;
            if (it.Unit is not ("年" or "月" or "日")) it.Unit = "月";
            if (string.IsNullOrEmpty(it.Id)) it.Id = Guid.NewGuid().ToString("N")[..8];
        }
        string md = BuildMarkdown(_items);
        if (existing == null || !string.Equals(existing, md, StringComparison.Ordinal)) Persist(md);
    }

    private void Persist(string? markdown = null)
    {
        try
        {
            ConfigStore.WriteAtomic(_mdPath, markdown ?? BuildMarkdown(_items));
        }
        catch (Exception ex)
        {
            EmitLog($"shiji md persist failed: {ex.Message}");
        }
    }

    // ---------------- Markdown 持久化（每实例一份，全部倒计时项） ----------------

    private static string BuildMarkdown(List<ShijiItem> items)
    {
        var sb = new StringBuilder();
        sb.Append("# 时记\n\n");
        sb.Append("| 名称 | 开始日期 | 提醒周期 |\n");
        sb.Append("| --- | --- | --- |\n");
        foreach (var it in items)
        {
            string name = (it.Name ?? "").Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("|", "\\|", StringComparison.Ordinal)
                .Replace("\r", " ", StringComparison.Ordinal)
                .Replace("\n", " ", StringComparison.Ordinal);
            string cycle = it.Mode == 0
                ? $"每 {it.Days} 天提醒"
                : $"每 {it.Every} {it.Unit}提醒";
            sb.Append("| ").Append(name).Append(" | ").Append(it.StartDate)
              .Append(" | ").Append(cycle).Append(" |\n");
        }
        return sb.ToString();
    }

    private static List<ShijiItem> ParseMarkdown(string text)
    {
        var result = new List<ShijiItem>();
        bool inTable = false;
        foreach (var rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim().TrimEnd('\r');
            if (!inTable)
            {
                if (line.StartsWith("| 名称", StringComparison.Ordinal)) inTable = true;
                continue;
            }
            if (!line.StartsWith("|", StringComparison.Ordinal)) break;
            if (line.Contains("---", StringComparison.Ordinal)) continue;
            var cells = SplitRow(line);
            if (cells.Count < 3) continue;
            string name = UnescapeCell(cells[0]).Trim();
            string date = cells[1].Trim();
            string cycle = cells[2].Trim();
            if (name.Length == 0) continue;
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var parsed))
                parsed = DateOnly.FromDateTime(PreviewClock.Today);
            var item = new ShijiItem
            {
                Id = Guid.NewGuid().ToString("N")[..8],
                Name = name.Length > MaxNameChars ? name[..MaxNameChars] : name,
                StartDate = parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Mode = 0, Days = 30, Every = 1, Unit = "月",
            };
            if (TryParseCycle(cycle, out int n, out string unit))
            {
                if (unit == "天") { item.Mode = 0; item.Days = Math.Clamp(n, 1, 36500); }
                else { item.Mode = 1; item.Every = Math.Clamp(n, 1, 1000); item.Unit = unit; }
            }
            result.Add(item);
        }
        return result;
    }

    private static List<string> SplitRow(string line)
    {
        var cells = new List<string>();
        var cur = new StringBuilder();
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '\\' && i + 1 < line.Length)
            {
                cur.Append(c).Append(line[i + 1]);
                i++;
            }
            else if (c == '|') { cells.Add(cur.ToString()); cur.Clear(); }
            else cur.Append(c);
        }
        cells.Add(cur.ToString());
        if (cells.Count > 0 && cells[0].Trim().Length == 0) cells.RemoveAt(0);
        if (cells.Count > 0 && cells[^1].Trim().Length == 0) cells.RemoveAt(cells.Count - 1);
        return cells;
    }

    private static string UnescapeCell(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length) { sb.Append(s[i + 1]); i++; }
            else sb.Append(s[i]);
        }
        return sb.ToString();
    }

    private static bool TryParseCycle(string text, out int number, out string unit)
    {
        number = 0;
        unit = "月";
        string s = text.Trim().Replace(" ", "", StringComparison.Ordinal)
            .Replace("\t", "", StringComparison.Ordinal);
        if (!s.StartsWith("每", StringComparison.Ordinal) || !s.EndsWith("提醒", StringComparison.Ordinal))
            return false;
        string body = s[1..^2];
        int idx = 0;
        while (idx < body.Length && char.IsAsciiDigit(body[idx])) idx++;
        if (idx == 0 || !int.TryParse(body[..idx], NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
            return false;
        unit = body[idx..];
        return unit is "天" or "年" or "月" or "日";
    }

    private static List<ShijiItem> Clone(IEnumerable<ShijiItem> src)
    {
        var list = new List<ShijiItem>();
        foreach (var it in src)
            list.Add(new ShijiItem
            {
                Id = it.Id, Name = it.Name, StartDate = it.StartDate,
                Mode = it.Mode, Days = it.Days, Every = it.Every, Unit = it.Unit,
            });
        return list;
    }

    // ---------------- 日期推算 ----------------

    private static DateOnly AddPeriod(DateOnly d, long every, string unit)
    {
        if (unit == "日")
            return every > DateOnly.MaxValue.DayNumber - d.DayNumber
                ? DateOnly.MaxValue : d.AddDays((int)every);
        long y = d.Year, m = d.Month;
        if (unit == "年") y += every;
        else
        {
            long totalMonths = y * 12 + (m - 1) + every;
            y = totalMonths / 12;
            m = totalMonths % 12 + 1;
        }
        if (y < 1) return DateOnly.MinValue;
        if (y > 9999) return DateOnly.MaxValue;
        int day = Math.Min(d.Day, DateTime.DaysInMonth((int)y, (int)m));
        return new DateOnly((int)y, (int)m, day);
    }

    private static DateOnly NextOccurrence(ShijiItem item, DateOnly today)
    {
        if (!DateOnly.TryParseExact(item.StartDate, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var start))
            start = today;
        if (item.Mode == 0)
        {
            int n = Math.Max(1, item.Days);
            int diff = today.DayNumber - start.DayNumber;
            if (diff <= 0) return start;
            if (diff % n == 0) return today; // 当天为提醒日 → 还有 0 天
            int k = diff / n + 1;
            return start.AddDays((int)Math.Min(int.MaxValue, (long)k * n));
        }
        // 始终以开始日期为锚点推算第 k 次（月/年取月末），避免逐次累加造成 31 日漂移成 28 日
        long step = Math.Max(1, item.Every);
        for (int k = 0; k <= 100000; k++)
        {
            var cur = AddPeriod(start, step * k, item.Unit);
            if (cur >= today) return cur;
        }
        return DateOnly.MaxValue;
    }

    private static int RemainingDays(ShijiItem item, DateOnly today)
        => NextOccurrence(item, today).DayNumber - today.DayNumber;

    // ---------------- 帧 ----------------

    public override WidgetFrame GetFrame()
    {
        lock (_lock)
        {
            int cols = Math.Max(1, _liveCols > 0 ? _liveCols : (_instance?.Columns ?? Descriptor.Columns));
            int rows = Math.Max(1, _liveRows > 0 ? _liveRows : (_instance?.Rows ?? Descriptor.Rows));
            return _settings ? BuildSettingsFrame(cols, rows) : BuildMainFrame(cols, rows);
        }
    }

    private WidgetFrame BuildMainFrame(int cols, int rows)
    {
        var today = DateOnly.FromDateTime(PreviewClock.Today);
        var sorted = new List<(ShijiItem Item, int Days)>();
        foreach (var it in _items)
            sorted.Add((it, RemainingDays(it, today)));
        sorted.Sort((a, b) =>
        {
            int cmp = a.Days.CompareTo(b.Days);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Item.Name, b.Item.Name);
        });

        var frame = new WidgetFrame
        {
            Title = Manifest.Text("shiji.title", "时记"),
            Icon = "calendar",
            Status = sorted.Count == 0
                ? Manifest.Text("shiji.empty", "暂无倒计时日 · 左下设置添加")
                : Manifest.Text("shiji.mainStatus", "按剩余天数升序"),
            EmptyText = Manifest.Text("shiji.empty", "暂无倒计时日 · 左下设置添加"),
            ShowSettingsButton = true,
            Sequence = ++_seq,
        };

        foreach (var (it, days) in sorted)
        {
            frame.Items.Add(new WidgetFrameItem
            {
                Text = it.Name,
                SpanCols = cols,
                SpanRows = 1,
                CellAnchor = "center",
                Clickable = false,
                Elements = new List<WidgetFrameElement>
                {
                    new()
                    {
                        Text = it.Name,
                        Units = "cell",
                        X = 0.03f, Y = 0.04f, W = 0.52f, H = 0.92f,
                        CellAnchor = "centerLeft",
                        FontScale = 1.55f,
                    },
                    new()
                    {
                        Text = $"还有 {days} 天",
                        Units = "cell",
                        X = 0.56f, Y = 0.04f, W = 0.41f, H = 0.92f,
                        CellAnchor = "centerRight",
                        FontScale = 1.55f,
                    },
                },
            });
        }
        return frame;
    }

    private WidgetFrame BuildSettingsFrame(int cols, int rows)
    {
        var frame = new WidgetFrame
        {
            Title = Manifest.Text("shiji.settingsTitle", "时记 · 设置"),
            Icon = "calendar",
            Status = Manifest.Text("shiji.settingsStatus", "开始日期与周期 · 保存生效"),
            ShowSettingsButton = true,
            SettingsButtonIcon = "glyph:E713",
            SettingsButtonCommandId = "",
            SettingsButtonInteractive = false,
            Sequence = ++_seq,
        };
        // 区 1 左上返回 / 区 2 上中新增 / 区 5 右下保存 / 区 7 左下静态设置图标（不参与命中与交互）
        frame.Slots.Add(new WidgetFrameSlot { Slot = "topLeft", Icon = "back", CommandId = "back",
            Tooltip = Manifest.Text("shiji.back", "返回（放弃未保存修改）") });
        frame.Slots.Add(new WidgetFrameSlot { Slot = "top", Icon = "glyph:E710", CommandId = "shiji.add",
            Tooltip = Manifest.Text("shiji.add", "增加倒计时日") });
        frame.Slots.Add(new WidgetFrameSlot { Slot = "bottomRight", Icon = "glyph:E74E", CommandId = "save",
            Tooltip = Manifest.Text("shiji.save", "保存并返回") });

        var sorted = SortedDraft();
        for (int i = 0; i < sorted.Count; i++)
        {
            var it = sorted[i];
            bool free = it.Mode == 0;
            bool armed = _armedDeleteId == it.Id;
            frame.Items.Add(new WidgetFrameItem
            {
                Text = it.Name,
                SpanCols = cols,
                SpanRows = 1,
                CellAnchor = "topLeft",
                Clickable = false,
                Elements = new List<WidgetFrameElement>
                {
                    // 内容统一内缩 0.06 格，避让左外延按行删除按钮；三行等高、同中心距，
                    // radio / input / date / dropdown / label 均垂直居中，保证基线一致。
                    // 第一行：名称（原位编辑） + 「开始日期」 + 日期（点击弹八区日历对话框）
                    new()
                    {
                        Control = "input", Text = it.Name,
                        CommandId = "shiji.name:" + it.Id,
                        Units = "cell", X = 0.06f, Y = 0.03f, W = 0.40f, H = 0.24f,
                    },
                    new()
                    {
                        Control = "label", Text = Manifest.Text("shiji.startDateLabel", "开始日期"),
                        Units = "cell", X = 0.49f, Y = 0.03f, W = 0.16f, H = 0.24f,
                        CellAnchor = "centerRight", FontScale = 0.90f,
                    },
                    new()
                    {
                        Control = "date", Text = it.StartDate,
                        CommandId = "shiji.date:" + it.Id,
                        Units = "cell", X = 0.66f, Y = 0.03f, W = 0.28f, H = 0.24f,
                    },
                    // 第二行：自由日期提醒（每 N 天提醒）
                    new()
                    {
                        Control = "radio", Text = Manifest.Text("shiji.freeLabel", "自由日期提醒：每"),
                        Value = free ? 1 : 0, CommandId = "shiji.mode:free:" + it.Id,
                        Units = "cell", X = 0.06f, Y = 0.36f, W = 0.37f, H = 0.24f,
                    },
                    new()
                    {
                        Control = "input", Text = it.Days.ToString(CultureInfo.InvariantCulture),
                        CommandId = "shiji.days:" + it.Id,
                        Units = "cell", X = 0.44f, Y = 0.36f, W = 0.10f, H = 0.24f,
                    },
                    new()
                    {
                        Control = "label", Text = Manifest.Text("shiji.daysSuffix", "天提醒"),
                        Units = "cell", X = 0.55f, Y = 0.36f, W = 0.16f, H = 0.24f,
                        CellAnchor = "centerLeft", FontScale = 0.90f,
                    },
                    // 第三行：每 X 提醒（每 N 年/月/日 提醒）
                    new()
                    {
                        Control = "radio", Text = Manifest.Text("shiji.cycleLabel", "每 X 提醒：每"),
                        Value = free ? 0 : 1, CommandId = "shiji.mode:cycle:" + it.Id,
                        Units = "cell", X = 0.06f, Y = 0.69f, W = 0.37f, H = 0.24f,
                    },
                    new()
                    {
                        Control = "input", Text = it.Every.ToString(CultureInfo.InvariantCulture),
                        CommandId = "shiji.every:" + it.Id,
                        Units = "cell", X = 0.44f, Y = 0.69f, W = 0.10f, H = 0.24f,
                    },
                    new()
                    {
                        Control = "dropdown", Text = it.Unit,
                        Options = new List<string> { "年", "月", "日" },
                        CommandId = "shiji.unit:" + it.Id,
                        Units = "cell", X = 0.55f, Y = 0.69f, W = 0.12f, H = 0.24f,
                    },
                    new()
                    {
                        Control = "label", Text = Manifest.Text("shiji.unitSuffix", "提醒"),
                        Units = "cell", X = 0.68f, Y = 0.69f, W = 0.12f, H = 0.24f,
                        CellAnchor = "centerLeft", FontScale = 0.90f,
                    },
                },
            });
            // 左中外延按行删除按钮：与内容行 0..n-1 一一水平对齐；首击红底，再击删除
            frame.ExtensionButtons.Add(new WidgetFrameExtensionButton
            {
                Slot = "left",
                Row = i,
                Icon = "glyph:E74D",
                CommandId = "shiji.del:" + it.Id,
                Tooltip = armed
                    ? Manifest.Text("shiji.delConfirm", "再次点击删除")
                    : Manifest.Text("shiji.delHint", "点击一次标记删除，再点一次确认"),
                Tone = armed ? "danger" : "",
            });
        }
        return frame;
    }

    private List<ShijiItem> SortedDraft()
    {
        var today = DateOnly.FromDateTime(PreviewClock.Today);
        var list = new List<(ShijiItem Item, int Days)>();
        foreach (var it in _draft)
            list.Add((it, RemainingDays(it, today)));
        list.Sort((a, b) =>
        {
            int cmp = a.Days.CompareTo(b.Days);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Item.Name, b.Item.Name);
        });
        var result = new List<ShijiItem>(list.Count);
        foreach (var (it, _) in list) result.Add(it);
        return result;
    }

    // ---------------- 命令 ----------------

    public override WidgetResult Invoke(WidgetCommand command)
    {
        string id = command?.Id ?? "";
        string args = (command?.Args ?? "").Trim();
        lock (_lock)
        {
            if (id == "settings")
            {
                _settings = true;
                _draft = Clone(_items);
                _armedDeleteId = "";
                return Ok();
            }
            if (id == "back")
            {
                _settings = false;
                _draft = new List<ShijiItem>();
                _armedDeleteId = "";
                return Ok();
            }
            if (id == "save")
            {
                if (_settings)
                {
                    _items = Clone(_draft);
                    Persist();
                    _settings = false;
                    _draft = new List<ShijiItem>();
                    _armedDeleteId = "";
                }
                return Ok();
            }
            if (!_settings) return new WidgetResult { Handled = false };

            if (id == "shiji.add")
            {
                if (_draft.Count >= MaxItems)
                    return new WidgetResult { Handled = true, Message = "最多 200 项" };
                _draft.Add(new ShijiItem
                {
                    Id = Guid.NewGuid().ToString("N")[..8],
                    Name = "新倒计时",
                    StartDate = PreviewClock.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    Mode = 0,
                    Days = 30,
                    Every = 1,
                    Unit = "月",
                });
                _armedDeleteId = "";
                return Ok();
            }
            if (id.StartsWith("shiji.del:", StringComparison.Ordinal))
            {
                string target = id["shiji.del:".Length..];
                if (_armedDeleteId == target)
                {
                    int idx = _draft.FindIndex(x => x.Id == target);
                    if (idx >= 0) _draft.RemoveAt(idx);
                    _armedDeleteId = "";
                }
                else if (_draft.Exists(x => x.Id == target))
                {
                    _armedDeleteId = target;
                }
                return Ok();
            }

            var item = FindDraft(id);
            if (item == null) return new WidgetResult { Handled = false };

            if (id.StartsWith("shiji.name:", StringComparison.Ordinal))
            {
                if (args.Length > 0)
                {
                    item.Name = args.Length > MaxNameChars ? args[..MaxNameChars] : args;
                    _armedDeleteId = "";
                }
                return Ok();
            }
            if (id.StartsWith("shiji.date:", StringComparison.Ordinal))
            {
                // 日期元素文案为「开始日期 YYYY-MM-DD」，可点击修改
                if (args.Length > 0)
                {
                    string raw = args.StartsWith("开始日期", StringComparison.Ordinal)
                        ? args["开始日期".Length..].Trim() : args;
                    if (DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out var parsed))
                    {
                        item.StartDate = parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        _armedDeleteId = "";
                    }
                    else return new WidgetResult { Handled = true, Message = "日期格式应为 YYYY-MM-DD" };
                }
                return Ok();
            }
            if (id.StartsWith("shiji.mode:free:", StringComparison.Ordinal)) { item.Mode = 0; return Ok(); }
            if (id.StartsWith("shiji.mode:cycle:", StringComparison.Ordinal)) { item.Mode = 1; return Ok(); }
            if (id.StartsWith("shiji.days:", StringComparison.Ordinal))
            {
                if (int.TryParse(args, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n >= 1)
                { item.Days = Math.Clamp(n, 1, 36500); _armedDeleteId = ""; }
                return Ok();
            }
            if (id.StartsWith("shiji.every:", StringComparison.Ordinal))
            {
                if (int.TryParse(args, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n >= 1)
                { item.Every = Math.Clamp(n, 1, 1000); _armedDeleteId = ""; }
                return Ok();
            }
            if (id.StartsWith("shiji.unit:", StringComparison.Ordinal))
            {
                if (args is "年" or "月" or "日") { item.Unit = args; _armedDeleteId = ""; }
                return Ok();
            }
            return new WidgetResult { Handled = false };
        }
    }

    private ShijiItem? FindDraft(string commandId)
    {
        foreach (var prefix in new[] { "shiji.name:", "shiji.date:", "shiji.mode:free:", "shiji.mode:cycle:",
                     "shiji.days:", "shiji.every:", "shiji.unit:" })
        {
            if (commandId.StartsWith(prefix, StringComparison.Ordinal))
            {
                string tail = commandId[prefix.Length..];
                int colon = tail.IndexOf(':');
                string id = colon >= 0 ? tail[..colon] : tail;
                return _draft.Find(x => x.Id == id);
            }
        }
        return null;
    }

    private static WidgetResult Ok() => new() { Handled = true };
}
