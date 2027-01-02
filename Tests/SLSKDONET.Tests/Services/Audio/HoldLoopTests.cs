using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NAudio.Wave;
using SLSKDONET.Engine.Transitions;
using SLSKDONET.Models.Timeline;
using SLSKDONET.Services;
using SLSKDONET.Services.Audio;
using SLSKDONET.Services.Timeline;
using Xunit;

namespace SLSKDONET.Tests.Services.Audio;

/// <summary>
/// CM3: a loop that holds the outgoing track, before or during the mix. The playing file has a click on every
/// bar (120 BPM, so every 2 s), each a little louder than the last: the rendered sound tells which bar
/// played when.
/// </summary>
public sealed class HoldLoopTests : IDisposable
{
    private const int Rate = 8000;
    private const double Bar = 2;
    private readonly List<string> _files = new();
    private readonly List<float> _out = new();
    private ISampleProvider _source = null!;

    [Fact]
    public void PlayedAndTrackTime_GoRoundWithTheLoop()
    {
        var loop = new HoldLoopSpan(10, 14, 2);
        Assert.Equal(8, loop.Extra);
        Assert.Equal([9, 13.5, 10, 13, 10, 14, 20], new[] { 9, 13.5, 14, 17, 18, 22, 28 }.Select(loop.TrackTime));
        Assert.Equal([9, 13, 22, 28], new[] { 9.0, 13, 14, 20 }.Select(loop.PlayedTime));
    }

    [Theory]
    [InlineData(HoldLoopPlacement.Before, 4, 12.0, 20.0)]
    [InlineData(HoldLoopPlacement.During, 4, 28.0, 36.0)]
    [InlineData(HoldLoopPlacement.During, 16, null, null)] // longer than the mix itself
    [InlineData(HoldLoopPlacement.Before, 16, null, null)] // longer than what plays before it
    public void TheLoop_FollowsTheMixPoint_OrIsLeftOutWhenItDoesNotFit(HoldLoopPlacement where, int bars, double? start, double? end)
    {
        var span = new HoldLoopSettings(where, bars, 1).Resolve(20, 16, 120, 100);
        Assert.Equal(start, span?.Start);
        Assert.Equal(end, span?.End);
    }

    [Fact]
    public void ASavedLoop_KeepsItsPlace_AndMayNotCrossTheMixPoint()
    {
        Assert.Equal(new HoldLoopSpan(5, 9, 2), new HoldLoopSettings(HoldLoopPlacement.Before, 4, 2, 5, 9).Resolve(20, 16, 120, 100));
        Assert.Null(new HoldLoopSettings(HoldLoopPlacement.Before, 4, 2, 18, 22).Resolve(20, 16, 120, 100));
        Assert.Null(new HoldLoopSettings(HoldLoopPlacement.During, 4, 2, 18, 22).Resolve(20, 16, 120, 100));
    }

