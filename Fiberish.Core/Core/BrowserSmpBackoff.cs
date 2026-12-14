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
    private int _soloLimit;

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
            // The time budget is checked only between slices. Reprobe soon
            // after the first burst, then amortize repeated rendezvous if
            // the workers continue to need synchronous owner services.
            _soloLimit = _soloLimit == 0 ? 8192 : Math.Min(1 << 20, _soloLimit * 4);
            _remaining = 32;
            _start = Stopwatch.GetTimestamp();
            _probingBurst = adaptive;
        }
        else _soloLimit = 0;
        _rounds = _shortServices = 0;
    }

    internal readonly int LimitSoloSlice(int instructions) =>
        _soloLimit == 0 ? instructions : Math.Min(instructions, _soloLimit);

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
