using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;
using Fiberish.X86.Native;

namespace Fiberish.Memory;

public sealed class MemoryRuntimeContext : IDisposable
{
    private readonly Lock _shmGate = new();
    private readonly Lock _externalReadGate = new();
#if FIBER_NATIVE_KERNEL
    private readonly NativeRuntimeReservation _externalReadReservation = new();
#else
    private bool _externalReadReserved;
#endif
#if !FIBER_NATIVE_KERNEL
    private long _aslrSequence;
#endif
    private bool _disposed;
    private IntPtr _cpuRun;
    private bool _globalBlockCacheEnabled;
#if !FIBER_NATIVE_KERNEL
    private long _nextSharedAnonymousBackingId;
#endif
    private SuperBlock? _shmSuperBlock;
    private ZeroInode? _zeroInode;

    public MemoryRuntimeContext()
        : this(HostMemoryMapGeometry.CreateCurrent())
    {
    }

    public MemoryRuntimeContext(HostMemoryMapGeometry hostMemoryMapGeometry)
    {
        HostMemoryMapGeometry = hostMemoryMapGeometry;
        Lifetime = new MemoryLifetime();
        BackingPagePool = new BackingPagePool(this);
        HostPages = new HostPageManager(Lifetime);
        AddressSpacePolicy = new AddressSpacePolicy();
        MemoryPressure = new MemoryPressureCoordinator(AddressSpacePolicy);
    }

#if FIBER_NATIVE_KERNEL
    private long NextAslrSequence() => _externalReadReservation.NextSequence(0);
    private long NextSharedBackingId() => _externalReadReservation.NextSequence(1);
#else
    private long NextAslrSequence() => Interlocked.Increment(ref _aslrSequence);
    private long NextSharedBackingId() => Interlocked.Increment(ref _nextSharedAnonymousBackingId);
#endif

    public HostMemoryMapGeometry HostMemoryMapGeometry { get; }
    public BackingPagePool BackingPagePool { get; }
    internal MemoryLifetime Lifetime { get; }
    internal HostPageManager HostPages { get; }
    internal HostMemoryLockTracker HostLocks { get; } = new();
    public AddressSpacePolicy AddressSpacePolicy { get; }
    public MemoryPressureCoordinator MemoryPressure { get; }

#if FIBER_AARCH64_SMP
    private long _exclusiveFileReadFaults;
    private long _exclusiveFileExecuteFaults;
    private long _sharedFileReadFaults;
    private long _sharedFileExecuteFaults;

    internal void RecordParallelFileFault(bool execute, bool shared)
    {
        if (execute)
            Interlocked.Increment(ref (shared ? ref _sharedFileExecuteFaults : ref _exclusiveFileExecuteFaults));
        else
            Interlocked.Increment(ref (shared ? ref _sharedFileReadFaults : ref _exclusiveFileReadFaults));
    }

    public (long Reads, long Fetches, long SharedReads, long SharedFetches) GetParallelFileFaultStats()
    {
        var sharedReads = Interlocked.Read(ref _sharedFileReadFaults);
        var sharedFetches = Interlocked.Read(ref _sharedFileExecuteFaults);
        return (Interlocked.Read(ref _exclusiveFileReadFaults) + sharedReads,
            Interlocked.Read(ref _exclusiveFileExecuteFaults) + sharedFetches, sharedReads, sharedFetches);
    }
#endif

    /// <summary>Inotify registry, per-user quotas and sysctl limits for this guest runtime.</summary>
    public InotifyRuntimeState Inotify { get; } = new();

    /// <summary>Per-runtime network sysctl values (for example net.ipv4.conf.*.tag).</summary>
    public NetworkSysctlState NetworkSysctls { get; } = new();

    public ulong? DeterministicAslrSeed { get; set; }
    public bool UseAndroidAddressLayout { get; init; }
    public int MaxMapCount { get; set; } = 65530;
    internal int KptrRestrict { get; set; } = 2;

    public long MemoryQuotaBytes
    {
        get => BackingPagePool.MemoryQuotaBytes;
        set => BackingPagePool.MemoryQuotaBytes = value;
    }

