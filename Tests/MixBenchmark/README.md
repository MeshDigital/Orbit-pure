# Auto-mix benchmark (#599, epic #596)

Scores the transitions real playback would play, for every consecutive pair of downloaded tracks in
your playlists. It uses the same code playback uses:
- `PlaybackTransitionDecider`, which chains `TransitionResolver` and `TransitionPlanService` into
  `TransitionPlanner`;
- the player's own timing rules: `AudioPlayerService.LatestMixStart`, the transition length, and
  `TempoSyncRatio`.

The benchmark isn't part of the app build or the unit tests. It runs against a **copy** of the
library database and refuses to open the live `library.db`.

This tool covers both **Part A** (plan level, fast, no audio rendered) and **Part B** (`--audio`, offline audio render through the MX1 gain/varispeed/resampling/equal-power crossfade path).

## Run

1. Snapshot the library. This is safe while ORBIT is running, because it uses SQLite's online backup
   and opens the live database read-only:
   ```
   python -c "import sqlite3; s=sqlite3.connect('file:C:/Users/<you>/AppData/Roaming/ORBIT/library.db?mode=ro', uri=True); d=sqlite3.connect('library_copy.db'); s.backup(d)"
   ```
2. Run Part A (plan level):
   ```
   dotnet run --project Tests/MixBenchmark -- --db library_copy.db --summary baseline.json
   ```
   Or include Part B (offline audio render for the first N beat-matched pairs):
   ```
   dotnet run --project Tests/MixBenchmark -- --db library_copy.db --audio --audio-pairs 25
   ```
   It first mixes three pairs of click tracks and stops if they don't stay together. Audio scores from
   before 2026-12-28 used the wrong incoming speed and at most 32 s of each mix; don't compare with them.
3. After changing planning or playback code, run it again on the **same** copy with
   `--compare baseline.json` to see the deltas.
   - `--worst 20` lists the beat-matched pairs with the largest phase error, with both tracks' grid,
     intro and drop data.
   - `--trace "<artist or title>"` prints every pair whose outgoing track matches.
4. Drift checks (DD2, epic #910):
   - `--drift` measures how far two beat-matched decks slide apart after 16, 32, 64 and 128 bars. It
     plays the incoming grid at the player's own speed (`TempoSyncRatio`) and compares it with the
     outgoing grid. Add `--worst 10` to list the pairs that slide most.
   - `--grid-audio 200` checks whether the audio itself follows the grid, for 200 tracks spread over
     the library. It decodes each file, finds the kicks and measures how far they slide against the
     grid, in ms per minute. It runs three synthetic self-tests first. It is slow (it decodes audio),
     and many tracks can't be measured because they have no steady kick.

## What it measures

- **path.\***: how each pair mixes.
  - `Saved`: your own transition, or the pair's earlier mix.
  - `Planned`: the structure plan.
  - `EchoOutFallback`: a pair that isn't mix-ready.
- **fallback.\***: why a pair fell back to echo-out: no analysis, no beat grid, or a tempo jump over 6 %.
  `tempo_jump_but_half_double` counts the jumps that the player's tempo sync would fold, such as
  87 vs 174 BPM.
- **clamped.pct**: how often `LatestMixStart` moved the mix-out earlier so the transition fits
  before the end of the track. A clamped start is usually off the grid.
- The grid scores below cover **beat-matched mixes only**. An echo-out doesn't try to line beats up.
  - **start.\* / entry.\***: whether the mix-out point (outgoing track) and the mix-in point
    (incoming track) sit within 10 ms of a real beat tick, on a bar line, or on an 8-bar phrase line.
    Bars and phrases are counted from the track's first downbeat.
  - **phase_error.\***: how far apart the two decks' beats are at the moment the incoming deck starts
    (median, p95, share over 20 ms). Above about 20 ms, kicks audibly flam.
  - **bars_aligned.pct**: whether the two downbeats line up, not just the beats.
- **tempo.\*** and **key.\***: the pairs' tempo and Camelot relations. These are reported only, and
  never shown in the app.

## Drift results (2026-12-22, DD2)

Library copy: 4,831 grids, 3,735 beat-matched pairs.
- **The mixer doesn't drift.** `VariSpeedSampleProvider` keeps an exact fractional read position, and
  the incoming speed is set once from the two BPMs. Two decks can only slide apart when a track's BPM
  doesn't match its own grid, or when the audio doesn't match the grid.
- **98.2 % of grids are perfectly even**, and their stored BPM matches their tempo to within 0.001 %
  (median).
- **82 grids are raw tracker ticks** that `BeatGridFitter` couldn't fit. All of them come from
  Analysis. Their ticks sit on 512-sample frames, so the gaps alternate between two tempos and the
  stored BPM is wrong (for example 172.27 instead of 174).
  - Before the guard, 1.9 % of pairs slid more than 1/8 beat within 16 bars.
  - **After the guard** (`BeatGridFitter.HoldsBpm` in `TransitionPresetLibrary.RequiresUnreadyFallback`),
    no pair slides that far at any length. 72 pairs (1.5 %) now echo out instead (23.6 → 25.1 %).
    After 64 bars the median slide is 1.0 ms and the largest is 19.8 ms.
- **The audio check is less certain.** In 200 tracks, 132 had no steady kick to measure. Of those
  measured, the median slide is 2.1 ms per 64 bars, but about a quarter slide more than 20 ms. Some of
  that may be the arrangement (breaks, fills) rather than the grid.

## Not measured here

- The actual timing of two output devices.
- The 50 ms control loop.
- Loudness across the overlap.

All three need rendered audio: that's Part B, with MX1 (#600).

## Baseline (2026-11-27)

4,646 pairs in 43 playlists; 3,158 of them are beat-matched with both grids.

- **Paths:** 67.9 % Planned (Drop Sync 54.2 %, Relaxed 11.2 %, Rolling 2.6 %) and 32.0 % echo-out.
  Almost all echo-outs are tempo jumps (31.5 %), and 6.6 % of all pairs are half/double-time jumps.
- **Before the incoming-entry fix in the same PR:**
  - entry on a bar: 94.1 %;
  - bars aligned: 95.9 %;
  - phase error: p95 39.4 ms, and 5.7 % of mixes over 20 ms.
- **After the fix:**
  - entry on a bar: 99.1 %;
  - bars aligned: 98.6 %;
  - phase error: p95 5.0 ms, and 2.0 % over 20 ms.

  Most of the remaining 2 % are Drop Sync mix-outs that sit 240–280 ms off the real beat ticks.
  These tracks don't fit the planner's constant-BPM grid (see #601).
