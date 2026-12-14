using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Fiberish.Memory;
using Fiberish.Cpu.Native;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.X86.Native;
using X86Native = Fiberish.X86.Native.X86Native;

namespace Fiberish.Core;

[Flags]
internal enum NativeFaultAccess
{
    Read = 0,
    Write = 1,
    Execute = 2,
    Restartable = 4
}

public enum EngineCloneMemoryMode
{
    InlineClone = 0,
    SkipMmu = 1
}

public partial class Engine : IGuestCpu, IDisposable
{
    internal const uint BlockDumpMagic = 0x324b4c42; // "BLK2"
    internal const int BlockDumpFormatVersion = 3;

    private static readonly ConcurrentDictionary<nuint, ConcurrentDictionary<nint, byte>> MmuAttachmentRegistry = new();
    private MmuHandle _currentMmu = null!;
    private bool _disposed;
    private GCHandle _gcHandle;
    private Func<Engine, uint, bool>? _taskInterruptHandler;
    private static readonly bool DefaultSyscallFrameEnabled =
        Environment.GetEnvironmentVariable("FIBERISH_DISABLE_SYSCALL_FRAME") != "1";
    private bool _syscallFrameEnabled = DefaultSyscallFrameEnabled;

    internal bool SyscallFrameEnabled
    {
        get => _syscallFrameEnabled;
        set
        {
            _syscallFrameEnabled = value;
            RegisterTaskSyscallFrameHook();
        }
    }

    internal void InstallTaskInterruptHandler(Func<Engine, uint, bool> handler)
    {
        _taskInterruptHandler = handler;
        InterruptHandler = handler;
        RegisterTaskSyscallFrameHook();
    }

    private unsafe void RegisterTaskSyscallFrameHook()
    {
        // Both SMP modes have their own deferred-service and owner-window
        // protocols. Keep their ordinary interrupt ABI until they can consume
        // frames without retaining a worker's stack pointer across handoff.
#if !FIBER_AARCH64_SMP && !FIBER_I386_SMP
        if (_taskInterruptHandler != null && State != IntPtr.Zero && !_disposed)
            X86Native.SetSyscallFrameHook(State,
                _syscallFrameEnabled ? &OnNativeSyscallFrame : null, GCHandle.ToIntPtr(_gcHandle));
#endif
    }

    public unsafe Engine(MemoryRuntimeContext memoryContext)
    {
        ArgumentNullException.ThrowIfNull(memoryContext);
        MemoryContext = memoryContext;
        State = memoryContext.CreateCpuState();
        if (State == IntPtr.Zero)
            throw new InvalidOperationException("Failed to create Fiberish state");

        // Create GCHandle to this object so it can be retrieved in callbacks
        _gcHandle = GCHandle.Alloc(this);

        // Register callbacks
        X86Native.SetExtendedFaultCallback(State, &OnNativeFault, GCHandle.ToIntPtr(_gcHandle));
        X86Native.SetInterruptHook(State, 0x80, &OnNativeInterrupt, GCHandle.ToIntPtr(_gcHandle));
        X86Native.SetInterruptHook(State, 3, &OnNativeInterrupt, GCHandle.ToIntPtr(_gcHandle));
        X86Native.SetInterruptHook(State, 6, &OnNativeInterrupt, GCHandle.ToIntPtr(_gcHandle));
        X86Native.SetLogCallback(State, &OnNativeLog, GCHandle.ToIntPtr(_gcHandle));
        InitializeCurrentMmuFromState();
        if (IsAArch64) RegisterArmFaultCallback();
    }

    protected Engine(bool mock)
    {
        MemoryContext = new MemoryRuntimeContext();
        if (mock)
            State = IntPtr.Zero;
        else
            throw new ArgumentException("Use parameterless constructor for real engine", nameof(mock));
    }

    internal unsafe Engine(IntPtr state, MemoryRuntimeContext memoryContext)
    {
        MemoryContext = memoryContext;
        State = state;
        _gcHandle = GCHandle.Alloc(this);
        X86Native.SetExtendedFaultCallback(State, &OnNativeFault, GCHandle.ToIntPtr(_gcHandle));
        X86Native.SetInterruptHook(State, 0x80, &OnNativeInterrupt, GCHandle.ToIntPtr(_gcHandle));
        X86Native.SetInterruptHook(State, 3, &OnNativeInterrupt, GCHandle.ToIntPtr(_gcHandle));
        X86Native.SetInterruptHook(State, 6, &OnNativeInterrupt, GCHandle.ToIntPtr(_gcHandle));
        X86Native.SetLogCallback(State, &OnNativeLog, GCHandle.ToIntPtr(_gcHandle));
        InitializeCurrentMmuFromState();
        if (IsAArch64) RegisterArmFaultCallback();
    }

    public IntPtr State { get; private set; }
    internal GCHandle GcHandle => _gcHandle;
    internal VMAManager? RegisteredAddressSpace { get; set; }
#if FIBER_NATIVE_KERNEL
    private readonly NativeEngineAdmission _codeCacheAdmission = new();
    internal long AddressSpaceCodeCacheSequenceSeen { get => _codeCacheAdmission.Seen; set => _codeCacheAdmission.Seen = value; }
    internal bool NeedsCodeCacheSync(long current) => _codeCacheAdmission.Needs(current);
#else
    internal long AddressSpaceCodeCacheSequenceSeen { get; set; }
    internal bool NeedsCodeCacheSync(long current) => AddressSpaceCodeCacheSequenceSeen < current;
#endif
    internal nuint CurrentMmuIdentityInternal => _currentMmu.Identity;
    internal MmuHandle CurrentMmuInternal => _currentMmu.AddRefHandle();
    internal nuint CurrentMmuIdentity => CurrentMmuIdentityInternal;
    internal MmuHandle CurrentMmu => CurrentMmuInternal;

    // Callbacks
    public Func<Engine, ulong, bool, bool>? FaultHandler { get; set; }
    internal Func<Engine, ulong, NativeFaultAccess, bool>? ExtendedFaultHandler { get; set; }
    public Func<Engine, uint, bool>? InterruptHandler { get; set; }

    public Action<Engine, int, string>? LogHandler { get; set; }

    // New resolver for synchronous fault handling during safe access
    public Func<ulong, bool, bool>? PageFaultResolver { get; set; }

    // Context Owner (e.g. FiberTask) to avoid ThreadStatic lookups
    public object? Owner { get; set; }

    public MemoryRuntimeContext MemoryContext { get; }

    // Current syscall manager while this engine is executing a syscall.
    public SyscallManager? CurrentSyscallManager { get; internal set; }

    public int CurrentMmuAttachmentCount => GetAttachmentCount(_currentMmu.Identity);

    internal List<VMAManager.NativeRange> AddressSpaceInvalidationScratch { get; } = [];

