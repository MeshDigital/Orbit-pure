using System;
using System.Linq;
using SLSKDONET.Services.Audio;
using Xunit;

namespace SLSKDONET.Tests.Services.Audio;

/// <summary>
/// Regression coverage for a real, live-verified bug: the Mix editor's "Wave" and "Melt" presets
/// (WaveDuck/EchoOut) had no case in TransitionEngine.CalculateAutomation, so both fell through to
/// the same plain-crossfade math as "Fade"/"Auto" — the waveform overlay curve AND the actual live
/// playback gain (AudioPlayerService.AdvanceCrossfade) were indistinguishable across presets,
/// exactly matching the report "the buttons dont all work ... there is no difference."
/// </summary>
public class TransitionEngineAutomationTests
{
    private const int SamplePoints = 1000;

    private static TransitionRegion MakeRegion(TransitionType type) => new()
    {
        OutgoingTrackId = "A",
        IncomingTrackId = "B",
        StartSample = 0,
        EndSample = SamplePoints,
        Type = type,
        Curve = TransitionCurve.SCurve,
    };

    /// <summary>
    /// Drop Handover as asked for: the incoming track is audible from its first beat at 85 % with
    /// no bass, rises to full after half the window, takes the bass three quarters in, and the
    /// outgoing track keeps full level until the window ends on the incoming drop.
    /// </summary>
    [Theory]
    [InlineData(0.00, 0.85f, 0f, 1f, 1f)]
    [InlineData(0.25, 0.85f, 0f, 1f, 1f)]
    [InlineData(0.49, 0.85f, 0f, 1f, 1f)]
    [InlineData(0.74, -1f, 0f, 1f, 1f)]   // rising, bass not swapped yet
    [InlineData(0.75, 1.00f, 1f, 0f, 1f)] // bass swapped, full level
    [InlineData(0.99, 1.00f, 1f, 0f, 1f)] // outgoing still at full level just before the drop
    public void DropHandover_IncomingAudibleWithoutBass_ThenLouder_ThenBassSwap_OutgoingFullUntilTheDrop(
        double progress, float incomingGain, float incomingLow, float outgoingLow, float outgoingGain)
    {
        var engine = new TransitionEngine();
        var region = MakeRegion(TransitionType.EqSwap);
        region.EqConfig = new EqBandSwapConfig { SwapLow = true, HardLowSwap = true, DropHandoverShape = true };

        var a = engine.CalculateAutomation(region, (long)Math.Round(progress * SamplePoints));

        if (incomingGain >= 0) Assert.Equal(incomingGain, a.IncomingGain, 3);
        else Assert.InRange(a.IncomingGain, 0.85f, 1.0f);
        Assert.Equal(incomingLow, a.IncomingLowGain);
        Assert.Equal(outgoingLow, a.OutgoingLowGain);
        Assert.Equal(outgoingGain, a.OutgoingGain);
        Assert.Equal(1f, a.IncomingMidGain);
        Assert.Equal(1f, a.IncomingHighGain);
    }

    [Theory]
    [InlineData(0.60, false)]
    [InlineData(0.66, false)]
    [InlineData(0.67, true)]   // 32 of 48 bars: the incoming drop
    [InlineData(0.90, true)]
    public void HardBassSwap_AtTheGivenPoint_NotTheMidpoint(double progress, bool swapped)
    {
        var engine = new TransitionEngine();
        var region = MakeRegion(TransitionType.EqSwap);
        region.EqConfig = new EqBandSwapConfig { SwapLow = true, HardLowSwap = true, HardLowSwapPoint = 32.0 / 48.0 };

        var a = engine.CalculateAutomation(region, (long)Math.Round(progress * SamplePoints));

        Assert.Equal(swapped ? 1f : 0f, a.IncomingLowGain);
        Assert.Equal(swapped ? 0f : 1f, a.OutgoingLowGain);
    }

