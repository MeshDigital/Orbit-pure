using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using SLSKDONET.Data.Entities;
using SLSKDONET.Engine.Analysis;
using SLSKDONET.Engine.Transitions;
using SLSKDONET.Models.Timeline;
using SLSKDONET.Services.Audio;
using SLSKDONET.Services.Lyrics;
using SLSKDONET.Services.Repositories;
using SLSKDONET.Services.Timeline;
using SLSKDONET.Services.Transitions;
using Xunit;

namespace SLSKDONET.Tests.Engine;

/// <summary>
/// A double drop lets the outgoing vocal finish. Heard 2026-12-21: "Believe Again (I Found U)" into "Fog" was a
/// good double drop, but the first track faded from the drop and was gone in the middle of its last sung line.
/// </summary>
public class VocalHoldTests
{
    private const double Bpm = 174;
    private const double Bar = 240.0 / Bpm;
    private const double OutDrop = 154.47;

    // The stored line starts of that track from its second drop on (texts replaced by same-length filler).
    private const string Lyrics = """
        [02:33.57] aaaaaaaaa aaaaa aaaa
        [02:36.17] aaa aaa aaaaaaa aaaaa aaaa a aaa aaaaa aa aa aaaa
        [02:39.23] aaa aaa aaaaa aaa aa aaaaa
        [02:41.50] aaa aaa aaaa aaa aaa aaaa aa aaa aaaaa aaaa
        [02:44.63] aaaaaa aaa aaaa aaaa aaaa aaaa aa aaaa
        [02:47.30] aaaaa aaaaaaa aaa aaaa aaaa aaa aaaa aaaaa
        [02:50.32] aaa aaaaaaaaaa aaa aaaaa aaaaa
        [02:52.53] aaaaa aaa aaaaa aa aaa aaa aaaa aa aaaaaaa aaaaa
        [03:04.64] aaaaa aaa aaaaa aa aaa aaa aaaa aa aaaaaaa aaaaa
        [03:29.34] a aaaaa aaaaaa aaa a aaaa aaaaa a aaaaa aaaa
        """;

    // Where the voice really is after the drop, measured on the separated vocal.
    private static readonly VocalSection[] Measured = [new(153.6, 180.5), new(181.2, 191.4), new(209.3, 221)];

    private static TrackStructure Outgoing() => new()
    {
        DurationSeconds = 240, Bpm = Bpm, FirstDownbeat = OutDrop - 111 * Bar,
        Drop1 = OutDrop - 48 * Bar, Drop2 = OutDrop, LastSound = 238, Energy = 0.8,
    };

    private static TrackStructure Incoming(double bpm = 175) => new()
    {
        DurationSeconds = 242, Bpm = bpm, FirstDownbeat = 0, Energy = 0.8, LastSound = 240,
        Drop1 = 32 * 240.0 / bpm, Drop2 = 112 * 240.0 / bpm, Drop2Countdowns = new[] { 32, 16 },
        VocalSections = new VocalSection[] { new(16.5, 18.0), new(104.2, 107.2), new(136.6, 138.8) },
    };

    private static IReadOnlyList<VocalSection> LyricLines() =>
        LyricTiming.SungLines(LrclibLyricsService.ParseLrc(Lyrics).Select(l => (l.Seconds, l.Text)));

    private static TransitionPlan DropSync(TrackStructure a, TrackStructure b) =>
        TransitionPlanner.PlanKind(a, b, PlannedTransitionKind.DropSync)!;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheVocalFinishes_OnTheIncomingTracksPhrase(bool measured)
    {
        var a = measured ? Outgoing() with { VocalSections = Measured } : Outgoing() with { LyricLines = LyricLines() };
        var plan = DropSync(a, Incoming());

        // Both drops still land together: only the way out is later.
        Assert.Equal(16, plan.RunUpBars);
        Assert.Equal(OutDrop, plan.SourceTriggerSeconds + 16 * Bar, 2);
        // The voice sings across 16 and 24 bars after the drop; 32 bars is the first quiet phrase line.
        Assert.Equal(48, plan.DurationBars);
        Assert.Equal(48 * Bar, plan.DurationSeconds, 6);
        double fadeStart = plan.SourceTriggerSeconds + plan.OutgoingHoldShare!.Value * plan.DurationSeconds;
        Assert.True(fadeStart >= 191.4, $"fades from {fadeStart:0.0} s, while the voice sings until 191.4 s");
        Assert.Contains("(16+32 bars) · holds until the vocal ends", plan.Reason);
    }

