using System.Runtime.CompilerServices;
using Fiberish.Core;
using Fiberish.Core.Net;
using Fiberish.Core.VFS.TTY;
using Fiberish.Diagnostics;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.VFS;
using Fiberish.X86.Native;

using Microsoft.Extensions.Logging;

#if FIBER_GUEST_I386 && FIBER_GUEST_AARCH64
using SyscallCpu = Fiberish.Core.IGuestCpu;
#else
using SyscallCpu = Fiberish.Core.Engine;
#endif

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    public delegate ValueTask<int> SyscallHandler(Engine engine, uint a1, uint a2, uint a3, uint a4, uint a5,
        uint a6);

    public const uint MountFlagMask = LinuxConstants.MS_RDONLY | LinuxConstants.MS_NOSUID |
                                      LinuxConstants.MS_NODEV | LinuxConstants.MS_NOEXEC;

    private static readonly ILogger Logger = Logging.CreateLogger<SyscallManager>();
    private readonly List<Mount> _containerOwnedMounts = [];
    private readonly FileSystemType _devptsFsType;

    /// <summary>
    ///     Mount namespace containing all mounts and lookup hash.
    /// </summary>
    private readonly MountNamespace _mountNamespace;

    private SharedFdTable _sharedFdTable;
#if FIBER_NATIVE_KERNEL
    private readonly NativeTaskFdTables _taskFdTables = new();
#else
    private bool _ownsInitialFdTable = true;
    private readonly Dictionary<FiberTask, SharedFdTable> _taskFdTables = [];
#endif

    private SharedFdTable CurrentFdTable => CurrentTask is { Exited: false } task && !IsClosed &&
                                            task.Status != FiberTaskStatus.Terminated
        ? GetTaskFdTable(task)
#if FIBER_NATIVE_KERNEL
        : FirstTaskFdTable();
    private SharedFdTable FirstTaskFdTable()
    {
        lock (_taskFdTables.Gate)
        {
            var slot = _taskFdTables.First();
            return slot >= 0 ? _taskFdTables.At(slot).Table : _sharedFdTable;
        }
    }
#else
        : _taskFdTables.Values.FirstOrDefault() ?? _sharedFdTable;
#endif

    private readonly SharedFsState _sharedFsState;
    private readonly SharedUnixSocketNamespace _sharedUnixSocketNamespace;
    private readonly SharedGuestNetworkState _sharedGuestNetworkState;
    private int _closed;
    private SharedLoopbackNetNamespace? _privateNetNamespace;

    private sealed class SharedGuestNetworkState
    {
        public readonly Lock Gate = new();
        public GuestNetworkState? State;
    }

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    public SyscallManager(Engine engine, VMAManager mem, ulong brk, TtyDiscipline? tty = null,
        DeviceNumberManager? deviceNumbers = null)
        : this(engine, mem, brk, tty, deviceNumbers, initializeVdso: true)
    {
    }

    internal SyscallManager(Engine engine, VMAManager mem, ulong brk, TtyDiscipline? tty,
        DeviceNumberManager? deviceNumbers, bool initializeVdso)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(mem);
        if (!ReferenceEquals(engine.MemoryContext, mem.MemoryContext))
            throw new InvalidOperationException("Engine and VMAManager must share the same MemoryRuntimeContext.");

        _mountNamespace = new MountNamespace();
        _sharedFdTable = new SharedFdTable();
        _sharedUnixSocketNamespace = new SharedUnixSocketNamespace();
        _sharedGuestNetworkState = new SharedGuestNetworkState();
        _sharedFsState = new SharedFsState();
        DeviceNumbers = deviceNumbers ?? new DeviceNumberManager();
        CurrentSyscallEngine = engine;
        MemoryContext = mem.MemoryContext;
        Mem = mem;
#if FIBER_NATIVE_KERNEL
        InitializeHeap(mem, brk, brk);
#else
        BrkAddr = brk;
        BrkBase = brk;
#endif
        Tty = tty;
        Futex = new FutexManager();
        SysVShm = new SysVShmManager(MemoryContext, DeviceNumbers);
        SysVSem = new SysVSemManager();

        RegisterEngine(engine);

        // Register default filesystems
        FileSystemRegistry.TryRegister(new FileSystemType
        {
            Name = "hostfs",
            Factory = devMgr => new Hostfs(devMgr),
            FactoryWithContext = (devMgr, memoryContext) => new Hostfs(devMgr, memoryContext)
        });
        FileSystemRegistry.TryRegister(new FileSystemType
        {
            Name = "tmpfs",
            Factory = devMgr => new Tmpfs(devMgr),
            FactoryWithContext = (devMgr, memoryContext) => new Tmpfs(devMgr, memoryContext)
        });
        FileSystemRegistry.TryRegister(new FileSystemType
        {
            Name = "devtmpfs",
            Factory = devMgr => new Tmpfs(devMgr),
            FactoryWithContext = (devMgr, memoryContext) => new Tmpfs(devMgr, memoryContext)
        });
        FileSystemRegistry.TryRegister(new FileSystemType
        {
            Name = "overlay",
            Factory = devMgr => new OverlayFileSystem(devMgr),
            FactoryWithContext = (devMgr, memoryContext) => new OverlayFileSystem(devMgr, memoryContext)
        });
        FileSystemRegistry.TryRegister(new FileSystemType
        {
            Name = "layerfs",
            Factory = devMgr => new LayerFileSystem(devMgr),
            FactoryWithContext = (devMgr, memoryContext) => new LayerFileSystem(devMgr, memoryContext)
        });
        FileSystemRegistry.TryRegister(new FileSystemType
        {
            Name = "silkfs",
            Factory = devMgr => new SilkFileSystem(devMgr),
            FactoryWithContext = (devMgr, memoryContext) => new SilkFileSystem(devMgr, memoryContext)
        });
        FileSystemRegistry.TryRegister(
            new FileSystemType
            {
                Name = "proc",
                Factory = devMgr => new ProcFileSystem(devMgr),
                FactoryWithContext = (devMgr, memoryContext) => new ProcFileSystem(devMgr, memoryContext)
            });

        PtyManager = new PtyManager(Logger);
        var signalBroadcaster = new SignalBroadcasterImpl();
        _devptsFsType = CreateDevPtsFileSystemType(signalBroadcaster);

        // Linux routes memfd, shared-anon and SysV SHM through a shared internal shmem mount.
        MemfdSuperBlock = MemoryContext.GetOrCreateShmSuperBlock(DeviceNumbers);

        // Anonymous inode mount (like Linux's anon_inodefs)
        // Used for timerfd, eventfd, epoll, socket, etc.
        AnonMount = new Mount(MemfdSuperBlock, MemfdSuperBlock.Root)
        {
            Source = "none",
            FsType = "anon_inodefs",
            Options = "rw"
        };
#if FIBER_NATIVE_KERNEL
        AnonMount.Get(); // This manager owns a reusable anonymous mount.
#endif

        if (initializeVdso)
            SetupVDSO();
    }

    private SyscallManager(VMAManager mem, SharedFdTable sharedFdTable,
        SharedUnixSocketNamespace sharedUnixSocketNamespace,
        SharedGuestNetworkState sharedGuestNetworkState,
        SharedFsState sharedFsState,
        FutexManager futex,
        SysVShmManager sysvShm, SysVSemManager sysvSem, ulong brk,
        ulong brkBase,
        bool strace, Dentry devShmRoot, SuperBlock memfdSuperBlock,
        Mount anonMount,
        TtyDiscipline? tty,
        PtyManager ptyManager,
        MountNamespace mountNamespace,
        SharedLoopbackNetNamespace? privateNetNamespace,
        DeviceNumberManager deviceNumbers,
        MemoryRuntimeContext memoryContext)
    {
        ArgumentNullException.ThrowIfNull(mem);
        ArgumentNullException.ThrowIfNull(memoryContext);
        if (!ReferenceEquals(mem.MemoryContext, memoryContext))
            throw new InvalidOperationException("SyscallManager clone must keep VMAManager and MemoryRuntimeContext aligned.");
        Mem = mem;
        MemoryContext = memoryContext;
        _sharedFdTable = sharedFdTable;
        _sharedUnixSocketNamespace = sharedUnixSocketNamespace;
        _sharedGuestNetworkState = sharedGuestNetworkState;
        DeviceNumbers = deviceNumbers;
        Futex = futex;
        SysVShm = sysvShm;
        SysVSem = sysvSem;
#if FIBER_NATIVE_KERNEL
        InitializeHeap(mem, brk, brkBase);
#else
        BrkAddr = brk;
        BrkBase = brkBase;
#endif
        Strace = strace;
        _sharedFsState = sharedFsState;
        DevShmRoot = devShmRoot;
        MemfdSuperBlock = memfdSuperBlock;
        AnonMount = anonMount;
#if FIBER_NATIVE_KERNEL
        AnonMount.Get(); // Cloned managers hold the shared mount independently.
#endif
        Tty = tty;
        PtyManager = ptyManager;

        // Share mount namespace
        _mountNamespace = mountNamespace;
        _devptsFsType = CreateDevPtsFileSystemType(new SignalBroadcasterImpl());

        _privateNetNamespace = privateNetNamespace;
    }

    internal DeviceNumberManager DeviceNumbers { get; }

    public TtyDiscipline? Tty { get; }

    // PTY Manager for /dev/ptmx and /dev/pts/N
    public PtyManager PtyManager { get; } = null!;


    // Ambient engine for the currently executing synchronous syscall only.
    // Do not capture or depend on this across await/callback boundaries.
#if FIBER_AARCH64_SMP
    private Engine _currentSyscallEngine = null!;

    public Engine CurrentSyscallEngine
    {
        get
        {
            var worker = KernelScheduler.ParallelSyscallEngine;
            return worker != null && ReferenceEquals(worker.CurrentSyscallManager, this)
                ? worker
                : _currentSyscallEngine;
        }
        set => _currentSyscallEngine = value;
    }
#else
    public Engine CurrentSyscallEngine { get; set; } = null!;
#endif
    internal FiberTask? CurrentTask => CurrentSyscallEngine?.Owner as FiberTask;
    internal Process? CurrentProcess => CurrentTask?.Process;
    internal MemoryRuntimeContext MemoryContext { get; }

    public VMAManager Mem { get; set; }

    public PosixTimerManager PosixTimers { get; } = new();

    public PathLocation Root => _sharedFsState.Root;
    public PathLocation CurrentWorkingDirectory => _sharedFsState.CurrentWorkingDirectory;

    internal FileMutationContext CreateFileMutationContext(Engine? engine = null, Process? process = null)
    {
        var activeEngine = engine ?? CurrentSyscallEngine;
        if (activeEngine == null)
            return default;

        var activeProcess = process ?? (activeEngine.Owner as FiberTask)?.Process;
        return new FileMutationContext(Mem, activeEngine, activeProcess);
    }

    // For chroot tracking, we keep a PathLocation to the process root.
    public PathLocation ProcessRoot => _sharedFsState.ProcessRoot;
    public Dentry DevShmRoot { get; set; } = null!;
    public SuperBlock MemfdSuperBlock { get; set; } = null!;

    /// <summary>
    ///     Mount for anonymous inode files (timerfd, eventfd, epoll, socket, etc.).
    ///     Similar to Linux's anon_inodefs.
    /// </summary>
    public Mount AnonMount { get; } = null!;

    // System V Shared Memory (Global IPC namespace)
    public SysVShmManager SysVShm { get; }
    public SysVSemManager SysVSem { get; }

    // File Descriptors (Shared if CLONE_FILES)
#if FIBER_AARCH64_SMP || FIBER_NATIVE_KERNEL
    public IReadOnlyDictionary<int, LinuxFile> FDs => CurrentFdTable.Fds;
#else
    public Dictionary<int, LinuxFile> FDs => CurrentFdTable.Fds;
#endif

    public FutexManager Futex { get; }

#if !FIBER_NATIVE_KERNEL
    public ulong BrkAddr { get; set; }
    public ulong BrkBase { get; }
