// BPM, key and beats benchmark for #698 (Essentia 3/5): runs ORBIT's two tempo/key back ends on the
// same audio and scores them against Rekordbox's own beat grids from its local analysis cache.
//
//   Essentia    the bundled essentia_streaming_extractor_music (today's default, AGPL-3.0)
//   InProcess   ORBIT's InProcessTempoKeyEngine (NWaves FFT, no external program)
//
// Both outputs go through the same steps as AudioAnalysisService: BpmDetectionService,
// KeyDetectionService, BeatgridDetectionService, the strongest-of-the-first-4-beats downbeat pick
// and BeatGridFitter. Genre-based octave correction and the "use Rekordbox's grid" step are left
// out on purpose: the first needs the genre models, the second would score Rekordbox against itself.
//
// Read-only: audio is decoded to a temp WAV that is deleted afterwards, the library copy is opened
// read-only, and nothing is written but the cache/CSV files named on the command line.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Data.Essentia;
using SLSKDONET.Engine.Analysis;
using SLSKDONET.Services.AudioAnalysis;
using SLSKDONET.Services.Rekordbox;

static class TempoKeyBench
{
    /// <summary>Standard beat-tracking tolerance (MIREX F-measure window).</summary>
    const double BeatToleranceSeconds = 0.070;

    public sealed class EngineResult
    {
        public double Bpm { get; set; }
        public string Camelot { get; set; } = "";
        public double DownbeatSeconds { get; set; }
        public double Seconds { get; set; }
        public bool Failed { get; set; }
    }

    public sealed class TrackRow
    {
        public string FileName { get; set; } = "";
        public double DurationSeconds { get; set; }
        public double RekordboxBpm { get; set; }
        public double[] RekordboxBeats { get; set; } = [];
        public double[] RekordboxDownbeats { get; set; } = [];
        /// <summary>The file's own key tag as Camelot (often Beatport's or Mixed In Key's), "" if none.</summary>
        public string TagKey { get; set; } = "";
        public EngineResult? Essentia { get; set; }
        public EngineResult? InProcess { get; set; }
    }

    public static async Task<int> RunAsync(string dbPath, string cachePath, int limit, string? csvPath, int parallel, bool rerunInProcess = false, bool cachedEssentiaOnly = false)
    {
        var cache = File.Exists(cachePath)
            ? JsonSerializer.Deserialize<List<TrackRow>>(File.ReadAllText(cachePath)) ?? new()
            : new();
        var done = new ConcurrentDictionary<string, TrackRow>(cache.ToDictionary(r => r.FileName, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);

        var essentia = new EssentiaRunner(NullLogger<EssentiaRunner>.Instance);
        Console.WriteLine(essentia.IsAvailable
            ? "Essentia: found"
            : "Essentia: NOT found (only the in-process engine will be scored)");

        // Filename → library file that still exists on disk.
        var cs = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly }.ToString();
        var pathByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using (var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(cs).Options))
            foreach (var p in db.LibraryEntries.AsNoTracking().Select(e => e.FilePath).Where(p => p != null).ToList())
                pathByName.TryAdd(Path.GetFileName(p!.Replace('\\', '/')), p!);

        var grids = ReferenceScanner.ScanRekordboxGrids();
        // A fixed, spread-out sample: order by a hash of the filename, not alphabetically by artist.
        var matched = grids
            .Where(g => g.Value.Count >= 64 && pathByName.TryGetValue(g.Key, out var p) && File.Exists(p))
            .OrderBy(g => StableHash(g.Key))
            .ToList();
        var candidates = matched.Take(limit).ToList();
        Console.WriteLine($"Rekordbox grids: {grids.Count}; with an audio file in the library copy: {matched.Count}; scoring {candidates.Count}; cached: {done.Count}");

