using System;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.Configuration;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Services.AudioAnalysis;
using SLSKDONET.ViewModels;
using SLSKDONET.Views.Avalonia;
using SLSKDONET.Views.Avalonia.Controls;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>UI uplift U5, measured in the real main window on a 1440 × 900 laptop: the tracks get at least 55% of
/// the width with details open, and Cue Forge's waveform at least 45% of the height.</summary>
[Collection("HeadlessMainWindow")]
public sealed class WorkspaceSizesHeadlessTests
{
    [Fact]
    public void Library_TracksKeep55PercentOfTheWindow_WithPlaylistsAndDetailsOpen()
    {
        Laptop(s =>
        {
            s.Navigation.NavigateTo("Library");
            s.MainVm.IsGlobalSidebarOpen = true;
            Settle(s);

            var page = s.Window.GetVisualDescendants().OfType<LibraryPage>().Single(p => p.IsEffectivelyVisible);
            var columns = ((Grid)page.FindControl<Panel>("RootPanel")!.Children[0]).ColumnDefinitions;
            Assert.True(s.MainVm.IsGlobalSidebarOpen);
            Assert.False(((LibraryViewModel)page.DataContext!).IsNavigationCollapsed);
            Assert.True(columns[0].ActualWidth >= LibraryViewModel.NavPanelMinExpandedWidth, $"playlists {columns[0].ActualWidth}");
            Assert.True(columns[2].ActualWidth >= 0.55 * 1440, $"tracks {columns[2].ActualWidth}");
        });
    }

    [Fact]
    public void CueForge_WaveformGets45PercentOfTheWindow_WithOneToolbarRowAndEveryPadInView()
    {
        Laptop(s =>
        {
            var page = OpenCueForge(s);
            var waveform = page.FindControl<CueForgeWaveformControl>("Waveform")!;
            Assert.True(waveform.Bounds.Height >= 0.45 * 900, $"waveform {waveform.Bounds.Height}");

            // One header row, also with the drop time under the title.
            var header = page.FindControl<Border>("HeaderBorder")!;
            Assert.True(((CueForgeViewModel)page.DataContext!).HasTimeTillDrop);
            Assert.InRange(header.Bounds.Height, 1, 52);

            // One toolbar row, and nothing past its right edge.
            var toolbar = page.FindControl<Border>("ToolbarBorder")!;
            Assert.InRange(toolbar.Bounds.Height, 1, 48);
            Assert.True(page.FindControl<Button>("PreparationButton")!.IsEffectivelyVisible);
            AssertInside(toolbar, toolbar);

            // The shorter dock still shows all pads and the loop rows.
            AssertInside(page.FindControl<Border>("PadsPanel")!, page.FindControl<Border>("PadsPanel")!);
        });
    }

    [Fact]
    public void CueForge_WhilePlaying_TheWaveformKeepsItsRoom_AndTheToolbarStaysOneRow()
    {
        Laptop(s =>
        {
            var player = s.MainVm.PlayerViewModel;
            try
            {
                var page = OpenCueForge(s);
                player.CurrentTrack = new PlaylistTrackViewModel(new SLSKDONET.Models.PlaylistTrack { Id = Guid.NewGuid(), Artist = "Sub Focus", Title = "Solar System", Format = "flac", Bitrate = 987 });
                player.IsPlayerVisible = true;
                typeof(PlayerViewModel).GetProperty(nameof(PlayerViewModel.IsTrackOpen))!.SetValue(player, true);
                Settle(s);
                var deck = s.Window.GetVisualDescendants().OfType<PlayerDeck>().Single(d => d.IsEffectivelyVisible);
                Assert.Equal("FLAC 987 kbps", deck.FindControl<TextBlock>("DeckFormat")!.Text);
                var toolbar = page.FindControl<Border>("ToolbarBorder")!;
                Assert.InRange(toolbar.Bounds.Height, 1, 48);
                AssertInside(toolbar, toolbar);
                AssertInside(page.FindControl<StackPanel>("ViewGroup")!, page.FindControl<Border>("WaveformBorder")!); // zoom, follow and layers
                AssertInside(page.FindControl<Border>("PadsPanel")!, page.FindControl<Border>("PadsPanel")!);
                var waveform = page.FindControl<CueForgeWaveformControl>("Waveform")!;
                Assert.True(waveform.Bounds.Height >= 0.40 * 900, $"waveform {waveform.Bounds.Height}, deck {deck.Bounds.Height}, dock {page.FindControl<Border>("PadsPanel")!.Bounds.Height}, "
                    + $"workspace {page.FindControl<Grid>("WorkspaceGrid")!.Bounds.Size}, border {page.FindControl<Border>("WaveformBorder")!.Bounds.Height}");
            }
            finally { player.CurrentTrack = null; Settle(s); }
        }, 1400, 900);
    }

