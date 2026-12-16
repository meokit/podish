#if FIBER_NATIVE_KERNEL && FIBER_AARCH64_SMP && !PODISH_BROWSER_SYNC
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fiberish.Memory;

namespace Fiberish.Core;

public partial class KernelScheduler
{
    // The owner lends these roots for one round. Rust sees only the ticket,
    // opaque task/CPU identities and the exact observed operation. Each slot
    // can be claimed once.
    private sealed class LocalFutexDispatch
    {
        [StructLayout(LayoutKind.Sequential)]
        private readonly struct OwnedFutexRoute
        {
            internal readonly ulong Ticket;
            internal readonly ulong Allowed;
            internal readonly int Preferred;
            internal readonly int Rank;
            internal readonly ulong Epoch;
            internal readonly ulong Task;
            internal readonly ulong State;
            internal readonly long Operation;
            internal readonly int Tid;
            internal readonly uint Reserved;

            internal OwnedFutexRoute(FiberTask task, ulong ticket, ulong allowed, long operation)
            {
                Ticket = ticket;
                Allowed = allowed;
                Preferred = task.LastVirtualCpu;
                Rank = task.EffectiveRank;
                Epoch = task.LifecycleEpoch;
                Task = (ulong)(nuint)task.NativeState.DangerousGetHandle();
                State = (ulong)(nuint)task.CPU.State;
                Operation = operation;
                Tid = task.TID;
                Reserved = 0;
            }
        }

        static LocalFutexDispatch()
        {
            if (Unsafe.SizeOf<OwnedFutexRoute>() != 64)
                throw new InvalidOperationException("Unexpected native owned local futex route layout.");
        }

        [DllImport(NativeKernel.Library)]
        private static extern unsafe int fk_lanes_begin_owned(NativeFutex table, NativeExitCoordinator coord,
            OwnedFutexRoute* routes, nuint count, uint cpus);
        [DllImport(NativeKernel.Library)]
        private static extern void fk_lanes_end(NativeFutex table);

        private NativeFutex? _table;
        private OwnedFutexRoute[] _routes = [];
        private FiberTask?[] _roots = [];
        private int _count;

        public unsafe bool Begin(KernelScheduler owner, GuestSlice[] slices, int limit)
        {
            if (_table != null || _count != 0)
                throw new InvalidOperationException("A local futex dispatch plan is already active.");
            if (owner._runQueue.Count != 0) return false;
            Process? process = null;
            ulong active = 0;
            for (int i = 0; i < limit; i++)
            {
                var slice = slices[i];
                if (slice.Task is not { } task) continue;
                if (process == null)
                {
                    process = task.Process;
                    if (!process.Syscalls.Futex.HasPendingWaiters) return false;
                }
                // A replacement may use only the same MM and shared lane
                // caches as the original cohort. Never borrow exclusive lanes.
                if (slice.Stepping || slice.FaultMode != Engine.ParallelFaultMode.Shared ||
                    !ReferenceEquals(task.Process, process) || task.Ptrace != null || task.IsRealtime)
                    return false;
                active |= 1UL << task.LastVirtualCpu;
            }
            if (process == null || process.NeedsCpuTimeAccounting || process.Syscalls.Strace ||
                process.Syscalls.ParallelSyscallDispatching != null)
                return false;

            var memory = process.Mem;
            var identity = memory.AddressSpaceIdentity;
            var tick = owner.CurrentTick;
            try
            {
                foreach (var task in process.Threads)
                {
                    var ticket = task.LocalFutexTicket(tick, out var operation);
                    if (ticket == 0 || operation <= 0) continue;
                    ulong allowed = active & task.AllowedCpus;
                    if (allowed == 0 ||
                        !task.CPU.CanRunBorrowedSlice || task.CPU.CurrentMmuIdentityInternal != identity ||
                        !ReferenceEquals(task.CPU.Owner, task) || !ReferenceEquals(task.CommonKernel, owner)) continue;
                    ProcessAddressSpaceSync.SyncEngineBeforeRun(memory, task.CPU, process);
                    var route = new OwnedFutexRoute(task, ticket, allowed, operation);
                    if (_count == _roots.Length)
                    {
                        var length = Math.Max(4, _count * 2);
                        Array.Resize(ref _roots, length);
                        Array.Resize(ref _routes, length);
                    }
                    _routes[_count] = route;
                    _roots[_count++] = task;
                }

                if (_count == 0) return false;
                var table = process.Syscalls.Futex.NativeTable;
                fixed (OwnedFutexRoute* items = _routes)
                    if (fk_lanes_begin_owned(table, owner._exit, items, (nuint)_count, (uint)slices.Length) != 1)
                        throw new InvalidOperationException("Invalid local futex dispatch plan.");
                _table = table;
                return true;
            }
            catch
            {
                _table = null;
                ClearRoots();
                throw;
            }
        }

        private void ClearRoots()
        {
            if (_count > 0) Array.Clear(_roots, 0, _count);
            _count = 0;
        }

        internal bool HasPlan => _table != null && _count != 0;
        internal int PlanCount => _count;
        internal FiberTask PlanRoot(int slot) => _roots[slot]!;
        internal ulong PlanTicket(int slot) => _routes[slot].Ticket;
        internal System.Runtime.InteropServices.SafeHandle? SourceHandle => _table;

        public FiberTask Resolve(int slot, out ulong ticket)
        {
            ticket = _routes[slot].Ticket;
            return _roots[slot]!;
        }

        public void End()
        {
            if (_table == null) return;
            fk_lanes_end(_table);
            _table = null;
            ClearRoots();
        }
    }

    // Both ready leases and futex handoffs may themselves issue a WAIT or
    // WAKE. Account each task before publishing any new wait or callback.
    private sealed class RoundCompletions
    {
        private FiberTask[] _completed = [];
        private int _completedCount;

        public ArraySegment<FiberTask> Consume(GuestSlice[] slices, int limit)
        {
            for (int i = 0; i < limit; i++)
            {
                var slice = slices[i];
                foreach (var run in slice.Runs)
                {
                    var task = run.Task;
                    if (run.ReadyPosition < 0) task.ConsumeLocalFutex(run.Ticket);
                    task.LastVirtualCpu = slice.Task!.LastVirtualCpu;
                    task.PreferredVirtualCpu = i;
                    task.LastGuestHostThreadId = slice.HostThreadId;
                    task.AddCpuTime(FiberTask.ConvertStopwatchTicksToNanoseconds(run.Ticks));
                    if (_completedCount == _completed.Length)
                        Array.Resize(ref _completed, Math.Max(4, 2 * _completedCount));
                    _completed[_completedCount++] = task;
                }
            }
            return new ArraySegment<FiberTask>(_completed, 0, _completedCount);
        }

        public void ClearCompleted()
        {
            Array.Clear(_completed, 0, _completedCount);
            _completedCount = 0;
        }
    }
}
#endif
