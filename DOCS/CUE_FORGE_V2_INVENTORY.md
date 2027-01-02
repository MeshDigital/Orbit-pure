# Cue Forge V2: inventory against the classic page

Cue Forge V2 is the "V2" switch in the Cue Forge header, off by default. The classic Cues and Mix views stay.
Checked by `EveryControlOfTheClassicPage_IsInV2` (`Tests/SLSKDONET.HeadlessTests/CueForgeStageHeadlessTests.cs`),
which fails when a control of the classic page has no place in V2. The lists below come from that test
(`ORBIT_INVENTORY=<file>` writes them again).

173 controls on the classic page: 145 are the same in V2, 28 have a replacement, none are missing.

## Replaced

| Classic | V2 |
| --- | --- |
| Button: Center on the mix-in | Button: Show the whole mix |
| Button: Center on the mix-out | Button: Show the whole mix |
| Button: Find the drops and place the cues around them by these rules. Your own cues are kept; Ctrl+Z undoes. | Button: Find the drops and place this track's cues again, by your rules. Your own cues are kept; Ctrl+Z undoes. |
| Button: Layers: choose waveform overlays and vertical gain | ToggleButton: Energy curve |
| Button: More transition actions | Button: More for this mix |
| Button: Next transition (Page Down) | Button: The mix from this track into the next one |
| Button: Play from the lead-in before the mix-out, through the blend, into the incoming track | Button: Hear this mix, as it is now (Ctrl+Space; Space while the mix is closed) |
| Button: Previous transition (Page Up) | Button: The mix from the track before into this one |
| Button: Save cues to the library (Ctrl+S) | Button: Save both tracks' cues and this mix (Ctrl+S saves without closing) |
| Button: Save mix-out, mix-in, length and blend for this pair. In-app MIX playback uses it. | Button: Save both tracks' cues and this mix (Ctrl+S saves without closing) |
| Button: Undo (Ctrl+Z) | Button: Undo the last change to the mix, the cues or the grid (Ctrl+Z) |
| Button: Undo the last mix-point change: overlay drag, nudge or cue pick (Ctrl+Z) | Button: Undo the last change to the mix, the cues or the grid (Ctrl+Z) |
| Button: Zoom both decks in to the same level | Button: Zoom in (plus, or mouse wheel on the waveform) |
| Button: Zoom both decks out to the same level | Button: Zoom out (minus, or mouse wheel on the waveform) |
| Button: Zoom in (this deck), or use the mouse wheel over the waveform | Button: Zoom in (plus, or mouse wheel on the waveform) |
| Button: Zoom out (this deck) | Button: Zoom out (minus, or mouse wheel on the waveform) |
| CheckBox: Beat grid | ToggleButton: Beat grid |
| CheckBox: Energy curve | ToggleButton: Energy curve |
| CheckBox: Lyrics lane | ToggleButton: Show the lyrics under the waveform, in time. Right-click a line to put a cue on it. |
| CheckBox: Onset density | ToggleButton: Onset density |
| CheckBox: Phrase sections | ToggleButton: Phrase sections |
| CheckBox: Vocals lane | ToggleButton: Show where the singing is, under the waveform |
| RadioButton: Beat grid and tempo repair | RadioButton: This track's cues, loops, beat grid and what its waveform shows |
| RadioButton: One track at a time: its cues, loops and grid | RadioButton: This track's cues, loops, beat grid and what its waveform shows |
| RadioButton: The selected cue: name, colour, pad, role and nudge. Selecting a cue opens this tab. | RadioButton: This track's cues, loops, beat grid and what its waveform shows |
| RadioButton: Two tracks together: where one goes out and the next comes in | RadioButton: Where the two tracks meet, the technique, its length and levels |
| RadioButton: What Generate and D place: detection profile and drop rules | Button: Which cues go around a drop, and comparing the profiles |
| ToggleButton: Name, type, pad, colour and loop of the cue you click, for both tracks. A click then no longer moves the mix point. | MenuItem: Cue details for both tracks |

## Right-click menus

Written down from the code; the inventory test does not open them.

