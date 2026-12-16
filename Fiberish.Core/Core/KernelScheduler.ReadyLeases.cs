#if FIBER_NATIVE_KERNEL && FIBER_AARCH64_SMP && !PODISH_BROWSER_SYNC
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Fiberish.Memory;

namespace Fiberish.Core;

public partial class FiberTask
{
    // Only borrow a token if PrepareGuestSlice would perform no work beyond
    // the address-space synchronization already done by the owner.
    internal bool CanLeaseReadySlice =>
        IsReadyQueued && Status == FiberTaskStatus.Ready && TryEnterGuestRun() && !IsRetiring &&
        Ptrace == null && !PtraceInSyscall && PtraceResumeSignal == null && SeccompFilters == null &&
        PendingWideSyscall == null && !_handlingAsyncSyscall && _pendingFilePage == null &&
        !_pendingFaultFromInterrupt && _pendingMemoryFaultSignal == null && _failedFilePage == null &&
        !_hasDeferredSignalMaskRestore && InterruptingSignal == null && PendingSignals == 0 &&
        !IsRealtime && !InteractiveSelection && !HasInteractiveBurstBudget && InheritedRank == 0 &&
        CPU.CanRunBorrowedSlice && ReferenceEquals(CPU.Owner, this);
}

public partial class KernelScheduler
{
    // The queue, its root slots and the relative order of skipped tasks are
    // immutable during worker execution. Only the owner can retire tokens.
    private sealed unsafe class ReadyLeases : IDisposable
    {
        private sealed class Handle : SafeHandleZeroOrMinusOneIsInvalid
        {
            internal Handle() : base(true) => SetHandle(fk_leases_new());
            protected override bool ReleaseHandle() { fk_leases_drop(handle); return true; }
        }

        internal ReadyLeases()
        {
            if (Unsafe.SizeOf<OwnedRoute>() != 48)
                throw new InvalidOperationException("Unexpected native owned ready lease route layout.");
        }

        [DllImport(NativeKernel.Library)] private static extern nint fk_leases_new();
        [DllImport(NativeKernel.Library)] private static extern void fk_leases_drop(nint handle);
        [DllImport(NativeKernel.Library)]
        private static extern ulong fk_leases_begin_owned(Handle handle, NativeExitCoordinator coord,
            OwnedRoute* routes, nuint count, ulong active);
        [DllImport(NativeKernel.Library)]
        private static extern int fk_leases_end(Handle handle, ulong generation);

        private static readonly bool Trace =
            Environment.GetEnvironmentVariable("FIBERISH_TRACE_READY_LEASES") == "1";
        private long _rounds, _offered, _claimed;
        private Handle? _handle;
        private ulong _generation;
        private FiberTask?[] _roots = [];
        private int _count;
        public bool Active => _generation != 0;
        internal int PlanCount => _count;
        internal ulong Generation => _generation;
        internal SafeHandle? SourceHandle => _handle;
        internal FiberTask PlanRoot(int slot) => _roots[slot]!;
        private readonly int[] _switchSamples = new int[64];
        private readonly long[] _switchEmittedSubmission = new long[64];
        private long _switchEligible, _switchEmitted, _switchSkipped;

        internal void RecordVcpuSwitch(ulong submission, int lane, int firstTid, int nextTid,
            uint firstWork, uint nextWork)
        {
            if (!Trace || submission == 0 || lane < 0 || lane >= 64) return;
            if (firstTid <= 0 || nextTid <= 0 || firstTid == nextTid || firstWork == 0 || nextWork == 0) return;
            ++_switchEligible;
            if (_switchEmittedSubmission[lane] == (long)submission || _switchSamples[lane] >= 2)
            {
                ++_switchSkipped;
                return;
            }
            _switchEmittedSubmission[lane] = (long)submission;
            ++_switchSamples[lane];
            ++_switchEmitted;
            Console.Error.WriteLine(
                $"[vcpu-switch] submission={submission} lane={lane} first_tid={firstTid} next_tid={nextTid} " +
                $"first_work={firstWork} next_work={nextWork}");
        }

