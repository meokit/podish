using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;

namespace Podish.Core.Graphics;

#if PODISH_ANGLE_STATIC_TRANSPORT
internal sealed class GuestMemory(FiberTask task, Func<bool>? canAccess = null)
#else
internal sealed class GuestMemory(FiberTask task)
#endif
{
    internal const int MaxTransfer = 64 * 1024 * 1024;
    internal const int ResidentInputThreshold = LinuxConstants.PageSize;
    internal const int MaxString = 1024 * 1024;
    internal KernelScheduler Scheduler => task.CommonKernel;
#if PODISH_ANGLE_STATIC_TRANSPORT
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
#if PODISH_ANGLE_STATIC_TRANSPORT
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

        public void Dispose()
        {
            foreach (var page in _pins) page.Unpin();
            _pins.Clear();
            _segments.Clear();
        }
    }

    internal ResidentInput? TryBorrowResidentInput(ulong address, int length, bool contiguous = false)
    {
#if PODISH_ANGLE_STATIC_TRANSPORT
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
        if (area == null || address >= area.End || (ulong)length > area.End - address ||
            (area.Flags & (MapFlags.Private | MapFlags.Shared | MapFlags.Anonymous)) !=
                (MapFlags.Private | MapFlags.Anonymous) ||
            (area.Perms & (Protection.Read | Protection.Exec)) != Protection.Read ||
            area.VmAnonVma == null || area.IsFileBacked)
            return null;

        ResidentInput? lease = null;
        bool success = false;
        try
        {
            lease = new ResidentInput();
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
#if PODISH_ANGLE_STATIC_TRANSPORT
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
#if PODISH_ANGLE_STATIC_TRANSPORT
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
