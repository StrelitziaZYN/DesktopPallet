using DeskWidgets.Core;
using DeskWidgets.Host.Native;
using Microsoft.Win32;

namespace DeskWidgets.Host.Interop;

internal sealed record RegistryMetricsProbe(int IconSize, uint FFlags, string RawValues);
internal sealed record SpiProbe(int Horizontal, int Vertical, string RawValues);

internal static class MetricsResolver
{
    public static bool ReadAppsUseLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return Convert.ToInt32(key?.GetValue("AppsUseLightTheme") ?? 1) != 0;
        }
        catch
        {
            return true;
        }
    }

    public static bool ReadSystemUsesLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return Convert.ToInt32(key?.GetValue("SystemUsesLightTheme") ?? 1) != 0;
        }
        catch
        {
            return true;
        }
    }

    public static bool ReadIconsOnly()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
            return Convert.ToInt32(key?.GetValue("IconsOnly") ?? 0) != 0;
        }
        catch
        {
            return false;
        }
    }

    public static uint ReadAccentColor()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM");
            return unchecked((uint)Convert.ToInt64(key?.GetValue("AccentColor") ?? 0xFFC06700L));
        }
        catch
        {
            return 0xFFC06700;
        }
    }

    public static RegistryMetricsProbe ReadRegistryMetrics()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\Shell\Bags\1\Desktop");
            if (key == null) return new RegistryMetricsProbe(-1, 0, "Bags\\1\\Desktop not found");
            var iconSize = -1;
            var fflags = 0u;
            var parts = new List<string>();
            foreach (var name in key.GetValueNames())
            {
                var value = key.GetValue(name);
                parts.Add($"{name}={value}");
                if (string.Equals(name, "IconSize", StringComparison.OrdinalIgnoreCase) && value != null)
                {
                    int.TryParse(value.ToString(), out iconSize);
                }
                else if (string.Equals(name, "FFlags", StringComparison.OrdinalIgnoreCase) && value != null)
                {
                    uint.TryParse(value.ToString(), out fflags);
                }
            }
            return new RegistryMetricsProbe(iconSize, fflags, string.Join("; ", parts));
        }
        catch (Exception ex)
        {
            return new RegistryMetricsProbe(-1, 0, "error: " + ex.Message);
        }
    }

    public static SpiProbe ReadSpi()
    {
        int h = -1, v = -1;
        string raw = "";
        try
        {
            // 首选 SPI_GETICONMETRICS（同时给出水平/垂直间距）
            var im = new Win32.ICONMETRICS { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Win32.ICONMETRICS>() };
            if (Win32.SystemParametersInfoIconMetrics(0x002D /*SPI_GETICONMETRICS*/, im.cbSize, ref im, 0))
            {
                h = im.iHorzSpacing;
                v = im.iVertSpacing;
                raw += $"iconmetrics={{h={h},v={v},wrap={im.iTitleWrap}}}; ";
            }
            else
            {
                raw += $"iconmetrics-failed(err={Win32.GetLastError()}); ";
            }

            if (h <= 0 && Win32.SystemParametersInfoW(Win32.SPI_ICONHORIZONTALSPACING, 0, out var h2, 0))
            {
                h = h2; raw += $"spi-h={h}; ";
            }
            if (v <= 0 && Win32.SystemParametersInfoW(Win32.SPI_ICONVERTICALSPACING, 0, out var v2, 0))
            {
                v = v2; raw += $"spi-v={v}; ";
            }
            if (v <= 0) raw += $"spi-v-missing(err={Win32.GetLastError()}); ";
        }
        catch (Exception ex)
        {
            raw = "error: " + ex.Message;
        }
        return new SpiProbe(h, v, raw);
    }

    /// <summary>按“Shell 实时视图优先，失败回退 [注册表 IconSize + SPI 间距 / DPI 推算]”解析桌面度量。</summary>
    public static DesktopMetrics Resolve(uint dpi, LiveMetricsResult live, RegistryMetricsProbe reg, SpiProbe spi,
        int gridOriginX = 0, int gridOriginY = 0)
    {
        double scale = Math.Max(1.0, dpi / 96.0);
        if (live.Success)
        {
            bool snap = (live.FolderFlags & 0x5u) != 0; // FWF_AUTOARRANGE(0x1) | FWF_SNAPTOGRID(0x4)
            return new DesktopMetrics(live.IconSize, live.SpacingX, live.SpacingY, "shell-live", snap, gridOriginX, gridOriginY);
        }

        int iconSize = reg.IconSize > 0 ? reg.IconSize : (int)Math.Round(48 * scale);
        int spacingX = spi.Horizontal > 0 ? spi.Horizontal : (int)Math.Round((iconSize + 27 * scale));
        int spacingY = spi.Vertical > 0 ? spi.Vertical : (int)Math.Round((iconSize + 30 * scale));
        bool snapFallback = (reg.FFlags & 0x5u) != 0;
        return new DesktopMetrics(iconSize, spacingX, spacingY, "fallback-registry-spi", snapFallback, gridOriginX, gridOriginY);
    }
}
