using System;
using System.Drawing;

namespace DesktopTwin.Interop;

internal sealed class RdpDisplayRequestController(Action<RdpDisplaySettings> apply, TimeProvider timeProvider)
{
    internal static readonly TimeSpan ConfirmationTimeout = TimeSpan.FromSeconds(2);
    private RdpDisplaySettings? _accepted;
    private long _requestedAt;

    internal bool Request(RdpDisplaySettings settings, Size? reportedSize)
    {
        if (_accepted == settings && (reportedSize == settings.DesktopSize
            || timeProvider.GetElapsedTime(_requestedAt) < ConfirmationTimeout)) return false;

        _accepted = null;
        apply(settings);
        _accepted = settings;
        _requestedAt = timeProvider.GetTimestamp();
        return true;
    }

    internal void Reset() => _accepted = null;
}
