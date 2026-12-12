using System.Buffers.Binary;
using System.Net;
using System.Text;
using Fiberish.Core;
using Fiberish.Core.Net;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;

namespace Fiberish.VFS;

public class ProcFileSystem : FileSystem
{
    public ProcFileSystem(DeviceNumberManager? devManager = null, MemoryRuntimeContext? memoryContext = null)
        : base(devManager, memoryContext)
    {
        Name = "proc";
    }

    public override SuperBlock ReadSuper(FileSystemType fsType, int flags, string devName, object? data)
    {
        return new ProcSuperBlock(fsType, DevManager, MemoryContext, data as SyscallManager);
    }
}

public class ProcSuperBlock : SuperBlock, IDentryCacheDropper
{
    private ulong _nextIno = 1;

    /// <summary>Owning syscall manager, used by /proc/net views that need live guest state.</summary>
    public SyscallManager? SyscallManager { get; }

    public ProcSuperBlock(FileSystemType type, DeviceNumberManager? devManager = null,
        MemoryRuntimeContext? memoryContext = null, SyscallManager? syscallManager = null) :
        base(devManager, memoryContext ?? new MemoryRuntimeContext())
    {
        Type = type;
        SyscallManager = syscallManager;

        var rootInode = new ProcRootInode(this);
        Root = new Dentry("/", rootInode, null, this);
        Root.Parent = Root;
    }

    public long DropDentryCache()
    {
        if (Root == null) return 0;

        long dropped = 0;
        var children = Root.Children.Values.ToList();
        foreach (var child in children)
        {
            if (child.IsMounted) continue;
            dropped += VfsShrinker.DetachCachedSubtree(child);
        }

        return dropped;
    }

    public override Inode AllocInode()
    {
        throw new NotSupportedException();
    }

    public ulong AllocateIno()
    {
        lock (Lock)
        {
            return _nextIno++;
        }
    }
}

file static class ProcContext
{
    public static ProcOpenContext FromTask(FiberTask task)
    {
        return new ProcOpenContext(task.CommonKernel, task, task.Process, task.Process.Syscalls);
    }
}

internal static class ProcTaskPermission
{
    /// <summary>
    ///     Linux allows a process to change its own comm/timerslack; changing another
    ///     task requires the capability associated with that procfs attribute.
    /// </summary>
    internal static bool CanWriteTask(Process? caller, Process target, int capability) =>
        caller != null &&
        (caller.TGID == target.TGID || caller.HasEffectiveCapability(capability));
}

file sealed class ProcOpenContext
{
    public ProcOpenContext(KernelScheduler? scheduler, FiberTask? task, Process? process,
        SyscallManager? syscallManager)
    {
        Scheduler = scheduler;
        Task = task;
        Process = process;
        SyscallManager = syscallManager;
    }

    public KernelScheduler? Scheduler { get; }
    public FiberTask? Task { get; }
    public Process? Process { get; }
    public SyscallManager? SyscallManager { get; }
}

file sealed class ProcOpenData
{
    public ProcOpenData(ProcOpenContext context, byte[] content)
    {
        Context = context;
        Content = content;
    }

    public ProcOpenContext Context { get; }
    public byte[] Content { get; }
}

file sealed class ProcRootInode : Inode, IContextualDirectoryInode
{
    private readonly ProcSuperBlock _sb;

    public ProcRootInode(ProcSuperBlock sb)
    {
        _sb = sb;
        SuperBlock = sb;
        Ino = sb.AllocateIno();
        Type = InodeType.Directory;
        Mode = 0x16D; // 0555
        SetInitialLinkCount(2, "ProcRootInode.ctor");
        MTime = ATime = CTime = DateTime.UtcNow;
    }

    public Dentry? Lookup(FiberTask task, ReadOnlySpan<byte> name)
    {
        if (Dentries.Count == 0) return null;
        var root = Dentries[0];

        if (root.TryGetCachedChild(name, out var cached))
        {
            if (FsEncoding.TryParseAsciiInt32(name, out var cachedPid) &&
                task.CommonKernel.GetProcess(cachedPid) == null)
                _ = root.TryUncacheChild(name, "ProcRootInode.Lookup.stale-pid", out _);
            else
                return cached;
        }

        var childName = FsName.FromBytes(name);
        Dentry? created = null;
        if (name.SequenceEqual("mounts"u8))
            created = new Dentry(childName, new ProcMountsFileInode(_sb, null, false), root, _sb);
        else if (name.SequenceEqual("mountinfo"u8))
            created = new Dentry(childName, new ProcMountsFileInode(_sb, null, true), root, _sb);
        else if (name.SequenceEqual("filesystems"u8))
            created = CreateFile(root, childName, 0x124, _ =>
                string.Concat(FileSystemRegistry.GetAll().Select(fs => fs.Name).Append("fuse")
                    .Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal)
                    .Select(name => $"nodev\t{name}\n")));
        else if (name.SequenceEqual("cpuinfo"u8))
            created = CreateFile(root, childName, 0x124,
                ctx => ProcFsManager.GenerateCpuInfo(ctx.Task?.CPU.IsAArch64 == true,
                    ctx.Scheduler?.GetVirtualCpuCount(ctx.Task?.CPU.IsAArch64 == true) ?? 1));
        else if (name.SequenceEqual("meminfo"u8))
            created = CreateFile(root, childName, 0x124, ctx => ProcFsManager.GenerateMemInfo(ctx.SyscallManager));
        else if (name.SequenceEqual("version"u8))
            created = CreateFile(root, childName, 0x124, _ => ProcFsManager.GenerateVersion());
        else if (name.SequenceEqual("stat"u8))
            created = CreateFile(root, childName, 0x124,
                ctx => ProcFsManager.GenerateSystemStat(ctx.Scheduler, ctx.Task?.CPU.IsAArch64 == true));
        else if (name.SequenceEqual("uptime"u8))
            created = CreateFile(root, childName, 0x124, ctx => ProcFsManager.GenerateUptime(ctx.Scheduler));
        else if (name.SequenceEqual("loadavg"u8))
            created = CreateFile(root, childName, 0x124, ctx => ProcFsManager.GenerateLoadAvg(ctx.Scheduler));
        else if (name.SequenceEqual("sys"u8))
            created = CreateSysDirectory(root, childName);
        else if (name.SequenceEqual("sysvipc"u8))
            created = CreateSysvipcDirectory(root, childName);
        else if (name.SequenceEqual("net"u8))
            created = CreateNetDirectory(root, childName);
        else if (name.SequenceEqual("self"u8))
            created = CreateSelfSymlink(root, childName);

        if (created != null)
        {
            root.CacheChild(created, "ProcRootInode.Lookup.static");
            return created;
        }

        if (!FsEncoding.TryParseAsciiInt32(name, out var pid)) return null;
        if (task.CommonKernel.GetProcess(pid) == null) return null;

        created = CreatePidDirectory(root, pid);
        root.CacheChild(created, "ProcRootInode.Lookup.pid");
        return created;
    }

    public bool RevalidateCachedChild(FiberTask task, Dentry parent, ReadOnlySpan<byte> name, Dentry cached)
    {
        if (!FsEncoding.IsValidUtf8(name))
            return false;
        // /proc/self must always reflect current task.
        if (name.SequenceEqual("self"u8)) return false;

        // /proc/<pid> must track live task table.
        if (FsEncoding.TryParseAsciiInt32(name, out var pid))
            return task.CommonKernel.GetProcess(pid) != null;

        return true;
    }

    public List<DirectoryEntry> GetEntries(FiberTask task)
    {
        var entries = new List<DirectoryEntry>
        {
            new() { Name = FsName.FromString("."), Ino = Ino, Type = InodeType.Directory },
            new() { Name = FsName.FromString(".."), Ino = Ino, Type = InodeType.Directory }
        };

        entries.Add(new DirectoryEntry { Name = FsName.FromString("mounts"), Ino = 0, Type = InodeType.File });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("mountinfo"), Ino = 0, Type = InodeType.File });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("filesystems"), Ino = 0, Type = InodeType.File });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("cpuinfo"), Ino = 0, Type = InodeType.File });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("meminfo"), Ino = 0, Type = InodeType.File });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("version"), Ino = 0, Type = InodeType.File });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("stat"), Ino = 0, Type = InodeType.File });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("uptime"), Ino = 0, Type = InodeType.File });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("loadavg"), Ino = 0, Type = InodeType.File });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("sys"), Ino = 0, Type = InodeType.Directory });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("sysvipc"), Ino = 0, Type = InodeType.Directory });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("net"), Ino = 0, Type = InodeType.Directory });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("self"), Ino = 0, Type = InodeType.Symlink });

        var processes = task.CommonKernel.GetProcessesSnapshot();
        foreach (var process in processes)
            entries.Add(new DirectoryEntry
                { Name = FsName.FromString(process.TGID.ToString()), Ino = 0, Type = InodeType.Directory });

        return entries;
    }

    public override Dentry? Lookup(string name)
    {
        return null;
    }

    public override bool RevalidateCachedChild(Dentry parent, ReadOnlySpan<byte> name, Dentry cached)
    {
        return false;
    }

    public override List<DirectoryEntry> GetEntries()
    {
        return
        [
            new DirectoryEntry { Name = FsName.FromString("."), Ino = Ino, Type = InodeType.Directory },
            new DirectoryEntry { Name = FsName.FromString(".."), Ino = Ino, Type = InodeType.Directory },
            new DirectoryEntry { Name = FsName.FromString("mounts"), Ino = 0, Type = InodeType.File },
            new DirectoryEntry { Name = FsName.FromString("mountinfo"), Ino = 0, Type = InodeType.File },
            new DirectoryEntry { Name = FsName.FromString("filesystems"), Ino = 0, Type = InodeType.File },
            new DirectoryEntry { Name = FsName.FromString("cpuinfo"), Ino = 0, Type = InodeType.File },
            new DirectoryEntry { Name = FsName.FromString("meminfo"), Ino = 0, Type = InodeType.File },
            new DirectoryEntry { Name = FsName.FromString("version"), Ino = 0, Type = InodeType.File },
            new DirectoryEntry { Name = FsName.FromString("stat"), Ino = 0, Type = InodeType.File },
            new DirectoryEntry { Name = FsName.FromString("uptime"), Ino = 0, Type = InodeType.File },
            new DirectoryEntry { Name = FsName.FromString("loadavg"), Ino = 0, Type = InodeType.File },
            new DirectoryEntry { Name = FsName.FromString("sys"), Ino = 0, Type = InodeType.Directory },
            new DirectoryEntry { Name = FsName.FromString("net"), Ino = 0, Type = InodeType.Directory },
            new DirectoryEntry { Name = FsName.FromString("self"), Ino = 0, Type = InodeType.Symlink }
        ];
    }

    private Dentry CreatePidDirectory(Dentry parent, int pid)
    {
        var inode = new ProcPidDirectoryInode(_sb, pid);
        return new Dentry(pid.ToString(), inode, parent, _sb);
    }

    private Dentry CreateSelfSymlink(Dentry parent, FsName name)
    {
        var inode = new ProcSelfSymlinkInode(_sb);
        return new Dentry(name, inode, parent, _sb);
    }

    private Dentry CreateSysDirectory(Dentry parent, FsName name)
    {
        var inode = new ProcSysRootInode(_sb);
        return new Dentry(name, inode, parent, _sb);
    }

    private Dentry CreateSysvipcDirectory(Dentry parent, FsName name)
    {
        var inode = new ProcSysvipcDirectoryInode(_sb);
        return new Dentry(name, inode, parent, _sb);
    }

    private Dentry CreateNetDirectory(Dentry parent, FsName name)
    {
        var inode = new ProcNetDirectoryInode(_sb);
        return new Dentry(name, inode, parent, _sb);
    }

    private Dentry CreateFile(Dentry parent, FsName name, int mode, Func<ProcOpenContext, string> contentFactory)
    {
        var inode = new ProcDynamicFileInode(_sb, mode, contentFactory);
        return new Dentry(name, inode, parent, _sb);
    }
}

