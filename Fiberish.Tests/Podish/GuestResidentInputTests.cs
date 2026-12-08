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
