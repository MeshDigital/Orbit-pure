# ORBIT UI uplift: audit, direction and plan (2026-12-23)

Status: **U0 to U8 are merged to master (PRs 945 to 951) and released in ORBIT 0.6.0 (2026-12-28).** What each step left out is under its "as built" part. Audited on `origin/master` at 056237be, from the code and from about 90
headless page photos (`SNAP_ONLY=app`, 1440x900, seeded demo profile), 14 of them studied closely. Interactive mockup:
`DOCS/design/ui-uplift-mockup.html` (open it in a browser).

Headless photos can't show Mica, focus or real playback. Anything about those is marked as unverified.

## 1. Verdict

The foundations are good: one token file, no raw hex in views, one accent, a class vocabulary and guard tests.
What's missing is **depth, hierarchy and a player identity**. Every page is the same flat near-black, the
navigation and panels take more room than the music, and the player is spread over several surfaces.

So this is an uplift of the shell, the player and the tokens. It is not a rewrite of the pages.

## 2. What the audit found

| # | Finding | Evidence |
|---|---|---|
| 1 | **Mica is requested but almost certainly never seen.** | `MainWindow.axaml:23` asks for `Mica, AcrylicBlur`, but the top bar, nav, page area and player drawer all paint opaque brushes, and so do most page roots. |
| 2 | **"Glass" isn't glass.** | `Border.glass` is a 90% opaque dark fill. No blur, no light edge. |
| 3 | **Surfaces are nearly indistinguishable.** | Contrast between neighbouring levels Bg0 to Bg3 is 1.05, 1.06 and 1.09 to 1. Hairlines do all the work, so everything reads as boxes. |
| 4 | **Tracks get about 40% of the Library.** | At 1440 px with the side panel open: nav 204, playlists 270, panel 400, track list about 565. |
| 5 | **Navigation has 13 items under four headings.** | Downloads and Intake share one icon. Home sits near the bottom. Settings is in the nav and the top bar. |
| 6 | **The player is duplicated.** | Top-bar transport and bottom bar show together. There are also a Now Playing page, a full-screen overlay and a side-panel player. |
| 7 | **No mini player.** | Nothing in the code. Open as #810. |
| 8 | **Window title bar plus a 48 px top bar.** | The main window doesn't extend into its title bar, so two bars stack. |
| 9 | **Cue Forge's tabs are unstyled.** | `CueForgePage.axaml:1234` lacks `tabs-underline`, so the headers fall back to Fluent's oversized default. |
| 10 | **Cue Forge gives the waveform about a quarter of the height.** | Two toolbar rows, track facts, vocals row, tabs, pads and a banner share the rest. All four set pads in the photo are white, so cue types aren't told apart by colour. |
| 11 | **Harmonic matches look selected.** | With one track selected, `track-row.harmonic-match` tints compatible rows almost like the selected one. |
| 12 | **Small text is too faint.** | `BrushText2` is 4.29:1 on cards and 3.95:1 on controls. `BrushText3` is 2.55 to 3.1:1. The normal target is 4.5:1. |
| 13 | **Almost no motion.** | Buttons fade colour in 0.1 s. No spring or press feedback, and no reduced-motion setting. |
| 14 | **Themes are blocked.** | Fixed to dark. 827 `StaticResource` colour references in views against 120 `DynamicResource`, plus colours created in C# (55 matches in `PlaylistTrackViewModel` alone). Open as #811. |

## 3. The blend: each style gets one job

Mixing four styles on one surface gives a mess. The rule is that **each style owns one layer**.

| Source | Owns | What we take | What we leave out |
|---|---|---|---|
| **Winamp** | The player and density | One compact deck, a mini and a one-line "shade" mode, a real visualiser, tracks first | Bitmap skins, tiny hit targets, fake metal |
| **WinUI** | The window and page structure | Mica as the base, merged title bar, a narrow nav rail, one content layer on top | Large empty padding, oversized headers |
| **Material** | Interaction and colour response | Hover/press layers, spring press feedback, deck tint from the album art | Big pills, floating action buttons, 16 px+ corners |
| **macOS glass** | Things that float | The deck, selection bar, flyouts and mini player get a tint and a light top edge | Glass on lists, cards or panels, and glass on glass |

