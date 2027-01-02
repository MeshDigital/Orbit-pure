using SLSKDONET.ViewModels.Library;
using SLSKDONET.Views;
using Xunit;

namespace SLSKDONET.Tests.ViewModels.Library;

public class TrackListColumnLayoutTests
{
    private const double Full = TrackListColumnLayout.AlwaysShownWidth + TrackListColumnLayout.EnergyWidth + TrackListColumnLayout.FormatWidth
        + TrackListColumnLayout.ForensicsWidth + TrackListColumnLayout.DurationWidth + TrackListColumnLayout.RatingWidth
        + TrackListColumnLayout.PreparationWidth;

    [Fact]
    public void WideList_ShowsEverythingYouChose()
    {
        Assert.Equal(new TrackListColumns(true, true, true, true, true), TrackListColumnLayout.Fit(Full + 10, true, true, true));
        Assert.Equal(new TrackListColumns(true, false, true, false, true), TrackListColumnLayout.Fit(Full + 10, false, true, false));
    }

    [Fact]
    public void NarrowList_DropsTheLeastImportantColumnsFirst()
    {
        // Just too narrow for everything: Forensics goes first.
        Assert.Equal(new TrackListColumns(true, true, false, true, true), TrackListColumnLayout.Fit(Full - 1, true, true, true));

        // ~740 px (context panel open on a laptop screen): Forensics, Prep, Rating, Duration go;
        // Format and Energy stay. No information is clipped and every repair remains in the context menu.
        Assert.Equal(new TrackListColumns(true, true, false, false, false, Preparation: false), TrackListColumnLayout.Fit(740, true, true, true));

        // 600 px: every optional data column is gone, the artist still fits.
        Assert.Equal(new TrackListColumns(false, false, false, false, false, Preparation: false), TrackListColumnLayout.Fit(600, true, true, true));
    }

    [Fact]
    public void Preparation_UsesWideSpaceButFoldsBeforeRating()
    {
        var fitted = TrackListColumnLayout.Fit(Full - TrackListColumnLayout.ForensicsWidth - 1, true, true, true);

        Assert.False(fitted.Forensics);
        Assert.False(fitted.Preparation);
        Assert.True(fitted.Rating);
    }

    [Fact]
    public void VeryNarrowList_FoldsArtistUnderTitle()
    {
        // Just under the always-shown width: the artist folds under the title.
        var justUnder = TrackListColumnLayout.Fit(TrackListColumnLayout.AlwaysShownWidth - 1, true, true, true);
        Assert.False(justUnder.ArtistColumn);
        Assert.True(TrackListColumnLayout.Fit(TrackListColumnLayout.AlwaysShownWidth, true, true, true).ArtistColumn);

        // ~320 px — both side panels open on a 150%-scaled screen (the reported bug): only the
        // minimum layout is left and the artist moves under the title.
        var tiny = TrackListColumnLayout.Fit(320, true, true, true);
        Assert.Equal(new TrackListColumns(false, false, false, false, false, ArtistColumn: false, Preparation: false), tiny);
    }

    [Theory]
    [InlineData(320)]
    [InlineData(450)]
    [InlineData(600)]
    [InlineData(820)]
    [InlineData(1400)]
    public void Title_AlwaysKeepsItsMinimumWidth_WhenTheListCanHoldTheMinimumLayout(double width)
    {
        var c = TrackListColumnLayout.Fit(width, true, true, true);
        double fixedWidth = TrackListColumnLayout.ArtworkWidth + TrackListColumnLayout.BpmKeyWidth + TrackListColumnLayout.ScrollbarAllowance
            + (c.ArtistColumn ? TrackListColumnLayout.ArtistWidth : 0)
            + (c.Energy ? TrackListColumnLayout.EnergyWidth : 0) + (c.Format ? TrackListColumnLayout.FormatWidth : 0)
            + (c.Forensics ? TrackListColumnLayout.ForensicsWidth : 0) + (c.Duration ? TrackListColumnLayout.DurationWidth : 0)
            + (c.Rating ? TrackListColumnLayout.RatingWidth : 0)
            + (c.Preparation ? TrackListColumnLayout.PreparationWidth : 0);

        double titleWidth = width - fixedWidth;
        if (width >= TrackListColumnLayout.MinimumWidth)
            Assert.True(titleWidth >= TrackListColumnLayout.TitleMinWidth, $"Title got {titleWidth} px at {width} px");
        else
            Assert.False(c.ArtistColumn); // below the minimum everything optional is already gone
    }

