using System;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Data.Entities;
using SLSKDONET.Data.Analysis;
using SLSKDONET.Models;
using SLSKDONET.Services.AudioAnalysis;
using Xunit;

namespace SLSKDONET.Tests.Analysis;

public class TrackHarmonicAnalysisTests
{
    private readonly HarmonicAnalysisService _sut = new();

    [Fact]
    public void BuildHarmonicVector_ExtractsPrimaryCamelotKey()
    {
        var output = new TrackAnalysisOutput
        {
            Tonal = new TonalData
            {
                KeyEdma = new KeyData { Key = "C", Scale = "minor", Strength = 0.81f },
            },
        };

        var features = new AudioFeaturesEntity { Key = "C", Scale = "minor", CamelotKey = "5A", KeyConfidence = 0.81f };
        var harmonic = _sut.BuildHarmonicVector(output, features);

        Assert.Equal("5A", harmonic.PrimaryKey);
        Assert.Equal(0.81f, harmonic.PrimaryConfidence, 3);
    }

    [Fact]
    public void BuildHarmonicVector_SecondaryKeys_AreTheCamelotNeighbours()
    {
        var output = new TrackAnalysisOutput
        {
            Tonal = new TonalData
            {
                KeyEdma = new KeyData { Key = "C", Scale = "minor", Strength = 0.81f },
            },
        };

        var features = new AudioFeaturesEntity { Key = "C", Scale = "minor", CamelotKey = "5A", KeyConfidence = 0.81f };
        var harmonic = _sut.BuildHarmonicVector(output, features);

        Assert.Equal(new[] { "4A", "6A", "5B" }, harmonic.SecondaryKeys);
        Assert.Equal(3, harmonic.SecondaryConfidences.Length);
        Assert.All(harmonic.SecondaryConfidences, c => Assert.InRange(c, 0f, 0.81f));
    }

    [Fact]
    public void BuildHarmonicVector_IgnoresEssentiaChordKey_SoBothEnginesAgree()
    {
        // #698: Essentia's chords_key (the most common chord's root, here "A#") used to replace
        // the neighbours; the in-process engine has no such data. The same key must give the
        // same vector whichever engine analysed the track.
        var withChords = new TrackAnalysisOutput
        {
            Tonal = new TonalData
            {
                KeyEdma = new KeyData { Key = "C", Scale = "minor", Strength = 0.81f },
                ChordsKey = JsonDocument.Parse("\"A#\"").RootElement.Clone(),
            },
        };
        var withoutChords = new TrackAnalysisOutput
        {
            Tonal = new TonalData { KeyEdma = new KeyData { Key = "C", Scale = "minor", Strength = 0.81f } },
        };
        var features = new AudioFeaturesEntity { CamelotKey = "5A", KeyConfidence = 0.81f };

        var a = _sut.BuildHarmonicVector(withChords, features);
        var b = _sut.BuildHarmonicVector(withoutChords, features);

        Assert.Equal(b.SecondaryKeys, a.SecondaryKeys);
        Assert.Equal(b.ModulationScore, a.ModulationScore);
        Assert.Equal(b.StabilityScore, a.StabilityScore);
        Assert.InRange(a.ModulationScore, 0f, 0.2f);
    }
    [Fact]
    public void BuildHarmonicVector_Stability_IsInverseOfModulationBias()
    {
        var output = new TrackAnalysisOutput
        {
            Tonal = new TonalData
            {
                KeyEdma = new KeyData { Key = "A", Scale = "minor", Strength = 0.9f },
            },
        };

        var features = new AudioFeaturesEntity { CamelotKey = "8A", KeyConfidence = 0.9f };
        var harmonic = _sut.BuildHarmonicVector(output, features);

        Assert.InRange(harmonic.StabilityScore, 0f, 1f);
        Assert.True(harmonic.StabilityScore >= 1f - harmonic.ModulationScore - 0.3f);
    }

    [Fact]
    public void ComputeCompatibility_IdenticalKeys_IsHigh()
    {
        var a = new HarmonicVector { PrimaryKey = "8A", PrimaryConfidence = 0.9f, StabilityScore = 0.9f };
        var b = new HarmonicVector { PrimaryKey = "8A", PrimaryConfidence = 0.9f, StabilityScore = 0.9f };

        var score = _sut.ComputeCompatibility(a, b);

        Assert.True(score >= 0.9f);
    }

    [Fact]
    public void ComputeCompatibility_AdjacentCamelot_IsMedium()
    {
        var a = new HarmonicVector { PrimaryKey = "8A", PrimaryConfidence = 0.9f, StabilityScore = 0.85f };
        var b = new HarmonicVector { PrimaryKey = "9A", PrimaryConfidence = 0.85f, StabilityScore = 0.85f };

        var score = _sut.ComputeCompatibility(a, b);

        Assert.InRange(score, 0.65f, 0.9f);
    }

    [Fact]
    public void ComputeCompatibility_DistantKeys_IsLow()
    {
        var a = new HarmonicVector { PrimaryKey = "1A", PrimaryConfidence = 0.9f, StabilityScore = 0.9f };
        var b = new HarmonicVector { PrimaryKey = "7B", PrimaryConfidence = 0.9f, StabilityScore = 0.9f };

        var score = _sut.ComputeCompatibility(a, b);

        Assert.True(score < 0.5f);
    }

    [Fact]
    public void Builder_FailOpen_WhenHarmonicBuildThrows_ReturnsFingerprintWithoutHarmonic()
    {
        var builder = new TrackFingerprintBuilderService(new ThrowingHarmonicAnalysisService());
        var fingerprint = builder.Build(
            "fail_open_hash",
            new AudioFeaturesEntity { TrackUniqueHash = "fail_open_hash", TrackDuration = 120, Bpm = 128, BpmConfidence = 0.8f },
            new TrackAnalysisOutput(),
            Array.Empty<TrackPhraseEntity>(),
            DateTime.UnixEpoch);

        Assert.NotNull(fingerprint);
        Assert.Null(fingerprint.Harmonic);
    }

    private sealed class ThrowingHarmonicAnalysisService : HarmonicAnalysisService
    {
        public override HarmonicVector BuildHarmonicVector(TrackAnalysisOutput? output, AudioFeaturesEntity features)
            => throw new InvalidOperationException("boom");
    }
}