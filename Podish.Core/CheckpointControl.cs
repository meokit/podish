using System.Text;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;

namespace Podish.Core;

// The endpoint contains no host pathname; the only operation is to request the
// checkpoint destination chosen by the host at launch.
internal sealed class CheckpointControl : Inode, IFilePrivateSnapshot
{
    private Func<int>? _request;
    private string _status = "idle\n";
    public string SnapshotKind => "podish.checkpoint-control.v1";

    private CheckpointControl(SuperBlock sb)
    {
        SuperBlock = sb;
        Type = InodeType.File;
        Ino = 0x5043;
        Mode = 0x180; // 0600
        SetInitialLinkCount(1, "checkpoint control");
    }

    internal static CheckpointControl Mount(SyscallManager syscalls)
    {
        using var source = new MountFile(syscalls.CreateDetachedTmpfsMount("podish-checkpoint-sysfs"));
        var mount = source.Mount!;
        var directory = new Dentry(FsName.FromString("podish"), null, mount.Root, mount.Root.SuperBlock);
        int rc = mount.Root.Inode!.Mkdir(directory, 0x1ed, 0, 0);
        if (rc != 0) throw new IOException($"Cannot create checkpoint control directory: {rc}.");
        var node = new CheckpointControl(mount.Root.SuperBlock);
        var name = FsName.FromString("checkpoint");
        var entry = new Dentry(name, node, directory, directory.SuperBlock);
        ((TmpfsInode)directory.Inode!).RegisterChild(directory, name, entry);
        syscalls.BindMountSubtree(mount, "podish", "/sys/podish");
        return node;
    }

    internal void SetRequest(Func<int>? request) => _request = request;
    internal void SetStatus(string value) => Volatile.Write(ref _status, value + "\n");
    public override int Truncate(long length) => length == 0 ? 0 : -(int)Errno.EINVAL;
    public override int ReadToHost(FiberTask? task, LinuxFile file, Span<byte> buffer, long offset = -1)
    {
        if (offset < 0) offset = 0;
        byte[] data = Encoding.ASCII.GetBytes(Volatile.Read(ref _status));
        if (offset >= data.Length) return 0;
        int count = Math.Min(buffer.Length, data.Length - (int)offset);
        data.AsSpan((int)offset, count).CopyTo(buffer);
        return count;
    }
    public override int WriteFromHost(FiberTask? task, LinuxFile file, ReadOnlySpan<byte> buffer, long offset = -1)
    {
        if (task == null || (task.Process.CapEffective[0] & (1u << Process.CapabilitySysAdmin)) == 0)
            return -(int)Errno.EPERM;
        if (!(buffer.SequenceEqual("1"u8) || buffer.SequenceEqual("1\n"u8))) return -(int)Errno.EINVAL;
        int rc = _request?.Invoke() ?? -(int)Errno.ENODEV;
        if (rc < 0) return rc;
        // Complete this syscall with its normal byte count, then yield the
        // current guest slice so the scheduler handles the queued checkpoint
        // before the guest can run its next instruction or exit.
        task.CPU.Yield();
        return buffer.Length;
    }
    public override ValueTask<int> ReadV(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs, long offset, int flags) => ReadVViaHostBuffer(engine, file, task, iovs, offset, flags);
    public override ValueTask<int> WriteV(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs, long offset, int flags) => WriteVViaHostBuffer(engine, file, task, iovs, offset, flags);
    public byte[] CaptureFilePrivateSnapshot(LinuxFile file) => [1];
    public void RestoreFilePrivateSnapshot(LinuxFile file, ReadOnlySpan<byte> record)
    {
        if (!record.SequenceEqual(new byte[] { 1 })) throw new InvalidDataException("Invalid checkpoint-control record.");
    }
}
