# ADR 0004: Generated knowledge goes in a configurable Knowledge folder at the vault root

- Status: Accepted (deviation, configurable)
- Date: 2026-12-06

## Context
The SRS keeps generated notes apart from the user's own notes. The vault has three top-level folders: `Certifications`, `project-manager` and `Projects`. The person asked that no existing vault file outside the project folder be modified.

## Decision
- Generated notes go in `<vault>/Knowledge/` with these subfolders: Learning, Technical, Decisions, Projects/<name>, Workflows and Research.
- Proposals go in `Knowledge/_Mindora Proposals`.
- Both paths are settings (`Publishing.KnowledgeFolder` and `Publishing.ProposalsFolder`).
- Mindora only **creates** files in this folder. It never edits an existing user file without an approved proposal (ADR 0006).

## Consequences
- This adds one new top-level folder to the vault. That is a deviation from "everything under Projects/Mindora". It was chosen because generated notes are vault-wide knowledge, not project files.
- To keep everything inside the project folder instead, set `KnowledgeFolder` to `Projects/Mindora/Knowledge`.
- During validation, publishing was switched off (`Publishing.Enabled=false`), so nothing was written to the real vault until the person decides.
