using DesktopTwin.Services;

namespace DesktopTwin.Tests;

/// <summary>
/// 登录失败分类：凭据错误必须能识别，避免用同一个密码反复重试。
/// </summary>
public sealed class ChildSessionLogonFailureTests
{
    [Theory]
    [InlineData(0, true)]   // 密码错误
    [InlineData(1, true)]   // 必须修改密码
    [InlineData(-1, true)]  // 访问被拒绝
    [InlineData(2, false)]  // 交互式登录界面，不是凭据被拒
    [InlineData(3, false)]  // 其它可重试错误
    public void LogonErrorCodesAreClassified(int code, bool rejected)
    {
        Assert.Equal(rejected, ChildSessionLogonFailure.IsRejectedLogonCode(code));
    }

    [Theory]
    [InlineData(2055, true)]
    [InlineData(2823, true)]
    [InlineData(8455, true)]
    [InlineData(0, false)]
    [InlineData(6151, false)] // 联系不上验证方，可能自行恢复
    public void DisconnectCodesAreClassified(int code, bool rejected)
    {
        Assert.Equal(rejected, ChildSessionLogonFailure.IsRejectedDisconnectCode(code));
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(768, true)]
    [InlineData(0, false)]
    [InlineData(unchecked((int)0xC000006A), true)]
    [InlineData(unchecked((int)0xC0000234), true)]
    public void ExtendedReasonsAreClassified(int code, bool rejected)
    {
        Assert.Equal(rejected, ChildSessionLogonFailure.IsRejectedExtendedReason(code));
    }

    [Fact]
    public void Code2IsInteractiveNotRejected()
    {
        Assert.True(ChildSessionLogonFailure.IsInteractiveLogonCode(2));
        Assert.False(ChildSessionLogonFailure.IsRejectedLogonCode(2));
    }
}
