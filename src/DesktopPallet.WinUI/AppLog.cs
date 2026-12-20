using System.Text;

namespace DesktopPallet.WinUI;

/// <summary>宿主审计日志：写入配置根目录 host.log（与 V2.0 同路径）。</summary>
public static class AppLog
{
    private static readonly object Gate = new();

    public static string LogPath { get; set; } = Path.Combine(AppContext.BaseDirectory, "host.log");

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch
        {
            // 日志失败不影响主流程
        }
    }
}