    [Fact]
    public void CueForge_NarrowWindow_TheTabbedDockStillShowsTheLoopRow()
    {
        Laptop(s =>
        {
            var page = OpenCueForge(s);
            Assert.True(page.FindControl<TabControl>("PreparationTabs")!.IsVisible,
                $"workspace {page.FindControl<Grid>("WorkspaceGrid")!.Bounds.Size}, window {s.Window.Bounds.Size}, page {page.Bounds.Size}");
            AssertInside(page.FindControl<Border>("PadsPanel")!, page.FindControl<TabControl>("PreparationTabs")!);
        }, 1200, 900);
    }

    [Fact]
    public void CueForge_SmallLaptop_CueNamesKeepAReadableWidth()
    {
        Laptop(s =>
        {
            var page = OpenCueForge(s);
            Assert.False(page.FindControl<TabControl>("PreparationTabs")!.IsVisible);
            var name = page.FindControl<Border>("CueListPanel")!.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "Name");
            Assert.True(name.Bounds.Width >= 72, $"names get {name.Bounds.Width}");
        }, 1366, 768);
    }

    private static CueForgePage OpenCueForge(HeadlessSession s)
    {
        s.Navigation.NavigateTo("CueForge");
        Settle(s);
        var page = s.Window.GetVisualDescendants().OfType<CueForgePage>().Single(p => p.IsEffectivelyVisible);
        var vm = (CueForgeViewModel)page.DataContext!;
        vm.IsBrowserOpen = vm.IsPreparationDockOpen = true; // the tightest case, whatever an earlier test left behind
        s.WaitFor(vm.LoadTrackAsync("u5-sizes", "Solar System", "Sub Focus", autoMeasureVocals: false));
        Settle(s);
        return page;
    }

    /// <summary>Every visible button in <paramref name="area"/> lies fully inside <paramref name="frame"/>.</summary>
    private static void AssertInside(Control area, Control frame)
    {
        var buttons = area.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToList();
        Assert.NotEmpty(buttons);
        foreach (var b in buttons)
        {
            var end = b.TranslatePoint(new Point(b.Bounds.Width, b.Bounds.Height), frame)!.Value;
            Assert.True(end.X <= frame.Bounds.Width + 0.5 && end.Y <= frame.Bounds.Height + 0.5,
                $"{ToolTip.GetTip(b)} ends at {end}, frame {frame.Bounds.Size}");
        }
    }

    private static void Settle(HeadlessSession s)
    {
        for (int i = 0; i < 3; i++) { s.PumpUi(10); s.Window.UpdateLayout(); }
    }

    private static void Laptop(Action<HeadlessSession> test, double width = 1440, double height = 900) => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        SeedTrack(s);
        var config = s.Provider.GetRequiredService<AppConfig>();
        var (w, h, nav, panel, dock) = (s.Window.Width, s.Window.Height, s.MainVm.NavSidebarWidth, config.ContextPanelWidth, config.CueForgeDockHeight);
        (config.ContextPanelWidth, config.CueForgeDockHeight) = (0, 0); // never dragged
        s.MainVm.NavSidebarWidth = MainViewModel72;
        (s.Window.Width, s.Window.Height) = (width, height);
        Settle(s);
        try { test(s); }
        finally
        {
            (config.ContextPanelWidth, config.CueForgeDockHeight) = (panel, dock);
            s.MainVm.NavSidebarWidth = nav;
            (s.Window.Width, s.Window.Height) = (w, h);
            Settle(s);
            s.Reset();
        }
    });

    private const double MainViewModel72 = SLSKDONET.Views.MainViewModel.MiniNavSidebarWidth;

    private static void SeedTrack(HeadlessSession s)
    {
        using var db = new AppDbContext();
        if (db.AudioFeatures.Any(f => f.TrackUniqueHash == "u5-sizes")) return;
        const int n = 600;
        var blob = Enumerable.Repeat((byte)120, n * 3).ToArray();
        db.AudioFeatures.Add(new AudioFeaturesEntity
        {
            TrackUniqueHash = "u5-sizes", TrackDuration = 300, Bpm = 174, Key = "8A", CamelotKey = "8A", EnergyScore = 8, DetectedSubGenre = "Drum & Bass",
            WaveformBlob = blob, WaveformBlobSampleCount = n, AnalysisVersion = WaveformExtractionService.CurrentWaveformVersion,
            BeatGridJson = JsonSerializer.Serialize(Enumerable.Range(0, 800).Select(i => 0.1f + i * 60f / 174)), DownbeatOffsetSeconds = 0.1, TimeTillDropSeconds = 66.2f,
            VocalSectionsJson = "[[30.0,75.0]]",
        });
        db.SaveChanges();
    }
}
