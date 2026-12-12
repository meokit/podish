using Podish.Core.Graphics;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.Memory;
using Fiberish.Syscalls;
using Fiberish.Tests.Syscalls;
using Fiberish.VFS;
using Xunit;
#if FIBER_GUEST_AARCH64
using Vulkan = Podish.Core.Graphics.PassthroughVulkanGenerated;
#endif

namespace Fiberish.Tests.Snapshots;

// GPU-independent tests of the same record parser and loss dispatch functions
// used by the device ioctl handlers. Native guest library/driver re-entry
// remains a separate end-to-end acceptance gate.
public sealed class GraphicsSnapshotSemanticsTests
{
    [Fact]
    public void PendingHwcRetirementRestoresAsErrorWithoutCompletingSource()
    {
        using var runtime = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        using var scheduler = new KernelScheduler();
        var retirement = new VirtualGpuFence(scheduler, externallyTimestamped: true);
        using var source = VirtualGpuSyncFile.CreateFile(runtime.Syscalls, retirement, guestSignal: true);
        var record = ((IDeviceAnonymousSnapshot)source.OpenedInode!).CaptureAnonymousSnapshot();
        using var restored = VirtualGpuSyncFile.RestoreSnapshot(runtime.Syscalls, scheduler, record);
        Assert.Equal(0, retirement.Status);
        Assert.Equal(-(int)Errno.EIO, VirtualGpuSyncFile.GetFence(restored)!.Status);
        Assert.Equal(PollEvents.POLLIN, restored.OpenedInode!.Poll(restored, PollEvents.POLLIN));
    }

