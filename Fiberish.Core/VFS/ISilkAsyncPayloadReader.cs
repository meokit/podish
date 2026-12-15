using Fiberish.Core;

namespace Fiberish.VFS;

/// <summary>Optional scheduler-aware access to external SilkFS payloads.
/// Reads at most one page into caller-owned managed memory and returns a byte
/// count or negative errno. The caller owns cache publication on resume.</summary>
public interface ISilkAsyncPayloadReader
{
    ValueTask<int> ReadAsync(FiberTask task, long ino, long offset, Memory<byte> destination);
}

// Only stores with a direct, inode-addressed queue can issue lane grants.
internal interface ISilkQueuedPayloadReader : ISilkAsyncPayloadReader
{
    HostIoQueue ReadQueue { get; }
}

/// <summary>Ordered, scheduler-aware operations for one external payload store.
/// Writes return the transferred prefix, other mutations return zero or a negative errno.</summary>
public interface ISilkAsyncPayloadStore : ISilkAsyncPayloadReader
{
    ValueTask<int> OpenAsync(FiberTask task, long ino, FileMode mode);
    ValueTask<int> WriteAsync(FiberTask task, long ino, long offset, ReadOnlyMemory<byte> source);
    ValueTask<int> TruncateAsync(FiberTask task, long ino, long length);
    ValueTask<int> FlushAsync(FiberTask task, long ino);
    ValueTask<int> RemoveAsync(FiberTask task, long ino);
    ValueTask<int> CloseAsync(FiberTask task, long ino);
}
