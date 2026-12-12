using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.VFS;

namespace Podish.Core.Graphics;

// Only trusted emulator file types can implement these contracts. The guest
// supplies an fd, never a host address, an arbitrary native fd or a backend
// object reference. Only emulator-owned shared allocations implement this interface.
internal interface ILinearGpuPrimeFile
{
    ILinearGpuBacking? LinearBacking { get; }
}

internal interface ILinearGpuBacking
{
    ulong Size { get; }
    ulong HostSize { get; }
    int HostFd { get; }
    LinuxFile? Backing { get; }
    bool CanDirectImport { get; }
    SharedGpuEpochs Epochs { get; }
    bool TryClaimDirectProducer();
    void ReleaseDirectProducer();
    void Retain();
    void Release();
    // Called only with a retained backing. The scanout has a separate backing lifetime.
    LinearPrimeScanoutBuffer CreateScanout(uint width, uint height, uint pitch, uint offset, uint format) =>
        new(width, height, pitch, offset, format, HostFd, HostSize, Release, Epochs);
}

/// <summary>Expose a shared host allocation directly to the emulated MMU, retaining its mapped pages.</summary>
internal sealed class SharedGpuMappedInode : MappingBackedInode, ILostDeviceMappingSnapshot
{
    private readonly nint _pointer;
    private int _mapReferences = 1;
    private readonly Action? _releaseBudget;

    internal SharedGpuMappedInode(SuperBlock superBlock, ulong inodeNumber, ulong size, nint pointer, Action? releaseBudget = null)
    {
        SuperBlock = superBlock;
        Ino = inodeNumber;
        Type = InodeType.File;
        Mode = 0x180;
        Size = size;
        _pointer = pointer;
        _releaseBudget = releaseBudget;
        AnonymousInodeLifecycle.Initialize(this, "GPU shared backing");
    }

    public override bool SupportsMmap => true;
    string IDeviceAnonymousSnapshot.SnapshotDevicePath => "/dev/" + SharedGpuBackingDevice.Name;
    byte[] IDeviceAnonymousSnapshot.CaptureAnonymousSnapshot() => SharedGpuBackingDevice.CaptureLostRecord(2, Size);
    internal override bool PreferHostMappedMappingPage(PageCacheAccessMode accessMode) => true;

    public override bool TryAcquireMappedPageHandle(LinuxFile? file, long pageIndex, long offset,
        bool writable, out BackingPageHandle handle)
    {
        handle = default;
        if (offset < 0 || (ulong)offset >= Size) return false;
        Interlocked.Increment(ref _mapReferences);
        handle = BackingPageHandle.CreateOwned(_pointer + (nint)offset, this, 0);
        return true;
    }

    public override unsafe int ReadToHost(FiberTask? task, LinuxFile file, Span<byte> buffer, long offset)
    {
        if (offset < 0) return -(int)Errno.EINVAL;
        if ((ulong)offset >= Size) return 0;
        var count = (int)Math.Min((ulong)buffer.Length, Size - (ulong)offset);
        new ReadOnlySpan<byte>((void*)(_pointer + (nint)offset), count).CopyTo(buffer);
        return count;
    }

    public override bool TryFlushMappedPage(LinuxFile? file, long pageIndex,
        PageWritebackMode mode = PageWritebackMode.Durable) => true;

    protected internal override void ReleaseMappedPageHandle(long releaseToken) => ReleaseMap();

    public override void Release(LinuxFile file)
    {
        base.Release(file);
        // Only finalize the anonymous inode when its last open-file reference closes.
        // An MmapHold release must not tear down the backing dentry/link while the
        // owning allocation (or PRIME backing) file is still alive and may be re-mapped.
        if (file.Kind != LinuxFile.ReferenceKind.MmapHold && FileOpenRefCount <= 1)
            AnonymousInodeLifecycle.CloseAliasesAndFinalize(this, "GPU shared backing close");
    }

    protected override void OnFinalizeDelete()
    {
        base.OnFinalizeDelete();
        ReleaseMap();
    }