| Where | Classic | V2 |
| --- | --- | --- |
| Waveform | Add cue, Set Drop 1/2, Intro ends, Outro starts, Move playhead | The same, plus Meet here and Mix starts here |
| Cue on the waveform | The waveform's menu | Meet here, Mix starts here, Play, Move playhead, Rename, Colour, Pad, Delete. Right-click beside the cue for the waveform's menu |
| Phrase strip | Set type, Split, Merge, Boundary snap, Reset | The same |
| Lyrics lane | Memory cue, Set Drop 1/2, Move playhead | The same |
| Pads and cue list | Play or Audition, Rename, Colour, Pad, Clear, Delete | The same |
| The other track's waveform | The Mix view's menu | The same, plus Meet here |

## Shortcuts

With no second track, every key does what it does in the classic Cues view. Beside a second track the keys act on the
track you touched last: on this track they are the Cues view's, on the other track the Mix view's. The differences:

| Key | Classic | V2 |
| --- | --- | --- |
| Space | Play or pause (Cues), preview (Mix) | Tests the mix while it is closed or being tested, else play or pause |
| Ctrl+Space | None in Cues | Tests the mix, open or closed |
| Ctrl+S | Saves the cues (Cues) or the mix (Mix) | Saves both, without closing |
| Ctrl+Z | Undoes in the view you are in | Undoes the last change to mix, cues or grid, whichever came last |
| Esc | Clears the selected cue, or leaves the Mix view | Clears the selected cue, then closes the two tracks |
| Page Up / Page Down | Previous / next track (Cues) or transition (Mix) | Previous / next track |
| G | (none) | Good, next track |
| Any other cue key while closed | | Opens the two tracks first, so you see what it does |

The follow button (F) works for both tracks, because they share one view. In both looks the view turns the page only
when the playhead itself runs out of it; a view you zoomed or dragged away stays where you put it.

Three things V2 has that the classic page doesn't: a close-up of the selected cue (drag the sound under the line, click to
hear it, scroll to look closer), buttons for the 10 ms steps (Ctrl+Left / Ctrl+Right everywhere), and a handle on the line
where two tracks meet. Only that handle, the "Mix starts" label and a click on a cue change the mix; a click or drag
anywhere else on a waveform moves the playhead.

"Good, next track" (G), beside the previous and next track arrows, walks a playlist until every track's cues are checked.
It saves, marks the track as checked (a tick in the track list) and opens the next track without one, from the top again at
the end. It first stops, once each, at a cue ORBIT isn't sure about and at a track without a drop; pressing it again means
"it's right". A track without cues can't be checked. The mark holds everywhere the track is listed and locks nothing. It
goes away when automatic cues are added or change place (your own edits keep it), or with "Check again" in the track list.

## Views

Four pictures of the two waveforms, in the middle above the waveform, choose the view: only the first track, the
overlap, both on their own lanes, or only the second track. Test, undo and Edit/Save stand beside them.

Right under the waveform is one strip with every cue: the eight pads, then a line for the cues and loops without a pad.
"check" stands on what "Good, next track" would stop at. The button at the end opens the full cue list.

There are no tool tabs. Below the strip are the selected cue (name, hear, close-up, six steps, colour, pad, role) and the
track's tools in four rows: Loop, Grid, Automatic and Show. The rare ones open from "Fix BPM…" and "Rules…". A track
without a mix looks the same. With both tracks in view, "Mix | Cues" at the start of the strip chooses between these tools
and the mix's own: technique, length, the loop that holds a track, and where each track starts. Zoom and follow stand
beside the overview.

At 1180 × 760 with the track list open the toolbar is one row, both tracks have a waveform, and the tools scroll a little. That still holds at 1024 × 720 without the list.

The track list on the left starts closed and is remembered as you leave it.

Regenerate and Clear cues are in the toolbar above the waveform in every view with a track's own waveform. Under the
waveform, the cue spots line marks the drops, 32 and 16 bars before them and where each section starts (N / Shift+N);
a filled dot has a cue already.

## The same in V2

