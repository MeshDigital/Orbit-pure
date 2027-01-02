using System.Collections.Generic;
using System.Linq;
using SLSKDONET.Engine.Cueing;
using SLSKDONET.Models;
using Xunit;

namespace SLSKDONET.Tests.Engine;

public class DropCountdownCuesTests
{
    // 174 BPM: one bar = 240/174 s. Downbeat at 0.5 s, 300 s track.
    private const double Bpm = 174, Downbeat = 0.5, Duration = 300;
    private static readonly double Bar = 240.0 / Bpm;
    private static double AtBar(int n) => Downbeat + n * Bar;
    private static readonly int[] DnB = { 16, 8 };

    private static OrbitCue Auto(double t, string name, CueRole role = CueRole.Custom) =>
        new() { Timestamp = t, Name = name, Role = role, Source = CueSource.Auto, SlotIndex = -1 };

    // ── Templates ──

    [Theory]
    [InlineData("Drum and Bass", 174, DropCountdownCues.DnB)]
    [InlineData("Hardstyle", 150, DropCountdownCues.DnB)]
    [InlineData("Techno", 132, DropCountdownCues.DnB)]
    [InlineData("Tech House", 126, DropCountdownCues.LongBlend)]
    [InlineData("Uplifting Trance", 138, DropCountdownCues.LongBlend)]
    [InlineData("Hip-Hop", 92, DropCountdownCues.QuickMix)]
    [InlineData("Pop", 118, DropCountdownCues.QuickMix)]
    [InlineData(null, 174, DropCountdownCues.DnB)]
    public void Auto_PicksTheTemplateByGenre(string? genre, double bpm, string expected) =>
        Assert.Equal(expected, DropCountdownCues.AutoTemplate(genre, bpm));

    [Fact]
    public void Templates_ResolveToBarsLargestFirst()
    {
        Assert.Equal(new[] { 16, 8 }, DropCountdownCues.ResolveBars(DropCountdownCues.DnB, null, 174));
        Assert.Equal(new[] { 32, 16 }, DropCountdownCues.ResolveBars(DropCountdownCues.LongBlend, null, 124));
        Assert.Equal(new[] { 8, 4 }, DropCountdownCues.ResolveBars(DropCountdownCues.QuickMix, null, 95));
        Assert.Equal(new[] { 32, 16, 8 }, DropCountdownCues.ResolveBars(DropCountdownCues.Custom, null, 174, "8, 32,16"));
        Assert.Empty(DropCountdownCues.ResolveBars(DropCountdownCues.Off, "Drum and Bass", 174));
    }

    [Fact]
    public void OldNumericSettings_BecomeCustom()
    {
        Assert.Equal((DropCountdownCues.Custom, "16,8"), DropCountdownCues.Normalize("16,8", null));
        Assert.Equal(new[] { 16, 8 }, DropCountdownCues.ResolveBars("16,8", "House", 124));
        Assert.Equal(DropCountdownCues.Auto, DropCountdownCues.Normalize("nonsense", null).Mode);
    }

    // ── Layout ──

    [Fact]
    public void Layout_PutsDrop1OnABC_AndDrop2OnDEF()
    {
        var one = DropCountdownCues.Layout(1, AtBar(32), DnB, Bpm);
        Assert.Equal(new[] { ("[IN -16]", 0), ("[IN -8]", 1), ("[DROP 1]", 2) }, one.Select(c => (c.Name, c.SlotIndex)));
        Assert.Equal(AtBar(16), one[0].Timestamp, 6);

        var two = DropCountdownCues.Layout(2, AtBar(96), new[] { 32, 16, 8 }, Bpm);
        // Drop 2's countdowns say IN2, so a CDJ screen never shows two identical labels.
        Assert.Equal(new[] { ("[IN2 -32]", -1), ("[IN2 -16]", 3), ("[IN2 -8]", 4), ("[DROP 2]", 5) }, two.Select(c => (c.Name, c.SlotIndex)));
    }

