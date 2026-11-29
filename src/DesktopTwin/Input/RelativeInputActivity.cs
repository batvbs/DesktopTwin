using System;

namespace DesktopTwin.Input;

internal sealed class RelativeInputActivity(Action<bool> authorize, Action requestStatus, TimeProvider timeProvider)
{
    internal static readonly TimeSpan CaptureInterval = TimeSpan.FromMilliseconds(32);
    internal static readonly TimeSpan DiscoveryInterval = TimeSpan.FromMilliseconds(250);
    private long? _lastDiscovery;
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
            return;
        }
        if (!inputAvailable) return;
        if (_lastDiscovery is { } last && timeProvider.GetElapsedTime(last) < DiscoveryInterval) return;
        _lastDiscovery = timeProvider.GetTimestamp();
        requestStatus();
    }
}
