#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Syscalls;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

internal sealed class NativePipeBudget : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativePipeBudget() : base(true) => SetHandle(fk_pipe_budget_new());
    internal int Get(int key) => fk_pipe_limit(this, (nuint)key, 0, 0);
    internal void Set(int key, int value) => fk_pipe_limit(this, (nuint)key, 1, value);
    internal int Charge(int uid, int pages, int mode) => fk_pipe_charge(this, uid, pages, mode);
    protected override bool ReleaseHandle() { fk_pipe_budget_drop(handle); return true; }
    [DllImport(NativeKernel.Library)] private static extern nint fk_pipe_budget_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_pipe_budget_drop(nint budget);
    [DllImport(NativeKernel.Library)] private static extern int fk_pipe_limit(NativePipeBudget budget, nuint key, int set, int value);
    [DllImport(NativeKernel.Library)] private static extern int fk_pipe_charge(NativePipeBudget budget, int uid, int pages, int mode);
}

// The pipe gate protects the Rust ring and its corresponding managed callback roots.
internal sealed unsafe class NativePipe : SafeHandleZeroOrMinusOneIsInvalid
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

    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_pipe_open(NativePipeBudget budget, int uid, int capacity, int packet, out int error);
    [DllImport(Lib)] private static extern int fk_pipe_uid(NativePipe pipe);
    [DllImport(Lib)] private static extern int fk_pipe_restore_charge(NativePipe pipe, NativePipeBudget budget, int uid);
    [DllImport(Lib)] private static extern int fk_pipe_async(NativePipe pipe, nint identity, int flags);
    [DllImport(Lib)] private static extern int fk_pipe_checkpoint(NativePipe pipe, int named, int waiting, int max, int read);
    [DllImport(Lib)] private static extern void fk_pipe_drop(nint pipe);
    [DllImport(Lib)] private static extern int fk_pipe_resize(NativePipe pipe, int target);
    [DllImport(Lib)] private static extern int fk_pipe_endpoint_count(NativePipe pipe, int writer);
    [DllImport(Lib)] private static extern int fk_pipe_endpoints_empty(NativePipe pipe);
    [DllImport(Lib)] private static extern int fk_fifo_open_plan(int exists, int readers, int mode, int nonblock);
    [DllImport(Lib)] private static extern ulong fk_pipe_endpoint_generation(NativePipe pipe, int writer);
    [DllImport(Lib)] private static extern int fk_pipe_endpoint_change(NativePipe pipe, int mode, int add);
    [DllImport(Lib)] private static extern ulong fk_pipe_peer_snapshot(NativePipe pipe, int mode);
    [DllImport(Lib)] private static extern int fk_pipe_needs_peer(NativePipe pipe, int mode, ulong generation, int nonblock);
    [DllImport(Lib)] private static extern int fk_pipe_count(NativePipe pipe);
    [DllImport(Lib)] private static extern int fk_pipe_capacity(NativePipe pipe);
    [DllImport(Lib)] private static extern int fk_pipe_peer_closed(NativePipe pipe, int writer);
    [DllImport(Lib)] private static extern int fk_pipe_is_closed(NativePipe pipe);
    [DllImport(Lib)] private static extern int fk_pipe_close_begin(NativePipe pipe);
    [DllImport(Lib)] private static extern void fk_pipe_restore_closed(NativePipe pipe, int readers, int writers);
    [DllImport(Lib)] private static extern long fk_pipe_resize_plan(int requested, int max, int privileged, int arrayMax);
    [DllImport(Lib)] private static extern int fk_pipe_packet_count(NativePipe pipe);
    [DllImport(Lib)] private static extern int fk_pipe_space(NativePipe pipe);
    [DllImport(Lib)] private static extern int fk_pipe_poll(NativePipe pipe, int mode, int events, int closed, int hup);
    [DllImport(Lib)] private static extern int fk_pipe_readable(NativePipe pipe, int max, int eof);
    [DllImport(Lib)] private static extern int fk_pipe_write(NativePipe pipe, byte* src, nuint n, int broken);
    [DllImport(Lib)] private static extern int fk_pipe_peek(NativePipe pipe, byte* dst, nuint n);
    [DllImport(Lib)] private static extern int fk_pipe_consume(NativePipe pipe, int n, int splice);
    [DllImport(Lib)] private static extern int fk_pipe_reserve_read(NativePipe pipe, byte* dst, nuint n, int eof, out ulong token);
    [DllImport(Lib)] private static extern int fk_pipe_finish_read(NativePipe pipe, ulong token, int count);
    [DllImport(Lib)] private static extern int fk_pipe_packets(NativePipe pipe, int* dst, nuint n);
    [DllImport(Lib)] private static extern int fk_pipe_restore(NativePipe pipe, byte* src, nuint n, int* lengths, nuint count);
}
#endif
