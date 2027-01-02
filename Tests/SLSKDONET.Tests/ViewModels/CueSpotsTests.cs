using System;
using System.Collections.Generic;
using System.Linq;
using SLSKDONET.Models;
using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

/// <summary>The good places for a cue: drops, the run-up to them and the sections, all on the grid.</summary>
public sealed class CueSpotsTests
{
    // 120 BPM: a beat is 0.5 s, a bar 2 s. Bars start at 1, 3, 5…
    private static IReadOnlyList<CueSpot> Find(IReadOnlyList<PhraseSegment> phrases, IReadOnlyList<double>? beats = null, params OrbitCue[] cues) =>
        CueSpots.Find(phrases, cues, 120, 1, 300, beats);

    private static PhraseSegment Phrase(string label, double start) => new() { Label = label, Start = (float)start, Duration = 30 };
    private static OrbitCue Drop(double t) => new() { Timestamp = t, Name = "[DROP 1]", Role = CueRole.Drop };

    [Fact]
    public void EverySpotStandsOnABar_AndTheRunUpCountsFromTheDrop()
    {
        var spots = Find(new[] { Phrase("Intro", 0.4), Phrase("Drop", 97.3), Phrase("Breakdown", 160.6) });

        Assert.Equal(new[] { ("Intro", 1.0), ("−32", 33.0), ("−16", 65.0), ("Drop 1", 97.0), ("Breakdown", 161.0) },
            spots.Select(s => (s.Label, Math.Round(s.Seconds, 3))));
        Assert.Equal("Drop 1", Assert.Single(spots, s => s.IsDrop).Label);
        Assert.DoesNotContain(spots, s => s.HasCue);
    }

    [Fact]
    public void YourOwnDrops_ReplaceTheAnalysedOnes_AndASectionInTheSamePlaceIsOneSpot()
    {
        var spots = Find(new[] { Phrase("Build", 69), Phrase("Drop", 97), Phrase("Drop", 201) }, null, Drop(101));

        Assert.Equal(101, Assert.Single(spots, s => s.IsDrop).Seconds);
        Assert.Equal("−16", Assert.Single(spots, s => Math.Abs(s.Seconds - 69) < 1).Label);
        Assert.True(spots.Single(s => s.IsDrop).HasCue);
        Assert.Contains(spots, s => s.Label == "Drop" && s.Seconds == 201 && !s.HasCue); // still a section start
    }

    [Fact]
    public void ADropEarlyInTheTrack_HasNoRunUpBeforeTheStart_AndNoTempoMeansNoSpots()
    {
        Assert.Equal(new[] { "Drop 1" }, Find(new[] { Phrase("Drop", 25) }).Select(s => s.Label));
        Assert.Empty(CueSpots.Find(new[] { Phrase("Drop", 25) }, Array.Empty<OrbitCue>(), 0, 0, 300));
    }

    [Fact]
    public void WhenTheTempoChanges_TheRunUpCountsTheRealBeats()
    {
        // 80 beats at 120 BPM, then faster: 0.4 s a beat.
        var beats = Enumerable.Range(0, 80).Select(i => i * 0.5).Concat(Enumerable.Range(0, 200).Select(i => 40 + i * 0.4)).ToList();

        var spots = Find(new[] { Phrase("Drop", beats[128] + 0.05) }, beats);

        Assert.Equal(beats[128], spots.Single(s => s.IsDrop).Seconds, 6);
        Assert.Equal(beats[64], spots.Single(s => s.Label == "−16").Seconds, 6);
        Assert.Equal(beats[0], spots.Single(s => s.Label == "−32").Seconds, 6);
    }
}
