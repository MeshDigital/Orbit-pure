using SLSKDONET.Models;
using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

/// <summary>Where the two tracks of a mix meet (Cue Forge V2): it must say what really lands together.</summary>
public class MixMeetingTests
{
    private static readonly TransitionOverlayModel Mix = new()
    {
        ProjectBpm = 120, OutgoingBpm = 120, IncomingBpm = 100, IncomingPlaybackRate = 1.2,
        SourceTrigger = 100, TargetTrigger = 24, WindowSeconds = 32,
    };

    private static OrbitCue Drop(double at, string name) => new() { Timestamp = at, Name = name, Role = CueRole.Drop };

    [Fact]
    public void TwoDropsThatLandTogether_AreTheMeetingPlace()
    {
        // 16 s into the mix the outgoing track is at 116 and the incoming, playing 1.2 times as fast, at 43.2.
        OrbitCue[] a = { Drop(50, "[DROP 1]"), Drop(116, "[DROP 2]") }, b = { Drop(43.2, "[DROP 1]") };
        double meet = MixMeeting.Find(Mix, a, b);
        Assert.Equal(16, meet, 6);
        Assert.Equal("Drop 2", MixMeeting.Name(a, Mix.OutgoingTrackTime(meet)));
        Assert.Equal("Drop 1", MixMeeting.Name(b, Mix.IncomingTrackTime(meet)));
    }

    [Fact]
    public void DropsABeatApart_DontMeet()
    {
        OrbitCue[] a = { Drop(116, "[DROP 2]") }, b = { Drop(43.8, "[DROP 1]") }; // half a second late
        Assert.Null(MixMeeting.FindDrops(Mix, a, b));
        Assert.Equal(0, MixMeeting.Find(Mix, a, b)); // no fader shape: where the mix starts
        Assert.Equal(CueForgeGrid.FormatTime(100), MixMeeting.Name(a, 100)); // no cue there, so the time
    }

    [Theory]
    [InlineData(132.53, "Drop 2")] // the mix is on the beat, the cue on the hit
    [InlineData(132.76, null)]     // most of a beat away: not on the cue
    public void ACueJustBesideTheMeetingPlace_StillNamesIt(double at, string? name)
    {
        OrbitCue[] cues = { Drop(132.46, "[DROP 2]") };
        Assert.Equal(name ?? CueForgeGrid.FormatTime(at), MixMeeting.Name(cues, at));
    }

    [Fact]
    public void MovingOneTrack_KeepsTheOther_AndThePlaceWhereTheyMeet()
    {
        var (source, target, meet) = MixMeeting.MeetAt(Mix, 16, isOutgoing: false, 60);
        Assert.Equal((100, 16), (source, meet));
        Assert.Equal(60, (Mix with { SourceTrigger = source, TargetTrigger = target }).IncomingTrackTime(meet), 6);

        (source, target, meet) = MixMeeting.MeetAt(Mix, 16, isOutgoing: true, 90);
        Assert.Equal((74, 24, 16), (source, target, meet));
    }

    [Fact]
    public void ACueNearTheStart_StartsTheMixLater_SoTheCuesStillMeet()
    {
        var (source, target, meet) = MixMeeting.MeetAt(Mix, 16, isOutgoing: false, 6); // only 5 s of music before it
        var moved = Mix with { SourceTrigger = source, TargetTrigger = target };
        Assert.Equal(0, target, 6);
        Assert.Equal(6, moved.IncomingTrackTime(meet), 6);
        Assert.Equal(116, moved.OutgoingTrackTime(meet), 6);
    }

    [Theory]
    [InlineData(true, 108, 8)]
    [InlineData(false, 33.6, 8)] // the same 8 s later, in the faster track
    [InlineData(true, 200, 0)]   // never after the place where they meet
    [InlineData(true, 70, 36)]   // earlier than the incoming track has music for: as early as it can
    public void MovingTheStart_KeepsWhatMeets(bool outgoing, double at, double expected)
    {
        var (source, target, meet) = MixMeeting.StartAt(Mix, 16, outgoing, at);
        var moved = Mix with { SourceTrigger = source, TargetTrigger = target };
        Assert.Equal(expected, meet, 6);
        Assert.Equal(116, moved.OutgoingTrackTime(meet), 6);
        Assert.Equal(43.2, moved.IncomingTrackTime(meet), 6);
        Assert.True(source >= 0 && target >= 0);
    }

    [Theory]
    [InlineData(-5, 4, -0.225)]  // the start may stand near the right edge…
    [InlineData(5, 4, 0.975)]    // …and the end near the left, a tenth of the view always shows the track
    [InlineData(0.3, 4, 0.3)]
    [InlineData(5, 0.05, -1)]    // zoomed far out: the whole track is shorter than that tenth
    public void ALinkedTrack_NeverScrollsOutOfView(double scroll, double zoom, double expected) =>
        Assert.Equal(expected, CueForgeGrid.ClampLinkedScroll(scroll, zoom), 6);

    [Fact]
    public void TheBassStrip_ChangesTrackAtAHardSwap_ElseBothSound()
    {
        Assert.Equal((32, 0), SLSKDONET.Views.Avalonia.Controls.TransitionOverlayControl.BassSpans(Mix));
        var swap = Mix with { Markers = new[] { new OverlayMarker(12, "Bass swap") } };
        Assert.Equal((12, 12), SLSKDONET.Views.Avalonia.Controls.TransitionOverlayControl.BassSpans(swap));
    }
}
