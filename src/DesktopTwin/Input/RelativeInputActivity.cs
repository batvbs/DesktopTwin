using System;

namespace DesktopTwin.Input;

internal sealed class RelativeInputActivity(Action<bool> authorize, Action requestStatus, TimeProvider timeProvider)
{
    internal static readonly TimeSpan CaptureInterval = TimeSpan.FromMilliseconds(32);
    internal static readonly TimeSpan DiscoveryInterval = TimeSpan.FromMilliseconds(250);
    private long? _lastDiscovery;
    private bool _discoveryFollowUpPending;
    internal TimeSpan? PollInterval { get; private set; }
    internal bool Authorized { get; private set; }

    internal void Update(bool foreground, bool captured, bool keysHeld, bool inputAvailable = true)
    {
        Authorized = foreground && inputAvailable && (captured || keysHeld);
        authorize(Authorized);
        PollInterval = foreground ? (Authorized ? CaptureInterval : DiscoveryInterval) : null;
        if (!foreground || Authorized)
        {
            _lastDiscovery = null;
            _discoveryFollowUpPending = false;
            return;
        }
        if (!inputAvailable)
        {
            _discoveryFollowUpPending = false;
            return;
        }
        if (_lastDiscovery is { } last)
        {
            var elapsed = timeProvider.GetElapsedTime(last);
            if (elapsed < DiscoveryInterval)
            {
                var due = _discoveryFollowUpPending && elapsed < CaptureInterval ? CaptureInterval : DiscoveryInterval;
                if (elapsed >= CaptureInterval) _discoveryFollowUpPending = false;
                // DispatcherTimer truncates fractional milliseconds; round up to avoid a zero-interval loop.
                PollInterval = TimeSpan.FromMilliseconds(Math.Max(1, Math.Ceiling((due - elapsed).TotalMilliseconds)));
                return;
            }
        }
        _lastDiscovery = timeProvider.GetTimestamp();
        _discoveryFollowUpPending = true;
        requestStatus();
        PollInterval = CaptureInterval;
    }
}
