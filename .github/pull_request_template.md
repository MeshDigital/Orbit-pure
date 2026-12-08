## Summary

<!-- What changed and why. Link the tracking issue: Closes #n or Part of #n. -->

Closes #

## Validation

- [ ] `.\Tools\validate.ps1` passes (`git diff --check`, `dotnet build SLSKDONET.csproj`, Architecture guards, `dotnet format analyzers`)
- [ ] Focused unit tests for touched areas pass (paste command / summary below)
- [ ] Checked `gh pr list` for overlap on core files (`App.Composition.cs`, `SLSKDONET.csproj`, `Database/AppDbContext.cs`, `Themes/DesignTokens.axaml`, `Services/Setup/FirstRunDetector.cs`, `AGENTS.md`)

## ORBIT Checklist

- [ ] **No placebo UI / no silent failures** (every control wired; no empty `catch {}`)
- [ ] **ViewModels:** event-bus / collection / timer subscriptions implement `IDisposable` and unsubscribe
- [ ] **Tests:** isolated DB only (`ORBIT_DB_PATH` + `TestDatabaseSetup`); never touches `%AppData%/ORBIT`
- [ ] **Schema changes (if any):** `SchemaMigratorService` raw SQL + `FreshDatabaseSchemaParityTests` (no `dotnet ef migrations add`)
- [ ] **User-facing release changes (if any):** bumped `FirstRunDetector.CurrentSetupVersion` and updated `WhatsNewStepViewModel.Items`
- [ ] **Hygiene:** no secrets, `config.ini`, `*.db`, `.bak`, or hack scripts under source directories
