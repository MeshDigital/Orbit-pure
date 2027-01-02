using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SLSKDONET.Data.Entities;
using SLSKDONET.Engine.Analysis;
using SLSKDONET.Engine.Analysis.GenreFusion;
using Xunit;

namespace SLSKDONET.Tests.Engine.Analysis.GenreFusion;

/// <summary>AC4: the CLAP model's genre reaches the stored label, after the BPM is known.</summary>
public class ClapGenreFusionTests
{
    private static readonly RhythmSignature DnbDrums = new(0.05, 0.9, 0.1, 0.7, 87, 174, 48, 1);
    private static readonly RhythmSignature HouseDrums = new(0.95, 0.1, 0.1, 0.1, 62, 124, 48, 1);

    private static float[] Axis(int i)
    {
        var v = new float[ClapMoodGenreScorer.EmbeddingDimension];
        v[i] = 1;
        return v;
    }

    /// <summary>Each genre is one axis, so an embedding on that axis is clearly that genre.</summary>
    private static ClapMoodGenreScorer Scorer() => new(genrePrototypes: new Dictionary<string, float[]>
    {
        ["DrumAndBass"] = Axis(0), ["House"] = Axis(1), ["Techno"] = Axis(2), ["Dubstep"] = Axis(3), ["Other"] = Axis(4),
    });

    private static AudioFeaturesEntity ClapRow(int axis, float bpm) => new()
    {
        TrackUniqueHash = "h", Bpm = bpm, Embedding = Axis(axis), EmbeddingModelTag = "clap-htsat-unfused|ABCDEF12|mel1",
    };

    private static GenreFusionResult Fuse(RhythmSignature? rhythm, params (GenreBucket Bucket, float P)[] clap) =>
        GenreFusionEngine.Fuse(new GenreFusionInput(Array.Empty<GenreLabelScore>(), 0, null, rhythm,
            Clap: clap.ToDictionary(c => c.Bucket, c => c.P)))!;

    [Fact]
    public void TheModelsAnswer_IsNotReplacedByARhythmGuess()
    {
        var row = ClapRow(axis: 1, bpm: 174);
        // The drums alone would say drum and bass here.
        Assert.Equal(GenreBucket.DrumAndBass, RhythmTempoGate.RhythmOnlyGuess(DnbDrums)!.Value.Bucket);

        var written = GenreFeatureWriter.Apply(row, Array.Empty<GenreLabelScore>(), null, DnbDrums with { Reliability = 0.3 }, null, clapScorer: Scorer());

        Assert.False(written.Fused!.RanHeuristic);
        Assert.Equal("House", row.DetectedSubGenre);
        Assert.Equal(5, JsonSerializer.Deserialize<Dictionary<string, double>>(row.GenreDistributionJson!)!.Count);
    }

    [Fact]
    public void TheLabel_IsTheDisplayNameTheRestOfTheAppUses()
    {
        var row = ClapRow(axis: 0, bpm: 174);
        GenreFeatureWriter.Apply(row, Array.Empty<GenreLabelScore>(), null, DnbDrums, null, clapScorer: Scorer());
        Assert.Equal("Drum and Bass", row.DetectedSubGenre); // it was the raw key "DrumAndBass"
        Assert.InRange(row.SubGenreConfidence, 0.75f, 0.82f);
    }

    [Fact]
    public void StyleScoresLeftFromTheRetiredModel_DoNotVoteOnAClapRow()
    {
        var row = ClapRow(axis: 1, bpm: 124);
        GenreFeatureWriter.Apply(row, Array.Empty<GenreLabelScore>(), new[] { new GenreLabelScore("Electronic---Techno", 0.99f) }, HouseDrums, null,
            clapScorer: Scorer());
        Assert.Equal("House", row.DetectedSubGenre);
    }

    [Fact]
    public void DrumAndBassAt124_IsNotBelieved_AndTheEvidenceSaysWhy()
    {
        var clap = new[] { (GenreBucket.DrumAndBass, 0.9f), (GenreBucket.House, 0.1f) };
        var slow = Fuse(HouseDrums with { FourOnFloorScore = 0.2 }, clap);
        Assert.True(slow.Confidence < 0.7f, $"{slow.WinnerLabel} at {slow.Confidence}");
        Assert.Contains(slow.Gate!, g => g.RuleId == "dnb-off-tempo");

        var fast = Fuse(DnbDrums, clap);
        Assert.Equal(GenreBucket.DrumAndBass, fast.Bucket);
        Assert.DoesNotContain(fast.Gate!, g => g.RuleId == "dnb-off-tempo");
    }

    [Fact]
    public void ACloseCall_HasALowConfidence()
    {
        var close = Fuse(null, (GenreBucket.House, 0.36f), (GenreBucket.Techno, 0.34f), (GenreBucket.Other, 0.3f));
        Assert.Equal(GenreBucket.House, close.Bucket);
        Assert.InRange(close.Confidence, 0.2f, 0.35f);
    }

    [Theory]
    [InlineData("Hard House", GenreBucket.Other, "Hard House")]
    [InlineData("Tropical House", GenreBucket.Other, "Tropical House")]
    [InlineData("House", GenreBucket.House, null)]
    [InlineData("Deep House", GenreBucket.House, "Deep House")]
    public void HardAndTropicalHouse_AreNotFiledUnderHouse(string text, GenreBucket bucket, string? subgenre)
    {
        var mapped = GenreTaxonomy.MapFreeText(text);
        Assert.Equal(bucket, mapped.Bucket);
        Assert.Equal(subgenre, mapped.Subgenre);
    }
}
