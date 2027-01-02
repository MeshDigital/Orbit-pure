using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Moq;
using NAudio.Wave;
using SLSKDONET.Engine.Transitions;
using SLSKDONET.Services;
using SLSKDONET.Services.Timeline;
using Xunit;

namespace SLSKDONET.Tests.Services.Audio;

/// <summary>
/// The player's Sync button (plan step CM6), heard: the playing file has a click on every beat on the left,
/// the next one on the right, so the rendered sound shows whether the beats fall together.
/// </summary>
public sealed class PlayerSyncTests : IDisposable
{
    private const int Rate = 8000;
    private readonly List<string> _files = new();
    private readonly List<(float Left, float Right)> _out = new();
    private ISampleProvider _source = null!;

    [Theory]
    [InlineData(120, 120, 0.13)]
    [InlineData(120, 120, 0.31)]
    [InlineData(120, 124, 0.2)]
    [InlineData(124, 120, 0.4)]
    [InlineData(87, 174, 0.25)] // half and double time
    [InlineData(174, 87, 0.25)]
    public void WithSync_AMixIntoAnOffBeatPoint_PutsTheKicksTogether(double outBpm, double inBpm, double mixIn)
    {
        double without = WorstOffsetMs(sync: false, outBpm, inBpm, mixIn, out var off);
        double with = WorstOffsetMs(sync: true, outBpm, inBpm, mixIn, out var on);
        Assert.True(without > 30, $"the pair has to be off without Sync, or this proves nothing: {without:0.0} ms");
        Assert.True(with <= 3, $"{with:0.0} ms apart");
        Assert.Null(off);
        Assert.True(on is MixSync.Beats or MixSync.Bars, $"{on}");
    }

    private double WorstOffsetMs(bool sync, double outBpm, double inBpm, double mixIn, out MixSync? reported)
    {
        _out.Clear();
        using var sut = NewPlayer();
        sut.SyncEnabled = sync;
        sut.Play(Clicks(30, outBpm, left: true), fileBpm: outBpm);
        Arm(sut, Clicks(40, inBpm, left: false), outBpm, inBpm, mixOut: 8.05, mixIn);
        Render(() => sut.LiveMix?.IsRunning == true, 12);
        int from = _out.Count;
        reported = sut.LiveMix!.Sync;
        Render(() => sut.LiveMix is null, 12);
        return ApartMs(from, outBpm <= inBpm);
    }

    /// <summary>The furthest a click of the slower track is from the other's nearest, while both are loud enough to hear.</summary>
    private double ApartMs(int from, bool leftIsSlower)
    {
        var left = Onsets(from, s => s.Left);
        var right = Onsets(from, s => s.Right);
        var (few, many) = leftIsSlower ? (left, right) : (right, left);
        int margin = Rate / 4;
        var both = few.Where(a => many.Count > 0 && a > many[0] - margin && a < many[^1] + margin).ToList();
        Assert.True(both.Count >= 4, $"{left.Count} and {right.Count} clicks, {both.Count} together");
        return both.Max(a => many.Min(b => Math.Abs(a - b))) * 1000.0 / Rate;
    }

    [Fact]
    public void TheHeldTempo_StaysFromTrackToTrack_AndOffGlidesBack()
    {
        using var sut = NewPlayer();
        sut.SyncEnabled = true;
        sut.Play(Clicks(30, 120, true), fileBpm: 120);
        Assert.Equal(120, sut.SyncBpm!.Value, 6);
        Arm(sut, Clicks(90, 124, false), 120, 124, 8, 0);
        Render(() => sut.LiveMix?.IsRunning == true, 12);
        Render(() => sut.LiveMix is null, 12);
        Render(() => false, 5);
        Assert.Equal(120.0 / 124, sut.CurrentPlaybackSpeed, 6);
        Assert.Equal(120, sut.SyncBpm!.Value, 6);

        sut.Pitch = 1.02; // the fader moves the held tempo along
        Assert.Equal(122.4, sut.SyncBpm!.Value, 6);
        sut.Pitch = 1.0;

        sut.SyncEnabled = false;
        Assert.Null(sut.SyncBpm);
        Assert.Equal(120.0 / 124, sut.CurrentPlaybackSpeed, 3); // no jump
        double last = sut.CurrentPlaybackSpeed;
        for (int i = 0; i < 40; i++)
        {
            Render(() => false, 1);
            Assert.InRange(sut.CurrentPlaybackSpeed - last, -1e-9, 0.004);
            last = sut.CurrentPlaybackSpeed;
        }
        Assert.Equal(1.0, last, 6);
    }