file sealed class ProcPidDirectoryInode : Inode, IContextualDirectoryInode
{
    private readonly int _pid;
    internal int Pid => _pid;
    private readonly ProcSuperBlock _sb;

    public ProcPidDirectoryInode(ProcSuperBlock sb, int pid)
    {
        _sb = sb;
        _pid = pid;
        SuperBlock = sb;
        Ino = sb.AllocateIno();
        Type = InodeType.Directory;
        Mode = 0x16D; // 0555
        SetInitialLinkCount(2, "ProcPidDirectoryInode.ctor");
        MTime = ATime = CTime = DateTime.UtcNow;
    }

    public Dentry? Lookup(FiberTask task, ReadOnlySpan<byte> name)
    {
        if (Dentries.Count == 0) return null;
        if (task.CommonKernel.GetProcess(_pid) == null) return null;

        var dir = Dentries[0];
        if (dir.TryGetCachedChild(name, out var cached))
            return cached;

        var childName = FsName.FromBytes(name);
        Dentry? created = null;
        if (name.SequenceEqual("status"u8))
            created = CreateFile(dir, childName, 0x124, _ =>
            {
                var p = task.CommonKernel.GetProcess(_pid);
                return p == null ? string.Empty : ProcFsManager.GenerateStatus(p);
            });
        else if (name.SequenceEqual("cmdline"u8))
            created = CreateRawFile(dir, childName, 0x124, _ =>
            {
                var p = task.CommonKernel.GetProcess(_pid);
                return p == null ? [] : p.CommandLineRaw;
            });
        else if (name.SequenceEqual("auxv"u8))
            created = CreateRawFile(dir, childName, 0x124, context =>
            {
                var process = context.Scheduler?.GetProcess(_pid);
                var reader = context.Task?.Process;
                return process != null && reader != null &&
                       (reader == process || SyscallManager.CanTrace(reader, process, filesystemCredentials: true))
                    ? process.AuxiliaryVector : [];
            });
        else if (name.SequenceEqual("stat"u8))
            created = ProcStatCheckpoint.CreateEntry(_sb, dir, _pid);
        else if (name.SequenceEqual("comm"u8))
            created = CreateFile(dir, childName, 0x1A4, _ =>
            {
                var p = task.CommonKernel.GetProcess(_pid);
                return p == null ? string.Empty : $"{p.Comm}\n";
            }, HandleProcCommWrite);
        else if (name.SequenceEqual("timerslack_ns"u8))
            created = CreateFile(dir, childName, 0x1A4, _ =>
            {
                var p = task.CommonKernel.GetProcess(_pid);
                return p == null ? string.Empty : $"{p.TimerSlackNs}\n";
            }, HandleProcTimerSlackWrite);
        else if (name.SequenceEqual("mountinfo"u8))
            created = new Dentry(childName, new ProcMountsFileInode(_sb, _pid, true), dir, _sb);
        else if (name.SequenceEqual("mounts"u8))
            created = new Dentry(childName, new ProcMountsFileInode(_sb, _pid, false), dir, _sb);
        else if (name.SequenceEqual("maps"u8))
            created = CreateFile(dir, childName, 0x124, _ =>
                ProcFsManager.GenerateMaps(task.CommonKernel.GetProcess(_pid)));
        else if (name.SequenceEqual("smaps"u8))
            created = CreateFile(dir, childName, 0x124, _ =>
                ProcFsManager.GenerateSmaps(task.CommonKernel.GetProcess(_pid)));
        else if (name.SequenceEqual("pagemap"u8))
            created = new Dentry(childName, new ProcPagemapFileInode(_sb, _pid), dir, _sb);
        else if (name.SequenceEqual("fd"u8))
            created = CreateFdDir(dir, childName);
        else if (name.SequenceEqual("fdinfo"u8))
            created = CreateFdInfoDir(dir, childName);
        else if (name.SequenceEqual("task"u8))
            created = CreateTaskDir(dir, childName);
        else if (name.SequenceEqual("exe"u8))
            created = CreateSymlink(dir, childName, p => p.ExecutablePathRaw);
        else if (name.SequenceEqual("cwd"u8))
            created = CreateSymlink(dir, childName, p =>
            {
                var proc = p.Syscalls;
                return proc == null ? [] : proc.GetAbsolutePathBytes(proc.CurrentWorkingDirectory);
            });
        else if (name.SequenceEqual("root"u8))
            created = CreateSymlink(dir, childName, p =>
            {
                var proc = p.Syscalls;
                return proc == null ? [] : proc.GetAbsolutePathBytes(proc.ProcessRoot);
            });

        if (created != null)
            dir.CacheChild(created, "ProcPidDirectoryInode.Lookup");

        return created;
    }

    public bool RevalidateCachedChild(FiberTask task, Dentry parent, ReadOnlySpan<byte> name, Dentry cached)
    {
        // Whole /proc/<pid> subtree becomes invalid once process is gone.
        if (task.CommonKernel.GetProcess(_pid) == null) return false;

        // Keep fd/fdinfo hot paths fresh because child fd tables are highly dynamic.
        if (!FsEncoding.IsValidUtf8(name)) return false;
        if (name.SequenceEqual("fd"u8) || name.SequenceEqual("fdinfo"u8) || name.SequenceEqual("task"u8)) return false;

        return true;
    }

    public List<DirectoryEntry> GetEntries(FiberTask task)
    {
        var entries = new List<DirectoryEntry>
        {
            new() { Name = FsName.FromString("."), Ino = Ino, Type = InodeType.Directory },
            new() { Name = FsName.FromString(".."), Ino = Ino, Type = InodeType.Directory }
        };

        if (task.CommonKernel.GetProcess(_pid) == null)
            return entries;

        entries.Add(new DirectoryEntry { Name = FsName.FromString("status"), Ino = 0, Type = InodeType.File });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("cmdline"), Ino = 0, Type = InodeType.File });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("auxv"), Ino = 0, Type = InodeType.File });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("stat"), Ino = 0, Type = InodeType.File });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("comm"), Ino = 0, Type = InodeType.File });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("timerslack_ns"), Ino = 0, Type = InodeType.File });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("mountinfo"), Ino = 0, Type = InodeType.File });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("mounts"), Ino = 0, Type = InodeType.File });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("maps"), Ino = 0, Type = InodeType.File });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("smaps"), Ino = 0, Type = InodeType.File });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("pagemap"), Ino = 0, Type = InodeType.File });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("fd"), Ino = 0, Type = InodeType.Directory });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("fdinfo"), Ino = 0, Type = InodeType.Directory });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("task"), Ino = 0, Type = InodeType.Directory });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("exe"), Ino = 0, Type = InodeType.Symlink });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("cwd"), Ino = 0, Type = InodeType.Symlink });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("root"), Ino = 0, Type = InodeType.Symlink });
        return entries;
    }

    public override Dentry? Lookup(string name)
    {
        return null;
    }

    public override bool RevalidateCachedChild(Dentry parent, ReadOnlySpan<byte> name, Dentry cached)
    {
        return false;
    }

    public override List<DirectoryEntry> GetEntries()
    {
        return
        [
            new DirectoryEntry { Name = FsName.FromString("."), Ino = Ino, Type = InodeType.Directory },
            new DirectoryEntry { Name = FsName.FromString(".."), Ino = Ino, Type = InodeType.Directory }
        ];
    }

    private Dentry CreateFile(Dentry parent, FsName name, int mode, Func<ProcOpenContext, string> contentFactory,
        ProcWriteHandler? writeHandler = null)
    {
        var inode = new ProcDynamicFileInode(_sb, mode, contentFactory, writeHandler);
        return new Dentry(name, inode, parent, _sb);
    }

    private int HandleProcCommWrite(ProcOpenContext context, ReadOnlySpan<byte> buffer, long offset)
    {
        var process = context.Scheduler?.GetProcess(_pid);
        if (process == null) return -(int)Errno.ESRCH;
        if (!ProcTaskPermission.CanWriteTask(context.Process, process, Process.CapabilitySysResource))
            return -(int)Errno.EPERM;

        var trimmed = buffer;
        var nl = trimmed.IndexOf((byte)'\n');
        if (nl >= 0) trimmed = trimmed[..nl];
        if (trimmed.Length > 15) trimmed = trimmed[..15];
        var text = Encoding.UTF8.GetString(trimmed);
        process.Name = string.IsNullOrEmpty(text) ? "process" : text;
        return buffer.Length;
    }

    private int HandleProcTimerSlackWrite(ProcOpenContext context, ReadOnlySpan<byte> buffer, long offset)
    {
        var process = context.Scheduler?.GetProcess(_pid);
        if (process == null) return -(int)Errno.ESRCH;
        if (!ProcTaskPermission.CanWriteTask(context.Process, process, Process.CapabilitySysNice))
            return -(int)Errno.EPERM;

        var text = Encoding.UTF8.GetString(buffer).Trim();
        if (!long.TryParse(text, out var val) || val < 0)
            return -(int)Errno.EINVAL;
        process.TimerSlackNs = val == 0 ? process.DefaultTimerSlackNs : val;
        return buffer.Length;
    }

    private Dentry CreateRawFile(Dentry parent, FsName name, int mode, Func<ProcOpenContext, byte[]> contentFactory)
    {
        var inode = new ProcRawDynamicFileInode(_sb, mode, contentFactory);
        return new Dentry(name, inode, parent, _sb);
    }

    private Dentry CreateFdDir(Dentry parent, FsName name)
    {
        var inode = new ProcPidFdDirectoryInode(_sb, _pid);
        return new Dentry(name, inode, parent, _sb);
    }

    private Dentry CreateFdInfoDir(Dentry parent, FsName name)
    {
        var inode = new ProcPidFdInfoDirectoryInode(_sb, _pid);
        return new Dentry(name, inode, parent, _sb);
    }

    private Dentry CreateTaskDir(Dentry parent, FsName name)
    {
        var inode = new ProcPidTaskDirectoryInode(_sb, _pid);
        return new Dentry(name, inode, parent, _sb);
    }

    private Dentry CreateSymlink(Dentry parent, FsName name, Func<Process, byte[]> resolver)
    {
        var inode = new ProcPidSymlinkInode(_sb, _pid, resolver);
        return new Dentry(name, inode, parent, _sb);
    }
}

file sealed class ProcPagemapFileInode : Inode
{
    private readonly int _pid;

    public ProcPagemapFileInode(ProcSuperBlock sb, int pid)
    {
        SuperBlock = sb;
        Ino = sb.AllocateIno();
        Type = InodeType.File;
        Mode = 0x124;
        _pid = pid;
        SetInitialLinkCount(1, "ProcPagemapFileInode.ctor");
        Size = ((ulong)LinuxConstants.TaskSize32 / LinuxConstants.PageSize) * 8;
        MTime = ATime = CTime = DateTime.UtcNow;
    }

    public override int ReadToHost(FiberTask? task, LinuxFile linuxFile, Span<byte> buffer, long offset)
    {
        if (offset < 0) return -(int)Errno.EINVAL;
        if (buffer.Length == 0) return 0;
        var process = task?.CommonKernel.GetProcess(_pid);
        if (process == null) return 0;

        return ProcFsManager.ReadPagemap(process, offset, buffer);
    }
}

file sealed class ProcPidSymlinkInode : Inode, IContextualSymlinkInode
{
    private readonly int _pid;
    private readonly ProcSuperBlock _sb;
    private readonly Func<Process, byte[]> _targetResolver;

    public ProcPidSymlinkInode(ProcSuperBlock sb, int pid, Func<Process, byte[]> targetResolver)
    {
        _sb = sb;
        _pid = pid;
        _targetResolver = targetResolver;
        SuperBlock = sb;
        Ino = sb.AllocateIno();
        Type = InodeType.Symlink;
        Mode = 0x1FF; // 0777
        SetInitialLinkCount(1, "ProcPidSymlinkInode.ctor");
        MTime = ATime = CTime = DateTime.UtcNow;
    }

    public byte[] Readlink(FiberTask task)
    {
        var process = task.CommonKernel.GetProcess(_pid);
        if (process == null) return [];

        var target = _targetResolver(process);
        if (target.Length == 0)
            return [];
        return target;
    }

    public override int Readlink(out string? target)
    {
        target = null;
        return -(int)Errno.ENOENT;
    }
}

