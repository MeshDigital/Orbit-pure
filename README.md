# ORBIT

**From the first search to a set that's ready for Rekordbox.** ORBIT is a free music library and DJ prep app. It finds tracks on Soulseek, checks that a FLAC really is one, works out tempo, key, energy and drops, lets you set cues and hear the mix, and sends it all to Rekordbox. Everything runs on your own computer.

[Website](https://meshdigital.github.io/ORBIT/) · [Download](https://github.com/MeshDigital/ORBIT/releases/latest) · [What changed](https://github.com/MeshDigital/ORBIT/releases)

![Cue Forge: one track with its waveform, beat grid, hot cues, vocal parts and cue tools](DOCS/screenshots/readme/cue-forge.png)

## Support

ORBIT is free, and all the analysis runs on your own machine — no cloud, no per-track AI tab. The only thing actually burning money here is the developer: the time, the effort, and a coding-assistant subscription that still can't mix in key.

[🍺 Buy the developer a beer](https://www.buymeacoffee.com/orbit365)

## Download

**ORBIT for Windows x64**, with experimental macOS and Linux builds and what changed on the same page: **[download the latest version](https://github.com/MeshDigital/ORBIT/releases/latest)**

On Windows there is also a portable zip (no installer). Install is per-user with no
admin prompt; updating over an older build is in place, and neither install nor uninstall touches
`%APPDATA%\ORBIT` — your library, config, cues and analysis stay put.

Older and pre-release builds (alpha/beta) live on the [releases page](https://github.com/MeshDigital/ORBIT/releases).

> **Before you use it:** ORBIT connects to the Soulseek P2P network, where your IP address is visible to other peers. Like any real Soulseek client, it also shares files back to the network — anyone can browse and download from your configured shared folder. Use a VPN if that matters to you, and only download or share what you're legally allowed to.

---

## What it actually does

- **Cue Forge**: automatic cues on the intro, build, drops and outro, with rules per genre, plus hot cues, loops, beat grid and vocal parts. The new version (press **V2** on the page) puts a track and the mix into the next one together, so you can set a cue and hear straight away whether the two fit.
- **Send to Rekordbox**: sends a track, playlist, smart playlist or whole folder with its cues and beat grids. It compares with your Rekordbox library first, shows what will change, and listens to the music where the beat grids differ. You import one file, or turn on direct writing: Rekordbox must be closed, and ORBIT makes a backup first.
- **Search and download**: ranks Soulseek results by how well they match, spots MP3s dressed up as FLAC, waits its turn in a busy person's queue, slows down when Soulseek stops answering, and shows *why* an offer was rejected.
- **Player**: mixes a playlist by tempo, key and phrase, and shows both tracks sliding over each other. Sync button, full screen with lyrics and a visualiser, and a mini player.
- **Library**: playlists in folders with dividers between them, ratings, smart playlists, duplicate detection, similar tracks, bulk tagging and renaming, and statistics.
- **Analysis**: tempo, key, energy, loudness, genre, mood, vocals and song parts, on your own computer.
- **Import**: Spotify, YouTube and SoundCloud playlists, pasted tracklists, M3U, CSV and text files. Check a playlist again later and get only the new tracks.
- **Intake and Backup**: check the music on a USB drive before any of it joins your library, and back up your music, cues and database to an external disk.
- **Users**: chat, rooms, other people's shared files, and who is downloading what from you, with limits you set.

It's under active development, so expect some rough edges — but the core loop (search → download → verify → play/prep) works end to end.

## Screenshots

<table>
  <tr>
    <td width="50%"><img src="DOCS/screenshots/readme/cue-forge-mix.png" alt="Cue Forge: two tracks in one waveform, with volume curves and mix length"><br><b>Cue Forge, the mix</b>: both tracks in one waveform, with the volume and bass of each.</td>
    <td width="50%"><img src="DOCS/screenshots/readme/send-to-rekordbox.png" alt="Send to Rekordbox: what will change for each track"><br><b>Send to Rekordbox</b>: a whole folder, with what will change before anything does.</td>
  </tr>
  <tr>
    <td width="50%"><img src="DOCS/screenshots/readme/mix.png" alt="Library with the player bar open during a mix"><br><b>Mixing</b>: the player bar opens up and shows the mix as it happens.</td>
    <td width="50%"><img src="DOCS/screenshots/readme/player.png" alt="Full-screen player with lyrics and queue"><br><b>Full-screen player</b>: lyrics that follow the song, and what is next.</td>
  </tr>
  <tr>
    <td width="50%"><img src="DOCS/screenshots/readme/library.png" alt="Library with a track selected"><br><b>Library</b>: folders with dividers, tempo, key and quality, with every detail of a track beside it.</td>
    <td width="50%"><img src="DOCS/screenshots/readme/search.png" alt="Ranked Soulseek results"><br><b>Search</b>: ranked results, with each person's speed and queue.</td>
  </tr>
  <tr>
    <td width="50%"><img src="DOCS/screenshots/readme/downloads.png" alt="Downloads with the details of one track"><br><b>Downloads</b>: live progress, and which offers were rejected and why.</td>
    <td width="50%"><img src="DOCS/screenshots/readme/intake.png" alt="Intake: files on a drive, sorted"><br><b>Intake</b>: what is on a drive, checked and sorted, with the reason for each file.</td>
  </tr>
  <tr>
    <td width="50%"><img src="DOCS/screenshots/readme/home.png" alt="Home page"><br><b>Home</b>: music to play, and a map of your genres.</td>
    <td width="50%"><img src="DOCS/screenshots/readme/statistics.png" alt="Statistics page"><br><b>Statistics</b>: your tempos, keys, energy, genres and artists.</td>
  </tr>
</table>

<sub>Screenshots of ORBIT 0.7 with a demo library.</sub>

---

## Getting started

You'll need [.NET 10 SDK](https://dotnet.microsoft.com/download) and [FFmpeg](https://ffmpeg.org/download.html) on your PATH.

```bash
git clone https://github.com/MeshDigital/ORBIT.git
cd ORBIT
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
