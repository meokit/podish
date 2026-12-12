using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;

namespace Podish.Core.Graphics;

/// <summary>Container-local, opt-in shared linear backing allocator. No graphics protocol context.</summary>
internal sealed class SharedGpuBackingDevice : Inode, IDeviceAnonymousSnapshotFactory, IFilePrivateSnapshot
{
    internal const string Name = "podish-gpu";
    internal static bool Enabled => OperatingSystem.IsMacOS() &&
        (Environment.GetEnvironmentVariable("PODISH_DIRECT_VULKAN_NATIVE_BUFFER") == "1" ||
         Environment.GetEnvironmentVariable("PODISH_SHARED_GPU") == "1");
    private const ulong MaxAllocation = 32UL << 20, MaxTotal = 256UL << 20;
    private const int MaxBuffers = 128;
    private readonly object _gate = new();
    private ulong _bytes;
    private int _buffers;

    internal SharedGpuBackingDevice(SuperBlock superBlock)
    {
        SuperBlock = superBlock;
        Type = InodeType.CharDev;
        Ino = 0x5058;
        Rdev = 0xf003;
        Mode = 0x1b6;
        SetInitialLinkCount(1, "Shared GPU backing device");
    }

    public string SnapshotKind => "podish.gpu-backing.v1";
    public byte[] CaptureFilePrivateSnapshot(LinuxFile file) => [];
    public void RestoreFilePrivateSnapshot(LinuxFile file, ReadOnlySpan<byte> record)
    {
        if (!record.IsEmpty) throw new InvalidDataException("Invalid GPU backing device snapshot.");
    }

    LinuxFile IDeviceAnonymousSnapshotFactory.RestoreAnonymousSnapshot(SyscallManager syscalls,
        KernelScheduler scheduler, ReadOnlySpan<byte> record)
    {
        if (record.Length != 13 || !record[..4].SequenceEqual("PGL\u0001"u8))
            return VirtualGpuSyncFile.RestoreSnapshot(syscalls, scheduler, record);
        byte kind = record[4];
        ulong size = BinaryPrimitives.ReadUInt64LittleEndian(record[5..]);
        if (size == 0 || size > long.MaxValue || (size & 4095) != 0 || kind is not (1 or 2) ||
            (kind == 1 && size > MaxAllocation))
            throw new InvalidDataException("Invalid lost GPU allocation record.");
        var sb = (TmpfsSuperBlock)syscalls.MemfdSuperBlock;
        Inode inode = kind == 1 ? new LostPrimeInode(syscalls, size) : new LostMappingInode(sb, size);
        return new LinuxFile(new Dentry(kind == 1 ? "dmabuf:podish-gpu-lost" : "anon_inode:[gpu-lost]",
            inode, null, sb), FileFlags.O_RDWR, syscalls.AnonMount);
    }

