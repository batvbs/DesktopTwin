using DesktopTwin.Services;

namespace DesktopTwin.Tests;

public sealed class RdpFrameCountersTests
{
    [Theory]
    [InlineData("RDP-Tcp#37", "rdp-tcp 37", true)]
    [InlineData("RDP-Tcp#37", "RDP-TCP#37", true)]
    [InlineData("RDP-Tcp#37", "rdp-tcp 137", false)]
    [InlineData("RDP-Tcp#37", "ICA-Tcp 37", false)]
    [InlineData("RDP-Tcp#37", "_Total", false)]
    [InlineData("Console", "Console", false)]
    [InlineData("_Total", "_Total", false)]
    [InlineData("", "", false)]
    public void CountersMustBelongToTheExactChildSession(string station, string counter, bool matches)
    {
        Assert.Equal(matches, RdpFrameCounters.MatchesStation(station, counter));
    }
}