#endif
    public bool Strace { get; set; }

    // Keep the generic dispatcher available for compatibility testing and A/B
    // measurement. Only the selection changes; handlers share the same logic.
    private static readonly bool DefaultImmediateSyscalls =
        Environment.GetEnvironmentVariable("FIBERISH_DISABLE_IMMEDIATE_SYSCALLS") != "1";
    internal bool ImmediateSyscallsEnabled { get; set; } = DefaultImmediateSyscalls;
    public NetworkMode NetworkMode { get; set; } = NetworkMode.Host;

    /// <summary>
    ///     Live, mutable guest network state (interfaces, routes, rules) backing the netlink
    ///     control plane, interface ioctls and /proc/net. Shared across cloned processes in the
    ///     same container and rebuilt when the network mode or the private namespace identity
    ///     changes; mutations persist otherwise.
    /// </summary>
    public GuestNetworkState GuestNetworkState
    {
        get
        {
            var ns = TryGetPrivateNetNamespace();
            lock (_sharedGuestNetworkState.Gate)
            {
                if (_sharedGuestNetworkState.State == null ||
                    _sharedGuestNetworkState.State.SourceMode != NetworkMode ||
                    !ReferenceEquals(_sharedGuestNetworkState.State.SourceNamespace, ns))
                    _sharedGuestNetworkState.State = new GuestNetworkState(NetworkMode, ns);
                return _sharedGuestNetworkState.State;
            }
        }
    }

    internal void InstallCheckpointGuestNetworkState(GuestNetworkState state)
    {
        if (state.SourceMode != NetworkMode || !ReferenceEquals(state.SourceNamespace, TryGetPrivateNetNamespace()))
            throw new InvalidDataException("Restored guest network state belongs to a different namespace.");
        lock (_sharedGuestNetworkState.Gate)
            _sharedGuestNetworkState.State = state;
    }

    /// <summary>
    ///     Gets mount information for /proc/mounts.
    ///     Dynamically generated from the current mount namespace state.
    /// </summary>
    public IEnumerable<(string Source, string Target, string FsType, string Options)> MountInfos =>
        _mountNamespace.GetMountInfos();

    public IEnumerable<MountNamespace.MountInfoEntry> MountInfoEntries =>
        _mountNamespace.GetMountInfoEntries();

    public IReadOnlyList<Mount> Mounts => _mountNamespace.Mounts;
    internal MountNamespace MountNamespace => _mountNamespace;

    /// <summary>
    ///     The root mount (for the filesystem namespace).
    /// </summary>
    public Mount? RootMount
    {
        get => _mountNamespace.RootMount;
        private set => _mountNamespace.RootMount = value;
    }

    public uint SigReturnAddr { get; private set; }
    public uint RtSigReturnAddr { get; private set; }

    internal void RestoreVdsoAddresses(uint sigReturnAddr, uint rtSigReturnAddr)
    {
        SigReturnAddr = sigReturnAddr;
        RtSigReturnAddr = rtSigReturnAddr;
    }

#if !FIBER_AARCH64_SMP && !FIBER_NATIVE_KERNEL
    private HashSet<int> FdCloseOnExecSet => CurrentFdTable.CloseOnExec;