    [Fact]
    public void DropHandover_IncomingRisesSmoothly_NeverDips()
    {
        var engine = new TransitionEngine();
        var region = MakeRegion(TransitionType.EqSwap);
        region.EqConfig = new EqBandSwapConfig { SwapLow = true, HardLowSwap = true, DropHandoverShape = true };

        var curve = Enumerable.Range(0, SamplePoints).Select(i => engine.CalculateAutomation(region, i).IncomingGain).ToArray();

        for (int i = 1; i < curve.Length; i++)
            Assert.True(curve[i] >= curve[i - 1] - 1e-6, $"Incoming gain dipped at {i}: {curve[i - 1]} -> {curve[i]}");
        Assert.Equal(0.85f, curve[0], 3);
        Assert.Equal(1.0f, curve[^1], 3);
    }

    /// <summary>
    /// Drop Sync and Rolling ran a crossfade across the whole window, so track A faded from the first
    /// bar of the run-up while B was still a quiet build. The mix went thin until B's drop ("A is
    /// minimised and we wait for track 2 to make up"). Now A stays at full level until the drops,
    /// the bass swaps on the drop, and A fades only over the bars after it.
    /// </summary>
    [Theory]
    [InlineData("Drop Sync", 48, 32.0 / 48.0)] // 32-bar run-up + 16 after
    [InlineData("Drop Sync", 32, 0.5)]         // 16 + 16
    [InlineData("Rolling", 48, 32.0 / 48.0)]
    public void DropSync_KeepsTrackAAtFullUntilTheDrop_ThenFadesItAfter(string preset, int bars, double drop)
    {
        var model = SLSKDONET.Services.Timeline.TransitionPresetLibrary.Build(preset, durationBarsOverride: bars);
        var region = AutoMixBusSampleProvider.BuildRegion(model, SamplePoints);
        var engine = new TransitionEngine();
        int dropSample = (int)Math.Ceiling(drop * SamplePoints);

        for (int i = 0; i < dropSample; i++)
        {
            var a = engine.CalculateAutomation(region, i);
            Assert.True(a.OutgoingGain == 1f, $"A dipped to {a.OutgoingGain} at {i}/{SamplePoints}, before the drop");
            Assert.Equal(1f, a.OutgoingLowGain);
            Assert.Equal(0f, a.IncomingLowGain);
            Assert.InRange(a.IncomingGain, 0.85f, 1f);
        }

        var onDrop = engine.CalculateAutomation(region, dropSample);
        Assert.Equal(1f, onDrop.IncomingGain, 3);
        Assert.Equal(1f, onDrop.IncomingLowGain);
        Assert.Equal(0f, onDrop.OutgoingLowGain);

        var outCurve = Enumerable.Range(dropSample, SamplePoints - dropSample)
            .Select(i => engine.CalculateAutomation(region, i).OutgoingGain).ToArray();
        for (int i = 1; i < outCurve.Length; i++)
            Assert.True(outCurve[i] <= outCurve[i - 1] + 1e-6, $"A came back up after the drop at {i}");
        Assert.True(outCurve[^1] < 0.05f, $"A should be gone by the end, was {outCurve[^1]}");
    }

    [Fact]
    public void DropHandover_FromThePresetLibrary_IsUnchanged()
    {
        var model = SLSKDONET.Services.Timeline.TransitionPresetLibrary.Build("Drop Handover");
        var engine = new TransitionEngine();
        var shaped = AutoMixBusSampleProvider.BuildRegion(model, SamplePoints);
        var flagOnly = MakeRegion(TransitionType.EqSwap);
        flagOnly.EqConfig = new EqBandSwapConfig { SwapLow = true, HardLowSwap = true, DropHandoverShape = true };

        for (int i = 0; i < SamplePoints; i += 7)
        {
            var a = engine.CalculateAutomation(shaped, i);
            var b = engine.CalculateAutomation(flagOnly, i);
            Assert.Equal(b.OutgoingGain, a.OutgoingGain, 5);
            Assert.Equal(b.IncomingGain, a.IncomingGain, 5);
            Assert.Equal(b.IncomingLowGain, a.IncomingLowGain);
        }
    }

