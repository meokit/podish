#if FIBER_AARCH64_SMP || FIBER_I386_SMP
using System.Runtime.InteropServices;
using Fiberish.X86.Native;

namespace Fiberish.Cpu.Native;

internal static partial class GuestSmpNative
{
#if FIBER_I386_SMP
    [LibraryImport(X86Native.LibName, EntryPoint = "GuestSmp_CreateRoundStop")]
    internal static partial nint CreateRoundStop();

    [LibraryImport(X86Native.LibName, EntryPoint = "GuestSmp_DestroyRoundStop")]
    internal static partial void DestroyRoundStop(nint stop);

    [LibraryImport(X86Native.LibName, EntryPoint = "GuestSmp_BeginRound")]
    internal static partial void BeginRound(nint stop, uint continuingLanes, ulong continuationLimit);

    [LibraryImport(X86Native.LibName, EntryPoint = "GuestSmp_RequestUrgentStop")]
    internal static partial void RequestUrgentStop(nint stop);

    [LibraryImport(X86Native.LibName, EntryPoint = "GuestSmp_RequestServiceStop")]
    internal static partial void RequestServiceStop(nint stop);

    [StructLayout(LayoutKind.Sequential)]
    internal struct I386MemoryStamp
    {
        internal ulong FirstIdentity;
        internal ulong FirstMappingSequence;
        internal ulong SecondIdentity;
        internal ulong SecondMappingSequence;
        internal int Compatible;
        internal int ExclusiveData;
    }

    [LibraryImport(X86Native.LibName, EntryPoint = "X86_CanRunCooperativeSlice")]
    internal static partial int CanRunI386CooperativeSlice(nint state);

    [LibraryImport(X86Native.LibName, EntryPoint = "X86_CanRunCooperativePair")]
    internal static partial int CanRunI386CooperativePair(nint first, nint second, ref I386MemoryStamp stamp);

    [LibraryImport(X86Native.LibName, EntryPoint = "X86_PrepareParallelCodeCache")]
    internal static partial int PrepareI386ParallelCodeCache(nint state, int laneCount);

    [LibraryImport(X86Native.LibName, EntryPoint = "X86_RunCooperativeSlice")]
    internal static partial int RunI386CooperativeSlice(nint state, ulong budget, int lane, int laneCount, nint stop);

    [LibraryImport(X86Native.LibName, EntryPoint = "X86_RunCooperativeSliceExclusive")]
    internal static partial int RunI386CooperativeSliceExclusive(nint state, ulong budget, int lane, int laneCount, nint stop);

    [LibraryImport(X86Native.LibName, EntryPoint = "X86_ParallelPrivateClaimRequest")]
    internal static partial ulong ParallelPrivateClaimRequest(nint state);

    [LibraryImport(X86Native.LibName, EntryPoint = "X86_ReconcilePrivateClaim")]
    internal static partial int ReconcilePrivateClaim(nint state, int eligible);

    [LibraryImport(X86Native.LibName, EntryPoint = "X86_ParallelCross16OwnerReplay")]
    internal static partial int ParallelCross16OwnerReplay(nint state);

    [LibraryImport(X86Native.LibName, EntryPoint = "X86_RunI386OwnerWindow")]
    internal static partial int RunI386OwnerWindow(nint state, ulong budget, nint stop);

    [LibraryImport(X86Native.LibName, EntryPoint = "X86_ParallelOwnerRetryRequested")]
    internal static partial int I386OwnerRetryRequested(nint state);

    [LibraryImport(X86Native.LibName, EntryPoint = "X86_RetryCooperativeInstruction")]
    internal static partial int RetryI386CooperativeInstruction(nint state);

    [LibraryImport(X86Native.LibName, EntryPoint = "X86_SetVirtualCpuTopology")]
    internal static partial void SetI386VirtualCpuTopology(nint state, uint index, uint count);
#else
    internal static nint CreateRoundStop() => AArch64Native.CreateRoundStop();
    internal static void DestroyRoundStop(nint stop) => AArch64Native.DestroyRoundStop(stop);
    internal static void BeginRound(nint stop, uint continuingLanes, ulong continuationLimit)
        => AArch64Native.BeginBudgetRoundWithLimit(stop, continuingLanes, continuationLimit);
    internal static void RequestUrgentStop(nint stop) => AArch64Native.RequestUrgentRoundStop(stop);
    internal static void RequestServiceStop(nint stop) => AArch64Native.SetRoundStop(stop, 1);
#endif
}
#endif
