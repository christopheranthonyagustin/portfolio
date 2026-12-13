# ADR 0006: Publishing policy by target class with approvals

- Status: Accepted
- Date: 2026-12-06

## Decision
Every write target is classified, and the class decides what Mindora may do:

| Class | Example | Mode |
|---|---|---|
| OriginalSource | PDFs, media, imported files | Refuse (never written) |
| GeneratedNote | `Knowledge/**` notes with `mindora_id` | Auto-write (proposal if the user edited it) |
| PortfolioAsset | README, portfolio pages | Approval |
| ProjectDoc | `Projects/**/docs` | Safe refinements auto-apply only if `AutoApplySafeRefinements=true` (default false), otherwise approval |
| UserNote | any other note | Approval |
| Forbidden | `.git`, `.obsidian`, outside the vault | Refuse |

- Before any change, a `note_revisions` row is saved, so every change can be restored (`mindora restore-revision`).
- Writes are atomic (temp file then `File.Replace`).
- Approval checks that the target has not changed since the proposal was made (stale check).