#endif

    public LoopbackNetNamespace GetOrCreatePrivateNetNamespace()
    {
        if (OperatingSystem.IsBrowser())
            return _privateNetNamespace?.Namespace is { Transport: NetworkNamespaceTransport.Tunnel } tunnel
                ? tunnel
                : throw new InvalidOperationException("Browser private networking requires an owner-installed tunnel.");

        return (_privateNetNamespace ??= new SharedLoopbackNetNamespace(LoopbackNetNamespace.Create(0x0A590002u, 24)))
            .Namespace;
    }

    public LoopbackNetNamespace? TryGetPrivateNetNamespace()
    {
        return _privateNetNamespace?.Namespace;
    }

    public void SetPrivateNetNamespace(SharedLoopbackNetNamespace sharedNamespace)
    {
        _privateNetNamespace?.Release();
        _privateNetNamespace = sharedNamespace.AddRef();
    }

    private static void PinPathLocation(PathLocation loc, string reason)
    {
        loc.Mount?.Get();
        loc.Dentry?.Get(reason);
        loc.Dentry?.Inode?.AcquireRef(InodeRefKind.PathPin, reason);
    }

    private static void UnpinPathLocation(PathLocation loc, string reason)
    {
        loc.Dentry?.Inode?.ReleaseRef(InodeRefKind.PathPin, reason);
        loc.Dentry?.Put(reason);
        loc.Mount?.Put();
    }

    internal void UpdateCurrentWorkingDirectory(PathLocation next, string reason)
    {
        _sharedFsState.UpdateCurrentWorkingDirectory(next, reason);
    }

    internal void UpdateProcessRoot(PathLocation next, string reason)
    {
        _sharedFsState.UpdateProcessRoot(next, reason);
    }

    public void InitializeRoot(Dentry root, Mount rootMount)
    {
        var newRoot = new PathLocation(root, rootMount);
        _sharedFsState.ReplaceAll(newRoot, newRoot, newRoot, "initialize");
        RootMount = rootMount;

        RegisterMount(RootMount, null, root);
    }

    public Mount CreateRootMount(SuperBlock sb, RootMountOptions? options = null)
    {
        options ??= new RootMountOptions();
        var flags = options.Flags ?? ParseMountFlagsFromOptions(options.Options);
        if (sb is LayerSuperBlock) flags |= LinuxConstants.MS_RDONLY;
        var mountRoot = options.Root ?? sb.Root;
        var mount = new Mount(sb, mountRoot)
        {
            Flags = flags,
            Source = options.Source,
            FsType = options.FsType,
            Options = options.Options
        };
        return mount;
    }

    public void MountRoot(Mount rootMount)
    {
        if (rootMount == null) throw new ArgumentNullException(nameof(rootMount));
        InitializeRoot(rootMount.Root, rootMount);
    }

    public void MountRoot(SuperBlock sb, RootMountOptions? options = null)
    {
        MountRoot(CreateRootMount(sb, options));
    }

    public void MountRootHostfs(string hostPath, string options = "rw,relatime")
    {
        var hostFsType = FileSystemRegistry.Get("hostfs")!;
        var sb = hostFsType.CreateFileSystem(DeviceNumbers, MemoryContext).ReadSuper(hostFsType, 0, hostPath, options);
        MountRoot(sb, new RootMountOptions
        {
            Source = hostPath,
            FsType = "hostfs",
            Options = options
        });
    }

    public void MountRootOverlay(string hostRoot, string upperName = "overlay_upper",
        string options = "rw,relatime,lowerdir=/,upperdir=/overlay_upper,workdir=/work")
    {
        MountRootOverlayWithUpper(hostRoot, "tmpfs", upperName, options);
    }

    public void MountRootOverlayWithUpper(string hostRoot, string upperFsType, string upperSource,
        string options = "rw,relatime,lowerdir=/,upperdir=/overlay_upper,workdir=/work")
    {
        var hostFsType = FileSystemRegistry.Get("hostfs")!;
        var lowerSb = hostFsType.CreateFileSystem(DeviceNumbers, MemoryContext).ReadSuper(hostFsType, 0, hostRoot, null);
        MountRootOverlayWithLower(lowerSb, upperFsType, upperSource, options);
    }

    public void MountRootOverlayWithLower(SuperBlock lowerSb, string upperFsType, string upperSource,
        string options = "rw,relatime,lowerdir=/,upperdir=/overlay_upper,workdir=/work", object? upperFileSystemData = null)
    {
        var upperType = FileSystemRegistry.Get(upperFsType) ??
                        throw new Exception($"Upper filesystem not registered: {upperFsType}");
        var overlayFsType = FileSystemRegistry.Get("overlay")!;
        var upperSb = upperType.CreateFileSystem(DeviceNumbers, MemoryContext).ReadSuper(upperType, 0, upperSource, upperFileSystemData);

        var overlayOptions = new OverlayMountOptions { Lower = lowerSb, Upper = upperSb };
        var overlaySb = overlayFsType.CreateFileSystem(DeviceNumbers, MemoryContext)
            .ReadSuper(overlayFsType, 0, "root_overlay", overlayOptions);

        MountRoot(overlaySb, new RootMountOptions
        {
            Source = "overlay",
            FsType = "overlay",
            Options = options
        });
    }

    public FramebufferDevice? Framebuffer { get; set; }

    public void MountStandardDev(TtyDiscipline? tty = null, bool ensureMountPoint = true)
    {
        var devLoc = ensureMountPoint ? EnsureDirectory(Root, FsName.FromString("dev")) : PathWalk("/dev");
        var devFsType = FileSystemRegistry.Get("devtmpfs")!;
        var devSb = devFsType.CreateFileSystem(DeviceNumbers, MemoryContext).ReadSuper(devFsType, 0, "dev", null);

        if (devLoc.IsValid && devLoc.Dentry!.Inode?.Type == InodeType.Directory)
        {
            var devMount = CreateDetachedMount(devSb, "devtmpfs", "devtmpfs", 0);
            var attachRc = AttachDetachedMount(devMount, devLoc);
            if (attachRc != 0)
                Logger.LogWarningDeferred("Failed to mount devtmpfs at /dev: rc={Rc}", $"{attachRc}");
        }
        else
        {
            Logger.LogWarning("/dev not found in rootfs, skipping devtmpfs mount.");
        }

        // Initialize stdio FDs (uses devSb which might or might not be mounted)
        InitStdio(devSb, tty ?? Tty);

        // Mount devpts through the mounted /dev to avoid creating pts under a detached devtmpfs root.
        var mountedDevLoc = PathWalk("/dev");
        if (mountedDevLoc.IsValid && mountedDevLoc.Dentry!.Inode?.Type == InodeType.Directory)
        {
            var ptsLoc = EnsureDirectory(mountedDevLoc, FsName.FromString("pts"));
            var devptsSb = _devptsFsType.CreateFileSystem(DeviceNumbers, MemoryContext)
                .ReadSuper(_devptsFsType, 0, "devpts", null);
            var devptsMount = CreateDetachedMount(devptsSb, "devpts", "devpts", 0, "gid=5,mode=620");
            var attachRc = AttachDetachedMount(devptsMount, ptsLoc);
            if (attachRc != 0)
                Logger.LogWarningDeferred("Failed to mount devpts at /dev/pts: rc={Rc}", $"{attachRc}");
            RegisterVirtualCharacterDevice("fuse", sb => new FuseDeviceInode(sb));
        }
        else
        {
            Logger.LogWarning("/dev not mounted, skipping /dev/pts mount.");
        }
    }

    public void RegisterVirtualCharacterDevice(string path, Func<SuperBlock, Inode> createInode)
    {
        var dev = PathWalk("/dev");
        if (dev.Mount?.FsType != "devtmpfs" || dev.Dentry?.Inode is not TmpfsInode)
            throw new IOException("Virtual character devices require a mounted /dev devtmpfs.");
        var parts = path.Split('/');
        if (parts.Any(part => part is "" or "." or ".."))
            throw new ArgumentException("Expected a relative device path under /dev.", nameof(path));
        for (var i = 0; i < parts.Length - 1; i++)
            dev = EnsureDirectory(dev, FsName.FromString(parts[i]));

        var name = FsName.FromString(parts[^1]);
        var superBlock = dev.Dentry!.SuperBlock;
        var entry = new Dentry(name, createInode(superBlock), dev.Dentry, superBlock);
        ((TmpfsInode)dev.Dentry.Inode!).RegisterChild(dev.Dentry, name, entry);
    }

    private FileSystemType CreateDevPtsFileSystemType(ISignalBroadcaster signalBroadcaster)
    {
        return new FileSystemType
        {
            Name = "devpts",
            Factory = devMgr => new DevPtsFileSystem(devMgr, PtyManager, signalBroadcaster, Logger),
            FactoryWithContext = (devMgr, memoryContext) =>
                new DevPtsFileSystem(devMgr, PtyManager, signalBroadcaster, Logger, memoryContext)
        };
    }

    public void MountStandardProc(bool ensureMountPoint = true)
    {
        var procLoc = ensureMountPoint ? EnsureDirectory(Root, FsName.FromString("proc")) : PathWalk("/proc");
        if (procLoc.IsValid && procLoc.Dentry!.Inode?.Type == InodeType.Directory)
        {
            var procFsType = FileSystemRegistry.Get("proc")!;
            var procSb = procFsType.CreateFileSystem(DeviceNumbers, MemoryContext).ReadSuper(procFsType, 0, "proc", this);
            var procMount = CreateDetachedMount(procSb, "proc", "proc", 0);
            var attachRc = AttachDetachedMount(procMount, procLoc);
            if (attachRc != 0)
                Logger.LogWarningDeferred("Failed to mount procfs at /proc: rc={Rc}", $"{attachRc}");
        }
        else
        {
            Logger.LogWarning("/proc not found in rootfs, skipping procfs mount.");
        }
    }

    public void MountStandardShm()
    {
        var tmpFsType = FileSystemRegistry.Get("tmpfs")!;
        var shmSb = tmpFsType.CreateFileSystem(DeviceNumbers, MemoryContext).ReadSuper(tmpFsType, 0, "shm", null);

        // Resolve through the mounted /dev to avoid creating shm under a detached devtmpfs root.
        var devLoc = PathWalk("/dev");
        if (devLoc.IsValid && devLoc.Dentry!.Inode?.Type == InodeType.Directory)
        {
            var shmLoc = EnsureDirectory(devLoc, FsName.FromString("shm"));
            var shmMount = CreateDetachedMount(shmSb, "tmpfs", "tmpfs",
                LinuxConstants.MS_NOSUID | LinuxConstants.MS_NODEV);
            var attachRc = AttachDetachedMount(shmMount, shmLoc);
            if (attachRc != 0)
                Logger.LogWarningDeferred("Failed to mount tmpfs at /dev/shm: rc={Rc}", $"{attachRc}");
        }
        else
        {
            Logger.LogWarning("/dev not mounted, skipping /dev/shm mount.");
        }

        DevShmRoot = shmSb.Root; // Always init DevShmRoot
    }

    public void CreateStandardTmp(bool ensureMountPoint = true)
    {
        if (ensureMountPoint) EnsureDirectory(Root, FsName.FromString("tmp"));
    }

    public void MountStandardRun(int uid = 0, int gid = 0, int mode = 0x41FF)
    {
        var tmpFsType = FileSystemRegistry.Get("tmpfs");
        if (tmpFsType == null)
        {
            Logger.LogWarning("tmpfs filesystem type is not registered; skipping /run mount.");
            return;
        }

        var runSb = tmpFsType.CreateFileSystem(DeviceNumbers, MemoryContext).ReadSuper(tmpFsType, 0, "run", null);
        if (runSb.Root?.Inode != null)
        {
            runSb.Root.Inode.Uid = uid;
            runSb.Root.Inode.Gid = gid;
            runSb.Root.Inode.Mode = mode;
        }

        var runLoc = EnsureDirectory(Root, FsName.FromString("run"));
        var runMount = CreateDetachedMount(runSb, "tmpfs", "tmpfs",
            LinuxConstants.MS_NOSUID | LinuxConstants.MS_NODEV);
        var attachRc = AttachDetachedMount(runMount, runLoc);
        if (attachRc != 0)
            Logger.LogWarningDeferred("Failed to mount tmpfs at /run: rc={Rc}", $"{attachRc}");
    }

    internal void SetupVDSO()
    {
        if (SigReturnAddr != 0)
            ProcessAddressSpaceSync.Munmap(Mem, CurrentSyscallEngine, SigReturnAddr & LinuxConstants.PageMask,
                LinuxConstants.PageSize);

        // Map vDSO page writable for setup first, then reprotect it RX after the trampolines are installed.
        var vdsoAddr = checked((uint)(Mem.Layout?.VdsoBaseHint ?? LinuxConstants.TaskSize32 - LinuxConstants.PageSize));
        ProcessAddressSpaceSync.Mmap(Mem, CurrentSyscallEngine, vdsoAddr, 4096, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[vdso]");

        // Prefault a writable private page for initial setup.
        if (!Mem.PrefaultRange(vdsoAddr, 4096, CurrentSyscallEngine, true))
            throw new OutOfMemoryException("Failed to allocate vDSO page");

        SigReturnAddr = vdsoAddr;
        if (CurrentSyscallEngine.IsAArch64)
        {
            // __kernel_rt_sigreturn: mov x8, #139; svc #0
            ReadOnlySpan<byte> rtSigReturn = [0x68, 0x11, 0x80, 0xd2, 0x01, 0x00, 0x00, 0xd4];
            if (!CurrentSyscallEngine.CopyToUser(vdsoAddr, rtSigReturn))
                throw new InvalidOperationException("Failed to write AArch64 signal return trampoline");
            RtSigReturnAddr = vdsoAddr;
        }
        else
        {
            // __kernel_sigreturn: pop eax; mov eax, 119; int 0x80
            ReadOnlySpan<byte> sigret = [0x58, 0xB8, 0x77, 0x00, 0x00, 0x00, 0xCD, 0x80];
            if (!CurrentSyscallEngine.CopyToUser(vdsoAddr, sigret))
                Logger.LogError("Failed to write sigreturn trampoline to vDSO");

            // __kernel_rt_sigreturn: mov eax, 173; int 0x80
            ReadOnlySpan<byte> rtsigret = [0xB8, 0xAD, 0x00, 0x00, 0x00, 0xCD, 0x80];
            if (!CurrentSyscallEngine.CopyToUser(vdsoAddr + 16, rtsigret))
                Logger.LogError("Failed to write rt_sigreturn trampoline to vDSO");
            RtSigReturnAddr = vdsoAddr + 16;
        }

        // Switch to the final RX permissions through mprotect so the VMA metadata stays in sync with the engine.
        var mprotectRc = ProcessAddressSpaceSync.Mprotect(Mem, CurrentSyscallEngine, vdsoAddr, 4096,
            Protection.Read | Protection.Exec);
        if (mprotectRc != 0)
            throw new InvalidOperationException($"Failed to reprotect vDSO page: rc={mprotectRc}");

        if (Logger.IsEnabled(LogLevel.Information))
            Logger.LogInformationDeferred("vDSO mapped at 0x{Addr:x}, sigreturn=0x{S:x}, rt_sigreturn=0x{R:x}", $"{vdsoAddr}{SigReturnAddr}{RtSigReturnAddr}");
    }

    private static PathLocation EnsureDirectory(PathLocation parent, FsName name)
    {
        var parentDentry = parent.Dentry!;

        if (parentDentry.TryGetCachedChild(name, out var cached)) return new PathLocation(cached, parent.Mount);

        var dentry = parentDentry.Inode!.Lookup(name);
        if (dentry == null)
        {
            dentry = new Dentry(name, null, parentDentry, parentDentry.SuperBlock);
            var mkdirRc = parentDentry.Inode.Mkdir(dentry, 0x1FF, 0, 0); // 777
            if (mkdirRc < 0)
            {
                var nameText = name.ToDebugString();
                Logger.LogWarningDeferred("Failed to create directory {Name}: rc={Rc}", $"{nameText}{mkdirRc}");
                throw new IOException($"Failed to create directory {nameText}: rc={mkdirRc}");
            }
        }
        else if (dentry.Inode?.Type != InodeType.Directory)
        {
            throw new Exception($"Path /{name.ToDebugString()} exists but is not a directory");
        }

        parentDentry.CacheChild(dentry, "SyscallManager.EnsureDirectory");
        return new PathLocation(dentry, parent.Mount);
    }

    private static Dentry EnsureFileMountPoint(PathLocation parent, FsName name)
    {
        var parentDentry = parent.Dentry!;

        if (parentDentry.TryGetCachedChild(name, out var cachedDentry))
        {
            if (cachedDentry.Inode?.Type != InodeType.File)
                throw new Exception($"Path /{name} exists but is not a file");
            return cachedDentry;
        }

        var dentry = parentDentry.Inode!.Lookup(name);
        if (dentry == null)
        {
            dentry = new Dentry(name, null, parentDentry, parentDentry.SuperBlock);
            var createRc = parentDentry.Inode.Create(dentry, 0x1FF, 0, 0); // 777
            if (createRc < 0)
            {
                Logger.LogWarningDeferred("Failed to create file mount point {Name}: rc={Rc}", $"{name.ToDebugString()}{createRc}");
                dentry.Instantiate(new PlaceholderInode(parentDentry.SuperBlock));
            }
        }
        else if (dentry.Inode?.Type != InodeType.File)
        {
            throw new Exception($"Path /{name.ToDebugString()} exists but is not a file");
        }

        parentDentry.CacheChild(dentry, "SyscallManager.EnsureFileMountPoint");
        return dentry;
    }

    private static Dentry EnsureRegularFile(PathLocation parent, FsName name, int mode)
    {
        var parentDentry = parent.Dentry!;

        if (parentDentry.TryGetCachedChild(name, out var cachedDentry))
        {
            if (cachedDentry.Inode?.Type != InodeType.File)
                throw new Exception($"Path /{name} exists but is not a file");
            return cachedDentry;
        }

        var dentry = parentDentry.Inode!.Lookup(name);
        if (dentry == null)
        {
            dentry = new Dentry(name, null, parentDentry, parentDentry.SuperBlock);
            var createRc = parentDentry.Inode.Create(dentry, mode, 0, 0);
            if (createRc < 0)
            {
                var nameText = name.ToDebugString();
                Logger.LogWarningDeferred("Failed to create file {Name}: rc={Rc}", $"{nameText}{createRc}");
                throw new IOException($"Failed to create file {nameText}: rc={createRc}");
            }
        }
        else if (dentry.Inode?.Type != InodeType.File)
        {
            throw new Exception($"Path /{name.ToDebugString()} exists but is not a file");
        }

        parentDentry.CacheChild(dentry, "SyscallManager.EnsureRegularFile");
        return dentry;
    }

    public void MountHostfs(string hostPath, string guestPath, bool readOnly = false)
    {
        var parts = guestPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) throw new ArgumentException("Cannot mount at root");

        var current = Root;
        for (var i = 0; i < parts.Length - 1; i++) current = EnsureDirectory(current, FsName.FromString(parts[i]));

        var name = FsName.FromString(parts[^1]);
        var isFile = File.Exists(hostPath);
        var isDir = Directory.Exists(hostPath);

        // Create the mount point if it doesn't exist
        if (isDir)
            EnsureDirectory(current, name);
        else if (isFile)
            EnsureFileMountPoint(current, name);
        else
            throw new FileNotFoundException("Host path not found", hostPath);

        var fsCtx = new FsContextFile(AnonMount.Root, AnonMount, "hostfs");
        fsCtx.SetString("source", hostPath);
        if (readOnly)
            fsCtx.SetFlag("ro");
        else
            fsCtx.SetFlag("rw");

        fsCtx.State = FsContextState.Created;

        var mountRc = CreateDetachedMountFromFsContext(fsCtx, 0, out var detachedMount);
        if (mountRc != 0 || detachedMount == null)
            throw new IOException($"Failed to create detached hostfs mount: rc={mountRc}");

        var mountHandle = new MountFile(detachedMount);
        try
        {
            if (!current.Dentry!.TryGetCachedChild(name, out var mountPoint))
                throw new IOException($"Mount point not found after ensure: {name.ToDebugString()}");
            var targetLoc = new PathLocation(mountPoint, current.Mount);
            var attachRc = AttachDetachedMount(mountHandle.Mount!, targetLoc);
            if (attachRc != 0)
                throw new IOException($"Failed to attach detached hostfs mount: rc={attachRc}");
        }
        finally
        {
            mountHandle.Close();
        }
    }

    public void MountDetachedTmpfsFile(string guestPath, string sourceName, ReadOnlySpan<byte> content,
        bool readOnly = true)
    {
        var parts = guestPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) throw new ArgumentException("Cannot mount at root");

        var current = Root;
        for (var i = 0; i < parts.Length - 1; i++) current = EnsureDirectory(current, FsName.FromString(parts[i]));

        var name = FsName.FromString(parts[^1]);
        EnsureFileMountPoint(current, name);

        var fsCtx = new FsContextFile(AnonMount.Root, AnonMount, "tmpfs");
        fsCtx.SetString("source", $"detached:{sourceName}");
        fsCtx.SetFlag("nosuid");
        fsCtx.SetFlag("nodev");
        if (readOnly) fsCtx.SetFlag("ro");
        fsCtx.State = FsContextState.Created;

        var resolveRc = ResolveFsContextMountPlan(fsCtx, 0, out var sb, out var mountSource, out var fsTypeName,
            out var mountFlags, out var extraOptions);
        if (resolveRc != 0 || sb == null || string.IsNullOrEmpty(mountSource) || string.IsNullOrEmpty(fsTypeName))
            throw new IOException($"Failed to resolve fs context: rc={resolveRc}");

        var fileDentry = new Dentry(FsName.FromString(sourceName), null, sb.Root, sb);
        var createRc = sb.Root.Inode!.Create(fileDentry, 0x1A4, 0, 0); // 0644
        if (createRc < 0)
            throw new IOException($"Failed to create detached tmpfs file inode: rc={createRc}");
        if (!content.IsEmpty)
        {
            var file = new LinuxFile(fileDentry, FileFlags.O_WRONLY, null!);
            try
            {
                fileDentry.Inode!.Open(file);
                var rc = fileDentry.Inode.WriteFromHost(null, file, content, 0);
                if (rc < 0) throw new IOException($"Failed to write detached tmpfs file: rc={rc}");
            }
            finally
            {
                fileDentry.Inode!.Release(file);
            }
        }

        sb.Root = fileDentry;
        sb.Root.Parent = sb.Root;

        // Align with detached mount fd semantics:
        // 1) create detached mount, 2) hold via MountFile handle, 3) attach to target.
        var detachedMount = CreateDetachedMount(sb, mountSource!, fsTypeName!, mountFlags, extraOptions);
        var mountHandle = new MountFile(detachedMount);
        try
        {
            if (!current.Dentry!.TryGetCachedChild(name, out var mountPoint))
                throw new IOException($"Mount point not found after ensure: {name.ToDebugString()}");
            var targetLoc = new PathLocation(mountPoint, current.Mount);
            var attachRc = AttachDetachedMount(mountHandle.Mount!, targetLoc);
            if (attachRc != 0) throw new IOException($"Failed to attach detached tmpfs mount: rc={attachRc}");
            PinContainerMount(mountHandle.Mount!);
        }
        finally
        {
            mountHandle.Close();
        }
    }

    public Mount CreateDetachedTmpfsMount(string sourceName, bool readOnly = false)
    {
        var fsCtx = new FsContextFile(AnonMount.Root, AnonMount, "tmpfs");
        fsCtx.SetString("source", $"detached:{sourceName}");
        fsCtx.SetFlag("nosuid");
        fsCtx.SetFlag("nodev");
        if (readOnly)
            fsCtx.SetFlag("ro");
        else
            fsCtx.SetFlag("rw");
        fsCtx.State = FsContextState.Created;

        var mountRc = CreateDetachedMountFromFsContext(fsCtx, 0, out var detachedMount);
        if (mountRc != 0 || detachedMount == null)
            throw new IOException($"Failed to create detached tmpfs mount: rc={mountRc}");

        return detachedMount;
    }

    private void RewriteFileFromStart(LinuxFile file, ReadOnlySpan<byte> content, string targetDescription)
    {
        var truncateRc = file.OpenedInode!.Truncate(0, CreateFileMutationContext());
        if (truncateRc < 0)
            throw new IOException($"Failed to truncate {targetDescription}: rc={truncateRc}");

        if (content.IsEmpty)
            return;

        var writeRc = file.OpenedInode.WriteFromHost(null, file, content, 0);
        if (writeRc < 0)
            throw new IOException($"Failed to write {targetDescription}: rc={writeRc}");
        if (writeRc != content.Length)
            throw new IOException(
                $"Short write while writing {targetDescription}: expected={content.Length} actual={writeRc}");
    }

    public void WriteFileInDetachedMount(Mount sourceMount, string relativePath, ReadOnlySpan<byte> content,
        int mode = 0x1A4)
    {
        relativePath = relativePath.Trim('/');
        var parts = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) throw new ArgumentException("Cannot write detached mount root", nameof(relativePath));

        var current = new PathLocation(sourceMount.Root, sourceMount);
        for (var i = 0; i < parts.Length - 1; i++) current = EnsureDirectory(current, FsName.FromString(parts[i]));

        var name = FsName.FromString(parts[^1]);
        EnsureRegularFile(current, name, mode);

        var loc = PathWalkWithFlags(relativePath, new PathLocation(sourceMount.Root, sourceMount),
            LookupFlags.FollowSymlink);
        if (!loc.IsValid || loc.Dentry?.Inode?.Type != InodeType.File)
            throw new IOException($"Detached mount file path not found after ensure: {relativePath}");

        var file = new LinuxFile(loc.Dentry, FileFlags.O_WRONLY, sourceMount);
        try
        {
            RewriteFileFromStart(file, content, $"detached mount file {relativePath}");
        }
        finally
        {
            file.Close();
        }
    }

    public void CreateSymlinkInDetachedMount(Mount sourceMount, string relativePath, string target)
    {
        var parts = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) throw new ArgumentException("Cannot replace the mount root", nameof(relativePath));

        var current = new PathLocation(sourceMount.Root, sourceMount);
        for (var i = 0; i < parts.Length - 1; i++) current = EnsureDirectory(current, FsName.FromString(parts[i]));

        var parent = current.Dentry!;
        var link = new Dentry(FsName.FromString(parts[^1]), null, parent, parent.SuperBlock);
        var rc = parent.Inode!.Symlink(link, target, 0, 0);
        if (rc != 0) throw new IOException($"Could not create detached mount link {relativePath}: rc={rc}");
    }

    public void BindMountSubtree(Mount sourceMount, string relativePath, string guestPath, bool readOnly = false)
    {
        relativePath = relativePath.Trim('/');
        var srcLoc = string.IsNullOrEmpty(relativePath)
            ? new PathLocation(sourceMount.Root, sourceMount)
            : PathWalkWithFlags(relativePath, new PathLocation(sourceMount.Root, sourceMount),
                LookupFlags.FollowSymlink);
        if (!srcLoc.IsValid || srcLoc.Dentry?.Inode == null)
            throw new FileNotFoundException("Detached mount source path not found", relativePath);

        var parts = guestPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) throw new ArgumentException("Cannot mount at root", nameof(guestPath));

        var current = Root;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            var parent = PathWalkWithFlags(parts[i], current, LookupFlags.FollowSymlink);
            if (parent.IsValid && parent.Dentry?.Inode?.Type != InodeType.Directory)
                throw new IOException($"Bind mount parent is not a directory: {parts[i]}");
            current = parent.IsValid ? parent : EnsureDirectory(current, FsName.FromString(parts[i]));
        }

        var name = FsName.FromString(parts[^1]);
        if (srcLoc.Dentry.Inode.Type == InodeType.Directory)
            EnsureDirectory(current, name);
        else
            EnsureFileMountPoint(current, name);

        if (!current.Dentry!.TryGetCachedChild(name, out var mountPoint))
            throw new IOException($"Mount point not found after ensure: {name.ToDebugString()}");

        var bindMount = sourceMount.Clone(srcLoc.Dentry);
        bindMount.Source = string.IsNullOrWhiteSpace(relativePath)
            ? sourceMount.Source
            : $"{sourceMount.Source}:{relativePath}";
        bindMount.FsType = "none";
        bindMount.Flags = sourceMount.Flags & (LinuxConstants.MS_NOSUID | LinuxConstants.MS_NODEV |
                                               LinuxConstants.MS_NOEXEC | LinuxConstants.MS_RDONLY);
        if (readOnly)
            bindMount.Flags |= LinuxConstants.MS_RDONLY;
        bindMount.Options = BuildMountOptions(bindMount.Flags);

        bindMount.Get();
        try
        {
            var targetLoc = new PathLocation(mountPoint, current.Mount);
            var attachRc = AttachDetachedMount(bindMount, targetLoc);
            if (attachRc != 0)
                throw new IOException($"Failed to attach bind mount for {relativePath} -> {guestPath}: rc={attachRc}");
        }
        finally
        {
            bindMount.Put();
        }
    }

    public void WriteGuestFile(string guestPath, ReadOnlySpan<byte> content, int mode = 0x1A4)
    {
        var parts = guestPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) throw new ArgumentException("Cannot write root");

        var current = Root;
        for (var i = 0; i < parts.Length - 1; i++) current = EnsureDirectory(current, FsName.FromString(parts[i]));

        var name = FsName.FromString(parts[^1]);
        EnsureRegularFile(current, name, mode);

        var loc = PathWalk(guestPath);
        if (!loc.IsValid || loc.Dentry?.Inode?.Type != InodeType.File || loc.Mount == null)
            throw new IOException($"Guest file path not found after ensure: {guestPath}");

        var file = new LinuxFile(loc.Dentry, FileFlags.O_WRONLY, loc.Mount);
        try
        {
            RewriteFileFromStart(file, content, $"guest file {guestPath}");
        }
        finally
        {
            file.Close();
        }
    }

    public void PinContainerMount(Mount mount)
    {
        mount.Get();
        _containerOwnedMounts.Add(mount);
    }

    public void ReleaseContainerPins()
    {
        for (var i = _containerOwnedMounts.Count - 1; i >= 0; i--)
            _containerOwnedMounts[i].Put();
        _containerOwnedMounts.Clear();
    }

    public Mount CreateDetachedMount(SuperBlock sb, string source, string fsType, uint flags,
        string? extraOptions = null)
    {
        if (sb is LayerSuperBlock) flags |= LinuxConstants.MS_RDONLY;
        return new Mount(sb, sb.Root)
        {
            Source = source,
            FsType = fsType,
            Flags = flags,
            Options = BuildMountOptions(flags, extraOptions)
        };
    }

    public static string BuildMountOptions(uint flags, string? extraOptions = null)
    {
        var opts = new List<string> { (flags & LinuxConstants.MS_RDONLY) != 0 ? "ro" : "rw" };
        if ((flags & LinuxConstants.MS_NOSUID) != 0) opts.Add("nosuid");
        if ((flags & LinuxConstants.MS_NODEV) != 0) opts.Add("nodev");
        if ((flags & LinuxConstants.MS_NOEXEC) != 0) opts.Add("noexec");
        opts.Add("relatime");
        if (!string.IsNullOrWhiteSpace(extraOptions)) opts.Add(extraOptions!);
        return string.Join(",", opts);
    }

    public static uint ApplyMountFlagUpdate(uint currentFlags, uint setMask, uint clearMask)
    {
#if FIBER_NATIVE_KERNEL
        return NativeMountPolicy.UpdateFlags(currentFlags, setMask, clearMask);
#else
        currentFlags &= ~clearMask;
        currentFlags |= setMask;
        return currentFlags;
#endif
    }

    public static uint MapMountAttrToMountFlags(ulong attrMask)
    {
#if FIBER_NATIVE_KERNEL
        return NativeMountPolicy.MapAttrs(attrMask);
#else
        uint flags = 0;
        const ulong MOUNT_ATTR_RDONLY = 0x00000001;
        const ulong MOUNT_ATTR_NOSUID = 0x00000002;
        const ulong MOUNT_ATTR_NODEV = 0x00000004;
        const ulong MOUNT_ATTR_NOEXEC = 0x00000008;
        if ((attrMask & MOUNT_ATTR_RDONLY) != 0) flags |= LinuxConstants.MS_RDONLY;
        if ((attrMask & MOUNT_ATTR_NOSUID) != 0) flags |= LinuxConstants.MS_NOSUID;
        if ((attrMask & MOUNT_ATTR_NODEV) != 0) flags |= LinuxConstants.MS_NODEV;
        if ((attrMask & MOUNT_ATTR_NOEXEC) != 0) flags |= LinuxConstants.MS_NOEXEC;
        return flags;
#endif
    }

    public static void RefreshMountOptions(Mount mount)
    {
        mount.Options = BuildMountOptions(mount.Flags);
    }

    public static uint ParseMountFlagsFromOptions(string? options)
    {
        if (string.IsNullOrWhiteSpace(options)) return 0;
        uint flags = 0;
        var tokens = options.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var token in tokens)
            switch (token)
            {
                case "ro":
                    flags |= LinuxConstants.MS_RDONLY;
                    break;
                case "rw":
                    flags &= ~LinuxConstants.MS_RDONLY;
                    break;
                case "nosuid":
                    flags |= LinuxConstants.MS_NOSUID;
                    break;
                case "nodev":
                    flags |= LinuxConstants.MS_NODEV;
                    break;
                case "noexec":
                    flags |= LinuxConstants.MS_NOEXEC;
                    break;
            }

        return flags;
    }

    public int CreateDetachedMountFromFsContext(FsContextFile fsCtx, uint mountAttrs, out Mount? detachedMount,
        int readSuperFlags = 0)
    {
        detachedMount = null;
        var rc = ResolveFsContextMountPlan(fsCtx, mountAttrs, out var sb, out var source, out var fsType, out var flags,
            out var extraOptions, readSuperFlags);
        if (rc != 0) return rc;
        detachedMount = CreateDetachedMount(sb!, source!, fsType!, flags, extraOptions);
        return 0;
    }

    public int ResolveFsContextMountPlan(FsContextFile fsCtx, uint mountAttrs, out SuperBlock? sb, out string? source,
        out string? fsTypeName, out uint flags, out string? extraOptions, int readSuperFlags = 0)
    {
        sb = null;
        source = null;
        fsTypeName = null;
        flags = 0;
        extraOptions = null;

        var fsType = FileSystemRegistry.Get(fsCtx.FsType);
        if (fsType == null) return -(int)Errno.ENODEV;

        extraOptions = fsCtx.BuildMountDataString();
        source = string.IsNullOrEmpty(fsCtx.Source) ? fsCtx.FsType : fsCtx.Source;
        fsTypeName = fsCtx.FsType;

        var readSuperDataRc = BuildReadSuperData(fsCtx, extraOptions, out var readSuperData);
        if (readSuperDataRc != 0) return readSuperDataRc;

        try
        {
            sb = fsType.CreateFileSystem(DeviceNumbers, MemoryContext).ReadSuper(fsType, readSuperFlags, source!,
                readSuperData);
        }
        catch
        {
            return -(int)Errno.EINVAL;
        }

        if (fsCtx.FlagOptions.Contains("ro")) flags |= LinuxConstants.MS_RDONLY;
        if (fsCtx.FlagOptions.Contains("nosuid")) flags |= LinuxConstants.MS_NOSUID;
        if (fsCtx.FlagOptions.Contains("nodev")) flags |= LinuxConstants.MS_NODEV;
        if (fsCtx.FlagOptions.Contains("noexec")) flags |= LinuxConstants.MS_NOEXEC;

        flags |= MapMountAttrToMountFlags(mountAttrs);
        return 0;
    }

    public FsContextFile BuildFsContextFromLegacyMount(string fsType, string source, uint flags, string? dataString)
    {
        var fsCtx = new FsContextFile(AnonMount.Root, AnonMount, fsType);
        if (!string.IsNullOrEmpty(source)) fsCtx.SetString("source", source);

        if ((flags & LinuxConstants.MS_RDONLY) != 0) fsCtx.SetFlag("ro");
        else fsCtx.SetFlag("rw");
        if ((flags & LinuxConstants.MS_NOSUID) != 0) fsCtx.SetFlag("nosuid");
        if ((flags & LinuxConstants.MS_NODEV) != 0) fsCtx.SetFlag("nodev");
        if ((flags & LinuxConstants.MS_NOEXEC) != 0) fsCtx.SetFlag("noexec");

        if (!string.IsNullOrWhiteSpace(dataString))
        {
            var tokens = dataString.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var token in tokens)
            {
                var eq = token.IndexOf('=');
                if (eq <= 0)
                {
                    fsCtx.SetFlag(token);
                    continue;
                }

                var key = token[..eq];
                var value = token[(eq + 1)..];
                if (!string.IsNullOrEmpty(key))
                    fsCtx.SetString(key, value);
            }
        }

        fsCtx.State = FsContextState.Created;
        return fsCtx;
    }

    private int BuildReadSuperData(FsContextFile fsCtx, string? extraOptions, out object? data)
    {
        data = extraOptions;
        if (!string.Equals(fsCtx.FsType, "overlay", StringComparison.Ordinal))
            return 0;

        return BuildOverlayMountOptions(extraOptions, out data);
    }

    private int BuildOverlayMountOptions(string? optionString, out object? data)
    {
        data = null;
        if (string.IsNullOrWhiteSpace(optionString))
            return -(int)Errno.EINVAL;

        string? lowerdir = null;
        string? upperdir = null;
        var tokens = optionString.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var token in tokens)
        {
            var eq = token.IndexOf('=');
            if (eq <= 0 || eq == token.Length - 1) continue;
            var key = token[..eq];
            var value = token[(eq + 1)..];
            if (string.Equals(key, "lowerdir", StringComparison.Ordinal))
                lowerdir = value;
            else if (string.Equals(key, "upperdir", StringComparison.Ordinal))
                upperdir = value;
        }

        if (string.IsNullOrEmpty(lowerdir) || string.IsNullOrEmpty(upperdir))
            return -(int)Errno.EINVAL;

        var lowerRoots = new List<Dentry>();
        var lowerSbs = new List<SuperBlock>();
        var lowerParts = lowerdir.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var lowerPath in lowerParts)
        {
            var lowerLoc = PathWalkWithFlags(lowerPath, LookupFlags.FollowSymlink);
            if (!lowerLoc.IsValid || lowerLoc.Dentry?.Inode?.Type != InodeType.Directory || lowerLoc.Mount == null)
                return -(int)Errno.EINVAL;
            lowerRoots.Add(lowerLoc.Dentry);
            lowerSbs.Add(lowerLoc.Mount.SB);
        }

        var upperLoc = PathWalkWithFlags(upperdir, LookupFlags.FollowSymlink);
        if (!upperLoc.IsValid || upperLoc.Dentry?.Inode?.Type != InodeType.Directory || upperLoc.Mount == null)
            return -(int)Errno.EINVAL;

        data = new OverlayMountOptions
        {
            LowerRoots = lowerRoots,
            Lowers = lowerSbs,
            UpperRoot = upperLoc.Dentry,
            Upper = upperLoc.Mount.SB
        };
        return 0;
    }

    public int AttachDetachedMount(Mount mount, PathLocation toLoc)
    {
#if FIBER_NATIVE_KERNEL
        var valid = toLoc.IsValid && toLoc.Dentry?.Inode != null && toLoc.Mount != null;
        var target = toLoc.Dentry;
        var parent = toLoc.Mount;
        var rc = NativeMountPolicy.Attach(valid,
            valid && ReferenceEquals(parent, RootMount) && ReferenceEquals(target, parent!.Root),
            mount.IsAttached, valid && _mountNamespace.HasMountAt(parent, target!),
            target?.Inode?.Type == InodeType.Directory, mount.Root.Inode?.Type == InodeType.Directory);
        if (rc != 0) return rc;
        return _mountNamespace.TryRegisterMount(mount, parent, target!) ? 0 : -(int)Errno.EBUSY;
#else
        if (!toLoc.IsValid || toLoc.Dentry?.Inode == null || toLoc.Mount == null) return -(int)Errno.ENOENT;
        // The namespace root is not an ordinary overmount target: path
        // initialization starts there directly rather than crossing a mountpoint.
        if (ReferenceEquals(toLoc.Mount, RootMount) && ReferenceEquals(toLoc.Dentry, toLoc.Mount.Root))
            return -(int)Errno.EBUSY;
        if (mount.IsAttached || _mountNamespace.HasMountAt(toLoc.Mount, toLoc.Dentry)) return -(int)Errno.EBUSY;

        var toDentry = toLoc.Dentry;
        var toMount = toLoc.Mount;

        var isTargetDir = toDentry.Inode.Type == InodeType.Directory;
        var isSourceDir = mount.Root.Inode?.Type == InodeType.Directory;
        if (isTargetDir && !isSourceDir) return -(int)Errno.ENOTDIR;
        if (!isTargetDir && isSourceDir) return -(int)Errno.ENOTDIR;

        return _mountNamespace.TryRegisterMount(mount, toMount, toDentry) ? 0 : -(int)Errno.EBUSY;
#endif
    }

    /// <summary>
    ///     Registers a mount in the system and attaches it to a mount point.
    /// </summary>
    public void RegisterMount(Mount mount, Mount? parent, Dentry mountPoint)
    {
        _mountNamespace.RegisterMount(mount, parent, mountPoint);
    }

    /// <summary>
    ///     Unregisters a mount from the system and detaches it.
    /// </summary>
    public void UnregisterMount(Mount mount)
    {
        _mountNamespace.UnregisterMount(mount);
    }

    /// <summary>
    ///     Find a child mount at the given dentry in the parent mount.
    /// </summary>
    public Mount? FindMount(Mount? parent, Dentry dentry)
    {
        return _mountNamespace.FindMount(parent, dentry);
    }

    public string GetAbsolutePath(PathLocation loc)
    {
        return FsEncoding.DecodeUtf8Lossy(GetAbsolutePathBytes(loc));
    }

    public byte[] GetAbsolutePathBytes(PathLocation loc)
    {
#if FIBER_NATIVE_KERNEL
        using var builder = new NativeVfsPathBuilder();
        var current = loc.Dentry;
        var currentMount = loc.Mount;
        while (true)
        {
            var effect = NativeVfsPathBuilder.Step(false, current != null,
                current != null && current == ProcessRoot.Dentry && (currentMount == null || currentMount == ProcessRoot.Mount),
                current != null && currentMount != null && current == currentMount.Root,
                currentMount?.Parent != null, currentMount?.MountPoint != null,
                current?.Parent != null, current != null && current.Parent == current,
                current != null && current.Name == "/");
            if (effect == 0) return builder.Finish();
            if (effect == 1) { current = currentMount!.MountPoint; currentMount = currentMount.Parent; continue; }
            if (effect is 2 or 3) builder.Push(current!.Name.Bytes);
            if (effect == 3) return builder.Finish();
            current = current!.Parent;
        }
#else
        var parts = new List<byte[]>();
        var totalLength = 1;
        var current = loc.Dentry;
        var currentMount = loc.Mount;

        while (current != null)
        {
            if (current == ProcessRoot.Dentry && (currentMount == null || currentMount == ProcessRoot.Mount))
                break;

            if (currentMount != null && current == currentMount.Root && currentMount.Parent != null)
            {
                current = currentMount.MountPoint!;
                currentMount = currentMount.Parent;
                continue;
            }

            if (current.Name != "/")
            {
                var bytes = current.Name.Bytes.ToArray();
                parts.Add(bytes);
                totalLength += bytes.Length + 1;
            }

            if (current.Parent == null || current.Parent == current) break;
            current = current.Parent;
        }

        parts.Reverse();
        if (parts.Count == 0)
            return [(byte)'/'];

        var result = new byte[totalLength - 1];
        var offset = 0;
        result[offset++] = (byte)'/';
        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            part.CopyTo(result, offset);
            offset += part.Length;
            if (i != parts.Count - 1)
                result[offset++] = (byte)'/';
        }

        return result;
