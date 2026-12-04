namespace StemBenchmark;

/// <summary>
/// The vocal-detection rules being compared, all reduced to one voiced/not-voiced flag per 100 ms frame
/// so they can be scored against the same reference.
/// </summary>
internal static class VocalRules
{
    public const int FrameMs = 100;

    /// <summary>Interleaved stereo → mono (mean of the two channels).</summary>
    public static float[] Mono(float[] interleaved)
    {
        var mono = new float[interleaved.Length / 2];
        for (int i = 0; i < mono.Length; i++) mono[i] = 0.5f * (interleaved[2 * i] + interleaved[2 * i + 1]);
        return mono;
    }

    /// <summary>Energy per frame in dB (10·log10 of the mean square).</summary>
    public static double[] FrameDb(float[] mono, int rate, int frameMs)
    {
        int frame = rate * frameMs / 1000;
        int frames = mono.Length / frame;
        var db = new double[frames];
        for (int f = 0; f < frames; f++)
        {
            double e = 0;
            for (int i = f * frame; i < (f + 1) * frame; i++) e += mono[i] * (double)mono[i];
            db[f] = 10 * Math.Log10(e / frame + 1e-12);
        }
        return db;
    }

    private static double Percentile(double[] values, double p)
    {
        var sorted = values.OrderBy(x => x).ToArray();
        return sorted[Math.Clamp((int)(sorted.Length * p), 0, sorted.Length - 1)];
    }

    /// <summary>ORBIT today (Engine/Analysis/VocalActivity): 0.5 s windows, voiced within 28 dB of the peak window and above an RMS of 1e-3.</summary>
    public static bool[] Orbit(float[] vocal, int rate)
    {
        var db = FrameDb(vocal, rate, 500);
        if (db.Length == 0) return Array.Empty<bool>();
        double peak = db.Max();                 // energy dB == 20·log10(rms)
        double threshold = Math.Max(peak - 28, 20 * Math.Log10(1e-3));
        var result = new bool[db.Length * 5];
        for (int w = 0; w < db.Length; w++)
            for (int k = 0; k < 5; k++) result[w * 5 + k] = db[w] >= threshold;
        return result;
    }

    /// <summary>Singularity's AI worker (backends/ml.py vocal_activity): 100 ms frames, voiced above the 99th percentile minus 12 dB.</summary>
    public static bool[] SingularityWorker(float[] vocal, int rate)
    {
        var db = FrameDb(vocal, rate, FrameMs);
        if (db.Length == 0) return Array.Empty<bool>();
        double threshold = Percentile(db, 0.99) - 12;
        return db.Select(x => x > threshold).ToArray();
    }

    /// <summary>Singularity's song map (SongMap.FindUnscoredVocals): 50 ms frames, within 20 dB of the 95th percentile, never below −50 dB.</summary>
    public static bool[] SingularitySongMap(float[] vocal, int rate)
    {
        var db = FrameDb(vocal, rate, 50);
        if (db.Length == 0) return Array.Empty<bool>();
        double threshold = Math.Max(Percentile(db, 0.95) - 20, -50);
        var result = new bool[db.Length / 2];
        for (int f = 0; f < result.Length; f++) result[f] = db[2 * f] >= threshold || db[2 * f + 1] >= threshold;
        return result;
    }

    /// <summary>
    /// Candidate: compare the vocal stem with the mix in the same frame, not with itself. Voiced when the
    /// vocals carry a real share of the frame's energy (within <paramref name="shareDb"/> of the mix) and are
    /// above <paramref name="floorDb"/>. On an instrumental, the "vocal" stem is bleed far below the mix.
    /// </summary>
    public static bool[] VsMix(float[] vocal, float[] mix, int rate, double shareDb = -10, double floorDb = -45)
    {
        var v = FrameDb(vocal, rate, FrameMs);
        var m = FrameDb(mix, rate, FrameMs);
        int n = Math.Min(v.Length, m.Length);
        var result = new bool[n];
        for (int f = 0; f < n; f++) result[f] = v[f] - m[f] >= shareDb && v[f] >= floorDb;
        return result;
    }

    /// <summary>The rule ORBIT ships (#672): Engine/Analysis/VocalActivity.FromStemAndMix, its sections as a frame mask.</summary>
    public static bool[] Shipped(float[] vocal, float[] mix, int rate)
    {
        static double[] Db(float[] mono, int rate) => SLSKDONET.Engine.Analysis.VocalActivity.FrameDb(mono, 1, rate);
        var r = SLSKDONET.Engine.Analysis.VocalActivity.FromStemAndMix(Db(vocal, rate), Db(mix, rate));
        var mask = new bool[Math.Min(vocal.Length, mix.Length) / (rate / 10)];
        foreach (var s in r.Sections!)
            for (int f = (int)Math.Round(s.Start * 10); f < Math.Min(mask.Length, (int)Math.Round(s.End * 10)); f++) mask[f] = true;
        return mask;
    }

    /// <summary>What a waveform band would show: gaps under <paramref name="mergeMs"/> closed, runs under <paramref name="minMs"/> dropped.</summary>
    public static bool[] Sections(bool[] mask, int mergeMs = 1500, int minMs = 1000)
    {
        var s = (bool[])mask.Clone();
        int merge = mergeMs / FrameMs, min = minMs / FrameMs;
        // close short gaps between voiced runs
        int lastOn = -1;
        for (int i = 0; i < s.Length; i++)
        {
            if (!s[i]) continue;
            if (lastOn >= 0 && i - lastOn - 1 > 0 && i - lastOn - 1 < merge)
                for (int k = lastOn + 1; k < i; k++) s[k] = true;
            lastOn = i;
        }
        // drop short runs
        for (int i = 0; i < s.Length;)
        {
            if (!s[i]) { i++; continue; }
            int j = i;
            while (j < s.Length && s[j]) j++;
            if (j - i < min) for (int k = i; k < j; k++) s[k] = false;
            i = j;
        }
        return s;
    }

    public static (double Precision, double Recall, double F1) Score(bool[] predicted, bool[] reference)
    {
        int n = Math.Min(predicted.Length, reference.Length);
        int tp = 0, fp = 0, fn = 0;
        for (int i = 0; i < n; i++)
        {
            if (predicted[i] && reference[i]) tp++;
            else if (predicted[i]) fp++;
            else if (reference[i]) fn++;
        }
        double p = tp + fp == 0 ? 0 : tp / (double)(tp + fp);
        double r = tp + fn == 0 ? 0 : tp / (double)(tp + fn);
        return (p, r, p + r == 0 ? 0 : 2 * p * r / (p + r));
    }

    public static double VoicedShare(bool[] mask) => mask.Length == 0 ? 0 : mask.Count(x => x) / (double)mask.Length;

    /// <summary>Start of the first voiced section, in seconds (null when nothing is voiced).</summary>
    public static double? FirstOn(bool[] mask)
    {
        int i = Array.IndexOf(mask, true);
        return i < 0 ? null : i * FrameMs / 1000.0;
    }

    /// <summary>Number of separate voiced sections ("vocals stop and come back").</summary>
    public static int SectionCount(bool[] mask)
    {
        int count = 0;
        for (int i = 0; i < mask.Length; i++) if (mask[i] && (i == 0 || !mask[i - 1])) count++;
        return count;
    }
}
