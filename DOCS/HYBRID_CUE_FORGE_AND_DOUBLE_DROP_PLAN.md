# Hybrid Cue Forge and double-drop mixing: plan and status (2026-12-20)

Epics: **#911** Hybrid Cue Forge (HC1–HC6) and **#910** true double drop (DD1–DD5). The issues hold the
full specs; this file records the direction, what has landed, and what we measured.

## Direction

- **Cue Forge is the main workspace** for preparing a set: cues first, with enough transition control to
  choose which transition plays between two tracks and how long it takes.
- **The Mix / Auto-Mix page is phased out** once #911 is in place. Its transition controls move into Cue Forge
  as an overlay and on-screen markers. Until then, every transition surface links to Cue Forge, not the
  other way round.
- **Transitions only work when the cues are right.** With good drops, countdowns ([IN -32] / [IN -16] /
  [IN -8]) and vocal sections, the planner does the mix. The full transition editor stays as a raw
  override for broken cues.
- **One source of truth for what plays.** Every label, connector and editor default comes from the same
  decision path as live playback (`PlaybackTransitionDecider` → `TransitionPlanner` /
  `TransitionPresetLibrary`). A label must never name a transition that playback won't play.

## Merging Auto-Mix into Cue Forge (2026-12-28, proposed)

What the owner asked for: edit cues one track at a time, then see both tracks together, set the out and in
points, optionally adjust bass and treble, pre-listen easily, try other cues and loops, and choose how long a
loop runs before the next track takes over.

**What the code does today**

| Wanted | Today |
|---|---|
| Cues, one track at a time | Done: Cue Forge. |
| Both tracks together | A 560 px panel over the page (HC2). Its two large waveforms are folded away. The roomy two-deck editor is only on the Auto-Mix page. |
| Out and in points, pre-listen | Done in both editors, with the same view model (`MixTransitionViewModel`). |
| Bass / mid / treble levels | Only which bands swap, under "Custom blend settings". `EqLowGain`, `EqMidGain` and `EqHighGain` are saved per transition, but nothing sets or plays them. |
| Loop before the change | **Preview only.** `DoubleDropProvider` renders it; live playback (`AutoMixBusSampleProvider`) can't loop a deck, which is why the Loop technique is hidden (#917). Saved loop cues can't be picked for a transition. |
| Set tools (order, bridge track, combine) | Only on the Auto-Mix page. |