    internal bool IsZeroPageHostReadOnlyProtected
    {
        get
        {
            lock (_shmGate)
            {
                return _zeroInode?.IsHostReadOnlyProtected ?? false;
            }
        }
    }

    internal PooledSegmentAllocationKind? ZeroPageAllocationKind
    {
        get
        {
            lock (_shmGate)
            {
                return _zeroInode?.AllocationKind;
            }
        }
    }

    internal nuint ZeroPageReservationSizeBytes
    {
        get
        {
            lock (_shmGate)
            {
                return _zeroInode?.ReservationSizeBytes ?? 0;
            }
        }
    }

    /// <summary>Pass CPU options to native before creating any engines for this runtime.</summary>
    public unsafe void ConfigureCpu(string[] options)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (options.Length == 0)
            return;
        if (_cpuRun != IntPtr.Zero)
            throw new InvalidOperationException("The CPU run is already configured.");
        if (Array.Exists(options, option => option is null || option.Contains('\0')))
            throw new ArgumentException("CPU options cannot be null or contain NUL.");

        var utf8 = Encoding.UTF8.GetBytes(string.Join('\0', options) + '\0');
        var error = stackalloc byte[1024];
        fixed (byte* args = utf8)
            _cpuRun = X86Native.CreateRun(args, (nuint)utf8.Length, error, 1024);
        if (_cpuRun == IntPtr.Zero)
            throw new ArgumentException(Marshal.PtrToStringUTF8((IntPtr)error));
        _globalBlockCacheEnabled = X86Native.GetRunBlockCacheBudget(_cpuRun, out _, out _, out _, 0) != 0;
    }

    internal bool TryGetGlobalBlockCacheBudget(out ulong used, out ulong limit, out ulong pressure,
        bool takePressure = false)
    {
        used = limit = pressure = 0;
        return _globalBlockCacheEnabled && _cpuRun != IntPtr.Zero &&
               X86Native.GetRunBlockCacheBudget(_cpuRun, out used, out limit, out pressure,
                   takePressure ? 1 : 0) != 0;
    }

    internal IntPtr CreateCpuState() =>
        _cpuRun == IntPtr.Zero ? X86Native.Create() : X86Native.CreateForRun(_cpuRun);

    public unsafe void FinishCpuRun()
    {
        if (_cpuRun == IntPtr.Zero)
            return;
        var error = stackalloc byte[1024];
        if (X86Native.FinishRun(_cpuRun, error, 1024) == 0)
            throw new IOException(Marshal.PtrToStringUTF8((IntPtr)error));
    }

    public void Dispose()
    {
        lock (_externalReadGate)
        {
            if (_disposed)
                return;

            // Reject before changing admission or any teardown state so a
            // failed Dispose leaves the context usable for a later retry.
#if FIBER_NATIVE_KERNEL
            if (_externalReadReservation.Action(3) == 0)
                throw new InvalidOperationException("External page read has not completed.");
#else
            // A page pin survives process teardown, but cannot survive
            // destruction of the entire backing pool. Require the owner to
            // drain the external consumer before allowing runtime teardown.
            if (_externalReadReserved)
                throw new InvalidOperationException("External page read has not completed.");
#endif

            // Close guest admission atomically only when no execution guard is
            // active. Holding _externalReadGate keeps new external reservations
            // out while guest admission and the reservation commit are linked.
            if (!Lifetime.TryClose())
                throw new InvalidOperationException(
                    $"Cannot dispose memory runtime while {Lifetime.ActiveGuardCount} guest execution guard(s) remain active.");

#if FIBER_NATIVE_KERNEL
            if (_externalReadReservation.Action(2) != 1)
                throw new InvalidOperationException("Could not commit memory runtime teardown.");
#endif
            _disposed = true;
        }
        if (_cpuRun != IntPtr.Zero)
        {
            X86Native.DestroyRun(_cpuRun);
            _cpuRun = IntPtr.Zero;
        }
#if FIBER_NATIVE_KERNEL
        SuperBlock? shmToRelease;
#endif
        lock (_shmGate)
        {
            _zeroInode?.Dispose();
            _zeroInode = null;
#if FIBER_NATIVE_KERNEL
            shmToRelease = _shmSuperBlock;
#endif
            _shmSuperBlock = null;
        }
#if FIBER_NATIVE_KERNEL
        shmToRelease?.Put();
#endif

        Inotify.Clear();
        AddressSpacePolicy.Dispose();
        HostLocks.Dispose();
        Lifetime.Dispose();
        HostPages.Dispose();
        BackingPagePool.Dispose();
    }

    // First cross-syscall consumer is deliberately limited to one in-flight
    // range per runtime. No reservation can be obtained after disposal starts.
    internal ExternalReadReservation? TryReserveExternalRead()
    {
        lock (_externalReadGate)
        {
#if FIBER_NATIVE_KERNEL
            if (_externalReadReservation.Action(0) == 0) return null;
            var reservation = new ExternalReadReservation(this);
#else
            if (_disposed || _externalReadReserved) return null;
            var reservation = new ExternalReadReservation(this);
            _externalReadReserved = true;
#endif
            return reservation;
        }
    }

    internal sealed class ExternalReadReservation : IDisposable
    {
        private MemoryRuntimeContext? _owner;
        internal ExternalReadReservation(MemoryRuntimeContext owner) => _owner = owner;

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            if (owner == null) return;
            lock (owner._externalReadGate)
#if FIBER_NATIVE_KERNEL
                _ = owner._externalReadReservation.Action(1);
#else
                owner._externalReadReserved = false;
#endif
        }
    }

    public long GetAllocatedBytes()
    {
        return BackingPagePool.GetAllocatedBytes();
    }

    public long GetCachedBytes()
    {
#if FIBER_NATIVE_KERNEL
        return NativePressure.fk_pressure_cached_bytes(AddressSpacePolicy.GetTotalCachedPages(), 0);
#else
        return AddressSpacePolicy.GetTotalCachedPages() * LinuxConstants.PageSize;
#endif
    }

    public long GetTotalTrackedBytes()
    {
#if FIBER_NATIVE_KERNEL
        var allocated = GetAllocatedBytes();
        return NativePressure.fk_pressure_cached_bytes(AddressSpacePolicy.GetTotalCachedPages(), allocated);
#else
        return GetAllocatedBytes() + GetCachedBytes();
#endif
    }

    public IReadOnlyList<AllocationClassStat> GetAllocationClassStats()
    {
        return BackingPagePool.GetAllocationClassStats();
    }

    public string GetAllocationClassStatsSummary()
    {
        return BackingPagePool.GetAllocationClassStatsSummary();
    }

    public MemoryStatsSnapshot CaptureMemoryStats(SyscallManager? sm = null)
    {
        return MemoryStatsSnapshot.CreateForRuntime(this, sm);
    }

    internal byte[] CreateExecRandomBytes(int length, string? tag = null)
    {
        if (length <= 0)
            throw new ArgumentOutOfRangeException(nameof(length));

        var buffer = new byte[length];
        FillExecRandomBytes(buffer, tag);
        return buffer;
    }

    internal byte[] CreateExecRandomBytes(int length, ReadOnlySpan<byte> tagRaw)
    {
        if (length <= 0)
            throw new ArgumentOutOfRangeException(nameof(length));

        var buffer = new byte[length];
        FillExecRandomBytes(buffer, tagRaw);
        return buffer;
    }

    internal void FillExecRandomBytes(Span<byte> buffer, string? tag = null)
    {
        if (buffer.Length == 0)
            return;

        if (DeterministicAslrSeed is not { } seed)
        {
            RandomNumberGenerator.Fill(buffer);
            return;
        }

        var sequence = (ulong)NextAslrSequence();
        var tagBytes = string.IsNullOrEmpty(tag) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(tag);
        Span<byte> header = stackalloc byte[24];
        BinaryPrimitives.WriteUInt64LittleEndian(header[..8], seed);
        BinaryPrimitives.WriteUInt64LittleEndian(header[8..16], sequence);

        var written = 0;
        uint blockCounter = 0;
        while (written < buffer.Length)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(header[16..20], blockCounter++);
            BinaryPrimitives.WriteUInt32LittleEndian(header[20..24], (uint)tagBytes.Length);
            var hashInput = new byte[header.Length + tagBytes.Length];
            header.CopyTo(hashInput);
            if (tagBytes.Length != 0)
                tagBytes.CopyTo(hashInput.AsSpan(header.Length));
            var hash = SHA256.HashData(hashInput);
            var toCopy = Math.Min(hash.Length, buffer.Length - written);
            hash.AsSpan(0, toCopy).CopyTo(buffer[written..]);
            written += toCopy;
        }
    }

    internal void FillExecRandomBytes(Span<byte> buffer, ReadOnlySpan<byte> tagRaw)
    {
        if (buffer.Length == 0)
            return;

        if (DeterministicAslrSeed is not { } seed)
        {
            RandomNumberGenerator.Fill(buffer);
            return;
        }

        var sequence = (ulong)NextAslrSequence();
        var tagBytes = tagRaw.IsEmpty ? Array.Empty<byte>() : tagRaw.ToArray();
        Span<byte> header = stackalloc byte[24];
        BinaryPrimitives.WriteUInt64LittleEndian(header[..8], seed);
        BinaryPrimitives.WriteUInt64LittleEndian(header[8..16], sequence);

        var written = 0;
        uint blockCounter = 0;
        while (written < buffer.Length)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(header[16..20], blockCounter++);
            BinaryPrimitives.WriteUInt32LittleEndian(header[20..24], (uint)tagBytes.Length);
            var hashInput = new byte[header.Length + tagBytes.Length];
            header.CopyTo(hashInput);
            if (tagBytes.Length != 0)
                tagBytes.CopyTo(hashInput.AsSpan(header.Length));
            var hash = SHA256.HashData(hashInput);
            var toCopy = Math.Min(hash.Length, buffer.Length - written);
            hash.AsSpan(0, toCopy).CopyTo(buffer[written..]);
            written += toCopy;
        }
    }

    public HostPageRefStatsSnapshot CaptureHostPageRefStats()
    {
        return HostPages.CaptureStats();
    }

    public BackingPagePoolSegmentStatsSnapshot CaptureBackingPagePoolSegmentStats()
    {
        return BackingPagePool.CaptureSegmentStats();
    }

    internal SuperBlock GetOrCreateShmSuperBlock(DeviceNumberManager? deviceNumbers = null)
    {
        lock (_shmGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_shmSuperBlock != null)
                return _shmSuperBlock;

            var fsType = new FileSystemType
            {
                Name = "tmpfs",
                Factory = static devMgr => new Tmpfs(devMgr),
                FactoryWithContext = static (devMgr, memoryContext) => new Tmpfs(devMgr, memoryContext)
            };
            var fileSystem = deviceNumbers != null
                ? fsType.CreateFileSystem(deviceNumbers, this)
                : fsType.CreateAnonymousFileSystem(this);
            var superBlock = fileSystem.ReadSuper(fsType, 0, "shm_mnt", null);
#if FIBER_NATIVE_KERNEL
            superBlock.Get(); // Cached until this runtime context is disposed.
#endif
            _shmSuperBlock = superBlock;
            return superBlock;
        }
    }

    internal LinuxFile CreateSharedAnonymousMappingFile(ulong length)
    {
        var name = $".map_shared_anon.{NextSharedBackingId()}";
        return CreateUnlinkedShmFile(name, length, 0x180, 0, 0, FileFlags.O_RDWR, null!,
            LinuxFile.ReferenceKind.MmapHold);
    }

    internal LinuxFile CreateSysVSharedMemoryFile(int shmid, ulong length, int uid, int gid)
    {
        return CreateUnlinkedShmFile($".sysvshm.{shmid}", length, 0x1B6, uid, gid, FileFlags.O_RDWR, null!,
            LinuxFile.ReferenceKind.MmapHold);
    }

    internal LinuxFile CreateDrmBufferFile(uint length, int uid, int gid, Mount mount)
    {
        var name = $".drm.{NextSharedBackingId()}";
        return CreateUnlinkedShmFile(name, length, 0x180, uid, gid, FileFlags.O_RDWR, mount,
            LinuxFile.ReferenceKind.Normal);
    }

    internal LinuxFile CreateBinderArenaFile(ulong length, int uid, int gid, Mount mount)
    {
        var name = $".binder.{NextSharedBackingId()}";
        return CreateUnlinkedShmFile(name, length, 0x100, uid, gid, FileFlags.O_RDONLY, mount,
            LinuxFile.ReferenceKind.Normal);
    }

    internal LinuxFile CreateDmaHeapBackingFile(ulong length, FileFlags flags, int uid, int gid, Mount mount)
    {
        var name = $".dmaheap.{NextSharedBackingId()}";
        return CreateUnlinkedShmFile(name, length, 0x180, uid, gid, flags & FileFlags.O_ACCMODE, mount,
            LinuxFile.ReferenceKind.Normal, inode => inode.IsDmaHeapBacking = true);
    }

    internal LinuxFile CreateMemfdFile(string displayName, FileFlags fileFlags, int mode, int uid, int gid,
        bool allowSealing, bool executable, bool noExecSeal, Mount mount)
    {
        var internalName = $".memfd.{NextSharedBackingId()}";
        return CreateUnlinkedShmFile(internalName, 0, mode, uid, gid, fileFlags, mount,
            LinuxFile.ReferenceKind.Normal,
            inode => inode.InitializeMemfd(displayName, allowSealing, executable, noExecSeal));
    }

    internal AddressSpace AcquireZeroMappingRef()
    {
        lock (_shmGate)
        {
            EnsureZeroInodeCreated();
            return _zeroInode!.AcquireMappingRef();
        }
    }

    internal bool IsZeroAddressSpace(AddressSpace? mapping)
    {
        lock (_shmGate)
        {
            return mapping != null && ReferenceEquals(mapping, _zeroInode?.Mapping);
        }
    }

