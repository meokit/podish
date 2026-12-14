using Fiberish.Native;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public sealed class TmpfsSizeLimitTests
{
    [Fact]
    public void ReadSuper_SizeOption_ParsesLimitBytes()
    {
        var fsType = new FileSystemType { Name = "tmpfs", Factory = static _ => new Tmpfs() };
        var sb = (TmpfsSuperBlock)fsType.CreateAnonymousFileSystem()
            .ReadSuper(fsType, 0, "tmpfs-size-parse", "size=64k,nosuid");

        Assert.Equal(64 * 1024, sb.SizeLimitBytes);
    }

    [Fact]
    public void WriteBeyondSizeLimit_ReturnsEnospc_AndShrinkFreesSpace()
    {
        var fsType = new FileSystemType { Name = "tmpfs", Factory = static _ => new Tmpfs() };
        var sb = (TmpfsSuperBlock)fsType.CreateAnonymousFileSystem()
            .ReadSuper(fsType, 0, "tmpfs-size-write", "size=4k");
        var root = sb.Root;
        var mount = new Mount(sb, root) { Source = "tmpfs", FsType = "tmpfs", Options = "rw,size=4k" };

        var fileDentry = new Dentry(FsName.FromString("file"), null, root, sb);
        root.Inode!.Create(fileDentry, 0x1A4, 0, 0);
        var file = new LinuxFile(fileDentry, FileFlags.O_RDWR, mount);

        var fill = new byte[LinuxConstants.PageSize];
        Assert.Equal(fill.Length, fileDentry.Inode!.WriteFromHost(null, file, fill, 0));
        Assert.Equal(LinuxConstants.PageSize, sb.UsedDataBytes);
        Assert.Equal(-(int)Errno.ENOSPC, fileDentry.Inode!.Truncate(LinuxConstants.PageSize + 1));

        Assert.Equal(-(int)Errno.ENOSPC,
            fileDentry.Inode!.WriteFromHost(null, file, new byte[] { 0x1 }, LinuxConstants.PageSize));

        Assert.Equal(0, fileDentry.Inode!.Truncate(2048));
        Assert.Equal(2048, sb.UsedDataBytes);

        var refill = new byte[2048];
        Assert.Equal(refill.Length, fileDentry.Inode!.WriteFromHost(null, file, refill, 2048));
        Assert.Equal(LinuxConstants.PageSize, sb.UsedDataBytes);
        Assert.Equal(-(int)Errno.ENOSPC,
            fileDentry.Inode!.WriteFromHost(null, file, new byte[] { 0x2 }, LinuxConstants.PageSize));
    }

    private static (TmpfsSuperBlock Sb, TmpfsInode Inode, LinuxFile Handle) Open()
    {
        var type = new FileSystemType { Name = "tmpfs", Factory = static d => new Tmpfs(d) };
        var sb = (TmpfsSuperBlock)type.CreateAnonymousFileSystem().ReadSuper(type, 0, "shmem", null);
        var entry = new Dentry(FsName.FromString("data"), null, sb.Root, sb);
        Assert.Equal(0, sb.Root.Inode!.Create(entry, 0x180, 0, 0));
        return (sb, (TmpfsInode)entry.Inode!, new LinuxFile(entry, FileFlags.O_RDWR, new Mount(sb, sb.Root)));
    }

    [Fact]
    public void SparseReadKeepsWideEofAndRejectsPageIndexWraparound()
    {
        var (sb, inode, file) = Open();
        const long far = (1L << 32) + 7;
        Assert.Equal(1, inode.WriteFromHost(null, file, [42], far));
        var bytes = new byte[16];
        Array.Fill(bytes, (byte)9);
        Assert.Equal(bytes.Length, inode.ReadToHost(null, file, bytes, 0));
        Assert.All(bytes, b => Assert.Equal(0, b));
        Assert.Equal(2, inode.ReadToHost(null, file, bytes, far - 1));
        Assert.Equal(42, bytes[1]);
        Assert.Equal(1, inode.Mapping!.PageCount);
        Assert.Equal(0, inode.WriteFromHost(null, file, [], long.MaxValue));
        const long wrap = (1L << 32) * LinuxConstants.PageSize;
        Assert.Equal(-(int)Errno.EFBIG, inode.WriteFromHost(null, file, [1], wrap));
        Assert.Equal(-(int)Errno.EFBIG, inode.Truncate(wrap));
        Assert.Equal((ulong)(far + 1), inode.Size);
        Assert.Equal(far + 1, sb.UsedDataBytes);
        Assert.Equal(0, inode.Truncate(0));
        Assert.Equal(0, sb.UsedDataBytes);
        Assert.Equal(0, inode.Mapping.PageCount);
    }

    [Fact]
    public void PageAllocationFailurePublishesOnlyWrittenPrefixAndRefundsSparseGap()
    {
        var (sb, inode, file) = Open();
        const int page = LinuxConstants.PageSize;
        Assert.Equal(1, inode.WriteFromHost(null, file, [1], 0));
        sb.MemoryContext.MemoryQuotaBytes = sb.MemoryContext.GetTotalTrackedBytes();
        Assert.Equal(1, inode.WriteFromHost(null, file, [2, 3], page - 1));
        Assert.Equal((ulong)page, inode.Size);
        Assert.Equal(page, sb.UsedDataBytes);
        Assert.Equal(-(int)Errno.ENOMEM, inode.WriteFromHost(null, file, [4], 4 * page));
        Assert.Equal(page, sb.UsedDataBytes);
        Assert.Equal(1, inode.Mapping!.PageCount);
        Assert.True(inode.Mapping.IsDirty(0));
        var bytes = new byte[2];
        Assert.Equal(1, inode.ReadToHost(null, file, bytes, page - 1));
        Assert.Equal(2, bytes[0]);
        Assert.Equal(0, inode.Truncate(0));
        Assert.Equal(0, sb.UsedDataBytes);
    }
}
