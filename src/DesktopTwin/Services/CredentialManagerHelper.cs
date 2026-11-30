using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace DesktopTwin.Services;

/// <summary>
/// Windows 凭据管理器（Credential Manager）的最小封装。
///
/// 自动登录密码不再写入设置文件，而是按账户存入系统凭据库；
/// 只有当前 Windows 账户能解出自己写入的凭据。
/// </summary>
internal static class CredentialManagerHelper
{
    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;
    private const int MaxCredentialBlobBytes = 5 * 512;

    internal readonly record struct StoredCredential(string UserName, string Password);

    /// <summary>
    /// 写入或覆盖一条通用凭据。
    /// </summary>
    internal static bool SaveCredential(
        string target,
        string userName,
        string password,
        string comment)
    {
        if (string.IsNullOrWhiteSpace(target) || string.IsNullOrEmpty(password))
        {
            return false;
        }

        var blob = Encoding.Unicode.GetBytes(password);
        if (blob.Length == 0 || blob.Length > MaxCredentialBlobBytes)
        {
            return false;
        }

        var targetPtr = IntPtr.Zero;
        var userPtr = IntPtr.Zero;
        var commentPtr = IntPtr.Zero;
        var blobPtr = IntPtr.Zero;

        try
        {
            targetPtr = Marshal.StringToCoTaskMemUni(target);
            userPtr = Marshal.StringToCoTaskMemUni(userName);
            commentPtr = Marshal.StringToCoTaskMemUni(comment);
            blobPtr = Marshal.AllocCoTaskMem(blob.Length);
            Marshal.Copy(blob, 0, blobPtr, blob.Length);

            var credential = new NativeCredential
            {
                Type = CredTypeGeneric,
                TargetName = targetPtr,
                Comment = commentPtr,
                CredentialBlobSize = (uint)blob.Length,
                CredentialBlob = blobPtr,
                Persist = CredPersistLocalMachine,
                UserName = userPtr
            };

            return CredWriteW(ref credential, 0);
        }
        finally
        {
            ZeroAndFree(blobPtr, blob.Length);
            FreeString(commentPtr);
            FreeString(userPtr);
            FreeString(targetPtr);
        }
    }

    /// <summary>
    /// 读取一条凭据；不存在或类型不对时返回 null。
    /// </summary>
    internal static StoredCredential? ReadCredential(string target)
    {
        if (string.IsNullOrWhiteSpace(target) || !CredReadW(target, CredTypeGeneric, 0, out var handle))
        {
            return null;
        }

        try
        {
            var credential = Marshal.PtrToStructure<NativeCredential>(handle);
            if (credential.CredentialBlob == IntPtr.Zero || credential.CredentialBlobSize == 0)
            {
                return null;
            }

            var password = Marshal.PtrToStringUni(
                credential.CredentialBlob,
                (int)(credential.CredentialBlobSize / sizeof(char)));
            if (string.IsNullOrEmpty(password))
            {
                return null;
            }

            var userName = credential.UserName == IntPtr.Zero
                ? string.Empty
                : Marshal.PtrToStringUni(credential.UserName) ?? string.Empty;

            return new StoredCredential(userName, password);
        }
        finally
        {
            CredFree(handle);
        }
    }

    /// <summary>
    /// 删除一条凭据。已经不存在时也返回 true。
    /// </summary>
    internal static bool DeleteCredential(string target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return true;
        }

        if (CredDeleteW(target, CredTypeGeneric, 0))
        {
            return true;
        }

        return Marshal.GetLastWin32Error() == ErrorNotFound;
    }

    /// <summary>
    /// 列出匹配过滤器的凭据目标名（过滤器支持 * 通配符）。
    /// </summary>
    internal static IReadOnlyList<string> EnumerateTargets(string filter)
    {
        if (string.IsNullOrWhiteSpace(filter) || !CredEnumerateW(filter, 0, out var count, out var handle))
        {
            return [];
        }

        try
        {
            var targets = new List<string>((int)count);
            for (var index = 0; index < count; index++)
            {
                var item = Marshal.ReadIntPtr(handle, index * IntPtr.Size);
                if (item == IntPtr.Zero)
                {
                    continue;
                }

                var credential = Marshal.PtrToStructure<NativeCredential>(item);
                if (credential.TargetName == IntPtr.Zero)
                {
                    continue;
                }

                var target = Marshal.PtrToStringUni(credential.TargetName);
                if (!string.IsNullOrWhiteSpace(target))
                {
                    targets.Add(target);
                }
            }

            return targets;
        }
        finally
        {
            CredFree(handle);
        }
    }

    private static void ZeroAndFree(IntPtr pointer, int length)
    {
        if (pointer == IntPtr.Zero)
        {
            return;
        }

        if (length > 0)
        {
            Marshal.Copy(new byte[length], 0, pointer, length);
        }

        Marshal.FreeCoTaskMem(pointer);
    }

    private static void FreeString(IntPtr pointer)
    {
        if (pointer != IntPtr.Zero)
        {
            Marshal.ZeroFreeCoTaskMemUnicode(pointer);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public long LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWriteW(ref NativeCredential credential, uint flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredReadW(
        string target,
        uint type,
        uint flags,
        out IntPtr credential);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDeleteW(string target, uint type, uint flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredEnumerateW(
        string? filter,
        uint flags,
        out uint count,
        out IntPtr credentials);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}
