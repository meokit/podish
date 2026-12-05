using Xunit;

using Fiberish.Native;
using Podish.Core.Graphics;

namespace Fiberish.Tests.Podish;

public sealed class GlesArgsTests
{
    [Fact]
    public void WidePointersAndTokensHaveDistinctSemantics()
    {
        var args = new GlesArgs([0x100000007UL, 7], wide: true);
        Assert.Equal(0x100000007UL, args.Pointer(0));
        Assert.Equal(0u, args.Token(0));
        Assert.Equal(7u, args.Token(1));
        Assert.Equal(7u, args[1]);

        var error = Assert.Throws<GuestTransferException>(() =>
        {
            var malformed = new GlesArgs([0x100000007UL], wide: true);
            _ = malformed[0];
        });
        Assert.Equal(Errno.EINVAL, error.Errno);
    }

    [Fact]
    public void NativeSignedWordsUseTheGuestWidth()
    {
        var narrow = new GlesArgs([uint.MaxValue, 0x80000000u], wide: false);
        Assert.Equal((nint)(-1), narrow.NativeInt(0));
        Assert.Equal((nint)int.MinValue, narrow.NativeInt(1));

        var wide = new GlesArgs([uint.MaxValue, ulong.MaxValue, 0x100000004UL], wide: true);
        Assert.Equal((nint)uint.MaxValue, wide.NativeInt(0));
        Assert.Equal((nint)(-1), wide.NativeInt(1));
        Assert.Equal(0x100000004L, (long)wide.NativeInt(2));
    }

    [Fact]
    public void TransferSizesAreCheckedBeforeNarrowing()
    {
        var valid = new GlesArgs([4], wide: true);
        Assert.Equal(4, valid.TransferLength(0));
        var oversized = Assert.Throws<GuestTransferException>(() =>
        {
            var args = new GlesArgs([0x100000004UL], wide: true);
            _ = args.TransferLength(0);
        });
        Assert.Equal(Errno.E2BIG, oversized.Errno);
        var negative = Assert.Throws<GuestTransferException>(() =>
        {
            var args = new GlesArgs([uint.MaxValue], wide: false);
            _ = args.TransferLength(0);
        });
        Assert.Equal(Errno.EINVAL, negative.Errno);
    }
}
