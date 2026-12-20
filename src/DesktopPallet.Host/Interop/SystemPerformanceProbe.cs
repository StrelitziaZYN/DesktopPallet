using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace DesktopPallet.Host.Interop;

/// <summary>
/// 系统级性能快照采集器（Core 侧执行）。
///
/// 设计约束：
/// 1. 只使用 Win32 API 与 BCL 中 NativeAOT 友好成员，不返回句柄、不暴露 PID 操作；
/// 2. 带节流：间隔内复用上次快照，避免每次 tick 都采全套计数器；
/// 3. CPU 百分比通过两次 GetSystemTimes 采样差值计算，冷启动首帧返回 0；
/// 4. 输出为手工拼接的 JSON（AOT 友好，不依赖反射序列化）。
/// </summary>
internal sealed class SystemPerformanceProbe
{
    private static readonly SystemPerformanceProbe SharedInstance = new();
    public static SystemPerformanceProbe Shared => SharedInstance;

    private readonly object _gate = new();
    private string _cachedJson = "{}";
    private long _lastMs;
    private ulong _prevIdle, _prevKernel, _prevUser;
    private bool _hasPrevCpu;
    private long _prevRecv = -1, _prevSent = -1;
    private long _prevNetMs;

    // GPU 利用率：PDH 英文计数器 \GPU Engine(*)\Utilization Percentage（Win10 1709+）
    private IntPtr _gpuQuery = IntPtr.Zero;
    private IntPtr _gpuCounter = IntPtr.Zero;
    private bool _gpuInitTried;
    private bool _gpuReady;

    /// <summary>返回节流后的系统性能快照 JSON。minIntervalMs 内复用缓存。</summary>
    public string TryGetSnapshot(int minIntervalMs = 500)
    {
        lock (_gate)
        {
            long now = Environment.TickCount64;
            if (_hasPrevCpu && minIntervalMs > 0 && now - _lastMs >= 0 && now - _lastMs < minIntervalMs)
                return _cachedJson;
            _lastMs = now;
            _cachedJson = Collect();
            return _cachedJson;
        }
    }

    private string Collect()
    {
        var sb = new System.Text.StringBuilder(512);
        sb.Append('{');

        // CPU：系统全局（两次采样差值）
        double cpu = 0;
        if (GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
        {
            ulong idle = Ft(idleFt), kernel = Ft(kernelFt), user = Ft(userFt);
            if (_hasPrevCpu)
            {
                ulong dIdle = idle - _prevIdle;
                ulong dTotal = (kernel - _prevKernel) + (user - _prevUser); // kernel 已含 idle
                if (dTotal > 0)
                    cpu = Math.Clamp((double)(dTotal - dIdle) / dTotal * 100.0, 0, 100);
            }
            _prevIdle = idle; _prevKernel = kernel; _prevUser = user;
            _hasPrevCpu = true;
        }
        sb.Append("\"cpuPercent\":").Append(Num(cpu, 1));
        sb.Append(",\"logicalCores\":").Append(Environment.ProcessorCount);

        // 物理内存
        double totalMb = 0, availMb = 0, memUsed = 0;
        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref mem))
        {
            totalMb = Math.Round(mem.ullTotalPhys / 1048576.0, 1);
            availMb = Math.Round(mem.ullAvailPhys / 1048576.0, 1);
            memUsed = mem.dwMemoryLoad;
        }
        sb.Append(",\"memory\":{\"totalMb\":").Append(Num(totalMb, 1))
          .Append(",\"availableMb\":").Append(Num(availMb, 1))
          .Append(",\"usedPercent\":").Append(Num(memUsed, 0)).Append('}');

        // 系统盘容量
        double diskTotalGb = 0, diskFreeGb = 0;
        try
        {
            string root = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
            if (GetDiskFreeSpaceExW(root, out _, out ulong totalBytes, out ulong freeBytes))
            {
                diskTotalGb = Math.Round(totalBytes / 1073741824.0, 1);
                diskFreeGb = Math.Round(freeBytes / 1073741824.0, 1);
            }
        }
        catch { }
        sb.Append(",\"disk\":{\"totalGb\":").Append(Num(diskTotalGb, 1))
          .Append(",\"freeGb\":").Append(Num(diskFreeGb, 1)).Append('}');

