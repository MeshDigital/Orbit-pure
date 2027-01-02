using System.Linq;
using SLSKDONET.Engine.Transitions;
using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

/// <summary>What the Sync button says: in sync only when the engine measured it, else the real reason.</summary>
public class PlayerSyncStatusTests
{
    private static TrackStructure Track(double bpm, bool grid = true, bool doubtful = false) => new()
    {
        Bpm = bpm, DurationSeconds = 200, GridDoubtful = doubtful,
        BeatGrid = grid ? Enumerable.Range(0, 400).Select(i => i * 60 / bpm).ToArray() : null,
    };

    private static PlayerViewModel.SyncInfo Say(MixSync? mix, TrackStructure? a, TrackStructure? b, double? held = 174, bool known = true) =>
        PlayerViewModel.DescribeSync(true, held, mix, "One", "Two", known, a, b);

    [Fact]
    public void InSync_OnlyWhenMeasured()
    {
        Assert.True(Say(MixSync.Bars, Track(174), Track(172)).InSync);
        Assert.Contains("different beats", Say(MixSync.Beats, Track(174), Track(172)).Text);
        foreach (var mix in new MixSync?[] { null, MixSync.None, MixSync.Tempo }) Assert.False(Say(mix, Track(174), Track(172)).InSync);
        Assert.False(PlayerViewModel.DescribeSync(false, null, null, "One", "Two", true, Track(174), Track(174)).Problem);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(10, true)]   // one press: still within what counts as together
    [InlineData(20, false)]
    [InlineData(-40, false)]
    public void ANudgeOffTheBeat_IsNoLongerInSync_ButNotAProblem(double nudge, bool inSync)
    {
        foreach (var mix in new[] { MixSync.Bars, MixSync.Beats })
        {
            var info = PlayerViewModel.DescribeSync(true, 174, mix, "One", "Two", true, Track(174), Track(172), nudge);
            Assert.Equal((inSync, false), (info.InSync, info.Problem));
            Assert.Equal(!inSync, info.Text.StartsWith($"Nudged {nudge:+0;-0} ms by ear"));
        }
        // Without lined-up beats the real reason stays.
        Assert.Contains("check the beat grid", PlayerViewModel.DescribeSync(true, 174, MixSync.Tempo, "One", "Two", true, Track(174, grid: false), Track(172), nudge).Text);
    }

    [Fact]
    public void WithoutClearDrums_ItSaysTheGridsMeet_ButNotThatItIsInSync()
    {
        var heard = new TrackStructure { Bpm = 174, DurationSeconds = 200, HitsHeard = true };
        var info = Say(MixSync.Grids, heard, Track(174));
        Assert.Equal((false, false), (info.InSync, info.Problem));
        Assert.Contains("The drums of Two don't", info.Text);
        Assert.Contains("The drums of One don't", Say(MixSync.Grids, Track(174), heard).Text);
        Assert.Contains("these tracks", Say(MixSync.Grids, Track(174), Track(174)).Text);
    }

    [Fact]
    public void ABadGrid_IsNamed_WithTheTrackToOpen()
    {
        var outgoing = Say(MixSync.Tempo, Track(174, doubtful: true), Track(174));
        Assert.Equal((PlayerViewModel.SyncSide.Outgoing, true), (outgoing.Grid, outgoing.Problem));
        Assert.Contains("check the beat grid of One", outgoing.Text);
        var incoming = Say(MixSync.Tempo, Track(174), Track(174, grid: false));
        Assert.Equal(PlayerViewModel.SyncSide.Incoming, incoming.Grid);
        Assert.Contains("check the beat grid of Two", incoming.Text);
    }

    [Fact]
    public void TheOtherReasons_AreSaidToo()
    {
        Assert.Contains("128.0 BPM, too far from 174.0", Say(MixSync.None, Track(174), Track(128)).Text);
        Assert.Contains("Two isn't analysed", Say(MixSync.None, Track(174), null).Text);
        Assert.Contains("BPM of One isn't known", Say(null, null, Track(174), held: null).Text);
        Assert.Contains("Turn on Mix", Say(null, Track(174), Track(172)).Text);
        Assert.False(Say(MixSync.None, null, null, known: false).Problem); // still being read
    }
}
