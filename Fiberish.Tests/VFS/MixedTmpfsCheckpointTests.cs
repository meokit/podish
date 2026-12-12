using Fiberish.Core;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public sealed class MixedTmpfsCheckpointTests
{
    [Fact]
    public void RestoresStatelessDevicesTheirAliasesAndOrdinaryFilesInFreshTree()
    {
        using var runtime = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        var type = FileSystemRegistry.Get("tmpfs")!;
        var sb = (TmpfsSuperBlock)type.CreateFileSystem(runtime.Syscalls.DeviceNumbers, runtime.Syscalls.MemoryContext).ReadSuper(type, 0, "", null);
        var root = (TmpfsInode)sb.Root.Inode!;
        var nullInode = new NullInode(sb) { Rdev = 0x0103 };
        var zeroInode = new ZeroInode(sb) { Rdev = 0x0105 };
        var random = new RandomInode(sb) { Rdev = 0x0109 };
        void Add(string name, Inode inode)
        {
            var d = new Dentry(FsName.FromString(name), inode, sb.Root, sb);
            root.RegisterChild(sb.Root, d.Name, d);
        }
        Add("null", nullInode); Add("zero", zeroInode); Add("random", random); Add("urandom", random);
        var file = new Dentry(FsName.FromString("data"), null, sb.Root, sb);
        Assert.Equal(0, root.Create(file, 420, 1, 2));
        Assert.Equal(3, file.Inode!.WriteFromHost(null, null!, "abc"u8, 0));
        var snapshot = MixedTmpfsCheckpoint.Capture(sb, MixedTmpfsCheckpoint.IdentifyStatelessDevice);
        snapshot = System.Text.Json.JsonSerializer.Deserialize<MixedTmpfsCheckpoint>(System.Text.Json.JsonSerializer.Serialize(snapshot))!;
        using var restored = snapshot.Restore(type, runtime.Syscalls.DeviceNumbers, runtime.Syscalls.MemoryContext, MixedTmpfsCheckpoint.CreateStatelessDevice);
        var restoredRoot = restored.Tree.SuperBlock.Root.Inode!;
        Assert.IsType<NullInode>(restoredRoot.Lookup("null")!.Inode);
        Assert.IsType<ZeroInode>(restoredRoot.Lookup("zero")!.Inode);
        Assert.Same(restoredRoot.Lookup("random")!.Inode, restoredRoot.Lookup("urandom")!.Inode);
        Assert.NotSame(random, restoredRoot.Lookup("random")!.Inode);
        var bytes = new byte[3];
        Assert.Equal(3, restoredRoot.Lookup("data")!.Inode!.ReadToHost(null, null!, bytes, 0));
        Assert.Equal("abc"u8.ToArray(), bytes);
        Assert.Throws<InvalidDataException>(() => snapshot.Restore(type, runtime.Syscalls.DeviceNumbers, runtime.Syscalls.MemoryContext, (_, _) => null));
        restored.Tree.SuperBlock.Put();
    }
}
