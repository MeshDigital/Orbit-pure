# ORBIT — Documentation Index

Every active entry point and technical document in the repository. Outdated March-2026 architecture docs and retired Workstation / feature plans have been moved to [DOCS/archive/](DOCS/archive/) and [DOCS/archive/plans/](DOCS/archive/plans/).

## Start here

| Doc | What it's for |
|---|---|
| [AGENTS.md](AGENTS.md) | Authoritative repository rules for all coding agents (imported by `CLAUDE.md` via `@AGENTS.md`) |
| [README.md](README.md) | What ORBIT is, how to build and run it |
| [WORKSPACE_SETUP_GUIDE.md](WORKSPACE_SETUP_GUIDE.md) | .NET 10 / IDE setup, `validate.ps1`, and test isolation |
| [ARCHITECTURE.md](ARCHITECTURE.md) | System design — layers, data flow, and in-process DSP / ONNX pipeline |
| [FEATURES.md](FEATURES.md) | User-facing feature list |
| [USER_MANUAL.md](USER_MANUAL.md) | End-user usage guide |
| [CONTRIBUTING.md](CONTRIBUTING.md) | How to contribute |
| [DOCS/releases/v0.5.3.md](DOCS/releases/v0.5.3.md) | Latest release notes ([all release notes](DOCS/releases/)) |
| [DOCS/OPEN_WORK_PLAN_2026-09-27.md](DOCS/OPEN_WORK_PLAN_2026-09-27.md) | Open work plan and remaining backlog |

## Technical deep-dives (`DOCS/`)

| Doc | Covers |
|---|---|
| [ARCHITECTURE_DEEPDIVE.md](ARCHITECTURE_DEEPDIVE.md) | Detailed subsystem breakdown |
| [DOCS/UI_DESIGN_SYSTEM.md](DOCS/UI_DESIGN_SYSTEM.md) | Tokens, style classes, layout rules, and `VirtualGrid` patterns |
| [DOCS/FIRST_RUN_SETUP.md](DOCS/FIRST_RUN_SETUP.md) | First-run & upgrade onboarding wizard contract |
| [DOCS/EDIT_LAB.md](DOCS/EDIT_LAB.md) | Stem-based DJ edit studio architecture |
| [DOCS/METADATA_ENRICHMENT.md](DOCS/METADATA_ENRICHMENT.md) | Multi-provider enrichment pipeline (Deezer, MusicBrainz, Discogs, Spotify, Beatport) |
| [DOCS/PERFORMANCE_BUDGETS.md](DOCS/PERFORMANCE_BUDGETS.md) | Startup, memory, and render budgets |
| [DOCS/SOCIAL_LAYER_ARCHITECTURE.md](DOCS/SOCIAL_LAYER_ARCHITECTURE.md) | Soulseek serving/upload resolvers, share indexing, presence, chat, contacts, notifications |
| [DOCS/REKORDBOX_EXPORT_ARCHITECTURE.md](DOCS/REKORDBOX_EXPORT_ARCHITECTURE.md) | Rekordbox XML export, colour tags, hot loops/cues, tempo grid derivation, merge-mode re-export |
| [DOCS/cue-forge-architecture.md](DOCS/cue-forge-architecture.md) | Cue Forge cue/loop generation architecture |
| [DOCS/download_center_architecture_v2.md](DOCS/download_center_architecture_v2.md) | Download Center architecture, v2 |
| [DOCS/TRACK_COMPATIBILITY_SCORING.md](DOCS/TRACK_COMPATIBILITY_SCORING.md) | Harmonic/BPM/energy compatibility scoring |
| [DOCS/SEARCH_TO_MIX_WORKFLOW.md](DOCS/SEARCH_TO_MIX_WORKFLOW.md) | Search-result → mix-building workflow |
| [DOCS/STEM_CACHE_AND_PREFERENCES.md](DOCS/STEM_CACHE_AND_PREFERENCES.md) | Stem separation caching & preferences |
| [DOCS/IMPORT_ORCHESTRATION_AND_PREVIEW.md](DOCS/IMPORT_ORCHESTRATION_AND_PREVIEW.md) | Playlist import orchestration & preview |
| [DOCS/PLAYER_PREP_AND_ROUTING.md](DOCS/PLAYER_PREP_AND_ROUTING.md) | Player prep/routing readiness surfaces |
| [DOCS/ANALYSIS_QUEUE_UX_SURFACES.md](DOCS/ANALYSIS_QUEUE_UX_SURFACES.md) | Analysis queue UX |
| [DOCS/REACTIVE_SEARCH_RUNTIME_TECHNICAL_2026-03-22.md](DOCS/REACTIVE_SEARCH_RUNTIME_TECHNICAL_2026-03-22.md) | Reactive search runtime internals |
| [DOCS/ANTIGRAVITY_LIBRARY_SIDEPANEL_REDESIGN.md](DOCS/ANTIGRAVITY_LIBRARY_SIDEPANEL_REDESIGN.md) | Library sidepanel redesign notes |
| [DOCS/POST_METRICS_LIFECYCLE_AUDIT_PLAYBOOK.md](DOCS/POST_METRICS_LIFECYCLE_AUDIT_PLAYBOOK.md) | Post-download metrics lifecycle audit |
| [DOCS/strict_mode_gui_validation_checklist.md](DOCS/strict_mode_gui_validation_checklist.md) | Auto-download strict-mode GUI validation checklist |
| [DOCS/memory/MEMORY_INDEX.md](DOCS/memory/MEMORY_INDEX.md) | Curated architecture & domain memory notes |

