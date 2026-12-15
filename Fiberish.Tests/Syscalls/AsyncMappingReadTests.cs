using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.VFS;
using Fiberish.X86.Native;
using Xunit;

namespace Fiberish.Tests.Syscalls;

public partial class FsFdReviewRegressionTests
{
    // Deliberately not a LayerInode: reads require a live open-file handle and
    // must suspend instead of calling a synchronous backing operation.
    private sealed class DeferredMappedInode : MappingBackedInode
    {
        private readonly List<TaskCompletionSource<byte[]>> _pending = [];
        private readonly object _handle = new();

        internal TaskCompletionSource<int>? Barrier;
        internal int Flushes { get; private set; }

        protected internal override ValueTask<int> FlushWritebackToDurableAsync(LinuxFile? file, FiberTask? task)
        {
            Flushes++;
            return Barrier == null ? ValueTask.FromResult(0) : new ValueTask<int>(Barrier.Task);
        }

        internal int Requests => _pending.Count;
        internal int OpenReleases { get; private set; }
        internal void Reply(int request, byte[] bytes) => _pending[request].SetResult(bytes);
        internal void Mutated() => InvalidateAsyncMappingReads();

        public override bool SupportsMmap => true;
        public override bool SupportsWritableSharedMmap => false;
        public override bool SupportsAsyncRead => true;
        public override bool SupportsAsyncMappingRead => true;
        public override bool RequiresAsyncMappingRead => true;
        public override bool RequiresMmapIoFile => true;

        public override void Open(LinuxFile file) => file.PrivateData = _handle;

        public override void Release(LinuxFile file)
        {
            if (!ReferenceEquals(file.PrivateData, _handle)) return;
            OpenReleases++;
            file.PrivateData = null;
        }

        protected override int AopsReadPage(LinuxFile? linuxFile, PageIoRequest request, Span<byte> pageBuffer) =>
            throw new InvalidOperationException("Cold mapping must not call the synchronous backend.");

        public override async ValueTask<int> ReadToHostAsync(FiberTask? task, LinuxFile? file,
            Memory<byte> buffer, long offset, bool noWait = false)
        {
            Assert.NotNull(task);
            Assert.NotNull(file);
            Assert.Same(_handle, file.PrivateData);
            Assert.Equal(0L, offset);
            if (noWait) return -(int)Errno.EAGAIN;
            var pending = new TaskCompletionSource<byte[]>();
            _pending.Add(pending);
            var data = await pending.Task;
            Assert.Same(_handle, file.PrivateData);
            data.CopyTo(buffer);
            return data.Length;
        }
    }

    private static (DeferredMappedInode Inode, LinuxFile File, int Fd) OpenAsyncMappingHandle(TestEnv env)
    {
        var inode = new DeferredMappedInode
        {
            SuperBlock = env.Sm.MemfdSuperBlock, Type = InodeType.File, Mode = 0x1A4,
            Size = 4, Ino = 0x529
        };
        var dentry = new Dentry(FsName.FromString("deferred-mapping"), inode, null, inode.SuperBlock);
        var file = new LinuxFile(dentry, FileFlags.O_RDWR, env.Sm.AnonMount);
        inode.Open(file);
        return (inode, file, env.Sm.AllocFD(file));
    }

    [Theory]
    [InlineData(0, -(int)Errno.ENOMEM)]
    [InlineData(-(int)Errno.EIO, -(int)Errno.EIO)]
    public async Task MsyncWaitsForMappedPrefixAndReportsStorageFailureBeforeHole(int completion, int expected)
    {
        using var env = new TestEnv();
        var (inode, original, fd) = OpenAsyncMappingHandle(env);
        Assert.Equal(ColdAddress, (uint)await env.Call("SysMmap2", ColdAddress, GuestPageSize,
            (uint)Protection.Read, (uint)(MapFlags.Shared | MapFlags.Fixed), (uint)fd));
        Assert.Equal(0, await env.Call("SysClose", (uint)fd));
        inode.Barrier = new();
        Assert.Equal(0, await env.Call("SysMsync", ColdAddress, GuestPageSize, 1));
        Assert.Equal(0, inode.Flushes);
        var pending = env.Call("SysMsync", ColdAddress, GuestPageSize + 1, 4);
        Assert.False(pending.IsCompleted);
        Assert.Equal(1, inode.Flushes);
        Assert.Equal(0, await env.Call("SysMunmap", ColdAddress, GuestPageSize));
        Assert.False(original.IsClosed);
        inode.Barrier.SetResult(completion);
        Assert.Equal(expected, await pending);
        Assert.True(original.IsClosed);
        Assert.Equal(1, inode.OpenReleases);
    }

