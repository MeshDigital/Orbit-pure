using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SLSKDONET.Configuration;
using SLSKDONET.Engine.Transitions;
using SLSKDONET.Models.Timeline;
using SLSKDONET.Services;
using SLSKDONET.Services.Audio;
using SLSKDONET.Services.Timeline;
using SLSKDONET.ViewModels;
using Xunit;
using Automation = SLSKDONET.Services.Audio.TransitionType;

namespace SLSKDONET.Tests.Services;

/// <summary>
/// UI uplift U3a: the mix that is drawn is the mix that plays. The curves are checked against the levels
/// the real mix bus sets while it plays each technique, and the timing against the real player.
/// </summary>
public class LiveMixPlanTests : IDisposable
{
    private readonly List<string> _files = new();
    private ISampleProvider? _source;

    public void Dispose()
    {
        foreach (var file in _files)
        {
            try { File.Delete(file); } catch (IOException) { /* the reader may still be closing */ }
        }
    }

    public static IEnumerable<object[]> Techniques() =>
        TransitionPresetLibrary.PresetNames.Append("Cut").Select(n => new object[] { n });

    [Theory]
    [MemberData(nameof(Techniques))]
    public void DrawnLevels_AreTheLevelsTheBusPlays(string preset)
    {
        var region = AutoMixBusSampleProvider.BuildRegion(TransitionPresetLibrary.Build(preset), 40 * 256);
        AssertDrawnAsPlayed(region);
    }

    [Fact]
    public void DrawnLevels_WithoutATransition_AreTheEqualPowerFade() => AssertDrawnAsPlayed(null);

    [Fact]
    public void DrawnLevels_OfTheEchoFallback_AreTheLevelsTheBusPlays() =>
        AssertDrawnAsPlayed(AutoMixBusSampleProvider.BuildRegion(TransitionPresetLibrary.BuildUnreadyFallback(), 40 * 256));

    private static void AssertDrawnAsPlayed(TransitionRegion? region)
    {
        const int blocks = 40;
        var bus = new AutoMixBusSampleProvider(8000);
        var a = Deck(bus.WaveFormat);
        var b = Deck(bus.WaveFormat);
        var plan = new ScheduledMixTransition
        {
            Incoming = b, StartFrame = 0, DurationFrames = blocks * 256, Region = region, DurationSeconds = 1.28,
        };
        var shape = AutoMixBusSampleProvider.SampleShape(plan);
        bus.SetActiveDeck(a);
        bus.ScheduleTransition(plan);

        var buffer = new float[512];
        for (int i = 0; i < blocks - 1; i++)
        {
            bus.Read(buffer, 0, buffer.Length); // one automation block, at share i/blocks
            double at = i / (double)blocks * (shape.OutgoingGain.Count - 1);
            AssertNear(shape.OutgoingGain, at, a.Gain.Volume);
            AssertNear(shape.IncomingGain, at, b.Gain.Volume);
        }
    }

    /// <summary>Between the two drawn points around it (a step may fall between them).</summary>
    private static void AssertNear(IReadOnlyList<float> curve, double at, float played)
    {
        float x = curve[(int)Math.Floor(at)], y = curve[(int)Math.Ceiling(at)];
        Assert.InRange(played, Math.Min(x, y) - 0.002f, Math.Max(x, y) + 0.002f);
    }

    [Theory]
    [InlineData("Drop Handover", 16, "Bass swap", 0.75)]
    [InlineData("Drop Sync", 32, "Bass swap", 0.5)]
    [InlineData("Drop Sync", 48, "Bass swap", 32.0 / 48)]
    [InlineData("Rolling", 32, "Bass swap", 0.5)]
    [InlineData("1-Bar Drop Swap", 1, "Bass swap", 1.0)]
    [InlineData("Blend", 16, "EQ low cross", 0.5)]
    [InlineData("Relaxed", 16, "EQ low/mid cross", 0.5)]
    [InlineData("Cut", 1, "Cut", 0.5)]
    public void Handover_IsWhereTheEngineMakesIt(string preset, int bars, string label, double share)
    {
        var handover = Assert.Single(ShapeOf(TransitionPresetLibrary.Build(preset, durationBarsOverride: bars)).Handovers);
        Assert.Equal(label, handover.Label);
        Assert.Equal(share, handover.Share, 3);
    }