    private void ReleaseMap()
    {
        if (Interlocked.Decrement(ref _mapReferences) == 0)
        {
            Unmap(_pointer, (nuint)Size);
            _releaseBudget?.Invoke();
        }
    }

    internal static nint Map(int fd, nuint length) => Mmap(0, length, 3, 1, fd, 0); // RW, MAP_SHARED

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "mmap")]
    private static extern nint Mmap(nint address, nuint size, int protection, int flags, int fd, long offset);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "munmap")]
    internal static extern int Unmap(nint address, nuint size);
}

/// <summary>Exclusive direct producer lease over a validated, retained shared GPU allocation.</summary>
internal sealed class SharedGpuPrimeLease(nint pointer, ulong size, SharedGpuEpochs epochs, Action release) : IDisposable
{
    private readonly object _gate = new();
    private Action? _release = release;
    private SharedGpuEpochs.WriteEpoch? _write;
    internal nint Pointer { get; } = pointer;
    internal ulong Size { get; } = size;

    // The import owner may reserve successive writes; publishing/canceling
    // ends the reservation, not the native import.
    internal SharedGpuEpochs.WriteEpoch? ReserveWrite(KernelScheduler scheduler)
    {
        lock (_gate)
        {
            if (_release == null || epochs.ReserveWrite(scheduler) is not { } write) return null;
            _write = write;
            return write;
        }
    }

    // Caller must have retired all native imports and GPU accesses first.
    public void Dispose()
    {
        lock (_gate)
        {
            if (_release is not { } done) return;
            _release = null;
            _write?.Dispose();
            SharedGpuMappedInode.Unmap(Pointer, (nuint)Size);
            done();
        }
    }
}

internal static class SharedGpuPrime
{
    internal static bool IsLinearPrimeFile(LinuxFile file) =>
        file.OpenedInode is ILinearGpuPrimeFile { LinearBacking: { HostFd: >= 0, Backing: not null } };

    internal static SharedGpuPrimeLease? AcquireDirect(LinuxFile file, ulong size, ulong alignment)
    {
        if (!OperatingSystem.IsMacOS() || (file.Flags & FileFlags.O_ACCMODE) != FileFlags.O_RDWR ||
            file.OpenedInode is not ILinearGpuPrimeFile { LinearBacking: { CanDirectImport: true, HostFd: >= 0, Backing: not null } resource } ||
            size == 0 || size != resource.Size || size > resource.HostSize || alignment == 0 ||
            (alignment & (alignment - 1)) != 0 || size % alignment != 0 ||
            !resource.TryClaimDirectProducer()) return null;
        resource.Retain();
        nint pointer = SharedGpuMappedInode.Map(resource.HostFd, (nuint)size);
        bool leased = false;
        try
        {
            if (pointer == -1 || pointer == 0 || (ulong)pointer % alignment != 0) return null;
            var lease = new SharedGpuPrimeLease(pointer, size, resource.Epochs, () =>
            {
                resource.ReleaseDirectProducer();
                resource.Release();
            });
            leased = true;
            return lease;
        }
        finally
        {
            if (!leased)
            {
                if (pointer != -1) SharedGpuMappedInode.Unmap(pointer, (nuint)size);
                resource.ReleaseDirectProducer();
                resource.Release();
            }
        }
    }

    internal static LinearPrimeScanoutBuffer? GetLinearBuffer(LinuxFile file, uint width, uint height,
        uint pitch, uint offset, uint format)
    {
        if (file.OpenedInode is not ILinearGpuPrimeFile { LinearBacking: { HostFd: >= 0, Backing: not null } backing } ||
            width == 0 || height == 0 || pitch < (ulong)width * 4 || pitch % 4 != 0 || offset % 4 != 0 ||
            offset > backing.Size || (ulong)width * 4 > backing.Size - offset ||
            (ulong)pitch * (height - 1) > backing.Size - offset - (ulong)width * 4 ||
            backing.Size > backing.HostSize) return null;
        backing.Retain();
        try
        {
            return backing.CreateScanout(width, height, pitch, offset, format);
        }
        catch { backing.Release(); throw; }
    }
}