#endif
    }

    private void InitStdio(SuperBlock devSb, TtyDiscipline? tty)
    {
        // 0: Stdin, 1: Stdout, 2: Stderr
        // Use AnonMount for console devices (they are not backed by a real filesystem)
        var stdinInode = new ConsoleInode(devSb, true, tty);
        var stdinDentry = new Dentry(FsName.FromString("stdin"), stdinInode, devSb.Root, devSb);
        InstallInitialFD(0, new LinuxFile(stdinDentry, FileFlags.O_RDONLY, AnonMount));

        var stdoutInode = new ConsoleInode(devSb, false, tty);
        var stdoutDentry = new Dentry(FsName.FromString("stdout"), stdoutInode, devSb.Root, devSb);
        InstallInitialFD(1, new LinuxFile(stdoutDentry, FileFlags.O_WRONLY, AnonMount));

        var stderrInode = new ConsoleInode(devSb, false, tty);
        var stderrDentry = new Dentry(FsName.FromString("stderr"), stderrInode, devSb.Root, devSb);
        InstallInitialFD(2, new LinuxFile(stderrDentry, FileFlags.O_WRONLY, AnonMount));

        // Resolve the mounted /dev dentry (goes through OverlayFS -> mount -> devtmpfs root)
        var devRoot = devSb.Root;
        var devRootInode = devRoot.Inode as TmpfsInode;

        // Helper to register a device entry properly
        void RegisterDev(string name, Dentry dentry)
        {
            if (devRootInode != null)
                devRootInode.RegisterChild(devRoot, name, dentry);
            else
                devRoot.CacheChild(dentry, "SyscallManager.InitStdio.RegisterDev");
        }

        // Create /dev/null
        var nullInode = new NullInode(devSb);
        nullInode.Rdev = 0x0103; // Major 1, Minor 3
        var nullDentry = new Dentry(FsName.FromString("null"), nullInode, devRoot, devSb);
        RegisterDev("null", nullDentry);

        // Create /dev/ptmx (PTY multiplexer)
        var signalBroadcaster = new SignalBroadcasterImpl();
        var ptmxInode = new PtmxInode(devSb, PtyManager, signalBroadcaster, Logger);
        ptmxInode.Rdev = PtyManager.GetPtmxRdev();
        var ptmxDentry = new Dentry(FsName.FromString("ptmx"), ptmxInode, devRoot, devSb);
        RegisterDev("ptmx", ptmxDentry);

        // Create /dev/tty (dynamic controlling terminal for the calling process)
        var ttyInode = new ControllingTtyInode(devSb);
        ttyInode.Rdev = 0x0500; // TTY major 5, minor 0
        var ttyDentry = new Dentry(FsName.FromString("tty"), ttyInode, devRoot, devSb);
        RegisterDev("tty", ttyDentry);

        // Create /dev/urandom and /dev/random
        var randomInode = new RandomInode(devSb);
        randomInode.Rdev = 0x0109; // Major 1, Minor 9 (urandom)
        var urandomDentry = new Dentry(FsName.FromString("urandom"), randomInode, devRoot, devSb);
        RegisterDev("urandom", urandomDentry);

        var randomDentry = new Dentry(FsName.FromString("random"), randomInode, devRoot, devSb); // Reuse inode
        RegisterDev("random", randomDentry);

        var zeroInode = new VFS.ZeroInode(devSb);
        zeroInode.Rdev = 0x0105;
        var zeroDentry = new Dentry(FsName.FromString("zero"), zeroInode, devRoot, devSb);
        RegisterDev("zero", zeroDentry);

        if (Framebuffer is { } framebuffer)
        {
            var framebufferInode = framebuffer.Attach(devSb);
            var framebufferDentry = new Dentry(FsName.FromString("fb0"), framebufferInode, devRoot, devSb);
            RegisterDev("fb0", framebufferDentry);
            framebuffer.Input.Register(devSb, tty);
        }
    }

    public void RegisterEngine(Engine engine)
    {
        if (engine.Owner is FiberTask task)
        {
            RegisterTaskFileDescriptors(task);
#if FIBER_AARCH64_SMP
            // A newly cloned process can finish worker syscalls or be reaped
            // before its first owner-thread service establishes this reference.
            if (task.CommonKernel.AArch64VirtualCpuCount > 1)
                _currentSyscallEngine ??= engine;
#endif
        }
        engine.PageFaultResolver ??= (addr, isWrite) => Mem.HandleFault(addr, isWrite, engine);
        try
        {
            Mem.BindOrAssertAddressSpaceHandle(engine);
        }
        catch (InvalidOperationException) when (engine.Owner == null && engine.CurrentMmuAttachmentCount == 1 &&
                                                Mem.TryAttachEngineToBoundAddressSpace(engine))
        {
        }

        ProcessAddressSpaceSync.RegisterEngineAddressSpace(Mem, engine);
    }

    public void UnregisterEngine(Engine engine)
    {
        ProcessAddressSpaceSync.UnregisterEngineAddressSpace(Mem, engine);
    }

    public SyscallManager Clone(VMAManager newMem, bool shareFiles, bool shareFs, FiberTask? caller = null)
    {
        var sourceTable = caller == null ? CurrentFdTable : GetTaskFdTable(caller);
        var newSharedFdTable = shareFiles ? sourceTable.AddRef() : sourceTable.Copy();

        // Share the mount namespace (mounts are shared across fork/clone by default)
        var sharedNamespace = _mountNamespace.Share();
        var sharedFsState = shareFs ? _sharedFsState.AddRef() : _sharedFsState.CloneIsolated("clone");

        var newSys = new SyscallManager(newMem, newSharedFdTable, _sharedUnixSocketNamespace.AddRef(),
            _sharedGuestNetworkState, sharedFsState,
            Futex, SysVShm, SysVSem, BrkAddr, BrkBase,
            Strace, DevShmRoot, MemfdSuperBlock, AnonMount, Tty, PtyManager,
            sharedNamespace, _privateNetNamespace?.AddRef(), DeviceNumbers, MemoryContext)
        {
            NetworkMode = NetworkMode,
            CloneHandler = CloneHandler,
            ExitHandler = ExitHandler,
            GetTID = GetTID,
            GetTGID = GetTGID
        };
        // fork/clone copies the vDSO mapping; keep the trampoline addresses in
        // sync with that mapping so handlers installed before fork can return.
        newSys.SigReturnAddr = SigReturnAddr;
        newSys.RtSigReturnAddr = RtSigReturnAddr;
        return newSys;
    }


    internal static int MapSyscallExceptionToErrno(Exception ex)
    {
        return ex switch
        {
            OutOfMemoryException => -(int)Errno.ENOMEM,
            PlatformNotSupportedException => -(int)Errno.ENOSYS,
            NotImplementedException => -(int)Errno.ENOSYS,
            UnauthorizedAccessException => -(int)Errno.EPERM,
            ArgumentException => -(int)Errno.EINVAL,
            IOException => -(int)Errno.EIO,
            _ => -(int)Errno.EFAULT
        };
    }

    public bool Handle(Engine engine, uint vector)
    {
        if (vector == 3)
        {
            if (engine.Owner is FiberTask task)
            {
                task.PostSignalInfo(new SigInfo
                {
                    Signo = (int)Signal.SIGTRAP,
                    Code = engine.IsAArch64 ? 1 : 128, // TRAP_BRKPT / SI_KERNEL
                    HasAddr = engine.IsAArch64,
                    ArmFaultAddress = engine.IsAArch64 ? engine.InstructionPointer : null
                });
                engine.Yield();
            }
            return true;
        }

        return vector == 0x80 && HandleSyscall(engine, deferred: false);
    }

    internal void HandlePtraceDeferredSyscall(FiberTask task) => HandleSyscall(task.CPU, deferred: true);

    private unsafe bool HandleSyscall(Engine engine, bool deferred) =>
        HandleSyscall(engine, deferred, null, 0, 0);

    // Only operations whose ordinary completion writes a result register may
    // consume an input frame. The same dispatcher and completion logic run for
    // both ABIs; ptrace and tracing retain the legacy path. An ioctl which
    // suspends has already dispatched and must not be retried.
    internal unsafe bool HandleSyscallFrame(Engine engine, X86Native.SyscallFrame* frame)
    {
        if (frame == null || Strace ||
            engine.Owner is not FiberTask { Ptrace: null, IsRetiring: false, Exited: false, PendingSyscall: null })
            return HandleSyscall(engine, deferred: false);

        var (operation, sizes) = engine.IsAArch64 ? DecodeAArch64Syscall(frame->Number) : (frame->Number, 0u);
        if (operation is not (X86SyscallNumbers.getpid or X86SyscallNumbers.getppid or X86SyscallNumbers.gettid or
            X86SyscallNumbers.ioctl or X86SyscallNumbers.clock_gettime or X86SyscallNumbers.clock_gettime64 or
            X86SyscallNumbers.clock_getres or X86SyscallNumbers.clock_getres_time64 or X86SyscallNumbers.gettimeofday))
            return HandleSyscall(engine, deferred: false);

        return HandleSyscall(engine, deferred: false, frame, operation, sizes);
    }

    private static unsafe void StoreSyscallResult(Engine engine, FiberTask? task, X86Native.SyscallFrame* frame, long value)
    {
        // A tracer needs the architectural result before reporting its stop.
        // If one attached during dispatch, preserve the ordinary result store.
        if (frame != null && task?.Ptrace == null)
        {
            frame->Result = unchecked((ulong)value);
            frame->Flags |= X86Native.SyscallFrame.ResultValid;
        }
        else
            engine.SetSyscallResult(value);
    }

    private unsafe bool HandleSyscall(Engine engine, bool deferred, X86Native.SyscallFrame* frame, uint frameOperation,
        uint frameSizes)
    {
        var previous = engine.CurrentSyscallManager;
        engine.CurrentSyscallManager = this;
        try
        {
            // Update the owner-thread context used for serial syscalls.
            CurrentSyscallEngine = engine;
            MemoryContext.AddressSpacePolicy.MaybeRunMaintenance(Mem, engine);

            // Get current FiberTask (New Model Only) via Engine.Owner
            var fiberTask = engine.Owner as FiberTask;

            // The CPU has advanced past the syscall instruction.
            var isAArch64 = engine.IsAArch64;
            if (fiberTask != null && !deferred)
                fiberTask.SyscallEip = (frame != null ? frame->PcAfter : engine.InstructionPointer) - (isAArch64 ? 4u : 2u);

            SyscallCpu cpu = engine;
            Span<ulong> registerArguments = stackalloc ulong[6];
            uint number;
            ReadOnlySpan<ulong> args;
            if (frame != null)
            {
                number = frame->Number;
                args = new ReadOnlySpan<ulong>(frame->Arguments, 6);
            }
            else
            {
                number = cpu.ReadSyscall(registerArguments);
                args = registerArguments;
            }
            if (deferred)
            {
                number = fiberTask!.PtraceSyscallNumber;
                if (number == uint.MaxValue)
                {
                    if (fiberTask.PtraceSyscallCompleted()) engine.Yield();
                    return true;
                }
            }
            else if (fiberTask?.Ptrace is { } trace)
            {
                fiberTask.PtraceSyscallNumber = number;
                fiberTask.PtraceInSyscall = true;
                if (trace.SyscallTracing)
                {
                    fiberTask.PtraceDeferredSyscall = true;
                    if (!isAArch64) engine.SetSyscallResult(-(int)Errno.ENOSYS);
                    trace.Stop(PtraceStop.SyscallEntry, FiberTask.PtraceSyscallSignal(trace), message: 1);
                    engine.Yield();
                    return true;
                }
            }
            if (fiberTask?.Ptrace != null) fiberTask.PtraceSyscallArg0 = args[0];
            var (operation, sizes) = frame != null
                ? (frameOperation, frameSizes)
                : isAArch64 ? DecodeAArch64Syscall(number) : (number, 0u);

            var a1 = (uint)args[0];
            var a2 = (uint)args[1];
            var a3 = (uint)args[2];
            var tid = fiberTask?.TID ?? 0;
            if (Strace)
            {
                if (isAArch64)
                    SyscallTracer.TraceAArch64Entry(Logger, tid, number, operation, args);
                else
                    SyscallTracer.TraceEntry(Logger, this, tid, operation, a1, a2, a3,
                        (uint)args[3], (uint)args[4], (uint)args[5]);
            }

            // Filter original guest ABI numbers and full-width arguments, before any
            // identity fast path, FUSE query, syscall conversion or dispatch.
            if (fiberTask?.SeccompFilters != null &&
                CheckSeccomp(fiberTask, number, args, frame != null ? frame->PcAfter : engine.InstructionPointer,
                    out var denied))
            {
                if (!fiberTask.Exited)
                {
                    StoreSyscallResult(engine, fiberTask, frame, denied);
                    if (fiberTask.PtraceSyscallCompleted()) engine.Yield();
                }
                return true;
            }

            if (operation is X86SyscallNumbers.exit or X86SyscallNumbers.exit_group &&
                fiberTask?.Ptrace is { } exitTrace && (exitTrace.Options & PtraceOptions.Exit) != 0 &&
                exitTrace is not { Event: PtraceEvent.Exit })
            {
                fiberTask.PtraceDeferredSyscall = true;
                exitTrace.Stop(PtraceStop.Event, (int)Signal.SIGTRAP, PtraceEvent.Exit, (a1 & 0xff) << 8);
                engine.Yield();
                return true;
            }

            ValueTask<int> retTask = default;
            bool handled;
            long? wideResult = null;
            ValueTask<long>? wideTask = null;
            bool immediate = false;
            int immediateResult = 0;
            try
            {
                if (ImmediateSyscallsEnabled && sizes == 0 && operation == X86SyscallNumbers.ioctl)
                {
                    handled = true;
                    immediate = DispatchIoctl(fiberTask, a1, a2, args[2], out immediateResult, out retTask);
                }
                else if (ImmediateSyscallsEnabled && sizes == 0 && TryDispatchIdentity(operation, fiberTask, out immediateResult))
                {
                    handled = true;
                    immediate = true;
                }
                else if (fiberTask != null && IsFuseQuerySyscall(operation) &&
                         Mounts.Any(m => m.SB is FuseSuperBlock))
                {
                    handled = true;
                    retTask = DispatchFuseQuerySyscall(number, operation, engine, args.ToArray(), sizes, fiberTask);
                }
                else
                    retTask = isAArch64
                        ? DispatchAArch64Syscall(number, operation, engine, args, sizes, out handled,
                            out wideResult, out wideTask)
                        : DispatchSyscall(operation, engine, a1, a2, a3, (uint)args[3], (uint)args[4], (uint)args[5],
                            out handled);
            }
            catch (Exception ex)
            {
                var ret = MapSyscallExceptionToErrno(ex);
                LogDispatchSyscallFailure(ex, number, tid, ret);
                Complete(ret);
                if (fiberTask?.PtraceSyscallCompleted() == true) engine.Yield();
                return true;
            }

            if (!handled && !Strace) LogUnimplementedSyscall(number);

            var isCompleted = immediate || (wideTask?.IsCompleted ?? retTask.IsCompleted);
            long completedRet;
            if (immediate)
            {
                completedRet = immediateResult;
                if (immediateResult == -(int)Errno.ERESTARTSYS)
                    retTask = ValueTask.FromResult(immediateResult);
            }
            else if (isCompleted)
                try
                {
                    completedRet = wideTask?.Result ?? retTask.Result;
                }
                catch (Exception ex)
                {
                    var ret = MapSyscallExceptionToErrno(ex);
                    LogCompletedSyscallFailure(ex, number, tid, ret);
                    Complete(ret);
                    if (fiberTask?.PtraceSyscallCompleted() == true) engine.Yield();
                    return true;
                }
            else
                completedRet = 0;

            if (isCompleted && completedRet != -(int)Errno.ERESTARTSYS)
            {
                var ret = wideResult ?? completedRet;
                var isSigReturn = operation is X86SyscallNumbers.rt_sigreturn or X86SyscallNumbers.sigreturn;
                if (!isSigReturn || (isAArch64 && ret < 0)) StoreSyscallResult(engine, fiberTask, frame, ret);
                if (Strace)
                    SyscallTracer.TraceExit(Logger, this, tid, operation, ret, a1, a2, a3);
            }
            else if (fiberTask != null)
            {
                var awaitRestart = isCompleted && completedRet == -(int)Errno.ERESTARTSYS;
                LogAsyncSyscallSuspend(fiberTask.TID, number, retTask.IsCompleted, awaitRestart);

                // A tracer can attach while this syscall is blocked.
                fiberTask.PtraceSyscallNumber = number;
                fiberTask.PtraceSyscallArg0 = args[0];
                fiberTask.PtraceInSyscall = true;
                fiberTask.SyscallNr = operation;
                fiberTask.SyscallArg1 = a1;
                fiberTask.SyscallArg2 = a2;
                fiberTask.SyscallArg3 = a3;
                fiberTask.PendingSyscall = retTask;
                fiberTask.PendingWideSyscall = wideTask;
                fiberTask.Status = FiberTaskStatus.Waiting;

                if (Strace) LogStraceSuspended();
                engine.Yield();
                return true;
            }
            else
            {
                LogAsyncSyscallMissingFiberTask();
                engine.SetSyscallResult(-(int)Errno.ENOSYS);
            }

            void Complete(int result)
            {
                StoreSyscallResult(engine, fiberTask, frame, result);
                if (Strace)
                    SyscallTracer.TraceExit(Logger, this, tid, operation, result, a1, a2, a3);
            }

            // Determine if we should yield
            var shouldYield = false;

            if (fiberTask != null)
            {
                if (!fiberTask.Exited && fiberTask.PtraceSyscallCompleted()) shouldYield = true;
                if (fiberTask.PendingSyscall != null) shouldYield = true;
                if (fiberTask.Exited) shouldYield = true;
                if ((fiberTask.GetVisiblePendingSignals() & ~fiberTask.SignalMask) != 0) shouldYield = true;

                // Force Yield if specific syscalls
                switch (operation)
                {
                    case X86SyscallNumbers.sched_yield:
                    case X86SyscallNumbers.nanosleep:
                    case X86SyscallNumbers.pause:
                    case X86SyscallNumbers.rt_sigsuspend:
                    case X86SyscallNumbers.select:
                    case X86SyscallNumbers._newselect:
                    case X86SyscallNumbers.poll:
                    case X86SyscallNumbers.exit:
                    case X86SyscallNumbers.exit_group:
                    case X86SyscallNumbers.execve:
                    case X86SyscallNumbers.kill:
                    case X86SyscallNumbers.tkill:
                    case X86SyscallNumbers.tgkill:
                    case X86SyscallNumbers.wait4:
                    case X86SyscallNumbers.waitpid:
                    case X86SyscallNumbers.waitid:
                        shouldYield = true;
                        break;
                }
            }

            if (shouldYield) engine.Yield();

            return true;
        }
        finally
        {
            engine.CurrentSyscallManager = previous;
        }
    }

    private SharedFdTable GetTaskFdTable(FiberTask task)
    {
#if FIBER_NATIVE_KERNEL
        lock (_taskFdTables.Gate)
        {
            var slot = _taskFdTables.Lookup(task);
            if (slot >= 0) return _taskFdTables.At(slot).Table;
            var choice = _taskFdTables.Choose();
            var table = choice == -2 ? _sharedFdTable :
                (choice < 0 ? _sharedFdTable : _taskFdTables.At(choice).Table).AddRef();
            try { _taskFdTables.Insert(task, table, choice == -2); }
            catch { if (choice != -2) ReleaseFdTable(table, null); throw; }
            return table;
        }
#else
        if (_taskFdTables.TryGetValue(task, out var table)) return table;
        if (_ownsInitialFdTable)
        {
            // Transfer the bootstrap/process-clone reference to the first task.
            _ownsInitialFdTable = false;
            table = _sharedFdTable;
        }
        else
            table = (_taskFdTables.Values.FirstOrDefault() ?? _sharedFdTable).AddRef();
        _taskFdTables.Add(task, table);
        return table;
#endif
    }

    internal void RegisterTaskFileDescriptors(FiberTask task)
    {
        _ = GetTaskFdTable(task);
    }

    internal void InheritTaskFileDescriptors(FiberTask parent, FiberTask child, bool shareFiles)
    {
#if FIBER_NATIVE_KERNEL
        SharedFdTable? old = null;
        SharedFdTable? inherited = null;
        try
        {
            lock (_taskFdTables.Gate)
            {
                var source = GetTaskFdTable(parent);
                inherited = source.Inherit(shareFiles);
                var slot = _taskFdTables.Lookup(child);
                if (slot >= 0)
                {
                    old = _taskFdTables.At(slot).Table;
                    _taskFdTables.Replace(child, inherited);
                }
                else _taskFdTables.Insert(child, inherited, false);
                inherited = null; // ownership transferred to the task slot
            }
        }
        finally { if (inherited != null) ReleaseFdTable(inherited, null); }
        if (old != null) ReleaseFdTable(old, child.Process);
#else
        var source = GetTaskFdTable(parent);
        var inherited = shareFiles ? source.AddRef() : source.Copy();
        if (_taskFdTables.Remove(child, out var old))
            ReleaseFdTable(old, child.Process);
        _taskFdTables[child] = inherited;
#endif
    }

    internal void ReleaseTaskFileDescriptors(FiberTask task)
    {
#if FIBER_NATIVE_KERNEL
        SharedFdTable? table;
        lock (_taskFdTables.Gate) table = _taskFdTables.Remove(task);
        if (table != null) ReleaseFdTable(table, task.Process);
#else
        if (_taskFdTables.Remove(task, out var table))
            ReleaseFdTable(table, task.Process);
#endif
    }

    private static void ReleaseFdTable(SharedFdTable table, Process? owner)
    {
        if (!table.ReleaseRef()) return;
#if FIBER_AARCH64_SMP || FIBER_NATIVE_KERNEL
        CloseOwnedFiles(table.Drain(), owner);
#else
        foreach (var file in table.Fds.Values) CloseOwnedFile(file, owner);
        table.Fds.Clear();
        table.CloseOnExec.Clear();
#endif
    }

    /// <summary>Detach only the calling task's descriptor table (not its siblings').</summary>
    public void UnshareFdTable(FiberTask? task = null)
    {
#if FIBER_NATIVE_KERNEL
        SharedFdTable old;
        lock (_taskFdTables.Gate)
        {
            task ??= CurrentTask;
            var table = task == null ? _sharedFdTable : GetTaskFdTable(task);
            if (!table.ShouldUnshare) return;
            var copy = table.Copy();
            if (task == null) _sharedFdTable = copy;
            else _taskFdTables.Replace(task, copy);
            old = table;
        }
        ReleaseFdTable(old, null);
#else
        task ??= CurrentTask;
        if (task == null)
        {
            var old = _sharedFdTable;
            if (!old.IsShared) return;
            _sharedFdTable = old.Copy();
            ReleaseFdTable(old, null);
            return;
        }

        var oldTable = GetTaskFdTable(task);
        if (!oldTable.IsShared) return;
        _taskFdTables[task] = oldTable.Copy();
        // Copying the table does not close any descriptor from the task's view.
        // In particular it must not release that process's POSIX locks.
        ReleaseFdTable(oldTable, null);
#endif
    }

    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;

        if (CurrentSyscallEngine is not null)
            UnregisterEngine(CurrentSyscallEngine);

