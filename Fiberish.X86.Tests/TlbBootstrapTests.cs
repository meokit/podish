using Fiberish.X86.Native;
using Fiberish.X86.Tests.Harness;
using Xunit;

namespace Fiberish.X86.Tests;

public sealed class TlbBootstrapTests
{
    [Fact]
    public void MmuCreationInstallsRustTlbApi()
    {
        var mmu = X86Native.MmuCreateEmpty();
        try
        {
            Assert.NotEqual(IntPtr.Zero, mmu);
            Assert.Equal(1, X86Native.TlbApiInstalled());
        }
        finally
        {
            if (mmu != IntPtr.Zero) X86Native.MmuRelease(mmu);
        }
    }

    [Fact]
    public void CpuCreationAndCloneInstallRustTlbApi()
    {
        using var cpu = new CpuSandbox(mapDefaults: false);
        Assert.Equal(1, X86Native.TlbApiInstalled());

        var clone = X86Native.Clone(cpu.State, shareMem: 1);
        try
        {
            Assert.NotEqual(IntPtr.Zero, clone);
            Assert.Equal(1, X86Native.TlbApiInstalled());
        }
        finally
        {
            if (clone != IntPtr.Zero) Assert.Equal(1, X86Native.Destroy(clone));
        }
    }
}
