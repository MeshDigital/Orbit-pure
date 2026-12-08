# Services, Audio & Database Rules

Applies to `Services/` (and adjacent `Database/` / `Engine/` code). Root `AGENTS.md` always applies.

- **DI singletons:** a throwing constructor poisons a singleton for the app lifetime — non-critical services must degrade gracefully, never throw in constructors.
- **Audio playback & DSP:**
  - Never set `IWavePlayer.Volume` (changes Windows master volume on WASAPI); always use `VolumeSampleProvider`.
  - Never seek `AudioFileReader` directly on FLAC/M4A; use `Services/Audio/ExactSeek`.
  - Create resamplers only through `OffsetSafeResampler` (`ResamplerGuardTests`).
  - Keep audio extension lists in `AudioFormats` (`AudioFormatsGuardTests`).
- **Library files & schema:**
  - Never move library track files directly with `File.Move`; go through `FileRelocationService` (`FileRelocationGuardTests`).
  - Never run `dotnet ef migrations add`; schema changes go through `SchemaMigratorService` raw SQL + `SchemaReconciler` + `FreshDatabaseSchemaParityTests`.
- **Layer boundaries & errors:**
  - Core `Services/` and `Engine/` must not reference Workstation ViewModels (`CoreServicesNoWorkstationGuardTests`).
  - No empty `catch {}` — log via `ILogger` / `EngineDiagnosticsService` or surface via `NotificationCenterService`.
  - On bug fixes, grep every caller of the touched service method and fix the root cause once in shared code.