file sealed class ProcPidFdDirectoryInode : Inode, IContextualDirectoryInode
{
    private readonly int _pid;
    private readonly ProcSuperBlock _sb;

    public ProcPidFdDirectoryInode(ProcSuperBlock sb, int pid)
    {
        _sb = sb;
        _pid = pid;
        SuperBlock = sb;
        Ino = sb.AllocateIno();
        Type = InodeType.Directory;
        Mode = 0x16D; // 0555
        SetInitialLinkCount(2, "ProcPidFdDirectoryInode.ctor");
        MTime = ATime = CTime = DateTime.UtcNow;
    }

    public Dentry? Lookup(FiberTask task, ReadOnlySpan<byte> name)
    {
        if (Dentries.Count == 0) return null;
        var process = task.CommonKernel.GetProcess(_pid);
        if (process == null || process.IsCheckpointZombie) return null;
        if (!FsEncoding.TryParseAsciiInt32(name, out var fd)) return null;
        if (!process.Syscalls.FDs.ContainsKey(fd))
            return null;

        var dir = Dentries[0];
        if (dir.TryGetCachedChild(name, out var cached))
            return cached;

        var inode = new ProcPidFdSymlinkInode(_sb, _pid, fd);
        var dentry = new Dentry(FsName.FromBytes(name), inode, dir, _sb);
        dir.CacheChild(dentry, "ProcPidFdDirectoryInode.Lookup");
        return dentry;
    }

    public bool RevalidateCachedChild(FiberTask task, Dentry parent, ReadOnlySpan<byte> name, Dentry cached)
    {
        var process = task.CommonKernel.GetProcess(_pid);
        if (process == null || process.IsCheckpointZombie) return false;
        if (!FsEncoding.TryParseAsciiInt32(name, out var fd)) return false;
        return process.Syscalls.FDs.ContainsKey(fd);
    }

    public List<DirectoryEntry> GetEntries(FiberTask task)
    {
        var entries = new List<DirectoryEntry>
        {
            new() { Name = FsName.FromString("."), Ino = Ino, Type = InodeType.Directory },
            new() { Name = FsName.FromString(".."), Ino = Ino, Type = InodeType.Directory }
        };

        var process = task.CommonKernel.GetProcess(_pid);
        if (process == null || process.IsCheckpointZombie) return entries;

        foreach (var fd in process.Syscalls.FDs.Keys.OrderBy(k => k))
            entries.Add(new DirectoryEntry
                { Name = FsName.FromString(fd.ToString()), Ino = 0, Type = InodeType.Symlink });
        return entries;
    }

    public override Dentry? Lookup(string name)
    {
        return null;
    }

    public override bool RevalidateCachedChild(Dentry parent, ReadOnlySpan<byte> name, Dentry cached)
    {
        return false;
    }

    public override List<DirectoryEntry> GetEntries()
    {
        return
        [
            new DirectoryEntry { Name = FsName.FromString("."), Ino = Ino, Type = InodeType.Directory },
            new DirectoryEntry { Name = FsName.FromString(".."), Ino = Ino, Type = InodeType.Directory }
        ];
    }
}

file sealed class ProcPidFdInfoDirectoryInode : Inode, IContextualDirectoryInode
{
    private readonly int _pid;
    private readonly ProcSuperBlock _sb;

    public ProcPidFdInfoDirectoryInode(ProcSuperBlock sb, int pid)
    {
        _sb = sb;
        _pid = pid;
        SuperBlock = sb;
        Ino = sb.AllocateIno();
        Type = InodeType.Directory;
        Mode = 0x16D; // 0555
        SetInitialLinkCount(2, "ProcPidFdInfoDirectoryInode.ctor");
        MTime = ATime = CTime = DateTime.UtcNow;
    }

    public Dentry? Lookup(FiberTask task, ReadOnlySpan<byte> name)
    {
        if (Dentries.Count == 0) return null;
        var process = task.CommonKernel.GetProcess(_pid);
        if (process == null || process.IsCheckpointZombie) return null;
        if (!FsEncoding.TryParseAsciiInt32(name, out var fd)) return null;
        if (!process.Syscalls.FDs.ContainsKey(fd)) return null;

        var dir = Dentries[0];
        if (dir.TryGetCachedChild(name, out var cached))
            return cached;

        var inode = new ProcPidFdInfoFileInode(_sb, _pid, fd);
        var dentry = new Dentry(FsName.FromBytes(name), inode, dir, _sb);
        dir.CacheChild(dentry, "ProcPidFdInfoDirectoryInode.Lookup");
        return dentry;
    }

    public bool RevalidateCachedChild(FiberTask task, Dentry parent, ReadOnlySpan<byte> name, Dentry cached)
    {
        var process = task.CommonKernel.GetProcess(_pid);
        if (process == null || process.IsCheckpointZombie) return false;
        if (!FsEncoding.TryParseAsciiInt32(name, out var fd)) return false;
        return process.Syscalls.FDs.ContainsKey(fd);
    }

    public List<DirectoryEntry> GetEntries(FiberTask task)
    {
        var entries = new List<DirectoryEntry>
        {
            new() { Name = FsName.FromString("."), Ino = Ino, Type = InodeType.Directory },
            new() { Name = FsName.FromString(".."), Ino = Ino, Type = InodeType.Directory }
        };

        var process = task.CommonKernel.GetProcess(_pid);
        if (process == null || process.IsCheckpointZombie) return entries;

        foreach (var fd in process.Syscalls.FDs.Keys.OrderBy(k => k))
            entries.Add(new DirectoryEntry { Name = FsName.FromString(fd.ToString()), Ino = 0, Type = InodeType.File });
        return entries;
    }

    public override Dentry? Lookup(string name)
    {
        return null;
    }

    public override bool RevalidateCachedChild(Dentry parent, ReadOnlySpan<byte> name, Dentry cached)
    {
        return false;
    }

    public override List<DirectoryEntry> GetEntries()
    {
        return
        [
            new DirectoryEntry { Name = FsName.FromString("."), Ino = Ino, Type = InodeType.Directory },
            new DirectoryEntry { Name = FsName.FromString(".."), Ino = Ino, Type = InodeType.Directory }
        ];
    }
}

file sealed class ProcPidTaskDirectoryInode : Inode, IContextualDirectoryInode
{
    private readonly int _pid;
    private readonly ProcSuperBlock _sb;

    public ProcPidTaskDirectoryInode(ProcSuperBlock sb, int pid)
    {
        _sb = sb;
        _pid = pid;
        SuperBlock = sb;
        Ino = sb.AllocateIno();
        Type = InodeType.Directory;
        Mode = 0x16D; // 0555
        SetInitialLinkCount(2, "ProcPidTaskDirectoryInode.ctor");
        MTime = ATime = CTime = DateTime.UtcNow;
    }

    public Dentry? Lookup(FiberTask task, ReadOnlySpan<byte> name)
    {
        if (Dentries.Count == 0) return null;
        var process = task.CommonKernel.GetProcess(_pid);
        if (process == null) return null;
        if (!FsEncoding.TryParseAsciiInt32(name, out var tid)) return null;

        var targetTask = process.Threads.FirstOrDefault(t => t.TID == tid);
        if (targetTask == null) return null;

        var dir = Dentries[0];
        if (dir.TryGetCachedChild(name, out var cached))
            return cached;

        var inode = new ProcTaskDirectoryInode(_sb, _pid, tid);
        var dentry = new Dentry(FsName.FromBytes(name), inode, dir, _sb);
        dir.CacheChild(dentry, "ProcPidTaskDirectoryInode.Lookup");
        return dentry;
    }

    public bool RevalidateCachedChild(FiberTask task, Dentry parent, ReadOnlySpan<byte> name, Dentry cached)
    {
        var process = task.CommonKernel.GetProcess(_pid);
        if (process == null) return false;
        if (!FsEncoding.TryParseAsciiInt32(name, out var tid)) return false;
        return process.Threads.Any(t => t.TID == tid);
    }

    public List<DirectoryEntry> GetEntries(FiberTask task)
    {
        var entries = new List<DirectoryEntry>
        {
            new() { Name = FsName.FromString("."), Ino = Ino, Type = InodeType.Directory },
            new() { Name = FsName.FromString(".."), Ino = Ino, Type = InodeType.Directory }
        };

        var process = task.CommonKernel.GetProcess(_pid);
        if (process == null) return entries;

        foreach (var t in process.Threads)
            entries.Add(new DirectoryEntry
                { Name = FsName.FromString(t.TID.ToString()), Ino = 0, Type = InodeType.Directory });
        return entries;
    }

    public override Dentry? Lookup(string name) => null;
    public override bool RevalidateCachedChild(Dentry parent, ReadOnlySpan<byte> name, Dentry cached) => false;
    public override List<DirectoryEntry> GetEntries() =>
        [
            new DirectoryEntry { Name = FsName.FromString("."), Ino = Ino, Type = InodeType.Directory },
            new DirectoryEntry { Name = FsName.FromString(".."), Ino = Ino, Type = InodeType.Directory }
        ];
}

file sealed class ProcTaskDirectoryInode : Inode, IContextualDirectoryInode
{
    private readonly int _pid;
    private readonly int _tid;
    private readonly ProcSuperBlock _sb;

    public ProcTaskDirectoryInode(ProcSuperBlock sb, int pid, int tid)
    {
        _sb = sb;
        _pid = pid;
        _tid = tid;
        SuperBlock = sb;
        Ino = sb.AllocateIno();
        Type = InodeType.Directory;
        Mode = 0x16D; // 0555
        SetInitialLinkCount(2, "ProcTaskDirectoryInode.ctor");
        MTime = ATime = CTime = DateTime.UtcNow;
    }

    public Dentry? Lookup(FiberTask task, ReadOnlySpan<byte> name)
    {
        if (Dentries.Count == 0) return null;
        var process = task.CommonKernel.GetProcess(_pid);
        if (process == null) return null;
        var targetTask = process.Threads.FirstOrDefault(t => t.TID == _tid);
        if (targetTask == null) return null;

        var dir = Dentries[0];
        if (dir.TryGetCachedChild(name, out var cached))
            return cached;

        var childName = FsName.FromBytes(name);
        Dentry? created = null;
        if (name.SequenceEqual("status"u8))
            created = CreateFile(dir, childName, 0x124, _ =>
            {
                var p = task.CommonKernel.GetProcess(_pid);
                var t = p?.Threads.FirstOrDefault(th => th.TID == _tid);
                return (p == null || t == null) ? string.Empty : ProcFsManager.GenerateThreadStatus(t, p);
            });
        else if (name.SequenceEqual("stat"u8))
            created = CreateFile(dir, childName, 0x124, _ =>
            {
                var p = task.CommonKernel.GetProcess(_pid);
                var t = p?.Threads.FirstOrDefault(th => th.TID == _tid);
                return (p == null || t == null) ? string.Empty : ProcFsManager.GenerateThreadStat(t, p);
            });
        else if (name.SequenceEqual("comm"u8))
            created = CreateFile(dir, childName, 0x124, _ =>
            {
                var p = task.CommonKernel.GetProcess(_pid);
                return p == null ? string.Empty : $"{p.Comm}\n";
            });
        else if (name.SequenceEqual("cmdline"u8))
            created = CreateRawFile(dir, childName, 0x124, _ =>
            {
                var p = task.CommonKernel.GetProcess(_pid);
                return p == null ? [] : p.CommandLineRaw;
            });

        if (created != null)
            dir.CacheChild(created, "ProcTaskDirectoryInode.Lookup");

        return created;
    }

    public bool RevalidateCachedChild(FiberTask task, Dentry parent, ReadOnlySpan<byte> name, Dentry cached)
    {
        var process = task.CommonKernel.GetProcess(_pid);
        if (process == null) return false;
        return process.Threads.Any(t => t.TID == _tid);
    }

    public List<DirectoryEntry> GetEntries(FiberTask task)
    {
        var entries = new List<DirectoryEntry>
        {
            new() { Name = FsName.FromString("."), Ino = Ino, Type = InodeType.Directory },
            new() { Name = FsName.FromString(".."), Ino = Ino, Type = InodeType.Directory }
        };

        var process = task.CommonKernel.GetProcess(_pid);
        if (process == null || !process.Threads.Any(t => t.TID == _tid)) return entries;

        entries.Add(new DirectoryEntry { Name = FsName.FromString("status"), Ino = 0, Type = InodeType.File });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("stat"), Ino = 0, Type = InodeType.File });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("comm"), Ino = 0, Type = InodeType.File });
        entries.Add(new DirectoryEntry { Name = FsName.FromString("cmdline"), Ino = 0, Type = InodeType.File });
        return entries;
    }

    public override Dentry? Lookup(string name) => null;
    public override bool RevalidateCachedChild(Dentry parent, ReadOnlySpan<byte> name, Dentry cached) => false;
    public override List<DirectoryEntry> GetEntries() =>
        [
            new DirectoryEntry { Name = FsName.FromString("."), Ino = Ino, Type = InodeType.Directory },
            new DirectoryEntry { Name = FsName.FromString(".."), Ino = Ino, Type = InodeType.Directory }
        ];

    private Dentry CreateFile(Dentry parent, FsName name, int mode, Func<ProcOpenContext, string> contentFactory)
    {
        var inode = new ProcDynamicFileInode(_sb, mode, contentFactory);
        return new Dentry(name, inode, parent, _sb);
    }

    private Dentry CreateRawFile(Dentry parent, FsName name, int mode, Func<ProcOpenContext, byte[]> contentFactory)
    {
        var inode = new ProcRawDynamicFileInode(_sb, mode, contentFactory);
        return new Dentry(name, inode, parent, _sb);
    }
}

