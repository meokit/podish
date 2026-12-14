#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Syscalls;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

internal sealed partial class NativePipeBudget : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativePipeBudget() : base(true) => SetHandle(fk_pipe_budget_new());
    internal int Get(int key) => fk_pipe_limit(this, (nuint)key, 0, 0);
    internal void Set(int key, int value) => fk_pipe_limit(this, (nuint)key, 1, value);
    internal int Charge(int uid, int pages, int mode) => fk_pipe_charge(this, uid, pages, mode);
    protected override bool ReleaseHandle() { fk_pipe_budget_drop(handle); return true; }
}

// The pipe gate protects the Rust ring and its corresponding managed callback roots.
internal sealed unsafe partial class NativePipe : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativePipe(NativePipeBudget budget, int uid, int capacity, bool packetMode) : base(true)
    {
        SetHandle(fk_pipe_open(budget, uid, capacity, packetMode ? 1 : 0, out var error));
        if (error == -1) throw new PipeQuotaExceededException();
        if (IsInvalid) throw new OutOfMemoryException();
    }

    internal int AccountingUid => fk_pipe_uid(this);
    internal bool RestoreCharge(NativePipeBudget budget, int uid) => fk_pipe_restore_charge(this, budget, uid) == 0;
    internal bool CanCheckpoint(bool named, bool waiting, bool read) => !IsClosed &&
        fk_pipe_checkpoint(this, named ? 1 : 0, waiting ? 1 : 0, PipeFileCheckpoint.MaximumCapacity, read ? 1 : 0) != 0;
    internal int Refresh(LinuxFile file, int flags) => IsClosed ? 0 :
        fk_pipe_async(this, file.NativeDescriptionIdentity, flags);

    protected override bool ReleaseHandle()
    {
        fk_pipe_drop(handle);
        return true;
    }

    internal int Count => IsClosed ? 0 : fk_pipe_count(this);
    internal int Capacity => fk_pipe_capacity(this);
    internal bool ReadersClosed => IsClosed || fk_pipe_peer_closed(this, 0) != 0;
    internal bool WritersClosed => IsClosed || fk_pipe_peer_closed(this, 1) != 0;
    internal bool LifecycleClosed => IsClosed || fk_pipe_is_closed(this) != 0;
    internal bool BeginClose() => !IsClosed && fk_pipe_close_begin(this) != 0;
    internal void RestoreClosed(bool readers, bool writers) => fk_pipe_restore_closed(this, readers ? 1 : 0, writers ? 1 : 0);
    internal static long ResizePlan(int requested, int maximum, bool privileged, int arrayMaximum) =>
        fk_pipe_resize_plan(requested, maximum, privileged ? 1 : 0, arrayMaximum);
    internal int Space => IsClosed ? 0 : fk_pipe_space(this);
    internal int Resize(int capacity) => fk_pipe_resize(this, capacity);
    internal int EndpointCount(bool writer) => fk_pipe_endpoint_count(this, writer ? 1 : 0);
    internal bool EndpointsEmpty => fk_pipe_endpoints_empty(this) != 0;
    internal static int FifoOpenPlan(bool exists, bool readers, int mode, bool nonblock) =>
        fk_fifo_open_plan(exists ? 1 : 0, readers ? 1 : 0, mode, nonblock ? 1 : 0);
    internal ulong EndpointGeneration(bool writer) => fk_pipe_endpoint_generation(this, writer ? 1 : 0);
    internal void ChangeEndpoint(int mode, bool add)
    {
        if (fk_pipe_endpoint_change(this, mode, add ? 1 : 0) != 0)
            throw new InvalidOperationException("Invalid pipe endpoint transition");
    }
    internal ulong PeerSnapshot(int mode) => fk_pipe_peer_snapshot(this, mode);
    internal bool NeedsPeer(int mode, ulong generation, bool nonblock) =>
        fk_pipe_needs_peer(this, mode, generation, nonblock ? 1 : 0) != 0;
    internal int Readable(int capacity, bool eof) => fk_pipe_readable(this, capacity, eof ? 1 : 0);
    internal short Poll(int mode, short events, bool readersClosed, bool hangup) =>
        (short)fk_pipe_poll(this, mode, events, readersClosed ? 1 : 0, hangup ? 1 : 0);

    internal int Write(ReadOnlySpan<byte> bytes, bool broken)
    {
        fixed (byte* p = bytes) return fk_pipe_write(this, p, (nuint)bytes.Length, broken ? 1 : 0);
    }

    internal int ReserveRead(Span<byte> bytes, bool eof, out ulong token)
    {
        fixed (byte* p = bytes)
            return fk_pipe_reserve_read(this, p, (nuint)bytes.Length, eof ? 1 : 0, out token);
    }

    internal void FinishRead(ulong token, int count)
    {
        if (fk_pipe_finish_read(this, token, count) < 0)
            throw new InvalidOperationException("Invalid pipe read reservation");
    }

    internal void Peek(Span<byte> bytes)
    {
        fixed (byte* p = bytes)
            if (fk_pipe_peek(this, p, (nuint)bytes.Length) < 0)
                throw new InvalidOperationException("Insufficient buffered pipe data");
    }

    internal void Consume(int length, bool splice)
    {
        if (fk_pipe_consume(this, length, splice ? 1 : 0) < 0)
            throw new ArgumentOutOfRangeException(nameof(length));
    }

    internal int[] PacketLengths()
    {
        var lengths = new int[fk_pipe_packet_count(this)];
        fixed (int* p = lengths)
            if (fk_pipe_packets(this, p, (nuint)lengths.Length) < 0)
                throw new InvalidOperationException("Pipe packet count changed during checkpoint");
        return lengths;
    }

    internal void Restore(ReadOnlySpan<byte> bytes, ReadOnlySpan<int> packets)
    {
        fixed (byte* data = bytes)
        fixed (int* lengths = packets)
            if (fk_pipe_restore(this, data, (nuint)bytes.Length, lengths, (nuint)packets.Length) < 0)
                throw new InvalidDataException("Cannot restore pipe payload");
    }
}
#endif
