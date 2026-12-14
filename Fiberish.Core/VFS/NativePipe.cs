#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

// PipeInode owns the gate and endpoint lifetimes. All spans are borrowed only
// during a single synchronous call, including checkpoint transfers.
internal sealed unsafe class NativePipe : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativePipe(int capacity, bool packetMode) : base(true)
    {
        SetHandle(fk_pipe_new(capacity, packetMode ? 1 : 0));
        if (IsInvalid) throw new OutOfMemoryException();
    }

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
    [DllImport(Lib)] private static extern nint fk_pipe_new(int limit, int packetMode);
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