    /// <summary>The automation math lowers the bass in a filter sweep, but the bus plays a real filter
    /// instead: promising a bass swap there would be wrong.</summary>
    [Theory]
    [InlineData("Fade")]
    [InlineData("Rise")]
    [InlineData("Wave")]
    [InlineData("Melt")]
    public void NoBassSwap_IsPromised_WhereTheEngineMakesNone(string preset) =>
        Assert.Empty(ShapeOf(TransitionPresetLibrary.Build(preset)).Handovers);

    [Fact]
    public void EnhancedPlan_ShowsEveryBassTrade()
    {
        MixAutomationEvent Low(double t, EnhancedMixDeck deck, double value) => new(t, deck, MixAutomationBand.LowEq, value);
        var enhanced = new EnhancedMixPlan(
            new TransitionPlan(default, 0, 0, 32, 20, false, ""), null,
            new[]
            {
                Low(0, EnhancedMixDeck.Current, 1), Low(0, EnhancedMixDeck.Incoming, 0),
                Low(5, EnhancedMixDeck.Current, 0), Low(5, EnhancedMixDeck.Incoming, 1),
                Low(10, EnhancedMixDeck.Current, 1), Low(10, EnhancedMixDeck.Incoming, 0),
                Low(15, EnhancedMixDeck.Current, 0), Low(15, EnhancedMixDeck.Incoming, 1),
            },
            Array.Empty<BassOwnershipSpan>(), Array.Empty<VocalDuckWindow>(), Array.Empty<EnhancedMixCandidate>(),
            Array.Empty<string>(), "");

        var handovers = ShapeOf(TransitionPresetLibrary.Build("Drop Sync"), enhanced).Handovers;

        Assert.Equal(new[] { "Bass swap", "Bass back", "Bass swap" }, handovers.Select(h => h.Label));
        Assert.Equal(new[] { 0.25, 0.5, 0.75 }, handovers.Select(h => Math.Round(h.Share, 3)));
    }

    private static MixShape ShapeOf(TransitionModel model, EnhancedMixPlan? enhanced = null) =>
        AutoMixBusSampleProvider.SampleShape(new ScheduledMixTransition
        {
            Incoming = Deck(WaveFormat.CreateIeeeFloatWaveFormat(8000, 2)), StartFrame = 0, DurationFrames = 1_000_000,
            Region = AutoMixBusSampleProvider.BuildRegion(model, 1_000_000), Enhanced = enhanced,
            FilterSweepRising = model.FilterSweepRising,
        });

    private static MixBusDeck Deck(WaveFormat format)
    {
        var fx = new TransitionFxSampleProvider(new SilenceProvider(format).ToSampleProvider());
        return new MixBusDeck { Source = fx, Gain = new VolumeSampleProvider(fx), Fx = fx };
    }

    // ── The real player ──────────────────────────────────────────────────────────────────

    [Fact]
    public void Player_ReportsTheArmedMix_ThenTheRunningOne_ThenNothing()
    {
        using var sut = NewPlayer();
        sut.Play(NewWav(10));
        var next = NewWav(10);
        Assert.Null(sut.LiveMix);
        sut.PreloadNext(next);
        sut.SetPendingTransitionForNext(next, TransitionPresetLibrary.Build("Drop Handover", durationBarsOverride: 1),
            120, 2.0, 1.5, "Drop Handover", 123);

        var armed = sut.LiveMix!;
        Assert.False(armed.IsRunning);
        Assert.Equal(next, armed.IncomingFilePath);
        Assert.Equal(Automation.EqSwap, armed.Technique);
        Assert.Equal(2.0, armed.OutgoingStartSeconds, 6);
        Assert.Equal(1.5, armed.IncomingStartSeconds, 6);
        Assert.Equal(240.0 / 123, armed.DurationSeconds, 6);
        Assert.Equal(123.0 / 120, armed.IncomingSpeed, 6);

        Render(sut, () => sut.IsCrossfading);
        var running = sut.LiveMix!;
        Assert.True(running.IsRunning);
        Assert.InRange(running.OutgoingStartSeconds, 1.95, 2.15); // the decoder reads slightly ahead
        Assert.Equal(1.5, running.IncomingStartSeconds, 2);
        Assert.Equal(123.0 / 120, running.IncomingSpeed, 6);

        Render(sut, () => !sut.IsCrossfading);
        Assert.Null(sut.LiveMix);
    }

