using Microsoft.Win32.SafeHandles;

namespace Fiberish.Core;

// All calls are serialized by the scheduler owner. The handle protects
// Rust storage, never the lifetime of a host request or its destination.
internal sealed partial class NativeIoQueue : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeIoQueue() : base(true) => SetHandle(Create());

    protected override bool ReleaseHandle()
    {
        Free(handle);
        return true;
    }
}
