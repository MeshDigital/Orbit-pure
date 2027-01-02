using Avalonia;
using SLSKDONET.Services.Shell;
using Xunit;

namespace SLSKDONET.Tests.Services.Shell;

public class MiniPlayerPlacementTests
{
    private static readonly PixelSize Size = new(380, 140);
    private static readonly PixelRect Main = new(0, 0, 1920, 1040); // 40 px taskbar
    private static readonly PixelRect Left = new(-1920, 0, 1920, 1080);

    [Theory]
    [InlineData(100, 200, 100, 200)]     // fits: stays
    [InlineData(-900, 300, -900, 300)]   // on the monitor to the left
    [InlineData(500, 1000, 500, 900)]    // grew under the taskbar: moved up
    [InlineData(1800, 20, 1540, 20)]     // half off the right edge
    public void ASavedSpot_IsKept_OrMovedJustOntoItsScreen(int x, int y, int wantX, int wantY) =>
        Assert.Equal(new PixelPoint(wantX, wantY), MiniPlayerPlacement.Resolve(new PixelPoint(x, y), Size, new[] { Main, Left }, Main));

    [Fact]
    public void NoSpot_OrAMonitorThatIsGone_GivesTheMainScreensCorner()
    {
        var corner = new PixelPoint(1920 - 380 - 16, 1040 - 140 - 16);
        Assert.Equal(corner, MiniPlayerPlacement.Resolve(null, Size, new[] { Main }, Main));
        Assert.Equal(corner, MiniPlayerPlacement.Resolve(new PixelPoint(-900, 300), Size, new[] { Main }, Main));
    }
}
