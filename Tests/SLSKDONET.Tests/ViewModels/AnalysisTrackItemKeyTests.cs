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
}
