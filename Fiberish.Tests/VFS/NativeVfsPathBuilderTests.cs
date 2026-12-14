#if FIBER_NATIVE_KERNEL
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public class NativeVfsPathBuilderTests
{
    [Fact]
    public void PreservesRawNamesAndCrossesMounts()
    {
        using var builder = new NativeVfsPathBuilder();
        builder.Push([0xff]);
        builder.Push("parent"u8);
        Assert.Equal(new byte[] { (byte)'/', (byte)'p', (byte)'a', (byte)'r', (byte)'e', (byte)'n', (byte)'t', (byte)'/', 0xff }, builder.Finish());
        Assert.Equal(1, NativeVfsPathBuilder.Step(false, true, false, true, true, true, false, false, false));
        Assert.Equal(0, NativeVfsPathBuilder.Step(true, true, false, true, false, false, true, false, false));
    }
}
#endif
