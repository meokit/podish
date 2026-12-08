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