    public virtual uint Eip
    {
        get => X86Native.GetEIP(State);
        set => X86Native.SetEIP(State, value);
    }

    public virtual uint Eflags
    {
        get => X86Native.GetEFLAGS(State);
        set => X86Native.SetEFLAGS(State, value);
    }

    public virtual EmuStatus Status => (EmuStatus)X86Native.GetStatus(State);

    public virtual int FaultVector => X86Native.GetFaultVector(State);

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    private void AssertSchedulerThread([CallerMemberName] string? caller = null)
    {
        if (Owner is FiberTask task)
            task.CommonKernel.AssertSchedulerThread(caller);
    }

    private void AssertNotDisposed([CallerMemberName] string? caller = null)
    {
        if (!_disposed && State != IntPtr.Zero) return;

        var ownerDetails = Owner switch
        {
            FiberTask ownerTask =>
                $"ownerTid={ownerTask.TID} ownerPid={ownerTask.PID} ownerStatus={ownerTask.Status} ownerMode={ownerTask.ExecutionMode} ownerExited={ownerTask.Exited}",
            null => "owner=<null>",
            _ => $"ownerType={Owner.GetType().Name}"
        };
        throw new ObjectDisposedException(nameof(Engine),
            $"Engine accessed after disposal in {caller}. state=0x{State.ToInt64():X} disposed={_disposed} {ownerDetails}");
    }

    internal void EnsureAddressSpaceSynchronized()
    {
        AssertNotDisposed();
        AssertSchedulerThread();
        // The engine's active address space can differ from its owner process during
        // staged exec loading. Prefer the syscall manager's current memory, which is
        // what user copies and fault resolution use, and only fall back to the owner.
        var mem = CurrentSyscallManager?.Mem;
        if (mem == null && Owner is FiberTask task)
            mem = task.Process.Mem;
        if (mem == null) return;
        ProcessAddressSpaceSync.SyncEngineBeforeRun(mem, this, (Owner as FiberTask)?.Process);
    }

    private void InitializeCurrentMmuFromState()
    {
        var handle = X86Native.EngineGetMmu(State);
        if (handle == IntPtr.Zero)
            throw new InvalidOperationException("Failed to get MMU handle from engine state.");
        _currentMmu = new MmuHandle(handle);
        RegisterAttachment(_currentMmu);
        Debug.Assert(_currentMmu.Identity != 0);
    }

    private bool TryRegisterAttachment(MmuHandle mmu)
    {
        var id = mmu.Identity;
        var engineKey = State;
        var engines = MmuAttachmentRegistry.GetOrAdd(id, _ => new ConcurrentDictionary<nint, byte>());
        return engines.TryAdd(engineKey, 0);
    }

    private bool TryUnregisterAttachment(MmuHandle mmu)
    {
        var id = mmu.Identity;
        var engineKey = State;
        if (!MmuAttachmentRegistry.TryGetValue(id, out var engines))
            return false;
        if (!engines.TryRemove(engineKey, out _))
            return false;
        if (engines.IsEmpty)
            MmuAttachmentRegistry.TryRemove(new KeyValuePair<nuint, ConcurrentDictionary<nint, byte>>(id, engines));
        return true;
    }

    private void RegisterAttachment(MmuHandle mmu)
    {
        var id = mmu.Identity;
        if (!TryRegisterAttachment(mmu))
            throw new InvalidOperationException($"Engine already attached to MMU {id}.");
    }

    private void UnregisterAttachment(MmuHandle mmu)
    {
        var id = mmu.Identity;
        if (!TryUnregisterAttachment(mmu))
            throw new InvalidOperationException($"Engine attachment missing for MMU {id}.");
    }

    public static int GetAttachmentCount(nuint mmuId)
    {
        return MmuAttachmentRegistry.TryGetValue(mmuId, out var engines) ? engines.Count : 0;
    }

    private bool TrySwapCurrentMmu(MmuHandle next, out string? error)
    {
        var previous = _currentMmu;
        if (previous.Identity == next.Identity)
        {
            next.Dispose();
            error = null;
            return true;
        }

        if (!TryRegisterAttachment(next))
        {
            error = $"Failed to register attachment for MMU {next.Identity}.";
            return false;
        }

        _currentMmu = next;
        if (!TryUnregisterAttachment(previous))
        {
            _currentMmu = previous;
            _ = TryUnregisterAttachment(next);
            error = $"Failed to unregister previous MMU attachment {previous.Identity}.";
            return false;
        }

        previous.Dispose();
        Debug.Assert(GetAttachmentCount(_currentMmu.Identity) > 0);
        error = null;
        return true;
    }

    [UnmanagedCallersOnly]
    private static void OnNativeLog(int level, IntPtr msgPtr, IntPtr userdata)
    {
        try
        {
            if (userdata == IntPtr.Zero) return;
            var handle = GCHandle.FromIntPtr(userdata);
            if (handle.Target is Engine engine && engine.LogHandler != null)
            {
#if FIBER_AARCH64_SMP
                engine.QuiesceMixedGuestPeers();
#endif
                var msg = Marshal.PtrToStringUTF8(msgPtr);
                if (msg == null) return;
#if FIBER_I386_SMP
                if (engine.TryDeferI386Log(level, msg)) return;
#endif
                engine.LogHandler(engine, level, msg);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Engine] Exception in OnNativeLog: {ex}");
        }
    }

    [UnmanagedCallersOnly]
    private static int OnNativeFault(IntPtr state, uint addr, int accessFlags, IntPtr userdata)
        => InvokeNativeFault(addr, accessFlags, userdata);

#if FIBER_GUEST_AARCH64
    [UnmanagedCallersOnly]
    private static int OnNativeArmFault(IntPtr state, ulong addr, int accessFlags, IntPtr userdata)
    {
#if FIBER_AARCH64_SMP
        if (userdata != IntPtr.Zero && GCHandle.FromIntPtr(userdata).Target is Engine engine)
        {
            var access = (NativeFaultAccess)accessFlags;
            if (engine.TryHandleParallelArmFault(addr, access)) return 1;
            if (engine.TryDeferArmFault(addr, access)) return 0;
        }
#endif
        return InvokeNativeFault(addr, accessFlags, userdata);
    }
#endif

    private unsafe void RegisterArmFaultCallback()
    {
#if FIBER_GUEST_AARCH64
        if (State != IntPtr.Zero)
            AArch64Native.SetExtendedFaultCallback(State, &OnNativeArmFault, GCHandle.ToIntPtr(_gcHandle));
#endif
    }

