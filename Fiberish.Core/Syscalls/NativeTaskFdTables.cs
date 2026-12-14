#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Syscalls;

internal sealed class NativeTaskFdTables : SafeHandleZeroOrMinusOneIsInvalid
{
    internal readonly Lock Gate = new();
    private readonly List<(FiberTask Task, SyscallManager.SharedFdTable Table)?> _roots = [];
    internal NativeTaskFdTables() : base(true) => SetHandle(fk_fd_tasks_new());
    protected override bool ReleaseHandle() { fk_fd_tasks_drop(handle); return true; }
    private static nint Key(FiberTask task) => task.NativeState.DangerousGetHandle();
    internal int Lookup(FiberTask task) => fk_fd_tasks_lookup(this, Key(task));
    internal bool TryGetValue(FiberTask task, out SyscallManager.SharedFdTable table)
    {
        lock (Gate)
        {
            var slot = Lookup(task);
            if (slot >= 0) { table = At(slot).Table; return true; }
            table = null!;
            return false;
        }
    }
    internal unsafe SyscallManager.SharedFdTable[] Values
    {
        get
        {
            lock (Gate)
            {
                var slots = new nuint[(int)fk_fd_tasks_snapshot(this, null, 0)];
                fixed (nuint* ptr = slots) fk_fd_tasks_snapshot(this, ptr, (nuint)slots.Length);
                var values = new SyscallManager.SharedFdTable[slots.Length];
                for (var i = 0; i < values.Length; i++) values[i] = At(checked((int)slots[i])).Table;
                return values;
            }
        }
    }
    internal int Choose() => fk_fd_tasks_choose(this);
    internal int First() => fk_fd_tasks_first(this);
    internal bool TakeInitial() => fk_fd_tasks_take_initial(this) != 0;
    internal (FiberTask Task, SyscallManager.SharedFdTable Table) At(int slot) => _roots[slot]!.Value;
    internal void Insert(FiberTask task, SyscallManager.SharedFdTable table, bool bootstrap)
    {
        _roots.EnsureCapacity(_roots.Count + 1);
        var slot = fk_fd_tasks_insert(this, Key(task), table.Identity, bootstrap ? 1 : 0);
        if (slot < 0) throw new InvalidOperationException("Invalid task file table registration.");
        if (slot == _roots.Count) _roots.Add((task, table));
        else _roots[slot] = (task, table);
    }
    internal void Replace(FiberTask task, SyscallManager.SharedFdTable table)
    {
        var slot = fk_fd_tasks_replace(this, Key(task), table.Identity);
        if (slot < 0) throw new InvalidOperationException("Missing task file table.");
        _roots[slot] = (task, table);
    }
    internal SyscallManager.SharedFdTable? Remove(FiberTask task)
    {
        var slot = fk_fd_tasks_remove(this, Key(task));
        if (slot < 0) return null;
        var table = At(slot).Table;
        _roots[slot] = null;
        return table;
    }
    internal unsafe bool Checkpoint(IReadOnlyList<FiberTask> tasks, SyscallManager.SharedFdTable current)
    {
        var ids = new nint[tasks.Count];
        for (var i = 0; i < ids.Length; i++) ids[i] = Key(tasks[i]);
        fixed (nint* ptr = ids)
            return fk_fd_tasks_checkpoint(this, ptr, (nuint)ids.Length, current.Identity, current.CheckpointReferenceCount) != 0;
    }
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_fd_tasks_new();
    [DllImport(Lib)] private static extern void fk_fd_tasks_drop(nint state);
    [DllImport(Lib)] private static extern int fk_fd_tasks_lookup(NativeTaskFdTables state, nint task);
    [DllImport(Lib)] private static extern int fk_fd_tasks_choose(NativeTaskFdTables state);
    [DllImport(Lib)] private static extern int fk_fd_tasks_insert(NativeTaskFdTables state, nint task, nint table, int bootstrap);
    [DllImport(Lib)] private static extern int fk_fd_tasks_replace(NativeTaskFdTables state, nint task, nint table);
    [DllImport(Lib)] private static extern int fk_fd_tasks_remove(NativeTaskFdTables state, nint task);
    [DllImport(Lib)] private static extern int fk_fd_tasks_first(NativeTaskFdTables state);
    [DllImport(Lib)] private static extern unsafe nuint fk_fd_tasks_snapshot(NativeTaskFdTables state, nuint* output, nuint capacity);
    [DllImport(Lib)] private static extern int fk_fd_tasks_take_initial(NativeTaskFdTables state);
    [DllImport(Lib)] private static extern unsafe int fk_fd_tasks_checkpoint(NativeTaskFdTables state, nint* tasks, nuint count, nint current, int refs);
}
#endif
