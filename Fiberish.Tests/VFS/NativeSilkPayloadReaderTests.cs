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

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "BindOwnerThreadIfNeeded")]
    private static extern void BindOwnerThreadIfNeeded(KernelScheduler scheduler);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MetadataBarrierParksOnlyItsCallerAndRetirementRestoresDirtyState(bool retire)
    {
        using var env = new SyscallTestEnv();
        using var sb = Open(env, SilkFsPageCacheMode.Auto);
        var entry = new Dentry(FsName.FromString("queued"), null, sb.Root, sb);
        Assert.Equal(0, sb.Root.Inode!.Create(entry, 0x1A4, 0, 0));
        var inode = Assert.IsType<SilkInode>(entry.Inode);
        using var file = new LinuxFile(entry, FileFlags.O_RDWR, null);
        BindOwnerThreadIfNeeded(env.Scheduler);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var batch = new SilkMetadataStore.SilkMetadataTransaction();
        batch.ClearWhiteout(1, "absent"u8);
        NativeSilkSession.Ticket? HoldExecutor()
        {
            using var gate = sb.AcquireMetadataSession(out var session);
            return session.TrySubmit(batch, () =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            });
        }

        using var barrier = HoldExecutor();
        Assert.NotNull(barrier);
        ValueTask<int> flush;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            inode.Uid = 123;
            flush = inode.FlushWritebackToDurableAsync(file, env.Task);
            Assert.False(flush.IsCompleted);
            var progressed = false;
            env.Scheduler.ScheduleFromAnyThread(() => progressed = true);
            DrainEvents(env.Scheduler);
            Assert.True(progressed);
            Assert.False(flush.IsCompleted);
            if (retire) env.Task.BeginTaskRetirement();
        }
        finally { release.Set(); }

        if (!retire)
        {
            Assert.True(SpinWait.SpinUntil(() =>
            {
                DrainEvents(env.Scheduler);
                return flush.IsCompleted;
            }, TimeSpan.FromSeconds(5)));
            Assert.Equal(0, await flush);
        }
        using var gate = sb.AcquireMetadataSession(out var current);
        if (retire)
        {
            // The queued snapshot never executed. A later flush must
            // still see the dirty inode, even without another change.
            Assert.Equal(0, current.GetInode((long)inode.Ino)!.Value.Uid);
            inode.FlushForShutdown(current);
        }
        Assert.Equal(123, current.GetInode((long)inode.Ino)!.Value.Uid);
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
    public async Task SoftwarePromotionAndDirtyClosePersistAcrossRemount()
    {
        using var env = new SyscallTestEnv();
        using (var sb = Open(env))
        {
            var entry = new Dentry(FsName.FromString("promoted"), null, sb.Root, sb);
            Assert.Equal(0, sb.Root.Inode!.Create(entry, 0x1A4, 0, 0));
            var inode = Assert.IsType<SilkInode>(entry.Inode);
            using var file = new LinuxFile(entry, FileFlags.O_RDWR, null);
            Assert.Equal(4, inode.WriteFromHost(null, null!, "keep"u8, 0));
            Assert.False(inode.SupportsAsyncRead);
            var resize = inode.ResizePayloadAsync(env.Task, 8192, default);
            Assert.False(resize.IsCompleted);
            Assert.Equal(0, await Finish(env.Scheduler, resize));
            Assert.True(inode.SupportsAsyncRead);
            Assert.Equal(4, inode.WriteFromHost(env.Task, file, "tail"u8, 8188));
            var close = inode.ClosePayloadAsync(env.Task, file);
            Assert.False(close.IsCompleted);
            Assert.Equal(0, await Finish(env.Scheduler, close));
            var bytes = Assert.IsType<byte[]>(sb.Repository.ReadLiveInodeData((long)inode.Ino));
            Assert.Equal("tail"u8.ToArray(), bytes[8188..]);
        }

        using var reopened = Open(env);
        var restored = Assert.IsType<SilkInode>(reopened.Root.Inode!.Lookup("promoted")!.Inode);
        Assert.Equal(8192UL, restored.Size);
        var expected = new byte[8192];
        "keep"u8.CopyTo(expected);
        "tail"u8.CopyTo(expected.AsSpan(8188));
        Assert.Equal(expected, reopened.Repository.ReadLiveInodeData((long)restored.Ino));
    }

    [Fact]
    public async Task QueuedMutationsPersistTheSubmittedBytesAndRemoveOnlyAfterClose()
    {
        using var env = new SyscallTestEnv();
        using var sb = Open(env);
        var store = Assert.IsAssignableFrom<ISilkAsyncPayloadStore>(sb.AsyncReader);
        const long ino = 71;
        var task = env.Task;
        Task<int> Complete(ValueTask<int> operation) => Finish(env.Scheduler, operation);

        Assert.Equal(0, await Complete(store.OpenAsync(task, ino, FileMode.CreateNew)));
        var source = "abcdef"u8.ToArray();
        var write = store.WriteAsync(task, ino, 2, source);
        Array.Fill(source, (byte)'X');
        Assert.Equal(6, await Complete(write));
        Assert.Equal(0, await Complete(store.TruncateAsync(task, ino, 5)));
        Assert.Equal(0, await Complete(store.TruncateAsync(task, ino, 7)));
        Assert.Equal(0, await Complete(store.FlushAsync(task, ino)));
        Assert.Equal(0, await Complete(store.CloseAsync(task, ino)));
        Assert.Equal("\0\0abc\0\0"u8.ToArray(), sb.Repository.ReadLiveInodeData(ino));

        Assert.Equal(0, await Complete(store.OpenAsync(task, ino, FileMode.Open)));
        var destination = new byte[12];
        Assert.Equal(5, await Complete(store.ReadAsync(task, ino, 2, destination)));
        Assert.Equal("abc\0\0"u8.ToArray(), destination[..5]);
        Assert.Equal(0, await Complete(store.CloseAsync(task, ino)));
        Assert.Equal(0, await Complete(store.RemoveAsync(task, ino)));
        Assert.False(sb.Repository.PayloadStore.Exists(ino));
    }

    [Fact]
    public async Task FailedMutationsDoNotRecreateMissingBackingOrBlockLaterRequests()
    {
        using var env = new SyscallTestEnv();
        using var sb = Open(env);
        var store = Assert.IsAssignableFrom<ISilkAsyncPayloadStore>(sb.AsyncReader);
        const long ino = 72;
        var task = env.Task;
        Task<int> Complete(ValueTask<int> operation) => Finish(env.Scheduler, operation);

        Assert.Equal(-(int)Errno.EIO, await Complete(store.WriteAsync(task, ino, 0, new byte[1])));
        Assert.Equal(-(int)Errno.EIO, await Complete(store.TruncateAsync(task, ino, 8)));
        Assert.Equal(-(int)Errno.EIO, await Complete(store.FlushAsync(task, ino)));
        Assert.False(sb.Repository.PayloadStore.Exists(ino));
        Assert.Equal(0, await Complete(store.OpenAsync(task, ino, FileMode.Create)));
        Assert.Equal(1, await Complete(store.WriteAsync(task, ino, 0, new byte[] { 42 })));
        Assert.Equal(0, await Complete(store.FlushAsync(task, ino)));
        Assert.Equal(0, await Complete(store.CloseAsync(task, ino)));
        Assert.Equal(new byte[] { 42 }, sb.Repository.ReadLiveInodeData(ino));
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
        using var transport = new NativeHostIoTransport((request, bytes) =>
        {
            using var handle = store.Open(request.Ino, FileMode.Open, FileAccess.Read);
            return handle.Read(bytes, request.Offset);
        });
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
