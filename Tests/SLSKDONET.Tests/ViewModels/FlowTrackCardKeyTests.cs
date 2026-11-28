using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

/// <summary>
/// Test-drive finding (2026-11-28): the Transitions page showed keys as analysis stores them
/// ("C#", "Am") while the Library shows Camelot, and its key-distance check only parses Camelot,
/// so every analysed pair scored as a poor key match.
/// </summary>
public sealed class FlowTrackCardKeyTests
{
    [Theory]
    [InlineData("Am", "8A")]
    [InlineData("8A", "8A")]
    [InlineData(null, "-")]
    [InlineData("", "-")]
    public void Keys_AreShownAsCamelot_LikeTheLibrary(string? stored, string shown)
    {
        Assert.Equal(shown, FlowTrackCardViewModel.DisplayKey(stored));
    }

    [Fact]
    public void MusicalNotationKeys_GetARealKeyDistance()
    {
        // Am (8A) -> Em (9A): neighbours on the wheel.
        Assert.Equal(1.0, FlowTrackCardViewModel.CamelotDistance(
            FlowTrackCardViewModel.DisplayKey("Am"), FlowTrackCardViewModel.DisplayKey("Em")));
        Assert.Equal(3.0, FlowTrackCardViewModel.CamelotDistance("Am", "Em")); // what raw musical keys scored before
    }
}
