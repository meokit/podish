using Fiberish.Native;

namespace Fiberish.VFS;

// A detached treescope for tmpfs trees containing explicitly recognized virtual
// devices. This never mutates the runtime's existing /dev or its open files.
public sealed class MixedTmpfsCheckpoint
{
    public TmpfsCheckpoint Tree { get; set; } = new();
    public List<MixedTmpfsDevice> Devices { get; set; } = [];
    public List<MixedTmpfsDeviceEntry> Entries { get; set; } = [];

    public static MixedTmpfsCheckpoint Capture(TmpfsSuperBlock sb, Func<Inode, string?> identifyDevice)
    {
        ArgumentNullException.ThrowIfNull(identifyDevice);
        var result = new MixedTmpfsCheckpoint();
        var ids = new Dictionary<Inode, int>(ReferenceEqualityComparer.Instance);
        result.Tree = TmpfsCheckpoint.CaptureMixed(sb, (parent, name, inode) =>
        {
            if (!ReferenceEquals(inode.SuperBlock, sb)) throw new NotSupportedException("Foreign tmpfs device.");
            if (!ids.TryGetValue(inode, out int id))
            {
                var kind = identifyDevice(inode);
                if (string.IsNullOrEmpty(kind)) throw new NotSupportedException("Unregistered tmpfs device.");
                if (inode.Type != InodeType.CharDev || HasDeviceXattrs(inode) ||
                    (inode.HasExplicitLinkCount && inode.LinkCount <= 0))
                    throw new NotSupportedException("Unsupported tmpfs device state.");
                id = ids.Count + 1; ids.Add(inode, id);
                result.Devices.Add(new MixedTmpfsDevice { Id = id, Kind = kind, Ino = inode.Ino, Mode = inode.Mode,
                    Uid = inode.Uid, Gid = inode.Gid, Rdev = inode.Rdev, Size = inode.Size,
                    ATime = inode.ATime, MTime = inode.MTime, CTime = inode.CTime,
                    HasExplicitLinkCount = inode.HasExplicitLinkCount, LinkCount = inode.LinkCount });
            }
            result.Entries.Add(new MixedTmpfsDeviceEntry { ParentId = parent.Ino, DeviceId = id, Name = name.Bytes.ToArray() });
        });
        foreach (var record in result.Devices)
            if (record.HasExplicitLinkCount && result.Entries.Count(e => e.DeviceId == record.Id) != record.LinkCount)
                throw new NotSupportedException("Tmpfs device has links outside the captured tree.");
        return result;
    }

