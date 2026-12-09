using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using DesktopTwin.Services;
using WinRT;

namespace DesktopTwin.Interop;

/// <summary>
/// 用 Windows.Graphics.Capture 捕获一个顶层窗口的完整 DWM 合成画面。
///
/// 实测行为（Windows 11）：
/// - 只能直接捕获顶层窗口，子窗口的 CreateForWindow 返回 E_INVALIDARG；
/// - 窗口大于屏幕、部分在屏幕外、被其他窗口遮挡时，仍能拿到完整物理像素表面；
/// - 窗口最小化/隐藏后，新建 capture item 不可用；但如果在可见时已经建立
///   capture session，仍能继续取到帧；
/// - 截图按需建立，在隐藏前可预热，并优先复用已存在的会话。
/// - 开启本机图形加速时可释放可见窗口闲置的帧池，以免与交互画面争用 GPU。
/// </summary>
internal static class RdpWgcCapture
{
    private const int D3D11SdkVersion = 7;
    private const long VisibleIdleCaptureMilliseconds = 12_000;
    private const uint D3D11CreateDeviceBgraSupport = 0x20;
    private const int DriverTypeHardware = 1;
    private const int DriverTypeWarp = 5;
    private const int DxgiErrorDeviceRemoved = unchecked((int)0x887A0005);
    private const int DxgiErrorDeviceHung = unchecked((int)0x887A0006);
    private const int DxgiErrorDeviceReset = unchecked((int)0x887A0007);
    private static readonly Guid CaptureItemIid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly object DeviceSync = new();
    private static readonly object SessionSync = new();
    private static readonly Dictionary<IntPtr, CaptureSession> Sessions = new();
    private static IDirect3DDevice? _device;

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(
        IntPtr adapter,
        int driverType,
        IntPtr software,
        uint flags,
        IntPtr featureLevels,
        uint featureLevelsCount,
        uint sdkVersion,
        out IntPtr device,
        out int featureLevel,
        out IntPtr context);

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(
        IntPtr dxgiDevice,
        out IntPtr graphicsDevice);

    [ComImport]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        [PreserveSig]
        int CreateForWindow(IntPtr window, in Guid iid, out IntPtr item);

