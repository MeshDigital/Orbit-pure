// Section energy benchmark for #697: are section energies on the fixed scale (EnergyScorer's
// per-second curve) right, against Rekordbox's own phrase analysis (PSSI labels: Intro, Build,
// Drop, Breakdown, Outro), which ORBIT's energy never fed?
//
// Both methods score the very same Rekordbox sections: the old one (EnergyAnalysisService, the
// track's per-second RMS scaled to its own quietest and loudest second) and the new one
// (EnergyScorer.SectionScore on the fixed-scale curve). Read-only, like --energy: audio goes to a
// temp WAV that is deleted, and the library copy is opened read-only.

using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services.AudioAnalysis;

static class EnergySectionBench
{
    sealed record Section(string Label, double Start, double End);
    sealed record Scored(string Group, int Track, List<(string Label, int Old, int New)> Sections);

    public static async Task<int> RunAsync(string dbPath, int count, int parallel)
    {
        var cs = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly }.ToString();
        List<(string Hash, string Path, string Group, List<Section> Sections)> tracks;
        using (var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(cs).Options))
        {
            var pssi = db.AudioFeatures.AsNoTracking()
                .Where(f => f.PhraseSegmentsSource == "RekordboxPSSI")
                .Select(f => new { f.TrackUniqueHash, f.PhraseSegmentsJson })
                .ToList()
                .GroupBy(f => f.TrackUniqueHash).ToDictionary(g => g.Key, g => g.First().PhraseSegmentsJson);
            tracks = db.LibraryEntries.AsNoTracking()
                .Select(e => new { e.UniqueHash, e.FilePath, e.PrimaryGenre, e.Genres })
                .ToList()
                .Where(e => pssi.ContainsKey(e.UniqueHash) && !string.IsNullOrWhiteSpace(e.FilePath) && File.Exists(e.FilePath))
                .Select(e => (e.UniqueHash, e.FilePath!, EnergyBench.GroupOf((e.PrimaryGenre ?? e.Genres ?? "").Split(',')[0].Trim()),
                    Parse(pssi[e.UniqueHash])))
                .Where(t => t.Item4.Any(s => s.Label == "Drop") && t.Item4.Any(s => s.Label == "Breakdown"))
                .DistinctBy(t => t.UniqueHash)
                .OrderBy(t => t.UniqueHash, StringComparer.Ordinal)
                .Take(count)
                .ToList();
        }
        Console.WriteLine($"Tracks with Rekordbox phrases incl. a Drop and a Breakdown: measuring {tracks.Count}");

        var ingestion = new AudioIngestionPipeline(NullLogger<AudioIngestionPipeline>.Instance);
        var energyService = new EnergyAnalysisService(NullLogger<EnergyAnalysisService>.Instance);
        var results = new ConcurrentBag<Scored>();
        int done = 0;
        await Parallel.ForEachAsync(tracks, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, parallel) }, async (t, ct) =>
        {
            string? wav = null;
            try
            {
                wav = await ingestion.DecodeToTempWavAsync(new TrackAudioSource(t.Path), ct);
                var (pcm, sr, ch) = AudioIngestionPipeline.ReadPcmFloat(wav);
                if (EnergyScorer.Score(pcm, ch, sr) is not { } score) return;

                // The old method, exactly as analysis + AnalyzeTrackStructureJob ran it.
                var rms = energyService.ComputeRawEnergyCurveFromPcm(pcm, sr, ch);
                var phrases = t.Sections.Select((s, i) => new TrackPhraseEntity
                {
                    OrderIndex = i, StartTimeSeconds = (float)s.Start, EndTimeSeconds = (float)s.End, Label = s.Label,
                }).ToList();
                var old = energyService.BuildEnergyProfile(rms, 1.0, phrases).Segments.OrderBy(s => s.OrderIndex).ToList();

                var sections = new List<(string, int, int)>();
                for (int i = 0; i < t.Sections.Count && i < old.Count; i++)
                {
                    if (EnergyScorer.SectionScore(score.LevelCurve, t.Sections[i].Start, t.Sections[i].End) is int fixedScore)
                        sections.Add((t.Sections[i].Label, old[i].EnergyScore, fixedScore));
                }
                results.Add(new Scored(t.Group, score.Score, sections));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.Error.WriteLine($"  skipped {Path.GetFileName(t.Path)}: {ex.Message}");
            }
            finally
            {
                if (wav is not null) try { File.Delete(wav); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            if (Interlocked.Increment(ref done) % 25 == 0) Console.WriteLine($"  measured {done}");
        });

        Report(results.ToList());
        return 0;
    }

    static List<Section> Parse(string? json)
    {
        try
        {
            return (JsonSerializer.Deserialize<List<PhraseSegment>>(json ?? "[]") ?? new())
                .Where(s => s.Duration > 0)
                .Select(s => new Section(s.Label, s.Start, s.Start + s.Duration))
                .ToList();
        }
        catch (JsonException)
        {
            return new();
        }
    }

    static void Report(List<Scored> rows)
    {
        Console.WriteLine($"\n══ Section energy: {rows.Count} tracks, {rows.Sum(r => r.Sections.Count)} Rekordbox sections ══");

        Console.WriteLine("\nMean section score by Rekordbox label     old (per-track scale)   new (fixed scale)");
        foreach (var label in new[] { "Intro", "Build", "Drop", "Breakdown", "Outro" })
        {
            var s = rows.SelectMany(r => r.Sections).Where(x => x.Label == label).ToList();
            if (s.Count == 0) continue;
            Console.WriteLine($"  {label,-10} ({s.Count,5})                    {s.Average(x => x.Old),5:0.0}                 {s.Average(x => x.New),5:0.0}");
        }

        // Within a track: does the drop score above the breakdown?
        (double Above, double Tie) DropOverBreak(Func<(string Label, int Old, int New), int> pick)
        {
            int above = 0, tie = 0, n = 0;
            foreach (var r in rows)
            {
                var drops = r.Sections.Where(x => x.Label == "Drop").Select(pick).ToList();
                var breaks = r.Sections.Where(x => x.Label == "Breakdown").Select(pick).ToList();
                if (drops.Count == 0 || breaks.Count == 0) continue;
                n++;
                double d = drops.Average(), b = breaks.Average();
                if (d > b + 0.25) above++; else if (Math.Abs(d - b) <= 0.25) tie++;
            }
            return n == 0 ? (0, 0) : (100.0 * above / n, 100.0 * tie / n);
        }
        var oldDb = DropOverBreak(x => x.Old);
        var newDb = DropOverBreak(x => x.New);
        Console.WriteLine($"\nDrop above breakdown, same track    old {oldDb.Above:0}% (tie {oldDb.Tie:0}%)    new {newDb.Above:0}% (tie {newDb.Tie:0}%)");

        // Across tracks: is a drop of an intense-genre track above a drop of a calm one?
        double DropAuc(Func<(string Label, int Old, int New), int> pick)
        {
            var calm = rows.Where(r => r.Group == "calm").SelectMany(r => r.Sections.Where(x => x.Label == "Drop").Select(pick)).ToList();
            var intense = rows.Where(r => r.Group == "intense").SelectMany(r => r.Sections.Where(x => x.Label == "Drop").Select(pick)).ToList();
            if (calm.Count == 0 || intense.Count == 0) return double.NaN;
            double wins = 0;
            foreach (var i in intense) foreach (var c in calm) wins += i > c ? 1 : i == c ? 0.5 : 0;
            return wins / ((double)intense.Count * calm.Count);
        }
        Console.WriteLine($"Drops, intense genre above calm (AUC)  old {DropAuc(x => x.Old):0.00}    new {DropAuc(x => x.New):0.00}   " +
            $"(calm {rows.Count(r => r.Group == "calm")}, intense {rows.Count(r => r.Group == "intense")} tracks)");

        // The track score is the loud body; the drops should sit near it.
        var gap = rows.Where(r => r.Sections.Any(x => x.Label == "Drop"))
            .Select(r => Math.Abs(r.Sections.Where(x => x.Label == "Drop").Average(x => x.New) - r.Track)).ToList();
        Console.WriteLine($"Track score vs its drops (new): mean gap {gap.Average():0.00}, within 1 point {100.0 * gap.Count(g => g <= 1) / gap.Count:0}%");
        Console.WriteLine($"Section scores used, old: {string.Join(",", Histogram(rows, x => x.Old))}");
        Console.WriteLine($"Section scores used, new: {string.Join(",", Histogram(rows, x => x.New))}   (counts of 1…10)");
    }

    static int[] Histogram(List<Scored> rows, Func<(string Label, int Old, int New), int> pick)
    {
        var h = new int[10];
        foreach (var s in rows.SelectMany(r => r.Sections)) h[Math.Clamp(pick(s), 1, 10) - 1]++;
        return h;
    }
}
