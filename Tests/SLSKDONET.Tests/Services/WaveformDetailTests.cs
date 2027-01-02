using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using SLSKDONET.Services.Audio;
using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.Services;

public sealed class WaveformDetailTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"orbit-detail-{Guid.NewGuid():N}.wav");

    public void Dispose() => File.Delete(_path);

    /// <summary>Silence with a 60 Hz thump of 80 ms at each of the given moments.</summary>
    private void Write(double seconds, int rate, params double[] thumps)
    {
        using var writer = new WaveFileWriter(_path, WaveFormat.CreateIeeeFloatWaveFormat(rate, 2));
        for (int i = 0; i < seconds * rate; i++)
        {
            double t = (double)i / rate;
            float v = thumps.Any(at => t >= at && t < at + 0.08) ? (float)(0.8 * Math.Sin(2 * Math.PI * 60 * t + Math.PI / 2)) : 0;
            writer.WriteSample(v);
            writer.WriteSample(v);
        }
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    public async Task AThump_StartsWhereItSounds_AlsoLateInTheTrack(int rate)
    {
        Write(62, rate, 1.0, 60.5);

        var detail = await WaveformDetail.LoadAsync(_path, CancellationToken.None);

        Assert.Equal(62 * WaveformDetail.PointsPerSecond, detail.Low.Length);
        foreach (double at in new[] { 1.0, 60.5 })
        {
            int point = (int)Math.Round(at * WaveformDetail.PointsPerSecond);
            Assert.True(detail.Low[point - 1] < 10, $"{at}: sound before it starts ({detail.Low[point - 1]})");
            Assert.True(detail.Low.Skip(point).Take(3).Max() > 100, $"{at}: not visible within 15 ms");
        }
        Assert.True(detail.Low[(int)(1.05 * WaveformDetail.PointsPerSecond)] > detail.High[(int)(1.05 * WaveformDetail.PointsPerSecond)]);
    }

    [Theory]
    [InlineData(1, false)]  // the whole track: the stored points are finer than the screen
    [InlineData(3, false)]
    [InlineData(4, true)]
    [InlineData(24, true)]  // a few bars: a stored point would be a 13 pixel block
    public void TheWaveform_SwitchesToTheDetail_WhenYouZoomIn(double zoom, bool detail) =>
        Assert.Equal(detail, SLSKDONET.Views.Avalonia.Controls.CueForgeWaveformControl.NeedsDetail(1330, zoom, 2400));

    [Fact]
    public async Task TheLoader_SaysWhyThereIsNothingToSee()
    {
        using var loader = new WaveformDetailLoader(null, () => { });

        await loader.ShowAsync(_path + ".gone");
        Assert.Null(loader.Detail);
        Assert.Contains("missing", loader.Note);

        File.WriteAllText(_path, "not audio");
        await loader.ShowAsync(_path);
        Assert.Null(loader.Detail);
        Assert.Contains("Couldn't read", loader.Note);
    }

    [Fact]
    public async Task ANewTrack_CancelsTheOneBefore()
    {
        Write(2, 44100, 1.0);
        using var loader = new WaveformDetailLoader(null, () => { });

        var first = loader.ShowAsync(_path);
        await loader.ShowAsync(null);
        await first;

        Assert.Null(loader.Detail);
        await loader.ShowAsync(_path);
        Assert.NotNull(loader.Detail);
    }
}
