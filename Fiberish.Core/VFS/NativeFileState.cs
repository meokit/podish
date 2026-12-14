using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

// Rust owns the open-description scalars; driver callbacks remain managed.
internal sealed class NativeFileState : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeFileState() : base(true) => SetHandle(fk_file_new());
    protected override bool ReleaseHandle() { fk_file_drop(handle); return true; }
    internal int Refs => fk_file_refs(this);
    internal bool Get() => fk_file_get(this) != 0;
    internal bool TryGet() => fk_file_try_get(this) != 0;
    internal bool ReleaseReference() => fk_file_close(this) != 0;
    internal bool TryBeginPosition() => fk_file_position_begin(this) != 0;
    internal void EndPosition() => fk_file_position_end(this);
    internal long Position { get => fk_file_position(this); set => fk_file_set_position(this, value); }
    internal long Seek(long offset, int whence, ulong size, bool nonseekable) =>
        fk_file_seek(this, offset, whence, size, nonseekable ? 1 : 0);
    internal long IoOffset(long offset, bool shared, bool append, long size) =>
        fk_file_io_offset(this, offset, shared ? 1 : 0, append ? 1 : 0, size);
    [DllImport(Lib)] internal static extern long fk_io_cursor(NativeFileState state, long expected, int completed, int writing, long size);
    [DllImport(Lib)] internal static extern long fk_io_commit(NativeFileState state, long start, int transferred, int shared);
    internal int PositionedIo(long offset, bool allowCurrent, bool nonseekable) =>
        fk_file_positioned_io(this, offset, allowCurrent ? 1 : 0, nonseekable ? 1 : 0);
    internal static unsafe int Iovec(ulong length, int wordSize, uint total, ulong address, ulong limit, bool validate, out uint count)
    {
        uint result = 0;
        var error = fk_file_iovec(length, wordSize, total, address, limit, validate ? 1 : 0, &result);
        count = result;
        return error;
    }
    internal static int IovCount(int count) => fk_file_iov_count(count);
    internal static int RwfFlags(uint flags) => fk_file_rwf_flags(flags);
    internal static int CopyAccess(bool inPath, bool outPath, uint inFlags, uint outFlags) =>
        fk_file_copy_access(inPath ? 1 : 0, outPath ? 1 : 0, inFlags, outFlags);
    internal static int CopyOffsets(long input, long output, uint length, bool sameInode) =>
        fk_file_copy_offsets(input, output, length, sameInode ? 1 : 0);
    internal static int CopyRead(int result, int total, bool changed) => fk_file_copy_read(result, total, changed ? 1 : 0);
    internal static int CopyWrite(int result, int total) => fk_file_copy_write(result, total);
    internal static int VmspliceValidate(uint count, uint flags) => fk_file_vmsplice_validate(count, flags);
    internal static int VmspliceStep(bool writing, int result, int total, bool nonblock) =>
        fk_file_vmsplice_step(writing ? 1 : 0, result, total, nonblock ? 1 : 0);
    internal static int SendfileStep(bool writing, int result, int total, bool nonblocking, bool hasTask) =>
        fk_file_sendfile_step(writing ? 1 : 0, result, total, nonblocking ? 1 : 0, hasTask ? 1 : 0);
    internal static int PartialResult(int total, int result) => fk_file_partial_result(total, result);
    internal int Flags { get => fk_file_flags(this); set => fk_file_set_flags(this, value); }
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_file_new();
    [DllImport(Lib)] private static extern void fk_file_drop(nint state);
    [DllImport(Lib)] private static extern int fk_file_refs(NativeFileState state);
    [DllImport(Lib)] private static extern int fk_file_get(NativeFileState state);
    [DllImport(Lib)] private static extern int fk_file_try_get(NativeFileState state);
    [DllImport(Lib)] private static extern int fk_file_close(NativeFileState state);
    [DllImport(Lib)] private static extern int fk_file_position_begin(NativeFileState state);
    [DllImport(Lib)] private static extern void fk_file_position_end(NativeFileState state);
    [DllImport(Lib)] private static extern long fk_file_position(NativeFileState state);
    [DllImport(Lib)] private static extern void fk_file_set_position(NativeFileState state, long value);
    [DllImport(Lib)] private static extern long fk_file_seek(NativeFileState state, long offset, int whence, ulong size, int nonseekable);
    [DllImport(Lib)] private static extern long fk_file_io_offset(NativeFileState state, long offset, int shared, int append, long size);
    [DllImport(Lib)] private static extern int fk_file_iov_count(int count);
    [DllImport(Lib)] private static extern int fk_file_rwf_flags(uint flags);
    [DllImport(Lib)] private static extern int fk_file_positioned_io(NativeFileState state, long offset, int allowCurrent, int nonseekable);
    [DllImport(Lib)] private static extern unsafe int fk_file_iovec(ulong length, int wordSize, uint total, ulong address, ulong limit, int validate, uint* count);
    [DllImport(Lib)] private static extern int fk_file_copy_access(int inputPath, int outputPath, uint inputFlags, uint outputFlags);
    [DllImport(Lib)] private static extern int fk_file_copy_offsets(long input, long output, uint length, int sameInode);
    [DllImport(Lib)] private static extern int fk_file_copy_read(int result, int total, int changed);
    [DllImport(Lib)] private static extern int fk_file_copy_write(int result, int total);
    [DllImport(Lib)] private static extern int fk_file_vmsplice_validate(uint count, uint flags);
    [DllImport(Lib)] private static extern int fk_file_vmsplice_step(int writing, int result, int total, int nonblock);
    [DllImport(Lib)] private static extern int fk_file_sendfile_step(int writing, int result, int total, int nonblocking, int hasTask);
    [DllImport(Lib)] private static extern int fk_file_partial_result(int total, int result);
    [DllImport(Lib)] private static extern int fk_file_flags(NativeFileState state);
    [DllImport(Lib)] private static extern void fk_file_set_flags(NativeFileState state, int value);
}
