using System.Runtime.CompilerServices;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.SilkFS;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.Syscalls;

public sealed class SilkOpenCloseTests : IDisposable
{
    private readonly TestWorkspace _workspace = new("silk-open-");
    private readonly SyscallTestEnv _env = new();
    private readonly Store _store;
    private readonly SilkInode _inode;
    private readonly InotifyInode _watch;

    public SilkOpenCloseTests()
    {
        _store = new Store(_workspace.GetPath("live"));
        var options = new SilkFsOptions
        {
            RootPath = _workspace.RootPath, InlineThresholdBytes = 0,
            PayloadStore = _store, PageCacheMode = SilkFsPageCacheMode.Software
        };
        var sb = new SilkFileSystem(_env.Sm.DeviceNumbers, _env.Sb.MemoryContext)
            .ReadSuper(new FileSystemType { Name = "silkfs" }, 0, options.RootPath, options);
        _env.Sm.MountRoot(sb);
        var entry = new Dentry(FsName.FromString("file"), null, sb.Root, sb);
        Assert.Equal(0, sb.Root.Inode!.Create(entry, 0x1a4, 0, 0));
        _inode = Assert.IsType<SilkInode>(entry.Inode);
        _watch = _env.Watch(_inode, LinuxConstants.IN_OPEN | LinuxConstants.IN_CLOSE_WRITE);
        _env.PutString(0x10000, "/file");
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "SysOpen")]
    private static extern ValueTask<int> Open(SyscallManager manager, Engine engine, uint path, uint flags,
        uint mode, uint fourth, uint fifth, uint sixth);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "SysClose")]
    private static extern ValueTask<int> Close(SyscallManager manager, Engine engine, uint fd, uint second,
        uint third, uint fourth, uint fifth, uint sixth);

    private ValueTask<int> OpenFile(FileFlags extra = 0) =>
        Open(_env.Sm, _env.Engine, 0x10000, (uint)(FileFlags.O_RDWR | extra), 0, 0, 0, 0);

    private ValueTask<int> CloseFile(int fd) => Close(_env.Sm, _env.Engine, (uint)fd, 0, 0, 0, 0, 0);

    [Fact]
    public async Task PendingOpenIsPrivateAndFailureReleasesTheReservedFd()
    {
        _store.OpenGate = new();
        var pending = OpenFile();
        Assert.False(pending.IsCompleted);
        Assert.Null(_env.Sm.GetFD(0));
        Assert.Equal(1, _inode.FileOpenRefCount);
        Assert.Empty(_env.ReadMasks(_watch));
        Assert.Equal(1, _env.Sm.AllocFD(new LinuxFile(_env.Sm.Root, FileFlags.O_PATH)));
        _store.OpenGate.SetResult(-(int)Errno.EACCES);
        Assert.Equal(-(int)Errno.EACCES, await pending);
        Assert.Equal(0, _inode.FileOpenRefCount);
        Assert.Empty(_env.ReadMasks(_watch));

        _store.OpenGate = null;
        Assert.Equal(0, await OpenFile(FileFlags.O_CLOEXEC));
        Assert.True(_env.Sm.IsFdCloseOnExec(0));
        Assert.Equal(new[] { LinuxConstants.IN_OPEN }, _env.ReadMasks(_watch));
        Assert.Equal(0, await CloseFile(0));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-(int)Errno.ERESTARTSYS, -(int)Errno.EINTR)]
    public async Task LastClosePinsDescriptionButReleasesDescriptorBeforeWaiting(int reply, int expected)
    {
        var fd = await OpenFile();
        Assert.Equal(0, fd);
        var original = _env.Sm.GetFD(fd)!;
        var duplicate = _env.Sm.DupFD(fd);
        Assert.Equal(1, duplicate);
        Assert.Equal(0, await CloseFile(duplicate));
        Assert.Equal(0, _store.Closes);
        Assert.Equal(new[] { LinuxConstants.IN_OPEN }, _env.ReadMasks(_watch));

        _store.CloseGate = new();
        var pending = CloseFile(fd);
        Assert.False(pending.IsCompleted);
        Assert.False(original.IsClosed);
        Assert.Equal(1, _store.Closes);
        Assert.Empty(_env.ReadMasks(_watch));
        var replacement = new LinuxFile(_env.Sm.Root, FileFlags.O_PATH);
        Assert.Equal(fd, _env.Sm.AllocFD(replacement));
        _store.CloseGate.SetResult(reply);
        Assert.Equal(expected, await pending);
        Assert.True(original.IsClosed);
        Assert.Same(replacement, _env.Sm.GetFD(fd));
        Assert.Equal(new[] { LinuxConstants.IN_CLOSE_WRITE }, _env.ReadMasks(_watch));
    }

    [Fact]
    public async Task SuccessfulTruncateIsNotReplayedWhenSubsequentOpenIsInterrupted()
    {
        _store.OpenGate = new();
        var pending = OpenFile(FileFlags.O_TRUNC);
        Assert.False(pending.IsCompleted);
        Assert.Equal(1, _store.Truncates);
        Assert.Null(_env.Sm.GetFD(0));
        _store.OpenGate.SetResult(-(int)Errno.ERESTARTSYS);
        Assert.Equal(-(int)Errno.EINTR, await pending);
        Assert.Empty(_env.ReadMasks(_watch));
        Assert.Equal(0, _inode.FileOpenRefCount);
    }

    [Fact]
    public async Task RetiringTaskCannotPublishLateOpen()
    {
        _store.OpenGate = new();
        var pending = OpenFile();
        Assert.False(pending.IsCompleted);
        _env.Task.BeginTaskRetirement();
        Assert.Equal(0, _inode.FileOpenRefCount);
        _store.OpenGate.SetResult(0);
        Assert.True(await pending < 0);
        Assert.Null(_env.Sm.GetFD(0));
        Assert.Empty(_env.ReadMasks(_watch));
    }

    public void Dispose()
    {
        _watch.Release(null!);
        _env.Dispose();
        _workspace.Dispose();
    }

    private sealed class Store(string directory) : ISilkPayloadStore, ISilkAsyncPayloadStore
    {
        private readonly NativeSilkPayloadStore _native = new(directory);
        internal TaskCompletionSource<int>? OpenGate;
        internal TaskCompletionSource<int>? CloseGate;
        internal int Closes, Truncates;
        public ISilkOpenHandle Open(long ino, FileMode mode, FileAccess access) => _native.Open(ino, mode, access);
        public bool Exists(long ino) => _native.Exists(ino);
        public void Delete(long ino) => _native.Delete(ino);

        public ValueTask<int> OpenAsync(FiberTask task, long ino, FileMode mode) =>
            OpenGate == null ? ValueTask.FromResult(0) : new(OpenGate.Task);

        public ValueTask<int> CloseAsync(FiberTask task, long ino)
        {
            Closes++;
            return CloseGate == null ? ValueTask.FromResult(0) : new(CloseGate.Task);
        }

        public ValueTask<int> FlushAsync(FiberTask task, long ino) => ValueTask.FromResult(0);
        public ValueTask<int> RemoveAsync(FiberTask task, long ino) => throw new NotSupportedException();
        public ValueTask<int> TruncateAsync(FiberTask task, long ino, long length)
        {
            Truncates++;
            using var file = Open(ino, FileMode.Open, FileAccess.Write);
            file.SetLength(length);
            return ValueTask.FromResult(0);
        }

        public ValueTask<int> ReadAsync(FiberTask task, long ino, long offset, Memory<byte> destination)
            => throw new NotSupportedException();
        public ValueTask<int> WriteAsync(FiberTask task, long ino, long offset, ReadOnlyMemory<byte> source)
            => throw new NotSupportedException();
    }
}
