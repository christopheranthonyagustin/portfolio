# n8n compared with Temporal, Apache Airflow, Node-RED, Camunda and Power Automate

**Method.** Desk research (December 2026) plus what this project measured on n8n 2.50.9. None of the alternatives was installed, as the brief required. Statements about the alternatives come from their public positioning and documentation and are marked as such. The n8n column is backed by tests in this repository.

## 1. What each tool is for

| Tool | Core model | Who writes the workflow | Durable state | Typical fit |
|---|---|---|---|---|
| **n8n** (2.50.9, self-hosted Community) | Visual node graph, JSON definition, JavaScript Code nodes, ~400 integrations, sub-workflows | Integrators and developers | Each execution is persisted with its data. No replay or resume of a crashed run. Waits resume through webhooks. | SaaS and API integration, polling, light business automation, AI agents around APIs |
| **Temporal** | Code-first durable execution (Go, Java, TypeScript, Python, .NET). Workflow history is replayed after a crash. | Software engineers | Full event history; survives process and host failure mid-step | Long-running, business-critical transactions; sagas; payment and order flows |
| **Apache Airflow** | Python DAGs scheduled in batches | Data engineers | Task instances in a metadata database; retries per task | Scheduled data pipelines and ETL; not built for event-driven work at low latency |
| **Node-RED** | Flow-based message wiring, JavaScript function nodes | IoT and edge developers | In memory by default; context stores are optional | Device and IoT glue, dashboards, edge gateways |
| **Camunda 8** | BPMN 2.0 and DMN models executed by the Zeebe engine | Business analysts with developers | Process state persisted by the engine; user tasks; timers; compensation | Human-in-the-loop business processes with audit and compliance needs |
| **Power Automate** | Low-code cloud flows inside Microsoft 365 | Business users | Managed by Microsoft; run history in the tenant | Microsoft 365 automation; approvals in Teams and Outlook |

## 2. Requirements from this project, side by side

| Requirement (from the Mindora email and calendar work) | n8n (measured here) | Temporal | Airflow | Node-RED | Camunda | Power Automate |
|---|---|---|---|---|---|---|
| Gmail, Google Calendar and Outlook connectors | Built in. Gmail and the Google OAuth credential were used for real. | Write them yourself (SDK calls) | Provider operators exist, batch-oriented | Community nodes | Connectors (8.x), else code | Native for Outlook; Gmail connector has restrictions |
| Polling every 2 to 15 minutes | Schedule trigger, measured | Schedules or cron workflows | Natural (scheduled DAGs) | Inject node | Timer events | Recurrence trigger |
| Survives a crash mid-run | **No replay.** The design must make a re-run safe: checkpoints that move only after success and idempotent delivery. This was proven by killing the CLI mid-run (calendar test T11). | **Yes, by design** (history replay) | Task retried from the start | No | Yes, at the BPMN step | Platform-managed |
| Exactly-once side effects | Not provided; idempotency keys in the receiving system (Mindora) are required | At-least-once activities plus idempotency, but with well-defined semantics | At-least-once tasks | No | At-least-once jobs | Not guaranteed |
| Human approval | Wait node with a resume webhook, or a file or database queue (the portfolio uses a decision file) | Signals and queries | Not a strength | Manual | **First-class user tasks** | First-class (Approvals) |
| AI agents and tool calling | Built-in AI Agent, LLM, vector-store and MCP nodes | Code it | Code it | Community nodes | Agentic connectors in recent versions | Copilot and AI Builder (licensed) |
| Self-hosted, no licence cost | Yes (Community), with limits listed in SECURITY.md | Yes (MIT, server and SDKs) | Yes (Apache 2.0) | Yes (Apache 2.0) | Self-managed 8.x needs a licence for production; 7.x CE is end of life | No (Microsoft cloud only) |
| Git-based change control | Enterprise only for built-in Git; here JSON export plus a generator script | Code in Git | Code in Git | Projects feature with Git | Models in Git | Solutions and ALM in Power Platform |

## 3. Where n8n is sufficient

- **Integration and orchestration around APIs.** Reading Gmail, Google Calendar and Outlook, calling Mindora's HTTP API, applying labels: n8n removes the most code here. The 13 Mindora email workflows and the calendar workflow have no custom server code at all.
- **Short, restartable units of work.** Each run here takes 5 to 40 seconds and is safe to repeat. That is the shape n8n handles well.
- **Light human approval and AI steps**, where a lost run can simply be repeated.

## 4. Where something else is the better choice

- **Long-running or money-moving processes** that must resume exactly where they stopped (multi-day sagas, payments, compensation): **Temporal**. n8n's answer is "run it again safely", which needs idempotent targets everywhere.
- **Regulated human workflows** with SLAs, escalations, BPMN audit and business-readable models: **Camunda**.
- **Heavy batch data pipelines** with backfills and data dependencies: **Airflow** (or Dagster).
- **Edge and IoT message flows**: **Node-RED**.
- **Teams that live in Microsoft 365** and need tenant-governed approvals without hosting: **Power Automate**.
- **Business rules and data governance** (classification, provenance, revisions, deduplication): keep them **in the application**. Mindora does this, not n8n. The workflow engine should only move data and call APIs.

## 5. Recommendation for Mindora

Keep n8n as the integration layer. Its weak point, no durable replay, is already covered by the pattern this project uses and tests:

1. The provider is the source of truth.
2. Checkpoints move only after Mindora accepted the data.
3. Mindora deduplicates by a stable identity and an idempotency key.
4. Every run is safe to repeat.

Re-evaluate Temporal only if Mindora gains multi-step side effects that cannot be made idempotent, for example sending mail or making payments. That is out of scope today: nothing here sends anything.

## Sources

The comparison of alternatives uses vendor documentation and these overviews: [n8n Community edition features](https://docs.n8n.io/hosting/community-edition-features/), [n8n plans](https://n8n.io/plans), [Upstash: durable workflow engines compared (2026)](https://upstash.com/blog/durable-workflow-engines-compared-every-major-option-in-2026), [Automation Atlas: Camunda vs Temporal 2026](https://automationatlas.io/answers/camunda-vs-temporal-2026/), [TechTarget: open source workflow engines 2026](https://www.techtarget.com/it-infrastructure/tip/6-best-open-source-workflow-engines-for-2026). The third-party rankings are opinions; the n8n column is measured.