    [Fact]
    public void SwitchingOnDuringAGlide_KeepsTheTempoThatIsHeard()
    {
        using var sut = NewPlayer();
        sut.Play(Clicks(30, 120, true), fileBpm: 120);
        Arm(sut, Clicks(90, 124, false), 120, 124, 8, 0);
        Render(() => sut.LiveMix?.IsRunning == true, 12);
        Render(() => sut.LiveMix is null, 12);
        Render(() => false, 10);
        double heard = sut.CurrentPlaybackSpeed;
        Assert.InRange(heard, 120.0 / 124 + 0.002, 0.999);

        sut.SyncEnabled = true;
        Render(() => false, 5);
        Assert.Equal(heard, sut.CurrentPlaybackSpeed, 6);
        Assert.Equal(heard * 124, sut.SyncBpm!.Value, 4);
    }

    [Fact]
    public void ATrackTooFarAway_IsReported_AndItsTempoIsHeldFromThere()
    {
        using var sut = NewPlayer();
        sut.SyncEnabled = true;
        sut.Play(Clicks(30, 120, true), fileBpm: 120);
        Arm(sut, Clicks(40, 140, false), 120, 140, 8, 0);
        Assert.Equal(MixSync.None, sut.LiveMix!.Sync);
        Render(() => sut.LiveMix?.IsRunning == true, 12);
        Render(() => sut.LiveMix is null, 12);
        Assert.Equal(1.0, sut.CurrentPlaybackSpeed, 6);
        Assert.Equal(140, sut.SyncBpm!.Value, 6);
    }

    [Fact]
    public void ADoubtfulGrid_IsNeverLinedUpTo()
    {
        using var sut = NewPlayer();
        sut.SyncEnabled = true;
        sut.Play(Clicks(30, 120, true), fileBpm: 120);
        Arm(sut, Clicks(40, 120, false), 120, 120, 8.05, 0.2, doubtful: true);
        Assert.Equal(MixSync.Tempo, sut.LiveMix!.Sync);
        Assert.Equal(8.05, sut.ScheduledMixStartSeconds!.Value, 6);
    }

    [Fact]
    public void AnUnknownBpm_IsNotTakenFor128()
    {
        using var sut = NewPlayer();
        sut.SyncEnabled = true;
        sut.Play(Clicks(30, 126, true), fileBpm: 126);
        var next = Clicks(40, 100, false);
        sut.PreloadNext(next);
        sut.SetPendingTransitionForNext(next, TransitionPresetLibrary.BuildUnreadyFallback(), 128, null, null, "EchoOut", 126);
        sut.SetSyncGrids(next, Grid(126), null);
        Assert.Equal(MixSync.None, sut.LiveMix!.Sync);
    }

    [Fact]
    public void MixNow_WaitsForTheNextBar()
    {
        using var sut = NewPlayer();
        sut.SyncEnabled = true;
        sut.Play(Clicks(60, 120, true), fileBpm: 120);
        Arm(sut, Clicks(60, 120, false), 120, 120, 40, 4); // comes in on the first beat of a bar
        Render(() => false, 5.3);
        Assert.True(sut.TriggerMixNow());
        Assert.False(sut.LiveMix!.IsRunning);
        Render(() => sut.LiveMix?.IsRunning == true, 3);
        Assert.Equal(6.0, _out.Count / (double)Rate, 2);
        Assert.Equal(MixSync.Bars, sut.LiveMix!.Sync);
    }

    [Fact]
    public void WithoutSync_MixNowStartsAtOnce()
    {
        using var sut = NewPlayer();
        sut.Play(Clicks(60, 120, true), fileBpm: 120);
        Arm(sut, Clicks(60, 120, false), 120, 120, 40, 4);
        Render(() => false, 5.3);
        Assert.True(sut.TriggerMixNow());
        Render(() => sut.LiveMix?.IsRunning == true, 3);
        Assert.Equal(5.3, _out.Count / (double)Rate, 2);
    }

