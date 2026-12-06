using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;

namespace Podish.Core.Graphics;

internal sealed class GuestMemory(FiberTask task)
{
    internal const int MaxTransfer = 64 * 1024 * 1024;
    internal const int MaxString = 1024 * 1024;
    internal KernelScheduler Scheduler => task.CommonKernel;
    internal bool Wide => task.CPU.IsAArch64;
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
