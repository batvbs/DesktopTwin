using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using DesktopTwin.Services;
using Microsoft.Win32;

namespace DesktopTwin.Interop;

internal static class ChildSessionNativeMethods
{
    private const int DefaultRdpPort = 3389;
    private const int ErrorNotFound = 1168;
    private const string RdpTcpRegistryPath =
        @"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp";
    private const string TermServiceParametersRegistryPath =
        @"SYSTEM\CurrentControlSet\Services\TermService\Parameters";
    private const string RdpWrapperLibraryName = "rdpwrap.dll";
    private const uint NoChildSessionId = uint.MaxValue;
    private static readonly IntPtr CurrentServerHandle = IntPtr.Zero;
    private static readonly ConcurrentDictionary<IntPtr, IntPtr> RdpInputWindows = new();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSEnableChildSessions(
        [MarshalAs(UnmanagedType.Bool)] bool enable);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSIsChildSessionsEnabled(
        [MarshalAs(UnmanagedType.Bool)] out bool enabled);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSGetChildSessionId(out uint sessionId);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSLogoffSession(
        IntPtr serverHandle,
        uint sessionId,
        [MarshalAs(UnmanagedType.Bool)] bool wait);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSEnumerateSessionsW(
        IntPtr serverHandle,
        int reserved,
        int version,
        out IntPtr sessionInfo,
        out int count);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(
        IntPtr parentWindow,
        EnumChildWindowCallback callback,
        IntPtr parameter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1838", Justification = "Bounded Unicode buffer matches the existing Win32 marshalling contract.")]
    private static extern int GetWindowText(
        IntPtr window,
        StringBuilder text,
        int maximumLength);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr GetFocus();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsChild(IntPtr parentWindow, IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnableWindow(
        IntPtr window,
        [MarshalAs(UnmanagedType.Bool)] bool enabled);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(IntPtr window);

    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")]
    private static extern IntPtr GetForegroundWindowNative();

    internal static IntPtr GetForegroundWindow() => GetForegroundWindowNative();

    internal static void EnableChildSessions()
    {
        if (!WTSEnableChildSessions(true))
        {
            throw CreateLastWin32Exception("无法启用 RDP Child Session");
        }
    }

    internal static int GetConfiguredRdpPort()
    {
        try
        {
            using var localMachine = RegistryKey.OpenBaseKey(
                RegistryHive.LocalMachine,
                RegistryView.Registry64);
            using var rdpTcpKey = localMachine.OpenSubKey(RdpTcpRegistryPath);
            var configuredPort = rdpTcpKey?.GetValue("PortNumber");
            return configuredPort is int port and > 0 and <= ushort.MaxValue
                ? port
                : DefaultRdpPort;
        }
        catch (Exception exception) when (exception is SecurityException
                                              or UnauthorizedAccessException
                                              or IOException)
        {
            return DefaultRdpPort;
        }
    }

    internal static bool IsRdpWrapperEnabled()
    {
        try
        {
            using var localMachine = RegistryKey.OpenBaseKey(
                RegistryHive.LocalMachine,
                RegistryView.Registry64);
            using var termServiceParametersKey =
                localMachine.OpenSubKey(TermServiceParametersRegistryPath);
            var serviceLibraryPath =
                termServiceParametersKey?.GetValue("ServiceDll") as string;
            return serviceLibraryPath?.Contains(
                RdpWrapperLibraryName,
                StringComparison.OrdinalIgnoreCase) == true;
        }
        catch (Exception exception) when (exception is SecurityException
                                              or UnauthorizedAccessException
                                              or IOException)
        {
            return false;
        }
    }

    internal static bool IsChildSessionsEnabled()
    {
        if (!WTSIsChildSessionsEnabled(out var enabled))
        {
            throw CreateLastWin32Exception("无法读取 RDP Child Session 状态");
        }

        return enabled;
    }

    internal static void DisableChildSessions()
    {
        if (!WTSEnableChildSessions(false))
        {
            throw CreateLastWin32Exception("无法关闭 RDP Child Session");
        }
    }

    internal static uint? TryGetChildSessionId()
    {
        var success = WTSGetChildSessionId(out var sessionId);
        return ResolveChildSessionId(success, sessionId, success ? 0 : Marshal.GetLastPInvokeError());
    }

    internal static uint? ResolveChildSessionId(bool success, uint sessionId, int error)
    {
        if (success) return sessionId == NoChildSessionId ? null : sessionId;
        if (error == ErrorNotFound) return null;
        throw new Win32Exception(error, $"无法取得 RDP Child Session ID（Win32 错误 {error}）");
    }

    internal static IReadOnlyList<SessionInfo> EnumerateSessions()
    {
        if (!WTSEnumerateSessionsW(CurrentServerHandle, 0, 1, out var buffer, out var count))
            throw CreateLastWin32Exception("无法枚举 Windows 会话");
        if (buffer == IntPtr.Zero)
            return count == 0 ? [] : throw new InvalidOperationException("Windows 未返回会话列表。");

        var sessions = new List<SessionInfo>(count);
        try
        {
            var size = Marshal.SizeOf<WtsSessionInfo>();
            for (var index = 0; index < count; index++)
            {
                var item = Marshal.PtrToStructure<WtsSessionInfo>(
                    buffer + (index * size));

                sessions.Add(new SessionInfo(
                    item.SessionId,
                    item.WinStationName == IntPtr.Zero
                        ? string.Empty
                        : Marshal.PtrToStringUni(item.WinStationName) ?? string.Empty,
                    item.State));
            }
        }
        finally
        {
            WTSFreeMemory(buffer);
        }

        return sessions;
    }

    internal static int GetSessionState(uint sessionId)
    {
        foreach (var session in EnumerateSessions())
        {
            if (session.SessionId == sessionId)
            {
                return session.State;
            }
        }

        return -1;
    }

    internal static bool IsSessionActive(uint sessionId) => GetSessionState(sessionId) == 0;

    internal static uint? TerminateChildSession()
    {
        return TerminateChildSession(expectedSessionId: null, wait: true);
    }

    internal static uint? TerminateChildSession(bool wait)
    {
        return TerminateChildSession(expectedSessionId: null, wait: wait);
    }

    internal static uint? TerminateChildSession(uint expectedSessionId)
    {
        return TerminateChildSession(expectedSessionId, wait: true);
    }

    internal static uint? TerminateChildSession(uint expectedSessionId, bool wait)
    {
        return TerminateChildSession((uint?)expectedSessionId, wait);
    }

    private static uint? TerminateChildSession(uint? expectedSessionId, bool wait)
    {
        if (!WTSGetChildSessionId(out var childSessionId))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == ErrorNotFound)
            {
                return null;
            }

            throw new Win32Exception(
                error,
                $"无法取得 RDP Child Session ID（Win32 错误 {error}）");
        }

        if (childSessionId == NoChildSessionId)
        {
            return null;
        }

        if (expectedSessionId is { } expected && childSessionId != expected)
        {
            throw new InvalidOperationException(
                $"桌面分身会话已从 {expected} 变更为 {childSessionId}，已取消注销操作。");
        }

        if (!WTSLogoffSession(CurrentServerHandle, childSessionId, wait))
        {
            throw CreateLastWin32Exception($"无法注销 Child Session {childSessionId}");
        }

        return childSessionId;
    }