    [Theory]
    [InlineData(HoldLoopPlacement.Before)]
    [InlineData(HoldLoopPlacement.During)]
    public void ALoop_KeepsTheBeatsTogether(HoldLoopPlacement placement)
    {
        using var sut = NewPlayer();
        sut.SyncEnabled = true;
        sut.Play(Clicks(40, 120, true), fileBpm: 120);
        Arm(sut, Clicks(60, 120, false), 120, 120, 16.07, 0.2, loop: new HoldLoopSettings(placement, 1, 2));
        Assert.NotNull(sut.LiveMix!.Loop);
        Render(() => sut.LiveMix?.IsRunning == true, 25);
        int from = _out.Count;
        Render(() => sut.LiveMix is null, 15);
        Assert.InRange(ApartMs(from, leftIsSlower: true), 0, 3);
    }

    // ── Nudge ─────────────────────────────────────────────────────────────

    /// <summary>How much later (ms) the incoming clicks come than the outgoing ones, from there to the end of what was rendered.</summary>
    private double IncomingLateMs(int from)
    {
        var left = Onsets(from, s => s.Left);
        var right = Onsets(from, s => s.Right);
        Assert.True(left.Count >= 2 && right.Count >= 2, $"{left.Count} and {right.Count} clicks");
        // A click whose partner fell just outside the window says nothing.
        var pairs = right.Select(r => (r - left.MinBy(l => Math.Abs(l - r))) * 1000.0 / Rate).Where(ms => Math.Abs(ms) < 250).ToList();
        Assert.True(pairs.Count >= 2, $"{pairs.Count} pairs");
        return pairs.Average();
    }

    [Theory]
    [InlineData(10)]
    [InlineData(-10)]
    [InlineData(40)]
    [InlineData(-120)]
    public void Nudging_WhileTheMixPlays_MovesTheIncomingTrackByThatMuch(double ms)
    {
        using var sut = NewPlayer();
        sut.Play(Clicks(30, 120, left: true), fileBpm: 120);
        Arm(sut, Clicks(40, 120, left: false), 120, 120, mixOut: 8, mixIn: 0);
        Render(() => sut.LiveMix?.IsRunning == true, 12);
        Render(() => false, 2);
        double before = IncomingLateMs(_out.Count - (int)(1.2 * Rate));
        Assert.True(sut.NudgeMix(ms));
        Assert.Equal(ms, sut.LiveMix!.NudgeMilliseconds);
        Render(() => false, 4.4); // 120 ms takes 3 s
        Assert.InRange(IncomingLateMs(_out.Count - (int)(1.2 * Rate)) - (before - ms), -0.6, 0.6);
    }

    [Theory]
    [InlineData(false, 30)]
    [InlineData(true, 30)]
    [InlineData(true, -40)]
    public void Nudging_BeforeTheMix_StartsItThatMuchSoonerOrLater(bool sync, double ms)
    {
        using var sut = NewPlayer();
        sut.SyncEnabled = sync;
        sut.Play(Clicks(30, 120, left: true), fileBpm: 120);
        Arm(sut, Clicks(40, 120, left: false), 120, 120, mixOut: 8, mixIn: 0);
        for (int i = 0; i < Math.Abs(ms) / 10; i++) Assert.True(sut.NudgeMix(Math.Sign(ms) * 10));
        Assert.Equal(ms, sut.LiveMix!.NudgeMilliseconds, 6);
        Render(() => sut.LiveMix?.IsRunning == true, 12);
        Assert.Equal(ms, sut.LiveMix!.NudgeMilliseconds, 6);
        // The grids are together; your ear moved it on purpose.
        if (sync) Assert.Equal(MixSync.Bars, sut.LiveMix!.Sync);
        int from = _out.Count + (int)(1.7 * Rate);
        Render(() => false, 4);
        Assert.InRange(IncomingLateMs(from) + ms, -1.1, 1.1);
    }

