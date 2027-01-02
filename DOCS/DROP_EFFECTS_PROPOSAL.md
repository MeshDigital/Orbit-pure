# Drop handover effects: proposal

2026-12-28. Status: **proposal, nothing built.** Every step that changes the sound is listened to by the owner first.

## What ORBIT has now (read from the code)

| Effect | Where | What it really does |
|---|---|---|
| Echo-out | `TransitionFxSampleProvider` | One-beat echo on the outgoing track. The dry track keeps playing under it, and both fade to nothing by the end of the window. |
| Filter sweep | same | Gentle (6 dB per octave, no resonance). Low-pass on the outgoing track, or high-pass on the incoming one. |
| Bass swap, wave duck, loop | `TransitionEngine`, `AutoMixBusSampleProvider` | Volume and EQ moves, no added sound. |

- **Drop Handover has no effect at all.** The outgoing track stops on the drop of the new one.
- **Nothing can ring past the handover.** `FinishTransitionLocked` clears the outgoing track's effect on the last sample
  of the window. A tail over the new drop, which is what makes an echo-out sound like one, needs a change there first.
- There is no flanger, rewind, spinback, brake or beat roll.

## Effects that fit

| # | Effect | What you hear | When | Needs |
|---|---|---|---|---|
| 1 | **Echo tail** | The outgoing track is cut on the drop and its last beat rings out over the new one, without bass | Any drop handover; safest choice | Tail after the handover |
| 2 | **Spinback** | The outgoing track is spun back in the last one or two beats, then the new drop lands | Hard handovers, drum & bass, dubstep | Short memory of what just played |
| 3 | **Flanger** | A slow "jet" sweep over the last 4 or 8 bars, ending on the drop | Build-ups without vocals, house, techno, trance | New effect; bass stays dry |
| 4 | **Beat roll** | The last bar repeats in halves, quarters and eighths up to the drop | Tracks with a steady build-up | Same memory as spinback |
| 5 | **Brake** | The outgoing track slows to a stop, like switching off a turntable | Big tempo gaps, where beats can't be matched | Same memory as spinback |
| 6 | **Rewind (pull-up)** | The *new* drop plays a few bars, is spun back, and starts again | A crowd moment: by hand only, never automatic | Spinback, plus a restart of the new track |

"Rewind" can mean 2 or 6. They share one engine, so 2 comes first and 6 builds on it.

## Rules for automatic use

1. Off by default, with a choice in Settings → Playback: Off / Now and then / Often.
2. One effect per handover, and never the same one twice in a row.
3. Not over a sung line, and not on a pair whose beat grids aren't trusted. Brake is the exception: it needs no grid.
4. Effects stay on the outgoing track. The new drop is never coloured.
5. The bus limiter stays last, and echo and flanger feedback are capped, so no effect can get louder than the music.

## In Cue Forge

An "Effect" choice next to the transition in the Mix view, with a length in beats, heard with the same pre-listen button.
It is saved with the transition, so a chosen effect always wins over the automatic pick.

## Order of work

| Step | What | Size |
|---|---|---|
| FX0 | Render echo tail, spinback and flanger on a few real pairs to sound files. **Listen, then pick what to build.** | S |
| FX1 | Let an outgoing track ring past the handover; echo tail | M |
| FX2 | Short memory per deck; spinback, then beat roll and brake | M |
| FX3 | Flanger, locked to the bars | S |
| FX4 | Choice in the Cue Forge Mix view, saved per transition | M |
| FX5 | Automatic picks with the rules above, and the setting | M |
| FX6 | Rewind (pull-up) button | M |

Checks for each effect: no clicks at start and end, the new drop still lands on the exact sample, no memory allocation on
the audio thread, no peak over the limiter, and identical sound in pre-listen and live.