## Subsystems & investigation notes (historical / design)

- [DOCS/workstation/architecture.md](DOCS/workstation/architecture.md), [knowledge-system-vnext.md](DOCS/workstation/knowledge-system-vnext.md), [KNOWLEDGE_LIFECYCLE_ARCHITECTURE.md](DOCS/workstation/KNOWLEDGE_LIFECYCLE_ARCHITECTURE.md), [SETS_AND_TRANSITIONS_REBUILD_PLAN.md](DOCS/workstation/SETS_AND_TRANSITIONS_REBUILD_PLAN.md) — flow, knowledge graph, and transition design notes (see [DOCS/workstation/](DOCS/workstation/))
- [DOCS/discoverability/](DOCS/discoverability/) — routing/library-intelligence lane maps from the Phase 3/4 development passes
- [DOCS/recaps/](DOCS/recaps/) — recap packs for the same passes

## Archived & historical

- **Root docs moved in #807**: [BETA_TESTER_GUIDE.md](DOCS/archive/BETA_TESTER_GUIDE.md), [DOWNLOAD_CENTER_ARCHITECTURE.md](DOCS/archive/DOWNLOAD_CENTER_ARCHITECTURE.md), [LIBRARY_VIRTUALIZATION_DEEPDIVE.md](DOCS/archive/LIBRARY_VIRTUALIZATION_DEEPDIVE.md), [SOULSEEK_LOGIN_AND_SERVICE_SIGNALS_TECHNICAL.md](DOCS/archive/SOULSEEK_LOGIN_AND_SERVICE_SIGNALS_TECHNICAL.md), [RECENT_CHANGES.md](DOCS/archive/RECENT_CHANGES.md)
- **Retired plans (`DOCS/archive/plans/`)**: [CURRENT_AND_FUTURE_PLAN_SUMMARY.md](DOCS/archive/plans/CURRENT_AND_FUTURE_PLAN_SUMMARY.md), [CUE_LAB_WAVEFORM_PARITY_PLAN.md](DOCS/archive/plans/CUE_LAB_WAVEFORM_PARITY_PLAN.md), [SEARCH_ENGINE_HEURISTIC_UPGRADE_PLAN.md](DOCS/archive/plans/SEARCH_ENGINE_HEURISTIC_UPGRADE_PLAN.md), [CONNECTION_SEARCH_HARDENING_IMPLEMENTATION_PLAN.md](DOCS/archive/plans/CONNECTION_SEARCH_HARDENING_IMPLEMENTATION_PLAN.md), [ESSENTIA_REPLACEMENT_PLAN.md](DOCS/archive/plans/ESSENTIA_REPLACEMENT_PLAN.md), [SEARCH_AND_ACQUIRE_OVERHAUL_PLAN.md](DOCS/archive/plans/SEARCH_AND_ACQUIRE_OVERHAUL_PLAN.md), and the archived cockpit / flow plans (`DOCS/archive/plans/WORKSTATION_*.md`)
- **Project meta**: [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md) · [DOCUMENTATION_STATUS.md](DOCS/archive/DOCUMENTATION_STATUS.md) · [DOCUMENTATION_AUDIT_JAN2026.md](DOCS/archive/DOCUMENTATION_AUDIT_JAN2026.md) · [CLEANUP_COMPLETE_SUMMARY.md](DOCS/archive/CLEANUP_COMPLETE_SUMMARY.md)
