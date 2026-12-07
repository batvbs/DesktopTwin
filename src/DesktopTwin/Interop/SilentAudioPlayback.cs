using System;
using System.Runtime.InteropServices;
using DesktopTwin.Services;

namespace DesktopTwin.Interop;

/// <summary>
/// 用 WASAPI 播放一小段全零渲染流，让当前进程在音频端点中建立会话。
/// 只用于“还没有发过声音”时刷新会话，不会产生可听声音。
/// </summary>
internal static class SilentAudioPlayback
{
    private const int Render = 0;
    private const int ConsoleRole = 0;
    private const int ClsCtxAll = 23;
    private const int ShareModeShared = 0;
    private const long BufferDuration = 10_000_000; // 1 秒

    private static readonly Guid AudioClientId =
        new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid RenderClientId =
        new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");

    internal static SilentStream? Start()
    {
        try
        {
            object enumeratorObject = new MmDeviceEnumeratorComObject();
            var enumerator = (ISilentDeviceEnumerator)enumeratorObject;
            ISilentDevice? device = null;
            var endpointResult = 0;
            foreach (var role in new[] { ConsoleRole, 1 })
            {
                endpointResult = enumerator.GetDefaultAudioEndpoint(Render, role, out device);
                if (endpointResult == 0 && device is not null)
                {
                    break;
                }
            }

            if (endpointResult != 0 || device is null)
            {
                AppLog.Warn($"无声会话：获取默认渲染端点失败 0x{endpointResult:X8}。");
                return null;
            }

            try
            {
                var interfaceId = AudioClientId;
                var activateResult = device.Activate(
                    ref interfaceId,
                    ClsCtxAll,
                    IntPtr.Zero,
                    out var clientObject);
                if (activateResult != 0 || clientObject is not IAudioClient client)
                {
                    AppLog.Warn($"无声会话：激活 IAudioClient 失败 0x{activateResult:X8}。");
                    return null;
                }

                var stream = new SilentStream(clientObject);
                if (!stream.Start())
                {
                    stream.Dispose();
                    return null;
                }

                return stream;
            }
            finally
            {
                Release(device);
            }
        }
        catch (Exception error) when (error is COMException
                                          or InvalidCastException
                                          or UnauthorizedAccessException)
        {
            AppLog.Warn("建立无声 WASAPI 会话失败。", error);
            return null;
        }
    }

    internal sealed class SilentStream : IDisposable
    {
        private readonly IAudioClient _client;
        private IAudioRenderClient? _render;
        private bool _started;

        internal SilentStream(object clientObject)
        {
            _client = (IAudioClient)clientObject;
        }

        internal bool Start()
        {
            IntPtr format = IntPtr.Zero;
            try
            {
                var formatResult = _client.GetMixFormat(out format);
                if (formatResult != 0 || format == IntPtr.Zero)
                {
                    AppLog.Warn($"无声会话：GetMixFormat 失败 0x{formatResult:X8}。");
                    return false;
                }

                var waveFormat = Marshal.PtrToStructure<WaveFormatEx>(format);
                if (waveFormat.nBlockAlign == 0)
                {
                    AppLog.Warn("无声会话：混音格式 blockAlign 为 0。");
                    return false;
                }

                var initializeResult = _client.Initialize(
                    ShareModeShared,
                    0,
                    BufferDuration,
                    0,
                    format,
                    IntPtr.Zero);
                if (initializeResult != 0)
                {
                    AppLog.Warn($"无声会话：Initialize 失败 0x{initializeResult:X8}。");
                    return false;
                }

                var sizeResult = _client.GetBufferSize(out var frames);
                if (sizeResult != 0 || frames == 0)
                {
                    AppLog.Warn($"无声会话：GetBufferSize 失败 0x{sizeResult:X8}，frames={frames}。");
                    return false;
                }

                var renderId = RenderClientId;
                var serviceResult = _client.GetService(ref renderId, out var renderObject);
                if (serviceResult != 0 || renderObject is not IAudioRenderClient render)
                {
                    AppLog.Warn($"无声会话：获取 IAudioRenderClient 失败 0x{serviceResult:X8}。");
                    return false;
                }

                _render = render;
                var bufferResult = _render.GetBuffer(frames, out var buffer);
                if (bufferResult != 0 || buffer == IntPtr.Zero)
                {
                    AppLog.Warn($"无声会话：GetBuffer 失败 0x{bufferResult:X8}。");
                    return false;
                }

                // GetBuffer 返回的缓冲区可能含有上一帧数据；全部清零，
                // 保证这是一段真正无声的渲染流。
                var silence = new byte[checked((int)(frames * waveFormat.nBlockAlign))];
                Marshal.Copy(silence, 0, buffer, silence.Length);

                var releaseResult = _render.ReleaseBuffer(frames, 0);
                if (releaseResult != 0)
                {
                    AppLog.Warn($"无声会话：ReleaseBuffer 失败 0x{releaseResult:X8}。");
                    return false;
                }

                var startResult = _client.Start();
                if (startResult != 0)
                {
                    AppLog.Warn($"无声会话：Start 失败 0x{startResult:X8}。");
                    return false;
                }

                _started = true;
                return true;
            }
            finally
            {
                if (format != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(format);
                }
            }
        }

        public void Dispose()
        {
            if (_started)
            {
                _ = _client.Stop();
                _started = false;
            }

            if (_render is not null)
            {
                Release(_render);
                _render = null;
            }

            Release(_client);
        }
    }

    private static void Release(object value)
    {
        if (Marshal.IsComObject(value))
        {
            _ = Marshal.ReleaseComObject(value);
        }
    }

    [ComImport]
    [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private sealed class MmDeviceEnumeratorComObject
    {
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISilentDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out ISilentDevice? endpoint);

        [PreserveSig]
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out ISilentDevice? device);

        [PreserveSig]
        int RegisterEndpointNotificationCallback(IntPtr client);

        [PreserveSig]
        int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISilentDevice
    {
        [PreserveSig]
        int Activate(
            ref Guid interfaceId,
            int classContext,
            IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object? interfacePointer);

        [PreserveSig]
        int OpenPropertyStore(int access, out IntPtr properties);

        [PreserveSig]
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string? id);

        [PreserveSig]
        int GetState(out int state);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig]
        int Initialize(
            int shareMode,
            int streamFlags,
            long bufferDuration,
            long periodicity,
            IntPtr format,
            IntPtr audioSessionGuid);

        [PreserveSig]
        int GetBufferSize(out uint frames);

        [PreserveSig]
        int GetStreamLatency(out long latency);

        [PreserveSig]
        int GetCurrentPadding(out uint padding);

        [PreserveSig]
        int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);

        [PreserveSig]
        int GetMixFormat(out IntPtr format);

        [PreserveSig]
        int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);

        [PreserveSig]
        int Start();

        [PreserveSig]
        int Stop();

        [PreserveSig]
        int Reset();

        [PreserveSig]
        int SetEventHandle(IntPtr eventHandle);

        [PreserveSig]
        int GetService(
            ref Guid interfaceId,
            [MarshalAs(UnmanagedType.IUnknown)] out object? service);
    }

    [ComImport]
    [Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioRenderClient
    {
        [PreserveSig]
        int GetBuffer(uint framesRequested, out IntPtr buffer);

        [PreserveSig]
        int ReleaseBuffer(uint framesWritten, uint flags);
    }
}
