using SLSKDONET.ViewModels.Library;
using Xunit;

namespace SLSKDONET.Tests.ViewModels.Library;

public class BatchTagEditHintTests
{
    [Fact]
    public void SeveralTracks_ShowWhichFieldsDiffer()
    {
        var vm = new BatchTagEditViewModel(null, new BatchTagEditSeed { Artist = "Bicep", Genre = "" });

        Assert.Equal("Several values", vm.TitleWatermark); // the tracks disagree
        Assert.Equal("Not set", vm.GenreWatermark);        // none of them has one
        Assert.Equal("Bicep", vm.Artist);
    }

    [Fact]
    public void OneTrack_NeverSaysSeveralValues()
    {
        var vm = new BatchTagEditViewModel("01 Glue", new BatchTagEditSeed { Artist = "Bicep" });

        Assert.Equal("Not set", vm.TitleWatermark);
        Assert.Equal("Not set", vm.RatingWatermark);
    }
}
