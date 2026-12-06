using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Xunit;
using Podish.Core;

namespace Fiberish.Tests.VFS;

public class PersistentIndexedVolumeTests
{
    private sealed class TestStorage(byte[]? initial = null) : IPersistentVolumeStorage
    {
        private byte[] bytes = initial?.ToArray() ?? [];
        public bool Disposed { get; private set; }
        public bool TearNextHeader { get; set; }
        public long Length => bytes.Length;
        public long BytesWritten { get; private set; }
        public long Writes { get; private set; }
        public long Flushes { get; private set; }
        public byte[] Snapshot() => bytes.ToArray();

        public int Read(long offset, Span<byte> target)
        {
            if (offset >= bytes.Length) return 0;
            var count = Math.Min(target.Length, bytes.Length - (int)offset);
            bytes.AsSpan((int)offset, count).CopyTo(target);
            return count;
        }

        public void Write(long offset, ReadOnlySpan<byte> source)
        {
            var tear = TearNextHeader && offset < 8192;
            if (tear)
            {
                source = source[..Math.Min(source.Length, 32)];
                TearNextHeader = false;
            }
            if (offset + source.Length > bytes.Length)
                Array.Resize(ref bytes, checked((int)offset + source.Length));
            source.CopyTo(bytes.AsSpan((int)offset));
            BytesWritten += source.Length;
            Writes++;
            if (tear) throw new PersistentVolumeIOException((int)Errno.EIO, "Injected torn header");
        }

        public void Flush() => Flushes++;
        public void Dispose() => Disposed = true;
    }

    private static PersistentIndexedSuperBlock Open(MemoryRuntimeContext memory, TestStorage storage, long quota = 0) =>
        PersistentIndexedSuperBlock.Open(new DeviceNumberManager(), memory, storage, quota);

    private static Dentry File(Dentry root, ReadOnlySpan<byte> name)
    {
        var dentry = new Dentry(FsName.FromBytes(name), null, root, root.SuperBlock);
        Assert.Equal(0, root.Inode!.Create(dentry, 0x180, 1234, 2345));
        return dentry;
    }

    [Fact]
    public void Profile_CountersMatchAdapterWritesAndFlushes()
    {
        using var storage = new TestStorage();
        using var memory = new MemoryRuntimeContext();
        var sb = PersistentIndexedSuperBlock.Open(new DeviceNumberManager(), memory, storage,
            quotaBytes: 16384, enableProfile: true);
        sb.Get();
        try
        {
            Assert.Equal(1, sb.GetProfileSnapshot()!.Value.CommitSuccesses);
            var file = File(sb.Root, "file"u8);
            var mount = new Mount(sb, sb.Root);
            var handle = new LinuxFile(file, FileFlags.O_RDWR, mount);
            try
            {
                Assert.Equal(5, file.Inode!.WriteFromHost(null, handle, "hello"u8, 0));
                Assert.Equal(0, sb.Commit());
                var profile = sb.GetProfileSnapshot()!.Value;
                Assert.Equal(2, profile.CommitAttempts);
                Assert.Equal(2, profile.CommitSuccesses);
                Assert.Equal(4096L, profile.PayloadWriteBytes);
                Assert.Equal(384L, profile.HeaderWriteBytes);
                Assert.Equal(storage.BytesWritten, profile.MetadataWriteBytes + profile.PayloadWriteBytes + profile.HeaderWriteBytes);
                Assert.Equal(storage.Writes, profile.WriteCalls);
                Assert.Equal(storage.Flushes, profile.FlushCalls);
                Assert.True(profile.QuotaScans >= 1);
                Assert.Contains("PODISH_VOLUME_PROFILE", profile.ToReportLine());
            }
            finally
            {
                handle.Close();
                mount.Put();
            }
        }
        finally { sb.Put(); }
    }