    [Fact]
    public async Task RetiringMsyncReleasesAllMappedFilesIncludingUnsubmittedTail()
    {
        using var env = new TestEnv();
        var (inode, original, fd) = OpenAsyncMappingHandle(env);
        var (other, otherFile, otherFd) = OpenAsyncMappingHandle(env);
        var second = ColdAddress + GuestPageSize;
        foreach (var (address, descriptor) in new[] { (ColdAddress, fd), (second, otherFd) })
        {
            Assert.Equal(address, (uint)await env.Call("SysMmap2", address, GuestPageSize,
                (uint)Protection.Read, (uint)(MapFlags.Shared | MapFlags.Fixed), (uint)descriptor));
            Assert.Equal(0, await env.Call("SysClose", (uint)descriptor));
        }
        inode.Barrier = new();
        var pending = env.Call("SysMsync", ColdAddress, 2 * GuestPageSize, 4);
        Assert.False(pending.IsCompleted);
        Assert.Equal(0, await env.Call("SysMunmap", ColdAddress, 2 * GuestPageSize));
        Assert.False(original.IsClosed);
        Assert.False(otherFile.IsClosed);
        env.Task.BeginTaskRetirement();
        Assert.True(original.IsClosed);
        Assert.True(otherFile.IsClosed);
        Assert.Equal(1, inode.OpenReleases);
        Assert.Equal(1, other.OpenReleases);
        // A driver can still deliver the first result after teardown.
        inode.Barrier.SetResult(0);
        Assert.Equal(-(int)Errno.EINTR, await pending);
        Assert.Equal(0, other.Flushes);
        Assert.Equal(1, inode.OpenReleases);
        Assert.Equal(1, other.OpenReleases);
    }

    [Fact]
    public async Task GenericAsyncMappedReadRetainsOriginalHandleAfterCloseAndHandlesPrivateCow()
    {
        using var env = new TestEnv();
        var (inode, original, fd) = OpenAsyncMappingHandle(env);
        Assert.Equal(ColdAddress, (uint)await env.Call("SysMmap2", ColdAddress, GuestPageSize,
            (uint)(Protection.Read | Protection.Write), (uint)(MapFlags.Private | MapFlags.Fixed), (uint)fd));
        Assert.Same(original, env.Mem.FindVmArea(ColdAddress)!.File!.MmapIoFile);
        Assert.Equal(0, await env.Call("SysClose", (uint)fd));
        Assert.False(original.IsClosed);
        Assert.Equal(0, inode.OpenReleases);

        var pending = env.Mem.PrepareFilePageAsync(env.Task, ColdAddress, NativeFaultAccess.Read);
        Assert.False(pending.IsCompleted);
        Assert.Equal(1, inode.Requests);
        inode.Reply(0, "DATA"u8.ToArray());
        Assert.Equal(0, await pending);
        Assert.True(inode.HasResidentMappingPage(0));
        var actual = new byte[4];
        Assert.True(env.Engine.CopyFromUser(ColdAddress, actual));
        Assert.Equal("DATA"u8.ToArray(), actual);
        Assert.True(env.Engine.CopyToUser(ColdAddress, "COW!"u8));
        Assert.True(env.Engine.CopyFromUser(ColdAddress, actual));
        Assert.Equal("COW!"u8.ToArray(), actual);

        // A private write may not modify the canonical cached page.
        var dentry = original.Dentry;
        var second = new LinuxFile(dentry, FileFlags.O_RDONLY, env.Sm.AnonMount);
        env.Mem.Mmap(SecondColdAddress, GuestPageSize, Protection.Read, MapFlags.Private | MapFlags.Fixed,
            second, 0, "[read-only-alias]", env.Engine);
        Assert.True(env.Engine.CopyFromUser(SecondColdAddress, actual));
        Assert.Equal("DATA"u8.ToArray(), actual);
        Assert.Equal(1, inode.Requests);
        Assert.Equal(0, await env.Call("SysMunmap", ColdAddress, GuestPageSize));
        Assert.True(original.IsClosed);
        Assert.Equal(1, inode.OpenReleases);
    }

    [Fact]
    public async Task GenericAsyncReadKeepsHandleThroughUnmapAndRejectsStaleReply()
    {
        using var env = new TestEnv();
        var (inode, original, fd) = OpenAsyncMappingHandle(env);
        Assert.Equal(ColdAddress, (uint)await env.Call("SysMmap2", ColdAddress, GuestPageSize,
            (uint)Protection.Read, (uint)(MapFlags.Shared | MapFlags.Fixed), (uint)fd));
        Assert.Equal(0, await env.Call("SysClose", (uint)fd));
        var pending = env.Mem.PrepareFilePageAsync(env.Task, ColdAddress, NativeFaultAccess.Read);
        Assert.False(pending.IsCompleted);
        Assert.Equal(1, inode.Requests);
        Assert.Equal(0, await env.Call("SysMunmap", ColdAddress, GuestPageSize));
        // The in-flight async read still owns the mapping after munmap.
        Assert.False(original.IsClosed);
        inode.Reply(0, "OLD!"u8.ToArray());
        Assert.Equal(0, await pending);
        Assert.False(inode.HasResidentMappingPage(0));
        Assert.Null(env.Mem.FindVmArea(ColdAddress));
        Assert.True(original.IsClosed);
        Assert.Equal(1, inode.OpenReleases);
    }

