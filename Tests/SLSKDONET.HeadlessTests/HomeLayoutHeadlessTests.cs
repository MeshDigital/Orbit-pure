using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.Events;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.ViewModels;
using SLSKDONET.Views.Avalonia;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>Home's genre galaxy has the whole width for its planets' orbits, on screen without scrolling.</summary>
[Collection("HeadlessMainWindow")]
public sealed class HomeLayoutHeadlessTests
{
    [Theory]
    [InlineData(1440)]
    [InlineData(900)]
    public void Discover_FillsTheWidth_AndTheGalaxyIsWidescreen_OnScreen(double width) => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        var (w, h) = (s.Window.Width, s.Window.Height);
        (s.Window.Width, s.Window.Height) = (width, 900);
        try
        {
            s.Navigation.NavigateTo("Home");
            for (int i = 0; i < 3; i++) { s.PumpUi(10); s.Window.UpdateLayout(); }
            var page = s.Window.GetVisualDescendants().OfType<HomePage>().Single(p => p.IsEffectivelyVisible);
            Rect In(string name)
            {
                var c = page.FindControl<Control>(name)!;
                return new Rect(c.TranslatePoint(default, page)!.Value, c.Bounds.Size);
            }
            var (discover, actions, galaxy) = (In("DiscoverPanel"), In("SuggestedCard"), In("GenreCard"));
            Assert.Equal(In("DiscoverRow").Width, galaxy.Width, 1.0);
            Assert.True(galaxy.Width > galaxy.Height * 2.5, $"{galaxy}");
            Assert.True(galaxy.Y >= discover.Bottom, $"{galaxy} under {discover}");
            Assert.False(discover.Intersects(actions) || galaxy.Intersects(actions), $"{discover} {galaxy} {actions}");
            Assert.Equal(galaxy.Width, discover.Width, 1.0); // nothing beside the music, and no empty strip
            Assert.Equal(discover.Right, In("Shelf").Right, 1.0);
            Assert.True(actions.Y >= galaxy.Bottom, $"{actions} under {galaxy}");
            var status = In("StatusCard");
            Assert.True(status.X >= actions.Right && status.Y == actions.Y, $"{status} beside {actions}");
            // A narrow window also docks the side panel below the page: there Discover comes first and the galaxy scrolls.
            Assert.True((width < 1000 || galaxy.Bottom <= page.Bounds.Height) && galaxy.Right <= page.Bounds.Width, $"{galaxy} in {page.Bounds.Size}");
        }
        finally
        {
            (s.Window.Width, s.Window.Height) = (w, h);
            s.PumpUi(10);
            s.Reset();
        }
    });

    /// <summary>Every tab opens its own list, and a card on a track tab plays that list from there.</summary>
    [Fact]
    public void Tabs_SwitchTheShelf_AndACardPlaysFromThere() => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        s.Navigation.NavigateTo("Home");
        s.PumpUi(10);
        var page = s.Window.GetVisualDescendants().OfType<HomePage>().Single(p => p.IsEffectivelyVisible);
        var home = (HomeViewModel)page.DataContext!;
        PlayAlbumRequestEvent? played = null;
        using var _ = s.Provider.GetRequiredService<IEventBus>().GetEvent<PlayAlbumRequestEvent>().Subscribe(e => played = e);
        try
        {
            foreach (var (tab, list) in new[] { ("Liked", home.LikedPicks), ("Surprise", home.SurprisePicks), ("Downloaded", home.RecentDownloads) })
            {
                home.SelectDiscoverTabCommand.Execute(tab);
                s.PumpUi(10);
                Assert.Same(list, home.ShelfTracks);
                Assert.Single(page.GetVisualDescendants().OfType<ToggleButton>(), t => t.Classes.Contains("chip") && t.IsChecked == true);
            }
            // Files that do not exist: the player reports them instead of playing.
            home.RecentDownloads.Clear();
            foreach (var title in new[] { "One", "Two" })
                home.RecentDownloads.Add(new DiscoverTrackCardViewModel(new PlaylistTrack { Id = Guid.NewGuid(), Artist = "A", Title = title, TrackUniqueHash = title }));
            s.PumpUi(10);
            s.Window.UpdateLayout();
            var card = page.GetVisualDescendants().OfType<Button>().Last(b => b.Classes.Contains("shelf-card") && b.IsEffectivelyVisible);
            Assert.True(card.Command!.CanExecute(card.CommandParameter));
            card.Command.Execute(card.CommandParameter);
            Assert.Equal(home.RecentDownloads[1].Model.Id, played?.StartTrackId);
            Assert.Equal(2, played!.Tracks.Count());
        }
        finally
        {
            home.RecentDownloads.Clear();
            home.SelectDiscoverTabCommand.Execute("RecentlyAdded");
            s.Reset();
        }
    });
}
