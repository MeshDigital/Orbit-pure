using System.Collections.Generic;
using System.Linq;
using SLSKDONET.Engine.Transitions;
using SLSKDONET.Services.AudioAnalysis;
using SLSKDONET.Services.Timeline;
using Xunit;

namespace SLSKDONET.Tests.Services.AudioAnalysis;

/// <summary>
/// #910 DD2: some tracks kept the beat tracker's raw ticks as their grid, with a frame-quantised
/// value (172.27) as BPM. Syncing the next track to that BPM slid an eighth of a beat apart within
/// 16 bars on 1.9 % of a real library's mixes. Such a grid must not be beat-matched.
/// </summary>
public sealed class GridHoldsBpmTests
{
    private static List<double> Even(double bpm, int beats = 400, double start = 0.05) =>
        Enumerable.Range(0, beats).Select(i => start + i * 60.0 / bpm).ToList();

    /// <summary>Raw Essentia ticks for a steady 174 BPM track: each one on a 512-sample frame (11.6 ms) at 44.1 kHz.</summary>
    private static List<double> RawQuantised(double bpm, int beats = 400)
    {
        const double frame = 512.0 / 44100.0;
        return Even(bpm, beats).Select(t => System.Math.Round(t / frame) * frame).ToList();
    }

    [Fact]
    public void AnEvenGrid_HoldsItsBpm_AndHalfOrDoubleTime()
    {
        Assert.True(BeatGridFitter.HoldsBpm(Even(174), 174));
        Assert.True(BeatGridFitter.HoldsBpm(Even(87), 174));
        Assert.True(BeatGridFitter.HoldsBpm(Even(174), 87));
    }

    [Fact]
    public void RawQuantisedTicks_StoredWithAFrameValueAsBpm_DoNotHoldIt()
    {
        var raw = RawQuantised(174);
        Assert.False(BeatGridFitter.HoldsBpm(raw, 172.27));
        // The same ticks against a BPM they're not spaced at either.
        Assert.False(BeatGridFitter.HoldsBpm(Even(174), 172.27));
    }

    [Fact]
    public void AShortGrid_IsNotJudged()
    {
        Assert.True(BeatGridFitter.HoldsBpm(new[] { 0.0, 0.345, 0.690, 1.034 }, 172.27));
    }

    [Fact]
    public void APairWithAGridOffItsBpm_FallsBackToTheEchoOut()
    {
        var good = new TrackStructure { DurationSeconds = 300, Bpm = 174, BeatGrid = Even(174) };
        var raw = new TrackStructure { DurationSeconds = 300, Bpm = 172.27, BeatGrid = RawQuantised(174) };

        Assert.False(TransitionPresetLibrary.RequiresUnreadyFallback(good, good));
        Assert.True(TransitionPresetLibrary.RequiresUnreadyFallback(good, raw));
        Assert.True(TransitionPresetLibrary.RequiresUnreadyFallback(raw, good));
    }
}