    [Fact]
    public void Remount_PreservesInodesLinksBytesAndQuota()
    {
        var storage = new TestStorage();
        ulong ino;
        using (var memory = new MemoryRuntimeContext())
        {
            var sb = Open(memory, storage, quota: 16384);
            var mount = new Mount(sb, sb.Root);
            var file = File(sb.Root, [0xff, (byte)'a']);
            ino = file.Inode!.Ino;
            Assert.Equal(0, file.Inode.SetXAttr("user.demo", "xattr"u8, 0));
            var handle = new LinuxFile(file, FileFlags.O_RDWR, mount);
            Assert.Equal(5, file.Inode.WriteFromHost(null, handle, "hello"u8, 4094));
            Assert.Equal(2, file.Inode.WriteFromHost(null, handle, "XY"u8, 4095));
            Assert.Equal(0, file.Inode.Truncate(4097));
            Assert.Equal(0, file.Inode.Truncate(8192));
            var alias = new Dentry(FsName.FromString("hardlink"), null, sb.Root, sb);
            Assert.Equal(0, sb.Root.Inode!.Link(alias, file.Inode));
            Assert.Equal(0, sb.Root.Inode.Rename([0xff, (byte)'a'], sb.Root.Inode, "renamed"u8));
            var sym = new Dentry(FsName.FromString("symlink"), null, sb.Root, sb);
            Assert.Equal(0, sb.Root.Inode.Symlink(sym, "renamed"u8.ToArray(), 1234, 2345));
            Assert.Equal(0, sb.Commit());
            Assert.Equal(8192, sb.UsedBytes);
            Assert.Equal(-(int)Errno.ENOSPC, file.Inode.Truncate(16385));
            handle.Close();
            mount.Put();
            Assert.True(storage.Disposed);
        }
        using (var memory = new MemoryRuntimeContext())
        {
            var reopened = new TestStorage(storage.Snapshot());
            var sb = Open(memory, reopened, quota: 16384);
            var mount = new Mount(sb, sb.Root);
            var file = sb.Root.Inode!.Lookup("renamed")!;
            Assert.Same(file.Inode, sb.Root.Inode.Lookup("hardlink")!.Inode);
            Assert.Equal(ino, file.Inode!.Ino);
            Assert.Equal(2, file.Inode.LinkCount);
            Assert.Equal(1234, file.Inode.Uid);
            Assert.Equal(2345, file.Inode.Gid);
            Assert.Equal(0x180, file.Inode.Mode);
            Assert.Equal(0, sb.Root.Inode.Lookup("symlink")!.Inode!.Readlink(out byte[]? target));
            Assert.Equal("renamed"u8.ToArray(), target);
            var attr = new byte[5];
            Assert.Equal(5, file.Inode.GetXAttr("user.demo", attr));
            Assert.Equal("xattr"u8.ToArray(), attr);
            var rf = new LinuxFile(file, FileFlags.O_RDONLY, mount);
            var data = new byte[10];
            Assert.Equal(10, file.Inode.ReadToHost(null, rf, data, 4092));
            Assert.Equal(new byte[] { 0, 0, (byte)'h', (byte)'X', (byte)'Y', 0, 0, 0, 0, 0 }, data);
            Assert.Equal(0, sb.Root.Inode.Unlink("renamed"));
            Assert.Equal(0, sb.Root.Inode.Unlink("hardlink"));
            Assert.Equal(10, rf.OpenedInode!.ReadToHost(null, rf, data, 4092));
            Assert.Equal(8192, sb.UsedBytes);
            rf.Close();
            Assert.Equal(0, sb.UsedBytes);
            mount.Put();
        }
    }

    [Fact]
    public void StoppedInboxImport_RejectsDuplicateNoncomponentAndQuota()
    {
        using var storage = new TestStorage();
        using var memory = new MemoryRuntimeContext();
        var sb = Open(memory, storage, quota: 8);
        sb.Get();
        try
        {
            using var upload = new TestStorage("payload"u8.ToArray());
            DataVolumeInbox.ImportFile(sb, "app.txt", upload);
            Assert.Throws<IOException>(() => DataVolumeInbox.ImportFile(sb, "app.txt", new TestStorage()));
            Assert.Throws<ArgumentException>(() => DataVolumeInbox.ImportFile(sb, "../file", upload));
            Assert.Throws<IOException>(() => DataVolumeInbox.ImportFile(sb, "other.txt", upload));
            Assert.Equal(7, sb.UsedBytes);
            Assert.NotNull(sb.Root.Inode!.Lookup("inbox")!.Inode!.Lookup("app.txt"));
            Assert.Null(sb.Root.Inode!.Lookup("inbox")!.Inode!.Lookup("other.txt"));
        }
        finally { sb.Put(); }
    }

