using DesktopTwin.ViewModel;
using Xunit;

namespace DesktopTwin.Tests;

public sealed class MainWindowViewModelTests
{
    [Fact]
    public void 关闭UU视角切换后必须忽略外部热键输入()
    {
        Assert.False(MainWindowViewModel.ShouldAcceptUuSwitchInput(enabled: false));
    }

    [Fact]
    public void 开启UU视角切换后允许外部热键输入()
    {
        Assert.True(MainWindowViewModel.ShouldAcceptUuSwitchInput(enabled: true));
    }
}