file sealed class ProcSysvipcDirectoryInode : Inode, IContextualDirectoryInode
{
    private readonly ProcSuperBlock _sb;

    public ProcSysvipcDirectoryInode(ProcSuperBlock sb)
    {
        _sb = sb;
        SuperBlock = sb;
        Ino = sb.AllocateIno();
        Type = InodeType.Directory;
        Mode = 0x16D; // 0555
        SetInitialLinkCount(2, "ProcSysvipcDirectoryInode.ctor");
        MTime = ATime = CTime = DateTime.UtcNow;
    }

    public Dentry? Lookup(FiberTask task, ReadOnlySpan<byte> name)
    {
        if (Dentries.Count == 0) return null;
        var dir = Dentries[0];
        if (dir.TryGetCachedChild(name, out var cached))
            return cached;

        var childName = FsName.FromBytes(name);
        Dentry? created = null;
        if (name.SequenceEqual("sem"u8))
        {
            var inode = new ProcDynamicFileInode(_sb, 0x124,
                ctx => ctx.SyscallManager?.SysVSem.GenerateProcSysvipcSem() ?? string.Empty);
            created = new Dentry(childName, inode, dir, _sb);
        }

        if (created != null)
            dir.CacheChild(created, "ProcSysvipcDirectoryInode.Lookup");

        return created;
    }

    public bool RevalidateCachedChild(FiberTask task, Dentry parent, ReadOnlySpan<byte> name, Dentry cached) => true;

    public List<DirectoryEntry> GetEntries(FiberTask task)
    {
        return
        [
            new DirectoryEntry { Name = FsName.FromString("."), Ino = Ino, Type = InodeType.Directory },
            new DirectoryEntry { Name = FsName.FromString(".."), Ino = Ino, Type = InodeType.Directory },
            new DirectoryEntry { Name = FsName.FromString("sem"), Ino = 0, Type = InodeType.File }
        ];
    }

    public override Dentry? Lookup(string name) => null;
    public override bool RevalidateCachedChild(Dentry parent, ReadOnlySpan<byte> name, Dentry cached) => false;
    public override List<DirectoryEntry> GetEntries() =>
        [
            new DirectoryEntry { Name = FsName.FromString("."), Ino = Ino, Type = InodeType.Directory },
            new DirectoryEntry { Name = FsName.FromString(".."), Ino = Ino, Type = InodeType.Directory },
            new DirectoryEntry { Name = FsName.FromString("sem"), Ino = 0, Type = InodeType.File }
        ];
}

file sealed class ProcPidFdSymlinkInode : Inode, IMagicSymlinkInode, IContextualMagicSymlinkInode,
    IContextualSymlinkInode
{
    private static readonly byte[] DeletedSuffixBytes = " (deleted)"u8.ToArray();
    private readonly int _fd;
    private readonly int _pid;
    private readonly ProcSuperBlock _sb;

    public ProcPidFdSymlinkInode(ProcSuperBlock sb, int pid, int fd)
    {
        _sb = sb;
        _pid = pid;
        _fd = fd;
        SuperBlock = sb;
        Ino = sb.AllocateIno();
        Type = InodeType.Symlink;
        Mode = 0x1FF; // 0777
        SetInitialLinkCount(1, "ProcPidFdSymlinkInode.ctor");
        MTime = ATime = CTime = DateTime.UtcNow;
    }

    public bool TryResolveLink(FiberTask task, out PathLocation path)
    {
        var process = task.CommonKernel.GetProcess(_pid);
        if (process == null || process.IsCheckpointZombie)
        {
            path = PathLocation.None;
            return false;
        }

        if (!process.Syscalls.FDs.TryGetValue(_fd, out var existing) || existing == null)
        {
            path = PathLocation.None;
            return false;
        }

        if (!existing.LivePath.IsValid || existing.LivePath.Dentry!.Inode == null)
        {
            path = PathLocation.None;
            return false;
        }

        path = existing.LivePath;
        return true;
    }

    public byte[] Readlink(FiberTask task)
    {
        var process = task.CommonKernel.GetProcess(_pid);
        if (process == null || process.IsCheckpointZombie) return [];
        if (!process.Syscalls.FDs.TryGetValue(_fd, out var file)) return [];

        if (file.Mount?.FsType == "anon_inodefs" && file.OpenedInode is not TmpfsInode { IsMemfd: true })
            return FsEncoding.EncodeUtf8($"anon_inode:{file.Dentry.Name.ToDebugString()}");

        if (file.OpenedInode is TmpfsInode { IsMemfd: true } memfdInode)
            return FsEncoding.EncodeUtf8($"/memfd:{memfdInode.MemfdDisplayName}");

        var path = process.Syscalls.GetAbsolutePathBytes(file.LivePath);
        if (!file.LivePath.Dentry!.IsHashed && file.OpenedInode is not TmpfsInode { IsMemfd: true })
        {
            var result = new byte[path.Length + DeletedSuffixBytes.Length];
            path.CopyTo(result, 0);
            DeletedSuffixBytes.CopyTo(result, path.Length);
            return result;
        }

        return path;
    }

    public bool TryResolveLink(out PathLocation path)
    {
        path = PathLocation.None;
        return false;
    }

    public override int Readlink(out string? target)
    {
        target = null;
        return -(int)Errno.ENOENT;
    }
}

file sealed class ProcPidFdInfoFileInode : Inode, ITaskContextBoundInode
{
    private readonly int _fd;
    private readonly int _pid;
    private readonly ProcSuperBlock _sb;

    public ProcPidFdInfoFileInode(ProcSuperBlock sb, int pid, int fd)
    {
        _sb = sb;
        _pid = pid;
        _fd = fd;
        SuperBlock = sb;
        Ino = sb.AllocateIno();
        Type = InodeType.File;
        Mode = 0x124; // 0444
        SetInitialLinkCount(1, "ProcPidFdInfoFileInode.ctor");
        MTime = ATime = CTime = DateTime.UtcNow;
    }

    public void BindTaskContext(LinuxFile linuxFile, FiberTask task)
    {
        EnsureBoundContent(linuxFile, task);
    }

    public override void Open(LinuxFile linuxFile)
    {
    }

    public override int ReadToHost(FiberTask? task, LinuxFile linuxFile, Span<byte> buffer,
        long offset)
    {
        _ = task;
        var data = linuxFile.PrivateData as byte[] ?? [];
        if (offset < 0) return -(int)Errno.EINVAL;
        if (offset >= data.Length) return 0;

        var count = Math.Min(buffer.Length, data.Length - (int)offset);
        data.AsSpan((int)offset, count).CopyTo(buffer);
        return count;
    }

    public override ValueTask<int> ReadV(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs, long offset, int flags)
    {
        return ReadVViaHostBuffer(engine, file, task, iovs, offset, flags);
    }

    private void EnsureBoundContent(LinuxFile linuxFile, FiberTask? task)
    {
        if (linuxFile.PrivateData is byte[])
            return;

        if (task == null)
            return;

        var process = task.CommonKernel.GetProcess(_pid);
        string text;
        if (process == null || process.IsCheckpointZombie || !process.Syscalls.FDs.TryGetValue(_fd, out var file))
        {
            text = string.Empty;
        }
        else
        {
            var flags = Convert.ToString((int)file.Flags, 8) ?? "0";
            var mntId = file.Mount?.Id ?? 0;
            var inotifyLines = file.OpenedInode is InotifyInode inotifyInode ? inotifyInode.GetFdInfoLines() : string.Empty;
            text = $"pos:\t{file.Position}\nflags:\t0{flags}\nmnt_id:\t{mntId}\n{inotifyLines}";
        }

        var bytes = Encoding.UTF8.GetBytes(text);
        linuxFile.PrivateData = bytes;
        Size = (ulong)bytes.Length;
    }
}

file enum ProcSysKind
{
    Root,
    Kernel,
    Vm,
    Fs,
    FsInotify,
    Net,
    NetIpv4,
    NetIpv4Conf,
    NetIpv4ConfIface,
    NetIpv4Neigh,
    NetIpv4NeighIface,
    NetIpv6,
    NetIpv6Conf,
    NetIpv6ConfIface,
    NetIpv6Neigh,
    NetIpv6NeighIface
}

