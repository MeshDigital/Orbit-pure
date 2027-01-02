using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using SLSKDONET.Models;
using SLSKDONET.Services.Lyrics;
using SLSKDONET.ViewModels;
using SLSKDONET.Views.Avalonia;
using SLSKDONET.Views.Avalonia.Controls;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>Lyrics in the full-screen player and over other pages, and room for every button in a small window.</summary>
[Collection("HeadlessMainWindow")]
public sealed class FullscreenPlayerHeadlessTests
{
    [Fact]
    public void Lyrics_KeepTheCurrentLineInTheMiddle_AndTheVisualStepsBack() => WithPlayer((s, player, view, window) =>
    {
        ShowLines(player);
        s.PumpUi(10);
        for (int i = 0; i <= 20; i++) player.Lyrics!.SetPosition(i * 4 + 1);
        Settle(s);

        var stage = view.FindControl<LyricsStage>("LyricsStage")!;
        var scroller = stage.FindControl<ScrollViewer>("Scroller")!;
        var line = stage.FindControl<ItemsControl>("LineList")!.ContainerFromIndex(20)!;
        double middle = line.TranslatePoint(new Point(0, line.Bounds.Height / 2), scroller)!.Value.Y;
        Assert.InRange(middle, scroller.Bounds.Height / 2 - 4, scroller.Bounds.Height / 2 + 4);
        Assert.InRange(view.GetVisualDescendants().OfType<OrbitVisualizerCanvas>().Single().Opacity, 0.2, 0.3);

        player.Lyrics!.IsOpen = false;
        Settle(s);
        Assert.False(stage.IsEffectivelyVisible);
        Assert.InRange(view.GetVisualDescendants().OfType<OrbitVisualizerCanvas>().Single().Opacity, 0.9, 1);
    });

    [Theory]
    [InlineData(900, false)]
    [InlineData(900, true)]
    [InlineData(1100, false)]
    [InlineData(1100, true)]
    [InlineData(1440, true)]
    public void EveryButton_IsInsideItsPanel_AndNoneOverlap(int width, bool lyrics) => WithPlayer((s, player, view, window) =>
    {
        if (lyrics) ShowLines(player);
        s.PumpUi(10); // laid out wide first: shrinking is what broke
        window.Width = width;
        s.PumpUi(15);
        foreach (var name in new[] { "Chrome", "Transport" })
        {
            var panel = view.FindControl<Panel>(name)!;
            var main = view.FindControl<Grid>("MainColumn")!;
            var spots = panel.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible)
                .Select(b => (b, at: new Rect(b.TranslatePoint(default, main)!.Value, b.Bounds.Size))).ToList();
            Assert.NotEmpty(spots);
            foreach (var (button, at) in spots)
            {
                Assert.True(at.X >= 0 && at.Right <= main.Bounds.Width, $"{name} at {width}: {ToolTip.GetTip(button)} ends at {at.Right} of {main.Bounds.Width}");
                Assert.DoesNotContain(spots, o => o.b != button && !o.b.IsVisualAncestorOf(button) && !button.IsVisualAncestorOf(o.b) && o.at.Deflate(1).Intersects(at.Deflate(1)));
            }
        }
    });

    [Fact]
    public void LyricsStrip_FloatsOverPages_ButNotWhereAllLyricsShow() => WithPlayer((s, player, view, window) =>
    {
        s.Navigation.NavigateTo("Library");
        player.IsPlayerVisible = true;
        player.Lyrics!.IsOpen = true;
        s.PumpUi(10);
        Assert.True(s.MainVm.ShowLyricsStrip);
        player.IsExpandedPlayerOpen = true;
        Assert.False(s.MainVm.ShowLyricsStrip);
        player.IsExpandedPlayerOpen = false;
        s.Navigation.NavigateTo("Player");
        s.PumpUi(10);
        Assert.False(s.MainVm.ShowLyricsStrip);
        s.Navigation.NavigateTo("Library");
        s.PumpUi(10);
        Assert.True(s.MainVm.ShowLyricsStrip);
        player.Lyrics.IsOpen = false;
        Assert.False(s.MainVm.ShowLyricsStrip);
    });

    private static void Settle(HeadlessSession s)
    {
        s.PumpUi(5);
        var end = DateTime.UtcNow.AddSeconds(1);
        while (DateTime.UtcNow < end) { AvaloniaHeadlessPlatform.ForceRenderTimerTick(); s.PumpUi(1); }
    }

    private static void ShowLines(PlayerViewModel player)
    {
        var lyrics = player.Lyrics!;
        lyrics.IsOpen = true;
        var lines = Enumerable.Range(0, 40).Select(i => new LyricLineViewModel(new LyricLine(i * 4, $"Line {i}"), true, _ => { })).ToList();
        typeof(LyricsViewModel).GetMethod("Show", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(lyrics, new object[] { (IReadOnlyList<LyricLineViewModel>)lines, "" });
    }

    private static void WithPlayer(Action<HeadlessSession, PlayerViewModel, ExpandedPlayerView, Window> check) => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        var player = s.MainVm.PlayerViewModel;
        player.ClearQueue();
        s.PumpUi(10);
        var track = new PlaylistTrackViewModel(new PlaylistTrack { Id = Guid.NewGuid(), Artist = "Artist", Title = "Title", TrackUniqueHash = "fullscreen-test" });
        var view = new ExpandedPlayerView { DataContext = player };
        var window = new Window { Width = 1440, Height = 900, Content = view };
        try
        {
            player.Queue.Add(track);
            player.CurrentTrack = track;
            player.IsExpandedQueueVisible = true;
            window.Show();
            s.PumpUi(15);
            check(s, player, view, window);
        }
        finally
        {
            window.Close();
            player.IsExpandedPlayerOpen = false;
            player.Lyrics!.IsOpen = false;
            player.IsExpandedQueueVisible = false;
            player.CurrentTrack = null;
            player.ClearQueue();
            s.PumpUi(5);
        }
    });
}
