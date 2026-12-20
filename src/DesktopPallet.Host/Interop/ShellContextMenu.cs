using DesktopPallet.Core;
using DesktopPallet.Host.Native;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.WindowsAndMessaging;

namespace DesktopPallet.Host.Interop;

/// <summary>
/// 调用 Windows Shell 原生右键菜单（IContextMenu / IContextMenu2 / IContextMenu3）：
/// 条目右键显示该文件/文件夹在资源管理器中的完整系统菜单；
/// 空白处右键显示当前文件夹的背景系统菜单（刷新 / 新建 / 粘贴 / 属性等）。
/// 同时转发 owner-draw 菜单消息，兼容带自绘项的 Shell 扩展。
/// </summary>
internal static unsafe class ShellContextMenu
{
    private static readonly Guid BHID_SFUIObject = new("3981E225-F559-11D3-8E3A-00C04F6837D5");
    private static readonly Guid BHID_SFObject = new("3981E224-F559-11D3-8E3A-00C04F6837D5");

    private const uint CMF_NORMAL = 0x0000;
    private const uint CMF_EXPLORE = 0x0004;
    private const uint CMD_FIRST = 1;
    private const uint CMD_LAST = 0x7FFF;
    private const uint SVGIO_BACKGROUND = 0;
    private const int SW_SHOWNORMAL = 1;

    private static IContextMenu2* _activeMenu2;
    private static IContextMenu3* _activeMenu3;

    private static void Diag(string msg)
    {
        try
        {
            Directory.CreateDirectory(ConfigPaths.RootDirectory);
            File.AppendAllText(Path.Combine(ConfigPaths.RootDirectory, "shellmenu.log"),
                $"{DateTime.Now:HH:mm:ss.fff} {msg}{Environment.NewLine}");
        }
        catch { }
    }

    /// <summary>把菜单相关的 owner-draw 消息转发给正在显示的系统右键菜单。</summary>
    public static bool ForwardMenuMessage(uint msg, IntPtr wParam, IntPtr lParam, out IntPtr result)
    {
        result = IntPtr.Zero;
        var active3 = _activeMenu3;
        if (active3 != null)
        {
            LRESULT lres = default;
            var hr = active3->HandleMenuMsg2(msg, (WPARAM)(nuint)wParam.ToInt64(), (LPARAM)(nint)lParam, &lres);
            if (hr.Succeeded)
            {
                result = (IntPtr)lres.Value;
                return true;
            }
        }

        var active2 = _activeMenu2;
        if (active2 != null)
        {
            var hr = active2->HandleMenuMsg(msg, (WPARAM)(nuint)wParam.ToInt64(), (LPARAM)(nint)lParam);
            if (hr.Succeeded)
            {
                result = IntPtr.Zero;
                return true;
            }
        }
        return false;
    }

    /// <summary>显示某个文件/文件夹的系统右键菜单。</summary>
    public static bool ShowForItem(IntPtr hwnd, string path, int screenX, int screenY)
    {
        IShellItem* item = null;
        IContextMenu* pcm = null;
        try
        {
            var hr = PInvoke.SHCreateItemFromParsingName<IShellItem>(path, null, out item);
            if (hr.Failed || item == null) { Diag($"item-create fail hr=0x{hr.Value:X8} path={path}"); return false; }

            Guid bhid = BHID_SFUIObject;
            Guid riid = typeof(IContextMenu).GUID;
            void* ppv = null;
            hr = item->BindToHandler(null, &bhid, &riid, &ppv);
            if (hr.Failed || ppv == null) { Diag($"item-bind fail hr=0x{hr.Value:X8} path={path}"); return false; }
            pcm = (IContextMenu*)ppv;
            bool ok = ShowAndInvoke(hwnd, pcm, screenX, screenY, "item");
            if (!ok) Diag($"item-show fail path={path}");
            return ok;
        }
        catch (Exception ex)
        {
            Diag($"item-exception: {ex}");
            return false;
        }
        finally
        {
            if (pcm != null) pcm->Release();
            if (item != null) item->Release();
        }
    }