This matches the platform guidance: Microsoft puts Mica at the base and acrylic on temporary surfaces, and Apple
keeps Liquid Glass to controls and navigation, away from content.

### Layers

1. **Base:** Mica. Title bar and nav rail are translucent so it shows.
2. **Content:** one nearly solid layer with an 8 px top-left corner. Lists, waveforms and forms live here. Never glass.
3. **Floating:** deck, selection bar, flyouts, toasts, mini player. The only layer with glass and shadow.

### Rules that keep it calm

- **Teal means action or "playing".** Album-art colour only tints the deck, mini player and full-screen player.
- Energy, mood and similar bars become neutral. Today they use teal as well.
- Corners: 4 / 6 / 8 as now, and 12 for the floating layer (today 12 is for dialogs only).
- Motion: 100 ms for hover, 200 ms for page changes, a spring for press. A "Reduce motion" setting turns it off.
- A "Glass" setting: On or Off. Off gives solid surfaces for weak GPUs and readability.

## 4. The main screens

- **Shell:** 44 px merged title bar with Back/Forward, one search box (library, Soulseek, commands) and
  notifications. A 72 px rail replaces the 204 px nav.
- **Navigation, 13 to 8:** Home, Library, Cue Forge, Get music (Search, Import, Downloads, Intake), Auto-Mix, People,
  then Activity (analysis and background work) and Settings (with Backup). Now Playing opens from the deck.
  Auto-Mix goes when #911 lands. Sets and Edit Lab still appear when Labs is on.
- **Library:** in the mockup the list gets about 60% of the width with details open. Key becomes a small colour
  square plus text, and compatible keys get a dot, so only the selected row is tinted.
- **Deck:** one floating bar of about 100 px replaces the top transport and today's 100 px drawer. It grows while a
  mix runs (section 4a).
- **Mini player:** compact and shade (380 px wide), always on top. Both show the mix.
- **Cue Forge:** one toolbar row, coloured cues that match their pads, and the waveform gets most of the height.

## 4a. The mix is the deck's main event

Today a running mix adds a 12 px strip under the bottom bar's waveform. In the new deck it is the highlight.
Try it in the mockup with "Play a mix".

| Moment | What the deck shows |
|---|---|
| **Coming up** | The next track and technique are named. The incoming waveform is already visible, ghosted, where it will come in. |
| **Starting** | The waveform row grows and switches to a zoomed, scrolling timeline with a fixed playhead. The incoming track slides in from the right. |
| **Mixing** | Both waveforms overlap in the shaded blend zone, with both fader curves, bar lines, the bass swap and the incoming drop marked. A line says the bar, what happens next and the BPM you hear. The deck's right side takes the new track's art colour. |
| **Bass swap** | Title and artwork change to the incoming track. |
| **Done** | The outgoing track scrolls away, and the deck shrinks back on the new track. |

Two views, as a user setting: **Overlap** (default) and **Lanes** (outgoing above, incoming below).

How it must be built:

- **Reuse, don't redraw.** `TransitionOverlayControl` and `TransitionOverlayModel` already draw this in the transition
  editor: both envelopes tempo-corrected on one timeline, gain curves, markers and playhead, with cached geometry.
  The deck needs a read-only mode that scrolls.
- **One source of truth.** The model must be built from the plan that playback runs (`PlaybackTransitionDecider`), never
  from a second guess. The drawing must not promise a bass swap the engine won't do.
