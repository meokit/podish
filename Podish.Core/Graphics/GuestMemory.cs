using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.X86.Native;

namespace Podish.Core.Graphics;

#if PODISH_BROWSER_SYNC
internal sealed class GuestMemory(FiberTask task, Func<bool>? canAccess = null)
#else
internal sealed class GuestMemory(FiberTask task)
#endif
{
    internal const int MaxTransfer = 64 * 1024 * 1024;
    internal const int ResidentInputThreshold = LinuxConstants.PageSize;
    internal const int MaxString = 1024 * 1024;
    internal KernelScheduler Scheduler => task.CommonKernel;
#if PODISH_BROWSER_SYNC
    internal bool Wide
    {
        get { CheckAccess(); return task.CPU.IsAArch64; }
    }

    private void CheckAccess()
    {
        if (canAccess != null && !canAccess())
            throw new GuestTransferException(Errno.EINTR);
    }
#else
    internal bool Wide => task.CPU.IsAArch64;
#endif
    internal int PointerSize => Wide ? sizeof(ulong) : sizeof(uint);

    internal sealed record Staging(Process Process, VMAManager Memory, VmArea Area, ulong Address, uint Length)
    {
        internal void Release()
        {
            if (Process.MemoryReleased || !ReferenceEquals(Process.Mem, Memory)) return;
            var thread = Process.Threads.FirstOrDefault(thread => !thread.Exited);
            if (thread != null) Memory.UnmapDeviceStaging(thread.CPU, Area, Address, Length);
        }
    }

    internal Staging AllocateStaging(int length)
    {
#if PODISH_BROWSER_SYNC
        CheckAccess();
#endif
        ValidateLength(length);
        var aligned = ((uint)Math.Max(1, length) + LinuxConstants.PageOffsetMask) & LinuxConstants.PageMask;
        var memory = task.Process.Mem;
        try
        {
            var area = memory.MapDeviceStaging(task.CPU, aligned, "GLES buffer mapping");
            // IA-32 still uses 32-bit pointers, AArch64 has native-width mappings.
            if (!Wide && area.End > 1UL << 32)
            {
                memory.UnmapDeviceStaging(task.CPU, area, area.Start, aligned);
                throw new GuestTransferException(Errno.E2BIG);
            }
            return new Staging(task.Process, memory, area, area.Start, aligned);
        }
        catch (OutOfMemoryException)
        {
            throw new GuestTransferException(Errno.E2BIG);
        }
    }

    // A strictly synchronous borrow of already-resident private anonymous backing.
    // The caller must finish consuming these bytes before returning to the guest
    // scheduler. Neither a guest-provided host address nor an asynchronous GPU
    // operation may hold this lease. Other mappings use the existing copy path.
    internal readonly record struct InputSegment(nint Pointer, int Length);

    internal sealed class ResidentInput : IDisposable
    {
        private readonly List<HostPageRef> _pins = [];
        private readonly List<InputSegment> _segments = [];
        private BackingRunLease? _run;
        internal IReadOnlyList<InputSegment> Segments => _segments;

        internal bool Add(HostPageRef page, nint pointer, int length, bool contiguous)
        {
            bool joins = _segments.Count != 0 &&
                _segments[^1].Pointer + _segments[^1].Length == pointer &&
                _pins[^1].SharesPooledSegment(page);
            if (contiguous && _segments.Count != 0 && !joins) return false;
            if (!page.TryPin()) return false;
            try { _pins.Add(page); }
            catch { page.Unpin(); throw; }
            if (joins)
                _segments[^1] = _segments[^1] with { Length = checked(_segments[^1].Length + length) };
            else
                _segments.Add(new InputSegment(pointer, length));
            return true;
        }

        internal void AttachRun(BackingRunLease run, int firstOffset, int length)
        {
            // Ownership transfers before any allocation, so a failed
            // descriptor build still retires the published run.
            _run = run;
            int remaining = length;
            foreach (var extent in run.Extents)
            {
                int count = Math.Min(remaining, extent.Length - firstOffset);
                if (count <= 0) throw new InvalidOperationException("Invalid backing run length.");
                _segments.Add(new InputSegment(extent.Pointer + firstOffset, count));
                remaining -= count;
                firstOffset = 0;
            }
            if (remaining != 0) throw new InvalidOperationException("Incomplete backing run.");
        }

        public void Dispose()
        {
            _run?.Dispose();
            _run = null;
            foreach (var page in _pins) page.Unpin();
            _pins.Clear();
            _segments.Clear();
        }
    }

    // An explicit external-read lifetime. Unlike ResidentInput, this is
    // allowed to remain live across scheduler turns and process unmap/exit.
    // Its pointers are host-only, and a submitted lease may not be disposed
    // on guest cancellation. Only positive consumer settlement releases it.
    internal sealed class PinnedResidentInput : IDisposable
    {
        private readonly ResidentInput _input;
        private readonly MemoryRuntimeContext.ExternalReadReservation _reservation;
        private enum State { Prepared, Submitted, Released }
        private State _state;

        internal PinnedResidentInput(ResidentInput input, MemoryRuntimeContext.ExternalReadReservation reservation)
        {
            _input = input;
            _reservation = reservation;
        }

        internal IReadOnlyList<InputSegment> Segments => _input.Segments;

        internal void MarkSubmitted()
        {
            if (_state != State.Prepared)
                throw new InvalidOperationException("External input is not prepared.");
            _state = State.Submitted;
        }

        // Called on the scheduler owner, after the trusted consumer has
        // acknowledged that it will not access the range again.
        internal void Complete()
        {
            if (_state == State.Released) return;
            if (_state != State.Submitted)
                throw new InvalidOperationException("External input was not submitted.");
            Release();
        }

        public void Dispose()
        {
            if (_state == State.Released) return;
            if (_state == State.Submitted)
                throw new InvalidOperationException("External input is still in flight.");
            Release();
        }

        private void Release()
        {
            _state = State.Released;
            // Release the individual backing pins before allowing the
            // enclosing runtime to dispose its pool.
            try { _input.Dispose(); }
            finally { _reservation.Dispose(); }
        }
    }

    internal PinnedResidentInput? TryPinResidentInput(ulong address, int length) =>
        TryPinResidentRange(address, length, write: false, expectedArea: null);

    // Native GL consumes the pointer synchronously before this prepared lease
    // is disposed. One run is required: GL must see a single command/span.
    internal PinnedResidentInput? TryPinContiguousResidentInput(ulong address, int length)
    {
#if FIBER_AARCH64_SMP || FIBER_I386_SMP
        return null;
#else
        if (length <= 0 || length > BackingPagePool.PooledSegmentBytes) return null;
        var range = TryPinResidentRange(address, length, write: false, expectedArea: null, contiguous: true);
        if (range == null || range.Segments.Count == 1) return range;
        range.Dispose();
        return null;
#endif
    }

    // Output is acquired only on the scheduler owner after GPU readiness.
    // Do not hold writable backing across a scheduler turn: the caller
    // submits and waits for terminal consumer acknowledgement synchronously.
    internal sealed class PinnedResidentOutput(PinnedResidentInput range) : IDisposable
    {
        internal IReadOnlyList<InputSegment> Segments => range.Segments;
        internal void MarkSubmitted() => range.MarkSubmitted();
        internal void Complete() => range.Complete();
        public void Dispose() => range.Dispose();
    }

    internal VmArea? ResidentOutputArea(ulong address, int length)
    {
#if PODISH_BROWSER_SYNC
        if (canAccess != null && !canAccess()) return null;
#endif
        if (task.IsRetiring || task.Exited || task.Process.MemoryReleased ||
            length <= 0 || length > MaxTransfer || !ValidRange(address, length) ||
            !task.CPU.IsUserRange(address, (uint)length))
            return null;
        using var scope = ProcessAddressSpaceSync.EnterAddressSpaceScope(task.CPU);
        var area = task.Process.Mem.FindVmArea(address);
        return area != null && address < area.End && (ulong)length <= area.End - address &&
            (area.Flags & (MapFlags.Private | MapFlags.Shared | MapFlags.Anonymous)) ==
                (MapFlags.Private | MapFlags.Anonymous) &&
            (area.Perms & (Protection.Read | Protection.Write | Protection.Exec)) ==
                (Protection.Read | Protection.Write) &&
            !area.IsFileBacked ? area : null;
    }

    internal PinnedResidentOutput? TryPinResidentOutput(ulong address, int length, VmArea expectedArea,
        bool contiguous = false)
    {
        Scheduler.AssertSchedulerThread();
#if FIBER_AARCH64_SMP || FIBER_I386_SMP
        return null;
#else
        if (!ReferenceEquals(ResidentOutputArea(address, length), expectedArea)) return null;
        // The ordinary checked write-fault path resolves cold/COW pages.
        // Never write to the previously observed physical backing.
        if (!task.CPU.PrepareUserIoRange(address, (ulong)length, write: true)) return null;
        if (!ReferenceEquals(ResidentOutputArea(address, length), expectedArea)) return null;
        var range = TryPinResidentRange(address, length, write: true, expectedArea, contiguous);
        if (range == null) return null;
        try { return new PinnedResidentOutput(range); }
        catch (OutOfMemoryException) { range.Dispose(); return null; }
#endif
    }

    // Reject impossible native single-span outputs before write-fault
    // preparation or a full backing scan. Browser output remains scatter.
    internal PinnedResidentOutput? TryPinContiguousResidentOutput(ulong address, int length)
    {
#if FIBER_AARCH64_SMP || FIBER_I386_SMP
        return null;
#else
        if (length <= 0 || length > BackingPagePool.PooledSegmentBytes) return null;
        var area = ResidentOutputArea(address, length);
        var range = area == null ? null : TryPinResidentOutput(address, length, area, contiguous: true);
        if (range == null || range.Segments.Count == 1) return range;
        range.Dispose();
        return null;
#endif
    }

    private PinnedResidentInput? TryPinResidentRange(ulong address, int length, bool write, VmArea? expectedArea,
        bool contiguous = false)
    {
        if (task.IsRetiring || task.Exited || task.Process.MemoryReleased) return null;
        var memory = task.Process.Mem;
        MemoryRuntimeContext.ExternalReadReservation? reservation;
        try { reservation = memory.MemoryContext.TryReserveExternalRead(); }
        catch (OutOfMemoryException) { return null; }
        if (reservation == null) return null;
        ResidentInput? input = null;
        bool transferred = false;
        try
        {
            input = TryBorrowResidentInput(address, length, contiguous, useBackingRun: true, write, expectedArea);
            if (input == null || !ReferenceEquals(memory, task.Process.Mem) ||
                task.Process.MemoryReleased || task.IsRetiring || task.Exited)
                return null;
            var result = new PinnedResidentInput(input, reservation);
            transferred = true;
            return result;
        }
        catch (OutOfMemoryException) { return null; }
        finally
        {
            if (!transferred)
            {
                try { input?.Dispose(); }
                finally { reservation.Dispose(); }
            }
        }
    }

    internal ResidentInput? TryBorrowResidentInput(ulong address, int length, bool contiguous = false) =>
        TryBorrowResidentInput(address, length, contiguous, useBackingRun: false);

    private ResidentInput? TryBorrowResidentInput(ulong address, int length, bool contiguous, bool useBackingRun,
        bool write = false, VmArea? expectedArea = null)
    {
#if PODISH_BROWSER_SYNC
        CheckAccess();
#endif
        // Parallel guests can mutate mappings while a host operation runs.
        // Keep all configurations with parallel execution on the copy path.
#if FIBER_AARCH64_SMP || FIBER_I386_SMP
        return null;
#else
        // A single native span may never cross pool allocation boundaries.
        // Avoid translating and pinning a prefix when contiguity is impossible.
        if (contiguous && length > BackingPagePool.PooledSegmentBytes) return null;
        if (length <= 0 || length > MaxTransfer || !ValidRange(address, length) ||
            !task.CPU.IsUserRange(address, (uint)length)) return null;
        using var scope = ProcessAddressSpaceSync.EnterAddressSpaceScope(task.CPU);
        var memory = task.Process.Mem;
        var area = memory.FindVmArea(address);
        if (area == null || (write && !ReferenceEquals(area, expectedArea)) || address >= area.End || (ulong)length > area.End - address ||
            (area.Flags & (MapFlags.Private | MapFlags.Shared | MapFlags.Anonymous)) !=
                (MapFlags.Private | MapFlags.Anonymous) ||
            (area.Perms & (Protection.Read | Protection.Exec)) != Protection.Read ||
            (write && (area.Perms & Protection.Write) == 0) ||
            area.VmAnonVma == null || area.IsFileBacked)
            return null;

        ResidentInput? lease = null;
        bool success = false;
        try
        {
            lease = new ResidentInput();
            if (useBackingRun)
            {
                // The native enumeration and host table are accessed only
                // on the non-SMP scheduler owner, with no suspension.
                if (!TryAcquireBackingRun(memory, area, address, length, lease, write, contiguous))
                    return null;
                success = true;
                return lease;
            }
            int consumed = 0;
            while (consumed < length)
            {
                ulong current = address + (uint)consumed;
                ulong pageAddress = current & LinuxConstants.PageMask64;
                int offset = (int)(current - pageAddress);
                int count = Math.Min(length - consumed, LinuxConstants.PageSize - offset);
                // No demand fault while holding a borrowed range. A cold page,
                // zero page, non-pooled backing or stale binding falls back.
                nint pointer = task.CPU.GetPhysicalAddressSafe(current, false);
                if (pointer == 0 || !memory.PageMapping.TryGetBinding(pageAddress, out var found) ||
                    found is not { } binding || !binding.HasResidentBacking ||
                    !ReferenceEquals(binding.AnonVma, area.VmAnonVma) ||
                    binding.PageIndex != area.GetPageIndex(pageAddress) ||
                    binding.HostPage.Kind != HostPageKind.Anon || !binding.HostPage.HasStableBacking ||
                    binding.HostPage.MapCount != 1 || binding.HostPage.OwnerResidentCount != 1 ||
                    binding.HostPage.Ptr != binding.Ptr || pointer != binding.Ptr + offset ||
                    !lease.Add(binding.HostPage, pointer, count, contiguous))
                    return null;
                consumed += count;
            }
            success = true;
            return lease;
        }
        catch (OutOfMemoryException)
        {
            // Borrow bookkeeping is optional; preserve the original copy path.
            return null;
        }
        finally
        {
            if (!success) lease?.Dispose();
        }
#endif
    }

    private bool TryAcquireBackingRun(VMAManager memory, VmArea area, ulong address, int length,
        ResidentInput lease, bool write, bool contiguous)
    {
        const int batchSize = 64;
        const int pageSize = LinuxConstants.PageSize;
        ulong start = address & LinuxConstants.PageMask64;
        int offset = (int)(address - start);
        int pageCount = checked((offset + length + pageSize - 1) / pageSize);
        var pages = new BackingRunLease.Page[pageCount];
        Span<X86Native.PageMapping64> mappings = stackalloc X86Native.PageMapping64[batchSize];
        for (int first = 0; first < pageCount;)
        {
            int count = Math.Min(batchSize, pageCount - first);
            ulong batchAddress = start + (ulong)first * pageSize;
            // CollectMappedPages reports present translations (not a pin).
            // Exact ordered coverage, read permission and the managed
            // binding are mandatory for every constituent page.
            if (task.CPU.CollectMappedPages(batchAddress, (ulong)count * pageSize, mappings[..count]) != count)
                return false;
            for (int i = 0; i < count; ++i)
            {
                ulong pageAddress = batchAddress + (ulong)i * pageSize;
                ref readonly var mapping = ref mappings[i];
                if (mapping.GuestPage != pageAddress || mapping.HostPage == 0 ||
                    (mapping.Perms & (byte)Protection.Read) == 0 ||
                    (write && ((mapping.Perms & (byte)Protection.Write) == 0 ||
                        task.CPU.GetPhysicalAddressSafe(pageAddress, true) != mapping.HostPage)) ||
                    !memory.PageMapping.TryGetBinding(pageAddress, out var found) ||
                    found is not { } binding || !binding.HasResidentBacking ||
                    !ReferenceEquals(binding.AnonVma, area.VmAnonVma) ||
                    binding.PageIndex != area.GetPageIndex(pageAddress) ||
                    binding.Ptr != mapping.HostPage)
                    return false;
                int index = first + i;
                // This is only an early refusal; TryAcquire still validates
                // every generation, owner, backing and extent under its gate.
                if (contiguous && index != 0 &&
                    (pages[index - 1].Pointer + pageSize != binding.Ptr ||
                     !pages[index - 1].Reference.SharesPooledSegment(binding.HostPage)))
                    return false;
                pages[index] = new BackingRunLease.Page(binding.HostPage, binding.Ptr);
            }
            first += count;
        }
        var run = BackingRunLease.TryAcquire(pages);
        if (run == null) return false;
        lease.AttachRun(run, offset, length);
        return true;
    }

    internal byte[]? Input(ulong address, int length, bool nullable = false)
    {
        ValidateLength(length);
        if (address == 0 && nullable) return null;
        // Keep a non-null native pointer for zero-sized arrays.
        var bytes = new byte[Math.Max(1, length)];
        Read(address, bytes.AsSpan(0, length));
        return bytes;
    }

    internal byte[]? Output(ulong address, int length, bool nullable = false)
    {
        ValidateLength(length);
        if (address == 0 && nullable) return null;
        // Preserve untouched elements and allow enough native space for scalar and vector queries.
        var bytes = new byte[Math.Max(64, length)];
        Read(address, bytes.AsSpan(0, length));
        return bytes;
    }

    internal byte[] String(ulong address)
    {
        if (address == 0) throw new GuestTransferException(Errno.EFAULT);
        using var result = new MemoryStream();
        Span<byte> page = stackalloc byte[LinuxConstants.PageSize];
        while (result.Length < MaxString)
        {
            var amount = LinuxConstants.PageSize - (int)(address & LinuxConstants.PageOffsetMask);
            var chunk = page[..amount];
            Read(address, chunk);
            var end = chunk.IndexOf((byte)0);
            if (end >= 0)
            {
                result.Write(chunk[..(end + 1)]);
                return result.ToArray();
            }
            result.Write(chunk);
            if (address > ulong.MaxValue - (uint)amount) break;
            address += (uint)amount;
        }
        throw new GuestTransferException(Errno.E2BIG);
    }

    internal void Read(ulong address, Span<byte> destination)
    {
#if PODISH_BROWSER_SYNC
        CheckAccess();
#endif
        if (destination.IsEmpty) return;
        if (!ValidRange(address, destination.Length) || !task.CPU.CopyFromUser(address, destination))
            throw new GuestTransferException(Errno.EFAULT);
    }

    internal void WriteOutput(ulong address, byte[]? data, int length)
    {
        if (data != null) Write(address, data.AsSpan(0, length));
    }

    internal void Write(ulong address, ReadOnlySpan<byte> data)
    {
#if PODISH_BROWSER_SYNC
        CheckAccess();
#endif
        if (data.IsEmpty) return;
        if (!ValidRange(address, data.Length) || !task.CPU.CopyToUser(address, data))
            throw new GuestTransferException(Errno.EFAULT);
    }

    private bool ValidRange(ulong address, int length)
    {
        if (address == 0 || length <= 0) return false;
        ulong last = (uint)(length - 1);
        return address <= ulong.MaxValue - last && (Wide || address + last <= uint.MaxValue);
    }

    internal void ReadPointers(ulong address, Span<ulong> pointers)
    {
        if (pointers.Length > MaxTransfer / sizeof(ulong)) throw new GuestTransferException(Errno.E2BIG);
        if (Wide)
            Read(address, MemoryMarshal.AsBytes(pointers));
        else
        {
            // Widen the narrow array in place, from end to start so no
            // unread input word is overwritten.
            var words = MemoryMarshal.Cast<ulong, uint>(pointers)[..pointers.Length];
            Read(address, MemoryMarshal.AsBytes(words));
            for (int i = words.Length - 1; i >= 0; --i) pointers[i] = words[i];
        }
    }

    internal ulong[] PointerArray(ulong address, int count)
    {
        if (count < 0) throw new GuestTransferException(Errno.EINVAL);
        if (count > MaxTransfer / sizeof(ulong)) throw new GuestTransferException(Errno.E2BIG);
        var pointers = new ulong[count];
        ReadPointers(address, pointers);
        return pointers;
    }

    internal void WritePointer(ulong address, ulong value)
    {
        Span<byte> result = stackalloc byte[sizeof(ulong)];
        if (Wide)
            BinaryPrimitives.WriteUInt64LittleEndian(result, value);
        else
        {
            if (value > uint.MaxValue) throw new GuestTransferException(Errno.E2BIG);
            BinaryPrimitives.WriteUInt32LittleEndian(result, (uint)value);
        }
        Write(address, result[..PointerSize]);
    }

    private static void ValidateLength(int size)
    {
        if (size < 0) throw new GuestTransferException(Errno.EINVAL);
        if (size > MaxTransfer) throw new GuestTransferException(Errno.E2BIG);
    }
}

internal sealed class GuestTransferException(Errno errno) : Exception
{
    internal Errno Errno { get; } = errno;
}
