using Fiberish.Core;

namespace Fiberish.VFS;

/// <summary>Optional scheduler-aware access to external SilkFS payloads.
/// Reads at most one page into caller-owned managed memory and returns a byte
/// count or negative errno. The caller owns cache publication on resume.</summary>
public interface ISilkAsyncPayloadReader
{
    ValueTask<int> ReadAsync(FiberTask task, long ino, long offset, Memory<byte> destination);
}
