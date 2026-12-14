#if FIBER_NATIVE_KERNEL
using System.Collections;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

// Host roots retain managed dentries; native state owns membership and order.
internal sealed class NativeInodeAliases : IReadOnlyList<Dentry>
{
    private readonly Handle _aliases = new(fk_inode_aliases_new());
    private readonly Dictionary<long, Dentry> _roots = [];
    public int Count { get { lock (_roots) return checked((int)fk_inode_aliases_count(_aliases)); } }
    public Dentry this[int index]
    {
        get
        {
            lock (_roots)
            {
                if (index < 0) throw new ArgumentOutOfRangeException(nameof(index));
                var id = fk_inode_aliases_at(_aliases, (nuint)index);
                if (id == 0) throw new ArgumentOutOfRangeException(nameof(index));
                return _roots[id];
            }
        }
    }
    internal bool Contains(Dentry dentry) { lock (_roots) return fk_inode_aliases_contains(_aliases, dentry.Id) != 0; }
    internal void Add(Dentry dentry)
    {
        lock (_roots)
        {
            _roots[dentry.Id] = dentry;
            fk_inode_aliases_add(_aliases, dentry.Id);
        }
    }
    internal bool Remove(Dentry dentry)
    {
        lock (_roots)
        {
            if (fk_inode_aliases_remove(_aliases, dentry.Id) == 0) return false;
            if (fk_inode_aliases_contains(_aliases, dentry.Id) == 0) _roots.Remove(dentry.Id);
            return true;
        }
    }
    private unsafe long[] SnapshotIds()
    {
        var ids = new long[checked((int)fk_inode_aliases_count(_aliases))];
        fixed (long* ptr = ids) fk_inode_aliases_snapshot(_aliases, ptr, (nuint)ids.Length);
        return ids;
    }
    private Dentry[] Snapshot()
    {
        lock (_roots) return SnapshotIds().Select(id => _roots[id]).ToArray();
    }
    public IEnumerator<Dentry> GetEnumerator() => ((IEnumerable<Dentry>)Snapshot()).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    private sealed class Handle : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal Handle(nint ptr) : base(true) => SetHandle(ptr);
        protected override bool ReleaseHandle() { fk_inode_aliases_drop(handle); return true; }
    }
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_inode_aliases_new();
    [DllImport(Lib)] private static extern void fk_inode_aliases_drop(nint aliases);
    [DllImport(Lib)] private static extern nuint fk_inode_aliases_count(Handle aliases);
    [DllImport(Lib)] private static extern int fk_inode_aliases_contains(Handle aliases, long id);
    [DllImport(Lib)] private static extern long fk_inode_aliases_at(Handle aliases, nuint index);
    [DllImport(Lib)] private static extern void fk_inode_aliases_add(Handle aliases, long id);
    [DllImport(Lib)] private static extern int fk_inode_aliases_remove(Handle aliases, long id);
    [DllImport(Lib)] private static extern unsafe nuint fk_inode_aliases_snapshot(Handle aliases, long* output, nuint capacity);
}
#endif
