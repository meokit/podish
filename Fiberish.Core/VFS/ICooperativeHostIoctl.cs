namespace Fiberish.VFS;

/// <summary>
/// Experimental single-owner browser ioctl whose asynchronous completion and
/// resource cleanup must survive guest task retirement. The dispatcher retains
/// the file until completion and invokes the operation on scheduler-wide
/// synchronization context. Implementations must validate and capture their
/// arguments before yielding; after yielding they must not access a retired
/// task's CPU or user addresses. A host operation must have a bounded completion
/// or confirmed cancellation contract. It is unavailable on the default pump.
/// </summary>
public interface ICooperativeHostIoctl : IAsyncIoctl;
