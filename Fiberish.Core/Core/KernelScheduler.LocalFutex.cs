#if FIBER_NATIVE_KERNEL && FIBER_AARCH64_SMP && !PODISH_BROWSER_SYNC
using System.Runtime.InteropServices;
using Fiberish.Memory;

namespace Fiberish.Core;

public partial class KernelScheduler
{
    // The owner lends these roots for one round. Rust sees only the ticket
    // and the index into this immutable array. Each slot can be claimed once.
    private sealed class LocalFutexDispatch
    {
        [StructLayout(LayoutKind.Sequential)]
        private readonly record struct Route(ulong Ticket, ulong Allowed, int Preferred, int Rank);

        [DllImport(NativeKernel.Library)]
        private static extern unsafe int fk_lanes_begin(NativeFutex table, Route* routes, nuint count, uint cpus);
        [DllImport(NativeKernel.Library)]
        private static extern int fk_lanes_take(NativeFutex table, uint cpu);
        [DllImport(NativeKernel.Library)]
        private static extern void fk_lanes_end(NativeFutex table);
        [DllImport(NativeKernel.Library)]
        private static extern unsafe uint fk_worker_dispatch(NativeFutex table, uint cpu, uint limit,
            delegate* unmanaged<nuint, int, int> callback, nuint context);

        private static readonly bool Disabled =
            Environment.GetEnvironmentVariable("FIBERISH_DISABLE_LOCAL_FUTEX") == "1";

        private NativeFutex? _table;
        private Route[] _routes = [];
        private FiberTask?[] _roots = [];
        private int _count;

        public unsafe bool Begin(KernelScheduler owner, GuestSlice[] slices, int limit)
        {
            if (Disabled || owner._runQueue.Count != 0) return false;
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
            foreach (var task in process.Threads)
            {
                var ticket = task.LocalFutexTicket(tick);
                if (ticket == 0) continue;
                ulong allowed = active & task.AllowedCpus;
                if (allowed == 0 ||
                    !task.CPU.CanRunBorrowedSlice || task.CPU.CurrentMmuIdentityInternal != identity ||
                    !ReferenceEquals(task.CPU.Owner, task) || !ReferenceEquals(task.CommonKernel, owner)) continue;
                ProcessAddressSpaceSync.SyncEngineBeforeRun(memory, task.CPU, process);
                if (_count == _roots.Length)
                {
                    var length = Math.Max(4, _count * 2);
                    Array.Resize(ref _roots, length);
                    Array.Resize(ref _routes, length);
                }
                _roots[_count] = task;
                _routes[_count++] = new Route(ticket, allowed, task.LastVirtualCpu, task.EffectiveRank);
            }

            if (_count == 0) return false;
            var table = process.Syscalls.Futex.NativeTable;
            fixed (Route* items = _routes)
                if (fk_lanes_begin(table, items, (nuint)_count, (uint)slices.Length) != 1)
                    throw new InvalidOperationException("Invalid local futex dispatch plan.");
            _table = table;
            return true;
        }

        public FiberTask Resolve(int slot, out ulong ticket)
        {
            ticket = _routes[slot].Ticket;
            return _roots[slot]!;
        }

        [UnmanagedCallersOnly]
        private static int ExecuteNext(nuint context, int slot) =>
            GuestSlice.FromContext(context).RunLocalSlot(slot) ? 1 : 0;

        public unsafe void Dispatch(GuestSlice slice, int cpu)
        {
            if (_table == null) return;
            if (ResidentVirtualCpu.Enabled)
            {
                fk_worker_dispatch(_table, (uint)cpu, GuestSlice.ResumeLimit, &ExecuteNext, slice.Context);
                return;
            }
            int slot = fk_lanes_take(_table, (uint)cpu);
            if (slot >= 0) slice.RunLocalSlot(slot);
        }

        public void End()
        {
            if (_table == null) return;
            fk_lanes_end(_table);
            _table = null;
            Array.Clear(_roots, 0, _count);
            _count = 0;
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
