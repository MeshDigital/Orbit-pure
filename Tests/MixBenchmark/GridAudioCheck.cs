using NAudio.Dsp;
using NAudio.Wave;
using SLSKDONET.Data.Entities;

namespace MixBenchmark;

/// <summary>
/// --grid-audio n (epic #910 DD2): does the music stay on its beat grid for minutes?
///
/// Two decks locked to their grids only stay together in sound if each track's kicks keep the same
/// place on its own grid all the way through. For each track this decodes the file and, every
/// 16 bars, folds the kick onsets (&lt; 150 Hz) onto the grid's beats: the peak of that one-beat
/// profile is where the kicks sit against the grid there. The drift of a track is how far that
/// place moves from the first window to each later one, in ms.
///
/// A grid that fits the music keeps it constant; a BPM that is slightly off makes it slide steadily.
/// Windows with too little kick to trust (a breakdown) are skipped. Only reads the files.
/// </summary>
internal static class GridAudioCheck
{
    private const int Rate = 22050;
    private const double HopMs = 2.0;
    private const int WindowBeats = 64;   // 16 bars
    private const int ProfileBins = 128;

    /// <summary>Why tracks were not measured, for the report.</summary>
    public static readonly Dictionary<string, int> Skipped = new();
    static TrackDrift? Skip(string why) { Skipped[why] = Skipped.GetValueOrDefault(why) + 1; return null; }

    public sealed record TrackDrift(string Label, double Bpm, int Windows, double MaxDriftMs, double DriftAfter64BarsMs, double SlopeMsPerMinute);

    public static TrackDrift? Measure(string path, IReadOnlyList<double> ticks, double bpm, string label)
    {
        if (ticks.Count < WindowBeats * 3) return Skip("grid shorter than 48 bars");
        if (!File.Exists(path)) return Skip("file not found");
        float[] mono;
        try { mono = DecodeMono(path); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  skipped (cannot decode): {label}: {ex.Message}");
            return Skip("cannot decode");
        }

        return MeasureSamples(mono, ticks, bpm, label);
    }

    internal static TrackDrift? MeasureSamples(float[] mono, IReadOnlyList<double> ticks, double bpm, string label)
    {
        int hop = (int)Math.Round(Rate * HopMs / 1000.0);
        // The real hop (44 samples is 1.9955 ms, not 2): the nominal one built a fake 0.2 % slide.
        double hopSeconds = hop / (double)Rate;
        double[] env = KickOnsets(mono, hop);

        // Each 16-bar window's kick onsets folded onto one grid beat.
        var windows = new List<(double Time, double BeatMs, double[] Profile)>();
        for (int w = 0; w + WindowBeats < ticks.Count; w += WindowBeats)
        {
            var profile = new double[ProfileBins];
            for (int k = w; k < w + WindowBeats; k++)
            {
                double t0 = ticks[k], t1 = ticks[k + 1];
                if (t1 <= t0) continue;
                int b0 = (int)Math.Ceiling(t0 / hopSeconds), b1 = (int)Math.Ceiling(t1 / hopSeconds);
                for (int b = Math.Max(0, b0); b < Math.Min(env.Length, b1); b++)
                {
                    double phase = (b * hopSeconds - t0) / (t1 - t0);
                    profile[Math.Clamp((int)(phase * ProfileBins), 0, ProfileBins - 1)] += env[b];
                }
            }

            double mean = profile.Average();
            if (mean <= 0) continue;
            for (int i = 0; i < ProfileBins; i++) profile[i] -= mean;
            windows.Add((ticks[w], (ticks[w + WindowBeats] - ticks[w]) / WindowBeats * 1000.0, profile));
        }
        if (windows.Count < 3) return Skip("fewer than 3 windows with any kick");

        // Each window against the last one kept (circular cross-correlation, signed): the shifts add
        // up to where its kicks sit compared with the first. Neighbours, not one reference: a track
        // that slides half a beat would smear an average reference. Windows unlike the one before
        // (a breakdown, r < 0.5) are left out.
        var points = new List<(double Time, double OffsetMs)>();
        double[]? last = null;
        double offset = 0;
        foreach (var (time, beatMs, prof) in windows)
        {
            if (last != null)
            {
                var (lag, r) = BestLag(last, prof);
                if (r < 0.5) continue;
                offset += lag / ProfileBins * beatMs;
            }
            points.Add((time, offset));
            last = prof;
        }

        if (points.Count < 3) return Skip("fewer than 3 windows like the rest of the track");

        // Unwrap against the first window so a slide past half a beat still reads as a slide.
        double first = points[0].OffsetMs;
        double beat = 60000.0 / bpm;
        var drift = new List<(double Time, double Ms)>();
        double prev = 0;
        foreach (var (time, ms) in points)
        {
            double d = ms - first;
            while (d - prev > beat / 2) d -= beat;
            while (d - prev < -beat / 2) d += beat;
            drift.Add((time, d));
            prev = d;
        }

        double maxDrift = drift.Max(x => Math.Abs(x.Ms));
        // Least-squares slope: steady slide per minute of music.
        double mt = drift.Average(x => x.Time), md = drift.Average(x => x.Ms);
        double num = drift.Sum(x => (x.Time - mt) * (x.Ms - md)), den = drift.Sum(x => (x.Time - mt) * (x.Time - mt));
        double slopePerMinute = den > 0 ? num / den * 60 : 0;
        double after64 = Math.Abs(slopePerMinute) * (64 * 4 * 60.0 / bpm) / 60;
        return new TrackDrift(label, bpm, drift.Count, maxDrift, after64, slopePerMinute);
    }

