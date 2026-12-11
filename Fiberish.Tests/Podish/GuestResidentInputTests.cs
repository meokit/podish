using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Tests.Syscalls;
using Podish.Core.Graphics;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class GuestResidentInputTests
{
#if !FIBER_AARCH64_SMP && !FIBER_I386_SMP
    [Theory]
#if FIBER_GUEST_I386
    [InlineData(GuestArchitecture.I386)]
#endif
#if FIBER_GUEST_AARCH64
    [InlineData(GuestArchitecture.AArch64)]
#endif
    public void ExternalReadRetainsPrivateBackingUntilConsumerSettlement(GuestArchitecture architecture)
    {
        using var env = new SyscallTestEnv(architecture: architecture);
        const ulong address = 0x30000;
        const int page = LinuxConstants.PageSize;
        env.Mem.Mmap(address, 2 * page, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[upload]", env.Engine);
        var expected = Enumerable.Range(0, page + 13).Select(i => (byte)(i % 251)).ToArray();
        Assert.True(env.Engine.CopyToUser(address + 7, expected));
        Assert.True(env.Mem.PageMapping.TryGetBinding(address, out var binding));
        var host = binding!.Value.HostPage;
        var guest = new GuestMemory(env.Task);
        var pending = guest.TryPinResidentInput(address + 7, expected.Length);
        Assert.NotNull(pending);
        pending.MarkSubmitted();
        try
        {
            Assert.Null(guest.TryPinResidentInput(address + 7, expected.Length));
            Assert.Throws<InvalidOperationException>(pending.Dispose);
            Assert.Throws<InvalidOperationException>(env.Mem.MemoryContext.Dispose);
            // Ordinary unmap is still legal; the external reader retains
            // the original backing, not authority over the guest VA.
            Assert.Equal(0, env.Mem.Munmap(address, 2 * page, env.Engine));
            Assert.Null(guest.TryBorrowResidentInput(address, page));
            Assert.True(host.PinCount > 0);
            var actual = new byte[expected.Length];
            int written = 0;
            foreach (var segment in pending.Segments)
            {
                Marshal.Copy(segment.Pointer, actual, written, segment.Length);
                written += segment.Length;
            }
            Assert.Equal(expected.Length, written);
            Assert.Equal(expected, actual);
        }
        finally { pending.Complete(); }
        Assert.Empty(pending.Segments);
        Assert.Equal(0, host.PinCount);
        pending.Complete();
        pending.Dispose();
        using var next = env.Mem.MemoryContext.TryReserveExternalRead();
        Assert.NotNull(next);
    }

    [Theory]
#if FIBER_GUEST_I386
    [InlineData(GuestArchitecture.I386)]
#endif
#if FIBER_GUEST_AARCH64
    [InlineData(GuestArchitecture.AArch64)]
#endif
    public void ExternalBackingRunBatchesAcrossPoolsAndPreservesIndependentPins(GuestArchitecture architecture)
    {
        using var env = new SyscallTestEnv(architecture: architecture);
        const ulong address = 0x100000;
        int size = BackingPagePool.PooledSegmentBytes + 3 * LinuxConstants.PageSize;
        env.Mem.Mmap(address, (ulong)size, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[run]", env.Engine);
        var expected = Enumerable.Range(0, size).Select(i => (byte)(i % 251)).ToArray();
        var guest = new GuestMemory(env.Task);
        Assert.True(env.Engine.CopyToUser(address, expected.AsSpan(0, 64 * LinuxConstants.PageSize)));
        Assert.True(env.Mem.PageMapping.TryGetBinding(address, out var binding));
        var host = binding!.Value.HostPage;
        var owner = host.Owner!;
        int individualPins = owner.GetSlotRef(host.Slot).Page.PinCount;
        // A cold page in a later batch leaves no published run.
        Assert.Null(guest.TryPinResidentInput(address + 13, size - 29));
        Assert.Null(owner.ActiveBackingRun);
        Assert.Equal(individualPins, host.PinCount);
        Assert.True(env.Engine.CopyToUser(address, expected));
        var pending = guest.TryPinResidentInput(address + 13, size - 29);
        Assert.NotNull(pending);
        Assert.NotNull(owner.ActiveBackingRun);
        Assert.True(pending.Segments.Count > 1);
        Assert.Equal(size - 29, pending.Segments.Sum(s => s.Length));
        // A run is one aggregate reference; per-page scalar count stays unchanged.
        Assert.Equal(individualPins, owner.GetSlotRef(host.Slot).Page.PinCount);
        Assert.Equal(individualPins + 1, host.PinCount);
        using (var synchronous = guest.TryBorrowResidentInput(address, LinuxConstants.PageSize))
        {
            Assert.NotNull(synchronous);
            Assert.Equal(individualPins + 2, host.PinCount);
        }
        Assert.Equal(individualPins + 1, host.PinCount);
        pending.MarkSubmitted();
        try
        {
            Assert.Equal(0, env.Mem.Munmap(address, (ulong)size, env.Engine));
            var bytes = new byte[size - 29];
            int copied = 0;
            foreach (var segment in pending.Segments)
            {
                Marshal.Copy(segment.Pointer, bytes, copied, segment.Length);
                copied += segment.Length;
            }
            Assert.Equal(expected.AsSpan(13, size - 29).ToArray(), bytes);
        }
        finally { pending.Complete(); }
        Assert.Null(owner.ActiveBackingRun);
        Assert.Equal(0, host.PinCount);
        Assert.Equal(IntPtr.Zero, host.Ptr);
    }

    [Fact]
    public void RefusedOrUnsubmittedExternalReadDoesNotKeepRuntimeReservation()
    {
        using var env = new SyscallTestEnv();
        const ulong address = 0x30000;
        const int page = LinuxConstants.PageSize;
        var guest = new GuestMemory(env.Task);
        Assert.Null(guest.TryPinResidentInput(address, page));
        env.Mem.Mmap(address, 2 * page, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[upload]", env.Engine);
        Assert.True(env.Engine.CopyToUser(address, new byte[] { 42 }));
        Assert.Null(guest.TryPinResidentInput(address, 2 * page)); // cold second page
        using (var pending = guest.TryPinResidentInput(address, page))
        {
            Assert.NotNull(pending);
            Assert.Throws<InvalidOperationException>(pending.Complete);
        }
        using var next = guest.TryPinResidentInput(address, page);
        Assert.NotNull(next);
    }

    [Theory]
#if FIBER_GUEST_I386
    [InlineData(GuestArchitecture.I386)]
#endif
#if FIBER_GUEST_AARCH64
    [InlineData(GuestArchitecture.AArch64)]
#endif
    public void OutputCommitRevalidatesWritablePrivateMappingAndColdPages(GuestArchitecture architecture)
    {
        using var env = new SyscallTestEnv(architecture: architecture);
        const ulong address = 0x30000;
        const int page = LinuxConstants.PageSize;
        env.Mem.Mmap(address, 3 * page, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[readback]", env.Engine);
        var guest = new GuestMemory(env.Task);
        var area = guest.ResidentOutputArea(address + 7, 2 * page);
        Assert.NotNull(area);
        var contents = Enumerable.Range(0, 2 * page).Select(i => (byte)(i % 251)).ToArray();
        using (var lease = guest.TryPinResidentOutput(address + 7, contents.Length, area))
        {
            Assert.NotNull(lease); // ordinary write-fault preparation populated cold pages
            lease.MarkSubmitted();
            try
            {
                int offset = 0;
                foreach (var segment in lease.Segments)
                {
                    Marshal.Copy(contents, offset, segment.Pointer, segment.Length);
                    offset += segment.Length;
                }
                Assert.Equal(contents.Length, offset);
            }
            finally { lease.Complete(); }
        }
        Assert.Equal(contents, guest.Input(address + 7, contents.Length));
        Assert.Equal(new byte[7], guest.Input(address, 7));
        Assert.Equal(0, env.Mem.Mprotect(address, 3 * page, Protection.Read, env.Engine, out _));
        Assert.Null(guest.TryPinResidentOutput(address + 7, contents.Length, area));
        Assert.Null(guest.ResidentOutputArea(address + 7, contents.Length));
        Assert.Equal(0, env.Mem.Munmap(address, 3 * page, env.Engine));
        env.Mem.Mmap(address, 3 * page, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[replacement]", env.Engine);
        Assert.Null(guest.TryPinResidentOutput(address + 7, contents.Length, area));
        Assert.NotNull(guest.ResidentOutputArea(address + 7, contents.Length));
    }

    [Theory]
#if FIBER_GUEST_I386
    [InlineData(GuestArchitecture.I386)]
#endif
#if FIBER_GUEST_AARCH64
    [InlineData(GuestArchitecture.AArch64)]
#endif
    public void OutputCommitResolvesCopyOnWriteBeforePublishingBacking(GuestArchitecture architecture)
    {
        using var env = new SyscallTestEnv(architecture: architecture);
        const ulong address = 0x30000;
        const int page = LinuxConstants.PageSize;
        env.Mem.Mmap(address, page, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[readback]", env.Engine);
        Assert.True(env.Engine.CopyToUser(address, new byte[] { 42 }));
        var guest = new GuestMemory(env.Task);
        var area = guest.ResidentOutputArea(address, page);
        Assert.NotNull(area);
        var child = env.Mem.Clone();
        using var childEngine = env.Engine.Clone(false);
        try
        {
            // Ordinary fork reprotects both private mappings before either
            // task runs again. Exercise that same checked COW boundary.
            env.Mem.ReprotectNativeMappings(env.Engine, address, page, Protection.Read, false);
            child.ReprotectNativeMappings(childEngine, address, page, Protection.Read, false);
            using var lease = guest.TryPinResidentOutput(address, page, area);
            Assert.NotNull(lease);
            lease.MarkSubmitted();
            try { Marshal.WriteByte(Assert.Single(lease.Segments).Pointer, 73); }
            finally { lease.Complete(); }
            Assert.Equal(73, guest.Input(address, 1)![0]);
            Assert.True(child.PageMapping.TryGetBinding(address, out var shared));
            Assert.Equal(42, Marshal.ReadByte(shared!.Value.Ptr));
        }
        finally { child.Clear(childEngine); }
    }

    [Fact]
    public void ProcessMemoryReleaseDoesNotRetireSubmittedExternalRead()
    {
        using var env = new SyscallTestEnv();
        const ulong address = 0x30000;
        const int page = LinuxConstants.PageSize;
        env.Mem.Mmap(address, page, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[upload]", env.Engine);
        Assert.True(env.Engine.CopyToUser(address, new byte[] { 73 }));
        var guest = new GuestMemory(env.Task);
        var pending = guest.TryPinResidentInput(address, page);
        Assert.NotNull(pending);
        pending.MarkSubmitted();
        try
        {
            Assert.True(env.Scheduler.TryReleaseProcessMemory(env.Process, env.Engine));
            Assert.True(env.Process.MemoryReleased);
            Assert.Null(guest.TryPinResidentInput(address, page));
            Assert.Equal(73, Marshal.ReadByte(Assert.Single(pending.Segments).Pointer));
        }
        finally { pending.Complete(); }
        Assert.Empty(pending.Segments);
        using var next = env.Mem.MemoryContext.TryReserveExternalRead();
        Assert.NotNull(next);
    }

    [Theory]
#if FIBER_GUEST_I386
    [InlineData(GuestArchitecture.I386)]
#endif
#if FIBER_GUEST_AARCH64
    [InlineData(GuestArchitecture.AArch64)]
#endif
    public void ResidentPrivateInputPreservesBytesAndReleasesPins(GuestArchitecture architecture)
    {
        using var env = new SyscallTestEnv(architecture: architecture);
        const ulong address = 0x30000;
        const int page = LinuxConstants.PageSize;
        env.Mem.Mmap(address, 3 * page, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[texture]", env.Engine);
        var expected = Enumerable.Range(0, 3 * page - 34).Select(i => (byte)(i % 251)).ToArray();
        Assert.True(env.Engine.CopyToUser(address + 17, expected));
        Assert.True(env.Mem.PageMapping.TryGetBinding(address, out var binding));
        var host = binding!.Value.HostPage;
        int pins = host.PinCount;

        var guest = new GuestMemory(env.Task);
        using (var lease = guest.TryBorrowResidentInput(address + 17, expected.Length))
        {
            Assert.NotNull(lease);
            Assert.Equal(pins + 1, host.PinCount);
            var actual = new byte[expected.Length];
            int written = 0;
            foreach (var segment in lease.Segments)
            {
                Marshal.Copy(segment.Pointer, actual, written, segment.Length);
                written += segment.Length;
            }
            Assert.Equal(expected.Length, written);
            Assert.Equal(expected, actual);
        }
        Assert.Equal(pins, host.PinCount);

        using (var contiguous = guest.TryBorrowResidentInput(address + 17, page - 17, contiguous: true))
        {
            Assert.NotNull(contiguous);
            Assert.Equal(page - 17, Assert.Single(contiguous.Segments).Length);
        }
        Assert.Equal(pins, host.PinCount);
    }

    [Theory]
#if FIBER_GUEST_I386
    [InlineData(GuestArchitecture.I386)]
#endif
#if FIBER_GUEST_AARCH64
    [InlineData(GuestArchitecture.AArch64)]
#endif
    public void ColdPageAndUnsupportedRangesFallBackWithoutKeepingPins(GuestArchitecture architecture)
    {
        using var env = new SyscallTestEnv(architecture: architecture);
        const ulong address = 0x30000;
        const int page = LinuxConstants.PageSize;
        env.Mem.Mmap(address, 2 * page, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[texture]", env.Engine);
        Assert.True(env.Engine.CopyToUser(address, new byte[] { 42 }));
        Assert.True(env.Mem.PageMapping.TryGetBinding(address, out var binding));
        var host = binding!.Value.HostPage;
        int pins = host.PinCount;
        var guest = new GuestMemory(env.Task);
        Assert.Null(guest.TryBorrowResidentInput(address, 2 * page));
        Assert.Equal(pins, host.PinCount);
        Assert.Null(guest.TryBorrowResidentInput(address, 3 * page));
        Assert.Null(guest.TryBorrowResidentInput(address, GuestMemory.MaxTransfer + 1));
        Assert.Null(guest.TryBorrowResidentInput(0, page));
        Assert.Null(guest.TryBorrowResidentInput(address, 0));

        // The legacy copy still resolves the cold second page, including its zeroes.
        var original = guest.Input(address, 2 * page);
        Assert.Equal(42, original![0]);
        Assert.All(original.Skip(1), b => Assert.Equal((byte)0, b));
        Assert.Equal(pins, host.PinCount);
    }
    [Theory]
#if FIBER_GUEST_I386
    [InlineData(GuestArchitecture.I386)]
#endif
#if FIBER_GUEST_AARCH64
    [InlineData(GuestArchitecture.AArch64)]
#endif
    public void ForkAndProtectionChangesRetainTheCheckedCopySemantics(GuestArchitecture architecture)
    {
        using var env = new SyscallTestEnv(architecture: architecture);
        const ulong address = 0x30000;
        const int page = LinuxConstants.PageSize;
        env.Mem.Mmap(address, page, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[texture]", env.Engine);
        Assert.True(env.Engine.CopyToUser(address, new byte[] { 42 }));
        var guest = new GuestMemory(env.Task);
        using (var initial = guest.TryBorrowResidentInput(address, page))
            Assert.NotNull(initial);
        var child = env.Mem.Clone();
        using var childEngine = env.Engine.Clone(false);
        try
        {
            Assert.Null(guest.TryBorrowResidentInput(address, page));
            Assert.Equal(42, guest.Input(address, page)![0]);
        }
        finally { child.Clear(childEngine); }
        Assert.Equal(0, env.Mem.Mprotect(address, page, Protection.None, env.Engine, out _));
        Assert.Null(guest.TryBorrowResidentInput(address, page));
        Assert.Throws<GuestTransferException>(() => guest.Input(address, page));
        Assert.Equal(0, env.Mem.Mprotect(address, page, Protection.Read | Protection.Exec, env.Engine, out _));
        Assert.Null(guest.TryBorrowResidentInput(address, page));
        Assert.Equal(42, guest.Input(address, page)![0]);
        Assert.Equal(0, env.Mem.Munmap(address, page, env.Engine));
        Assert.Null(guest.TryBorrowResidentInput(address, page));
    }

    [Theory]
#if FIBER_GUEST_I386
    [InlineData(GuestArchitecture.I386)]
#endif
#if FIBER_GUEST_AARCH64
    [InlineData(GuestArchitecture.AArch64)]
#endif
    public void ReadOnlyPrivateInputIsBorrowableButSharedAndCrossVmaInputsAreNot(GuestArchitecture architecture)
    {
        using var env = new SyscallTestEnv(architecture: architecture);
        const ulong address = 0x30000;
        const int page = LinuxConstants.PageSize;
        env.Mem.Mmap(address, page, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[texture]", env.Engine);
        env.Mem.Mmap(address + page, page, Protection.Read | Protection.Write,
            MapFlags.Shared | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[shared]", env.Engine);
        Assert.True(env.Engine.CopyToUser(address, new byte[] { 42 }));
        Assert.True(env.Engine.CopyToUser(address + page, new byte[] { 17 }));
        Assert.Equal(0, env.Mem.Mprotect(address, page, Protection.Read, env.Engine, out _));
        var guest = new GuestMemory(env.Task);
        using (var readOnly = guest.TryBorrowResidentInput(address, page))
        {
            Assert.NotNull(readOnly);
            Assert.Equal(42, Marshal.ReadByte(Assert.Single(readOnly.Segments).Pointer));
        }
        Assert.Null(guest.TryBorrowResidentInput(address + page, page));
        Assert.Null(guest.TryBorrowResidentInput(address, 2 * page));
        var copied = guest.Input(address, 2 * page)!;
        Assert.Equal(42, copied[0]);
        Assert.Equal(17, copied[page]);
    }

    [Fact]
    public void SinglePoolCapacityBoundaryDoesNotRejectTheScatterPath()
    {
        using var env = new SyscallTestEnv();
        var guest = new GuestMemory(env.Task);
        const ulong address = 0x100000;
        int pool = BackingPagePool.PooledSegmentBytes;
        // More than two allocations guarantees a full sequential pool even
        // when earlier fixture pages already occupied part of the first.
        int range = 2 * pool + LinuxConstants.PageSize;
        env.Mem.Mmap(address, (ulong)range, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[texture]", env.Engine);
        Assert.True(env.Engine.CopyToUser(address, new byte[range]));
        Assert.Null(guest.TryBorrowResidentInput(address, pool + 1, contiguous: true));
        using var scatter = guest.TryBorrowResidentInput(address, range);
        Assert.NotNull(scatter);
        Assert.Equal(range, scatter.Segments.Sum(s => s.Length));
        int fullOffset = 0;
        foreach (var segment in scatter.Segments)
        {
            if (segment.Length == pool) break;
            fullOffset += segment.Length;
        }
        Assert.True(fullOffset <= range - pool);
        using var exact = guest.TryBorrowResidentInput(address + (uint)fullOffset, pool, contiguous: true);
        Assert.NotNull(exact);
        Assert.Equal(pool, Assert.Single(exact.Segments).Length);
        // A supported one-page native span is unaffected by the upper bound.
        using var single = guest.TryBorrowResidentInput(address, LinuxConstants.PageSize, contiguous: true);
        Assert.NotNull(single);
        Assert.Single(single.Segments);
    }

    [Fact]
    public void ScatterInputSpansMultiplePoolAllocationsButNativeContiguousDoesNot()
    {
        using var env = new SyscallTestEnv();
        const ulong address = 0x100000;
        const int size = 5 * 1024 * 1024;
        env.Mem.Mmap(address, size, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[texture]", env.Engine);
        Assert.True(env.Engine.CopyToUser(address, new byte[size]));
        Assert.True(env.Mem.PageMapping.TryGetBinding(address, out var binding));
        var host = binding!.Value.HostPage;
        int pins = host.PinCount;
        var guest = new GuestMemory(env.Task);
        Assert.Null(guest.TryBorrowResidentInput(address, size, contiguous: true));
        Assert.Equal(pins, host.PinCount);
        using (var scatter = guest.TryBorrowResidentInput(address, size))
        {
            Assert.NotNull(scatter);
            Assert.True(scatter.Segments.Count > 1);
            Assert.Equal(size, scatter.Segments.Sum(s => s.Length));
            Assert.Equal(pins + 1, host.PinCount);
        }
        Assert.Equal(pins, host.PinCount);
    }
#endif
}