    internal static bool TryFocusRdpInputWindow(IntPtr rdpHostWindow)
    {
        var inputWindow = FindRdpInputWindow(rdpHostWindow, out _);
        if (inputWindow == IntPtr.Zero)
        {
            return false;
        }

        _ = SetFocus(inputWindow);
        return GetFocus() == inputWindow;
    }

    internal static IntPtr GetRdpInputWindow(IntPtr rdpHostWindow) => FindRdpInputWindow(rdpHostWindow, out _);

    internal static bool IsRdpInputWindowFocused(IntPtr rdpHostWindow)
    {
        var inputWindow = FindRdpInputWindow(rdpHostWindow, out _);
        return inputWindow != IntPtr.Zero && GetFocus() == inputWindow;
    }

    internal static void SetRdpInputWindowEnabled(IntPtr rdpHostWindow, bool enabled)
    {
        var inputWindow = FindRdpInputWindow(rdpHostWindow, out var fromCache);
        if (inputWindow == IntPtr.Zero)
        {
            AppLog.Warn(
                $"SetRdpInputWindowEnabled: enabled={enabled}，未找到 Input Capture Window（host=0x{rdpHostWindow:X}）。");
            return;
        }

        var beforeEnabled = IsWindowEnabled(inputWindow);
        _ = EnableWindow(inputWindow, enabled);
        var afterEnabled = IsWindowEnabled(inputWindow);
        AppLog.Info(
            $"SetRdpInputWindowEnabled: enabled={enabled}，inputWindow=0x{inputWindow:X}，"
            + $"来源={(fromCache ? "缓存" : "枚举")}，实际状态 before={beforeEnabled} after={afterEnabled}。");
    }

    internal static void ClearRdpInputWindowCache(IntPtr rdpHostWindow)
    {
        RdpInputWindows.TryRemove(rdpHostWindow, out _);
    }

    private static IntPtr FindRdpInputWindow(IntPtr rdpHostWindow, out bool fromCache)
    {
        fromCache = false;
        if (rdpHostWindow == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        if (RdpInputWindows.TryGetValue(rdpHostWindow, out var cachedInputWindow))
        {
            if (IsWindow(cachedInputWindow) && IsChild(rdpHostWindow, cachedInputWindow))
            {
                fromCache = true;
                return cachedInputWindow;
            }

            RdpInputWindows.TryRemove(rdpHostWindow, out _);
        }

        var inputWindow = IntPtr.Zero;
        EnumChildWindowCallback callback = (window, _) =>
        {
            const int windowTextCapacity = 256;
            var windowText = new StringBuilder(windowTextCapacity);
            _ = GetWindowText(window, windowText, windowText.Capacity);
            if (!string.Equals(
                    windowText.ToString(),
                    "Input Capture Window",
                    StringComparison.Ordinal))
            {
                return true;
            }

            inputWindow = window;
            return false;
        };

        _ = EnumChildWindows(rdpHostWindow, callback, IntPtr.Zero);
        if (inputWindow != IntPtr.Zero)
        {
            RdpInputWindows[rdpHostWindow] = inputWindow;
        }
        return inputWindow;
    }

    private static Win32Exception CreateLastWin32Exception(string operation)
    {
        var error = Marshal.GetLastPInvokeError();
        return new Win32Exception(error, $"{operation}（Win32 错误 {error}）");
    }

    private delegate bool EnumChildWindowCallback(IntPtr window, IntPtr parameter);

    [StructLayout(LayoutKind.Sequential)]
    private struct WtsSessionInfo
    {
        internal uint SessionId;
        internal IntPtr WinStationName;
        internal int State;
    }
}

internal readonly record struct SessionInfo(
    uint SessionId,
    string WinStationName,
    int State);