**The Mix screen (the owner's layout, 2026-12-28)**

- **Top: one overlay of both waveforms** on a shared time line. It shows where each track starts and stops, the
  cues, the loop, and where the bass changes hands.
- **Below: each track on its own**, with its cues to drag, add and edit. A change there redraws the overlay at once.
- **A loop shows its start, its repeats and where it ends.** The repeats push the end of track 1 further into
  track 2, and both the overlay and the track's own row show that later end.
- **Track 3 takes it into account.** Today each mix is planned from its two tracks alone
  (`PlaybackTransitionDecider.DecideAsync`), without knowing when the mix before it ends. The end of mix 1, in
  track 2's own time, becomes the earliest point where mix 2 may start. When a longer loop runs past the start of
  mix 2, the screen says so and offers the next fitting cue. It never moves a saved point by itself.

**Steps, each its own pull request**

1. **CM1: a Mix view in Cue Forge.** *Built 2026-12-28.* Both tracks use the Cues view's own waveform control and shortcuts, plus a draggable Mix out / Mix in handle. Beat-grid tools and phrase editing stay in the Cues view. A `Cues | Mix` switch at the top. Cues is today's page. Mix shows the
   layout above at full width, with out and in points, technique, length and one Preview button (Space).
   Clicking the link between two tracks opens it. Previous and Next step through the playlist's transitions. It replaces the 560 px panel, with the same view model underneath.
2. **CM2: bass, mid and treble per track.** Three levels for each track during the mix, and where the bass
   changes hands. Preview and live playback read the same values.
3. **CM3: loops that really play.** The outgoing track loops in live playback: a saved loop cue, or 1, 2, 4, 8
   or 16 bars at the mix-out. "Loop for" sets how many bars pass before the next track takes over, and whether
   that track comes in during the loop or after it. Preview and playback must be measured to match. The
   later end is passed on to the next mix, in planning and in live playback, tested with three tracks in a row.
   *Built.* The Mix view has **Loop** (none, before the mix, during the mix, or a saved loop that lies before or
   inside it), its length, and **Loop for**. Before the mix, the next track comes in later on the same music.
   During the mix, the next track, the bass swap and the drops keep their moment and the outgoing track stops
   later. The overlay and the outgoing deck show where the loop starts, repeats and stops. A preview with a loop
   runs through the player's own mix bus (`HoldLoopTests.ThePreview_SoundsLikePlayback`). When a mix runs into
   the one before or after it, the Mix view says so and offers the next cue; it moves nothing itself. In
   playback the next mix then waits a whole phrase, and echoes out on the last phrase when it no longer fits.
4. **CM4: try alternatives quickly.** Step through other out and in cues and loops and hear each one, without
   saving; compare with the saved version; keep or go back.
5. **CM5: retire the Auto-Mix page.** Suggest order, bridge tracks, combining and reordering move to Cue Forge's
   track list. Links, the menu entry, Ctrl+K and the tour then point to Cue Forge. The page goes only when
   nothing is missing.

6. **CM6: a Sync button in the player.** It can be built before or after the others.
   - *Today:* in MIX mode the incoming track takes the outgoing tempo when the two are within 6 %
     (`AudioPlayerService.TempoSyncRatio`), and pairs that can't be synced echo out. "Play the mix at one tempo"
     exists as an option. The player has no Sync control and doesn't show whether a track is in sync.
   - *New:* Sync on or off in the player, with the tempo it holds. On: each next track is matched in tempo and
     lined up on beats and bars. The button shows what really happens: in sync, tempo only, or not possible, and why.
   - *Wrong grid or BPM:* a track with a low `GridConfidence` or no fitted grid is not beat-synced. It says
     "check the beat grid" and opens it in Cue Forge. Syncing to a wrong grid sounds worse than no sync.
   - *Pitch:* matching tempo also shifts the pitch today. Key lock stays a separate decision (HC5, licences).
   - *Built.* **Sync** in every player, off by default, remembered. On: it takes over the tempo that is playing, and
     next tracks within 6 % keep it instead of gliding back to their own ("Play the mix at one tempo" in Settings
     wins when both are on). A mix starts at the nearest moment the beats of both tracks meet, at most half a beat
     from its planned place; the bars stay the plan's, or yours. "Mix now" waits for the next bar. A track too far
     away is not synced, and its tempo is held from there. A saved loop cue is never moved. The status is measured
     on both grids when the mix starts (`MixSync`), and a doubtful grid gives "Check beat grid" (in the
     mix timeline and the "…" menu), which opens the track in Cue Forge. `PlayerSyncTests` listens to the rendered clicks of both tracks.

7. **CM7: find the pairs that clash, and fix their cues in a quick-shot round.** Asked for on 2026-12-28. It
   builds on CM1. Two parts, each its own pull request:
   - **CM7a: the check.** Each connector in the track list says when a mix probably won't work, and why. A
     "Needs work" filter collects those tracks. These signals exist today and only have to be brought together:
     tempos that can't sync, overlapping vocals (`TransitionPlan.VocalClash`), a doubtful beat grid
     (`GridReviewQuery`), and missing cues.
   - *Really out of line* is new: compare the beats heard in both tracks across the overlap (onset
     cross-correlation at the planned tempo) and report the offset in milliseconds. It is measured on a library
     copy first. It becomes a warning only if it finds the known bad grids without flagging good pairs.
     It never moves a grid or a cue by itself.
   - **CM7b: quick shot.** ORBIT deals the tracks that need work one at a time and plays a short part around the
     likely spot. Press 1 and 2 to set the two cues while it plays, on the beat. Enter keeps them and deals the
     next track, Backspace tries again, S skips. A counter shows how many are done and how many are left. The
     keys place cues with the same code as Cue Forge, so countdown cues, pads and undo work as they do there.
     Protected cue sets are skipped, and a round can be undone per track.
   - *To confirm with the owner:* whether cue 1 and cue 2 are Drop 1 and Drop 2 (what the keys 1 and 2 place in
     Cue Forge today) or the mix-in and mix-out points.

CM2, CM3 and CM6 change what people hear, so the owner listens before they are merged.

## Status

| Phase | What | Status |
|---|---|---|
| HC1 | Transition connectors in Cue Forge's track list | **Done.** A connector under each playlist track shows what playback will play into the next one ("Auto · Drop Handover · 32 bars", "Yours · …", "Auto · echo-out"). The reason is in the tooltip and a dot marks a saved transition. Hidden while the list is filtered. |
| HC2 | Transition inspector overlay | **Replaced by CM1**, the full-width Mix view. The first version: Clicking a connector opens the Library side panel's transition editor as an overlay beside the list, so the waveform stays in view. It has the Technique list (Auto names its pick; the cue-timed transitions; fixed-length presets; user presets), bar length, the "How it plays" overlay, mix points with cue pickers and nudges, preview and save. Its Cue Forge links open a track in place, and Back reopens the transition. **Still open:** offer only the bar lengths the cues allow, and a "what it does" line generated from the transition model. |
| HC3 | Transition markers on Cue Forge's own waveform | Not started. |
| HC4 | Rules on user presets (minimum run-up, earliest bass point, vocal priority, tempo tolerance) | Not started. |
| HC5 | Tempo options (configurable tolerance; key lock is a separate licensing decision) | Not started. "Play the mix at one tempo" is the groundwork. |
| HC6 | "Bass Loop" cue role, engage/release toggle, loop bracket marker | Not started. |
| DD1–DD5 | Double-drop planner, long two-deck overlap with phase correction, Auto-Mix option, multi-deck bus, set builder | Not started. The groundwork is listed below. |

Landed with this work on branch `feat/mix-incoming-visual-and-drop-handover-shape`:

- **Drop Handover rides the faders like a DJ.** The incoming track comes in at 85 % without bass, gets louder
  from halfway, and the bass swaps ¾ in. The incoming track has its own waveform lane.
- **32-bar run-up** when both tracks carry 32-bar countdowns: Drop Handover, Drop Sync and Rolling. Otherwise
  it falls back to 16 bars.
- **Play the mix at one tempo.** Tracks within 6 % play at a target BPM. The player shows the BPM you hear.
- **The cue-timed transitions are choices**: Drop Handover, Drop Sync, Rolling, Relaxed and 1-Bar Drop Swap.
  - Before this, they were planned internally but never offered.
  - Saving one stored it as an EQ swap.
- **The editor's Auto matches playback.** It echoes out when the tempos can't sync or a beat grid is missing.
- **The Library side panel leads with the choice**, then shows the overlay, mix points and Cue Forge links.
- **Previous during a mix** undoes the mix and goes back 16 bars before the outgoing track's drop. It never
  goes back to 0:00.
- **Right-click a Cue Forge track → "Play mix from here"** plays the playlist as a mix from that track.
- **Cue Forge shows what the player is playing elsewhere**, and how far along it is.
- **Bluetooth output delay**: measured by tapping, so the playhead follows what you hear.

Landed on `feat/draggable-transition-shape` (PR #914):

- **Drop Sync and Rolling keep A at full level until the drop** (`DjFaderShape`), and the overlay's bass-swap
  tick follows the shape.
- **The overlay's fader shape is editable**: drag the bass-swap tick, B's full-level point or A's fade start.
  Each snaps to bar lines and is undoable with Ctrl+Z. The dragged points are saved per pair and cleared when
  the technique or bar length changes.
- **Live playheads**: the Library inspector, the transition editor (decks and overlay) and the Analysis details
  waveform show where the playing track is, including the track mixing in.

## What we measured: why transitions often sound dry

The MixBenchmark ran on a copy of the owner's library: 4,868 neighbouring pairs, planned the way Auto-Mix plays
them.

| Outcome | Share |
|---|---|
| Drop Handover | 51.8 % |
| Relaxed (outro over intro) | 24.4 % |
| Echo-out fallback | 23.8 % (23.5 % because the tempos are more than 6 % apart) |

**Finding 1: the echo-out fallbacks are almost all tempo jumps.** These are pairs too far apart to sync after
half/double folding. HC5 (configurable tolerance) and "one tempo" are the levers. Sorting the playlist by
tempo is the user-side fix.

**Finding 2: many Relaxed picks come from the vocal-clash rule.**
- Every handover variant is dropped when the outgoing track has vocals in its mix window and the incoming
  track has vocals in the first half of its run-up.
- The planner then falls back to Relaxed: the outgoing outro laid over the incoming intro, which sounds dry.
- In one traced pair, both tracks have vocals in the 16–32 bars before their drops. That is common in vocal
  drum & bass. The pair clashes at 16 bars as well, so the 32-bar run-up did not cause it.
- **The real fix is vocal-aware muting (#910).** Duck or mute the other track for the length of the vocal,
  rather than avoid the handover.

## Where the implementation differs from the spec

1. **Recipes are stored in the database**, extending the user transition presets (`TransitionTemplateEntity`),
   not in a `user_recipes.json`. They travel with the library backup and vault.
2. **Key lock is not decided.** Target tempo uses varispeed, so the key moves slightly. Time-stretching needs
   a library whose licence fits a product that may be sold.
3. **There is no tempo recovery before the drop.** In a Drop Handover the incoming track has to stay locked to
   the outgoing tempo until the drop. With "one tempo" on, there is nothing to recover. With it off, the
   incoming track eases back to its own BPM over 16 s after the mix.
4. **The overlay's behaviour description is generated from the transition model**, never hand-written copy.

## Next, in order

1. HC2: bar lengths the cues allow; a generated "what it does" line.
2. HC3: entry/exit brackets, bass-swap tick and overlapping vocal sections on Cue Forge's own waveform for
   the selected connector.
3. DD1: a pure double-drop planner (bass owner per phrase, vocal mutes, ramps on bar lines), unit-tested on
   synthetic tracks. Its vocal-mute events also fix Finding 2 for ordinary handovers.
4. DD2: measure drift and phase error on fixed real pairs with MixBenchmark **before** DD3 ships.
   **Measured 2026-12-22** (`--drift`, `--grid-audio`; results in `Tests/MixBenchmark/README.md`).
   The decks don't drift apart on their own, so DD3 doesn't need a phase-lock loop. The real cause was
   82 unfitted raw grids whose stored BPM is wrong. Pairs with such a grid now echo out. Still open:
   refit or re-analyse those tracks.
   **Measured on the real hits 2026-12-29.** The grids agreed, but the drums didn't: in 22 % of the clearly
   readable double drops the hits were more than 20 ms apart. Two causes: grids that sit beside the drums
   (median 11 ms, up to 70), and MP3s that play 14-39 ms later than the analysis heard them. ORBIT's own grids
   now move onto the hits (`GridHitAligner`, one-time pass `grid-hits-v1`), MP3s are analysed with the player's
   decoder, and Rekordbox grids stay as they are but their distance to the hits is counted in when mixing.
   After: 2 % more than 20 ms apart, median 0.5 ms (pairs with an MP3: 47 % to 7 %, median 0.8 ms).
5. HC4/HC5, HC6, then DD3–DD5.
6. Retire the Mix page: CM5 above.
