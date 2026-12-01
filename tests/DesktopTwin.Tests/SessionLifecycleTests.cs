using System.ComponentModel;
using System.Drawing;
using DesktopTwin.Contracts;
using DesktopTwin.Services;

namespace DesktopTwin.Tests;

public sealed class SessionLifecycleTests
{
    [Fact]
    public async Task ProgramLaunchUsesTheCapturedTargetAndArguments()
    {
        using var rig = new SessionTestRig();
        rig.Platform.SessionId = 17;
        rig.Settings.Update(s => s with { Launch = s.Launch with
        {
            TargetPath = @"C:\first.exe", TargetArguments = "--first", RunAsAdministrator = true
        }});
        var confirmed = rig.Settings.Current.Launch;
        rig.Settings.Update(s => s with { Launch = s.Launch with
        {
            TargetPath = @"C:\second.exe", TargetArguments = "--second"
        }});
        await rig.Service.LaunchTargetAsync(confirmed);
        var launched = Assert.Single(rig.Platform.Launches);
        Assert.Equal(@"C:\first.exe", launched.Path);
        Assert.Equal("--first", launched.Arguments);
        Assert.True(launched.Elevated);
    }

    [Fact]
    public async Task SettingsWriteFailureDoesNotPreventExplicitProgramLaunch()
    {
        using var rig = new SessionTestRig();
        rig.Platform.SessionId = 17;
        rig.Settings.Update(settings => settings with { Window = settings.Window with { SmallWindowMode = true } });
        var blocked = rig.Settings.SettingsPath + ".tmp";
        System.IO.Directory.CreateDirectory(blocked);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(rig.Settings.Flush);
            await rig.Service.LaunchProgramAsync("synthetic.exe", false);
            Assert.Equal("synthetic.exe", Assert.Single(rig.Platform.Launches).Path);
            Assert.False(System.IO.File.Exists(rig.Settings.SettingsPath));
        }
        finally { System.IO.Directory.Delete(blocked); }
        rig.Settings.Flush();
        Assert.True(System.IO.File.Exists(rig.Settings.SettingsPath));
    }

    [Fact]
    public async Task IdleAndConnectedSessionsDoNotPollAndDisconnectUpdatesImmediately()
    {
        using var rig = new SessionTestRig();
        var queries = rig.Platform.Queries;
        rig.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(queries, rig.Platform.Queries);
        Assert.Equal(0, rig.Time.TimerCount);
        var start = rig.Service.StartAsync();
        rig.Platform.SessionId = 17;
        rig.Platform.SessionActive = true;
        rig.View.Client.Login();
        await start;
        queries = rig.Platform.Queries;
        rig.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(queries, rig.Platform.Queries);
        Assert.Equal(0, rig.Time.TimerCount);
        rig.Platform.SessionId = null;
        rig.View.Client.ChangeConnectionState(0);
        Assert.Null(rig.Service.ChildSessionId);
        Assert.Equal(0, rig.Service.ConnectedState);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SynchronousArgumentAndAccessFailuresDoNotRetry(bool accessDenied)
    {
        using var rig = new SessionTestRig();
        rig.View.Client.ConnectError = accessDenied ? new UnauthorizedAccessException("denied") : new ArgumentException("invalid");
        await rig.Service.StartAsync();
        rig.Advance(TimeSpan.FromMinutes(3));
        Assert.Single(rig.View.Client.Connections);
        Assert.Equal(0, rig.Time.TimerCount);
        Assert.Contains(accessDenied ? "denied" : "invalid", rig.Service.StatusText);
    }

    [Fact]
    public async Task ConcurrentStartsShareOneConnection()
    {
        using var rig = new SessionTestRig();
        var first = rig.Service.StartAsync();
        var second = rig.Service.StartAsync();
        Assert.Same(first, second);
        Assert.Single(rig.View.Client.Connections);
        Assert.False(first.IsCompleted);
        rig.Platform.SessionId = 17;
        rig.View.Client.Login();
        await first;
    }

    [Fact]
    public async Task ConnectedActiveSessionDoesNotReconnect()
    {
        using var rig = new SessionTestRig();
        var start = rig.Service.StartAsync();
        rig.Platform.SessionId = 17;
        rig.Platform.SessionActive = true;
        rig.View.Client.Login();
        await start;
        await rig.Service.StartAsync();
        Assert.Single(rig.View.Client.Connections);
    }

    [Fact]
    public async Task ExpiredStartAfterLogoffCannotEnableOrConnect()
    {
        using var rig = new SessionTestRig();
        var generation = rig.Service.StartGeneration;
        await rig.Service.LogoffAndHideAsync();
        await rig.Service.StartAsync(generation);
        Assert.Equal(generation + 1, rig.Service.StartGeneration);
        Assert.Equal(0, rig.Platform.EnableCalls);
        Assert.Empty(rig.View.Client.Connections);
    }

    [Fact]
    public async Task ExpiredStartCannotJoinNewGeneration()
    {
        using var rig = new SessionTestRig();
        var generation = rig.Service.StartGeneration;
        var old = rig.Service.StartAsync();
        await rig.Service.LogoffAndHideAsync();
        await old;
        var replacement = rig.Service.StartAsync();
        var expired = rig.Service.StartAsync(generation);
        Assert.True(expired.IsCompletedSuccessfully);
        Assert.False(replacement.IsCompleted);
        rig.View.Client.Login();
        await replacement;
        Assert.Equal(2, rig.View.Client.Connections.Count);
    }

    [Fact]
    public async Task OldInitialRetryCannotClearReplacementAttempt()
    {
        using var rig = new SessionTestRig();
        var first = rig.Service.StartAsync();
        rig.View.Client.Fail();
        rig.Time.Advance(TimeSpan.FromSeconds(4));
        await rig.Service.LogoffAndHideAsync();
        await first;
        var replacement = rig.Service.StartAsync();
        rig.Dispatcher.Drain();
        Assert.False(replacement.IsCompleted);
        Assert.Equal(2, rig.View.Client.Connections.Count);
        rig.View.Client.Login();
        await replacement;
    }

    [Fact]
    public async Task InitialRetryGetsAFreshDeadline()
    {
        using var rig = new SessionTestRig();
        var failures = 0;
        rig.Service.ConnectionFailed += (_, _) => failures++;
        var start = rig.Service.StartAsync();
        rig.Advance(TimeSpan.FromSeconds(59));
        rig.View.Client.Fail();
        rig.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(2, rig.View.Client.Connections.Count);
        rig.Advance(TimeSpan.FromSeconds(1));
        Assert.False(start.IsCompleted);
        Assert.Equal(0, failures);
        rig.View.Client.Login();
        await start;
    }

    [Fact]
    public async Task SettingsCoalesceWhileDisconnectingAndUseTheLatestConfiguration()
    {
        using var rig = new SessionTestRig();
        var start = rig.Service.StartAsync();
        rig.Platform.SessionId = 17;
        rig.View.Client.Login();
        await start;
        rig.View.Client.DisconnectImmediately = false;
        var audioApplied = 0;
        var shortcutsApplied = 0;
        rig.Service.AudioReconnectCompleted += (_, _) => audioApplied++;
        rig.Service.SystemShortcutsReconnectCompleted += (_, _) => shortcutsApplied++;
        Assert.True(rig.Service.SetAudioMuted(true));
        Assert.True(rig.Service.SetSendSystemShortcutsToRemote(false));
        rig.Service.SetDesktopSize(1600, 900);
        Assert.Single(rig.View.Client.Connections);
        Assert.Equal(1, rig.View.Client.DisconnectCalls);
        rig.View.Client.ConnectedState = 0;
        rig.Advance(TimeSpan.FromMilliseconds(200));
        Assert.Equal(new Size(1600, 900), rig.View.Client.Connections[1]);
        Assert.True(rig.View.Client.AudioMuted);
        Assert.False(rig.View.Client.RemoteShortcuts);
        Assert.Equal(0, audioApplied);
        rig.View.Client.Login();
        rig.View.Client.Login();
        Assert.Equal(1, audioApplied);
        Assert.Equal(1, shortcutsApplied);
    }

    [Fact]
    public async Task MissingSettingsReconnectCallbackExpiresOnceAndPreservesPendingSettings()
    {
        using var rig = new SessionTestRig();
        var start = rig.Service.StartAsync();
        rig.Platform.SessionId = 17;
        rig.View.Client.Login();
        await start;
        var failures = 0;
        var applied = 0;
        rig.Service.ConnectionFailed += (_, _) => failures++;
        rig.Service.AudioReconnectCompleted += (_, _) => applied++;
        rig.View.Client.DisconnectImmediately = false;
        rig.Service.SetAudioMuted(true);
        rig.Advance(TimeSpan.FromSeconds(60));
        rig.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(1, failures);
        Assert.Equal(0, applied);
        rig.View.Client.ConnectedState = 0;
        rig.Platform.SessionActive = false;
        var replacement = rig.Service.StartAsync();
        rig.View.Client.Login();
        await replacement;
        Assert.Equal(1, applied);
        Assert.True(rig.Service.AudioMuted);
    }

    [Fact]
    public void PendingSettingsForNextConnectionAreNotAnActiveReconnect()
    {
        using var rig = new SessionTestRig();
        Assert.False(rig.Service.SetAudioMuted(true));
        Assert.Empty(rig.View.Client.Connections);
        rig.Advance(TimeSpan.FromMinutes(3));
        Assert.True(rig.Service.AudioMuted);
    }

    [Fact]
    public async Task ExitJoinsTheAcceptedRequestWithoutWaitingForWindowsCleanup()
    {
        using var rig = new SessionTestRig();
        rig.Platform.SessionId = 17;
        var request = new TaskCompletionSource<uint?>();
        rig.Platform.LogoffRequest = request.Task;
        var cleanup = rig.Service.LogoffAndHideAsync();
        var firstExit = rig.Service.RequestLogoffForExitAsync();
        var secondExit = rig.Service.RequestLogoffForExitAsync();
        Assert.False(firstExit.IsCompleted);
        request.SetResult(17);
        await Task.WhenAll(firstExit, secondExit);
        Assert.False(cleanup.IsCompleted);
        Assert.Equal(new uint[] { 17 }, rig.Platform.Logoffs);
        await rig.Service.StartAsync();
        Assert.Empty(rig.View.Client.Connections);
        rig.Service.Dispose();
        Assert.Single(rig.Platform.Logoffs);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cleanup);
    }

    [Fact]
    public async Task ExitDoesNotTreatRejectedLogoffRequestAsAccepted()
    {
        using var rig = new SessionTestRig();
        rig.Platform.SessionId = 17;
        var request = new TaskCompletionSource<uint?>();
        rig.Platform.LogoffRequest = request.Task;
        var exit = rig.Service.RequestLogoffForExitAsync();
        request.SetException(new Win32Exception(5));
        await Assert.ThrowsAsync<Win32Exception>(() => exit);
    }

    [Fact]
    public async Task FailedSessionQueryDoesNotLogOffOrReportNoSession()
    {
        using var rig = new SessionTestRig();
        rig.Platform.SessionQueryError = new Win32Exception(5);
        await Assert.ThrowsAsync<Win32Exception>(() => rig.Service.LogoffAndHideAsync());
        Assert.Throws<Win32Exception>(() => rig.Service.CaptureSession());
        Assert.Empty(rig.Platform.Logoffs);
        rig.Platform.SessionQueryError = null;
    }

    [Fact]
    public async Task TimedOutLogoffCannotBeRetriedWhileTheNativeRequestIsPending()
    {
        using var rig = new SessionTestRig();
        rig.Platform.SessionId = 17;
        var native = new TaskCompletionSource<uint?>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Platform.LogoffRequest = native.Task;
        var exit = rig.Service.RequestLogoffForExitAsync();
        rig.Advance(TimeSpan.FromSeconds(15));
        await Assert.ThrowsAsync<TimeoutException>(() => exit);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Service.LogoffAndHideAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Service.StartAsync());
        Assert.Single(rig.Platform.Logoffs);
        rig.Platform.SessionId = null;
        native.SetResult(17);
        var start = rig.Service.StartAsync();
        rig.View.Client.Login();
        await start;
        Assert.Single(rig.View.Client.Connections);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcceptedLogoffBlocksReuseUntilTheOldSessionDisappears(bool acceptedAfterRequestTimeout)
    {
        using var rig = new SessionTestRig();
        rig.Platform.SessionId = 17;
        var native = new TaskCompletionSource<uint?>();
        rig.Platform.LogoffRequest = acceptedAfterRequestTimeout ? native.Task : Task.FromResult<uint?>(17);
        var logoff = rig.Service.LogoffAndHideAsync();
        rig.Advance(TimeSpan.FromSeconds(15));
        await Assert.ThrowsAsync<TimeoutException>(() => logoff);
        if (acceptedAfterRequestTimeout) native.SetResult(17);

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Service.StartAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Service.LaunchProgramAsync("synthetic.exe", false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Service.LogoffAndHideAsync());
        Assert.Empty(rig.View.Client.Connections);
        Assert.Empty(rig.Platform.Launches);
        Assert.Single(rig.Platform.Logoffs);

        rig.Platform.SessionId = null;
        var start = rig.Service.StartAsync();
        rig.View.Client.Login();
        await start;
        Assert.Single(rig.View.Client.Connections);
    }

    [Fact]
    public async Task ExitMayJoinLateAcceptedLogoffWithoutSendingItAgain()
    {
        using var rig = new SessionTestRig();
        rig.Platform.SessionId = 17;
        var native = new TaskCompletionSource<uint?>();
        rig.Platform.LogoffRequest = native.Task;
        var logoff = rig.Service.LogoffAndHideAsync();
        rig.Advance(TimeSpan.FromSeconds(15));
        await Assert.ThrowsAsync<TimeoutException>(() => logoff);
        native.SetResult(17);
        await rig.Service.RequestLogoffForExitAsync();
        rig.Platform.SessionId = 18;
        await rig.Service.StartAsync();
        Assert.Empty(rig.View.Client.Connections);
        await rig.Service.RequestLogoffForExitAsync();
        rig.Service.Dispose();
        Assert.Single(rig.Platform.Logoffs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateLogoffFailureOrReplacementSessionAllowsAStart(bool replacement)
    {
        using var rig = new SessionTestRig();
        rig.Platform.SessionId = 17;
        var native = new TaskCompletionSource<uint?>();
        rig.Platform.LogoffRequest = native.Task;
        var logoff = rig.Service.LogoffAndHideAsync();
        rig.Advance(TimeSpan.FromSeconds(15));
        await Assert.ThrowsAsync<TimeoutException>(() => logoff);
        if (replacement)
        {
            rig.Platform.SessionId = 18;
            native.SetResult(17);
        }
        else
        {
            native.SetException(new Win32Exception(5));
        }
        var start = rig.Service.StartAsync();
        rig.View.Client.Login();
        await start;
        Assert.Single(rig.View.Client.Connections);
        rig.Platform.SessionId = null;
    }

    [Fact]
    public async Task ExpectedSessionMismatchDoesNotCancelTheCurrentStartOrLogoffAReplacement()
    {
        using var rig = new SessionTestRig();
        var start = rig.Service.StartAsync();
        var generation = rig.Service.StartGeneration;
        rig.Platform.SessionId = 18;
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Service.LogoffAndHideAsync(17));
        Assert.Equal(generation, rig.Service.StartGeneration);
        Assert.Empty(rig.Platform.Logoffs);
        Assert.False(start.IsCompleted);
        rig.View.Client.Login();
        await start;
    }

    [Theory]
    [InlineData(true, 17)]
    [InlineData(false, 17)]
    [InlineData(true, -1)]
    [InlineData(false, -1)]
    public async Task ConfirmedOperationsRejectAReplacementOrNewSession(bool exit, int priorId)
    {
        using var rig = new SessionTestRig();
        uint? confirmed = priorId < 0 ? null : (uint)priorId;
        var snapshot = new ChildSessionService.SessionSnapshot(confirmed, rig.Service.StartGeneration);
        rig.Platform.SessionId = 18;
        var generation = rig.Service.StartGeneration;
        if (exit)
            await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Service.RequestLogoffForExitAsync(snapshot));
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Service.LogoffConfirmedSessionAsync(snapshot));
        Assert.Empty(rig.Platform.Logoffs);
        Assert.Equal(generation, rig.Service.StartGeneration);
        rig.Platform.SessionId = null;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfirmationCannotJoinAnotherSessionsPendingLogoff(bool exit)
    {
        using var rig = new SessionTestRig();
        rig.Platform.SessionId = 17;
        var native = new TaskCompletionSource<uint?>();
        rig.Platform.LogoffRequest = native.Task;
        var first = rig.Service.LogoffAndHideAsync(17);
        rig.Platform.SessionId = 18;
        var snapshot = rig.Service.CaptureSession();
        if (exit)
            await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Service.RequestLogoffForExitAsync(snapshot));
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Service.LogoffConfirmedSessionAsync(snapshot));
        native.SetResult(17);
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new uint[] { 17 }, rig.Platform.Logoffs);
        rig.Platform.SessionId = null;
    }

    [Fact]
    public async Task ExitWithNoSessionCancelsAnyNewStart()
    {
        using var rig = new SessionTestRig();
        await rig.Service.RequestLogoffForExitAsync(rig.Service.CaptureSession());
        await rig.Service.StartAsync();
        Assert.Empty(rig.View.Client.Connections);
    }

    [Fact]
    public async Task DisableChildSessionsRejectsAReplacementOrPendingConnection()
    {
        using var rig = new SessionTestRig();
        rig.Platform.SessionId = 18;
        Assert.Throws<InvalidOperationException>(rig.Service.DisableChildSessionsFeature);
        rig.Platform.SessionId = null;
        var start = rig.Service.StartAsync();
        Assert.Throws<InvalidOperationException>(rig.Service.DisableChildSessionsFeature);
        Assert.Equal(0, rig.Platform.DisableCalls);
        await rig.Service.LogoffAndHideAsync();
        await start;
        rig.Service.DisableChildSessionsFeature();
        Assert.Equal(1, rig.Platform.DisableCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfirmationDoesNotAuthorizeAReusedSessionId(bool exit)
    {
        using var rig = new SessionTestRig();
        rig.Platform.SessionId = 17;
        var snapshot = rig.Service.CaptureSession();
        await rig.Service.LogoffAndHideAsync();
        rig.Platform.SessionId = 17;
        if (exit)
            await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Service.RequestLogoffForExitAsync(snapshot));
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Service.LogoffConfirmedSessionAsync(snapshot));
        Assert.Single(rig.Platform.Logoffs);
        rig.Platform.SessionId = null;
    }

    [Fact]
    public async Task LogoffCancelsQueuedLaunchWithoutWaitingForTheNativeLaunchToFinish()
    {
        using var rig = new SessionTestRig();
        rig.Platform.SessionId = 17;
        var nativeLaunch = new TaskCompletionSource();
        rig.Platform.Launch = nativeLaunch.Task;
        var first = rig.Service.LaunchProgramAsync("synthetic-first.exe", false);
        var second = rig.Service.LaunchProgramAsync("synthetic-second.exe", false);
        await rig.Service.LogoffAndHideAsync();
        await second;
        Assert.True(rig.Platform.LaunchCancellation.IsCancellationRequested);
        Assert.Single(rig.Platform.Launches);
        nativeLaunch.SetResult();
        await first;
        Assert.Equal(new uint[] { 17 }, rig.Platform.Logoffs);
    }

    [Fact]
    public async Task HiddenWindowStaysHiddenAndStatusQueueIsBoundedDuringBusyUi()
    {
        using var rig = new SessionTestRig();
        rig.Service.ShowWindow();
        rig.Service.HideWindow();
        var start = rig.Service.StartAsync();
        Assert.False(rig.View.IsVisible);
        Assert.Equal(1, rig.View.ShowCalls);
        rig.Time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(0, rig.Dispatcher.QueuedCount);
        rig.Dispatcher.Drain();
        rig.View.Client.Login();
        await start;
        rig.Service.Dispose();
        rig.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(0, rig.Time.TimerCount);
        Assert.Equal(1, rig.View.CloseCalls);
        Assert.Throws<ObjectDisposedException>(() => rig.Service.ShowWindow());
    }

}
