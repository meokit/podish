using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.Syscalls;

public partial class FsFdReviewRegressionTests
{
    [Theory]
    [InlineData("SysReadV", false, false)]
    [InlineData("SysPReadV", false, true)]
    [InlineData("SysPReadV2", false, true)]
    [InlineData("SysWriteV", true, false)]
    [InlineData("SysPWriteV", true, true)]
    [InlineData("SysPWriteV2", true, true)]
    public async Task VectorIoKeepsTheOpenFileWhileItsIovecFaults(string syscall, bool write, bool explicitOffset)
    {
        using var env = new TestEnv();
        var provider = new DeferredLayerContent();
        var iovec = GuestAbiFixture.EncodeIovecs(env.Engine, (DataPtr, 2));
        MapDeferredSyscallPage(env, provider, ColdAddress, iovec.Length, Protection.Read);
        var fd = env.AddFile("old-file", "old!");
        var original = env.Sm.GetFD(fd)!;
        var retained = await env.Call("SysDup", (uint)fd);
        Assert.True(retained >= 0);
        if (write) env.Write(DataPtr, "IO"u8.ToArray());

        var pending = env.Call(syscall, (uint)fd, ColdAddress, 1, explicitOffset ? 1u : 0u);
        Assert.False(pending.IsCompleted);
        Assert.Equal(0, await env.Call("SysClose", (uint)fd));
        Assert.Equal(fd, env.AddFile("new-file", "new!"));

        provider.Complete(iovec);
        Assert.Equal(2, await pending);
        Assert.Equal("new!", env.FileContents(fd));
        Assert.Equal(0, env.Sm.GetFD(fd)!.Position);
        Assert.Equal(explicitOffset ? 0 : 2, original.Position);
        if (write)
        {
            Assert.Equal(explicitOffset ? "oIO!" : "IOd!", env.FileContents(retained));
        }
        else
        {
            var bytes = new byte[2];
            Assert.True(env.Engine.CopyFromUser(DataPtr, bytes));
            Assert.Equal((explicitOffset ? "ld" : "ol"), System.Text.Encoding.ASCII.GetString(bytes));
        }
    }

    [Theory]
    [InlineData("SysPReadV2", false)]
    [InlineData("SysPWriteV2", true)]
    public async Task PReadWriteV2WithCurrentOffsetKeepTheOpenFileWhileIovecFaults(string syscall, bool write)
    {
        using var env = new TestEnv();
        var provider = new DeferredLayerContent();
        var iovec = GuestAbiFixture.EncodeIovecs(env.Engine, (DataPtr, 2));
        MapDeferredSyscallPage(env, provider, ColdAddress, iovec.Length, Protection.Read);
        var fd = env.AddFile("old-file", "old!");
        var original = env.Sm.GetFD(fd)!;
        original.Position = 1;
        var retained = await env.Call("SysDup", (uint)fd);
        Assert.True(retained >= 0);
        if (write) env.Write(DataPtr, "IO"u8.ToArray());

        var pending = env.Call(syscall, (uint)fd, ColdAddress, 1, uint.MaxValue, uint.MaxValue, 0);
        Assert.False(pending.IsCompleted);
        Assert.Equal(0, await env.Call("SysClose", (uint)fd));
        Assert.Equal(fd, env.AddFile("new-file", "new!"));

        provider.Complete(iovec);
        Assert.Equal(2, await pending);
        Assert.Equal("new!", env.FileContents(fd));
        Assert.Equal(0, env.Sm.GetFD(fd)!.Position);
        Assert.Equal(3, original.Position);
        if (write)
        {
            Assert.Equal("oIO!", env.FileContents(retained));
        }
        else
        {
            var bytes = new byte[2];
            Assert.True(env.Engine.CopyFromUser(DataPtr, bytes));
            Assert.Equal("ld", System.Text.Encoding.ASCII.GetString(bytes));
        }
    }