    public static void Print(List<TrackDrift> tracks, int worst)
    {
        Console.WriteLine($"\nMusic against its own grid over the whole track (#910 DD2) — {tracks.Count} tracks with a steady kick\n");
        if (Skipped.Count > 0)
            Console.WriteLine("  not measured: " + string.Join(", ", Skipped.Select(kv => $"{kv.Key} {kv.Value}")) + "\n");
        if (tracks.Count == 0) return;
        var max = tracks.Select(t => t.MaxDriftMs).OrderBy(x => x).ToList();
        var a64 = tracks.Select(t => t.DriftAfter64BarsMs).OrderBy(x => x).ToList();
        Console.WriteLine($"  largest move of the kicks on the grid, any window: median {Q(max, 0.5):0.0} ms, p90 {Q(max, 0.9):0.0}, p95 {Q(max, 0.95):0.0}, max {max[^1]:0.0}");
        Console.WriteLine($"  steady slide over 64 bars (fitted):                median {Q(a64, 0.5):0.0} ms, p90 {Q(a64, 0.9):0.0}, p95 {Q(a64, 0.95):0.0}, max {a64[^1]:0.0}");
        Console.WriteLine($"  tracks sliding more than 10 ms per 64 bars: {Pct(a64, 10):0.0} %, more than 20 ms: {Pct(a64, 20):0.0} %");
        if (worst <= 0) return;
        Console.WriteLine("\n  Largest slide:");
        foreach (var t in tracks.OrderByDescending(t => t.DriftAfter64BarsMs).Take(worst))
            Console.WriteLine($"   {t.DriftAfter64BarsMs,6:0.0} ms/64 bars  ({t.SlopeMsPerMinute,6:0.0} ms/min, max {t.MaxDriftMs,5:0.0} ms, {t.Windows} windows, {t.Bpm:0.00} BPM)  {t.Label}");
    }

