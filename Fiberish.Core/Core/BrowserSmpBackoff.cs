#if FIBER_AARCH64_SMP
using System.Diagnostics;

namespace Fiberish.Core;

// Owned by the scheduler. Count only real parallel rounds and opportunities
// to run peers. A burst of services can cost more to rendezvous than to run.
internal struct BrowserSmpBackoff
{
    private int _rounds, _shortServices, _remaining;
    private long _start;
    private bool _probingBurst;

    internal void Observe(uint longestUs, bool deferred, bool adaptive = false)
    {
        bool shortService = deferred && longestUs < 100;
        if (shortService) ++_shortServices;
        // After a service burst, two consecutive short probes are enough to
        // renew the pause. Any other result resumes the normal eight rounds,
        // including the probes already executed in that window.
        if (!shortService) _probingBurst = false;
        if (++_rounds < (_probingBurst ? 2 : 8)) return;
        if (_probingBurst || _shortServices >= 5)
        {
            _remaining = 32;
            _start = Stopwatch.GetTimestamp();
            _probingBurst = adaptive;
        }
        _rounds = _shortServices = 0;
    }

    internal bool TrySolo() => _remaining != 0 && TrySolo(Stopwatch.GetTimestamp() - _start);

    internal bool TrySolo(long elapsedTicks)
    {
        if (_remaining == 0) return false;
        // Re-probe after one normal pool time budget, even if a compute
        // workload replaces the service burst during the first solo slice.
        if (elapsedTicks >= Stopwatch.Frequency / 500)
        {
            _remaining = 0;
            return false;
        }
        --_remaining;
        return true;
    }
}
#endif