    [Fact]
    public void Layout_CountdownsAsMemoryCues_LeaveTheirPadsFree_DropsKeepCAndF()
    {
        var one = DropCountdownCues.Layout(1, AtBar(32), DnB, Bpm, countdownsAsMemoryCues: true);
        Assert.Equal(new[] { ("[IN -16]", -1), ("[IN -8]", -1), ("[DROP 1]", 2) }, one.Select(c => (c.Name, c.SlotIndex)));

        var two = DropCountdownCues.Layout(2, AtBar(96), DnB, Bpm, countdownsAsMemoryCues: true);
        Assert.Equal(new[] { ("[IN2 -16]", -1), ("[IN2 -8]", -1), ("[DROP 2]", 5) }, two.Select(c => (c.Name, c.SlotIndex)));
    }

    [Fact]
    public void PlaceDrop_CountdownsAsMemoryCues_StillLinksThemToTheDrop()
    {
        var list = DropCountdownCues.PlaceDrop(new List<OrbitCue>(), AtBar(32), null, DnB, Bpm, Downbeat, Duration, out var drop,
            countdownsAsMemoryCues: true);
        Assert.All(list.Where(c => c.Role == CueRole.Build), c => Assert.Equal(-1, c.SlotIndex));

        list = DropCountdownCues.PlaceDrop(list, AtBar(40), null, DnB, Bpm, Downbeat, Duration, out _, countdownsAsMemoryCues: true);
        Assert.Equal(AtBar(24), list.Single(c => c.Name == "[IN -16]").Timestamp, 6); // moved with the drop
    }

    [Fact]
    public void Layout_SkipsBuildInsBeforeTheTrackStarts()
    {
        var group = DropCountdownCues.Layout(1, 10 * Bar, DnB, Bpm);
        Assert.Equal(new[] { "[IN -8]", "[DROP 1]" }, group.Select(c => c.Name));
    }

    [Fact]
    public void OutTime_Is32BarsAfterTheLastDrop_LeavingRoomToMixOut()
    {
        Assert.Equal(AtBar(128), DropCountdownCues.OutTime(AtBar(96), Bpm, Downbeat, Duration)!.Value, 6);
        // Near the end: pulled back so at least 16 bars remain.
        double late = DropCountdownCues.OutTime(AtBar(190), Bpm, Downbeat, Duration)!.Value;
        Assert.True(Duration - late >= 16 * Bar - 1e-6);
    }

    // ── One-click drop ──

    [Fact]
    public void PlaceDrop_DoesEverything_AndKeepsTheOtherAutoCues()
    {
        var cues = new List<OrbitCue> { Auto(AtBar(0), "Intro", CueRole.Intro), Auto(AtBar(40), "Drop 1", CueRole.Drop), Auto(280, "Outro", CueRole.Outro) };
        var mine = new OrbitCue { Timestamp = AtBar(60), Name = "My vocal", Source = CueSource.User, SlotIndex = 2 };
        cues.Add(mine);

        var result = DropCountdownCues.PlaceDrop(cues, AtBar(32), null, DnB, Bpm, Downbeat, Duration, out var drop);

        Assert.Equal("[DROP 1]", drop.Name);
        Assert.Equal(new[] { "Intro", "Outro" }, result.Where(c => c.Source == CueSource.Auto).Select(c => c.Name));
        Assert.Contains(mine, result);                                             // yours stay…
        Assert.Equal(-1, mine.SlotIndex);                                          // …but pad C belongs to Drop 1
        Assert.Equal(new[] { ("[IN -16]", 0), ("[IN -8]", 1), ("[DROP 1]", 2), ("[OUT]", 6) },
            result.Where(c => c != mine && c.Source == CueSource.User).Select(c => (c.Name, c.SlotIndex)));
        Assert.Equal(AtBar(64), result.Single(c => c.Name == "[OUT]").Timestamp, 6);
    }

