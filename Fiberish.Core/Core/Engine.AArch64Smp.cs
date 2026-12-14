#if FIBER_AARCH64_SMP
using Fiberish.Cpu.Native;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.X86.Native;

namespace Fiberish.Core;

public partial class Engine
{
    private enum GuestService { None, Interrupt, Fault }
    internal enum ParallelFaultMode { None, Exclusive, Shared }

    private bool _deferGuestServices;
    private bool _stepParallelGuest;
    private ParallelFaultMode _parallelFaultMode;
    private bool _publishedStagedFaultPages;
    private bool _completedParallelSyscall;
    internal Waiter? StagedFutexWait { get; set; }
    internal FutexKey? StagedFutexWake { get; set; }
#if FIBER_NATIVE_KERNEL
    internal bool CanStageFutex { get; private set; }

    // Per-engine counters are written by one lane and read after join.
    internal ulong DirectIdentityCalls { get; private set; }
    internal ulong DirectFutexCalls { get; private set; }
    internal ulong DirectFutexParks { get; private set; }
    internal ulong DirectFutexWakes { get; private set; }
    internal ulong DirectFutexResumes { get; private set; }
    internal ulong ReadyLeaseDispatches { get; private set; }
    internal ulong LocalFutexDispatches { get; private set; }

    internal bool NeedsOwnerService => _deferredGuestService != GuestService.None;
    internal bool CanRunBorrowedSlice => NativeEntry.Address != 0 && IsAArch64 &&
        _taskInterruptHandler != null && ReferenceEquals(InterruptHandler, _taskInterruptHandler) &&
        _taskFaultHandler != null && ReferenceEquals(ExtendedFaultHandler, _taskFaultHandler);

    internal void RunReadyLease(int budget, int lane, int laneCount, nint stop)
    {
        ReadyLeaseDispatches++;
        RunParallelGuestRound((ulong)budget, false, lane, laneCount, false, stop, ParallelFaultMode.None);
    }

    internal void ResumeLocalFutex(int lane, int laneCount, nint stop)
    {
        // The old managed wait remains pending until the owner joins. The
        // owner has checked policy for this CPU. Rust may handle another SVC
        // immediately, while PendingSyscall keeps managed fallback deferred.
        SetSyscallResult(0);
        LocalFutexDispatches++;
        RunParallelGuestRound(4096, false, lane, laneCount, false, stop, ParallelFaultMode.None, localResume: true);
    }

    private static class NativeEntry
    {
        [System.Runtime.InteropServices.DllImport(NativeKernel.Library)]
        private static extern nint fk_vcpu_entry_v1(nuint size);

        // Process-start opt-out for paired runs of the same NativeAOT build.
        internal static readonly uint AllowHandoff = Environment.GetEnvironmentVariable("FIBERISH_DISABLE_FUTEX_HANDOFF") == "1"
            ? 0u : 1u;
        internal static readonly nint Address = Environment.GetEnvironmentVariable("FIBERISH_DISABLE_NATIVE_VCPU") == "1"
            ? 0 : fk_vcpu_entry_v1((nuint)System.Runtime.CompilerServices.Unsafe.SizeOf<AArch64Native.KernelRound>());
    }

    private int RunKernelSlice(FiberTask task, ulong budget, int cacheLane, int laneCount, nint stop)
    {
        var syscalls = task.Process.Syscalls;
        var memory = syscalls.Mem;
        var round = new AArch64Native.KernelRound
        {
            Owner = NativeFutex.Key.Of(FutexKey.Private(memory, 0, 0)).OwnerId,
            UserLimit = UserAddressLimit,
            AllowHandoff = NativeEntry.AllowHandoff
        };
        var result = AArch64Native.RunKernelSlice(State, budget, cacheLane, laneCount, stop, NativeEntry.Address,
            task.NativeState, syscalls.Futex.NativeTable, ref round);
        if (round.Identities == 0 && round.Futexes == 0) return result;

        // A host fallback ends direct dispatch for this slice. A later
        // managed syscall already recorded its own restart PC.
        if (!_completedParallelSyscall) task.SyscallEip = round.LastPc - 4;
        _completedParallelSyscall = true;
        DirectIdentityCalls += round.Identities;
        DirectFutexCalls += round.Futexes;
        DirectFutexResumes += round.Resumed;
        DirectFutexWakes += round.InlineWakes;
        if (round.Ticket != 0 || round.Woken != 0)
        {
            StageFutex(memory, round.Address, round.Ticket, round.Mask, round.Created);
            if (round.Ticket != 0) DirectFutexParks++;
            else DirectFutexWakes += (uint)round.Woken;
        }
        return result;
    }

#endif
    private void StageFutex(VMAManager memory, ulong address, ulong ticket, uint mask, int created)
    {
        var key = FutexKey.Private(memory, address & LinuxConstants.PageMask64,
            (ushort)(address & LinuxConstants.PageOffsetMask));
        if (ticket != 0) StagedFutexWait = FutexManager.AdoptTicket(key, mask, ticket, created);
        else StagedFutexWake = key;
    }

