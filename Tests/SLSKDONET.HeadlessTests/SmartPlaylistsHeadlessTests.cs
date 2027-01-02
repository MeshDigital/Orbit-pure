using System;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.Data;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.ViewModels;
using SLSKDONET.ViewModels.Library;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>Smart playlists and crates opened once when they were made and were then nowhere to be found.</summary>
[Collection("HeadlessMainWindow")]
public sealed class SmartPlaylistsHeadlessTests
{
    [Fact]
    public void ASmartPlaylist_StaysInTheSidebar_Opens_AndGivesWayToOtherViews() => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        var library = s.Provider.GetRequiredService<LibraryViewModel>();
        var db = s.Provider.GetRequiredService<DatabaseService>();
        var tag = "smart-" + Guid.NewGuid().ToString("N")[..8];
        var id = Guid.NewGuid();
        using (var context = new AppDbContext())
        {
            foreach (var (name, bpm) in new[] { ("slow", 90.0), ("fast", 291.0), ("faster", 292.0) })
                context.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = $"{tag}-{name}", Artist = tag, Title = name, BPM = bpm, FilePath = $"/{tag}-{name}.flac" });
            context.SaveChanges();
        }
        try
        {
            s.Navigation.NavigateTo("Library");
            s.PumpUi(10);
            s.WaitFor(db.SaveSmartPlaylistAsync(id, tag, JsonSerializer.Serialize(new SmartPlaylistCriteria { MinBPM = 290 })));
            s.WaitFor(library.LoadProjectsAsync()); // as after a restart

            Assert.DoesNotContain(library.Projects.AllProjects, p => p.Id == id); // not an empty playlist as well
            var history = s.Provider.GetRequiredService<ILibraryService>().GetHistoricalJobsAsync();
            s.WaitFor(history);
            Assert.DoesNotContain(history.Result, p => p.Id == id); // nor something that was imported
            var list = library.SmartPlaylists.SmartPlaylists.Single(l => l.Id == id);
            s.PumpUi(10); s.Window.UpdateLayout();
            var button = s.Window.GetVisualDescendants().OfType<Button>().Single(b => b.DataContext == list && b.IsEffectivelyVisible);
            button.Command!.Execute(null);
            WaitUntil(s, () => library.Tracks.SmartList?.Id == id);
            Assert.Equal((tag, 2, true, false), (library.HeaderTitle, library.HeaderTotalTracks, list.IsSelected, library.IsAllTracksView));
            Assert.Equal(new[] { "fast", "faster" }, Titles(s, library));

            // Playing it plays these tracks, and clearing the filters doesn't turn it into all tracks.
            library.Tracks.SearchText = "faster";
            library.Tracks.ClearFilters();
            Assert.Equal(new[] { "fast", "faster" }, Titles(s, library));

            // Changing the rules keeps the one list.
            s.WaitFor(db.SaveSmartPlaylistAsync(id, tag + " 2", JsonSerializer.Serialize(new SmartPlaylistCriteria { MinBPM = 292 })));
            s.WaitFor(library.SmartPlaylists.InitializeSmartPlaylists());
            list = library.SmartPlaylists.SmartPlaylists.Single(l => l.Id == id);
            Assert.True(list.IsSelected); // still the open one
            s.WaitFor(library.ShowSmartListAsync(list));
            Assert.Equal(tag + " 2", library.HeaderTitle);
            Assert.Equal(new[] { "faster" }, Titles(s, library));

            // The side panel names the list on screen, also from one smart list to the next.
            var named = "";
            void Follow(object? _, System.ComponentModel.PropertyChangedEventArgs e) { if (e.PropertyName == nameof(library.LibraryIntelligencePlaylistTitle)) named = library.LibraryIntelligencePlaylistTitle; }
            library.PropertyChanged += Follow;
            s.WaitFor(library.ShowSmartListAsync(library.SmartPlaylists.SmartPlaylists[0]));
            library.PropertyChanged -= Follow;
            Assert.Equal("Most played", named);

            library.ShowAllTracksCommand.Execute(null);
            s.PumpUi(10);
            Assert.True(library.IsAllTracksView);
            Assert.False(list.IsSelected);
            Assert.Contains("slow", Titles(s, library));

            s.WaitFor(library.ShowSmartListAsync(list));
            library.ShowLikedTracks();
            s.PumpUi(10);
            Assert.True(library.IsLikedView);
            Assert.Null(library.Tracks.SmartList);
        }
        finally
        {
            library.ShowAllTracks();
            s.WaitFor(db.DeletePlaylistJobAsync(id));
            using (var context = new AppDbContext())
            {
                context.LibraryEntries.RemoveRange(context.LibraryEntries.Where(e => e.Artist == tag));
                context.SaveChanges();
            }
            s.WaitFor(library.LoadProjectsAsync());
            s.Reset();
        }
    });

    /// <summary>The player counts a track of the queue once it was heard, not one Cue Forge is auditioning.</summary>
    [Fact]
    public void ThePlayer_CountsWhatYouHear() => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        var player = s.Provider.GetRequiredService<PlayerViewModel>();
        var hash = "heard-" + Guid.NewGuid().ToString("N")[..8];
        using (var context = new AppDbContext())
        {
            context.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = hash, Artist = "A", Title = hash, FilePath = $"/{hash}.flac" });
            context.SaveChanges();
        }
        var track = new PlaylistTrackViewModel(new PlaylistTrack { TrackUniqueHash = hash, Artist = "A", Title = hash, ResolvedFilePath = $"/{hash}.flac" });
        var (wasTrack, wasPlaying) = (player.CurrentTrack, player.IsPlaying);
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var tick = typeof(PlayerViewModel).GetMethod("OnPlaybackTimeForPlayCount", hidden)!;
        var path = typeof(PlayerViewModel).GetField("_currentFilePath", hidden)!;
        var wasPath = path.GetValue(player);
        void Listen(int seconds) { for (long ms = 0; ms <= seconds * 1000; ms += 250) tick.Invoke(player, new object[] { ms }); }
        try
        {
            player.CurrentTrack = track;
            player.IsPlaying = true;
            path.SetValue(player, "/another-file.flac");
            Listen(40);
            s.PumpUi(10);
            Assert.Equal(0, track.PlayCount);

            path.SetValue(player, $"/{hash}.flac");
            Listen(40);
            WaitUntil(s, () => track.PlayCount == 1);
            Assert.NotEqual("—", track.LastPlayedDisplay);
            using var context = new AppDbContext();
            Assert.Equal(1, context.LibraryEntries.Single(e => e.UniqueHash == hash).PlayCount);
        }
        finally
        {
            path.SetValue(player, wasPath);
            (player.CurrentTrack, player.IsPlaying) = (wasTrack, wasPlaying);
            using (var context = new AppDbContext())
            {
                context.LibraryEntries.RemoveRange(context.LibraryEntries.Where(e => e.UniqueHash == hash));
                context.SaveChanges();
            }
            s.Reset();
        }
    });

    private static string[] Titles(HeadlessSession s, LibraryViewModel library)
    {
        var read = library.Tracks.GetCurrentViewTracksAsync(playableOnly: true);
        s.WaitFor(read);
        return read.Result.Select(t => t.Title).OrderBy(t => t, StringComparer.Ordinal).ToArray();
    }

    private static void WaitUntil(HeadlessSession s, Func<bool> done)
    {
        for (int i = 0; i < 200 && !done(); i++) { s.PumpUi(2); System.Threading.Thread.Sleep(10); }
        Assert.True(done());
    }
}
