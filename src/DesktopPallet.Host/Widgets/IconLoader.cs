using System.Diagnostics;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Native;

namespace DesktopPallet.Host.Widgets;

/// <summary>受限并发的 Shell 图像加载队列（不阻塞 UI 线程）。</summary>
internal sealed class IconLoader
{
    public readonly record struct Update(string Path, ShellImageKind Kind, IconBitmap? Bitmap, int ElapsedMs, int HResult = 0, string Flags = "");

    private sealed class Request
    {
        public string Path = "";
        public int Size;
        public ShellImageKind Kind;
        public bool CacheOnly;
        public Action<Update>? Done;
    }

    private readonly object _gate = new();
    private readonly Queue<Request> _pending = new();
    private int _active;
    private readonly int _maxConcurrency;

    public IconLoader(int maxConcurrency = 3)
    {
        _maxConcurrency = Math.Max(1, maxConcurrency);
    }

    public void Enqueue(string path, int size, ShellImageKind kind, bool cacheOnly, Action<Update> done)
    {
        lock (_gate)
        {
            _pending.Enqueue(new Request { Path = path, Size = size, Kind = kind, CacheOnly = cacheOnly, Done = done });
            if (_active < _maxConcurrency)
            {
                _active++;
                ThreadPool.QueueUserWorkItem(static state => ((IconLoader)state!).Worker(), this);
            }
        }
    }

    private void Worker()
    {
        // 工作线程需自行初始化 COM（MTA），否则 SHCreateItemFromParsingName 返回 CO_E_NOTINITIALIZED
        Win32.CoInitializeEx(IntPtr.Zero, 0x0);
        try
        {
            WorkerLoop();
        }
        finally
        {
            Win32.CoUninitialize();
        }
    }

    private void WorkerLoop()
    {
        while (true)
        {
            Request req;
            lock (_gate)
            {
                if (_pending.Count == 0)
                {
                    _active--;
                    return;
                }
                req = _pending.Dequeue();
            }

            var sw = Stopwatch.StartNew();
            IconBitmap? bitmap = null;
            int hresult = 0;
            string flagsText = "";
            try
            {
                // Shell 对尚未就绪的图标返回 E_PENDING(0x8000000A)：短暂退避后重试，不视为最终失败
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    var result = ShellBridge.GetShellImage(req.Path, req.Size, req.Kind, req.CacheOnly);
                    hresult = result.HResult;
                    flagsText = result.Flags;
                    if (result.Success && result.HBitmap != IntPtr.Zero)
                    {
                        try
                        {
                            bitmap = IconBitmap.FromHBitmap(result.HBitmap);
                        }
                        catch
                        {
                            bitmap = null;
                        }
                        Win32.DeleteObject(result.HBitmap);
                        if (bitmap != null) break;
                    }
                    if (hresult != unchecked((int)0x8000000A)) break;
                    Thread.Sleep(60 * (attempt + 1));
                }
            }
            catch
            {
                bitmap = null;
            }

            try
            {
                req.Done?.Invoke(new Update(req.Path, req.Kind, bitmap, (int)sw.Elapsed.TotalMilliseconds, hresult, flagsText));
            }
            catch
            {
                // UI 已销毁等场景忽略
            }
        }
    }
}
