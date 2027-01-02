# ORBIT accuracy plan 2027

Sync, Auto-Mix, cues and genre. Written 2026-12-28 from four read-only investigations.

**Main finding:** the first gains come from repairing and connecting what ORBIT already has. New models come after that.

- **Checked**: read in the code or counted in the owner's library (read-only) and checked a second time.
- **Reported**: found by one investigation, not checked again.
- **Guess**: judgement, no measurement.

Accuracy "against Rekordbox" means agreement with its automatic analysis. That is not the truth: its first drops matched
only 30 % of the owner's own (40 tracks, reported).

Effort: **S** hours, **M** about a day, **L** several days.

## Wave 1: repair

| # | Problem | Fix | Effort | Measure |
|---|---|---|---|---|
| AC1 | **Old automatic phrases carry Rekordbox's name.** 2,292 of 2,594 "Rekordbox" phrase maps have heuristic-only embeddings, 1,315 run past the end of the song. `PhraseBarMigrationService.cs` stamped existing rows with the wrong source, and cue generation trusts that source. *Checked.* Their first drop agrees with the real import on 534 of 2,570 tracks. | Back up, rebuild from the stored Rekordbox import, reject maps past the track end, add a test. Leave user and locked cues alone. | S-M | Same comparison before and after; stop skipping these tracks in CueBenchmark |
| AC2 | **The clock for the next mix drifts.** Start is `file position / current speed`, but the bus counts output frames and isn't corrected when speed returns to normal after a tempo-matched mix. *Checked in code, not reproduced.* Example: 1 % over 90 s is about 0.9 s. | Reproduce first, then schedule from the deck's real position. | S | Three-track click render, every start within 5 ms |
| AC3 | **Grids half a beat off.** 487 of 2,126 tracks (23 %) whose BPM matches Rekordbox. The guard that adopts Rekordbox's grid rejects exactly these. 467 of them have confidence 0.6 or more, so review never shows them (reported). *Count checked; which side is right is not, least of all for drum & bass.* | Compare low-band onsets on the beat and half a beat later; flip only on a clear win. Let the guard recognise a uniform half-beat shift. | S-M | New half-beat column in `CueBenchmark --tempo-key`, then AC8 |
| AC4 | **The genre model's answer is overwritten.** CLAP writes a genre, but fusion reads only the retired models, so a rhythm guess can replace it. It is also scored before BPM is known. *Checked.* | Feed CLAP into fusion after BPM, calibrate it, make the style backfill understand CLAP. Fix "Hard House" and "Tropical House" landing in House. | S-M | GenreBenchmark with a CLAP mode. **Done 2026-12-28:** right on 410 file-tagged tracks 72.7 % → 76.8 %, house found 10 → 19 of 25, drum & bass labels that are right 75 % → 87 %. Many of the remaining "mistakes" are drum & bass with a wrong tag ("Electro"). |
| AC5 | **Done 2026-12-28.** Set order is one search: folded tempo, a steep cost over 6 % (can't be beat-matched), keys, and the energy curve as a cost on each place. "Match key", "Max tracks" and "Energy jump" work; the default range is 70-190 BPM. Mix checks the list when it starts and offers a smoother order for that session. The glide back to a track's own tempo survives loading the next track. | The planner looks at tempo jumps only when deciding to ask. | - | 25 real playlists, 4,104 track changes: tempo jumps 29.7 % as saved, 14.0 % old order, 2.0 % new. Keys within one step 90 % both |
| AC6 | **Preview and live differ for Relaxed.** Live multiplies a linear fade by a linear band swap: about -9 dB in the bass halfway, against -3 dB in the preview. *Checked by calculation, not rendered.* | Render the preview through the live bus, then correct the curve. **Changes the sound: owner listens first.** | M | Preview/live difference, loudness dip |
| AC7 | **The mix benchmark's audio mode renders the wrong speed.** `AudioMixEvaluator.cs:62` swaps the two BPMs, and overlaps are capped at 32 s. *Checked.* | Swap them back, lift the cap. | S | 172 to 174 BPM click pair gives about 0 ms |

### Results (2026-12-28)

- **AC1, built.** Tried on a library copy: 2,296 tracks got their own label back, Rekordbox's phrases were read again for
  2,591, and nothing outside `TrackPhrases` changed. **The gain in cue placement is small:** on the 70 tracks with
  hand-placed drops, Drop 1 within a bar went from 34 % to 36 % and Drop 2 stayed at 32 %. Those are tracks that needed correcting, so
  they are harder than average. Rekordbox's "Chorus" also often starts 8 or 16 bars before the drop. Better cues need
  AC8 and the later cue steps, not this repair.
- **AC2, reproduced and fixed.** The mix started 571-766 ms off after a pitch change and 95 ms off after a glide back; now within 5 ms.
  "Mix now" still starts without looking at the beat.
- **AC7, fixed.** Kick offset on the clear pairs of 25 library mixes went from 64 to 24 ms. What is left includes
  offsets of about 167 ms, close to half a beat at 174 BPM: that fits AC3.
- **AC3, built.** Which side is right depends on the tempo. Of the grids half a beat from Rekordbox's, the drums are clearly on
  **Rekordbox's** beat for 248 of 308 at 115-155 BPM (21 on ORBIT's), but on **ORBIT's** for 112 of 131 at drum & bass tempo
  (6 on Rekordbox's). Where the bass comes back after a break says the same. So taking over Rekordbox's grid everywhere
  would have damaged drum & bass. Now the audio decides; when it doesn't say, the grid stays and goes to review.
  Without a Rekordbox grid, a grid moves only at 115-155 BPM and on a clearer result: that found 227 of the 308, against 14
  wrong moves on 411 grids both programs agree on (3 %). A one-time repair does the same for stored grids. On an eighth of
  a library copy it listened to 135 tracks in a minute and corrected 42. Measure again: `CueBenchmark --half-beat`.
  "Right" here means kick, snare and bass; nobody has checked these tracks by ear.

Avoid regenerating cues in bulk until the AC1 repair has run on the library.

## Wave 2: a truth set

**AC8 (M, mostly the owner's ears).** Every number above leans on Rekordbox or file tags. About 100 random tracks, half
of them drum & bass: BPM, beat 1, Drop 1, Drop 2, intro end, breakdown, outro, genre and subgenre. The quick-shot game
(CM7b) is the natural way to collect them. Store the original and corrected position, and whether a cue was moved,
confirmed or only renamed. Genre needs about 300 tracks to be reliable.

## Wave 3: better detection, each kept only if AC8 improves

| # | Step | Expected gain | Effort | Risk |
|---|---|---|---|---|
| AC9 | **Beat This!** for beats, half/double tempo and downbeats; ORBIT's fitter keeps the exact grid. Code and weights MIT. | Large on downbeats (guess): ORBIT's benchmark gives 21 %, understated; the paper gives 96.6 % F1 on hardcore/jungle/drum & bass, on its own data | M | Analysis time; authors warn some training audio is copyrighted |
| AC10 | **CUE-DETR as a second opinion** for confidence and close calls, not a replacement. Already supported, MIT. | +5-10 points on drops (guess) | M | About 10 s per track |
| AC11 | **Trained genre head** on CLAP plus BPM and rhythm, learning from the owner's corrections. | 33 % to 60 % in an earlier 100-track test | M | Few techno and dubstep labels |
| AC12 | **Artist and label as evidence**, when at least two other tracks agree. | +3-8 points on untagged tracks (guess) | S-M | Artists with several genres |
| AC13 | **Honest confidence**: agreement between independent sources, for grid, cues and genre. | Wrong results get flagged | S | |
| AC14 | **Re-run stored analysis** with the improved steps. Backup first, user edits kept. | Applies the gains to the existing library | M | Long run |
| AC15 | Drum & bass subgenres that may answer "unsure". | Unknown; labels first | M | Noisy labels |

## Wave 4: smarter Auto-Mix

| # | Step | Effort |
|---|---|---|
| AC16 | Score every possible transition (phrase fit, vocals, bass, key after speed change, cue confidence) and show why. Today the first one without a vocal clash wins. | M |
| AC17 | Good/bad rating with a reason in Cue Forge. Nothing learns from ratings today and none are stored. Playlist ratings were blocked on purpose (FO1e): owner decides. | M |
| AC18 | Clash check (CM7a): timing in ms, half-beat and wrong bar reported separately, with an "unclear" result. Under 5 % false alarms. | M |
| AC19 | Player Sync (CM6): in sync / tempo only / not possible, with the reason. Needs AC2 and AC3. | M |
| AC20 | Key lock as an option, by ear. Signalsmith Stretch (MIT) first. | L |

## Not worth doing now

- **Larger music models:** MuQ, MERT, OMAR-RQ and the Discogs/MAEST models have non-commercial weights. EDMFormer and SongFormer depend on MuQ.
- **madmom:** non-commercial weights. **All-In-One:** weights licence unstated, needs madmom.
- **Correcting drift during a mix:** two decks at a fixed speed don't drift.
- **A new drop picker on today's waveform data:** a trial gained 0-4 points.

## Before selling (reported; needs a lawyer)

- Deezer's terms ban commercial use without an agreement. It is on by default for genres and Discover.
- MusicBrainz genre tags are non-commercial without a licence; its core data is free.
- Discogs' monthly dumps are CC0 and could replace much of both.

## Sources

[Beat This!](https://github.com/CPJKU/beat_this) ([paper](https://arxiv.org/html/2407.21658v1)) ·
[CUE-DETR](https://arxiv.org/html/2407.06823v1) ·
[EDMFormer](https://arxiv.org/html/2603.08759v1) ·
[MuQ and MERT results](https://arxiv.org/html/2501.01108) ·
[CLAP](https://github.com/LAION-AI/CLAP) ·
[How real DJs mix, 1,557 mixes](https://arxiv.org/abs/2008.10267) ·
[Signalsmith Stretch](https://github.com/Signalsmith-Audio/signalsmith-stretch) ·
[Discogs dumps](https://data.discogs.com/) ·
[Deezer terms](https://developers.deezer.com/termsofuse) ·
[MusicBrainz licences](https://musicbrainz.org/doc/MusicBrainz_Database)

## Drops land on the swap (2026-12-28)

The planner moved every mix point to the nearest grid bar line. When a drop cue isn't on one, the bass swapped beside the
drop. A drop mix is now counted from the two drop cues, on each track's beats, with the incoming track's tempo match
included.

| Library copy, 3,659 planned pairs | Before | After |
|---|---|---|
| Incoming drop half a beat or more off the swap | 16.7 % | 0 % |
| "Both drops together" mixes with the drops apart | 23.2 % | 0 % |
| Beat alignment more than 20 ms off | 0.2 % | 0.2 % |

"Bars aligned" in MixBenchmark falls from 99.8 % to 85.2 %. That is this change itself: it compares grid bar lines, and
where cue and grid disagree the cue is followed. The audio supports the cue: of 201 off-bar drop cues with a clear jump in
the low end, the jump is exactly at the cue in 82 and at the nearest grid bar line in 22 (cues on a bar line: 43 of 100).
Those grids probably have their first beat of the bar in the wrong place, which is worth repairing separately.