#if FIBER_NATIVE_KERNEL
        List<(FiberTask Task, SharedFdTable Table)> retired = [];
        bool releaseInitial;
        lock (_taskFdTables.Gate)
        {
            int slot;
            while ((slot = _taskFdTables.First()) >= 0)
            {
                var entry = _taskFdTables.At(slot);
                _taskFdTables.Remove(entry.Task);
                retired.Add(entry);
            }
            releaseInitial = _taskFdTables.TakeInitial();
        }
        foreach (var (task, table) in retired) ReleaseFdTable(table, task.Process);
        if (releaseInitial) ReleaseFdTable(_sharedFdTable, null);
#else
        foreach (var (task, table) in _taskFdTables)
            ReleaseFdTable(table, task.Process);
        _taskFdTables.Clear();
        if (_ownsInitialFdTable)
        {
            ReleaseFdTable(_sharedFdTable, null);
            _ownsInitialFdTable = false;
        }
#endif

        // Release explicit container-owned mount pins (e.g. resolv.conf detached mount).
        ReleaseContainerPins();
        _privateNetNamespace?.Release();
        _privateNetNamespace = null;

        // Close FDs before dropping path and mount references.
        // Device-backed files such as stdio on /dev do not own a mount ref directly,
        // so their dentries/superblocks must stay alive until fd.Close() completes.
        _sharedFsState.Release();

        // Release this process' reference to the mount namespace.
        // Mount detach/unmount is controlled by umount(2), not by process exit.
        _mountNamespace.Put();