    [Fact]
    public async Task WriteDoesNotAwaitColdTailPageBeyondFileSizeLimit()
    {
        using var env = new TestEnv();
        var provider = new DeferredLayerContent();
        MapDeferredSyscallPage(env, provider, ColdAddress, 4, Protection.Read);
        var fd = AddAsyncWriteFile(env, []);
        Assert.True(env.Process.TrySetResourceLimit(LinuxConstants.RLIMIT_FSIZE, new ResourceLimit(4, 4)));
        env.Write(DataPtr, "ABCD"u8.ToArray());
        env.WriteIovecs((DataPtr, 4), (ColdAddress, 4));

        var pending = env.Call("SysWriteV", (uint)fd, IovPtr, 2);
        Assert.True(pending.IsCompleted);
        Assert.Equal(4, await pending);
        Assert.Equal("ABCD", env.FileContents(fd));
        Assert.Equal(0UL, env.Task.GetVisiblePendingSignals() & (1UL << ((int)Signal.SIGXFSZ - 1)));
    }

    [Theory]
    [InlineData(3, 1)]
    [InlineData(4, -(int)Errno.EFBIG)]
    public async Task WriteRechecksFileSizeLimitAfterOverlayCopyUpAndConcurrentLseek(int newOffset, int expected)
    {
        var provider = new DeferredLayerContent();
        using var env = new TestEnv(overlay: true, lower: context => MountDeferredSyscallFile(context, provider, 4));
        env.WriteString(PathPtr, "/deferred");
        var fd = await env.Call("SysOpen", PathPtr, (uint)FileFlags.O_RDWR);
        Assert.True(fd >= 0);
        Assert.True(env.Process.TrySetResourceLimit(LinuxConstants.RLIMIT_FSIZE, new ResourceLimit(4, 4)));
        env.Write(DataPtr, "XXXX"u8.ToArray());

        var pending = env.Call("SysWrite", (uint)fd, DataPtr, 4);
        Assert.False(pending.IsCompleted);
#if FIBER_NATIVE_KERNEL
        var file = env.Sm.GetFD(fd)!;
        Assert.True(file.TryBeginPosition());
        file.EndPosition();
#endif
        Assert.Equal(newOffset, await env.Call("SysLseek", (uint)fd, (uint)newOffset));
        provider.Complete("1234"u8.ToArray());

        Assert.Equal(expected, await pending);
        Assert.Equal(4, env.Sm.GetFD(fd)!.Position);
        Assert.Equal(newOffset == 3 ? "123X" : "1234", env.FileContents(fd));
        Assert.Equal(newOffset == 4, (env.Task.GetVisiblePendingSignals() & (1UL << ((int)Signal.SIGXFSZ - 1))) != 0);
    }

    [Theory]
    [InlineData(3, 1)]
    [InlineData(4, -(int)Errno.EFBIG)]
    public async Task WriteRechecksFileSizeLimitAfterSharedPositionChanges(int newOffset, int expected)
    {
        using var env = new TestEnv();
        var provider = new DeferredLayerContent();
        MapDeferredSyscallPage(env, provider, ColdAddress, 4, Protection.Read);
        var fd = AddAsyncWriteFile(env, "1234"u8);
        Assert.True(env.Process.TrySetResourceLimit(LinuxConstants.RLIMIT_FSIZE, new ResourceLimit(4, 4)));

        var pending = env.Call("SysWrite", (uint)fd, ColdAddress, 4);
        Assert.False(pending.IsCompleted);
#if FIBER_NATIVE_KERNEL
        var file = env.Sm.GetFD(fd)!;
        Assert.True(file.TryBeginPosition());
        file.EndPosition();
#endif
        Assert.Equal(newOffset, await env.Call("SysLseek", (uint)fd, (uint)newOffset));
        provider.Complete("DATA"u8.ToArray());

        Assert.Equal(expected, await pending);
        Assert.Equal(4, env.Sm.GetFD(fd)!.Position);
        Assert.Equal(newOffset == 3 ? "123D" : "1234", env.FileContents(fd));
        Assert.Equal(newOffset == 4, (env.Task.GetVisiblePendingSignals() & (1UL << ((int)Signal.SIGXFSZ - 1))) != 0);
    }