    /// <summary>
    /// The method on a known answer: a 60 Hz kick at <paramref name="trueBpm"/> for 5 minutes, measured
    /// against an even grid at <paramref name="gridBpm"/>. Prints measured vs expected slide per minute.
    /// </summary>
    public static void SelfTest(double trueBpm, double gridBpm)
    {
        int seconds = 300;
        var mono = new float[Rate * seconds];
        for (double t = 0.05; t < seconds; t += 60.0 / trueBpm)
        {
            int s0 = (int)(t * Rate);
            for (int k = 0; k < Rate / 10 && s0 + k < mono.Length; k++)
                mono[s0 + k] += (float)(0.8 * Math.Sin(2 * Math.PI * 60 * k / Rate) * Math.Exp(-k / (Rate * 0.03)));
        }
        var ticks = new List<double>();
        for (double t = 0.05; t < seconds; t += 60.0 / gridBpm) ticks.Add(t);
        // Kicks arrive earlier than the grid when the music is faster: (gridBeat - trueBeat) per grid beat.
        double expected = -(60.0 / gridBpm - 60.0 / trueBpm) * gridBpm * 1000.0;
        var m = MeasureSamples(mono, ticks, gridBpm, "self-test");
        Console.WriteLine($"  self-test music {trueBpm:0.00} on a {gridBpm:0.00} grid: measured {m?.SlopeMsPerMinute:0.0} ms/min, expected {expected:0.0} ms/min");
    }

    /// <summary>Signed circular shift (in bins, sub-bin) of <paramref name="b"/> against <paramref name="a"/>, and its Pearson r.</summary>
    private static (double Lag, double R) BestLag(double[] a, double[] b)
    {
        int n = a.Length;
        double na = Math.Sqrt(a.Sum(x => x * x)), nb = Math.Sqrt(b.Sum(x => x * x));
        if (na <= 1e-12 || nb <= 1e-12) return (0, 0);
        var corr = new double[n];
        for (int lag = 0; lag < n; lag++)
        {
            double dot = 0;
            for (int i = 0; i < n; i++) dot += a[i] * b[(i + lag) % n];
            corr[lag] = dot / (na * nb);
        }
        int best = Array.IndexOf(corr, corr.Max());
        double sub = Interpolate(corr, best);
        if (sub > n / 2.0) sub -= n;
        return (sub, corr[best]);
    }

    private static double Interpolate(double[] p, int i)
    {
        int n = p.Length;
        double a = p[(i - 1 + n) % n], b = p[i], c = p[(i + 1) % n];
        double den = a - 2 * b + c;
        return i + (Math.Abs(den) > 1e-12 ? 0.5 * (a - c) / den : 0);
    }

    private static float[] DecodeMono(string path)
    {
        using var reader = new AudioFileReader(path);
        ISampleProvider src = reader;
        if (src.WaveFormat.Channels == 2) src = new NAudio.Wave.SampleProviders.StereoToMonoSampleProvider(src);
        else if (src.WaveFormat.Channels > 2) throw new NotSupportedException($"{src.WaveFormat.Channels} channels");
        if (src.WaveFormat.SampleRate != Rate) src = new NAudio.Wave.SampleProviders.WdlResamplingSampleProvider(src, Rate);
        var all = new List<float>(Rate * 400);
        var buf = new float[Rate];
        int n;
        while ((n = src.Read(buf, 0, buf.Length)) > 0) all.AddRange(buf.AsSpan(0, n).ToArray());
        return all.ToArray();
    }

    private static double[] KickOnsets(float[] mono, int hop)
    {
        var lp = BiQuadFilter.LowPassFilter(Rate, 150f, 0.707f);
        int bins = mono.Length / hop;
        var rms = new double[bins];
        for (int b = 0; b < bins; b++)
        {
            double sum = 0;
            for (int k = 0; k < hop; k++)
            {
                float s = lp.Transform(mono[b * hop + k]);
                sum += s * s;
            }
            rms[b] = Math.Sqrt(sum / hop);
        }
        var onset = new double[bins];
        for (int b = 1; b < bins; b++) onset[b] = Math.Max(0, rms[b] - rms[b - 1]);
        return onset;
    }

    static double Q(List<double> s, double q) => s[Math.Clamp((int)Math.Ceiling(q * s.Count) - 1, 0, s.Count - 1)];
    static double Pct(List<double> xs, double over) => 100.0 * xs.Count(x => x > over) / xs.Count;
}
