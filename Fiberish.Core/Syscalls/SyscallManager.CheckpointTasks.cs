using Fiberish.Core;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    internal bool CheckpointSharesMountNamespace(SyscallManager other) => ReferenceEquals(_mountNamespace, other._mountNamespace);
    internal bool CheckpointSharesFsState(SyscallManager other) => ReferenceEquals(_sharedFsState, other._sharedFsState);

    // Do not materialize a table here: capture must not alter the running graph.
    internal bool CheckpointTasksShareFileTable(IReadOnlyList<FiberTask> tasks)
    {
#if FIBER_NATIVE_KERNEL
        lock (_taskFdTables.Gate)
        {
            if (tasks.Count == 0 || _taskFdTables.Lookup(tasks[0]) < 0) return false;
            return _taskFdTables.Checkpoint(tasks, CurrentFdTable);
        }
#else
        if (tasks.Count == 0) return false;
        if (!_taskFdTables.TryGetValue(tasks[0], out var first)) return false;
        return first.CheckpointReferenceCount == tasks.Count && ReferenceEquals(first, CurrentFdTable) &&
            tasks.All(task => _taskFdTables.TryGetValue(task, out var table) && ReferenceEquals(first, table));
#endif
    }
}
