# House Drop Detection ~0.5 s Offset Research

Status: Completed
Date: 2026-12-20
Scope: Root-cause audit of ~0.5 s (1-beat) drop placement offset on house / four-on-the-floor tracks and concrete improvement plan.
Context: Investigation triggered by Cue Forge screenshot showing `F [DROP 2]` and `Drop · 4` landing on beat 2 of bar 64 (on the green pre-drop ramp, ~1 beat before the red bass/kick attack), shifting derived `-8` and `-16` bar countdown cues by the same amount.

## Symptom & Impact

- On house tracks (120–130 BPM, 1 beat ≈ 0.46–0.50 s), auto-detected drops frequently land **~0.5 s (~1 beat) early/off**.
- In the observed Cue Forge screenshot, ruler numbers (`64`, `65`) are **1-based bar numbers** (`CueForgeWaveformControl.cs:625-675`), and both `F [DROP 2]` and the `Drop · 4` phrase strip start on **beat 2 of bar 64**, right on the green pre-drop swell ahead of the red low-end hit.
- `Engine/Cueing/DropCountdownCues.cs` (`Layout`, lines 152–177) computes `-8`, `-16`, and `-32` bar countdown cues by pure backward bar arithmetic (`t = dropTime - N * (240.0 / bpm)`), with no independent detection or re-snapping. Any 1-beat offset on a drop therefore propagates 1:1 to every pre-drop countdown cue, forcing manual double-checking of most tracks.

## Current Drop Detection Pipeline & Priority Cascade

Entry point: `Engine/Cueing/CueGenerationService.cs` (`GenerateCuesWithPath`, lines 211–323), called from `Services/AnalyzeTrackStructureJob.cs`, `ViewModels/CueForgeViewModel.cs`, and `Services/AudioAnalysis/CueDetrCueService.cs`.

1. **`WaveformDropFinder.Find` runs unconditionally** (`CueGenerationService.cs:225`) on `AudioFeaturesEntity.WaveformBlob`.
2. **Path 1 — Phrase Segments** (`GenerateCuesFromPhraseSegments`, `CueGenerationService.cs:327-510`):
   - Selected when `PhraseSegments.Count >= 2`, `realDropCount >= 2`, phrase coverage end ≥ 50% of duration (`MinPhraseCoverageRatio = 0.50`), and `!waveformKnowsBetter`.
   - `waveformKnowsBetter` (`CueGenerationService.cs:299-300`): ORBIT's own `Heuristic` phrases yield to Path 2 whenever `WaveformDropFinder` finds ≥ 1 drop. `User` and `RekordboxPSSI` phrases win Path 1.
   - Drop timestamps are copied via `SnapToBeat(drops[i].Start, bpm, downbeatAnchor)` (`CueGenerationService.cs:408, 462`). Optional DSP rescue only ever moves Drop 1 > 30 s earlier using `SubBassReturnTimestamps` + `SnapToBeat` (`CueGenerationService.cs:423-456`).
3. **Path 2 — DSP** (`GenerateCuesDsp`, `CueGenerationService.cs:591-745`):
   - **`WaveformDropFinder` overrides all other DSP votes** whenever it finds drops (`CueGenerationService.cs:672-687`).
   - Otherwise merges votes (2-bar clustering, `MergeDropCandidates`, lines 1282–1307) from `SubBassReturnTimestamps`, `NoveltyDropSignatures`, `FindEnergyJumpCandidates(EnergyCurve)`, genre-family candidates (`FourOnTheFloorAnalysisStrategy` → `StructuralStrippingReturnTimestamps`, weight `0.90f`), and `HintedDropTimestamp` (weight `0.95f`), then snaps via `SnapDropToGrid` (`CueGenerationService.cs:1265-1271`, 8-bar phrase snap if within `0.75 * bar`, else `SnapToBeat`).
4. **Path 3 — Heuristic** (`GenerateCuesHeuristic`, `CueGenerationService.cs:980-1060`): fallback transient clustering snapped to a 32-beat (8-bar) grid + `IntentClassifier`.

## Root Causes of the ~0.5 s (1-Beat) Offset