file sealed class ProcSysRootInode : Inode
{
    private readonly ProcSysKind _kind;
    private readonly ProcSuperBlock _sb;
    private readonly string? _ifaceName;

    public ProcSysRootInode(ProcSuperBlock sb, ProcSysKind kind = ProcSysKind.Root, string? ifaceName = null)
    {
        _sb = sb;
        _kind = kind;
        _ifaceName = ifaceName;
        SuperBlock = sb;
        Ino = sb.AllocateIno();
        Type = InodeType.Directory;
        Mode = 0x16D; // 0555
        SetInitialLinkCount(2, "ProcSysRootInode.ctor");
        MTime = ATime = CTime = DateTime.UtcNow;
    }

    public override Dentry? Lookup(string name)
    {
        return FsEncoding.TryEncodeUtf8(name, out var encoded) ? Lookup(encoded) : null;
    }

    public override Dentry? Lookup(ReadOnlySpan<byte> name)
    {
        if (Dentries.Count == 0) return null;
        var dir = Dentries[0];

        if (dir.TryGetCachedChild(name, out var cached))
            return cached;

        var childName = FsName.FromBytes(name);
        Dentry? created = null;
        if (_kind == ProcSysKind.Root && name.SequenceEqual("kernel"u8))
            created = CreateDir(dir, childName, ProcSysKind.Kernel);
        else if (_kind == ProcSysKind.Root && name.SequenceEqual("vm"u8))
            created = CreateDir(dir, childName, ProcSysKind.Vm);
        else if (_kind == ProcSysKind.Root && name.SequenceEqual("fs"u8))
            created = CreateDir(dir, childName, ProcSysKind.Fs);
        else if (_kind == ProcSysKind.Fs && name.SequenceEqual("nr_open"u8))
            created = CreateFile(dir, childName, _ => "1048576\n");
        else if (_kind == ProcSysKind.Fs && name.SequenceEqual("inotify"u8))
            created = CreateDir(dir, childName, ProcSysKind.FsInotify);
        else if (_kind == ProcSysKind.FsInotify && name.SequenceEqual("max_queued_events"u8))
        {
            var state = _sb.MemoryContext.Inotify;
            created = CreateFile(dir, childName, _ => $"{state.MaxQueuedEvents}\n", 0x1A4,
                (ctx, data, _) => HandleInotifySysctlWrite(ctx, data, v => state.MaxQueuedEvents = v, 1, int.MaxValue));
        }
        else if (_kind == ProcSysKind.FsInotify && name.SequenceEqual("max_user_instances"u8))
        {
            var state = _sb.MemoryContext.Inotify;
            created = CreateFile(dir, childName, _ => $"{state.MaxUserInstances}\n", 0x1A4,
                (ctx, data, _) => HandleInotifySysctlWrite(ctx, data, v => state.MaxUserInstances = v, 1, int.MaxValue));
        }
        else if (_kind == ProcSysKind.FsInotify && name.SequenceEqual("max_user_watches"u8))
        {
            var state = _sb.MemoryContext.Inotify;
            created = CreateFile(dir, childName, _ => $"{state.MaxUserWatches}\n", 0x1A4,
                (ctx, data, _) => HandleInotifySysctlWrite(ctx, data, v => state.MaxUserWatches = v, 1, int.MaxValue));
        }
        else if (_kind == ProcSysKind.Kernel && name.SequenceEqual("kptr_restrict"u8))
        {
            var state = _sb.MemoryContext;
            created = CreateFile(dir, childName, _ => $"{state.KptrRestrict}\n", 0x1A4,
                (ctx, data, _) => HandleSysctlWrite(ctx, data, 0, 2, value => state.KptrRestrict = value));
        }
        else if (_kind == ProcSysKind.Kernel && name.SequenceEqual("core_pattern"u8))
            created = CreateFile(dir, childName, _ => "core\n");
        else if (_kind == ProcSysKind.Root && name.SequenceEqual("net"u8))
            created = CreateDir(dir, childName, ProcSysKind.Net);
        else if (_kind == ProcSysKind.Net && name.SequenceEqual("ipv4"u8))
            created = CreateDir(dir, childName, ProcSysKind.NetIpv4);
        else if (_kind == ProcSysKind.Net && name.SequenceEqual("ipv6"u8))
            created = CreateDir(dir, childName, ProcSysKind.NetIpv6);
        else if (_kind == ProcSysKind.NetIpv4 && name.SequenceEqual("conf"u8))
            created = CreateDir(dir, childName, ProcSysKind.NetIpv4Conf);
        else if (_kind == ProcSysKind.NetIpv4 && name.SequenceEqual("neigh"u8))
            created = CreateDir(dir, childName, ProcSysKind.NetIpv4Neigh);
        else if (_kind == ProcSysKind.NetIpv6 && name.SequenceEqual("conf"u8))
            created = CreateDir(dir, childName, ProcSysKind.NetIpv6Conf);
        else if (_kind == ProcSysKind.NetIpv6 && name.SequenceEqual("neigh"u8))
            created = CreateDir(dir, childName, ProcSysKind.NetIpv6Neigh);
        else if (TryGetChildInterfaceKind(_kind, out var childIfaceKind) &&
                 NetworkSysctlState.ConfInterfaces.Contains(Encoding.ASCII.GetString(name), StringComparer.Ordinal))
        {
            created = CreateDir(dir, childName, childIfaceKind, Encoding.ASCII.GetString(name));
        }
        else if (TryGetScopedKnobs(_kind, out var scope, out var validKnobs) &&
                 _ifaceName != null &&
                 validKnobs.Contains(Encoding.ASCII.GetString(name), StringComparer.Ordinal))
        {
            var knob = Encoding.ASCII.GetString(name);
            var confSysctls = _sb.MemoryContext.NetworkSysctls;
            var ifaceName = _ifaceName;
            var (minVal, maxVal) = GetNetworkKnobRange(knob);
            created = CreateFile(dir, childName, _ => $"{confSysctls.GetScopedValue(scope, ifaceName, knob)}\n",
                0x1A4, (ctx, data, _) => HandleNetworkSysctlWrite(ctx, data, minVal, maxVal,
                    value => confSysctls.SetScopedValue(scope, ifaceName, knob, value)));
        }
        else if (_kind == ProcSysKind.NetIpv4 && name.SequenceEqual("fwmark_reflect"u8))
        {
            var sysctls = _sb.MemoryContext.NetworkSysctls;
            created = CreateFile(dir, childName, _ => $"{sysctls.FwmarkReflect}\n", 0x1A4,
                (ctx, data, _) => HandleNetworkSysctlWrite(ctx, data, 0, 1, value => sysctls.FwmarkReflect = value));
        }
        else if (_kind == ProcSysKind.NetIpv4 && name.SequenceEqual("tcp_fwmark_accept"u8))
        {
            var sysctls = _sb.MemoryContext.NetworkSysctls;
            created = CreateFile(dir, childName, _ => $"{sysctls.TcpFwmarkAccept}\n", 0x1A4,
                (ctx, data, _) =>
                    HandleNetworkSysctlWrite(ctx, data, 0, 1, value => sysctls.TcpFwmarkAccept = value));
        }
        else if (_kind == ProcSysKind.NetIpv4 && name.SequenceEqual("ip_forward"u8))
        {
            var sysctls = _sb.MemoryContext.NetworkSysctls;
            created = CreateFile(dir, childName, _ => $"{sysctls.IpForward}\n", 0x1A4,
                (ctx, data, _) => HandleNetworkSysctlWrite(ctx, data, 0, 1, value => sysctls.IpForward = value));
        }
        else if (_kind == ProcSysKind.NetIpv4 && name.SequenceEqual("tcp_default_init_rwnd"u8))
        {
            var sysctls = _sb.MemoryContext.NetworkSysctls;
            created = CreateFile(dir, childName, _ => $"{sysctls.TcpDefaultInitRwnd}\n", 0x1A4,
                (ctx, data, _) =>
                    HandleNetworkSysctlWrite(ctx, data, 1, 65535, value => sysctls.TcpDefaultInitRwnd = value));
        }
        else if (_kind == ProcSysKind.NetIpv4 && name.SequenceEqual("ping_group_range"u8))
        {
            var sysctls = _sb.MemoryContext.NetworkSysctls;
            created = CreateFile(dir, childName, _ =>
            {
                var (min, max) = sysctls.PingGroupRange;
                return $"{min} {max}\n";
            }, 0x1A4, (ctx, data, _) => HandlePingGroupRangeWrite(ctx, data, sysctls));
        }
        else if (_kind == ProcSysKind.Kernel && name.SequenceEqual("hostname"u8))
            created = CreateFile(dir, childName, ctx => ProcFsManager.GenerateSysKernelHostname(ctx.Process));
        else if (_kind == ProcSysKind.Kernel && name.SequenceEqual("osrelease"u8))
            created = CreateFile(dir, childName, ctx => ProcFsManager.GenerateSysKernelOsRelease(ctx.Process));
        else if (_kind == ProcSysKind.Kernel && name.SequenceEqual("ostype"u8))
            created = CreateFile(dir, childName, ctx => ProcFsManager.GenerateSysKernelOstype(ctx.Process));
        else if (_kind == ProcSysKind.Kernel && name.SequenceEqual("version"u8))
            created = CreateFile(dir, childName, ctx => ProcFsManager.GenerateSysKernelVersion(ctx.Process));
        else if (_kind == ProcSysKind.Kernel && name.SequenceEqual("pid_max"u8))
            created = CreateFile(dir, childName, _ => "4194304\n");
        else if (_kind == ProcSysKind.Kernel && name.SequenceEqual("tainted"u8))
            created = CreateFile(dir, childName, _ => "0\n");
        else if (_kind == ProcSysKind.Kernel && name.SequenceEqual("sem"u8))
            created = CreateFile(dir, childName, _ => "32000\t1024000000\t500\t128\n");
        else if (_kind == ProcSysKind.Vm && name.SequenceEqual("overcommit_memory"u8))
            created = CreateFile(dir, childName, _ => ProcFsManager.GenerateSysVmOvercommitMemory());
        else if (_kind == ProcSysKind.Vm && name.SequenceEqual("swappiness"u8))
            created = CreateFile(dir, childName, _ => ProcFsManager.GenerateSysVmSwappiness());
        else if (_kind == ProcSysKind.Vm && name.SequenceEqual("drop_caches"u8))
            created = CreateFile(dir, childName, _ => ProcFsManager.GenerateSysVmDropCaches(), 0x1A4,
                HandleDropCachesWrite);
        else if (_kind == ProcSysKind.Vm && name.SequenceEqual("max_map_count"u8))
            created = CreateFile(dir, childName, _ => $"{_sb.MemoryContext.MaxMapCount}\n", 0x1A4,
                (ctx, data, _) =>
                {
                    var text = FsEncoding.DecodeUtf8Lossy(data).Trim();
                    if (int.TryParse(text, out var val) && val > 0)
                    {
                        ctx.SyscallManager!.MemoryContext.MaxMapCount = val;
                        return (int)data.Length;
                    }
                    return -(int)Errno.EINVAL;
                });
        else if (_kind == ProcSysKind.Fs && name.SequenceEqual("lease-break-time"u8))
            created = CreateFile(dir, childName, _ => "45\n", 0x1A4,
                (_, data, _) =>
                {
                    var text = FsEncoding.DecodeUtf8Lossy(data).Trim();
                    return int.TryParse(text, out _) ? (int)data.Length : -(int)Errno.EINVAL;
                });
        else if (_kind == ProcSysKind.Fs && name.SequenceEqual("pipe-user-pages-soft"u8))
            created = CreateFile(dir, childName, ctx => $"{ctx.Scheduler?.PipeUserPagesSoft ?? 16384}\n", 0x1A4,
                (ctx, data, _) =>
                {
                    if (ctx.Process != null && ctx.Process.EUID != 0)
                        return -(int)Errno.EACCES;
                    var text = FsEncoding.DecodeUtf8Lossy(data).Trim();
                    if (int.TryParse(text, out var val) && val >= 0)
                    {
                        if (ctx.Scheduler != null)
                            ctx.Scheduler.PipeUserPagesSoft = val;
                        return (int)data.Length;
                    }

                    return -(int)Errno.EINVAL;
                });
        else if (_kind == ProcSysKind.Fs && name.SequenceEqual("pipe-user-pages-hard"u8))
            created = CreateFile(dir, childName, ctx => $"{ctx.Scheduler?.PipeUserPagesHard ?? 0}\n", 0x1A4,
                (ctx, data, _) =>
                {
                    if (ctx.Process != null && ctx.Process.EUID != 0)
                        return -(int)Errno.EACCES;
                    var text = FsEncoding.DecodeUtf8Lossy(data).Trim();
                    if (int.TryParse(text, out var val) && val >= 0)
                    {
                        if (ctx.Scheduler != null)
                            ctx.Scheduler.PipeUserPagesHard = val;
                        return (int)data.Length;
                    }

                    return -(int)Errno.EINVAL;
                });
        else if (_kind == ProcSysKind.Fs && name.SequenceEqual("pipe-max-size"u8))
            created = CreateFile(dir, childName, ctx => $"{ctx.Scheduler?.PipeMaxSize ?? 1048576}\n", 0x1A4,
                (ctx, data, _) =>
                {
                    if (ctx.Process != null && ctx.Process.EUID != 0)
                        return -(int)Errno.EACCES;
                    var text = FsEncoding.DecodeUtf8Lossy(data).Trim();
                    if (int.TryParse(text, out var val) && val >= 4096)
                    {
                        if (ctx.Scheduler != null)
                            ctx.Scheduler.PipeMaxSize = val;
                        return (int)data.Length;
                    }
                    return -(int)Errno.EINVAL;
                });

        if (created != null)
            dir.CacheChild(created, "ProcSysRootInode.Lookup");

        return created;
    }

    public override List<DirectoryEntry> GetEntries()
    {
        var entries = new List<DirectoryEntry>
        {
            new() { Name = ".", Ino = Ino, Type = InodeType.Directory },
            new() { Name = "..", Ino = Ino, Type = InodeType.Directory }
        };

        switch (_kind)
        {
            case ProcSysKind.Root:
                entries.Add(new DirectoryEntry { Name = "kernel", Ino = 0, Type = InodeType.Directory });
                entries.Add(new DirectoryEntry { Name = "vm", Ino = 0, Type = InodeType.Directory });
                entries.Add(new DirectoryEntry { Name = "fs", Ino = 0, Type = InodeType.Directory });
                entries.Add(new DirectoryEntry { Name = "net", Ino = 0, Type = InodeType.Directory });
                break;
            case ProcSysKind.Fs:
                entries.Add(new DirectoryEntry { Name = "pipe-max-size", Ino = 0, Type = InodeType.File });
                entries.Add(new DirectoryEntry { Name = "pipe-user-pages-soft", Ino = 0, Type = InodeType.File });
                entries.Add(new DirectoryEntry { Name = "pipe-user-pages-hard", Ino = 0, Type = InodeType.File });
                entries.Add(new DirectoryEntry { Name = "lease-break-time", Ino = 0, Type = InodeType.File });
                entries.Add(new DirectoryEntry { Name = "nr_open", Ino = 0, Type = InodeType.File });
                entries.Add(new DirectoryEntry { Name = "inotify", Ino = 0, Type = InodeType.Directory });
                break;
            case ProcSysKind.FsInotify:
                entries.Add(new DirectoryEntry { Name = "max_queued_events", Ino = 0, Type = InodeType.File });
                entries.Add(new DirectoryEntry { Name = "max_user_instances", Ino = 0, Type = InodeType.File });
                entries.Add(new DirectoryEntry { Name = "max_user_watches", Ino = 0, Type = InodeType.File });
                break;
            case ProcSysKind.Net:
                entries.Add(new DirectoryEntry { Name = "ipv4", Ino = 0, Type = InodeType.Directory });
                entries.Add(new DirectoryEntry { Name = "ipv6", Ino = 0, Type = InodeType.Directory });
                break;
            case ProcSysKind.NetIpv4:
                entries.Add(new DirectoryEntry { Name = "conf", Ino = 0, Type = InodeType.Directory });
                entries.Add(new DirectoryEntry { Name = "neigh", Ino = 0, Type = InodeType.Directory });
                entries.Add(new DirectoryEntry { Name = "fwmark_reflect", Ino = 0, Type = InodeType.File });
                entries.Add(new DirectoryEntry { Name = "tcp_fwmark_accept", Ino = 0, Type = InodeType.File });
                entries.Add(new DirectoryEntry { Name = "ip_forward", Ino = 0, Type = InodeType.File });
                entries.Add(new DirectoryEntry { Name = "tcp_default_init_rwnd", Ino = 0, Type = InodeType.File });
                entries.Add(new DirectoryEntry { Name = "ping_group_range", Ino = 0, Type = InodeType.File });
                break;
            case ProcSysKind.NetIpv6:
                entries.Add(new DirectoryEntry { Name = "conf", Ino = 0, Type = InodeType.Directory });
                entries.Add(new DirectoryEntry { Name = "neigh", Ino = 0, Type = InodeType.Directory });
                break;
            case ProcSysKind.NetIpv4Conf:
            case ProcSysKind.NetIpv4Neigh:
            case ProcSysKind.NetIpv6Conf:
            case ProcSysKind.NetIpv6Neigh:
                foreach (var iface in NetworkSysctlState.ConfInterfaces)
                    entries.Add(new DirectoryEntry { Name = iface, Ino = 0, Type = InodeType.Directory });
                break;
            case ProcSysKind.NetIpv4ConfIface:
            case ProcSysKind.NetIpv4NeighIface:
            case ProcSysKind.NetIpv6ConfIface:
            case ProcSysKind.NetIpv6NeighIface:
                if (TryGetScopedKnobs(_kind, out _, out var ifaceKnobs))
                    foreach (var knob in ifaceKnobs)
                        entries.Add(new DirectoryEntry { Name = knob, Ino = 0, Type = InodeType.File });
                break;
            case ProcSysKind.Kernel:
                entries.Add(new DirectoryEntry { Name = "core_pattern", Ino = 0, Type = InodeType.File });
                entries.Add(new DirectoryEntry { Name = "kptr_restrict", Ino = 0, Type = InodeType.File });
                entries.Add(new DirectoryEntry { Name = "hostname", Ino = 0, Type = InodeType.File });
                entries.Add(new DirectoryEntry { Name = "osrelease", Ino = 0, Type = InodeType.File });
                entries.Add(new DirectoryEntry { Name = "ostype", Ino = 0, Type = InodeType.File });
                entries.Add(new DirectoryEntry { Name = "version", Ino = 0, Type = InodeType.File });
                entries.Add(new DirectoryEntry { Name = "pid_max", Ino = 0, Type = InodeType.File });
                entries.Add(new DirectoryEntry { Name = "tainted", Ino = 0, Type = InodeType.File });
                entries.Add(new DirectoryEntry { Name = "sem", Ino = 0, Type = InodeType.File });
                break;
            case ProcSysKind.Vm:
                entries.Add(new DirectoryEntry { Name = "overcommit_memory", Ino = 0, Type = InodeType.File });
                entries.Add(new DirectoryEntry { Name = "swappiness", Ino = 0, Type = InodeType.File });
                entries.Add(new DirectoryEntry { Name = "drop_caches", Ino = 0, Type = InodeType.File });
                entries.Add(new DirectoryEntry { Name = "max_map_count", Ino = 0, Type = InodeType.File });
                break;
        }

        return entries;
    }

    private Dentry CreateDir(Dentry parent, FsName name, ProcSysKind kind, string? ifaceName = null)
    {
        var inode = new ProcSysRootInode(_sb, kind, ifaceName);
        return new Dentry(name, inode, parent, _sb);
    }

    private Dentry CreateFile(Dentry parent, FsName name, Func<ProcOpenContext, string> contentFactory,
        int mode = 0x124,
        ProcWriteHandler? writeHandler = null)
    {
        var inode = new ProcDynamicFileInode(_sb, mode, contentFactory, writeHandler);
        return new Dentry(name, inode, parent, _sb);
    }

    private static int HandleInotifySysctlWrite(ProcOpenContext context, ReadOnlySpan<byte> buffer,
        Action<int> setter, int minValue, int maxValue)
    {
        if (context.Process == null || !context.Process.HasEffectiveCapability(Process.CapabilitySysAdmin))
            return -(int)Errno.EPERM;
        var text = Encoding.UTF8.GetString(buffer).Trim();
        if (!int.TryParse(text, out var val) || val < minValue || val > maxValue)
            return -(int)Errno.EINVAL;
        setter(val);
        return buffer.Length;
    }

    private static bool TryGetChildInterfaceKind(ProcSysKind kind, out ProcSysKind childKind)
    {
        switch (kind)
        {
            case ProcSysKind.NetIpv4Conf:
                childKind = ProcSysKind.NetIpv4ConfIface;
                return true;
            case ProcSysKind.NetIpv4Neigh:
                childKind = ProcSysKind.NetIpv4NeighIface;
                return true;
            case ProcSysKind.NetIpv6Conf:
                childKind = ProcSysKind.NetIpv6ConfIface;
                return true;
            case ProcSysKind.NetIpv6Neigh:
                childKind = ProcSysKind.NetIpv6NeighIface;
                return true;
            default:
                childKind = default;
                return false;
        }
    }

    private static bool TryGetScopedKnobs(ProcSysKind kind, out string scope, out IReadOnlyList<string> knobs)
    {
        switch (kind)
        {
            case ProcSysKind.NetIpv4ConfIface:
                scope = NetworkSysctlState.ScopeIpv4Conf;
                knobs = NetworkSysctlState.ConfKnobs;
                return true;
            case ProcSysKind.NetIpv4NeighIface:
                scope = NetworkSysctlState.ScopeIpv4Neigh;
                knobs = NetworkSysctlState.NeighKnobs;
                return true;
            case ProcSysKind.NetIpv6ConfIface:
                scope = NetworkSysctlState.ScopeIpv6Conf;
                knobs = NetworkSysctlState.Ipv6ConfKnobs;
                return true;
            case ProcSysKind.NetIpv6NeighIface:
                scope = NetworkSysctlState.ScopeIpv6Neigh;
                knobs = NetworkSysctlState.NeighKnobs;
                return true;
            default:
                scope = string.Empty;
                knobs = [];
                return false;
        }
    }

    private static (int Min, int Max) GetNetworkKnobRange(string knob)
    {
        return knob switch
        {
            "accept_ra_rt_table" => (int.MinValue, int.MaxValue),
            _ => (0, int.MaxValue)
        };
    }

    /// <summary>
    ///     Network sysctls are privileged: an unprivileged write fails instead of silently
    ///     pretending the knob took effect.
    /// </summary>
    private static int HandleNetworkSysctlWrite(ProcOpenContext context, ReadOnlySpan<byte> buffer,
        int minValue, int maxValue, Action<int> setter)
    {
        if (context.Process == null || !context.Process.HasEffectiveCapabilityOrRoot(Process.CapabilityNetAdmin))
            return -(int)Errno.EACCES;
        var text = Encoding.UTF8.GetString(buffer).Trim();
        if (!int.TryParse(text, out var val) || val < minValue || val > maxValue)
            return -(int)Errno.EINVAL;
        setter(val);
        return buffer.Length;
    }

    private static int HandlePingGroupRangeWrite(ProcOpenContext context, ReadOnlySpan<byte> buffer,
        NetworkSysctlState sysctls)
    {
        if (context.Process == null || !context.Process.HasEffectiveCapabilityOrRoot(Process.CapabilityNetAdmin))
            return -(int)Errno.EACCES;
        var text = Encoding.UTF8.GetString(buffer).Trim();
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || !int.TryParse(parts[0], out var min) || !int.TryParse(parts[1], out var max))
            return -(int)Errno.EINVAL;
        if (min < 0 || max < min)
            return -(int)Errno.EINVAL;

        sysctls.PingGroupRange = (min, max);
        return buffer.Length;
    }

    private static int HandleSysctlWrite(ProcOpenContext context, ReadOnlySpan<byte> buffer,
        int minValue, int maxValue, Action<int>? setter = null)
    {
        if (context.Process == null || !context.Process.HasEffectiveCapability(Process.CapabilitySysAdmin))
            return -(int)Errno.EPERM;
        var text = Encoding.UTF8.GetString(buffer).Trim();
        if (!int.TryParse(text, out var val) || val < minValue || val > maxValue)
            return -(int)Errno.EINVAL;
        setter?.Invoke(val);
        return buffer.Length;
    }

    private static int HandleDropCachesWrite(ProcOpenContext context, ReadOnlySpan<byte> buffer, long offset)
    {
        if (offset != 0) return -(int)Errno.EINVAL;
        if (buffer.Length == 0) return -(int)Errno.EINVAL;

        var text = Encoding.UTF8.GetString(buffer).Trim();
        if (text.Length == 0) return -(int)Errno.EINVAL;
        if (!int.TryParse(text, out var mode) || mode < 0 || mode > 3) return -(int)Errno.EINVAL;

        // Linux requires CAP_SYS_ADMIN.
        if (context.Process == null || !context.Process.HasEffectiveCapability(Process.CapabilitySysAdmin))
            return -(int)Errno.EPERM;

        var shrinkMode = VfsShrinkMode.None;
        if ((mode & 0x1) != 0)
            shrinkMode |= VfsShrinkMode.PageCache;
        if ((mode & 0x2) != 0)
            shrinkMode |= VfsShrinkMode.DentryCache | VfsShrinkMode.InodeCache;

        _ = VfsShrinker.Shrink(context.SyscallManager, shrinkMode);

        return buffer.Length;
    }
}