- **Every technique needs a look.** An echo-out fades out as a tail while the incoming track fades in
  (straight lines, measured on the mix bus). A cut has no blend zone (`HasBlendZone`). Double drops (#910) mark both drops on one line.
- **Missing data is normal.** Without a waveform, show a plain bar with the title. Without a plan, show gapless.
- **The deck never covers controls.** When it grows, the page above gives up height. Cue Forge's pads and the
  selection bar stay reachable.
- **Cheap to draw.** No allocations per frame, nothing drawn while minimised, and no change to audio timing.

What `PlayerViewModel` has today: `IsCrossfading`, `IncomingTrack`, `IncomingPosition`, `CrossfadeProgressPercent`,
`ActiveCrossfadePresetName`, `UpcomingTransitionPresetName`, `CanMixNow`. U3a added `LiveMix` (blend length, gains,
bass swaps, drops) and `LiveMixPositionSeconds`; both are null when the next track follows without a mix.

Found in U3a, not changed (it is audible): after a tempo-matched mix the new track should glide back to its own tempo
over 16 s (`SpeedRampBackSeconds`), but preloading the next track cancels the glide, so it stays at the matched tempo.
Fixing it also needs the next mix start re-timed, because that is scheduled at the speed of the moment.

## 4b. No lost functions

The first mockup left out many controls without saying so. The rule now: **a control may move, but not vanish.**

| Today | New place |
|---|---|
| Top bar: transport, track name, full-screen, Resume | Deck. Resume is a visible button while there is something to resume |
| Top bar: Soulseek, Spotify and sharing dots | One status dot in the title bar, opening all three |
| Top bar: downloads, analysis, cancel, background work | Activity chip in the title bar and Activity in the rail |
| Feedback, notifications | Title bar, as now |
| Bottom bar: shuffle, repeat, like, EQ, queue, mute, volume, mix | On the deck, one click, as now |
| Bottom bar "more": Mix now, theater, overlay, visual style | Mix now under the next-transition button, the rest under full screen and More |
| Side-panel player: pitch, crossfade length, jump to intro/build/drop/outro, stems, analyse, inspector, reveal | Deck "More" |
| Queue rows: play now, remove, edit transition, use Auto | Queue flyout |
| Now Playing: Smart order, preset, energy, lyrics, ambient, visuals | Stay on that page, also reachable from the deck |
| Library: Discover, shuffle, Mix, gapless play, tools menu, filters, columns, selection bar, right-click menu | Same places in the Library header, list and menus |
| Cue Forge: cue transport, beat jump, zoom, follow, snap, layers, undo/redo, lock, loops, pads, cue list, grid, vocals, lyrics, track list with transitions | All stay. One toolbar when wide, wrapping when narrow |
| Nav: Search, Import, Downloads, Intake / Backup / Sets, Edit Lab | Get music / Settings / Labs |

Checks:

- **`UiActionParityGuardTests` (added now).** It lists every action bound to a control today (1,296) and fails when one has no
  control left. It also requires the player bar to keep its controls and its mix display.
- **What it can't see:** controls wired up in C# code, or a button that exists but is hidden or too hard to find.
  So each step also gets before/after photos and a hand check of the table above.
- **Shortcuts and right-click menus** are checked by hand in the real app per step.
- **The old deck stays until the new one passes.** U3 landed behind a setting first; the old bar and that setting were removed on 2026-12-29.

## 5. What Avalonia allows (we're on 11.2.8)

| Want | Possible? | How |
|---|---|---|
| Mica behind shell | Yes | Already requested. Make the shell brushes translucent. Fall back to solid when `ActualTransparencyLevel` is `None`. |
| Merged title bar | Yes | `ExtendClientAreaToDecorationsHint`, already used in our dialogs. Test snap layouts and maximise. |
| Springs | Yes | `SpringEasing` is built in. |
| Acrylic flyouts | Partly | Tinted fill first. Real acrylic depends on popup windows, so test it. |
| Live blur of the list under the deck | Not built in | `ExperimentalAcrylicBorder` blurs the desktop, not our own content. It would need custom Skia drawing on the render thread. |
| Dark and light | Yes | Theme dictionaries. #811's restart route avoids converting the 827 references first. |

**Decision: tinted glass, no live blur.** Side by side in the mockup they look almost the same, and live blur would
redraw while the list scrolls, in an area where this app has already had render-thread crashes.

**Known hazard:** `WindowState.FullScreen` with Mica kills the process. Keep Maximized with no decorations, and
retest Zen and Theater mode after the title bar changes.

## 6. Order of work

Each step ships on its own and leaves the app consistent.

| Step | What | Size | Done when |
|---|---|---|---|
| **U0** (done) | **Quick fixes:** Cue Forge tab class, harmonic dot instead of row tint, lighter `Text2`/`Text3`, own icon for Intake, neutral data bars | S | Findings 9, 11 and 12 are gone. A test checks text contrast at 4.5:1. |
| **U1** (done) | **Mica and layers:** translucent shell tokens, one content layer, clearer surface steps, Glass on/off setting | M | Mica is visible in the real app, solid fallback works, Library scrolling is no slower. |
| **U2** (done) | **Shell:** merged title bar, nav rail, grouped destinations | L | Every old page is reachable, shortcuts and Back still work, snap layouts work. |
| **U3a** (done) | **Live mix model:** `PlayerViewModel.LiveMix` and `LiveMixPositionSeconds`, built from what the audio engine has armed (`IAudioPlayerService.LiveMix`) | M | Tests show the drawn blend, bass swap and entry point equal the plan for every technique. |
| **U3b** (done, old bars removed 2026-12-29) | **One deck:** floating bar with art tint, mix timeline (Overlap and Lanes) and visualiser, first behind a setting, then replacing the top transport and drawer | L | Section 4a works with real playback, section 4b is checked off, one transport on screen. |
| **U4** (done) | **Mini player and shade** (#810) | L | #810's own checklist. |
| **U5** (done) | **Library and Cue Forge layout:** width for tracks, height for the waveform | L | At 1440 px, tracks get at least 55% with details open and the waveform at least 45% of the height. |
| **U6** (done) | **Motion:** springs, page transitions, reduced-motion setting | S | Off switch works and no animation runs while idle. |
| **U7** (done) | **Light theme** (#811) | L | #811's own checklist. |
| **U8** (done) | **Remaining pages:** Home, Get music, People, Settings, Analysis (with #871) | M | Every page photographed at 1400 and 1100 px. |

**Glass on the floating layer (2026-12-26):** the plan's third layer was solid until now. The player bar is see-through
on the window's Mica; selection bar, toasts, search, menus, dialogs and mini player share one near-solid fill with a lit
top edge. System blur behind menus was tried: Windows paints black there, with black corners, so it is not used.

**Usability round (2026-12-26):** an open profile on Users sits beside the chat (over it only when the chat would get less
than 360 px). The Library's selection panel no longer repeats the selection bar's queue, playlist and clear buttons.
Auto-Mix's set list shows whole transition names; the two keys stay on the track rows and in a tooltip. Analysis says what
is missing on the artist line, quietly. Home: suggested actions and system status share one column, the last 7 days are
part of Live operations, and the genre galaxy follows the theme.

**Logo and sign-in (2026-12-26):** `OrbitMark` (an open orbit, a body on it, play in the middle) is drawn from the theme's
colours; the startup screen and the sign-in card (`SignInView`) use it. Sign-in: cursor in the first empty field, Enter
connects, Esc closes, the eye shows the password, and a refusal is explained in words. The program's icon
is the same mark on a dark tile, drawn by `Tools/packaging/make-app-icon.ps1`. **Mix under the mouse:** in Overlap the two live waveforms slide apart, outgoing above, and close again when the mouse
leaves (`TransitionOverlayControl.Split`, class `splits-on-hover`); with "Reduce motion" they switch at once.

**U1 as built:** Mica only, no acrylic fallback (acrylic shows the windows behind, which can make the nav text
unreadable). Without Mica, or with Glass off, the same translucent shell sits on solid `Bg0`. Checked in the real app
on Windows 11: Mica visible, Glass switched off and on live, Zen mode in and out. The rounded content layer costs
nothing measurable while the Library scrolls (7.6 against 7.7 ms per frame, headless software rendering, 72 tracks).
For such checks, `SNAP_ONLY=demoprofile` makes a filled profile that `ORBIT.exe --profile` can open.

**U3b as built:** `Views/Avalonia/PlayerDeck.axaml`, always on (Settings, Appearance has "Mix view in the player").
The small top transport only shows while the deck is hidden with Ctrl+P. The deck has its own window row, so it never covers a page.

- The mix timeline opens 8 bars ahead. The full waveform stays below it, so seeking works during a mix.
- Title and artwork change at the last bass swap or cut, otherwise where the incoming track gets louder. Like is off from
  then until the engine reports the new track, because it would still act on the outgoing one.
- Section 4b: pitch and crossfade length sit with the EQ, the rest of the side panel's items in "More". The queue button
  opens the queue in a pop-up with the same rows as the side panel, which is one click further. Narrower than 1080 px, the volume slider moves in with the EQ.
- Checked in the real app with real playback (a 4-bar "Relaxed" mix): countdown, blend, title change, next track, seeking,
  "Edit transition", switching the setting live. About 35% of one core, like the old bar; 48% with the timeline open.
- Also with real playback: a 32-bar crossfade in Overlap and a 32-bar Drop Handover in Lanes. The countdown, the bass swap
  at bar 25, the title change and the incoming drop at bar 33 were where the engine plays them.

Start with U0 and U1: the smallest changes with the largest visible difference. U2 and U3 should go in the same
release, because removing the top bar's transport depends on the new deck. The release that carries them must bump
`CurrentSetupVersion` and refresh the "What's new" items, since navigation moves.

The Avalonia 11.3 update (#796) should land before U2 or after U4, not between them.

**U2 as built:**

- The menu is a 72 px rail: Home, Library, Cue Forge, Get music, Auto-Mix, Users, Labs (when on), and at the bottom
  Analysis and Settings. Analysis and Users keep their names, because their pages have those titles.
- Pages that share an entry get tabs above the page: Search, Import, Downloads, Intake; Settings, Backup; Sets, Edit Lab.
  Get music and Labs reopen the tab used last. The shortcuts still go straight to their own page.
- Ctrl+N goes wide menu, rail, hidden. Dragging the edge past 140 px gives the wide menu. The shape is remembered.
- Now Playing opens from the deck, or by right-clicking the menu. Collapsing the old section headings is gone with them.
- The top bar is the title bar on Windows only (`MergedTitleBar`); macOS and Linux keep theirs. F11 hides the bar and
  brings the normal title bar back.
- Seen in the real app: window buttons, maximise, double-click, F11, Zen, the full-screen player and a 550 px window.
  Windows is told where the maximise button is, which is what opens snap layouts; the pop-up itself was not seen.
- The title bar's search (Ctrl+K) opens pages and actions, and searches the library or Soulseek. Built 2026-12-26.
- One status dot replaces the three. It says the state in words too, and its flyout lists Soulseek, Spotify and sharing.

## 7. Guard against drift

- Update `DOCS/UI_DESIGN_SYSTEM.md` in the same PR as each step (layers, the 12 px floating radius, art-tint rule).
- `UiActionParityGuardTests` is in place from the start.
- Tests (`UiVisualContractGuardTests`): `glass` only on floating surfaces, no un-classed `TabControl`, text contrast.
- Photograph every page before and after with `Tests/UiSnapshot`, and check Mica and focus by hand in the real app.

## 8. Decisions for the owner

1. **Navigation grouping** (section 4). This changes habits, so it needs a clear yes.
2. **Labelled 72 px rail** (recommended), or keep the wide nav as a Settings choice.
3. **Default theme:** dark stays the default (recommended), with System and Light as options.

## Sources

- Microsoft: https://learn.microsoft.com/en-us/windows/apps/design/signature-experiences/materials
- Apple: https://developer.apple.com/documentation/technologyoverviews/adopting-liquid-glass
- Material motion: https://github.com/material-components/material-components-android/blob/master/docs/theming/Motion.md
- Avalonia effects: https://docs.avaloniaui.net/docs/graphics-animation/effects

### U5 as built: Library and Cue Forge sizes

Measured at 1440 x 900.

| | Before | Now |
|---|---|---|
| Library: tracks, with playlists and details open | 651 px (45%) | 797 px (55%) |
| Cue Forge: waveform drawing, no player deck | 242 px (27%) | at least 405 px (45%) |
| Cue Forge: waveform drawing, track playing in the player deck (real app) | not measured | at least 360 px (40%) at 1400 x 900; about 300 px (33%) before 2026-12-26 |

- **The 45% target is not met while the player deck is on screen.** The deck takes 62-90 px. The toolbar stays
  one row, the loop controls share one row (the loop itself reads in the HOT CUES header) and the dock starts lower,
  which gives 40%. The Dock button, or dragging the splitter, gives the waveform more.
- **Library:** the details and playlist panels follow the window until you drag them (details 300-400 px, playlists
  260-340 px). A width you dragged is kept. A saved 400 px was the old fixed default, so it counts as "never dragged".
- **Track columns:** Vocals now counts when columns are fitted (it used to run off the right edge), Rating fits its
  stars and heart, and headings line up with their values again.
- **Cue Forge:** one header row and one toolbar row at 1440 px, 48 px pads, and the "protected cues" and "AI models"
  messages sit in the status line. Every control is still there. "Back to..." is only an arrow on narrower windows.
- **Cue list:** names are readable again on a 1366 px laptop (the column had shrunk to 12 px).
- **Finding 10 was partly wrong:** the pads were white because the demo data had no cue colours. Pads, markers and list
  already followed the cue's colour.
- `WorkspaceSizesHeadlessTests` checks these sizes in the real main window.

### Slimmer deck

- **62 px, one row, until a track is opened** (was about 125 px). After startup, last session's track is only remembered,
  so there is nothing to seek yet (`PlayerViewModel.IsTrackOpen`).
- **About 90 px, two rows, once a track is open,** also while paused. The mix timeline still adds its own 112 px.
- Every control is still there. `PlayerDeckHeadlessTests` checks both heights and that no button is cut off.
- The deck now names the remembered track, and its like, instead of "No Track Playing".
- Fixed 2026-12-24: the saved queue now restores a track's loudness, so tracks play with volume matching after a restart.
- Found, not changed (audible): the saved queue does not restore BPM and key, which tempo sync and automatic mixes use.
  The remembered track's cover is also missing until it plays.

### U4 as built: mini player

- `MiniPlayerWindow` (380 px wide, always on top) with two sizes: compact, and one line ("shade"). Both show the mix.
  `MiniPlayerController` swaps it with the main window, so exactly one of them is on screen.
- **Open:** the deck's "..." menu, the tray menu, or Ctrl+M (can be changed in Settings). **Back:** its window button,
  Esc, Ctrl+M, a double-click on an empty part, or the tray icon.
- It starts in the bottom right corner, remembers its place and size, moves up when a mix makes it taller, and returns
  to the main screen when its monitor is gone (`MiniPlayerPlacement`).
- Same `PlayerViewModel`, so playback runs on. In the real app one CPU core went from about 80% to 20-35% while playing.
- The main window keeps its size when it comes back. Before, also from the tray, it went back to its saved size.
- Left out: cue marks on the small waveform (optional in #810), and frosted glass, because it shows the windows behind.
- Not checked: Linux (always on top may not work everywhere), a second monitor in practice, a screen reader.

### U8 as built: remaining pages

- **Tabbed pages** (Get music, Settings, Backup) no longer repeat their name under the tab. Search and its results start
  54 px higher; recent searches and "..." moved into the search row.
- **Home:** music first (Discover), then what needs you and what is running, then the library figures.
  The genre galaxy has the full width right under Discover: its planets need the room for their orbits.
- **Import:** two columns (Spotify and files, tracklist and YouTube); one column when the page is under 900 px.
- **Settings:** the seven categories are a list down the left (`tabs-side`); back on top under 800 px.
- **Analysis:** coverage sits right under the figures, so all eight engines show at 1100 x 900 (#871). Refresh and Force
  re-analyse for the selection are in its "..." menu.
- **Users:** list and chat are two panes, and an empty chat says so once it has loaded.
- **No functions lost:** each page was compared with its old version: every binding, tooltip, field, shortcut and event is
  still there. Only repeated titles and Search's subtitle went.
- #871: in the photos the Library title is no longer cut off and Cue Forge labels don't overlap.
- **Library rows (2026-12-26):** rows with a transition badge were still taller. Now every row is 41 px. The badge sits at the
  end of the title: with its label in Mix mode (the artist folds under the title when space is short, so no column is
  lost), otherwise as an icon. The tooltip always names the transition. `LibraryRowHeightHeadlessTests` checks it.
- **Library toolbar (2026-12-26):** in Mix mode the filters were cut off, and More filters was pushed out. The toolbar now
  counts the Mix buttons and Clear, and moves what doesn't fit into More filters. Grid review counts as an active
  filter, so Clear resets it. `LibraryToolbarHeadlessTests` checks widths from 380 to 1300 px.
- Not changed: Sets and Edit Lab.

### U6 as built: motion

- **One file:** all animations moved to `Themes/Motion.axaml`; a guard test keeps them there.
- **Pages** fade in while rising 8 px in 200 ms. The old page goes at once, so two pages are never drawn together.
- **Buttons** dip when pressed and spring back; hover colours now really fade (the old transition sat on the wrong element).
- **Reduce motion** (Settings, Appearance) turns it all off at once in every window. Also off when Windows'
  animation effects are off. Waveforms and visualizers keep moving with the music.
- **Idle:** "busy" pulses kept running inside hidden panels. They now stop. Idle CPU on the demo profile, same steps and
  timing: 52-59% of one core before, 7-13% after (debug build).
- Not animated: rows in long lists, and the splash screen's own fade is not covered by the setting.

### U7 as built: light theme (#811)

- **Setting:** Settings, Appearance, Theme: System, Dark (default) or Light. Changes at once, no restart, and
  the open tab stays open.
- **One set of names:** `DesignTokens.axaml` has a Dark and a Light colour set with the same names. The shared brushes are
  in the new `Themes/Brushes.axaml` and follow the theme, so the views did not have to change.
- **Stays dark:** the full-screen player, Cue Forge's waveforms, the Auto-Mix editor's waveforms, the Library inspector's
  waveform and the visualizer (`DarkScope.IsOn`). Cue, key and frequency colours were made for dark.
- **Colours named in code** (track status, log levels, stars) are darkened in light until they reach 4.5:1 (`ThemedBrush`).
- **Dark is unchanged:** 104 photos compared pixel by pixel with the version before. What differs also differs between two
  runs of the old version (random demo waveforms, moving galaxy, times and folder names), plus the new Theme row.
- **Contrast:** tests hold text and status colours to 4.5:1 in both sets, and check the texts really shown on Home,
  Library, Search and Settings in light. Exempt: disabled text (3:1) and the letter on a cover without artwork.
- Not covered: Linux and macOS, Windows changing its own theme while ORBIT runs, and the retired Workstation page.

### Player and lyrics as built

- **Full-screen player:** the cover grows with the window, glass panels take the artwork's colour, and the seek slider is
  now the waveform. Like and Mix were added; nothing was removed. During a mix the next cover fades in over the current
  one and the mix timeline opens (`MixTimeline`, also on Now Playing).
- **Lyrics (L):** `LyricsStage` shows big lines with the current one in the middle. Scrolling by hand pauses following for
  4 seconds; clicking a line seeks. The visual dims behind the text. Asking for permission, loading, not found, words
  without timing and offline each have their own text.
- **Lyrics strip:** `LyricsStrip` floats above the player bar on every page except where all lyrics already show
  (`MainViewModel.ShowLyricsStrip`). Opened from the bar's microphone button, its menu in a narrow window, or Ctrl+K.
- **Small windows:** below 860 px of player width the side buttons move under the play buttons. Tests hold that no
  button is cut off or overlaps at 900, 1100 and 1440 px.

### Matching pages as built (round 3, 2026-12-27)

- **Titles:** a page under tabs no longer repeats its tab as a title (Analysis, Statistics, Sets, Edit Lab).
- **Dialogs:** one margin, a quiet Cancel, one main button, height follows the content. Explaining sentences are 12 px (`help`).
- **Settings:** new Appearance tab (theme, glass, motion, deck, waveform). The search box searches every category and hides
  those without a match. All categories have the same width (`FormColumn`).
- **Auto-Mix:** both waveforms fit at 1440x900. At 1000 px wide the incoming one still needs a short scroll.
- **Cue Forge:** zoom, follow and Layers sit at the waveform's bottom right instead of between the cue tools.
- **Narrow windows:** the bottom sheet at 600 to 1023 px is gone. It showed the side panel a second time, and its close
  button did not close it. The side panel's own tabs do the same.
- **Player bar:** takes tracks dragged from the Library and queues them; the removed `PlayerControl` used to do that.
