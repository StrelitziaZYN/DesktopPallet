using DesktopPallet.Host.Native;

namespace DesktopPallet.Host.Widgets;

/// <summary>
/// 把文件/文件夹真实移动进目标文件夹（拖到桌面/其他托盘/从资源管理器拖入托盘）。
/// 目标重名时自动追加“ (2)”“ (3)”…；同目录或把文件夹移入自身子树时拒绝。
/// </summary>
internal static class FileMover
{
    public static bool MoveInto(string sourcePath, string targetFolder, out string destination, out string error)
    {
        destination = sourcePath;
        error = "";
        try
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(targetFolder))
            {
                error = "empty-path";
                return false;
            }

            var src = Path.GetFullPath(sourcePath);
            var dstDir = Path.GetFullPath(targetFolder);
            if (!Directory.Exists(dstDir)) { error = "target-missing"; return false; }

            bool isDir = Directory.Exists(src);
            if (!isDir && !File.Exists(src)) { error = "source-missing"; return false; }

            var srcParent = Path.GetDirectoryName(src.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var dstTrim = dstDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.IsNullOrEmpty(srcParent) && string.Equals(srcParent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), dstTrim, StringComparison.OrdinalIgnoreCase))
            {
                destination = src;
                return false; // 已在目标文件夹中，无需移动
            }

            if (isDir)
            {
                var srcTrim = src.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var dstWithSep = dstTrim + Path.DirectorySeparatorChar;
                if (dstWithSep.StartsWith(srcTrim + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(dstTrim, srcTrim, StringComparison.OrdinalIgnoreCase))
                {
                    error = "into-self";
                    return false;
                }
            }

            var name = Path.GetFileName(src.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrEmpty(name)) { error = "no-name"; return false; }
            string candidate = Path.Combine(dstDir, name);
            if (File.Exists(candidate) || Directory.Exists(candidate))
            {
                string stem = isDir ? name : Path.GetFileNameWithoutExtension(name);
                string ext = isDir ? "" : Path.GetExtension(name);
                for (int n = 2; ; n++)
                {
                    candidate = Path.Combine(dstDir, $"{stem} ({n}){ext}");
                    if (!File.Exists(candidate) && !Directory.Exists(candidate)) break;
                    if (n > 9999) { error = "too-many-conflicts"; return false; }
                }
            }

            if (isDir) Directory.Move(src, candidate);
            else File.Move(src, candidate);
            destination = candidate;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error = ex.Message;
            return false;
        }
    }
}
