// Energy score benchmark for #697: measures EnergyScorer's features on library tracks and checks
// the score against what can be checked without hand ratings — how far it spreads over 1–10, and
// whether calm genres score below intense ones — plus, once tracks have a hand-set energy
// (ManualEnergy), how close it gets to those.
//
// Read-only: audio is decoded to a temp WAV that is deleted afterwards, the library copy is opened
// read-only, and nothing is written but the cache file named on the command line. Features are
// cached, so changing EnergyScorer's anchors or weights only needs a re-run, not a re-decode.

using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Data;
using SLSKDONET.Services.AudioAnalysis;

static class EnergyBench
{
    static readonly string[] CalmWords = ["ambient", "downtempo", "chill", "folk", "jazz", "soul", "acoustic", "soundtrack", "reggae", "lounge", "classical"];
    static readonly string[] IntenseWords = ["drum", "dnb", "techno", "dubstep", "hardcore", "hardstyle", "trance", "neuro"];

    public sealed class Row
    {
        public string Hash { get; set; } = "";
        public string Genre { get; set; } = "";
        public string Group { get; set; } = ""; // calm / intense / other
        public int OldScore { get; set; }
        public int? Manual { get; set; }
        public EnergyFeatures? Features { get; set; }
    }

    public static async Task<int> RunAsync(string dbPath, string cachePath, int perGroup, int parallel)
    {
        var cache = File.Exists(cachePath)
            ? (JsonSerializer.Deserialize<List<Row>>(File.ReadAllText(cachePath)) ?? new()).ToDictionary(r => r.Hash)
            : new Dictionary<string, Row>();

        var cs = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly }.ToString();
        List<(string Hash, string Path, string Genre, int OldScore, int? Manual)> tracks;
        using (var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(cs).Options))
        {
            var oldScores = db.AudioFeatures.AsNoTracking().Select(f => new { f.TrackUniqueHash, f.EnergyScore }).ToList()
                .GroupBy(f => f.TrackUniqueHash).ToDictionary(g => g.Key, g => g.First().EnergyScore);
            tracks = db.LibraryEntries.AsNoTracking()
                .Select(e => new { e.UniqueHash, e.FilePath, e.PrimaryGenre, e.Genres, e.ManualEnergy })
                .ToList()
                .Where(e => !string.IsNullOrWhiteSpace(e.FilePath) && File.Exists(e.FilePath))
                .Select(e => (e.UniqueHash, e.FilePath!, (e.PrimaryGenre ?? e.Genres ?? "").Split(',')[0].Trim(),
                    oldScores.GetValueOrDefault(e.UniqueHash), e.ManualEnergy))
                .ToList();
        }

        string GroupOf(string genre)
        {
            var g = genre.ToLowerInvariant();
            if (CalmWords.Any(g.Contains)) return "calm";
            if (IntenseWords.Any(g.Contains)) return "intense";
            return "other";
        }

        // Every hand-rated track, then a fixed sample (ordered by hash) of each group.
        var picked = tracks.Where(t => t.Manual is not null)
            .Concat(tracks.GroupBy(t => GroupOf(t.Genre)).SelectMany(g => g.OrderBy(t => t.Hash, StringComparer.Ordinal).Take(perGroup)))
            .DistinctBy(t => t.Hash)
            .ToList();
        Console.WriteLine($"Library tracks with a file: {tracks.Count}; measuring {picked.Count} " +
            $"({picked.Count(t => t.Manual is not null)} with a hand-set energy); cached: {cache.Count}");

        var rows = new ConcurrentDictionary<string, Row>(cache);
        var ingestion = new AudioIngestionPipeline(NullLogger<AudioIngestionPipeline>.Instance);
        int done = 0;
        await Parallel.ForEachAsync(picked, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, parallel) }, async (t, ct) =>
        {
            var row = rows.GetOrAdd(t.Hash, _ => new Row { Hash = t.Hash });
            row.Genre = t.Genre;
            row.Group = GroupOf(t.Genre);
            row.OldScore = t.OldScore;
            row.Manual = t.Manual;
            if (row.Features is not null) return;

            string? wav = null;
            try
            {
                wav = await ingestion.DecodeToTempWavAsync(new TrackAudioSource(t.Path), ct);
                var (pcm, sr, ch) = AudioIngestionPipeline.ReadPcmFloat(wav);
                row.Features = EnergyScorer.Measure(pcm, ch, ToMono(pcm, ch), sr);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.Error.WriteLine($"  skipped {Path.GetFileName(t.Path)}: {ex.Message}");
            }
            finally
            {
                if (wav is not null) try { File.Delete(wav); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }

            int n = Interlocked.Increment(ref done);
            if (n % 20 == 0)
            {
                Console.WriteLine($"  measured {n}");
                lock (rows) File.WriteAllText(cachePath, JsonSerializer.Serialize(rows.Values.ToList()));
            }
        });
        File.WriteAllText(cachePath, JsonSerializer.Serialize(rows.Values.ToList()));

        var pickedHashes = picked.Select(t => t.Hash).ToHashSet();
        Report(rows.Values.Where(r => pickedHashes.Contains(r.Hash) && r.Features is not null).ToList());
        return 0;
    }

    static void Report(List<Row> rows)
    {
        var scored = rows.Select(r => (Row: r, New: EnergyScorer.Score(r.Features!))).ToList();
        Console.WriteLine($"\n══ Energy: {scored.Count} tracks (calm {scored.Count(x => x.Row.Group == "calm")}, intense {scored.Count(x => x.Row.Group == "intense")}, other {scored.Count(x => x.Row.Group == "other")}) ══");

        Console.WriteLine("\nFeature           P5        P50       P95      calm med  intense med  AUC (intense > calm)");
        foreach (var (name, get) in new (string, Func<EnergyFeatures, double>)[]
        {
            ("Loudness LUFS", f => f.IntegratedLufs), ("Bass share", f => f.BassShare), ("Bass hits / s", f => f.BassHitsPerSecond),
            ("Onsets / s", f => f.OnsetsPerSecond), ("Brightness Hz", f => f.BrightnessHz), ("Spectral change", f => f.SpectralChange),
        })
        {
            var all = scored.Select(x => get(x.Row.Features!)).ToList();
            var calm = scored.Where(x => x.Row.Group == "calm").Select(x => get(x.Row.Features!)).ToList();
            var intense = scored.Where(x => x.Row.Group == "intense").Select(x => get(x.Row.Features!)).ToList();
            Console.WriteLine($"{name,-16} {P(all, 0.05),9:G4} {P(all, 0.5),9:G4} {P(all, 0.95),9:G4} {P(calm, 0.5),9:G4} {P(intense, 0.5),12:G4}  {Auc(intense, calm),6:F2}");
        }

        Console.WriteLine("\nScore    1    2    3    4    5    6    7    8    9   10");
        string Hist(IEnumerable<int> xs) { var c = new int[11]; foreach (var x in xs) if (x is >= 1 and <= 10) c[x]++; return string.Join("", Enumerable.Range(1, 10).Select(i => $"{c[i],5}")); }
        Console.WriteLine("old  " + Hist(scored.Where(x => x.Row.OldScore > 0).Select(x => x.Row.OldScore)));
        Console.WriteLine("new  " + Hist(scored.Select(x => x.New.Score)));

        double AucOf(Func<(Row Row, EnergyScore New), double> s) => Auc(
            scored.Where(x => x.Row.Group == "intense").Select(s).ToList(),
            scored.Where(x => x.Row.Group == "calm").Select(s).ToList());
        var withOld = scored.Where(x => x.Row.OldScore > 0).ToList();
        Console.WriteLine($"\nCalm below intense (AUC, 0.5 = chance, 1 = always): old {Auc(withOld.Where(x => x.Row.Group == "intense").Select(x => (double)x.Row.OldScore).ToList(), withOld.Where(x => x.Row.Group == "calm").Select(x => (double)x.Row.OldScore).ToList()):F2}, new {AucOf(x => x.New.Energy):F2}");
        Console.WriteLine($"Mean score: calm old {Mean(withOld.Where(x => x.Row.Group == "calm").Select(x => (double)x.Row.OldScore)):F1} → new {Mean(scored.Where(x => x.Row.Group == "calm").Select(x => (double)x.New.Score)):F1}; " +
            $"intense old {Mean(withOld.Where(x => x.Row.Group == "intense").Select(x => (double)x.Row.OldScore)):F1} → new {Mean(scored.Where(x => x.Row.Group == "intense").Select(x => (double)x.New.Score)):F1}");

        Console.WriteLine("\nBy genre (≥ 5 tracks), mean new score:");
        foreach (var g in scored.GroupBy(x => x.Row.Genre.ToLowerInvariant()).Where(g => g.Count() >= 5).OrderBy(g => g.Average(x => x.New.Energy)))
            Console.WriteLine($"  {g.Key,-24} n={g.Count(),3}  new {g.Average(x => x.New.Score),4:F1}  old {Mean(g.Where(x => x.Row.OldScore > 0).Select(x => (double)x.Row.OldScore)),4:F1}");

        var rated = scored.Where(x => x.Row.Manual is not null).ToList();
        if (rated.Count >= 5)
        {
            double mae = rated.Average(x => Math.Abs(x.New.Score - x.Row.Manual!.Value));
            double maeOld = rated.Where(x => x.Row.OldScore > 0).DefaultIfEmpty().Average(x => x.Row is null ? 0 : Math.Abs(x.Row.OldScore - x.Row.Manual!.Value));
            Console.WriteLine($"\nHand-set energy on {rated.Count} tracks: mean error new {mae:F2}, old {maeOld:F2}; " +
                $"rank correlation new {Spearman(rated.Select(x => (double)x.New.Score).ToList(), rated.Select(x => (double)x.Row.Manual!.Value).ToList()):F2}");
        }
        else
        {
            Console.WriteLine($"\nHand-set energy: {rated.Count} tracks (need ≥ 5 to compare; rate them with Library → Set energy).");
        }
    }

    /// <summary>Probability that a random value from <paramref name="high"/> exceeds one from <paramref name="low"/> (ties count half).</summary>
    static double Auc(List<double> high, List<double> low)
    {
        if (high.Count == 0 || low.Count == 0) return double.NaN;
        double wins = 0;
        foreach (var h in high) foreach (var l in low) wins += h > l ? 1 : h == l ? 0.5 : 0;
        return wins / (high.Count * (double)low.Count);
    }

    static double Spearman(List<double> a, List<double> b)
    {
        double[] Rank(List<double> xs) { var r = new double[xs.Count]; var order = xs.Select((v, i) => (v, i)).OrderBy(p => p.v).ToList(); for (int i = 0; i < order.Count;) { int j = i; while (j + 1 < order.Count && order[j + 1].v == order[i].v) j++; for (int k = i; k <= j; k++) r[order[k].i] = (i + j) / 2.0; i = j + 1; } return r; }
        var ra = Rank(a); var rb = Rank(b);
        double ma = ra.Average(), mb = rb.Average(), cov = 0, va = 0, vb = 0;
        for (int i = 0; i < ra.Length; i++) { cov += (ra[i] - ma) * (rb[i] - mb); va += (ra[i] - ma) * (ra[i] - ma); vb += (rb[i] - mb) * (rb[i] - mb); }
        return va > 0 && vb > 0 ? cov / Math.Sqrt(va * vb) : 0;
    }

    static double P(List<double> xs, double p) { if (xs.Count == 0) return double.NaN; var s = xs.OrderBy(x => x).ToList(); return s[Math.Clamp((int)Math.Round((s.Count - 1) * p), 0, s.Count - 1)]; }
    static double Mean(IEnumerable<double> xs) { var l = xs.ToList(); return l.Count == 0 ? double.NaN : l.Average(); }

    static float[] ToMono(float[] interleaved, int channels)
    {
        if (channels <= 1) return interleaved;
        int frames = interleaved.Length / channels;
        var mono = new float[frames];
        for (int i = 0; i < frames; i++)
        {
            float sum = 0;
            for (int c = 0; c < channels; c++) sum += interleaved[i * channels + c];
            mono[i] = sum / channels;
        }
        return mono;
    }
}