file static class ProcNetContent
{
    public static string GenerateDev(GuestNetworkState? state)
    {
        var sb = new StringBuilder();
        sb.Append("Inter-|   Receive                                                |  Transmit\n");
        sb.Append(
            " face |bytes    packets errs drop fifo frame compressed multicast|bytes    packets errs drop fifo colls carrier compressed\n");
        if (state == null) return sb.ToString();

        foreach (var iface in state.GetInterfaces())
        {
            sb.Append($"{iface.Name,6}:");
            for (var i = 0; i < 16; i++)
                sb.Append($" {0,8}");
            sb.Append('\n');
        }

        return sb.ToString();
    }

    public static string GenerateRoute(GuestNetworkState? state)
    {
        var sb = new StringBuilder();
        sb.Append("Iface\tDestination\tGateway \tFlags\tRefCnt\tUse\tMetric\tMask\t\tMTU\tWindow\tIRTT\n");
        if (state == null) return sb.ToString();

        var interfaces = state.GetInterfaces();
        foreach (var route in state.GetRoutes())
        {
            if (route.Family != LinuxConstants.AF_INET || route.Table != LinuxConstants.RT_TABLE_MAIN) continue;

            var ifaceName = interfaces.FirstOrDefault(i => i.IfIndex == route.OutputInterfaceIndex)?.Name ?? "*";
            var flags = LinuxConstants.RTF_UP;
            if (route.Gateway != null) flags |= LinuxConstants.RTF_GATEWAY;
            if (route.DestinationPrefixLength == 32) flags |= LinuxConstants.RTF_HOST;

            var destination = route.Destination == null ? "00000000" : ToProcHex(route.Destination);
            var gateway = route.Gateway == null ? "00000000" : ToProcHex(route.Gateway);
            var mask = ToProcHex(GuestNetworkState.PrefixToNetmask(route.DestinationPrefixLength));

            sb.Append(
                $"{ifaceName}\t{destination}\t{gateway}\t{flags:X4}\t0\t0\t{route.Priority}\t{mask}\t\t0\t0\t0\n");
        }

        return sb.ToString();
    }

    public static string GenerateIfInet6()
    {
        return string.Empty;
    }

    /// <summary>/proc/net/route prints addresses as host-order hex of the little-endian word.</summary>
    private static string ToProcHex(IPAddress address)
    {
        var value = BinaryPrimitives.ReadUInt32LittleEndian(address.GetAddressBytes());
        return value.ToString("X8");
    }
}

