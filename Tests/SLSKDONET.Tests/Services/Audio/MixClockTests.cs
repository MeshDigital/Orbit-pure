using System;
using System.Collections.Generic;
using System.IO;
using Moq;
using NAudio.Wave;
using SLSKDONET.Services;
using SLSKDONET.Services.Audio;
using SLSKDONET.Services.Timeline;
using Xunit;

namespace SLSKDONET.Tests.Services.Audio;

/// <summary>
/// Accuracy plan AC2: a mix starts where it was planned in the playing track, whatever the speed did on
/// the way there. The playing file has one click, at its mix-out point, so in the rendered sound
/// the mix has to begin where the click is heard.
/// </summary>
public sealed class MixClockTests : IDisposable
{
    private const int Rate = 8000;
    private const double ToleranceMs = 5;
    private readonly List<string> _files = new();
    private readonly List<float> _out = new();
    private ISampleProvider _source = null!;

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.05)]
    [InlineData(0.94)]
    public void APitchChangeOnTheWay_DoesNotMoveTheMix(double pitch)
    {
        using var sut = NewPlayer();
        sut.Play(Clicks(60, 30), fileBpm: 120);
        Arm(sut, Silent(40), outBpm: 120, inBpm: 120, mixOut: 30, mixIn: 0);
        RenderSeconds(12);
        sut.Pitch = pitch;
        AssertMixStartsOnTheClick(sut, 30 - 12);
    }

    [Fact]
    public void ThirdTrack_StartsOnTime_AfterTheTempoGlidesBack()
    {
        using var sut = NewPlayer();
        sut.Play(Clicks(30, 5), fileBpm: 174);
        var second = Clicks(90, 60);
        Arm(sut, second, outBpm: 174, inBpm: 168, mixOut: 5, mixIn: 0);
        RenderUntil(() => sut.LiveMix?.IsRunning == true, 10);
        RenderUntil(() => sut.LiveMix is null, 20);          // the second track is on, 3.6 % fast
        RenderSeconds(8);                                    // halfway through the glide back

        Arm(sut, Silent(40), outBpm: 168, inBpm: 168, mixOut: 60, mixIn: 0);
        AssertMixStartsOnTheClick(sut, 60);
    }

    [Fact]
    public void AMixPlannedDuringTheGlide_LastsItsFullNumberOfBars()
    {
        var deck = new MixBusDeck { Source = Silence(), Gain = new(Silence()), GetSpeed = () => 1.0 };
        double speed = 1.04;
        var playing = new MixBusDeck { Source = Silence(), Gain = new(Silence()), GetSpeed = () => speed };
        var bus = new AutoMixBusSampleProvider(Rate);
        bus.SetActiveDeck(playing);
        ScheduledMixTransition? started = null;
        bus.TransitionStarted += t => started = t;
        bus.ScheduleTransition(new ScheduledMixTransition
        {
            Incoming = deck, StartFrame = 0, StartSourceSeconds = 1, DurationFrames = 10_000, DurationSeconds = 1.25,
            BeatDurationSeconds = 0.5, PlannedSpeed = 1.04,
        });
        speed = 1.0;
        bus.Read(new float[Rate * 4], 0, Rate * 4);
        Assert.Equal(Rate, bus.TransitionStartFrame);
        Assert.Equal(10_400, started!.DurationFrames);
        Assert.Equal(1.3, started.DurationSeconds, 6);
        Assert.Equal(0.52, started.BeatDurationSeconds, 6);
    }

    private void AssertMixStartsOnTheClick(AudioPlayerService sut, double withinSeconds)
    {
        int from = _out.Count;
        RenderUntil(() => sut.LiveMix?.IsRunning == true, withinSeconds * 1.2 + 5);
        Assert.True(sut.LiveMix?.IsRunning == true, "the mix never started");
        int started = _out.Count;
        RenderSeconds(4);

        double offsetMs = (started - Peak(from, _out.Count)) * 1000.0 / Rate;
        Assert.True(Math.Abs(offsetMs) <= ToleranceMs, $"the mix started {offsetMs:0.0} ms from its place");
    }

    private int Peak(int from, int to)
    {
        int best = from;
        for (int i = from; i < to; i++) if (Math.Abs(_out[i]) > Math.Abs(_out[best])) best = i;
        return best;
    }

    private void RenderSeconds(double seconds) { int end = _out.Count + (int)(seconds * Rate); RenderUntil(() => _out.Count >= end, seconds + 1); }

    private void RenderUntil(Func<bool> done, double maxSeconds)
    {
        var buffer = new float[2 * 8]; // 1 ms, so the output time of each event is known
        int end = _out.Count + (int)(maxSeconds * Rate);
        while (_out.Count < end && !done())
        {
            _source.Read(buffer, 0, buffer.Length);
            for (int i = 0; i < buffer.Length; i += 2) _out.Add(buffer[i]);
        }
    }

    private void Arm(AudioPlayerService sut, string next, double outBpm, double inBpm, double mixOut, double mixIn)
    {
        sut.PreloadNext(next);
        sut.SetPendingTransitionForNext(next, TransitionPresetLibrary.Build("Blend", durationBarsOverride: 1), inBpm, mixOut, mixIn, "Blend", outBpm);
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

    private static ISampleProvider Silence() => new NAudio.Wave.SampleProviders.SignalGenerator(Rate, 2) { Gain = 0 };

    private string Silent(double seconds) => Clicks(seconds, seconds);

    private string Clicks(double seconds, double at)
    {
        var path = Path.Combine(Path.GetTempPath(), $"mixclock-{Guid.NewGuid():N}.wav");
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1));
        int click = (int)(at * Rate);
        for (int i = 0; i < (int)(seconds * Rate); i++) writer.WriteSample(i >= click && i < click + 4 ? 0.9f : 0f);
        _files.Add(path);
        return path;
    }

    public void Dispose()
    {
        foreach (var file in _files) if (File.Exists(file)) File.Delete(file);
    }
}