    [Fact]
    public void AKeptNudge_IsUsedAgain_UntilTheMixLinesUpInAnotherWay()
    {
        using var sut = NewPlayer();
        sut.Play(Clicks(40, 120, left: true), fileBpm: 120);
        var next = Clicks(40, 120, left: false);
        Arm(sut, next, 120, 120, mixOut: 8, mixIn: 0);
        sut.SetMixNudge(next, new(20, 8, 0));
        Assert.Equal(20, sut.LiveMix!.NudgeMilliseconds);
        Assert.Equal(7.98, sut.ScheduledMixStartSeconds!.Value, 6);

        void Plan(double mixOut, double mixIn) =>
            sut.SetPendingTransitionForNext(next, TransitionPresetLibrary.Build("Blend", durationBarsOverride: 4), 120, mixOut, mixIn, "Blend", 120);
        Plan(16, 0); // whole beats later
        Assert.Equal(20, sut.LiveMix!.NudgeMilliseconds);
        Plan(8.1, 0); // the cue was moved
        Assert.Equal(0, sut.LiveMix!.NudgeMilliseconds);
        Assert.Equal(8.1, sut.ScheduledMixStartSeconds!.Value, 6);
        Plan(8, 0.25);
        Assert.Equal(0, sut.LiveMix!.NudgeMilliseconds);
        Plan(8, 0);
        Assert.Equal(20, sut.LiveMix!.NudgeMilliseconds);
    }

    [Fact]
    public void Nudging_StopsAtItsLimit_AndNeedsAMix()
    {
        using var sut = NewPlayer();
        Assert.False(sut.NudgeMix(10));
        sut.Play(Clicks(30, 120, left: true), fileBpm: 120);
        Assert.False(sut.NudgeMix(10));
        Arm(sut, Clicks(40, 120, left: false), 120, 120, mixOut: 8, mixIn: 0);
        Assert.True(sut.NudgeMix(1000));
        Assert.Equal(SLSKDONET.Services.Audio.MixNudge.MaxMilliseconds, sut.LiveMix!.NudgeMilliseconds);
        Assert.False(sut.NudgeMix(10));
    }

    /// <summary>The engine counts where a track is; a nudge it did not count would put the next mix off by as much.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public void AfterANudgedMix_TheNextMixStillStartsOnTheBeat(double ms)
    {
        using var sut = NewPlayer();
        sut.Play(Clicks(30, 120, left: false), fileBpm: 120);
        Arm(sut, Clicks(40, 120, left: true), 120, 120, mixOut: 8, mixIn: 0);
        Render(() => sut.LiveMix?.IsRunning == true, 12);
        if (ms != 0) Assert.True(sut.NudgeMix(ms));
        Render(() => sut.LiveMix is null, 12);
        Arm(sut, Clicks(40, 120, left: false), 120, 120, mixOut: 16, mixIn: 0);
        Render(() => sut.LiveMix?.IsRunning == true, 14);
        int from = _out.Count + (int)(1.7 * Rate);
        Render(() => false, 4);
        Assert.InRange(IncomingLateMs(from), -1.1, 1.1);
    }

    [Fact]
    public void ASavedLoopCue_KeepsItsPlace_AndTheStatusSaysTheBeatsAreOff()
    {
        using var sut = NewPlayer();
        sut.SyncEnabled = true;
        sut.Play(Clicks(40, 120, true), fileBpm: 120);
        Arm(sut, Clicks(60, 120, false), 120, 120, 16, 0.2, loop: new HoldLoopSettings(HoldLoopPlacement.Before, 1, 2, 14, 16));
        Assert.Equal(16, sut.ScheduledMixStartSeconds!.Value, 6);
        Assert.Equal(MixSync.Tempo, sut.LiveMix!.Sync);
    }

    [Theory]
    [InlineData(120, 120, 10.0, 0.0, 10.0)]
    [InlineData(120, 120, 10.0, 0.2, 10.2)]
    [InlineData(120, 120, 10.0, 0.3, 9.8)]    // half a beat away at most
    [InlineData(87, 174, 0.0, 0.1, 0.2)]      // seconds of the 87 file
    public void Align_MovesTheStartToTheNearestSharedBeat(double outBpm, double inBpm, double at, double mixIn, double expected)
    {
        // 87 next to 174 play at the same speed, so 0.1 s into one is 0.1 s into the other.
        if (inBpm / outBpm > 1.8) expected = mixIn;
        Assert.Equal(expected, BeatSync.Align(Grid(outBpm), at, Grid(inBpm), mixIn), 6);
    }

