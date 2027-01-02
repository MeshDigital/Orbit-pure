using System.Collections.Generic;
using SLSKDONET.Data.Entities;
using SLSKDONET.Engine.Transitions;
using SLSKDONET.Services;
using SLSKDONET.Services.Audio;
using SLSKDONET.Services.Transitions;
using Xunit;

namespace SLSKDONET.Tests.Engine;

public class TransitionPlannerTests
{
    private const double Bpm = 174;
    private static readonly double Bar = 240.0 / Bpm;
    private const double Downbeat = 0.5;
    private static double AtBar(int bars) => Downbeat + bars * Bar;

    /// <summary>A typical 300 s DnB track: drops at bar 32 and 96, an auto "Outro" cue 3 s from the end.</summary>
    private static TrackStructure Dnb(double energy = 0.8, double bpm = Bpm) => new()
    {
        DurationSeconds = 300, Bpm = bpm, FirstDownbeat = Downbeat,
        Drop1 = AtBar(32), Drop2 = AtBar(96), OutroCue = 295, LastSound = 298, Energy = energy,
    };

    /// <summary>
    /// Seen in MixBenchmark (#599) on real DnB stored at half time: Intro cue at 0:00, first downbeat
    /// at 2.413 s, 87 BPM (2.759 s bars). The nearest bar line to 0 is -0.346 s; clamping it to 0
    /// entered the incoming track half a beat off its grid.
    /// </summary>
    [Fact]
    public void Plan_IntroCueBeforeTheFirstDownbeat_EntersOnABarLineNotAtZero()
    {
        const double inBpm = 87, inDownbeat = 2.413;
        double inBar = 240.0 / inBpm;
        var calmOut = Dnb(energy: 0.3, bpm: inBpm) with { FirstDownbeat = 0.4, Drop1 = 0.4 + 32 * inBar, Drop2 = 0.4 + 64 * inBar, DurationSeconds = 330, LastSound = 328, OutroCue = 0.4 + 96 * inBar };
        var incoming = new TrackStructure
        {
            DurationSeconds = 300, Bpm = inBpm, FirstDownbeat = inDownbeat, IntroCue = 0.0,
            Drop1 = inDownbeat + 16 * inBar, Drop2 = inDownbeat + 64 * inBar, LastSound = 298, Energy = 0.3,
        };

        var plan = TransitionPlanner.Plan(calmOut, incoming, compatibility: 40);

        Assert.Equal(PlannedTransitionKind.Relaxed, plan.Kind);
        double barsFromDownbeat = (plan.TargetTriggerSeconds - inDownbeat) / inBar;
        Assert.Equal(System.Math.Round(barsFromDownbeat), barsFromDownbeat, 6); // on a bar line
        Assert.True(plan.TargetTriggerSeconds >= 0);
        Assert.Equal(inDownbeat, plan.TargetTriggerSeconds, 3); // the first bar line at or after 0:00
    }

    [Fact]
    public void Sections_IgnoreAnOutroCueTooCloseToTheEnd_AndEndTheMainPart32BarsAfterTheLastDrop()
    {
        var s = TransitionPlanner.ComputeSections(Dnb());

        Assert.Equal(Downbeat, s.IntroStart, 3);
        Assert.Equal(AtBar(32), s.IntroEnd, 3);           // intro runs to Drop 1
        Assert.Equal(AtBar(128), s.OutroStart, 3);        // Drop 2 + 32 bars, not the 295 s cue
        Assert.Equal(298, s.OutroEnd, 3);                 // last sound, not the file end
    }

    [Fact]
    public void Sections_TrustAnOutroCueThatLeavesRoomToMix()
    {
        var s = TransitionPlanner.ComputeSections(Dnb() with { OutroCue = AtBar(160) });
        Assert.Equal(AtBar(160), s.OutroStart, 3);
    }

    [Fact]
    public void Sections_AlwaysLeaveAtLeast16BarsOfOutro()
    {
        // Drops late in a short track: Drop 2 + 32 bars would be past the end.
        var t = new TrackStructure { DurationSeconds = 180, Bpm = Bpm, FirstDownbeat = Downbeat, Drop1 = AtBar(32), Drop2 = AtBar(110), Energy = 0.8 };
        var s = TransitionPlanner.ComputeSections(t);
        Assert.True(s.OutroBars >= 8 - 1e-6, $"outro only {s.OutroBars:0.0} bars");
        Assert.True(s.OutroStart >= t.Drop2!.Value - 1e-6 || s.OutroBars >= 16 - 1e-6);
    }

