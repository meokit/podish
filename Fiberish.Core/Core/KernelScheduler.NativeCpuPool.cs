#if FIBER_NATIVE_KERNEL && !PODISH_BROWSER_SYNC && (FIBER_AARCH64_SMP || FIBER_I386_SMP)
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Fiberish.Cpu.Native;
using Fiberish.X86.Native;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Core;

internal static unsafe class NativeCpuAbi
{
    internal const uint Version = 1;
    internal const uint RequestSize = 112;
    internal const uint ResultSize = 144;
    internal const uint TimingSize = 32;
    internal const uint BorrowedRunSize = 40;
    internal const uint FollowupSize = 96;

    internal const uint KindAArch64Cooperative = 1;
    internal const uint KindAArch64Solo = 2;
    internal const uint KindAArch64Plain = 3;
    internal const uint KindI386Cooperative = 4;
    internal const uint KindI386OwnerWindow = 5;
    internal const uint KindI386Retry = 6;
    internal const uint KindI386Plain = 7;
    internal const uint KindI386Step = 8;

    internal const uint FlagStepping = 1u << 0;
    internal const uint FlagSharedMemory = 1u << 1;
    internal const uint FlagMixedOwner = 1u << 2;
    internal const uint FlagExclusiveData = 1u << 3;
    internal const uint FlagLocalFutexResume = 1u << 4;
    internal const uint FlagNativeServices = 1u << 5;

    internal const uint ResultOwnerRetry = 1u << 0;
    internal const uint ResultOwnerReplay = 1u << 1;

    internal const uint ExitBudget = 0;
    internal const uint ExitYield = 1;
    internal const uint ExitFault = 2;
    internal const uint ExitService = 3;
    internal const uint ExitWait = 4;
    internal const uint ExitStop = 5;
    internal const uint ExitFailure = 6;

    internal const uint FollowupReadyLease = 1;
    internal const uint FollowupLocalFutex = 2;

