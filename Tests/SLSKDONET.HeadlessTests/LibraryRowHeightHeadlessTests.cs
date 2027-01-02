using System;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.ViewModels;
using SLSKDONET.Views.Avalonia;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>#871: rows with a transition badge were taller than the others. Every Library row has one height, with
/// and without Mix mode, also focused; the badge stays inside its row and names its transition.</summary>
[Collection("HeadlessMainWindow")]
public sealed class LibraryRowHeightHeadlessTests
{
    [Theory]
    [InlineData(1440)]
    [InlineData(1000)]
    public void EveryRowHasOneHeight_AndTheBadgeStaysInsideIt(double width) => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        var (oldWidth, oldHeight) = (s.Window.Width, s.Window.Height);
        (s.Window.Width, s.Window.Height) = (width, 900);
        var service = s.Provider.GetRequiredService<ILibraryService>();
        var library = s.Provider.GetRequiredService<LibraryViewModel>();
        var created = service.CreateEmptyPlaylistAsync("Rows " + Guid.NewGuid().ToString("N")[..6]);
        s.WaitFor(created);
        var id = created.Result.Id;
        try
        {
            s.WaitFor(service.SavePlaylistTracksAsync(Enumerable.Range(1, 5).Select(i => new PlaylistTrack
            {
                Id = Guid.NewGuid(), PlaylistId = id, TrackNumber = i, SortOrder = i, TrackUniqueHash = $"rows-{width}-{i}",
                Artist = "Artist " + i, Title = "A fairly long track title, number " + i, BPM = 174, MusicalKey = "8A",
                Status = TrackStatus.Downloaded, ResolvedFilePath = $@"C:\none\rows-{i}.flac",
            }).ToList()));
            s.Navigation.NavigateTo("Library");
            WaitUntil(s, () => library.Projects.AllProjects.Any(p => p.Id == id));
            library.Projects.SelectedProject = library.Projects.AllProjects.First(p => p.Id == id);
            WaitUntil(s, () => Rows(s).Length == 5 && Badges(s).Length == 0);
            AssertOneHeight(s);

            // As when these tracks play from the Library with Mix mode off: icon only, the tooltip says the rest.
            var first = (PlaylistTrackViewModel)Rows(s)[0].DataContext!;
            first.TransitionPresetLabel = "Auto · echo-out · tempo jump";
            first.ShowMixTransitionBadge = true;
            Settle(s);
            var icon = Assert.Single(Badges(s));
            Assert.InRange(icon.Bounds.Width, 24, 32);
            Assert.StartsWith("Auto · echo-out · tempo jump", (string)ToolTip.GetTip(icon)!);
            AssertOneHeight(s);
            Assert.Equal(0, icon.Opacity); // a row action: only there while you point at the row or tab to it
            s.MainVm.Toasts.Clear(); // a message from an earlier test lies over the list and takes the pointer
            Settle(s);
            var row0 = Rows(s)[0];
            s.Window.MouseMove(row0.TranslatePoint(new Point(row0.Bounds.Width / 2, 20), s.Window)!.Value);
            Settle(s);
            Assert.Equal(1, icon.Opacity);
            s.Window.MouseMove(new Point(2, 2));
            Settle(s);
            Assert.Equal(0, icon.Opacity);
            icon.Focus(Avalonia.Input.NavigationMethod.Tab);
            Settle(s);
            Assert.Equal(1, icon.Opacity);
            Assert.True(icon.Command!.CanExecute(icon.DataContext));

            library.Tracks.IsMixModeEnabled = true;
            WaitUntil(s, () => Rows(s).Length == 5 && Badges(s).Length == 4);
            ((PlaylistTrackViewModel)Rows(s)[0].DataContext!).TransitionPresetLabel = "Auto · echo-out · tempo jump";
            foreach (var row in Rows(s)) row.Classes.Set("focused", ReferenceEquals(row, Rows(s)[1]));
            Settle(s);
            AssertOneHeight(s);
            foreach (var badge in Badges(s))
            {
                Assert.True(badge.Command!.CanExecute(badge.DataContext));
                Assert.Equal(1, badge.Opacity); // Mix mode shows them all
                var row = badge.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("track-row"));
                var top = badge.TranslatePoint(default, row)!.Value;
                Assert.True(top.Y >= 0 && top.Y + badge.Bounds.Height <= row.Bounds.Height, $"badge at {top}, {badge.Bounds.Size}");
                if (!library.Tracks.ShowMixLabel) continue;
                var title = row.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text?.StartsWith("A fairly") == true);
                Assert.True(title.TranslatePoint(new Point(title.Bounds.Width, 0), row)!.Value.X <= top.X, "title runs under the badge");
                Assert.True(badge.GetVisualDescendants().OfType<TextBlock>().Single().IsEffectivelyVisible);
            }
        }
        finally
        {
            library.Tracks.IsMixModeEnabled = false;
            library.Projects.SelectedProject = null;
            s.WaitFor(service.DeletePlaylistJobAsync(id));
            (s.Window.Width, s.Window.Height) = (oldWidth, oldHeight);
            Settle(s);
            s.Reset();
        }
    });

    private static Border[] Rows(HeadlessSession s) => s.Window.GetVisualDescendants().OfType<TrackListView>()
        .Where(v => v.IsEffectivelyVisible).SelectMany(v => v.GetVisualDescendants().OfType<Border>())
        .Where(b => b.Classes.Contains("track-row") && b.IsEffectivelyVisible && b.DataContext is PlaylistTrackViewModel { Model.TrackUniqueHash: { } h } && h.StartsWith("rows-"))
        .OrderBy(b => b.TranslatePoint(default, s.Window)!.Value.Y).ToArray();

    private static Button[] Badges(HeadlessSession s) => Rows(s).SelectMany(r => r.GetVisualDescendants().OfType<Button>())
        .Where(b => b.Classes.Contains("transition-badge") && b.IsEffectivelyVisible).ToArray();

    private static void AssertOneHeight(HeadlessSession s)
    {
        Assert.All(Rows(s), r => Assert.Equal(41, r.Bounds.Height));
        var tops = Rows(s).Select(r => r.TranslatePoint(default, s.Window)!.Value.Y).ToArray();
        for (int i = 2; i < tops.Length; i++) Assert.Equal(tops[1] - tops[0], tops[i] - tops[i - 1], 1);
    }

    private static void Settle(HeadlessSession s)
    {
        for (int i = 0; i < 3; i++) { s.PumpUi(10); s.Window.UpdateLayout(); }
    }

    private static void WaitUntil(HeadlessSession s, Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(15))
                throw new TimeoutException($"Not met in 15 s: {Rows(s).Length} rows, {Badges(s).Length} badges.");
            Settle(s);
            System.Threading.Thread.Sleep(10);
        }
    }
}
