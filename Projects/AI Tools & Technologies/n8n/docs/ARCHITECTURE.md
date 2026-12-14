# Architecture

## 1. The reference system (case study: a personal knowledge system fed by n8n)

The real installation behind this project runs n8n 2.50.9 (Community, SQLite, loopback only) next to a knowledge application ("Mindora") that has an authenticated HTTP intake. It has 14 workflows: 13 for email and one for calendar. They form a **coordinated orchestration**: one startup and recovery entry point, a shared delivery pipeline reached through Execute Workflow, a durable file spool with a retry workflow, reconciliation, monitoring, and an action queue owned by the application. It is not a set of loosely connected flows.

```mermaid
flowchart TB
  subgraph Triggers
    INIT([n8n started])
    T10([every 10 min])
    T5([every 5 min])
    T2([every 2 min])
    T15([every 15 min])
    D3([daily 03:00])
    MAN([manual])
  end
  subgraph n8n
    W01[01 Startup and Recovery]
    W02[02 Gmail historical import 30 d]
    W03[03 Gmail monitor]
    W04[04 Outlook historical import]
    W05[05 Outlook monitor]
    W06[06 Shared pipeline<br/>normalize, spool, deliver]
    W07G[07 Labels - Gmail]
    W07O[07 Categories - Outlook]
    W08[08 Reply triage and drafts - never sent]
    W10[10 Retry spool]
    W11[11 Reconciliation 7 d]
    W12[12 Monitoring]
    W13[13 Label verification - read only]
    W20[20 Google Calendar ingestion]
  end
  subgraph Files[spool folder]
    PEN[(pending/*.json)]
    DEL[(delivered/*.json)]
    ST[(status/*.json)]
    CP[(calendar/checkpoint)]
  end
  subgraph App[Knowledge application HTTP API]
    H[/v1/health/]
    CK[/v1/email/checkpoint/]
    MSG[/v1/email/messages/]
    ACT[/v1/email/actions/]
    STA[/v1/email/status/]
    REC[/v1/records/]
  end
  G[(Gmail)]
  O[(Outlook)]
  C[(Google Calendar)]
  INIT & T10 --> W01
  W01 --> H
  W01 -->|Execute Workflow| W10
  W01 -->|Execute Workflow| W03
  MAN --> W02 & W04 & W13
  T5 --> W03 & W05 & W10 & W08
  D3 --> W11 -->|windowDays 7| W03
  W02 & W03 --> CK
  W02 & W03 --> G
  W04 & W05 --> O
  W02 & W03 & W04 & W05 -->|Execute Workflow| W06
  W06 --> PEN --> MSG
  W06 --> DEL
  W10 --> PEN
  W10 --> MSG
  W10 --> DEL
  T2 --> W07G & W07O
  W07G & W07O & W08 --> ACT
  W07G --> G
  W07O --> O
  W08 --> G
  T15 --> W12 & W20
  W12 --> STA
  W12 --> ST
  W13 --> G
  W20 --> C
  W20 --> REC
  W20 --> CP
  W20 --> ST
```

### Responsibilities

| Concern | Owner |
|---|---|
| Provider access (OAuth, polling, pagination, label and category API calls) | n8n |
| Durable hand-off when the application is down | n8n: spool file first, delivered marker after a 202 |
| Identity, deduplication, checkpoints for email | Application (checkpoint moves in the same transaction as the batch) |
| Security screening, classification, label decisions, retries per stage, dead letters | Application |
| Knowledge ingestion, revisions, provenance, retrieval (RAG) | Application |
| Calendar sync token | n8n checkpoint file (advanced only after every event was accepted) |

### Data hand-offs

- Monitor → shared pipeline: raw provider messages plus `_mindora` metadata (provider, account, checkpointAt).
- Shared pipeline → application: normalized batch (≤100 messages), answer `{accepted, duplicates, rejected}`.
- Application → label workflow: `{id, payload: {messageId, add[], remove[], markRead:false}}` with a 10-minute lease.
- Calendar → application: one external record per event (section 2 of GOOGLE_CALENDAR_INGESTION.md).

## 2. This portfolio project

The standalone project reproduces each pattern without the application or real accounts. One mock process (`examples/mock-services/mock-stack.js`) stands in for Gmail, Google Calendar, the knowledge intake, a flaky dependency and a "simulated action" endpoint.

```mermaid
flowchart LR
  subgraph n8n [n8n CLI, own user folder .runtime/n8n]
    CAL[calendar-google-ingestion]
    LBL[gmail-label-routing]
    ORP[orchestrator-parent] -->|Execute Workflow| ORC[worker-child]
    REL[retry-and-idempotency]
    AII[ai intake] -. pending-approvals.json .-> AIA[ai approval]
    ERR[error-handler]:::off
    FJ[failing-job]:::off -. errorWorkflow .-> ERR
  end
  MOCK[(mock-stack :47990<br/>calendar, gmail, intake, chaos, actions)]
  SP[(.runtime/spool)]
  LLM[(optional local Ollama)]
  CAL & LBL & REL & AIA --> MOCK
  AII -.-> LLM
  CAL & ORP & REL & AII & AIA --> SP
  classDef off stroke-dasharray: 4 4
```

Dashed: the error workflow runs only for production (trigger) executions, so the CLI tests check its definition statically.
