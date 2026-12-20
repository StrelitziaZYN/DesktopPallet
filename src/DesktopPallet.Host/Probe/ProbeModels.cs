using System.Text.Json.Serialization;
using DesktopPallet.Core;
using DesktopPallet.Host.Interop;

namespace DesktopPallet.Host.Probe;

public sealed class ProbeReport
{
    public string TimestampUtc { get; set; } = "";
    public string OsVersion { get; set; } = "";
    public string RuntimeVersion { get; set; } = "";
    public int ProcessId { get; set; }
    public long WorkingSetBytes { get; set; }
    public long PrivateBytes { get; set; }
    public double ElapsedMs { get; set; }
    public ThemeProbe Theme { get; set; } = new();
    public string DesktopDirectory { get; set; } = "";
    public List<DesktopFolderDto> DesktopFolders { get; set; } = new();
    public HierarchyProbe Hierarchy { get; set; } = new();
    public LiveMetricsProbe? LiveMetrics { get; set; }
    public RegistryMetricsProbeDto RegistryMetrics { get; set; } = new();
    public SpiProbeDto Spi { get; set; } = new();
    public ResolvedProbe Resolved { get; set; } = new();
    public List<IconProbe> Icons { get; set; } = new();
}

public sealed class ThemeProbe
{
    public bool AppsUseLightTheme { get; set; }
    public bool SystemUsesLightTheme { get; set; }
    public bool IconsOnly { get; set; }
    public uint AccentColorAbgr { get; set; }
    public string AccentColorHex { get; set; } = "";
    public uint SystemDpi { get; set; }
    public double Scale { get; set; }
}

public sealed class DesktopFolderDto
{
    public string Name { get; set; } = "";
    public string FullPath { get; set; } = "";
    public int FolderCount { get; set; }
    public int FileCount { get; set; }
}

public sealed class WindowNodeDto
{
    public string Hwnd { get; set; } = "";
    public string Class { get; set; } = "";
    public string Text { get; set; } = "";
    public bool Visible { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public int W { get; set; }
    public int H { get; set; }
    public List<WindowNodeDto> Children { get; set; } = new();
}

public sealed class HierarchyProbe
{
    public string Summary { get; set; } = "";
    public string SummaryAfterPrepare052C { get; set; } = "";
    public string HostClass { get; set; } = "";
    public string HostHex { get; set; } = "";
    public string HostAfterPrepareHex { get; set; } = "";
    public string DefViewHex { get; set; } = "";
    public string DefViewParentClass { get; set; } = "";
    public string DefViewParentHex { get; set; } = "";
    public string WorkerWBehindHex { get; set; } = "";
    public List<WindowNodeDto> TopsBefore { get; set; } = new();
    public List<WindowNodeDto> TopsAfterPrepare { get; set; } = new();
}

public sealed class LiveMetricsProbe
{
    public bool Success { get; set; }
    public int ViewMode { get; set; }
    public int IconSize { get; set; }
    public int SpacingX { get; set; }
    public int SpacingY { get; set; }
    public int DefaultSpacingX { get; set; }
    public int DefaultSpacingY { get; set; }
    public bool AutoArrange { get; set; }
    public uint FolderFlags { get; set; }
    public string Chain { get; set; } = "";
    public string Error { get; set; } = "";
}

public sealed class RegistryMetricsProbeDto
{
    public int IconSize { get; set; }
    public uint FFlags { get; set; }
    public string RawValues { get; set; } = "";
}

public sealed class SpiProbeDto
{
    public int Horizontal { get; set; }
    public int Vertical { get; set; }
    public string RawValues { get; set; } = "";
}

public sealed class ResolvedProbe
{
    public int IconSize { get; set; }
    public int SpacingX { get; set; }
    public int SpacingY { get; set; }
    public string Source { get; set; } = "";
    public int CellWidth => SpacingX;
    public int CellHeight => SpacingY;
}

public sealed class IconProbe
{
    public string ItemName { get; set; } = "";
    public string ItemPath { get; set; } = "";
    public bool IsDirectory { get; set; }
    public string Kind { get; set; } = "";
    public string Flags { get; set; } = "";
    public bool Success { get; set; }
    public int HResult { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public string AlphaGuess { get; set; } = "";
    public string PreviewFile { get; set; } = "";
    public double ElapsedMs { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ProbeReport))]
internal partial class ProbeJsonContext : JsonSerializerContext
{
}
