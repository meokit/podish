#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.VFS;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Syscalls;

internal sealed class NativeRestoreFiles : SafeHandleZeroOrMinusOneIsInvalid
{
    internal static bool TableHeader(int version, long descriptions, long slots) => fk_restore_table_header(version, descriptions, slots) != 0;
    internal static bool DescriptionFields(int id, bool path, bool kind, long position, uint flags) =>
        fk_restore_description_fields(id, path ? 1 : 0, kind ? 1 : 0, position, flags) != 0;
    internal static bool GhostBudget(int id, long length, long total) => fk_restore_ghost_budget(id, length, total) != 0;
    internal static bool PrivateSize(long length) => fk_restore_private_size(length) != 0;
    [DllImport(Lib)] private static extern int fk_restore_table_header(int version, long descriptions, long slots);
    [DllImport(Lib)] private static extern int fk_restore_description_fields(int id, int path, int kind, long position, uint flags);
    [DllImport(Lib)] private static extern int fk_restore_ghost_budget(int id, long length, long total);
    [DllImport(Lib)] private static extern int fk_restore_private_size(long length);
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
    internal bool FutexBegin(int groups) => fk_restore_futex_begin(this, groups) != 0;
    internal bool FutexGroup(int index, int count) => fk_restore_futex_group(this, (nuint)index, count) != 0;
    internal bool FutexItem(int group, int description, Inode inode) =>
        fk_restore_futex_item(this, (nuint)group, description, NativeCaptureIds<Inode>.IdentityOf(inode)) != 0;
    internal bool FutexCovered(int description) => fk_restore_futex_covered(this, description) != 0;
    internal bool Slot(int number, int description, int index, bool requireDescription) =>
        fk_restore_slot(this, number, description, (nuint)index, requireDescription ? 1 : 0) != 0;
    internal bool AllDescriptionsUsed => fk_restore_descriptions_used(this) != 0;
    internal IEnumerable<FileDescriptorSnapshot> Ordered(IReadOnlyList<FileDescriptorSnapshot> slots)
    {
        var order = new nuint[slots.Count];
        var count = checked((int)fk_restore_slot_order(this, order, (nuint)order.Length));
        for (var i = 0; i < count; i++) yield return slots[checked((int)order[i])];
    }
    [DllImport(Lib)] private static extern int fk_restore_anon_begin(NativeRestoreFiles plan, int count, int descriptions);
    [DllImport(Lib)] private static extern int fk_restore_anon_fd(NativeRestoreFiles plan, int anonymous, int hasId,
        int id, int flags, int foreign);
    [DllImport(Lib)] private static extern int fk_restore_anon_object(NativeRestoreFiles plan, int kind, long bytes,
        int readers, int writers, long limit);

    internal void ValidateAnonymous(FileGraphSnapshot snapshot, bool capturing)
    {
        if (fk_restore_anon_begin(this, snapshot.AnonymousFiles?.Count ?? -1, snapshot.Descriptions.Count) == 0)
            throw new InvalidDataException("Invalid anonymous checkpoint table.");
        foreach (var entry in snapshot.Descriptions)
        {
            if (entry == null) throw new InvalidDataException("Missing file graph description.");
            var foreign = entry.GuestPath != "" || entry.PrivateData != null ||
                          entry.Hostfs != null || entry.GhostId.HasValue;
            if (fk_restore_anon_fd(this, entry.Kind == FileGraphCaptureContext.AnonymousKind ? 1 : 0,
                    entry.AnonymousId.HasValue ? 1 : 0, entry.AnonymousId.GetValueOrDefault(),
                    (int)entry.Flags, foreign ? 1 : 0) == 0)
                throw new InvalidDataException("Invalid anonymous file description.");
        }
        foreach (var state in snapshot.AnonymousFiles!)
        {
            if (state == null) throw new InvalidDataException("Missing anonymous checkpoint object.");
            state.Validate();
            var result = state.Shmem != null
                ? fk_restore_anon_object(this, 1, state.ShmemBytes(), 0, 0, FileGraphCaptureContext.MaximumMemfdPageBytes)
                : state.Pipe is { } pipe
                    ? fk_restore_anon_object(this, 2, pipe.Capacity, pipe.Readers, pipe.Writers, FileGraphCaptureContext.MaximumAnonymousPipeBytes)
                    : fk_restore_anon_object(this, 0, 0, 0, 0, 0);
            if (result < 0)
            {
                const string message = "The file graph does not include every open pipe endpoint.";
                if (capturing) throw new NotSupportedException(message);
                throw new InvalidDataException(message);
            }
            if (result == 0) throw new InvalidDataException("Invalid anonymous checkpoint references or capacity.");
        }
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
    [DllImport(Lib)] private static extern int fk_restore_futex_begin(NativeRestoreFiles plan, int groups);
    [DllImport(Lib)] private static extern int fk_restore_futex_group(NativeRestoreFiles plan, nuint index, int count);
    [DllImport(Lib)] private static extern int fk_restore_futex_item(NativeRestoreFiles plan, nuint group, int description, ulong inode);
    [DllImport(Lib)] private static extern int fk_restore_futex_covered(NativeRestoreFiles plan, int description);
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
