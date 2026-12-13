using System.Runtime.InteropServices;

using Fiberish.X86.Native;

namespace Fiberish.Cpu.Native;

internal static unsafe partial class AArch64Native
{
#if FIBER_GUEST_AARCH64
    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_Reset")]
    internal static partial void Reset(nint state);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_RegRead")]
    internal static partial ulong Read(nint state, int index);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_RegWrite")]
    internal static partial void Write(nint state, int index, ulong value);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_PollWasmJit")]
    internal static partial int PollWasmJit();

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_DumpHotProfile")]
    internal static partial int DumpHotProfile(nint state, byte* buffer, nuint capacity);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_ReadSyscall")]
    internal static partial uint ReadSyscall(nint state, ulong* arguments);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_Run")]
    internal static partial int Run(nint state, ulong endPc, ulong budget, int singleStep);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_RunSlice")]
    internal static partial int RunSlice(nint state, ulong budget);

#if FIBER_AARCH64_SMP
#if PODISH_BROWSER_SYNC
    [StructLayout(LayoutKind.Sequential)]
    internal struct BrowserSlice
    {
        public nint State;
        public int Service;
        public uint ElapsedUs;
        public uint JitInstalls;
        public uint JitPeerReuses;
        public uint JitEvictions;
        public uint JitLocalReuses;
    }

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_CreateBrowserPool")]
    internal static partial nint CreateBrowserPool(int lanes);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_DestroyBrowserPool")]
    internal static partial void DestroyBrowserPool(nint pool);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_RunBrowserRound")]
    internal static partial int RunBrowserRound(nint pool, BrowserSlice* slices, int count, uint budget, uint maxUs, nint stop);
#endif
    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_RunSliceWithMemoryMode")]
    internal static partial int RunSliceWithMemoryMode(nint state, ulong budget, int singleStep, int sharedMemory);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_CreateRoundStop")]
    internal static partial nint CreateRoundStop();

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_DestroyRoundStop")]
    internal static partial void DestroyRoundStop(nint stop);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_SetRoundStop")]
    internal static partial void SetRoundStop(nint stop, int requested);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_RequestUrgentRoundStop")]
    internal static partial void RequestUrgentRoundStop(nint stop);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_RunInterruptibleSoloSlice")]
    internal static partial int RunInterruptibleSoloSlice(nint state, ulong budget, nint stop);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_BeginBudgetRound")]
    internal static partial void BeginBudgetRound(nint stop, uint participatingLanes);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_BeginBudgetRoundWithLimit")]
    internal static partial void BeginBudgetRoundWithLimit(nint stop, uint participatingLanes, ulong extraLimit);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_PrepareParallelCodeCache")]
    internal static partial int PrepareParallelCodeCache(nint state, int laneCount, int exclusive);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_RunCooperativeSlice")]
    internal static partial int RunCooperativeSlice(nint state, ulong budget, int singleStep, int cacheLane, int laneCount,
        int mixedOwner, nint stop);

#if !FIBERISH_BROWSER_WASM
    // Matches Fiberish.Kernel/src/vcpu.rs. The managed caller owns the
    // storage and both native objects for exactly one synchronous slice.
    [StructLayout(LayoutKind.Sequential)]
    internal struct KernelRound
    {
        internal ulong Owner, UserLimit, LastPc, Identities, Futexes, Address, Ticket;
        internal uint Mask;
        internal int Created, Woken;
        internal uint AllowHandoff;
        internal ulong Resumed, InlineWakes;
    }

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_RunKernelSlice")]
    internal static partial int RunKernelSlice(nint state, ulong budget, int cacheLane, int laneCount,
        nint stop, nint entry, SafeHandle task, SafeHandle futex, ref KernelRound round);
#endif

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_CanInstallFaultPage")]
    internal static partial int CanInstallFaultPage(nint state, ulong address, int shared);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_ReuseFaultPage")]
    internal static partial int ReuseFaultPage(nint state, ulong address, int write);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_ReuseFaultPageForCallback")]
    internal static partial int ReuseFaultPageForCallback(nint state, ulong address);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_TryInstallFaultPage")]
    internal static partial int TryInstallFaultPage(nint state, ulong address, void* hostPage, byte permissions,
        int shared);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_TryInstallResidentFileFaultPage")]
    internal static partial int TryInstallResidentFileFaultPage(nint state, ulong address, void* hostPage,
        byte permissions, int shared);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_PrepareStagedFaultPages")]
    internal static partial void PrepareStagedFaultPages(nint state);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_CommitStagedFaultPages")]
    internal static partial void CommitStagedFaultPages(nint state);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_CanCopyGuestMemoryNoFault")]
    internal static partial int CanCopyGuestMemoryNoFault(nint state, ulong address, nuint size, int write);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_TryReadGuestMemoryNoFault")]
    internal static partial int TryReadGuestMemoryNoFault(nint state, ulong address, byte* data, nuint size);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_TryWriteGuestMemoryNoFault")]
    internal static partial int TryWriteGuestMemoryNoFault(nint state, ulong address, byte* data, nuint size);

#if FIBER_GUEST_I386
    [StructLayout(LayoutKind.Sequential)]
    internal struct MixedMemoryStamp
    {
        internal ulong ArmIdentity;
        internal ulong ArmMappingSequence;
        internal ulong I386Identity;
        internal ulong I386MappingSequence;
        internal int Compatible;
    }

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_CanShareI386Slice")]
    internal static partial int CanShareI386Slice(nint arm, nint i386, ref MixedMemoryStamp stamp);
#endif
#endif

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_MemMapHostPage")]
    internal static partial int MemMapHostPage(nint state, ulong address, void* hostPage, byte perms);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_MemUnmap")]
    internal static partial void MemUnmap(nint state, ulong address, ulong size);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_MemProtect")]
    internal static partial void MemProtect(nint state, ulong address, ulong size, byte perms);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_ResolvePtrForRead")]
    internal static partial void* ResolvePtrForRead(nint state, ulong address);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_ResolvePtrForWrite")]
    internal static partial void* ResolvePtrForWrite(nint state, ulong address);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_MemIsDirty")]
    internal static partial int IsDirty(nint state, ulong address);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_MemHasSlowWrite")]
    internal static partial int HasSlowWrite(nint state, ulong address);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_CollectMappedPages")]
    internal static partial nuint CollectMappedPages(nint state, ulong address, ulong size,
        X86Native.PageMapping64* buffer, nuint capacity);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_ResetCodeCacheByRange")]
    internal static partial void ResetCodeCacheByRange(nint state, ulong address, ulong size);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_SetExtendedFaultCallback")]
    internal static partial void SetExtendedFaultCallback(nint state,
        delegate* unmanaged<nint, ulong, int, nint, int> callback, nint userdata);
#else
    internal static uint ReadSyscall(nint state, ulong* arguments) => throw new PlatformNotSupportedException();
    internal static void Reset(nint state) => throw new PlatformNotSupportedException();
    internal static ulong Read(nint state, int index) => throw new PlatformNotSupportedException();
    internal static void Write(nint state, int index, ulong value) => throw new PlatformNotSupportedException();
    internal static int Run(nint state, ulong endPc, ulong budget, int singleStep) => throw new PlatformNotSupportedException();
    internal static int RunSlice(nint state, ulong budget) => throw new PlatformNotSupportedException();
    internal static int MemMapHostPage(nint state, ulong address, void* hostPage, byte perms)
        => throw new PlatformNotSupportedException();
    internal static void MemUnmap(nint state, ulong address, ulong size)
        => throw new PlatformNotSupportedException();
    internal static void MemProtect(nint state, ulong address, ulong size, byte perms)
        => throw new PlatformNotSupportedException();
    internal static void* ResolvePtrForRead(nint state, ulong address)
        => throw new PlatformNotSupportedException();
    internal static void* ResolvePtrForWrite(nint state, ulong address)
        => throw new PlatformNotSupportedException();
    internal static int IsDirty(nint state, ulong address)
        => throw new PlatformNotSupportedException();
    internal static int HasSlowWrite(nint state, ulong address)
        => throw new PlatformNotSupportedException();
    internal static nuint CollectMappedPages(nint state, ulong address, ulong size,
        X86Native.PageMapping64* buffer, nuint capacity)
        => throw new PlatformNotSupportedException();
    internal static void ResetCodeCacheByRange(nint state, ulong address, ulong size)
        => throw new PlatformNotSupportedException();
    internal static void SetExtendedFaultCallback(nint state,
        delegate* unmanaged<nint, ulong, int, nint, int> callback, nint userdata)
        => throw new PlatformNotSupportedException();
#endif
}
