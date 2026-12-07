using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using DesktopTwin.Services;

namespace DesktopTwin.Interop;

/// <summary>
/// 通过 WASAPI 静音/恢复当前进程（DesktopTwin）的音频会话。
/// 用于已连接状态下切换静音时避免重连。
/// </summary>
internal static class AudioSessionMute
{
    private const int Render = 0;
    private const int ConsoleRole = 0;
    private const int MultimediaRole = 1;
    private const int DeviceStateActive = 1;
    private const int ClsCtxAll = 23;

    internal static bool TrySetMuteForCurrentProcess(bool muted)
    {
        var processId = (uint)Environment.ProcessId;
        var seenSessions = 0;
        var processSessions = 0;
        var appliedSessions = 0;
        var sessionProcessIds = new List<uint>();
        var scanFailed = false;
        object? enumeratorObject = null;

        try
        {
            enumeratorObject = new MmDeviceEnumeratorComObject();
            var enumerator = (IMMDeviceEnumerator)enumeratorObject;
            var devices = new List<IMMDevice>();
            try
            {

            // 默认端点通常就是 RDP 声音的输出端点，优先用它，
            // 避免部分 Server 版本上 IMMDeviceCollection 封送失败。
            foreach (var role in new[] { ConsoleRole, MultimediaRole })
            {
                if (enumerator.GetDefaultAudioEndpoint(Render, role, out var device) != 0
                    || device is null)
                {
                    continue;
                }

                devices.Add(device);
            }

            // 再枚举所有活动端点，覆盖声音被路由到非默认设备的情况。
            // 任一端点/会话无法检查时标记扫描失败，调用方会回退到重连。
            try
            {
                var enumResult = enumerator.EnumAudioEndpoints(
                    Render,
                    DeviceStateActive,
                    out var collection);
                if (enumResult == 0 && collection is not null)
                {
                    try
                    {
                        if (collection.GetCount(out var count) != 0)
                        {
                            scanFailed = true;
                        }
                        else
                        {
                            for (var index = 0; index < count; index++)
                            {
                                if (collection.Item(index, out var device) == 0 && device is not null)
                                {
                                    devices.Add(device);
                                }
                                else
                                {
                                    scanFailed = true;
                                }
                            }
                        }
                    }
                    finally
                    {
                        Release(collection);
                    }
                }
                else
                {
                    scanFailed = true;
                }
            }
            catch (InvalidCastException error)
            {
                scanFailed = true;
                AppLog.Warn("枚举 WASAPI 端点失败，改用默认端点。", error);
            }

            foreach (var device in devices)
            {
                var result = MuteDevice(device, processId, muted);
                seenSessions += result.Seen;
                processSessions += result.Process;
                appliedSessions += result.Applied;
                sessionProcessIds.AddRange(result.ProcessIds);
                scanFailed |= result.Failed;
            }
            }
            finally
            {
                // 采集到一半或扫描中途抛异常时也要释放已取得的端点；
                // 同一 COM 对象可能被多个查询返回，只释放一次。
                var released = new HashSet<IMMDevice>(ReferenceEqualityComparer.Instance);
                foreach (var device in devices)
                {
                    if (released.Add(device))
                    {
                        Release(device);
                    }
                }
            }
        }
        catch (Exception error) when (error is COMException
                                          or InvalidCastException
                                          or UnauthorizedAccessException)
        {
            AppLog.Warn("WASAPI 静音音频会话失败。", error);
            return false;
        }
        finally
        {
            if (enumeratorObject is not null)
            {
                Release(enumeratorObject);
            }
        }

        AppLog.Info(
            $"WASAPI 音频会话静音：muted={muted}，会话 {seenSessions}，"
            + $"本进程会话 {processSessions}，成功 {appliedSessions}，"
            + $"扫描失败={scanFailed}，会话进程 [{string.Join(", ", sessionProcessIds)}]。");
        // 只有完整扫描了所有端点、且所有命中的同进程会话都达到目标状态
        // 才算立即生效；否则调用方应回退到重连。
        return !scanFailed && processSessions > 0 && appliedSessions == processSessions;
    }