    [Fact]
    public Task GenericReadRejectsReplyAcrossProtectionRoundTrip() => RejectStaleMappingReply(remap: false);

    [Fact]
    public Task GenericReadRejectsReplyAcrossFileOffsetRoundTrip() => RejectStaleMappingReply(remap: true);

    private static async Task RejectStaleMappingReply(bool remap)
    {
        using var env = new TestEnv();
        var (inode, _, fd) = OpenAsyncMappingHandle(env);
        var flags = remap ? MapFlags.Shared : MapFlags.Private;
        Assert.Equal(ColdAddress, (uint)await env.Call("SysMmap2", ColdAddress, GuestPageSize,
            (uint)Protection.Read, (uint)(flags | MapFlags.Fixed), (uint)fd));
        var pending = env.Mem.PrepareFilePageAsync(env.Task, ColdAddress, NativeFaultAccess.Read);
        Assert.False(pending.IsCompleted);
        if (remap)
        {
            Assert.Equal(0, await env.Call("SysRemapFilePages", ColdAddress, GuestPageSize, 0, 1));
            Assert.Equal(0, await env.Call("SysRemapFilePages", ColdAddress, GuestPageSize, 0, 0));
        }
        else
        {
            Assert.Equal(0, await env.Call("SysMprotect", ColdAddress, GuestPageSize, (uint)Protection.None));
            Assert.Equal(0, await env.Call("SysMprotect", ColdAddress, GuestPageSize, (uint)Protection.Read));
        }
        inode.Reply(0, "OLD!"u8.ToArray());
        Assert.Equal(2, inode.Requests);
        Assert.False(inode.HasResidentMappingPage(0));
        inode.Reply(1, "NEW!"u8.ToArray());
        Assert.Equal(0, await pending);
        var data = new byte[4];
        Assert.True(env.Engine.CopyFromUser(ColdAddress, data));
        Assert.Equal("NEW!"u8.ToArray(), data);
    }

    [Fact]
    public async Task GenericReadReplansAfterBackingMutation()
    {
        using var env = new TestEnv();
        var (inode, _, fd) = OpenAsyncMappingHandle(env);
        Assert.Equal(ColdAddress, (uint)await env.Call("SysMmap2", ColdAddress, GuestPageSize,
            (uint)Protection.Read, (uint)(MapFlags.Private | MapFlags.Fixed), (uint)fd));
        var pending = env.Mem.PrepareFilePageAsync(env.Task, ColdAddress, NativeFaultAccess.Read);
        Assert.False(pending.IsCompleted);
        inode.Mutated();
        inode.Reply(0, "OLD!"u8.ToArray());
        Assert.Equal(2, inode.Requests);
        Assert.False(inode.HasResidentMappingPage(0));
        inode.Reply(1, "NEW!"u8.ToArray());
        Assert.Equal(0, await pending);
        var data = new byte[4];
        Assert.True(env.Engine.CopyFromUser(ColdAddress, data));
        Assert.Equal("NEW!"u8.ToArray(), data);
    }

    [Fact]
    public async Task GenericAsyncMappingRejectsSharedWritesAndSyncColdFault()
    {
        using var env = new TestEnv();
        var (inode, _, fd) = OpenAsyncMappingHandle(env);
        Assert.Equal(-(int)Errno.EOPNOTSUPP, await env.Call("SysMmap2", ColdAddress, GuestPageSize,
            (uint)(Protection.Read | Protection.Write), (uint)(MapFlags.Shared | MapFlags.Fixed), (uint)fd));
        Assert.Equal(ColdAddress, (uint)await env.Call("SysMmap2", ColdAddress, GuestPageSize,
            (uint)Protection.Read, (uint)(MapFlags.Shared | MapFlags.Fixed), (uint)fd));
        Assert.Equal(-(int)Errno.EOPNOTSUPP,
            await env.Call("SysMprotect", ColdAddress, GuestPageSize, (uint)(Protection.Read | Protection.Write)));
        Assert.Equal(FaultResult.BusError, env.Mem.HandleFaultDetailed(ColdAddress, false, env.Engine));
        Assert.Equal(0, inode.Requests);
        Assert.Equal(-(int)Errno.EAGAIN,
            await env.Mem.PrepareFilePageAsync(env.Task, ColdAddress, NativeFaultAccess.Read, noWait: true));
        Assert.Equal(0, inode.Requests);
    }
}
