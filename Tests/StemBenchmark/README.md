# StemBenchmark

Compares the Demucs ONNX model sets ORBIT can run for stem separation, and the rules that turn a vocal stem
into "where is someone singing". Not part of the app build or the unit test run.

What it answers:

- **Speed** per model set on this PC (DirectML GPU and CPU), seconds per track and × real time.
- **Same result as the original?** ORBIT's C# ONNX path against the official PyTorch Demucs, per stem (SDR).
- **Vocal detection**: four rules scored against timed lyrics from LRCLIB (vocal tracks whose LRCLIB entry
  matches the file's duration within 3 s), and how much of each instrumental they mark as singing.
- **Bleed**: how loud the vocal stem is on instrumentals, per model.

## Models

The ONNX exports published on Hugging Face by StemSplitio (MIT): `htdemucs-onnx/htdemucs.onnx` and the four
files of `htdemucs-ft-onnx` (`htdemucs_ft_{drums,bass,other,vocals}.onnx`). Put them in one folder; ORBIT pins
their SHA-256 in `DemucsModelManager.KnownSha256`.

## Run

```powershell
# 1. A read-only copy of the library (never the live library.db), then pick and decode the test tracks.
dotnet run --project Tests/StemBenchmark -c Release -- prepare --db <copy.db> --out <bench dir>

# 2. ONNX separations (add --cpu for the CPU provider, --limit N for a subset)
dotnet run --project Tests/StemBenchmark -c Release -- separate --tracks <bench dir> --models <model dir> --set htdemucs_ft
dotnet run --project Tests/StemBenchmark -c Release -- separate --tracks <bench dir> --models <model dir> --set htdemucs
dotnet run --project Tests/StemBenchmark -c Release -- separate --tracks <bench dir> --models <model dir> --set ft_vocals --limit 6

# 3. PyTorch reference (any Python with demucs, torch, soundfile)
<python> Tools/StemBench/reference_separate.py <bench dir> htdemucs_ft
<python> Tools/StemBench/reference_separate.py <bench dir> htdemucs

# 4. Report (fetches and caches LRCLIB lyrics per track) -> <bench dir>/report.md
dotnet run --project Tests/StemBenchmark -c Release -- compare --tracks <bench dir>

# Optional: separate a track's original file at its own rate (e.g. 48 kHz) and compare with the 44.1 kHz run
dotnet run --project Tests/StemBenchmark -c Release -- rate-check --db <copy.db> --tracks <bench dir> --models <model dir> --slug <track slug>
```

The track list is in `Program.cs` (`Bench.Picks`): the vocal and instrumental tracks from the #285 evaluation
plus well-known vocal tracks. Change it for another library.
