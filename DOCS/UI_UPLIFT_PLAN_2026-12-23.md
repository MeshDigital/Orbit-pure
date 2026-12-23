# ORBIT UI uplift: audit, direction and plan (2026-12-23)

Status: **proposal, nothing built.** Audited on `origin/master` at 056237be, from the code and from about 90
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
- **Deck:** one 72 px floating bar replaces both the top transport and the 100 px drawer.
- **Mini player:** compact (380 x 130) and shade (380 x 36), always on top.
- **Cue Forge:** one toolbar row, coloured cues that match their pads, and the waveform gets most of the height.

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
| **U0** | **Quick fixes:** Cue Forge tab class, harmonic dot instead of row tint, lighter `Text2`/`Text3`, own icon for Intake, neutral data bars | S | Findings 9, 11 and 12 are gone. A test checks text contrast at 4.5:1. |
| **U1** | **Mica and layers:** translucent shell tokens, one content layer, clearer surface steps, Glass on/off setting | M | Mica is visible in the real app, solid fallback works, Library scrolling is no slower. |
| **U2** | **Shell:** merged title bar, nav rail, grouped destinations | L | Every old page is reachable, shortcuts and Back still work, snap layouts work. |
| **U3** | **One deck:** floating bar with art tint and visualiser. Remove the top transport and the old drawer | L | One transport on screen. Resume, mix lane and EQ still work. |
| **U4** | **Mini player and shade** (#810) | L | #810's own checklist. |
| **U5** | **Library and Cue Forge layout:** width for tracks, height for the waveform | L | At 1440 px, tracks get at least 55% with details open and the waveform at least 45% of the height. |
| **U6** | **Motion:** springs, page transitions, reduced-motion setting | S | Off switch works and no animation runs while idle. |
| **U7** | **Light theme** (#811) | L | #811's own checklist. |
| **U8** | **Remaining pages:** Home, Get music, People, Settings, Analysis (with #871) | M | Every page photographed at 1400 and 1100 px. |

Start with U0 and U1: the smallest changes with the largest visible difference. U2 and U3 should go in the same
release, because removing the top bar's transport depends on the new deck. The release that carries them must bump
`CurrentSetupVersion` and refresh the "What's new" items, since navigation moves.

The Avalonia 11.3 update (#796) should land before U2 or after U4, not between them.

## 7. Guard against drift

- Update `DOCS/UI_DESIGN_SYSTEM.md` in the same PR as each step (layers, the 12 px floating radius, art-tint rule).
- New tests: `glass` only on floating surfaces, no un-classed `TabControl`, text contrast.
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
