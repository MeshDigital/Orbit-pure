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

## Status

| Phase | What | Status |
|---|---|---|
| HC1 | Transition connectors in Cue Forge's track list | **Done.** A connector under each playlist track shows what playback will play into the next one ("Auto · Drop Handover · 32 bars", "Yours · …", "Auto · echo-out"). The reason is in the tooltip and a dot marks a saved transition. Hidden while the list is filtered. |
| HC2 | Transition inspector overlay | **First version.** Clicking a connector opens the Library side panel's transition editor as an overlay beside the list, so the waveform stays in view. It has the Technique list (Auto names its pick; the cue-timed transitions; fixed-length presets; user presets), bar length, the "How it plays" overlay, mix points with cue pickers and nudges, preview and save. Its Cue Forge links open a track in place, and Back reopens the transition. **Still open:** offer only the bar lengths the cues allow, and a "what it does" line generated from the transition model. |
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
5. HC4/HC5, HC6, then DD3–DD5.
6. Retire the Mix page once Cue Forge covers choosing, previewing and saving a transition for every pair.
