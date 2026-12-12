using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public sealed class DmaHeapCheckpointTests
{
    [Fact]
    public void BufferAndMappingsShareRestoredDetachedBacking()
    {
        using var source = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        using var backing = source.MemoryContext.CreateDmaHeapBackingFile(8192, FileFlags.O_RDWR, 101, 202, source.Syscalls.AnonMount);
        using var buffer = DmaHeapDeviceInode.CreateBufferFile(backing, FileFlags.O_RDWR);
        var sourceInode = Assert.IsType<TmpfsInode>(backing.OpenedInode);
        Assert.Equal(4, sourceInode.BackendWrite(null, [1, 2, 3, 4], 4097));
        buffer.OpenedInode!.Uid = 303; buffer.OpenedInode.Gid = 404; buffer.OpenedInode.Mode = 0x180;
        var inodeState = TmpfsCheckpoint.CaptureDetached(sourceInode);
        var state = DmaHeapCheckpoint.Capture(buffer.OpenedInode, file => { Assert.Same(backing, file); return 7; }, true);
        state = System.Text.Json.JsonSerializer.Deserialize<DmaHeapBufferCheckpoint>(System.Text.Json.JsonSerializer.Serialize(state))!;
        Assert.Throws<NotSupportedException>(() => DmaHeapCheckpoint.Capture(buffer.OpenedInode, _ => 7, false));
        using var target = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        var restoredBackingInode = TmpfsCheckpoint.RestoreDetached((TmpfsSuperBlock)target.Syscalls.MemfdSuperBlock, inodeState);
        using var restoredBacking = new LinuxFile(new Dentry("dma-backing", restoredBackingInode, null, restoredBackingInode.SuperBlock), FileFlags.O_RDWR, target.Syscalls.AnonMount);
        restoredBackingInode.ReleaseRef(InodeRefKind.KernelInternal, "TmpfsCheckpoint.restore");
        var restoredInode = DmaHeapCheckpoint.Restore(state, id => id == 7 ? restoredBacking : throw new InvalidDataException());
        using var restored = new LinuxFile(new Dentry("dmabuf:system", restoredInode, null, restoredInode.SuperBlock), FileFlags.O_RDWR, target.Syscalls.AnonMount);
        using var anotherDescription = new LinuxFile(new Dentry("dmabuf:system", restoredInode, null, restoredInode.SuperBlock), FileFlags.O_RDWR, target.Syscalls.AnonMount);
        long offset = 4096;
        Assert.Equal(0, restoredInode.ResolveMmapBacking(restored, 4096, ref offset, out var mapped));
        Assert.Same(restoredBacking, mapped);
        Assert.Equal(303, restoredInode.Uid); Assert.Equal(404, restoredInode.Gid); Assert.Equal(8192UL, restoredInode.Size);
        var data = new byte[4]; Assert.Equal(4, mapped.OpenedInode!.ReadToHost(null, mapped, data, 4097));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, data);
        Assert.Equal(1, restoredBackingInode.BackendWrite(null, [9], 4098));
        Assert.Equal(4, mapped.OpenedInode.ReadToHost(null, mapped, data, 4097)); Assert.Equal(9, data[1]);
        offset = 4096; Assert.Equal(-(int)Errno.EINVAL, restoredInode.ResolveMmapBacking(restored, 8192, ref offset, out _));
        state.Size = 4096;
        Assert.Throws<InvalidDataException>(() => DmaHeapCheckpoint.Restore(state, _ => restoredBacking));
    }
}
