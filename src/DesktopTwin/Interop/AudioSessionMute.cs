using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using DesktopTwin.Services;

namespace DesktopTwin.Interop;

/// <summary>
/// 通过 WASAPI 静音/恢复当前进程（DesktopTwin）的音频会话。
/// 用于已连接状态下切换静音时避免重连。
/// </summary>
internal enum AudioSessionMuteOutcome
{
    /// <summary>本进程的音频会话已全部达到目标状态。</summary>
    Applied,

    /// <summary>当前没有本进程的音频会话，暂时没有可静音/恢复的对象。</summary>
    NoOwnedSessions,

    /// <summary>找到了本进程会话但应用失败，或端点/归属无法确认。</summary>
    Failed
}

internal static class AudioSessionMute
{
    private const int Render = 0;
    private const int ConsoleRole = 0;
    private const int MultimediaRole = 1;
    private const int DeviceStateActive = 1;
    private const int ClsCtxAll = 23;

    internal static AudioSessionMuteOutcome TrySetMuteForCurrentProcess(bool muted, float? level = null) =>
        ApplyForCurrentProcess(muted, level);

    internal static AudioSessionMuteOutcome TrySetVolumeForCurrentProcess(float level) =>
        ApplyForCurrentProcess(null, level);

    private static AudioSessionMuteOutcome ApplyForCurrentProcess(bool? muted, float? level)
    {
        var processId = (uint)Environment.ProcessId;
        var seenSessions = 0;
        var processSessions = 0;
        var appliedSessions = 0;
        var sessionProcessIds = new List<uint>();
        var auxiliaryScanIncomplete = false;
        var unresolvedSessions = false;
        var defaultDiscoveryFailed = false;
        var processFailed = false;
        object? enumeratorObject = null;

        try
        {
            enumeratorObject = new MmDeviceEnumeratorComObject();
            var enumerator = (IMMDeviceEnumerator)enumeratorObject;
            var devices = new List<IMMDevice>();
            var defaultDevices = new HashSet<IMMDevice>(ReferenceEqualityComparer.Instance);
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
                defaultDevices.Add(device);
            }

            // 再枚举所有活动端点，覆盖声音被路由到非默认设备的情况。
            // 辅助端点枚举失败只记录；默认端点失败或会话归属无法确认时
            // 才视为发现不完整。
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
                            auxiliaryScanIncomplete = true;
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
                                    auxiliaryScanIncomplete = true;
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
                    auxiliaryScanIncomplete = true;
                }
            }
            catch (InvalidCastException error)
            {
                auxiliaryScanIncomplete = true;
                AppLog.Warn("枚举 WASAPI 端点失败，改用默认端点。", error);
            }

            foreach (var device in devices)
            {
                var result = MuteDevice(device, processId, muted, level);
                seenSessions += result.Seen;
                processSessions += result.Process;
                appliedSessions += result.Applied;
                sessionProcessIds.AddRange(result.ProcessIds);
                unresolvedSessions |= result.UnresolvedSessions;
                processFailed |= result.ProcessFailed;
                if (result.DiscoveryFailed)
                {
                    if (defaultDevices.Contains(device))
                    {
                        defaultDiscoveryFailed = true;
                    }
                    else
                    {
                        auxiliaryScanIncomplete = true;
                    }
                }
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
            return AudioSessionMuteOutcome.Failed;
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
            + $"辅助端点不完整={auxiliaryScanIncomplete}，"
            + $"会话归属未知={unresolvedSessions}，"
            + $"默认端点发现失败={defaultDiscoveryFailed}，"
            + $"进程会话失败={processFailed}，"
            + $"会话进程 [{string.Join(", ", sessionProcessIds)}]。");
        return DecideOutcome(
            processSessions,
            appliedSessions,
            processFailed,
            unresolvedSessions || auxiliaryScanIncomplete || defaultDiscoveryFailed);
    }

    internal static AudioSessionMuteOutcome DecideOutcome(
        int processSessions,
        int appliedSessions,
        bool processFailed,
        bool discoveryIncomplete)
    {
        if (processFailed || discoveryIncomplete)
        {
            return AudioSessionMuteOutcome.Failed;
        }

        if (processSessions == 0)
        {
            return AudioSessionMuteOutcome.NoOwnedSessions;
        }

        return appliedSessions == processSessions
            ? AudioSessionMuteOutcome.Applied
            : AudioSessionMuteOutcome.Failed;
    }

    private static MuteResult MuteDevice(IMMDevice device, uint processId, bool? muted, float? level)
    {
        var managerId = typeof(IAudioSessionManager2).GUID;
        if (device.Activate(
                ref managerId,
                ClsCtxAll,
                IntPtr.Zero,
                out var managerObject) != 0
            || managerObject is not IAudioSessionManager2 manager)
        {
            return new MuteResult { DiscoveryFailed = true };
        }

        try
        {
            if (manager.GetSessionEnumerator(out var sessions) != 0 || sessions is null)
            {
                return new MuteResult { DiscoveryFailed = true };
            }

            try
            {
                if (sessions.GetCount(out var count) != 0)
                {
                    return new MuteResult { DiscoveryFailed = true };
                }

                var result = new MuteResult();
                for (var index = 0; index < count; index++)
                {
                    if (sessions.GetSession(index, out var control) != 0 || control is null)
                    {
                        result.UnresolvedSessions = true;
                        continue;
                    }

                    try
                    {
                        result.Seen++;
                        if (control is not IAudioSessionControl2 control2)
                        {
                            result.UnresolvedSessions = true;
                            continue;
                        }

                        // 系统提示音不属于任何用户进程，先排除。它的
                        // GetProcessId 可能返回 AUDCLNT_S_NO_SINGLE_PROCESS，
                        // 不能因此把整个扫描判成归属未知。
                        if (control2.IsSystemSoundsSession() == 0)
                        {
                            continue;
                        }

                        var pidResult = control2.GetProcessId(out var sessionProcessId);
                        if (pidResult != 0 || sessionProcessId == 0)
                        {
                            // 非系统提示音却拿不到唯一进程号：无法确认是否
                            // 属于 DesktopTwin，回退重连更安全。
                            result.UnresolvedSessions = true;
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
                            result.ProcessFailed = true;
                            continue;
                        }

                        var context = Guid.Empty;
                        if ((level.HasValue && volume.SetMasterVolume(level.Value, ref context) != 0)
                            || (muted is { } desired && (volume.SetMute(desired, ref context) != 0
                                || volume.GetMute(out var actual) != 0 || actual != desired)))
                        {
                            result.ProcessFailed = true;
                            continue;
                        }

                        result.Applied++;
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

        /// <summary>端点本身无法检查（激活或枚举会话失败）。</summary>
        public bool DiscoveryFailed { get; set; }

        /// <summary>某个会话的归属无法确认，可能属于当前进程。</summary>
        public bool UnresolvedSessions { get; set; }

        /// <summary>当前进程自己的音频会话未能静音/恢复。</summary>
        public bool ProcessFailed { get; set; }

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
