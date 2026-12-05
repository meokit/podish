using Fiberish.Memory;
using Fiberish.Core;
using Fiberish.Core.VFS.TTY;
using Fiberish.Native;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fiberish.VFS;

/// <summary>
///     Inode for a PTY slave device in devpts (/dev/pts/N).
/// </summary>
public class PtySlaveInode : Inode, ITaskWaitSource, IDispatcherWaitSource, IDispatcherEdgeWaitSource
{
    private readonly ILogger _logger;

    public PtySlaveInode(SuperBlock sb, PtyPair ptyPair, ILogger logger)
    {
        SuperBlock = sb;
        Type = InodeType.CharDev;
        Mode = 0x1B6; // 0666
        PtyPair = ptyPair;
        _logger = logger;
        Ino = (ulong)(ptyPair.Index + 1); // Inode number is PTY index + 1
        Rdev = PtyManager.GetPtsRdev(ptyPair.Index);
        ATime = MTime = CTime = DateTime.UtcNow;
    }

    /// <summary>
    ///     Gets the PTY pair this slave belongs to.
    /// </summary>
    public PtyPair PtyPair { get; }

    bool IDispatcherWaitSource.RegisterWait(LinuxFile linuxFile, IReadyDispatcher dispatcher, Action callback,
        short events)
    {
        return RegisterWaitCore(callback, events, dispatcher);
    }

    IDisposable? IDispatcherWaitSource.RegisterWaitHandle(LinuxFile linuxFile, IReadyDispatcher dispatcher,
        Action callback, short events)
    {
        var scheduler = dispatcher.Scheduler
                        ?? throw new InvalidOperationException("PTY slave wait requires an explicit scheduler.");
        const short POLLIN = 0x0001;
        if ((events & POLLIN) != 0)
        {
            var readWatch = new QueueReadinessWatch(POLLIN, () => PtyPair.Slave.IsReadReady,
                PtyPair.Slave.DataAvailable, PtyPair.Slave.DataAvailable.Reset);
            return QueueReadinessRegistration.RegisterHandle(callback, scheduler, events, readWatch);
        }

        return null;
    }

    IDisposable? IDispatcherEdgeWaitSource.RegisterEdgeTriggeredWaitHandle(LinuxFile linuxFile,
        IReadyDispatcher dispatcher, Action callback, short events)
    {
        var scheduler = dispatcher.Scheduler
                        ?? throw new InvalidOperationException("PTY slave wait requires an explicit scheduler.");
        const short POLLIN = 0x0001;
        if ((events & POLLIN) != 0)
        {
            var readWatch = new QueueReadinessWatch(POLLIN, () => PtyPair.Slave.IsReadReady,
                PtyPair.Slave.DataAvailable, PtyPair.Slave.DataAvailable.Reset);
            return QueueReadinessRegistration.RegisterHandleOnNextSignal(callback, scheduler, events, readWatch);
        }

        return null;
    }

    public bool RegisterWait(LinuxFile linuxFile, FiberTask task, Action callback, short events)
    {
        const short POLLIN = 0x0001;
        if ((events & POLLIN) != 0)
            return QueueReadinessRegistration.Register(callback, task, events,
                new QueueReadinessWatch(POLLIN, () => PtyPair.Slave.IsReadReady, PtyPair.Slave.DataAvailable,
                    PtyPair.Slave.DataAvailable.Reset));

        return false;
    }

    public IDisposable? RegisterWaitHandle(LinuxFile linuxFile, FiberTask task, Action callback, short events)
    {
        const short POLLIN = 0x0001;
        if ((events & POLLIN) != 0)
            return QueueReadinessRegistration.RegisterHandle(callback, task, events,
                new QueueReadinessWatch(POLLIN, () => PtyPair.Slave.IsReadReady, PtyPair.Slave.DataAvailable,
                    PtyPair.Slave.DataAvailable.Reset));
        return null;
    }

    public override int ReadToHost(FiberTask? task, LinuxFile linuxFile, Span<byte> buffer,
        long offset)
    {
        return PtyPair.Slave.Read(task, buffer, linuxFile.Flags);
    }