#if FIBER_AARCH64_SMP
    // The zero inode's mapping is immutable until runtime shutdown, which
    // follows the guest workers. Worker admission only compares its identity.
    internal bool IsPublishedZeroAddressSpace(AddressSpace? mapping) =>
        mapping != null && ReferenceEquals(mapping, Volatile.Read(ref _zeroInode)?.Mapping);
#endif

    internal IntPtr AcquireZeroMappingPage(uint pageIndex)
    {
        lock (_shmGate)
        {
            EnsureZeroInodeCreated();
            return _zeroInode!.AcquireMappingPage(null, pageIndex, 0, PageCacheAccessMode.Read, 0, false);
        }
    }

    private void EnsureZeroInodeCreated()
    {
        if (_zeroInode != null)
            return;

#if FIBER_AARCH64_SMP
        Volatile.Write(ref _zeroInode, new ZeroInode(this));
#else
        _zeroInode = new ZeroInode(this);
#endif
    }

    private LinuxFile CreateUnlinkedShmFile(string name, ulong length, int mode, int uid, int gid, FileFlags fileFlags,
        Mount mount, LinuxFile.ReferenceKind referenceKind, Action<TmpfsInode>? configureTmpfsInode = null)
    {
        lock (_shmGate)
        {
            var superBlock = GetOrCreateShmSuperBlock();
            var root = superBlock.Root;
            var fsName = FsName.FromString(name);
            var dentry = new Dentry(fsName, null, root, superBlock);
            var createRc = root.Inode!.Create(dentry, mode, uid, gid);
            if (createRc < 0)
                throw new InvalidOperationException($"Failed to create shm_mnt backing inode '{name}': rc={createRc}.");

            try
            {
                if (dentry.Inode is TmpfsInode tmpfsInode)
                    configureTmpfsInode?.Invoke(tmpfsInode);

                if (length != 0)
                {
                    var truncateRc = dentry.Inode!.Truncate(checked((long)length));
                    if (truncateRc < 0)
                        throw new InvalidOperationException(
                            $"Failed to size shm_mnt backing inode '{name}' to {length} bytes: rc={truncateRc}.");
                }

                var file = new LinuxFile(dentry, fileFlags, mount, referenceKind);
                var unlinkRc = root.Inode.Unlink(fsName);
                if (unlinkRc < 0)
                    file.IsTmpFile = true;

                return file;
            }
            catch
            {
                _ = root.Inode.Unlink(fsName);
                throw;
            }
        }
    }
}

