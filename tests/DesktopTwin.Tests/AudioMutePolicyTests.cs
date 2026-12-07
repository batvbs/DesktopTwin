using DesktopTwin.Interop;
using DesktopTwin.Services;

namespace DesktopTwin.Tests;

public sealed class AudioMutePolicyTests
{
    [Theory]
    [InlineData(false, false, false, (int)AudioMuteAction.UseReconnectFlow)]
    [InlineData(false, true, true, (int)AudioMuteAction.UseReconnectFlow)]
    [InlineData(true, false, true, (int)AudioMuteAction.ApplyThroughSession)]
    [InlineData(true, false, false, (int)AudioMuteAction.ApplyThroughSession)]
    [InlineData(true, true, true, (int)AudioMuteAction.AlreadySilent)]
    [InlineData(true, true, false, (int)AudioMuteAction.UseReconnectFlow)]
    [InlineData(true, null, true, (int)AudioMuteAction.ApplyThroughSession)]
    [InlineData(true, null, false, (int)AudioMuteAction.ApplyThroughSession)]
    public void DecisionFollowsTheCurrentConnectionAudioMode(
        bool connected,
        bool? audioRedirectionDisabled,
        bool muted,
        int expected)
    {
        Assert.Equal(
            (AudioMuteAction)expected,
            AudioMutePolicy.Decide(connected, audioRedirectionDisabled, muted));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(true, false, null)]
    [InlineData(false, true, null)]
    [InlineData(true, null, true)]
    [InlineData(null, true, true)]
    [InlineData(false, null, false)]
    [InlineData(null, false, false)]
    [InlineData(null, null, null)]
    public void AudioReadbackUsesSingleAvailableValue(
        bool? secured,
        bool? advanced,
        bool? expected)
    {
        Assert.Equal(
            expected,
            RdpActiveXHost.ResolveAudioRedirectionDisabled(secured, advanced));
    }

    [Theory]
    [InlineData(3, 3, false, false, (int)AudioSessionMuteOutcome.Applied)]
    [InlineData(0, 0, false, false, (int)AudioSessionMuteOutcome.NoOwnedSessions)]
    [InlineData(3, 2, false, false, (int)AudioSessionMuteOutcome.Failed)]
    [InlineData(3, 3, true, false, (int)AudioSessionMuteOutcome.Failed)]
    [InlineData(3, 3, false, true, (int)AudioSessionMuteOutcome.Failed)]
    public void WasapiOutcomeDistinguishesNoSessionFromFailure(
        int processSessions,
        int appliedSessions,
        bool processFailed,
        bool discoveryIncomplete,
        int expected)
    {
        Assert.Equal(
            (AudioSessionMuteOutcome)expected,
            AudioSessionMute.DecideOutcome(
                processSessions,
                appliedSessions,
                processFailed,
                discoveryIncomplete));
    }

    [Fact]
    public void RestoringFromMutedStartOnlyReconnectsOnce()
    {
        // 静音模式启动：当前连接没有音频流，第一次恢复必须重连。
        var audioRedirectionDisabled = true;
        Assert.Equal(
            AudioMuteAction.UseReconnectFlow,
            AudioMutePolicy.Decide(true, audioRedirectionDisabled, false));

        // 重连时写入 AudioRedirectionMode=0，之后连接一直有音频流，
        // 反复静音/恢复都只走本机 WASAPI，不再重连。
        audioRedirectionDisabled = false;
        Assert.Equal(
            AudioMuteAction.ApplyThroughSession,
            AudioMutePolicy.Decide(true, audioRedirectionDisabled, true));
        Assert.Equal(
            AudioMuteAction.ApplyThroughSession,
            AudioMutePolicy.Decide(true, audioRedirectionDisabled, false));
        Assert.Equal(
            AudioMuteAction.ApplyThroughSession,
            AudioMutePolicy.Decide(true, audioRedirectionDisabled, true));
    }
}
