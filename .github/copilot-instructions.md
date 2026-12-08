# Copilot Instructions for ORBIT (SLSKDONET)

Follow `AGENTS.md` at the repository root — it is authoritative. Do not duplicate its rules here.

## Session and handover hygiene
- Keep one issue or logically related change per conversation; work in a dedicated worktree outside OneDrive on a `copilot/<short-name>` branch.
- Run `.\Tools\validate.ps1` before pushing and review the actual `git diff origin/master...HEAD`, not conversation history.
- Persist durable decisions in `AGENTS.md` or `DOCS/memory/` rather than chat history.
