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

    [DllImport(NativeKernel.Library)]
    internal static extern int fk_mm_mmap_fd(int exists, int flags, long offset);

    [DllImport(NativeKernel.Library)]
    internal static extern int fk_vm_sync_plan(NativeVmaIndex index, ulong start, ulong end, uint flags, out int flush);

    [DllImport(NativeKernel.Library)]
    internal static extern int fk_vm_lock_check(NativeVmaIndex index, ulong start, ulong end, int all, uint flags, ulong limit);
    [DllImport(NativeKernel.Library)]
    internal static extern int fk_area_lock_read(NativeRangeHandle area, ulong start, ulong end, int file, out Window window);


    [DllImport(NativeKernel.Library)]
    internal static extern int fk_mm_lock_limit(ulong limit, ulong used, ulong extra, int zeroError, int overError);
    [DllImport(NativeKernel.Library)]
    internal static extern int fk_area_advice(NativeRangeHandle area, uint advice, ulong start, ulong end, uint backing,
        out long offset, out long length);
    [DllImport(NativeKernel.Library)]
    internal static extern int fk_mm_brk_plan(ulong value, ulong current, ulong baseAddr, ulong taskSize, out ulong start, out ulong end);


    [DllImport(NativeKernel.Library)]
    internal static extern int fk_mm_mmap_file_check(int stage, int fileFlags, int hasInode, int supportsMmap,
        int writableShared, int blocksWrites);


    [DllImport(NativeKernel.Library)]
    internal static extern int fk_mm_brk_rejected(ulong value, ulong baseAddr, ulong taskSize);

    [DllImport(NativeKernel.Library)]
    internal static extern int fk_mm_range(int kind, ulong addr, ulong len, uint flags, ulong taskSize,
        out ulong start, out ulong end);

    [DllImport(NativeKernel.Library)]
    internal static extern int fk_mm_mmap_plan(ulong addr, ulong len, int flags, ulong taskSize, out MmapPlan plan);
}
#endif