    internal static byte[] CaptureLostRecord(byte kind, ulong size)
    {
        var record = new byte[13];
        "PGL\u0001"u8.CopyTo(record);
        record[4] = kind;
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(5), size);
        return record;
    }

    public override int Ioctl(LinuxFile file, FiberTask task, uint request, ulong arg)
    {
        switch (request)
        {
            case 0x8004b701: return VirtualGpuSyncFile.CreateGuestReleaseFence(task, arg);
            case 0x4004b702: return VirtualGpuSyncFile.SignalGuestReleaseFence(task, arg);
            case 0x8004b800: // version
            case 0x8004b802: // host allocation alignment
                Span<byte> value = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(value, request == 0x8004b800 ? 1u : (uint)Environment.SystemPageSize);
                return task.CPU.CopyToUser(arg, value) ? 0 : -(int)Errno.EFAULT;
            case 0xc010b801: // allocate { u64 size; u32 flags; i32 fd }
                Span<byte> data = stackalloc byte[16];
                if (!task.CPU.CopyFromUser(arg, data)) return -(int)Errno.EFAULT;
                ulong size = BinaryPrimitives.ReadUInt64LittleEndian(data);
                if ((file.Flags & FileFlags.O_ACCMODE) != FileFlags.O_RDWR ||
                    size == 0 || size > MaxAllocation || size % (uint)Environment.SystemPageSize != 0 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(data[8..]) != 0 ||
                    BinaryPrimitives.ReadInt32LittleEndian(data[12..]) != -1)
                    return -(int)Errno.EINVAL;
                return VirtualGpuSyncFile.WriteFd(task, arg, data, 12, Allocate(task, size));
            default: return -(int)Errno.ENOTTY;
        }
    }

    private int Allocate(FiberTask task, ulong size)
    {
        if (!OperatingSystem.IsMacOS()) return -(int)Errno.EOPNOTSUPP;
        lock (_gate)
        {
            if (_buffers >= MaxBuffers || size > MaxTotal - _bytes) return -(int)Errno.ENOMEM;
            _buffers++;
            _bytes += size;
        }
        int budgetReleased = 0;
        void ReleaseBudget()
        {
            if (Interlocked.Exchange(ref budgetReleased, 1) != 0) return;
            lock (_gate) { _buffers--; _bytes -= size; }
        }

        FileStream? storage = null;
        string? path = null;
        nint pointer = -1;
        SharedGpuMappedInode? mappedInode = null;
        LinuxFile? backing = null;
        OwnedBacking? resource = null;
        bool mapOwnsBudget = false;
        try
        {
            // Private, unlinked file-backed MAP_SHARED pages. The managed
            // file API supplies mode 0600 and close-on-exec without Darwin's
            // variadic shm_open/fcntl ABI. No guest path or native fd.
            var name = Path.Combine(Path.GetTempPath(), "podish-gpu-" + Guid.NewGuid().ToString("N"));
            storage = new FileStream(name, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite,
                Share = FileShare.ReadWrite | FileShare.Delete,
                PreallocationSize = (long)size,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            });
            path = name;
            File.Delete(path);
            path = null;
            storage.SetLength((long)size);
            int fd = checked((int)storage.SafeFileHandle.DangerousGetHandle());
            pointer = SharedGpuMappedInode.Map(fd, (nuint)size);
            if (pointer == -1) return -(int)Errno.ENOMEM;
            var syscalls = task.Process.Syscalls;
            var sb = (TmpfsSuperBlock)syscalls.MemfdSuperBlock;
            mappedInode = new SharedGpuMappedInode(sb, sb.AllocateInodeNumber(), size, pointer, ReleaseBudget);
            pointer = -1;
            mapOwnsBudget = true;
            backing = new LinuxFile(new Dentry("anon_inode:[gpu-backing]", mappedInode, null, sb), FileFlags.O_RDWR, syscalls.AnonMount);
            resource = new OwnedBacking(storage, fd, size, backing);
            storage = null;
            backing = null;
            var prime = new PrimeInode(sb, resource);
            var file = new LinuxFile(new Dentry("dmabuf:podish-gpu", prime, null, sb), FileFlags.O_RDWR, syscalls.AnonMount);
            return syscalls.AllocFD(file, closeOnExec: true, task: task);
        }
        catch (IOException) { return -(int)Errno.ENOMEM; }
        catch (UnauthorizedAccessException) { return -(int)Errno.EACCES; }
        finally
        {
            if (resource != null) resource.Release();
            else if (backing != null) backing.Close();
            else if (mappedInode != null && mappedInode.LinkCount > 0)
                AnonymousInodeLifecycle.CloseAliasesAndFinalize(mappedInode, "Failed GPU allocation");
            if (pointer != -1) SharedGpuMappedInode.Unmap(pointer, (nuint)size);
            storage?.Dispose();
            if (path != null) { try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            if (!mapOwnsBudget) ReleaseBudget();
        }
    }

    private sealed class OwnedBacking(FileStream storage, int fd, ulong size, LinuxFile backing) : ILinearGpuBacking
    {
        private int _refs = 1, _producer;
        public ulong Size => size;
        public ulong HostSize => size;
        public int HostFd => fd;
        public LinuxFile Backing => backing;
        public bool CanDirectImport => true;
        public SharedGpuEpochs Epochs { get; } = new();
        public bool TryClaimDirectProducer() => Interlocked.CompareExchange(ref _producer, 1, 0) == 0;
        public void ReleaseDirectProducer() => Volatile.Write(ref _producer, 0);
        public void Retain() => Interlocked.Increment(ref _refs);
        public void Release()
        {
            if (Interlocked.Decrement(ref _refs) != 0) return;
            storage.Dispose();
            backing.Close();
        }
        private readonly object _fenceGate = new();
        private VirtualGpuFence? _lastFence;
        internal VirtualGpuFence? LastFence { get { lock (_fenceGate) return _lastFence; } }
        internal void ImportFence(VirtualGpuFence fence)
        {
            lock (_fenceGate) _lastFence = _lastFence?.Merge(fence) ?? fence;
        }
    }

    private sealed class PrimeInode : Inode, ILinearGpuPrimeFile, ITaskWaitSource, ISingleDescriptionDeviceSnapshot
    {
        private readonly OwnedBacking _resource;

        internal PrimeInode(TmpfsSuperBlock sb, OwnedBacking resource)
        {
            _resource = resource;
            SuperBlock = sb;
            Ino = sb.AllocateInodeNumber();
            Size = resource.Size;
            Type = InodeType.File;
            Mode = 0x180;
            AnonymousInodeLifecycle.Initialize(this, "Shared GPU PRIME allocation");
        }
        ILinearGpuBacking ILinearGpuPrimeFile.LinearBacking => _resource;
        string IDeviceAnonymousSnapshot.SnapshotDevicePath => "/dev/" + Name;
        byte[] IDeviceAnonymousSnapshot.CaptureAnonymousSnapshot() => CaptureLostRecord(1, Size);
        public override bool SupportsMmap => true;
        public override void Open(LinuxFile file) { base.Open(file); _resource.Retain(); }
        public override void Release(LinuxFile file)
        {
            _resource.Release();
            base.Release(file);
            AnonymousInodeLifecycle.CloseAliasesAndFinalize(this, "Shared GPU PRIME close");
        }
        public override int ResolveMmapBacking(LinuxFile file, ulong length, ref long offset, out LinuxFile backing)
        {
            backing = _resource.Backing;
            return offset >= 0 && (ulong)offset <= Size && length <= Size - (ulong)offset ? 0 : -(int)Errno.EINVAL;
        }
        public override short Poll(LinuxFile file, short events) =>
            _resource.LastFence is { Failed: true } ? PollEvents.POLLERR :
            _resource.LastFence is { Signaled: false } ? (short)0 : (short)(events & (PollEvents.POLLIN | PollEvents.POLLOUT));
        public bool RegisterWait(LinuxFile file, FiberTask task, Action callback, short events) =>
            RegisterWaitHandle(file, task, callback, events) != null;
        public IDisposable? RegisterWaitHandle(LinuxFile file, FiberTask task, Action callback, short events) =>
            _resource.LastFence is { } fence ? QueueReadinessRegistration.RegisterHandle(callback, task, events,
                new QueueReadinessWatch(PollEvents.POLLIN | PollEvents.POLLOUT, () => fence.Signaled, fence.Ready)) : null;
        public override int Ioctl(LinuxFile file, FiberTask task, uint request, ulong arg)
        {
            if (request is not (0x40086200 or 0xc0086202 or 0x40086203)) return -(int)Errno.ENOTTY;
            Span<byte> data = stackalloc byte[8];
            if (!task.CPU.CopyFromUser(arg, data)) return -(int)Errno.EFAULT;
            if (request == 0x40086200)
            {
                ulong flags = BinaryPrimitives.ReadUInt64LittleEndian(data);
                if ((flags & ~7UL) != 0 || (flags & 3) == 0) return -(int)Errno.EINVAL;
                // Coherent pages; pending explicit imports require the caller
                // to wait via poll rather than block the emulator syscall owner.
                return _resource.LastFence is { Failed: true } ? -(int)Errno.EIO :
                    _resource.LastFence is { Signaled: false } ? -(int)Errno.EBUSY : 0;
            }
            if (BinaryPrimitives.ReadUInt32LittleEndian(data) is 0 or > 3) return -(int)Errno.EINVAL;
            if (request == 0xc0086202)
                return VirtualGpuSyncFile.WriteFd(task, arg, data, 4, VirtualGpuSyncFile.CreateFenceFd(task, _resource.LastFence));
            var input = task.Process.Syscalls.PinFD(BinaryPrimitives.ReadInt32LittleEndian(data[4..]), task);
            if (input == null) return -(int)Errno.EBADF;
            try
            {
                if (VirtualGpuSyncFile.GetFence(input) is not { } fence) return -(int)Errno.EINVAL;
                _resource.ImportFence(fence);
                return 0;
            }
            finally { input.Close(); }
        }
    }

    // No data or native import survives: a zero-sized mapping inode ensures
    // the ordinary file-fault path delivers SIGBUS, including existing VMAs.
    private sealed class LostMappingInode : MappingBackedInode, ILostDeviceMappingSnapshot
    {
        private readonly ulong _originalSize;
        internal LostMappingInode(TmpfsSuperBlock sb, ulong originalSize)
        {
            _originalSize = originalSize; SuperBlock = sb; Ino = sb.AllocateInodeNumber();
            Type = InodeType.File; Mode = 0x180; Size = 0;
            AnonymousInodeLifecycle.Initialize(this, "Lost GPU mapping");
        }
        public override bool SupportsMmap => true;
        string IDeviceAnonymousSnapshot.SnapshotDevicePath => "/dev/" + Name;
        byte[] IDeviceAnonymousSnapshot.CaptureAnonymousSnapshot() => CaptureLostRecord(2, _originalSize);
        public override void Release(LinuxFile file)
        {
            base.Release(file);
            if (file.Kind != LinuxFile.ReferenceKind.MmapHold && FileOpenRefCount <= 1)
                AnonymousInodeLifecycle.CloseAliasesAndFinalize(this, "Lost GPU mapping close");
        }
    }

    private sealed class LostPrimeInode : Inode, ISingleDescriptionDeviceSnapshot
    {
        private readonly LinuxFile _backing;
        internal LostPrimeInode(SyscallManager syscalls, ulong size)
        {
            var sb = (TmpfsSuperBlock)syscalls.MemfdSuperBlock;
            SuperBlock = sb; Ino = sb.AllocateInodeNumber(); Type = InodeType.File; Mode = 0x180; Size = size;
            AnonymousInodeLifecycle.Initialize(this, "Lost GPU PRIME allocation");
            var inode = new LostMappingInode(sb, size);
            _backing = new LinuxFile(new Dentry("anon_inode:[gpu-lost]", inode, null, sb), FileFlags.O_RDWR, syscalls.AnonMount);
        }
        public override bool SupportsMmap => true;
        string IDeviceAnonymousSnapshot.SnapshotDevicePath => "/dev/" + Name;
        byte[] IDeviceAnonymousSnapshot.CaptureAnonymousSnapshot() => CaptureLostRecord(1, Size);
        public override int ResolveMmapBacking(LinuxFile file, ulong length, ref long offset, out LinuxFile backing)
        {
            backing = _backing;
            return offset >= 0 && (ulong)offset <= Size && length <= Size - (ulong)offset ? 0 : -(int)Errno.EINVAL;
        }
        public override short Poll(LinuxFile file, short events) => PollEvents.POLLERR;
        public override int Ioctl(LinuxFile file, FiberTask task, uint request, ulong arg)
        {
            if (request is not (0x40086200 or 0xc0086202 or 0x40086203)) return -(int)Errno.ENOTTY;
            Span<byte> data = stackalloc byte[8];
            if (!task.CPU.CopyFromUser(arg, data)) return -(int)Errno.EFAULT;
            if (request == 0x40086200)
            {
                ulong flags = BinaryPrimitives.ReadUInt64LittleEndian(data);
                if ((flags & ~7UL) != 0 || (flags & 3) == 0) return -(int)Errno.EINVAL;
            }
            else if (BinaryPrimitives.ReadUInt32LittleEndian(data) is 0 or > 3) return -(int)Errno.EINVAL;
            if (request == 0x40086203)
            {
                var input = task.Process.Syscalls.PinFD(BinaryPrimitives.ReadInt32LittleEndian(data[4..]), task);
                if (input == null) return -(int)Errno.EBADF;
                try { if (VirtualGpuSyncFile.GetFence(input) == null) return -(int)Errno.EINVAL; }
                finally { input.Close(); }
            }
            return -(int)Errno.EIO;
        }
        public override void Release(LinuxFile file)
        {
            _backing.Close();
            base.Release(file);
            AnonymousInodeLifecycle.CloseAliasesAndFinalize(this, "Lost GPU PRIME close");
        }
    }

}