    [Fact]
    public void WaveDuck_ProducesRhythmicDips_DistinctFromCrossfade()
    {
        var engine = new TransitionEngine();
        var crossfadeRegion = MakeRegion(TransitionType.Crossfade);
        var waveRegion = MakeRegion(TransitionType.WaveDuck);

        var crossfadeCurve = Enumerable.Range(0, SamplePoints)
            .Select(i => engine.CalculateAutomation(crossfadeRegion, i).OutgoingGain).ToArray();
        var waveCurve = Enumerable.Range(0, SamplePoints)
            .Select(i => engine.CalculateAutomation(waveRegion, i).OutgoingGain).ToArray();

        // Not just a scaled/shifted copy of the crossfade curve — meaningfully different shape.
        double maxAbsDiff = crossfadeCurve.Zip(waveCurve, (a, b) => Math.Abs(a - b)).Max();
        Assert.True(maxAbsDiff > 0.05, $"WaveDuck curve should visibly diverge from Crossfade; max diff was {maxAbsDiff}");

        // The duck pulses should produce more direction changes (local dips) than a smooth taper.
        int waveDirectionChanges = CountDirectionChanges(waveCurve);
        int crossfadeDirectionChanges = CountDirectionChanges(crossfadeCurve);
        Assert.True(waveDirectionChanges > crossfadeDirectionChanges,
            $"WaveDuck should show more rhythmic dips ({waveDirectionChanges}) than the smooth Crossfade taper ({crossfadeDirectionChanges}).");
    }

    [Fact]
    public void EchoOut_ProducesScallopedDecay_DistinctFromCrossfade()
    {
        var engine = new TransitionEngine();
        var crossfadeRegion = MakeRegion(TransitionType.Crossfade);
        var echoRegion = MakeRegion(TransitionType.EchoOut);

        var crossfadeCurve = Enumerable.Range(0, SamplePoints)
            .Select(i => engine.CalculateAutomation(crossfadeRegion, i).OutgoingGain).ToArray();
        var echoCurve = Enumerable.Range(0, SamplePoints)
            .Select(i => engine.CalculateAutomation(echoRegion, i).OutgoingGain).ToArray();

        double maxAbsDiff = crossfadeCurve.Zip(echoCurve, (a, b) => Math.Abs(a - b)).Max();
        Assert.True(maxAbsDiff > 0.05, $"EchoOut curve should visibly diverge from Crossfade; max diff was {maxAbsDiff}");

        int echoDirectionChanges = CountDirectionChanges(echoCurve);
        int crossfadeDirectionChanges = CountDirectionChanges(crossfadeCurve);
        Assert.True(echoDirectionChanges > crossfadeDirectionChanges,
            $"EchoOut's tap dips should show more direction changes ({echoDirectionChanges}) than the smooth Crossfade taper ({crossfadeDirectionChanges}).");
    }

    [Fact]
    public void WaveDuck_And_EchoOut_AreDistinctFromEachOther()
    {
        var engine = new TransitionEngine();
        var waveRegion = MakeRegion(TransitionType.WaveDuck);
        var echoRegion = MakeRegion(TransitionType.EchoOut);

        var waveCurve = Enumerable.Range(0, SamplePoints)
            .Select(i => engine.CalculateAutomation(waveRegion, i).OutgoingGain).ToArray();
        var echoCurve = Enumerable.Range(0, SamplePoints)
            .Select(i => engine.CalculateAutomation(echoRegion, i).OutgoingGain).ToArray();

        double maxAbsDiff = waveCurve.Zip(echoCurve, (a, b) => Math.Abs(a - b)).Max();
        Assert.True(maxAbsDiff > 0.05, $"WaveDuck and EchoOut should not collapse to the same curve; max diff was {maxAbsDiff}");
    }

    [Theory]
    [InlineData(TransitionType.WaveDuck)]
    [InlineData(TransitionType.EchoOut)]
    public void NewCurves_StayWithinSafeGainBounds(TransitionType type)
    {
        var engine = new TransitionEngine();
        var region = MakeRegion(type);

        for (int i = 0; i <= SamplePoints; i += 10)
        {
            var automation = engine.CalculateAutomation(region, i);
            Assert.InRange(automation.OutgoingGain, 0.0f, 1.0f);
            Assert.InRange(automation.IncomingGain, 0.0f, 1.0f);
        }
    }

