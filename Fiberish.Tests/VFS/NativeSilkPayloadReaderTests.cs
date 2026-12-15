#if FIBER_NATIVE_KERNEL
using System.Runtime.CompilerServices;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.SilkFS;
using Fiberish.Tests.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

[Collection("BrowserSchedulerHost")]
public sealed class NativeSilkPayloadReaderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("native-silk-").FullName;

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "DrainEvents")]
    private static extern bool DrainEvents(KernelScheduler scheduler);

    private static async Task<int> Finish(KernelScheduler scheduler, ValueTask<int> pending)
    {
        var deadline = Environment.TickCount64 + 5000;
        while (!pending.IsCompleted && Environment.TickCount64 < deadline)
        {
            DrainEvents(scheduler);
            if (!pending.IsCompleted) await Task.Delay(1);
        }
        Assert.True(pending.IsCompleted);
        return await pending;
    }

    private SilkSuperBlock Open(SyscallTestEnv env, SilkFsPageCacheMode mode = SilkFsPageCacheMode.Software)
    {
        var options = new SilkFsOptions { RootPath = _root, InlineThresholdBytes = 4096, PageCacheMode = mode };
        return (SilkSuperBlock)new SilkFileSystem(new DeviceNumberManager(), env.Sb.MemoryContext)
            .ReadSuper(new FileSystemType { Name = "silkfs" }, 0, _root, options);
    }

    [Fact]
    public async Task SoftwareColdReadUsesSchedulerAndResidentRetryNeedsNoWorker()
    {
        using var env = new SyscallTestEnv();
        using var sb = Open(env);
        var entry = new Dentry(FsName.FromString("external"), null, sb.Root, sb);
        Assert.Equal(0, sb.Root.Inode!.Create(entry, 0x1A4, 0, 0));
        var inode = Assert.IsType<SilkInode>(entry.Inode);
        Assert.False(inode.SupportsAsyncRead);
        Assert.Equal(0, inode.Truncate(4099));
        Assert.True(inode.SupportsAsyncRead);
        using (var handle = sb.Repository.PayloadStore.Open((long)inode.Ino, FileMode.Open, FileAccess.Write))
            handle.Write("ABCDE"u8, 4094);
        using var file = new LinuxFile(entry, FileFlags.O_RDWR, null);
        var bytes = new byte[5];
        Assert.Equal(-(int)Errno.EAGAIN, await inode.ReadToHostAsync(env.Task, file, bytes, 4094, noWait: true));
        var cold = inode.ReadToHostAsync(env.Task, file, bytes, 4094);
        Assert.False(cold.IsCompleted);
        Assert.Equal(new byte[5], bytes);
        Assert.Equal(5, await Finish(env.Scheduler, cold));
        Assert.Equal("ABCDE"u8.ToArray(), bytes);
        Array.Clear(bytes);
        var hot = inode.ReadToHostAsync(env.Task, file, bytes, 4094, noWait: true);
        Assert.True(hot.IsCompletedSuccessfully);
        Assert.Equal(5, await hot);
        Assert.Equal("ABCDE"u8.ToArray(), bytes);
    }

    [Theory]
    [InlineData(SilkFsPageCacheMode.HostMapped)]
    [InlineData(SilkFsPageCacheMode.Auto)]
    public void OnlySoftwareModeCreatesAQueue(SilkFsPageCacheMode mode)
    {
        using var env = new SyscallTestEnv();
        using var sb = Open(env, mode);
        Assert.Null(sb.AsyncReader);
    }

    [Fact]
    public async Task FailedHostOpenReturnsIoErrorAndRetryReadsTheSameVolume()
    {
        using var env = new SyscallTestEnv();
        using var sb = Open(env);
        var reader = Assert.IsType<NativeSilkPayloadReader>(sb.AsyncReader);
        byte[] destination = [1, 2, 3];
        var missing = reader.ReadAsync(env.Task, 99, 0, destination);
        Assert.Equal(-(int)Errno.EIO, await Finish(env.Scheduler, missing));
        Assert.Equal(new byte[] { 1, 2, 3 }, destination);
        using (var file = sb.Repository.PayloadStore.Open(99, FileMode.CreateNew, FileAccess.Write))
            file.Write("Z"u8, 0);
        var retry = reader.ReadAsync(env.Task, 99, 0, destination);
        Assert.Equal(1, await Finish(env.Scheduler, retry));
        Assert.Equal(new byte[] { (byte)'Z', 2, 3 }, destination);
    }

    [Fact]
    public async Task ClosingVolumeBeforeSchedulerDeliveryDiscardsWorkerBytes()
    {
        using var env = new SyscallTestEnv();
        using var sb = Open(env);
        using (var file = sb.Repository.PayloadStore.Open(11, FileMode.CreateNew, FileAccess.Write))
            file.Write("Z"u8, 0);
        byte[] destination = [1];
        var pending = sb.AsyncReader!.ReadAsync(env.Task, 11, 0, destination);
        Assert.False(pending.IsCompleted);
        sb.Dispose();
        Assert.Equal(-(int)Errno.EIO, await Finish(env.Scheduler, pending));
        Assert.Equal(1, destination[0]);
    }

    [Fact]
    public void CancellationKeepsWorkerBudgetUntilOwnerConsumesTheCompletion()
    {
        using var scheduler = new KernelScheduler();
        var store = new NativeSilkPayloadStore(_root);
        using (var file = store.Open(7, FileMode.CreateNew, FileAccess.Write))
            file.Write("Z"u8, 0);
        using var transport = new NativeSilkPayloadReader(store);
        var request = new NativeIoQueue.Submission(1, 1, 7, 0, (int)HostIoOperation.Read);
        for (var id = 1; id <= NativeIoQueue.Depth; id++)
        {
            Assert.Equal(0, transport.Begin(scheduler, request with { Id = id }, default));
            transport.Cancel(id);
        }

        var next = request with { Id = NativeIoQueue.Depth + 1 };
        Assert.Equal(-(int)Errno.EAGAIN, transport.Begin(scheduler, next, default));
        Assert.True(SpinWait.SpinUntil(() => DrainEvents(scheduler), 5000));
        Assert.Equal(0, transport.Begin(scheduler, next, default));
        var destination = new byte[1];
        Assert.True(SpinWait.SpinUntil(() =>
        {
            DrainEvents(scheduler);
            return transport.Poll(next.Id, destination) == 1;
        }, 5000));
        Assert.Equal((byte)'Z', destination[0]);
        Assert.True(transport.CompletedAt(next.Id) > 0);
        Assert.Equal(-(int)Errno.EIO, transport.Poll(1, destination));
        Assert.Equal(-(int)Errno.EIO, transport.Poll(next.Id, destination));
    }

    public void Dispose() => Directory.Delete(_root, true);
}
#endif
