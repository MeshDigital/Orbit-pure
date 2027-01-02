using System;
using System.Linq;
using NAudio.Wave;
using SLSKDONET.Services.EditLab;
using Xunit;

namespace SLSKDONET.Tests.Services.EditLab;

/// <summary>Keep pitch must not move or blur the drums.</summary>
public sealed class TimeStretcherTests
{
    private const int Rate = 44100;

    private sealed class Tape(Func<int, double> sample, int frames) : ISampleProvider
    {
        private int _at;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2);
        public int Read(float[] buffer, int offset, int count)
        {
            int n = Math.Min(count / 2, frames - _at);
            for (int i = 0; i < n; i++, _at++) buffer[offset + i * 2] = buffer[offset + i * 2 + 1] = (float)sample(_at);
            return n * 2;
        }
    }

    private static float[] Stretch(Func<int, double> sample, double seconds, double ratio, int block = 1000)
    {
        var stretcher = new TimeStretcher(new Tape(sample, (int)(seconds * Rate)), ratio);
        var all = new float[(int)(seconds * ratio * Rate) * 2 + 4 * block];
        int got, total = 0;
        while (total + block <= all.Length && (got = stretcher.Read(all, total, block)) > 0) total += got;
        return Enumerable.Range(0, total / 2).Select(i => all[i * 2]).ToArray();
    }

    /// <summary>Hits of 3 kHz every <paramref name="every"/> frames, over a bass line and a chord.</summary>
    private static Func<int, double> Drums(int every, double music) => f =>
    {
        double t = f % every / (double)Rate, s = f / (double)Rate;
        return (f < every ? 0 : 0.5 * Math.Exp(-t * 90) * Math.Sin(2 * Math.PI * 3000 * t))
            + music * (0.2 * Math.Sin(2 * Math.PI * 55 * s) + 0.05 * Math.Sin(2 * Math.PI * 220 * s) + 0.05 * Math.Sin(2 * Math.PI * 277.2 * s));
    };

    [Theory]
    [InlineData(1.0005)]
    [InlineData(0.98)]
    [InlineData(1.02)]
    [InlineData(0.94)]
    [InlineData(1.06)]
    [InlineData(1.1225)] // two semitones
    public void Hits_StayWhereTheyBelong_AndWhole(double ratio)
    {
        foreach (int every in new[] { 3780, 7560, 15120 }) // 16ths, 8ths and beats at 175 BPM
        foreach (double music in new[] { 0.0, 1.0 })
        {
            var heard = Stretch(Drums(every, music), 5, ratio);
            for (int hit = 2; hit * every * ratio < heard.Length - 2000; hit++)
            {
                int due = (int)Math.Round(hit * every * ratio), reach = 700;
                // The hit's own sound, looked for around the place where it is due.
                double Match(int at) => Enumerable.Range(0, 400).Sum(i => heard[at + i] * Math.Exp(-i / (double)Rate * 90) * Math.Sin(2 * Math.PI * 3000 * i / Rate));
                int best = Enumerable.Range(due - reach, 2 * reach).MaxBy(Match);
                Assert.True(Math.Abs(best - due) <= 0.0045 * Rate, $"ratio {ratio}, every {every}, music {music}: hit {hit} is {(best - due) * 1000.0 / Rate:0.0} ms off");
                Assert.InRange(Match(best) / Match0, 0.9, 1.1);
            }
        }
    }

    private static readonly double Match0 = Enumerable.Range(0, 400).Sum(i => 0.5 * Math.Pow(Math.Exp(-i / (double)Rate * 90) * Math.Sin(2 * Math.PI * 3000 * i / Rate), 2));

    [Theory]
    [InlineData(55, 0.97)]
    [InlineData(55, 1.05)]
    [InlineData(440, 0.95)]
    [InlineData(440, 1.03)]
    public void AHeldNote_KeepsItsPitchAndLevel(double hz, double ratio)
    {
        var heard = Stretch(f => 0.5 * Math.Sin(2 * Math.PI * hz * f / Rate), 6, ratio);
        Assert.InRange(heard.Length, 6 * ratio * Rate - 2, 6 * ratio * Rate + 1100);
        var window = heard.Skip(Rate / 2).Take(4 * Rate).ToArray();
        double re = 0, im = 0;
        for (int i = 0; i < window.Length; i++)
        {
            re += window[i] * Math.Cos(2 * Math.PI * hz * i / Rate);
            im += window[i] * Math.Sin(2 * Math.PI * hz * i / Rate);
        }
        double atPitch = 2 * (re * re + im * im) / window.Length / window.Sum(v => (double)v * v);
        Assert.InRange(atPitch, 0.97, 1.001); // nearly all of the sound is still that one note
        int period = (int)(Rate / hz);
        var levels = Enumerable.Range(0, window.Length / (4 * period)).Select(i => window.Skip(i * 4 * period).Take(4 * period).Max(Math.Abs)).ToList();
        Assert.InRange(levels.Min(), 0.45, 0.51);
        Assert.InRange(levels.Max(), 0.49, 0.55);
    }

    [Fact]
    public void TheSizeOfTheReads_DoesNotMatter()
    {
        var one = Stretch(Drums(7560, 1), 4, 1.03, 1000);
        var other = Stretch(Drums(7560, 1), 4, 1.03, 34);
        int n = Math.Min(one.Length, other.Length);
        Assert.True(n > 4 * Rate);
        Assert.InRange(Enumerable.Range(0, n).Count(i => Math.Abs(one[i] - other[i]) > 0.3), 0, n / 200);
    }

    [Fact]
    public void AnEmptySource_IsSilentlyOver() => Assert.Empty(Stretch(_ => 0, 0, 1.02));
}
