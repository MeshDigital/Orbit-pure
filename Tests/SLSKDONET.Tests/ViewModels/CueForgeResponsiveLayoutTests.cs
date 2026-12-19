using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

public class CueForgeResponsiveLayoutTests
{
    [Theory]
    [InlineData(1400, false)]
    [InlineData(1000, false)]
    [InlineData(999, true)]
    [InlineData(640, true)]
    public void PanelMode_UsesTabsOnlyBelowCenterWidthThreshold(double width, bool expected)
    {
        Assert.Equal(expected, CueForgeResponsiveLayout.UseTabs(width));
    }

    [Fact]
    public void RoomyWindow_GetsTheDockHeightYouChose()
    {
        Assert.Equal(272, CueForgeResponsiveLayout.DockHeight(roomForWaveformAndDock: 800, preferred: 272));
        Assert.Equal(400, CueForgeResponsiveLayout.DockHeight(roomForWaveformAndDock: 800, preferred: 400));
    }

    [Fact]
    public void ShortWindow_ShrinksTheDockSoTheWaveformKeepsItsMinimum()
    {
        // 1366x768 leaves roughly 360 px for waveform + dock: the dock gives way, the waveform keeps 120.
        Assert.Equal(360 - CueForgeResponsiveLayout.MinWaveformHeight,
            CueForgeResponsiveLayout.DockHeight(roomForWaveformAndDock: 360, preferred: 272));
    }

    [Theory]
    [InlineData(870, 348)]   // 1920x1080: the cue list and side panel get room
    [InlineData(1400, 400)]  // 4K-ish: capped, the waveform keeps the rest
    [InlineData(420, 240)]   // laptop: at least 240 (DockHeight still shrinks it if it must)
    public void UntouchedDock_SizesItselfToTheWindow(double room, double expected)
    {
        Assert.Equal(expected, CueForgeResponsiveLayout.AutoDockHeight(room));
    }

    [Theory]
    [InlineData(250)]
    [InlineData(100)]
    [InlineData(0)]
    public void VeryShortWindow_NeverHidesTheDock(double room)
    {
        // It used to close below 700 px, taking the pads and cue list out of sight on a laptop.
        Assert.Equal(CueForgeResponsiveLayout.MinDockHeight, CueForgeResponsiveLayout.DockHeight(room, preferred: 272));
    }

    [Theory]
    [InlineData(636, true)]
    [InlineData(816, true)]
    [InlineData(859, true)]
    [InlineData(860, false)]
    [InlineData(936, false)]
    [InlineData(0, false)]
    public void CompactToolbar_UsesOverflowMenuOnlyBelowThreshold(double width, bool expected)
    {
        Assert.Equal(expected, CueForgeResponsiveLayout.UseCompactToolbar(width));
    }
}
