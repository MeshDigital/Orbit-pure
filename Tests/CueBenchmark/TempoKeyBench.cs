// BPM, key and beats benchmark for #698 (Essentia 3/5): runs ORBIT's two tempo/key back ends on the
// same audio and scores them against Rekordbox's own beat grids from its local analysis cache.
//
//   Essentia    the bundled essentia_streaming_extractor_music (today's default, AGPL-3.0)
//   InProcess   ORBIT's InProcessTempoKeyEngine (NWaves FFT, no external program)
//   KeyCNN      MusicalKeyCNN (key only; Services/AudioAnalysis/MusicalKeyCnn.cs, MIT model)
//
// Key references: the file's own key tag, and (with --tempo-key-rekordbox-keys) Rekordbox's key from
// `RekordboxBridge keys --db <copy of master.db>`. Neither is checked by ear, so both are opinions;
// the report shows exact matches, the MIREX weighted score and same-or-neighbour on the Camelot wheel.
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
        /// <summary>Rekordbox's key for the file as Camelot, "" if none or not loaded.</summary>
        public string RekordboxKey { get; set; } = "";
        public EngineResult? Essentia { get; set; }
        public EngineResult? InProcess { get; set; }
        /// <summary>Key only: <see cref="EngineResult.Bpm"/> stays 0.</summary>
        public EngineResult? KeyCnn { get; set; }
    }

    public static async Task<int> RunAsync(string dbPath, string cachePath, int limit, string? csvPath, int parallel, bool rerunInProcess = false, bool cachedEssentiaOnly = false, string? rekordboxKeysPath = null)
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

        var rekordboxKeys = rekordboxKeysPath is null ? new Dictionary<string, string>() : LoadRekordboxKeys(rekordboxKeysPath);
        if (rekordboxKeysPath is not null) Console.WriteLine($"Rekordbox keys: {rekordboxKeys.Count}");

        using var keyCnn = new MusicalKeyCnn(NullLogger<MusicalKeyCnn>.Instance);
        Console.WriteLine(keyCnn.IsAvailable ? "MusicalKeyCNN: found" : $"MusicalKeyCNN: NOT found at {MusicalKeyCnn.DefaultModelPath}");

        var ingestion = new AudioIngestionPipeline(NullLogger<AudioIngestionPipeline>.Instance);
        int finished = 0;
        var saveLock = new object();
        await Parallel.ForEachAsync(candidates, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, parallel) }, async (g, ct) =>
        {
            done.TryGetValue(g.Key, out var cached);
            if (cached is not null && cached.TagKey.Length == 0) cached.TagKey = ReadTagKey(pathByName[g.Key]);
            if (cached is not null) cached.RekordboxKey = rekordboxKeys.GetValueOrDefault(g.Key, "");
            bool haveEssentia = cached?.Essentia is not null || !essentia.IsAvailable;
            bool haveKeyCnn = cached?.KeyCnn is not null || !keyCnn.IsAvailable;
            if (cached is not null && haveEssentia && cached.InProcess is not null && haveKeyCnn && !rerunInProcess)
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
                RekordboxKey = rekordboxKeys.GetValueOrDefault(g.Key, ""),
            };

            string? wav = null;
            try
            {
                wav = await ingestion.DecodeToTempWavAsync(new TrackAudioSource(pathByName[g.Key]), ct);
                var (pcm, sr, ch) = AudioIngestionPipeline.ReadPcmFloat(wav);
                var mono = ToMono(pcm, ch);
                row.DurationSeconds = (double)mono.Length / sr;

                var sw = Stopwatch.StartNew();
                if (cached?.InProcess is not null && !rerunInProcess)
                    row.InProcess = cached.InProcess;
                else
                {
                    var inProc = new InProcessTempoKeyEngine().Analyze(mono, sr, row.DurationSeconds);
                    row.InProcess = Finish(inProc, mono, sr, row.DurationSeconds, sw);
                }

                if (keyCnn.IsAvailable && sr == MusicalKeyCqt.SampleRate)
                {
                    sw.Restart();
                    var key = keyCnn.Detect(mono);
                    row.KeyCnn = new EngineResult { Camelot = key?.Key.Camelot ?? "", Failed = key is null, Seconds = sw.Elapsed.TotalSeconds };
                }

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
                Console.WriteLine($"  [{n}] {g.Key}: RB {row.RekordboxBpm:F2} {row.RekordboxKey} | InProcess {row.InProcess?.Bpm:F2} {row.InProcess?.Camelot} ({row.InProcess?.Seconds:F1}s) | Essentia {row.Essentia?.Bpm:F2} {row.Essentia?.Camelot} ({row.Essentia?.Seconds:F1}s) | KeyCNN {row.KeyCnn?.Camelot} ({row.KeyCnn?.Seconds:F1}s)");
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

        ReportKeys(rows);

        var bothBpm = rows.Where(r => r.Essentia is { Failed: false, Bpm: > 0 } && r.InProcess is { Bpm: > 0 }).ToList();
        if (bothBpm.Count > 0)
        {
            int essOnly = bothBpm.Count(r => Acc1(r.Essentia!.Bpm, r.RekordboxBpm) && !Acc1(r.InProcess!.Bpm, r.RekordboxBpm));
            int inOnly = bothBpm.Count(r => !Acc1(r.Essentia!.Bpm, r.RekordboxBpm) && Acc1(r.InProcess!.Bpm, r.RekordboxBpm));
            Console.WriteLine($"BPM (Acc1) right in only one engine: Essentia only {essOnly}, InProcess only {inOnly}.");
        }
    }

    static readonly (string Name, Func<TrackRow, EngineResult?> Pick)[] KeyEngines =
    [
        ("Essentia", r => r.Essentia),
        ("InProcess", r => r.InProcess),
        ("KeyCNN", r => r.KeyCnn),
    ];

    /// <summary>
    /// Key against each reference, on the tracks where every engine has a key (so the engines are
    /// compared on the same tracks). No reference is checked by ear: a tag is often Beatport's or
    /// Mixed In Key's, and Rekordbox's key is its own analysis (or a tag it took over).
    /// </summary>
    static void ReportKeys(List<TrackRow> rows)
    {
        Console.WriteLine("\nKey: exact = same key; MIREX = 1 exact, 0.5 fifth, 0.3 relative, 0.2 parallel; near = same or a neighbour on the Camelot wheel.");
        var engines = KeyEngines.Where(e => rows.Any(r => HasKey(e.Pick(r)))).ToList();
        foreach (var (refName, reference) in new (string, Func<TrackRow, string>)[] { ("Rekordbox key", r => r.RekordboxKey), ("file key tag", r => r.TagKey) })
        {
            var common = rows.Where(r => reference(r).Length > 0 && engines.All(e => HasKey(e.Pick(r)))).ToList();
            if (common.Count == 0) continue;
            Console.WriteLine($"\n  vs the {refName}, {common.Count} tracks");
            Console.WriteLine($"  {"Engine",-10} {"exact",6} {"MIREX",6} {"near",6} {"fifth",6} {"rel",6} {"par",6} {"other",6}");
            foreach (var (name, pick) in engines)
            {
                var kinds = common.Select(r => Relation(pick(r)!.Camelot, reference(r))).ToList();
                double Pct(string kind) => 100.0 * kinds.Count(k => k == kind) / kinds.Count;
                double mirex = kinds.Average(k => k switch { "exact" => 1.0, "fifth" => 0.5, "relative" => 0.3, "parallel" => 0.2, _ => 0.0 });
                double near = 100.0 * common.Count(r => CamelotCompatible(pick(r)!.Camelot, reference(r))) / common.Count;
                Console.WriteLine($"  {name,-10} {Pct("exact"),5:F0}% {100 * mirex,5:F1} {near,5:F0}% {Pct("fifth"),5:F0}% {Pct("relative"),5:F0}% {Pct("parallel"),5:F0}% {Pct("other"),5:F0}%");
            }
        }

        var all = rows.Where(r => engines.All(e => HasKey(e.Pick(r)))).ToList();
        for (int i = 0; i < engines.Count; i++)
            for (int j = i + 1; j < engines.Count; j++)
            {
                var (a, pa) = engines[i];
                var (b, pb) = engines[j];
                Console.WriteLine($"{a} vs {b} on {all.Count} tracks: same {100.0 * all.Count(r => pa(r)!.Camelot == pb(r)!.Camelot) / Math.Max(1, all.Count):F0}%.");
            }
        foreach (var (name, pick) in engines)
        {
            var top = rows.Where(r => HasKey(pick(r))).GroupBy(r => pick(r)!.Camelot).OrderByDescending(g => g.Count()).Take(3).Select(g => $"{g.Key} ×{g.Count()}");
            Console.WriteLine($"Most common {name} keys: {string.Join(", ", top)}; median {Median(rows.Where(r => HasKey(pick(r))).Select(r => pick(r)!.Seconds)):F2} s/track");
        }
    }

    static bool HasKey(EngineResult? e) => e is { Failed: false, Camelot.Length: > 0 };

    /// <summary>MIREX key relation of an estimate to a reference: exact, fifth (either way, same mode),
    /// relative (same Camelot number), parallel (same tonic, other mode) or other.</summary>
    static string Relation(string estimate, string reference)
    {
        if (estimate == reference) return "exact";
        if (!TryCamelot(estimate, out int ne, out char le) || !TryCamelot(reference, out int nr, out char lr)) return "other";
        int d = Math.Abs(ne - nr);
        if (le == lr && (d == 1 || d == 11)) return "fifth";
        if (ne == nr) return "relative";
        // Parallel (C major 8B / C minor 5A): the minor is 3 steps anticlockwise of the major.
        int majorNumber = le == 'B' ? ne : nr, minorNumber = le == 'A' ? ne : nr;
        if ((majorNumber - minorNumber + 12) % 12 == 3) return "parallel";
        return "other";
    }

    static Dictionary<string, string> LoadRekordboxKeys(string path)
    {
        var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            string? file = item.GetProperty("path").GetString();
            string? camelot = SLSKDONET.Services.Export.KeyNotation.ToCamelot(item.GetProperty("key").GetString());
            if (file is not null && camelot is not null) byName.TryAdd(Path.GetFileName(file.Replace('\\', '/')), camelot);
        }
        return byName;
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
        w.WriteLine("file,rekordbox_bpm,essentia_bpm,inprocess_bpm,tag_key,rekordbox_key,essentia_key,inprocess_key,keycnn_key,essentia_s,inprocess_s,keycnn_s");
        foreach (var r in rows.OrderBy(r => r.FileName))
            w.WriteLine(string.Join(",",
                "\"" + r.FileName.Replace("\"", "\"\"") + "\"",
                r.RekordboxBpm.ToString("F3"), r.Essentia?.Bpm.ToString("F3") ?? "", r.InProcess?.Bpm.ToString("F3") ?? "",
                r.TagKey, r.RekordboxKey, r.Essentia?.Camelot ?? "", r.InProcess?.Camelot ?? "", r.KeyCnn?.Camelot ?? "",
                r.Essentia?.Seconds.ToString("F2") ?? "", r.InProcess?.Seconds.ToString("F2") ?? "", r.KeyCnn?.Seconds.ToString("F2") ?? ""));
        Console.WriteLine($"Per-track CSV: {path}");
    }
}
