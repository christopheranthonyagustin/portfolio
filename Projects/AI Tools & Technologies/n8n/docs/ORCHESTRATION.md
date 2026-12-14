# Workflow orchestration in n8n 2.x

How each orchestration capability behaves on n8n 2.50.9 (Community), what this project measured, and where each one fits.

| Capability | How n8n does it | Status here | Notes |
|---|---|---|---|
| Event-driven | Webhook, app triggers (Gmail Trigger polls), n8n Trigger (`init` on start) | Used: `n8n started` starts recovery | The Gmail Trigger is a poller. The case study polls with a Schedule trigger plus its own checkpoint, which gives control over the window and the overlap. |
| Scheduled | Schedule Trigger (interval or cron) | Used: 2, 5, 10, 15 min and daily | Without `GENERIC_TIMEZONE`, schedules use America/New_York: the daily 03:00 job ran at 16:00 in Manila. |
| Webhooks | Webhook node, production URL after publication | Not exposed (loopback only) | Authenticate with header or basic auth, or HMAC checked in a Code node. Never expose without auth. |
| Sub-workflows | Execute Workflow node + Execute Workflow Trigger | Used: monitor → shared pipeline, startup → retry spool and monitor. Portfolio: parent → child. | **n8n 2.x runs only published sub-workflows**, and a publication applies at the next server start (both verified). `callerPolicy: workflowsFromSameOwner`. |
| Sequential | Items flow node to node; `executionOrder: v1` | All workflows | |
| Parallel | Several branches from one node run one after another in v1. Real parallelism comes from separate executions (several triggers, or a sub-workflow with "wait = false"). | Portfolio fan-out passes 5 items to one child execution | Leases in the application make concurrent label runs safe. |
| Branching | IF, Switch, error outputs (`onError: continueErrorOutput`) | Used: resolution gate, apply-failed path, delivery failure → "left in spool" | |
| Shared pipeline | One sub-workflow that every provider calls | Email: WF-06 for Gmail and Outlook. Calendar: direct to `/v1/records`. | Gives one place for normalization, spooling and delivery |
| Workflow state | `$getWorkflowStaticData` (persisted only for trigger runs), files, the application's database | Files and application endpoints | Static data is not saved for manual or CLI runs, so it cannot hold a checkpoint that a manual run must see. |
| Waiting and resumption | Wait node (time, webhook, form); the execution is persisted and resumed | Not used in production. The portfolio approval uses a decision file. | Wait-for-webhook needs a reachable server; the file queue also works offline with the CLI. |
| Long-running | An execution is a single process run. There is no replay after a crash. | Every run takes 5 to 60 s and is safe to repeat | Long processes should be split into restartable steps with external checkpoints (see RELIABILITY.md) |
| Timeouts | Per-node HTTP timeout; workflow `executionTimeout` setting; `EXECUTIONS_TIMEOUT` | HTTP 30 to 60 s everywhere | |
| Concurrency controls | `N8N_CONCURRENCY_PRODUCTION_LIMIT` (regular mode); queue mode with workers | Default (unlimited) in regular mode | The 2-minute label job finished in about 15 s; overlap was safe thanks to the 10-minute leases. |
| Correlation ids | Pass an id in the items; `$execution.id` and `$workflow.id` in expressions | Portfolio: `run-<executionId>-<n>` checked end to end. Email: identity plus idempotency key. Calendar: provenance names the workflow id. | n8n does not propagate trace context into the target API. See OBSERVABILITY.md. |

## Division of responsibility

| Layer | Owns | Does not own |
|---|---|---|
| n8n | Connections, OAuth, polling, pagination, retries of calls, applying decided actions, spooling, scheduling | Business rules, classification, deduplication policy, data storage |
| Application (Mindora) | Identity, dedup, provenance, classification, decisions, revisions, RAG | Provider APIs |
| Durable engine (Temporal or Camunda), when needed | Multi-step transactions that must resume mid-step, human tasks with SLAs | Simple polling |

Moving Mindora's classification into n8n Code nodes would duplicate logic that already has tests and an audit trail, and would bind it to a workflow editor. It was deliberately not done.

## Demonstrated in this repository

- `orchestration/orchestrator-parent.json` → `orchestration/worker-child.json`: fan-out of 5 jobs with correlation ids. The test checks that every id returns.
- `email-routing/gmail-label-routing.json`: queue claim → branch on resolution → apply → read back → report.
- `ai-automation/*`: two-stage process with a human gate in between.