    [Fact]
    public async Task WriteRechecksALoweredFileSizeLimitAfterTheSourcePageFaults()
    {
        using var env = new TestEnv();
        var provider = new DeferredLayerContent();
        MapDeferredSyscallPage(env, provider, ColdAddress, 4, Protection.Read);
        var fd = AddAsyncWriteFile(env, []);
        Assert.True(env.Process.TrySetResourceLimit(LinuxConstants.RLIMIT_FSIZE, new ResourceLimit(4, 4)));
        var pending = env.Call("SysWrite", (uint)fd, ColdAddress, 4);
        Assert.False(pending.IsCompleted);

        Assert.True(env.Process.TrySetResourceLimit(LinuxConstants.RLIMIT_FSIZE, new ResourceLimit(2, 4)));
        provider.Complete("DATA"u8.ToArray());

        Assert.Equal(2, await pending);
        Assert.Equal("DA", env.FileContents(fd));
        Assert.Equal(2, env.Sm.GetFD(fd)!.Position);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VmspliceKeepsPipeDataWhenTheColdDestinationBecomesReadOnly(bool packet)
    {
        using var env = new TestEnv();
        var provider = new DeferredLayerContent();
        MapDeferredSyscallPage(env, provider, ColdAddress, 4, Protection.Read | Protection.Write);
        var (pipe, reader, writer) = env.AddPipe(new PipeInode(env.Scheduler, packetMode: packet));
        Assert.Equal(4, pipe.WriteFromHost(env.Task, env.Sm.GetFD(writer)!, "DATA"u8, 0));
        env.WriteIovecs((ColdAddress, 4));

        var pending = env.Call("SysVmsplice", (uint)reader, IovPtr, 1);
        Assert.False(pending.IsCompleted);
        Assert.Equal(0, await env.Call("SysMprotect", ColdAddress, GuestPageSize, (uint)Protection.Read));
        provider.Complete(new byte[4]);

        Assert.Equal(-(int)Errno.EFAULT, await pending);
        var bytes = new byte[4];
        Assert.Equal(4, pipe.ReadToHost(env.Task, env.Sm.GetFD(reader)!, bytes, 0));
        Assert.Equal("DATA"u8.ToArray(), bytes);
    }

    [Fact]
    public async Task VmspliceKeepsPipeDataWhenEarlierDestinationPageBecomesReadOnlyDuringWait()
    {
        using var env = new TestEnv();
        var provider = new DeferredLayerContent();
        Assert.Equal(ColdAddress, (uint)env.Mem.Mmap(ColdAddress, GuestPageSize, Protection.Read | Protection.Write,
            MapFlags.Fixed | MapFlags.Private | MapFlags.Anonymous, null, 0, "[hot-head]", env.Engine));
        Assert.True(env.Mem.HandleFault(ColdAddress, true, env.Engine));
        MapDeferredSyscallPage(env, provider, ColdAddress + GuestPageSize, 4, Protection.Read | Protection.Write);

        var (pipe, reader, writer) = env.AddPipe();
        Assert.Equal(4, pipe.WriteFromHost(env.Task, env.Sm.GetFD(writer)!, "DATA"u8, 0));
        env.WriteIovecs((ColdAddress + GuestPageSize - 2, 4));

        var pending = env.Call("SysVmsplice", (uint)reader, IovPtr, 1);
        Assert.False(pending.IsCompleted);
        Assert.Equal(0, await env.Call("SysMprotect", ColdAddress, GuestPageSize, (uint)Protection.Read));
        provider.Complete(new byte[4]);

        Assert.Equal(-(int)Errno.EFAULT, await pending);
        var bytes = new byte[4];
        Assert.Equal(4, pipe.ReadToHost(env.Task, env.Sm.GetFD(reader)!, bytes, 0));
        Assert.Equal("DATA"u8.ToArray(), bytes);
    }

    [Fact]
    public async Task VmspliceLeavesUnreadPipeTailWhenSecondColdIovFails()
    {
        using var env = new TestEnv();
        var provider = new DeferredLayerContent();
        MapDeferredSyscallPage(env, provider, ColdAddress, 2, Protection.Read | Protection.Write);
        var (pipe, reader, writer) = env.AddPipe();
        Assert.Equal(4, pipe.WriteFromHost(env.Task, env.Sm.GetFD(writer)!, "DATA"u8, 0));
        env.WriteIovecs((DataPtr, 2), (ColdAddress, 2));

        var pending = env.Call("SysVmsplice", (uint)reader, IovPtr, 2);
        Assert.False(pending.IsCompleted);
        Assert.Equal(0, await env.Call("SysMprotect", ColdAddress, GuestPageSize, (uint)Protection.Read));
        provider.Complete(new byte[2]);

        Assert.Equal(2, await pending);
        var prefix = new byte[2];
        Assert.True(env.Engine.CopyFromUser(DataPtr, prefix));
        Assert.Equal("DA"u8.ToArray(), prefix);
        var tail = new byte[2];
        Assert.Equal(2, pipe.ReadToHost(env.Task, env.Sm.GetFD(reader)!, tail, 0));
        Assert.Equal("TA"u8.ToArray(), tail);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LockingRechecksALoweredMemlockLimitAfterPageIo(bool all)
    {
        using var env = new TestEnv();
        env.BecomeUser();
        var provider = new DeferredLayerContent();
        MapDeferredSyscallPage(env, provider, ColdAddress, 4, Protection.Read);
        Assert.True(env.Process.TrySetResourceLimit(LinuxConstants.RLIMIT_MEMLOCK, new ResourceLimit(65536, 65536)));

        var pending = all ? env.Call("SysMlockall", 1) : env.Call("SysMlock", ColdAddress, GuestPageSize);
        Assert.False(pending.IsCompleted);
        Assert.True(env.Process.TrySetResourceLimit(LinuxConstants.RLIMIT_MEMLOCK, new ResourceLimit(1, 65536)));
        provider.Complete(new byte[4]);

        Assert.Equal(-(int)Errno.ENOMEM, await pending);
        Assert.Equal(0, env.Mem.GetTotalLockedVmBytes());
    }

    [Fact]
    public async Task MlockRechecksMemlockLimitAfterConcurrentLockDuringPageIo()
    {
        using var env = new TestEnv();
        env.BecomeUser();
        var provider = new DeferredLayerContent();
        MapDeferredSyscallPage(env, provider, ColdAddress, 4, Protection.Read);
        Assert.Equal(SecondColdAddress, (uint)env.Mem.Mmap(SecondColdAddress, 2 * GuestPageSize,
            Protection.Read | Protection.Write, MapFlags.Fixed | MapFlags.Private | MapFlags.Anonymous,
            null, 0, "[concurrent-lock]", env.Engine));
        Assert.True(env.Process.TrySetResourceLimit(LinuxConstants.RLIMIT_MEMLOCK, new ResourceLimit(2 * GuestPageSize, 2 * GuestPageSize)));

        var pending = env.Call("SysMlock", ColdAddress, GuestPageSize);
        Assert.False(pending.IsCompleted);
        Assert.Equal(0, await env.Call("SysMlock", SecondColdAddress, 2 * GuestPageSize));
        provider.Complete(new byte[4]);

        Assert.Equal(-(int)Errno.ENOMEM, await pending);
        Assert.Equal(2 * GuestPageSize, env.Mem.GetTotalLockedVmBytes());
        Assert.False((env.Mem.FindVmArea(ColdAddress)!.Flags & MapFlags.Locked) != 0);
    }

    [Fact]
    public async Task MlockallCurrentAndFutureFailureDoesNotEnableFutureLocking()
    {
        using var env = new TestEnv();
        env.BecomeUser();
        var provider = new DeferredLayerContent();
        MapDeferredSyscallPage(env, provider, ColdAddress, 4, Protection.Read);
        var totalVm = env.Mem.GetTotalVmBytes();
        Assert.True(env.Process.TrySetResourceLimit(LinuxConstants.RLIMIT_MEMLOCK,
            new ResourceLimit((ulong)totalVm, (ulong)totalVm)));

        var pending = env.Call("SysMlockall", 3); // MCL_CURRENT | MCL_FUTURE
        Assert.False(pending.IsCompleted);
        Assert.Equal(SecondColdAddress, (uint)env.Mem.Mmap(SecondColdAddress, GuestPageSize,
            Protection.Read | Protection.Write, MapFlags.Fixed | MapFlags.Private | MapFlags.Anonymous,
            null, 0, "[exceed-limit]", env.Engine));
        provider.Complete(new byte[4]);

        Assert.Equal(-(int)Errno.ENOMEM, await pending);
        Assert.False(env.Mem.LockFutureMappings);
        Assert.Equal(0, env.Mem.GetTotalLockedVmBytes());
    }

    [Fact]
    public async Task MlockallAwaitsColdMappingsAddedDuringPageIo()
    {
        using var env = new TestEnv();
        var first = new DeferredLayerContent();
        var second = new DeferredLayerContent();
        MapDeferredSyscallPage(env, first, ColdAddress, 4, Protection.Read);
        var pending = env.Call("SysMlockall", 1).AsTask();
        Assert.False(pending.IsCompleted);

        MapDeferredSyscallPage(env, second, SecondColdAddress, 4, Protection.Read);
        first.Complete(new byte[4]);
        Assert.False(pending.IsCompleted);
        second.Complete(new byte[4]);

        Assert.Equal(0, await pending);
        Assert.True(env.Mem.PageMapping.TryGet(ColdAddress, out _));
        Assert.True(env.Mem.PageMapping.TryGet(SecondColdAddress, out _));
        Assert.Equal(MapFlags.Locked, env.Mem.FindVmArea(SecondColdAddress)!.Flags & MapFlags.Locked);
    }

    [Fact]
    public async Task NowaitWriteDoesNotWaitForOverlayCopyUp()
    {
        var provider = new DeferredLayerContent();
        using var env = new TestEnv(overlay: true, lower: context => MountDeferredSyscallFile(context, provider, 4));
        env.WriteString(PathPtr, "/deferred");
        var fd = await env.Call("SysOpen", PathPtr, (uint)FileFlags.O_RDWR);
        Assert.True(fd >= 0);
        var file = env.Sm.GetFD(fd)!;
        var inode = Assert.IsType<OverlayInode>(file.OpenedInode);
        env.Write(DataPtr, "X"u8.ToArray());
        env.WriteIovecs((DataPtr, 1));

        var pending = env.Call("SysPWriteV2", (uint)fd, IovPtr, 1, 0, 0, 8);
        var completedWithoutData = pending.IsCompleted;
        provider.Complete("DATA"u8.ToArray());

        Assert.Equal(-(int)Errno.EAGAIN, await pending);
        Assert.True(completedWithoutData);
        Assert.Null(inode.UpperInode);
        Assert.Equal(1, await env.Call("SysPWriteV2", (uint)fd, IovPtr, 1, 0, 0, 8));
        Assert.Equal("XATA", env.FileContents(fd));
    }

    [Fact]
    public async Task NowaitWriteDoesNotWaitForMultiChunkOverlayCopyUp()
    {
        var provider = new SecondChunkDeferredLayerContent(64 * 1024 + 16);
        using var env = new TestEnv(overlay: true, lower: context => MountDeferredSyscallFile(context, provider, 64 * 1024 + 16));
        env.WriteString(PathPtr, "/deferred");
        var fd = await env.Call("SysOpen", PathPtr, (uint)FileFlags.O_RDWR);
        Assert.True(fd >= 0);
        var file = env.Sm.GetFD(fd)!;
        var inode = Assert.IsType<OverlayInode>(file.OpenedInode);
        env.Write(DataPtr, "X"u8.ToArray());
        env.WriteIovecs((DataPtr, 1));

        var pending = env.Call("SysPWriteV2", (uint)fd, IovPtr, 1, 0, 0, 8);
        Assert.True(pending.IsCompleted);
        Assert.Equal(-(int)Errno.EAGAIN, await pending);
        Assert.Null(inode.UpperInode);

        provider.CompleteTail();
        Assert.Equal(1, await env.Call("SysPWriteV2", (uint)fd, IovPtr, 1, 0, 0, 8));
        Assert.NotNull(inode.UpperInode);
    }

    private static int AddAsyncWriteFile(TestEnv env, ReadOnlySpan<byte> data)
    {
        var inode = new TestWritableInode { SuperBlock = env.Sm.MemfdSuperBlock, Type = InodeType.File };
        var dentry = new Dentry(FsName.FromString("limited-file"), inode, null, inode.SuperBlock);
        var file = new LinuxFile(dentry, FileFlags.O_RDWR, env.Sm.AnonMount);
        Assert.Equal(data.Length, inode.WriteFromHost(env.Task, file, data, 0));
        return env.Sm.AllocFD(file);
    }

    // Exercise the async page-by-page writer used by the browser on the native test host.
    private sealed class TestWritableInode : Inode
    {
        private readonly byte[] _bytes = new byte[16];

        public override int WriteFromHost(FiberTask? task, LinuxFile file, ReadOnlySpan<byte> buffer, long offset)
        {
            buffer.CopyTo(_bytes.AsSpan((int)offset));
            Size = Math.Max(Size, (ulong)(offset + buffer.Length));
            return buffer.Length;
        }

        public override int ReadToHost(FiberTask? task, LinuxFile file, Span<byte> buffer, long offset)
        {
            _bytes.AsSpan((int)offset, buffer.Length).CopyTo(buffer);
            return buffer.Length;
        }
    }

    private static SuperBlock MountDeferredSyscallFile(MemoryRuntimeContext context,
        IAsyncLayerContentProvider provider, int size)
    {
        var index = new LayerIndex();
        index.AddEntry(new LayerIndexEntry("/deferred", InodeType.File, 0x1B6, Size: (ulong)size));
        return new LayerFileSystem(memoryContext: context).ReadSuper(new FileSystemType { Name = "layerfs" },
            0, "deferred-syscall-test", new LayerMountOptions { Index = index, ContentProvider = provider });
    }

    private sealed class SecondChunkDeferredLayerContent(int size) : IAsyncLayerContentProvider
    {
        private readonly TaskCompletionSource _tailReady = new();

        public void CompleteTail() => _tailReady.SetResult();

        public bool TryRead(LayerIndexEntry entry, long offset, Span<byte> buffer, out int bytesRead) =>
            throw new InvalidOperationException("Mapped file used the synchronous read path.");

        public async ValueTask<int> ReadAsync(LayerIndexEntry entry, long offset, Memory<byte> buffer,
            FiberTask task, bool noWait)
        {
            if (offset > 0)
            {
                if (noWait && !_tailReady.Task.IsCompleted) return -(int)Errno.EAGAIN;
                await _tailReady.Task;
            }
            var count = Math.Min(buffer.Length, Math.Max(0, size - (int)offset));
            buffer.Span[..count].Fill((byte)'A');
            return count;
        }
    }

    private static void MapDeferredSyscallPage(TestEnv env, DeferredLayerContent provider, uint address, int size,
        Protection protection)
    {
        var sb = MountDeferredSyscallFile(env.Sm.MemoryContext, provider, size);
        using var file = new LinuxFile(sb.Root.Inode!.Lookup("deferred")!, FileFlags.O_RDONLY, env.Sm.RootMount);
        Assert.Equal(address, (uint)env.Mem.Mmap(address, GuestPageSize, protection, MapFlags.Fixed | MapFlags.Private,
            file, 0, "[deferred-syscall-test]", env.Engine));
        Assert.False(env.Mem.PageMapping.TryGet(address, out _));
    }
}