        // 网络吞吐（累计字节 + 本次节流区间的速率）
        long recv = 0, sent = 0;
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                var st = ni.GetIPv4Statistics();
                recv += st.BytesReceived;
                sent += st.BytesSent;
            }
        }
        catch { recv = 0; sent = 0; }
        double recvKb = 0, sentKb = 0;
        long now = Environment.TickCount64;
        if (_prevRecv >= 0 && _prevNetMs > 0 && now > _prevNetMs)
        {
            double sec = (now - _prevNetMs) / 1000.0;
            recvKb = Math.Round((recv - _prevRecv) / sec / 1024.0, 1);
            sentKb = Math.Round((sent - _prevSent) / sec / 1024.0, 1);
        }
        _prevRecv = recv; _prevSent = sent; _prevNetMs = now;
        sb.Append(",\"network\":{\"recvKbPerSec\":").Append(Num(recvKb, 1))
          .Append(",\"sentKbPerSec\":").Append(Num(sentKb, 1))
          .Append(",\"recvMb\":").Append(Num(Math.Round(recv / 1048576.0, 1), 1))
          .Append(",\"sentMb\":").Append(Num(Math.Round(sent / 1048576.0, 1), 1)).Append('}');

        // GPU 利用率（所有引擎实例求和，clamp 0..100；不可用时 -1）
        double gpu = ReadGpuPercent();
        sb.Append(",\"gpu\":{\"percent\":").Append(Num(gpu, 1)).Append('}');

        // 所有可用磁盘（固定盘 + 可移动盘）
        sb.Append(",\"disks\":[");
        bool firstDisk = true;
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (!drive.IsReady) continue;
                    if (drive.DriveType != DriveType.Fixed && drive.DriveType != DriveType.Removable) continue;
                    long totalBytes = drive.TotalSize;
                    if (totalBytes <= 0) continue;
                    long freeBytes = drive.AvailableFreeSpace;
                    string mount = drive.Name.TrimEnd('\\');
                    string label = "";
                    try { label = drive.VolumeLabel ?? ""; } catch { }
                    double totalGb = Math.Round(totalBytes / 1073741824.0, 1);
                    double freeGb = Math.Round(freeBytes / 1073741824.0, 1);
                    double usedPct = Math.Clamp(Math.Round((totalBytes - freeBytes) * 100.0 / totalBytes, 0), 0, 100);
                    if (!firstDisk) sb.Append(',');
                    firstDisk = false;
                    sb.Append("{\"mount\":");
                    AppendJsonString(sb, mount);
                    sb.Append(",\"label\":");
                    AppendJsonString(sb, label);
                    sb.Append(",\"totalGb\":").Append(Num(totalGb, 1))
                      .Append(",\"freeGb\":").Append(Num(freeGb, 1))
                      .Append(",\"usedPercent\":").Append(Num(usedPct, 0)).Append('}');
                }
                catch { }
            }
        }
        catch { }
        sb.Append(']');

        // 系统主音量（Windows Core Audio 默认渲染端点，0..100；不可用时 -1）
        double volume = ReadSystemVolume();
        sb.Append(",\"volume\":{\"percent\":").Append(Num(volume, 0)).Append('}');

        // 系统电池（无电池设备 present=false）
        bool batteryPresent = false, acOnline = false;
        int batteryPercent = -1;
        try
        {
            if (GetSystemPowerStatus(out var ps))
            {
                acOnline = ps.ACLineStatus == 1;
                bool noBattery = ps.BatteryFlag == 128 || ps.BatteryFlag == 255;
                batteryPresent = !noBattery && ps.BatteryLifePercent != 255;
                if (batteryPresent) batteryPercent = ps.BatteryLifePercent;
            }
        }
        catch { batteryPresent = false; }
        sb.Append(",\"battery\":{\"present\":").Append(batteryPresent ? "true" : "false")
          .Append(",\"percent\":").Append(batteryPercent)
          .Append(",\"acOnline\":").Append(acOnline ? "true" : "false").Append('}');

        sb.Append(",\"uptimeSec\":").Append(Environment.TickCount64 / 1000);
        sb.Append(",\"osVersion\":");
        AppendJsonString(sb, Environment.OSVersion.VersionString);
        sb.Append('}');
        return sb.ToString();
    }

    /// <summary>
    /// GPU 利用率：PDH 英文计数器 \GPU Engine(*)\Utilization Percentage，所有实例求和。
    /// 首次调用初始化查询并 prime 一次采样；无 GPU 计数器或首帧无数据时返回 -1。
    /// </summary>
    private double ReadGpuPercent()
    {
        if (!_gpuReady)
        {
            if (_gpuInitTried) return -1;
            _gpuInitTried = true;
            try
            {
                if (PdhOpenQueryW(null, IntPtr.Zero, out var q) != 0) return -1;
                if (PdhAddEnglishCounterW(q, "\\GPU Engine(*)\\Utilization Percentage", IntPtr.Zero, out var c) != 0)
                {
                    PdhCloseQuery(q);
                    return -1;
                }
                _gpuQuery = q;
                _gpuCounter = c;
                PdhCollectQueryData(q); // prime（建立首个基线）
                _gpuReady = true;
                // 立即再采一次拿到首个差值（窗口极短，接近 0），避免首帧固定返回 -1
            }
            catch
            {
                _gpuQuery = IntPtr.Zero; _gpuCounter = IntPtr.Zero;
                return -1;
            }
        }

        try
        {
            if (PdhCollectQueryData(_gpuQuery) != 0) return -1;
            uint size = 0, count = 0;
            const uint PDH_MORE_DATA = 0x800007D2;
            uint status = PdhGetFormattedCounterArrayW(_gpuCounter, PdhFmtDouble, ref size, ref count, IntPtr.Zero);
            if (status != PDH_MORE_DATA || size == 0 || count == 0) return -1;
            IntPtr buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                status = PdhGetFormattedCounterArrayW(_gpuCounter, PdhFmtDouble, ref size, ref count, buffer);
                if (status != 0) return -1;
                int itemSize = Marshal.SizeOf<PdhCounterValueItem>();
                double sum = 0;
                for (uint i = 0; i < count; i++)
                {
                    var item = Marshal.PtrToStructure<PdhCounterValueItem>(IntPtr.Add(buffer, (int)(i * (uint)itemSize)));
                    if (item.CStatus == 0) sum += item.DoubleValue;
                }
                return Math.Clamp(Math.Round(sum, 1), 0, 100);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        catch { return -1; }
    }

    private const uint PdhFmtDouble = 0x00000200;

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhCounterValueItem
    {
        public IntPtr Name;
        public uint CStatus;
        public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    private static ulong Ft(FILETIME ft) => ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;

    private static string Num(double value, int digits)
        => Math.Round(value, digits).ToString("0." + new string('0', digits), CultureInfo.InvariantCulture);

    private static void AppendJsonString(System.Text.StringBuilder sb, string value)
    {
        sb.Append('"');
        foreach (char c in value)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    /// <summary>
    /// 读取默认音频输出端点的主音量（0..100）。旧 winmm 的 waveOutGetVolume(IntPtr.Zero)
    /// 在现代 Windows 上常固定返回 100%，因此改走 Core Audio IAudioEndpointVolume。
    /// 使用原始 COM vtable 调用，避免 NativeAOT 下额外 COM 封送依赖。
    /// </summary>
    private static unsafe double ReadSystemVolume()
    {
        IntPtr enumerator = IntPtr.Zero;
        try
        {
            Guid clsid = new("BCDE0395-E52F-467C-8E3D-C4579291692E"); // MMDeviceEnumerator
            Guid iidEnum = new("A95664D2-9614-4F35-A746-DE8DB63617E6"); // IMMDeviceEnumerator
            int hr = CoCreateInstance(ref clsid, IntPtr.Zero, 23 /*CLSCTX_ALL*/, ref iidEnum, out enumerator);
            if (hr != 0 || enumerator == IntPtr.Zero) return -1;

            IntPtr* evt = *(IntPtr**)enumerator;
            // IMMDeviceEnumerator::GetDefaultAudioEndpoint 是第 5 个槽位（IUnknown 3 + EnumAudioEndpoints）
            var getDefault = (delegate* unmanaged[Stdcall]<IntPtr, int, int, IntPtr*, int>)evt[4];
            IntPtr device = IntPtr.Zero;
            hr = getDefault(enumerator, 0 /*eRender*/, 0 /*eConsole*/, &device);
            if (hr != 0 || device == IntPtr.Zero) return -1;
            try
            {
                IntPtr* dvt = *(IntPtr**)device;
                // IMMDevice::Activate 是第 4 个槽位（IUnknown 3 + Activate）
                var activate = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, int, IntPtr, IntPtr*, int>)dvt[3];
                Guid iidVol = new("5CDF2C82-841E-4546-9722-0CF74078229A"); // IAudioEndpointVolume
                IntPtr endpointVolume = IntPtr.Zero;
                hr = activate(device, &iidVol, 23, IntPtr.Zero, &endpointVolume);
                if (hr != 0 || endpointVolume == IntPtr.Zero) return -1;
                try
                {
                    IntPtr* vvt = *(IntPtr**)endpointVolume;
                    // IAudioEndpointVolume::GetMasterVolumeLevelScalar 是第 10 个槽位（IUnknown 3 + 6 个方法）
                    var getScalar = (delegate* unmanaged[Stdcall]<IntPtr, float*, int>)vvt[9];
                    float scalar = 0f;
                    hr = getScalar(endpointVolume, &scalar);
                    if (hr == 0) return Math.Clamp(Math.Round(scalar * 100.0), 0, 100);
                }
                finally { ReleaseCom(endpointVolume); }
            }
            finally { ReleaseCom(device); }
        }
        catch { }
        finally { ReleaseCom(enumerator); }
        return -1;
    }

    private static unsafe void ReleaseCom(IntPtr comObject)
    {
        if (comObject == IntPtr.Zero) return;
        IntPtr* vtbl = *(IntPtr**)comObject;
        var release = (delegate* unmanaged[Stdcall]<IntPtr, uint>)vtbl[2];
        release(comObject);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceExW(string lpDirectoryName, out ulong lpFreeBytesAvailable,
        out ulong lpTotalNumberOfBytes, out ulong lpTotalNumberOfFreeBytes);

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext,
        ref Guid riid, out IntPtr ppv);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr hQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(IntPtr hCounter, uint dwFormat, ref uint lpdwBufferSize,
        ref uint lpdwItemCount, IntPtr itemBuffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr hQuery);
}