    [Fact]
    public void Player_AMixOutTooLate_IsShownWhereItWillReallyStart()
    {
        using var sut = NewPlayer();
        sut.Play(NewWav(10));
        var next = NewWav(10);
        sut.PreloadNext(next);
        sut.SetPendingTransitionForNext(next, TransitionPresetLibrary.Build("Blend", durationBarsOverride: 1), 120, 9.5, 0, "Blend", 120);

        Assert.Equal(8.0, sut.LiveMix!.OutgoingStartSeconds, 2); // 2 s of mix has to fit in 10 s
    }

    [Fact]
    public void Player_MixNow_IsShownFromHere_WithItsRealLength()
    {
        using var sut = NewPlayer();
        sut.Play(NewWav(30));
        var next = NewWav(30);
        sut.PreloadNext(next);
        sut.SetPendingTransitionForNext(next, TransitionPresetLibrary.Build("Blend", durationBarsOverride: 1), 120, 20, 4, "Blend", 120);
        Render(sut, () => sut.Time >= 1000);

        Assert.True(sut.TriggerMixNow(3.0));

        Assert.InRange(sut.LiveMix!.OutgoingStartSeconds, 1.0, 1.4);
        Assert.Equal(3.0, sut.LiveMix.DurationSeconds, 6);
        Render(sut, () => sut.IsCrossfading);
        Assert.Equal(4.0, sut.LiveMix.IncomingStartSeconds, 2);

        Assert.True(sut.AbortMix(0.5)); // undone: the planned mix is armed again
        Assert.False(sut.LiveMix!.IsRunning);
        Assert.Equal(20.0, sut.LiveMix.OutgoingStartSeconds, 6);
    }

    [Fact]
    public void Player_TheEchoFallbackWithoutPoints_IsShownAtTheEndOfTheTrack()
    {
        using var sut = NewPlayer();
        sut.Play(NewWav(30));
        var next = NewWav(30);
        sut.PreloadNext(next);
        sut.SetPendingTransitionForNext(next, TransitionPresetLibrary.BuildUnreadyFallback(), 128, null, null, "Echo Out", 120);

        Assert.Equal(Automation.EchoOut, sut.LiveMix!.Technique);
        Assert.Equal(22.0, sut.LiveMix.OutgoingStartSeconds, 2); // 4 bars at 120 BPM = 8 s
        Assert.Equal(1.0, sut.LiveMix.IncomingSpeed, 6);          // 6.7 % apart: not tempo-matched
    }

    [Fact]
    public void Player_ClearsTheMix_WhenItIsCancelledStoppedOrGapless()
    {
        using var sut = NewPlayer();
        int changes = 0;
        void Arm()
        {
            sut.Play(NewWav(10));
            var next = NewWav(10);
            sut.PreloadNext(next);
            sut.SetPendingTransitionForNext(next, TransitionPresetLibrary.Build("Blend", durationBarsOverride: 1), 120, 5, 0, "Blend", 120);
            Assert.NotNull(sut.LiveMix);
        }
        sut.LiveMixChanged += (_, _) => Interlocked.Increment(ref changes);

        Arm();
        sut.CancelPreload();
        Assert.Null(sut.LiveMix);
        Assert.Equal(2, changes);

        Arm();
        sut.Stop();
        Assert.Null(sut.LiveMix);

        Arm();
        sut.SetPendingTransitionForNext(_files[^1], null, null); // Mix off: the next track just follows
        Assert.Null(sut.LiveMix);
    }

    private void Render(AudioPlayerService sut, Func<bool> until)
    {
        var buffer = new float[512];
        for (int i = 0; i < 60_000 && !until(); i++) _source!.Read(buffer, 0, buffer.Length);
        Assert.True(until(), "the player never got there");
    }

