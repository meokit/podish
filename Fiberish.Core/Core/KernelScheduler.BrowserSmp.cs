#if PODISH_BROWSER_SYNC && FIBER_AARCH64_SMP
using System.Runtime.ExceptionServices;
using Fiberish.Cpu.Native;
using Fiberish.Syscalls;

namespace Fiberish.Core;

public partial class KernelScheduler
{
    public static int BrowserCpuCount =>
        int.TryParse(Environment.GetEnvironmentVariable("PODISH_BROWSER_VCPUS"), out var n) && n is >= 1 and <= 4
            ? n : 1;

    private sealed class GuestVirtualCpus : IDisposable
    {
        private readonly KernelScheduler _scheduler;
        private nint _pool;
        private readonly bool _profile = Environment.GetEnvironmentVariable("PODISH_BROWSER_SMP_PROFILE") == "1";
        private readonly bool _direct = Environment.GetEnvironmentVariable("PODISH_BROWSER_RUST_SVC") != "0";
        private long _identities, _queries, _clocks, _fallbacks, _futexes, _parks, _wakes, _fdCalls;
        private long _dups, _closes, _preads, _crossCloses, _pageReads;
        private readonly NativeFutex?[] _borrowedTables;
        private readonly SyscallManager.SharedFdTable?[] _borrowedFds;
        private int _reportedJit, _reportedPeer;
        private long _installs, _reuses, _localReuses, _evictions, _repeated, _migrations;

        private BrowserSmpBackoff _backoff;
        private readonly bool _adaptive = Environment.GetEnvironmentVariable("PODISH_BROWSER_ADAPTIVE_BACKOFF") == "1";
        private long _rounds, _shortServices;
        private long _soloDispatches;

        public int LimitSoloSlice(int instructions) => _backoff.LimitSoloSlice(instructions);

        public bool TrySolo()
        {
            if (!_backoff.TrySolo()) return false;
            if (_profile) ++_soloDispatches;
            return true;
        }

        public void RecordLane(int preferred, int actual)
        {
            if (!_profile || preferred < 0) return;
            ++_repeated;
            if (preferred != actual) ++_migrations;
        }

        public GuestSlice[] Slices { get; }
        public (FiberTask Task, bool Stepping)[] Staged { get; }
        public bool FitsHostCpuCount => false; // Do not extend a browser slice past its dispatch budget.

        public GuestVirtualCpus(KernelScheduler scheduler, int count)
        {
            if (System.Runtime.CompilerServices.Unsafe.SizeOf<AArch64Native.BrowserSlice>() !=
                32 + AArch64Native.BrowserKernel.AbiSize)
                throw new InvalidOperationException("Unexpected Browser vCPU slice layout.");
            _scheduler = scheduler;
            _borrowedTables = new NativeFutex?[count];
            _borrowedFds = new SyscallManager.SharedFdTable?[count];
            Slices = new GuestSlice[count];
            Staged = new (FiberTask, bool)[count];
            for (int i = 0; i < count; ++i) Slices[i] = new GuestSlice(i);
            _pool = AArch64Native.CreateBrowserPool(count);
            if (_pool == 0) throw new InvalidOperationException("Cannot start Browser vCPU workers.");
        }

