using SLSKDONET.Engine.Transitions;
using SLSKDONET.Services.Transitions;

/// <summary>
/// --drift (epic #910 DD2): how far two beat-matched tracks slide apart when they keep playing
/// together, as a long double drop does. Today's alignment only has to hold through a 16–32 bar
/// transition; a double drop runs both tracks for minutes.
///
/// Both decks are followed on their own beat grids from the moment the incoming track enters, at
/// the speeds the player sets (outgoing at 1.0, incoming at <c>AudioPlayerService.TempoSyncRatio</c>).
/// The drift is how much the beat offset between them has changed since that moment, in ms of real
/// time: the entry offset itself is Part A's phase error, not drift. A length is counted only while
/// both grids still have beats.
/// </summary>
static class DriftMeasure
{
    public static readonly int[] Bars = { 16, 32, 64, 128 };

    /// <summary>Drift in ms after each of <see cref="Bars"/> (null where a grid ran out), and the speed used.</summary>
    public sealed record PairDrift(double?[] DriftMs, double SpeedRatio, double GridRatio, string Label);

    public static PairDrift? Measure(PlaybackTransitionDecision d, double start, double entry, string label)
    {
        if (d.Path == PlaybackTransitionPath.EchoOutFallback) return null;
        if (d.OutgoingStructure is not { BeatGrid: { Count: > 8 } outGrid } os) return null;
        if (d.IncomingStructure is not { BeatGrid: { Count: > 8 } inGrid } ins) return null;
        if (os.Bpm <= 0 || ins.Bpm <= 0) return null;

        double speed = SLSKDONET.Services.AudioPlayerService.TempoSyncRatio(d.OutgoingBpm, d.IncomingBpm);
        // Half/double-time pairs are compared on the faster track's beats. The grids' own spacing
        // decides, not the stored BPM: a grid can tick at half the BPM it is stored with.
        double raw = GridBpm(outGrid) / GridBpm(inGrid);
        double outScale = raw < 0.55 ? 2 : 1, inScale = raw > 1.8 ? 2 : 1;

        double Offset(double t, double u) =>
            Grid.BeatPosition(outGrid, t) * outScale - Grid.BeatPosition(inGrid, u) * inScale;

        double offset0 = Offset(start, entry);
        double beatSeconds = 60.0 / (GridBpm(outGrid) * outScale);
        var drift = new double?[Bars.Length];
        for (int b = 0; b < Bars.Length; b++)
        {
            // Bars are counted on the outgoing grid: 4 of its (scaled) beats each.
            double targetBeat = Grid.BeatPosition(outGrid, start) + Bars[b] * 4 / outScale;
            if (targetBeat > outGrid.Count - 1) continue;
            double t = TickTime(outGrid, targetBeat);
            double u = entry + (t - start) * speed;
            if (u > inGrid[^1]) continue;
            drift[b] = (Offset(t, u) - offset0) * beatSeconds * 1000.0;
        }

        // The speed ratio the grids themselves call for over the first 32 bars: what a lock to the
        // beat would hold on average, against the single BPM number the player uses.
        double gridRatio = speed;
        double tEnd = TickTime(outGrid, Math.Min(outGrid.Count - 1, Grid.BeatPosition(outGrid, start) + 128 / outScale));
        double inBeats = (Grid.BeatPosition(outGrid, tEnd) - Grid.BeatPosition(outGrid, start)) * outScale / inScale;
        double uEnd = TickTime(inGrid, Grid.BeatPosition(inGrid, entry) + inBeats);
        if (tEnd > start && uEnd > entry) gridRatio = (uEnd - entry) / (tEnd - start);

        return new PairDrift(drift, speed, gridRatio, label);
    }

    /// <summary>Tempo from the grid's median beat gap.</summary>
    static double GridBpm(IReadOnlyList<double> ticks)
    {
        var gaps = new List<double>(ticks.Count);
        for (int i = 1; i < ticks.Count; i++) gaps.Add(ticks[i] - ticks[i - 1]);
        gaps.Sort();
        double median = gaps[gaps.Count / 2];
        return median > 0 ? 60.0 / median : 120;
    }

    /// <summary>Time of fractional beat index <paramref name="beat"/> on the tick list.</summary>
    static double TickTime(IReadOnlyList<double> ticks, double beat)
    {
        int a = Math.Clamp((int)Math.Floor(beat), 0, ticks.Count - 2);
        return ticks[a] + (beat - a) * (ticks[a + 1] - ticks[a]);
    }

    public static void Print(List<PairDrift> pairs, int worst)
    {
        Console.WriteLine($"\nDrift over a long overlap (#910 DD2) — {pairs.Count} beat-matched pairs, player speeds, no correction\n");
        Console.WriteLine($"  {"after",-10} {"pairs",6} {"median",8} {"p90",8} {"p95",8} {"max",8} {">10ms",7} {">20ms",7} {">1/8 beat",10}");
        for (int b = 0; b < Bars.Length; b++)
        {
            var abs = pairs.Where(p => p.DriftMs[b].HasValue).Select(p => Math.Abs(p.DriftMs[b]!.Value)).OrderBy(x => x).ToList();
            if (abs.Count == 0) continue;
            // An eighth of a beat at 174 BPM is about 43 ms: the flam is obvious well before that.
            Console.WriteLine($"  {Bars[b] + " bars",-10} {abs.Count,6} {Q(abs, 0.5),8:0.0} {Q(abs, 0.9),8:0.0} {Q(abs, 0.95),8:0.0} {abs[^1],8:0.0} {Pct(abs, 10),6:0.0}% {Pct(abs, 20),6:0.0}% {Pct(abs, 43),9:0.0}%");
        }

        var ratioErr = pairs.Select(p => Math.Abs(p.SpeedRatio / p.GridRatio - 1) * 100).OrderBy(x => x).ToList();
        Console.WriteLine($"\n  Speed the player sets vs the speed the grids call for (32 bars): median {Q(ratioErr, 0.5):0.000} %, p95 {Q(ratioErr, 0.95):0.000} %, max {ratioErr[^1]:0.000} %");

        if (worst <= 0) return;
        Console.WriteLine($"\n  Largest drift (any length):");
        foreach (var p in pairs.OrderByDescending(p => p.DriftMs.Max(d => d is { } v ? Math.Abs(v) : 0)).Take(worst))
            Console.WriteLine($"   {string.Join(" / ", p.DriftMs.Select(d => d is { } v ? v.ToString("0.0") : "-"))} ms  speed ×{p.SpeedRatio:0.0000} grids ×{p.GridRatio:0.0000}  {p.Label}");
    }

    static double Q(List<double> sorted, double q) => sorted[Math.Clamp((int)Math.Ceiling(q * sorted.Count) - 1, 0, sorted.Count - 1)];
    static double Pct(List<double> xs, double over) => 100.0 * xs.Count(x => x > over) / xs.Count;
}
