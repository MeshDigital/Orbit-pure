# Cue accuracy benchmark (plan item H0)

Regenerates ORBIT's auto cues with the real `Engine.Cueing.CueGenerationService` and compares them
with hand-placed Rekordbox cues. It is read-only, it is not part of the app build or the unit tests,
and it refuses to open the live `library.db`.

## Run

1. Snapshot the library. This is safe while ORBIT is running, because it uses SQLite's online backup
   and opens the live database read-only:
   ```
   python -c "import sqlite3; s=sqlite3.connect('file:C:/Users/<you>/AppData/Roaming/ORBIT/library.db?mode=ro', uri=True); d=sqlite3.connect('library_copy.db'); s.backup(d)"
   ```
2. Run the benchmark:
   ```
   dotnet run --project Tests/CueBenchmark -c Debug -- --db library_copy.db --reference rekordbox_cues.json --summary baseline.json
   ```
   - To read cues straight from Rekordbox instead of a snapshot, leave out `--reference`. Hand-placed
     cues only exist in a device export (`<drive>\PIONEER\USBANLZ`), so the export drive must be
     attached.
   - Add `--dump-reference file.json` to save those cues as a snapshot for later runs.
3. After changing detection code, run again with `--compare baseline.json` to see the deltas.
   Use `--trace "<part of a filename>"` to print one track's reference cues next to its generated cues.
4. Beat-grid work:
   - `--refit` re-fits BPM and grid from the stored beat ticks with `BeatGridFitter`, in memory only.
   - `--refit-downbeat` does the same and also re-picks the downbeat from the sub-bass events.
     This shows how the library will look after `BeatGridRecomputeService` runs.
   - `--fit-stats` dry-runs the fitter over every analysed track in the copy and prints timing and
     BPM distributions. No reference cues are needed.

## Reference: Rekordbox's own analysis (recommended)

`--rekordbox-analysis` (instead of `--reference`) reads Rekordbox's local analysis cache,
`%AppData%\Pioneer\rekordbox\share\PIONEER\USBANLZ`, which holds about 1,300 tracks. That gives
roughly 800 scorable tracks against ORBIT's library, versus 84 from hand cues.

For each track, it takes three things from the cache:
- **Grid and markers:** the PQTZ beat grid, with BPM and downbeats, and the PSSI phrase starts as
  markers.
- **Drops:** the start of each "Chorus" phrase run counts as a drop.
- **Circular tracks are skipped:** tracks where ORBIT already uses Rekordbox's phrases as input.

This is Rekordbox's automatic analysis, not a DJ's hand placement. But it's independent of ORBIT
and industry-standard, which makes it a good large-scale check. Use the hand-cue reference for
"what this DJ actually does".

### Every genre, without the circular tracks

`--without-rekordbox` pretends Rekordbox never analysed the tracks: its phrases, and the drop times
that can come from them, are hidden from ORBIT. Every matched track can then be scored, about 2,500
instead of 65, and the "Drops by genre" table covers every genre with at least 20 drops. Use this for
changes to ORBIT's own drop detection, and `--rekordbox-analysis` for what the app does today. The beat
grid still comes from Rekordbox on many of these tracks, so the bar line is better here than on a track
Rekordbox never saw.

Drops within one bar of Rekordbox's, 2026-12-15, before and after `WaveformDropFinder`:

| Tracks | Drop 1 | Drop 2 |
|---|---|---|
| Rekordbox hidden (2,511) | 27 % → 65 % | 30 % → 54 % |
| As the app runs (65) | 23 % → 68 % | 39 % → 63 % |
| `--user-drops`, placed by hand (18) | 22 % → 56 % | (1 track) |

`WaveformDropFinder`'s constants were chosen on half of the tracks (split by a hash of the filename)
and checked on the other half: 63 % and 42 % there, against 24 % and 19 % before (measured without the
fill-in for a missing Drop 2).

The genre is resolved as in the app, from your library genre first.
`ORBIT_BENCH_METADATA_GENRE=0` uses only the audio model's label.

Experiment switch: `ORBIT_BENCH_PHRASE_SOURCES=RekordboxPSSI` limits which stored phrase
sources may drive the phrase path. Leaving out `Heuristic` forces those tracks through the DSP path,
which makes it a test bed for DSP changes.

## Reference: your own drops (best for tuning DnB)

`--user-drops --min-cues 1` scores ORBIT's auto drops against every Drop cue you placed or edited
yourself, in Cue Forge or the Flow Builder cue editor, read from the library copy. This is the gold
reference: each drop you set by hand becomes a test case. The "by genre family" rows show the DnB
(breakbeat) numbers. Once a few dozen DnB tracks have hand-set drops, tune the detection against
this reference and keep only changes that improve it.

## What it measures

- **Grid alignment:** whether each hand cue lands on an ORBIT beat, bar line and 8-bar phrase line,
  where the grid is BPM + downbeat anchor, the grid that every generated cue is snapped to.
  - Random placement scores about 50% on-beat and about 12% on-bar.
  - A drop between the first 90 s and the part after 180 s means the tempo drifts.
- **Coverage:** the distance from each hand cue to the nearest generated cue.
- **Drops:** these are *inferred*: a pair of hand cues 8 bars apart is read as a countdown, with the
  drop 8 bars after the second cue.
  - **Caveat (2026-09-27):** in the current reference set, most hand cues are phrase markers every
    8 bars through the intro (bars 1/9/17/25/33), not countdowns. So this inference often "finds"
    drops that aren't there, and the drop numbers are **not trustworthy yet**.
  - A drop reference that doesn't depend on this inference is plan item H0b.

## BPM, key and beats: Essentia vs the in-process engine vs MusicalKeyCNN (#698)

