using Fiberish.Core;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    internal bool CheckpointSharesMountNamespace(SyscallManager other) => ReferenceEquals(_mountNamespace, other._mountNamespace);
    internal bool CheckpointSharesFsState(SyscallManager other) => ReferenceEquals(_sharedFsState, other._sharedFsState);

    // Do not materialize a table here: capture must not alter the running graph.
    internal bool CheckpointTasksShareFileTable(IReadOnlyList<FiberTask> tasks)
    {
        if (tasks.Count == 0) return false;
        if (!_taskFdTables.TryGetValue(tasks[0], out var first)) return false;
        return first.CheckpointReferenceCount == tasks.Count && ReferenceEquals(first, CurrentFdTable) &&
            tasks.All(task => _taskFdTables.TryGetValue(task, out var table) && ReferenceEquals(first, table));
    }
}
