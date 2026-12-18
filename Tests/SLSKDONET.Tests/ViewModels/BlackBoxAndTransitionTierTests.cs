using SLSKDONET.Services.Playlist;
using SLSKDONET.ViewModels;
using SLSKDONET.ViewModels.Diagnostics;
using SLSKDONET.Views.Avalonia.Converters;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

public class BlackBoxAndTransitionTierTests
{
    [Theory]
    [InlineData(ForensicLogLevel.Error, "BrushError")]
    [InlineData(ForensicLogLevel.Rejected, "BrushError")]
    [InlineData(ForensicLogLevel.Warn, "BrushWarning")]
    [InlineData(ForensicLogLevel.Info, "BrushAccent")]
    [InlineData(ForensicLogLevel.Accepted, "BrushAccent")]
    [InlineData(ForensicLogLevel.Spectral, "BrushInfo")]
    [InlineData("ERROR", "BrushError")]
    [InlineData("WARN", "BrushWarning")]
    [InlineData("INFO", "BrushAccent")]
    [InlineData("SPECTRAL", "BrushInfo")]
    [InlineData("OTHER", "BrushText2")]
    public void ForensicLevelToColorConverter_KeyFor_MapsLevelsWithoutEmoji(object input, string expectedKey)
    {
        Assert.Equal(expectedKey, ForensicLevelToColorConverter.KeyFor(input));
    }

    [Fact]
    public void BlackBoxTerminalViewModel_ClassifyLevel_ParsesTokensAndStages()
    {
        string stage = "TRANSFER";
        Assert.Equal(ForensicLogLevel.Error, BlackBoxTerminalViewModel.ClassifyLevel("ERROR", ref stage));

        stage = "DOWNLOAD";
        Assert.Equal(ForensicLogLevel.Warn, BlackBoxTerminalViewModel.ClassifyLevel("WARN", ref stage));

        stage = "CANDIDATE REJECTED";
        Assert.Equal(ForensicLogLevel.Rejected, BlackBoxTerminalViewModel.ClassifyLevel("INFO", ref stage));
        Assert.Equal("CANDIDATE", stage);

        stage = "CANDIDATE ACCEPTED";
        Assert.Equal(ForensicLogLevel.Accepted, BlackBoxTerminalViewModel.ClassifyLevel("INFO", ref stage));
        Assert.Equal("CANDIDATE", stage);

        stage = "Spectral";
        Assert.Equal(ForensicLogLevel.Spectral, BlackBoxTerminalViewModel.ClassifyLevel("INFO", ref stage));

        stage = "GENERAL";
        Assert.Equal(ForensicLogLevel.Info, BlackBoxTerminalViewModel.ClassifyLevel("INFO", ref stage));
    }

    [Theory]
    [InlineData(92.0, TransitionCompatibilityTier.Strong)]
    [InlineData(80.0, TransitionCompatibilityTier.Strong)]
    [InlineData(65.0, TransitionCompatibilityTier.Good)]
    [InlineData(45.0, TransitionCompatibilityTier.Fair)]
    [InlineData(20.0, TransitionCompatibilityTier.Caution)]
    public void CompatibilityTier_MapsCombinedScoreBuckets(double score, TransitionCompatibilityTier expected)
    {
        Assert.Equal(expected, TrackPairCompatibilityScorer.CompatibilityTier(score));
    }

    [Fact]
    public void PlaylistTrackViewModel_TransitionTier_UpdatesStyleFlags()
    {
        var vm = new PlaylistTrackViewModel(new SLSKDONET.Models.PlaylistTrack());

        vm.TransitionTier = TransitionCompatibilityTier.Strong;
        Assert.True(vm.IsTransitionStrong);
        Assert.False(vm.IsTransitionGood || vm.IsTransitionFair || vm.IsTransitionCaution);

        vm.TransitionTier = TransitionCompatibilityTier.Good;
        Assert.True(vm.IsTransitionGood);
        Assert.False(vm.IsTransitionStrong || vm.IsTransitionFair || vm.IsTransitionCaution);

        vm.TransitionTier = TransitionCompatibilityTier.Fair;
        Assert.True(vm.IsTransitionFair);
        Assert.False(vm.IsTransitionStrong || vm.IsTransitionGood || vm.IsTransitionCaution);

        vm.TransitionTier = TransitionCompatibilityTier.Caution;
        Assert.True(vm.IsTransitionCaution);
        Assert.False(vm.IsTransitionStrong || vm.IsTransitionGood || vm.IsTransitionFair);
    }
}
