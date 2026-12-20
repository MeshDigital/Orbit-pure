using SLSKDONET.Views.Avalonia.Controls;
using Xunit;

namespace SLSKDONET.Tests.Views.Avalonia;

public class WaveformColumnSamplerTests
{
    [Fact]
    public void Sample_CollapsedColumns_PreservesTheDropPeak()
    {
        var low = new byte[] { 12, 14, 13, 240, 12, 11 };
        var mid = new byte[] { 20, 18, 19, 90, 21, 20 };
        var high = new byte[] { 8, 9, 8, 45, 7, 8 };

        var column = WaveformColumnSampler.Sample(low, mid, high, 0, low.Length);

        Assert.Equal(240, column.Low);
        Assert.Equal(90, column.Mid);
        Assert.Equal(45, column.High);
    }

    [Fact]
    public void Sample_SubSampleZoom_InterpolatesBetweenKnownValues()
    {
        var low = new byte[] { 100, 200 };
        var mid = new byte[] { 40, 80 };
        var high = new byte[] { 10, 30 };

        // Column centred on index 1.0, halfway between the centres of samples 0 (0.5) and 1 (1.5).
        var column = WaveformColumnSampler.Sample(low, mid, high, 0.875, 1.125);

        Assert.Equal(150, column.Low);
        Assert.Equal(60, column.Mid);
        Assert.Equal(20, column.High);
    }

    [Fact]
    public void Sample_SubSampleZoom_ShowsASampleAtItsOwnCentre_NotHalfASampleEarly()
    {
        var low = new byte[] { 0, 0, 240, 240 };
        var mid = new byte[] { 0, 0, 80, 80 };
        var high = new byte[] { 0, 0, 40, 40 };

        // A column centred on sample 2's centre (2.5) shows sample 2 exactly...
        Assert.Equal(240, WaveformColumnSampler.Sample(low, mid, high, 2.4, 2.6).Low);
        // ...and a column centred on the 1→2 boundary (2.0) sits halfway, not already at full level.
        Assert.Equal(120, WaveformColumnSampler.Sample(low, mid, high, 1.9, 2.1).Low);
    }
}
