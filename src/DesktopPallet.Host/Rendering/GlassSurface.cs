using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DirectComposition;
using Vortice.DXGI;
using Vortice.Mathematics;
using AlphaMode = Vortice.DCommon.AlphaMode;
using DxgiAlphaMode = Vortice.DXGI.AlphaMode;

namespace DesktopPallet.Host.Rendering;

/// <summary>
/// 窗口级「玻璃绘制表面」：托盘与所有对话框共用的单一绘制引擎。
///
/// 统一前：托盘用 RenderDevicePool + ID2D1DeviceContext + DirectComposition 合成交换链
/// （LiquidGlass.DrawPanel，含噪点/棱镜描边/rimlight），三个对话框各自建
/// ID2D1HwndRenderTarget + IDWriteFactory（LiquidGlass.DrawGlassPanel 简化玻璃，无噪点）。
/// 统一后：四方都经由本类取得同一个进程级设备池、同一 ID2D1DeviceContext 渲染路径、
/// 同一预乘 alpha 合成交换链与同一噪点贴图，背景面板统一由 LiquidGlass.DrawPanel 绘制。
///
/// 重量级设备由 RenderDevicePool 引用计数共享；本类只持有窗口级资源
/// （composition target / visual / swapchain / target bitmap / noise bitmap / DC）。
/// </summary>
internal sealed class GlassSurface : IDisposable
{
    private readonly IntPtr _hwnd;
    private IDCompositionTarget _dcompTarget = null!;
    private IDCompositionVisual _visual = null!;
    private IDXGISwapChain1? _swapChain;
    private ID2D1Bitmap1? _targetBitmap;
    private ID2D1Bitmap1? _noiseBitmap;
    private bool _disposed;

    public RenderDevicePool Pool { get; }
    /// <summary>物理像素坐标的 D2D 设备上下文（DPI 固定 96）。</summary>
    public ID2D1DeviceContext Dc { get; }
    /// <summary>LiquidGlass.DrawPanel 使用的磨砂噪点贴图（共享池级视觉资源，逐窗口持有）。</summary>
    public ID2D1Bitmap1? Noise => _noiseBitmap;
    public int Width { get; private set; }
    public int Height { get; private set; }
    public string InitInfo { get; }

    public GlassSurface(IntPtr hwnd, int width, int height)
    {
        _hwnd = hwnd;
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);