    [Theory]
    [InlineData(700)]
    [InlineData(800)]
    [InlineData(1000)]
    [InlineData(1200)]
    [InlineData(1500)]
    public void MixLabel_FoldsTheArtistInsteadOfTakingAColumn(double width)
    {
        var without = TrackListColumnLayout.Fit(width, true, true, true, wantVocals: true);
        var with = TrackListColumnLayout.Fit(width, true, true, true, wantVocals: true, wantMixLabel: true);

        Assert.True(with.MixLabel);
        Assert.Equal(without with { ArtistColumn = with.ArtistColumn, MixLabel = true }, with);
    }

    [Fact]
    public void MixLabel_BecomesAnIcon_WhenEvenTheFoldedArtistLeavesNoRoom()
    {
        var c = TrackListColumnLayout.Fit(TrackListColumnLayout.MinimumWidth + 90, true, true, true, wantMixLabel: true);
        Assert.False(c.MixLabel);
        Assert.False(c.ArtistColumn);
    }

    [Fact]
    public void AColumnYouHid_FreesRoomForTheOthers()
    {
        // With Forensics switched off by you, the same width now fits Prep, Rating and Duration too.
        double width = TrackListColumnLayout.AlwaysShownWidth + TrackListColumnLayout.EnergyWidth + TrackListColumnLayout.FormatWidth
            + TrackListColumnLayout.DurationWidth + TrackListColumnLayout.RatingWidth + TrackListColumnLayout.PreparationWidth;
        Assert.Equal(new TrackListColumns(true, true, false, true, true), TrackListColumnLayout.Fit(width, true, false, true));
    }

    [Fact]
    public void UnknownWidth_ShowsWhatYouChose()
    {
        Assert.Equal(new TrackListColumns(true, true, true, true, true), TrackListColumnLayout.Fit(0, true, true, true));
    }

    [Fact]
    public void ContextPanel_KeepsItsSavedWidth_ButNeverTakesMoreThanAThirdOfTheWindow()
    {
        // The reported window: ~1413 logical px with a saved ~587 px panel → capped to 35%.
        Assert.Equal(1413 * MainViewModel.ContextPanelMaxWindowShare, MainViewModel.FitContextPanelWidth(587, 1413), 3);
        // A wide window gives the saved width back.
        Assert.Equal(587, MainViewModel.FitContextPanelWidth(587, 2560));
        // Never below the minimum, never above the absolute maximum, and unknown window = saved width.
        Assert.Equal(MainViewModel.MinContextPanelWidth, MainViewModel.FitContextPanelWidth(587, 600));
        Assert.Equal(MainViewModel.MaxContextPanelWidth, MainViewModel.FitContextPanelWidth(5000, 0));
        Assert.Equal(400, MainViewModel.FitContextPanelWidth(400, 0));
    }

    [Fact]
    public void SidePanels_NeverDragged_FollowTheWindow_SoTracksKeep55PercentOnALaptop()
    {
        double details = MainViewModel.FitContextPanelWidth(0, 1440);
        double page = 1440 - MainViewModel.MiniNavSidebarWidth - 4 - details;
        double playlists = SLSKDONET.ViewModels.LibraryViewModel.AutoNavPanelWidth(page);
        Assert.InRange(details, MainViewModel.MinContextPanelWidth, 310);
        Assert.Equal(SLSKDONET.ViewModels.LibraryViewModel.NavPanelMinExpandedWidth, playlists);
        Assert.True(page - 4 - playlists >= 0.55 * 1440);

        // A big window gives both panels their full width.
        Assert.Equal(MainViewModel.MaxAutoContextPanelWidth, MainViewModel.FitContextPanelWidth(0, 1920));
        Assert.Equal(SLSKDONET.ViewModels.LibraryViewModel.NavPanelAutoMaxWidth, SLSKDONET.ViewModels.LibraryViewModel.AutoNavPanelWidth(1844));
        // A width you dragged stays yours.
        Assert.Equal(450, MainViewModel.FitContextPanelWidth(450, 1440));
    }