#if FIBER_NATIVE_KERNEL
        AnonMount.Put();
#endif

        if (_sharedUnixSocketNamespace.ReleaseRef())
            _sharedUnixSocketNamespace.Clear();
    }

    internal bool TryBindUnixPathSocket(Inode pathInode, UnixSocketInode inode)
    {
        return _sharedUnixSocketNamespace.TryBindPath(pathInode, inode);
    }

    internal bool TryBindUnixAbstractSocket(string key, UnixSocketInode inode)
    {
        return _sharedUnixSocketNamespace.TryBindAbstract(key, inode);
    }

    internal bool TryGetUnixPathSocketKey(UnixSocketInode socket, out (uint Dev, ulong Ino) key) =>
        _sharedUnixSocketNamespace.TryGetPathKey(socket, out key);

    internal UnixSocketInode? LookupUnixPathSocket(Inode pathInode)
    {
        return _sharedUnixSocketNamespace.LookupPath(pathInode);
    }

    internal UnixSocketInode? LookupUnixAbstractSocket(string key)
    {
        return _sharedUnixSocketNamespace.LookupAbstract(key);
    }

    internal void UnbindUnixSocket(UnixSocketInode inode)
    {
        _sharedUnixSocketNamespace.Unbind(inode);
    }

    public sealed class RootMountOptions
    {
        public string Source { get; init; } = "none";
        public string FsType { get; init; } = "none";
        public string Options { get; init; } = "rw";
        public uint? Flags { get; init; }
        public Dentry? Root { get; init; }
    }

