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

    [LibraryImport(X86Native.LibName, EntryPoint = "X86_BrowserRenewalPending")]
    internal static partial int BrowserRenewalPending(uint runnableMask);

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
    internal const uint BrowserAbiVersion = 2;
    internal const uint BrowserBudgetContinuationLimit = 4;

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
        internal BrowserKernel Kernel;
        // B28 fresh tracked job policy and outputs. Keep in sync with
        // BrowserSmpSlice in libfibercpu/src/bindings.h (264 bytes on wasm32).
        internal uint ContinuationLimit;
        internal uint ExecutedLane;
        internal uint ExecutedWork;
        internal uint RoundMaxUs;
    }

    [StructLayout(LayoutKind.Explicit, Size = AbiSize)]
    internal unsafe struct BrowserLeasePlan
    {
        internal const int AbiSize = 72;
        internal const int MaxLanes = 4;

        // wasm32 pointers are 4 bytes; keep the unmanaged layout stable on
        // every compiler host.
        [FieldOffset(0)] internal uint Candidates;
        [FieldOffset(4)] internal uint CandidateCount;
        [FieldOffset(8)] internal uint Leases;
        [FieldOffset(12)] internal uint Reserved;
        [FieldOffset(16)] internal ulong Generation;
        [FieldOffset(24)] internal uint FirstWork0;
        [FieldOffset(28)] internal uint FirstWork1;
        [FieldOffset(32)] internal uint FirstWork2;
        [FieldOffset(36)] internal uint FirstWork3;
        [FieldOffset(40)] internal int Slot0;
        [FieldOffset(44)] internal int Slot1;
        [FieldOffset(48)] internal int Slot2;
        [FieldOffset(52)] internal int Slot3;
        [FieldOffset(56)] internal uint NextWork0;
        [FieldOffset(60)] internal uint NextWork1;
        [FieldOffset(64)] internal uint NextWork2;
        [FieldOffset(68)] internal uint NextWork3;

        internal uint GetFirstWork(int lane) => lane switch
        {
            0 => FirstWork0,
            1 => FirstWork1,
            2 => FirstWork2,
            3 => FirstWork3,
            _ => throw new ArgumentOutOfRangeException(nameof(lane))
        };

        internal void SetFirstWork(int lane, uint value)
        {
            switch (lane)
            {
                case 0: FirstWork0 = value; break;
                case 1: FirstWork1 = value; break;
                case 2: FirstWork2 = value; break;
                case 3: FirstWork3 = value; break;
                default: throw new ArgumentOutOfRangeException(nameof(lane));
            }
        }

        internal int GetSlot(int lane) => lane switch
        {
            0 => Slot0,
            1 => Slot1,
            2 => Slot2,
            3 => Slot3,
            _ => throw new ArgumentOutOfRangeException(nameof(lane))
        };

        internal void SetSlot(int lane, int value)
        {
            switch (lane)
            {
                case 0: Slot0 = value; break;
                case 1: Slot1 = value; break;
                case 2: Slot2 = value; break;
                case 3: Slot3 = value; break;
                default: throw new ArgumentOutOfRangeException(nameof(lane));
            }
        }

        internal uint GetNextWork(int lane) => lane switch
        {
            0 => NextWork0,
            1 => NextWork1,
            2 => NextWork2,
            3 => NextWork3,
            _ => throw new ArgumentOutOfRangeException(nameof(lane))
        };

        internal void SetNextWork(int lane, uint value)
        {
            switch (lane)
            {
                case 0: NextWork0 = value; break;
                case 1: NextWork1 = value; break;
                case 2: NextWork2 = value; break;
                case 3: NextWork3 = value; break;
                default: throw new ArgumentOutOfRangeException(nameof(lane));
            }
        }

        internal void Reset(BrowserSlice* candidates, nint leases, uint candidateCount, ulong generation)
        {
            Candidates = (uint)(nuint)candidates;
            CandidateCount = candidateCount;
            Leases = (uint)(nuint)leases;
            Reserved = 0;
            Generation = generation;
            FirstWork0 = FirstWork1 = FirstWork2 = FirstWork3 = 0;
            Slot0 = Slot1 = Slot2 = Slot3 = -1;
            NextWork0 = NextWork1 = NextWork2 = NextWork3 = 0;
        }
    }

    internal static void ValidateBrowserLeasePlanAbi()
    {
        var plan = default(BrowserLeasePlan);
        var start = (byte*)&plan;
        if (System.Runtime.CompilerServices.Unsafe.SizeOf<BrowserLeasePlan>() != BrowserLeasePlan.AbiSize ||
            System.Runtime.CompilerServices.Unsafe.SizeOf<BrowserSlice>() != 32 + BrowserKernel.AbiSize + 16 ||
            System.Runtime.CompilerServices.Unsafe.SizeOf<BrowserKernel>() != BrowserKernel.AbiSize ||
            sizeof(nint) != 4 ||
            (byte*)&plan.Candidates - start != 0 ||
            (byte*)&plan.CandidateCount - start != 4 ||
            (byte*)&plan.Leases - start != 8 ||
            (byte*)&plan.Reserved - start != 12 ||
            (byte*)&plan.Generation - start != 16 ||
            (byte*)&plan.FirstWork0 - start != 24 ||
            (byte*)&plan.FirstWork3 - start != 36 ||
            (byte*)&plan.Slot0 - start != 40 ||
            (byte*)&plan.Slot3 - start != 52 ||
            (byte*)&plan.NextWork0 - start != 56 ||
            (byte*)&plan.NextWork3 - start != 68)
            throw new InvalidOperationException("Unexpected Browser lease plan ABI layout.");
        var slice = default(BrowserSlice);
        var sliceStart = (byte*)&slice;
        if ((byte*)&slice.Kernel - sliceStart != 32 ||
            (byte*)&slice.ContinuationLimit - sliceStart != 248 ||
            (byte*)&slice.ExecutedLane - sliceStart != 252 ||
            (byte*)&slice.ExecutedWork - sliceStart != 256 ||
            (byte*)&slice.RoundMaxUs - sliceStart != 260)
            throw new InvalidOperationException("Unexpected Browser slice ABI layout.");
    }

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_CreateBrowserPoolChecked")]
    private static partial nint CreateBrowserPoolChecked(int lanes, uint version, uint sliceBytes, uint kernelBytes);

    internal static nint CreateBrowserPool(int lanes) =>
        CreateBrowserPoolChecked(lanes, BrowserAbiVersion,
            (uint)System.Runtime.CompilerServices.Unsafe.SizeOf<BrowserSlice>(),
            (uint)System.Runtime.CompilerServices.Unsafe.SizeOf<BrowserKernel>());

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_DestroyBrowserPool")]
    internal static partial void DestroyBrowserPool(nint pool);

    internal const uint BrowserAdvanceTry = 0;
    internal const uint BrowserAdvanceWait = 1;
    internal const uint BrowserAdvanceDrain = 2;
    internal const uint BrowserAdvanceWaitRenewOne = 3;
    internal const int BrowserAdvanceFailed = 0;
    internal const int BrowserAdvanceSuccess = 1;
    internal const int BrowserAdvancePending = 2;
    internal const int BrowserAdvanceProgress = 3;

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_BeginBrowserRound")]
    internal static partial ulong BeginBrowserRound(nint pool, BrowserSlice* slices, int count, uint budget, uint maxUs, nint stop,
        BrowserLeasePlan* plan);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_AdvanceBrowserRound")]
    internal static partial int AdvanceBrowserRound(nint pool, ulong ticket, uint mode);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_SetBrowserStopTraceV1")]
    internal static partial int SetBrowserStopTraceV1(nint pool, uint enabled);

    [LibraryImport(X86Native.LibName, EntryPoint = "AArch64_BrowserStopTraceV1")]
    internal static partial int BrowserStopTraceV1(nint pool, ulong ticket, void* output, uint size);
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