    public override async ValueTask<AwaitResult> WaitForRead(LinuxFile linuxFile, FiberTask task)
    {
        if (PtyPair.Slave.Discipline != null)
            return await PtyPair.Slave.Discipline.WaitForReadAsync(task);

        while (!PtyPair.Slave.IsReadReady)
        {
            var result = await PtyPair.Slave.DataAvailable.WaitAsync(task);
            PtyPair.Slave.DataAvailable.Reset();
            if (result != AwaitResult.Completed)
                return result;
        }

        return AwaitResult.Completed;
    }

    public override int WriteFromHost(FiberTask? task, LinuxFile linuxFile,
        ReadOnlySpan<byte> buffer,
        long offset)
    {
        return PtyPair.Slave.Write(task, buffer);
    }

    public override ValueTask<int> ReadV(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs, long offset, int flags)
    {
        return ReadVViaHostBuffer(engine, file, task, iovs, offset, flags);
    }

    public override ValueTask<int> WriteV(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs, long offset, int flags)
    {
        return WriteVViaHostBuffer(engine, file, task, iovs, offset, flags);
    }

    public override short Poll(LinuxFile linuxFile, short events)
    {
        const short POLLIN = 0x0001;
        const short POLLOUT = 0x0004;

        short revents = 0;

        if ((events & POLLIN) != 0 && PtyPair.Slave.IsReadReady)
            revents |= POLLIN;

        // PTY slave is always writable (simplified)
        if ((events & POLLOUT) != 0)
            revents |= POLLOUT;

        return revents;
    }

    public override bool RegisterWait(LinuxFile linuxFile, Action callback, short events)
    {
        return false;
    }

    private bool RegisterWaitCore(Action callback, short events, IReadyDispatcher? dispatcher)
    {
        const short POLLIN = 0x0001;
        if ((events & POLLIN) != 0)
        {
            if (dispatcher?.Scheduler is not { } scheduler)
                throw new InvalidOperationException("PTY slave wait requires an explicit scheduler.");

            var readWatch = new QueueReadinessWatch(POLLIN, () => PtyPair.Slave.IsReadReady,
                PtyPair.Slave.DataAvailable, PtyPair.Slave.DataAvailable.Reset);
            return QueueReadinessRegistration.Register(callback, scheduler, events, readWatch);
        }

        return false;
    }

    public override IDisposable? RegisterWaitHandle(LinuxFile linuxFile, Action callback, short events)
    {
        return null;
    }

    public override int Ioctl(LinuxFile linuxFile, FiberTask task, uint request, ulong arg)
    {
        var discipline = PtyPair.Slave.Discipline;
        return discipline != null
            ? discipline.Ioctl(task, request, arg)
            : -(int)Errno.ENOTTY;
    }

    public override int Truncate(long size)
    {
        return 0;
    }
}

/// <summary>
///     Inode for the PTY master multiplexer (/dev/ptmx).
/// </summary>
public class PtmxInode : Inode, ITaskWaitSource, IDispatcherWaitSource, IDispatcherEdgeWaitSource
{
    private readonly ISignalBroadcaster _broadcaster;
    private readonly ILogger _logger;
    private readonly PtyManager _ptyManager;

    public PtmxInode(SuperBlock sb, PtyManager ptyManager, ISignalBroadcaster broadcaster, ILogger logger)
    {
        SuperBlock = sb;
        Type = InodeType.CharDev;
        Mode = 0x1B6; // 0666
        _ptyManager = ptyManager;
        _broadcaster = broadcaster;
        _logger = logger;
        Ino = 2; // Fixed inode number for ptmx
        Rdev = PtyManager.GetPtmxRdev();
        ATime = MTime = CTime = DateTime.UtcNow;
    }

    bool IDispatcherWaitSource.RegisterWait(LinuxFile linuxFile, IReadyDispatcher dispatcher, Action callback,
        short events)
    {
        return RegisterWaitCore(linuxFile, callback, events, dispatcher);
    }

