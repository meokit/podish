#if FIBER_NATIVE_KERNEL
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

// Access is serialized by MountNamespace's gate. Rust owns topology and order;
// this table only roots driver objects while they are registered.
internal sealed class NativeMountIndex
{
    private sealed class DentryId
    {
        internal readonly ulong Value = checked((ulong)Interlocked.Increment(ref _nextDentryId));
    }
    private static long _nextDentryId;
    private static readonly ConditionalWeakTable<Dentry, DentryId> DentryIds = new();
    private readonly Handle _index = new(fk_mount_new());
    private readonly Dictionary<ulong, Mount> _roots = [];

    internal int Count => checked((int)fk_mount_count(_index));
    internal bool Contains(Mount mount) => fk_mount_contains(_index, (ulong)mount.Id) != 0;
    internal Mount? Find(Mount? parent, Dentry dentry)
    {
        if (!DentryIds.TryGetValue(dentry, out var id)) return null;
        var mountId = fk_mount_lookup(_index, (ulong)(parent?.Id ?? 0), id.Value);
        return mountId == 0 ? null : _roots[mountId];
    }
    internal void Add(Mount mount, Mount? parent, Dentry point)
    {
        var id = (ulong)mount.Id;
        var pointId = DentryIds.GetValue(point, static _ => new DentryId()).Value;
        if (fk_mount_insert(_index, id, (ulong)(parent?.Id ?? 0), pointId) == 0)
            throw new InvalidOperationException("Mount location or mount instance is already registered");
        _roots.Add(id, mount);
    }
    internal void Remove(Mount mount)
    {
        var id = (ulong)mount.Id;
        if (fk_mount_remove(_index, id) != 0) _roots.Remove(id);
    }
    internal unsafe Mount[] Snapshot()
    {
        var ids = new ulong[Count];
        fixed (ulong* output = ids)
        {
            if (fk_mount_snapshot(_index, output, (nuint)ids.Length) != (nuint)ids.Length)
                throw new InvalidOperationException("Mount index changed during snapshot");
        }
        var result = new Mount[ids.Length];
        for (var i = 0; i < ids.Length; i++) result[i] = _roots[ids[i]];
        return result;
    }
    private sealed class Handle : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal Handle(nint value) : base(true) => SetHandle(value);
        protected override bool ReleaseHandle() { fk_mount_drop(handle); return true; }
    }
    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_mount_new();
    [DllImport(Lib)] private static extern void fk_mount_drop(nint index);
    [DllImport(Lib)] private static extern int fk_mount_contains(Handle index, ulong id);
    [DllImport(Lib)] private static extern ulong fk_mount_lookup(Handle index, ulong parent, ulong dentry);
    [DllImport(Lib)] private static extern int fk_mount_insert(Handle index, ulong id, ulong parent, ulong dentry);
    [DllImport(Lib)] private static extern int fk_mount_remove(Handle index, ulong id);
    [DllImport(Lib)] private static extern nuint fk_mount_count(Handle index);
    [DllImport(Lib)] private static extern unsafe nuint fk_mount_snapshot(Handle index, ulong* output, nuint capacity);
}
#endif
