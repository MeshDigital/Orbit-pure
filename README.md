# ORBIT

ORBIT is a music library and DJ prep tool. It finds tracks on Soulseek, checks that what it downloads is actually the right file at the quality it claims to be (real FFT-based fake-lossless detection, not a heuristic), and analyzes everything it collects (BPM, key, energy, phrase structure, cue points, genre/mood via an in-process ONNX classifier) so you can build sets without needing Mixed In Key or a separate prep step in Rekordbox.

Think of it as: search + downloads + a music library + Cue Forge, Auto-Mix, and Edit Lab, in one app.

## Support

ORBIT is free, and all the analysis runs on your own machine — no cloud, no per-track AI tab. The only thing actually burning money here is the developer: the time, the effort, and a coding-assistant subscription that still can't mix in key.

[🍺 Buy the developer a beer](https://www.buymeacoffee.com/orbit365)

## Download

**ORBIT 0.5.3** for Windows x64, with macOS and Linux builds on the same page: **[download the installer](https://github.com/MeshDigital/Orbit-pure/releases/tag/v0.5.3)** ·
[what changed](DOCS/releases/v0.5.3.md)

On Windows there is also a portable zip (no installer). Install is per-user with no
admin prompt; updating over an older build is in place, and neither install nor uninstall touches
`%APPDATA%\ORBIT` — your library, config, cues and analysis stay put.

Older and pre-release builds (alpha/beta) live on the [releases page](https://github.com/MeshDigital/Orbit-pure/releases).

> **Before you use it:** ORBIT connects to the Soulseek P2P network, where your IP address is visible to other peers. Like any real Soulseek client, it also shares files back to the network — anyone can browse and download from your configured shared folder. Use a VPN if that matters to you, and only download or share what you're legally allowed to.

---

## What it actually does

- **Search & download** — searches Soulseek, filters out fake/mislabeled files (wrong bitrate, wrong duration, upscaled lossy-to-"lossless" fakes) before they ever hit your library, and shows you *why* a result was rejected instead of just hiding it.
- **A real library** — playlists organized into folders, ratings, duplicate detection, drag-and-drop between playlists, sortable columns.
- **Playback** — gapless/crossfade transitions between tracks, pitch control.
- **DJ prep (Cue Forge, Auto-Mix, Edit Lab)** — waveform view, hot cues, loops, energy/phrase analysis, stem separation, harmonic (Camelot key) matching for finding compatible tracks, transition planning, and export to Rekordbox XML.
- **Smart playlists** — build playlists from BPM/energy/mood criteria, or ask it to find tracks similar to one you already have.
- **Social** — every peer you've downloaded from becomes a contact: see their shared library, online status, and download history, and chat with them 1:1 or in public rooms (images supported). A notification center keeps you posted on new messages and finished downloads.
- **Playlist sync** — re-check an imported Spotify (or other) playlist for newly added tracks and queue just the new ones, without re-downloading what you already have.

It's under active development, so expect some rough edges — but the core loop (search → download → verify → play/prep) works end to end.

---

## Getting started

You'll need [.NET 10 SDK](https://dotnet.microsoft.com/download) and [FFmpeg](https://ffmpeg.org/download.html) on your PATH.

```bash
git clone https://github.com/MeshDigital/Orbit-pure.git
cd Orbit-pure
dotnet restore
dotnet build SLSKDONET.sln -c Debug
dotnet run
```

On first launch, add your Soulseek account details in Settings.

Optional: **Settings → Advanced → Components** (or the first-run wizard's Downloads step) lets you download optional in-process ONNX models — LAION CLAP genre/mood classification, CUE-DETR AI cue suggestions, and HTDemucs stem separation — plus `fpcalc`. Nothing installs until you confirm, and every download is SHA-256 verified.

See [WORKSPACE_SETUP_GUIDE.md](WORKSPACE_SETUP_GUIDE.md) to set up your dev environment, [ARCHITECTURE.md](ARCHITECTURE.md) for system internals, and [DOCUMENTATION_INDEX.md](DOCUMENTATION_INDEX.md) for the full map.

---

## Built with

- **.NET 10 / C#**, UI in **Avalonia**
- **SQLite** (via EF Core) for the local library
- **Soulseek.NET** for the P2P network connection
- **FFmpeg / NAudio** for audio playback and analysis

---

## Project layout

- `Views/Avalonia` — the UI (pages, controls)
- `ViewModels` — screen logic
- `Services` — search, downloads, library, analysis, and everything else behind the scenes
- `Data`, `Migrations` — the local database
- `Tests` — the test suite
- `DOCS/` — deeper technical write-ups, for anyone poking around the internals

---

## Contributing

Contributions are welcome — especially anything that makes search results more trustworthy, downloads more reliable, or the UI less cluttered. Try to keep changes focused and tested.

License: [GPL-3.0](LICENSE). Third-party licences: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). The bundled genre and mood models are licensed for non-commercial use only.