    // Finish the original SVC through normal async/ptrace bookkeeping. The
    // comparison has already linearized, so FutexWait consumes the ticket
    // without accessing the guest word or registering a second time.
    internal void FinishStagedFutexWait(FutexManager futex)
    {
        _completedParallelSyscall = false;
        try { _ = InterruptHandler!.Invoke(this, 0x80); }
        finally
        {
            if (StagedFutexWait is { } abandoned)
            {
                StagedFutexWait = null;
                futex.CancelWait(abandoned.Key, abandoned);
            }
        }
    }

    private GuestService _deferredGuestService;
    private uint _deferredInterruptVector;
    private Func<Engine, ulong, NativeFaultAccess, bool>? _taskFaultHandler;
    private VMAManager.PreparedDemandZeroPage? _preparedDemandZeroPage;

    internal void InstallTaskFaultHandler(Func<Engine, ulong, NativeFaultAccess, bool> handler)
    {
        _taskFaultHandler = handler;
        ExtendedFaultHandler = handler;
    }

    private bool TryHandleParallelArmFault(ulong address, NativeFaultAccess access)
    {
        const NativeFaultAccess demandZeroWrite = NativeFaultAccess.Write | NativeFaultAccess.Restartable;
        const NativeFaultAccess instructionFetch = NativeFaultAccess.Execute | NativeFaultAccess.Restartable;
        if (!_deferGuestServices || _parallelFaultMode == ParallelFaultMode.None ||
            access is not (demandZeroWrite or NativeFaultAccess.Restartable or instructionFetch) ||
            _taskFaultHandler == null || !ReferenceEquals(ExtendedFaultHandler, _taskFaultHandler) ||
            Owner is not FiberTask { Ptrace: null, IsRetiring: false, Status: FiberTaskStatus.Running } task)
            return false;

        try
        {
            var shared = _parallelFaultMode == ParallelFaultMode.Shared;
            if (shared && CanReuseParallelFaultPageForCallback(address)) return true;
            if (access == demandZeroWrite)
                return task.Process.Mem.TryInstallParallelDemandZeroPage(address, this, shared);
            return task.Process.Mem.TryInstallParallelResidentFilePage(address, this, access == instructionFetch, shared);
        }
        catch (OutOfMemoryException)
        {
            // Defer to the ordinary fault path, which can retry with reclaim.
            return false;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"[Engine] Exception handling parallel guest page fault: {error}");
            return false;
        }
    }

    internal bool CanInstallParallelFaultPage(ulong page, bool shared) =>
        AArch64Native.CanInstallFaultPage(State, page, shared ? 1 : 0) != 0;

    internal bool CanReuseParallelFaultPage(ulong page, bool write) =>
        AArch64Native.ReuseFaultPage(State, page, write ? 1 : 0) != 0;

    internal bool CanReuseParallelFaultPageForCallback(ulong address) =>
        AArch64Native.ReuseFaultPageForCallback(State, address) != 0;

    internal unsafe bool InstallParallelResidentFileFaultPage(ulong page, nint backing, Protection permissions,
        bool shared)
    {
        if (AArch64Native.TryInstallResidentFileFaultPage(State, page, (void*)backing, (byte)permissions,
                shared ? 1 : 0) == 0)
            return false;
        _publishedStagedFaultPages |= shared;
        return true;
    }

    internal unsafe bool InstallParallelFaultPage(ulong page, nint backing, byte permissions, bool shared)
    {
        if (AArch64Native.TryInstallFaultPage(State, page, (void*)backing, permissions, shared ? 1 : 0) == 0)
            return false;
        _publishedStagedFaultPages |= shared;
        return true;
    }

    internal void CommitStagedFaultPages()
    {
        if (!_publishedStagedFaultPages) return;
        AArch64Native.CommitStagedFaultPages(State);
        _publishedStagedFaultPages = false;
    }

    private bool TryDeferArmFault(ulong address, NativeFaultAccess access)
    {
        if (!TryDeferGuestService(GuestService.Fault)) return false;

        const NativeFaultAccess demandZeroWrite = NativeFaultAccess.Write | NativeFaultAccess.Restartable;
        if (_stepParallelGuest || access != demandZeroWrite || _preparedDemandZeroPage != null ||
            _taskFaultHandler == null || !ReferenceEquals(ExtendedFaultHandler, _taskFaultHandler) ||
            Owner is not FiberTask { Ptrace: null } task)
            return true;

        try
        {
            _preparedDemandZeroPage = task.Process.Mem.TryPrepareDemandZeroPage(address);
        }
        catch (OutOfMemoryException)
        {
            // The owner path may reclaim and retry after all workers finish.
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"[Engine] Exception preparing guest page fault: {error}");
        }
        return true;
    }

    internal void DiscardPreparedDemandZeroPage()
    {
        var prepared = _preparedDemandZeroPage;
        _preparedDemandZeroPage = null;
        prepared?.Discard();
    }

    internal void RunParallelGuestRound(ulong instructions, bool stepping, int cacheLane, int laneCount,
        bool mixedOwner, nint stop, ParallelFaultMode faultMode, bool localResume = false)
    {
        _deferredGuestService = GuestService.None;
        _deferGuestServices = true;
        _stepParallelGuest = stepping;
#if FIBER_NATIVE_KERNEL
        CanStageFutex = !mixedOwner && !stepping;
#endif
        _parallelFaultMode = stepping ? ParallelFaultMode.None : faultMode;
        try
        {
            AssertNotDisposed();
            int result;
#if FIBER_NATIVE_KERNEL
            if (CanStageFutex && _taskInterruptHandler != null && ReferenceEquals(InterruptHandler, _taskInterruptHandler) &&
                Owner is FiberTask task && ReferenceEquals(task.CPU, this) &&
                NativeEntry.Address != 0 && task.Process.Syscalls.CanEnterNativeKernel(task, localResume))
                result = RunKernelSlice(task, instructions, cacheLane, laneCount, stop);
            else
#endif
                result = AArch64Native.RunCooperativeSlice(State, instructions, stepping ? 1 : 0, cacheLane, laneCount,
                    mixedOwner ? 1 : 0, stop);
            if (stepping ? result < 0 : result == 0)
                throw new InvalidOperationException("Native guest execution cannot be re-entered from a callback.");
        }
        finally
        {
            _parallelFaultMode = ParallelFaultMode.None;
            _deferGuestServices = false;
#if FIBER_NATIVE_KERNEL
            CanStageFutex = false;
#endif
        }
    }

    // The scheduler owns all mutations of these fields until the pool joins.
    // The worker borrows only values, never an engine callback or managed reference.
    internal AArch64Native.BrowserKernel PrepareBrowserKernel(FiberTask task)
    {
        if (!IsAArch64 || !ReferenceEquals(Owner, task) || !ReferenceEquals(task.CPU, this) ||
            _taskInterruptHandler == null || !ReferenceEquals(InterruptHandler, _taskInterruptHandler) ||
            task.Exited || !task.Process.Syscalls.CanEnterNativeKernel(task, localResume: false))
            return default;
        // Grant only one already-backed stack page for this round. The owner
        // checks aliases across MMs. The worker rechecks PTEs on each store.
        var process = task.Process;
        var page = StackPointer & LinuxConstants.PageMask64;
        if (page >= UserAddressLimit || !CanWriteParallelGuestBindings(process.Mem, page, 1)) page = 0;
        return new()
        {
            Enabled = 1, Tgid = process.TGID, Ppid = process.PPID, Tid = task.TID,
            Uid = process.UID, Euid = process.EUID, Gid = process.GID, Egid = process.EGID,
            Policy = task.Policy | (task.ResetOnFork ? LinuxConstants.SCHED_RESET_ON_FORK : 0),
            RtPriority = task.RtPriority, Nice = task.Nice, AllowedCpus = task.AllowedCpus,
            Cpu = (uint)task.LastVirtualCpu, WritablePage = page,
            MonotonicOriginNs = task.CommonKernel.GuestMonotonicOriginNs,
            Owner = NativeFutex.Key.Of(FutexKey.Private(process.Mem, 0, 0)).OwnerId,
            UserLimit = UserAddressLimit
        };
    }

    // A later deferred SVC overwrites SyscallEip in HandleSyscall as usual.
    internal void SetBrowserService(int service, in AArch64Native.BrowserKernel kernel)
    {
        _completedParallelSyscall = (kernel.Identities | kernel.Queries | kernel.Clocks | kernel.Futexes |
                                     kernel.FdCalls | kernel.Dups | kernel.Closes | kernel.Preads) != 0;
        if (_completedParallelSyscall && Owner is FiberTask task)
        {
            task.SyscallEip = kernel.LastPc - 4;
            if (service == 3)
                StageFutex(task.Process.Mem, kernel.Address, kernel.Ticket, kernel.Mask, kernel.Created);
        }
        _deferredGuestService = service switch
        {
            0 => GuestService.None,
            3 when StagedFutexWait != null || StagedFutexWake.HasValue => GuestService.None,
            1 => GuestService.Interrupt,
            2 => GuestService.Fault,
            _ => throw new InvalidOperationException("Browser guest execution failed.")
        };
        _deferredInterruptVector = 0x80;
    }

    private bool TryCompleteParallelInterrupt(uint vector)
    {
        if (!_deferGuestServices || _stepParallelGuest || vector != 0x80 ||
            !ReferenceEquals(InterruptHandler, _taskInterruptHandler) || _taskInterruptHandler == null ||
            Owner is not FiberTask task || !task.Process.Syscalls.TryHandleParallelSyscall(this, task))
            return false;

#if FIBER_NATIVE_KERNEL
        if (StagedFutexWait != null || StagedFutexWake != null) X86Native.EmuYield(State);
#endif
        _completedParallelSyscall = true;
        return true;
    }

    internal void RunAArch64GuestSlice(ulong instructions, bool stepping, bool sharedMemory)
    {
        AssertNotDisposed();
        var budget = stepping ? 1 : instructions;
        var step = stepping ? 1 : 0;
        var result = AArch64Native.RunSliceWithMemoryMode(State, budget, step, sharedMemory ? 1 : 0);
        if (stepping ? result < 0 : result == 0)
            throw new InvalidOperationException("Native guest execution cannot be re-entered from a callback.");
    }

    internal void RunInterruptibleSoloAArch64Slice(ulong instructions, nint stop)
    {
        AssertNotDisposed();
        if (AArch64Native.RunInterruptibleSoloSlice(State, instructions, stop) == 0)
            throw new InvalidOperationException("Native guest execution cannot be re-entered from a callback.");
    }

    private bool TryDeferGuestService(GuestService service, uint vector = 0)
    {
        if (!_deferGuestServices) return false;

        if (_deferredGuestService == GuestService.None)
        {
            _deferredGuestService = service;
            _deferredInterruptVector = vector;
        }
        if (service == GuestService.Interrupt)
            X86Native.EmuYield(State);
        return true;
    }

    // SVC advanced PC before exiting. A deferred memory fault left PC at the
    // faulting instruction, ready for a synchronous retry on the owner thread.
    internal bool CompleteDeferredGuestService()
    {
        if (_completedParallelSyscall && Owner is FiberTask task)
        {
            _completedParallelSyscall = false;
            var syscalls = task.Process.Syscalls;
            syscalls.CurrentSyscallEngine = this;
            syscalls.MemoryContext.AddressSpacePolicy.MaybeRunMaintenance(syscalls.Mem, this);
        }
        var service = _deferredGuestService;
        _deferredGuestService = GuestService.None;
        if (service == GuestService.Interrupt)
            _ = InterruptHandler?.Invoke(this, _deferredInterruptVector);
        return service == GuestService.Fault;
    }
}
#endif
