using System.Text.Json;
using System.Text.Json.Serialization;
using DesktopPallet.Core;

namespace DesktopPallet.Host.Framework;

/// <summary>某个组件已授予 AppContainer SID 的路径记录（卸载时据此撤销）。</summary>
internal sealed class WidgetAclEntry
{
    public string Id { get; set; } = "";
    public string Sid { get; set; } = "";
    public List<string> Paths { get; set; } = new();
    public string UpdatedUtc { get; set; } = "";
}

internal sealed class WidgetAclFile
{
    public List<WidgetAclEntry> Entries { get; set; } = new();
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(WidgetAclFile))]
internal partial class WidgetAclJsonContext : JsonSerializerContext
{
}

/// <summary>
/// ACL 授予台账（%LocalAppData%\DesktopPallet\widget-acl.json）：
/// 记录每个组件 AppContainer SID 被授予过哪些路径，卸载/清理时逐条撤销。
/// </summary>
internal static class WidgetAclJournal
{
    public static string Path => System.IO.Path.Combine(ConfigPaths.RootDirectory, "widget-acl.json");

    public static WidgetAclFile Load()
    {
        try
        {
            if (!File.Exists(Path)) return new WidgetAclFile();
            string json = File.ReadAllText(Path);
            return JsonSerializer.Deserialize(json, WidgetAclJsonContext.Default.WidgetAclFile) ?? new WidgetAclFile();
        }
        catch
        {
            return new WidgetAclFile();
        }
    }

    private static void Save(WidgetAclFile file)
    {
        try
        {
            Directory.CreateDirectory(ConfigPaths.RootDirectory);
            ConfigStore.WriteAtomic(Path, JsonSerializer.Serialize(file, WidgetAclJsonContext.Default.WidgetAclFile));
        }
        catch { }
    }

    public static WidgetAclEntry? Find(string widgetId) =>
        Load().Entries.FirstOrDefault(e => string.Equals(e.Id, widgetId, StringComparison.OrdinalIgnoreCase));

    public static void Upsert(string widgetId, string sid, IEnumerable<string> paths)
    {
        var file = Load();
        var entry = file.Entries.FirstOrDefault(e => string.Equals(e.Id, widgetId, StringComparison.OrdinalIgnoreCase));
        if (entry == null)
        {
            entry = new WidgetAclEntry { Id = widgetId };
            file.Entries.Add(entry);
        }
        entry.Sid = sid;
        entry.Paths = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        entry.UpdatedUtc = DateTime.UtcNow.ToString("o");
        Save(file);
    }

    public static void Remove(string widgetId)
    {
        var file = Load();
        int n = file.Entries.RemoveAll(e => string.Equals(e.Id, widgetId, StringComparison.OrdinalIgnoreCase));
        if (n > 0) Save(file);
    }
}