`--tempo-key <cache.json>` runs both tempo/key back ends, and MusicalKeyCNN for key, on the same
audio and scores them against Rekordbox's beat grids from its local analysis cache. Both outputs go through the app's own steps
(BpmDetectionService, KeyDetectionService, BeatgridDetectionService, the downbeat pick and
BeatGridFitter); genre-based octave correction and adopting Rekordbox's grid are left out.

```
dotnet run --project Tests/CueBenchmark -c Release -- --db library_copy.db --tempo-key tk_cache.json --tempo-key-limit 150 --tempo-key-parallel 4 --csv tk.csv
```

- Essentia takes about 30 s a track, so results are cached in the json and the run can be resumed.
- `--tempo-key-rerun-inprocess` re-runs only the in-process engine and reuses Essentia's cached
  results; `--tempo-key-cached-only` also skips tracks Essentia hasn't scored yet. Use these while
  changing `InProcessTempoKeyEngine`.
- The sample is fixed: tracks are ordered by a hash of the filename, not alphabetically.
- `--tempo-key-rekordbox-keys <keys.json>` also scores keys against Rekordbox's. Make the file from a
  **copy** of Rekordbox's database (never the live one):
  `dotnet run --project Companions/RekordboxBridge -- keys --db master_copy.db > rb_keys.json`.

What the numbers mean:
- **BPM:** exact (within 0.05 BPM), close (0.5), Acc1 (4 %), Acc2 (Acc1 or a ×2, ×½, ×3, ×⅓ octave
  error). Rekordbox's own octave isn't consistent (some DnB at 174, some at 87), so read Acc1 and
  Acc2 together.
- **Beats:** share of Rekordbox beats within ±70 ms of the engine's grid, over the whole track and
  the first/last 60 s (drift). **Offset** is the median signed distance.
- **Downbeats:** here the downbeat is the strongest of the first four beats. In the app,
  BeatGridFitter also re-picks it from the sub-bass structure events, which this mode doesn't
  compute, so this column understates the app.
- **Key:** no reference here is checked by ear. Rekordbox's key is its own analysis (or a tag it
  took over); the file's key tag is often Beatport's or Mixed In Key's. Both are reported, on the
  tracks where every engine has a key: exact, the MIREX score (1 exact, 0.5 a fifth away, 0.3
  relative, 0.2 parallel) and "near" (same or a neighbour on the Camelot wheel, what a DJ can mix).

Key results, 2026-12-06 (150 tracks of the owner's library, mostly DnB and house):

| Engine | vs Rekordbox (137): exact | MIREX | near | vs file tag (23): exact | MIREX | s/track |
|---|---|---|---|---|---|---|
| Essentia | 40 % | 53.3 | 65 % | 43 % | 53.9 | 36 (with BPM) |
| InProcess | 44 % | 52.3 | 49 % | 39 % | 50.0 | 2.0 (with BPM) |
| MusicalKeyCNN | **80 %** | **83.6** | **85 %** | **83 %** | **85.7** | 0.4 |

The in-process engine's misses are mostly the parallel key (31 %: C minor for C major); Essentia's
are spread over fifths and unrelated keys. Rekordbox agrees with the file tags on 21 of those 24
tracks and with Essentia on 40 %, so it is not just ORBIT's own keys fed back. MusicalKeyCNN is
therefore the default key detector in AudioAnalysisService (step 5b); the other engines' key stays
when its model is missing.

## Energy score (#697)

`--energy <cache.json>` measures `EnergyScorer`'s features on library tracks (every track with a
hand-set energy, then a fixed sample of calm, intense and other genres) and reports:

- each feature's spread (5th, 50th and 95th percentile; the scorer's anchors come from these) and how
  well it separates calm genres (ambient, jazz, soul, …) from intense ones (DnB, techno, dubstep, …);
- the old and new score histograms, and calm-below-intense AUC for both;
- the mean new score per genre;
- once at least 5 tracks have a hand-set energy (Library → Set energy), the mean error and rank
  correlation against those. That's the check the score is ultimately tuned against.

```
dotnet run --project Tests/CueBenchmark -c Release -- --db library_copy.db --energy energy_cache.json --energy-per-group 150
```

Features are cached; after changing anchors or weights in `EnergyScorer`, run again without deleting
the cache. Delete it after changing how a feature is measured.

### Section energies

`--energy-sections <n>` checks the section energies (the per-second fixed-scale curve, read per
section) against Rekordbox's own phrase analysis, which ORBIT's energy never fed: n tracks that have
Rekordbox phrases with both a Drop and a Breakdown. The old method (the track's RMS scaled to its own
quietest and loudest second) and the new one score the very same Rekordbox sections. It reports the
mean score per label, how often the drop scores above the breakdown within a track, whether an
intense track's drop scores above a calm track's drop (AUC), and how far the track score sits from
its drops.

```
dotnet run --project Tests/CueBenchmark -c Release -- --db library_copy.db --energy-sections 300 --energy-parallel 6
```

Result on 300 tracks (4,673 sections, 2026-12-06):

| | Old (per-track scale) | New (fixed scale) |
|---|---|---|
| Mean score: Intro / Build / Drop / Breakdown / Outro | 4.2 / 6.2 / 8.4 / 6.4 / 5.7 | 2.9 / 4.6 / 6.6 / 4.5 / 4.4 |
| Drop above breakdown, same track | 81 % | 77 % |
| Intense genre's drop above a calm one's (AUC) | 0.53 | 0.89 (only 5 calm tracks) |
| Track score vs its drops | | mean gap 0.94, 63 % within 1 point |

Sections are now comparable between tracks, at a small cost inside a track: the old scale stretched
every track over the whole range.
