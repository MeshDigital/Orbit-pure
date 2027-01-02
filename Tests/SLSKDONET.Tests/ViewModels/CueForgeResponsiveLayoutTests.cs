using System.Linq;
using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

public class CueForgeResponsiveLayoutTests
{
    [Theory]
    [InlineData(2000, 200)] // plenty: as wide as a title needs
    [InlineData(300, 138)]
    [InlineData(0, 104)]
    public void TheSideButtons_ShareTheRoomBesideTheMiddle(double room, double width) =>
        Assert.Equal(width, CueForgeResponsiveLayout.StageSideWidth(room));

    [Fact]
    public void EveryCueColour_HasAName() =>
        Assert.Equal(new[] { "Red", "Orange", "Yellow", "Green", "Teal", "Blue", "Purple", "Pink" },
            CueEditorSession.CueColorSwatches.Select(SLSKDONET.Services.Rekordbox.RekordboxCueColors.NameOf));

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
    [InlineData(870, 270)]   // 1920x1080: about a third, the waveform gets the rest (UI uplift U5)
    [InlineData(1400, 400)]  // 4K-ish: capped
    [InlineData(420, 184)]   // laptop: all pads and the loop row (DockHeight still shrinks it if it must)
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

    [Fact]
    public void TabbedDock_GetsRoomForItsTabStrip() =>
        Assert.Equal(184 + CueForgeResponsiveLayout.TabStripHeight, CueForgeResponsiveLayout.AutoDockHeight(420, tabs: true));

    [Theory]
    [InlineData(859, false)]  // the compact toolbar takes over
    [InlineData(860, true)]
    [InlineData(1115, true)]  // 1440 px window with the track list open
    [InlineData(1200, false)]
    public void TightToolbar_OnlyBetweenCompactAndRoomy(double width, bool expected) =>
        Assert.Equal(expected, CueForgeResponsiveLayout.UseTightToolbar(width));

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

    [Theory]
    [InlineData(1364, 760, 216)] // the waveform gets everything the tools don't need
    [InlineData(1364, 1000, 216)]
    [InlineData(856, 480, 240)]
    [InlineData(856, 320, 200)]  // a short window: the waveform keeps its minimum
    public void TheWorkbench_TakesOnlyWhatItsRowsNeed(double width, double room, double height) =>
        Assert.Equal(height, CueForgeResponsiveLayout.DockHeight(room, CueForgeResponsiveLayout.AutoWorkbenchHeight(width)));
}
