# n8n research assessment

Date: 2026-12-14. Question: how far can self-hosted n8n 2.x (Community edition) carry orchestration, reliability,
observability, scale and AI-assisted work for a private knowledge system, and where does it stop?

Legend: **Verified** = run or inspected here. **Measured** = a number from this project.
**Documented** = vendor documentation, not tested. **Hypothesis** = reasoned, not tested.

## 1. Orchestration

- **Verified.** The available primitives are:
  - Execute Workflow (parent and child, with correlation ids; 5 of 5 matched);
  - schedule and startup triggers;
  - error workflows;
  - file-based hand-offs inside an allowlisted folder.

  Together they are enough for a coordinated system of 14 workflows.
- **Verified.** In 2.x, sub-workflows run only when published. Publishing goes through an outbox that a running server
  polls every 15 seconds. Importing over an active workflow can unpublish it.
- **Documented.** There is no durable mid-step replay. Long-running sagas belong in Temporal or Camunda
  (see N8N_TECHNOLOGY_COMPARISON).

## 2. Reliability

- **Verified.** The following controls behave as designed under injected failures (see N8N_RELIABILITY_ASSESSMENT):
  - retry with wait;
  - error outputs;
  - idempotent delivery;
  - checkpoint discipline;
  - read-back verification.
- **Verified, production.** Two defects came from combining defaults:
  - `alwaysOutputData` together with `continueErrorOutput`;
  - trusting an API answer as proof that the change happened.

  Both were fixed and are now covered by tests.

## 3. Observability

- **Measured.**
  - 1,219 executions and 3 errors on day one.
  - A label batch of 20 takes 14 to 25 s, and a monitor run 5 to 20 s.
  - A 30-day import of 636 messages took 442 s.
- **Verified.** In Community, execution history, a log file, status files written by workflows, and the optional
  Prometheus `/metrics` are available.
- **Documented.** Log streaming and OTel export are not available in Community.
- **Recommendation.** Put the n8n execution id into delivered metadata. Alert on checkpoint age and on workflows that are
  expected to be active but are not.

## 4. Performance and scalability

- **Measured.**
  - Execution data with saving on was about 3.8 GB on day one; most of it was message bodies from two workflows.
  - The calendar mock runs took 11 to 18 s each; the 120-event burst took 66 s.
- **Measured, production.** Gmail's per-user quota was the first limit hit, before CPU or database. The error names it
  "Units per minute per user". One run that read 669 messages while the monitor was also active failed. Runs of 120
  with 75-second pauses succeeded. The exact threshold was not measured.
- **Hypothesis.** SQLite and regular mode suit a single user. Several mailboxes at 5-minute cadence would call for
  Postgres and queue mode, and for per-account pacing.

## 5. AI capabilities

- **Verified (portfolio):** request → rules classification → model analysis → schema-validated recommendation → human
  approval file → simulated action → audit.
  - Five synthetic requests; the high-risk one with an injection attempt was escalated.
  - Nothing ran without a recorded decision, and only the approved request reached the simulated action.
- **NOT TESTED in this run:** the live model path. The suite runs with the deterministic fallback so it is
  reproducible; `__LLM_URL__` can point at a local Ollama.
- **Assessment.** n8n is a good host for "AI proposes, human disposes" flows, because approvals and audit fit naturally
  as files or queue items. Model output must be validated before any branch uses it, because n8n has no type system
  between nodes.

## 6. Overall

n8n is a sound integration layer for Mindora when four rules hold:
1. the application decides;
2. every hand-off is idempotent;
3. a failed read never moves a checkpoint;
4. every change is verified at the destination.

The biggest operational risks found were silent ones: an inactive workflow, a checkpoint moved on error, and success
reported without verification. Monitoring of expected state is the main gap left.
