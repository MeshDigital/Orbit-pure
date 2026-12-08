# Tests Rules

Applies to `Tests/`. Root `AGENTS.md` always applies.

- **Strict DB & user-data isolation:** tests must use the isolated DB (`ORBIT_DB_PATH` + `TestDatabaseSetup`, `OrbitPaths.LibraryDbPath`). Never read or write `%AppData%/ORBIT/config.ini`, live `library.db`, or user audio library files.
- **Regression & contract discipline:** bug fixes add a failing-first regression test. Pin observable behaviour and edge cases (empty, single item, error, disposal, DB isolation), not private helper call counts.
- **Never weaken tests:** never loosen assertions, skip failing tests, or add stale entries to Architecture guard baselines to pass a build.
- **Architecture guards:** `Tests/SLSKDONET.Tests/Architecture/` guards stay focused on code invariants and must stay green via `.\Tools\validate.ps1`.
- **Hygiene:** no `.py`/`.ps1`/`.bat`/`.bak` files under `Tests/` (`RepoHygieneGuardTests`).
