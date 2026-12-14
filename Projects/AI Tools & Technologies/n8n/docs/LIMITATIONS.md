# Limitations

What this repository does not prove, and what was not tested. Read this before reusing any of it.

## Not tested

| Item | Why |
|---|---|
| Google Calendar edge cases against the real API | Production runs against the real API covered: initial import, re-import deduplication, incremental with no change, cancelled events skipped on first import, and private redaction. Real updates, cancellations of imported events, recurring exceptions, 410 and 429 were covered only by the mock, which implements the documented `events.list` contract. No real calendar event was created or edited to provoke them. |
| Reply decisions | Lexical rules, calibrated on one mailbox. Uncertain cases are flagged, not drafted. Drafts are scaffolds (the request quoted with placeholders), because the local 3B model invented facts in 3 of 4 trials. Mindora's own `reply_required` column still uses its older rule. |
| Outlook / Microsoft Graph | **DEFERRED.** The owner has no company mailbox yet. The Outlook workflows (04, 05, 07 Outlook) exist unchanged and inactive. No Outlook credential exists, and no Outlook run took place. |
| Error workflow trigger | n8n's CLI `execute` does not fire the `errorWorkflow`; the handler template was imported but not triggered end to end. |
| Queue mode, Postgres, multiple workers | Everything ran in regular mode on SQLite. |
| Real LLM in the AI demo | The suite runs with the deterministic fallback so it is reproducible. Pointing `__LLM_URL__` at a local Ollama works the same way, but model quality was not evaluated here. |
| Load beyond a few hundred items | The largest synthetic run delivered 120 calendar events; production label routing handled 669 actions in batches of 20. |
| Windows-only scripts on other systems | `scripts/*.ps1` were run on Windows 11 with Windows PowerShell 5.1. The Node parts are portable; the PowerShell wrappers were not tried elsewhere. |

## Known behaviour that surprises people (verified on n8n 2.50)

- `publish:workflow` writes to a publication outbox; a running server applies it on its next poll (every 15 seconds by
  default). Sub-workflows called from non-manual runs must be published. Briefly starting a server to "apply" publications
  is not enough unless you wait for the outbox to drain (`scripts/lib.js` waits for it).
- Importing a workflow over an active one can unpublish it.
- `onError: continueErrorOutput` with `alwaysOutputData: true` emits an empty item on the main output when the node fails
  (see [RELIABILITY.md](RELIABILITY.md#the-checkpoint-guard)).
- Code nodes that create new items lose `pairedItem`; use `$('Node').all()[i]` instead of `itemMatching` there.
- `convertToFile` in mode `once` writes a JSON array; use mode `each` for a single object.
- Saving settings `none` did not stop executions started from the CLI from being stored in dev; check what your
  instance actually keeps.

## Scope boundaries

- This is a demonstration and a pattern library, not a product. It has no UI, no multi-tenant model and no SLA.
- The mock stack is deliberately small. Passing tests here means the workflow logic matches the documented API
  behaviour; it does not mean the provider behaves the same under every edge case.
- No personal data is in this repository. Everything under `examples/` is synthetic; the workflow exports were sanitized
  (placeholder credential ids, no mailbox or calendar content).
