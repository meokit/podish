using Fiberish.Core;
using Fiberish.Native;
using Fiberish.SilkFS;
using Fiberish.Tests.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public sealed class SilkAsyncMutationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("silk-async-").FullName;
    private readonly Store _store;

    public SilkAsyncMutationTests() => _store = new Store(Path.Combine(_root, "live"));

    private SilkSuperBlock Mount(SyscallTestEnv env, int threshold = 0)
    {
        var options = new SilkFsOptions
        {
            RootPath = _root, InlineThresholdBytes = threshold, QuotaBytes = 16384,
            PageCacheMode = SilkFsPageCacheMode.Software, PayloadStore = _store
        };
        return (SilkSuperBlock)new SilkFileSystem(new DeviceNumberManager(), env.Sb.MemoryContext)
            .ReadSuper(new FileSystemType { Name = "silkfs" }, 0, _root, options);
    }

    private static LinuxFile Create(SilkSuperBlock sb, out SilkInode inode)
    {
        var entry = new Dentry(FsName.FromString("file"), null, sb.Root, sb);
        Assert.Equal(0, sb.Root.Inode!.Create(entry, 0x1A4, 0, 0));
        inode = Assert.IsType<SilkInode>(entry.Inode);
        return new LinuxFile(entry, FileFlags.O_RDWR, null);
    }

    [Fact]
    public async Task ShortWritesResumeAtTheUnwrittenSuffixBeforeFlush()
    {
        using var env = new SyscallTestEnv();
        using var sb = Mount(env);
        using var file = Create(sb, out var inode);
        Assert.Equal(0, await inode.OpenPayloadAsync(env.Task, file));
        _store.MaxWrite = 3;
        Assert.Equal(8, inode.WriteFromHost(env.Task, file, "abcdefgh"u8, 0));
        Assert.Equal(0, await inode.SyncPayloadAsync(env.Task, file));
        Assert.Equal(new long[] { 0, 3, 6 }, _store.WriteOffsets);
        Assert.Equal(1, _store.Flushes);
        Assert.Equal("abcdefgh"u8.ToArray(), sb.Repository.ReadLiveInodeData((long)inode.Ino));
        Assert.Equal(0, await inode.ClosePayloadAsync(env.Task, file));
    }

    [Fact]
    public async Task RedirtyDuringQueuedWriteRepeatsOnlyTheChangedPage()
    {
        using var env = new SyscallTestEnv();
        using var sb = Mount(env);
        using var file = Create(sb, out var inode);
        using var metadata = sb.Repository.OpenMetadataSession();
        Assert.Equal(4, inode.WriteFromHost(env.Task, file, "DATA"u8, 0));
        var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _store.NextWrite = gate;
        var sync = inode.SyncPayloadAsync(env.Task, file);
        Assert.False(sync.IsCompleted);
        Assert.Equal(0, metadata.GetInode((long)inode.Ino)!.Value.Size);
        Assert.Equal(4, inode.WriteFromHost(env.Task, file, "new!"u8, 0));
        gate.SetResult(4);
        Assert.Equal(0, await sync);
        Assert.Equal(1, _store.Flushes);
        Assert.Equal(new long[] { 0, 0 }, _store.WriteOffsets);
        Assert.Equal(4, metadata.GetInode((long)inode.Ino)!.Value.Size);
        Assert.Equal("new!"u8.ToArray(), sb.Repository.ReadLiveInodeData((long)inode.Ino));
    }

    [Fact]
    public async Task DelayedWriteFailureLeavesDirtyDataAndUnpublishedSizeForRetry()
    {
        using var env = new SyscallTestEnv();
        using var sb = Mount(env);
        using var file = Create(sb, out var inode);
        using var metadata = sb.Repository.OpenMetadataSession();
        Assert.Equal(4, inode.WriteFromHost(env.Task, file, "DATA"u8, 0));
        var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _store.NextWrite = gate;
        var sync = inode.SyncPayloadAsync(env.Task, file);
        Assert.False(sync.IsCompleted);
        Assert.Equal(0, metadata.GetInode((long)inode.Ino)!.Value.Size);
        gate.SetResult(-(int)Errno.ENOSPC);
        Assert.Equal(-(int)Errno.ENOSPC, await sync);
        Assert.Equal(0, _store.Flushes);
        Assert.Equal(0, metadata.GetInode((long)inode.Ino)!.Value.Size);
        Assert.Equal(0, await inode.SyncPayloadAsync(env.Task, file));
        Assert.Equal(new long[] { 0, 0 }, _store.WriteOffsets);
        Assert.Equal(4, metadata.GetInode((long)inode.Ino)!.Value.Size);
        Assert.Equal("DATA"u8.ToArray(), sb.Repository.ReadLiveInodeData((long)inode.Ino));
    }

    [Fact]
    public async Task FailedFlushRetriesDurabilityWithoutReplayingCompletedWrite()
    {
        using var env = new SyscallTestEnv();
        using var sb = Mount(env);
        using var file = Create(sb, out var inode);
        using var metadata = sb.Repository.OpenMetadataSession();
        Assert.Equal(4, inode.WriteFromHost(env.Task, file, "DATA"u8, 0));
        _store.FailFlush = true;
        Assert.Equal(-(int)Errno.EIO, await inode.SyncPayloadAsync(env.Task, file));
        Assert.Equal(0, metadata.GetInode((long)inode.Ino)!.Value.Size);
        _store.FailFlush = false;
        Assert.Equal(0, await inode.SyncPayloadAsync(env.Task, file));
        Assert.Single(_store.WriteOffsets);
        Assert.Equal(2, _store.Flushes);
        Assert.Equal(4, metadata.GetInode((long)inode.Ino)!.Value.Size);
    }

    [Theory]
    [InlineData(4096)]
    [InlineData(12288)]
    public async Task FailedTruncatePreservesSizeAndCharge(long target)
    {
        using var env = new SyscallTestEnv();
        using var sb = Mount(env);
        using var file = Create(sb, out var inode);
        Assert.Equal(0, await inode.ResizePayloadAsync(env.Task, 8192, default));
        _store.FailTruncate = true;
        Assert.Equal(-(int)Errno.EIO, await inode.ResizePayloadAsync(env.Task, target, default));
        Assert.Equal(8192UL, inode.Size);
        Assert.Equal(8192, sb.UsedBytes);
        Assert.Equal(8192, sb.Repository.ReadLiveInodeData((long)inode.Ino)?.Length);
        _store.FailTruncate = false;
        Assert.Equal(0, await inode.ResizePayloadAsync(env.Task, target, default));
        Assert.Equal((ulong)target, inode.Size);
        Assert.Equal(target, sb.UsedBytes);
    }

    [Fact]
    public async Task FailedPromotionKeepsInlineBytesAndQuotaUntilDurableRetry()
    {
        using var env = new SyscallTestEnv();
        using var sb = Mount(env, threshold: 4);
        using var file = Create(sb, out var inode);
        using var metadata = sb.Repository.OpenMetadataSession();
        var ino = (long)inode.Ino;
        Assert.Equal(4, inode.WriteFromHost(null, null!, "keep"u8, 0));
        _store.FailFlush = true;
        Assert.Equal(-(int)Errno.EIO, await inode.ResizePayloadAsync(env.Task, 8, default));
        Assert.False(inode.SupportsAsyncRead);
        Assert.Equal(4UL, inode.Size);
        Assert.Equal(4, sb.UsedBytes);
        Assert.Equal("keep"u8.ToArray(), metadata.GetInlineData(ino));
        _store.FailFlush = false;
        Assert.Equal(0, await inode.ResizePayloadAsync(env.Task, 8, default));
        Assert.True(inode.SupportsAsyncRead);
        Assert.Null(metadata.GetInlineData(ino));
        Assert.Equal(8, sb.UsedBytes);
        Assert.Equal("keep\0\0\0\0"u8.ToArray(), sb.Repository.ReadLiveInodeData(ino));
    }

    private sealed class Store(string directory) : ISilkPayloadStore, ISilkAsyncPayloadStore
    {
        private readonly NativeSilkPayloadStore _disk = new(directory);
        internal readonly List<long> WriteOffsets = [];
        internal TaskCompletionSource<int>? NextWrite;
        internal int MaxWrite = int.MaxValue;
        internal int Flushes;
        internal bool FailFlush, FailTruncate;

        public ISilkOpenHandle Open(long ino, FileMode mode, FileAccess access) => _disk.Open(ino, mode, access);
        public bool Exists(long ino) => _disk.Exists(ino);
        public void Delete(long ino) => _disk.Delete(ino);

        public ValueTask<int> OpenAsync(FiberTask task, long ino, FileMode mode)
        {
            using var handle = Open(ino, mode, FileAccess.ReadWrite);
            return ValueTask.FromResult(0);
        }

        public ValueTask<int> ReadAsync(FiberTask task, long ino, long offset, Memory<byte> destination)
        {
            using var handle = Open(ino, FileMode.Open, FileAccess.Read);
            return ValueTask.FromResult(handle.Read(destination.Span, offset));
        }

        public ValueTask<int> WriteAsync(FiberTask task, long ino, long offset, ReadOnlyMemory<byte> source)
        {
            WriteOffsets.Add(offset);
            if (NextWrite is { } gate)
            {
                NextWrite = null;
                return new ValueTask<int>(gate.Task);
            }
            using var handle = Open(ino, FileMode.Open, FileAccess.Write);
            var count = Math.Min(MaxWrite, source.Length);
            handle.Write(source.Span[..count], offset);
            return ValueTask.FromResult(count);
        }

        public ValueTask<int> TruncateAsync(FiberTask task, long ino, long length)
        {
            if (FailTruncate) return ValueTask.FromResult(-(int)Errno.EIO);
            using var handle = Open(ino, FileMode.Open, FileAccess.Write);
            handle.SetLength(length);
            return ValueTask.FromResult(0);
        }

        public ValueTask<int> FlushAsync(FiberTask task, long ino)
        {
            Flushes++;
            if (FailFlush) return ValueTask.FromResult(-(int)Errno.EIO);
            using var handle = Open(ino, FileMode.Open, FileAccess.Write);
            handle.Flush();
            return ValueTask.FromResult(0);
        }

        public ValueTask<int> RemoveAsync(FiberTask task, long ino)
        {
            Delete(ino);
            return ValueTask.FromResult(0);
        }

        public ValueTask<int> CloseAsync(FiberTask task, long ino) => ValueTask.FromResult(0);
    }

    public void Dispose() => Directory.Delete(_root, true);
}
