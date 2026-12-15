using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

public class AnalysisLibraryCountNotesTests
{
    [Theory]
    [InlineData(0, 0, "")]
    [InlineData(1, 0, "1 file downloaded but not in the library yet")]
    [InlineData(0, 3, "3 files in the library can't be found on disk")]
    [InlineData(2, 1, "2 files downloaded but not in the library yet · 1 file in the library can't be found on disk")]
    public void SaysWhatNeedsAttention_InPlainWords(int waiting, int missing, string expected)
        => Assert.Equal(expected, AnalysisPageViewModel.DescribeLibraryCounts(waiting, missing));
}
