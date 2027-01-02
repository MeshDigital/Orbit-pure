# Edit Lab

The Edit Lab helps a DJ prepare tracks; it doesn't mix for them. It cuts tracks and their stems into
clips on a bar grid, plays them live, and renders the result as a new library track. Typical jobs
are a custom intro (B's vocal over A's drums), an acapella or instrumental, a bassline swap, or an
extended intro. It replaced the old Stems page, which nothing opened and whose mixer never reached
the audio output.

## User flow

1. **Open.** Use the sidebar (EXPERIMENTAL → Edit Lab) and pick *New edit*, or pick
   **Open in Edit Lab** from a Library track's context menu or its inspector `…` menu. That creates
   a project with the track as its base.
2. **Add tracks.** In the bin, `+` opens a library search (downloaded tracks only). The first track
   is the **base**: the project's BPM and key come from it. You can type your own BPM or key in the
   header, or choose *Use as base* on another track.
3. **Stems.** Each track shows whether its stems are in the stem cache. *Separate stems* runs Demucs
   (with progress and cancel). It's cached, so it only runs once per file. When the model is
   missing, the bin says so and the button is hidden.
4. **Clips.** A track's `…` menu adds a full mix, vocals, drums, bass, other or instrumental clip at
   the playhead. In the arranger:
   - Drag a clip to move it, also to another lane. It snaps to beat or bar; hold Shift to place it
     freely.
   - Drag a clip's edge to trim it.
   - Click the ruler to move the playhead. Drag across the ruler to set the loop.
   - Ctrl+wheel zooms and the wheel scrolls.
   - Keys: Del, Ctrl+Z/Y, Ctrl+D (duplicate), S (split at the playhead), L (loop the clip),
     Space (play), Esc (cancel a drag).
5. **Inspector.** For the selected clip you can set the stem, start bar, length, source in-point
   (as a bar of the source), gain, fades, mute/solo, tempo mode (Project / Match / Native) and key
   mode (Auto / Manual semitones). It shows the stretch %, the shift and the resulting key, and
   warns when the stretch is more than 8 %.
6. **Templates** (toolbar) create ordinary clips that you can edit afterwards, as one undo step:
   Custom intro, Acapella, Instrumental, Bassline swap, Extended intro.
7. **Preview** plays the edit live. It pauses the main player if that is playing, and stops if you
   start the main player again. Leaving the page stops the preview and saves the project.
8. **Render** (header, primary):
   - Writes WAV 24-bit, FLAC, AIFF 24-bit or MP3 320 kbps at the base track's sample rate, for the whole edit or only the loop
     region, with progress and cancel.
   - Adds the file to the library as `"<base title> (ORBIT Edit)"`, numbered if that name is taken.
   - Optionally adds a memory cue at every clip start, and queues analysis.
   - Failures show an error toast and leave no file behind.

## Blend: one track into another

The **Blend** button (toolbar) opens a panel that prepares a mix from track A into track B. From the
Library, select two tracks and pick **Blend these two in Edit Lab**.

- **Create blend** lines up the bars, starts at A's outro and, when B has a drop, brings B in so that
  the drop lands as the blend ends. Both positions, the length (1 to 64 bars) and a nudge in
  milliseconds can be changed.
- **The designer** has one row per part: vocals, drums, bass and melody from the stems, or *Bass +
  rest* (a filter, no stems needed). Each row shows A's level above B's. Drag a dot to change where a
  fade starts or ends, or the strip to move the whole fade. A fade with no length is a clean cut that
  ends on the beat.
- **Blend styles** are sets of moves, stored as fractions, so they fit any length. Five are built in;
  your own are saved in `<dir of library.db>/EditLab/blend-recipes.json`.
- **Live.** Every change is laid out and heard right away. Once you edit a clip by hand, the blend
  stops replacing clips until you press *Lay out again*.
- **Render** names the file `"<A> x <B> (ORBIT Blend)"`. *Loop region only* gives just the blend with
  four bars on either side.

How it works: `BlendSettings` (in the project) → `BlendLayout` → ordinary lanes and clips.
A plays as one clip up to the blend, its parts take over, and B's full mix takes over from B's parts.
Around both hand-overs the two copies overlap for 1/16 bar (`FadeCurve.Seam`).

- `BandSplitFilter`: linear-phase low-pass at 180 Hz; the rest is the input minus the bass, so the
  two always add up to the original.
- `PeakLimiter`: on for blends. It catches peaks where two tracks add up past full scale; audio
  below that passes through bit-exact.
- *Match level* uses the measured LUFS of both tracks. Without a measurement nothing is changed.
- *Keep pitch* off plays B like a turntable: the pitch follows the tempo and nothing is smeared.
- MP3s are read from a copy of what the player plays (`PlayableAudio.EnsurePlayerCopy`), not from an ffmpeg
  decode: on Windows those differ by 14-39 ms, and grids, cues and stems are in the player's time.

## Matching

- **Auto-match tempo** (default on): a clip that follows the tempo plays at speed =
  project BPM / source BPM. The source BPM is first folded by ×½/×2 so that a half-time read doesn't
  stretch 100 %. Key-lock keeps the pitch where it was.
- **Auto-match key** (default off): a clip is shifted by the smallest number of semitones (−6…+6)
  that makes its Camelot key compatible with the project key (same key, relative major/minor, or one
  step on the wheel). On a tie the exact key wins, then shifting down. With the toggle off, the
  inspector still shows the suggestion and *Use suggestion* applies it.