internal sealed class ZeroInode : MappingBackedInode, IDisposable
{
    private readonly MemoryRuntimeContext _memoryContext;
    private readonly Lock _zeroPageGate = new();
    private IntPtr _sharedZeroPagePtr;
    private PooledSegmentMemoryReservation _sharedZeroPageReservation;

    public ZeroInode(MemoryRuntimeContext memoryContext)
    {
        _memoryContext = memoryContext;
        Mapping = new AddressSpace(memoryContext, AddressSpaceKind.Zero);
        Ino = 0;
        Type = InodeType.File;
        Mode = 0x124;
        Size = LinuxConstants.PageSize;
    }

    protected override AddressSpaceKind MappingKind => AddressSpaceKind.Zero;
    protected override AddressSpacePolicy.AddressSpaceCacheClass? MappingCacheClass => null;
    internal bool IsHostReadOnlyProtected { get; private set; }

    internal PooledSegmentAllocationKind? AllocationKind =>
        _sharedZeroPageReservation.IsAllocated ? _sharedZeroPageReservation.AllocationKind : null;

    internal nuint ReservationSizeBytes => _sharedZeroPageReservation.Size;

    public void Dispose()
    {
        Mapping?.Release();
        Mapping = null;

        lock (_zeroPageGate)
        {
            if (_sharedZeroPagePtr == IntPtr.Zero)
                return;

            PooledSegmentMemory.Free(_sharedZeroPageReservation);
            _sharedZeroPageReservation = default;
            _sharedZeroPagePtr = IntPtr.Zero;
            IsHostReadOnlyProtected = false;
        }
    }

