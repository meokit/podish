using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.Tests.Syscalls;
using Podish.Core.Graphics;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class NativeGlesResidentLeaseTests
{
#if !FIBER_AARCH64_SMP && !FIBER_I386_SMP
    [Theory]
#if FIBER_GUEST_I386
    [InlineData(GuestArchitecture.I386)]
#endif
#if FIBER_GUEST_AARCH64
    [InlineData(GuestArchitecture.AArch64)]
#endif
    public void SynchronousInputRunReleasesAndOversizeOutputDoesNotFault(GuestArchitecture architecture)
    {
        using var env = new SyscallTestEnv(architecture: architecture);
        const ulong address = 0x1000000;
        int length = BackingPagePool.PooledSegmentBytes + LinuxConstants.PageSize;
        env.Mem.Mmap(address, (ulong)length, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[native-gles]", env.Engine);
        var guest = new GuestMemory(env.Task);
        Assert.Null(guest.TryPinContiguousResidentOutput(address, length));
        Assert.False(env.Mem.PageMapping.TryGetBinding(address, out _));
        Assert.Null(guest.TryPinContiguousResidentInput(address, length));
        var bytes = new byte[LinuxConstants.PageSize];
        Array.Fill(bytes, (byte)0x5a);
        Assert.True(env.Engine.CopyToUser(address, bytes));
        Assert.True(env.Mem.PageMapping.TryGetBinding(address, out var binding));
        var host = binding!.Value.HostPage;
        using (var lease = guest.TryPinContiguousResidentInput(address, bytes.Length))
        {
            Assert.NotNull(lease);
            Assert.Single(lease.Segments);
            Assert.True(host.PinCount > 0);
            Assert.Null(guest.TryPinContiguousResidentInput(address, bytes.Length));
        }
        Assert.Equal(0, host.PinCount);
        using (var next = guest.TryPinContiguousResidentInput(address, bytes.Length))
            Assert.NotNull(next);

        // Synchronous GL output retains a writable run only for the call.
        // Existing untouched bytes stay in the same guest page.
        var replacement = new byte[bytes.Length - 2];
        Array.Fill(replacement, (byte)0x3c);
        using (var output = guest.TryPinContiguousResidentOutput(address + 1, replacement.Length))
        {
            Assert.NotNull(output);
            var segment = Assert.Single(output.Segments);
            Assert.Equal(replacement.Length, segment.Length);
            Marshal.Copy(replacement, 0, segment.Pointer, segment.Length);
        }
        Assert.Equal(0, host.PinCount);
        Assert.Equal((byte)0x5a, guest.Input(address, 1)![0]);
        Assert.Equal(replacement, guest.Input(address + 1, replacement.Length));
        Assert.Equal((byte)0x5a, guest.Input(address + (uint)bytes.Length - 1, 1)![0]);
    }

    [Theory]
#if FIBER_GUEST_I386
    [InlineData(GuestArchitecture.I386)]
#endif
#if FIBER_GUEST_AARCH64
    [InlineData(GuestArchitecture.AArch64)]
#endif
    public void FragmentedInputFallsBackWhileScatterStillAcceptsIt(GuestArchitecture architecture)
    {
        using var env = new SyscallTestEnv(architecture: architecture);
        const ulong address = 0x2000000;
        const int page = LinuxConstants.PageSize;
        env.Mem.Mmap(address, 3 * page, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[fragmented]", env.Engine);
        var bytes = new byte[page];
        Assert.True(env.Engine.CopyToUser(address, bytes));
        Assert.True(env.Engine.CopyToUser(address + 2 * page, bytes));
        Assert.True(env.Engine.CopyToUser(address + page, bytes));
        Assert.True(env.Mem.PageMapping.TryGetBinding(address, out var first));
        var host = first!.Value.HostPage;
        var guest = new GuestMemory(env.Task);
        Assert.Null(guest.TryPinContiguousResidentInput(address, 2 * page));
        Assert.Equal(0, host.PinCount);
        using var scatter = guest.TryPinResidentInput(address, 2 * page);
        Assert.NotNull(scatter);
        Assert.Equal(2, scatter.Segments.Count);
    }
#endif
}