#if !FIBER_AARCH64_SMP && !FIBER_NATIVE_KERNEL
    internal sealed class SharedFdTable
    {
        private int _refCount = 1;
        private HashSet<int>? _reserved;
        private readonly Dictionary<int, object> _binderSlotIdentities = [];

        public object? BinderSlotIdentity(int fd, LinuxFile file)
        {
            if (!Fds.TryGetValue(fd, out var current) || !ReferenceEquals(current, file)) return null;
            if (!_binderSlotIdentities.TryGetValue(fd, out var identity))
                _binderSlotIdentities.Add(fd, identity = new object());
            return identity;
        }
        public void InvalidateBinderSlot(int fd) => _binderSlotIdentities.Remove(fd);
        public LinuxFile? RemoveBinderSlot(int fd, LinuxFile file, object identity)
        {
            if (!_binderSlotIdentities.TryGetValue(fd, out var currentIdentity) || !ReferenceEquals(identity, currentIdentity) ||
                !Fds.TryGetValue(fd, out var current) || !ReferenceEquals(current, file)) return null;
            _binderSlotIdentities.Remove(fd); Fds.Remove(fd); CloseOnExec.Remove(fd); return current;
        }

        public bool IsReserved(int fd) => _reserved?.Contains(fd) == true;
        public void Reserve(int fd) => (_reserved ??= []).Add(fd);
        public void Unreserve(int fd) => _reserved?.Remove(fd);

        public bool IsShared => Volatile.Read(ref _refCount) > 1;
        public int CheckpointReferenceCount => Volatile.Read(ref _refCount);

        public Dictionary<int, LinuxFile> Fds { get; } = [];
        public HashSet<int> CloseOnExec { get; } = [];

        public SharedFdTable AddRef()
        {
            Interlocked.Increment(ref _refCount);
            return this;
        }

        public bool ReleaseRef()
        {
            return Interlocked.Decrement(ref _refCount) == 0;
        }

        public SharedFdTable Copy()
        {
            var copy = new SharedFdTable();
            // Reserve before acquiring references: allocation failure must leave
            // the old table and every file refcount unchanged.
            copy.Fds.EnsureCapacity(Fds.Count);
            copy.CloseOnExec.UnionWith(CloseOnExec);
            foreach (var (fd, file) in Fds)
            {
                copy.Fds.Add(fd, file);
                file.Get();
            }
            return copy;
        }
    }