    internal override InodePageRecord? TryCreateIntrinsicMappingPage(uint pageIndex)
    {
        lock (_zeroPageGate)
        {
            if (_sharedZeroPagePtr == IntPtr.Zero)
            {
                var zeroPageBytes = checked((nuint)Math.Max(
                    LinuxConstants.PageSize,
                    _memoryContext.HostMemoryMapGeometry.HostPageSize));
                var reservation = PooledSegmentMemory.Allocate(zeroPageBytes);
                if (!reservation.IsAllocated)
                    return null;

                try
                {
                    unsafe
                    {
                        if (!reservation.IsZeroInitialized)
                            new Span<byte>((void*)reservation.BasePtr, checked((int)reservation.Size)).Clear();
                    }

                    var zeroPagePtr = reservation.BasePtr;
                    var hostProtected = false;
                    if (PooledSegmentMemory.SupportsReadOnlyProtection)
                    {
                        if (!PooledSegmentMemory.TryProtectReadOnly(reservation, reservation.BasePtr, reservation.Size))
                            throw new InvalidOperationException(
                                $"Failed to mark shared zero page 0x{reservation.BasePtr.ToInt64():X} read-only: " +
                                $"osError={Marshal.GetLastPInvokeError()}.");

                        hostProtected = true;
                    }

                    _sharedZeroPageReservation = reservation;
                    _sharedZeroPagePtr = zeroPagePtr;
                    IsHostReadOnlyProtected = hostProtected;
                }
                catch
                {
                    PooledSegmentMemory.Free(reservation);
                    throw;
                }
            }

            _memoryContext.HostPages.GetOrCreate(_sharedZeroPagePtr, HostPageKind.Zero);

            return new InodePageRecord
            {
                PageIndex = pageIndex,
                Ptr = _sharedZeroPagePtr,
                BackingKind = FilePageBackingKind.ZeroSharedPage,
                IsWritable = false
            };
        }
    }
}