file sealed class ProcNetDirectoryInode : Inode, IContextualDirectoryInode
{
    private readonly ProcSuperBlock _sb;

    public ProcNetDirectoryInode(ProcSuperBlock sb)
    {
        _sb = sb;
        SuperBlock = sb;
        Ino = sb.AllocateIno();
        Type = InodeType.Directory;
        Mode = 0x16D; // 0555
        SetInitialLinkCount(2, "ProcNetDirectoryInode.ctor");
        MTime = ATime = CTime = DateTime.UtcNow;
    }

    public Dentry? Lookup(FiberTask task, ReadOnlySpan<byte> name)
    {
        if (Dentries.Count == 0) return null;
        var dir = Dentries[0];
        if (dir.TryGetCachedChild(name, out var cached))
            return cached;

        var childName = FsName.FromBytes(name);
        Dentry? created = null;
        if (name.SequenceEqual("dev"u8))
            created = CreateFile(dir, childName, 0x124,
                ctx => ProcNetContent.GenerateDev(ResolveState(ctx)));
        else if (name.SequenceEqual("route"u8))
            created = CreateFile(dir, childName, 0x124,
                ctx => ProcNetContent.GenerateRoute(ResolveState(ctx)));
        else if (name.SequenceEqual("if_inet6"u8))
            created = CreateFile(dir, childName, 0x124,
                _ => ProcNetContent.GenerateIfInet6());

        if (created == null) return null;

        dir.CacheChild(created, "ProcNetDirectoryInode.Lookup.static");
        return created;
    }

    public bool RevalidateCachedChild(FiberTask task, Dentry parent, ReadOnlySpan<byte> name, Dentry cached)
    {
        return true;
    }

    public List<DirectoryEntry> GetEntries(FiberTask task)
    {
        return BuildStaticEntries();
    }

    public override Dentry? Lookup(string name)
    {
        return null;
    }

    public override bool RevalidateCachedChild(Dentry parent, ReadOnlySpan<byte> name, Dentry cached)
    {
        return false;
    }

    public override List<DirectoryEntry> GetEntries()
    {
        return BuildStaticEntries();
    }

    private List<DirectoryEntry> BuildStaticEntries()
    {
        return
        [
            new DirectoryEntry { Name = FsName.FromString("."), Ino = Ino, Type = InodeType.Directory },
            new DirectoryEntry { Name = FsName.FromString(".."), Ino = Ino, Type = InodeType.Directory },
            new DirectoryEntry { Name = FsName.FromString("dev"), Ino = 0, Type = InodeType.File },
            new DirectoryEntry { Name = FsName.FromString("route"), Ino = 0, Type = InodeType.File },
            new DirectoryEntry { Name = FsName.FromString("if_inet6"), Ino = 0, Type = InodeType.File }
        ];
    }

    private GuestNetworkState? ResolveState(ProcOpenContext context)
    {
        return (context.SyscallManager ?? _sb.SyscallManager)?.GuestNetworkState;
    }

    private Dentry CreateFile(Dentry parent, FsName name, int mode, Func<ProcOpenContext, string> contentFactory)
    {
        var inode = new ProcDynamicFileInode(_sb, mode, contentFactory);
        return new Dentry(name, inode, parent, _sb);
    }
}

file delegate int ProcWriteHandler(ProcOpenContext context, ReadOnlySpan<byte> buffer, long offset);

file sealed class ProcSelfSymlinkInode : Inode, IContextualSymlinkInode
{
    private readonly ProcSuperBlock _sb;

    public ProcSelfSymlinkInode(ProcSuperBlock sb)
    {
        _sb = sb;
        SuperBlock = sb;
        Ino = sb.AllocateIno();
        Type = InodeType.Symlink;
        Mode = 0x1FF; // 0777
        SetInitialLinkCount(1, "ProcSelfSymlinkInode.ctor");
        MTime = ATime = CTime = DateTime.UtcNow;
    }

    public byte[] Readlink(FiberTask task)
    {
        return FsEncoding.EncodeUtf8(task.Process.TGID.ToString());
    }

    public override int Readlink(out string? target)
    {
        target = null;
        return -(int)Errno.ENOENT;
    }

    public override int WriteFromHost(FiberTask? task, LinuxFile linuxFile,
        ReadOnlySpan<byte> buffer, long offset)
    {
        _ = task;
        return -(int)Errno.EPERM;
    }

    public override ValueTask<int> WriteV(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs, long offset, int flags)
    {
        return WriteVViaHostBuffer(engine, file, task, iovs, offset, flags);
    }
}

internal sealed class ProcMountsFileInode : Inode, ITaskContextBoundInode, IPollNotificationSource, ITaskWaitSource
{
    private readonly int? _pid;
    private readonly bool _mountInfo;

    internal ProcMountsFileInode(ProcSuperBlock sb, int? pid, bool mountInfo)
    {
        SuperBlock = sb;
        Ino = sb.AllocateIno();
        Type = InodeType.File;
        Mode = 0x124;
        SetInitialLinkCount(1, "ProcMountsFileInode.ctor");
        _pid = pid;
        _mountInfo = mountInfo;
    }

    public void BindTaskContext(LinuxFile file, FiberTask task)
    {
        if (file.PrivateData is MountsOpenState) return;
        var target = _pid.HasValue ? task.CommonKernel.GetProcess(_pid.Value) : task.Process;
        if (target == null || target.IsCheckpointZombie) throw new FileNotFoundException("The procfs target process has no mount namespace.");
        file.PrivateData = new MountsOpenState(target, target.Syscalls.MountNamespace, target.Syscalls.ProcessRoot);
    }

    internal bool SupportsGraphCheckpoint => _pid == null && !_mountInfo;

    internal byte[] CaptureCheckpoint(LinuxFile file)
    {
        if ((file.Flags & (FileFlags.O_PATH | FileFlags.O_ACCMODE)) != FileFlags.O_RDONLY || file.PrivateData is not MountsOpenState state ||
            !ReferenceEquals(state.Target.Syscalls.MountNamespace, state.Namespace) ||
            !ReferenceEquals(state.Target.Syscalls.ProcessRoot.Mount, state.Root.Mount) ||
            !ReferenceEquals(state.Target.Syscalls.ProcessRoot.Dentry, state.Root.Dentry) ||
            (_pid != null && _pid != state.Target.TGID) ||
            !state.Target.Threads.Any(thread => ReferenceEquals(thread.CommonKernel.GetProcess(state.Target.TGID), state.Target)))
            throw new NotSupportedException("Proc mounts open context is no longer attached to its process root.");
        lock (state.Gate)
        {
            var content = state.Content;
            if (content?.Length > 16 * 1024 * 1024) throw new NotSupportedException("Proc mounts buffer exceeds checkpoint limit.");
            var record = new byte[14 + (content?.Length ?? 0)];
            BinaryPrimitives.WriteInt32LittleEndian(record, state.Target.TGID);
            record[4] = _mountInfo ? (byte)1 : (byte)0;
            record[5] = state.SeenEvent == state.Namespace.Event ? (byte)0 : (byte)1;
            BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(6), _pid ?? 0);
            BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(10), content?.Length ?? -1);
            content?.CopyTo(record, 14);
            return record;
        }
    }

    internal void StageCheckpoint(LinuxFile file, ReadOnlySpan<byte> record)
    {
        if (file.PrivateData != null || record.Length < 14 ||
            (file.Flags & (FileFlags.O_PATH | FileFlags.O_ACCMODE)) != FileFlags.O_RDONLY)
            throw new InvalidDataException("Invalid proc mounts checkpoint.");
        var targetPid = BinaryPrimitives.ReadInt32LittleEndian(record);
        var pathPid = BinaryPrimitives.ReadInt32LittleEndian(record[6..]);
        var length = BinaryPrimitives.ReadInt32LittleEndian(record[10..]);
        if (targetPid <= 0 || pathPid < 0 || (_pid ?? 0) != pathPid || (_pid != null && _pid != targetPid) ||
            record[4] > 1 || (record[4] != 0) != _mountInfo || record[5] > 1 ||
            length < -1 || length > 16 * 1024 * 1024 || record.Length != 14 + Math.Max(length, 0))
            throw new InvalidDataException("Invalid proc mounts checkpoint state.");
        file.PrivateData = new StagedMountsState(targetPid, record[5] != 0,
            length < 0 ? null : record[14..].ToArray());
    }

    internal void BindCheckpoint(LinuxFile file, KernelScheduler scheduler)
    {
        if (file.PrivateData is not StagedMountsState staged || scheduler.GetProcess(staged.TargetPid) is not { } target)
            throw new InvalidDataException("Missing proc mounts target process.");
        var state = new MountsOpenState(target, target.Syscalls.MountNamespace, target.Syscalls.ProcessRoot)
        {
            Content = staged.Content,
            CheckpointPollDirty = staged.Changed,
            SeenEvent = staged.Changed ? unchecked(target.Syscalls.MountNamespace.Event - 1) : target.Syscalls.MountNamespace.Event
        };
        file.PrivateData = state;
    }

    internal void FinishCheckpointRestore(LinuxFile file)
    {
        if (file.PrivateData is not MountsOpenState state || state.CheckpointPollDirty is not bool dirty)
            throw new InvalidDataException("Invalid proc mounts restore state.");
        lock (state.Gate)
        {
            state.SeenEvent = dirty ? unchecked(state.Namespace.Event - 1) : state.Namespace.Event;
            state.CheckpointPollDirty = null;
        }
    }

    private sealed record StagedMountsState(int TargetPid, bool Changed, byte[]? Content);

    public override short Poll(LinuxFile file, short events)
    {
        if (file.PrivateData is not MountsOpenState state) return PollEvents.POLLERR;
        lock (state.Gate)
        {
            var current = state.Namespace.Event;
            // Linux mounts_poll consumes the sequence, independently of reads and seq_lseek.
            var changed = Interlocked.Exchange(ref state.SeenEvent, current) != current;
            return (short)(PollEvents.POLLIN | PollEvents.POLLRDNORM |
                (changed ? PollEvents.POLLPRI | PollEvents.POLLERR : 0));
        }
    }

    IDisposable IPollNotificationSource.SubscribePoll(LinuxFile file, IReadyDispatcher dispatcher,
        Func<short, bool> notify, short interests, bool exclusive)
    {
        var state = (MountsOpenState)file.PrivateData!;
        return state.Namespace.SubscribePoll(dispatcher, notify,
            (short)(interests | PollEvents.POLLERR | PollEvents.POLLHUP), exclusive);
    }

    public bool RegisterWait(LinuxFile file, FiberTask task, Action callback, short events) =>
        RegisterWaitHandle(file, task, callback, events) != null;

    public IDisposable? RegisterWaitHandle(LinuxFile file, FiberTask task, Action callback, short events)
    {
        var state = (MountsOpenState)file.PrivateData!;
        var dispatcher = new SchedulerReadyDispatcher(task.CommonKernel);
        var registration = ((IPollNotificationSource)this).SubscribePoll(file, dispatcher, _ =>
        {
            callback();
            return false;
        }, events, false);
        // Close the scan/subscribe window without calling the consuming Poll operation again.
        if (Interlocked.Read(ref state.SeenEvent) != state.Namespace.Event) dispatcher.Post(callback);
        return registration;
    }

    public override int ReadToHost(FiberTask? task, LinuxFile file, Span<byte> buffer, long offset)
    {
        if (offset < 0) return -(int)Errno.EINVAL;
        if (buffer.IsEmpty) return 0;
        if (file.PrivateData is not MountsOpenState state) return -(int)Errno.EIO;
        if (offset == 0 || state.Content == null)
            state.Content = Encoding.UTF8.GetBytes(_mountInfo
                ? ProcFsManager.GenerateMountInfo(state.Namespace, state.Root)
                : ProcFsManager.GenerateMounts(state.Namespace, state.Root));
        if (offset >= state.Content.Length) return 0;
        var count = Math.Min(buffer.Length, state.Content.Length - (int)offset);
        state.Content.AsSpan((int)offset, count).CopyTo(buffer);
        return count;
    }

    public override ValueTask<int> ReadV(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs, long offset, int flags) =>
        ReadVViaHostBuffer(engine, file, task, iovs, offset, flags);

    public override void Release(LinuxFile file)
    {
        if (file.PrivateData is MountsOpenState state) state.Dispose();
        file.PrivateData = null;
    }

    private sealed class MountsOpenState : IDisposable
    {
        internal readonly Fiberish.Core.Process Target;
        internal readonly MountNamespace Namespace;
        internal readonly PathLocation Root;
        internal readonly Lock Gate = new();
        internal long SeenEvent;
        internal bool? CheckpointPollDirty;
        internal byte[]? Content;
        private int _disposed;

        internal MountsOpenState(Fiberish.Core.Process target, MountNamespace ns, PathLocation root)
        {
            Target = target;
            Namespace = ns.Share();
            Root = root;
            root.Mount?.Get();
            root.Dentry?.Get("proc-mounts:open");
            root.Dentry?.Inode?.AcquireRef(InodeRefKind.PathPin, "proc-mounts:open");
            SeenEvent = ns.Event;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Root.Dentry?.Inode?.ReleaseRef(InodeRefKind.PathPin, "proc-mounts:close");
            Root.Dentry?.Put("proc-mounts:close");
            Root.Mount?.Put();
            Namespace.Put();
        }
    }
}