        var ingestion = new AudioIngestionPipeline(NullLogger<AudioIngestionPipeline>.Instance);
        int finished = 0;
        var saveLock = new object();
        await Parallel.ForEachAsync(candidates, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, parallel) }, async (g, ct) =>
        {
            done.TryGetValue(g.Key, out var cached);
            if (cached is not null && cached.TagKey.Length == 0) cached.TagKey = ReadTagKey(pathByName[g.Key]);
            bool haveEssentia = cached?.Essentia is not null || !essentia.IsAvailable;
            if (cached is not null && haveEssentia && cached.InProcess is not null && !rerunInProcess)
                return;
            if (cachedEssentiaOnly && cached?.Essentia is null)
                return; // quick in-process iteration: only tracks Essentia has already scored

            var row = new TrackRow
            {
                FileName = g.Key,
                RekordboxBpm = Median(g.Value.Select(b => b.Bpm)),
                RekordboxBeats = g.Value.Select(b => b.TimeSeconds).ToArray(),
                RekordboxDownbeats = g.Value.Where(b => b.BeatInBar == 1).Select(b => b.TimeSeconds).ToArray(),
                TagKey = ReadTagKey(pathByName[g.Key]),
            };

            string? wav = null;
            try
            {
                wav = await ingestion.DecodeToTempWavAsync(new TrackAudioSource(pathByName[g.Key]), ct);
                var (pcm, sr, ch) = AudioIngestionPipeline.ReadPcmFloat(wav);
                var mono = ToMono(pcm, ch);
                row.DurationSeconds = (double)mono.Length / sr;

                var sw = Stopwatch.StartNew();
                var inProc = new InProcessTempoKeyEngine().Analyze(mono, sr, row.DurationSeconds);
                row.InProcess = Finish(inProc, mono, sr, row.DurationSeconds, sw);

                if (cached?.Essentia is not null)
                    row.Essentia = cached.Essentia; // slow (~30 s/track): reuse it when only the in-process engine is re-run
                else if (essentia.IsAvailable && !cachedEssentiaOnly)
                {
                    sw.Restart();
                    var ess = await essentia.RunAsync(wav, ct);
                    row.Essentia = ess is null
                        ? new EngineResult { Failed = true, Seconds = sw.Elapsed.TotalSeconds }
                        : Finish(ess, mono, sr, row.DurationSeconds, sw);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.Error.WriteLine($"  skipped {g.Key}: {ex.Message}");
                return;
            }
            finally
            {
                if (wav is not null) try { File.Delete(wav); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }

            done[g.Key] = row;
            int n = Interlocked.Increment(ref finished);
            lock (saveLock)
            {
                if (n % 5 == 0) Save(cachePath, done.Values);
                Console.WriteLine($"  [{n}] {g.Key}: RB {row.RekordboxBpm:F2} | InProcess {row.InProcess?.Bpm:F2} {row.InProcess?.Camelot} ({row.InProcess?.Seconds:F1}s) | Essentia {row.Essentia?.Bpm:F2} {row.Essentia?.Camelot} ({row.Essentia?.Seconds:F1}s)");
            }
        });
        Save(cachePath, done.Values);

        var rows = done.Values.Where(r => candidates.Any(c => string.Equals(c.Key, r.FileName, StringComparison.OrdinalIgnoreCase))).ToList();
        Report(rows);
        if (csvPath is not null) WriteCsv(rows, csvPath);
        return 0;
    }

    /// <summary>The same post-processing AudioAnalysisService applies to either back end's output.</summary>
    static EngineResult Finish(EssentiaOutput output, float[] mono, int sr, double duration, Stopwatch sw)
    {
        var f = new AudioFeaturesEntity { TrackUniqueHash = "bench", TrackDuration = duration };
        new BpmDetectionService().Detect(output, f);
        new KeyDetectionService().Detect(output, f);
        new BeatgridDetectionService().Detect(output, f);
        var beats = BeatGridFitter.ParseTicks(f.BeatGridJson);
        if (beats.Length >= 2)
        {
            int strongest = SubBassDropoutEngine.FindStrongestBeatIndex(mono, sr, beats, candidateCount: 4);
            if (strongest > 0) f.DownbeatOffsetSeconds = beats[strongest];
        }
        BeatGridFitter.ApplyTo(f, beats);
        return new EngineResult
        {
            Bpm = f.Bpm,
            Camelot = f.CamelotKey,
            DownbeatSeconds = f.DownbeatOffsetSeconds,
            Seconds = sw.Elapsed.TotalSeconds,
        };
    }

    // ── report ───────────────────────────────────────────────────────────────

    static void Report(List<TrackRow> rows)
    {
        Console.WriteLine($"\n══ BPM, beats and key: {rows.Count} tracks, reference = Rekordbox's beat grid ══");
        Console.WriteLine("BPM exact = within 0.05 BPM; close = within 0.5; Acc1 = within 4 %; Acc2 = Acc1 or a ×2 / ×½ / ×3 / ×⅓ octave error.");
        Console.WriteLine("Beats = Rekordbox beats within ±70 ms of the engine's grid (F-measure window); early/late = first/last 60 s (drift).");
        Console.WriteLine("Downbeats = Rekordbox bar starts within ±70 ms of the engine's bar lines.\n");
        Console.WriteLine("offset = median of (Rekordbox beat − nearest engine beat), on tracks with the right BPM (Acc1); + means the engine is early.\n");
        Console.WriteLine($"{"Engine",-10} {"n",4} {"exact",6} {"close",6} {"Acc1",6} {"Acc2",6} {"beats",6} {"early",6} {"late",6} {"downb",6} {"offset",7} {"s/track",8}");
        foreach (var (name, pick) in new (string, Func<TrackRow, EngineResult?>)[] { ("Essentia", r => r.Essentia), ("InProcess", r => r.InProcess) })
        {
            var scored = rows.Select(r => (Row: r, E: pick(r))).Where(x => x.E is { Failed: false, Bpm: > 0 }).ToList();
            int failed = rows.Count(r => pick(r) is { Failed: true } || pick(r) is { Bpm: <= 0 });
            if (scored.Count == 0) { Console.WriteLine($"{name,-10} no results"); continue; }
            double Pct(Func<(TrackRow Row, EngineResult? E), bool> ok) => 100.0 * scored.Count(ok) / scored.Count;
            var beat = scored.Select(x => BeatHits(x.Row, x.E!)).ToList();
            Console.WriteLine($"{name,-10} {scored.Count,4} {Pct(x => Math.Abs(x.E!.Bpm - x.Row.RekordboxBpm) <= 0.05),5:F0}% {Pct(x => Math.Abs(x.E!.Bpm - x.Row.RekordboxBpm) <= 0.5),5:F0}% " +
                $"{Pct(x => Acc1(x.E!.Bpm, x.Row.RekordboxBpm)),5:F0}% {Pct(x => Acc2(x.E!.Bpm, x.Row.RekordboxBpm)),5:F0}% " +
                $"{100 * beat.Average(b => b.All),5:F0}% {100 * beat.Average(b => b.Early),5:F0}% {100 * beat.Average(b => b.Late),5:F0}% {100 * beat.Average(b => b.Downbeats),5:F0}% " +
                $"{OffsetMs(scored.Where(x => Acc1(x.E!.Bpm, x.Row.RekordboxBpm)).Select(x => (x.Row, x.E!))),5:F0}ms " +
                $"{Median(scored.Select(x => x.E!.Seconds)),7:F2}s" + (failed > 0 ? $"  ({failed} failed/no BPM)" : ""));
        }

        // Key: no ear-checked reference yet (#698 asks for ~100); this only shows how often the two agree.
        var both = rows.Where(r => r.Essentia is { Failed: false, Camelot.Length: > 0 } && r.InProcess is { Camelot.Length: > 0 }).ToList();
        if (both.Count > 0)
        {
            int same = both.Count(r => r.Essentia!.Camelot == r.InProcess!.Camelot);
            int compatible = both.Count(r => CamelotCompatible(r.Essentia!.Camelot, r.InProcess!.Camelot));
            Console.WriteLine($"\nKey, Essentia vs InProcess on {both.Count} tracks: same {100.0 * same / both.Count:F0}%, same or a neighbour on the Camelot wheel {100.0 * compatible / both.Count:F0}%.");
            Console.WriteLine("Which of the two is right needs tracks with a key checked by ear.");
        }

        // The file's key tag is a third opinion, not the truth (MusicalKeyCNN's test put Mixed In Key at ~69 %).
        foreach (var (name, pick) in new (string, Func<TrackRow, EngineResult?>)[] { ("Essentia", r => r.Essentia), ("InProcess", r => r.InProcess) })
        {
            var tagged = rows.Where(r => r.TagKey.Length > 0 && pick(r) is { Failed: false, Camelot.Length: > 0 }).ToList();
            if (tagged.Count == 0) continue;
            Console.WriteLine($"Key, {name} vs the file's key tag on {tagged.Count} tracks: same {100.0 * tagged.Count(r => pick(r)!.Camelot == r.TagKey) / tagged.Count:F0}%, " +
                $"same or a neighbour {100.0 * tagged.Count(r => CamelotCompatible(pick(r)!.Camelot, r.TagKey)) / tagged.Count:F0}%.");
        }
        var keyCounts = rows.Where(r => r.InProcess is { Camelot.Length: > 0 }).GroupBy(r => r.InProcess!.Camelot).OrderByDescending(g => g.Count()).Take(3)
            .Select(g => $"{g.Key} ×{g.Count()}");
        Console.WriteLine("Most common InProcess keys: " + string.Join(", ", keyCounts));

        var bothBpm = rows.Where(r => r.Essentia is { Failed: false, Bpm: > 0 } && r.InProcess is { Bpm: > 0 }).ToList();
        if (bothBpm.Count > 0)
        {
            int essOnly = bothBpm.Count(r => Acc1(r.Essentia!.Bpm, r.RekordboxBpm) && !Acc1(r.InProcess!.Bpm, r.RekordboxBpm));
            int inOnly = bothBpm.Count(r => !Acc1(r.Essentia!.Bpm, r.RekordboxBpm) && Acc1(r.InProcess!.Bpm, r.RekordboxBpm));
            Console.WriteLine($"BPM (Acc1) right in only one engine: Essentia only {essOnly}, InProcess only {inOnly}.");
        }
    }

    static (double All, double Early, double Late, double Downbeats) BeatHits(TrackRow r, EngineResult e)
    {
        double period = 60.0 / e.Bpm;
        bool Hit(double t, double step)
        {
            double phase = (t - e.DownbeatSeconds) / step;
            return Math.Abs(phase - Math.Round(phase)) * step <= BeatToleranceSeconds;
        }
        double Rate(IEnumerable<double> ts, double step)
        {
            var list = ts.ToList();
            return list.Count == 0 ? 0 : (double)list.Count(t => Hit(t, step)) / list.Count;
        }
        double end = r.RekordboxBeats.Length > 0 ? r.RekordboxBeats[^1] : 0;
        return (
            Rate(r.RekordboxBeats, period),
            Rate(r.RekordboxBeats.Where(t => t <= 60), period),
            Rate(r.RekordboxBeats.Where(t => t >= end - 60), period),
            Rate(r.RekordboxDownbeats, 4 * period));
    }

    /// <summary>Median signed offset in ms of Rekordbox beats from the nearest engine beat, over all given tracks.</summary>
    static double OffsetMs(IEnumerable<(TrackRow Row, EngineResult E)> tracks)
    {
        var offsets = new List<double>();
        foreach (var (r, e) in tracks)
        {
            double period = 60.0 / e.Bpm;
            foreach (var t in r.RekordboxBeats)
            {
                double phase = (t - e.DownbeatSeconds) / period;
                offsets.Add((phase - Math.Round(phase)) * period * 1000);
            }
        }
        return Median(offsets);
    }

    static bool Acc1(double bpm, double reference) => Math.Abs(bpm - reference) <= 0.04 * reference;

    static bool Acc2(double bpm, double reference) =>
        new[] { 1.0, 2.0, 0.5, 3.0, 1.0 / 3.0 }.Any(m => Acc1(bpm, reference * m));

    static bool CamelotCompatible(string a, string b)
    {
        if (a == b) return true;
        if (!TryCamelot(a, out int na, out char la) || !TryCamelot(b, out int nb, out char lb)) return false;
        if (na == nb) return true; // relative major/minor
        int d = Math.Abs(na - nb);
        return la == lb && (d == 1 || d == 11);
    }

    static bool TryCamelot(string s, out int number, out char letter)
    {
        number = 0; letter = ' ';
        if (s.Length < 2) return false;
        letter = char.ToUpperInvariant(s[^1]);
        return int.TryParse(s[..^1], out number) && number is >= 1 and <= 12 && letter is 'A' or 'B';
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    static string ReadTagKey(string path)
    {
        try
        {
            using var file = TagLib.File.Create(path);
            return SLSKDONET.Services.Export.KeyNotation.ToCamelot(file.Tag.InitialKey) ?? "";
        }
        catch (Exception ex) when (ex is TagLib.CorruptFileException or TagLib.UnsupportedFormatException or IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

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

    static double Median(IEnumerable<double> xs)
    {
        var s = xs.OrderBy(x => x).ToList();
        return s.Count == 0 ? 0 : s[s.Count / 2];
    }

    static uint StableHash(string s)
    {
        uint h = 2166136261;
        foreach (char c in s.ToLowerInvariant()) { h ^= c; h *= 16777619; }
        return h;
    }

    static void Save(string path, IEnumerable<TrackRow> rows) =>
        File.WriteAllText(path, JsonSerializer.Serialize(rows.OrderBy(r => r.FileName).ToList()));

    static void WriteCsv(List<TrackRow> rows, string path)
    {
        using var w = new StreamWriter(path);
        w.WriteLine("file,rekordbox_bpm,essentia_bpm,inprocess_bpm,tag_key,essentia_key,inprocess_key,essentia_s,inprocess_s");
        foreach (var r in rows.OrderBy(r => r.FileName))
            w.WriteLine(string.Join(",",
                "\"" + r.FileName.Replace("\"", "\"\"") + "\"",
                r.RekordboxBpm.ToString("F3"), r.Essentia?.Bpm.ToString("F3") ?? "", r.InProcess?.Bpm.ToString("F3") ?? "",
                r.TagKey, r.Essentia?.Camelot ?? "", r.InProcess?.Camelot ?? "",
                r.Essentia?.Seconds.ToString("F2") ?? "", r.InProcess?.Seconds.ToString("F2") ?? ""));
        Console.WriteLine($"Per-track CSV: {path}");
    }
}
