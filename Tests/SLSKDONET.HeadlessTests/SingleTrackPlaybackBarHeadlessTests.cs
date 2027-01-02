using System;
using System.IO;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using NAudio.Wave;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services.AudioAnalysis;
using SLSKDONET.ViewModels;
using SLSKDONET.Views;
using SLSKDONET.Views.Avalonia;
using SLSKDONET.Views.Avalonia.Controls;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>
/// Headless Avalonia regression tests for #844 (SW31):
/// Playing a single track from the Library on a fresh profile must show the bottom player bar
/// (PlayerDeck + WaveformControl), hide on Now Playing, toggle with Ctrl+P,
/// and navigate to Now Playing from its own button.
/// </summary>
[Collection("HeadlessMainWindow")]
public sealed class SingleTrackPlaybackBarHeadlessTests
{
    [Fact]
    public void PlayingSingleTrackFromLibrary_ShowsBottomPlayerBarWithWaveform_OnFreshProfile()
    {
        var tempWav = CreateSilentWav();
        var hash = $"headless-single-play-{Guid.NewGuid():N}";
        try
        {
            HeadlessUiHost.Run(s =>
            {
                s.Reset();
                s.MainVm.PlayerViewModel.ClearQueue();
                s.PumpUi(10);

                try
                {
                    SeedSingleTrack(hash, tempWav);

                    s.Navigation.NavigateTo("Library");
                    s.PumpUi(15);

                    // Before playing anything on a fresh profile, no empty bar should show.
                    Assert.False(s.MainVm.PlayerViewModel.HasCurrentTrack);
                    Assert.False(s.MainVm.ShowBottomPlayerDrawer);

                    var libraryPage = Assert.IsType<LibraryPage>(s.MainVm.CurrentPage);
                    var libraryVm = s.Provider.GetRequiredService<LibraryViewModel>();
                    libraryVm.Projects.SelectedProject = null;
                    s.PumpUi(5);

                    // Click the real "All tracks" sidebar button to load our seeded library track.
                    var allTracksBtn = FindButtonByTooltip(libraryPage, "Every track in the library");
                    s.ClickControl(allTracksBtn);

                    WaitUntil(s, () => libraryVm.Tracks.FilteredTracks
                        .OfType<PlaylistTrackViewModel>()
                        .Any(t => t.Model?.TrackUniqueHash == hash));

                    var trackVm = libraryVm.Tracks.FilteredTracks
                        .OfType<PlaylistTrackViewModel>()
                        .First(t => t.Model?.TrackUniqueHash == hash);
                    trackVm.IsSelected = true;
                    libraryVm.Tracks.UpdateSelection(new[] { trackVm });
                    s.PumpUi(15);

                    // Click the real "Play" button in the Library selection bar.
                    var playBtn = FindButtonByTooltip(libraryPage, "Play the lead selected track");
                    Assert.True(playBtn.IsEffectivelyVisible, "Library selection Play button must be visible.");
                    s.ClickControl(playBtn);

                    WaitUntil(s, () => s.MainVm.PlayerViewModel.HasCurrentTrack);
                    s.PumpUi(15);

                    Assert.True(s.MainVm.PlayerViewModel.HasCurrentTrack);
                    Assert.True(s.MainVm.ShowBottomPlayerDrawer, "Bottom player bar must appear when a single track plays on a fresh profile.");

                    var deck = s.Window.GetVisualDescendants()
                        .OfType<PlayerDeck>()
                        .FirstOrDefault(c => c.IsEffectivelyVisible);
                    Assert.NotNull(deck);
                    Assert.True(deck!.Bounds.Width > 0 && deck.Bounds.Height > 0);

                    // The seek row comes once the audio is open. A machine without a sound device (GitHub's Windows
                    // runners) can't open it: there the bar has to say why instead.
                    var player = s.MainVm.PlayerViewModel;
                    WaitUntil(s, () => player.IsTrackOpen || player.HasPlaybackError);
                    if (!player.IsTrackOpen)
                    {
                        Assert.True(player.HasPlaybackError, "The track neither opened nor said why.");
                        Assert.Contains(deck.GetVisualDescendants().OfType<TextBlock>(),
                            t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text) && t.Text == player.PlaybackError);
                        return;
                    }

                    var waveform = deck.GetVisualDescendants()
                        .OfType<WaveformControl>()
                        .FirstOrDefault(w => w.IsEffectivelyVisible);
                    Assert.NotNull(waveform);
                    Assert.True(waveform!.Bounds.Width > 0 && waveform.Bounds.Height > 0);
                }
                finally
                {
                    CleanupSeededTrack(hash);
                    s.MainVm.PlayerViewModel.ClearQueue();
                    s.PumpUi(5);
                    s.Reset();
                }
            });
        }
        finally
        {
            TryDeleteFile(tempWav);
        }
    }

    [Fact]
    public void BottomPlayerBar_HidesOnNowPlaying_TogglesWithCtrlP_AndItsButtonOpensNowPlaying()
    {
        var tempWav = CreateSilentWav();
        var hash = $"headless-single-nav-{Guid.NewGuid():N}";
        try
        {
            HeadlessUiHost.Run(s =>
            {
                s.Reset();
                s.MainVm.PlayerViewModel.ClearQueue();
                s.PumpUi(10);

                try
                {
                    SeedSingleTrack(hash, tempWav);

                    s.Navigation.NavigateTo("Library");
                    s.PumpUi(15);

                    var libraryPage = Assert.IsType<LibraryPage>(s.MainVm.CurrentPage);
                    var libraryVm = s.Provider.GetRequiredService<LibraryViewModel>();
                    libraryVm.Projects.SelectedProject = null;
                    s.PumpUi(5);

                    var allTracksBtn = FindButtonByTooltip(libraryPage, "Every track in the library");
                    s.ClickControl(allTracksBtn);

                    WaitUntil(s, () => libraryVm.Tracks.FilteredTracks
                        .OfType<PlaylistTrackViewModel>()
                        .Any(t => t.Model?.TrackUniqueHash == hash));

                    var trackVm = libraryVm.Tracks.FilteredTracks
                        .OfType<PlaylistTrackViewModel>()
                        .First(t => t.Model?.TrackUniqueHash == hash);
                    trackVm.IsSelected = true;
                    libraryVm.Tracks.UpdateSelection(new[] { trackVm });
                    s.PumpUi(15);

                    var playBtn = FindButtonByTooltip(libraryPage, "Play the lead selected track");
                    s.ClickControl(playBtn);
                    WaitUntil(s, () => s.MainVm.PlayerViewModel.HasCurrentTrack);
                    s.PumpUi(10);
                    Assert.True(s.MainVm.ShowBottomPlayerDrawer);

                    // Hides on Now Playing page, returns when leaving it.
                    s.Navigation.NavigateTo("Player");
                    s.PumpUi(10);
                    Assert.Equal(PageType.NowPlaying, s.MainVm.CurrentPageType);
                    Assert.False(s.MainVm.ShowBottomPlayerDrawer);

                    s.Navigation.NavigateTo("Library");
                    WaitUntil(s, () => s.MainVm.CurrentPage is LibraryPage);
                    s.PumpUi(20);
                    Assert.True(s.MainVm.ShowBottomPlayerDrawer);

                    // Real Ctrl+P keypress hides then restores the bottom bar (not dead sidebar).
                    var returnedLibraryPage = Assert.IsType<LibraryPage>(s.MainVm.CurrentPage);
                    returnedLibraryPage.Focus();
                    s.PumpUi(3);
                    s.PressKey(Key.P, KeyModifiers.Control);
                    s.PumpUi(10);
                    Assert.False(s.MainVm.ShowBottomPlayerDrawer);
                    Assert.False(s.MainVm.IsGlobalSidebarOpen);

                    s.PressKey(Key.P, KeyModifiers.Control);
                    s.PumpUi(10);
                    Assert.True(s.MainVm.ShowBottomPlayerDrawer);

                    // Hiding via Ctrl+P and clicking Play again re-shows the bar.
                    s.PressKey(Key.P, KeyModifiers.Control);
                    s.PumpUi(5);
                    Assert.False(s.MainVm.ShowBottomPlayerDrawer);

                    trackVm.IsSelected = true;
                    libraryVm.Tracks.UpdateSelection(new[] { trackVm });
                    s.PumpUi(15);
                    var returnedPlayBtn = FindButtonByTooltip(returnedLibraryPage, "Play the lead selected track");
                    // The mouse still rests on this button from the first click. Wait longer than a tooltip takes to
                    // open, as a slow CI runner does by itself: it must not end up between the mouse and the button.
                    var resting = System.Diagnostics.Stopwatch.StartNew();
                    while (resting.ElapsedMilliseconds < ToolTip.GetShowDelay(returnedPlayBtn) + 600)
                    {
                        s.PumpUi(1);
                        s.Window.UpdateLayout();
                        Thread.Sleep(5);
                    }
                    s.ClickControl(returnedPlayBtn);
                    WaitUntil(s, () => s.MainVm.ShowBottomPlayerDrawer);
                    Assert.True(s.MainVm.ShowBottomPlayerDrawer);

                    // Top-bar Now Playing track button opens the full Now Playing view (not empty sidebar).
                    var nowPlayingBtn = FindButtonByTooltip(s.Window, "Open full now playing view");
                    s.ClickControl(nowPlayingBtn);
                    s.PumpUi(15);
                    Assert.Equal(PageType.NowPlaying, s.MainVm.CurrentPageType);
                    Assert.False(s.MainVm.IsGlobalSidebarOpen);
                }
                finally
                {
                    CleanupSeededTrack(hash);
                    s.MainVm.PlayerViewModel.ClearQueue();
                    s.PumpUi(5);
                    s.Reset();
                }
            });
        }
        finally
        {
            TryDeleteFile(tempWav);
        }
    }

    private static Button FindButtonByTooltip(Visual root, string tooltip) =>
        root.GetVisualDescendants()
            .OfType<Button>()
            .FirstOrDefault(b => string.Equals(ToolTip.GetTip(b)?.ToString(), tooltip, StringComparison.Ordinal)
                                 && b.IsEffectivelyVisible)
        ?? throw new InvalidOperationException($"Visible button with tooltip '{tooltip}' not found under {root.GetType().Name}.");

    private static void WaitUntil(HeadlessSession s, Func<bool> condition, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline && !condition())
        {
            s.PumpUi(5);
            Thread.Sleep(15);
        }
        s.PumpUi(5);
    }

    private static void SeedSingleTrack(string hash, string filePath)
    {
        using var db = new AppDbContext();
        db.LibraryEntries.Add(new LibraryEntryEntity
        {
            UniqueHash = hash,
            Artist = "Headless Test Artist",
            Title = "Single Track Bar Test",
            Album = "Test Single",
            FilePath = filePath,
            Format = "wav",
            Bitrate = 1411,
            DurationSeconds = 1,
            CanonicalDuration = 1000,
            BPM = 128,
            MusicalKey = "8A",
            AvailabilityState = TrackAvailabilityState.Ready,
            AnalysisStatus = AnalysisStatus.Completed,
            IsPrepared = true,
            AddedAt = DateTime.UtcNow,
        });
        const int sampleCount = 16;
        db.AudioFeatures.Add(new AudioFeaturesEntity
        {
            TrackUniqueHash = hash,
            Bpm = 128f,
            CamelotKey = "8A",
            WaveformBlob = new byte[sampleCount * 3],
            WaveformBlobSampleCount = sampleCount,
            AnalysisVersion = WaveformExtractionService.CurrentWaveformVersion,
        });
        db.SaveChanges();
    }

    private static void CleanupSeededTrack(string hash)
    {
        using var db = new AppDbContext();
        var entries = db.LibraryEntries.Where(e => e.UniqueHash == hash).ToList();
        if (entries.Count > 0) db.LibraryEntries.RemoveRange(entries);
        var features = db.AudioFeatures.Where(f => f.TrackUniqueHash == hash).ToList();
        if (features.Count > 0) db.AudioFeatures.RemoveRange(features);
        db.SaveChanges();
    }

    private static string CreateSilentWav()
    {
        var path = Path.Combine(Path.GetTempPath(), $"orbit-headless-play-{Guid.NewGuid():N}.wav");
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(44100, 2));
        var samples = new float[44100 * 2 / 5]; // 0.2s
        writer.WriteSamples(samples, 0, samples.Length);
        return path;
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }
}
