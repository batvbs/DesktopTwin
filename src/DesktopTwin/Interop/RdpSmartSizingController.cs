using System;

namespace DesktopTwin.Interop;

internal sealed class RdpSmartSizingController(
    Action<bool> apply,
    Action<Action> schedule,
    Action refresh)
{
    private bool? _appliedValue;
    private bool _refreshPending;
    private int _generation;

    internal bool Apply(bool enabled)
    {
        if (_appliedValue == enabled)
        {
            return false;
        }

        _appliedValue = null;
        apply(enabled);
        _appliedValue = enabled;
        return true;
    }

    internal void ScheduleRefresh()
    {
        if (_refreshPending)
        {
            return;
        }

        _refreshPending = true;
        var generation = _generation;
        try
        {
            schedule(() =>
            {
                if (generation != _generation)
                {
                    return;
                }

                _refreshPending = false;
                try
                {
                    refresh();
                }
                catch
                {
                    _appliedValue = null;
                    throw;
                }
            });
        }
        catch
        {
            _refreshPending = false;
            _appliedValue = null;
            throw;
        }
    }

    internal void Reset()
    {
        _generation++;
        _appliedValue = null;
        _refreshPending = false;
    }
}
