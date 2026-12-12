using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Native;

namespace Fiberish.VFS;

internal sealed class DmaHeapDeviceInode : Inode
{
    private const uint Allocate = 0xc0184800; // DMA_HEAP_IOCTL_ALLOC

    internal DmaHeapDeviceInode(SuperBlock superBlock)
    {
        SuperBlock = superBlock;
        Type = InodeType.CharDev;
        Ino = Rdev = 0xf900;
        Mode = 0x124; // 0444, as configured by Android ueventd.
        Uid = Gid = 1000;
        SetInitialLinkCount(1, "Virtual system DMA heap registration");
    }

    public override int Ioctl(LinuxFile file, FiberTask task, uint request, ulong arg)
    {
        if (request != Allocate) return -(int)Errno.ENOTTY;

        Span<byte> data = stackalloc byte[24];
        if (!task.CPU.CopyFromUser(arg, data)) return -(int)Errno.EFAULT;
        var length = BinaryPrimitives.ReadUInt64LittleEndian(data);
        var fdFlags = (FileFlags)BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
        if (length == 0 || length > long.MaxValue - LinuxConstants.PageOffsetMask ||
            BinaryPrimitives.ReadUInt32LittleEndian(data[8..]) != 0 ||
            (fdFlags & ~(FileFlags.O_ACCMODE | FileFlags.O_CLOEXEC)) != 0 ||
            BinaryPrimitives.ReadUInt64LittleEndian(data[16..]) != 0)
            return -(int)Errno.EINVAL;

        length = (length + LinuxConstants.PageOffsetMask) & ~(ulong)LinuxConstants.PageOffsetMask;
        return task.Process.Syscalls.AllocateDmaHeapBuffer(task, length, fdFlags, arg + 8);
    }

    internal static LinuxFile CreateBufferFile(LinuxFile backing, FileFlags flags)
    {
        var inode = new DmaHeapBufferInode(backing);
        var dentry = new Dentry("dmabuf:system", inode, null, inode.SuperBlock);
        return new LinuxFile(dentry, flags, backing.Mount);
    }

    internal sealed class DmaHeapBufferInode : Inode
    {
        private const uint BufferSync = 0x40086200; // DMA_BUF_IOCTL_SYNC
        private readonly LinuxFile _backing;

        internal DmaHeapBufferInode(LinuxFile backing)
        {
            _backing = backing;
            var inode = backing.OpenedInode!;
            SuperBlock = inode.SuperBlock;
            Ino = ((TmpfsSuperBlock)SuperBlock).AllocateInodeNumber();
            Size = inode.Size;
            Mode = inode.Mode;
            Uid = inode.Uid;
            Gid = inode.Gid;
            Type = InodeType.File;
            AnonymousInodeLifecycle.Initialize(this, "System DMA heap allocation");
        }

        internal LinuxFile CheckpointBacking => _backing;

        public override bool SupportsMmap => true;

        public override void Open(LinuxFile file)
        {
            base.Open(file);
            _backing.Get();
            file.PrivateData = _backing;
        }

        public override int ResolveMmapBacking(LinuxFile file, ulong length, ref long offset, out LinuxFile backing)
        {
            backing = _backing;
            return offset >= 0 && (ulong)offset <= Size && length <= Size - (ulong)offset
                ? 0 : -(int)Errno.EINVAL;
        }

        public override void Release(LinuxFile file)
        {
            base.Release(file);
            (file.PrivateData as LinuxFile)?.Close();
            AnonymousInodeLifecycle.CloseAliasesAndFinalize(this, "System DMA buffer close");
        }

        public override int Ioctl(LinuxFile file, FiberTask task, uint request, ulong arg)
        {
            if (request != BufferSync) return -(int)Errno.ENOTTY;
            Span<byte> data = stackalloc byte[8];
            if (!task.CPU.CopyFromUser(arg, data)) return -(int)Errno.EFAULT;
            var flags = BinaryPrimitives.ReadUInt64LittleEndian(data);
            if ((flags & ~7UL) != 0 || (flags & 3) == 0) return -(int)Errno.EINVAL;
            return 0; // The buffer is backed by coherent shared CPU memory.
        }
    }
}
