# Technology comparison: n8n, Temporal, Airflow, Node-RED, Camunda, Power Automate

Date: 2026-12-14. The full comparison, with sources, is in
[docs/TECHNOLOGY_COMPARISON.md](../docs/TECHNOLOGY_COMPARISON.md). This report states the conclusion and what it rests on.

## Evidence base

- **n8n (measured):** this project's live instance and the portfolio suite. 14 workflows, runs of 5 to 40 s, no custom
  server code, every unit safe to repeat.
- **The other five (documented, not run):** vendor documentation and 2026 overviews. None of them was installed or
  benchmarked here. Statements about them are second-hand.

## Conclusion

| Need | Best fit | Why |
|---|---|---|
| API integration: mail, calendar, intake, label actions | **n8n** | The least code. OAuth, pagination and retries are built in, and it is self-hosted and free. |
| A process that must resume mid-step, or has non-idempotent side effects | Temporal | Durable execution with replay. n8n can only "run it again safely". |
| A regulated human workflow with SLAs and BPMN audit | Camunda | Process models that business readers can follow; escalations |
| Batch data pipelines with backfills | Airflow | Scheduling with data dependencies |
| Edge or IoT message flows | Node-RED | Lightweight, runs on a device |
| A Microsoft 365 organisation without hosting | Power Automate | Tenant governance, connectors. Cloud and licensed, which rules it out here (no paid services). |

**Recommendation for Mindora:** keep n8n. Its weakness is that it has no durable replay. The project covers that with a
pattern that is tested here:
1. the provider is the source of truth;
2. checkpoints move only after Mindora accepts the data, and never after a failed read;
3. delivery is idempotent;
4. every action is verified.

Re-evaluate Temporal only if Mindora needs side effects that cannot be made idempotent, such as sending mail or
payments. Both are out of scope.
