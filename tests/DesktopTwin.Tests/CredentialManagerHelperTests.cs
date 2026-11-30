using System;
using DesktopTwin.Services;

namespace DesktopTwin.Tests;

/// <summary>
/// Windows 凭据管理器封装的基本读写。用临时目标名，测试结束删除。
/// </summary>
public sealed class CredentialManagerHelperTests
{
    [Fact]
    public void 凭据可以写入读取并删除()
    {
        var target = "DesktopTwin:Test:" + Guid.NewGuid().ToString("N");

        try
        {
            Assert.True(CredentialManagerHelper.SaveCredential(
                target,
                "tester",
                "p@ssw0rd",
                "DesktopTwin 测试凭据"));

            var stored = CredentialManagerHelper.ReadCredential(target);
            Assert.NotNull(stored);
            Assert.Equal("tester", stored!.Value.UserName);
            Assert.Equal("p@ssw0rd", stored.Value.Password);
            Assert.Contains(
                target,
                CredentialManagerHelper.EnumerateTargets("DesktopTwin:Test:*"));

            Assert.True(CredentialManagerHelper.DeleteCredential(target));
            Assert.Null(CredentialManagerHelper.ReadCredential(target));

            // 记录已经不存在也算删除成功：ClearPassword 依赖这个语义避免误报失败。
            Assert.True(CredentialManagerHelper.DeleteCredential(target));
        }
        finally
        {
            CredentialManagerHelper.DeleteCredential(target);
        }
    }
}