    [Fact]
    public void Vocals_CountsTowardsTheWidth_SoTheLastColumnIsNotCutOff()
    {
        // A list just too narrow for it: the Library used to show Vocals 50 px past the edge.
        var laptop = TrackListColumnLayout.Fit(717, true, false, true, wantVocals: true);
        Assert.False(laptop.Vocals);
        Assert.True(laptop.Format && laptop.Energy);
        Assert.True(TrackListColumnLayout.Fit(717 + TrackListColumnLayout.VocalsWidth, true, false, false, wantVocals: true).Vocals);
        Assert.False(TrackListColumnLayout.Fit(2000, true, false, false).Vocals);
    }

    [Fact]
    public void PlaylistPanel_MaxWidth_IsAShareOfTheLibraryPage()
    {
        Assert.Equal(SLSKDONET.ViewModels.LibraryViewModel.NavPanelMinExpandedWidth, SLSKDONET.ViewModels.LibraryViewModel.FitNavPanelMaxWidth(700));
        Assert.Equal(1000 * SLSKDONET.ViewModels.LibraryViewModel.NavPanelMaxShare, SLSKDONET.ViewModels.LibraryViewModel.FitNavPanelMaxWidth(1000), 3);
        Assert.Equal(SLSKDONET.ViewModels.LibraryViewModel.NavPanelAbsoluteMaxWidth, SLSKDONET.ViewModels.LibraryViewModel.FitNavPanelMaxWidth(4000));
        Assert.Equal(SLSKDONET.ViewModels.LibraryViewModel.NavPanelAbsoluteMaxWidth, SLSKDONET.ViewModels.LibraryViewModel.FitNavPanelMaxWidth(0));
    }

    [Fact]
    public void LibraryAutoNavCollapse_CollapsesWhenNarrow_RestoresWhenWide_AndRespectsManualChoice()
    {
        // Wide initially -> narrow auto-collapses without marking user-expanded.
        var (c1, a1, u1) = SLSKDONET.ViewModels.LibraryViewModel.ResolveAutoNavCollapse(696, false, false, false);
        Assert.True(c1);
        Assert.True(a1);
        Assert.False(u1);

        // Restores once page passes hysteresis restore threshold (>= 770).
        var (c2, a2, _) = SLSKDONET.ViewModels.LibraryViewModel.ResolveAutoNavCollapse(816, c1, a1, u1);
        Assert.False(c2);
        Assert.False(a2);

        // User already manually collapsed at wide width -> stays collapsed even after widening.
        var (c3, a3, _) = SLSKDONET.ViewModels.LibraryViewModel.ResolveAutoNavCollapse(816, true, false, false);
        Assert.True(c3);
        Assert.False(a3);

        // User manually expanded while narrow -> stays expanded while narrow.
        var (c4, a4, u4) = SLSKDONET.ViewModels.LibraryViewModel.ResolveAutoNavCollapse(696, false, false, true);
        Assert.False(c4);
        Assert.False(a4);
        Assert.True(u4);
    }

    [Theory]
    [InlineData(447, true)]
    [InlineData(519, true)]
    [InlineData(520, false)]
    [InlineData(632, false)]
    [InlineData(0, false)]
    public void SelectionBar_CompactsOnlyBelowThreshold(double paneWidth, bool expectedCompact)
    {
        Assert.Equal(expectedCompact, SLSKDONET.ViewModels.LibraryViewModel.ShouldUseCompactSelectionBar(paneWidth));
    }
}