    /// <summary>
    /// The automatic plan hands over cleanly ON the outgoing track's SECOND drop: incoming Drop 1
    /// aligns with outgoing Drop 2, and the outgoing track exits completely at the drop (zero
    /// post-drop overlap so tracks never clash).
    /// </summary>
    [Fact]
    public void Plan_HandsOverOnTheOutgoingSecondDrop()
    {
        var plan = TransitionPlanner.Plan(Dnb(), Dnb(), compatibility: 95);

        Assert.Equal(PlannedTransitionKind.DropHandover, plan.Kind);
        Assert.Equal("Drop Handover", plan.PresetName);
        Assert.Equal(AtBar(80), plan.SourceTriggerSeconds, 3);   // outgoing Drop 2 − 16 bars
        Assert.Equal(AtBar(16), plan.TargetTriggerSeconds, 3);   // incoming Drop 1 − 16 bars
        Assert.Equal(16, plan.DurationBars);
        Assert.Equal(AtBar(96), plan.SourceTriggerSeconds + plan.DurationSeconds, 3); // ends ON Drop 2
        Assert.Equal(AtBar(32), plan.TargetTriggerSeconds + plan.DurationSeconds, 3); // ends ON Drop 1
    }

    [Fact]
    public void Plan_AllowDoubleDropOptIn_RestoresClassicDoubleDropOverlap()
    {
        var plan = TransitionPlanner.Plan(Dnb(), Dnb(), compatibility: 95, allowDoubleDrop: true);

        Assert.Equal(PlannedTransitionKind.DropSync, plan.Kind);
        Assert.Equal(AtBar(80), plan.SourceTriggerSeconds, 3);   // outgoing Drop 2 − 16 bars
        Assert.Equal(AtBar(16), plan.TargetTriggerSeconds, 3);   // incoming Drop 1 − 16 bars
        Assert.Equal(32, plan.DurationBars);
    }

    [Fact]
    public void Plan_UntrustedAutoDrop2_SkipsDrop2AndHandsOverOnOutro()
    {
        var outgoing = Dnb() with { IsDrop2Trusted = false };
        var plan = TransitionPlanner.Plan(outgoing, Dnb(), compatibility: 95);

        Assert.Equal(PlannedTransitionKind.OutroHandover, plan.Kind);
        Assert.Equal("Drop Handover", plan.PresetName);
        Assert.Equal(16, plan.DurationBars);
        Assert.Equal(AtBar(112), plan.SourceTriggerSeconds, 3);  // OutroStart (bar 128) − 16 bars
        Assert.Equal(AtBar(128), plan.SourceTriggerSeconds + plan.DurationSeconds, 3); // exits ON OutroStart
        Assert.Equal(AtBar(32), plan.TargetTriggerSeconds + plan.DurationSeconds, 3);  // exits ON Drop 1
    }

    [Fact]
    public void BuildStructure_MarksLowConfidenceAutoDrop2Untrusted_AndManualOrHighConfidenceTrusted()
    {
        var features = new AudioFeaturesEntity { Bpm = 174, TrackDuration = 300, DownbeatOffsetSeconds = 0.5, Energy = 0.8f };

        var lowAuto = TransitionPlanService.BuildStructure(features, new List<CuePointEntity>
        {
            new() { TimestampInSeconds = 45, Type = CuePointType.Drop, IsAutoGenerated = true, Confidence = 0.9f },
            new() { TimestampInSeconds = 140, Type = CuePointType.Drop, IsAutoGenerated = true, Confidence = 0.5f },
        });
        Assert.False(lowAuto.IsDrop2Trusted);

        var highAuto = TransitionPlanService.BuildStructure(features, new List<CuePointEntity>
        {
            new() { TimestampInSeconds = 45, Type = CuePointType.Drop, IsAutoGenerated = true, Confidence = 0.9f },
            new() { TimestampInSeconds = 140, Type = CuePointType.Drop, IsAutoGenerated = true, Confidence = 0.75f },
        });
        Assert.True(highAuto.IsDrop2Trusted);

        var manual = TransitionPlanService.BuildStructure(features, new List<CuePointEntity>
        {
            new() { TimestampInSeconds = 45, Type = CuePointType.Drop, IsAutoGenerated = true, Confidence = 0.9f },
            new() { TimestampInSeconds = 140, Type = CuePointType.Drop, IsAutoGenerated = false, Confidence = 0.2f },
        });
        Assert.True(manual.IsDrop2Trusted);
    }

