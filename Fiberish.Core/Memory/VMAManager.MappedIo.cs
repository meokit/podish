using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;

namespace Fiberish.Memory;

public partial class VMAManager
{
    [StructLayout(LayoutKind.Sequential)]
    private struct WritebackWindow
    {
        public ulong Start, End;
        public uint First, Last;
    }

#if !FIBER_NATIVE_KERNEL
    [StructLayout(LayoutKind.Sequential)]
    private readonly struct FileArea(VmArea area)
    {
        public readonly ulong Start = area.Start, End = area.End, PageOffset = area.VmPgoff,
            Offset = unchecked((ulong)area.Offset);
        public readonly MapFlags Flags = area.Flags;
        public readonly Protection Perms = area.Perms;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileReadPlan
    {
        internal long Offset;
        internal uint Index;
        internal int Length;
    }

    [DllImport(NativeKernel.Library)]
    private static extern int fk_mapped_read(in FileArea area, ulong addr, ulong size,
        NativeFaultAccess access, int sharedWrite, out FileReadPlan plan);
    [DllImport(NativeKernel.Library)]
    private static extern int fk_mapped_writeback(in FileArea area, ulong start, ulong end, out WritebackWindow window);
    [DllImport(NativeKernel.Library)]
    private static extern unsafe int fk_mapped_sync_plan(FileArea* areas, nuint count, ulong start, ulong end,
        uint flags, out int flush);
#endif

    private static bool WritebackRange(VmArea area, ulong start, ulong end, out WritebackWindow window)
    {
#if FIBER_NATIVE_KERNEL
        var rc = fk_area_writeback(area.Range, start, end, out window);
#else
        var rc = fk_mapped_writeback(new FileArea(area), start, end, out window);
#endif
        if (rc < 0) throw new OverflowException("File writeback exceeds the backing page index.");
        return rc != 0;
    }

    // Complete the scan before starting I/O. In particular, invalidating
    // a later locked VMA rejects the entire request, including its prefix.
    internal unsafe int CaptureMappedWrites(ulong start, ulong end, uint flags, IReadOnlyList<Engine> engines,
        MappedWrites writes)
    {
        if (!TryGetVmAreaWindow(start, end, out var first, out var after)) return -(int)Errno.ENOMEM;
#if FIBER_NATIVE_KERNEL
        var rc = NativeMmSyscall.fk_vm_sync_plan(MappingIndex, start, end, flags, out var flush);
#else
        var count = after - first;
        Span<FileArea> areas = count <= 32 ? stackalloc FileArea[count] : new FileArea[count];
        for (var i = 0; i < count; i++) areas[i] = new FileArea(_vmas[first + i]);
        int rc, flush;
        fixed (FileArea* ptr = areas)
            rc = fk_mapped_sync_plan(ptr, (nuint)count, start, end, flags, out flush);
#endif
        if (flush == 0) return rc;
        for (var i = first; i < after; i++)
        {
            var vma = _vmas[i];
            if (!TryGetSharedFileVmAreaState(vma, out _, out var inode, out var mapping) ||
                !WritebackRange(vma, start, end, out var window)) continue;
            foreach (var engine in engines)
                CaptureWindow(vma, engine, inode, mapping, window);
            writes.Add(vma.FileMapping!, inode, mapping, window.First, window.Last);
        }
        return rc;
    }

    // Hold the original file, not the fd or a VMA that can be split, moved
    // or unmapped while the storage worker is running.
    internal sealed class MappedWrites : IDisposable
    {
        private readonly record struct Range(VmaFileMapping Hold, MappingBackedInode Inode, AddressSpace Mapping,
            uint First, uint Last);

        private readonly List<Range> _ranges = [];
        private int _released;
        internal int Count => _ranges.Count;

        internal void Add(VmaFileMapping hold, MappingBackedInode inode, AddressSpace mapping, uint first, uint last)
        {
            _ranges.Add(new Range(hold.AddRef(), inode, mapping, first, last));
        }

        internal async ValueTask<int> FlushAsync(FiberTask? task)
        {
            foreach (var range in _ranges)
            {
                if (Volatile.Read(ref _released) != 0) return -(int)Errno.EINTR;
                var (hold, inode, mapping, first, last) = range;
                var file = hold.File;
                int rc;
                if (task != null && inode is SilkInode { UsesAsyncPayload: true } silk)
                    rc = await silk.SyncMappedRangeAsync(task, file, first, last);
                else
                {
                    rc = inode.SyncCachedPages(file, mapping, new WritePagesRequest(first, last, PageWritebackMode.WritebackOnly));
                    if (rc >= 0) rc = await inode.FlushWritebackToDurableAsync(file, task);
                }
                if (rc < 0) return rc;
            }
            return Volatile.Read(ref _released) != 0 ? -(int)Errno.EINTR : 0;
        }

        public void Dispose()
        {
            // A driver can deliver its result after task retirement. Keep
            // the enumeration stable but never submit another range.
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            foreach (var range in _ranges) range.Hold.Release();
        }
    }
}