    IDisposable? IDispatcherWaitSource.RegisterWaitHandle(LinuxFile linuxFile, IReadyDispatcher dispatcher,
        Action callback, short events)
    {
        if (linuxFile.PrivateData is not PtyPair pair)
            return null;

        var scheduler = dispatcher.Scheduler
                        ?? throw new InvalidOperationException("PTY master wait requires an explicit scheduler.");
        const short POLLIN = 0x0001;
        if ((events & POLLIN) != 0)
        {
            var readWatch =
                new QueueReadinessWatch(POLLIN, () => pair.Master.HasDataAvailable, pair.Master.DataAvailable,
                    pair.Master.DataAvailable.Reset);
            return QueueReadinessRegistration.RegisterHandle(callback, scheduler, events, readWatch);
        }

        return null;
    }

    IDisposable? IDispatcherEdgeWaitSource.RegisterEdgeTriggeredWaitHandle(LinuxFile linuxFile,
        IReadyDispatcher dispatcher, Action callback, short events)
    {
        if (linuxFile.PrivateData is not PtyPair pair)
            return null;

        var scheduler = dispatcher.Scheduler
                        ?? throw new InvalidOperationException("PTY master wait requires an explicit scheduler.");
        const short POLLIN = 0x0001;
        if ((events & POLLIN) != 0)
        {
            var readWatch =
                new QueueReadinessWatch(POLLIN, () => pair.Master.HasDataAvailable, pair.Master.DataAvailable,
                    pair.Master.DataAvailable.Reset);
            return QueueReadinessRegistration.RegisterHandleOnNextSignal(callback, scheduler, events, readWatch);
        }

        return null;
    }

    public bool RegisterWait(LinuxFile linuxFile, FiberTask task, Action callback, short events)
    {
        if (linuxFile.PrivateData is not PtyPair pair)
            return false;

        const short POLLIN = 0x0001;
        if ((events & POLLIN) != 0)
            return QueueReadinessRegistration.Register(callback, task, events,
                new QueueReadinessWatch(POLLIN, () => pair.Master.HasDataAvailable, pair.Master.DataAvailable,
                    pair.Master.DataAvailable.Reset));

        return false;
    }

    public IDisposable? RegisterWaitHandle(LinuxFile linuxFile, FiberTask task, Action callback, short events)
    {
        if (linuxFile.PrivateData is not PtyPair pair)
            return null;

        const short POLLIN = 0x0001;
        if ((events & POLLIN) != 0)
            return QueueReadinessRegistration.RegisterHandle(callback, task, events,
                new QueueReadinessWatch(POLLIN, () => pair.Master.HasDataAvailable, pair.Master.DataAvailable,
                    pair.Master.DataAvailable.Reset));

        return null;
    }

    /// <summary>
    ///     Allocates a new PTY pair and returns the master file descriptor info.
    ///     This is called when opening /dev/ptmx.
    /// </summary>
    public PtyPair? AllocatePty()
    {
        return _ptyManager.AllocatePty();
    }

    public override int ReadToHost(FiberTask? task, LinuxFile linuxFile, Span<byte> buffer,
        long offset)
    {
        // Get the PTY pair from the file's private data
        if (linuxFile.PrivateData is not PtyPair pair)
            return -(int)Errno.EBADF;

        return pair.Master.Read(task, buffer, linuxFile.Flags);
    }

    public override async ValueTask<AwaitResult> WaitForRead(LinuxFile linuxFile, FiberTask task)
    {
        if (linuxFile.PrivateData is not PtyPair pair)
            return AwaitResult.Completed;

        var result = await pair.Master.DataAvailable.WaitAsync(task);
        pair.Master.DataAvailable.Reset();
        return result;
    }

    public override int WriteFromHost(FiberTask? task, LinuxFile linuxFile,
        ReadOnlySpan<byte> buffer,
        long offset)
    {
        if (linuxFile.PrivateData is not PtyPair pair)
            return -(int)Errno.EBADF;

        return pair.Master.Write(task, buffer);
    }

    public override ValueTask<int> ReadV(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs, long offset, int flags)
    {
        return ReadVViaHostBuffer(engine, file, task, iovs, offset, flags);
    }