    [Fact]
    public void FailedFenceBecomesReadableWithoutReportingPollError()
    {
        using var runtime = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        using var scheduler = new KernelScheduler();
        var fence = new VirtualGpuFence(scheduler);
        using var file = VirtualGpuSyncFile.CreateFile(runtime.Syscalls, fence);
        Assert.Equal(0, file.OpenedInode!.Poll(file, PollEvents.POLLIN));
        fence.Fail();
        Assert.Equal(PollEvents.POLLIN, file.OpenedInode.Poll(file, PollEvents.POLLIN));
        Assert.Equal(0, file.OpenedInode.Poll(file, 0));
        Assert.Equal(-(int)Errno.EIO, fence.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FenceSnapshotRetainsCompletionOrReportsPendingLoss(bool completed)
    {
        using var runtime = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        using var scheduler = new KernelScheduler();
        var fence = new VirtualGpuFence(scheduler, signaled: completed);
        using var source = VirtualGpuSyncFile.CreateFile(runtime.Syscalls, fence);
        var record = ((IDeviceAnonymousSnapshot)source.OpenedInode!).CaptureAnonymousSnapshot();
        using var restored = VirtualGpuSyncFile.RestoreSnapshot(runtime.Syscalls, scheduler, record);
        var restoredFence = VirtualGpuSyncFile.GetFence(restored)!;
        Assert.Equal(completed ? 1 : -(int)Errno.EIO, restoredFence.Status);
        Assert.Equal(completed ? fence.Completion.TimestampNs : 0UL, restoredFence.Completion.TimestampNs);
        Assert.Equal(PollEvents.POLLIN,
            restored.OpenedInode!.Poll(restored, PollEvents.POLLIN));
        Assert.Throws<InvalidDataException>(() => VirtualGpuSyncFile.RestoreSnapshot(runtime.Syscalls, scheduler, record[..^1]));
    }

    [Fact]
    public void FileGraphRestoresAnonymousFenceAndAliases()
    {
        using var source = new SyscallTestEnv();
        source.Sm.MountStandardDev();
        source.Sm.RegisterVirtualCharacterDevice(SharedGpuBackingDevice.Name, sb => new SharedGpuBackingDevice(sb));
        using var file = VirtualGpuSyncFile.CreateFile(source.Sm, new VirtualGpuFence(source.Scheduler));
        var capture = new FileGraphCaptureContext(_ => throw new InvalidOperationException(), syscalls: source.Sm);
        int id = capture.Capture(file);
        Assert.Equal(id, capture.Capture(file));
        using var target = new SyscallTestEnv();
        target.Sm.MountStandardDev();
        target.Sm.RegisterVirtualCharacterDevice(SharedGpuBackingDevice.Name, sb => new SharedGpuBackingDevice(sb));
        using var graph = new FileGraphRestoreContext(capture.Snapshot, _ => throw new InvalidOperationException(), target.Sm, target.Scheduler);
        using var first = graph.GetOwnedReference(id);
        using var second = graph.GetOwnedReference(id);
        Assert.Same(first, second);
        Assert.Equal(-(int)Errno.EIO, VirtualGpuSyncFile.GetFence(first)!.Status);
        Assert.Equal(PollEvents.POLLIN, first.OpenedInode!.Poll(first, PollEvents.POLLIN));
    }

    [Fact]
    public void LostPrimeKeepsDescriptorSizeAndSharedMappingsFault()
    {
        using var source = new SyscallTestEnv();
        source.Sm.MountStandardDev();
        source.Sm.RegisterVirtualCharacterDevice(SharedGpuBackingDevice.Name, sb => new SharedGpuBackingDevice(sb));
        var factory = Assert.IsAssignableFrom<IDeviceAnonymousSnapshotFactory>(source.Sm.PathWalk("/dev/podish-gpu").Dentry!.Inode);
        using var prime = factory.RestoreAnonymousSnapshot(source.Sm, source.Scheduler,
            SharedGpuBackingDevice.CaptureLostRecord(1, 4096));
        Assert.Equal(4096UL, prime.OpenedInode!.Size);
        Assert.Equal(PollEvents.POLLERR, prime.OpenedInode.Poll(prime, PollEvents.POLLIN));
        Assert.True(source.Engine.CopyToUser(0x10000, BitConverter.GetBytes(3UL)));
        Assert.Equal(-(int)Errno.EIO, prime.OpenedInode.Ioctl(prime, source.Task, 0x40086200, 0x10000));
        Assert.Equal(-(int)Errno.EIO, prime.OpenedInode.Ioctl(prime, source.Task, 0xc0086202, 0x10000));
        var badImport = new byte[8]; BitConverter.GetBytes(1U).CopyTo(badImport, 0); BitConverter.GetBytes(-1).CopyTo(badImport, 4);
        Assert.True(source.Engine.CopyToUser(0x10000, badImport));
        Assert.Equal(-(int)Errno.EBADF, prime.OpenedInode.Ioctl(prime, source.Task, 0x40086203, 0x10000));
        long offset = 0;
        Assert.Equal(0, prime.OpenedInode.ResolveMmapBacking(prime, 4096, ref offset, out var backing));
        using var firstHold = new LinuxFile(backing.LivePath, backing.Flags, LinuxFile.ReferenceKind.MmapHold, backing.OpenedInode);
        using var secondHold = new LinuxFile(backing.LivePath, backing.Flags, LinuxFile.ReferenceKind.MmapHold, backing.OpenedInode);
        var capture = new FileGraphCaptureContext(_ => throw new InvalidOperationException(), syscalls: source.Sm);
        int primeId = capture.Capture(prime);
        Assert.Equal(primeId, capture.Capture(prime));
        int mappingId = capture.Capture(firstHold);
        Assert.Equal(mappingId, capture.Capture(secondHold));

        using var target = new SyscallTestEnv();
        target.Sm.MountStandardDev();
        target.Sm.RegisterVirtualCharacterDevice(SharedGpuBackingDevice.Name, sb => new SharedGpuBackingDevice(sb));
        using var graph = new FileGraphRestoreContext(capture.Snapshot, _ => throw new InvalidOperationException(), target.Sm, target.Scheduler);
        using var restoredPrime = graph.GetOwnedReference(primeId);
        using var restoredPrimeAlias = graph.GetOwnedReference(primeId);
        using var restoredBacking = graph.GetOwnedReference(mappingId);
        Assert.Same(restoredPrime, restoredPrimeAlias);
        Assert.Equal(4096UL, restoredPrime.OpenedInode!.Size);
        Assert.Equal(0UL, restoredBacking.OpenedInode!.Size);
        ulong address = target.Mem.Mmap(0x30000, 4096, Protection.Read | Protection.Write,
            MapFlags.Shared | MapFlags.Fixed, restoredBacking, 0, "lost gpu", target.Engine);
        Assert.Equal(FaultResult.BusError, target.Mem.HandleFaultDetailed(address, false, target.Engine));
        Assert.Equal(FaultResult.BusError, target.Mem.HandleFaultDetailed(address, true, target.Engine));
        Assert.Equal(0, target.Mem.Munmap(address, 4096, target.Engine));
        offset = 0;
        Assert.Equal(0, restoredPrime.OpenedInode.ResolveMmapBacking(restoredPrime, 4096, ref offset, out var remapBacking));
        ulong remap = target.Mem.Mmap(0x31000, 4096, Protection.Read, MapFlags.Shared | MapFlags.Fixed,
            remapBacking, 0, "lost prime", target.Engine);
        Assert.Equal(FaultResult.BusError, target.Mem.HandleFaultDetailed(remap, false, target.Engine));
        Assert.Equal(0, target.Mem.Munmap(remap, 4096, target.Engine));
    }

    [Fact]
    public void PrivateGpuMappingCannotPreserveStaleNativePages()
    {
        using var env = new SyscallTestEnv();
        env.Sm.MountStandardDev();
        env.Sm.RegisterVirtualCharacterDevice(SharedGpuBackingDevice.Name, sb => new SharedGpuBackingDevice(sb));
        var factory = (IDeviceAnonymousSnapshotFactory)env.Sm.PathWalk("/dev/podish-gpu").Dentry!.Inode!;
        using var backing = factory.RestoreAnonymousSnapshot(env.Sm, env.Scheduler, SharedGpuBackingDevice.CaptureLostRecord(2, 4096));
        ulong address = env.Mem.Mmap(0x30000, 4096, Protection.Read, MapFlags.Private | MapFlags.Fixed,
            backing, 0, "private gpu", env.Engine);
        var graph = new FileGraphCaptureContext(_ => throw new InvalidOperationException(), syscalls: env.Sm);
        var error = Assert.Throws<NotSupportedException>(() => EngineSnapshotCodec.CaptureForTask(env.Engine, env.Mem, graph));
        Assert.Contains("Private native GPU mappings", error.Message);
        Assert.Equal(0, env.Mem.Munmap(address, 4096, env.Engine));
    }

    [Fact]
    public void SplitNativeStagingMappingsRemainUncheckpointable()
    {
        using var env = new SyscallTestEnv();
        var area = env.Mem.MapDeviceStaging(env.Engine, 3 * 4096, "Vulkan staging allocation");
        ulong start = area.Start;
        Assert.Equal(0, env.Mem.Mprotect(start + 4096, 4096, Protection.Read, env.Engine, out _));
        Assert.All(env.Mem.VMAs.Where(vma => vma.Start >= start && vma.Start < start + 3 * 4096),
            vma => Assert.True(vma.IsDeviceStaging));
        var graph = new FileGraphCaptureContext(_ => throw new InvalidOperationException(), syscalls: env.Sm);
        var error = Assert.Throws<NotSupportedException>(() => EngineSnapshotCodec.CaptureForTask(env.Engine, env.Mem, graph));
        Assert.Contains("GPU device staging", error.Message);
        Assert.Equal(0, env.Mem.Munmap(start, 3 * 4096, env.Engine));
    }

    [Fact]
    public void GuestDispatchMetadataKeepsItsBytesAndDontFork()
    {
        using var env = new SyscallTestEnv();
        var area = env.Mem.MapDeviceGuestMetadata(env.Engine, 4096, "metadata");
        env.Engine.PageFaultResolver = (address, write) => env.Mem.HandleFault(address, write, env.Engine);
        Assert.True(env.Engine.CopyToUser(area.Start, new byte[] { 0xde, 0xc0, 0xdc, 0x01 }));
        var graph = new FileGraphCaptureContext(_ => throw new InvalidOperationException(), syscalls: env.Sm);
        var image = EngineSnapshotCodec.CaptureForTask(env.Engine, env.Mem, graph);
        var saved = Assert.Single(image.Mappings.Where(mapping => mapping.Start == area.Start));
        Assert.True(saved.DontFork);
        var page = Assert.Single(saved.Pages);
        var backingId = Assert.IsType<int>(page.BackingId);
        Assert.Equal(new byte[] { 0xde, 0xc0, 0xdc, 0x01 }, graph.Snapshot.PrivatePages[backingId - 1][..4]);
        Assert.Equal(0, env.Mem.Munmap(area.Start, 4096, env.Engine));
    }

    [Fact]
    public void LostSharedMappingSurvivesEngineSnapshotAsSigbus()
    {
        using var source = new SyscallTestEnv();
        source.Sm.MountStandardDev();
        source.Sm.RegisterVirtualCharacterDevice(SharedGpuBackingDevice.Name, sb => new SharedGpuBackingDevice(sb));
        var factory = (IDeviceAnonymousSnapshotFactory)source.Sm.PathWalk("/dev/podish-gpu").Dentry!.Inode!;
        using var backing = factory.RestoreAnonymousSnapshot(source.Sm, source.Scheduler, SharedGpuBackingDevice.CaptureLostRecord(2, 4096));
        source.Mem.Layout = GuestAddressSpaceLayout.CreateCompat32(new ResourceLimit(8 * 1024 * 1024, 8 * 1024 * 1024), new byte[24]);
        ulong address = source.Mem.Mmap(0x30000, 4096, Protection.Read | Protection.Write,
            MapFlags.Shared | MapFlags.Fixed, backing, 0, "lost gpu", source.Engine);
        var capture = new FileGraphCaptureContext(_ => throw new InvalidOperationException(), syscalls: source.Sm);
        var image = EngineSnapshotCodec.CaptureForTask(source.Engine, source.Mem, capture);
        using var target = KernelRuntime.BootstrapBare(false, null, null, initializeVdso: false);
        using var scheduler = new KernelScheduler();
        var root = new Tmpfs(memoryContext: target.MemoryContext).ReadSuper(new FileSystemType { Name = "tmpfs" }, 0, "", null);
        target.Syscalls.MountRoot(root);
        target.Syscalls.MountStandardDev();
        target.Syscalls.RegisterVirtualCharacterDevice(SharedGpuBackingDevice.Name, sb => new SharedGpuBackingDevice(sb));
        using var graph = new FileGraphRestoreContext(capture.Snapshot, _ => throw new InvalidOperationException(), target.Syscalls, scheduler);
        EngineSnapshotCodec.RestoreForTask(image, target, graph);
        Assert.Equal(FaultResult.BusError, target.Memory.HandleFaultDetailed(address, false, target.Engine));
        Assert.Equal(FaultResult.BusError, target.Memory.HandleFaultDetailed(address, true, target.Engine));
        Assert.Equal(0, source.Mem.Munmap(address, 4096, source.Engine));
    }

    [Fact]
    public void NativePrimeCaptureLeavesSourceUsableAndRestoresLoss()
    {
        if (!OperatingSystem.IsMacOS()) return;
        using var source = new SyscallTestEnv();
        source.Sm.MountStandardDev();
        source.Sm.RegisterVirtualCharacterDevice(SharedGpuBackingDevice.Name, sb => new SharedGpuBackingDevice(sb));
        using var device = new LinuxFile(source.Sm.PathWalk("/dev/podish-gpu"), FileFlags.O_RDWR);
        var input = new byte[16];
        BitConverter.GetBytes((ulong)Environment.SystemPageSize).CopyTo(input, 0);
        BitConverter.GetBytes(-1).CopyTo(input, 12);
        Assert.True(source.Engine.CopyToUser(0x10000, input));
        Assert.Equal(0, device.OpenedInode!.Ioctl(device, source.Task, 0xc010b801, 0x10000));
        Assert.True(source.Engine.CopyFromUser(0x10000, input));
        int fd = BitConverter.ToInt32(input, 12);
        var prime = source.Sm.GetFD(fd)!;
        var before = SharedGpuPrime.GetLinearBuffer(prime, 1, 1, 4, 0, DrmScanoutBuffer.Argb8888);
        Assert.NotNull(before); before.Release();
        var capture = new FileGraphCaptureContext(_ => throw new InvalidOperationException(), syscalls: source.Sm);
        int id = capture.Capture(prime);
        long offset = 0;
        Assert.Equal(0, prime.OpenedInode!.ResolveMmapBacking(prime, (ulong)Environment.SystemPageSize, ref offset, out var backing));
        using var hold1 = new LinuxFile(backing.LivePath, backing.Flags, LinuxFile.ReferenceKind.MmapHold, backing.OpenedInode);
        using var hold2 = new LinuxFile(backing.LivePath, backing.Flags, LinuxFile.ReferenceKind.MmapHold, backing.OpenedInode);
        int backingId = capture.Capture(hold1);
        Assert.Equal(backingId, capture.Capture(hold2));
        var after = SharedGpuPrime.GetLinearBuffer(prime, 1, 1, 4, 0, DrmScanoutBuffer.Argb8888);
        Assert.NotNull(after); after.Release();
        using var target = new SyscallTestEnv();
        target.Sm.MountStandardDev();
        target.Sm.RegisterVirtualCharacterDevice(SharedGpuBackingDevice.Name, sb => new SharedGpuBackingDevice(sb));
        using var graph = new FileGraphRestoreContext(capture.Snapshot, _ => throw new InvalidOperationException(), target.Sm, target.Scheduler);
        using var lost = graph.GetOwnedReference(id);
        using var lostBacking = graph.GetOwnedReference(backingId);
        Assert.Null(SharedGpuPrime.GetLinearBuffer(lost, 1, 1, 4, 0, DrmScanoutBuffer.Argb8888));
        Assert.Equal(PollEvents.POLLERR, lost.OpenedInode!.Poll(lost, PollEvents.POLLIN));
        Assert.Equal((ulong)Environment.SystemPageSize, lost.OpenedInode.Size);
        ulong address = target.Mem.Mmap(0x30000, 4096, Protection.Read, MapFlags.Shared | MapFlags.Fixed,
            lostBacking, 0, "native gpu lost", target.Engine);
        Assert.Equal(FaultResult.BusError, target.Mem.HandleFaultDetailed(address, false, target.Engine));
        Assert.Equal(0, target.Mem.Munmap(address, 4096, target.Engine));
        Assert.True(source.Sm.TryFreeFD(fd));
    }

    [Fact]
    public void SharedGpuAllocatorDeviceRestoresWithoutSessionState()
    {
        using var source = new SyscallTestEnv();
        source.Sm.MountStandardDev();
        source.Sm.RegisterVirtualCharacterDevice(SharedGpuBackingDevice.Name, sb => new SharedGpuBackingDevice(sb));
        using var device = new LinuxFile(source.Sm.PathWalk("/dev/podish-gpu"), FileFlags.O_RDWR);
        var capture = new FileGraphCaptureContext(_ => "/dev/podish-gpu", syscalls: source.Sm);
        int id = capture.Capture(device);
        using var target = new SyscallTestEnv();
        target.Sm.MountStandardDev();
        target.Sm.RegisterVirtualCharacterDevice(SharedGpuBackingDevice.Name, sb => new SharedGpuBackingDevice(sb));
        using var graph = new FileGraphRestoreContext(capture.Snapshot, e => target.Sm.PathWalk(e.GuestPath), target.Sm, target.Scheduler);
        using var restored = graph.GetOwnedReference(id);
        Assert.IsType<SharedGpuBackingDevice>(restored.OpenedInode);
    }
    [Fact]
    public void GlesLossRoundTripSignalsContextLostAndAllowsCleanup()
    {
        var encoded = GraphicsFileSnapshot.CaptureGles(19, [1, 2], [3], [4], [101, 102]);
        var restored = GraphicsFileSnapshot.ReadGles(encoded);
        Assert.Equal(19U, restored.NextId);
        Assert.True(AngleDevice.CanAllocateId(restored.NextId));

        var drained = new HashSet<uint>();
        int Call(uint op, uint first, uint tid, bool gl, out bool recovered) =>
            AngleDevice.ResolveLostCall(op, first, tid, gl, restored.Contexts, restored.Surfaces,
                restored.Images, restored.Bindings, drained, out recovered);

        Assert.Equal(-0x300e, Call(PgOp.PG_SWAP, 3, 101, false, out var recovered));
        Assert.False(recovered);
        Assert.Equal(0x0507, Call(GlesOp.GlGetError, 0, 102, true, out recovered));
        Assert.False(recovered);
        Assert.Equal(0, Call(GlesOp.GlClear, 0, 101, true, out recovered));
        Assert.False(recovered);

        Assert.Equal(0, Call(PgOp.PG_DESTROY_CONTEXT, 1, 101, false, out recovered));
        Assert.False(recovered);
        Assert.Equal(0, Call(PgOp.PG_DESTROY_CONTEXT, 2, 102, false, out recovered));
        Assert.Equal(0, Call(PgOp.PG_DESTROY_SURFACE, 3, 102, false, out recovered));
        Assert.Equal(0, Call(PgOp.PG_DESTROY_IMAGE, 4, 102, false, out recovered));
        Assert.Equal(0, Call(PgOp.PG_MAKE_CURRENT, 0, 101, false, out recovered));
        Assert.False(recovered);
        Assert.Equal(0, Call(PgOp.PG_RELEASE_THREAD, 0, 102, false, out recovered));
        Assert.True(recovered);
        Assert.Equal(19U, restored.NextId);
        Assert.False(AngleDevice.CanAllocateId(uint.MaxValue));
    }

    [Fact]
    public void LostGlesErrorDrainsPerBoundThreadAndRearmsOnCommands()
    {
        var contexts = new HashSet<uint> { 1 };
        var bindings = new HashSet<uint> { 101, 102 };
        var drained = new HashSet<uint>();
        int Call(uint op, uint tid, bool gl) => AngleDevice.ResolveLostCall(op, 1, tid, gl,
            contexts, [], [], bindings, drained, out _);

        Assert.Equal(0x0507, Call(GlesOp.GlGetError, 101, true));
        Assert.Equal(0, Call(GlesOp.GlGetError, 101, true));
        Assert.Equal(0x0507, Call(GlesOp.GlGetError, 102, true));
        Assert.Equal(0, Call(GlesOp.GlGetError, 102, true));
        Assert.Equal(0, Call(GlesOp.GlClear, 101, true));
        Assert.Equal(0x0507, Call(GlesOp.GlGetError, 101, true));
        Assert.Equal(0, Call(GlesOp.GlGetError, 101, true));
        Assert.Equal(0, Call(PgOp.PG_IMAGE_TEXTURE, 101, false));
        Assert.Equal(0x0507, Call(GlesOp.GlGetError, 101, true));
        Assert.Equal(0, Call(PgOp.PG_IMAGE_RENDERBUFFER, 101, false));
        Assert.Equal(0x0507, Call(GlesOp.GlGetError, 101, true));
        Assert.Equal(-0x300e, Call(PgOp.PG_MAKE_CURRENT, 101, false));
        Assert.Equal(0, Call(GlesOp.GlGetError, 101, true));
        Assert.Equal(0, Call(GlesOp.GlGetError, 999, true));
        Assert.DoesNotContain(999U, drained);
        Assert.Equal(new uint[] { 1 }, contexts);
        Assert.Equal(2, bindings.Count);
    }

    [Fact]
    public void GlesSnapshotRejectsTruncatedOrReusedIds()
    {
        var valid = GraphicsFileSnapshot.CaptureGles(8, [1], [2], [], [19]);
        Assert.Throws<InvalidDataException>(() => GraphicsFileSnapshot.ReadGles(valid.AsSpan(0, valid.Length - 1)));
        var invalid = GraphicsFileSnapshot.CaptureGles(8, [8], [], [], []);
        Assert.Throws<InvalidDataException>(() => GraphicsFileSnapshot.ReadGles(invalid));
        invalid = GraphicsFileSnapshot.CaptureGles(8, [1], [1], [], []);
        Assert.Throws<InvalidDataException>(() => GraphicsFileSnapshot.ReadGles(invalid));
        invalid = GraphicsFileSnapshot.CaptureGles(8, [], [], [], [0]);
        Assert.Throws<InvalidDataException>(() => GraphicsFileSnapshot.ReadGles(invalid));
    }

    [Fact]
    public void GlOpcodeCannotReleaseLostEglBinding()
    {
        var bindings = new HashSet<uint> { 101 };
        Assert.Equal(0, AngleDevice.ResolveLostCall(PgOp.PG_RELEASE_THREAD, 0, 101, true,
            [], [], [], bindings, [], out bool recovered));
        Assert.False(recovered);
        Assert.Contains(101U, bindings);
    }

#if FIBER_GUEST_AARCH64
    [Theory]
    [InlineData((uint)Vulkan.Operation.DeviceWaitIdle, -4L)]
    [InlineData((uint)Vulkan.Operation.QueueWaitIdle, -4L)]
    [InlineData((uint)Vulkan.Operation.WaitForFences, -4L)]
    [InlineData((uint)Vulkan.Operation.QueueSubmit, -4L)]
    [InlineData((uint)Vulkan.Operation.DestroyDevice, 0L)]
    [InlineData((uint)Vulkan.Operation.FreeMemory, 0L)]
    public void VulkanLostDispatchReturnsWithoutHostCall(uint op, long expected)
    {
        var record = GraphicsFileSnapshot.Record(2);
        GraphicsFileSnapshot.Validate(record, 2);
        var words = Vulkan.Commands[(Vulkan.Operation)op].FrameWords;
        Assert.True(DirectVulkanDevice.TryResolveLostCall((uint)op, words, false, out ulong result));
        Assert.Equal(expected, unchecked((long)result));
        Assert.False(DirectVulkanDevice.TryResolveLostCall((uint)op, words - 1, false, out _));
    }
#endif
}
