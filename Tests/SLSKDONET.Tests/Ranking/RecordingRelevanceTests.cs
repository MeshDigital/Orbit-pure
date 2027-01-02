using System.Linq;
using SLSKDONET.Models;
using SLSKDONET.Services.Ranking;
using Xunit;

namespace SLSKDONET.Tests.Ranking;

/// <summary>#868: the rules behind <see cref="RecordingRelevance"/>, one at a time.</summary>
public class RecordingRelevanceTests
{
    private static Track T(string file, int? seconds, string? title = null) =>
        new() { Filename = file, Length = seconds, Title = title ?? System.IO.Path.GetFileNameWithoutExtension(file.Split('\\')[^1]) };

    [Theory]
    [InlineData(@"x\Netsky - Rio (Scales Remix).flac", "remix")]
    [InlineData(@"x\Netsky - Rio (VIP).flac", "vip")]
    [InlineData(@"x\24 - Ember (Mixed).flac", "mixed")]
    [InlineData(@"x\In the City (Old Sport UKG Dub Hooked).wav", "dub")]
    [InlineData(@"x\Solar System (Dirty Ego Bootleg).wav", "bootleg")]
    [InlineData(@"x\RAMM142D-005-Wilkinson-Afterglow-Dyro_Remix.wav", "remix")]
    [InlineData(@"x\Rio (Re-Edit).flac", "re-edit")]
    public void VersionWords_TheSearchLacks_AreFound(string file, string word)
        => Assert.Equal(word, RecordingRelevance.UnaskedVersionWord(RecordingRelevance.AskedVersionWords("Netsky Rio"), T(file, 200)));

    [Theory]
    [InlineData(@"x\Basstripper - In The City (Original Mix).flac")]
    [InlineData(@"x\Afterglow (Extended Mix).flac")]
    [InlineData(@"x\3 Dubstep Drum&Bass - Rio.flac")]
    [InlineData(@"x\Fabriclive 98 - Rio.flac")]
    [InlineData(@"x\Deliverance.flac")]
    public void TheTrackItself_HasNoVersionWord(string file)
        => Assert.Null(RecordingRelevance.UnaskedVersionWord(RecordingRelevance.AskedVersionWords("Rio"), T(file, 200)));

    [Fact]
    public void A_VersionTheSearchAsksFor_IsNotDemoted()
    {
        var results = new[] { T(@"x\Netsky - Rio (Scales Remix).flac", 401), T(@"x\Netsky - Rio.flac", 229) };

        RecordingRelevance.Apply("Netsky Rio Scales Remix", results);

        Assert.Equal(1.0, results[0].RelevanceFactor);
    }

    [Fact]
    public void A_LengthOutlier_IsDemoted_WhenMostCopiesAgree()
    {
        var results = new[]
        {
            T(@"a\Afterglow.flac", 225), T(@"b\Afterglow.flac", 226), T(@"c\Afterglow.flac", 224),
            T(@"Fabric\42 Wilkinson-Afterglow.flac", 88),
        };

        RecordingRelevance.Apply("Wilkinson Afterglow", results);

        Assert.All(results.Take(3), r => Assert.Equal(1.0, r.RelevanceFactor));
        Assert.Equal(RecordingRelevance.LengthFactor, results[3].RelevanceFactor);
        Assert.Equal("Ranked lower: length 1:28; most copies are 3:45", results[3].RelevanceNote);
    }

    [Fact]
    public void Remixes_DoNotVoteOnTheLength()
    {
        // Five remixes of one length and two originals: the remixes must not make the original
        // look like the outlier.
        var results = Enumerable.Range(0, 5).Select(i => T($@"r\Rio (Remix {i}).flac", 260))
            .Concat(new[] { T(@"a\Rio.flac", 229), T(@"b\Rio.flac", 229), T(@"c\Rio.flac", 230) })
            .ToArray();

        RecordingRelevance.Apply("Netsky Rio", results);

        Assert.All(results.Skip(5), r => Assert.Equal(1.0, r.RelevanceFactor));
    }

    [Fact]
    public void ScatteredLengths_SayNothing()
    {
        // An artist search: many tracks, no length shared by a quarter of them.
        var results = new[] { 180, 200, 220, 240, 260, 280, 300, 181, 201, 221, 241, 261 }
            .Select((s, i) => T($@"x\Track {i}.flac", s)).ToArray();

        RecordingRelevance.Apply("Netsky", results);

        Assert.All(results, r => Assert.Equal(1.0, r.RelevanceFactor));
    }

    [Fact]
    public void FewerThanThreeAgreeingCopies_SayNothing()
    {
        var results = new[] { T(@"a\Rio.flac", 229), T(@"b\Rio.flac", 229), T(@"c\Rio.flac", 300) };
        Assert.Null(RecordingRelevance.ConsensusLength(results.Select(r => r.Length)));

        RecordingRelevance.Apply("Rio", results);

        Assert.All(results, r => Assert.Equal(1.0, r.RelevanceFactor));
    }

    [Fact]
    public void BothSignals_Combine_AndResultsWithoutALength_AreLeftAlone()
    {
        var results = new[]
        {
            T(@"a\Ember.flac", 315), T(@"b\Ember.flac", 317), T(@"c\Ember.flac", 315),
            T(@"d\24 - Ember (Hybrid Minds Remix) (Mixed).flac", 65),
            T(@"e\Ember.flac", null),
        };

        RecordingRelevance.Apply("Camo Krooked Ember", results);

        Assert.Equal(RecordingRelevance.VersionFactor * RecordingRelevance.LengthFactor, results[3].RelevanceFactor, 6);
        Assert.Equal(1.0, results[4].RelevanceFactor);
    }

    [Fact]
    public void Consensus_IsTheMiddleOfTheLargestGroup()
        => Assert.Equal(229, RecordingRelevance.ConsensusLength(new int?[] { 100, 228, 229, 229, 230, 231, 400, null, 0 }));

    [Theory]
    [InlineData(@"x\Netsky - Rio (LIVE_ReMiX).flac", "live")]
    [InlineData(@"x\netsky.rio.vip.flac", "vip")]
    [InlineData(@"x\Rio mash-up.flac", "mash-up")]
    [InlineData(@"x\Rio-vip-2012.flac", null)]
    [InlineData(@"x\Rio re-edits.flac", null)]
    public void VersionWords_AreWholeWords_InAnyCase(string file, string? word)
        => Assert.Equal(word, RecordingRelevance.UnaskedVersionWord(RecordingRelevance.AskedVersionWords("Rio"), T(file, 200)));

    [Fact]
    public void SlowMatching_NeverThrows_AndStillFindsTheVersionWord()
    {
        // Stands in for a busy computer: a text this long takes longer than the 100 ms match timeout
        // the patterns used to have, which threw out of Apply and stopped the live search.
        var longText = string.Concat(Enumerable.Repeat("Rio  ", 1_000_000));
        var results = new[] { T(@"x\Rio.flac", 229, longText + "(VIP)") };

        RecordingRelevance.Apply(longText, results);

        Assert.Equal(RecordingRelevance.VersionFactor, results[0].RelevanceFactor);
    }
}
