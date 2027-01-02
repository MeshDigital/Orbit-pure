using System.Linq;
using SLSKDONET.Engine.Analysis;
using SLSKDONET.Engine.Transitions;
using Xunit;

namespace SLSKDONET.Tests.Engine;

public class EnhancedMixPlannerTests
{
    private const double Bpm = 174;
    private static readonly double Bar = 240.0 / Bpm;
    private const double Downbeat = 0.5;
    private static double AtBar(int bars) => Downbeat + bars * Bar;

    private static TrackStructure Dnb(double energy = 0.8) => new()
    {
        DurationSeconds = 300, Bpm = Bpm, FirstDownbeat = Downbeat,
        Drop1 = AtBar(32), Drop2 = AtBar(96), OutroCue = 295, LastSound = 298, Energy = energy,
    };

    [Theory]
    [InlineData(-0.0006, 16)] // a real track: its drop is 16 bars in, its first beat 0.6 ms before the file
    [InlineData(-0.2, 8)]     // a beat that really isn't there: the shorter run-up
    public void ADropExactlySixteenBarsIn_KeepsItsDoubleDrop_WithTheDropsTogether(double firstBeat, int runUp)
    {
        var a = Dnb();
        double beat = 60 / Bpm, inDrop = firstBeat + 64 * beat;
        var b = new TrackStructure
        {
            DurationSeconds = 300, Bpm = Bpm, FirstDownbeat = firstBeat, IntroCue = 0, Drop1 = inDrop, OutroCue = 295, LastSound = 298, Energy = 0.8,
            BeatGrid = Enumerable.Range(0, 700).Select(k => firstBeat + k * beat).ToArray(),
        };

        var plan = TransitionPlanner.PlanKind(a, b, PlannedTransitionKind.DropSync);

        Assert.Equal(runUp, plan!.RunUpBars);
        Assert.True(plan.TargetTriggerSeconds >= 0);
        Assert.Equal(a.Drop2!.Value - plan.SourceTriggerSeconds, inDrop - plan.TargetTriggerSeconds, 4);
    }

    [Fact]
    public void OptInPlanner_ChoosesDoubleDrop_AndHandsBassToIncomingOnTheDrop()
    {
        var a = Dnb();
        var b = Dnb();

        var plan = EnhancedMixPlanner.Plan(a, b);

        Assert.NotNull(plan);
        Assert.Equal(PlannedTransitionKind.DropSync, plan!.Primary.Kind);
        Assert.NotNull(plan.Primary.RunUpBars);
        Assert.Equal(EnhancedMixDeck.Current, plan.BassSpans[0].Owner);
        Assert.Equal(EnhancedMixDeck.Incoming, plan.BassSpans[1].Owner);
        double drop = plan.Primary.RunUpBars!.Value * Bar;
        Assert.Equal(drop, plan.BassSpans[1].StartSeconds, 6);
        Assert.Contains(plan.Automation, e => e.Deck == EnhancedMixDeck.Incoming
            && e.Band == MixAutomationBand.LowEq && e.Value == 1 && e.TimeSeconds == drop);
    }

    [Fact]
    public void AutomaticBassOff_LeavesBassAutomationEmpty()
    {
        var plan = EnhancedMixPlanner.Plan(Dnb(), Dnb(),
            options: new EnhancedMixOptions { AutomaticBassOwnership = false });

        Assert.NotNull(plan);
        Assert.DoesNotContain(plan!.Automation, e => e.Band == MixAutomationBand.LowEq);
        Assert.Single(plan.BassSpans);
        Assert.Null(plan.BassSpans[0].Owner);
    }

    [Fact]
    public void MeasuredOutgoingVocal_DucksTheIncomingMidAndHighInsteadOfLeavingTheClash()
    {
        var probe = EnhancedMixPlanner.Plan(Dnb(), Dnb())!;
        double source = probe.Primary.SourceTriggerSeconds;
        var a = Dnb() with { VocalSections = new[] { new VocalSection(source + 1, source + 3) } };
        var b = Dnb() with { VocalSections = System.Array.Empty<VocalSection>() };

        var plan = EnhancedMixPlanner.Plan(a, b);

        Assert.NotNull(plan);
        Assert.Contains(plan!.VocalDucks, d => d.DuckedDeck == EnhancedMixDeck.Incoming && d.DepthDb == -12);
        Assert.Contains(plan.Automation, e => e.Deck == EnhancedMixDeck.Incoming
            && e.Band == MixAutomationBand.MidEq && e.Value < 0.3);
        Assert.Contains(plan.Automation, e => e.Deck == EnhancedMixDeck.Incoming
            && e.Band == MixAutomationBand.HighEq && e.Value == 1);
    }

    [Fact]
    public void ThreeTrackLookAhead_KeepsAFeasibleFollowingHandover()
    {
        var plan = EnhancedMixPlanner.Plan(Dnb(), Dnb(), Dnb());

        Assert.NotNull(plan);
        Assert.NotNull(plan!.Following);
        Assert.Contains("next:", plan.Summary);
        Assert.DoesNotContain(plan.Conflicts, c => c.Contains("runway"));
    }