#endif

    private sealed class SharedUnixSocketNamespace
    {
        private readonly Dictionary<UnixSocketInode, string> _abstractKeysBySocket = [];
        private readonly Dictionary<string, UnixSocketInode> _abstractSockets = new(StringComparer.Ordinal);
        private readonly Dictionary<UnixSocketInode, (uint Dev, ulong Ino)> _pathInodesBySocket = [];
        private readonly Dictionary<(uint Dev, ulong Ino), UnixSocketInode> _pathSocketsByInode = [];
        private int _refCount = 1;

        private NamespaceScope EnterNamespaceScope([CallerMemberName] string? caller = null)
        {
            return default;
        }

        public SharedUnixSocketNamespace AddRef()
        {
            Interlocked.Increment(ref _refCount);
            return this;
        }

        public bool ReleaseRef()
        {
            return Interlocked.Decrement(ref _refCount) == 0;
        }

        public bool TryBindPath(Inode pathInode, UnixSocketInode socketInode)
        {
            using (EnterNamespaceScope())
            {
                var key = (pathInode.Dev, pathInode.Ino);
                if (_pathSocketsByInode.ContainsKey(key)) return false;
                if (_pathInodesBySocket.ContainsKey(socketInode)) return false;
                _pathSocketsByInode[key] = socketInode;
                _pathInodesBySocket[socketInode] = key;
                return true;
            }
        }

        public bool TryBindAbstract(string key, UnixSocketInode socketInode)
        {
            using (EnterNamespaceScope())
            {
                if (_abstractSockets.ContainsKey(key)) return false;
                if (_abstractKeysBySocket.ContainsKey(socketInode)) return false;
                _abstractSockets[key] = socketInode;
                _abstractKeysBySocket[socketInode] = key;
                return true;
            }
        }

        public bool TryGetPathKey(UnixSocketInode socket, out (uint Dev, ulong Ino) key)
        {
            using (EnterNamespaceScope()) return _pathInodesBySocket.TryGetValue(socket, out key);
        }

        public UnixSocketInode? LookupPath(Inode pathInode)
        {
            using (EnterNamespaceScope())
            {
                return _pathSocketsByInode.GetValueOrDefault((pathInode.Dev, pathInode.Ino));
            }
        }

        public UnixSocketInode? LookupAbstract(string key)
        {
            using (EnterNamespaceScope())
            {
                return _abstractSockets.GetValueOrDefault(key);
            }
        }

        public void Unbind(UnixSocketInode inode)
        {
            using (EnterNamespaceScope())
            {
                if (_pathInodesBySocket.Remove(inode, out var key))
                    _pathSocketsByInode.Remove(key);

                if (_abstractKeysBySocket.Remove(inode, out var abstractKey))
                    _abstractSockets.Remove(abstractKey);
            }
        }

        public void Clear()
        {
            using (EnterNamespaceScope())
            {
                _pathSocketsByInode.Clear();
                _pathInodesBySocket.Clear();
                _abstractSockets.Clear();
                _abstractKeysBySocket.Clear();
            }
        }

        private readonly struct NamespaceScope : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

    private sealed class SharedFsState
    {
        private int _refCount = 1;

        public PathLocation Root { get; private set; } = PathLocation.None;
        public PathLocation CurrentWorkingDirectory { get; private set; } = PathLocation.None;
        public PathLocation ProcessRoot { get; private set; } = PathLocation.None;

        public SharedFsState AddRef()
        {
            Interlocked.Increment(ref _refCount);
            return this;
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) > 0)
                return;

            UnpinPathLocation(Root, "root:close");
            UnpinPathLocation(CurrentWorkingDirectory, "cwd:close");
            UnpinPathLocation(ProcessRoot, "procroot:close");
            Root = PathLocation.None;
            CurrentWorkingDirectory = PathLocation.None;
            ProcessRoot = PathLocation.None;
        }

        public SharedFsState CloneIsolated(string reason)
        {
            var clone = new SharedFsState();
            clone.ReplaceAll(Root, CurrentWorkingDirectory, ProcessRoot, reason);
            return clone;
        }

        public void ReplaceAll(PathLocation root, PathLocation cwd, PathLocation procRoot, string reason)
        {
            var oldRoot = Root;
            var oldCwd = CurrentWorkingDirectory;
            var oldProcRoot = ProcessRoot;

            Root = root;
            CurrentWorkingDirectory = cwd;
            ProcessRoot = procRoot;

            PinPathLocation(Root, $"root:{reason}");
            PinPathLocation(CurrentWorkingDirectory, $"cwd:{reason}");
            PinPathLocation(ProcessRoot, $"procroot:{reason}");

            UnpinPathLocation(oldRoot, $"root:{reason}-old");
            UnpinPathLocation(oldCwd, $"cwd:{reason}-old");
            UnpinPathLocation(oldProcRoot, $"procroot:{reason}-old");
        }

        public void UpdateCurrentWorkingDirectory(PathLocation next, string reason)
        {
            var old = CurrentWorkingDirectory;
            CurrentWorkingDirectory = next;
            PinPathLocation(next, $"cwd:{reason}");
            UnpinPathLocation(old, $"cwd:{reason}");
        }

        public void UpdateProcessRoot(PathLocation next, string reason)
        {
            var old = ProcessRoot;
            ProcessRoot = next;
            PinPathLocation(next, $"procroot:{reason}");
            UnpinPathLocation(old, $"procroot:{reason}");
        }
    }

    private class PlaceholderInode : Inode
    {
        public PlaceholderInode(SuperBlock sb)
        {
            SuperBlock = sb;
            Type = InodeType.File;
            Mode = 0;
            MTime = ATime = CTime = DateTime.Now;
        }
    }
}

/// <summary>
///     Implementation of ISignalBroadcaster that delegates to the KernelScheduler.
/// </summary>
file class SignalBroadcasterImpl : ISignalBroadcaster
{
    public void SignalProcessGroup(FiberTask? task, int pgid, int signal)
    {
        var scheduler = ResolveScheduler(task);
        if (scheduler == null) return;

        if (scheduler.IsSchedulerThread)
            scheduler.SignalProcessGroup(pgid, signal);
        else
            scheduler.SignalProcessGroupFromAnyThread(pgid, signal);
    }

    public void SignalForegroundTask(FiberTask? task, int signal)
    {
        var scheduler = ResolveScheduler(task);
        if (scheduler == null) return;

        void Deliver()
        {
            var targetTask = task ?? scheduler.CurrentTask;
            targetTask?.PostSignal(signal);
        }

        if (scheduler.IsSchedulerThread)
            Deliver();
        else
            scheduler.RunIngress(Deliver, task);
    }

    private static KernelScheduler? ResolveScheduler(FiberTask? task)
    {
        if (task != null)
            return task.CommonKernel;

        return SynchronizationContext.Current is KernelSyncContext context
            ? context.Scheduler
            : null;
    }
}