    private static int InvokeNativeFault(ulong addr, int accessFlags, IntPtr userdata)
    {
        try
        {
            if (userdata == IntPtr.Zero) return 0;
            var handle = GCHandle.FromIntPtr(userdata);
            if (handle.Target is Engine engine)
            {
#if FIBER_I386_SMP
                if (engine.TryDeferI386Fault()) return 0;
#endif
#if FIBER_AARCH64_SMP
                engine.QuiesceMixedGuestPeers();
#endif
                var access = (NativeFaultAccess)accessFlags;
                var handled = engine.ExtendedFaultHandler?.Invoke(engine, addr, access) ??
                              engine.FaultHandler?.Invoke(engine, addr, (access & NativeFaultAccess.Write) != 0);
                return handled == true ? 1 : 0;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Engine] Exception in OnNativeFault: {ex}");
        }

        return 0;
    }

    [UnmanagedCallersOnly]
    internal static int OnNativeInterrupt(IntPtr state, uint vector, IntPtr userdata)
    {
        try
        {
            if (userdata == IntPtr.Zero) return 0;
            if (GCHandle.FromIntPtr(userdata).Target is Engine engine)
                return engine.DispatchNativeInterrupt(vector);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Engine] Exception in OnNativeInterrupt: {ex}");
        }

