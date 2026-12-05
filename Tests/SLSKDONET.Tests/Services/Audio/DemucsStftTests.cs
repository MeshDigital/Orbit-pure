using System;
using Microsoft.ML.OnnxRuntime.Tensors;
using SLSKDONET.Models.Stem;
using SLSKDONET.Services.Audio.Separation;
using Xunit;

namespace SLSKDONET.Tests.Services.Audio;

public class DemucsStftTests
{
    [Fact]
    public void ComputeSpectrogram_ThenReconstructStem_AchievesNearLosslessRoundTrip()
    {
        // Round-trip a stereo multi-sine signal through HTDemucs external STFT -> iSTFT
        // (with zero time-branch xt) and verify > 60 dB SNR reconstruction across the full chunk.
        const int segmentSamples = 32768; // 32 * 1024 hop
        var mix = new DenseTensor<float>(new[] { 1, 2, segmentSamples });
        for (int i = 0; i < segmentSamples; i++)
        {
            double t = i / 44100.0;
            mix[0, 0, i] = (float)(0.5 * Math.Sin(2 * Math.PI * 220.0 * t) + 0.3 * Math.Sin(2 * Math.PI * 1760.0 * t));
            mix[0, 1, i] = (float)(0.4 * Math.Sin(2 * Math.PI * 440.0 * t) + 0.25 * Math.Sin(2 * Math.PI * 3520.0 * t));
        }

        var mag = DemucsStft.ComputeSpectrogram(mix, segmentSamples);
        int le = mag.Dimensions[3];
        Assert.Equal(32, le);

        // Wrap mag [1, 4, 2048, le] as stem 0 of xSpec [1, 1, 4, 2048, le] with zero xt.
        var xSpec = new DenseTensor<float>(new[] { 1, 1, 4, DemucsStft.FreqBins, le });
        for (int c = 0; c < 4; c++)
            for (int f = 0; f < DemucsStft.FreqBins; f++)
                for (int t = 0; t < le; t++)
                    xSpec[0, 0, c, f, t] = mag[0, c, f, t];
        var xtZero = new DenseTensor<float>(new[] { 1, 1, 2, segmentSamples });

        var outL = new float[segmentSamples];
        var outR = new float[segmentSamples];
        DemucsStft.ReconstructStem(xSpec, xtZero, stemRow: 0, segmentSamples, segmentSamples, outL, outR);

        // Measure interior SNR (excluding 2048-sample edge window taper).
        double sig = 0, err = 0;
        for (int i = 2048; i < segmentSamples - 2048; i++)
        {
            double dl = mix[0, 0, i] - outL[i];
            double dr = mix[0, 1, i] - outR[i];
            sig += (double)mix[0, 0, i] * mix[0, 0, i] + (double)mix[0, 1, i] * mix[0, 1, i];
            err += dl * dl + dr * dr;
        }
        double snrDb = 10.0 * Math.Log10((sig + 1e-12) / (err + 1e-12));
        Assert.True(snrDb > 60.0, $"Expected > 60 dB STFT/iSTFT round-trip SNR, got {snrDb:0.1} dB");
    }

    [Fact]
    public void MapExternalStftOutputs_MapsAllFourStemsAndRespectsSpecialist()
    {
        var all = DemucsOnnxSeparator.MapExternalStftOutputs(new[] { 1, 4, 2, 343980 }, specialist: null);
        Assert.Equal(4, all.Count);
        Assert.Contains(all, s => s.Stem == StemType.Drums && s.Row == 0);
        Assert.Contains(all, s => s.Stem == StemType.Bass && s.Row == 1);
        Assert.Contains(all, s => s.Stem == StemType.Other && s.Row == 2);
        Assert.Contains(all, s => s.Stem == StemType.Vocals && s.Row == 3);

        var vocalOnly = DemucsOnnxSeparator.MapExternalStftOutputs(new[] { 1, 4, 2, 343980 }, specialist: StemType.Vocals);
        var single = Assert.Single(vocalOnly);
        Assert.Equal(StemType.Vocals, single.Stem);
        Assert.Equal(3, single.Row);
    }
}