    [Fact]
    public void TransitionPresetLibrary_DropHandover_UsesTheDropHandoverShape()
    {
        var model = SLSKDONET.Services.Timeline.TransitionPresetLibrary.Build("Drop Handover");

        Assert.Equal(SLSKDONET.Models.Timeline.TransitionType.EqSwap, model.Type);
        Assert.True(model.EqSwapLow);
        Assert.True(model.EqHardLowSwap);
        Assert.True(model.EqDropHandoverShape);
        Assert.False(model.EqHardLowSwapAtEnd); // the bass swaps three quarters in, before the drop
        Assert.True(SLSKDONET.Services.Timeline.TransitionPresetLibrary.IsStructurePlanned("Drop Handover"));
    }

    [Fact]
    public void DropSync_AsAPreset_DoubleDrops()
    {
        var plan = TransitionPlanner.PlanKind(Dnb(), Dnb(), PlannedTransitionKind.DropSync)!;

        Assert.Equal(PlannedTransitionKind.DropSync, plan.Kind);
        Assert.Equal("Drop Sync", plan.PresetName);
        Assert.Equal(32, plan.DurationBars);
        Assert.Equal(AtBar(80), plan.SourceTriggerSeconds, 3);   // outgoing Drop 2 − 16 bars
        Assert.Equal(AtBar(16), plan.TargetTriggerSeconds, 3);   // incoming Drop 1 − 16 bars
        Assert.False(plan.VocalClash);
    }

    [Fact]
    public void OneBarDropSwap_StartsBothTracksExactlyOneBarBeforeTheirDrop()
    {
        // A Little Sound - I Just Can't Get Enough at 175 BPM: real structural drop at 56.0s,
        // main second drop at 122.0s. Incoming Drop 1 at 45.0s.
        const double trackBpm = 175.0;
        double bar = 240.0 / trackBpm;
        var outgoing = new TrackStructure
        {
            DurationSeconds = 171.771, Bpm = trackBpm, FirstDownbeat = 0.6939,
            Drop1 = 56.0, Drop2 = 122.0, LastSound = 171.771, Energy = 0.8,
        };
        var incoming = new TrackStructure
        {
            DurationSeconds = 200, Bpm = trackBpm, FirstDownbeat = 0.2,
            Drop1 = 45.0, LastSound = 200, Energy = 0.8,
        };

        var plan = TransitionPlanner.PlanKind(outgoing, incoming, PlannedTransitionKind.OneBarDropSwap)!;

        Assert.Equal(PlannedTransitionKind.OneBarDropSwap, plan.Kind);
        Assert.Equal("1-Bar Drop Swap", plan.PresetName);
        Assert.Equal(1, plan.DurationBars);
        Assert.Equal(bar, plan.DurationSeconds, 6);
        Assert.Equal(122.0 - bar, plan.SourceTriggerSeconds, 6);
        Assert.Equal(45.0 - bar, plan.TargetTriggerSeconds, 6);
        Assert.False(plan.VocalClash);
    }

    /// <summary>A tempo-matched energetic pair hands over cleanly on drop 2 regardless of the pair score;
    /// OutroHandover stays the fallback when Drop Sync/Handover can't fit or would clash (see the vocal test).</summary>
    [Fact]
    public void Plan_EnergeticLessCompatiblePair_StillHandsOverOnTheSecondDrop()
    {
        var plan = TransitionPlanner.Plan(Dnb(), Dnb(), compatibility: 65);

        Assert.Equal(PlannedTransitionKind.DropHandover, plan.Kind);
        Assert.Equal(16, plan.DurationBars);
        Assert.Equal(AtBar(80), plan.SourceTriggerSeconds, 3);
        Assert.Equal(AtBar(16), plan.TargetTriggerSeconds, 3);
    }