    [Fact]
    public void StoppedInboxImport_DoesNotFollowSymlinkInbox()
    {
        using var storage = new TestStorage();
        using var memory = new MemoryRuntimeContext();
        var sb = Open(memory, storage);
        sb.Get();
        try
        {
            var link = new Dentry(FsName.FromString("inbox"), null, sb.Root, sb);
            Assert.Equal(0, sb.Root.Inode!.Symlink(link, "/"u8.ToArray(), 0, 0));
            Assert.Throws<IOException>(() => DataVolumeInbox.ImportFile(sb, "file", new TestStorage("data"u8.ToArray())));
        }
        finally { sb.Put(); }
    }

    [Fact]
    public async Task GuestVectorWrite_StopsAtQuota_OnNativeMappedHost()
    {
        using var memory = new MemoryRuntimeContext();
        var runtime = new TestRuntimeFactory(memory);
        using var engine = runtime.CreateEngine();
        var vma = runtime.CreateAddressSpace();
        const uint address = 0x51000;
        vma.Mmap(address, 8192, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[quota-test]", engine);
        Assert.True(vma.HandleFault(address, true, engine));
        Assert.True(vma.HandleFault(address + 4096, true, engine));
        Assert.True(engine.CopyToUser(address, new byte[8192]));

        var sb = Open(memory, new TestStorage(), quota: 4096);
        var mount = new Mount(sb, sb.Root);
        var file = File(sb.Root, "data"u8);
        var fd = new LinuxFile(file, FileFlags.O_RDWR, mount);
        var iov = new ArraySegment<Iovec>([new Iovec { BaseAddr = address, Len = 8192 }]);
        Assert.Equal(4096, await file.Inode!.WriteV(engine, fd, null, iov, 0, 0));
        Assert.Equal(4096UL, file.Inode.Size);
        Assert.Equal(-(int)Errno.ENOSPC, await file.Inode.WriteV(engine, fd, null, iov, 4096, 0));
        Assert.Equal(0, sb.Commit());
        fd.Close();
        mount.Put();
    }

    [Fact]
    public void SyncContainer_PersistsNamespaceWithoutOpenFilesOrPages()
    {
        var storage = new TestStorage();
        byte[] snapshot;
        using (var memory = new MemoryRuntimeContext())
        {
            var runtime = new TestRuntimeFactory(memory);
            using var engine = runtime.CreateEngine();
            var syscalls = new SyscallManager(engine, runtime.CreateAddressSpace(), 0);
            var sb = Open(memory, storage);
            syscalls.MountRoot(sb, new SyscallManager.RootMountOptions { FsType = "persistentfs", Options = "rw" });
            var dir = new Dentry(FsName.FromString("empty"), null, sb.Root, sb);
            Assert.Equal(0, sb.Root.Inode!.Mkdir(dir, 0x1C0, 1234, 2345));
            syscalls.SyncContainerPageCache();
            snapshot = storage.Snapshot();
            syscalls.Close();
        }
        using (var memory = new MemoryRuntimeContext())
        {
            var sb = Open(memory, new TestStorage(snapshot));
            var mount = new Mount(sb, sb.Root);
            var entry = sb.Root.Inode!.Lookup("empty");
            Assert.NotNull(entry);
            Assert.Equal(1234, entry.Inode!.Uid);
            mount.Put();
        }
    }

    [Fact]
    public void TornCheckpoint_ReopensExactlyPreviousCommittedNamespace()
    {
        var storage = new TestStorage();
        byte[] crash;
        using (var memory = new MemoryRuntimeContext())
        {
            var sb = Open(memory, storage);
            var mount = new Mount(sb, sb.Root);
            var file = File(sb.Root, "before"u8);
            var fd = new LinuxFile(file, FileFlags.O_RDWR, mount);
            Assert.Equal(3, file.Inode!.WriteFromHost(null, fd, "old"u8, 0));
            Assert.Equal(0, sb.Commit());
            Assert.Equal(3, file.Inode.WriteFromHost(null, fd, "new"u8, 0));
            Assert.Equal(0, sb.Root.Inode!.Rename("before", sb.Root.Inode, "after"));
            storage.TearNextHeader = true;
            Assert.Equal(-(int)Errno.EIO, sb.Commit());
            crash = storage.Snapshot();
            fd.Close();
            Assert.Throws<IOException>(() => mount.Put());
            Assert.True(storage.Disposed);
        }
        using (var memory = new MemoryRuntimeContext())
        {
            var sb = Open(memory, new TestStorage(crash));
            var mount = new Mount(sb, sb.Root);
            Assert.Null(sb.Root.Inode!.Lookup("after"));
            var file = sb.Root.Inode.Lookup("before")!;
            var fd = new LinuxFile(file, FileFlags.O_RDONLY, mount);
            var payload = new byte[3];
            Assert.Equal(3, file.Inode!.ReadToHost(null, fd, payload, 0));
            Assert.Equal("old"u8.ToArray(), payload);
            fd.Close();
            mount.Put();
        }
    }

    [Fact]
    public void InterruptedInitialization_FailsClosedAndDisposesHandle()
    {
        using var memory = new MemoryRuntimeContext();
        var storage = new TestStorage { TearNextHeader = true };
        Assert.Throws<IOException>(() => Open(memory, storage));
        Assert.True(storage.Disposed);
        var damaged = new TestStorage(storage.Snapshot());
        Assert.Throws<IOException>(() => Open(memory, damaged));
        Assert.True(damaged.Disposed);
    }

    [Fact]
    public void RepeatedCommitsReuseRetiredPayloadBlocks()
    {
        using var memory = new MemoryRuntimeContext();
        var storage = new TestStorage();
        var sb = Open(memory, storage);
        var mount = new Mount(sb, sb.Root);
        var file = File(sb.Root, "data"u8);
        var fd = new LinuxFile(file, FileFlags.O_RDWR, mount);
        for (var i = 0; i < 50; i++)
        {
            Assert.Equal(1, file.Inode!.WriteFromHost(null, fd, [(byte)i], 0));
            Assert.Equal(0, sb.Commit());
        }
        Assert.InRange(storage.Length, 1, 8 * 4096);
        fd.Close();
        mount.Put();
    }

    private sealed class FailingReadStorage(byte[] data, int failAfterBytes) : IPersistentVolumeStorage
    {
        public long Length => data.Length;
        public int Read(long offset, Span<byte> target)
        {
            if (offset >= failAfterBytes) throw new IOException("Simulated interrupted upload read");
            var count = (int)Math.Min(target.Length, data.Length - offset);
            data.AsSpan((int)offset, count).CopyTo(target);
            return count;
        }
        public void Write(long offset, ReadOnlySpan<byte> source) => throw new NotSupportedException();
        public void Flush() { }
        public void Dispose() { }
    }

    [Fact]
    public void ReadOnlyOpen_DoesNotRewriteCheckpointOnShutdownAndCleanFsync()
    {
        var backing = new TestStorage();
        using (var memory = new MemoryRuntimeContext())
        {
            var sb = Open(memory, backing, quota: 65536);
            sb.Get();
            try
            {
                var mount = new Mount(sb, sb.Root);
                mount.Get();
                try
                {
                    var dentry = File(sb.Root, "hello.txt"u8);
                    var fd = new LinuxFile(dentry, FileFlags.O_RDWR, mount);
                    try { Assert.Equal(5, dentry.Inode!.WriteFromHost(null, fd, "hello"u8, 0)); }
                    finally { fd.Close(); }
                    Assert.Equal(0, sb.Commit());
                }
                finally { mount.Put(); }
            }
            finally { sb.Put(); }
        }

        var snapshot = new TestStorage(backing.Snapshot());
        using (var memory = new MemoryRuntimeContext())
        {
            var sb = PersistentIndexedSuperBlock.Open(new DeviceNumberManager(), memory, snapshot,
                quotaBytes: 65536, enableProfile: true);
            sb.Get();
            try
            {
                var mount = new Mount(sb, sb.Root);
                mount.Get();
                try
                {
                    var dentry = sb.Root.Inode!.Lookup("hello.txt");
                    Assert.NotNull(dentry);
                    var fd = new LinuxFile(dentry!, FileFlags.O_RDONLY, mount);
                    try
                    {
                        Span<byte> readBuf = stackalloc byte[16];
                        Assert.Equal(5, dentry!.Inode!.ReadToHost(null, fd, readBuf, 0));
                        Assert.Equal("hello"u8, readBuf[..5].ToArray());
                        Assert.Equal(0, dentry.Inode.FlushWritebackToDurable(fd));
                    }
                    finally { fd.Close(); }
                    Assert.Equal(5, sb.UsedBytes);
                }
                finally { mount.Put(); }
            }
            finally { sb.Put(); }

            var profile = sb.GetProfileSnapshot()!.Value;
            Assert.Equal(0, profile.CommitAttempts);
            Assert.Equal(0, profile.MetadataWriteBytes);
            Assert.Equal(0, profile.HeaderWriteBytes);
            Assert.Equal(0, snapshot.Writes);
            Assert.Equal(0, snapshot.Flushes);
        }
    }

    [Fact]
    public void AbortedInboxImport_PreservesCleanVolumeWithoutStrayInbox()
    {
        var backing = new TestStorage();
        using (var memory = new MemoryRuntimeContext())
        {
            var sb = Open(memory, backing, quota: 65536);
            sb.Get();
            try { Assert.Equal(0, sb.Commit()); }
            finally { sb.Put(); }
        }

        // First: simulate mid-transfer read failure before /inbox exists, followed by AbandonPendingChanges.
        var snapshot1 = new TestStorage(backing.Snapshot());
        using (var memory = new MemoryRuntimeContext())
        {
            var sb = Open(memory, snapshot1, quota: 65536);
            sb.Get();
            bool imported = false;
            try
            {
                using var failing = new FailingReadStorage(new byte[128 * 1024], 4096);
                Assert.Throws<IOException>(() => DataVolumeInbox.ImportFile(sb, "broken.bin", failing));
                imported = true;
            }
            finally
            {
                if (!imported) sb.AbandonPendingChanges();
                sb.Put();
            }
        }
        Assert.Equal(0, snapshot1.Writes);
        Assert.Equal(0, snapshot1.Flushes);

        // Verify volume reopens with no /inbox, then test duplicate upload fails cleanly with zero writes.
        var snapshot2 = new TestStorage(snapshot1.Snapshot());
        using (var memory = new MemoryRuntimeContext())
        {
            var sb = Open(memory, snapshot2, quota: 65536);
            sb.Get();
            try
            {
                Assert.Null(sb.Root.Inode!.Lookup("inbox"));
                using var good = new TestStorage("abc"u8.ToArray());
                DataVolumeInbox.ImportFile(sb, "app.txt", good);
            }
            finally { sb.Put(); }
        }

        var snapshot3 = new TestStorage(snapshot2.Snapshot());
        using (var memory = new MemoryRuntimeContext())
        {
            var sb = Open(memory, snapshot3, quota: 65536);
            sb.Get();
            try
            {
                Assert.Throws<IOException>(() => DataVolumeInbox.ImportFile(sb, "app.txt", new TestStorage("dup"u8.ToArray())));
            }
            finally { sb.Put(); }
        }
        Assert.Equal(0, snapshot3.Writes);
        Assert.Equal(0, snapshot3.Flushes);
    }

    [Fact]
    public void IncrementalUsedBytes_TracksWritesSparseTruncateAndOpenUnlink()
    {
        var backing = new TestStorage();
        using var memory = new MemoryRuntimeContext();
        var sb = Open(memory, backing, quota: 64 * 1024);
        sb.Get();
        try
        {
            var mount = new Mount(sb, sb.Root);
            mount.Get();
            try
            {
                var dentry = File(sb.Root, "sparse.bin"u8);
                dentry.Inode!.Mode = 0x180;
                dentry.Inode.Uid = 1000;
                dentry.Inode.Gid = 1000;
                Assert.Equal(0, sb.UsedBytes);

                var fd = new LinuxFile(dentry, FileFlags.O_RDWR, mount);
                try
                {
                    Assert.Equal(4, dentry.Inode.WriteFromHost(null, fd, "abcd"u8, 4096));
                    Assert.Equal(4100, sb.UsedBytes);

                    Assert.Equal(0, dentry.Inode.Truncate(8192));
                    Assert.Equal(8192, sb.UsedBytes);

                    Assert.Equal(0, dentry.Inode.Truncate(2048));
                    Assert.Equal(2048, sb.UsedBytes);

                    // Unlink while open: bytes remain counted until final close/finalization.
                    Assert.Equal(0, sb.Root.Inode!.Unlink("sparse.bin"u8));
                    Assert.Equal(2048, sb.UsedBytes);
                }
                finally { fd.Close(); }

                // FinalizeDelete drops refcount to 0 and frees quota immediately.
                Assert.Equal(0, sb.UsedBytes);
                Assert.Equal(0, sb.Commit());
            }
            finally { mount.Put(); }
        }
        finally { sb.Put(); }

        var reopened = new TestStorage(backing.Snapshot());
        using (var memory2 = new MemoryRuntimeContext())
        {
            var sb2 = Open(memory2, reopened, quota: 64 * 1024);
            sb2.Get();
            try { Assert.Equal(0, sb2.UsedBytes); }
            finally { sb2.Put(); }
        }
    }
}