    public MixedTmpfsCheckpointRestore Restore(FileSystemType type, DeviceNumberManager devices,
        Fiberish.Memory.MemoryRuntimeContext? memory, Func<string, SuperBlock, Inode?> createDevice)
    {
        ArgumentNullException.ThrowIfNull(createDevice);
        if (Tree == null || Devices == null || Entries == null || Devices.Count > 65536 || Entries.Count > 100000 ||
            Devices.Any(d => d == null || d.Id <= 0 || string.IsNullOrEmpty(d.Kind) || d.Mode < 0 || (d.Mode & ~0xfff) != 0 ||
                (d.HasExplicitLinkCount && d.LinkCount <= 0)) || Devices.Select(d => d.Id).Distinct().Count() != Devices.Count)
            throw new InvalidDataException("Invalid mixed tmpfs checkpoint.");
        var referenced = Entries.Where(e => e != null).Select(e => e.DeviceId).ToHashSet();
        if (referenced.Count != Devices.Count || Devices.Any(d => !referenced.Contains(d.Id) ||
            (d.HasExplicitLinkCount && Entries.Count(e => e?.DeviceId == d.Id) != d.LinkCount)))
            throw new InvalidDataException("Unreferenced tmpfs device.");
        var tree = Tree.Restore(type, devices, memory);
        var created = new Dictionary<int, Inode>();
        try
        {
            foreach (var record in Devices)
            {
                var inode = createDevice(record.Kind, tree.SuperBlock) ?? throw new InvalidDataException("Unknown tmpfs device kind.");
                if (!ReferenceEquals(inode.SuperBlock, tree.SuperBlock) || inode.Type != InodeType.CharDev || inode.Rdev != record.Rdev ||
                    inode.Size != record.Size || HasDeviceXattrs(inode) || created.Values.Any(x => ReferenceEquals(x, inode)))
                    throw new InvalidDataException("Incompatible tmpfs device factory.");
                inode.Ino = record.Ino; inode.Mode = record.Mode; inode.Uid = record.Uid; inode.Gid = record.Gid;
                inode.ATime = record.ATime; inode.MTime = record.MTime; inode.CTime = record.CTime;
                if (record.HasExplicitLinkCount) inode.SetInitialLinkCount(record.LinkCount, "MixedTmpfsCheckpoint.restore");
                else if (inode.HasExplicitLinkCount) throw new InvalidDataException("Incompatible tmpfs device link state.");
                created.Add(record.Id, inode);
            }
            foreach (var entry in Entries)
            {
                if (entry?.Name == null || entry.Name.Length is 0 or > 255 || entry.Name.AsSpan().IndexOf((byte)0) >= 0 ||
                    entry.Name.AsSpan().IndexOf((byte)'/') >= 0 || FsName.FromBytes(entry.Name).IsDotOrDotDot ||
                    !tree.Inodes.TryGetValue(entry.ParentId, out var parent) || parent.Type != InodeType.Directory ||
                    !created.TryGetValue(entry.DeviceId, out var inode) || parent.Lookup(entry.Name) != null || parent.Dentries.Count != 1)
                    throw new InvalidDataException("Invalid tmpfs device entry.");
                var name = FsName.FromBytes(entry.Name);
                var dentry = new Dentry(name, inode, parent.Dentries[0], tree.SuperBlock);
                parent.RegisterChild(parent.Dentries[0], name, dentry);
            }
            return new MixedTmpfsCheckpointRestore(tree, created);
        }
        catch { tree.SuperBlock.Put(); tree.Dispose(); throw; }
    }

    private static bool HasDeviceXattrs(Inode inode)
    {
        int length = inode.ListXAttr(Span<byte>.Empty);
        return length != 0 && length != -(int)Errno.EOPNOTSUPP;
    }

    // Only these exact runtime types are known to have no per-inode mutable
    // device state. TTY, Binder, PTY, FUSE, graphics and custom devices require
    // explicit codecs and are intentionally excluded.
    public static string? IdentifyStatelessDevice(Inode inode) => inode.GetType() == typeof(NullInode) ? "null" :
        inode.GetType() == typeof(ZeroInode) ? "zero" : inode.GetType() == typeof(RandomInode) && inode.Rdev == 0x0108 ? "random" :
        inode.GetType() == typeof(RandomInode) && inode.Rdev == 0x0109 ? "urandom" : null;
    public static Inode? CreateStatelessDevice(string kind, SuperBlock sb) => kind switch
    {
        "null" => new NullInode(sb) { Rdev = 0x0103 },
        "zero" => new ZeroInode(sb) { Rdev = 0x0105 },
        "random" => new RandomInode(sb) { Rdev = 0x0108 },
        "urandom" => new RandomInode(sb) { Rdev = 0x0109 },
        _ => null
    };
}

public sealed class MixedTmpfsDevice
{
    public int Id { get; set; } public string Kind { get; set; } = ""; public ulong Ino { get; set; }
    public int Mode { get; set; } public int Uid { get; set; } public int Gid { get; set; } public uint Rdev { get; set; }
    public ulong Size { get; set; } public DateTime ATime { get; set; } public DateTime MTime { get; set; } public DateTime CTime { get; set; }
    public bool HasExplicitLinkCount { get; set; } public int LinkCount { get; set; }
}
public sealed class MixedTmpfsDeviceEntry { public ulong ParentId { get; set; } public int DeviceId { get; set; } public byte[] Name { get; set; } = []; }
public sealed class MixedTmpfsCheckpointRestore(TmpfsCheckpointRestore tree, Dictionary<int, Inode> devices) : IDisposable
{
    public TmpfsCheckpointRestore Tree { get; } = tree;
    public IReadOnlyDictionary<int, Inode> Devices { get; } = devices;
    public void Dispose() => Tree.Dispose();
}
