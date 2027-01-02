using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Moq;
using SLSKDONET.Configuration;
using SLSKDONET.Models;
using SLSKDONET.Models.Entertainment;
using SLSKDONET.Services;
using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

/// <summary>#846: the full-screen player can change its visual by itself.</summary>
public sealed class VisualAutoChangeTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"orbit-visual-{Guid.NewGuid():N}.ini");

    public void Dispose() => File.Delete(_path);

    private PlayerViewModel CreatePlayer(AppConfig? config = null) =>
        new(new Mock<IAudioPlayerService>().Object, null!, new EventBusService(), null!,
            Mock.Of<INavigationService>(), Mock.Of<IRightPanelService>(),
            config: config ?? new AppConfig(), configManager: new ConfigManager(_path));

    /// <summary>Plays <paramref name="seconds"/> of audio in 250 ms engine ticks, as the 4 fps time
    /// subscription delivers them.</summary>
    private static void Play(PlayerViewModel player, ref long timeMs, double seconds)
    {
        var end = timeMs + (long)(seconds * 1000);
        while (timeMs < end)
        {
            timeMs += 250;
            player.OnPlaybackTimeForAutoVisual(timeMs);
        }
    }

    [Fact]
    public void Off_ByDefault_TheVisualStaysPut()
    {
        var player = CreatePlayer();
        player.IsExpandedPlayerOpen = true;
        var before = player.CurrentVisualizerPreset;
        long t = 0;

        Play(player, ref t, 600);

        Assert.Equal(VisualAutoChange.Off, player.VisualAutoChangeMode);
        Assert.Equal(before, player.CurrentVisualizerPreset);
    }

    [Fact]
    public void EveryNBars_WithoutBpm_ChangesEvery30Seconds_OnlyWhileFullScreenIsOpen()
    {
        var player = CreatePlayer();
        player.VisualAutoChangeMode = VisualAutoChange.Every16Bars;
        var start = player.CurrentVisualizerPreset;
        long t = 0;

        Play(player, ref t, 120); // full-screen player closed: no change
        Assert.Equal(start, player.CurrentVisualizerPreset);

        player.IsExpandedPlayerOpen = true;
        Play(player, ref t, 29.5);
        Assert.Equal(start, player.CurrentVisualizerPreset);
        Play(player, ref t, 0.75);
        Assert.Equal(VisualizerPresetPicker.Next(VisualizerPresetPicker.Rotation, start), player.CurrentVisualizerPreset);
    }

    [Fact]
    public void PausesAndSeeks_DoNotCount()
    {
        var player = CreatePlayer();
        player.VisualAutoChangeMode = VisualAutoChange.Every32Bars;
        player.IsExpandedPlayerOpen = true;
        var start = player.CurrentVisualizerPreset;

        player.OnPlaybackTimeForAutoVisual(1000);
        for (int i = 0; i < 1000; i++) player.OnPlaybackTimeForAutoVisual(1000); // paused
        player.OnPlaybackTimeForAutoVisual(200_000); // seek forward
        player.OnPlaybackTimeForAutoVisual(5_000);   // seek back

        Assert.Equal(start, player.CurrentVisualizerPreset);
    }

    [Fact]
    public void BarInterval_FollowsTheTrackBpm()
    {
        var player = CreatePlayer();
        player.VisualAutoChangeMode = VisualAutoChange.Every16Bars;
        player.CurrentTrack = new PlaylistTrackViewModel(new PlaylistTrack { Id = Guid.NewGuid(), TrackUniqueHash = "bpm", BPM = 120 });
        Assert.Equal(TimeSpan.FromSeconds(32), player.AutoVisualInterval); // 16 bars × 4 beats at 120 BPM

        player.VisualAutoChangeMode = VisualAutoChange.Every32Bars;
        Assert.Equal(TimeSpan.FromSeconds(64), player.AutoVisualInterval);
    }

    [Fact]
    public void EveryTrack_ChangesWhenANewTrackStarts()
    {
        var player = CreatePlayer();
        player.VisualAutoChangeMode = VisualAutoChange.EveryTrack;
        player.IsExpandedPlayerOpen = true;
        var start = player.CurrentVisualizerPreset;

        player.CurrentTrack = new PlaylistTrackViewModel(new PlaylistTrack { Id = Guid.NewGuid(), TrackUniqueHash = "next" });

        Assert.NotEqual(start, player.CurrentVisualizerPreset);
    }

    [Fact]
    public void WithAuto_RotatesOnlyAmongTheVisualsThatFitTheTrack()
    {
        var player = CreatePlayer();
        player.CurrentTrack = new PlaylistTrackViewModel(new PlaylistTrack { Id = Guid.NewGuid(), TrackUniqueHash = "loud", BPM = 174, Energy = 0.9 });
        player.IsMetadataDrivenVisuals = true;
        var fitting = VisualizerPresetPicker.Fitting(0.9, 174, null);

        var seen = Enumerable.Range(0, 6).Select(_ => { player.StepAutoVisual(); return player.CurrentVisualizerPreset; }).ToList();

        Assert.All(seen, p => Assert.Contains(p, fitting));
        Assert.Equal(fitting.Length, seen.Distinct().Count());
    }

    private static PlaylistTrackViewModel Track(string hash, double? energy, double bpm = 174) =>
        new(new PlaylistTrack { Id = Guid.NewGuid(), TrackUniqueHash = hash, BPM = bpm, Energy = energy });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void NextAndPrevious_AlwaysChangeWhatIsOnScreen(bool auto, bool ambient)
    {
        var player = CreatePlayer();
        player.CurrentTrack = Track("loud", 0.9);
        player.IsMetadataDrivenVisuals = auto;
        player.IsAmbientMode = ambient;

        for (var i = 0; i < 4; i++)
        {
            var (shown, name) = (player.ShownVisualizerPreset, player.CurrentVisualizerPresetName);
            player.CycleVisualizerPresetCommand.Execute().Subscribe();
            Assert.NotEqual(shown, player.ShownVisualizerPreset);
            Assert.NotEqual(name, player.CurrentVisualizerPresetName);
            Assert.False(player.IsAmbientMode);
            if (i == 0) continue; // the first Next also left Ambient
            player.PreviousVisualizerPresetCommand.Execute().Subscribe();
            Assert.Equal(shown, player.ShownVisualizerPreset);
            player.CycleVisualizerPresetCommand.Execute().Subscribe();
        }
        Assert.Equal(auto, player.IsMetadataDrivenVisuals);
    }

    [Fact]
    public void Auto_ComesBackAfterAmbient()
    {
        var player = CreatePlayer();
        player.CurrentTrack = Track("loud", 0.9);
        player.IsMetadataDrivenVisuals = true;
        player.IsAmbientMode = true;
        Assert.Equal("Ambient Breath", player.CurrentVisualizerPresetName);

        player.IsAmbientMode = false;

        Assert.Equal(VisualizerEngineMode.MetadataDriven, player.VisualizerEngineMode);
        Assert.Equal(VisualizerPreset.StarBurst, player.ShownVisualizerPreset);
    }

    [Fact]
    public void Auto_FollowsTheTrack_AndNamesWhatItShows()
    {
        var player = CreatePlayer();
        player.IsMetadataDrivenVisuals = true;
        player.CurrentTrack = Track("loud", 0.9);
        Assert.Equal("Star Burst", player.CurrentVisualizerPresetName);

        player.CurrentTrack = Track("not analysed", null);
        Assert.Equal(VisualizerPresetPicker.Fitting(0.5, 174, null)[0], player.ShownVisualizerPreset);

        player.CurrentTrack.Energy = 0.7; // the analysis finished
        Assert.Contains(player.ShownVisualizerPreset, VisualizerPresetPicker.Fitting(0.7, 174, null));

        player.CurrentTrack = Track("loud again", 0.9);
        player.IsMetadataDrivenVisuals = false;
        Assert.Equal(VisualizerPreset.StarBurst, player.ShownVisualizerPreset); // off: the picture stays
    }

    [Fact]
    public void Bars_KeepCounting_WhenAMixMovesOnBeforeTheyAreOver()
    {
        var player = CreatePlayer();
        player.VisualAutoChangeMode = VisualAutoChange.Every32Bars; // 64 s at 120 BPM
        player.IsExpandedPlayerOpen = true;
        player.CurrentTrack = Track("one", 0.5, 120);
        var start = player.ShownVisualizerPreset;
        long t = 0;
        Play(player, ref t, 40);

        player.CurrentTrack = Track("two", 0.5, 120);
        t = 30_000; // mixed in partway
        Play(player, ref t, 20);
        Assert.Equal(start, player.ShownVisualizerPreset);
        Play(player, ref t, 10);

        Assert.NotEqual(start, player.ShownVisualizerPreset);
    }

    [Fact]
    public async Task TheChoice_IsSaved_AndRestoredAfterARestart()
    {
        CreatePlayer().VisualAutoChangeMode = VisualAutoChange.Every32Bars;

        for (var i = 0; i < 100 && !File.Exists(_path); i++) await Task.Delay(100);
        var saved = new ConfigManager(_path).Load();
        Assert.Equal("Every32Bars", saved.VisualAutoChange);

        Assert.Equal(VisualAutoChange.Every32Bars, CreatePlayer(saved).VisualAutoChangeMode);
    }

    [Theory]
    [InlineData(0.9, 150, null, VisualizerPreset.StarBurst)]
    [InlineData(0.9, 120, null, VisualizerPreset.NeonParticles)]
    [InlineData(0.7, 120, null, VisualizerPreset.CircularWave)]
    [InlineData(0.5, 120, null, VisualizerPreset.SpectrumBars)]
    [InlineData(0.2, 90, "Dark", VisualizerPreset.AuroraBands)]
    [InlineData(0.2, 90, null, VisualizerPreset.PlasmaMesh)]
    [InlineData(0.9, 150, "Ambient chill", VisualizerPreset.AmbientBreath)]
    public void Auto_StillShowsItsUsualFirstPick(double energy, double bpm, string? mood, VisualizerPreset expected)
    {
        // The sets start with the visual "Auto" picked before #846, so Auto alone looks the same.
        Assert.Equal(expected, VisualizerPresetPicker.Fitting(energy, bpm, mood)[0]);
    }
}