- Button: 1-bar loop from the selected cue or playhead (resizes a selected loop)
- Button: 150%
- Button: 16-bar loop
- Button: 2-bar loop
- Button: 200%
- Button: 4-bar loop
- Button: 8-bar loop
- Button: A tempo change at the playhead: from this beat to the next change, the grid runs at this BPM
- Button: A: empty. Click to set a hot cue at the playhead (key 1).
- Button: Add a cue at the playhead, snapped when Snap is on (A). Takes the next free pad.
- Button: Add a cue where you're listening, snapped when Snap is on. Takes the next free pad. Right-click the waveform adds one at that spot. The other cues stay.
- Button: B: empty. Click to set a hot cue at the playhead (key 2).
- Button: Back to Home
- Button: Beat jump back ([)
- Button: Beat jump forward (])
- Button: C: empty. Click to set a hot cue at the playhead (key 3).
- Button: CDJ cue (C): while playing, return to the cue point and stop; while stopped, set the cue point at the playhead
- Button: Compare
- Button: Confirm this grid is right — re-analysis and Rekordbox will keep it
- Button: D: empty. Click to set a hot cue at the playhead (key 4).
- Button: Delete the loop
- Button: Dismiss for this session
- Button: Double the loop (.)
- Button: Double the tempo (fix a half-counted BPM)
- Button: E: empty. Click to set a hot cue at the playhead (key 5).
- Button: F: empty. Click to set a hot cue at the playhead (key 6).
- Button: Find the drops and place this track's cues again, by your rules. Your own cues are kept; Ctrl+Z undoes.
- Button: Finding vocals needs a stem separation model: download one in Settings → Advanced → Components
- Button: Fit
- Button: Force a fresh high-priority analysis of this track: tri-band waveform, loudness, BPM, key, beat grid, structure, cues/drop timing and available AI embeddings/classification. Existing ORBIT cue edits are preserved; nothing is written to Rekordbox.
- Button: G: empty. Click to set a hot cue at the playhead (key 7).
- Button: Generate cues for incoming
- Button: Generate cues for outgoing
- Button: Generate this track's cues again. Your own cues are kept.
- Button: H: empty. Click to set a hot cue at the playhead (key 8).
- Button: Halve the loop (,)
- Button: Halve the tempo (fix a double-counted BPM)
- Button: Intro ends at the playhead (Shift+I)
- Button: Loop in at the playhead (I)
- Button: Loop out at the playhead (O)
- Button: Make the grid beat nearest the playhead the 1 of its bar (B)
- Button: Mark Bar 1, jump N bars, then mark that bar's 1
- Button: Mark the playhead as the first audible sound (never trims the audio)
- Button: Mix-in one beat earlier
- Button: Mix-in one beat later
- Button: Mix-out one beat earlier
- Button: Mix-out one beat later
- Button: More incoming track actions
- Button: More outgoing track actions
- Button: More: cue template, revert
- Button: More: re-analyse, load from Rekordbox, mix bounds, revert, shortcuts
- Button: Next cue (Down)
- Button: Next track in the playlist
- Button: Open Settings → Advanced → Components to download optional AI models
- Button: Open this track with every cue tool. Back returns to this transition.
- Button: Outro starts at the playhead (Shift+O)
- Button: Play / pause (Space)
- Button: Previous cue (Up)
- Button: Previous track in the playlist
- Button: Protect the saved cue set from automatic regeneration and edits until you unlock it
- Button: Read-only import matched by file path. Save afterwards to keep the imported cues.
- Button: Redo
- Button: Redo (Ctrl+Y)
- Button: Refresh full analysis
- Button: Regenerate this track's cues, same as the library's right-click 'Regenerate Cues'. Your own placed/edited cues are kept.
- Button: Remove every cue of this track, your own too, and show the whole waveform. Ctrl+Z puts them back.
- Button: Remove every cue of this track, your own too. Ctrl+Z puts them back.
- Button: Revert to saved cues…
- Button: Save this track's cues now (they also save automatically when you move to another transition or close)
- Button: Section markers: where the intro ends and the outro starts (Shift+I / Shift+O where you're listening). Drawn as tinted regions on the waveform; the Auto plan mixes out in A's outro and in over B's intro.
- Button: Set a manual BPM
- Button: Set Drop 1 at the playhead (Shift+1). Drop 2 stays where it is. The cues around the drop follow your drop rules.
- Button: Set Drop 1 where you're listening (key 1). Drop 2 stays where it is. The cues around the drop follow the drop rules.
- Button: Set Drop 2 at the playhead (Shift+2). Drop 1 stays where it is. D picks the right one for you while one is still free.
- Button: Set Drop 2 where you're listening (key 2). Drop 1 stays where it is. D picks the right one for you while one is still free.
- Button: Set the BPM of the whole tempo section under the playhead
- Button: Slip the grid 1 ms earlier (Shift+[)
- Button: Slip the grid 1 ms later (Shift+])
- Button: Slip the grid 10 ms earlier
- Button: Slip the grid 10 ms later
- Button: Tap the tempo (T)
- Button: Tempo wrong? Halve it, double it or type it
- Button: Throw away unsaved edits for this track (Undo brings them back)
- Button: Undo
- Button: Use the suggested bounds
- Button: Waveform zoom. Click to show the whole track.
- Button: Zoom in (plus, or mouse wheel on the waveform)
- Button: Zoom out (minus, or mouse wheel on the waveform)
- CheckBox: Countdown cues become memory cues, so they don't take pads A B / D E. For every genre.
- CheckBox: Countdowns as memory cues
- CheckBox: Current flow: phrase when trustworthy, otherwise DSP, then heuristic.
- CheckBox: Ignore phrase and DSP paths; use transient clustering.
- CheckBox: Ignore phrase segments; use sub-bass/flux/energy candidates only.
- CheckBox: On: the preview starts 4 bars before the bass swap, where the drop lands. Off: it starts at the lead-in. Blends without a bass swap always start at the lead-in.
- CheckBox: On: this transition is used only in this playlist, not for the same two tracks elsewhere.
- CheckBox: Phrase map, but allow the old early-DSP rescue.
- CheckBox: Use the phrase map whenever it has at least two drops; skip DSP rescue.
- ComboBox: Bars after the last drop where [OUT] is placed (default +32 bars).
- ComboBox: Bars of the outgoing track before the mix-out (and of the incoming track after the blend)
- ComboBox: Beat jump size (bars)
- ComboBox: How Generate finds the drops. Current flow: phrase when trustworthy, otherwise DSP, then heuristic. Sticky until you change it.
- ComboBox: Planned from both tracks' structure (phrases, drops, vocals).
- ComboBox: Put the mix-in exactly on any cue of this track. Shows the cue it sits on.
- ComboBox: Put the mix-out exactly on any cue of this track. Shows the cue it sits on.
- ComboBox: Snap resolution
- ComboBox: Which cues go around a drop. Auto: every genre has its own rule. The others use one rule for every genre.
- ComboBox: Which part of the outgoing track repeats. Saved loops that lie before or inside the mix are listed too.
- ComboBox: Whose rule to use and change. "Track" follows each track's genre; pick a genre to use its rule for every track in the set you're cueing.
- ComboBox: Whose rule to use. Track follows each track's genre; pick a genre to use its rule for every track in the set you're cueing.
- MenuItem: Analyse again in Cue Forge
- MenuItem: CUE-DETR only
- MenuItem: Forget saved transition (use the Auto plan)
- MenuItem: Intro ends here (Shift+I)
- MenuItem: Open this playlist in Auto-Mix
- MenuItem: ORBIT + CUE-DETR (compare)
- MenuItem: ORBIT analysis
- MenuItem: Outro starts here (Shift+O)
- MenuItem: Save the mix-in as a memory cue
- MenuItem: Save the mix-out as a memory cue
- MenuItem: Use suggested sections
- RadioButton: 16 bars
- RadioButton: 32 bars
- RadioButton: 4 bars
- RadioButton: 8 bars
- Slider: Scrub the preview
- TextBox: Bars before the drop, e.g. 32,16,8
- TextBox: BPM
- TextBox: Optional bar offsets after each drop, placed as memory cues (16,32 → [D1 +16], [D1 +32]). Leave empty for none.
- ToggleButton: A countdown cue 16 bars before each drop
- ToggleButton: A countdown cue 32 bars before each drop
- ToggleButton: A countdown cue 4 bars before each drop
- ToggleButton: A countdown cue 64 bars before each drop
- ToggleButton: A countdown cue 8 bars before each drop
- ToggleButton: Audition the beat grid with a click (M)
- ToggleButton: Follow the playhead while playing (F)
- ToggleButton: New and dragged cues land on the track's beat grid
- ToggleButton: Play or stop only this track, from its playhead (P)
- ToggleButton: Preview: play the loop over and over
- ToggleButton: Show or hide the tools under the waveform
- ToggleButton: Show the lyrics under the waveform, in time. Right-click a line to put a cue on it.
- ToggleButton: Show the track list (playlist and its tracks)
- ToggleButton: Show where the singing is, under the waveform
- ToggleButton: Snap (quantise): put new and dragged cues on the beat grid (Q; hold Shift while dragging to place freely)
- ToggleButton: The new Cue Forge: this track with the mix before or after it on one page. Off brings the classic Cues and Mix views back.
- ToggleButton: Which cues the waveforms show: only Mix-In / Mix-Out, or all of them
