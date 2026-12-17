# ORBIT (SLSKDONET) — Repository Rules (Authoritative)

Single source of truth for all coding agents (Claude Code via `@AGENTS.md`, Antigravity/Gemini, GitHub Copilot). If another doc contradicts this file, `AGENTS.md` wins — fix the mirror.

ORBIT is an **Avalonia** (.NET 10) desktop music manager / DJ prep workstation (Soulseek acquisition, library, analysis, Cue Forge, Flow Builder, workstation). It is moving from rapid prototyping to a production-grade pro-audio tool (Rekordbox / Ableton / Linear level of restraint). Main project: `SLSKDONET.csproj`. Tests: `Tests/SLSKDONET.Tests`.

## Hard stops
1. **Never commit, push, or force-push directly to `master`.** Work on a branch in a worktree and merge via PR after CI passes.
2. **Never touch live user data.** Tests and scripts must use the isolated DB (`ORBIT_DB_PATH` + `TestDatabaseSetup`, `OrbitPaths.LibraryDbPath`). Never touch `%AppData%/ORBIT/config.ini`, live `library.db`, or the user's audio library files.
3. **Never commit secrets or runtime/hack files.** No credentials, `config.ini`, `*.db`, `.bak`, or `.py/.ps1/.bat` scripts under `Services/`, `ViewModels/`, `Views/`, `Tests/` (developer tooling belongs in `Tools/`).
4. **Never run `dotnet ef migrations add`.** Schema changes go through `SchemaMigratorService` raw SQL + `SchemaReconciler` + `FreshDatabaseSchemaParityTests` (see "Schema changes" in `ARCHITECTURE.md`).
5. **Never bypass checks or weaken tests.** Never skip CI, suppress analyzer errors without fixing, or weaken a test to pass a build.
6. **Don't launch/kill the user's running `ORBIT.exe`** unless a build genuinely needs the file unlocked.

## Agent lanes & git workflow
- **Main checkout belongs to the user.** Each agent works only in its own worktree, created from fresh `origin/master` and placed **outside OneDrive** (e.g. `C:\dev\orbit-wt\<short-name>`).
- **Own branch prefix:** use `claude/<short-name>`, `gemini/<short-name>`, or `copilot/<short-name>`. Never push to another agent's branch or PR.
- **Local git hooks:** enable once per clone with `git config core.hooksPath Tools/githooks` (blocks commits on `master` and staged `*.db`/`config.ini`/`.bak`/source-dir scripts while forwarding Git LFS hooks).
- **Track work in GitHub issues:** search open issues, PRs, and branches before starting so nothing is duplicated. Link PRs with `Closes #n` or `Part of #n`.
- **Core-file overlap check:** before opening or merging a PR, run `gh pr list` and check for overlap on high-contention files: `App.Composition.cs`, `SLSKDONET.csproj`, `Database/AppDbContext.cs`, `Themes/DesignTokens.axaml`, `Services/Setup/FirstRunDetector.cs`, `AGENTS.md`.
- **Merge stops:** do not merge when CI failed or did not run, secrets/runtime files are in the diff, core-file overlap is unresolved, or merging would require bypassing branch protection/checks.
- **Post-merge cleanup:** verify `merged=true` and ancestry in `origin/master`, then `git worktree remove <path>` (never `--force`) and `git branch -d <branch>` (never `-D`).

## First-run & upgrade onboarding ("What's new")
Every release gets the same popup behaviour, driven by one version number — never by ad-hoc code:
- `Services/Setup/FirstRunDetector.CurrentSetupVersion` is the single source of truth. At startup the saved `[Setup] Version` in `config.ini` is compared against it.
- Fresh install → full first-run wizard. Older `SetupVersion` (or pre-wizard install) → "What's new" re-onboarding. Current version → nothing. Settings → Advanced → Setup always reopens the full wizard by hand.

**Release checklist (skip this and the popup silently never fires):**
1. Any release that ships user-facing changes MUST bump `CurrentSetupVersion`.
2. Refresh `ViewModels/Setup/WhatsNewStepViewModel.Items` to describe that release's changes — that list is the popup's copy; stale items mislead existing users.
3. Keep `Tests/SLSKDONET.Tests/Setup/FirstRunDetectorTests` covering "older version → UpgradeWizard".

The version int is independent of the marketing version (the 0.10 → 0.2 line reset), so never compare against `Assembly`/`FileVersion` — use `CurrentSetupVersion` only. When a future release adds a new *configurable* wizard step (not just copy), add it to the upgrade list in `SetupWizardViewModel`'s step builder so upgraders are offered only that step.

## No vibecoding
1. **No placebo UI.** Every Button / MenuItem / ToggleButton / Slider binds to a real command or property backed by real behaviour. Unfinished features are hidden, not shown as dead buttons.
2. **No silent failures.** No empty `catch {}`; log it (`ILogger` / `EngineDiagnosticsService`) or surface it (`NotificationCenterService` / toast). Never report success when an operation failed.
3. **No raw hex colours or magic margins in Views.** Use tokens from `Themes/DesignTokens.axaml` and the style classes documented in `DOCS/UI_DESIGN_SYSTEM.md`. Spacing on the 4px grid (0,4,8,12,16,24).
4. **No hack scripts or backups in source dirs.** No `.py/.ps1/.bat/.bak` under `Services/`, `ViewModels/`, `Views/`, `Tests/` (tooling belongs in `Tools/`).
5. **Avalonia, not WPF.** `.axaml`, `IsVisible` not `Visibility`, prefer compiled bindings (`x:DataType`).
6. **No emoji as icons** in buttons/headers — use `PathIcon` geometries. Icon-only buttons get a `ToolTip.Tip`.