    public override ValueTask<int> WriteV(Engine engine, LinuxFile file, FiberTask? task,
        ArraySegment<Iovec> iovs, long offset, int flags)
    {
        return WriteVViaHostBuffer(engine, file, task, iovs, offset, flags);
    }

    public override short Poll(LinuxFile linuxFile, short events)
    {
        const short POLLIN = 0x0001;
        const short POLLOUT = 0x0004;

        short revents = 0;

        if (linuxFile.PrivateData is PtyPair pair)
        {
            if ((events & POLLIN) != 0 && pair.Master.HasDataAvailable)
                revents |= POLLIN;

            // PTY master is always writable (simplified)
            if ((events & POLLOUT) != 0)
                revents |= POLLOUT;
        }

        return revents;
    }

    public override bool RegisterWait(LinuxFile linuxFile, Action callback, short events)
    {
        return false;
    }

    private bool RegisterWaitCore(LinuxFile linuxFile, Action callback, short events, IReadyDispatcher? dispatcher)
    {
        if (linuxFile.PrivateData is not PtyPair pair)
            return false;

        const short POLLIN = 0x0001;
        if ((events & POLLIN) != 0)
        {
            if (dispatcher?.Scheduler is not { } scheduler)
                throw new InvalidOperationException("PTY master wait requires an explicit scheduler.");

            var readWatch =
                new QueueReadinessWatch(POLLIN, () => pair.Master.HasDataAvailable, pair.Master.DataAvailable,
                    pair.Master.DataAvailable.Reset);
            return QueueReadinessRegistration.Register(callback, scheduler, events, readWatch);
        }

        return false;
    }

    public override IDisposable? RegisterWaitHandle(LinuxFile linuxFile, Action callback, short events)
    {
        return null;
    }

    public override int Ioctl(LinuxFile linuxFile, FiberTask task, uint request, ulong arg)
    {
        if (linuxFile.PrivateData is not PtyPair pair)
            return -(int)Errno.EBADF;

        return request switch
        {
            LinuxConstants.FIONREAD or LinuxConstants.TIOCGPTN or LinuxConstants.TIOCSPTLCK or LinuxConstants.TIOCGPTLCK
                => pair.Master.Ioctl(task, request, arg),
            _ => pair.Slave.GetOrCreateDiscipline(_broadcaster, _logger, task.CommonKernel).Ioctl(task, request, arg)
        };
    }

    public override void Open(LinuxFile linuxFile)
    {
        // Allocate a new PTY pair when opening ptmx
        var pair = AllocatePty();
        if (pair == null)
            // Allocation failed - this will be checked by the caller
            return;

        linuxFile.PrivateData = pair;
        _logger.LogInformationDeferred("[PtmxInode] Opened ptmx, allocated PTY index={Index}", $"{pair.Index}");
    }

    public override void Release(LinuxFile linuxFile)
    {
        if (linuxFile.PrivateData is PtyPair pair)
        {
            pair.CloseMaster();
            _logger.LogInformationDeferred("[PtmxInode] Closed ptmx for PTY index={Index}", $"{pair.Index}");
        }
    }

    public override int Truncate(long size)
    {
        return 0;
    }
}

/// <summary>
///     Superblock for the devpts filesystem.
/// </summary>
public class DevPtsSuperBlock : SuperBlock
{
    private readonly ISignalBroadcaster _broadcaster;
    private readonly ILogger _logger;
    private readonly PtyManager _ptyManager;
    private readonly Dictionary<int, Dentry> _slaveDentries = new();

    public DevPtsSuperBlock(PtyManager ptyManager, ISignalBroadcaster broadcaster, ILogger logger,
        DeviceNumberManager? devManager = null, MemoryRuntimeContext? memoryContext = null)
        : base(devManager, memoryContext ?? new MemoryRuntimeContext())
    {
        _ptyManager = ptyManager;
        _broadcaster = broadcaster;
        _logger = logger;

        // Subscribe to PTY events
        _ptyManager.OnPtyCreated += OnPtyCreated;
        _ptyManager.OnPtyDestroyed += OnPtyDestroyed;

        // Create root directory
        Type = new FileSystemType { Name = "devpts" };
        var rootInode = new DevPtsDirectoryInode(this, ptyManager, logger);
        Root = new Dentry(FsName.Empty, rootInode, null, this);
    }

