using DesktopPallet.Core;
using DesktopPallet.Host.Native;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Shell;
using DesktopPallet.Core.Widgets;

namespace DesktopPallet.WinUI;

/// <summary>系统文件夹选择器（IFileOpenDialog + FOS_PICKFOLDERS）；取消/失败返回空串。</summary>
internal static unsafe class FolderPicker
{
    public static string Pick(IntPtr owner, string title)
    {
        try
        {
            var clsid = new Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7");
            var iid = typeof(IFileOpenDialog).GUID;
            int hr = Win32.CoCreateInstance(ref clsid, IntPtr.Zero, 1 /*CLSCTX_INPROC_SERVER*/, ref iid, out var pDlg);
            if (hr < 0 || pDlg == IntPtr.Zero) return "";
            var dlg = (IFileOpenDialog*)pDlg;
            try
            {
                FILEOPENDIALOGOPTIONS opts;
                dlg->GetOptions(&opts);
                dlg->SetOptions(opts | FILEOPENDIALOGOPTIONS.FOS_PICKFOLDERS | FILEOPENDIALOGOPTIONS.FOS_FORCEFILESYSTEM | FILEOPENDIALOGOPTIONS.FOS_PATHMUSTEXIST);
                fixed (char* pTitle = title)
                {
                    dlg->SetTitle(pTitle);
                }
                if (dlg->Show(new HWND(owner)).Failed) return "";
                IShellItem* item = null;
                if (dlg->GetResult(&item).Failed || item == null) return "";
                try
                {
                    var hrName = item->GetDisplayName(SIGDN.SIGDN_FILESYSPATH, out var pszPath);
                    if (hrName.Succeeded && pszPath.Value != null)
                    {
                        string path = pszPath.ToString();
                        return path ?? "";
                    }
                    return "";
                }
                finally
                {
                    item->Release();
                }
            }
            finally
            {
                dlg->Release();
            }
        }
        catch
        {
            return "";
        }
    }

    /// <summary>程序目录 widgets/ 下是否部署了 dp.folder-tray 组件包（zip 包或开发目录）。</summary>
    public static bool IsFolderTrayWidgetAvailable()
    {
        try
        {
            string root = ConfigPaths.WidgetsDirectory;
            if (!Directory.Exists(root)) return false;
            foreach (var pkg in Directory.EnumerateFiles(root, "*" + WidgetPackageReader.Extension))
            {
                try
                {
                    var contents = WidgetPackageReader.Read(pkg);
                    if (string.Equals(contents.Manifest.Id, "dp.folder-tray", StringComparison.OrdinalIgnoreCase)) return true;
                }
                catch
                {
                }
            }
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                if (File.Exists(Path.Combine(dir, "widget.js"))
                    && string.Equals(Path.GetFileName(dir), "dp.folder-tray", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch
        {
        }
        return false;
    }
}