        [PreserveSig]
        int CreateForMonitor(IntPtr monitor, in Guid iid, out IntPtr item);
    }

    internal sealed record CaptureResult(
        bool Success,
        byte[]? PngBytes,
        int Width,
        int Height,
        bool UsedCachedFrame,
        string? Error);

    private sealed class CaptureSession : IDisposable
    {
        public Direct3D11CaptureFramePool Pool = null!;
        public GraphicsCaptureSession Session = null!;
        public GraphicsCaptureItem Item = null!;
        public byte[]? LastPng;
        public int LastWidth;
        public int LastHeight;
        public string? LastScaleKey;
        public Rectangle? ControlCrop;

        private int _references;
        private long _lastUsedAt = Environment.TickCount64;
        private int _retired;
        private int _disposed;

        public void AddReference()
        {
            Interlocked.Increment(ref _references);
        }

        public bool IsIdle => Volatile.Read(ref _references) == 0
            && Environment.TickCount64 - Volatile.Read(ref _lastUsedAt) >= VisibleIdleCaptureMilliseconds;

        public void Release()
        {
            Volatile.Write(ref _lastUsedAt, Environment.TickCount64);
            if (Interlocked.Decrement(ref _references) == 0
                && Volatile.Read(ref _retired) != 0)
            {
                DisposeCore();
            }
        }

        public void Dispose()
        {
            Retire();
        }

        public void Retire()
        {
            Interlocked.Exchange(ref _retired, 1);
            if (Volatile.Read(ref _references) == 0)
            {
                DisposeCore();
            }
        }

        private void DisposeCore()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Session.Dispose();
            Pool.Dispose();
        }
    }

    /// <summary>
    /// 在窗口可见时预热 capture session。失败只记录，不影响启动。
    /// </summary>
    public static void WarmUp(IntPtr topLevelWindow)
    {
        if (topLevelWindow == IntPtr.Zero
            || ChildSessionNativeMethods.IsMinimized(topLevelWindow)
            || !ChildSessionNativeMethods.IsVisibleWindow(topLevelWindow))
        {
            return;
        }

        try
        {
            _ = GetOrCreateSession(topLevelWindow);
        }
        catch (Exception exception)
        {
            AppLog.Warn("预热 Windows.Graphics.Capture 会话失败。", exception);
        }
    }

    internal static void RetireIdleCapture(IntPtr topLevelWindow)
    {
        CaptureSession expired;
        lock (SessionSync)
        {
            if (!Sessions.TryGetValue(topLevelWindow, out var current) || !current.IsIdle)
                return;

            Sessions.Remove(topLevelWindow);
            expired = current;
        }

        expired.Retire();
    }

    public static bool HasSession(IntPtr topLevelWindow)
    {
        lock (SessionSync)
        {
            return Sessions.ContainsKey(topLevelWindow);
        }
    }

    public static void SetControlCrop(IntPtr topLevelWindow, Rectangle crop)
    {
        lock (SessionSync)
        {
            if (Sessions.TryGetValue(topLevelWindow, out var session))
            {
                session.ControlCrop = crop;
            }
        }
    }

    public static Rectangle? GetControlCrop(IntPtr topLevelWindow)
    {
        lock (SessionSync)
        {
            return Sessions.TryGetValue(topLevelWindow, out var session)
                ? session.ControlCrop
                : null;
        }
    }

    public static void Reset(IntPtr topLevelWindow)
    {
        lock (SessionSync)
        {
            if (Sessions.Remove(topLevelWindow, out var session))
            {
                session.Retire();
            }
        }
    }

    public static void ResetAll()
    {
        lock (SessionSync)
        {
            foreach (var session in Sessions.Values)
            {
                session.Retire();
            }

            Sessions.Clear();
        }
    }

    public static async Task<CaptureResult> CaptureAsync(
        IntPtr topLevelWindow,
        Rectangle? crop,
        string? scaleKey,
        CancellationToken cancellationToken)
    {
        if (topLevelWindow == IntPtr.Zero)
        {
            return new CaptureResult(false, null, 0, 0, false, "窗口句柄不可用。");
        }

        CaptureSession? session = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            session = AcquireSession(topLevelWindow);
            var wait = await WaitForFrameAsync(session, cancellationToken)
                .ConfigureAwait(false);
            var frame = wait.Frame;
            var usedCached = wait.FromQueuedFrame;
            if (frame is null
                && !ChildSessionNativeMethods.IsMinimized(topLevelWindow)
                && ChildSessionNativeMethods.IsVisibleWindow(topLevelWindow))
            {
                // 预热过早或窗口重建后旧会话可能不再产帧；可见时重建一次。
                session.Release();
                session = null;
                Reset(topLevelWindow);
                cancellationToken.ThrowIfCancellationRequested();
                session = AcquireSession(topLevelWindow);
                wait = await WaitForFrameAsync(session, cancellationToken)
                    .ConfigureAwait(false);
                frame = wait.Frame;
                usedCached = wait.FromQueuedFrame;
            }

            byte[] fullPng;
            int fullWidth;
            int fullHeight;
            if (frame is not null)
            {
                using (frame)
                using (var bitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface))
                using (var stream = new InMemoryRandomAccessStream())
                {
                    // WGC 的 pool surface 可能比当前内容大（窗口刚缩小）。
                    // 只编码 ContentSize，避免把未定义的旧像素一起返回。
                    var contentWidth = (int)frame.ContentSize.Width;
                    var contentHeight = (int)frame.ContentSize.Height;
                    if (contentWidth <= 0 || contentHeight <= 0)
                    {
                        contentWidth = bitmap.PixelWidth;
                        contentHeight = bitmap.PixelHeight;
                    }

                    if (contentWidth > bitmap.PixelWidth || contentHeight > bitmap.PixelHeight)
                    {
                        // 内容比 pool 还大：窗口在会话建立后变大了。淘汰当前
                        // 帧池（引用计数会延迟释放），下一次调用按新尺寸重建。
                        Reset(topLevelWindow);
                        return new CaptureResult(
                            false,
                            null,
                            0,
                            0,
                            false,
                            "窗口内容尺寸已变化，请重试截图。");
                    }

                    var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
                    encoder.SetSoftwareBitmap(bitmap);
                    if (contentWidth != bitmap.PixelWidth || contentHeight != bitmap.PixelHeight)
                    {
                        encoder.BitmapTransform.Bounds = new BitmapBounds
                        {
                            X = 0,
                            Y = 0,
                            Width = (uint)contentWidth,
                            Height = (uint)contentHeight
                        };
                    }

                    await encoder.FlushAsync();
                    stream.Seek(0);

                    fullPng = new byte[stream.Size];
                    using (var reader = new DataReader(stream.GetInputStreamAt(0)))
                    {
                        await reader.LoadAsync((uint)stream.Size);
                        reader.ReadBytes(fullPng);
                    }

                    fullWidth = contentWidth;
                    fullHeight = contentHeight;
                }

                session.LastPng = fullPng;
                session.LastWidth = fullWidth;
                session.LastHeight = fullHeight;
                session.LastScaleKey = scaleKey;
            }
            else
            {
                if (session.LastPng is null
                    || !string.Equals(
                        session.LastScaleKey,
                        scaleKey,
                        StringComparison.Ordinal))
                {
                    return new CaptureResult(
                        false,
                        null,
                        0,
                        0,
                        false,
                        "窗口可用帧的缩放状态已变化，不能沿用旧坐标，请重试截图。");
                }

                fullPng = session.LastPng;
                fullWidth = session.LastWidth;
                fullHeight = session.LastHeight;
                usedCached = true;
            }

            if (crop is not { } region)
            {
                return new CaptureResult(true, fullPng, fullWidth, fullHeight, usedCached, null);
            }

            var cropped = CropPng(fullPng, region);
            return cropped is null
                ? new CaptureResult(false, null, 0, 0, usedCached, "裁剪区域超出窗口画面。")
                : new CaptureResult(true, cropped, region.Width, region.Height, usedCached, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (IsDeviceLost(exception))
            {
                // 驱动重置/GPU 移除后旧设备和依赖它的 pool 都不能再用；
                // 清掉后下一次调用会重新创建 D3D 设备。
                ResetAll();
                ResetDevice();
            }

            AppLog.Warn("Windows.Graphics.Capture 截图失败。", exception);
            return new CaptureResult(false, null, 0, 0, false, exception.Message);
        }
        finally
        {
            session?.Release();
        }
    }

    private static CaptureSession AcquireSession(IntPtr topLevelWindow)
    {
        lock (SessionSync)
        {
            var session = GetOrCreateSession(topLevelWindow);
            session.AddReference();
            return session;
        }
    }

    private static async Task<(Direct3D11CaptureFrame? Frame, bool FromQueuedFrame)>
        WaitForFrameAsync(
            CaptureSession session,
            CancellationToken cancellationToken)
    {
        Direct3D11CaptureFrame? latestQueued = null;
        Direct3D11CaptureFrame? queued;
        while ((queued = session.Pool.TryGetNextFrame()) is not null)
        {
            latestQueued?.Dispose();
            latestQueued = queued;
        }

        if (latestQueued is not null)
        {
            try
            {
                // 队列里可能积压旧帧；先短暂等待新帧，等不到才把最新队列帧
                // 作为缓存帧返回，避免客户端拿到操作前的最旧画面。
                var fresh = await WaitForNextFrameAsync(
                        session,
                        250,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (fresh is not null)
                {
                    latestQueued.Dispose();
                    return (fresh, false);
                }

                return (latestQueued, true);
            }
            catch
            {
                latestQueued.Dispose();
                throw;
            }
        }

        var next = await WaitForNextFrameAsync(session, 3000, cancellationToken)
            .ConfigureAwait(false);
        return (next, false);
    }

    private static async Task<Direct3D11CaptureFrame?> WaitForNextFrameAsync(
        CaptureSession session,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<Direct3D11CaptureFrame>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        void OnFrame(Direct3D11CaptureFramePool sender, object args)
        {
            var next = sender.TryGetNextFrame();
            if (next is not null && !completion.TrySetResult(next))
            {
                // 超时/取消后交接已关闭，这一帧没有调用方接收。
                next.Dispose();
            }
        }

        session.Pool.FrameArrived += OnFrame;
        Direct3D11CaptureFrame? result = null;
        try
        {
            var completed = await Task.WhenAny(
                completion.Task,
                Task.Delay(timeoutMilliseconds, cancellationToken)).ConfigureAwait(false);
            if (completed == completion.Task)
            {
                result = await completion.Task.ConfigureAwait(false);
            }
            else
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            session.Pool.FrameArrived -= OnFrame;

            if (result is null)
            {
                // 先关闭交接：已拿帧但尚未 TrySetResult 的回调会失败并自行释放；
                // 已经在任务里的帧则由下面释放。
                completion.TrySetCanceled();
                if (completion.Task.IsCompletedSuccessfully)
                {
                    completion.Task.Result.Dispose();
                }
            }
        }

        return result;
    }

    private static CaptureSession GetOrCreateSession(IntPtr topLevelWindow)
    {
        lock (SessionSync)
        {
            if (Sessions.TryGetValue(topLevelWindow, out var existing))
            {
                // 窗口尺寸变化后旧 frame pool 的尺寸不再匹配；只在窗口
                // 可见时重建，最小化/隐藏时继续复用已有会话。
                if (!ChildSessionNativeMethods.IsMinimized(topLevelWindow)
                    && ChildSessionNativeMethods.IsVisibleWindow(topLevelWindow)
                    && ChildSessionNativeMethods.TryGetWindowRect(
                        topLevelWindow,
                        out _,
                        out _,
                        out var width,
                        out var height)
                    && (Math.Abs(existing.Item.Size.Width - width) > 2
                        || Math.Abs(existing.Item.Size.Height - height) > 2))
                {
                    existing.Retire();
                    Sessions.Remove(topLevelWindow);
                }
                else
                {
                    return existing;
                }
            }

            var device = GetDevice();
            var item = CreateItem(topLevelWindow);
            if (item.Size.Width <= 0 || item.Size.Height <= 0)
            {
                throw new InvalidOperationException(
                    "窗口处于隐藏或最小化状态，没有可捕获的尺寸。");
            }

            var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                device,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                2,
                item.Size);
            var capture = pool.CreateCaptureSession(item);
            capture.StartCapture();
            var session = new CaptureSession
            {
                Pool = pool,
                Session = capture,
                Item = item
            };
            Sessions[topLevelWindow] = session;
            return session;
        }
    }

    private static byte[]? CropPng(byte[] png, Rectangle region)
    {
        using var input = new MemoryStream(png);
        using var source = new Bitmap(input);
        if (region.X < 0
            || region.Y < 0
            || region.Width <= 0
            || region.Height <= 0
            || region.Right > source.Width
            || region.Bottom > source.Height)
        {
            return null;
        }

        using var cropped = source.Clone(region, PixelFormat.Format32bppArgb);
        using var output = new MemoryStream();
        cropped.Save(output, ImageFormat.Png);
        return output.ToArray();
    }

    private static bool IsDeviceLost(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current.HResult == DxgiErrorDeviceRemoved
                || current.HResult == DxgiErrorDeviceHung
                || current.HResult == DxgiErrorDeviceReset)
            {
                return true;
            }
        }

        return false;
    }

    private static void ResetDevice()
    {
        lock (DeviceSync)
        {
            _device = null;
        }
    }

    private static IDirect3DDevice GetDevice()
    {
        lock (DeviceSync)
        {
            if (_device is not null)
            {
                return _device;
            }

            var hr = D3D11CreateDevice(
                IntPtr.Zero,
                DriverTypeHardware,
                IntPtr.Zero,
                D3D11CreateDeviceBgraSupport,
                IntPtr.Zero,
                0,
                D3D11SdkVersion,
                out var d3dDevice,
                out _,
                out var context);
            if (hr != 0 || d3dDevice == IntPtr.Zero)
            {
                // RDP/虚拟机里可能没有可用的硬件 D3D 设备，WARP 仍可用于 WGC。
                hr = D3D11CreateDevice(
                    IntPtr.Zero,
                    DriverTypeWarp,
                    IntPtr.Zero,
                    D3D11CreateDeviceBgraSupport,
                    IntPtr.Zero,
                    0,
                    D3D11SdkVersion,
                    out d3dDevice,
                    out _,
                    out context);
            }

            if (hr != 0 || d3dDevice == IntPtr.Zero)
            {
                throw new InvalidOperationException(
                    "D3D11CreateDevice 失败：0x" + hr.ToString("X8"));
            }

            var dxgiIid = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
            var dxgiPtr = IntPtr.Zero;
            try
            {
                var qi = Marshal.QueryInterface(d3dDevice, in dxgiIid, out dxgiPtr);
                if (qi != 0)
                {
                    throw new InvalidOperationException(
                        "查询 IDXGIDevice 失败：0x" + qi.ToString("X8"));
                }

                var createHr = CreateDirect3D11DeviceFromDXGIDevice(dxgiPtr, out var graphicsDevice);
                if (createHr != 0 || graphicsDevice == IntPtr.Zero)
                {
                    throw new InvalidOperationException(
                        "创建 Direct3D11 设备失败：0x" + createHr.ToString("X8"));
                }

                try
                {
                    _device = MarshalInterface<IDirect3DDevice>.FromAbi(graphicsDevice);
                    return _device;
                }
                finally
                {
                    Marshal.Release(graphicsDevice);
                }
            }
            finally
            {
                if (dxgiPtr != IntPtr.Zero)
                {
                    Marshal.Release(dxgiPtr);
                }

                if (context != IntPtr.Zero)
                {
                    Marshal.Release(context);
                }

                if (d3dDevice != IntPtr.Zero)
                {
                    Marshal.Release(d3dDevice);
                }
            }
        }
    }

    private static GraphicsCaptureItem CreateItem(IntPtr window)
    {
        var factory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem");
        var factoryPtr = factory.ThisPtr;
        var interopIid = typeof(IGraphicsCaptureItemInterop).GUID;
        var qi = Marshal.QueryInterface(factoryPtr, in interopIid, out var interopPtr);
        if (qi != 0)
        {
            throw new InvalidOperationException(
                "查询 IGraphicsCaptureItemInterop 失败：0x" + qi.ToString("X8"));
        }

        IntPtr itemPtr;
        try
        {
            var interop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(interopPtr);
            var hr = interop.CreateForWindow(window, in CaptureItemIid, out itemPtr);
            if (hr != 0)
            {
                throw new InvalidOperationException(
                    "CreateForWindow 失败：0x" + hr.ToString("X8"));
            }
        }
        finally
        {
            Marshal.Release(interopPtr);
        }

        try
        {
            return MarshalInterface<GraphicsCaptureItem>.FromAbi(itemPtr);
        }
        finally
        {
            Marshal.Release(itemPtr);
        }
    }
}
