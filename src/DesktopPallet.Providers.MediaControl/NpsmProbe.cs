using System.Runtime.InteropServices;

namespace DesktopPallet.Providers.MediaControl;

/// <summary>
/// 诊断探针：直接经 COM 调 NPSM（NowPlayingSessionManager，私有接口）枚举媒体会话，
/// 绕开 WinRT GSMTC 的 RemoteAsync 完成回调层，验证该路径在本机是否可用。
/// 仅供 --probe-npsm 诊断，不接入产品主链路。
/// </summary>
internal static class NpsmProbe
{
    private static readonly Guid CLSID_NowPlayingSessionManager =
        new("BCBB9860-C012-4AD7-A938-6E337AE6ABA5");

    private static readonly Guid IID_INowPlayingSessionManager_19041 =
        new("3b6a7908-ce07-4ba9-878c-6e4a15db5e5b");

    private static readonly Guid IID_INowPlayingSessionManager_10586 =
        new("A7052211-8B56-43C4-8F26-12852F7303A3");

    [DllImport("ole32.dll", PreserveSig = true)]
    private static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext,
        ref Guid riid, out IntPtr ppv);

    [ComImport, Guid("3b6a7908-ce07-4ba9-878c-6e4a15db5e5b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INowPlayingSessionManager_19041
    {
        [PreserveSig] int get_Count(out ulong pCount);
        [PreserveSig] int get_CurrentSession([MarshalAs(UnmanagedType.IUnknown)] out object ppSession);
        [PreserveSig] int AddSession(IntPtr type, IntPtr hwnd, uint dwPID,
            [MarshalAs(UnmanagedType.LPWStr)] string appId,
            [MarshalAs(UnmanagedType.LPWStr)] string szSourceDeviceId,
            [MarshalAs(UnmanagedType.LPWStr)] string szRenderDeviceId,
            [MarshalAs(UnmanagedType.LPWStr)] string source,
            [MarshalAs(UnmanagedType.IUnknown)] object pMediaControl,
            [MarshalAs(UnmanagedType.IUnknown)] object pConnection,
            [MarshalAs(UnmanagedType.Bool)] bool fMarkAsCurrentSession, IntPtr processHandle);
        [PreserveSig] int RemoveSession([MarshalAs(UnmanagedType.IUnknown)] object pInfo);
        [PreserveSig] int GetSessions(out uint pdwCount, out IntPtr pppSessions);
        [PreserveSig] int FindSession([MarshalAs(UnmanagedType.IUnknown)] object pInfo,
            [MarshalAs(UnmanagedType.IUnknown)] out object ppSession);
        [PreserveSig] int SetCurrentSession([MarshalAs(UnmanagedType.IUnknown)] object pInfo);
        [PreserveSig] int SetCurrentNextSession();
        [PreserveSig] int Refresh(IntPtr hwnd);
        [PreserveSig] int Update([MarshalAs(UnmanagedType.Bool)] bool fEnabled, IntPtr hwnd, uint dwPID,
            ulong unknown, [MarshalAs(UnmanagedType.IUnknown)] object pSource);
        [PreserveSig] int RegisterEventHandler(IntPtr pEventHandler, out long pToken);
        [PreserveSig] int UnregisterEventHandler(long token);
    }

    [ComImport, Guid("431268cf-7477-4285-950b-6f892a944712"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INowPlayingSession_14393
    {
        [PreserveSig] int get_SessionType(out int pType);
        [PreserveSig] int get_SourceAppId([MarshalAs(UnmanagedType.LPWStr)] out string pszSrcAppId);
        [PreserveSig] int get_SourceDeviceId([MarshalAs(UnmanagedType.LPWStr)] out string pszSourceDeviceId);
        [PreserveSig] int get_RenderDeviceId([MarshalAs(UnmanagedType.LPWStr)] out string pszRenderId);
        [PreserveSig] int get_HWND(out IntPtr pHwnd);
        [PreserveSig] int get_PID(out uint pdwPID);
        [PreserveSig] int get_Info([MarshalAs(UnmanagedType.IUnknown)] out object ppInfo);
        [PreserveSig] int get_Connection([MarshalAs(UnmanagedType.IUnknown)] out object ppUnknown);
        [PreserveSig] int ActivateMediaPlaybackDataSource([MarshalAs(UnmanagedType.IUnknown)] out object ppMediaControl);
        [PreserveSig] int BeginInteractionWithSession([MarshalAs(UnmanagedType.IUnknown)] out object ppSessionInteractionToken);
    }

    internal static void DeepProbe()
    {
        string outPath = Environment.GetEnvironmentVariable("DP_PROBE_OUT") ?? "";
        if (outPath.Length == 0)
        {
            string exeDir = Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? "";
            outPath = exeDir.Length > 0
                ? Path.Combine(exeDir, "dp-probe-npsm.log")
                : Path.Combine(Path.GetTempPath(), "dp-probe-npsm.txt");
        }
        try { File.WriteAllText(outPath, ""); } catch { }
        void L(string s)
        {
            Console.Error.WriteLine("[npsm] " + s);
            try { File.AppendAllText(outPath, "[npsm] " + s + "\n"); } catch { }
        }

        L($"caller apartment={Thread.CurrentThread.GetApartmentState()}");
        L($"clsid={CLSID_NowPlayingSessionManager}");

        foreach (var iface in new[] { ("19041", IID_INowPlayingSessionManager_19041), ("10586", IID_INowPlayingSessionManager_10586) })
        {
            string tag = iface.Item1;
            Guid iid = iface.Item2;
            Guid clsid = CLSID_NowPlayingSessionManager;
            int hr = CoCreateInstance(ref clsid, IntPtr.Zero,
                4 | 0x400, ref iid, out IntPtr ptr);
            L($"CoCreateInstance({tag}) hr=0x{hr:X8} ptr=0x{ptr.ToInt64():X}");
            if (hr != 0 || ptr == IntPtr.Zero) continue;

            try
            {
                if (tag == "19041")
                {
                    var mgr = (INowPlayingSessionManager_19041)Marshal.GetObjectForIUnknown(ptr);
                    int r = mgr.get_Count(out ulong count);
                    L($"get_Count hr=0x{r:X8} count={count}");
                    if (r == 0)
                    {
                        int g = mgr.GetSessions(out uint n, out IntPtr arr);
                        L($"GetSessions hr=0x{g:X8} n={n} arr=0x{arr.ToInt64():X}");
                        if (g == 0 && arr != IntPtr.Zero)
                        {
                            for (int i = 0; i < (int)n; i++)
                            {
                                IntPtr p = Marshal.ReadIntPtr(arr, i * IntPtr.Size);
                                if (p == IntPtr.Zero) continue;
                                try
                                {
                                    var sess = (INowPlayingSession_14393)Marshal.GetObjectForIUnknown(p);
                                    int a = sess.get_SourceAppId(out string appId);
                                    int h = sess.get_PID(out uint pid);
                                    L($"  session[{i}] appId='{appId}' pid={pid} hr=0x{a:X8}");
                                }
                                catch (Exception ex) { L($"  session[{i}] read fail: {ex.GetType().Name}: {ex.Message}"); }
                            }
                            Marshal.FreeCoTaskMem(arr);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                L($"COM call fail: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                Marshal.Release(ptr);
            }
        }
    }
}