    /// <summary>Every pass is the same to the sample, whatever the size of the reads, and the track goes on where the loop ends.</summary>
    [Theory]
    [InlineData(512)]
    [InlineData(977)]
    [InlineData(40_000)]
    public void EveryPassIsTheSame_AndNothingIsLostAfterwards(int frames)
    {
        var ramp = new Ramp(20_000);
        var hold = new HoldLoopSampleProvider(ramp, () => 0);
        hold.Set(new HoldLoopSpan(0.5, 1.0, 2)); // frames 4000 to 8000
        var all = new List<float>();
        var buffer = new float[frames * 2];
        for (int read; (read = hold.Read(buffer, 0, buffer.Length)) > 0;) all.AddRange(buffer.Take(read).Where((_, i) => i % 2 == 0));

        Assert.Equal(20_000 + 8_000, all.Count);
        // Only the last frames before a jump differ: they blend into what comes before the loop.
        int seam = HoldLoopSampleProvider.SeamFrames;
        Assert.Equal(Enumerable.Range(0, 8000 - seam).Select(i => (float)i), all.Take(8000 - seam));
        Assert.Equal(Enumerable.Range(4000, 4000 - seam).Select(i => (float)i), all.Skip(8000).Take(4000 - seam));
        Assert.Equal(3999f, all[7999]);
        Assert.Equal(3999f, all[11_999]);
        Assert.Equal(Enumerable.Range(4000, 16_000).Select(i => (float)i), all.Skip(12_000));
        Assert.False(hold.IsArmed);
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.05)]
    public void BeforeTheMix_TheBarRepeats_AndTheNextTrackComesInLater(double pitch)
    {
        using var sut = NewPlayer();
        sut.Pitch = pitch;
        sut.Play(Bars(60), fileBpm: 120);
        Arm(sut, Silent(40), 20, new HoldLoopSettings(HoldLoopPlacement.Before, 1, 3));
        Render(() => sut.LiveMix?.IsRunning == true, 40);

        Assert.Equal((20 + 3 * Bar) / pitch, _out.Count / (double)Rate, 2);
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 9, 9, 9], BarsHeard(pitch).Take(13));
        Assert.Equal(2 * Bar / pitch, sut.LiveMix!.DurationSeconds, 3); // the mix itself is as long as ever
    }

    [Fact]
    public void DuringTheMix_TheOutgoingTrackStopsLater_AndTheNextOneIsFurtherOn()
    {
        using var sut = NewPlayer();
        sut.Play(Bars(60), fileBpm: 120);
        Arm(sut, Silent(60), 20, new HoldLoopSettings(HoldLoopPlacement.During, 1, 3));
        Render(() => sut.LiveMix?.IsRunning == true, 30);
        Assert.Equal(20, _out.Count / (double)Rate, 2);
        Assert.Equal((2 + 3) * Bar, sut.LiveMix!.DurationSeconds, 3);
        Render(() => sut.LiveMix is null, 20);

        Assert.Equal(20 + 5 * Bar, _out.Count / (double)Rate, 1);
        // The next track plays on by itself, five bars in: that is where a third track has to count from.
        Assert.Equal(5 * Bar, sut.Time / 1000.0, 0);
    }

    [Fact]
    public void ThePositionShown_GoesRoundWithTheLoop()
    {
        using var sut = NewPlayer();
        sut.Play(Bars(60), fileBpm: 120);
        Arm(sut, Silent(40), 20, new HoldLoopSettings(HoldLoopPlacement.Before, 1, 3));
        RenderSeconds(25); // 18-20 plays, then 18-20, 18-20, and one second of the third repeat
        Assert.InRange(sut.Time / 1000.0, 18.9, 19.4);
        Assert.InRange(sut.Position * 60, 18.9, 19.4);
    }

    [Fact]
    public void SeekingPastTheLoop_MixesAtTheMixPoint_AndSeekingBackPlaysItAgain()
    {
        using var sut = NewPlayer();
        sut.Play(Bars(60), fileBpm: 120);
        Arm(sut, Silent(40), 20, new HoldLoopSettings(HoldLoopPlacement.Before, 1, 3));
        sut.Position = 19f / 60;
        Assert.Null(sut.LiveMix!.Loop);
        sut.Position = 10f / 60;
        Assert.NotNull(sut.LiveMix!.Loop);
        Render(() => sut.LiveMix?.IsRunning == true, 40);
        Assert.Equal(10 + 3 * Bar, _out.Count / (double)Rate, 1);
    }

    [Fact]
    public void TakingTheLoopAway_WhileItRuns_FinishesThePassAndMixes()
    {
        using var sut = NewPlayer();
        sut.Play(Bars(60), fileBpm: 120);
        var next = Silent(40);
        Arm(sut, next, 20, new HoldLoopSettings(HoldLoopPlacement.Before, 1, 8));
        RenderSeconds(21); // in the first repeat
        sut.SetPendingTransitionForNext(next, Transition(null), 120, 20, 0, "Blend", 120);
        Render(() => sut.LiveMix?.IsRunning == true, 30);
        Assert.Equal(20 + Bar, _out.Count / (double)Rate, 1);
    }

    /// <summary>
    /// Three tracks in a row. The loop makes the first mix end ten bars into track 2, where its own mix-out was
    /// planned on bar 6: the second mix waits a phrase instead of starting on top of the first.
    /// </summary>
    [Fact]
    public void TheThirdTrack_WaitsForTheLongerFirstMix()
    {
        using var sut = NewPlayer();
        sut.Play(Bars(60), fileBpm: 120);
        Arm(sut, Bars(80), 20, new HoldLoopSettings(HoldLoopPlacement.During, 1, 8)); // ends 2 + 8 bars into track 2
        Render(() => sut.LiveMix?.IsRunning == true, 30);
        Render(() => sut.LiveMix is null, 40);

        Arm(sut, Silent(40), 6 * Bar, null);
        Assert.Equal(14 * Bar, sut.ScheduledMixStartSeconds!.Value, 2);
        Assert.False(sut.LiveMix!.IsRunning);
        double now = sut.Time / 1000.0;
        int from = _out.Count;
        Render(() => sut.LiveMix?.IsRunning == true, 20);
        Assert.Equal(14 * Bar - now, (_out.Count - from) / (double)Rate, 1);
    }

    [Theory]
    [InlineData(40, 20, 40.0)]   // room enough: nothing moves
    [InlineData(20, 21, 36.0)]   // one phrase (8 bars of 2 s) later
    [InlineData(20, 50, 52.0)]   // two phrases
    [InlineData(20, 58, 60.0)]   // no phrase fits before the end: a bar
    [InlineData(20, 61, null)] // no room at all
    public void StartAfterPreviousMix_KeepsThePhrase(double planned, double mixedIn, double? expected) =>
        Assert.Equal(expected, AudioPlayerService.StartAfterPreviousMix(planned, mixedIn, 120, 60, at => at));

    /// <summary>Found in the app: a 48-bar mix out of a track with 14 bars left started at once, and that track
    /// ended before the bass had changed hands. It echoes out on its last phrase now.</summary>
    [Fact]
    public void AThirdTrackWhoseMixNoLongerFits_ComesInOnAShortEchoOut()
    {
        using var sut = NewPlayer();
        sut.Play(Bars(60), fileBpm: 120);
        Arm(sut, Bars(48), 20, new HoldLoopSettings(HoldLoopPlacement.During, 1, 8)); // track 2 is 24 bars, 10 of them mixed in
        Render(() => sut.LiveMix?.IsRunning == true, 30);
        Render(() => sut.LiveMix is null, 40);

        var third = Silent(60);
        sut.PreloadNext(third);
        sut.SetPendingTransitionForNext(third, TransitionPresetLibrary.Build("Drop Sync", durationBarsOverride: 16), 120, 4 * Bar, 0, "Drop Sync", 120);
        Assert.Equal("EchoOut", sut.LiveMix!.PresetName);
        Assert.Equal(20 * Bar, sut.ScheduledMixStartSeconds!.Value, 2); // bar 4 and two phrases on; four bars are left
        Assert.Equal(4 * Bar, sut.ScheduledMixDurationSeconds!.Value, 2);

        sut.Position = 1f / 48; // back by hand: the planned mix fits again
        Assert.Equal("Drop Sync", sut.LiveMix!.PresetName);
        Assert.Equal(4 * Bar, sut.ScheduledMixStartSeconds!.Value, 2);
    }

    /// <summary>The position shown behind a delayed (Bluetooth) output goes round with the loop too.</summary>
    [Fact]
    public void WhatADelayedOutputStillPlays_IsFoundInsideTheLoop()
    {
        var ramp = new Ramp(200_000);
        var hold = new HoldLoopSampleProvider(ramp, () => ramp.Frames / (double)Rate);
        hold.Set(new HoldLoopSpan(2, 4, 2));
        hold.Read(new float[2 * Rate * 9], 0, 2 * Rate * 9); // 4 s, 2 × 2 s, then 1 s on
        Assert.Equal(9, hold.PlayedSeconds, 6);
        Assert.Equal([5, 3.9, 2.1, 3.9, 1], new[] { 9, 7.9, 6.1, 5.9, 1 }.Select(t => Math.Round(hold.TrackTimeAt(t), 6)));
    }

    /// <summary>With a double drop the next track and the bass swap keep their moment; only the outgoing fader waits.</summary>
    [Fact]
    public void DuringADoubleDrop_TheBassSwapStaysOnTheDrop()
    {
        var model = new PlaylistTrackTransition { PresetName = "Drop Sync", Type = SLSKDONET.Models.Timeline.TransitionType.EqSwap, DurationBars = 16, }.ToTransitionModel();
        ScheduledMixTransition Plan(long held) => new()
        {
            Incoming = null!, StartFrame = 0, DurationFrames = 16_000 + held, HeldFrames = held, DurationSeconds = 1,
            Region = AutoMixBusSampleProvider.BuildRegion(model, 16_000 + held),
        };
        var plain = AutoMixBusSampleProvider.SampleShape(Plan(0));
        var held = AutoMixBusSampleProvider.SampleShape(Plan(8_000));

        Assert.Equal(plain.Handovers.Single().Share * 16_000, held.Handovers.Single().Share * 24_000, 0);
        float At(MixShape shape, bool outgoing, double frame, double total) =>
            (outgoing ? shape.OutgoingGain : shape.IncomingGain)[(int)Math.Round(frame / total * 128)];
        double swap = plain.Handovers.Single().Share * 16_000;
        Assert.Equal(At(plain, true, swap - 500, 16_000), At(held, true, swap + 7_000, 24_000), 2); // still at full level
        Assert.Equal(1f, At(held, false, swap + 500, 24_000), 2);
        Assert.InRange(held.OutgoingGain[^1], 0f, 0.05f);
    }

    /// <summary>The preview is rendered by other code than the player drives; what is heard must be the same.</summary>
    [Theory]
    [InlineData(HoldLoopPlacement.Before)]
    [InlineData(HoldLoopPlacement.During)]
    public async Task ThePreview_SoundsLikePlayback(HoldLoopPlacement where)
    {
        string playing = Bars(60), next = Bars(60);
        var loop = new HoldLoopSettings(where, 1, 3);
        using var sut = NewPlayer();
        sut.Play(playing, fileBpm: 120);
        Arm(sut, next, 20, loop);
        RenderSeconds(40);

        var service = new SurgicalProcessingService(NullLogger<SurgicalProcessingService>.Instance,
            new StemCacheService(NullLogger<StemCacheService>.Instance));
        var path = await service.RenderTransitionPreviewAsync(playing, 20, next, 0, Transition(loop), 120, default, 10, 8);
        _files.Add(path);
        using var reader = new AudioFileReader(path);
        var preview = new float[(int)(reader.TotalTime.TotalSeconds * Rate) * 2];
        int read = reader.ToSampleProvider().Read(preview, 0, preview.Length) / 2;

        Assert.Equal(10 + (2 + 3) * Bar + 8, read / (double)Rate, 2);
        double gain = _out.Max() / preview.Max(); // the player leaves headroom
        for (int i = 0; i < read; i++)
        {
            float live = _out[10 * Rate + i], heard = (float)(preview[i * 2] * gain);
            Assert.True(Math.Abs(live - heard) < 0.02, $"{i / (double)Rate:0.000} s: played {live:0.000}, preview {heard:0.000}");
        }
    }

    private List<int> BarsHeard(double pitch)
    {
        var bars = new List<int>();
        // Clicks are 0.10, 0.11, 0.12, â€¦ before the deck's own gain; the first tells that gain.
        double first = 0;
        int gap = (int)(Bar / pitch * Rate / 2);
        for (int i = 0; i < _out.Count; i++)
        {
            if (_out[i] < 0.02) continue;
            if (i + 24 > _out.Count) break;
            double peak = _out.GetRange(i + 12, 12).Average(); // resampling overshoots at the edges of a pulse
            if (first == 0) first = peak;
            bars.Add((int)Math.Round((peak / first * 0.10 - 0.10) / 0.01));
            i += gap;
        }
        return bars;
    }

    private void RenderSeconds(double seconds) { int end = _out.Count + (int)(seconds * Rate); Render(() => _out.Count >= end, seconds + 1); }

    private void Render(Func<bool> done, double maxSeconds)
    {
        var buffer = new float[2 * 8];
        int end = _out.Count + (int)(maxSeconds * Rate);
        while (_out.Count < end && !done())
        {
            _source.Read(buffer, 0, buffer.Length);
            for (int i = 0; i < buffer.Length; i += 2) _out.Add(buffer[i]);
        }
    }

    private static TransitionModel Transition(HoldLoopSettings? loop)
    {
        var model = TransitionPresetLibrary.Build("Fade", durationBarsOverride: 2);
        model.HoldLoop = loop;
        return model;
    }

    private void Arm(AudioPlayerService sut, string next, double mixOut, HoldLoopSettings? loop)
    {
        sut.PreloadNext(next);
        sut.SetPendingTransitionForNext(next, Transition(loop), 120, mixOut, 0, "Fade", 120);
    }

    private AudioPlayerService NewPlayer()
    {
        var output = new Mock<IWavePlayer>();
        output.SetupGet(o => o.PlaybackState).Returns(PlaybackState.Playing);
        return new AudioPlayerService(new SLSKDONET.Configuration.AppConfig())
        {
            OutputFactory = source => { _source = source; return output.Object; },
            PreferredSampleRateOverride = () => Rate,
            CrossfadeEnabled = true,
        };
    }

    private string Silent(double seconds) => Write(seconds, _ => 0f);

    /// <summary>A 5 ms pulse on every bar line, 0.10 loud on the first and 0.01 more on each next one.</summary>
    private string Bars(double seconds) => Write(seconds, i => i % (int)(Bar * Rate) < 40 ? 0.10f + 0.01f * (i / (int)(Bar * Rate)) : 0f);

    private string Write(double seconds, Func<int, float> sample)
    {
        var path = Path.Combine(Path.GetTempPath(), $"holdloop-{Guid.NewGuid():N}.wav");
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1));
        for (int i = 0; i < (int)(seconds * Rate); i++) writer.WriteSample(sample(i));
        _files.Add(path);
        return path;
    }

    /// <summary>Every frame has its own number as its value.</summary>
    private sealed class Ramp(int frames) : ISampleProvider
    {
        private int _at;
        public int Frames => _at;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2);
        public int Read(float[] buffer, int offset, int count)
        {
            int n = Math.Min(count / 2, frames - _at);
            for (int i = 0; i < n; i++, _at++) buffer[offset + i * 2] = buffer[offset + i * 2 + 1] = _at;
            return n * 2;
        }
    }

    public void Dispose()
    {
        foreach (var file in _files) if (File.Exists(file)) File.Delete(file);
    }
}
