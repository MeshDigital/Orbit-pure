# ORBIT Development & Workspace Setup Guide

A concise setup guide for building, running, and testing ORBIT on Windows, macOS, and Linux.
For repository rules, hard stops, and validation requirements, read [AGENTS.md](AGENTS.md) first; for subsystem internals, see [ARCHITECTURE.md](ARCHITECTURE.md).

## Prerequisites

- **[.NET 10 SDK](https://dotnet.microsoft.com/download)** (check with `dotnet --info`)
- **[FFmpeg](https://ffmpeg.org/download.html)** on your `PATH` (or downloaded in-app on Windows via **Settings → Advanced → Components**)
- **Git** (`git config core.hooksPath Tools/githooks` enables the repository's pre-commit safety hooks)

## Build & Run

```bash
git clone https://github.com/MeshDigital/Orbit-pure.git
cd Orbit-pure
git config core.hooksPath Tools/githooks
dotnet restore SLSKDONET.sln
dotnet build SLSKDONET.sln -c Debug
dotnet run --project SLSKDONET.csproj
```

To use an isolated test/dev profile instead of touching your live `%AppData%/ORBIT` database or `config.ini`, set `ORBIT_PROFILE_DIR` or `ORBIT_DB_PATH` before launching.

## Optional AI Components

All core playback, BPM, beatgrid, key (`musicalkeycnn.onnx`), loudness, spectral forensics, and structural analysis work out of the box. Additional in-process ONNX models (LAION CLAP genre/mood classification, CUE-DETR AI cue suggestions, HTDemucs stem separation) and `fpcalc` can be downloaded from **Settings → Advanced → Components** with SHA-256 verification.

## Validation & Tests

Run the repository validation gate before committing:

```powershell
.\Tools\validate.ps1
```

That runs `git diff --check`, `dotnet build SLSKDONET.csproj`, architecture guard tests (`Tests/SLSKDONET.Tests/Architecture/*`), and `dotnet format analyzers`.

To run the full test suites:

```powershell
dotnet test Tests/SLSKDONET.HeadlessTests/SLSKDONET.HeadlessTests.csproj -c Release
dotnet test Tests/SLSKDONET.Tests/SLSKDONET.Tests.csproj -c Release --filter "Category!=Perf"
```

Tests automatically use isolated temporary databases under `ORBIT_DB_PATH` / `TestDatabaseSetup` and never touch live `%AppData%/ORBIT` data.

## Further Reading

- [AGENTS.md](AGENTS.md) — Authoritative agent/contributor rules, UI design tokens, and known pitfalls
- [ARCHITECTURE.md](ARCHITECTURE.md) — High-level architecture and pipeline data flow
- [ARCHITECTURE_DEEPDIVE.md](ARCHITECTURE_DEEPDIVE.md) — Detailed subsystem breakdown
- [DOCUMENTATION_INDEX.md](DOCUMENTATION_INDEX.md) — Complete documentation map