    private void OnPtyCreated(int index, PtyPair pair)
    {
        // Create a dentry for the slave device
        var slaveInode = new PtySlaveInode(this, pair, _logger);
        var dentry = new Dentry(FsName.FromString(index.ToString()), slaveInode, Root, this);
        Root.CacheChild(dentry, "DevPtsSuperBlock.OnPtyCreated");
        _slaveDentries[index] = dentry;
        _logger.LogInformationDeferred("[DevPts] Created slave dentry for PTY index={Index}", $"{index}");
    }

    private void OnPtyDestroyed(int index)
    {
        if (_slaveDentries.Remove(index, out var dentry))
        {
            _ = Root.TryUncacheChild(index.ToString(), "DevPtsSuperBlock.OnPtyDestroyed", out _);
            _logger.LogInformationDeferred("[DevPts] Removed slave dentry for PTY index={Index}", $"{index}");
        }
    }
}

/// <summary>
///     Directory inode for devpts root (/dev/pts).
/// </summary>
public class DevPtsDirectoryInode : Inode
{
    private readonly ILogger _logger;
    private readonly PtyManager _ptyManager;

    public DevPtsDirectoryInode(SuperBlock sb, PtyManager ptyManager, ILogger logger)
    {
        SuperBlock = sb;
        Type = InodeType.Directory;
        Mode = 0x1FF; // 0777
        _ptyManager = ptyManager;
        _logger = logger;
        Ino = 1; // Root inode
    }

    public override Dentry? Lookup(string name)
    {
        return FsEncoding.TryEncodeUtf8(name, out var encoded) ? Lookup(encoded) : null;
    }

    public override Dentry? Lookup(ReadOnlySpan<byte> name)
    {
        // Check if the name is a number (PTY index)
        if (!FsEncoding.TryParseAsciiInt32(name, out var index))
            return null;

        // Check if the PTY exists
        if (!_ptyManager.PtyExists(index))
            return null;

        // The dentry should have been created by the OnPtyCreated handler
        // This is just a fallback
        return null;
    }

    public override List<DirectoryEntry> GetEntries()
    {
        var entries = new List<DirectoryEntry>
        {
            new() { Name = ".", Ino = Ino, Type = InodeType.Directory },
            new() { Name = "..", Ino = 1, Type = InodeType.Directory } // Parent is devtmpfs root
        };

        // Add entries for all active PTYs
        // This is a simplified implementation - in reality we'd iterate over _ptyManager
        return entries;
    }
}

/// <summary>
///     Filesystem implementation for devpts.
/// </summary>
public class DevPtsFileSystem : FileSystem
{
    private readonly ISignalBroadcaster _broadcaster;
    private readonly ILogger _logger;
    private readonly PtyManager _ptyManager;

    public DevPtsFileSystem(DeviceNumberManager? devManager = null, PtyManager? ptyManager = null,
        ISignalBroadcaster? broadcaster = null, ILogger? logger = null,
        MemoryRuntimeContext? memoryContext = null) : base(devManager, memoryContext)
    {
        Name = "devpts";
        _logger = logger ?? NullLogger.Instance;
        _ptyManager = ptyManager ?? new PtyManager(_logger);
        _broadcaster = broadcaster ?? NoopSignalBroadcaster.Instance;
    }

    public override SuperBlock ReadSuper(FileSystemType fsType, int flags, string devName, object? data)
    {
        return new DevPtsSuperBlock(_ptyManager, _broadcaster, _logger, DevManager, MemoryContext);
    }
}

file sealed class NoopSignalBroadcaster : ISignalBroadcaster
{
    public static readonly NoopSignalBroadcaster Instance = new();

    public void SignalProcessGroup(FiberTask? task, int pgid, int signal)
    {
    }

    public void SignalForegroundTask(FiberTask? task, int signal)
    {
    }
}