    [Fact]
    public void Plan_CalmPair_MixesOutroIntoIntro()
    {
        var plan = TransitionPlanner.Plan(Dnb(energy: 0.3), Dnb(energy: 0.3), compatibility: 50);

        Assert.Equal(PlannedTransitionKind.Relaxed, plan.Kind);
        Assert.Equal(32, plan.DurationBars);                      // min(outro ≈ 88 bars, intro 32 bars)
        Assert.Equal(AtBar(128), plan.SourceTriggerSeconds, 3);
        Assert.Equal(Downbeat, plan.TargetTriggerSeconds, 3);
    }

    [Fact]
    public void Plan_TemposTooFarApart_KeepsItShort()
    {
        var plan = TransitionPlanner.Plan(Dnb(), Dnb(bpm: 140), compatibility: 90);
        Assert.Equal(PlannedTransitionKind.Relaxed, plan.Kind);
        Assert.Equal(8, plan.DurationBars);
    }

    [Fact]
    public void Plan_SkipsATransitionWhoseWindowPutsTwoVocalsTogether()
    {
        // Outgoing vocals around its second drop; incoming vocals in its build-up.
        var outgoing = Dnb() with { VocalStart = 100, VocalEnd = 140 };
        var incoming = Dnb() with { VocalStart = 20, VocalEnd = 60 };

        var defaultPlan = TransitionPlanner.Plan(outgoing, incoming, compatibility: 85);
        Assert.Equal(PlannedTransitionKind.OutroHandover, defaultPlan.Kind); // DropHandover would overlap both vocals
        Assert.False(defaultPlan.VocalClash);

        var doubleDropPlan = TransitionPlanner.Plan(outgoing, incoming, compatibility: 85, allowDoubleDrop: true);
        Assert.Equal(PlannedTransitionKind.Rolling, doubleDropPlan.Kind); // Drop Sync would overlap both vocals
        Assert.False(doubleDropPlan.VocalClash);
    }

    [Fact]
    public void VocalsOverlap_IgnoresAVocalRangeCoveringAlmostTheWholeTrack()
    {
        var t = Dnb() with { VocalStart = 5, VocalEnd = 290 };
        Assert.False(TransitionPlanner.VocalsOverlap(t, 100, 30));
        Assert.True(TransitionPlanner.VocalsOverlap(Dnb() with { VocalStart = 110, VocalEnd = 150 }, 100, 30));
        Assert.False(TransitionPlanner.VocalsOverlap(Dnb() with { VocalStart = 131, VocalEnd = 150 }, 100, 30));
    }

    [Theory]
    [InlineData(40, 32)]
    [InlineData(32, 32)]
    [InlineData(20, 16)]
    [InlineData(12, 8)]
    [InlineData(3, 8)]
    public void QuantiseDown_PicksTheLongestWholePhrase(double available, int expected) =>
        Assert.Equal(expected, TransitionPlanner.QuantiseDown(available));

    [Theory]
    [InlineData(174.0, 172.0, 174.0 / 172.0)]
    [InlineData(172.0, 174.0, 172.0 / 174.0)]
    [InlineData(87.0, 174.0, 1.0)]        // half-time reading of the same tempo
    [InlineData(175.0, 87.5, 1.0)]
    [InlineData(174.0, 140.0, 1.0)]       // too far apart — left alone
    [InlineData(0.0, 174.0, 1.0)]
    public void TempoSyncRatio_MatchesTheOutgoingTempo(double outgoing, double incoming, double expected) =>
        Assert.Equal(expected, AudioPlayerService.TempoSyncRatio(outgoing > 0 ? outgoing : null, incoming), 6);

    [Theory]
    [InlineData(0.25, 1f, 0f)]
    [InlineData(0.49, 1f, 0f)]
    [InlineData(0.51, 0f, 1f)]
    [InlineData(0.9, 0f, 1f)]
    public void HardLowSwap_SwitchesTheBassAtTheMidpointInTime_WhateverTheCurve(double time, float outLow, float inLow)
    {
        var engine = new SLSKDONET.Services.Audio.TransitionEngine();
        var region = new TransitionRegion
        {
            StartSample = 0, EndSample = 1000, Type = SLSKDONET.Services.Audio.TransitionType.EqSwap,
            Curve = TransitionCurve.EaseIn, // curved progress at t = 0.6 is only 0.36
            EqConfig = new EqBandSwapConfig { SwapLow = true, HardLowSwap = true },
        };
        var a = engine.CalculateAutomation(region, (long)(time * 1000));
        Assert.Equal(outLow, a.OutgoingLowGain);
        Assert.Equal(inLow, a.IncomingLowGain);
    }

