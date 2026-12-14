using Fiberish.Core;
using Fiberish.Native;
using Fiberish.SilkFS;
using Fiberish.Tests.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public sealed class OverlayDurabilityTests
{
    [Fact]
    public void SilkUpper_FsyncReportsFailedBarrierAndRetriesAfterWriteback()
    {
        using var env = new SyscallTestEnv();
        var path = Directory.CreateTempSubdirectory("overlay-durability-");
        try
        {
            var store = new FaultStore(Path.Combine(path.FullName, "live"));
            var memory = env.Sb.MemoryContext;
            using var upper = (SilkSuperBlock)new SilkFileSystem(new DeviceNumberManager(), memory)
                .ReadSuper(new FileSystemType { Name = "silkfs" }, 0, path.FullName, new SilkFsOptions
                {
                    RootPath = path.FullName, InlineThresholdBytes = 0,
                    PageCacheMode = SilkFsPageCacheMode.Software, PayloadStore = store
                });
            var overlay = new OverlayFileSystem(memoryContext: memory).ReadSuper(
                new FileSystemType { Name = "overlay" }, 0, "overlay",
                new OverlayMountOptions { Lower = env.Sb, Upper = upper });
            overlay.Get();
            try
            {
                var entry = new Dentry(FsName.FromString("data"), null, overlay.Root, overlay);
                Assert.Equal(0, overlay.Root.Inode!.Create(entry, 0x1A4, 0, 0));
                var inode = Assert.IsType<OverlayInode>(entry.Inode);
                var file = new LinuxFile(entry, FileFlags.O_RDWR, null);
                var fd = (uint)env.Sm.AllocFD(file);
                try
                {
                    using var metadata = upper.Repository.OpenMetadataSession();
                    long PublishedSize() => metadata.GetInode((long)inode.Ino)!.Value.Size;
                    Assert.Equal(4, inode.WriteFromHost(env.Task, file, "data"u8, 0));
                    store.FlushCount = 0;
                    store.FailNextFlush = true;
                    Assert.Equal(-(int)Errno.EIO, env.Invoke("SysFsync", fd));
                    Assert.Equal("data"u8.ToArray(), upper.Repository.ReadLiveInodeData((long)inode.Ino));
                    Assert.Equal(0, PublishedSize());
                    Assert.Equal(1, store.FlushCount);

                    Assert.Equal(0, env.Invoke("SysFdatasync", fd));
                    Assert.Equal(4, PublishedSize());
                    Assert.Equal(2, store.FlushCount);
                    store.FailNextFlush = true;
                    Assert.Equal(-(int)Errno.EIO, inode.FlushWritebackToDurable(file));
                    inode.Sync(file);
                    Assert.Equal(4, store.FlushCount);
                }
                finally { env.Invoke("SysClose", fd); }
            }
            finally { overlay.Put(); }
        }
        finally { path.Delete(true); }
    }

    [Fact]
    public async Task LowerOnly_AsyncBarrierPreservesPendingReplyAndDoesNotCopyUp()
    {
        using var env = new SyscallTestEnv();
        var memory = env.Sb.MemoryContext;
        var upper = new Tmpfs(memoryContext: memory).ReadSuper(new FileSystemType { Name = "tmpfs" }, 0, "", null);
        var overlay = new OverlayFileSystem(memoryContext: memory).ReadSuper(
            new FileSystemType { Name = "overlay" }, 0, "overlay",
            new OverlayMountOptions { Lower = env.Sb, Upper = upper });
        overlay.Get();
        try
        {
            var lower = new PendingInode { SuperBlock = env.Sb, Ino = 42, Type = InodeType.File };
            var entry = new Dentry(FsName.FromString("data"), lower, env.Sb.Root, env.Sb);
            var inode = new OverlayInode(overlay, entry, null);
            using var file = new LinuxFile(new Dentry(entry.Name, inode, overlay.Root, overlay), FileFlags.O_RDONLY, null);
            var pending = inode.FlushWritebackToDurableAsync(file, env.Task);
            Assert.False(pending.IsCompleted);
            Assert.Same(file, lower.File);
            Assert.Same(env.Task, lower.Caller);
            lower.Reply.SetResult(-(int)Errno.ENOSPC);
            Assert.Equal(-(int)Errno.ENOSPC, await pending);
            Assert.Null(inode.UpperInode);
        }
        finally { overlay.Put(); }
    }

    private sealed class PendingInode : Inode
    {
        public readonly TaskCompletionSource<int> Reply = new();
        public LinuxFile? File;
        public FiberTask? Caller;

        protected internal override ValueTask<int> FlushWritebackToDurableAsync(LinuxFile? linuxFile, FiberTask? task)
        {
            File = linuxFile;
            Caller = task;
            return new ValueTask<int>(Reply.Task);
        }
    }

    private sealed class FaultStore(string directory) : ISilkPayloadStore
    {
        private readonly NativeSilkPayloadStore _native = new(directory);
        public bool FailNextFlush;
        public int FlushCount;

        public ISilkOpenHandle Open(long ino, FileMode mode, FileAccess access) =>
            new Handle(_native.Open(ino, mode, access), this);
        public bool Exists(long ino) => _native.Exists(ino);
        public void Delete(long ino) => _native.Delete(ino);

        private sealed class Handle(ISilkOpenHandle inner, FaultStore store) : ISilkOpenHandle
        {
            public bool CanRead => inner.CanRead;
            public bool CanWrite => inner.CanWrite;
            public long Length => inner.Length;
            public int Read(Span<byte> buffer, long offset) => inner.Read(buffer, offset);
            public void Write(ReadOnlySpan<byte> buffer, long offset) => inner.Write(buffer, offset);
            public void SetLength(long length) => inner.SetLength(length);
            public void Dispose() => inner.Dispose();
            public void Flush()
            {
                store.FlushCount++;
                if (!store.FailNextFlush)
                {
                    inner.Flush();
                    return;
                }
                store.FailNextFlush = false;
                throw new IOException("Injected payload flush failure");
            }
        }
    }
}
