using DeskWidgets.Core;
using DeskWidgets.Host.Native;
using Microsoft.Win32;

namespace DeskWidgets.Host.Interop;

internal sealed record RegistryMetricsProbe(int IconSize, uint FFlags, string RawValues);
internal sealed record SpiProbe(int Horizontal, int Vertical, string RawValues);

internal static class MetricsResolver
{
    private const string DesktopBagKey = @"Software\Microsoft\Windows\Shell\Bags\1\Desktop";
    private const string ShellBagsRoot = @"Software\Microsoft\Windows\Shell\Bags";
    private const string WindowMetricsKey = @"Control Panel\Desktop\WindowMetrics";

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

    /// <summary>
    /// 从注册表读取桌面图标尺寸。
    /// 首选桌面视图自己的 Shell Bag（HKCU\...\Shell\Bags\1\Desktop\IconSize）：它就是桌面图标“逻辑尺寸”
    /// （96 DPI 基准，默认中等图标 48、小图标 32、大图标 96 等；Ctrl+滚轮/右键调整图标大小时由 Explorer 更新），
    /// 显示时再乘显示器 DPI 缩放得到物理像素。
    /// 若桌面 Bag 不是编号 1，则遍历 Bags 下的其它子键寻找 Desktop\IconSize；
    /// 最后回退到 Control Panel\Desktop\WindowMetrics\Shell Icon Size（通用 Shell 图标尺寸）。
    /// </summary>
    public static RegistryMetricsProbe ReadRegistryMetrics()
    {
        try
        {
            using (var desktop = Registry.CurrentUser.OpenSubKey(DesktopBagKey))
            {
                var probe = ReadBag(desktop, DesktopBagKey, requireIconSize: false);
                if (probe != null) return probe;
            }

            using (var bags = Registry.CurrentUser.OpenSubKey(ShellBagsRoot))
            {
                if (bags != null)
                {
                    foreach (var name in bags.GetSubKeyNames())
                    {
                        if (name == "1") continue;
                        string path = ShellBagsRoot + "\\" + name + "\\Desktop";
                        using var dk = Registry.CurrentUser.OpenSubKey(path);
                        var probe = ReadBag(dk, path, requireIconSize: true);
                        if (probe != null) return probe;
                    }
                }
            }

            using (var wm = Registry.CurrentUser.OpenSubKey(WindowMetricsKey))
            {
                if (wm?.GetValue("Shell Icon Size") is { } shellVal
                    && int.TryParse(shellVal.ToString(), out var shellSize) && shellSize > 0)
                {
                    return new RegistryMetricsProbe(shellSize, 0,
                        $"{WindowMetricsKey}\\Shell Icon Size={shellSize}");
                }
            }

            return new RegistryMetricsProbe(-1, 0, "desktop icon size not found in registry");
        }
        catch (Exception ex)
        {
            return new RegistryMetricsProbe(-1, 0, "error: " + ex.Message);
        }
    }

    private static RegistryMetricsProbe? ReadBag(RegistryKey? key, string path, bool requireIconSize)
    {
        if (key == null) return null;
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
        if (requireIconSize && iconSize <= 0) return null;
        return new RegistryMetricsProbe(iconSize, fflags, $"{path}: {string.Join("; ", parts)}");
    }

    /// <summary>轻量桌面图标尺寸签名（供运行期轮询）：图标逻辑尺寸 + 对齐标志。</summary>
    public static string ReadDesktopIconSignature()
    {
        try
        {
            var reg = ReadRegistryMetrics();
            return reg.IconSize + "|" + reg.FFlags;
        }
        catch
        {
            return "";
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

    /// <summary>
    /// 解析桌面度量：
    /// 图标逻辑尺寸优先取注册表 Shell Bag 的 IconSize（实际显示 = 逻辑尺寸 × DPI 缩放）；
    /// 网格间距/对齐以 Shell 实时视图（IFolderView2）为准，失败时回退 SPI 间距与注册表 FFlags 推算。
    /// live.IconSize 仅作注册表缺失时的回退并进行对照记录。
    /// </summary>
    public static DesktopMetrics Resolve(uint dpi, LiveMetricsResult live, RegistryMetricsProbe reg, SpiProbe spi,
        int gridOriginX = 0, int gridOriginY = 0)
    {
        double scale = Math.Max(1.0, dpi / 96.0);
        int iconLogical = reg.IconSize > 0
            ? reg.IconSize
            : (live.Success && live.IconSize > 0 ? live.IconSize : DesktopMetrics.ReferenceIconLogical);

        if (live.Success)
        {
            bool snap = (live.FolderFlags & 0x5u) != 0; // FWF_AUTOARRANGE(0x1) | FWF_SNAPTOGRID(0x4)
            int spacingX = live.SpacingX > 0 ? live.SpacingX : (int)Math.Round((iconLogical + 27) * scale);
            int spacingY = live.SpacingY > 0 ? live.SpacingY : (int)Math.Round((iconLogical + 50) * scale);
            string source = reg.IconSize > 0
                ? (live.IconSize == reg.IconSize ? "registry-icon+shell-live" : $"registry-icon({reg.IconSize})+shell-live({live.IconSize})")
                : "shell-live";
            return new DesktopMetrics(iconLogical, spacingX, spacingY, source, snap, gridOriginX, gridOriginY);
        }

        int fallbackSpacingX = spi.Horizontal > 0 ? spi.Horizontal : (int)Math.Round((iconLogical + 27) * scale);
        int fallbackSpacingY = spi.Vertical > 0 ? spi.Vertical : (int)Math.Round((iconLogical + 50) * scale);
        bool snapFallback = (reg.FFlags & 0x5u) != 0;
        return new DesktopMetrics(iconLogical, fallbackSpacingX, fallbackSpacingY, "fallback-registry-spi", snapFallback, gridOriginX, gridOriginY);
    }
}