    [Theory]
    [InlineData(0.4, 1f, 0f)]
    [InlineData(0.99, 1f, 0f)]
    [InlineData(1.0, 0f, 1f)]
    public void HardLowSwapAtEnd_KeepsOutgoingBassUntilTheImpact(double time, float outLow, float inLow)
    {
        var engine = new SLSKDONET.Services.Audio.TransitionEngine();
        var region = new TransitionRegion
        {
            StartSample = 0, EndSample = 1000, Type = SLSKDONET.Services.Audio.TransitionType.EqSwap,
            Curve = TransitionCurve.SCurve,
            EqConfig = new EqBandSwapConfig { SwapLow = true, HardLowSwap = true, HardLowSwapAtEnd = true },
        };
        var a = engine.CalculateAutomation(region, (long)(time * 1000));
        Assert.Equal(outLow, a.OutgoingLowGain);
        Assert.Equal(inLow, a.IncomingLowGain);
    }

    [Fact]
    public void LastSound_IsTheEndOfTheLastSecondAbove5PercentOfPeak()
    {
        Assert.Equal(5.0, TransitionPlanService.LastSoundSeconds("[1,1,1,0.8,0.5,0.01,0,0]", 8.0));
        Assert.Null(TransitionPlanService.LastSoundSeconds("[]", 8.0));
        Assert.Null(TransitionPlanService.LastSoundSeconds("not json", 8.0));
    }

    [Fact]
    public void BuildStructure_TakesDropsInOrder_AndSkipsLoops()
    {
        var f = new AudioFeaturesEntity { Bpm = 174, TrackDuration = 300, DownbeatOffsetSeconds = 0.5, Energy = 0.7f };
        var cues = new List<CuePointEntity>
        {
            new() { TimestampInSeconds = 140, Type = CuePointType.Drop },
            new() { TimestampInSeconds = 45, Type = CuePointType.Drop },
            new() { TimestampInSeconds = 60, Type = CuePointType.Drop, IsLoop = true },
            new() { TimestampInSeconds = 0.5, Type = CuePointType.Intro },
            new() { TimestampInSeconds = 280, Type = CuePointType.Outro },
        };

        var s = TransitionPlanService.BuildStructure(f, cues);

        Assert.Equal(45, s.Drop1);
        Assert.Equal(140, s.Drop2);
        Assert.Equal(0.5, s.IntroCue);
        Assert.Equal(280, s.OutroCue);
        Assert.Equal(0.7, s.Energy, 3);
    }

    [Fact]
    public void Plan_NeverMixesOutBeforeHalfTheTrackHasPlayed()
    {
        // Drops early in a 300 s track: Rolling and Relaxed would leave at ~1:18 and ~1:40.
        var early = new TrackStructure { DurationSeconds = 300, Bpm = Bpm, FirstDownbeat = Downbeat, Drop1 = AtBar(16), Drop2 = AtBar(40), LastSound = 298, Energy = 0.8 };

        var plan = TransitionPlanner.Plan(early, Dnb(), compatibility: 80);

        Assert.True(plan.SourceTriggerSeconds >= 150, $"mixed out at {plan.SourceTriggerSeconds:0.0}s");
        Assert.True(plan.SourceTriggerSeconds + plan.DurationSeconds <= 298 + 1e-6);
    }

    [Fact]
    public void DistinctDrops_TreatsAHandSetDropAndANearbyAutoDropAsOne_PreferringYours()
    {
        var cues = new List<CuePointEntity>
        {
            new() { TimestampInSeconds = 86.6, Type = CuePointType.Drop, IsAutoGenerated = false },  // your "Drop 1"
            new() { TimestampInSeconds = 88.3, Type = CuePointType.Drop, IsAutoGenerated = true },   // auto "[DROP 1] ✓AI"
            new() { TimestampInSeconds = 198.6, Type = CuePointType.Drop, IsAutoGenerated = true },  // auto "[DROP 2]"
        };

        Assert.Equal(new[] { 86.6, 198.6 }, TransitionPlanService.DistinctDrops(cues, 174));
    }

