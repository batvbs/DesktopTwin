using DesktopTwin.Models;
using DesktopTwin.Services;
using DesktopTwin.View;
using DesktopTwin.ViewModel;
using Xunit;

namespace DesktopTwin.Tests;

public sealed class AppStartupTests
{
    [Theory]
    [InlineData("--autostart", true)]
    [InlineData("--AUTOSTART", true)]
    [InlineData("--autostart-extra", false)]
    [InlineData("autostart", false)]
    [InlineData("", false)]
    public void 开机自启参数只按精确选项匹配(string argument, bool expected)
    {
        Assert.Equal(
            expected,
            AppStartupCommandLine.IsAutoStart(["DesktopTwin.exe", argument]));
        Assert.False(AppStartupCommandLine.IsAutoStart([]));
    }

    [Theory]
    [InlineData(1u, true, 0u, 1u, false, true)]       // 控制台会话默认允许
    [InlineData(2u, true, 0u, 1u, false, false)]      // 远程主会话默认跳过
    [InlineData(2u, true, 2u, 1u, false, false)]      // 子会话始终跳过
    [InlineData(2u, true, 2u, 1u, true, false)]       // 允许任意会话也跳过分身
    [InlineData(2u, true, 0u, 1u, true, true)]        // 允许任意交互式会话后远程主会话可启动
    [InlineData(2u, false, 0u, 1u, true, false)]      // 子会话查询失败时失败关闭
    [InlineData(2u, false, 0u, 1u, false, false)]     // 非控制台查询失败默认跳过
    [InlineData(0u, true, 0u, 0u, true, false)]       // Session 0 永不启动
    public void 开机自启会话守卫按控制台与子会话规则判断(
        uint currentSessionId,
        bool childSessionKnown,
        uint childSessionId,
        uint consoleSessionId,
        bool allowAnyInteractiveSession,
        bool expected)
    {
        Assert.Equal(
            expected,
            AppStartupCommandLine.ShouldRunAutoStart(
                currentSessionId,
                childSessionKnown,
                childSessionId == 0 ? null : childSessionId,
                consoleSessionId == 0 ? null : consoleSessionId,
                allowAnyInteractiveSession));
    }

    [Theory]
    [InlineData(true, 0, false, false, true)]     // 开启选项且未连接、无在途尝试
    [InlineData(false, 0, false, false, false)]   // 未勾选
    [InlineData(true, 1, false, false, false)]    // 已连接
    [InlineData(true, 2, false, false, false)]    // 连接中
    [InlineData(true, 0, true, false, false)]     // 已有连接尝试在途
    [InlineData(true, 0, false, true, false)]     // 清空数据流程中
    public void 只有勾选启动后连接且当前未在连接时才自动连接(
        bool connectOnLaunch,
        int connectedState,
        bool connectionAttemptInProgress,
        bool resetInProgress,
        bool expected)
    {
        Assert.Equal(
            expected,
            MainWindowViewModel.ShouldAutoConnectOnLaunch(
                connectOnLaunch,
                connectedState,
                connectionAttemptInProgress,
                resetInProgress));
    }

    [Theory]
    [InlineData(false, false, true, true)]    // MCP 开启时点 X 转隐藏
    [InlineData(false, false, false, false)]  // 未开启 MCP 时保持原有关闭流程
    [InlineData(true, false, true, false)]    // 应用主动退出时不拦截
    [InlineData(false, true, true, false)]    // 系统关机/应用关闭中不拦截
    public void MCP开启时关闭窗口转为隐藏(
        bool allowClose,
        bool shutdownStarted,
        bool mcpEnabled,
        bool expected)
    {
        Assert.Equal(
            expected,
            MainWindow.ShouldHideOnClose(allowClose, shutdownStarted, mcpEnabled));
    }

    [Fact]
    public void 静默连接失败不弹诊断窗口而手动连接失败仍弹出()
    {
        Assert.False(MainWindowViewModel.ShouldShowFailureDiagnostics(
            new ChildSessionConnectionFailedEventArgs("silent failure", 1)
            {
                SuppressDiagnostics = true
            }));
        Assert.True(MainWindowViewModel.ShouldShowFailureDiagnostics(
            new ChildSessionConnectionFailedEventArgs("interactive failure", 1)));
    }

    [Fact]
    public void 自启任务只匹配固定任务名且只接受自己的注册信息()
    {
        Assert.True(AppAutoStartService.IsOwnScheduledTaskRelative(@"\DesktopTwin-AppAutoStart"));
        Assert.False(AppAutoStartService.IsOwnScheduledTaskRelative(@"\DesktopTwin-AppAutoStart2"));
        Assert.False(AppAutoStartService.IsOwnScheduledTaskRelative(@"\SomeVendor\DesktopTwin-AppAutoStart"));
        Assert.Equal("--autostart", AppAutoStartService.BuildTaskArguments());
        Assert.True(AppAutoStartService.HasExpectedRegistrationInfo(
            "DesktopTwin",
            "DesktopTwin 开机自启"));
        Assert.False(AppAutoStartService.HasExpectedRegistrationInfo(
            "Other",
            "DesktopTwin 开机自启"));
        Assert.False(AppAutoStartService.HasExpectedRegistrationInfo(
            "DesktopTwin",
            "Other"));
    }
}