### 1. `WaveformDropFinder` coarse 125 ms / 20–250 Hz low band + 1-bar boxcar `Edge(t)`
- Files: `Engine/Cueing/WaveformDropFinder.cs:40-124`, `Services/AudioAnalysis/WaveformExtractionService.cs:90-180`.
- Input is the 8 Hz (**125 ms**) display waveform, where `bands[0]` covers **20–250 Hz** (`0.7 * meanPower + 0.3 * peakPower` per bucket). That band includes snare body, vocal chest, and low-mid risers, not just sub-bass/kick punch.
- Beat refinement (`beat = -3..+3`, lines 87–93) evaluates only a **1-bar boxcar step** `Edge(t) = Mean(t, t + bar) - Mean(t - bar, t)` with `OffBarMargin = 0.08` and left-edge indexing `Math.Round(t * _samplesPerSecond)` in `Band.Mean` (lines 118–123).
- A 1-beat pre-drop silence/breath, drum fill, or low-mid riser frequently pulls `Edge(t)` 1 beat early — or pushes a valid bar line onto beat 2/4 — because the detector never checks whether the chosen beat actually reaches post-drop kick/bass level.
- Uses constant-BPM projection `first + b * bar` (line 52) rather than stored `BeatTimes`.

### 2. Unfixed `-0.25 s` window-alignment bug in `SubBassDropoutEngine.DetectDropoutEvents`
- File: `Engine/Analysis/SubBassDropoutEngine.cs:146-157`.
- Non-overlapping 250 ms RMS windows are interpolated as `preciseTs = (i - 1 + frac) * EnergyWindowSeconds`, placing every sub-bass return **~250 ms early** (treating each window's RMS as its left edge instead of its center/right).
- This exact bug is already documented and measured in `Services/AudioAnalysis/BeatGridFitter.cs:437-445` (120 tracks against Rekordbox's grid: **48.9% landed at `-1 beat`**; shifting `+0.25 s` jumped Bar 1 agreement from **30.4% to 62.9%**, and **67.1% on FourOnTheFloor**).
- However, `ReturnWindowCompensationSeconds = 0.25` was only applied inside `BeatGridFitter.EnumerateBarPhaseEvents:513` — never in `SubBassDropoutEngine` itself or in `CueGenerationService.cs:630-635`. At 124–128 BPM (half-beat ≈ 0.23–0.24 s), `-0.25 s` crosses the half-beat boundary and snaps **1 full beat early**.
- `Engine/Analysis/StructuralStrippingEngine.cs:85-125` (Four-on-the-Floor 250 Hz low-pass detector) similarly reports unrefined 250 ms window starts (`i * 0.25`) without onset-peak refinement.

### 3. `RekordboxPssiService` beat-index shift + unverified Path 1 copy
- Files: `Services/Rekordbox/RekordboxPssiService.cs:234-274`, `Services/AnalyzeTrackStructureJob.cs:199-212`, `Engine/Cueing/CueGenerationService.cs:407-464`.
- `BeatToSeconds(beat)` converts Rekordbox's 1-based beat index via `beatGridSeconds[beat - 1]` (lines 247–252).
- When `BeatGridJson[0]` is ORBIT's `fit.PhaseSeconds` while `DownbeatOffsetSeconds` sits at beat index 1, 2, or 3 (or when lead-in differs from Rekordbox PQTZ beat 1), every PSSI phrase shifts by 1–3 beats. This directly matches the screenshot, where the unnumbered Rekordbox-style `Drop · 4` phrase and `F [DROP 2]` both start on beat 2 of bar 64.
- Path 1 copies `drops[i].Start` straight through `SnapToBeat` without checking the local low-end edge.

### 4. 1.0-second `EnergyCurve` window-start quantization
- Files: `Services/AudioAnalysis/EnergyAnalysisService.cs:97-125`, `Services/StructuralAnalysisEngine.cs:225-334`, `Views/Avalonia/Controls/CueForgeWaveformControl.cs:604-623`.
- Each `EnergyCurve[i]` integrates `[i, i+1)` seconds but is indexed and plotted at `t = i * 1.0 s`, introducing a **0–1.0 s (mean 0.5 s) early bias** in `HintedDropTimestamp` (vote weight `0.95f`), `FindEnergyJumpCandidates`, and the thin teal energy curve overlay on Cue Forge's waveform.

### 5. Minor visual offset: zoomed-in waveform left-shift (~62.5 ms)
- Files: `Views/Avalonia/Controls/WaveformColumnSampler.cs:29-37`, `Views/Avalonia/Controls/CueForgeWaveformControl.cs:494-497`.
- When zoomed in (`end - first <= 1`), `WaveformColumnSampler.Sample` linearly interpolates 125 ms buckets at left edge `first` rather than bucket center `first + 0.5`, shifting the rendered waveform graphics ~62.5 ms left relative to audio and grid time.

## Proposed Improvement Plan (House / Four-on-the-Floor)

1. **Short-window beat-onset refinement (±2 beats) around detected drops:**
   - Keep `WaveformDropFinder` / PSSI / DSP to identify the drop neighbourhood, then refine the exact beat with a short-window (1-beat / 250 ms) low-end attack + post-drop level gate (requiring the selected beat's low band to reach the post-drop kick level rather than staying on a quiet pre-drop swell), corroborated by sub-bass return / spectral-flux peak within ±1 beat.
   - Use stored `BeatTimes` when available instead of constant-BPM `first + b * bar`, and fix bucket-center indexing in `WaveformDropFinder.Band.Mean`.
2. **Respect verified bar phase on Four-on-the-Floor tracks:**
   - When the beatgrid is Rekordbox-sourced, user-verified, or has high `BarPhaseAgreement`, prevent `WaveformDropFinder` from jumping off beat 1 onto beat 2/4 due to a pre-drop drum fill or riser.
3. **Fix `SubBassDropoutEngine`'s `-0.25 s` window-alignment bug at the source:**
   - Adjust return timestamp interpolation to use window center/right consistently, and update/remove `BeatGridFitter.ReturnWindowCompensationSeconds` so compensation is not double-applied.
   - Apply comparable window-center/onset refinement to `StructuralStrippingEngine` return timestamps.
4. **Fix `RekordboxPssiService` beat-1 anchoring:**
   - Anchor Rekordbox 1-based beat indices properly against `BeatGridJson` / `DownbeatOffsetSeconds` instead of blindly indexing `beatGridSeconds[beat - 1]` when `grid[0]` is not Rekordbox Beat 1.
   - Optionally allow a tight ±1 beat local low-end edge snap when a PSSI drop lands on a silent/pre-drop beat.
5. **Benchmark & validate before/after:**
   - Run `Tests/CueBenchmark` (`--user-drops --min-cues 1` and `--rekordbox-analysis`) against a **read-only copy** of `library.db` to measure `-1 beat / 0 beat / +1 beat` hit rates on house tracks and verify DnB/other genres do not regress.
   - Add targeted failing-first unit regression tests for each fix and run `.\Tools\validate.ps1`.

## Implemented Changes

- **`Engine/Analysis/AnalysisPipeline.cs` & `Engine/Analysis/AnalysisPipelineResultBuilder.cs`**: Added `BeatTimes` (parsed from `BeatGridJson`) and `TrustBarPhase` (`GridVerified`, `GridSource == "Rekordbox"`, or `GridSource == "User"`).
- **`Engine/Cueing/WaveformDropFinder.cs`**:
  - Extended `Find` with optional `beatTimes` and `trustBarPhase` parameters and added `RefineDropTime` to refine non-waveform DSP fallback picks against the waveform bass edge.
  - Replaced integer `Math.Round` bucket indexing in `Band.Mean` with exact fractional prefix-sum interpolation.
  - Added stored `BeatTimes` grid support (aligned within half a beat of `downbeat`).
  - Upgraded beat refinement to combine 1-bar edge and 1-beat local attack weighted by full-bass arrival ratio, with a stricter `VerifiedOffBarMargin = 0.25` when `trustBarPhase` is true and Beat 1 already reaches `ArrivalFloorRatio = 0.65` of drop bass.
- **`Engine/Analysis/SubBassDropoutEngine.cs` & `Services/AudioAnalysis/BeatGridFitter.cs`**: Exposed shared `SubBassDropoutEngine.ReturnWindowCompensationSeconds = 0.25` (keeping `DetectDropoutEvents` backward-compatible with persisted `SubBassReturnTimestampsJson` rows) and reused it in `BeatGridFitter`.
- **`Engine/Analysis/AnalysisPipelineResultBuilder.cs`** (follow-up 5167e097): applies `ReturnWindowCompensationSeconds` once when loading stored `SubBassReturnTimestampsJson`, so every consumer (DSP votes, phrase DSP rescue, heuristic path, Breakbeat strategy, IntentClassifier) sees the same corrected time; the `DropTimeSeconds` fallback is not shifted. (The first version shifted at three call sites in `CueGenerationService`, which also shifted the fallback and missed the Breakbeat strategy.)
- **`Engine/Cueing/CueGenerationService.cs`**: Passed `BeatTimes` / `TrustBarPhase` into `WaveformDropFinder`, refined non-waveform DSP fallback drops via `WaveformDropFinder.RefineDropTime`, and snapped phrase/DSP drops onto stored `BeatTimes` when aligned.
- **`Engine/Cueing/CueGenerationService.cs` (`SnapDropToGrid`)**: Uses the 8-bar phrase line only when it is already the nearest beat (`<= 0.5 * beat`); otherwise snaps to the nearest beat so compensated returns are not pulled up to a full bar off.
- **`Engine/Analysis/StructuralStrippingEngine.cs`**: Reports the return window's center (`(i + 0.5) * windowSeconds`) as the unbiased estimate instead of the raw window start (which was up to one 250 ms window early).
- **`Services/Rekordbox/RekordboxPssiService.cs`**: Loaded the sibling `.DAT` PQTZ beat grid in `AnalyzeAsync` via `ResolvePhraseBeatGrid` so 1-based PSSI beat indices align with Rekordbox's own Beat 1 instead of ORBIT's `BeatGridJson[0]`.
- **Tests**: Added regression tests in `WaveformDropFinderTests.cs`, `CueGenerationServiceTests.cs`, `StructuralStrippingEngineTests.cs`, and `RekordboxPssiServiceTests.cs`.

## Verification Notes

- Unit tests, Architecture guards, build, and analyzer checks were executed via `Tools/validate.ps1`.
- Cue benchmark, 2026-12-20, master 16a16bcb vs PR #907 (read-only library copy):

  | | master | PR #907 |
  |---|---|---|
  | User drops: Drop 1 ≤½ beat (n=20) | 40% | 50% |
  | User drops: Drop 1 median abs error | 0.38 s | 0.22 s |
  | Rekordbox analysis: Drop 2 ≤½ beat (n=54) | 37% | 46% |
  | Rekordbox analysis: Breakbeat Drop 1 ≤½ beat (n=15) | 27% | 53% |
  | Median signed error, Drop 1 / Drop 2 | −0.10 / −0.22 s | 0.00 / −0.06 s |

  ≤1 bar unchanged everywhere; beat grid identical. Not covered: the `StructuralStrippingEngine` window-centre change (needs re-analysis from audio) and the PSSI `.DAT` grid change (PSSI tracks are skipped as circular).
- Manual Cue Forge inspection: not yet done.

## Follow-up on Root Causes 4 and 5 (2026-12-20)

- **#4 EnergyCurve window start: measured, not changed.** `FindEnergyJumpCandidates` picks the first window whose following average beats the preceding one, so its error runs both ways rather than a constant 0.5 s early. Moving its candidates to window centres changed nothing in either benchmark (0 pt on every row): once `WaveformDropFinder` runs, energy-jump votes never decide a drop. The Cue Forge energy overlay draws each window across its own second, so it has no offset either.
- **#5 Zoomed-in waveform shift: fixed.** `WaveformColumnSampler` read sample k at index k although it describes k + 0.5, drawing the waveform 62.5 ms early, and narrow columns straddling a sample boundary took the peak branch (the louder neighbour up to a column early). It now interpolates at the column centre in sample-centre terms whenever the column is at most one sample wide.
- Pre-existing unrelated `MEMORY_INDEX.md` entries remain unedited (noted during `Tools/validate-memory-governance.ps1`).