    private static MuteResult MuteDevice(IMMDevice device, uint processId, bool muted)
    {
        var managerId = typeof(IAudioSessionManager2).GUID;
        if (device.Activate(
                ref managerId,
                ClsCtxAll,
                IntPtr.Zero,
                out var managerObject) != 0
            || managerObject is not IAudioSessionManager2 manager)
        {
            return new MuteResult { Failed = true };
        }

        try
        {
            if (manager.GetSessionEnumerator(out var sessions) != 0 || sessions is null)
            {
                return new MuteResult { Failed = true };
            }

            try
            {
                if (sessions.GetCount(out var count) != 0)
                {
                    return new MuteResult { Failed = true };
                }

                var result = new MuteResult();
                for (var index = 0; index < count; index++)
                {
                    if (sessions.GetSession(index, out var control) != 0 || control is null)
                    {
                        result.Failed = true;
                        continue;
                    }

                    try
                    {
                        result.Seen++;
                        if (control is not IAudioSessionControl2 control2)
                        {
                            result.Failed = true;
                            continue;
                        }

                        var pidResult = control2.GetProcessId(out var sessionProcessId);
                        if (pidResult != 0)
                        {
                            // 包括 AUDCLNT_S_NO_SINGLE_PROCESS：共享会话不能
                            // 当作 DesktopTwin 独占，回退重连更安全。
                            result.Failed = true;
                            continue;
                        }

                        if (sessionProcessId == 0)
                        {
                            // 系统提示音会话不属于任何用户进程；跳过，不算扫描失败。
                            if (control2.IsSystemSoundsSession() == 0)
                            {
                                continue;
                            }

                            // 多进程会话仍会给出初始进程号；没有进程号就无法安全归属。
                            result.Failed = true;
                            continue;
                        }

                        result.ProcessIds.Add(sessionProcessId);
                        if (sessionProcessId != processId)
                        {
                            continue;
                        }

                        result.Process++;
                        if (control is not ISimpleAudioVolume volume)
                        {
                            result.Failed = true;
                            continue;
                        }

                        var context = Guid.Empty;
                        if (volume.SetMute(muted, ref context) != 0
                            || volume.GetMute(out var actual) != 0)
                        {
                            result.Failed = true;
                            continue;
                        }

                        if (actual == muted)
                        {
                            result.Applied++;
                        }
                    }
                    finally
                    {
                        Release(control);
                    }
                }

                return result;
            }
            finally
            {
                Release(sessions);
            }
        }
        finally
        {
            Release(managerObject);
        }
    }

    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
        {
            _ = Marshal.ReleaseComObject(value);
        }
    }

    private sealed class MuteResult
    {
        public int Seen { get; set; }

        public int Process { get; set; }

        public int Applied { get; set; }

        public bool Failed { get; set; }

        public List<uint> ProcessIds { get; } = new();
    }

    [ComImport]
    [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private sealed class MmDeviceEnumeratorComObject
    {
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection? devices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? endpoint);

        [PreserveSig]
        int GetDevice(
            [MarshalAs(UnmanagedType.LPWStr)] string id,
            out IMMDevice? device);

        [PreserveSig]
        int RegisterEndpointNotificationCallback(IntPtr client);

        [PreserveSig]
        int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport]
    [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig]
        int GetCount(out int count);

        [PreserveSig]
        int Item(int index, out IMMDevice? device);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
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

    [ComImport]
    [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig]
        int GetAudioSessionControl(
            ref Guid audioSessionGuid,
            int streamFlags,
            out IAudioSessionControl? sessionControl);

        [PreserveSig]
        int GetSimpleAudioVolume(
            ref Guid audioSessionGuid,
            int streamFlags,
            out ISimpleAudioVolume? audioVolume);

        [PreserveSig]
        int GetSessionEnumerator(out IAudioSessionEnumerator? sessionEnumerator);

        [PreserveSig]
        int RegisterSessionNotification(IntPtr sessionNotification);

        [PreserveSig]
        int UnregisterSessionNotification(IntPtr sessionNotification);

        [PreserveSig]
        int RegisterDuckNotification(
            [MarshalAs(UnmanagedType.LPWStr)] string sessionId,
            IntPtr duckNotification);

        [PreserveSig]
        int UnregisterDuckNotification(IntPtr duckNotification);
    }

    [ComImport]
    [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig]
        int GetCount(out int sessionCount);

        [PreserveSig]
        int GetSession(int sessionIndex, out IAudioSessionControl? session);
    }

    [ComImport]
    [Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl
    {
        [PreserveSig]
        int GetState(out int state);

        [PreserveSig]
        int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string? name);

        [PreserveSig]
        int SetDisplayName(
            [MarshalAs(UnmanagedType.LPWStr)] string name,
            ref Guid eventContext);

        [PreserveSig]
        int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string? path);

        [PreserveSig]
        int SetIconPath(
            [MarshalAs(UnmanagedType.LPWStr)] string path,
            ref Guid eventContext);

        [PreserveSig]
        int GetGroupingParam(out Guid groupingId);

        [PreserveSig]
        int SetGroupingParam(ref Guid groupingId, ref Guid eventContext);

        [PreserveSig]
        int RegisterAudioSessionNotification(IntPtr client);

        [PreserveSig]
        int UnregisterAudioSessionNotification(IntPtr client);
    }

    [ComImport]
    [Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        [PreserveSig]
        int GetState(out int state);

        [PreserveSig]
        int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string? name);

        [PreserveSig]
        int SetDisplayName(
            [MarshalAs(UnmanagedType.LPWStr)] string name,
            ref Guid eventContext);

        [PreserveSig]
        int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string? path);

        [PreserveSig]
        int SetIconPath(
            [MarshalAs(UnmanagedType.LPWStr)] string path,
            ref Guid eventContext);

        [PreserveSig]
        int GetGroupingParam(out Guid groupingId);

        [PreserveSig]
        int SetGroupingParam(ref Guid groupingId, ref Guid eventContext);

        [PreserveSig]
        int RegisterAudioSessionNotification(IntPtr client);

        [PreserveSig]
        int UnregisterAudioSessionNotification(IntPtr client);

        [PreserveSig]
        int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string? id);

        [PreserveSig]
        int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string? id);

        [PreserveSig]
        int GetProcessId(out uint processId);

        [PreserveSig]
        int IsSystemSoundsSession();

        [PreserveSig]
        int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
    }

    [ComImport]
    [Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig]
        int SetMasterVolume(float level, ref Guid eventContext);

        [PreserveSig]
        int GetMasterVolume(out float level);

        [PreserveSig]
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);

        [PreserveSig]
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }
}
