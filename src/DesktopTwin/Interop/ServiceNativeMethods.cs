using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DesktopTwin.Interop;

internal static class ServiceNativeMethods
{
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceStart = 0x0010;
    private const uint ServiceStop = 0x0020;
    private const uint ServiceChangeConfig = 0x0002;

    private const uint ServiceControlStop = 0x00000001;

    private const uint ServiceNoChange = 0xFFFFFFFF;
    private const uint ServiceAutoStart = 0x00000002;
    private const uint ServiceDemandStart = 0x00000003;

    private const int ServiceStopped = 1;
    private const int ServiceStopPending = 3;
    private const int ServiceRunning = 4;

    private static readonly TimeSpan StateTimeout = TimeSpan.FromSeconds(15);

    internal static bool TryQueryState(string serviceName, out int state)
    {
        state = 0;

        using var handle = ServiceHandle.Open(serviceName, ServiceQueryStatus);
        if (!handle.IsValid)
        {
            return false;
        }

        if (!QueryServiceStatus(handle.Value, out var status))
        {
            return false;
        }

        state = (int)status.CurrentState;
        return true;
    }

    internal static bool TryStart(string serviceName, out string error)
    {
        error = string.Empty;

        using var handle = ServiceHandle.Open(serviceName, ServiceStart | ServiceQueryStatus);
        if (!handle.IsValid)
        {
            error = $"无法打开服务 {serviceName}（错误 {Marshal.GetLastWin32Error()}）。";
            return false;
        }

        if (QueryServiceStatus(handle.Value, out var status) && status.CurrentState == ServiceRunning)
        {
            return true;
        }

        if (!StartService(handle.Value, 0, IntPtr.Zero))
        {
            var code = Marshal.GetLastWin32Error();
            if (code != 1056)
            {
                error = $"启动服务 {serviceName} 失败（错误 {code}：{new Win32Exception(code).Message}）。";
                return false;
            }
        }

        if (WaitForState(handle.Value, ServiceRunning))
        {
            return true;
        }

        error = $"服务 {serviceName} 未能在 {StateTimeout.TotalSeconds:0} 秒内进入运行状态。";
        return false;
    }

    internal static bool TryStop(string serviceName, out string error)
    {
        error = string.Empty;

        using var handle = ServiceHandle.Open(serviceName, ServiceStop | ServiceQueryStatus);
        if (!handle.IsValid)
        {
            error = $"无法打开服务 {serviceName}（错误 {Marshal.GetLastWin32Error()}）。";
            return false;
        }

        if (!QueryServiceStatus(handle.Value, out var status))
        {
            error = $"无法查询服务 {serviceName} 状态。";
            return false;
        }

        if (status.CurrentState == ServiceStopped)
        {
            return true;
        }

        if (!ControlService(handle.Value, ServiceControlStop, out _))
        {
            var code = Marshal.GetLastWin32Error();
            if (code != 1062)
            {
                error = $"停止服务 {serviceName} 失败（错误 {code}：{new Win32Exception(code).Message}）。";
                return false;
            }
        }

        if (WaitForState(handle.Value, ServiceStopped))
        {
            return true;
        }

        error = $"服务 {serviceName} 未能在 {StateTimeout.TotalSeconds:0} 秒内停止。";
        return false;
    }

    internal static bool TrySetStartTypeToManual(string serviceName, out string error)
    {
        error = string.Empty;

        using var handle = ServiceHandle.Open(serviceName, ServiceChangeConfig);
        if (!handle.IsValid)
        {
            error = $"无法打开服务 {serviceName} 以修改启动类型（错误 {Marshal.GetLastWin32Error()}）。";
            return false;
        }

        if (!ChangeServiceConfig(
                handle.Value,
                ServiceNoChange,
                ServiceDemandStart,
                ServiceNoChange,
                null,
                null,
                IntPtr.Zero,
                null,
                null,
                null,
                null))
        {
            var code = Marshal.GetLastWin32Error();
            error = $"修改 {serviceName} 启动类型失败（错误 {code}：{new Win32Exception(code).Message}）。";
            return false;
        }

        return true;
    }

    private static bool WaitForState(IntPtr handle, int expected)
    {
        var deadline = DateTime.UtcNow + StateTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (!QueryServiceStatus(handle, out var status))
            {
                return false;
            }

            if (status.CurrentState == expected)
            {
                return true;
            }

            if (status.CurrentState == ServiceStopPending)
            {
                System.Threading.Thread.Sleep(200);
                continue;
            }

            System.Threading.Thread.Sleep(200);
        }

        return false;
    }

    private sealed class ServiceHandle : IDisposable
    {
        private ServiceHandle(IntPtr value)
        {
            Value = value;
        }

        internal IntPtr Value { get; }

        internal bool IsValid => Value != IntPtr.Zero;

        internal static ServiceHandle Open(string serviceName, uint access)
        {
            var manager = OpenSCManagerW(null, null, ScManagerConnect);
            if (manager == IntPtr.Zero)
            {
                return new ServiceHandle(IntPtr.Zero);
            }

            try
            {
                var service = OpenServiceW(manager, serviceName, access);
                return new ServiceHandle(service);
            }
            finally
            {
                _ = CloseServiceHandle(manager);
            }
        }

        public void Dispose()
        {
            if (Value != IntPtr.Zero)
            {
                _ = CloseServiceHandle(Value);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        internal uint ServiceType;
        internal uint CurrentState;
        internal uint ControlsAccepted;
        internal uint Win32ExitCode;
        internal uint ServiceSpecificExitCode;
        internal uint CheckPoint;
        internal uint WaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr manager, string serviceName, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartService(IntPtr service, int argumentCount, IntPtr arguments);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(IntPtr service, uint control, out ServiceStatus status);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig(
        IntPtr service,
        uint serviceType,
        uint startType,
        uint errorControl,
        string? binaryPathName,
        string? loadOrderGroup,
        IntPtr tagId,
        string? dependencies,
        string? serviceStartName,
        string? password,
        string? displayName);
}
