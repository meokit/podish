#if FIBER_AARCH64_SMP && !FIBER_NATIVE_KERNEL
using Fiberish.Core;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    // Called only on the scheduler thread. A missing registration must fall
    // back to the owner, never recreate a task's table or use another task's.
    internal SharedFdTable? BorrowBrowserFdTable(FiberTask task)
    {
        if (IsClosed || task.Exited || task.Status == FiberTaskStatus.Terminated ||
            !_taskFdTables.TryGetValue(task, out var table))
            return null;
        table.AcquireBrowserBorrow();
        return table;
    }

    internal sealed partial class SharedFdTable
    {
        // The owner holds the gate through the synchronous worker join. Each
        // CLONE_FILES lane borrows independently on that same (reentrant)
        // thread. Pin the raw handle without changing guest reference counts.
        internal void AcquireBrowserBorrow()
        {
            _gate.Enter();
            var acquired = false;
            try { _table.DangerousAddRef(ref acquired); }
            finally { if (!acquired) _gate.Exit(); }
        }

        internal void ReleaseBrowserBorrow()
        {
            try { _table.DangerousRelease(); }
            finally { _gate.Exit(); }
        }
    }
}
#endif