- **Per-clip overrides:**
  - Tempo: *Project* follows the toggle, *Match* always stretches, *Native* never stretches.
  - Key: *Manual* uses the clip's own semitones regardless of the toggle.
- In-points and template maths use each source's precise analysed BPM and first downbeat, the same
  numbers Cue Forge's grid uses. Bar 1 of a source is its downbeat.

## Architecture

```
Models/EditLab/EditProject.cs        EditProject → EditLane → EditClip; EditSource (analysis + stem paths)
Models/EditLab/EditMatching.cs       EditMatching (speed, folding, stretch warning), EditKeyMath (Camelot)
Services/EditLab/
  EditProjectStore.cs                JSON per project in <dir of library.db>/EditLab/projects
  EditProjectEditor.cs               every mutation; snapshot undo/redo (200), drag gestures, coalescing
  EditTemplates.cs                   presets → ordinary clips
  EditRenderPlan.cs                  project → frame-exact ClipPlans (+ problems: missing stems/files)
  EditTimelineRenderer.cs            pull renderer: ClipVoice per clip (seek, resample, TimeStretcher, envelope)
  EditPreviewEngine.cs               background producer → chunk queue → preview device (live)
  EditOfflineRenderer.cs             24-bit WAV, or FLAC / AIFF / MP3 (ffmpeg)
  EditLabSourceService.cs            library search/load, stem cache + Demucs, playable files
  EditLabRenderService.cs            render → file → tags → LibraryEntry + cues + analysis
ViewModels/EditLab/                  EditLabViewModel (+ .Templates, .Render), bin/lane/inspector VMs
Views/Avalonia/EditLabPage.axaml     page; Controls/EditArrangerControl.cs draws the timeline
```

- **One renderer for both paths.** The live preview and the offline render both play the same
  `EditRenderPlan` through `EditTimelineRenderer`, so what you hear is what gets rendered. Live
  preview runs that renderer on a background producer about 0.5 s ahead of the playhead. The audio
  thread only copies chunks. Seek, loop and edits bump a generation number, so stale audio is
  dropped. The preview has its own shared-mode output (the device from Settings), and its volume is
  a `VolumeSampleProvider`, never `IWavePlayer.Volume`.
- **ClipVoice chain:**
  1. `AudioFileReader`, seeked to the exact frame: by byte position for WAV/AIFF, through
     `ExactSeek` for Media Foundation formats.
  2. Converted to stereo.
  3. A 4-point Hermite variable-rate resampler does sample-rate conversion and tempo in one step,
     with zero latency.
  4. Key-lock and the semitone shift: step 3 also moves the pitch, and `TimeStretcher` brings the length back. It
     copies the audio and crossfades to a look-alike spot when needed, always so that the next hit lands within 3 ms of
     its place. It has no latency. NAudio's SMB vocoder was dropped: it ran 1024 frames later than assumed and moved hits
     by 25 ms at 2 %. Within 0.1 % tempo difference nothing is stretched at all.
  5. Gain and linear fades.
- **Playable files.** WAV and AIFF are read directly. FLAC, M4A, Opus and similar formats are
  decoded once by ffmpeg, and MP3 by the player's own decoder, into the existing `PlayableAudio` cache, so every clip seek is instant and
  exact.
- **Provenance.**
  - The library entry's `SourceProvenance` is
    `orbit-edit-lab;project=<id>;sources=<hash,…>`.
  - The project lists its renders in `Renders`.
  - BPM and `TagBPM` are both set to the project tempo, so analysis won't re-read the tempo as half
    or double time.
- **Persistence.** Projects are JSON files, so there's no schema change. They autosave 600 ms after
  each edit. Tests point `ORBIT_DB_PATH` at a temp database and so also get a temp project folder.

## Known limits (v1)

- **Time-stretch and pitch quality.** Hits stay whole, but held notes get rougher the further a clip is
  stretched or shifted; the UI warns beyond ±8 %. Judged by measurement on test signals, not yet by ear. Clips at native tempo with no shift bypass it and are
  bit-exact.
- **Resampling.** The Hermite resampler has no anti-alias filter, so speeding up or downsampling
  (for example 48 → 44.1 kHz) can alias faintly above about 18 kHz.
- **Edits during preview** restart the producer at the playhead, so a short gap is possible.
- **Adding tracks.** Tracks are added from the in-page library search. You can't drag them from the
  Library page, because the two pages are never visible at the same time.
- **Lanes and envelopes.** Lanes have no gain or pan, and there is no automation beyond fades.
- **Blends** join two tracks at one tempo. For three tracks, render the first blend and blend that.

## Tests

`Tests/SLSKDONET.Tests/Services/EditLab/*` and `ViewModels/EditLabViewModelTests.cs` cover:

- **Model:** matching and key maths, the project store.
- **Blends:** layout, joins, bass swap, limiter, MP3/FLAC/AIFF alignment, own styles.
- **Renderer** (synthetic click, sine and burst sources):
  - Timing: bar alignment, in-points, stretch timing, SR conversion, key-locked alignment, mid-clip
    seek parity.
  - Levels: gain, fades, octave shift, mute/solo, clipping.
  - Plan and file: loop range, missing stems, cancel.
- **Preview:** parity with the offline render, loop wrap, seek, end.
- **Editing:** editor operations and undo, templates.
- **Render to library:** the isolated DB, provenance, cues, numbered titles.
- **View model flows.**
