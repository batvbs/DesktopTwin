using DesktopTwin.View;
using Xunit;

namespace DesktopTwin.Tests;

public sealed class RelativeInputControllerTests
{
    [Theory]
    [InlineData(true, false, true, true, true)]
    [InlineData(false, false, true, true, false)]
    [InlineData(true, true, true, true, false)]
    [InlineData(true, false, false, true, false)]
    [InlineData(true, false, true, false, false)]
    public void ShouldRunOnlyWhenEnabledConnectedAndNotWatching(
        bool enabled,
        bool watchMode,
        bool loginComplete,
        bool connected,
        bool expected)
    {
        Assert.Equal(
            expected,
            RelativeInputController.ShouldRun(
                enabled,
                watchMode,
                loginComplete,
                connected));
    }
}