internal static class ProcStatCheckpoint
{
    internal const string Kind = "fiberish.proc.stat.v1";
    internal static bool Supports(Inode? inode) => inode is ProcDynamicFileInode { CheckpointStatPid: not null };

    internal static Dentry CreateEntry(ProcSuperBlock sb, Dentry parent, int pid)
    {
        var inode = new ProcDynamicFileInode(sb, 0x124, context =>
        {
            var process = context.Scheduler?.GetProcess(pid);
            return process == null ? string.Empty : ProcFsManager.GenerateStat(process);
        }) { CheckpointStatPid = pid };
        return new Dentry(FsName.FromString("stat"), inode, parent, sb);
    }

    internal static byte[] Capture(LinuxFile file)
    {
        if (file.OpenedInode is not ProcDynamicFileInode { CheckpointStatPid: int pid } ||
            (file.Flags & (FileFlags.O_PATH | FileFlags.O_ACCMODE)) != FileFlags.O_RDONLY ||
            file.PrivateData is not ProcOpenData data || data.Content.Length > 1_048_576 ||
            data.Context.Scheduler?.GetProcess(pid) is not { State: not (ProcessState.Zombie or ProcessState.Dead) })
            throw new NotSupportedException("Unsupported proc stat checkpoint state.");
        var record = new byte[4 + data.Content.Length];
        BinaryPrimitives.WriteInt32LittleEndian(record, pid);
        data.Content.CopyTo(record, 4);
        return record;
    }

    internal static LinuxFile OpenStaged(PathLocation procRoot, FileFlags flags, ReadOnlySpan<byte> record)
    {
        if (procRoot.Mount?.SB is not ProcSuperBlock sb || !ReferenceEquals(procRoot.Dentry, procRoot.Mount.Root) ||
            !ReferenceEquals(procRoot.Dentry?.Inode, sb.Root.Inode) || record.Length < 4 || record.Length > 1_048_580 ||
            (flags & (FileFlags.O_PATH | FileFlags.O_ACCMODE)) != FileFlags.O_RDONLY)
            throw new InvalidDataException("Invalid proc stat checkpoint.");
        int pid = BinaryPrimitives.ReadInt32LittleEndian(record);
        if (pid <= 0) throw new InvalidDataException("Invalid proc stat PID.");
        var root = procRoot.Dentry!;
        var pidName = FsName.FromString(pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (!root.TryGetCachedChild(pidName.Bytes, out var dir))
        {
            dir = new Dentry(pidName, new ProcPidDirectoryInode(sb, pid), root, sb);
            root.CacheChild(dir, "ProcStatCheckpoint.OpenStaged.pid");
        }
        if (dir.Inode is not ProcPidDirectoryInode directory || directory.Pid != pid || dir.IsMounted)
            throw new InvalidDataException("Invalid proc stat PID directory.");
        if (!dir.TryGetCachedChild("stat"u8, out var entry))
        {
            entry = CreateEntry(sb, dir, pid);
            dir.CacheChild(entry, "ProcStatCheckpoint.OpenStaged.stat");
        }
        if (entry.IsMounted || entry.Inode is not ProcDynamicFileInode { CheckpointStatPid: int entryPid } || entryPid != pid)
            throw new InvalidDataException("Invalid proc stat inode.");
        var file = new LinuxFile(new PathLocation(entry, procRoot.Mount), flags);
        file.PrivateData = new ProcOpenData(new ProcOpenContext(null, null, null, null), record[4..].ToArray());
        return file;
    }

    internal static void Bind(LinuxFile file, KernelScheduler scheduler)
    {
        if (file.OpenedInode is not ProcDynamicFileInode { CheckpointStatPid: int pid } ||
            file.PrivateData is not ProcOpenData data || data.Context.Scheduler != null ||
            scheduler.GetProcess(pid) is not { State: not (ProcessState.Zombie or ProcessState.Dead) } target)
            throw new InvalidDataException("Proc stat target is missing or not live.");
        file.PrivateData = new ProcOpenData(new ProcOpenContext(scheduler, null, target, target.Syscalls), data.Content);
    }
}

file sealed class ProcDynamicFileInode : Inode, ITaskContextBoundInode
{
    private readonly Func<ProcOpenContext, string> _contentFactory;
    private readonly ProcWriteHandler? _writeHandler;
    internal int? CheckpointStatPid { get; set; }

    public ProcDynamicFileInode(ProcSuperBlock sb, int mode, Func<ProcOpenContext, string> contentFactory,
        ProcWriteHandler? writeHandler = null)
    {
        _contentFactory = contentFactory;
        _writeHandler = writeHandler;
        SuperBlock = sb;
        Ino = sb.AllocateIno();
        Type = InodeType.File;
        Mode = mode;
        SetInitialLinkCount(1, "ProcDynamicFileInode.ctor");
        MTime = ATime = CTime = DateTime.UtcNow;
    }

    public void BindTaskContext(LinuxFile linuxFile, FiberTask task)
    {
        BindContext(linuxFile, ProcContext.FromTask(task));
    }

    public override void Open(LinuxFile linuxFile)
    {
        ATime = DateTime.UtcNow;
    }

    public override int ReadToHost(FiberTask? task, LinuxFile linuxFile, Span<byte> buffer,
        long offset)
    {
        _ = task;
        var openData = linuxFile.PrivateData as ProcOpenData;
        if (openData == null) return 0;
        if (offset < 0) return -(int)Errno.EINVAL;
        if (offset >= openData.Content.Length) return 0;

        var count = Math.Min(buffer.Length, openData.Content.Length - (int)offset);
        openData.Content.AsSpan((int)offset, count).CopyTo(buffer);
        ATime = DateTime.UtcNow;
        return count;
    }

    public override int WriteFromHost(FiberTask? task, LinuxFile linuxFile,
        ReadOnlySpan<byte> buffer, long offset)
    {
        _ = task;
        if (_writeHandler == null) return -(int)Errno.EPERM;

        var openData = linuxFile.PrivateData as ProcOpenData;
        var context = openData?.Context;
        if (context == null) return -(int)Errno.EIO;
        var rc = _writeHandler(context, buffer, offset);
        if (rc < 0) return rc;

        var refreshed = Encoding.UTF8.GetBytes(_contentFactory(context));
        linuxFile.PrivateData = new ProcOpenData(context, refreshed);
        Size = (ulong)refreshed.Length;
        MTime = CTime = DateTime.UtcNow;
        return rc;
    }

    public override ValueTask<int> ReadV(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs, long offset, int flags)
    {
        return ReadVViaHostBuffer(engine, file, task, iovs, offset, flags);
    }

    public override ValueTask<int> WriteV(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs, long offset, int flags)
    {
        return WriteVViaHostBuffer(engine, file, task, iovs, offset, flags);
    }

    private void BindContext(LinuxFile linuxFile, ProcOpenContext ctx)
    {
        var content = _contentFactory(ctx);
        var bytes = Encoding.UTF8.GetBytes(content);
        linuxFile.PrivateData = new ProcOpenData(ctx, bytes);
        Size = (ulong)bytes.Length;
    }

    public override int Truncate(long length)
    {
        if (_writeHandler != null && length == 0) return 0;
        return -(int)Errno.EPERM;
    }
}

file sealed class ProcRawDynamicFileInode : Inode, ITaskContextBoundInode
{
    private readonly Func<ProcOpenContext, byte[]> _contentFactory;

    public ProcRawDynamicFileInode(ProcSuperBlock sb, int mode, Func<ProcOpenContext, byte[]> contentFactory)
    {
        _contentFactory = contentFactory;
        SuperBlock = sb;
        Ino = sb.AllocateIno();
        Type = InodeType.File;
        Mode = mode;
        SetInitialLinkCount(1, "ProcRawDynamicFileInode.ctor");
        MTime = ATime = CTime = DateTime.UtcNow;
    }

    public void BindTaskContext(LinuxFile linuxFile, FiberTask task)
    {
        BindContext(linuxFile, ProcContext.FromTask(task));
    }

    public override void Open(LinuxFile linuxFile)
    {
        ATime = DateTime.UtcNow;
    }

    public override int ReadToHost(FiberTask? task, LinuxFile linuxFile, Span<byte> buffer,
        long offset)
    {
        _ = task;
        var openData = linuxFile.PrivateData as ProcOpenData;
        if (openData == null) return 0;
        if (offset < 0) return -(int)Errno.EINVAL;
        if (offset >= openData.Content.Length) return 0;

        var count = Math.Min(buffer.Length, openData.Content.Length - (int)offset);
        openData.Content.AsSpan((int)offset, count).CopyTo(buffer);
        ATime = DateTime.UtcNow;
        return count;
    }

    public override ValueTask<int> ReadV(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs, long offset, int flags)
    {
        return ReadVViaHostBuffer(engine, file, task, iovs, offset, flags);
    }

    private void BindContext(LinuxFile linuxFile, ProcOpenContext ctx)
    {
        var content = _contentFactory(ctx);
        linuxFile.PrivateData = new ProcOpenData(ctx, content);
        Size = (ulong)content.Length;
    }
}