        return 0;
    }

    private int DispatchNativeInterrupt(uint vector)
    {
#if FIBER_I386_SMP
        if (TryDeferI386Interrupt(vector)) return 1;
#endif
#if FIBER_AARCH64_SMP
        if (TryCompleteParallelInterrupt(vector)) return 1;
        if (TryDeferGuestService(GuestService.Interrupt, vector)) return 1;
        QuiesceMixedGuestPeers();
#endif
        InterruptHandler?.Invoke(this, vector);
        return 1; // Preserve the legacy handled result.
    }

    [UnmanagedCallersOnly]
    private static unsafe int OnNativeSyscallFrame(nint state, X86Native.SyscallFrame* frame, nint userdata)
    {
        try
        {
            if (userdata == 0 || GCHandle.FromIntPtr(userdata).Target is not Engine engine)
                return 0;

            // Call custom/public interrupt handlers through the original path.
            // Only the exact task-owned handler may consume this frame.
#if !FIBER_AARCH64_SMP && !FIBER_I386_SMP
            if (frame != null && engine._syscallFrameEnabled &&
                engine._taskInterruptHandler != null &&
                ReferenceEquals(engine.InterruptHandler, engine._taskInterruptHandler) &&
                engine.Owner is FiberTask task && ReferenceEquals(task.CPU, engine))
            {
                task.HandleSyscallFrame(engine, frame);
                return 1;
            }
#endif
            return engine.DispatchNativeInterrupt(0x80);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Engine] Exception in OnNativeSyscallFrame: {ex}");
        }
        return 0;
    }

    /// <summary>
    ///     Clone engine execution state.
    ///     A separate MMU copies the mappings and shares the backing pages.
    /// </summary>
    public Engine Clone(bool shareMem, EngineCloneMemoryMode memoryMode = EngineCloneMemoryMode.InlineClone)
    {
        AssertSchedulerThread();
        if (shareMem && memoryMode != EngineCloneMemoryMode.InlineClone)
            throw new ArgumentException(
                "shareMem=true only supports EngineCloneMemoryMode.InlineClone.",
                nameof(memoryMode));

        var skipMmu = !shareMem && memoryMode == EngineCloneMemoryMode.SkipMmu;
        var newState = X86Native.Clone(State, shareMem ? 1 : 0);
        if (newState == IntPtr.Zero)
            throw new InvalidOperationException("Failed to clone Fiberish state.");

        var newEngine = new Engine(newState, MemoryContext)
        {
#if FIBER_GUEST_I386 && FIBER_GUEST_AARCH64
            Architecture = Architecture,
#endif
            FaultHandler = FaultHandler,
            InterruptHandler = InterruptHandler,
            PageFaultResolver = PageFaultResolver,
            LogHandler = LogHandler // Copy the handler delegate
        };

        if (newEngine.IsAArch64) newEngine.RegisterArmFaultCallback();
        if (skipMmu)
        {
            using var detached = newEngine.DetachOwnedMmuHandle();
        }

        return newEngine;
    }

    internal void ShareMmuFrom(Engine source)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var handle = source.CurrentMmuInternal;
        AttachOwnedMmuHandle(handle);
    }

    internal void AttachOwnedMmuHandle(MmuHandle mmu, bool forExec = false)
    {
        AssertSchedulerThread();
        ArgumentNullException.ThrowIfNull(mmu);
        mmu.ThrowIfInvalid();
        if (mmu.Identity == _currentMmu.Identity) return;

        using var previous = _currentMmu.AddRefHandle();
        MmuHandle? nextOwned = null;
        try
        {
            nextOwned = mmu.AddRefHandle();
            var attached = forExec
                ? X86Native.EngineAttachMmuForExec(State, mmu.DangerousMmuHandle())
                : X86Native.EngineAttachMmu(State, mmu.DangerousMmuHandle());
            if (attached == 0)
                throw new InvalidOperationException("Failed to attach MMU to engine.");

            if (!TrySwapCurrentMmu(nextOwned, out var swapError))
            {
                var rollbackRc = forExec
                    ? X86Native.EngineAttachMmuForExec(State, previous.DangerousMmuHandle())
                    : X86Native.EngineAttachMmu(State, previous.DangerousMmuHandle());
                if (rollbackRc == 0)
                    throw new InvalidOperationException(
                        $"MMU attach swap failed and rollback failed: {swapError}");
                Debug.Assert(_currentMmu.Identity == previous.Identity);
                throw new InvalidOperationException(
                    $"MMU attach succeeded but managed state swap failed: {swapError}");
            }

            nextOwned = null;
        }
        finally
        {
            nextOwned?.Dispose();
        }
    }

    internal MmuHandle CaptureCurrentMmuHandle()
    {
        AssertSchedulerThread();
        return _currentMmu.AddRefHandle();
    }

    internal void ReplaceMmu(MmuHandle mmu)
    {
        AttachOwnedMmuHandle(mmu);
    }

    internal MmuHandle DetachOwnedMmuHandle()
    {
        AssertSchedulerThread();
        using var previous = _currentMmu.AddRefHandle();
        var detachedHandle = X86Native.EngineDetachMmu(State);
        if (detachedHandle == IntPtr.Zero)
            throw new InvalidOperationException("Failed to detach MMU from engine.");

        var nextCurrentRaw = X86Native.EngineGetMmu(State);
        if (nextCurrentRaw == IntPtr.Zero)
        {
            X86Native.MmuRelease(detachedHandle);
            throw new InvalidOperationException("Detached MMU but failed to fetch replacement MMU.");
        }

        var detached = new MmuHandle(detachedHandle);
        var nextCurrent = new MmuHandle(nextCurrentRaw);
        if (!TrySwapCurrentMmu(nextCurrent, out var swapError))
        {
            var rollbackRc = X86Native.EngineAttachMmu(State, previous.DangerousMmuHandle());
            nextCurrent.Dispose();
            detached.Dispose();
            if (rollbackRc == 0)
                throw new InvalidOperationException(
                    $"MMU detach swap failed and rollback failed: {swapError}");
            Debug.Assert(_currentMmu.Identity == previous.Identity);
            throw new InvalidOperationException(
                $"MMU detach succeeded but managed state swap failed: {swapError}");
        }

        return detached;
    }

    internal MmuHandle DetachMmu()
    {
        return DetachOwnedMmuHandle();
    }

    public void MemUnmap(ulong addr, ulong size)
    {
        if (IsAArch64) AArch64Native.MemUnmap(State, addr, size);
        else X86Native.MemUnmap(State, checked((uint)addr), checked((uint)size));
    }

    /// <summary>Map caller-owned backing. Keep it alive for the lifetime of all mappings and clones.</summary>
    public bool MemMapHostPage(ulong addr, IntPtr hostPage, byte perms)
        => MemMapHostPage(addr, hostPage, perms, stableBacking: false);

    internal unsafe bool MemMapHostPage(ulong addr, IntPtr hostPage, byte perms, bool stableBacking, bool anonymousBacking = false)
    {
        const byte stableBackingFlag = 1 << 6;
        var mappingFlags = (byte)(perms & ~stableBackingFlag);
#if FIBER_I386_SMP
        if (stableBacking) mappingFlags |= stableBackingFlag;
        const byte i386AnonymousFlag = 1 << 4;
        mappingFlags = (byte)(mappingFlags & ~i386AnonymousFlag);
        if (!IsAArch64 && stableBacking && anonymousBacking) mappingFlags |= i386AnonymousFlag;
#else
        if (stableBacking && IsAArch64) mappingFlags |= stableBackingFlag;
#endif
        return IsAArch64
            ? AArch64Native.MemMapHostPage(State, addr, (void*)hostPage, mappingFlags) != 0
            : addr <= uint.MaxValue && X86Native.MemMapHostPage(State, (uint)addr, (void*)hostPage, mappingFlags) != 0;
    }

    internal ulong UserAddressLimit => IsAArch64 ? LinuxConstants.TaskSizeAArch64 : 1UL << 32;

    internal bool IsUserRange(ulong address, ulong size)
        => address <= UserAddressLimit && size <= UserAddressLimit - address;

    private unsafe void* ResolveUserPointer(ulong address, bool write)
    {
        if (IsAArch64)
            return write ? AArch64Native.ResolvePtrForWrite(State, address) : AArch64Native.ResolvePtrForRead(State, address);
        if (address > uint.MaxValue) return null;
        return write ? X86Native.ResolvePtrForWrite(State, (uint)address) : X86Native.ResolvePtrForRead(State, (uint)address);
    }

    public unsafe IntPtr GetPhysicalAddressSafe(ulong vaddr, bool isWrite)
    {
        EnsureAddressSpaceSynchronized();
        return (IntPtr)ResolveUserPointer(vaddr, isWrite);
    }

    public unsafe bool TryGetWritableUserBuffer(ulong vaddr, int maxLen, out Span<byte> buffer)
    {
        EnsureAddressSpaceSynchronized();

        if (maxLen < 0)
        {
            buffer = default;
            return false;
        }

        if (maxLen == 0)
        {
            buffer = Span<byte>.Empty;
            return true;
        }

        var ptr = ResolveUserPointer(vaddr, true);
        if (ptr == null && TryResolveUserAccessFault(vaddr, true))
            ptr = ResolveUserPointer(vaddr, true);

        if (ptr == null)
        {
            buffer = default;
            return false;
        }

        var pageOffset = vaddr & 0xFFF;
        var chunkLen = Math.Min(maxLen, 4096 - (int)pageOffset);
        buffer = new Span<byte>((byte*)ptr, chunkLen);
        return true;
    }

    internal unsafe int GatherUserBufferSegments(
        ArraySegment<Iovec> iovs,
        int startIovIndex,
        uint startIovOffset,
        bool isWrite,
        int maxBytes,
        Span<ResolvedBufferSegment> segments,
        out int bytesResolved,
        out int nextIovIndex,
        out uint nextIovOffset)
    {
        EnsureAddressSpaceSynchronized();

        bytesResolved = 0;
        nextIovIndex = startIovIndex;
        nextIovOffset = startIovOffset;

        if (maxBytes <= 0 || startIovIndex < 0 || startIovIndex > iovs.Count || segments.Length == 0)
            return 0;

        var segmentCount = 0;
        for (var i = startIovIndex; i < iovs.Count && bytesResolved < maxBytes; i++)
        {
            var iov = iovs[i];
            var iovOffset = i == startIovIndex ? startIovOffset : 0u;
            if (iovOffset > iov.Len)
                break;

            var remainingInIov = iov.Len - iovOffset;
            while (remainingInIov > 0 && bytesResolved < maxBytes)
            {
                var currAddr = iov.BaseAddr + iovOffset;
                var ptr = ResolveUserPointer(currAddr, isWrite);
                if (ptr == null && TryResolveUserAccessFault(currAddr, isWrite))
                    ptr = ResolveUserPointer(currAddr, isWrite);

                if (ptr == null)
                {
                    nextIovIndex = i;
                    nextIovOffset = iovOffset;
                    return segmentCount;
                }

                var pageOffset = currAddr & 0xFFF;
                var chunk = Math.Min(
                    Math.Min(maxBytes - bytesResolved, (int)remainingInIov),
                    4096 - (int)pageOffset);

                var resolvedPtr = (IntPtr)ptr;
                if (segmentCount > 0)
                {
                    var previous = segments[segmentCount - 1];
                    if (previous.Pointer + previous.Length == resolvedPtr)
                    {
                        segments[segmentCount - 1] = previous with { Length = previous.Length + chunk };
                    }
                    else
                    {
                        if (segmentCount >= segments.Length)
                        {
                            nextIovIndex = i;
                            nextIovOffset = iovOffset;
                            return segmentCount;
                        }

                        segments[segmentCount++] = new ResolvedBufferSegment(resolvedPtr, chunk);
                    }
                }
                else
                {
                    segments[segmentCount++] = new ResolvedBufferSegment(resolvedPtr, chunk);
                }

                bytesResolved += chunk;
                iovOffset += (uint)chunk;
                remainingInIov -= (uint)chunk;
            }

            nextIovIndex = i;
            nextIovOffset = iovOffset;
            if (nextIovOffset >= iov.Len)
            {
                nextIovIndex = i + 1;
                nextIovOffset = 0;
            }
        }

        return segmentCount;
    }

    // Synchronous preflight for bounded device staging. Resolve each page
    // with the same read/write permission and fault rules as Copy*User,
    // without copying data or returning a host pointer. This is not a pin:
    // callers must remain in the scheduler-owned synchronous operation
    // and revalidate identity before copying (no async continuation).
    internal unsafe bool PrepareUserIoRange(ulong address, ulong length, bool write)
    {
        if (!IsUserRange(address, length)) return false;
#if FIBER_AARCH64_SMP
        if (KernelScheduler.IsParallelSyscallEngine(this))
        {
            while (length != 0)
            {
                int count = (int)Math.Min(length, 256UL * 1024);
                if (!(write ? CanCopyToParallelGuest(address, count) : CanCopyFromParallelGuest(address, count)))
                    return false;
                address += (uint)count; length -= (uint)count;
            }
            return true;
        }
#endif
        EnsureAddressSpaceSynchronized();
        while (length != 0)
        {
            var pointer = ResolveUserPointer(address, write);
            if (pointer == null && TryResolveUserAccessFault(address, write))
                pointer = ResolveUserPointer(address, write);
            if (pointer == null) return false;
            ulong count = Math.Min(length, (ulong)LinuxConstants.PageSize - (address & LinuxConstants.PageOffsetMask));
            address += count; length -= count;
        }
        return true;
    }

    public unsafe bool CopyToUser(ulong vaddr, ReadOnlySpan<byte> data)
    {
        if (!IsUserRange(vaddr, (uint)data.Length)) return false;
#if FIBER_AARCH64_SMP
        if (KernelScheduler.IsParallelSyscallEngine(this))
            return TryCopyToParallelGuest(vaddr, data);
#endif
        EnsureAddressSpaceSynchronized();
        var len = data.Length;
        var written = 0;

        fixed (byte* pData = data)
        {
            while (written < len)
            {
                var currAddr = vaddr + (uint)written;
                var ptr = ResolveUserPointer(currAddr, true);
                if (ptr == null)
                    if (TryResolveUserAccessFault(currAddr, true))
                        ptr = ResolveUserPointer(currAddr, true);

                if (ptr == null) return false;

                var pageOffset = currAddr & 0xFFF;
                var chunk = Math.Min(len - written, 4096 - (int)pageOffset);

                Buffer.MemoryCopy(pData + written, (byte*)ptr, chunk, chunk);
                written += chunk;
            }
        }

        return true;
    }

    public unsafe bool CopyFromUser(ulong vaddr, Span<byte> data)
    {
        if (!IsUserRange(vaddr, (uint)data.Length)) return false;
#if FIBER_AARCH64_SMP
        if (KernelScheduler.IsParallelSyscallEngine(this))
            return TryCopyFromParallelGuest(vaddr, data);
#endif
        EnsureAddressSpaceSynchronized();
        var len = data.Length;
        var read = 0;

        fixed (byte* pData = data)
        {
            while (read < len)
            {
                var currAddr = vaddr + (uint)read;
                var ptr = ResolveUserPointer(currAddr, false);
                if (ptr == null)
                    if (TryResolveUserAccessFault(currAddr, false))
                        ptr = ResolveUserPointer(currAddr, false);

                if (ptr == null) return false;

                var pageOffset = currAddr & 0xFFF;
                var chunk = Math.Min(len - read, 4096 - (int)pageOffset);

                Buffer.MemoryCopy(ptr, pData + read, chunk, chunk);
                read += chunk;
            }
        }

        return true;
    }

    internal async ValueTask<(IntPtr Pointer, int Error)> ResolveUserIoPageAsync(ulong address, bool write,
        bool noWait = false)
    {
        var ptr = GetPhysicalAddressSafe(address, write);
        if (ptr != IntPtr.Zero) return (ptr, 0);

        if (Owner is FiberTask task)
        {
            var memory = task.Process.Mem;
            var result = await memory.PrepareFilePageAsync(task, address,
                write ? NativeFaultAccess.Write : NativeFaultAccess.Read, noWait);
            if (result < 0) return (IntPtr.Zero, result);
            if (memory.HandleFaultDetailed(address, write, this) == FaultResult.Handled)
                ptr = GetPhysicalAddressSafe(address, write);
        }
        else if (TryResolveUserAccessFault(address, write))
        {
            ptr = GetPhysicalAddressSafe(address, write);
        }

        return (ptr, ptr == IntPtr.Zero ? -(int)Errno.EFAULT : 0);
    }

    internal async ValueTask<int> CopyUserIoAsync(ulong address, Memory<byte> buffer, bool write)
    {
        if (!IsUserRange(address, (uint)buffer.Length)) return -(int)Errno.EFAULT;
        while (!buffer.IsEmpty)
        {
            var (pointer, error) = await ResolveUserIoPageAsync(address, write);
            if (error != 0) return error;
            var count = Math.Min(buffer.Length, LinuxConstants.PageSize - (int)(address & LinuxConstants.PageOffsetMask));
            unsafe
            {
                if (write)
                    buffer.Span[..count].CopyTo(new Span<byte>((void*)pointer, count));
                else
                    new ReadOnlySpan<byte>((void*)pointer, count).CopyTo(buffer.Span);
            }
            buffer = buffer[count..];
            address += (uint)count;
        }
        return 0;
    }

    private bool TryResolveUserAccessFault(ulong addr, bool isWrite)
    {
        // While servicing a guest syscall, invalid user pointers must surface as
        // -EFAULT to the guest rather than posting SIGSEGV via FiberTask's regular
        // page-fault path. We still fault in valid-but-not-yet-mapped pages here.
        var mem = CurrentSyscallManager?.Mem;

        // SyscallManager.Handle restores the engine's syscall context when the handler
        // suspends on an awaiter, but the handler's continuation later runs from a
        // scheduler callback while the syscall is still in flight. No guest instruction
        // is executing then, so a guest signal can never be the right answer.
        if (mem == null && Owner is FiberTask { PendingSyscall: not null } owner)
            mem = owner.Process.Mem;

        if (mem != null)
            return mem.HandleFaultDetailed(addr, isWrite, this) == FaultResult.Handled;

        return PageFaultResolver != null && PageFaultResolver(addr, isWrite);
    }

    /// <summary>
    ///     Best-effort read from guest memory without invoking PageFaultResolver.
    ///     Returns the number of bytes copied before hitting an unmapped/inaccessible range.
    /// </summary>
    public unsafe int CopyFromUserNoFault(ulong vaddr, Span<byte> data)
    {
        EnsureAddressSpaceSynchronized();
        if (vaddr >= UserAddressLimit) return 0;
        var len = (int)Math.Min((ulong)data.Length, UserAddressLimit - vaddr);
        var read = 0;

        fixed (byte* pData = data)
        {
            while (read < len)
            {
                var currAddr = vaddr + (uint)read;
                var ptr = ResolveUserPointer(currAddr, false);
                if (ptr == null) return read;

                var pageOffset = currAddr & 0xFFF;
                var chunk = Math.Min(len - read, 4096 - (int)pageOffset);

                Buffer.MemoryCopy(ptr, pData + read, chunk, chunk);
                read += chunk;
            }
        }

        return read;
    }

    public unsafe string? ReadStringSafe(ulong addr, int limit = 4096)
    {
        EnsureAddressSpaceSynchronized();
        if (addr == 0)
            return "";
        if (limit <= 0)
            return string.Empty;

        var rented = ArrayPool<byte>.Shared.Rent(limit);
        var current = addr;
        var length = 0;

        try
        {
            while (length < limit)
            {
                var ptr = ResolveUserPointer(current, false);
                if (ptr == null)
                    if (TryResolveUserAccessFault(current, false))
                        ptr = ResolveUserPointer(current, false);

                if (ptr == null)
                    return null;

                // NOTE: X86_ResolvePtrForRead/resolve_safe_for_read returns a pointer with the guest-page offset already applied.
                var pageOffset = current & 0xFFF;
                var remainingInPage = 4096 - (int)pageOffset;
                var chunkLength = Math.Min(limit - length, remainingInPage);
                var source = new ReadOnlySpan<byte>((byte*)ptr, remainingInPage);
                var chunk = source[..chunkLength];
                var nulIndex = chunk.IndexOf((byte)0);
                if (nulIndex >= 0)
                {
                    chunk[..nulIndex].CopyTo(rented.AsSpan(length));
                    length += nulIndex;
                    return Encoding.UTF8.GetString(rented.AsSpan(0, length));
                }

                chunk.CopyTo(rented.AsSpan(length));
                length += chunkLength;
                if (length < limit && !IsUserRange(current, (uint)chunkLength + 1)) return null;
                current += (uint)chunkLength;
            }

            return Encoding.UTF8.GetString(rented.AsSpan(0, length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented, clearArray: false);
        }
    }

    public virtual uint RegRead(Reg reg)
    {
        AssertNotDisposed();
        return X86Native.RegRead(State, (int)reg);
    }

    public virtual void RegWrite(Reg reg, uint val)
    {
        AssertNotDisposed();
        X86Native.RegWrite(State, (int)reg, val);
    }

    public void SetSegBase(Seg seg, uint baseAddr)
    {
        AssertNotDisposed();
        X86Native.SegBaseWrite(State, (int)seg, baseAddr);
    }

    public uint GetSegBase(Seg seg)
    {
        AssertNotDisposed();
        return X86Native.SegBaseRead(State, (int)seg);
    }

    public virtual void Run(uint endEip = 0, ulong maxInsts = 0)
    {
        AssertNotDisposed();
        var entered = IsAArch64 ? AArch64Native.Run(State, endEip, maxInsts, 0) : X86Native.Run(State, endEip, maxInsts);
        if (entered == 0)
            throw new InvalidOperationException("Native guest execution cannot be re-entered from a callback.");
    }

    internal void RunSlice(ulong maxInsts)
    {
        if (!IsAArch64)
        {
            Run(maxInsts: maxInsts);
            return;
        }

        AssertNotDisposed();
        if (AArch64Native.RunSlice(State, maxInsts) == 0)
            throw new InvalidOperationException("Native guest execution cannot be re-entered from a callback.");
    }

    public void Run(ulong endPc, ulong maxInsts = 0)
    {
        if (endPc <= uint.MaxValue || !IsAArch64)
        {
            Run(checked((uint)endPc), maxInsts);
            return;
        }
        AssertNotDisposed();
        if (AArch64Native.Run(State, endPc, maxInsts, 0) == 0)
            throw new InvalidOperationException("Native guest execution cannot be re-entered from a callback.");
    }

    void IGuestCpu.Run(ulong endPc, ulong maxInsts) => Run(endPc, maxInsts);

    public virtual void Stop()
    {
        AssertNotDisposed();
        X86Native.EmuStop(State);
    }

    public virtual void SetStatusFault()
    {
        AssertNotDisposed();
        X86Native.EmuFault(State);
    }

    public virtual void Yield()
    {
        AssertNotDisposed();
        X86Native.EmuYield(State);
    }

    public virtual int Step()
    {
        AssertNotDisposed();
        var status = IsAArch64 ? AArch64Native.Run(State, 0, 1, 1) : X86Native.Step(State);
        if (status < 0)
            throw new InvalidOperationException("Native guest execution cannot be re-entered from a callback.");
        return status;
    }

    public virtual bool IsDirty(uint addr)
    {
        AssertNotDisposed();
        return X86Native.IsDirty(State, addr) != 0;
    }

    public virtual bool HasSlowWrite(uint addr)
    {
        AssertNotDisposed();
        return X86Native.HasSlowWrite(State, addr) != 0;
    }

    public unsafe int CollectMappedPages(uint addr, uint size, Span<X86Native.PageMapping> buffer)
    {
        EnsureAddressSpaceSynchronized();
        if (size == 0 || buffer.Length == 0) return 0;
        fixed (X86Native.PageMapping* pBuffer = buffer)
        {
            return (int)X86Native.CollectMappedPages(State, addr, size, pBuffer, (nuint)buffer.Length);
        }
    }

    public unsafe int CollectMappedPages(ulong addr, ulong size, Span<X86Native.PageMapping64> buffer)
    {
        EnsureAddressSpaceSynchronized();
        if (size == 0 || buffer.IsEmpty || addr >= UserAddressLimit) return 0;
        size = Math.Min(size, UserAddressLimit - addr);
        if (IsAArch64)
        {
            fixed (X86Native.PageMapping64* pages = buffer)
                return (int)AArch64Native.CollectMappedPages(State, addr, size, pages, (nuint)buffer.Length);
        }

        X86Native.PageMapping[]? rented = null;
        Span<X86Native.PageMapping> narrow = buffer.Length <= 128
            ? stackalloc X86Native.PageMapping[buffer.Length]
            : (rented = ArrayPool<X86Native.PageMapping>.Shared.Rent(buffer.Length)).AsSpan(0, buffer.Length);
        try
        {
            var count = CollectMappedPages((uint)addr, (uint)Math.Min(size, uint.MaxValue), narrow);
            for (var i = 0; i < count; ++i)
                buffer[i] = new X86Native.PageMapping64
                {
                    GuestPage = narrow[i].GuestPage,
                    Perms = narrow[i].Perms,
                    Flags = narrow[i].Flags,
                    HostPage = narrow[i].HostPage
                };
            return count;
        }
        finally
        {
            if (rented != null) ArrayPool<X86Native.PageMapping>.Shared.Return(rented);
        }
    }

    public bool HasMappedPage(ulong addr, ulong size)
    {
        Span<X86Native.PageMapping64> page = stackalloc X86Native.PageMapping64[1];
        return CollectMappedPages(addr, size, page) > 0;
    }

    public bool IsDirty(ulong addr)
        => IsAArch64 ? AArch64Native.IsDirty(State, addr) != 0 : addr <= uint.MaxValue && IsDirty((uint)addr);

    public bool HasSlowWrite(ulong addr)
        => IsAArch64 ? AArch64Native.HasSlowWrite(State, addr) != 0 : addr <= uint.MaxValue && HasSlowWrite((uint)addr);

    public void ResetCodeCacheByRange(ulong addr, ulong size)
    {
        AssertNotDisposed();
        if (IsAArch64) AArch64Native.ResetCodeCacheByRange(State, addr, size);
        else X86Native.ResetCodeCacheByRange(State, checked((uint)addr), checked((uint)size));
    }

    public unsafe void InvalidateCodeCacheHostPages(ReadOnlySpan<nint> hostPages)
    {
        AssertNotDisposed();
        if (hostPages.Length == 0) return;

        fixed (nint* pHostPages = hostPages)
        {
            X86Native.InvalidateCodeCacheHostPages(State, (IntPtr*)pHostPages, (nuint)hostPages.Length);
        }
    }

    public void MemProtect(ulong addr, ulong size, byte perms)
    {
        AssertNotDisposed();
        if (IsAArch64) AArch64Native.MemProtect(State, addr, size, perms);
        else X86Native.MemProtect(State, checked((uint)addr), checked((uint)size), perms);
    }

    public void ResetAllCodeCache()
    {
        AssertNotDisposed();
        X86Native.ResetAllCodeCache(State);
    }

    internal ulong BlockCacheUseStamp => X86Native.GetBlockCacheUseStamp(State);

    internal ulong OldestBlockCacheAtSafePoint(bool shared, ulong expected = 0)
    {
        AssertNotDisposed();
        AssertSchedulerThread();
        return X86Native.OldestBlockCacheAtSafePoint(State, shared ? 1 : 0, expected);
    }

    internal ulong ReclaimBlockCacheAtSafePoint()
    {
        AssertNotDisposed();
        AssertSchedulerThread();
        return X86Native.ReclaimBlockCacheAtSafePoint(State);
    }

    /// <summary>
    ///     Reset entire native MMU page directory + translated block cache.
    ///     Used during execve to clear all stale native pages before loading new binary.
    /// </summary>
    public void ResetMemory()
    {
        AssertNotDisposed();
        if (X86Native.ResetMemory(State) == 0)
            throw new InvalidOperationException("Cannot replace an MMU while its native code is executing.");
    }

    internal void SetCodeCacheBudgetBytesForTesting(ulong bytes)
    {
        AssertNotDisposed();
        X86Native.SetCodeCacheBudgetBytes(State, bytes);
    }

#if PODISH_AARCH64_HOT_PROFILE && FIBER_GUEST_AARCH64
    internal unsafe string? DumpAArch64HotProfile()
    {
        if (!IsAArch64) return null;
        var buf = new byte[8192];
        fixed (byte* p = buf)
        {
            var n = AArch64Native.DumpHotProfile(State, p, (nuint)buf.Length);
            return n < 0 ? null : Encoding.UTF8.GetString(buf, 0, n);
        }
    }
#endif

    public unsafe string? DumpStats()
    {
        var buf = new byte[2048];
        fixed (byte* p = buf)
        {
            var n = X86Native.DumpStats(State, p, (nuint)buf.Length);
            if (n < 0) return null;
            return Encoding.UTF8.GetString(buf, 0, n);
        }
    }

    public unsafe HandlerProfileStat[] GetHandlerProfileStats()
    {
        var count = (int)X86Native.GetHandlerProfileCount(State);
        if (count <= 0) return Array.Empty<HandlerProfileStat>();

        var buffer = new X86Native.HandlerProfileEntry[count];
        fixed (X86Native.HandlerProfileEntry* p = buffer)
        {
            var actual = (int)X86Native.GetHandlerProfileStats(State, p, (nuint)buffer.Length);
            if (actual <= 0) return Array.Empty<HandlerProfileStat>();
            if (actual < buffer.Length) Array.Resize(ref buffer, actual);
        }

        var result = new HandlerProfileStat[buffer.Length];
        for (var i = 0; i < buffer.Length; i++)
            result[i] = new HandlerProfileStat(
                buffer[i].Handler,
                buffer[i].ExecCount);

        return result;
    }

    public unsafe BlockStatsSnapshot GetBlockStats()
    {
        X86Native.BlockStats native = default;
        X86Native.GetBlockStats(State, &native);

        var stopReasonCounts = new ulong[8];
        var instHistogram = new ulong[65];
        for (var i = 0; i < stopReasonCounts.Length; i++)
            stopReasonCounts[i] = native.StopReasonCounts[i];
        for (var i = 0; i < instHistogram.Length; i++)
            instHistogram[i] = native.InstHistogram[i];

        return new BlockStatsSnapshot(
            native.BlockCount,
            native.TotalBlockInsts,
            stopReasonCounts,
            instHistogram,
            native.BlockConcatAttempts,
            native.BlockConcatSuccess,
            native.BlockConcatSuccessDirectJmp,
            native.BlockConcatSuccessJccFallthrough,
            native.BlockConcatRejectNotConcatTerminal,
            native.BlockConcatRejectCrossPage,
            native.BlockConcatRejectSizeLimit,
            native.BlockConcatRejectLoop,
            native.BlockConcatRejectTargetMissing);
    }

    public int GetBlockCount()
    {
        return X86Native.GetBlockCount(State);
    }

    public unsafe IntPtr[] GetBlockPointers()
    {
        var count = X86Native.GetBlockCount(State);
        if (count <= 0) return Array.Empty<IntPtr>();

        var buffer = new IntPtr[count];
        fixed (IntPtr* pBuffer = buffer)
        {
            var actual = X86Native.GetBlockList(State, pBuffer, buffer.Length);
            if (actual <= 0) return Array.Empty<IntPtr>();
            if (actual < buffer.Length) Array.Resize(ref buffer, actual);
        }

        return buffer;
    }

    public void DumpBlocks(Stream output) => WriteBlockDump(output, GetBlockPointers());

    internal static unsafe void WriteBlockDump(Stream output, IReadOnlyCollection<IntPtr> blocks)
    {
        ArgumentNullException.ThrowIfNull(output);

        using var writer = new BinaryWriter(output, Encoding.UTF8, true);
        var imageBase = X86Native.GetLibAddress().ToInt64();
        var handlerTable = BuildBlockDumpHandlerTable();

        writer.Write(BlockDumpMagic);
        writer.Write(BlockDumpFormatVersion);
        writer.Write((ulong)imageBase);
        writer.Write(blocks.Count);
        writer.Write(handlerTable.Count);
        foreach (var handler in handlerTable)
        {
            writer.Write(handler.HandlerId);
            writer.Write(handler.OpId);
            writer.Write(unchecked((ulong)handler.HandlerPtr.ToInt64()));
            WriteLengthPrefixedUtf8(writer, handler.Symbol);
        }

        var operations = GetTrainingOperationIds().ToArray();
        writer.Write(operations.Length);
        foreach (var id in operations)
        {
            writer.Write(id);
            WriteLengthPrefixedUtf8(writer, X86Native.GetTrainingOperationName(id)!);
        }

        var handlerIdsByPtr = new Dictionary<nint, int>(handlerTable.Count);
        foreach (var handler in handlerTable)
            if (handler.HandlerPtr != IntPtr.Zero)
                handlerIdsByPtr[handler.HandlerPtr] = handler.HandlerId;

        var trainingIds = new Dictionary<nint, uint>();
        const uint maxBlockInstructions = byte.MaxValue;
        var ops = stackalloc X86Native.BlockDumpOp[(int)maxBlockInstructions];
        foreach (var blockPtr in blocks)
        {
            if (blockPtr == IntPtr.Zero) continue;

            X86Native.BlockDumpHeader block;
            if (X86Native.ReadBlockDump(blockPtr, &block, ops, maxBlockInstructions) == 0)
                throw new InvalidDataException("Could not read decoded instructions for the block dump.");
            writer.Write(block.StartEip);
            writer.Write(block.EndEip);
            writer.Write(block.InstCount);
            writer.Write(block.ExecCount);

            for (var i = 0; i < block.InstCount; i++)
            {
                ref readonly var op = ref ops[i];
                var handler = unchecked((nint)op.Handler);
                writer.Write(op.PackedMemory);
                writer.Write(op.NextEip);
                writer.Write(op.Length);
                writer.Write(op.ModRm);
                writer.Write(op.Prefixes);
                writer.Write(op.Meta);
                writer.Write(op.Immediate);
                if (!trainingIds.TryGetValue(handler, out var trainingId))
                {
                    trainingId = X86Native.GetTrainingHandlerId(handler);
                    trainingIds.Add(handler, trainingId);
                }
                writer.Write(trainingId);
                writer.Write(handler.ToInt64());
                var handlerId = handlerIdsByPtr.TryGetValue(handler, out var knownHandlerId)
                    ? knownHandlerId
                    : X86Native.GetHandlerId(handler);
                writer.Write(handlerId);
            }
        }
    }

    internal static IEnumerable<uint> GetTrainingOperationIds()
    {
        for (uint index = 0; ; index++)
        {
            var id = X86Native.GetTrainingOperationIdAt(index);
            if (id == 0) yield break;
            yield return id;
        }
    }

    internal static void WriteLengthPrefixedUtf8(BinaryWriter writer, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    internal static List<BlockDumpHandlerEntry> BuildBlockDumpHandlerTable()
    {
        var handlerCount = X86Native.GetHandlerCount();
        if (handlerCount <= 0)
            return [];

        var handlers = new List<BlockDumpHandlerEntry>(handlerCount);
        for (var handlerId = 0; handlerId < handlerCount; handlerId++)
        {
            var handlerPtr = X86Native.GetHandlerById(handlerId);
            var symbol = X86Native.GetHandlerSymbolById(handlerId) ?? string.Empty;
            var opId = handlerPtr != IntPtr.Zero ? X86Native.GetOpIdForHandler(handlerPtr) : -1;
            handlers.Add(new BlockDumpHandlerEntry(handlerId, handlerPtr, opId, symbol));
        }

        return handlers;
    }

    public IntPtr GetNativeImageBase()
    {
        return X86Native.GetLibAddress();
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (State != IntPtr.Zero && X86Native.IsExecuting(State) != 0)
                throw new InvalidOperationException("Cannot destroy an engine while it is executing guest code.");
            // A direct disposal may precede SyscallManager.Close. Capture
            // dirty mappings while this engine still owns its live MMU.
            if (disposing && RegisteredAddressSpace is { } registered)
                ProcessAddressSpaceSync.UnregisterEngineAddressSpace(registered, this);
            if (_currentMmu != null && !_currentMmu.IsClosed)
            {
                try
                {
                    if (State != IntPtr.Zero) UnregisterAttachment(_currentMmu);
                }
                catch
                {
                    // best-effort during dispose/finalize
                }

                _currentMmu.Dispose();
            }

            if (State != IntPtr.Zero)
            {
                if (X86Native.Destroy(State) == 0)
                    throw new InvalidOperationException("Cannot destroy an engine while it is executing guest code.");
                State = IntPtr.Zero;
            }

            if (_gcHandle.IsAllocated) _gcHandle.Free();
            _disposed = true;
        }
    }

    public override string ToString()
    {
        if (State == IntPtr.Zero) return $"{Architecture} engine ({(_disposed ? "disposed" : "uninitialized")})";
        if (IsAArch64)
            return $"PC=0x{InstructionPointer:x16} SP=0x{StackPointer:x16} X0=0x{ReturnValue:x16} LR=0x{ReadArmRegister(30):x16} NZCV=0x{ReadArmRegister(34):x8}";
        return
            $"EIP: 0x{Eip:x8} ESP: 0x{RegRead(Reg.ESP):x8} EAX: 0x{RegRead(Reg.EAX):x8} EBX: 0x{RegRead(Reg.EBX):x8} ECX: 0x{RegRead(Reg.ECX):x8} EDX: 0x{RegRead(Reg.EDX):x8} ESI: 0x{RegRead(Reg.ESI):x8} EDI: 0x{RegRead(Reg.EDI):x8} EBP: 0x{RegRead(Reg.EBP):x8} EFLAGS: 0x{Eflags:x8}";
    }

    ~Engine()
    {
        Dispose(false);
    }

    internal sealed record BlockDumpHandlerEntry(int HandlerId, IntPtr HandlerPtr, int OpId, string Symbol);
}

public readonly record struct HandlerProfileStat(IntPtr Handler, ulong ExecCount);

public readonly record struct BlockStatsSnapshot(
    ulong BlockCount,
    ulong TotalBlockInsts,
    ulong[] StopReasonCounts,
    ulong[] InstHistogram,
    ulong BlockConcatAttempts,
    ulong BlockConcatSuccess,
    ulong BlockConcatSuccessDirectJmp,
    ulong BlockConcatSuccessJccFallthrough,
    ulong BlockConcatRejectNotConcatTerminal,
    ulong BlockConcatRejectCrossPage,
    ulong BlockConcatRejectSizeLimit,
    ulong BlockConcatRejectLoop,
    ulong BlockConcatRejectTargetMissing);
