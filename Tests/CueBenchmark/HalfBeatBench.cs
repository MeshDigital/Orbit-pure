// --half-beat: are ORBIT's grids half a beat off, and can the audio tell? (accuracy plan, AC3)
//
// Compares every stored grid with Rekordbox's for the same file (same BPM within 0.05) and splits them into
// "agree" and "half a beat apart". Where they agree, two independent analyses back the grid, so the audio
// check can be scored there; on the others it then says which of the two sits on the drums.
// Read-only: decodes the files, writes one CSV.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Services.AudioAnalysis;
using SLSKDONET.Services.Rekordbox;

static class HalfBeatBench
{
    private const int Rate = 44100; // as in the app

    public static async Task<int> RunAsync(string dbPath, string csvPath, int agreeLimit, int parallel)
    {
        var cs = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly }.ToString();
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(cs).Options);
        var grids = ReferenceScanner.ScanRekordboxGrids();
        var entries = await db.LibraryEntries.AsNoTracking().Where(e => e.FilePath != null && e.FilePath != "")
            .Select(e => new { e.UniqueHash, e.FilePath }).ToListAsync();
        var features = (await db.AudioFeatures.AsNoTracking().Where(f => f.Bpm > 0 && f.BeatGridJson.Length > 2)
            .Select(f => new { f.TrackUniqueHash, f.Bpm, f.BeatGridJson, f.GridSource, f.GridConfidence, f.TrackDuration }).ToListAsync())
            .GroupBy(f => f.TrackUniqueHash).ToDictionary(g => g.Key, g => g.First());

        var agree = new List<Item>(); var half = new List<Item>(); int sameBpm = 0, other = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries)
        {
            var name = Path.GetFileName(e.FilePath!);
            if (!grids.TryGetValue(name, out var rb) && !grids.TryGetValue(name.ToLowerInvariant(), out rb)) continue;
            if (rb.Count < 64 || !seen.Add(name) || !features.TryGetValue(e.UniqueHash, out var f) || !File.Exists(e.FilePath)) continue;
            var bpms = rb.Select(b => b.Bpm).OrderBy(x => x).ToList();
            double rbBpm = bpms[bpms.Count / 2];
            if (Math.Abs(f.Bpm - rbBpm) > 0.05) continue;
            sameBpm++;
            var times = rb.Select(b => b.TimeSeconds).ToArray();
            double phase = BeatGridFitter.MedianOffsetBeats(BeatGridFitter.ParseTicks(f.BeatGridJson), times);
            var item = new Item(e.FilePath!, times, rbBpm, f.GridSource ?? "", f.GridConfidence ?? 0, f.BeatGridJson, f.Bpm, f.TrackDuration, rb);
            if (Math.Abs(Math.Abs(phase) - 0.5) < 0.1) half.Add(item);
            else if (Math.Abs(phase) < 0.06) agree.Add(item);
            else other++;
        }
        Console.WriteLine($"Same BPM as Rekordbox: {sameBpm}; agree {agree.Count}, half a beat apart {half.Count}, other offset {other}");

        var todo = half.Select(i => ("half", i)).Concat(agree.OrderBy(i => StableHash(i.Path)).Take(agreeLimit).Select(i => ("agree", i))).ToList();
        var lines = new ConcurrentBag<string>(); var results = new ConcurrentBag<(string Group, double Bpm, (HalfBeatOutcome Outcome, bool OnRekordbox) With, (HalfBeatOutcome Outcome, bool OnRekordbox) Without)>(); int failed = 0; var sw = Stopwatch.StartNew();
        Parallel.ForEach(todo, new ParallelOptions { MaxDegreeOfParallelism = parallel }, t =>
        {
            var (group, item) = t;
            var mono = Decode(item.Path);
            if (mono is null || HalfBeatCheck.Measure(mono, Rate, item.Beats) is not { } p) { Interlocked.Increment(ref failed); return; }
            if (item.Source == GridWriteRules.SourceAnalysis)
                results.Add((group, item.Bpm, Decide(item, item.Rekordbox, mono), Decide(item, null, mono)));
            string V(double[] x) => string.Join(";", x.Select(v => v.ToString("0.000", CultureInfo.InvariantCulture)));
            lines.Add($"{group}|{item.Bpm:0.00}|{item.Source}|{item.Confidence:0.00}|{V(p.Low)}|{V(p.Mid)}|{V(p.High)}|{p.ReturnsOnBeat};{p.ReturnsHalfway}|{Path.GetFileName(item.Path).Replace('|', ' ')}");
        });
        File.WriteAllLines(csvPath, lines.OrderBy(l => l, StringComparer.Ordinal), Encoding.UTF8);
        Console.WriteLine($"Measured {lines.Count}, not readable or too short {failed}, {sw.Elapsed.TotalSeconds:0} s → {csvPath}");
        Console.WriteLine("\nWhat the corrector does (ORBIT's own grids only). 'Agree' = both analyses put the beat there, so every move is a mistake.");
        foreach (var (lo, hi) in new[] { (0, 115), (115, 155), (155, 400) })
        {
            var band = results.Where(r => r.Bpm >= lo && r.Bpm < hi).ToList();
            string Count(string group, Func<(HalfBeatOutcome Outcome, bool OnRekordbox), string> key, bool with) => string.Join(", ", band.Where(r => r.Group == group)
                .GroupBy(r => key(with ? r.With : r.Without)).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} {g.Count()}"));
            Console.WriteLine($"  {lo}-{hi} BPM");
            Console.WriteLine($"    half a beat apart, Rekordbox known:   {Count("half", r => r.Outcome.ToString(), true)}");
            Console.WriteLine($"    half a beat apart, Rekordbox unknown: {Count("half", r => r.Outcome.ToString(), false)}");
            Console.WriteLine($"    agree, Rekordbox unknown:             {Count("agree", r => r.Outcome.ToString(), false)}");
        }
        Console.WriteLine($"  moves that did not land where they should: {results.Count(r => r.Group == "half" && r.With.Outcome == HalfBeatOutcome.TookRekordbox && !r.With.OnRekordbox) + results.Count(r => r.Group == "half" && r.Without.Outcome == HalfBeatOutcome.Moved && !r.Without.OnRekordbox)}");
        return 0;
    }

    /// <summary>The corrector on a copy of the stored grid, and whether the result is on Rekordbox's beats.</summary>
    private static (HalfBeatOutcome, bool) Decide(Item item, IReadOnlyList<RekordboxBeat>? rekordbox, float[] mono)
    {
        var f = new AudioFeaturesEntity { Bpm = item.OrbitBpm, BeatGridJson = item.Grid, TrackDuration = item.Duration, GridSource = GridWriteRules.SourceAnalysis };
        var outcome = HalfBeatGridCorrector.Correct(f, rekordbox, mono, Rate);
        return (outcome, Math.Abs(BeatGridFitter.MedianOffsetBeats(BeatGridFitter.ParseTicks(f.BeatGridJson), item.Beats)) < 0.15);
    }

    private sealed record Item(string Path, double[] Beats, double Bpm, string Source, float Confidence, string Grid, float OrbitBpm, double Duration, IReadOnlyList<RekordboxBeat> Rekordbox);

    private static uint StableHash(string s) { uint h = 2166136261; foreach (char c in s) h = (h ^ c) * 16777619; return h; }

    private static float[]? Decode(string path)
    {
        try
        {
            var start = new ProcessStartInfo("ffmpeg") { RedirectStandardOutput = true, UseShellExecute = false };
            foreach (var a in new[] { "-v", "quiet", "-nostdin", "-i", path, "-vn", "-ac", "1", "-ar", Rate.ToString(CultureInfo.InvariantCulture), "-f", "f32le", "-" }) start.ArgumentList.Add(a);
            using var p = Process.Start(start)!;
            using var ms = new MemoryStream();
            p.StandardOutput.BaseStream.CopyTo(ms);
            p.WaitForExit();
            var mono = new float[ms.Length / 4];
            Buffer.BlockCopy(ms.GetBuffer(), 0, mono, 0, mono.Length * 4);
            return mono;
        }
        catch (Exception ex) { Console.Error.WriteLine($"  cannot decode {Path.GetFileName(path)}: {ex.Message}"); return null; }
    }
}
