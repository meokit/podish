using Fiberish.Core;

namespace Fiberish.VFS;

/// <summary>Opt-in asynchronous ioctl; ordinary inodes retain the synchronous fast path.</summary>
public interface IAsyncIoctl
{
    ValueTask<int> IoctlAsync(LinuxFile file, FiberTask task, uint request, ulong arg);
}