    /// <summary>显示文件夹空白处的系统右键菜单（资源管理器背景菜单）。</summary>
    public static bool ShowForFolderBackground(IntPtr hwnd, string folderPath, int screenX, int screenY)
    {
        IShellItem* item = null;
        IShellFolder* folder = null;
        IShellView* view = null;
        IContextMenu* pcm = null;
        try
        {
            var hr = PInvoke.SHCreateItemFromParsingName<IShellItem>(folderPath, null, out item);
            if (hr.Failed || item == null) { Diag($"bg-item-create fail hr=0x{hr.Value:X8} path={folderPath}"); return false; }

            Guid bhid = BHID_SFObject;
            Guid riidFolder = typeof(IShellFolder).GUID;
            void* ppv = null;
            hr = item->BindToHandler(null, &bhid, &riidFolder, &ppv);
            if (hr.Failed || ppv == null) { Diag($"bg-bind fail hr=0x{hr.Value:X8} path={folderPath}"); return false; }
            folder = (IShellFolder*)ppv;

            SFV_CREATE create = default;
            create.cbSize = (uint)sizeof(SFV_CREATE);
            create.pshf = folder;
            hr = PInvoke.SHCreateShellFolderView(create, &view);
            if (hr.Failed || view == null) { Diag($"bg-view fail hr=0x{hr.Value:X8}"); return false; }

            Guid riid = typeof(IContextMenu).GUID;
            void* pcmPtr = null;
            hr = view->GetItemObject(SVGIO_BACKGROUND, &riid, &pcmPtr);
            if (hr.Failed || pcmPtr == null) { Diag($"bg-getobject fail hr=0x{hr.Value:X8}"); return false; }
            pcm = (IContextMenu*)pcmPtr;
            bool ok = ShowAndInvoke(hwnd, pcm, screenX, screenY, "background");
            if (!ok) Diag("bg-show fail");
            return ok;
        }
        catch (Exception ex)
        {
            Diag($"bg-exception: {ex}");
            return false;
        }
        finally
        {
            if (pcm != null) pcm->Release();
            if (view != null) view->Release();
            if (folder != null) folder->Release();
            if (item != null) item->Release();
        }
    }

    private static bool ShowAndInvoke(IntPtr hwnd, IContextMenu* pcm, int screenX, int screenY, string kind)
    {
        IntPtr hMenu = Win32.CreatePopupMenu();
        if (hMenu == IntPtr.Zero) { Diag($"{kind}: CreatePopupMenu fail"); return false; }

        IContextMenu2* pcm2 = null;
        IContextMenu3* pcm3 = null;
        bool shown = false;
        try
        {
            var hr = pcm->QueryContextMenu((HMENU)hMenu, 0, CMD_FIRST, CMD_LAST, CMF_NORMAL | CMF_EXPLORE);
            if (hr.Failed) { Diag($"{kind}: QueryContextMenu fail hr=0x{hr.Value:X8}"); return false; }

            Guid iid2 = typeof(IContextMenu2).GUID;
            void* p2 = null;
            if (pcm->QueryInterface(&iid2, &p2).Succeeded && p2 != null) pcm2 = (IContextMenu2*)p2;
            Guid iid3 = typeof(IContextMenu3).GUID;
            void* p3 = null;
            if (pcm->QueryInterface(&iid3, &p3).Succeeded && p3 != null) pcm3 = (IContextMenu3*)p3;

            _activeMenu2 = pcm2;
            _activeMenu3 = pcm3;

            Win32.SetForegroundWindow(hwnd);
            int cmd = Win32.TrackPopupMenuEx(hMenu, Win32.TPM_RETURNCMD | Win32.TPM_RIGHTBUTTON, screenX, screenY, hwnd, IntPtr.Zero);
            Win32.PostMessageW(hwnd, 0, IntPtr.Zero, IntPtr.Zero);
            shown = true;

            if (cmd >= (int)CMD_FIRST)
            {
                CMINVOKECOMMANDINFOEX info = default;
                info.cbSize = (uint)sizeof(CMINVOKECOMMANDINFOEX);
                info.fMask = 0;
                // owner 传空：托盘窗口是 WorkerW 子窗口，作为 InvokeCommand 的 owner 时
                // 某些命令（如「打开」exe / 文档关联）会被 Shell 静默丢弃。
                info.hwnd = HWND.Null;
                info.lpVerb = new PCSTR((byte*)(nint)(cmd - (int)CMD_FIRST));
                info.nShow = SW_SHOWNORMAL;
                info.ptInvoke = new System.Drawing.Point(screenX, screenY);
                var ihr = pcm->InvokeCommand((CMINVOKECOMMANDINFO*)&info);
                if (ihr.Failed) Diag($"{kind}: InvokeCommand fail cmd={cmd} hr=0x{ihr.Value:X8}");
            }
        }
        catch (Exception ex)
        {
            Diag($"{kind}: exception {ex}");
            shown = false;
        }
        finally
        {
            _activeMenu2 = null;
            _activeMenu3 = null;
            if (pcm3 != null) pcm3->Release();
            if (pcm2 != null) pcm2->Release();
            Win32.DestroyMenu(hMenu);
        }
        return shown;
    }
}
