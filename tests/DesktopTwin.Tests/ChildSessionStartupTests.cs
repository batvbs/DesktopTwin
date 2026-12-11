using DesktopTwin.Services;

namespace DesktopTwin.Tests;

public sealed class ChildSessionStartupTests
{
    [Theory]
    [InlineData(null)]
    [InlineData(0u)]
    [InlineData(1u)]
    [InlineData(uint.MaxValue)]
    public void UnknownAndParentSessionsHaveNoRegistryPath(uint? childSessionId)
    {
        Assert.Null(ChildSessionStartup.GetMarkerPath(childSessionId, parentSessionId: 1));
    }

    [Fact]
    public void ConfirmedChildUsesOnlyItsExplorerSessionInfo()
    {
        Assert.Equal(
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\SessionInfo\42",
            ChildSessionStartup.GetMarkerPath(42, parentSessionId: 1));
    }
}
