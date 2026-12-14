#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

// Access is serialized by MountNamespace's gate. Rust owns topology and order;
// this table only roots driver objects while they are registered.
internal sealed class NativeMountIndex
{
    private readonly Handle _index = new(fk_mount_new());
    private readonly Dictionary<ulong, Mount> _roots = [];

    internal int Refs => fk_mount_refs(_index);
    internal int Ref(int delta) => fk_mount_ref(_index, delta);
    internal long Root { get => (long)fk_mount_root(_index); set => fk_mount_set_root(_index, (ulong)value); }
    internal long Event => fk_mount_event(_index);
    internal void Notify() => fk_mount_notify(_index);
    internal int Count => checked((int)fk_mount_count(_index));
    internal bool Contains(Mount mount) => fk_mount_contains(_index, (ulong)mount.Id) != 0;
    internal Mount? Find(Mount? parent, Dentry dentry)
    {
        var mountId = fk_mount_lookup(_index, (ulong)(parent?.Id ?? 0), checked((ulong)dentry.Id));
        return mountId == 0 ? null : _roots[mountId];
    }
    internal int PrepareRegister(Mount mount, Mount? parent, Dentry point) =>
        fk_mount_register_prepare(_index, (ulong)mount.Id, (ulong)(parent?.Id ?? 0), checked((ulong)point.Id),
            mount.IsAttached ? 1 : 0, (ulong)(mount.Parent?.Id ?? 0), (ulong)(mount.MountPoint?.Id ?? 0));
    internal void Add(Mount mount, Mount? parent, Dentry point)
    {
        var id = (ulong)mount.Id;
        var pointId = checked((ulong)point.Id);
        _roots.EnsureCapacity(checked(_roots.Count + 1));
        if (fk_mount_register_commit(_index, id, (ulong)(parent?.Id ?? 0), pointId) == 0)
            throw new InvalidOperationException("Mount location or mount instance is already registered");
        _roots.Add(id, mount);
    }
    internal void Remove(Mount mount)
    {
        var id = (ulong)mount.Id;
        if (fk_mount_unregister_commit(_index, id) != 0) _roots.Remove(id);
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
    [DllImport(Lib)] private static extern int fk_mount_refs(Handle index);
    [DllImport(Lib)] private static extern int fk_mount_ref(Handle index, int delta);
    [DllImport(Lib)] private static extern ulong fk_mount_root(Handle index);
    [DllImport(Lib)] private static extern void fk_mount_set_root(Handle index, ulong root);
    [DllImport(Lib)] private static extern long fk_mount_event(Handle index);
    [DllImport(Lib)] private static extern void fk_mount_notify(Handle index);
    [DllImport(Lib)] private static extern int fk_mount_contains(Handle index, ulong id);
    [DllImport(Lib)] private static extern ulong fk_mount_lookup(Handle index, ulong parent, ulong dentry);
    [DllImport(Lib)] private static extern int fk_mount_register_prepare(Handle index, ulong id, ulong parent, ulong dentry, int attached, ulong attachedParent, ulong attachedDentry);
    [DllImport(Lib)] private static extern int fk_mount_register_commit(Handle index, ulong id, ulong parent, ulong dentry);
    [DllImport(Lib)] private static extern int fk_mount_unregister_commit(Handle index, ulong id);
    [DllImport(Lib)] private static extern nuint fk_mount_count(Handle index);
    [DllImport(Lib)] private static extern unsafe nuint fk_mount_snapshot(Handle index, ulong* output, nuint capacity);
}
#endif