    [Fact]
    public void PlannedBassRampAndVocalDuck_AreReadableByTheLiveAutomationExecutor()
    {
        var probe = EnhancedMixPlanner.Plan(Dnb(), Dnb())!;
        double source = probe.Primary.SourceTriggerSeconds;
        var a = Dnb() with { VocalSections = new[] { new VocalSection(source + 1, source + 3) } };
        var b = Dnb() with { VocalSections = System.Array.Empty<VocalSection>() };
        var plan = EnhancedMixPlanner.Plan(a, b)!;
        double drop = plan.Primary.RunUpBars!.Value * Bar;
        double lowRamp = plan.BassSpans[1].CrossfadeSeconds;

        Assert.Equal(0, SLSKDONET.Services.Audio.AutoMixBusSampleProvider.ValueAt(
            plan.Automation, EnhancedMixDeck.Incoming, MixAutomationBand.LowEq, drop, 1));
        Assert.Equal(1, SLSKDONET.Services.Audio.AutoMixBusSampleProvider.ValueAt(
            plan.Automation, EnhancedMixDeck.Incoming, MixAutomationBand.LowEq, drop + lowRamp + 0.001, 0));
        Assert.True(SLSKDONET.Services.Audio.AutoMixBusSampleProvider.ValueAt(
            plan.Automation, EnhancedMixDeck.Incoming, MixAutomationBand.MidEq, 2, 1) < 0.3);
        Assert.Equal(1, SLSKDONET.Services.Audio.AutoMixBusSampleProvider.ValueAt(
            plan.Automation, EnhancedMixDeck.Incoming, MixAutomationBand.MidEq, 4, 1));
    }

    /// <summary>A Drop Sync that holds the outgoing vocal for <paramref name="holdBars"/> bars after the drop.</summary>
    private static TransitionPlan Held(int holdBars, int fadeBars = 2) => new(PlannedTransitionKind.DropSync, 100, 20,
        16 + holdBars, (16 + holdBars) * Bar, false, "test") { RunUpBars = 16, OutgoingHoldShare = (16.0 + holdBars - fadeBars) / (16 + holdBars) };

    private static readonly EnhancedMixDeck?[] BackAndForth =
        [EnhancedMixDeck.Current, EnhancedMixDeck.Incoming, EnhancedMixDeck.Current, EnhancedMixDeck.Incoming];

    [Fact]
    public void ALongHold_TradesTheBassOnPhraseLines_AndGivesItBackBeforeTheOutgoingTrackLeaves()
    {
        // The incoming BPM doesn't matter: the window runs on the outgoing track's bars.
        var plan = EnhancedMixPlanner.Automate(Dnb(), Dnb() with { Bpm = 87 }, Held(32))!;

        Assert.Equal(BackAndForth, plan.BassSpans.Select(s => s.Owner));
        Assert.Equal(new[] { 0, 16, 32, 40 }, plan.BassSpans.Select(s => (int)System.Math.Round(s.StartSeconds / Bar)));
        Assert.Empty(plan.VocalDucks);
    }

    [Fact]
    public void WithoutRoomAtFullLevel_NothingIsAddedToThePlansOwnShape()
    {
        Assert.Null(EnhancedMixPlanner.Automate(Dnb(), Dnb(), Held(32) with { OutgoingHoldShare = null })); // fades from the drop
        Assert.Null(EnhancedMixPlanner.Automate(Dnb(), Dnb(), Held(16)));
        Assert.Null(EnhancedMixPlanner.Automate(Dnb(), Dnb(), Held(24)));
        Assert.Null(EnhancedMixPlanner.Automate(Dnb(), Dnb(), Held(32) with { Kind = PlannedTransitionKind.DropHandover }));
    }

    [Theory]
    [InlineData(66.2)] // as planned
    [InlineData(4.0)]  // "Mix now": the same moves in a short window
    public void TheBus_HasOneBasslineAtATime_WhateverTheWindowReallyTakes(double windowSeconds)
    {
        const int rate = 8000;
        var plan = Held(32);
        SLSKDONET.Services.AudioPlayerService.ThreeBandGainProvider Eq() => new(new Silence(rate));
        var (outEq, inEq) = (Eq(), Eq());
        var bus = new SLSKDONET.Services.Audio.AutoMixBusSampleProvider(rate);
        SLSKDONET.Services.Audio.MixBusDeck Deck(SLSKDONET.Services.AudioPlayerService.ThreeBandGainProvider eq)
        {
            var gain = new NAudio.Wave.SampleProviders.VolumeSampleProvider(eq) { Volume = 1f };
            return new() { Source = gain, Gain = gain, Eq = eq };
        }
        long frames = (long)(windowSeconds * rate);
        bus.SetActiveDeck(Deck(outEq));
        bus.ScheduleTransition(new SLSKDONET.Services.Audio.ScheduledMixTransition
        {
            Incoming = Deck(inEq), StartFrame = 0, DurationFrames = frames,
            Region = SLSKDONET.Services.Audio.AutoMixBusSampleProvider.BuildRegion(
                SLSKDONET.Services.Timeline.TransitionPresetLibrary.BuildForPlan(plan), frames),
            Enhanced = EnhancedMixPlanner.Automate(Dnb(), Dnb(), plan), DurationSeconds = windowSeconds,
        });

        var owners = new System.Collections.Generic.List<EnhancedMixDeck?>();
        var block = new float[SLSKDONET.Services.Audio.AutoMixBusSampleProvider.MaxBlockFrames * 2];
        for (long f = 0; f + block.Length < frames; f += block.Length / 2)
        {
            bus.Read(block, 0, block.Length);
            Assert.True(outEq.LowGain + inEq.LowGain <= 1.001f, "two basslines at once");
            EnhancedMixDeck? owner = outEq.LowGain > 0.99f ? EnhancedMixDeck.Current : inEq.LowGain > 0.99f ? EnhancedMixDeck.Incoming : null;
            if (owner != null && (owners.Count == 0 || owners[^1] != owner)) owners.Add(owner);
        }
        Assert.Equal(BackAndForth, owners);
    }

    private sealed class Silence(int rate) : NAudio.Wave.ISampleProvider
    {
        public NAudio.Wave.WaveFormat WaveFormat { get; } = NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(rate, 2);
        public int Read(float[] buffer, int offset, int count) { System.Array.Clear(buffer, offset, count); return count; }
    }
}
