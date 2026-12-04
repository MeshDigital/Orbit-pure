using System;
using System.Collections.Generic;
using System.Linq;
using SLSKDONET.Data.Entities;
using SLSKDONET.Engine.Analysis;
using SLSKDONET.Engine.Transitions;
using SLSKDONET.Models;
using SLSKDONET.Services.Sets;
using Xunit;

namespace SLSKDONET.Tests.Engine.Analysis;

/// <summary>#672: where vocals start, stop and come back, from the vocal stem compared with the mix.</summary>
public class VocalSectionsTests
{
    private const double Mix = -20;

    /// <summary>60 s at 100 ms frames: mix at −20 dB, the vocal stem at bleed level (−40) except where given.</summary>
    private static (double[] Vocal, double[] Mix) Track(params (double From, double To, double Db)[] singing)
    {
        var vocal = Enumerable.Repeat(-40.0, 600).ToArray();
        foreach (var (from, to, db) in singing)
            for (int f = (int)(from * 10); f < (int)(to * 10); f++) vocal[f] = db;
        return (vocal, Enumerable.Repeat(Mix, 600).ToArray());
    }

    [Fact]
    public void VocalsThatStopAndComeBack_AreSeparateSections_AndShortGapsAreClosed()
    {
        var (vocal, mix) = Track(
            (5, 12, -24), (13, 20, -24),   // a 1 s breath between two lines: one section
            (40, 45, -22),                  // comes back after a 20 s break
            (50, 50.5, -22));               // a stray half-second hit: dropped

        var r = VocalActivity.FromStemAndMix(vocal, mix);

        Assert.Equal(new[] { new VocalSection(5, 20), new VocalSection(40, 45) }, r.Sections);
        Assert.Equal(5f, r.StartSeconds);
        Assert.Equal(45f, r.EndSeconds);
        Assert.Equal(20f / 60f, r.Density, 3);
        Assert.Equal(VocalType.VocalChops, r.Type);
    }

    [Fact]
    public void BleedFarBelowTheMix_AndQuietFrames_AreNotSinging()
    {
        // −32 dB is loud for a stem but 12 dB under the mix: an instrumental's bleed. −50 is under the floor.
        var (vocal, mix) = Track((10, 30, -32));
        for (int f = 400; f < 500; f++) { vocal[f] = -50; mix[f] = -55; }

        var r = VocalActivity.FromStemAndMix(vocal, mix);

        Assert.Empty(r.Sections!);
        Assert.Equal(VocalType.Instrumental, r.Type);
        Assert.Null(r.StartSeconds);
    }

    [Fact]
    public void Sections_AreStored_AndReadBack()
    {
        var (vocal, mix) = Track((5, 20, -24), (40, 45, -22));
        var features = new AudioFeaturesEntity();

        VocalActivity.Apply(VocalActivity.FromStemAndMix(vocal, mix), features);

        Assert.Equal("[[5.0,20.0],[40.0,45.0]]", features.VocalSectionsJson);
        Assert.Equal(new[] { new VocalSection(5, 20), new VocalSection(40, 45) }, VocalActivity.ParseSections(features.VocalSectionsJson));
        Assert.True(VocalActivity.IsMeasured(features));
        Assert.Null(VocalActivity.ParseSections("[[1,"));   // damaged → treated as not measured
    }

    [Fact]
    public void AutoMix_FindsNoClashInAVocalGap_ButDoesInASection()
    {
        var sections = new[] { new VocalSection(30, 90), new VocalSection(150, 280) };
        var t = new TrackStructure { DurationSeconds = 300, Bpm = 174, VocalStart = 30, VocalEnd = 280, VocalSections = sections };

        Assert.False(TransitionPlanner.VocalsOverlap(t, 100, 30));   // the breakdown between the two parts
        Assert.True(TransitionPlanner.VocalsOverlap(t, 160, 20));
        // The span alone (no sections) covers 83% of the track, so it would call the breakdown a clash.
        Assert.True(TransitionPlanner.VocalsOverlap(t with { VocalSections = null }, 100, 30));
        // A track singing almost throughout is a clash source now that sections are measured.
        var allTheWay = t with { VocalStart = 5, VocalEnd = 295, VocalSections = new[] { new VocalSection(5, 295) } };
        Assert.True(TransitionPlanner.VocalsOverlap(allTheWay, 100, 30));
    }

    [Fact]
    public void SetsCheckClashes_UsesSectionsToo()
    {
        var withGap = new TrackMixData(300, null, null, null, 30, 280, new[] { new VocalSection(30, 90), new VocalSection(150, 280) });

        Assert.False(withGap.SingsBetween(100, 140));
        Assert.True(withGap.SingsBetween(140, 160));
        Assert.True((withGap with { VocalSections = null }).SingsBetween(100, 140)); // the old span-only answer
    }
}
