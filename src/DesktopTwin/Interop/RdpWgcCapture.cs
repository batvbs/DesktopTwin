using System;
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
/// - 只能捕获顶层窗口，子窗口的 CreateForWindow 返回 E_INVALIDARG；
/// - 窗口大于屏幕、部分在屏幕外时，仍能拿到完整物理像素表面；
/// - 最小化时 capture item 会退化成最小化尺寸，且没有帧；
/// - 隐藏时 CreateForWindow 直接失败。
/// 因此隐藏/最小化必须由调用方先临时显示/还原。
/// </summary>
internal static class RdpWgcCapture
{
    private const int D3D11SdkVersion = 7;
    private const uint D3D11CreateDeviceBgraSupport = 0x20;
    private const int DriverTypeHardware = 1;
    private const int DriverTypeWarp = 5;
    private static readonly Guid CaptureItemIid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly object DeviceSync = new();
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
        string? Error);

    public static async Task<CaptureResult> CaptureAsync(
        IntPtr topLevelWindow,
        Rectangle? crop,
        CancellationToken cancellationToken)
    {
        if (topLevelWindow == IntPtr.Zero)
        {
            return new CaptureResult(false, null, 0, 0, "窗口句柄不可用。");
        }

        try
        {
            var device = GetDevice();
            var item = CreateItem(topLevelWindow);
            if (item.Size.Width <= 0 || item.Size.Height <= 0)
            {
                return new CaptureResult(
                    false,
                    null,
                    0,
                    0,
                    "窗口处于隐藏或最小化状态，没有可捕获的尺寸。");
            }

            using var framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                device,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                2,
                item.Size);
            using var session = framePool.CreateCaptureSession(item);
            var completion = new TaskCompletionSource<Direct3D11CaptureFrame>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            framePool.FrameArrived += (sender, _) =>
            {
                var next = sender.TryGetNextFrame();
                if (next is not null)
                {
                    completion.TrySetResult(next);
                }
            };
            session.StartCapture();

            Direct3D11CaptureFrame? frame = null;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                var completed = await Task.WhenAny(
                    completion.Task,
                    Task.Delay(Timeout.InfiniteTimeSpan, timeout.Token)).ConfigureAwait(false);
                if (completed == completion.Task)
                {
                    frame = await completion.Task.ConfigureAwait(false);
                }
            }

            if (frame is null)
            {
                return new CaptureResult(
                    false,
                    null,
                    0,
                    0,
                    "窗口没有产生可捕获的帧；窗口可能已最小化、隐藏或没有渲染。");
            }

            using (frame)
            using (var bitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface))
            using (var stream = new InMemoryRandomAccessStream())
            {
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
                encoder.SetSoftwareBitmap(bitmap);
                await encoder.FlushAsync();
                stream.Seek(0);

                var bytes = new byte[stream.Size];
                using (var reader = new DataReader(stream.GetInputStreamAt(0)))
                {
                    await reader.LoadAsync((uint)stream.Size);
                    reader.ReadBytes(bytes);
                }

                if (crop is not { } region)
                {
                    return new CaptureResult(true, bytes, bitmap.PixelWidth, bitmap.PixelHeight, null);
                }

                var cropped = CropPng(bytes, region);
                return cropped is null
                    ? new CaptureResult(false, null, 0, 0, "裁剪区域超出窗口画面。")
                    : new CaptureResult(true, cropped, region.Width, region.Height, null);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            AppLog.Warn("Windows.Graphics.Capture 截图失败。", exception);
            return new CaptureResult(false, null, 0, 0, exception.Message);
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
