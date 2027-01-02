using SLSKDONET.Models;
using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

/// <summary>
/// The Analysis page's key badge showed the stored key ("Fm") while Library, Auto-Mix and the
/// Inspector show Camelot ("4A") for the same track.
/// </summary>
public class AnalysisTrackItemKeyTests
{
    [Theory]
    [InlineData("Fm", "4A")]
    [InlineData("C", "8B")]
    [InlineData("Cm", "5A")]
    [InlineData("4A", "4A")]
    [InlineData(null, "")]
    public void TheKeyBadge_ShowsCamelot_WhateverTheStoredNotation(string? stored, string shown)
    {
        var item = new AnalysisTrackItem("t", "Artist", "Title", musicalKey: stored);

        Assert.Equal(shown, item.CamelotKey);
        Assert.Equal(stored, item.MusicalKey); // kept for the tooltip
    }

    [Fact]
    public void WhatIsMissing_IsOnTheArtistLine()
    {
        var item = new AnalysisTrackItem("t", "Netsky", "Rio");
        Assert.Equal("Netsky", item.ArtistAndGaps); // not measured yet: nothing to claim
        Assert.Null(item.GapsTooltip);

        var both = AnalysisEngine.Key | AnalysisEngine.Fingerprint;
        item.Coverage = new TrackAnalysisCoverage(both, AnalysisEngine.Key);
        Assert.Equal("Netsky · Missing Fingerprint", item.ArtistAndGaps);

        item.Coverage = new TrackAnalysisCoverage(both, AnalysisEngine.None);
        Assert.Equal("Netsky · Not analysed", item.ArtistAndGaps);
        Assert.Contains("Fingerprint", item.GapsTooltip); // the full list is still there

        item.Coverage = new TrackAnalysisCoverage(both, both);
        Assert.Equal("Netsky", item.ArtistAndGaps);
    }
}
