using Podish.Display;
using Xunit;

namespace Fiberish.Tests.Podish;

public class DisplayFitTests
{
    [Theory]
    [InlineData(960, 540, 1920, 1200, 0, 60, 1920, 1080)]
    [InlineData(540, 960, 1920, 1080, 656, 0, 608, 1080)]
    [InlineData(960, 540, 540, 960, 0, 328, 540, 304)]
    [InlineData(960, 540, 960, 540, 0, 0, 960, 540)]
    public void FullscreenFitPreservesGuestAspectAndCenters(
        int width, int height, int hostWidth, int hostHeight,
        int x, int y, int fittedWidth, int fittedHeight)
    {
        var bounds = new DisplaySize(width, height).FitInside(new DisplaySize(hostWidth, hostHeight));
        Assert.Equal(new DisplayRect(x, y, fittedWidth, fittedHeight), bounds);
    }
}
