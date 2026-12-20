using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using DesktopPallet.Core.Widgets;
using Microsoft.Win32.SafeHandles;

namespace DesktopPallet.Host.Framework;

/// <summary>
/// 隔离执行基础设施（统一 AppContainer 档）：
///   - 子进程按组件专属 AppContainer SID 创建（SECURITY_CAPABILITIES），仅在声明并获得 Network 能力时附加 internetClient；
///   - 命名管道 / 共享内存段的安全描述符只授予「SYSTEM + Administrators + 当前用户 + 本组件 AppContainer SID」，
///     并带低完整性标签（AppContainer 令牌为 Low IL，写入需要对象标签 ≤ Low）；
///   - 目录 ACL：宿主 exe 与组件缓存目录读执行、组件数据目录修改（+ 低完整性标签）；祖先目录不改 DACL。
///
/// 边界要点：
///   - 不再使用低完整性令牌档；组件之间互相看不到对方的管道/画布（DACL 无 Everyone）。
///   - 祖先目录的授权一律「不继承 + 仅 FILE_TRAVERSE」，避免把用户目录整棵子树读权限交给组件。
///   - 环回（localhost）在 AppContainer 下不可用，属已知限制。
/// </summary>
internal static unsafe class Isolation
{
    // ---- Win32 常量 ----
    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    private const uint SE_GROUP_ENABLED = 0x00000004;
    private const uint SDDL_REVISION_1 = 1;
    private const uint SE_FILE_OBJECT = 1;
    private const uint DACL_SECURITY_INFORMATION = 0x00000004;
    private const uint LABEL_SECURITY_INFORMATION = 0x00000010;
    private const uint GRANT_ACCESS = 1;
    private const uint REVOKE_ACCESS = 4;
    private const uint NO_INHERITANCE = 0x0;
    private const uint SUB_CONTAINERS_AND_OBJECTS_INHERIT = 0x3;
    private const int TRUSTEE_IS_SID = 0;
    private const int TRUSTEE_IS_UNKNOWN = 0;
    private const uint PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES = 0x00020009;
    private const string InternetClientSid = "S-1-15-3-1";
    private const string AppContainerPrefix = "DesktopPallet.";

    /// <summary>读 + 执行（FILE_GENERIC_READ | FILE_EXECUTE）。</summary>
    public const uint AccessReadExecute = 0x001200A9;
    /// <summary>修改（不含 WRITE_DAC / WRITE_OWNER）。</summary>
    public const uint AccessModify = 0x001301BF;
    /// <summary>仅遍历 + 读属性（FILE_TRAVERSE | FILE_READ_ATTRIBUTES）。</summary>
    public const uint AccessTraverse = 0x000000A0;