    internal const ulong NoClaimRequest = ulong.MaxValue;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeSliceRequest
{
    internal uint Size;
    internal uint Version;
    internal uint Kind;
    internal uint Flags;
    internal ulong Cpu;
    internal ulong Stop;
    internal ulong Task;
    internal ulong DispatchGeneration;
    internal ulong AddressSpaceGeneration;
    internal ulong Budget;
    internal uint Lane;
    internal uint LaneCount;
    internal uint CacheLane;
    internal uint PinnedCpu;
    internal ulong KernelEnter;
    internal ulong KernelTask;
    internal ulong KernelFutex;
    internal ulong KernelRound;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeSliceResult
{
    internal uint Size;
    internal uint Version;
    internal uint Exit;
    internal uint Status;
    internal uint Flags;
    internal int FaultVector;
    internal ulong Pc;
    internal ulong FaultAddress;
    internal ulong Task;
    internal ulong DispatchGeneration;
    internal ulong AddressSpaceGeneration;
    internal uint Lane;
    internal uint PinnedCpu;
    internal uint StopRequested;
    internal uint ConsumedWork;
    internal int InterruptVector;
    internal uint FaultAccess;
    internal ulong FaultPc;
    internal ulong InterruptPc;
    internal ulong DeferredInterrupts;
    internal ulong DeferredFaults;
    internal ulong DeferredMemHooks;
    internal ulong DeferredLogs;
    internal ulong I386ClaimRequest;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeLaneTiming
{
    internal uint Size;
    internal uint Lane;
    internal uint HostThreadId;
    internal uint Reserved;
    internal ulong ElapsedNs;
    internal ulong Reserved2;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeBorrowedRun
{
    internal uint Size;
    internal uint Lane;
    internal uint Slot;
    internal uint Kind;
    internal uint HostThreadId;
    internal uint Reserved;
    internal ulong Ticket;
    internal ulong ElapsedNs;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativePoolFollowup
{
    internal uint Size;
    internal uint Version;
    internal uint Mode;
    internal uint CandidateCount;
    internal nint Requests;
    internal nint Results;
    internal ulong LeasesGeneration;
    internal uint MaxRuns;
    internal uint RunCapacity;
    internal nint Runs;
    internal uint LaneCount;
    internal uint CacheLane;
    internal ulong Stop;
    internal ulong Source;
    internal nint Tickets;
    internal nint RunCounts;
}

internal static class NativeCpuAbiLayout
{
    internal static void Validate()
    {
        if (Unsafe.SizeOf<NativeSliceRequest>() != NativeCpuAbi.RequestSize ||
            Unsafe.SizeOf<NativeSliceResult>() != NativeCpuAbi.ResultSize ||
            Unsafe.SizeOf<NativeLaneTiming>() != NativeCpuAbi.TimingSize ||
            Unsafe.SizeOf<NativeBorrowedRun>() != NativeCpuAbi.BorrowedRunSize ||
            Unsafe.SizeOf<NativePoolFollowup>() != NativeCpuAbi.FollowupSize)
            throw new InvalidOperationException("Native CPU slice ABI layout mismatch.");
    }
}

internal sealed unsafe class NativeCpuPool : IDisposable
{
    private sealed class Handle : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal Handle(nint value) : base(true) => SetHandle(value);
        protected override bool ReleaseHandle()
        {
            fk_cpu_pool_drop_v1(handle);
            return true;
        }
    }

    [DllImport(X86Native.LibName, EntryPoint = "FiberCpu_SliceEntryV1", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint FiberCpu_SliceEntryV1(uint version, uint requestSize, uint resultSize);

    [DllImport(NativeKernel.Library, EntryPoint = "fk_cpu_pool_new_v1", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint fk_cpu_pool_new_v1(uint totalLanes, uint spinUs, nint entry);

    [DllImport(NativeKernel.Library, EntryPoint = "fk_cpu_pool_drop_v1", CallingConvention = CallingConvention.Cdecl)]
    private static extern void fk_cpu_pool_drop_v1(nint pool);

    [DllImport(NativeKernel.Library, EntryPoint = "fk_cpu_pool_begin_v2", CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong fk_cpu_pool_begin_v2(nint pool, NativeSliceRequest* requests,
        NativeSliceResult* results, NativeLaneTiming* timings, uint count, NativePoolFollowup* plan,
        ulong continuationLimit);

    [DllImport(NativeKernel.Library, EntryPoint = "fk_cpu_pool_inline_v1", CallingConvention = CallingConvention.Cdecl)]
    private static extern int fk_cpu_pool_inline_v1(nint pool, ulong generation);

    [DllImport(NativeKernel.Library, EntryPoint = "fk_cpu_pool_advance_v1", CallingConvention = CallingConvention.Cdecl)]
    private static extern int fk_cpu_pool_advance_v1(nint pool, ulong generation, uint mode);

    [DllImport(NativeKernel.Library, EntryPoint = "fk_cpu_pool_set_stop_trace_v1", CallingConvention = CallingConvention.Cdecl)]
    private static extern int fk_cpu_pool_set_stop_trace_v1(nint pool, uint enabled);

    [DllImport(NativeKernel.Library, EntryPoint = "fk_cpu_pool_stop_trace_v1", CallingConvention = CallingConvention.Cdecl)]
    private static extern int fk_cpu_pool_stop_trace_v1(nint pool, ulong generation, GuestStopTraceV1* output,
        uint size);

    internal const uint AdvanceTry = 0;
    internal const uint AdvanceWaitOne = 1;
    internal const uint AdvanceUrgentDrain = 2;
    internal const uint AdvanceWaitRenewOne = 3;
    internal const int AdvanceRejected = -1;
    internal const int AdvanceDrainedFailed = 0;
    internal const int AdvanceDrainedSuccess = 1;
    internal const int AdvancePending = 2;
    internal const int AdvancePendingProgress = 3;

    private readonly Handle _handle;
    private readonly NativeRoundBuffers _round;
    private readonly bool _stopTrace;
    private readonly object _gate = new();
    private int _ownerCallActive;
    private NativeFollowupPlan? _plan;
    private long _submission;
    private ulong _currentGeneration;
    private bool _roundProven;
    private bool _roundActive;
    private bool _leaseHeld;
    private bool _disposePending;
    private bool _handleDisposed;

    internal int Lanes { get; }
    internal bool InlineLaneZero => Lanes == 1;
    internal NativeRoundBuffers CurrentBuffers => _round;

    internal ulong CurrentGeneration
    {
        get { lock (_gate) return _currentGeneration; }
    }

    internal NativeCpuPool(int lanes, uint spinUs)
    {
        NativeCpuAbiLayout.Validate();
        if (lanes < 1 || lanes > 64)
            throw new ArgumentOutOfRangeException(nameof(lanes));
        var entry = FiberCpu_SliceEntryV1(NativeCpuAbi.Version, NativeCpuAbi.RequestSize, NativeCpuAbi.ResultSize);
        if (entry == 0)
            throw new InvalidOperationException("FiberCpu_SliceEntryV1 returned no native entry.");
        var pool = fk_cpu_pool_new_v1((uint)lanes, spinUs, entry);
        if (pool == 0)
            throw new InvalidOperationException("Could not create the Native Rust vCPU pool.");
        _handle = new Handle(pool);
        Lanes = lanes;
        _round = new NativeRoundBuffers(lanes);
        _stopTrace = TryEnableStopTrace(pool);
    }

    private static bool TryEnableStopTrace(nint pool)
    {
        if (!GuestStopTrace.EnabledFromEnvironment()) return false;
        try
        {
            return fk_cpu_pool_set_stop_trace_v1(pool, 1) == 1;
        }
        catch
        {
            return false;
        }
    }

    private void ReportStopTrace(nint handle, ulong generation)
    {
        if (!_stopTrace) return;
        try
        {
            var snapshot = default(GuestStopTraceV1);
            if (fk_cpu_pool_stop_trace_v1(handle, generation, &snapshot, GuestStopTraceV1.AbiSize) != 1)
                return;
            if (!GuestStopTrace.Validate(in snapshot, generation))
                return;
            GuestStopTrace.WriteNative(in snapshot);
        }
        catch
        {
            // Diagnostic snapshot errors must not alter drain or cleanup proof.
        }
    }

    internal ulong NextSubmission()
    {
        while (true)
        {
            var next = Interlocked.Increment(ref _submission);
            if (next > 0) return (ulong)next;
            Interlocked.CompareExchange(ref _submission, 0, next);
        }
    }

    internal NativeFollowupPlan AcquireFollowupPlan(uint mode, int laneCount, int candidateCount, int maxRuns,
        ulong stop)
    {
        lock (_gate)
        {
            if (_roundActive || _leaseHeld || _currentGeneration != 0 ||
                _disposePending || _handleDisposed || _handle.IsClosed || _handle.IsInvalid)
                throw new InvalidOperationException(
                    "A Native CPU pool follow-up plan cannot be acquired while a round is active or the pool is disposed.");
            if (_plan == null)
                _plan = new NativeFollowupPlan(mode, laneCount, candidateCount, maxRuns, stop);
            else
                _plan.ResetFor(mode, laneCount, candidateCount, maxRuns, stop);
            return _plan;
        }
    }

    internal NativeRoundBuffers AcquireRound(NativeFollowupPlan? plan)
    {
        lock (_gate)
        {
            if (_roundActive || _leaseHeld || _currentGeneration != 0 ||
                _disposePending || _handleDisposed || _handle.IsClosed || _handle.IsInvalid)
                throw new InvalidOperationException("A Native CPU pool round is already active or disposed.");
            _round.Reset(plan);
            _roundActive = true;
            _roundProven = true; // no native round has started yet
            return _round;
        }
    }

    private bool TryEnterOwnerCall() => Interlocked.CompareExchange(ref _ownerCallActive, 1, 0) == 0;
    private void ExitOwnerCall() => Volatile.Write(ref _ownerCallActive, 0);

    internal void ReleaseRound()
    {
        if (!TryEnterOwnerCall()) return;
        try
        {
            var releaseHandle = false;
            var disposeHandle = false;
            lock (_gate)
            {
                if (!_roundActive) return;
                // Release is permitted only after a terminal 0/1 proof (or when
                // no native round was ever started). A live or wrong-generation
                // round keeps its buffers, roots and SafeHandle lease intact.
                if (!_roundProven || _currentGeneration != 0) return;
                _roundActive = false;
                _currentGeneration = 0;
                _roundProven = false;
                _round.Reset(null);
                if (_leaseHeld)
                {
                    _leaseHeld = false;
                    releaseHandle = true;
                }
                if (_disposePending)
                {
                    _disposePending = false;
                    if (!_handleDisposed)
                    {
                        _handleDisposed = true;
                        disposeHandle = true;
                    }
                    if (_plan != null)
                    {
                        _plan.Dispose();
                        _plan = null;
                    }
                }
            }
            if (releaseHandle) _handle.DangerousRelease();
            if (disposeHandle) _handle.Dispose();
        }
        finally
        {
            ExitOwnerCall();
        }
    }

    internal ulong Begin(NativeRoundBuffers buffers) => Begin(buffers, 0);

    internal ulong Begin(NativeRoundBuffers buffers, ulong continuationLimit)
    {
        if (!TryEnterOwnerCall())
            throw new InvalidOperationException("Concurrent Native CPU pool owner call.");
        try
        {
            nint handle;
            lock (_gate)
            {
                if (buffers != _round || buffers.Count != Lanes || !_roundActive ||
                    _currentGeneration != 0 || _disposePending)
                    return 0;
                if (_handle.IsClosed || _handle.IsInvalid || _leaseHeld) return 0;
                var added = false;
                _handle.DangerousAddRef(ref added);
                if (!added) return 0;
                _leaseHeld = true;
                handle = _handle.DangerousGetHandle();
            }
            ulong generation;
            try
            {
                generation = fk_cpu_pool_begin_v2(handle, buffers.RequestsPtr,
                    buffers.ResultsPtr, buffers.TimingsPtr, (uint)buffers.Count, buffers.PlanPtr,
                    continuationLimit);
            }
            catch
            {
                ReleaseFailedBegin();
                throw;
            }
            if (generation == 0)
            {
                ReleaseFailedBegin();
                return 0;
            }
            lock (_gate)
            {
                _currentGeneration = generation;
                _roundProven = false;
            }
            return generation;
        }
        finally
        {
            ExitOwnerCall();
        }
    }

    private void ReleaseFailedBegin()
    {
        var releaseHandle = false;
        var disposeHandle = false;
        var disposePlan = false;
        lock (_gate)
        {
            _currentGeneration = 0;
            _roundProven = true;
            if (_leaseHeld)
            {
                _leaseHeld = false;
                releaseHandle = true;
            }
            if (_disposePending)
            {
                _disposePending = false;
                if (!_handleDisposed)
                {
                    _handleDisposed = true;
                    disposeHandle = true;
                }
                disposePlan = true;
            }
        }
        if (releaseHandle) _handle.DangerousRelease();
        if (disposeHandle) _handle.Dispose();
        if (disposePlan && _plan != null)
        {
            var plan = _plan;
            _plan = null;
            plan.Dispose();
        }
    }

    internal int Inline(ulong generation)
    {
        if (!InlineLaneZero || generation == 0) return 0;
        if (!TryEnterOwnerCall()) return 0;
        try
        {
            nint handle;
            lock (_gate)
            {
                if (!_roundActive || !_leaseHeld || _currentGeneration != generation ||
                    _handle.IsClosed || _handle.IsInvalid)
                    return 0;
                handle = _handle.DangerousGetHandle();
            }
            return fk_cpu_pool_inline_v1(handle, generation);
        }
        finally
        {
            ExitOwnerCall();
        }
    }

    internal int Advance(ulong generation, uint mode)
    {
        if (mode > AdvanceWaitRenewOne) return AdvanceRejected;
        if (!TryEnterOwnerCall()) return AdvanceRejected;
        try
        {
            return AdvanceCore(generation, mode);
        }
        finally
        {
            ExitOwnerCall();
        }
    }

    private int AdvanceCore(ulong generation, uint mode)
    {
        if (mode > AdvanceWaitRenewOne) return AdvanceRejected;
        nint handle;
        lock (_gate)
        {
            // A stale caller must not touch the live round. Preserve the active
            // generation, lent buffers, roots and handle lease on rejection.
            if (!_roundActive || !_leaseHeld || generation == 0 || _currentGeneration != generation ||
                _handle.IsClosed || _handle.IsInvalid)
                return AdvanceRejected;
            handle = _handle.DangerousGetHandle();
        }
        // Native may wait for worker lanes executing the CPU/native entry; never
        // hold _gate or an OS lock across this call.
        var result = fk_cpu_pool_advance_v1(handle, generation, mode);
        if (result is AdvanceDrainedSuccess or AdvanceDrainedFailed)
        {
            lock (_gate)
            {
                if (_currentGeneration == generation)
                {
                    _currentGeneration = 0;
                    _roundProven = true;
                }
            }
            ReportStopTrace(handle, generation);
            return result;
        }
        if (result is AdvancePending or AdvancePendingProgress or AdvanceRejected)
            return result;
        // Unknown native result codes are rejected without disturbing the live
        // generation or borrowed buffers.
        return AdvanceRejected;
    }

    internal int End(ulong generation)
    {
        if (!TryEnterOwnerCall()) return AdvanceRejected;
        try
        {
            while (true)
            {
                var result = AdvanceCore(generation, AdvanceWaitOne);
                if (result is AdvanceDrainedSuccess or AdvanceDrainedFailed or AdvanceRejected)
                    return result;
                if (result is not (AdvancePending or AdvancePendingProgress))
                    return AdvanceRejected;
                // 2/3: pending or one completion processed; keep waiting.
            }
        }
        finally
        {
            ExitOwnerCall();
        }
    }

    public void Dispose()
    {
        var disposeHandle = false;
        NativeFollowupPlan? disposePlan = null;
        lock (_gate)
        {
            _disposePending = true;
            if (_roundActive || _currentGeneration != 0 || _leaseHeld) return;
            _disposePending = false;
            if (!_handleDisposed)
            {
                _handleDisposed = true;
                disposeHandle = true;
            }
            disposePlan = _plan;
            _plan = null;
        }
        if (disposeHandle) _handle.Dispose();
        disposePlan?.Dispose();
    }
}

// Reusable per-pool pinned storage. Arrays are allocated pinned once and reset
// only after End/Release; no GCHandles are created or leaked.
internal sealed unsafe class NativeRoundBuffers
{
    internal readonly int Count;
    internal readonly NativeSliceRequest[] Requests;
    internal readonly NativeSliceResult[] Results;
    internal readonly NativeLaneTiming[] Timings;
#if FIBER_AARCH64_SMP && FIBER_GUEST_AARCH64
    internal readonly AArch64Native.KernelRound[] KernelRounds;
#endif
    internal NativeFollowupPlan? Followup { get; private set; }

    internal NativeRoundBuffers(int count)
    {
        Count = count;
        Requests = GC.AllocateArray<NativeSliceRequest>(count, pinned: true);
        Results = GC.AllocateArray<NativeSliceResult>(count, pinned: true);
        Timings = GC.AllocateArray<NativeLaneTiming>(count, pinned: true);
#if FIBER_AARCH64_SMP && FIBER_GUEST_AARCH64
        KernelRounds = GC.AllocateArray<AArch64Native.KernelRound>(count, pinned: true);
#endif
    }

    private static T* Pointer<T>(T[] array) where T : unmanaged =>
        (T*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(array));

    internal NativeSliceRequest* RequestsPtr => Pointer(Requests);
    internal NativeSliceResult* ResultsPtr => Pointer(Results);
    internal NativeLaneTiming* TimingsPtr => Pointer(Timings);
    internal NativePoolFollowup* PlanPtr => Followup?.PlanPtr;

#if FIBER_AARCH64_SMP && FIBER_GUEST_AARCH64
    internal ref AArch64Native.KernelRound KernelRound(int lane) => ref KernelRounds[lane];

    internal ulong KernelRoundPointer(int lane) =>
        (ulong)(nint)Pointer(KernelRounds) + (ulong)(lane * Unsafe.SizeOf<AArch64Native.KernelRound>());
#endif

    internal void Reset(NativeFollowupPlan? plan)
    {
        Followup?.ReleaseRoundData();
        Followup = plan;
        Array.Clear(Requests);
        Array.Clear(Results);
        Array.Clear(Timings);
#if FIBER_AARCH64_SMP && FIBER_GUEST_AARCH64
        Array.Clear(KernelRounds);
#endif
    }
}

// Candidate request/result/ticket/run arrays for Rust-dispatched ready-lease or
// local-futex followups. All native-visible arrays are pinned for lifetime via
// GC.AllocateArray; roots/SafeHandles are released in Dispose after end.
internal sealed unsafe class NativeFollowupPlan : IDisposable
{
    internal uint Mode { get; private set; }
    internal int LaneCount { get; private set; }
    internal int CandidateCount { get; private set; }
    internal int MaxRuns { get; private set; }
    internal NativeSliceRequest[] Requests;
    internal NativeSliceResult[] Results;
    internal ulong[] Tickets;
    internal uint[] RunCounts;
    internal NativeBorrowedRun[] Runs;
    internal object?[] Roots;
#if FIBER_AARCH64_SMP && FIBER_GUEST_AARCH64
    internal AArch64Native.KernelRound[] KernelRounds;
#endif
    internal ulong LeasesGeneration;
    internal ulong Source;
    internal ulong Stop;
    internal bool[] KernelUsed;
    internal bool[] Prepared;
    internal bool[] FailedSlots;
    internal bool[] ClaimedSlots;
    internal FiberTaskStatus[] PreviousStatus;
    private readonly NativePoolFollowup[] _plan = GC.AllocateArray<NativePoolFollowup>(1, pinned: true);
    private SafeHandle? _sourceHandle;
    private bool _sourceHeld;
    private bool _disposed;

    internal NativeFollowupPlan(uint mode, int laneCount, int candidateCount, int maxRuns, ulong stop)
    {
        Requests = GC.AllocateArray<NativeSliceRequest>(Math.Max(1, candidateCount), pinned: true);
        Results = GC.AllocateArray<NativeSliceResult>(Math.Max(1, candidateCount), pinned: true);
        Tickets = GC.AllocateArray<ulong>(Math.Max(1, candidateCount), pinned: true);
        RunCounts = GC.AllocateArray<uint>(Math.Max(1, laneCount), pinned: true);
        Runs = GC.AllocateArray<NativeBorrowedRun>(Math.Max(1, laneCount * maxRuns), pinned: true);
        Roots = new object?[Math.Max(1, candidateCount)];
        KernelUsed = new bool[Math.Max(1, candidateCount)];
        Prepared = new bool[Math.Max(1, candidateCount)];
        FailedSlots = new bool[Math.Max(1, candidateCount)];
        ClaimedSlots = new bool[Math.Max(1, candidateCount)];
        PreviousStatus = new FiberTaskStatus[Math.Max(1, candidateCount)];
#if FIBER_AARCH64_SMP && FIBER_GUEST_AARCH64
        KernelRounds = GC.AllocateArray<AArch64Native.KernelRound>(Math.Max(1, candidateCount), pinned: true);
#endif
        ResetFor(mode, laneCount, candidateCount, maxRuns, stop);
    }

    internal void ResetFor(uint mode, int laneCount, int candidateCount, int maxRuns, ulong stop)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(NativeFollowupPlan));
        ReleaseRoundData();
        if (Requests.Length < candidateCount)
        {
            Requests = GC.AllocateArray<NativeSliceRequest>(candidateCount, pinned: true);
            Results = GC.AllocateArray<NativeSliceResult>(candidateCount, pinned: true);
            Tickets = GC.AllocateArray<ulong>(candidateCount, pinned: true);
            Roots = new object?[candidateCount];
            KernelUsed = new bool[candidateCount];
            Prepared = new bool[candidateCount];
            FailedSlots = new bool[candidateCount];
            ClaimedSlots = new bool[candidateCount];
            PreviousStatus = new FiberTaskStatus[candidateCount];
#if FIBER_AARCH64_SMP && FIBER_GUEST_AARCH64
            KernelRounds = GC.AllocateArray<AArch64Native.KernelRound>(candidateCount, pinned: true);
#endif
        }
        if (RunCounts.Length < laneCount)
            RunCounts = GC.AllocateArray<uint>(laneCount, pinned: true);
        var requiredRuns = laneCount * maxRuns;
        if (Runs.Length < requiredRuns || MaxRuns != maxRuns)
            Runs = GC.AllocateArray<NativeBorrowedRun>(Math.Max(1, requiredRuns), pinned: true);
        Mode = mode;
        LaneCount = laneCount;
        CandidateCount = candidateCount;
        MaxRuns = maxRuns;
        Stop = stop;
    }

    internal void HoldSource(SafeHandle? handle)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(NativeFollowupPlan));
        if (handle == null) return;
        var added = false;
        handle.DangerousAddRef(ref added);
        if (!added) throw new ObjectDisposedException(nameof(handle));
        _sourceHandle = handle;
        _sourceHeld = true;
    }

    private static T* Pointer<T>(T[] array) where T : unmanaged =>
        array.Length == 0 ? null : (T*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(array));

    internal NativePoolFollowup* PlanPtr
    {
        get
        {
            if (_disposed) throw new ObjectDisposedException(nameof(NativeFollowupPlan));
            SyncPlan();
            return (NativePoolFollowup*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_plan));
        }
    }

    private void SyncPlan()
    {
        _plan[0] = new NativePoolFollowup
        {
            Size = NativeCpuAbi.FollowupSize,
            Version = NativeCpuAbi.Version,
            Mode = Mode,
            CandidateCount = (uint)CandidateCount,
            Requests = (nint)Pointer(Requests),
            Results = (nint)Pointer(Results),
            LeasesGeneration = Mode == NativeCpuAbi.FollowupReadyLease ? LeasesGeneration : 0,
            MaxRuns = (uint)MaxRuns,
            RunCapacity = (uint)Runs.Length,
            Runs = (nint)Pointer(Runs),
            LaneCount = (uint)LaneCount,
            CacheLane = 0,
            Stop = Stop,
            Source = Source,
            Tickets = Mode == NativeCpuAbi.FollowupLocalFutex ? (nint)Pointer(Tickets) : 0,
            RunCounts = (nint)Pointer(RunCounts)
        };
    }

#if FIBER_AARCH64_SMP && FIBER_GUEST_AARCH64
    internal ref AArch64Native.KernelRound KernelRound(int slot) => ref KernelRounds[slot];

    internal ulong KernelRoundPointer(int slot) =>
        (ulong)(nint)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(KernelRounds)) +
        (ulong)(slot * Unsafe.SizeOf<AArch64Native.KernelRound>());
#endif

    internal void ReleaseRoundData()
    {
        if (_sourceHeld)
        {
            _sourceHeld = false;
            _sourceHandle?.DangerousRelease();
            _sourceHandle = null;
        }
        LeasesGeneration = 0;
        Source = 0;
        Stop = 0;
        var candidates = Math.Min(CandidateCount, Requests.Length);
        if (candidates > 0)
        {
            Array.Clear(Roots, 0, Math.Min(candidates, Roots.Length));
            Array.Clear(Prepared, 0, Math.Min(candidates, Prepared.Length));
            Array.Clear(FailedSlots, 0, Math.Min(candidates, FailedSlots.Length));
            Array.Clear(ClaimedSlots, 0, Math.Min(candidates, ClaimedSlots.Length));
            Array.Clear(KernelUsed, 0, Math.Min(candidates, KernelUsed.Length));
            Array.Clear(Tickets, 0, candidates);
            Array.Clear(Requests, 0, candidates);
            Array.Clear(Results, 0, candidates);
#if FIBER_AARCH64_SMP && FIBER_GUEST_AARCH64
            Array.Clear(KernelRounds, 0, Math.Min(candidates, KernelRounds.Length));
#endif
        }
        var lanes = Math.Min(LaneCount, RunCounts.Length);
        if (lanes > 0) Array.Clear(RunCounts, 0, lanes);
        var runs = Math.Min(LaneCount * MaxRuns, Runs.Length);
        if (runs > 0) Array.Clear(Runs, 0, runs);
        CandidateCount = 0;
        LaneCount = 0;
        MaxRuns = 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseRoundData();
    }
}
#endif