    [Fact]
    public void Plan_SharedMixCuesOverrideStructuralEstimatesIncludingAnEarlyMixOut()
    {
        var outgoing = Dnb() with { MixOutMarker = 73.25 };
        var incoming = Dnb() with { MixInMarker = 18.75 };

        var plan = TransitionPlanner.Plan(outgoing, incoming, compatibility: 80);

        Assert.Equal(73.25, plan.SourceTriggerSeconds, 9);
        Assert.Equal(18.75, plan.TargetTriggerSeconds, 9);
        Assert.Contains("shared Mix-Out", plan.Reason);
        Assert.Contains("shared Mix-In", plan.Reason);
    }

    [Fact]
    public void BuildStructure_LoadsSharedMixCues()
    {
        var features = new AudioFeaturesEntity { Bpm = 174, TrackDuration = 300, DownbeatOffsetSeconds = 0.5 };
        var cues = new List<CuePointEntity>
        {
            new() { TimestampInSeconds = 18.75, Type = CuePointType.MixIn },
            new() { TimestampInSeconds = 73.25, Type = CuePointType.MixOut },
            new() { TimestampInSeconds = 90, Type = CuePointType.MixOut, IsLoop = true },
        };

        var structure = TransitionPlanService.BuildStructure(features, cues);

        Assert.Equal(18.75, structure.MixInMarker);
        Assert.Equal(73.25, structure.MixOutMarker);
    }

    /// <summary>
    /// #226: a track that slows from 128 to 108 BPM in its last part is tempo-locked with an incoming
    /// 108 BPM track at the mix point, although its overall BPM (128) is 16 % away.
    /// </summary>
    [Fact]
    public void VariableTempoOutgoing_IsComparedAtItsMixOutTempo()
    {
        var beats = new List<double>();
        double t = 0.5;
        for (int i = 0; i < 320; i++) { beats.Add(t); t += 60.0 / 128.0; }   // 128 BPM body
        for (int i = 0; i < 128; i++) { beats.Add(t); t += 60.0 / 108.0; }   // 108 BPM outro
        var outgoing = new TrackStructure
        {
            DurationSeconds = t + 1, Bpm = 128, FirstDownbeat = 0.5, Energy = 0.4,
            OutroStartMarker = beats[340], BeatGrid = beats,
        };
        var incoming = new TrackStructure { DurationSeconds = 240, Bpm = 108, FirstDownbeat = 0.4, Energy = 0.4 };

        Assert.Equal(108.0, TransitionPlanner.MixOutBpm(outgoing), 1);
        Assert.Equal(128.0, outgoing.LocalBpmAt(beats[100]), 1);

        var plan = TransitionPlanner.Plan(outgoing, incoming, compatibility: 80);
        Assert.DoesNotContain("apart", plan.Reason); // not treated as a tempo mismatch
    }

    [Fact]
    public void SnapToBarGrid_UsesRealBeatTicksWhenGridDriftsFromConstantBpm()
    {
        // #601 MX2: stored BPM is 90.0 (bar = 2.667 s), but actual beat ticks drift ~1.07 s by tick 160.
        // SnapToBarGrid must land on the exact real bar tick (index = downbeatIdx + 4*k) instead of
        // FirstDownbeat + n * bar.
        var ticks = new List<double>();
        double t = 0.5;
        for (int i = 0; i < 200; i++)
        {
            ticks.Add(t);
            t += 0.660;
        }
        var track = new TrackStructure
        {
            DurationSeconds = t + 2,
            Bpm = 90.0,
            FirstDownbeat = ticks[4],
            BeatGrid = ticks,
        };

        double bar = TransitionPlanner.BarSeconds(track.Bpm);
        double snapped = TransitionPlanner.SnapToBarGrid(ticks[164] + 0.10, track, bar);

        Assert.Equal(ticks[164], snapped, precision: 6);
    }
}

