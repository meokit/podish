#if FIBER_AARCH64_SMP
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fiberish.Cpu.Native;
using Xunit;

namespace Fiberish.Tests.Core;

public sealed class KernelAbiTests
{
    [Fact]
    public void BorrowedRoundsHaveTheExpectedLayout()
    {
        Assert.Equal(AArch64Native.KernelRound.AbiSize, Unsafe.SizeOf<AArch64Native.KernelRound>());
        Assert.Equal(AArch64Native.BrowserKernel.AbiSize, Unsafe.SizeOf<AArch64Native.BrowserKernel>());
        Assert.Equal(72, Marshal.OffsetOf<AArch64Native.KernelRound>("Resumed").ToInt32());
        Assert.Equal(32, Marshal.OffsetOf<AArch64Native.BrowserKernel>("LastPc").ToInt32());
    }
}
#endif
