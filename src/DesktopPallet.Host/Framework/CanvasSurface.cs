using System.Runtime.InteropServices;
using DesktopPallet.Core.Widgets;

namespace DesktopPallet.Host.Framework;

/// <summary>
/// 内容区自绘的共享内存画布（core 侧创建，widget 按名打开写入）。
/// 布局：width × height 个 32 位像素，预乘 BGRA（每像素 4 字节，行序从上到下，无行填充）。
/// 同步约定：core 只在 widget 回复成功后读取，单缓冲即可，无撕裂。
/// 隔离约定：安全描述符只授予 SYSTEM/Administrators/当前用户与本组件 AppContainer SID，并打低完整性标签。
/// </summary>
internal sealed class CanvasSurface : IDisposable
{
    private const uint PAGE_READWRITE = 0x04;
    private const uint FILE_MAP_ALL_ACCESS = 0xF001F;
    private static readonly IntPtr InvalidHandle = new(-1);

    private IntPtr _mapping;
    private IntPtr _view;
    private bool _disposed;

    public string Name { get; }
    public int Width { get; }
    public int Height { get; }
    public int ByteLength => Width * Height * 4;

    private CanvasSurface(string name, int width, int height, IntPtr mapping, IntPtr view)
    {
        Name = name;
        Width = width;
        Height = height;
        _mapping = mapping;
        _view = view;
    }

    public static CanvasSurface Create(int width, int height, string appContainerSid)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        long bytes = (long)width * height * 4;
        if (bytes > 64L * 1024 * 1024) throw new InvalidOperationException("canvas too large: " + bytes);
        string name = "Local\\DesktopPallet.Canvas." + Guid.NewGuid().ToString("N");

        IntPtr sd = Isolation.CreateSecurityDescriptor(Isolation.SharedObjectSddl(appContainerSid));
        IntPtr mapping = IntPtr.Zero;
        try
        {
            var sa = new Isolation.SECURITY_ATTRIBUTES
            {
                nLength = (uint)Marshal.SizeOf<Isolation.SECURITY_ATTRIBUTES>(),
                lpSecurityDescriptor = sd,
                bInheritHandle = false,
            };
            mapping = CreateFileMappingW(InvalidHandle, ref sa, PAGE_READWRITE, 0, (uint)bytes, name);
            if (mapping == IntPtr.Zero || mapping == InvalidHandle)
            {
                throw new IOException("CreateFileMappingW failed, err=" + Marshal.GetLastWin32Error());
            }
            IntPtr view = MapViewOfFile(mapping, FILE_MAP_ALL_ACCESS, 0, 0, (nuint)bytes);
            if (view == IntPtr.Zero)
            {
                throw new IOException("MapViewOfFile failed, err=" + Marshal.GetLastWin32Error());
            }
            return new CanvasSurface(name, width, height, mapping, view);
        }
        catch
        {
            if (mapping != IntPtr.Zero && mapping != InvalidHandle) CloseHandle(mapping);
            throw;
        }
        finally
        {
            if (sd != IntPtr.Zero) Isolation.FreeSecurityDescriptor(sd);
        }
    }

    /// <summary>把画布像素整块拷贝到调用方缓冲区（长度 = width*height*4）。</summary>
    public void CopyTo(byte[] destination)
    {
        if (_view == IntPtr.Zero) return;
        int len = Math.Min(destination.Length, ByteLength);
        if (len > 0) Marshal.Copy(_view, destination, 0, len);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_view != IntPtr.Zero)
        {
            UnmapViewOfFile(_view);
            _view = IntPtr.Zero;
        }
        if (_mapping != IntPtr.Zero && _mapping != InvalidHandle)
        {
            CloseHandle(_mapping);
            _mapping = IntPtr.Zero;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileMappingW(IntPtr file, ref Isolation.SECURITY_ATTRIBUTES sa, uint protect, uint maxHigh, uint maxLow, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr MapViewOfFile(IntPtr mapping, uint access, uint offsetHigh, uint offsetLow, nuint bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UnmapViewOfFile(IntPtr view);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
