#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Memory;

namespace Fiberish.Syscalls;

internal static class NativeMmSyscall
{
    internal enum WindowKind { Unmap, Protect, Mincore }
    internal enum Populate { None, OnFault, Lock, Read }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Window
    {
        internal ulong Start, End;
        internal int First, After;
        internal uint Value;
    }

    [DllImport(NativeKernel.Library)]
    internal static extern int fk_vm_syscall_window(NativeVmaIndex index, WindowKind kind, ulong address,
        ulong length, ulong argument, ulong limit, out Window window);
    [DllImport(NativeKernel.Library)]
    internal static extern int fk_area_protect_check(NativeRangeHandle area, uint protection, int writableShared,
        int fileFlags, int writeSealed);
    [DllImport(NativeKernel.Library)]
    internal static extern int fk_area_mincore(NativeRangeHandle area, int file, int pte, int hasPrivate, int backing);
    [DllImport(NativeKernel.Library)]
    internal static extern int fk_vm_map_exclusive(NativeVmaIndex index, ulong start, ulong size);
    [DllImport(NativeKernel.Library)]
    internal static extern Populate fk_vm_map_populate(int flags, int future, int onFault);

    [StructLayout(LayoutKind.Sequential)]
    internal struct MmapPlan
    {
        internal ulong Addr;
        internal ulong MapLength;
        internal int Flags;
        internal int Shared;
        internal int NoReplace;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RemapPlan
    {
        internal ulong OldLength;
        internal ulong NewLength;
        internal int MayMove;
        internal int Fixed;
    }

    [DllImport(NativeKernel.Library)]
    internal static extern int fk_mm_mmap_fd(int exists, int flags, long offset);

    [DllImport(NativeKernel.Library)]
    internal static extern int fk_mm_msync_locked(uint flags, int locked);
    [DllImport(NativeKernel.Library)]
    internal static extern int fk_mm_remap_source(ulong oldLength, int shared);

    [DllImport(NativeKernel.Library)]
    internal static extern int fk_mm_remap_grow(int fixedMap, ulong oldAddr, ulong newLen, ulong taskSize, int overlap);
    [DllImport(NativeKernel.Library)]
    internal static extern int fk_mm_remap_move(int mayMove, int hasCapacity, int fixedMap, ulong target);

    [DllImport(NativeKernel.Library)]
    internal static extern int fk_mm_lock_limit(ulong limit, ulong used, ulong extra, int zeroError, int overError);
    [DllImport(NativeKernel.Library)]
    internal static extern int fk_mm_advise_vma(uint advice, int writable, int shared, int privateMap, int fileBacked, int tmpfs, int blocksWrites);
    [DllImport(NativeKernel.Library)]
    internal static extern int fk_mm_brk_plan(ulong value, ulong current, ulong baseAddr, ulong taskSize, out ulong start, out ulong end);
    [DllImport(NativeKernel.Library)]
    internal static extern int fk_mm_remap_action(int fixedMap, ulong oldLength, ulong newLength);

    [DllImport(NativeKernel.Library)]
    internal static extern int fk_mm_mlockall_flags(uint flags);

    [DllImport(NativeKernel.Library)]
    internal static extern int fk_mm_mmap_file_check(int stage, int fileFlags, int hasInode, int supportsMmap,
        int writableShared, int blocksWrites);

    [DllImport(NativeKernel.Library)]
    internal static extern int fk_mm_remap_plan(ulong oldAddr, ulong oldLen, ulong newLen, int flags,
        ulong newAddr, ulong taskSize, ulong minAddr, out RemapPlan plan);

    [DllImport(NativeKernel.Library)]
    internal static extern int fk_mm_brk_rejected(ulong value, ulong baseAddr, ulong taskSize);

    [DllImport(NativeKernel.Library)]
    internal static extern int fk_mm_range(int kind, ulong addr, ulong len, uint flags, ulong taskSize,
        out ulong start, out ulong end);

    [DllImport(NativeKernel.Library)]
    internal static extern int fk_mm_mmap_plan(ulong addr, ulong len, int flags, ulong taskSize, out MmapPlan plan);
}
#endif
