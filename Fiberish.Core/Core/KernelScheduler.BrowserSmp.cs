#if PODISH_BROWSER_SYNC && FIBER_AARCH64_SMP
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Fiberish.Cpu.Native;
using Fiberish.Memory;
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
        private bool _roundActive;
        private bool _disposePending;
        private readonly AArch64Native.BrowserSlice[] _work;
        private readonly AArch64Native.BrowserSlice[] _candidates;
        private readonly AArch64Native.BrowserLeasePlan[] _leasePlan;
        private readonly bool _profile = Environment.GetEnvironmentVariable("PODISH_BROWSER_SMP_PROFILE") == "1";
        private readonly bool _stopTrace;
        private long _identities, _queries, _clocks, _fallbacks, _futexes, _parks, _wakes, _fdCalls;
        private long _dups, _closes, _reads, _preads, _crossCloses, _pageReads;
        private readonly NativeFutex?[] _borrowedTables;
        private readonly SyscallManager.SharedFdTable?[] _borrowedFds;
        private readonly BrowserLeases _browserLeases;
        private int _reportedJit, _reportedPeer;
        private long _installs, _reuses, _localReuses, _evictions, _repeated, _migrations;

        public void RecordLane(int preferred, int actual)
        {
            if (!_profile || preferred < 0) return;
            ++_repeated;
            if (preferred != actual) ++_migrations;
        }

        public GuestSlice[] Slices { get; }
        public (FiberTask Task, bool Stepping)[] Staged { get; }
        public bool FitsHostCpuCount => false; // Bounded pure-BUDGET continuation runs as fresh Rust tracked jobs.

        public GuestVirtualCpus(KernelScheduler scheduler, int count)
        {
            AArch64Native.ValidateBrowserLeasePlanAbi();
            _scheduler = scheduler;
            _borrowedTables = new NativeFutex?[count];
            _borrowedFds = new SyscallManager.SharedFdTable?[count];
            _browserLeases = new BrowserLeases(_profile);
            Slices = new GuestSlice[count];
            Staged = new (FiberTask, bool)[count];
            for (int i = 0; i < count; ++i) Slices[i] = new GuestSlice(i);
            _work = GC.AllocateArray<AArch64Native.BrowserSlice>(count, pinned: true);
            _candidates = GC.AllocateArray<AArch64Native.BrowserSlice>(AArch64Native.BrowserLeasePlan.MaxLanes,
                pinned: true);
            _leasePlan = GC.AllocateArray<AArch64Native.BrowserLeasePlan>(1, pinned: true);
            _pool = AArch64Native.CreateBrowserPool(count);
            if (_pool == 0) throw new InvalidOperationException("Cannot start Browser vCPU workers.");
            _stopTrace = TryEnableStopTrace(_pool);
        }

        private static bool TryEnableStopTrace(nint pool)
        {
            if (!GuestStopTrace.EnabledFromEnvironment()) return false;
            try
            {
                return AArch64Native.SetBrowserStopTraceV1(pool, 1) == 1;
            }
            catch
            {
                return false;
            }
        }

        private unsafe void ReportStopTrace(ulong ticket)
        {
            if (!_stopTrace || _pool == 0 || ticket == 0) return;
            try
            {
                var snapshot = default(GuestStopTraceV1);
                if (AArch64Native.BrowserStopTraceV1(_pool, ticket, &snapshot, GuestStopTraceV1.AbiSize) != 1)
                    return;
                if (!GuestStopTrace.Validate(in snapshot, ticket))
                    return;
                GuestStopTrace.WriteBrowser(in snapshot);
            }
            catch
            {
                // Diagnostic snapshot errors must not alter drain or cleanup proof.
            }
        }

        private void CollectMemoryContexts(out MemoryRuntimeContext? first, out MemoryRuntimeContext[]? extra)
        {
            first = null;
            extra = null;
            for (var index = 0; index < Slices.Length; ++index)
            {
                if (Slices[index].Task is not { } task) continue;
                var context = task.CPU.MemoryContext;
                if (first == null)
                {
                    first = context;
                    continue;
                }
                if (ReferenceEquals(first, context)) continue;
                if (extra == null)
                {
                    extra = [context];
                    continue;
                }
                var found = false;
                for (var i = 0; i < extra.Length; ++i)
                    if (ReferenceEquals(extra[i], context)) { found = true; break; }
                if (found) continue;
                Array.Resize(ref extra, extra.Length + 1);
                extra[^1] = context;
            }
        }

        internal MemoryLifetimeScope EnterGuestScope(MemoryRuntimeContext? extraContext = null)
        {
            CollectMemoryContexts(out var first, out var extra);
            if (extraContext != null)
            {
                if (first == null) first = extraContext;
                else if (!ReferenceEquals(first, extraContext))
                {
                    if (extra == null) extra = [extraContext];
                    else
                    {
                        var found = false;
                        for (var i = 0; i < extra.Length; ++i)
                            if (ReferenceEquals(extra[i], extraContext)) { found = true; break; }
                        if (!found)
                        {
                            Array.Resize(ref extra, extra.Length + 1);
                            extra[^1] = extraContext;
                        }
                    }
                }
            }
            return MemoryLifetimeScope.Enter(first, extra);
        }

        private static unsafe T* Pointer<T>(T[] array) where T : unmanaged =>
            array.Length == 0 ? null : (T*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(array));

        public unsafe void Run(int count, bool allowContinuation, GuestRenewalWindow renewalWindow)
        {
            if (_roundActive)
                throw new InvalidOperationException("A Browser vCPU round is already active.");
            if (_pool == 0 || _disposePending)
                throw new ObjectDisposedException(nameof(GuestVirtualCpus));
            _roundActive = true;
            try
            {
                RunRound(count, allowContinuation, renewalWindow);
            }
            finally
            {
                _roundActive = false;
                if (_disposePending)
                {
                    _disposePending = false;
                    DisposeCore();
                }
            }
        }

        private bool OwnerNeedsUrgentDrain() =>
            _scheduler.HasPendingHostCallbackWork ||
            !_scheduler.Running ||
            _scheduler._urgentGuestStop ||
            _scheduler.TimerSystem.HasLiveTimerDueWithinTwoTicks();

        private static bool BrowserPrimaryRequestsEligible(AArch64Native.BrowserSlice[] work, int count)
        {
            if (count < 2 || count != work.Length) return false;
            for (var index = 0; index < count; ++index)
            {
                var slice = work[index];
                if (slice.State == 0 || slice.Service != 0 || slice.Kernel.Enabled != 1 ||
                    slice.ContinuationLimit == 0)
                    return false;
            }
            return true;
        }

        private bool DrainBrowserRound(ulong ticket, BrowserServiceProfile? profile)
        {
            profile?.UrgentDrain();
            int status;
            try
            {
                status = AArch64Native.AdvanceBrowserRound(_pool, ticket, AArch64Native.BrowserAdvanceDrain);
            }
            catch (Exception error)
            {
                // Mode 2 is the final proof that no lane still borrows managed
                // state. Unwinding after a failed drain could release grants or
                // collect pinned roots while native workers are still active.
                Environment.FailFast(
                    "Browser vCPU emergency mode 2 drain threw; failing closed to avoid native use-after-free: " +
                    error.Message);
                return false;
            }
            if (status == AArch64Native.BrowserAdvanceSuccess) return true;
            if (status == AArch64Native.BrowserAdvanceFailed) return false;
            Environment.FailFast(
                $"Browser vCPU emergency mode 2 drain returned nonterminal status {status}; failing closed to avoid native use-after-free.");
            return false;
        }

        private unsafe void RunRound(int count, bool allowContinuation, GuestRenewalWindow renewalWindow)
        {
            var work = _work;
            var candidates = _candidates;
            var leasePlan = _leasePlan;
            if ((uint)count > (uint)work.Length)
                throw new ArgumentOutOfRangeException(nameof(count));
            // Reused pinned slots are cleared so shorter rounds cannot retain stale state.
            Array.Clear(work);
            Array.Clear(candidates);
            leasePlan[0] = default;
            var workPtr = Pointer(work);
            var candidatesPtr = Pointer(candidates);
            var planPtr = Pointer(leasePlan);
            for (int i = 0; i < count; ++i)
            {
                var slice = Slices[i];
                var task = slice.Task;
                // Ptrace must observe each instruction through the normal owner step.
                work[i] = task == null || slice.Stepping || task.Ptrace != null
                    ? new() { Service = 2 }
                    : new()
                    {
                        State = task.CPU.State,
                        Kernel = task.CPU.PrepareBrowserKernel(task),
                        ContinuationLimit = AArch64Native.BrowserBudgetContinuationLimit
                    };
            }
            // Amortize the Worker barrier on hot JIT loops. Stop earlier for
            // host IRQs, deferred services or two milliseconds of guest work.
            const uint instructions = 6_000_000;
            CollectMemoryContexts(out var memoryContext, out var extraContexts);
            using var execution = _scheduler.BeginGuestExecution(memoryContext: memoryContext,
                additionalContexts: extraContexts);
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
                var profile = _scheduler.BrowserServices;
                var counts = profile?.Counts;
                var counters = counts == null
                    ? null
                    : (ulong*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(counts));
                if (counters != null)
                    for (var i = 0; i < count; ++i)
                        work[i].Kernel.ProfileCounts = (ulong)(nuint)(counters + i * AArch64Native.BrowserProfileSlots);
                var planActive = _browserLeases.Begin(_scheduler, Slices, count, workPtr, candidatesPtr, planPtr);
                var renewal = new GuestRenewalPolicy(
                    !planActive &&
                    _scheduler.CanRenewAArch64Round(Slices, count, work.Length) &&
                    BrowserPrimaryRequestsEligible(work, count),
                    renewalWindow);
                var renewing = renewal.Eligible && _scheduler.OwnerAllowsGuestRenewal(renewal.Window);
                var roundSucceeded = false;
                var terminal = true;
                ulong ticket = 0;
                try
                {
                    ticket = AArch64Native.BeginBrowserRound(_pool, workPtr, count, instructions, 2000,
                        execution.Stop, planActive ? planPtr : null);
                    if (ticket == 0)
                        throw new InvalidOperationException("Invalid Browser vCPU round.");
                    terminal = false;
                    while (true)
                    {
                        var mode = renewing
                            ? AArch64Native.BrowserAdvanceWaitRenewOne
                            : AArch64Native.BrowserAdvanceWait;
                        var status = AArch64Native.AdvanceBrowserRound(_pool, ticket, mode);
                        if (status == AArch64Native.BrowserAdvanceSuccess)
                        {
                            terminal = true;
                            roundSucceeded = true;
                            break;
                        }
                        if (status == AArch64Native.BrowserAdvanceFailed)
                        {
                            terminal = true;
                            throw new InvalidOperationException("Invalid Browser vCPU round.");
                        }
                        if (status is not (AArch64Native.BrowserAdvancePending or AArch64Native.BrowserAdvanceProgress))
                            throw new InvalidOperationException("Invalid Browser vCPU advance.");
                        if (mode == AArch64Native.BrowserAdvanceWaitRenewOne &&
                            status == AArch64Native.BrowserAdvanceProgress)
                            _scheduler.RecordGuestRenewalAdvance();
                        profile?.OwnerPendingReturn();
                        if (renewing)
                        {
                            if (_scheduler.OwnerAllowsGuestRenewal(renewal.Window))
                                continue;
                            AArch64Native.RequestUrgentRoundStop(execution.Stop);
                            roundSucceeded = DrainBrowserRound(ticket, profile);
                            terminal = true;
                            if (!roundSucceeded)
                                throw new InvalidOperationException("Invalid Browser vCPU round.");
                            break;
                        }
                        if (OwnerNeedsUrgentDrain())
                        {
                            AArch64Native.RequestUrgentRoundStop(execution.Stop);
                            roundSucceeded = DrainBrowserRound(ticket, profile);
                            terminal = true;
                            if (!roundSucceeded)
                                throw new InvalidOperationException("Invalid Browser vCPU round.");
                            break;
                        }
                    }
                }
                finally
                {
                    if (!terminal)
                    {
                        try { AArch64Native.RequestUrgentRoundStop(execution.Stop); }
                        catch { /* emergency mode 2 drain still must run */ }
                        roundSucceeded = DrainBrowserRound(ticket, profile);
                        terminal = true;
                    }
                    try
                    {
                        _browserLeases.End(_scheduler, Slices, count, workPtr, candidatesPtr, planPtr, roundSucceeded);
                    }
                    finally
                    {
                        GC.KeepAlive(counts);
                        GC.KeepAlive(work);
                        GC.KeepAlive(candidates);
                        GC.KeepAlive(leasePlan);
                        if (terminal && ticket != 0)
                            ReportStopTrace(ticket);
                    }
                }
                if (profile != null)
                {
                    var joined = System.Diagnostics.Stopwatch.GetTimestamp();
                    for (var i = 0; i < count; ++i)
                        if (work[i].Service == 1)
                            profile.Joined(joined, i, Slices[i].Task!, work[i].Kernel);
                    foreach (var leased in _browserLeases.Completions)
                        if (leased.Result.Service == 1)
                            profile.Joined(joined, leased.Lane, leased.Task, leased.Result.Kernel);
                }
                for (var i = 0; i < count; ++i)
                {
                    if (work[i].Kernel.FdHint >= 0)
                        _borrowedFds[i]?.RememberBrowserFd(work[i].Kernel.FdHint);
                    if (work[i].Kernel.DeferredNr == 67) // AArch64 pread64
                        _borrowedFds[i]?.TakeBrowserRead(Slices[i].Task!);
                }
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
            _scheduler._browserBootProfile?.RecordPool(poolStart,
                new ReadOnlySpan<AArch64Native.BrowserSlice>(work, 0, count));
#endif
            for (int i = 0; i < count; ++i)
            {
                Slices[i].FinishBrowserSlice(work[i]);
                AccountBrowserSlice(i, work[i]);
            }
            foreach (var leased in _browserLeases.Completions)
                AccountBrowserSlice(leased.Lane, leased.Result);
        }

        private void AccountBrowserSlice(int lane, in AArch64Native.BrowserSlice result)
        {
            if (_profile)
            {
                _identities += result.Kernel.Identities;
                _queries += result.Kernel.Queries;
                _clocks += result.Kernel.Clocks;
                _futexes += result.Kernel.Futexes;
                _fdCalls += result.Kernel.FdCalls;
                _dups += result.Kernel.Dups;
                _closes += result.Kernel.Closes;
                _reads += result.Kernel.Reads;
                _preads += result.Kernel.Preads;
                _crossCloses += result.Kernel.CrossCloses;
                _pageReads += result.Kernel.PageReads;
                if (result.Kernel.Ticket != 0) ++_parks;
                _wakes += result.Kernel.Woken;
                if (result.Service == 1) ++_fallbacks;
            }
            if (!_profile || result.JitInstalls == 0) return;
            _installs += result.JitInstalls;
            _reuses += result.JitPeerReuses;
            _localReuses += result.JitLocalReuses;
            _evictions += result.JitEvictions;
            if ((_reportedJit & (1 << lane)) == 0)
            {
                _reportedJit |= 1 << lane;
                Console.WriteLine($"[browser-smp] lane={lane} jit_installed");
            }
            if ((_reportedPeer & (1 << lane)) == 0 && result.JitPeerReuses > 0)
            {
                _reportedPeer |= 1 << lane;
                Console.WriteLine($"[browser-smp] lane={lane} jit_peer_reused");
            }
        }

        public ArraySegment<BrowserLeaseCompletion> BrowserLeaseCompletions => _browserLeases.Completions;

        public void CompleteBrowserLeases(ArraySegment<BrowserLeaseCompletion> completions)
        {
            foreach (var leased in completions)
            {
                leased.Failure?.Throw();
                var task = leased.Task;
                if (task is not { Exited: false, IsRetiring: false }) continue;
                task.LastGuestHostThreadId = leased.Lane + 1;
                task.AddCpuTime(leased.CpuTimeNs);
                using (_scheduler.EnterGuestTaskContext(task))
                    task.CompleteParallelGuestSlice(false);
                _scheduler.CheckProcessCpuAccounting(task.Process);
            }
        }

        public void ReleaseBrowserLeases() => _browserLeases.Release();

        public void Dispose()
        {
            if (_pool == 0) return;
            if (_roundActive)
            {
                _disposePending = true;
                return;
            }
            DisposeCore();
        }

        private void DisposeCore()
        {
            if (_pool == 0) return;
            AArch64Native.DestroyBrowserPool(_pool);
            _pool = 0;
            _browserLeases.Dispose();
            if (_profile)
            {
                Console.WriteLine($"[browser-smp] repeated={_repeated} migrations={_migrations} " +
                                  $"compiles={_installs - _reuses - _localReuses} peer_reuses={_reuses} local_reuses={_localReuses} evictions={_evictions} " +
                                  $"rust_identity={_identities} rust_queries={_queries} rust_clocks={_clocks} svc_deferred={_fallbacks} " +
                                  $"rust_futex={_futexes} rust_parks={_parks} rust_wakes={_wakes} rust_fd={_fdCalls} " +
                                  $"rust_dups={_dups} rust_closes={_closes} rust_preads={_preads} rust_reads={_reads} " +
                                  $"rust_io_submitted={_scheduler.BrowserIoSubmitted} rust_io_adopted={_scheduler.BrowserIoAdopted} " +
                                  $"rust_cross_closes={_crossCloses} rust_page_reads={_pageReads} " +
                                  $"renewal_advances={_scheduler.GuestRenewalAdvances}");
            }
        }
    }
}
#endif