    [Fact]
    public void AGrid_CountsAlongItsTicks_AndKnowsWhenNotToBeTrusted()
    {
        var steady = new SyncGrid(120, Enumerable.Range(0, 200).Select(i => 0.1 + i * 0.5).ToArray(), 1.1);
        Assert.True(steady.Trusted);
        Assert.Equal(0, steady.BeatAt(1.1), 9);
        Assert.Equal(-2, steady.BeatAt(0.1), 9);
        Assert.Equal(4.5, steady.BeatAt(3.35), 9);
        Assert.Equal(400, steady.BeatAt(201.1), 9); // past the last tick

        var halfRate = new SyncGrid(120, Enumerable.Range(0, 100).Select(i => (double)i).ToArray(), 0);
        Assert.Equal(6, halfRate.BeatAt(3), 9);

        Assert.False(new SyncGrid(130, Enumerable.Range(0, 200).Select(i => i * 0.5).ToArray(), 0).Trusted); // another BPM than its ticks
        Assert.False(new SyncGrid(120, null, 0).Trusted);
        Assert.False(new SyncGrid(120, Enumerable.Range(0, 200).Select(i => i * 0.5).ToArray(), 0, doubtful: true).Trusted);
    }

    [Fact]
    public void GridsThatMeet_WithoutHeardDrums_AreNotCalledInSync()
    {
        using var sut = NewPlayer();
        sut.SyncEnabled = true;
        sut.Play(Clicks(40, 120, true), fileBpm: 120);
        string next = Clicks(60, 120, false);
        Arm(sut, next, 120, 120, 8.05, 0.2);
        Assert.Equal(MixSync.Beats, sut.LiveMix!.Sync is MixSync.Bars ? MixSync.Beats : sut.LiveMix.Sync);
        sut.SetSyncGrids(next, Grid(120), new SyncGrid(120, Enumerable.Range(0, 400).Select(i => i * 0.5).ToArray(), 0, heard: false));
        Assert.Equal(MixSync.Grids, sut.LiveMix!.Sync);
    }

    private static SyncGrid Grid(double bpm, bool doubtful = false) =>
        new(bpm, Enumerable.Range(0, 400).Select(i => i * 60 / bpm).ToArray(), 0, doubtful);

    private static void Arm(AudioPlayerService sut, string next, double outBpm, double inBpm, double mixOut, double mixIn,
        bool doubtful = false, HoldLoopSettings? loop = null)
    {
        sut.PreloadNext(next);
        var mix = TransitionPresetLibrary.Build("Blend", durationBarsOverride: 4);
        mix.HoldLoop = loop;
        sut.SetPendingTransitionForNext(next, mix, inBpm, mixOut, mixIn, "Blend", outBpm);
        sut.SetSyncGrids(next, Grid(outBpm), Grid(inBpm, doubtful));
    }

    private void Render(Func<bool> done, double maxSeconds)
    {
        var buffer = new float[2 * 8]; // 1 ms
        int end = _out.Count + (int)(maxSeconds * Rate);
        while (_out.Count < end && !done())
        {
            _source.Read(buffer, 0, buffer.Length);
            for (int i = 0; i < buffer.Length; i += 2) _out.Add((buffer[i], buffer[i + 1]));
        }
    }

    /// <summary>Where each click is loudest.</summary>
    private List<int> Onsets(int from, Func<(float Left, float Right), float> side)
    {
        var found = new List<int>();
        for (int i = from; i < _out.Count; i++)
        {
            if (Math.Abs(side(_out[i])) < 0.02) continue;
            int best = i, end = Math.Min(_out.Count, i + Rate / 50);
            for (int j = i; j < end; j++) if (Math.Abs(side(_out[j])) > Math.Abs(side(_out[best]))) best = j;
            found.Add(best);
            i = end + Rate / 50;
        }
        return found;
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

    private string Clicks(double seconds, double bpm, bool left)
    {
        var path = Path.Combine(Path.GetTempPath(), $"playersync-{Guid.NewGuid():N}.wav");
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2));
        double beat = 60 / bpm * Rate;
        for (int i = 0; i < (int)(seconds * Rate); i++)
        {
            float v = i - Math.Round(Math.Floor((i + 0.5) / beat) * beat) is >= 0 and < 8 ? 0.9f : 0f;
            writer.WriteSample(left ? v : 0f);
            writer.WriteSample(left ? 0f : v);
        }
        _files.Add(path);
        return path;
    }

    public void Dispose()
    {
        foreach (var file in _files) if (File.Exists(file)) File.Delete(file);
    }
}