    [Fact]
    public void PlaceDrop_NumbersDropsByPosition_AndOutFollowsTheLastDrop()
    {
        var list = DropCountdownCues.PlaceDrop(new List<OrbitCue>(), AtBar(96), null, DnB, Bpm, Downbeat, Duration, out _);
        list = DropCountdownCues.PlaceDrop(list, AtBar(32), null, DnB, Bpm, Downbeat, Duration, out _);

        Assert.Equal(AtBar(32), list.Single(c => c.Name == "[DROP 1]").Timestamp, 6);
        Assert.Equal(AtBar(96), list.Single(c => c.Name == "[DROP 2]").Timestamp, 6);
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 5, 6 }, list.Select(c => c.SlotIndex).OrderBy(i => i));
        Assert.Equal(AtBar(128), list.Single(c => c.Name == "[OUT]").Timestamp, 6);
        Assert.Equal(1, list.Count(c => c.Name == "[OUT]"));
    }

    [Fact]
    public void PlaceDrop_NearAnExistingDrop_MovesIt()
    {
        var list = DropCountdownCues.PlaceDrop(new List<OrbitCue>(), AtBar(32), null, DnB, Bpm, Downbeat, Duration, out _);
        list = DropCountdownCues.PlaceDrop(list, AtBar(34), null, DnB, Bpm, Downbeat, Duration, out var moved);

        Assert.Single(list, c => c.Role == CueRole.Drop);
        Assert.Equal(AtBar(34), moved.Timestamp, 6);
        Assert.Equal(AtBar(18), list.Single(c => c.Name == "[IN -16]").Timestamp, 6);   // build-ins followed
        Assert.Equal(2, list.Count(c => c.Role == CueRole.Build));
    }

    [Fact]
    public void PlaceDrop_WithANumber_ReplacesThatDrop()
    {
        var list = DropCountdownCues.PlaceDrop(new List<OrbitCue>(), AtBar(32), null, DnB, Bpm, Downbeat, Duration, out _);
        list = DropCountdownCues.PlaceDrop(list, AtBar(96), null, DnB, Bpm, Downbeat, Duration, out _);

        list = DropCountdownCues.PlaceDrop(list, AtBar(112), 2, DnB, Bpm, Downbeat, Duration, out var drop2);

        Assert.Equal("[DROP 2]", drop2.Name);
        Assert.Equal(2, list.Count(c => c.Role == CueRole.Drop));
        Assert.DoesNotContain(list, c => c.Role == CueRole.Drop && System.Math.Abs(c.Timestamp - AtBar(96)) < 0.01);
        Assert.Equal(4, list.Count(c => c.Role == CueRole.Build)); // no orphaned build-ins
    }

    [Fact]
    public void AnOutYouMoved_StaysPut()
    {
        var list = DropCountdownCues.PlaceDrop(new List<OrbitCue>(), AtBar(32), null, DnB, Bpm, Downbeat, Duration, out _);
        list.Single(c => c.Name == "[OUT]").Timestamp = AtBar(100);

        list = DropCountdownCues.PlaceDrop(list, AtBar(96), null, DnB, Bpm, Downbeat, Duration, out _);

        Assert.Equal(AtBar(100), list.Single(c => c.Name == "[OUT]").Timestamp, 6);
    }

    // ── Linking ──

    [Fact]
    public void BuildIns_FollowTheDrop_UnlessMovedByHand()
    {
        var list = DropCountdownCues.PlaceDrop(new List<OrbitCue>(), AtBar(32), null, DnB, Bpm, Downbeat, Duration, out var drop);
        var in8 = list.Single(c => c.Name == "[IN -8]");
        in8.Timestamp = AtBar(20); // moved by hand → unlinked

        double from = drop.Timestamp;
        drop.Timestamp = AtBar(40);
        list = DropCountdownCues.Rebuild(list, drop, DnB, Bpm, previousDropTime: from);

        Assert.Equal(AtBar(24), list.Single(c => c.Name == "[IN -16]").Timestamp, 6);
        Assert.Contains(list, c => c.Name == "[IN -8]" && System.Math.Abs(c.Timestamp - AtBar(32)) < 1e-6); // fresh one
        Assert.Contains(in8, list);                                                                           // yours kept
    }

    [Fact]
    public void OlderCountdownNames_AreStillRecognised()
    {
        var old = new OrbitCue { Timestamp = AtBar(16), Name = "16 Bars to Drop 1", Role = CueRole.Build };
        Assert.True(DropCountdownCues.IsCountdownFor(old, AtBar(32), Bpm));
        Assert.Equal(1, DropCountdownCues.DropNumber("Drop 1 ✓AI"));
        Assert.Equal(2, DropCountdownCues.DropNumber("[DROP 2]"));
        // Drop 2 countdowns from before the IN2 naming still link to their drop.
        Assert.Equal(16, DropCountdownCues.CountdownBars("[IN -16]"));
        Assert.Equal(16, DropCountdownCues.CountdownBars("[IN2 -16]"));
        Assert.Null(DropCountdownCues.CountdownBars("[IN2]"));
    }

    [Fact]
    public void RemoveFor_OnlyRemovesThatDropsBuildIns()
    {
        var list = DropCountdownCues.PlaceDrop(new List<OrbitCue>(), AtBar(32), null, DnB, Bpm, Downbeat, Duration, out _);
        list = DropCountdownCues.PlaceDrop(list, AtBar(96), null, DnB, Bpm, Downbeat, Duration, out _);

        var left = DropCountdownCues.RemoveFor(list, AtBar(32), Bpm);

        Assert.Equal(2, left.Count(c => c.Role == CueRole.Build));
        Assert.All(left.Where(c => c.Role == CueRole.Build), c => Assert.True(c.Timestamp > AtBar(32)));
    }

    [Fact]
    public void OutTime_RespectsCustomOutBarsAfterLastDrop()
    {
        Assert.Equal(AtBar(112), DropCountdownCues.OutTime(AtBar(96), Bpm, Downbeat, Duration, outBarsAfterLastDrop: 16)!.Value, 6);
        Assert.Equal(AtBar(144), DropCountdownCues.OutTime(AtBar(96), Bpm, Downbeat, Duration, outBarsAfterLastDrop: 48)!.Value, 6);
        Assert.Equal(AtBar(160), DropCountdownCues.OutTime(AtBar(96), Bpm, Downbeat, Duration, outBarsAfterLastDrop: 64)!.Value, 6);
    }

    [Fact]
    public void Refresh_UpdatesOutPosition_WhenOutRuleChanges_ButLeavesHandMovedOutAlone()
    {
        var list = DropCountdownCues.PlaceDrop(new List<OrbitCue>(), AtBar(32), null, DnB, Bpm, Downbeat, Duration, out _,
            outBarsAfterLastDrop: 32);
        Assert.Equal(AtBar(64), list.Single(c => c.Name == "[OUT]").Timestamp, 6);

        // Changing [OUT] rule from 32 → 48 moves an untouched [OUT].
        double? outBefore = DropCountdownCues.CurrentOutTime(list, Bpm, Downbeat, Duration, outBarsAfterLastDrop: 32);
        list = DropCountdownCues.Refresh(list, DnB, Bpm, Downbeat, Duration, outBefore, outBarsAfterLastDrop: 48);
        Assert.Equal(AtBar(80), list.Single(c => c.Name == "[OUT]").Timestamp, 6);

        // If the user moves [OUT] by hand, changing the rule again leaves it alone.
        var handOut = list.Single(c => c.Name == "[OUT]");
        handOut.Timestamp = AtBar(90);
        double? outBefore2 = DropCountdownCues.CurrentOutTime(list, Bpm, Downbeat, Duration, outBarsAfterLastDrop: 48);
        list = DropCountdownCues.Refresh(list, DnB, Bpm, Downbeat, Duration, outBefore2, outBarsAfterLastDrop: 16);
        Assert.Equal(AtBar(90), list.Single(c => c.Name == "[OUT]").Timestamp, 6);
    }

    [Fact]
    public void PostDropBars_PlaceMemoryCuesOnly_AndFollowDropOrClearCleanly()
    {
        var post = DropCountdownCues.ParsePostDropBars("32, 16");
        Assert.Equal(new[] { 16, 32 }, post);

        var list = DropCountdownCues.PlaceDrop(new List<OrbitCue>(), AtBar(32), null, DnB, Bpm, Downbeat, Duration, out _,
            postDropBars: post);
        var d16 = list.Single(c => c.Name == "[D1 +16]");
        var d32 = list.Single(c => c.Name == "[D1 +32]");
        Assert.Equal(-1, d16.SlotIndex);
        Assert.Equal(-1, d32.SlotIndex);
        Assert.Equal(AtBar(48), d16.Timestamp, 6);
        Assert.Equal(AtBar(64), d32.Timestamp, 6);

        // Rekordbox layout keeps post-drop cues on the memory strip (Num == -1), never on hot-cue pads.
        var marks = SLSKDONET.Services.Library.Rekordbox.RekordboxCueLayout.Build(list, Bpm);
        Assert.Equal(-1, marks.Single(m => m.Name == "[D1 +16]").Num);
        Assert.Equal(-1, marks.Single(m => m.Name == "[D1 +32]").Num);

        // Clearing post-drop bars removes the auto-placed post-drop markers.
        double? outBefore = DropCountdownCues.CurrentOutTime(list, Bpm, Downbeat, Duration);
        list = DropCountdownCues.Refresh(list, DnB, Bpm, Downbeat, Duration, outBefore, postDropBars: System.Array.Empty<int>());
        Assert.DoesNotContain(list, c => c.Name.StartsWith("[D1 +"));
    }

    [Fact]
    public void PostDropBars_PastTrackEnd_AreSkipped()
    {
        var group = DropCountdownCues.Layout(1, Duration - 10 * Bar, DnB, Bpm,
            postDropBars: new[] { 8, 16, 32 }, duration: Duration);
        Assert.Contains(group, c => c.Name == "[D1 +8]");
        Assert.DoesNotContain(group, c => c.Name == "[D1 +16]");
        Assert.DoesNotContain(group, c => c.Name == "[D1 +32]");
    }

    [Fact]
    public void DetectSecondDrop_WithNoPhrases_FallsBackToEnergyCurveBreakdownReturn()
    {
        // Build a 300-sample (1 s/sample) DnB energy curve:
        // Intro (0-32 bars low), Drop 1 (32-64 bars high 0.9), Breakdown (64-96 bars low 0.25), Drop 2 (96-144 bars high 0.9), Outro (low).
        var curve = new float[300];
        for (int s = 0; s < curve.Length; s++)
        {
            double barPos = (s - Downbeat) / Bar;
            curve[s] = barPos switch
            {
                >= 32 and < 64 => 0.90f,
                >= 64 and < 96 => 0.25f,
                >= 96 and < 144 => 0.90f,
                _ => 0.30f,
            };
        }

        double? d2 = DropCountdownCues.DetectSecondDrop(AtBar(32), phrases: null, Bpm, Downbeat, Duration, energyCurve: curve);

        Assert.NotNull(d2);
        Assert.InRange(d2!.Value, AtBar(95), AtBar(97)); // snapped to bar ~96
    }

    [Fact]
    public void DetectSecondDrop_FlatEnergyCurve_ReturnsNullWithoutGuessing()
    {
        var flat = Enumerable.Repeat(0.75f, 300).ToArray();
        double? d2 = DropCountdownCues.DetectSecondDrop(AtBar(32), phrases: null, Bpm, Downbeat, Duration, energyCurve: flat);
        Assert.Null(d2);
    }

    [Fact]
    public void DetectSecondDrop_PhrasesTakePrecedenceOverEnergyCurve()
    {
        var phrases = new List<PhraseSegment>
        {
            new() { Label = "Drop", Start = (float)AtBar(32), Duration = (float)(32 * Bar) },
            new() { Label = "Breakdown", Start = (float)AtBar(64), Duration = (float)(24 * Bar) },
            new() { Label = "Drop", Start = (float)AtBar(88), Duration = (float)(32 * Bar) },
        };
        var curve = Enumerable.Repeat(0.75f, 300).ToArray(); // flat curve wouldn't find anything

        double? d2 = DropCountdownCues.DetectSecondDrop(AtBar(32), phrases, Bpm, Downbeat, Duration, energyCurve: curve);

        Assert.NotNull(d2);
        Assert.Equal(AtBar(88), d2!.Value, 3);
    }
}
