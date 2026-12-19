using Microsoft.Win32;

namespace DeskWidgets.Core;

public static class ConfigMessages
{
    public const string ConfigChanged = "DesktopPallet.ConfigChanged";
    public const string RunValueName = "DesktopPallet";
    public const string LegacyRunValueName = "DeskWidgets.Host";
}

/// <summary>定位应用可执行文件：单文件部署即当前进程自身。</summary>
public static class ToolLocator
{
    private static readonly string[] HostCandidates =
    {
        "DesktopPallet.exe",
        "DeskWidgets.Host.exe",
        "src/DeskWidgets.Host/bin/Debug/net8.0-windows/win-x64/DeskWidgets.Host.exe",
        "src/DeskWidgets.Host/bin/Release/net8.0-windows/win-x64/DeskWidgets.Host.exe",
    };

    public static string? FindHostExe()
    {
        var overridePath = Environment.GetEnvironmentVariable("DESKTOP_PALLET_EXE");
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
        {
            return Path.GetFullPath(overridePath);
        }

        var self = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(self) && File.Exists(self) && self.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetFullPath(self);
        }

        var baseDir = AppContext.BaseDirectory;
        foreach (var rel in HostCandidates)
        {
            var direct = Path.Combine(baseDir, rel);
            if (File.Exists(direct)) return Path.GetFullPath(direct);
        }
        return null;
    }
}

/// <summary>当前用户登录自启动项（HKCU\...\Run），无需管理员权限。</summary>
public static class AutoStart
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static void Apply(bool enabled, string? hostExe)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key == null) return;
            // 清理旧名称遗留项
            try { key.DeleteValue(ConfigMessages.LegacyRunValueName, throwOnMissingValue: false); } catch { }
            if (enabled && !string.IsNullOrWhiteSpace(hostExe) && File.Exists(hostExe))
            {
                key.SetValue(ConfigMessages.RunValueName, $"\"{hostExe}\" --resident");
            }
            else
            {
                key.DeleteValue(ConfigMessages.RunValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // 注册表被策略限制时不影响主流程
        }
    }
}