    [Fact]
    public void WithoutAnythingKnownOrSungAfterTheDrop_ThePlanIsWhatItWas()
    {
        var plain = DropSync(Outgoing(), Incoming());
        Assert.Equal(32, plain.DurationBars);
        Assert.Null(plain.OutgoingHoldShare);

        Assert.Equal(plain, DropSync(Outgoing() with { VocalSections = [] }, Incoming()));
        Assert.Equal(plain, DropSync(Outgoing() with { VocalSections = [new(100, 150)] }, Incoming()));
        // The quiet scan wins over lyrics that say otherwise.
        Assert.Equal(plain, DropSync(Outgoing() with { VocalSections = [], LyricLines = LyricLines() }, Incoming()));
    }

    [Fact]
    public void AVocalThatEndsInsideTheWindow_KeepsTheLength_ButIsntFaded()
    {
        double voiceEnd = OutDrop + 10 * Bar;
        var plan = DropSync(Outgoing() with { VocalSections = [new(OutDrop - 5, voiceEnd)] }, Incoming());

        Assert.Equal(32, plan.DurationBars);
        Assert.True(plan.SourceTriggerSeconds + plan.OutgoingHoldShare * plan.DurationSeconds >= voiceEnd);
    }

    [Fact]
    public void NoHold_WhenBothTracksWouldSing()
    {
        var b = Incoming() with { VocalSections = [new(32 * 240.0 / 175 + 20, 32 * 240.0 / 175 + 30)] };
        Assert.Null(DropSync(Outgoing() with { VocalSections = Measured }, b).OutgoingHoldShare);
    }

    [Fact]
    public void NoHold_PastTheOutgoingEnd_OrIntoTheIncomingTracksOwnMixOut()
    {
        var a = Outgoing() with { VocalSections = Measured };
        Assert.Null(DropSync(a with { DurationSeconds = 195, LastSound = 194 }, Incoming()).OutgoingHoldShare);
        // Second drop 48 bars after the first: its 32-bar run-up starts 16 bars after the double drop.
        Assert.Null(DropSync(a, Incoming() with { Drop2 = 80 * 240.0 / 175 }).OutgoingHoldShare);
    }

    [Fact]
    public void HalfTimeBpm_OfTheIncomingTrack_CountsItsSecondsRight()
    {
        // The same music stored at 87.5 BPM: its bars are twice as long, so its 32-bar countdown counts as 16.
        var b = Incoming(87.5) with { Drop1 = 32 * 240.0 / 175, Drop2 = 112 * 240.0 / 175, Drop2Countdowns = new[] { 16 } };
        var plan = DropSync(Outgoing() with { VocalSections = Measured }, b);
        Assert.NotNull(plan.OutgoingHoldShare);
        Assert.Equal(plan.RunUpBars + 32, plan.DurationBars);
        // Singing 20 bars into its first drop still blocks the hold, wherever its BPM is stored.
        double sings = 52 * 240.0 / 175;
        Assert.Null(DropSync(Outgoing() with { VocalSections = Measured }, b with { VocalSections = [new(sings, sings + 5)] }).OutgoingHoldShare);
    }

    [Fact]
    public void Rolling_HoldsToo()
    {
        var a = Outgoing() with { DurationSeconds = 330, LastSound = 328 };
        double drop = TransitionPlanner.ComputeSections(a).OutroStart;
        var plan = TransitionPlanner.PlanKind(a with { VocalSections = [new(drop - 4, drop + 17 * Bar)] }, Incoming(), PlannedTransitionKind.Rolling)!;

        Assert.Equal(plan.RunUpBars + 24, plan.DurationBars);
        Assert.NotNull(plan.OutgoingHoldShare);
    }

