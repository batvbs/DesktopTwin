using DesktopTwin.Services;
using State = DesktopTwin.Services.ChildSessionEnvironmentCheck.TermsrvFileState;

namespace DesktopTwin.Tests;

public sealed class TermsrvRepairTests
{
    [Fact]
    public void HealthyOrUnverifiedFilesNeverStartRepair()
    {
        foreach (var state in new[] { new State(true, true, true, []), new State(true, false, false, []) })
        {
            var checks = 0;
            var repairs = 0;
            var result = EnvironmentFixer.RepairTermsrvIfNeeded(
                () => { checks++; return state; },
                () => { repairs++; throw new InvalidOperationException("Must not modify services or files."); },
                CancellationToken.None);
            Assert.Equal(1, checks);
            Assert.Equal(0, repairs);
            Assert.Equal(state.Verified, result.Success);
            Assert.NotEmpty(result.Message);
        }
    }

    [Fact]
    public void ConfirmedDamageOrMissingFileRunsOnlyOneRepairAndPreservesItsResult()
    {
        foreach (var state in new[] { new State(true, false, true, []), new State(false, false, false, []) })
        {
            var actions = new List<string>();
            var expected = new EnvironmentFixer.Result(false, "Repair was not confirmed.");
            var result = EnvironmentFixer.RepairTermsrvIfNeeded(
                () => { actions.Add("verify"); return state; },
                () => { actions.Add("repair"); return expected; }, CancellationToken.None);
            Assert.Equal(new[] { "verify", "repair" }, actions);
            Assert.Same(expected, result);
        }
    }

    [Fact]
    public void CancellationBeforeOrDuringVerificationCannotStartRepair()
    {
        foreach (var cancelBefore in new[] { true, false })
        {
            using var cancellation = new CancellationTokenSource();
            if (cancelBefore) cancellation.Cancel();
            var checks = 0;
            var repairs = 0;
            Assert.Throws<OperationCanceledException>(() => EnvironmentFixer.RepairTermsrvIfNeeded(
                () => { checks++; cancellation.Cancel(); return new State(true, false, true, []); },
                () => { repairs++; return new EnvironmentFixer.Result(true, "unexpected"); }, cancellation.Token));
            Assert.Equal(cancelBefore ? 0 : 1, checks);
            Assert.Equal(0, repairs);
        }
    }

    [Fact]
    public void FailedVerificationCannotFallThroughToRepair()
    {
        var failure = new InvalidOperationException("Verification failed.");
        var repairs = 0;
        var observed = Assert.Throws<InvalidOperationException>(() => EnvironmentFixer.RepairTermsrvIfNeeded(
            () => throw failure,
            () => { repairs++; return new EnvironmentFixer.Result(true, "unexpected"); }, CancellationToken.None));
        Assert.Same(failure, observed);
        Assert.Equal(0, repairs);
    }
}