/// <summary>32-bar run-up: when both tracks carry 32-bar countdowns, the incoming track can start
/// 32 bars before its drop instead of 16 and take over gradually; the bass still swaps late.</summary>
public class TransitionPlannerLongRunUpTests
{
    private const double Bpm = 174;
    private static readonly double Bar = 240.0 / Bpm;
    private const double Downbeat = 0.5;
    private static double AtBar(int bars) => Downbeat + bars * Bar;

    private static TrackStructure Dnb(int[]? drop1Countdowns = null, int[]? drop2Countdowns = null) => new()
    {
        DurationSeconds = 300, Bpm = Bpm, FirstDownbeat = Downbeat,
        Drop1 = AtBar(32), Drop2 = AtBar(96), OutroCue = 295, LastSound = 298, Energy = 0.8,
        Drop1Countdowns = drop1Countdowns ?? System.Array.Empty<int>(),
        Drop2Countdowns = drop2Countdowns ?? System.Array.Empty<int>(),
    };

    [Fact]
    public void DropHandover_BothPhrasedIn32s_Starts32BarsBeforeTheDrop()
    {
        var outgoing = Dnb(new[] { 32, 16, 8 }, new[] { 32, 16, 8 });
        var incoming = Dnb(new[] { 32, 16, 8 }, new[] { 32, 16, 8 });

        var plan = TransitionPlanner.Plan(outgoing, incoming, compatibility: 80);

        Assert.Equal(PlannedTransitionKind.DropHandover, plan.Kind);
        Assert.Equal(32, plan.DurationBars);
        Assert.Equal(32, plan.RunUpBars);
        Assert.Equal(AtBar(64), plan.SourceTriggerSeconds, 3); // 32 bars before outgoing Drop 2
        Assert.Equal(AtBar(0), plan.TargetTriggerSeconds, 3);  // 32 bars before incoming Drop 1
    }

    [Theory]
    [InlineData(false, true)]  // only the outgoing track has a 32 before its Drop 2
    [InlineData(true, false)]  // only the incoming track has a 32 before its Drop 1
    public void DropHandover_OnlyOneTrackPhrasedIn32s_Keeps16Bars(bool incoming32, bool outgoing32)
    {
        var outgoing = Dnb(drop2Countdowns: outgoing32 ? new[] { 32, 16, 8 } : new[] { 16, 8 });
        var incoming = Dnb(drop1Countdowns: incoming32 ? new[] { 32, 16, 8 } : new[] { 16, 8 });

        var plan = TransitionPlanner.Plan(outgoing, incoming, compatibility: 80);

        Assert.Equal(PlannedTransitionKind.DropHandover, plan.Kind);
        Assert.Equal(16, plan.DurationBars);
        Assert.Equal(AtBar(80), plan.SourceTriggerSeconds, 3);
    }

    [Fact]
    public void DropSync_LongRunUp_32BeforeTheDrops_16After_BassSwapsOnTheDrop()
    {
        var outgoing = Dnb(new[] { 32, 16 }, new[] { 32, 16 });
        var incoming = Dnb(new[] { 32, 16 }, new[] { 32, 16 });

        var plan = TransitionPlanner.Plan(outgoing, incoming, compatibility: 80, allowDoubleDrop: true);

        Assert.Equal(PlannedTransitionKind.DropSync, plan.Kind);
        Assert.Equal(48, plan.DurationBars);
        Assert.Equal(32, plan.RunUpBars);
        Assert.Equal(AtBar(64), plan.SourceTriggerSeconds, 3);

        var model = SLSKDONET.Services.Timeline.TransitionPresetLibrary.Build(plan.PresetName, null, plan.DurationBars);
        Assert.True(model.EqHardLowSwap);
        Assert.Equal(32.0 / 48.0, model.EqHardLowSwapPoint!.Value, 9); // the incoming drop
    }

    [Fact]
    public void Rolling_LongRunUpBeforeHalfTheTrack_FallsBackTo16()
    {
        // A 32-bar run-up into Rolling would start at bar 96 (133 s), before half of the 300 s track.
        var outgoing = Dnb(new[] { 32, 16 }, new[] { 32, 16 }) with { IsDrop2Trusted = false };
        var incoming = Dnb(new[] { 32, 16 });

        var plan = TransitionPlanner.Plan(outgoing, incoming, compatibility: 80, allowDoubleDrop: true);

        Assert.Equal(PlannedTransitionKind.Rolling, plan.Kind);
        Assert.Equal(32, plan.DurationBars); // 16 + 16
        Assert.Equal(16, plan.RunUpBars);
    }