    [Fact]
    public async Task Playback_KeepsTheVoiceAtFullLevel_AndSwapsTheBassOnTheDrop()
    {
        var a = Outgoing() with { VocalSections = Measured, BeatGrid = Grid(Bpm) };
        var b = Incoming() with { BeatGrid = Grid(175) };
        var plan = DropSync(a, b);
        var pair = (new PlaybackPairTrack(Guid.NewGuid(), Guid.NewGuid(), "a", "8A", 0.8, Bpm), new PlaybackPairTrack(Guid.NewGuid(), Guid.NewGuid(), "b", "8A", 0.8, 175));

        var decision = await new PlaybackTransitionDecider(new PlannedResolver(plan, a, b)).DecideAsync(pair.Item1, pair.Item2);
        Assert.Equal(PlaybackTransitionPath.Planned, decision.Path);
        AssertHolds(decision.Model, plan);
        Assert.Null(decision.Enhanced); // bass trades only with "Double drop" on, and never another plan than shown
        var trading = await new PlaybackTransitionDecider(new PlannedResolver(plan, a, b)).DecideAsync(pair.Item1, pair.Item2, allowEnhanced: true);
        Assert.Same(plan, trading.Enhanced!.Primary);
        Assert.Equal(plan.SourceTriggerSeconds, trading.SourceTriggerSeconds);
        var farTempo = b with { Bpm = 140, BeatGrid = Grid(140) };
        var echo = await new PlaybackTransitionDecider(new PlannedResolver(plan, a, farTempo)).DecideAsync(pair.Item1, pair.Item2, allowEnhanced: true);
        Assert.Equal(PlaybackTransitionPath.EchoOutFallback, echo.Path);
        Assert.Null(echo.Enhanced);

        // Saved with the points the Mix editor stores, it plays the same.
        var shape = TransitionPresetLibrary.HeldShape(plan)!;
        var saved = TransitionRepository.ToDomain(TransitionRepository.ToEntity(new PlaylistTrackTransition
        {
            PlaylistId = Guid.NewGuid(), OutgoingPlaylistTrackId = Guid.NewGuid(), IncomingPlaylistTrackId = Guid.NewGuid(),
            PresetName = plan.PresetName, Type = decision.Model.Type, DurationBars = plan.DurationBars,
            DjFaderRiseStart = shape.RiseStart, DjFaderRiseEnd = shape.RiseEnd,
            DjFaderBassSwap = shape.BassSwap, DjFaderOutgoingFadeStart = shape.OutgoingFadeStart,
        }, TransitionScopeKind.Playlist, "a", "b", useAsPairDefault: true));
        AssertHolds(saved.ToTransitionModel(), plan);
    }

    private static void AssertHolds(TransitionModel model, TransitionPlan plan)
    {
        Assert.Equal(plan.DurationBars * 4, model.DurationBeats, 6);
        var region = AutoMixBusSampleProvider.BuildRegion(model, 480_000);
        var engine = new SLSKDONET.Services.Audio.TransitionEngine();
        TransitionAutomation At(double seconds) =>
            engine.CalculateAutomation(region, (long)((seconds - plan.SourceTriggerSeconds) / plan.DurationSeconds * 480_000));

        var beforeDrop = At(OutDrop - 0.5);
        Assert.Equal((1f, 0f), (beforeDrop.OutgoingLowGain, beforeDrop.IncomingLowGain));
        var afterDrop = At(OutDrop + 0.5);
        Assert.Equal((0f, 1f), (afterDrop.OutgoingLowGain, afterDrop.IncomingLowGain));
        Assert.Equal(1f, afterDrop.IncomingGain, 3);
        foreach (double second in new[] { 160, 172.5, 176.5, 180, 185, 191.4 })
            Assert.Equal(1f, At(second).OutgoingGain, 3);
        Assert.True(At(plan.SourceTriggerSeconds + plan.DurationSeconds - 0.01).OutgoingGain < 0.05f);
    }

    [Fact]
    public void ThePreview_FollowsTheSameFaders()
    {
        const int rate = 8000;
        var plan = DropSync(Outgoing() with { VocalSections = Measured }, Incoming());
        var model = TransitionPresetLibrary.BuildForPlan(plan);
        // Only the outgoing track sounds (a 1 kHz tone, above the bass split), so the level is its fader.
        var mixed = TransitionDsp.Build(new Tone(rate, 0.5f), new Tone(rate, 0f), model, Bpm);
        var samples = new float[(int)(plan.DurationSeconds * rate)];
        for (int read = 0; read < samples.Length;)
            read += mixed.Read(samples, read, Math.Min(4096, samples.Length - read));
        float Peak(double second)
        {
            int at = (int)((second - plan.SourceTriggerSeconds) * rate);
            return samples.Skip(at).Take(rate / 10).Max(Math.Abs);
        }

        float atTheDrop = Peak(OutDrop + 1);
        Assert.True(atTheDrop > 0.4f);
        Assert.Equal(atTheDrop, Peak(191), 2);
        Assert.True(Peak(plan.SourceTriggerSeconds + plan.DurationSeconds - 0.15) < 0.1f);
    }