        public void Begin(KernelScheduler owner, GuestSlice[] slices, int limit)
        {
            if (Active) throw new InvalidOperationException("A ready lease plan is already active.");
            if (owner._runQueue.Count == 0 ||
                owner._deferredFutexWaker != null || owner._dependencies.Count != 0 ||
                owner._events.Reader.TryPeek(out _) || owner._urgentEvents.Reader.TryPeek(out _) ||
                owner.HasForegroundLatencyGrace || owner._timerSystem.HasLiveTimerDueWithinTwoTicks())
                return;

            if (slices[0].Task is not { } first) return;
            var process = first.Process;
            if (process.NeedsCpuTimeAccounting || process.PendingProcessSignals != 0 ||
                process.Syscalls.Strace || process.Syscalls.ParallelSyscallDispatching != null)
                return;
            ulong active = 0;
            for (int i = 0; i < limit; i++)
            {
                var slice = slices[i];
                if (slice.Task is not { } task || !ReferenceEquals(task.Process, process) ||
                    slice.Stepping || slice.FaultMode != Engine.ParallelFaultMode.Shared ||
                    task.Ptrace != null || task.IsRealtime || task.InteractiveSelection ||
                    task.SeccompFilters != null || task.EffectiveRank != first.EffectiveRank ||
                    task.DispatchRank != first.EffectiveRank || !task.CPU.CanRunBorrowedSlice)
                    return;
                active |= 1UL << task.LastVirtualCpu;
            }

            // Lend at most the next cohort. A stale, interactive, higher
            // priority or unrelated head must go through normal admission.
            Span<OwnedRoute> routes = stackalloc OwnedRoute[limit];
            var memory = process.Mem;
            if (_roots.Length < limit) _roots = new FiberTask?[slices.Length];
            try
            {
                foreach (var task in owner._runQueue)
                {
                    var eligible = task.AllowedCpus & active;
                    if (eligible == 0 || !ReferenceEquals(task.Process, process) ||
                        !ReferenceEquals(task.CommonKernel, owner) || !task.CanLeaseReadySlice ||
                        task.DispatchRank != first.EffectiveRank || task.EffectiveRank != first.EffectiveRank ||
                        task.CPU.CurrentMmuIdentityInternal != memory.AddressSpaceIdentity)
                        break;
                    ProcessAddressSpaceSync.SyncEngineBeforeRun(memory, task.CPU, process);
                    routes[_count] = new OwnedRoute(task, eligible, _count, task.DispatchRank);
                    _roots[_count] = task;
                    if (++_count == limit) break;
                }
                if (_count == 0) return;
                _handle ??= new Handle();
                fixed (OwnedRoute* ptr = routes)
                    _generation = fk_leases_begin_owned(_handle, owner._exit, ptr, (nuint)_count, active);
                if (!Active) throw new InvalidOperationException("Invalid ready lease plan.");
            }
            catch
            {
                Array.Clear(_roots, 0, _count);
                _count = 0;
                throw;
            }
        }

        public FiberTask Claim(int slot) => _roots[slot]!;


        public void End(KernelScheduler owner, GuestSlice[] slices, int limit)
        {
            if (!Active) return;
            int claimed = fk_leases_end(_handle!, _generation);
            _generation = 0;
            Span<int> positions = stackalloc int[limit];
            int used = 0;
            for (int i = 0; i < limit; i++)
                foreach (var run in slices[i].Runs)
                    positions[used++] = run.ReadyPosition;
            if (Trace)
            {
                ++_rounds;
                _offered += _count;
                _claimed += claimed;
            }
            Array.Clear(_roots, 0, _count);
            _count = 0;
            if (used != claimed) throw new InvalidOperationException("Ready claims differ from completed slices.");
            positions = positions[..used];
            positions.Sort();
            owner.TakeSelectedReadyTasks(positions);
        }

        public void Dispose()
        {
            _handle?.Dispose();
            if (Trace)
            {
                Console.Error.WriteLine($"[ready-leases] rounds={_rounds} offered={_offered} claimed={_claimed}");
                Console.Error.WriteLine(
                    $"[vcpu-switch-summary] eligible={_switchEligible} emitted={_switchEmitted} skipped={_switchSkipped}");
            }
        }
    }
}
#endif
