#if FIBER_NATIVE_KERNEL
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.SilkFS;

namespace Fiberish.VFS;

// One queue per volume. The scheduler owns the tickets. Workers receive only
// an inode number, operation parameters and their private transfer buffer.
internal sealed class NativeSilkPayloadReader : ISilkAsyncPayloadStore, IDisposable
{
    private readonly NativeHostIoTransport _transport;
    private readonly HostIoQueue _queue;

    internal NativeSilkPayloadReader(NativeSilkPayloadStore store)
    {
        _transport = new NativeHostIoTransport((request, bytes) => Execute(store, request, bytes));
        _queue = new HostIoQueue(_transport);
    }

    public ValueTask<int> ReadAsync(FiberTask task, long ino, long offset, Memory<byte> destination) =>
        _queue.ReadAsync(task, ino, offset, destination);

    public ValueTask<int> OpenAsync(FiberTask task, long ino, FileMode mode) =>
        _queue.ExecuteAsync(task, HostIoOperation.Open, ino, (int)mode, default, default);

    public ValueTask<int> WriteAsync(FiberTask task, long ino, long offset, ReadOnlyMemory<byte> source) =>
        _queue.ExecuteAsync(task, HostIoOperation.Write, ino, offset, source, default);

    public ValueTask<int> TruncateAsync(FiberTask task, long ino, long length) =>
        _queue.ExecuteAsync(task, HostIoOperation.Truncate, ino, length, default, default);

    public ValueTask<int> FlushAsync(FiberTask task, long ino) =>
        _queue.ExecuteAsync(task, HostIoOperation.Flush, ino, 0, default, default);

    public ValueTask<int> RemoveAsync(FiberTask task, long ino) =>
        _queue.ExecuteAsync(task, HostIoOperation.Remove, ino, 0, default, default);

    public ValueTask<int> CloseAsync(FiberTask task, long ino) =>
        _queue.ExecuteAsync(task, HostIoOperation.Close, ino, 0, default, default);

    public void Dispose()
    {
        _queue.Dispose();
        _transport.Dispose();
        _transport.Drain();
    }

    private static int Execute(NativeSilkPayloadStore store, NativeIoQueue.Submission request, byte[] bytes)
    {
        var ino = request.Ino;
        var op = (HostIoOperation)request.Op;
        try
        {
            // The payload path is the volume's stable inode identity, even
            // after guest unlink. Each host handle lives for one operation.
            switch (op)
            {
                case HostIoOperation.Close:
                    return 0; // Per-inode barrier after all outstanding host handles have closed.
                case HostIoOperation.Remove:
                    store.Delete(ino);
                    return 0;
                case HostIoOperation.Open:
                    var mode = (FileMode)request.Offset;
                    using (store.Open(ino, mode, mode == FileMode.Open ? FileAccess.Read : FileAccess.Write))
                        return 0;
            }

            var access = op == HostIoOperation.Read ? FileAccess.Read : FileAccess.Write;
            using var handle = store.Open(ino, FileMode.Open, access);
            switch (op)
            {
                case HostIoOperation.Read:
                    return handle.Read(bytes, request.Offset);
                case HostIoOperation.Write:
                    // NativeSilkPayloadStore uses RandomAccess.Write, which
                    // either writes the entire buffer or throws.
                    handle.Write(bytes, request.Offset);
                    return bytes.Length;
                case HostIoOperation.Truncate:
                    handle.SetLength(request.Offset);
                    return 0;
                case HostIoOperation.Flush:
                    handle.Flush();
                    return 0;
                default:
                    return -(int)Errno.EINVAL;
            }
        }
        catch (UnauthorizedAccessException) { return -(int)Errno.EACCES; }
        catch (ArgumentException) { return -(int)Errno.EINVAL; }
        catch (Exception ex) when (ex is IOException or NotSupportedException)
        {
            // A missing backing file after metadata lookup is a storage failure.
            return -(int)Errno.EIO;
        }
    }
}
#endif
