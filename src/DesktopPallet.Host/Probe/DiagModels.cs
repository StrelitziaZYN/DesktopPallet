using System.Text.Json.Serialization;

namespace DesktopPallet.Host.Probe;

public sealed class WidgetDiag
{
    public string WidgetId { get; set; } = "";
    public bool SnapToGrid { get; set; }
    public int GridOriginX { get; set; }
    public int GridOriginY { get; set; }
    public int SettingsRequested { get; set; }
    public string StartUtc { get; set; } = "";
    public string RequestedMode { get; set; } = "auto";
    public string Mode { get; set; } = "";
    public string EmbedDetail { get; set; } = "";
    public string WindowHwnd { get; set; } = "";
    public string ParentClass { get; set; } = "";
    public string ParentHwnd { get; set; } = "";
    public bool IsChild { get; set; }
    public bool IsVisible { get; set; }
    public long Style { get; set; }
    public long ExStyle { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public string WindowRectAfter { get; set; } = "";
    public int Dpi { get; set; }
    public double Scale { get; set; }
    public string Theme { get; set; } = "";
    public int IconSizeLogical { get; set; }
    public int IconSizePx { get; set; }
    public int CellWidth { get; set; }
    public int CellHeight { get; set; }
    public string MetricsSource { get; set; } = "";
    public string RendererInit { get; set; } = "";
    public string RendererError { get; set; } = "";
    public string AcrylicAttempt { get; set; } = "";
    public string AcrylicResult { get; set; } = "";
    public string FolderPath { get; set; } = "";
    public int EntryCount { get; set; }
    public int IconsRequested { get; set; }
    public int IconsLoaded { get; set; }
    public int IconsFailed { get; set; }
    public int RenderCount { get; set; }
    public double FirstFrameMs { get; set; }
    public double AvgRenderMs { get; set; }
    public double StartupMs { get; set; }
    public long WorkingSetBytes { get; set; }
    public long PrivateBytes { get; set; }
    public long PeakWorkingSetBytes { get; set; }
    public double CpuTotalMs { get; set; }
    public double ActiveSeconds { get; set; }
    public double AvgCpuPercent { get; set; }
    public int RefreshCount { get; set; }
    public double LastRefreshLatencyMs { get; set; }
    public bool WorkerWPrepared { get; set; }
    public string HierarchySummary { get; set; } = "";
    public List<string> Events { get; set; } = new();
    public List<string> Errors { get; set; } = new();
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(WidgetDiag))]
internal partial class DiagJsonContext : JsonSerializerContext
{
}
