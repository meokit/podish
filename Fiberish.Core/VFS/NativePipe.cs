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
    internal int Space => IsClosed ? 0 : fk_pipe_space(this);
    internal int Resize(int capacity) => fk_pipe_resize(this, capacity);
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
    [DllImport(Lib)] private static extern int fk_pipe_count(NativePipe pipe);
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