        public unsafe void Run(int count, bool allowContinuation)
        {
            var work = stackalloc AArch64Native.BrowserSlice[count];
            for (int i = 0; i < count; ++i)
            {
                var slice = Slices[i];
                var task = slice.Task;
                // Ptrace must observe each instruction through the normal owner step.
                work[i] = task == null || slice.Stepping || task.Ptrace != null
                    ? new() { Service = 2 }
                    : new() { State = task.CPU.State, Kernel = _direct ? task.CPU.PrepareBrowserKernel(task) : default };
            }
            // Amortize the Worker barrier on hot JIT loops. Stop earlier for
            // host IRQs, deferred services or two milliseconds of guest work.
            const uint instructions = 6_000_000;
            using var execution = _scheduler.BeginGuestExecution();
#if PODISH_BOOT_PROFILE
            var poolStart = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            // Only the owner accesses managed objects. Lease the actual per-kernel
            // tables until every lane has left Rust, including on a failed round.
            try
            {
                for (var i = 0; i < count; ++i)
                {
                    if (work[i].Kernel.Enabled == 0) continue;
                    var task = Slices[i].Task!;
                    var manager = task.Process.Syscalls;
                    var table = manager.Futex.NativeTable;
                    var acquired = false;
                    table.DangerousAddRef(ref acquired);
                    _borrowedTables[i] = table;
                    work[i].Kernel.FutexTable = (ulong)(nuint)table.DangerousGetHandle();
                    // Keep the base roots stable. Workers share temporary
                    // duplicates until the last borrow publishes survivors.
                    var fds = _borrowedFds[i] = manager.BorrowBrowserFdTable(task);
                    if (fds == null) continue;
                    work[i].Kernel.FdTable = (ulong)(nuint)fds.Identity;
                    work[i].Kernel.Nofile = SyscallManager.BrowserNoFileLimit(task);
                }
                if (AArch64Native.RunBrowserRound(_pool, work, count, instructions, 2000, execution.Stop) == 0)
                    throw new InvalidOperationException("Invalid Browser vCPU round.");
                for (var i = 0; i < count; ++i)
                    if (work[i].Kernel.FdHint >= 0)
                        _borrowedFds[i]?.RememberBrowserFd(work[i].Kernel.FdHint);
            }
            finally
            {
                ExceptionDispatchInfo? failure = null;
                for (var i = count - 1; i >= 0; --i)
                {
                    try { _borrowedFds[i]?.ReleaseBrowserBorrow(); }
                    catch (Exception error) { failure ??= ExceptionDispatchInfo.Capture(error); }
                    _borrowedFds[i] = null;
                    _borrowedTables[i]?.DangerousRelease();
                    _borrowedTables[i] = null;
                }
                failure?.Throw();
            }
#if PODISH_BOOT_PROFILE
            _scheduler._browserBootProfile?.RecordPool(poolStart, new ReadOnlySpan<AArch64Native.BrowserSlice>(work, count));
#endif
            uint longestUs = 0;
            bool deferred = false;
            for (int i = 0; i < count; ++i)
            {
                longestUs = Math.Max(longestUs, work[i].ElapsedUs);
                deferred |= Slices[i].Task != null && work[i].Service != 0;
                Slices[i].FinishBrowserSlice(work[i]);
                if (_profile)
                {
                    _identities += work[i].Kernel.Identities;
                    _queries += work[i].Kernel.Queries;
                    _clocks += work[i].Kernel.Clocks;
                    _futexes += work[i].Kernel.Futexes;
                    _fdCalls += work[i].Kernel.FdCalls;
                    _dups += work[i].Kernel.Dups;
                    _closes += work[i].Kernel.Closes;
                    _preads += work[i].Kernel.Preads;
                    _crossCloses += work[i].Kernel.CrossCloses;
                    _pageReads += work[i].Kernel.PageReads;
                    if (work[i].Kernel.Ticket != 0) ++_parks;
                    _wakes += work[i].Kernel.Woken;
                    if (work[i].Service == 1) ++_fallbacks;
                }
                if (!_profile || work[i].JitInstalls == 0) continue;
                _installs += work[i].JitInstalls;
                _reuses += work[i].JitPeerReuses;
                _localReuses += work[i].JitLocalReuses;
                _evictions += work[i].JitEvictions;
                if ((_reportedJit & (1 << i)) == 0)
                {
                    _reportedJit |= 1 << i;
                    Console.WriteLine($"[browser-smp] lane={i} jit_installed");
                }
                if ((_reportedPeer & (1 << i)) == 0 && work[i].JitPeerReuses > 0)
                {
                    _reportedPeer |= 1 << i;
                    Console.WriteLine($"[browser-smp] lane={i} jit_peer_reused");
                }
            }
            if (_profile)
            {
                ++_rounds;
                if (deferred && longestUs < 100) ++_shortServices;
            }
            _backoff.Observe(longestUs, deferred, _adaptive);
        }

        public void Dispose()
        {
            if (_pool == 0) return;
            AArch64Native.DestroyBrowserPool(_pool);
            _pool = 0;
            if (_profile)
            {
                Console.WriteLine($"[browser-smp] adaptive_backoff={(_adaptive ? 1 : 0)} rounds={_rounds} short_services={_shortServices}");
                Console.WriteLine($"[browser-smp] repeated={_repeated} migrations={_migrations} " +
                                  $"compiles={_installs - _reuses - _localReuses} peer_reuses={_reuses} local_reuses={_localReuses} evictions={_evictions} solo_dispatches={_soloDispatches} " +
                                  $"rust_identity={_identities} rust_queries={_queries} rust_clocks={_clocks} svc_deferred={_fallbacks} " +
                                  $"rust_futex={_futexes} rust_parks={_parks} rust_wakes={_wakes} rust_fd={_fdCalls} " +
                                  $"rust_dups={_dups} rust_closes={_closes} rust_preads={_preads} " +
                                  $"rust_cross_closes={_crossCloses} rust_page_reads={_pageReads}");
            }
        }
    }
}
#endif
