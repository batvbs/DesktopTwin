using System;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using DesktopTwin.Services;

namespace DesktopTwin.Tests;

public sealed class EmbeddedProgramProtectedTests
{
    [Fact]
    public void 受保护目录释放接收端并持续校验内容与权限()
    {
        if (!IsElevated())
        {
            // 设置所有者需要提升权限；非提升测试进程不做会失败的 DACL 夹具。
            return;
        }

        var root = Path.Combine(
            Path.GetTempPath(),
            "DesktopTwin.Tests." + Guid.NewGuid().ToString("N"));
        try
        {
            var path = EmbeddedProgram.EnsureProtected("DesktopTwin.InputReceiver.exe", root);
            var productRoot = Path.GetFullPath(root);
            var receiverRoot = Path.Combine(productRoot, "InputReceiver");
            Assert.StartsWith(
                receiverRoot + Path.DirectorySeparatorChar,
                path,
                StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(path));
            var original = File.ReadAllBytes(path);
            Assert.NotEmpty(original);

            AssertProtectedDirectory(productRoot);
            AssertProtectedDirectory(receiverRoot);
            AssertProtectedDirectory(Path.GetDirectoryName(path)!);
            AssertProtectedFile(path);

            var timestamp = File.GetLastWriteTimeUtc(path);
            Thread.Sleep(50);
            Assert.Equal(path, EmbeddedProgram.EnsureProtected("DesktopTwin.InputReceiver.exe", root));
            Assert.Equal(timestamp, File.GetLastWriteTimeUtc(path));

            var tampered = File.ReadAllBytes(path);
            tampered[0] ^= 0xFF;
            File.WriteAllBytes(path, tampered);
            Assert.Equal(path, EmbeddedProgram.EnsureProtected("DesktopTwin.InputReceiver.exe", root));
            Assert.Equal(original, File.ReadAllBytes(path));
            AssertProtectedFile(path);
            Assert.False(File.Exists(path + ".old"));
            Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.tmp"));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static void AssertProtectedDirectory(string path)
    {
        var security = new DirectoryInfo(path).GetAccessControl(
            AccessControlSections.Owner | AccessControlSections.Access);
        Assert.True(security.AreAccessRulesProtected);
        Assert.Equal(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            security.GetOwner(typeof(SecurityIdentifier)));
        SessionAgentService.ValidateAccessRules(security.GetAccessRules(
            includeExplicit: true,
            includeInherited: false,
            targetType: typeof(SecurityIdentifier)));
    }

    private static void AssertProtectedFile(string path)
    {
        var security = new FileSecurity(path, AccessControlSections.Owner | AccessControlSections.Access);
        Assert.True(security.AreAccessRulesProtected);
        Assert.Equal(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            security.GetOwner(typeof(SecurityIdentifier)));
        SessionAgentService.ValidateAccessRules(security.GetAccessRules(
            includeExplicit: true,
            includeInherited: false,
            targetType: typeof(SecurityIdentifier)));
    }
}
