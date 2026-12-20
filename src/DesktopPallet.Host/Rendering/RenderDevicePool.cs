using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DirectWrite;
using Vortice.DXGI;
using D3DFeatureLevel = Vortice.Direct3D.FeatureLevel;
using D3DDriverType = Vortice.Direct3D.DriverType;

namespace DesktopPallet.Host.Rendering;

/// <summary>
/// 进程级共享的 D3D11 / DComp / D2D / DWrite 重量级设备池。
///
/// 背景：改造前每个 WidgetRenderer（=每个托盘窗口）各自创建一整套设备，
/// D3D11/D2D/DComp 设备是内存大头（实测单个托盘 +55~60MB），多托盘线性叠加。
/// 这些设备本质上是进程级、可共享、与具体窗口无关的——只有交换链与目标位图是每窗口的。
///
/// 策略：
/// - 懒初始化：第一个 Acquire() 才创建设备；无托盘时零设备、零占用。
/// - 引用计数：每个 WidgetRenderer 持一个引用；最后一个 Release() 时销毁全部设备。
/// - 单实例：D2D SingleThreaded 工厂要求同一线程使用，宿主渲染本身在 UI 线程，天然满足。
/// </summary>
internal sealed class RenderDevicePool : IDisposable
{
    private static readonly object Gate = new();
    private static RenderDevicePool? _instance;
    private static int _refs;

    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }
    public IDXGIDevice DxgiDevice { get; }
    public IDCompositionDevice DcompDevice { get; }
    public ID2D1Factory1 D2DFactory { get; }
    public ID2D1Device D2DDevice { get; }
    public IDWriteFactory DWriteFactory { get; }
    public string Driver { get; }

    private RenderDevicePool()
    {
        var levels = new[] { D3DFeatureLevel.Level_11_1, D3DFeatureLevel.Level_11_0, D3DFeatureLevel.Level_10_1, D3DFeatureLevel.Level_10_0 };
        const DeviceCreationFlags flags = DeviceCreationFlags.BgraSupport;
        var result = D3D11.D3D11CreateDevice(IntPtr.Zero, D3DDriverType.Hardware, flags, levels, out var device, out var context);
        string driver = "hardware";
        if (result.Failure)
        {
            result = D3D11.D3D11CreateDevice(IntPtr.Zero, D3DDriverType.Warp, flags, levels, out device!, out context!);
            driver = "warp";
            result.CheckError();
        }

        Device = device;
        Context = context;
        Driver = driver;
        DxgiDevice = device.QueryInterface<IDXGIDevice>();
        DcompDevice = DComp.DCompositionCreateDevice<IDCompositionDevice>(DxgiDevice);
        D2DFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>(Vortice.Direct2D1.FactoryType.SingleThreaded);
        D2DDevice = D2DFactory.CreateDevice(DxgiDevice);
        DWriteFactory = DWrite.DWriteCreateFactory<IDWriteFactory>();
    }

    /// <summary>获取共享池（懒创建），并增加一个引用。每个 WidgetRenderer 构造时调用一次。</summary>
    public static RenderDevicePool Acquire()
    {
        lock (Gate)
        {
            if (_instance == null) _instance = new RenderDevicePool();
            _refs++;
            return _instance;
        }
    }

    /// <summary>归还引用；最后一个引用释放时销毁全部设备，使资源回落。</summary>
    public void Release()
    {
        lock (Gate)
        {
            _refs--;
            if (_refs > 0 || !ReferenceEquals(_instance, this)) return;
            _instance = null;
        }
        Dispose();
    }

    public void Dispose()
    {
        DWriteFactory.Dispose();
        D2DDevice.Dispose();
        D2DFactory.Dispose();
        DcompDevice.Dispose();
        DxgiDevice.Dispose();
        Context.Dispose();
        Device.Dispose();
    }

    /// <summary>仅用于诊断：当前引用数与是否已创建设备。</summary>
    public static (int Refs, bool Created) Status
    {
        get { lock (Gate) return (_refs, _instance != null); }
    }
}
