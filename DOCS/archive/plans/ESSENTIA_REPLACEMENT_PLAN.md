# Essentia replacement plan (2026-12-04)

**Archived 2027-01-02: done.** Checked against the 0.7.1 code. Related: #681 (licensing), #701 (the epic, closed). Not legal advice.

| Step | Result |
|---|---|
| 1. Unused files | Done (#696, #705). CUE-DETR is an optional download |
| 2. Energy score | Done (#697): fixed 1-10 scale, re-score of existing tracks, energy set by hand |
| 3. BPM, key, beats | Done (#698): ORBIT's own `InProcessTempoKeyEngine` and MusicalKeyCNN. The Essentia program is gone |
| 4. Genre, mood, similar tracks | Done (#699): LAION CLAP is an optional download. The installer no longer contains the non-commercial models |
| 5. Clean up | Mostly done (#700) |

**Left over from step 5** (see #807):

- The Discogs-EffNet, MTG-Jamendo and mood models are still in the repository under `Tools/Essentia/models`, and `AudioAnalysisService` still uses them when CLAP is missing and the files are present.
- The `models-2026-11-30` GitHub release still offers the Essentia program and those models for download.
- `Tools/Essentia/models/README.md` lists models that are gone, and `README.md` still says that non-commercial genre and mood models are bundled.

Everything below is the plan as written on 2026-12-04.

**Goal:** better analysis, a smaller and faster ORBIT, and no parts that stop it being sold.

**Rule for every step:** measure the new part against the old one on real music first. Replace only when the new part is at least as good.

## The plan in short

| Step | What | Gain | Size of job |
|---|---|---|---|
| 1 | Delete unused Essentia files; make CUE-DETR an optional download | Windows zip from 673 MB to about 145 MB | Small |
| 2 | New energy score | Energy levels that mean something | Medium |
| 3 | Replace the Essentia program (BPM, key, beats) | Faster analysis, AGPL part gone | Medium to large |
| 4 | Replace the Essentia AI models (genre, mood, similar tracks) | Non-commercial parts gone | Large |
| 5 | Clean up and check licences again | #681 updated | Small |

Steps 1 and 2 need no new model. Step 4 removes the blocker for selling ORBIT; do it before 2 and 3 if selling becomes urgent.

## Where Essentia is used, the risk, and the replacement

| Essentia part | Used for | Risk | Replacement |
|---|---|---|---|
| 21 old `.pb` model files | **Nothing.** The shipped Essentia program cannot run them | Non-commercial files shipped for no reason; 374 MB of the 673 MB Windows zip | Delete |
| `essentia_streaming_extractor_music.exe` | BPM, key, beat positions; also onset rate, danceability and spectral values | AGPL-3.0. Built from modified source, so we cannot point to the exact code. Slow: median 28 s per track (8 FLAC files) | ORBIT's own `InProcessTempoKeyEngine`, or the small models in step 3 |
| `discogs-effnet-bsdynamic-1.onnx` | Style detection, similar tracks, input for the genre and mood models | **Non-commercial: blocks any sale** | A permissive audio model, step 4 |
| `mtg_jamendo_genre` model | Genre | Same | Same |
| Five `mood_*` models | Happy, sad, relaxed, party, aggressive | Same | Same, or drop mood labels that prove unreliable |

Energy, loudness, waveforms, stems and vocal detection do not depend on these models. CUE-DETR sits in the Essentia folder but is MIT-licensed and not part of Essentia.

Removing Essentia does not make a **closed-source** sale possible: Soulseek.NET (GPL-3.0) still prevents that, see #681.

## Step 1: Delete what is not used

- Delete `Tools/Essentia/models/*.pb`, the saved `.htm` pages there, `profile_tier1-3.yaml` and `Data/Essentia/profile.yaml`. No code loads them.
- Stop shipping developer scripts. `SLSKDONET.csproj` copies all of `Tools/`, so users currently receive files such as `reset-database.ps1`.
- Take `cue-detr.onnx` (154 MB in the zip) out of the installer. Settings > Components can already download it. It runs from the track menu and, when its setting is on, in Prep for Mix. Today Prep for Mix skips it silently if the file is missing; both places must offer the download instead.

**Done when:** a clean install analyses a track with the same results as before, and the CUE-DETR download is offered in both places and works.

## Step 2: Energy score

**Problem (measured on 4,670 scored tracks):** 94% score 7, 8 or 9, and none score below 5. Ambient averages 8.0 and Techno 8.1. `EnergyAnalysisService` scales each track against its own quietest and loudest moments, so tracks cannot be compared. `AnalyzeTrackStructureJob` then overwrites the result of the other scorer, `EnergyScoringService`.

**Solution:** one scorer that replaces both.

1. Measure the loudest sections of the track: loudness (existing `IntegratedLoudnessMeter`), kick and bass strength, onset density, spectral change and brightness.
2. Convert each to a fixed scale, so a score never changes because other tracks were added.
3. Use the same scale for the energy of each section.
4. Add a way to set energy by hand. The `ManualEnergy` field exists but no screen edits it, and no track has a value.
5. Rate 50 to 100 tracks by hand. Tune on half, test on the other half.
6. Check everything that uses energy (Flow Builder, playlist ordering, Rekordbox export), because it has only ever seen scores of 5 to 9.

Existing tracks need a re-scan. 4,682 tracks also still hold loudness on an old, wrong scale; the same scan corrects it.

**Done when:** on the test half, the new score is clearly closer to the hand ratings than the old one, and ambient scores well below techno.

## Step 3: BPM, key and beats

**Compare first.** Extend `Tests/CueBenchmark` to run each option on the same tracks:

| Option | Covers | Size | Licence |
|---|---|---|---|
| Essentia (today) | BPM, key, beats | 24 MB | AGPL-3.0 |
| ORBIT's `InProcessTempoKeyEngine` | BPM, key, beats | 0 MB | ORBIT's own |
| [Beat This!](https://github.com/CPJKU/beat_this) small model | Beats and the first beat of each bar | 8 MB | MIT, code and weights |
| [MusicalKeyCNN](https://github.com/a1ex90/MusicalKeyCNN) | Key | 2 MB | MIT |

- **BPM and beats:** compare with Rekordbox's beat grids. This PC has 3,107 Rekordbox analysis files.
- **Key:** use about 100 tracks with a key checked by ear. Rekordbox's key is not a safe reference: in MusicalKeyCNN's own test it was right 57% of the time, against 67% for MusicalKeyCNN and 69% for Mixed In Key.
- The two models must be converted to ONNX, and their audio preparation rebuilt in C#. Skip this if ORBIT's own engine is already good enough.
- The in-process engine does not produce the chord data that `HarmonicAnalysisService` uses for secondary keys. Replace it or remove that use.

**Done when:** the winner is at least as accurate as Essentia on BPM, beats and key, and faster. Then make it the default, keep Essentia as a fallback for one release, and delete it after that.

## Step 4: Genre, mood and similar tracks

| Option | Size | Licence | Notes |
|---|---|---|---|
| [LAION CLAP, small](https://huggingface.co/laion/clap-htsat-unfused) | about 34 MB compressed | Apache-2.0 | First choice. Can score any genre or mood from a text description |
| [musicnn](https://github.com/jordipons/musicnn) | about 10 MB | ISC | Smallest model trained on music |
| [EfficientAT](https://github.com/fschmid56/EfficientAT) | about 20 MB | MIT | Trained on general sound, not music |
| Discogs-EffNet (today) | 23 MB with its add-ons | Non-commercial | Baseline to beat |

**Not an option:** MERT, and Music2Emo which needs it (non-commercial), and MAEST (same terms as today's models).

1. Score all options with `Tests/GenreBenchmark`, on Drum & Bass, Dubstep, Techno and House.
2. Train a small genre model on trusted genre tags, not on the output of today's models. That keeps the non-commercial terms out of the new one.
3. With CLAP, calculate the genre and mood descriptions once and ship only the results. The 127 MB text model is then not needed.
4. Check similar tracks by ear: 20 tracks, old and new results side by side.

The whole library needs a re-scan for this. Only 211 tracks have up-to-date data from the current model, so most need one anyway. **Do not re-scan genre before this step is decided.**

**If nothing is good enough:** ask UPF for the price of a commercial licence (mtg-info@upf.edu), or move today's models out of the installer and offer them as an optional download in a free edition.

**Done when:** genre accuracy is not worse in any of the four genres, and similar tracks are at least as good.

## Step 5: Clean up

- Remove the Essentia classes, settings, Components entries and setup checks. Rename `EssentiaOutput`, which ORBIT's own engine also uses.
- Delete the Essentia files from the `models-2026-11-30` GitHub release. Older app versions download them from there, so do this last.
- Regenerate `THIRD-PARTY-NOTICES.md` and update #681.

## Remaining risk

Permissive models can still be trained on copyrighted music; the Beat This! authors say so themselves. Ask a lawyer about this before selling.

## How the numbers were measured

On 2026-12-04, from the v0.5.2 Windows zip, a read-only look at the owner's library (6,118 analysed tracks), and the licence files or model pages linked above. Not measured yet: the speed and accuracy of any replacement.
