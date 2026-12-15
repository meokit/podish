#if PODISH_BROWSER_SYNC && FIBER_AARCH64_SMP
using System.Diagnostics;
using Fiberish.Cpu.Native;
using Reason = Fiberish.Cpu.Native.AArch64Native.DeferredReason;

namespace Fiberish.Core;

public partial class KernelScheduler
{
    internal readonly BrowserServiceProfile? BrowserServices =
        Environment.GetEnvironmentVariable("PODISH_BROWSER_SVC_PROFILE") == "1"
            ? new BrowserServiceProfile(MaxAArch64VirtualCpuCount) : null;

    // Scheduler-local. Workers only touch their own pinned row during a Browser round.
    internal sealed class BrowserServiceProfile(int lanes)
    {
        private const int Slots = AArch64Native.BrowserProfileSlots;
        // Native lanes write their rows directly for the whole pool lifetime.
        internal readonly ulong[] Counts = GC.AllocateArray<ulong>(lanes * Slots, pinned: true);
        private readonly (Engine? Cpu, uint Nr, string? Reason)[] _waiting = new (Engine?, uint, string?)[lanes];
        private readonly Dictionary<(int Nr, string Reason), Stats> _owner = new();
        private (FiberTask? Task, Stats? Stats) _dispatch;
        private long _joined, _serviceRounds, _serviceTicks, _unserved, _staleFaults;
        private long _ownerPendingReturns, _urgentDrains;

        internal sealed class Stats
        {
            internal long Calls, Driver, Pending, OwnerTicks, JoinTicks;
        }

        internal void Joined(long joined, int lane, FiberTask task, in AArch64Native.BrowserKernel kernel)
        {
            _joined = joined;
            _waiting[lane] = (task.CPU, kernel.DeferredNr, (Reason)kernel.DeferredReason switch
            {
                Reason.Disabled => task.SeccompFilters != null ? "filtered" : "ineligible",
                Reason.Output => "output",
                Reason.Futex => "futex",
                Reason.Descriptor => "descriptor",
                Reason.ReadSource => "source",
                Reason.Arguments => "unsupported",
                _ => "other"
            });
        }

        internal void EndRound()
        {
            if (_joined == 0) return;
            _serviceTicks += Stopwatch.GetTimestamp() - _joined;
            ++_serviceRounds;
            _joined = 0;
            // An earlier service can retire a sibling before it gets dispatched.
            foreach (var item in _waiting)
                if (item.Cpu != null) ++_unserved;
            Array.Clear(_waiting);
        }

        internal Scope Begin(FiberTask task, uint nr)
        {
            var start = Stopwatch.GetTimestamp();
            string reason = "solo";
            if (_joined != 0)
            {
                foreach (ref var item in _waiting.AsSpan())
                {
                    if (item.Cpu != task.CPU || item.Nr != nr) continue;
                    reason = item.Reason!;
                    item = default;
                    break;
                }
            }
            // Guest-controlled X8 cannot grow the dictionary without bound.
            var key = (nr < Slots ? (int)nr : -1, reason);
            if (!_owner.TryGetValue(key, out var stats))
                _owner.Add(key, stats = new());
            if (reason != "solo") stats.JoinTicks += start - _joined;
            var previous = _dispatch;
            _dispatch = (task, stats);
            return new(this, previous, stats, task, start);
        }

        // Only synchronous entry counts. An asynchronous completion cannot
        // charge the next task or count its original dispatch a second time.
        internal void MarkDriver(FiberTask task)
        {
            if (_dispatch.Task != task || _dispatch.Stats is not { } stats) return;
            ++stats.Driver;
            _dispatch = default;
        }

        internal readonly struct Scope(BrowserServiceProfile profile, (FiberTask?, Stats?) previous,
            Stats stats, FiberTask task, long start) : IDisposable
        {
            public void Dispose()
            {
                profile._dispatch = previous;
                stats.OwnerTicks += Stopwatch.GetTimestamp() - start;
                ++stats.Calls;
                if (task.PendingSyscall != null) ++stats.Pending;
            }
        }

        private static long Us(long ticks) => (long)(ticks * (1_000_000d / Stopwatch.Frequency));

        internal void RecordStaleFault() => ++_staleFaults;

        internal void OwnerPendingReturn() => ++_ownerPendingReturns;

        internal void UrgentDrain() => ++_urgentDrains;

        internal void Report()
        {
            for (var nr = 0; nr < Slots; ++nr)
            {
                ulong calls = 0;
                for (var i = nr; i < Counts.Length; i += Slots) calls += Counts[i];
                if (calls != 0)
                    Console.WriteLine($"[browser-svc] nr={nr} reason=direct calls={calls} owner_us=0 join_us=0 pending=0 driver=0");
            }
            foreach (var ((nr, reason), stats) in _owner)
                Console.WriteLine($"[browser-svc] nr={nr} reason={reason} calls={stats.Calls} owner_us={Us(stats.OwnerTicks)} join_us={Us(stats.JoinTicks)} pending={stats.Pending} driver={stats.Driver}");
            Console.WriteLine($"[browser-svc-rounds] rounds={_serviceRounds} joined_us={Us(_serviceTicks)} unserved={_unserved} stale_faults={_staleFaults}");
            Console.WriteLine($"[browser-svc-owner] pending_returns={_ownerPendingReturns} urgent_drains={_urgentDrains}");
            Array.Clear(Counts);
            _owner.Clear();
            _serviceRounds = _serviceTicks = _unserved = _staleFaults = 0;
            _ownerPendingReturns = _urgentDrains = 0;
        }
    }
}
#endif