    // ---- 结构 ----
    [StructLayout(LayoutKind.Sequential)]
    public struct SECURITY_ATTRIBUTES
    {
        public uint nLength;
        public IntPtr lpSecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)] public bool bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEXW
    {
        public Native.Win32.STARTUPINFOW StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SID_AND_ATTRIBUTES
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_CAPABILITIES
    {
        public IntPtr AppContainerSid;
        public IntPtr Capabilities;
        public uint CapabilityCount;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRUSTEEW
    {
        public IntPtr pMultipleTrustee;
        public int MultipleTrusteeOperation;
        public int TrusteeForm;
        public int TrusteeType;
        public IntPtr ptstrName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EXPLICIT_ACCESSW
    {
        public uint grfAccessPermissions;
        public uint grfAccessMode;
        public uint grfInheritance;
        public TRUSTEEW Trustee;
    }

    // ---- P/Invoke ----
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision, out IntPtr sd, out uint size);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSidToSidW([MarshalAs(UnmanagedType.LPWStr)] string sidString, out IntPtr sid);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertSidToStringSidW(IntPtr sid, out IntPtr sidString);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern IntPtr FreeSid(IntPtr sid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetSecurityDescriptorSacl(IntPtr sd, [MarshalAs(UnmanagedType.Bool)] out bool present, out IntPtr sacl, [MarshalAs(UnmanagedType.Bool)] out bool defaulted);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetNamedSecurityInfoW(string name, uint objectType, uint securityInfo,
        out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr sd);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint SetEntriesInAclW(uint count, ref EXPLICIT_ACCESSW entries, IntPtr oldAcl, out IntPtr newAcl);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint SetNamedSecurityInfoW(string name, uint objectType, uint securityInfo,
        IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int DeriveAppContainerSidFromAppContainerName(string appContainerName, out IntPtr sid);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int CreateAppContainerProfile(string appContainerName, string displayName, string description,
        IntPtr capabilities, uint capabilityCount, out IntPtr sid);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int DeleteAppContainerProfileNative(string appContainerName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr h);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr h);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string? app, StringBuilder cmd, IntPtr pa, IntPtr ta,
        [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, IntPtr env, string? cwd,
        IntPtr startupInfo, out Native.Win32.PROCESS_INFORMATION pi);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, uint count, uint flags, ref nuint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, nuint size, IntPtr prev, IntPtr retSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);

    // ---- 安全描述符 ----

    private static string? _userSid;

    /// <summary>当前用户 SID 字符串（失败返回空串）。</summary>
    public static string CurrentUserSid()
    {
        if (_userSid != null) return _userSid;
        try { _userSid = WindowsIdentity.GetCurrent().User?.Value ?? ""; }
        catch { _userSid = ""; }
        return _userSid;
    }

    /// <summary>
    /// 命名管道 / 共享内存段的安全描述符：
    /// DACL 仅授予 SYSTEM / Administrators / 当前用户 / 本组件 AppContainer SID（无 Everyone，组件之间互不可见）；
    /// SACL 打低完整性标签（AppContainer 令牌为 Low IL，标签缺失会导致写入被强制完整性策略拒绝）。
    /// </summary>
    public static string SharedObjectSddl(string appContainerSid)
    {
        var sb = new StringBuilder("D:(A;;GA;;;SY)(A;;GA;;;BA)");
        string user = CurrentUserSid();
        if (user.Length > 0)
        {
            sb.Append("(A;;GA;;;").Append(user).Append(')');
        }
        else
        {
            // 极端兜底：解析不到当前用户 SID 时退回 Everyone，保证宿主自身仍可打开对象
            sb.Append("(A;;GA;;;WD)");
        }
        if (!string.IsNullOrEmpty(appContainerSid))
        {
            sb.Append("(A;;GA;;;").Append(appContainerSid).Append(')');
        }
        sb.Append("S:(ML;;NW;;;LW)");
        return sb.ToString();
    }

    public static IntPtr CreateSecurityDescriptor(string sddl)
    {
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SDDL_REVISION_1, out var sd, out _))
        {
            return IntPtr.Zero;
        }
        return sd;
    }

    public static void FreeSecurityDescriptor(IntPtr sd)
    {
        if (sd != IntPtr.Zero) LocalFree(sd);
    }

    // ---- AppContainer SID ----

    public static string AppContainerName(string widgetId) => AppContainerPrefix + widgetId;

    /// <summary>
    /// 确保 AppContainer 配置文件已注册并返回其 SID。
    /// 注意：仅 DeriveAppContainerSidFromAppContainerName 得到的「未注册」SID 会让
    /// CreateProcessW 失败并报 ERROR_FILE_NOT_FOUND(2)，必须先 CreateAppContainerProfile。
    /// </summary>
    private static bool EnsureAppContainerSid(string widgetId, out IntPtr sid, out string error)
    {
        sid = IntPtr.Zero;
        error = "";
        string name = AppContainerName(widgetId);
        int hr = CreateAppContainerProfile(name, name, "DesktopPallet widget sandbox", IntPtr.Zero, 0, out sid);
        if (hr == 0 && sid != IntPtr.Zero) return true;
        const int E_CREATE_EXISTS = unchecked((int)0x800700B7); // HRESULT_FROM_WIN32(ERROR_ALREADY_EXISTS)
        if (hr == E_CREATE_EXISTS)
        {
            hr = DeriveAppContainerSidFromAppContainerName(name, out sid);
            if (hr == 0 && sid != IntPtr.Zero) return true;
        }
        error = "CreateAppContainerProfile hr=0x" + hr.ToString("X8");
        if (sid != IntPtr.Zero) { FreeSid(sid); sid = IntPtr.Zero; }
        return false;
    }

    private static readonly ConcurrentDictionary<string, string> SidCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>取（必要时注册）组件 AppContainer SID 字符串；进程内缓存，避免每次启动都写配置文件注册表。</summary>
    public static bool TryGetAppContainerSidString(string widgetId, out string sid, out string error)
    {
        sid = "";
        error = "";
        if (SidCache.TryGetValue(widgetId, out var cached) && cached.Length > 0)
        {
            sid = cached;
            return true;
        }
        if (!EnsureAppContainerSid(widgetId, out IntPtr p, out error)) return false;
        try
        {
            if (!ConvertSidToStringSidW(p, out var strPtr) || strPtr == IntPtr.Zero)
            {
                error = "ConvertSidToStringSid failed";
                return false;
            }
            try { sid = Marshal.PtrToStringUni(strPtr) ?? ""; }
            finally { LocalFree(strPtr); }
        }
        finally
        {
            FreeSid(p);
        }
        if (sid.Length == 0)
        {
            error = "empty AppContainer SID";
            return false;
        }
        SidCache[widgetId] = sid;
        return true;
    }

    /// <summary>删除组件的 AppContainer 配置文件（卸载时调用）。</summary>
    public static bool DeleteAppContainerProfile(string widgetId)
    {
        SidCache.TryRemove(widgetId, out _);
        try { return DeleteAppContainerProfileNative(AppContainerName(widgetId)) == 0; }
        catch { return false; }
    }

    // ---- 命名管道 ----

    /// <summary>创建带安全描述符的命名管道服务端（仅本组件 AppContainer 与宿主可连接）。</summary>
    public static NamedPipeServerStream CreateSecurePipeServer(string pipeName, string appContainerSid)
    {
        IntPtr sd = CreateSecurityDescriptor(SharedObjectSddl(appContainerSid));
        try
        {
            var sa = new SECURITY_ATTRIBUTES
            {
                nLength = (uint)Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                lpSecurityDescriptor = sd,
                bInheritHandle = false,
            };
            const uint PIPE_ACCESS_DUPLEX = 0x3;
            const uint PIPE_TYPE_BYTE = 0x0;
            const uint PIPE_READMODE_BYTE = 0x0;
            const uint PIPE_WAIT = 0x0;
            IntPtr h = CreateNamedPipeW("\\\\.\\pipe\\" + pipeName, PIPE_ACCESS_DUPLEX,
                PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT, 1, 65536, 65536, 0, ref sa);
            if (h == new IntPtr(-1) || h == IntPtr.Zero)
            {
                throw new IOException("CreateNamedPipeW failed, err=" + Marshal.GetLastWin32Error());
            }
            var safe = new SafePipeHandle(h, ownsHandle: true);
            return new NamedPipeServerStream(PipeDirection.InOut, isAsync: false, isConnected: false, safe);
        }
        finally
        {
            FreeSecurityDescriptor(sd);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateNamedPipeW(string name, uint openMode, uint pipeMode, uint maxInstances,
        uint outBuffer, uint inBuffer, uint defaultTimeout, ref SECURITY_ATTRIBUTES sa);

    // ---- 子进程创建 ----

    /// <summary>
    /// 以 AppContainer 创建组件宿主子进程（SECURITY_CAPABILITIES，networkGranted 时附带 internetClient）。
    /// 失败返回 null 并通过 error 输出原因。
    /// </summary>
    public static Process? SpawnWidgetHost(string exePath, string dllPath, string pipeName,
        string widgetId, bool networkGranted, string? logPath, out string error)
    {
        error = "";
        string workingDir = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;
        var cmd = new StringBuilder();
        cmd.Append('"').Append(exePath).Append("\" --widget-host \"").Append(dllPath)
           .Append("\" --pipe \"").Append(pipeName).Append('"');
        if (!string.IsNullOrEmpty(logPath))
        {
            cmd.Append(" --log \"").Append(logPath).Append('"');
        }

        if (!TryGetAppContainerSidString(widgetId, out string acSidString, out error)) return null;

        IntPtr acSid = IntPtr.Zero;
        IntPtr netSid = IntPtr.Zero;
        IntPtr capArray = IntPtr.Zero;
        IntPtr attrList = IntPtr.Zero;
        bool attrInitialized = false;
        try
        {
            if (!ConvertStringSidToSidW(acSidString, out acSid))
            {
                error = "ConvertStringSidToSid(appcontainer) failed, err=" + Marshal.GetLastWin32Error();
                return null;
            }
            uint capCount = 0;
            if (networkGranted && ConvertStringSidToSidW(InternetClientSid, out netSid))
            {
                capArray = Marshal.AllocHGlobal(Marshal.SizeOf<SID_AND_ATTRIBUTES>());
                var cap = new SID_AND_ATTRIBUTES { Sid = netSid, Attributes = SE_GROUP_ENABLED };
                Marshal.StructureToPtr(cap, capArray, false);
                capCount = 1;
            }

            nuint attrSize = 0;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attrSize);
            attrList = Marshal.AllocHGlobal((int)attrSize);
            Marshal.Copy(new byte[(int)attrSize], 0, attrList, (int)attrSize);
            if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref attrSize))
            {
                error = "InitializeProcThreadAttributeList failed, err=" + Marshal.GetLastWin32Error();
                return null;
            }
            attrInitialized = true;
            var sc = new SECURITY_CAPABILITIES
            {
                AppContainerSid = acSid,
                Capabilities = capArray,
                CapabilityCount = capCount,
                Reserved = 0,
            };
            IntPtr scPtr = Marshal.AllocHGlobal(Marshal.SizeOf<SECURITY_CAPABILITIES>());
            try
            {
                Marshal.StructureToPtr(sc, scPtr, false);
                if (!UpdateProcThreadAttribute(attrList, 0, (IntPtr)PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES,
                        scPtr, (nuint)Marshal.SizeOf<SECURITY_CAPABILITIES>(), IntPtr.Zero, IntPtr.Zero))
                {
                    error = "UpdateProcThreadAttribute failed, err=" + Marshal.GetLastWin32Error();
                    return null;
                }
                var si = new STARTUPINFOEXW { lpAttributeList = attrList };
                si.StartupInfo.cb = (uint)Marshal.SizeOf<STARTUPINFOEXW>();
                if (!CreateProcessW(exePath, cmd, IntPtr.Zero, IntPtr.Zero, false,
                        EXTENDED_STARTUPINFO_PRESENT | CREATE_NO_WINDOW, IntPtr.Zero, workingDir,
                        (IntPtr)(&si), out var pi))
                {
                    error = "CreateProcessW(appcontainer) failed, err=" + Marshal.GetLastWin32Error();
                    return null;
                }
                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
                try
                {
                    return Process.GetProcessById((int)pi.dwProcessId);
                }
                catch (ArgumentException)
                {
                    // 子进程在创建后立刻退出：通常是宿主目录/依赖 DLL 无读执行权限
                    error = "widget host exited immediately after creation (check read/execute ACL on host dir and dependencies)";
                    return null;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(scPtr);
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
        finally
        {
            if (attrInitialized) DeleteProcThreadAttributeList(attrList);
            if (capArray != IntPtr.Zero) Marshal.FreeHGlobal(capArray);
            if (acSid != IntPtr.Zero) LocalFree(acSid);
            if (netSid != IntPtr.Zero) LocalFree(netSid);
            if (attrList != IntPtr.Zero)
            {
                // 属性列表由 InitializeProcThreadAttributeList 分配，须 LocalFree
                LocalFree(attrList);
            }
        }
    }

    // ---- 目录 ACL 与标签 ----

    /// <summary>对路径的 DACL 应用一条针对该 SID 的显式条目（授权或撤销），返回是否成功。</summary>
    private static bool ApplySidEntry(string path, string sidString, uint accessMask, bool inherit, bool revoke)
    {
        IntPtr sid = IntPtr.Zero;
        IntPtr sd = IntPtr.Zero;
        IntPtr newDacl = IntPtr.Zero;
        try
        {
            if (!ConvertStringSidToSidW(sidString, out sid)) return false;
            uint err = GetNamedSecurityInfoW(path, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION,
                out _, out _, out var dacl, out _, out sd);
            if (err != 0) return false;
            var ea = new EXPLICIT_ACCESSW
            {
                grfAccessPermissions = revoke ? 0u : accessMask,
                grfAccessMode = revoke ? REVOKE_ACCESS : GRANT_ACCESS,
                grfInheritance = inherit ? SUB_CONTAINERS_AND_OBJECTS_INHERIT : NO_INHERITANCE,
                Trustee = new TRUSTEEW
                {
                    pMultipleTrustee = IntPtr.Zero,
                    MultipleTrusteeOperation = 0,
                    TrusteeForm = TRUSTEE_IS_SID,
                    TrusteeType = TRUSTEE_IS_UNKNOWN,
                    ptstrName = sid,
                },
            };
            uint e2 = SetEntriesInAclW(1, ref ea, dacl, out newDacl);
            if (e2 != 0) return false;
            uint e3 = SetNamedSecurityInfoW(path, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION,
                IntPtr.Zero, IntPtr.Zero, newDacl, IntPtr.Zero);
            return e3 == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (newDacl != IntPtr.Zero) LocalFree(newDacl);
            if (sd != IntPtr.Zero) LocalFree(sd);
            if (sid != IntPtr.Zero) LocalFree(sid);
        }
    }

    /// <summary>撤销路径上属于该 SID 的显式 ACE（卸载清理用；继承来的 ACE 由父目录决定，无法在此移除）。</summary>
    public static bool RevokeSid(string path, string sidString) =>
        ApplySidEntry(path, sidString, 0, inherit: false, revoke: true);

    /// <summary>
    /// 授予路径一条 SID 允许 ACE。授权前先撤销该 SID 的历史显式 ACE，避免重复与遗留授权。
    /// inherit=true 时继承到子项（仅用于组件自己的缓存目录/数据目录）。
    /// </summary>
    public static bool GrantPath(string path, string sidString, uint accessMask, bool inherit)
    {
        // 先撤销再授权：REVOKE_ACCESS 只会移除显式 ACE，继承 ACE 不受影响
        ApplySidEntry(path, sidString, 0, inherit: false, revoke: true);
        return ApplySidEntry(path, sidString, accessMask, inherit, revoke: false);
    }

    /// <summary>给目录设置低完整性标签（继承到子项），使 AppContainer（Low IL）子进程可写。</summary>
    public static bool SetLowIntegrityLabel(string path)
    {
        IntPtr sd = IntPtr.Zero;
        try
        {
            const string sddl = "S:(ML;OICI;NW;;;LW)";
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SDDL_REVISION_1, out sd, out _)) return false;
            if (!GetSecurityDescriptorSacl(sd, out var present, out var sacl, out _) || !present) return false;
            uint err = SetNamedSecurityInfoW(path, SE_FILE_OBJECT, LABEL_SECURITY_INFORMATION,
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, sacl);
            return err == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (sd != IntPtr.Zero) LocalFree(sd);
        }
    }
}
