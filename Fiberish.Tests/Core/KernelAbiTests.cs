#if FIBER_AARCH64_SMP
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fiberish.Cpu.Native;
using Fiberish.Core;
using Xunit;

namespace Fiberish.Tests.Core;

public sealed class KernelAbiTests
{
    [Fact]
    public void FutexRecordsHaveTheExpectedLayout()
    {
        Assert.Equal(24, Unsafe.SizeOf<NativeFutex.Key>());
        Assert.Equal(64, Unsafe.SizeOf<NativeFutex.Request>());
        Assert.Equal(24, Unsafe.SizeOf<NativeFutex.Batch>());
        Assert.Equal(16, Unsafe.SizeOf<NativeFutex.Completion>());
    }

    [Fact]
    public void BorrowedRoundsHaveTheExpectedLayout()
    {
        Assert.Equal(AArch64Native.KernelRound.AbiSize, Unsafe.SizeOf<AArch64Native.KernelRound>());
        Assert.Equal(AArch64Native.BrowserKernel.AbiSize, Unsafe.SizeOf<AArch64Native.BrowserKernel>());
        Assert.Equal(72, Marshal.OffsetOf<AArch64Native.KernelRound>("Resumed").ToInt32());
        Assert.Equal(32, Marshal.OffsetOf<AArch64Native.BrowserKernel>("LastPc").ToInt32());
        Assert.Equal(200, Marshal.OffsetOf<AArch64Native.BrowserKernel>("DeferredNr").ToInt32());
        Assert.Equal(208, Marshal.OffsetOf<AArch64Native.BrowserKernel>("ProfileCounts").ToInt32());
    }
}
#endif