## UI / UX rules
- At-a-glance first: one header row (title left, max one primary action right), at most one toolbar row, filters as a single chip/segmented strip with a "Clear" that only shows when filters are active. More than 3 actions in a row/card → overflow `…` button with a `MenuFlyout`/`ContextMenu`.
- BPM, key, durations, bitrates, counts, positions use the mono/tabular font so columns don't jitter.
- AI/analysis-derived data (genre, mood, confidence) is shown as **bars/percentages, not coloured pills**. Small fixed-width badges are fine for Camelot key, BPM and format/quality tier.
- Every panel has designed empty / loading / error states — never a blank dark void.
- Row heights 32 (compact) / 40 (standard); radius 4 (inputs/badges) / 6–8 (cards). No bubbly 16px+.

## Architecture guardrails (enforced by `Tests/SLSKDONET.Tests/Architecture/`)
- No `<DataGrid>` for track lists — use `VirtualGrid` / `VirtualizedTrackCollection`.
- ViewModels that subscribe to the event bus, collections or timers implement `IDisposable` and unsubscribe.
- Respect workstation timeline layout, render allocation, repo hygiene, and wiring guards.

## Known pitfalls (each caused a real incident)
- `((Type)Prop)` casts inside Binding paths fail silently → dead commands.
- `RelayCommand<T>` with a mismatched parameter type crashes on unboxing (double→float).
- Never read StyledProperty getters inside `ICustomDrawOperation.Render` (render thread). Don't allocate brushes/pens in `Render`; cache them.
- `WindowState.FullScreen` + Mica/Acrylic kills the process; use Maximized + no decorations.
- A throwing constructor poisons a DI singleton for the app lifetime — non-critical services degrade, never throw.
- Never set `IWavePlayer.Volume` (it is the Windows master volume on WASAPI); use `VolumeSampleProvider`.
- Never seek `AudioFileReader` directly on FLAC/M4A; use `Services/Audio/ExactSeek`.
- Schema changes: never `dotnet ef migrations add`; patch via `SchemaMigratorService` raw SQL + `SchemaReconciler` + `FreshDatabaseSchemaParityTests`.
- Tests must use the isolated DB (`ORBIT_DB_PATH` + `TestDatabaseSetup`, `OrbitPaths.LibraryDbPath`). Never touch `%AppData%/ORBIT/config.ini` or live `library.db`.
- Don't launch/close the user's running `ORBIT.exe` unless a build genuinely needs the file unlocked.
- For "should work but doesn't" bugs, check first whether the feature was built but never wired.

## Engineering & shared knowledge
- **Smallest complete change:** reuse existing ORBIT helpers/services/controls first (house components like `VirtualGrid` and `DesignTokens` beat raw widgets) → .NET BCL / Avalonia → already-installed NuGet packages (never add a dependency for a few lines) → minimum new code. No unasked abstractions, wrappers, options, or "for later" code; deletion beats addition.
- **Fix root causes, finish the change:** on a bug fix, grep every caller of the touched function and fix the root cause once in shared code. Update every caller, test, fixture, and config the change reaches; moved/merged code keeps its error handling and validation.
- **Never cut:** trust-boundary validation, error handling that prevents data loss (audio library files, SQLite DB), security, accessibility, or ORBIT's regression-test and UI-state requirements. Mark any deliberate trade-off with `// shortcut: <known limit>, <when to revisit>`.
- **Contracts & scope:** do not "clean up" unrelated public/service interfaces next to touched code. Keep one concern per branch/PR; state any scope widening in the PR.
- **Tests:** bug fixes add a failing-first regression test. Pin behaviour and edge cases (empty, single item, error, disposal, DB isolation), not private helper call counts.
- **Shared knowledge:** anything another agent needs goes in the repo — rules/pitfalls in `AGENTS.md`, durable architecture/domain notes in `DOCS/memory/` (validated by `Tools/validate-memory-governance.ps1`). Keep private tool memory for tool-specific preferences only.
- **Honest closing note:** end task replies with 1–2 lines noting what was skipped or not verified (e.g. manual UI run, other OSes) and any open risk.

## Done means & session economy
- **One validation command:** run `.\Tools\validate.ps1` before committing/pushing (checks `git diff --check`, `dotnet build SLSKDONET.csproj`, `Tests/SLSKDONET.Tests/Architecture/*`, `dotnet format analyzers`, and memory governance if `DOCS/memory/` changed), plus focused unit tests for touched areas.
- **Waiting on CI:** wait with one `gh pr checks <pr> --watch`, never a sleep polling loop.
- **Session hygiene:** one PR or concern per session; copy IDs/PR numbers/SHAs verbatim from tool output; keep tool output bounded; do not re-read unchanged files already in context.

## Read on demand (do not preload)
- `ARCHITECTURE.md` · `DOCS/UI_DESIGN_SYSTEM.md` · `DOCS/OPEN_WORK_PLAN_2026-09-27.md` · `DOCS/FIRST_RUN_SETUP.md` · `DOCS/PERFORMANCE_BUDGETS.md` · `DOCS/memory/MEMORY_INDEX.md`
