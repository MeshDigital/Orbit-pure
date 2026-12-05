using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using NAudio.Wave;
using SLSKDONET.Models.Stem;
using SLSKDONET.Services.Audio;
using SLSKDONET.Services.Audio.Separation;
using StemBenchmark;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

string? Opt(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
string Need(string name) => Opt(name) ?? throw new ArgumentException($"missing {name}");

try
{
    return args.FirstOrDefault() switch
    {
        "prepare" => Bench.Prepare(Need("--db"), Need("--out")),
        "separate" => await Bench.SeparateAsync(Need("--tracks"), Need("--models"), Need("--set"), args.Contains("--cpu"), int.Parse(Opt("--limit") ?? "999")),
        "compare" => await Bench.CompareAsync(Need("--tracks")),
        "dml-probe" => Bench.DmlProbe(Need("--models")),
        "rate-check" => await Bench.RateCheckAsync(Need("--db"), Need("--tracks"), Need("--models"), Need("--slug")),
        _ => Usage(),
    };
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine(ex.Message);
    return Usage();
}

static int Usage()
{
    Console.Error.WriteLine("StemBenchmark prepare --db <library copy> --out <dir>");
    Console.Error.WriteLine("StemBenchmark separate --tracks <dir> --models <dir> --set htdemucs|htdemucs_ft|ft_vocals|ft_vocals_fp16 [--cpu] [--limit N]");
    Console.Error.WriteLine("StemBenchmark compare --tracks <dir>");
    return 1;
}

internal sealed record BenchTrack(string Slug, string Artist, string Title, string Label, double Seconds, int SourceRate, string SourceFormat);

internal sealed record TimingFile(string Set, string Provider, double PeakWorkingSetMb, Dictionary<string, double> Seconds);

internal static class Bench
{
    private const int Rate = DemucsOnnxSeparator.ModelSampleRate;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>The test set: the #285 vocal/instrumental tracks plus well-known vocal tracks with timed lyrics.</summary>
    private static readonly (string Artist, string Title, string Label)[] Picks =
    {
        ("Macklemore%", "Can't Hold Us%", "vocal"),
        ("Calvin Harris", "Sweet Nothing (feat%", "vocal"),
        ("David Guetta", "Without You (feat%", "vocal"),
        ("Technimatic", "Parallel%", "vocal"),
        ("Chase & Status", "BACKBONE", "vocal"),
        ("Dua Lipa", "Levitating", "vocal"),
        ("Disclosure", "Latch", "vocal"),
        ("Becky Hill & Chase & Status", "Disconnect", "vocal"),
        ("Naughty Boy%", "La La La", "vocal"),
        ("Coldplay", "Viva la Vida", "vocal"),
        ("Eminem", "Not Afraid", "vocal"),
        ("Rudimental", "Break My Heart", "vocal"),
        ("Makoto", "Let the Magic Unfold", "vocal"),
        ("Matt Sassari", "Give It To Me%", "chops"),
        ("Avicii", "Levels - Radio Edit", "sample"),
        ("Mochakk", "Campainhas%", "dub"),
        ("Kneecap%", "No Comment (Instrumental)", "instrumental"),
        ("Unknown Artist", "%96 (Instrumental)", "instrumental"),
        ("MaxNRG", "Hide Away My Heart - Instrumental Mix", "instrumental"),
        ("Makoto", "Let the Magic Unfold - Instrumental", "instrumental"),
        ("Dorian", "Powertool", "instrumental"),
    };

    // ── prepare ─────────────────────────────────────────────────────────────────

    public static int Prepare(string db, string outDir)
    {
        Directory.CreateDirectory(outDir);
        PlayableAudio.CacheDirectory = Path.Combine(outDir, "_decode-cache"); // never the app's own cache
        using var conn = new SqliteConnection($"Data Source={db};Mode=ReadOnly");
        conn.Open();

        var tracks = new List<BenchTrack>();
        int n = 0;
        foreach (var (artist, title, label) in Picks)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "select Artist, Title, FilePath from LibraryEntries where Artist like $a and Title like $t order by length(Title) limit 1";
            cmd.Parameters.AddWithValue("$a", artist);
            cmd.Parameters.AddWithValue("$t", title);
            using var r = cmd.ExecuteReader();
            if (!r.Read() || r.IsDBNull(2) || !File.Exists(r.GetString(2)))
            {
                Console.WriteLine($"  not found: {artist} - {title}");
                continue;
            }
            var (a, t, path) = (r.GetString(0), r.GetString(1), r.GetString(2));
            var slug = $"{++n:00}-{Slug(a + " " + t)}";
            var dir = Directory.CreateDirectory(Path.Combine(outDir, slug)).FullName;

            using var reader = PlayableAudio.Open(path, out _);
            int rate = reader.WaveFormat.SampleRate, ch = reader.WaveFormat.Channels;
            var buf = new float[reader.Length / sizeof(float)];
            int read = reader.Read(buf, 0, buf.Length);
            var stereo = new float[read / ch * 2];
            for (int i = 0; i < read / ch; i++) { stereo[2 * i] = buf[i * ch]; stereo[2 * i + 1] = buf[i * ch + (ch > 1 ? 1 : 0)]; }
            if (rate != Rate) stereo = DemucsOnnxSeparator.ResampleInterleavedStereo(stereo, rate, Rate);
            WriteWav(Path.Combine(dir, "mix.wav"), stereo);

            var track = new BenchTrack(slug, a, t, label, stereo.Length / 2.0 / Rate, rate, Path.GetExtension(path).TrimStart('.'));
            tracks.Add(track);
            Console.WriteLine($"  {slug}  {label,-12} {rate} Hz {track.SourceFormat}  {track.Seconds:0}s");
        }
        File.WriteAllText(Path.Combine(outDir, "tracks.json"), JsonSerializer.Serialize(tracks, Json));
        Console.WriteLine($"{tracks.Count} tracks prepared in {outDir}");
        return 0;
    }

    // ── separate ────────────────────────────────────────────────────────────────

    public static async Task<int> SeparateAsync(string tracksDir, string models, string set, bool cpu, int limit)
    {
        var files = set switch
        {
            "htdemucs" => new List<DemucsModelFile> { new(Path.Combine(models, DemucsModelManager.HtDemucsFileName)) },
            "htdemucs_ext" => new List<DemucsModelFile> { new(Path.Combine(models, "htdemucs_ext_stft.onnx")) },
            "htdemucs_ft" => DemucsModelManager.HtDemucsFtFiles.Select(f => new DemucsModelFile(Path.Combine(models, f.FileName), f.Stem)).ToList(),
            "ft_vocals" => new List<DemucsModelFile> { new(Path.Combine(models, "htdemucs_ft_vocals.onnx"), StemType.Vocals) },
            "ft_vocals_fp16" => new List<DemucsModelFile> { new(Path.Combine(models, "htdemucs_ft_vocals_fp16weights.onnx"), StemType.Vocals) },
            _ => throw new ArgumentException($"unknown set {set}"),
        };
        var manager = new DemucsModelManager(files);
        Console.WriteLine($"{set}: integrity {manager.CheckIntegrity()}, tag {manager.ModelTag}");
        if (!manager.IsUsable) return 2;

        using var separator = new DemucsOnnxSeparator(manager, null, preferCpu: cpu);
        var label = set + (cpu ? "-cpu" : "");
        var times = new Dictionary<string, double>();
        foreach (var track in LoadTracks(tracksDir).Take(limit))
        {
            var dir = Path.Combine(tracksDir, track.Slug);
            var sw = Stopwatch.StartNew();
            await separator.SeparateAsync(Path.Combine(dir, "mix.wav"), Path.Combine(dir, label));
            times[track.Slug] = sw.Elapsed.TotalSeconds;
            Console.WriteLine($"  {track.Slug,-50} {sw.Elapsed.TotalSeconds,6:0.0}s  ({track.Seconds:0}s audio)  {separator.ExecutionProvider}");
        }
        var peakMb = Process.GetCurrentProcess().PeakWorkingSet64 / 1024.0 / 1024.0;
        File.WriteAllText(Path.Combine(tracksDir, $"times-{label}.json"),
            JsonSerializer.Serialize(new TimingFile(label, separator.ExecutionProvider ?? "?", peakMb, times), Json));
        Console.WriteLine($"peak working set {peakMb:0} MB");
        return 0;
    }

    // ── dml-probe ───────────────────────────────────────────────────────────────

    /// <summary>One htdemucs chunk on every DirectML device, with and without ORT's DirectML session settings.</summary>
    public static int DmlProbe(string models)
    {
        var adapters = StemBenchmark.DxgiAdapters.List();
        foreach (var a in adapters)
            Console.WriteLine($"adapter {a.Index}: {a.Name}, {a.DedicatedVideoMemory / 1024 / 1024} MB dedicated{(a.IsSoftware ? ", software" : "")}");
        Console.WriteLine($"chosen: device {StemBenchmark.DxgiAdapters.ChooseDirectMlDevice(adapters)}");

        var path = Path.Combine(models, Environment.GetEnvironmentVariable("PROBE_MODEL") ?? DemucsModelManager.HtDemucsFileName);
        Console.WriteLine($"probing: {path} ({new FileInfo(path).Length / 1024.0 / 1024.0:0.1} MB)");
        var rnd = new Random(1);
        var tensorCache = new Dictionary<string, Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<float>>();

        Microsoft.ML.OnnxRuntime.NamedOnnxValue[] BuildInputs(Microsoft.ML.OnnxRuntime.InferenceSession session)
        {
            var list = new List<Microsoft.ML.OnnxRuntime.NamedOnnxValue>();
            foreach (var (name, meta) in session.InputMetadata)
            {
                if (!tensorCache.TryGetValue(name, out var t))
                {
                    var dims = meta.Dimensions.Select(d => d > 0 ? d : 1).ToArray();
                    t = new Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<float>(dims);
                    var span = t.Buffer.Span;
                    for (int i = 0; i < span.Length; i++) span[i] = (float)(rnd.NextDouble() - 0.5) * 0.2f;
                    tensorCache[name] = t;
                    Console.WriteLine($"  input '{name}': [{string.Join(", ", dims)}]");
                }
                list.Add(Microsoft.ML.OnnxRuntime.NamedOnnxValue.CreateFromTensor(name, t));
            }
            return list.ToArray();
        }

        // CPU reference first (keep outputs to verify GPU numerical parity / SDR)
        float[]? cpuXt = null, cpuX = null;
        try
        {
            using var cpuOpts = new Microsoft.ML.OnnxRuntime.SessionOptions();
            var sw = Stopwatch.StartNew();
            using var s = new Microsoft.ML.OnnxRuntime.InferenceSession(path, cpuOpts);
            var load = sw.Elapsed.TotalSeconds;
            var inputs = BuildInputs(s);
            var runs = new List<double>();
            for (int k = 0; k < 2; k++)
            {
                sw.Restart();
                using var r = s.Run(inputs);
                runs.Add(sw.Elapsed.TotalSeconds);
                if (k == 0)
                {
                    cpuXt = r.First().AsEnumerable<float>().ToArray();
                    if (r.Count > 1) cpuX = r.Skip(1).First().AsEnumerable<float>().ToArray();
                }
            }
            Console.WriteLine($"CPU: OK, load {load:0.0}s, chunk {string.Join(" / ", runs.Select(x => x.ToString("0.00")))}s");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"CPU: FAILED {ex.Message.Split('\n')[0]}");
        }

        var variants = new (string Name, Action<Microsoft.ML.OnnxRuntime.SessionOptions> Apply)[]
        {
            ("default", _ => { }),
            ("no mem pattern + sequential", o => { o.EnableMemoryPattern = false; o.ExecutionMode = Microsoft.ML.OnnxRuntime.ExecutionMode.ORT_SEQUENTIAL; }),
            ("+ DML graph fusion off", o => { o.EnableMemoryPattern = false; o.ExecutionMode = Microsoft.ML.OnnxRuntime.ExecutionMode.ORT_SEQUENTIAL; o.AddSessionConfigEntry("ep.dml.disable_graph_fusion", "1"); }),
            ("+ optimisation BASIC", o => { o.EnableMemoryPattern = false; o.ExecutionMode = Microsoft.ML.OnnxRuntime.ExecutionMode.ORT_SEQUENTIAL; o.GraphOptimizationLevel = Microsoft.ML.OnnxRuntime.GraphOptimizationLevel.ORT_ENABLE_BASIC; }),
            ("+ optimisation DISABLE_ALL", o => { o.EnableMemoryPattern = false; o.ExecutionMode = Microsoft.ML.OnnxRuntime.ExecutionMode.ORT_SEQUENTIAL; o.GraphOptimizationLevel = Microsoft.ML.OnnxRuntime.GraphOptimizationLevel.ORT_DISABLE_ALL; }),
        };
        var devices = (Environment.GetEnvironmentVariable("PROBE_DEVICES") ?? "0,1").Split(',').Select(int.Parse);
        foreach (var device in devices)
        foreach (var (dmlSettings, apply) in variants.Where((_, i) => (Environment.GetEnvironmentVariable("PROBE_VARIANTS") ?? "0,1,2,3,4").Split(',').Contains(i.ToString())))
        {
            try
            {
                using var o = new Microsoft.ML.OnnxRuntime.SessionOptions();
                apply(o);
                o.AppendExecutionProvider_DML(device);
                var sw = Stopwatch.StartNew();
                using var s = new Microsoft.ML.OnnxRuntime.InferenceSession(path, o);
                var load = sw.Elapsed.TotalSeconds;
                var inputs = BuildInputs(s);
                var runs = new List<double>();
                double sdr0 = double.NaN, sdr1 = double.NaN;
                for (int k = 0; k < 2; k++)
                {
                    sw.Restart();
                    using var r = s.Run(inputs);
                    runs.Add(sw.Elapsed.TotalSeconds);
                    if (k == 0 && cpuXt is not null)
                    {
                        sdr0 = Sdr(cpuXt, r.First().AsEnumerable<float>().ToArray());
                        if (cpuX is not null && r.Count > 1) sdr1 = Sdr(cpuX, r.Skip(1).First().AsEnumerable<float>().ToArray());
                    }
                }
                Console.WriteLine($"device {device}, {dmlSettings}: OK, load {load:0.0}s, chunk {string.Join(" / ", runs.Select(x => x.ToString("0.00")))}s, SDR out0={sdr0:0.1} dB out1={sdr1:0.1} dB");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"device {device}, DML settings {dmlSettings}: FAILED {ex.Message.Split('\n')[0][..Math.Min(160, ex.Message.Split('\n')[0].Length)]}");
            }
        }
        return 0;
    }

    // ── rate-check ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Separates a track's ORIGINAL file (e.g. 48 kHz) with htdemucs, which resamples to 44.1 kHz and back
    /// inside the separator, and compares the vocals with the run on the 44.1 kHz prepared mix.
    /// </summary>
    public static async Task<int> RateCheckAsync(string db, string tracksDir, string models, string slug)
    {
        var track = LoadTracks(tracksDir).Single(t => t.Slug == slug);
        using var conn = new SqliteConnection($"Data Source={db};Mode=ReadOnly");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "select FilePath from LibraryEntries where Artist = $a and Title = $t limit 1";
        cmd.Parameters.AddWithValue("$a", track.Artist);
        cmd.Parameters.AddWithValue("$t", track.Title);
        var original = (string)cmd.ExecuteScalar()!;
        PlayableAudio.CacheDirectory = Path.Combine(tracksDir, "_decode-cache");

        var manager = new DemucsModelManager(new[] { new DemucsModelFile(Path.Combine(models, DemucsModelManager.HtDemucsFileName)) });
        using var separator = new DemucsOnnxSeparator(manager, null, preferCpu: false);
        var outDir = Path.Combine(tracksDir, slug, "htdemucs-native");
        var stems = await separator.SeparateAsync(original, outDir);

        using (var r = new AudioFileReader(stems[StemType.Vocals]))
            Console.WriteLine($"native file {track.SourceRate} Hz -> stems written at {r.WaveFormat.SampleRate} Hz, {r.TotalTime.TotalSeconds:0.00}s (track {track.Seconds:0.00}s)");
        var native = ReadWav(stems[StemType.Vocals]); // resampled to 44.1 kHz for the comparison
        var prepared = ReadWav(Path.Combine(tracksDir, slug, "torch_htdemucs", "vocals.wav"));
        Console.WriteLine($"provider {separator.ExecutionProvider}; vocals, native-rate ONNX path vs PyTorch on the 44.1 kHz mix: SDR {Sdr(prepared, native):0.0} dB");
        var roundTrip = DemucsOnnxSeparator.ResampleInterleavedStereo(DemucsOnnxSeparator.ResampleInterleavedStereo(prepared, Rate, track.SourceRate), track.SourceRate, Rate);
        Console.WriteLine($"for scale: the PyTorch vocals through the same resampler {Rate}->{track.SourceRate}->{Rate} Hz alone: SDR {Sdr(prepared, roundTrip):0.0} dB");
        return 0;
    }

    // ── compare ─────────────────────────────────────────────────────────────────

    public static async Task<int> CompareAsync(string tracksDir)
    {
        var tracks = LoadTracks(tracksDir);
        var md = new StringBuilder();
        md.AppendLine("# Stem separation and vocal detection benchmark").AppendLine();
        md.AppendLine($"{tracks.Count} tracks, run {DateTime.Now:yyyy-MM-dd HH:mm}.").AppendLine();

        // 1. Speed
        md.AppendLine("## Speed").AppendLine();
        md.AppendLine("| Set | Provider | Tracks | Median s/track | Median × real time | Peak RAM MB |").AppendLine("|---|---|---:|---:|---:|---:|");
        foreach (var file in Directory.GetFiles(tracksDir, "times-*.json").OrderBy(f => f))
        {
            var t = JsonSerializer.Deserialize<TimingFile>(File.ReadAllText(file))!;
            var secs = t.Seconds.OrderBy(kv => kv.Key).Skip(t.Seconds.Count > 2 ? 1 : 0).ToList(); // first track includes model load
            var rtf = secs.Select(kv => kv.Value / tracks.First(x => x.Slug == kv.Key).Seconds).ToList();
            md.AppendLine($"| {t.Set} | {t.Provider} | {t.Seconds.Count} | {Median(secs.Select(kv => kv.Value)):0.0} | {Median(rtf):0.000} | {t.PeakWorkingSetMb:0} |");
        }
        md.AppendLine().AppendLine("First track of each run excluded from the median (it includes loading the model).").AppendLine();

        // 2. Parity with the PyTorch reference
        md.AppendLine("## Same result as the PyTorch original? (SDR of ORBIT's ONNX output against PyTorch's, dB; higher = closer)").AppendLine();
        var pairs = new[] { ("htdemucs_ext", "htdemucs-cpu"), ("htdemucs", "torch_htdemucs"), ("htdemucs-cpu", "torch_htdemucs"), ("htdemucs_ft", "torch_htdemucs_ft"), ("ft_vocals", "torch_htdemucs_ft"), ("ft_vocals-cpu", "torch_htdemucs_ft"), ("ft_vocals_fp16", "torch_htdemucs_ft") };
        md.AppendLine("| ONNX set | vs | Vocals | Drums | Bass | Other | Tracks |").AppendLine("|---|---|---:|---:|---:|---:|---:|");
        foreach (var (onnx, torch) in pairs)
        {
            var perStem = new Dictionary<string, List<double>>();
            foreach (var track in tracks)
            {
                var dir = Path.Combine(tracksDir, track.Slug);
                foreach (var stem in new[] { "vocals", "drums", "bass", "other" })
                {
                    string a = Path.Combine(dir, onnx, stem + ".wav"), b = Path.Combine(dir, torch, stem + ".wav");
                    if (!File.Exists(a) || !File.Exists(b)) continue;
                    (perStem.TryGetValue(stem, out var l) ? l : perStem[stem] = new()).Add(Sdr(ReadWav(b), ReadWav(a)));
                }
            }
            if (perStem.Count == 0) continue;
            string Cell(string s) => perStem.TryGetValue(s, out var l) ? $"{Median(l):0.0}" : "—";
            md.AppendLine($"| {onnx} | {torch} | {Cell("vocals")} | {Cell("drums")} | {Cell("bass")} | {Cell("other")} | {perStem.Values.Max(l => l.Count)} |");
        }
        md.AppendLine().AppendLine("Medians over tracks. Above ~30 dB the difference is inaudible; it says the C# chunking and resampling reproduce the original.").AppendLine();

        // 3. Vocal detection
        var rules = new (string Name, Func<float[], float[], bool[]> Run)[]
        {
            ("ORBIT now (peak −28 dB, 0.5 s)", (v, m) => VocalRules.Orbit(v, Rate)),
            ("Singularity worker (p99 −12 dB)", (v, m) => VocalRules.SingularityWorker(v, Rate)),
            ("Singularity song map (p95 −20 dB)", (v, m) => VocalRules.SingularitySongMap(v, Rate)),
            ("Vocal vs mix (−10 dB share, −45 dB floor)", (v, m) => VocalRules.VsMix(v, m, Rate)),
            ("ORBIT shipped (#672 sections)", (v, m) => VocalRules.Shipped(v, m, Rate)),
        };
        // Detection runs on the stems of each model; the ONNX run when there is one, else the PyTorch
        // reference of the same model (the parity table shows how close the two are).
        foreach (var (stemSet, fallback) in new[] { ("htdemucs_ft", "torch_htdemucs_ft"), ("htdemucs", "torch_htdemucs") })
        {
            var rows = new List<(BenchTrack Track, bool[]? Reference, bool[][] Masks)>();
            foreach (var track in tracks)
            {
                var dir = Path.Combine(tracksDir, track.Slug);
                var vocalPath = Path.Combine(dir, stemSet, "vocals.wav");
                if (!File.Exists(vocalPath)) vocalPath = Path.Combine(dir, fallback, "vocals.wav");
                if (!File.Exists(vocalPath)) continue;
                var vocal = VocalRules.Mono(ReadWav(vocalPath));
                var mix = VocalRules.Mono(ReadWav(Path.Combine(dir, "mix.wav")));
                var masks = rules.Select(r => r.Name.StartsWith("ORBIT shipped") ? r.Run(vocal, mix) : VocalRules.Sections(r.Run(vocal, mix))).ToArray();
                var reference = track.Label == "vocal" ? await Lyrics.ReferenceMaskAsync(track, dir, masks[0].Length) : null;
                rows.Add((track, reference, masks));
            }
            if (rows.Count == 0) continue;

            md.AppendLine($"## Vocal detection on the {stemSet} vocal stem ({(File.Exists(Path.Combine(tracksDir, rows[0].Track.Slug, stemSet, "vocals.wav")) ? "ORBIT ONNX" : "PyTorch reference")})").AppendLine();
            var scored = rows.Where(r => r.Reference is not null).ToList();
            md.AppendLine($"### Vocal tracks with timed lyrics ({scored.Count} of {rows.Count(r => r.Track.Label == "vocal")} vocal tracks found on LRCLIB with a matching duration)").AppendLine();
            md.AppendLine("Frame-level agreement with the lyric lines (100 ms frames; each line counts from its timestamp to the next line, at most 6 s). Medians over tracks.").AppendLine();
            md.AppendLine("| Rule | Precision | Recall | F1 | Start error (s) |").AppendLine("|---|---:|---:|---:|---:|");
            for (int k = 0; k < rules.Length; k++)
            {
                var s = scored.Select(r => VocalRules.Score(r.Masks[k], r.Reference!)).ToList();
                var startErr = scored.Select(r => VocalRules.FirstOn(r.Masks[k]) is double on && VocalRules.FirstOn(r.Reference!) is double rf ? Math.Abs(on - rf) : double.NaN).Where(x => !double.IsNaN(x));
                md.AppendLine($"| {rules[k].Name} | {Median(s.Select(x => x.Precision)):0.00} | {Median(s.Select(x => x.Recall)):0.00} | {Median(s.Select(x => x.F1)):0.00} | {Median(startErr):0.0} |");
            }
            md.AppendLine();

            md.AppendLine("### Share of each track marked as singing (instrumentals should be near 0 %)").AppendLine();
            md.AppendLine("| Track | Label | " + string.Join(" | ", rules.Select((r, i) => $"R{i + 1}")) + " | Lyrics | Sections (R4) |");
            md.AppendLine("|---|---|" + string.Concat(rules.Select(_ => "---:|")) + "---:|---:|");
            foreach (var (track, reference, masks) in rows)
            {
                var cells = masks.Select(m => $"{VocalRules.VoicedShare(m) * 100:0}%");
                var lyr = reference is null ? "—" : $"{VocalRules.VoicedShare(reference) * 100:0}%";
                md.AppendLine($"| {track.Artist} – {track.Title} | {track.Label} | {string.Join(" | ", cells)} | {lyr} | {VocalRules.SectionCount(masks[3])} |");
            }
            md.AppendLine().AppendLine(string.Join(" · ", rules.Select((r, i) => $"R{i + 1} = {r.Name}"))).AppendLine();
        }

        // 4. Bleed: how loud the "vocals" are on instrumentals, per model
        md.AppendLine("## Vocal-stem level on instrumentals (dB relative to the mix; lower = less bleed)").AppendLine();
        var sets = new[] { "torch_htdemucs", "torch_htdemucs_ft", "htdemucs", "htdemucs_ft" };
        md.AppendLine("| Track | " + string.Join(" | ", sets) + " |").AppendLine("|---|" + string.Concat(sets.Select(_ => "---:|")));
        foreach (var track in tracks.Where(t => t.Label != "vocal"))
        {
            var dir = Path.Combine(tracksDir, track.Slug);
            var mixDb = EnergyDb(ReadWav(Path.Combine(dir, "mix.wav")));
            var cells = sets.Select(s => Path.Combine(dir, s, "vocals.wav")).Select(p => File.Exists(p) ? $"{EnergyDb(ReadWav(p)) - mixDb:0.0}" : "—");
            md.AppendLine($"| {track.Artist} – {track.Title} ({track.Label}) | {string.Join(" | ", cells)} |");
        }

        var report = Path.Combine(tracksDir, "report.md");
        File.WriteAllText(report, md.ToString());
        Console.WriteLine(md.ToString());
        Console.WriteLine($"written to {report}");
        return 0;
    }

    // ── helpers ─────────────────────────────────────────────────────────────────

    private static List<BenchTrack> LoadTracks(string dir) =>
        JsonSerializer.Deserialize<List<BenchTrack>>(File.ReadAllText(Path.Combine(dir, "tracks.json")))!;

    private static string Slug(string s)
    {
        var slug = Regex.Replace(Regex.Replace(s.ToLowerInvariant(), "[^a-z0-9]+", "-"), "^-|-$", "");
        return slug.Length > 40 ? slug[..40].TrimEnd('-') : slug;
    }

    private static void WriteWav(string path, float[] stereo)
    {
        using var w = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2));
        w.WriteSamples(stereo, 0, stereo.Length);
    }

    /// <summary>Interleaved stereo at 44.1 kHz.</summary>
    internal static float[] ReadWav(string path)
    {
        using var r = new AudioFileReader(path);
        var buf = new float[r.Length / sizeof(float)];
        int n = r.Read(buf, 0, buf.Length);
        var data = buf[..n];
        if (r.WaveFormat.SampleRate != Rate) data = DemucsOnnxSeparator.ResampleInterleavedStereo(data, r.WaveFormat.SampleRate, Rate);
        return data;
    }

    /// <summary>Signal-to-distortion ratio of <paramref name="estimate"/> against <paramref name="reference"/>, dB.</summary>
    private static double Sdr(float[] reference, float[] estimate)
    {
        int n = Math.Min(reference.Length, estimate.Length);
        double s = 0, e = 0;
        for (int i = 0; i < n; i++) { s += reference[i] * (double)reference[i]; double d = reference[i] - estimate[i]; e += d * d; }
        return 10 * Math.Log10((s + 1e-12) / (e + 1e-12));
    }

    private static double EnergyDb(float[] x)
    {
        double e = 0;
        foreach (var v in x) e += v * (double)v;
        return 10 * Math.Log10(e / Math.Max(1, x.Length) + 1e-12);
    }

    private static double Median(IEnumerable<double> values)
    {
        var v = values.OrderBy(x => x).ToArray();
        if (v.Length == 0) return double.NaN;
        return v.Length % 2 == 1 ? v[v.Length / 2] : (v[v.Length / 2 - 1] + v[v.Length / 2]) / 2;
    }
}