        Pool = RenderDevicePool.Acquire();
        try
        {
            // topmost=true：玻璃层位于窗口内容之上。全部窗口（托盘 / 对话弹窗）均为纯自绘，
            // 不使用原生子窗口；在 WS_EX_NOREDIRECTIONBITMAP 下 GDI 子窗口无法与 DComp 合成共存
            // （曾导致原生 EDIT / LISTBOX / BUTTON 区域透出桌面壁纸），因此输入框与列表也由 D2D 自绘。
            Pool.DcompDevice.CreateTargetForHwnd(_hwnd, true, out _dcompTarget);
            _visual = Pool.DcompDevice.CreateVisual();
            _dcompTarget.SetRoot(_visual);

            Dc = Pool.D2DDevice.CreateDeviceContext(DeviceContextOptions.None);
            Dc.SetDpi(96f, 96f); // 物理像素坐标

            InitInfo = $"d3d={Pool.Driver}; swapchain=composition(premultiplied); d2d=dpi96; shared-devices";
            CreateSwapChain(Width, Height);
            EnsureNoise();
        }
        catch
        {
            // 构造失败时不泄漏共享池引用，避免设备永不释放。
            Pool.Release();
            throw;
        }
    }

    private void CreateSwapChain(int width, int height)
    {
        using var factory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(false);
        var desc = new SwapChainDescription1(
            (uint)Math.Max(1, width), (uint)Math.Max(1, height),
            Format.B8G8R8A8_UNorm,
            false,
            Usage.RenderTargetOutput,
            2,
            Scaling.Stretch,
            SwapEffect.FlipSequential,
            DxgiAlphaMode.Premultiplied);
        _swapChain = factory.CreateSwapChainForComposition(Pool.Device, desc);
        _visual.SetContent(_swapChain).CheckError();
        Pool.DcompDevice.Commit().CheckError();
        CreateTargetBitmap();
    }

    private void CreateTargetBitmap()
    {
        _targetBitmap?.Dispose();
        using var backBuffer = _swapChain!.GetBuffer<IDXGISurface>(0);
        var props = new BitmapProperties1(
            new PixelFormat(Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied),
            96f, 96f,
            BitmapOptions.Target | BitmapOptions.CannotDraw);
        _targetBitmap = Dc.CreateBitmapFromDxgiSurface(backBuffer, props);
        Dc.Target = _targetBitmap;
    }

    /// <summary>64×64 预乘 alpha 亮噪点，供 LiquidGlass.DrawPanel 平铺磨砂颗粒。</summary>
    private void EnsureNoise()
    {
        if (_noiseBitmap != null) return;
        try
        {
            const int n = 64;
            var px = new byte[n * n * 4];
            uint state = 0x9E3779B9u;
            for (int i = 0; i < n * n; i++)
            {
                state ^= state << 13;
                state ^= state >> 17;
                state ^= state << 5;
                byte a = (byte)((state >> 3) & 0x1F);
                px[i * 4] = a;
                px[i * 4 + 1] = a;
                px[i * 4 + 2] = a;
                px[i * 4 + 3] = a;
            }
            var props = new BitmapProperties1(new PixelFormat(Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied), 96f, 96f, BitmapOptions.None);
            unsafe
            {
                fixed (byte* p = px)
                {
                    _noiseBitmap = Dc.CreateBitmap(new SizeI(n, n), (IntPtr)p, (uint)(n * 4), props);
                }
            }
        }
        catch
        {
            _noiseBitmap = null;
        }
    }

    /// <summary>开始一帧：清空为完全透明（窗口其余像素由 DWM 合成）。</summary>
    public void BeginFrame()
    {
        Dc.BeginDraw();
        Dc.Clear(new Color4(0, 0, 0, 0));
    }

    /// <summary>结束一帧并提交合成交换链。</summary>
    /// <remarks>
    /// 固定 Present(1)：把本帧排到下一个 VSync 与 DWM 合成周期。
    /// 缩放路径会把 SetWindowPos 排在 Present 之后、再 DwmFlush 等待同批落地，
    /// 使「窗口矩形变化」与「画布内容变化」进入同一个合成批次。
    /// Present(0) 会绕过 VSync 抢跑，反而让画布先于窗口矩形生效，制造错位帧。
    /// </remarks>
    public void EndFrame()
    {
        Dc.EndDraw();
        _swapChain?.Present(1, PresentFlags.None);
    }

    /// <summary>
    /// 保证合成画布不小于指定尺寸：画布预留成长空间，窗口拖动缩放时无需每个网格步都重建交换链。
    /// 仅在需要扩张时重建；返回是否重建（重建后调用方需立即补一帧，避免空白帧闪烁）。
    /// </summary>
    public bool EnsureCanvas(int minWidth, int minHeight)
    {
        minWidth = Math.Max(1, minWidth);
        minHeight = Math.Max(1, minHeight);
        if (_swapChain != null && Width >= minWidth && Height >= minHeight) return false;
        int width = Math.Max(minWidth, Width);
        int height = Math.Max(minHeight, Height);
        Width = width;
        Height = height;
        try
        {
            _targetBitmap?.Dispose();
            _targetBitmap = null;
            _swapChain!.ResizeBuffers(2, (uint)width, (uint)height, Format.B8G8R8A8_UNorm, SwapChainFlags.None).CheckError();
            CreateTargetBitmap();
        }
        catch
        {
            try
            {
                _targetBitmap?.Dispose();
                _targetBitmap = null;
                _swapChain?.Dispose();
                _swapChain = null;
                CreateSwapChain(width, height);
            }
            catch
            {
                // 保留旧链；下一帧尝试恢复
            }
        }
        return true;
    }

    /// <summary>窗口尺寸变化时对齐画布（不缩小画布，避免反复重建）。</summary>
    public void Resize(int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        EnsureCanvas(width, height);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _noiseBitmap?.Dispose();
        _noiseBitmap = null;
        _targetBitmap?.Dispose();
        _swapChain?.Dispose();
        _visual?.Dispose();
        _dcompTarget?.Dispose();
        Dc?.Dispose();
        Pool.Release();
    }
}
