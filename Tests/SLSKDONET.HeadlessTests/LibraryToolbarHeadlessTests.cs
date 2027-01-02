using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.ViewModels;
using SLSKDONET.Views.Avalonia;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>In Mix mode the Pending filter was cut off, and More filters pushed out entirely. At every width the
/// toolbar's controls stay whole, also with a filter on, and what is not in the row is in the More filters menu.</summary>
[Collection("HeadlessMainWindow")]
public sealed class LibraryToolbarHeadlessTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)] // Liked songs: its own chip beside the others
    public void NothingIsCutOff_AtAnyWidth(bool mix, bool liked) => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        var width = s.Window.Width;
        var sidebar = s.MainVm.IsGlobalSidebarOpen;
        var tracks = s.Provider.GetRequiredService<LibraryViewModel>().Tracks;
        try
        {
            s.MainVm.IsGlobalSidebarOpen = false;
            s.Navigation.NavigateTo("Library");
            Settle(s);
            var view = s.Window.GetVisualDescendants().OfType<TrackListView>().Single(v => v.IsEffectivelyVisible);
            var bar = view.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("toolbar"));
            tracks.IsMixModeEnabled = mix;
            tracks.IsGridReviewFilter = true; // shows Clear
            tracks.IsFilterLiked = liked;
            var cut = new List<string>();
            var layouts = new HashSet<string>();
            for (double w = liked ? 390 : 380; w <= 1300; w += 10)
            {
                view.Width = w; // the list itself: the window's own panels would skip widths
                Settle(s);
                Assert.Equal(w, tracks.ListWidth, 1);
                layouts.Add($"{tracks.ShowTierChips}{tracks.ShowStatusSegment}{tracks.ShowGridReviewChip}");
                Assert.Equal(tracks.ShowTierChips, !tracks.ShowTierFiltersInMenu);
                Assert.Equal(mix, tracks.ShowDoubleDropChip || tracks.ShowDoubleDropInMenu);
                Assert.Equal(tracks.ShowStatusSegment, !tracks.IsToolbarNarrow);

                var row = (Grid)bar.Child!;
                var middle = row.Children.OfType<StackPanel>().First();
                Assert.Contains(middle.Children.OfType<Button>(), b => b.IsVisible && (ToolTip.GetTip(b) as string) == "More filters");
                Assert.Contains(middle.Children.OfType<Button>(), b => b.IsVisible && (b.Content as string) == "Clear");
                foreach (var (part, frame) in middle.Children.Select(c => (c, (Visual)middle)).Concat(row.Children.Select(c => (c, (Visual)bar))))
                {
                    if (!part.IsVisible || part == middle) continue;
                    var right = part.TranslatePoint(new Point(part.Bounds.Width, 0), frame)!.Value.X;
                    if (right > frame.Bounds.Width + 0.5) cut.Add($"{w}: {ToolTip.GetTip(part) ?? part.GetType().Name} by {right - frame.Bounds.Width:0}");
                }
            }
            tracks.ClearFilters();
            Assert.False(tracks.IsGridReviewFilter);
            Assert.False(tracks.HasActiveFilters);
            Assert.True(cut.Count == 0, string.Join("\n", cut));
            Assert.True(layouts.Count >= 4, string.Join(", ", layouts)); // the sweep really passed the steps
        }
        finally
        {
            foreach (var view in s.Window.GetVisualDescendants().OfType<TrackListView>()) view.Width = double.NaN;
            tracks.IsGridReviewFilter = tracks.IsMixModeEnabled = tracks.IsFilterLiked = false;
            s.MainVm.IsGlobalSidebarOpen = sidebar;
            s.Window.Width = width;
            Settle(s);
            s.Reset();
        }
    });

    private static void Settle(HeadlessSession s)
    {
        for (int i = 0; i < 2; i++) { s.PumpUi(5); s.Window.UpdateLayout(); }
    }
}
