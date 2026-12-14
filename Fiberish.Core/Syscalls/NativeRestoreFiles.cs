#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.VFS;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Syscalls;

internal sealed class NativeRestoreFiles : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeRestoreFiles() : base(true) => SetHandle(fk_restore_files_new());
    internal int Root(int id, int next, out int index)
    {
        var result = fk_restore_root(this, id, (nuint)next, out var slot);
        index = checked((int)slot);
        return result;
    }
    internal void CancelRoot(int id) => fk_restore_root_cancel(this, id);
    internal bool Binding(int id, int root, uint index) => fk_restore_binding(this, id, root, index) != 0;
    internal bool Page(int id, ref nint ptr, bool insert) => fk_restore_page(this, id, ref ptr, insert ? 1 : 0) != 0;
    internal static bool ValidPageData(int id, int count, int length) => fk_restore_page_data(id, (nuint)count, length) != 0;
    internal bool Opened(int id, ref nuint slot, int action) => fk_restore_opened(this, id, ref slot, action) != 0;
    internal void EpollNode(int id) => fk_restore_epoll_node(this, id);
    internal void EpollEdge(int parent, int child) => fk_restore_epoll_edge(this, parent, child);
    internal List<int> EpollOrder(int count)
    {
        var order = new int[count];
        if (fk_restore_epoll_order(this, order, (nuint)count) < 0) throw new InvalidDataException("Cyclic epoll checkpoint graph.");
        return [.. order];
    }
    internal bool Description(int id) => fk_restore_description(this, id) != 0;
    internal bool Slot(int number, int description, int index, bool requireDescription) =>
        fk_restore_slot(this, number, description, (nuint)index, requireDescription ? 1 : 0) != 0;
    internal bool AllDescriptionsUsed => fk_restore_descriptions_used(this) != 0;
    internal IEnumerable<FileDescriptorSnapshot> Ordered(IReadOnlyList<FileDescriptorSnapshot> slots)
    {
        var order = new nuint[slots.Count];
        var count = checked((int)fk_restore_slot_order(this, order, (nuint)order.Length));
        for (var i = 0; i < count; i++) yield return slots[checked((int)order[i])];
    }
    protected override bool ReleaseHandle() { fk_restore_files_drop(handle); return true; }
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_restore_files_new();
    [DllImport(Lib)] private static extern void fk_restore_files_drop(nint plan);
    [DllImport(Lib)] private static extern int fk_restore_root(NativeRestoreFiles plan, int id, nuint next, out nuint slot);
    [DllImport(Lib)] private static extern void fk_restore_root_cancel(NativeRestoreFiles plan, int id);
    [DllImport(Lib)] private static extern int fk_restore_binding(NativeRestoreFiles plan, int id, int root, uint index);
    [DllImport(Lib)] private static extern int fk_restore_page(NativeRestoreFiles plan, int id, ref nint ptr, int insert);
    [DllImport(Lib)] private static extern int fk_restore_page_data(int id, nuint count, int length);
    [DllImport(Lib)] private static extern int fk_restore_opened(NativeRestoreFiles plan, int id, ref nuint slot, int action);
    [DllImport(Lib)] private static extern void fk_restore_epoll_node(NativeRestoreFiles plan, int id);
    [DllImport(Lib)] private static extern void fk_restore_epoll_edge(NativeRestoreFiles plan, int parent, int child);
    [DllImport(Lib)] private static extern int fk_restore_epoll_order(NativeRestoreFiles plan, [Out] int[] order, nuint count);
    [DllImport(Lib)] private static extern int fk_restore_description(NativeRestoreFiles plan, int id);
    [DllImport(Lib)] private static extern int fk_restore_slot(NativeRestoreFiles plan, int number, int description, nuint index, int requireDescription);
    [DllImport(Lib)] private static extern int fk_restore_descriptions_used(NativeRestoreFiles plan);
    [DllImport(Lib)] private static extern nuint fk_restore_slot_order(NativeRestoreFiles plan, [Out] nuint[] slots, nuint count);
}
// The Rust index owns membership; these slots retain the managed file roots.
internal sealed class NativeRestoreFileObjects : IEnumerable<KeyValuePair<int, LinuxFile>>
{
    private readonly NativeRestoreFiles _plan;
    private readonly List<KeyValuePair<int, LinuxFile>> _slots = [];
    internal NativeRestoreFileObjects(NativeRestoreFiles plan) => _plan = plan;
    internal LinuxFile this[int id] => TryGetValue(id, out var file) ? file :
        throw new KeyNotFoundException($"Missing restored file description {id}.");
    internal bool TryGetValue(int id, out LinuxFile file)
    {
        nuint slot = 0;
        if (_plan.Opened(id, ref slot, 0)) { file = _slots[checked((int)slot)].Value; return true; }
        file = null!; return false;
    }
    internal bool ContainsKey(int id) => TryGetValue(id, out _);
    internal void Add(int id, LinuxFile file)
    {
        _slots.EnsureCapacity(checked(_slots.Count + 1));
        nuint slot = (nuint)_slots.Count;
        if (!_plan.Opened(id, ref slot, 1)) throw new ArgumentException("Duplicate file description.");
        _slots.Add(new KeyValuePair<int, LinuxFile>(id, file));
    }
    internal IEnumerable<LinuxFile> Values => _slots.Select(pair => pair.Value);
    internal void Clear() { nuint slot = 0; _plan.Opened(0, ref slot, 2); _slots.Clear(); }
    public IEnumerator<KeyValuePair<int, LinuxFile>> GetEnumerator() => _slots.GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

#endif