    [Fact]
    public void LyricsWithoutTiming_KeepTheVoiceToThePhraseLine_WithoutALongerMix()
    {
        var plain = DropSync(Outgoing(), Incoming());
        var plan = DropSync(Outgoing() with { SingsSomewhere = true }, Incoming());

        Assert.Equal((plain.SourceTriggerSeconds, plain.TargetTriggerSeconds, plain.DurationBars),
            (plan.SourceTriggerSeconds, plan.TargetTriggerSeconds, plan.DurationBars));
        Assert.Equal(30 / 32.0, plan.OutgoingHoldShare); // full level until 2 bars before the end
        Assert.Contains("it sings", plan.Reason);

        // Two singers at once is worse than a faded line, whether that is known or only likely.
        double inDrop = 32 * 240.0 / 175;
        Assert.Null(DropSync(Outgoing() with { SingsSomewhere = true }, Incoming() with { VocalSections = [new(inDrop + 5, inDrop + 9)] }).OutgoingHoldShare);
        Assert.Null(DropSync(Outgoing() with { SingsSomewhere = true }, Incoming() with { VocalSections = null, SingsSomewhere = true }).OutgoingHoldShare);
        // A measurement that found no voice wins over the words.
        Assert.Equal(plain, DropSync(Outgoing() with { SingsSomewhere = true, VocalSections = [] }, Incoming()));
    }

    [Fact]
    public void OnlyRealSimultaneousSinging_IsAClash()
    {
        double inDrop = 32 * 240.0 / 175, start = OutDrop - 16 * Bar, inStart = inDrop - 16 * 240.0 / 175;
        // The outgoing line ends, then the incoming one starts: a hand-over.
        var a = Outgoing() with { VocalSections = [new(start, start + 8)] };
        Assert.False(DropSync(a, Incoming() with { VocalSections = [new(inStart + 9, inStart + 15)] }).VocalClash);
        Assert.True(DropSync(a, Incoming() with { VocalSections = [new(inStart + 4, inStart + 15)] }).VocalClash);
        // Timed lyrics count like a measurement.
        Assert.True(DropSync(Outgoing() with { LyricLines = a.VocalSections }, Incoming() with { VocalSections = [new(inStart + 4, inStart + 15)] }).VocalClash);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("Instrumental", false)]
    [InlineData("[Verse 1]\n[Chorus]\nCome on, come on\n[Drop]", false)]
    [InlineData("one two three four five\nsix seven eight nine ten\neleven twelve thirteen fourteen fifteen\nsixteen seventeen eighteen nineteen twenty", true)]
    public void ManyWords_MeanSomebodySings(string? lyrics, bool sings) => Assert.Equal(sings, LyricTiming.HasSungText(lyrics));

    [Fact]
    public void LyricLines_EndAtTheNextLine_ABreak_OrAfterAHeldLastWord()
    {
        var sung = LyricTiming.SungLines([(10, "twelve chars"), (12, "twelve chars"), (14, ""), (30, "twelve chars")]);

        Assert.Equal(3, sung.Count);
        Assert.Equal(new VocalSection(10, 12), sung[0]);
        Assert.Equal(new VocalSection(12, 14), sung[1]);
        Assert.InRange(sung[2].End, 30 + LyricTiming.SustainSeconds + 1, 30 + LyricTiming.SustainSeconds + 2);
        Assert.Empty(LyricTiming.SungLines([]));
    }

    private static List<double> Grid(double bpm) => Enumerable.Range(0, (int)(239 * bpm / 60)).Select(i => i * 60 / bpm).ToList();

    private sealed class PlannedResolver(TransitionPlan plan, TrackStructure a, TrackStructure b) : ITransitionResolver
    {
        public Task<ResolvedTransition> ResolveAsync(TransitionScopeKind scopeKind, Guid scopeId, Guid outgoingItemId, Guid incomingItemId,
            string? outgoingTrackHash, string? incomingTrackHash, double compatibilityScore = 0.75,
            ITransitionRepository? storeOverride = null, CancellationToken ct = default) =>
            Task.FromResult(new ResolvedTransition(ResolvedTransitionSource.Auto, "Auto", null, null, false, plan, a, b));
    }

    private sealed class Tone(int rate, float level) : ISampleProvider
    {
        private long _n;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(rate, 1);
        public int Read(float[] buffer, int offset, int count)
        {
            for (int i = 0; i < count; i++) buffer[offset + i] = level * (float)Math.Sin(2 * Math.PI * 1000 * _n++ / rate);
            return count;
        }
    }
}
