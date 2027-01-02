# Feature audit and ideas (2026-12-27)

What ORBIT is for: find music, keep it in order, prepare it, and play or mix it. Every idea below serves one of those
four. Checked against the code on branch `design/ui-finish`; "missing" means there is no code for it, or nothing in the
app reaches it. Sizes: S = a day or less of agent work, M = one focused pull request or two, L = an epic of its own.

## 1. Gaps: the app promises it, or half has been built

| # | Gap | Evidence | Size |
|---|---|---|---|
| G1 | **Plays are never counted.** "Most played" stays empty, "Unplayed" in Library health lists everything. **Fixed 2026-12-27.** | `PlayCount` / `LastPlayedAt` are read in 6 places and written by none; only pairs of a mix are logged (`TransitionPlayLogService`) | S |
| G2 | **Smart crates and smart playlists are lost after you make them.** They open once. After that no list shows a crate, and a smart playlist was not even saved. **Fixed 2026-12-27.** | `SmartPlaylistViewModel.SmartPlaylists` holds them, but no page shows that list; the menu entries to create them do work | S-M |
| G3 | **No connection check for Soulseek.** People can't see whether others can reach them, or which port is used, and automatic port opening is off with no switch. That costs downloads and uploads. | `AppConfig.UseUPnP` (default off) is used by `SoulseekAdapter` but no page mentions it *Done 2026-12-28: Settings, Connection.* | S-M |
| G4 | **Coming from Traktor or Serato, your cues, grids and ratings stay behind.** | `TraktorMetadataImporter` and `SeratoMetadataImporter` are finished, and only tests use them | M |
| G5 | **Sets: "what else could I play here?" is unreachable.** | `OrbitCopilot.FindAlternativeRoutesAsync` has no caller in the app. (Clash checks and bridge finding do exist elsewhere.) | M |
| G6 | **No undo in the Library.** Cues, mix points and Edit Lab have it; bulk tag, colour, energy and playlist changes don't. | `IUndoService` is used by the old workstation view model alone | M |
| G7 | **An update is started without checking the file.** It comes from GitHub over HTTPS, but nothing compares a checksum before the installer runs. | `UpdateViewModel.DownloadUpdateAsync` | S |
| G8 | **Switches that do nothing.** | `FuzzyMatchEnabled`, `IsAutoEnrichEnabled` and `IsSoulseekSupporter` are stored settings nobody reads | S |
| G9 | **82 broken beat grids** still echo out instead of beat-matching. | MeshDigital/ORBIT-Pure issue 910, open item 1 | M |

Already built, so not on the list: mini-player, light theme, lyrics, media keys, listening EQ, exports to Rekordbox, Serato, Traktor and VirtualDJ. The issues for the mini-player (810) and light theme (811)
are still open and can be closed after a check.

## 2. Handy: small, and useful every day

| # | Idea | Why it fits | Size |
|---|---|---|---|
| H1 | **Listening history**: what played when, "play that evening again", save an evening as a playlist | Needs G1; gives Home and Statistics real life | S-M |
| H2 | **Sleep timer** and "stop after this track" | Every good player has it; nothing exists | S |
| H3 | **"Forgotten music" on Home**: liked or highly rated, not played for months | Needs G1; one more tab on the new shelf | S |
| H4 | **Private notes per track** ("works after Glue", "crowd loved it"), searchable | No field of its own today; only the comment in the file, which ORBIT can also fill with transition notes | S-M |
| H5 | **Last.fm scrobbling** (issue 812) | Written out already; needs an API key from the owner | M |
| H6 | **Track passport**: one card with where a file came from, its quality check, analysis and changes | All data exists, spread over the inspector and Statistics | M |
| H7 | **What's playing in Discord** and as a text file for OBS | Cheap, visible, brings people in; off by default | S |

## 3. Big: worth an epic

| # | Idea | What it does | Builds on | Size |
|---|---|---|---|---|
| E1 | **Record and export a mix** | Turn an Auto-Mix or Set into one FLAC/MP3 with a tracklist, chapters and cover. Faster than real time | Auto-Mix bus, Edit Lab's renderer, `SetExportService` | L |
| E2 | **Release radar** | Follow artists and labels. ORBIT finds new releases, shows them on Home, and you choose what to fetch | Beatport and Deezer catalogue clients, `OwnedTrackIndex`, the download queue | L |
| E3 | **Set rehearsal** | Play only the transitions of a set, 30 seconds each, and mark them good or redo. Your marks teach Auto-Mix your taste | `TransitionPreviewPlayer`, transition ratings, issue 911 | M-L |
| E4 | **Headphone cue and a MIDI controller** | Hear the next track on a second output, control ORBIT with real knobs | Output backend, keyboard mapping; no MIDI code exists | L |
| E5 | **Phone remote** | A page on your home network: play, queue, search the library, like. Pairing code, off by default | Player and queue; needs a careful security design | L |
| E6 | **USB stick straight for CDJs / Engine DJ** | A stick that works without Rekordbox. The study is done; needs tests on real players | `ENGINE_DJ_AND_DEVICE_EXPORT_SPIKE.md` | XL |
| E7 | **Ask your library** | "Dark rollers around 174 without vocals that mix out of this one" gives a list you can save. Runs on the PC | CLAP similarity, key/tempo/vocal data, smart crates | L |

## 4. Order

1. **G1 play counting, with H1 and H3.** Small, repairs three places, and every day without it is history lost.
2. **G2 smart playlists back in the sidebar.** The work is lost for whoever makes one now.
3. **G3 connection check**, with the small repairs G7 and G8.
4. **E3 set rehearsal**, together with the open Cue Forge work (911) and G9. This is the heart of ORBIT.
5. **E1 record a mix.** The first thing people will share with others.
6. **E2 release radar.** Gives a reason to open ORBIT every day.

Later: G4, G5, G6, H2, H4 to H7, E7. E4 and E6 need hardware to test on. E5 opens the PC to the network, so its security
design comes before any code.

Not recommended now: plugins and skins (a lot of upkeep, little gain), video, and cloud sync (dropped earlier; Backup
covers it).

## 5. Not checked

This was a scan of the code, the open issues and the plans, not a test with real music or a real Soulseek account.
Sizes are estimates. Terms of Last.fm, Beatport and Deezer need a look before E2 or H5, above all if ORBIT is sold (681).
