using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.Models;
using SLSKDONET.ViewModels;
using SLSKDONET.Views.Avalonia;
using SLSKDONET.Views.Avalonia.Controls;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>At 1100 × 700 things were cut off, covered or off-centre.</summary>
[Collection("HeadlessMainWindow")]
public sealed class SmallWindowHeadlessTests
{
    [Fact]
    public void AutoMix_ShowsTheSaveButtonAndBothTracks() => InSmallWindow(s =>
    {
        var designer = new TransitionDesigner { DataContext = s.Provider.GetRequiredService<MixTransitionViewModel>() };
        var host = new Window { Width = 708, Height = 490, Content = designer }; // the room it has beside the set list
        host.Show();
        try
        {
            Settle(s, host);
            var save = designer.GetVisualDescendants().OfType<Button>().Single(b => (b.Content as string) == "Save transition");
            Assert.InRange(In(save, designer).Right, 1, designer.Bounds.Width);

            var decks = designer.FindControl<ScrollViewer>("Decks")!;
            var waves = designer.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("deck-wave")).ToList();
            Assert.Equal(2, waves.Count);
            Assert.All(waves, w => Assert.InRange(In(w, decks).Bottom, 1, decks.Bounds.Height));
        }
        finally { host.Close(); }
    });

    [Fact]
    public void LibraryDialogs_AreInTheMiddleOfTheWindow_OverAllOfIt() => InSmallWindow(s =>
    {
        s.Navigation.NavigateTo("Library");
        Settle(s, s.Window);
        var library = s.Provider.GetRequiredService<LibraryViewModel>();
        library.OpenSourcesCommand.Execute(null);
        try
        {
            Settle(s, s.Window);
            var dialog = In(s.Window.GetVisualDescendants().OfType<LibrarySourcesView>().Single(), s.Window);
            Assert.Equal(s.Window.Bounds.Width / 2, dialog.Center.X, 1.0);
            var scrim = s.Window.GetVisualDescendants().OfType<LibraryOverlays>().Single();
            Assert.Equal(s.Window.Bounds.Width, scrim.Bounds.Width, 1.0);
        }
        finally { library.OpenSourcesCommand.Execute("Close"); }
    });

    [Fact]
    public void SelectedTracksBar_IsUnderTheList_NotOverIt() => InSmallWindow(s =>
    {
        s.Navigation.NavigateTo("Library");
        Settle(s, s.Window);
        var library = s.Provider.GetRequiredService<LibraryViewModel>();
        var row = new PlaylistTrackViewModel(new PlaylistTrack { Id = Guid.NewGuid(), Artist = "A", Title = "T", TrackUniqueHash = "small-window" });
        library.Tracks.SelectedTracks.Add(row);
        try
        {
            s.Window.UpdateLayout();
            var page = s.Window.GetVisualDescendants().OfType<LibraryPage>().Single();
            var list = In(page.GetVisualDescendants().OfType<TrackListView>().Single(v => v.IsEffectivelyVisible), page);
            var clear = page.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && (ToolTip.GetTip(b) as string) == "Clear selection (Esc)");
            Assert.True(In(clear, page).Top >= list.Bottom, $"{In(clear, page)} under {list}");
        }
        finally { library.Tracks.SelectedTracks.Remove(row); }
    });

    [Fact]
    public void Home_SaysWhenSoulseekIsOffline() => InSmallWindow(s =>
    {
        var home = s.Provider.GetRequiredService<HomeViewModel>();
        Assert.False(home.IsSoulseekConnected);
        Assert.NotEqual("All good", home.EngineStatusText);
        Assert.False(home.IsAllGood);
    });

    private static Rect In(Visual part, Visual frame) => new(part.TranslatePoint(default, frame)!.Value, part.Bounds.Size);

    private static void Settle(HeadlessSession s, Window window)
    {
        for (int i = 0; i < 3; i++) { s.PumpUi(10); window.UpdateLayout(); }
    }

    private static void InSmallWindow(Action<HeadlessSession> test) => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        var (w, h) = (s.Window.Width, s.Window.Height);
        (s.Window.Width, s.Window.Height) = (1100, 700);
        try { test(s); }
        finally
        {
            (s.Window.Width, s.Window.Height) = (w, h);
            s.PumpUi(10);
            s.Reset();
        }
    });
}