/// <summary>Timed lyrics from LRCLIB as the reference for where singing is (cached per track).</summary>
internal static class Lyrics
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    static Lyrics() => Http.DefaultRequestHeaders.UserAgent.ParseAdd("StemBenchmark/1.0 (ORBIT developer tool)");

    public static async Task<bool[]?> ReferenceMaskAsync(BenchTrack track, string dir, int frames)
    {
        var cache = Path.Combine(dir, "lrclib.json");
        string? synced = null;
        if (File.Exists(cache))
        {
            synced = JsonDocument.Parse(File.ReadAllText(cache)).RootElement.GetProperty("synced").GetString();
        }
        else
        {
            synced = await FetchAsync(track);
            File.WriteAllText(cache, JsonSerializer.Serialize(new { synced }));
        }
        if (string.IsNullOrWhiteSpace(synced)) return null;

        var lines = new List<(double T, string Text)>();
        foreach (Match m in Regex.Matches(synced, @"^\[(\d+):(\d+(?:\.\d+)?)\](.*)$", RegexOptions.Multiline))
            lines.Add((int.Parse(m.Groups[1].Value) * 60 + double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), m.Groups[3].Value.Trim()));
        var mask = new bool[frames];
        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].Text.Length == 0) continue; // an empty timed line marks the end of singing
            double end = Math.Min(i + 1 < lines.Count ? lines[i + 1].T : lines[i].T + 6, lines[i].T + 6);
            for (int f = (int)(lines[i].T * 10); f < Math.Min(frames, (int)(end * 10)); f++) mask[f] = true;
        }
        return mask;
    }

    private static async Task<string?> FetchAsync(BenchTrack track)
    {
        var title = Regex.Replace(track.Title, @"\s*[\(\[](feat|ft)\.?[^\)\]]*[\)\]]", "", RegexOptions.IgnoreCase);
        title = Regex.Replace(title, @"\s+-\s+(Radio Edit|Full Vocal Mix|Original Mix).*$", "", RegexOptions.IgnoreCase).Trim();
        var artists = new[] { track.Artist, Regex.Split(track.Artist, @"\s*(?:&|,|feat\.?|ft\.?)\s*", RegexOptions.IgnoreCase)[0] }.Distinct();
        foreach (var artist in artists)
        {
            try
            {
                var url = "https://lrclib.net/api/search?track_name=" + Uri.EscapeDataString(title) + "&artist_name=" + Uri.EscapeDataString(artist);
                using var doc = JsonDocument.Parse(await Http.GetStringAsync(url));
                foreach (var hit in doc.RootElement.EnumerateArray())
                {
                    if (hit.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number && Math.Abs(d.GetDouble() - track.Seconds) <= 3
                        && hit.TryGetProperty("syncedLyrics", out var s) && s.ValueKind == JsonValueKind.String)
                        return s.GetString();
                }
            }
            catch (HttpRequestException ex)
            {
                Console.Error.WriteLine($"  LRCLIB lookup failed for {track.Slug}: {ex.Message}");
            }
        }
        return null;
    }
}