    [Theory]
    [InlineData(TransitionType.WaveDuck)]
    [InlineData(TransitionType.EchoOut)]
    public void NewCurves_TrendFromOutgoingTowardIncoming(TransitionType type)
    {
        // Rhythmic pulses mean the instantaneous gain at the exact final sample can itself be
        // mid-dip (matching the real DSP providers, which duck/tap right up to the boundary) —
        // so assert the overall trend across the window, not the literal endpoint value.
        var engine = new TransitionEngine();
        var region = MakeRegion(type);

        double startWindowAvgOut = Average(engine, region, 0, 50, a => a.OutgoingGain);
        double endWindowAvgOut = Average(engine, region, SamplePoints - 50, SamplePoints, a => a.OutgoingGain);
        double startWindowAvgIn = Average(engine, region, 0, 50, a => a.IncomingGain);
        double endWindowAvgIn = Average(engine, region, SamplePoints - 50, SamplePoints, a => a.IncomingGain);

        Assert.True(endWindowAvgOut < startWindowAvgOut, "Outgoing gain should trend down toward the end of the transition.");
        Assert.True(endWindowAvgIn > startWindowAvgIn, "Incoming gain should trend up toward the end of the transition.");
    }

    /// <summary>
    /// Regression coverage for a real, live-verified bug: EqSwap ("Blend", and the mid-compatibility
    /// "Auto" pick) pinned OutgoingGain/IncomingGain at a constant 1.0 for the whole transition,
    /// reasoning the swapped EQ bands alone would prevent buildup — but the default config only
    /// swaps the Low band (SwapMid/SwapHigh default false), so both decks' mid/high frequencies
    /// played at full volume simultaneously for the entire crossfade. Reported as "by end of track
    /// audio gets super loud suddenly, then upon change track it gets muted" (the loud overlap,
    /// then a perceptually quiet single track by contrast once it ended).
    /// </summary>
    [Fact]
    public void EqSwap_MainGains_StayPowerBounded_NeverBothFull()
    {
        var engine = new TransitionEngine();
        var region = MakeRegion(TransitionType.EqSwap);

        for (int i = 0; i <= SamplePoints; i += 10)
        {
            var automation = engine.CalculateAutomation(region, i);

            // Same equal-power envelope as a plain Crossfade underneath the EQ swap — never both
            // decks at (anywhere near) full main gain at once.
            Assert.InRange(automation.OutgoingGain, 0.0f, 1.0f);
            Assert.InRange(automation.IncomingGain, 0.0f, 1.0f);
            Assert.True(automation.OutgoingGain + automation.IncomingGain <= 1.05f,
                $"EqSwap main gains should sum to ~1 (equal-power crossfade), not stack toward 2 — " +
                $"got Outgoing={automation.OutgoingGain}, Incoming={automation.IncomingGain} at sample {i}");
        }
    }

    [Fact]
    public void EqSwap_MatchesCrossfade_MainGainEnvelope()
    {
        var engine = new TransitionEngine();
        var crossfadeRegion = MakeRegion(TransitionType.Crossfade);
        var eqSwapRegion = MakeRegion(TransitionType.EqSwap);

        for (int i = 0; i <= SamplePoints; i += 25)
        {
            var crossfade = engine.CalculateAutomation(crossfadeRegion, i);
            var eqSwap = engine.CalculateAutomation(eqSwapRegion, i);

            Assert.Equal(crossfade.OutgoingGain, eqSwap.OutgoingGain, precision: 4);
            Assert.Equal(crossfade.IncomingGain, eqSwap.IncomingGain, precision: 4);
        }
    }

    private static double Average(TransitionEngine engine, TransitionRegion region, int fromInclusive, int toExclusive, Func<TransitionAutomation, float> select)
    {
        double sum = 0;
        int count = 0;
        for (int i = fromInclusive; i < toExclusive; i++)
        {
            sum += select(engine.CalculateAutomation(region, i));
            count++;
        }
        return sum / count;
    }

    private static int CountDirectionChanges(float[] curve)
    {
        int changes = 0;
        int lastSign = 0;
        for (int i = 1; i < curve.Length; i++)
        {
            double delta = curve[i] - curve[i - 1];
            int sign = Math.Sign(delta);
            if (sign != 0 && lastSign != 0 && sign != lastSign) changes++;
            if (sign != 0) lastSign = sign;
        }
        return changes;
    }
}