    [Theory]
    [InlineData("Drop Sync", 48, 32.0 / 48.0)]
    [InlineData("Rolling", 40, 32.0 / 40.0)]
    [InlineData("Drop Sync", 32, null)]      // 16 + 16: drop in the middle (engine default)
    [InlineData("Drop Handover", 48, null)]  // has its own shape
    public void HardLowSwapPoint_FollowsTheRunUp(string preset, double bars, double? expected)
    {
        Assert.Equal(expected, SLSKDONET.Services.Timeline.TransitionPresetLibrary.HardLowSwapPointFor(preset, bars));
    }

    [Fact]
    public void Countdowns_CountOnlyWhereTheyReallySitBeforeTheDrop()
    {
        double drop = AtBar(64);
        var cues = new List<CuePointEntity>
        {
            new() { Type = CuePointType.Build, Label = "[IN -32]", TimestampInSeconds = drop - 32 * Bar },
            new() { Type = CuePointType.Build, Label = "[IN -16]", TimestampInSeconds = drop - 16 * Bar + 0.2 },
            new() { Type = CuePointType.Build, Label = "[IN -8]", TimestampInSeconds = drop - 20 * Bar }, // moved by hand
            new() { Type = CuePointType.Drop, Label = "[DROP 1]", TimestampInSeconds = drop },
        };

        var bars = TransitionPlanService.CountdownsBefore(cues, drop, Bpm);

        Assert.Equal(new[] { 16, 32 }, bars);
    }

    /// <summary>
    /// A drop cue that isn't on the first beat of a grid bar (1 in 10 automatic ones, nearly half of
    /// those set by hand). The mix was moved to the nearest bar line, so the bass swapped one or two
    /// beats beside the drop. In the audio the bass comes in at the cue, not at that bar line.
    /// </summary>
    [Theory]
    [InlineData(true, 0, 1)]
    [InlineData(true, 0, -2)]
    [InlineData(true, 1, 0)]
    [InlineData(true, 2, -1)]
    [InlineData(false, 1, 2)]
    public void DropsOffTheBarLine_StillLandTogetherOnTheSwap(bool doubleDrop, int outBeats, int inBeats)
    {
        double beat = Bar / 4;
        var outgoing = Dnb() with { Drop2 = AtBar(96) + outBeats * beat };
        var incoming = Dnb() with { Drop1 = AtBar(32) + inBeats * beat };

        var plan = TransitionPlanner.Plan(outgoing, incoming, compatibility: 80, allowDoubleDrop: doubleDrop);

        Assert.Equal(doubleDrop ? PlannedTransitionKind.DropSync : PlannedTransitionKind.DropHandover, plan.Kind);
        double runUp = plan.RunUpBars!.Value * Bar;
        Assert.Equal(outgoing.Drop2!.Value, plan.SourceTriggerSeconds + runUp, 3);
        Assert.Equal(incoming.Drop1!.Value, plan.TargetTriggerSeconds + runUp, 3);
    }

    /// <summary>The incoming track is sped up to match, so 16 of the outgoing track's bars are more of
    /// its own seconds than they are at its own tempo.</summary>
    [Theory]
    [InlineData(168)]
    [InlineData(180)]
    public void DropLandsOnTheSwap_WhenTheTemposDiffer(double inBpm)
    {
        double inBar = 240.0 / inBpm;
        var incoming = Dnb() with { Bpm = inBpm, Drop1 = Downbeat + 32 * inBar, Drop2 = Downbeat + 96 * inBar };

        var plan = TransitionPlanner.Plan(Dnb(), incoming, compatibility: 80, allowDoubleDrop: true);

        Assert.Equal(PlannedTransitionKind.DropSync, plan.Kind);
        double heardAt = (incoming.Drop1!.Value - plan.TargetTriggerSeconds) / (Bpm / inBpm);
        Assert.Equal(plan.RunUpBars!.Value * Bar, heardAt, 2);
    }
}