    private AudioPlayerService NewPlayer()
    {
        var sut = new AudioPlayerService(new AppConfig());
        ((System.Timers.Timer)typeof(AudioPlayerService).GetField("_timer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sut)!).Stop();
        sut.OutputFactory = source => { _source = source; return new SilentOutput(); };
        return sut;
    }

    private string NewWav(double seconds)
    {
        var path = Path.Combine(Path.GetTempPath(), $"orbit-livemix-{Guid.NewGuid():N}.wav");
        using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(8000, 1)))
            writer.WriteSamples(new float[(int)(8000 * seconds)], 0, (int)(8000 * seconds));
        _files.Add(path);
        return path;
    }

    private sealed class SilentOutput : IWavePlayer
    {
        public PlaybackState PlaybackState { get; private set; }
        public float Volume { get; set; } = 1f;
        public WaveFormat OutputWaveFormat => WaveFormat.CreateIeeeFloatWaveFormat(8000, 2);
        public event EventHandler<StoppedEventArgs>? PlaybackStopped { add { } remove { } }
        public void Init(IWaveProvider waveProvider) { }
        public void Play() => PlaybackState = PlaybackState.Playing;
        public void Pause() => PlaybackState = PlaybackState.Paused;
        public void Stop() => PlaybackState = PlaybackState.Stopped;
        public void Dispose() { }
    }

    // ── On the overlay's timeline ────────────────────────────────────────────────────────

    private static LiveMixPlan Mix(string preset, double outStart, double inStart, double seconds) => new()
    {
        IncomingFilePath = "b", OutgoingStartSeconds = outStart, IncomingStartSeconds = inStart, DurationSeconds = seconds,
        OutgoingSpeed = 1.02, IncomingSpeed = 1.04, OutgoingDuration = 300, IncomingDuration = 280, BeatSeconds = 0.5,
        Technique = TransitionPresetLibrary.Build(preset).Type.ToAutomationType(),
        Shape = ShapeOf(TransitionPresetLibrary.Build(preset)),
    };

    [Fact]
    public void Overlay_UsesTheEnginesStartLengthAndSpeeds()
    {
        var overlay = TransitionOverlayModel.FromLiveMix(Mix("Drop Handover", 200, 30, 32));

        Assert.Equal(200, overlay.OutgoingTrackTime(0), 9);
        Assert.Equal(30, overlay.IncomingTrackTime(0), 9);
        Assert.Equal(200 + 10 * 1.02, overlay.OutgoingTrackTime(10), 9);
        Assert.Equal(30 + 10 * 1.04, overlay.IncomingTrackTime(10), 9);
        Assert.Equal(16, overlay.WindowBars);
        Assert.Equal(24, Assert.Single(overlay.Markers).Seconds, 2);
        Assert.Null(overlay.FaderShape); // nothing to drag on a live mix
        Assert.True(overlay.HasBlendZone);
        Assert.False(TransitionOverlayModel.FromLiveMix(Mix("Cut", 200, 30, 2)).HasBlendZone);
    }

    [Fact]
    public void Overlay_MarksBothDrops_OnceWhenTheyLandTogether()
    {
        var mix = Mix("Fade", 200, 30, 32);
        var a = new TrackStructure { Drop1 = 60, Drop2 = 200 + 16 * 1.02 };
        var together = new TrackStructure { Drop1 = 30 + 16 * 1.04 };
        var apart = new TrackStructure { Drop1 = 30 + 20 * 1.04 };

        var one = Assert.Single(TransitionOverlayModel.FromLiveMix(mix, a, together).Markers);
        Assert.Equal("Double drop", one.Label);
        Assert.Equal(16, one.Seconds, 6);
        Assert.Equal(new[] { "Drop out", "Drop in" }, TransitionOverlayModel.FromLiveMix(mix, a, apart).Markers.Select(m => m.Label));
        Assert.Empty(TransitionOverlayModel.FromLiveMix(mix, null, new TrackStructure { Drop1 = 200 }).Markers);
    }
}
