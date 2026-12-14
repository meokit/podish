using Microsoft.Win32.SafeHandles;

namespace Fiberish.Core;

internal sealed partial class NativeShmem : SafeHandleZeroOrMinusOneIsInvalid
{
    // Rust inodes retain the budget independently of the mount handle.
    internal sealed class Budget : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal Budget(long limit) : base(true) => SetHandle(BudgetNew(limit));
        protected override bool ReleaseHandle()
        {
            BudgetFree(handle);
            return true;
        }
    }

    internal NativeShmem(Budget budget) : base(true) => SetHandle(Create(budget));

    protected override bool ReleaseHandle()
    {
        Free(handle);
        return true;
    }
}
