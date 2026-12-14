# Stolt-Nielsen: possible future reuse

**Status: a documented possibility only.** Nothing here was connected to, tested in, or built from any Stolt-Nielsen system, document, prompt, credential or data. Any future integration requires company authorization, a security review and approved data-handling procedures.

## Possible use cases
| Use case | How the approach applies |
|---|---|
| Internal AI assistant tracing | one trace per request: route, retrieval, generation and guardrails as spans, with `session.id` for conversations |
| Retrieval diagnostics | candidate counts, scores and ordering per stage, so it is clear whether a missing answer is a retrieval, ranking or context problem |
| LLM latency and performance monitoring | per-stage durations, model load and eval times, timeouts as error spans |
| Token usage and cost visibility | `llm.token_count.*` per call. Phoenix can attach model prices; leave price auto-update off unless policy allows the download |
| Agent execution tracing | AGENT, TOOL and CHAIN spans for each step, with the decision on the span |
| Tool-call monitoring | TOOL spans with tool name, parameters (redacted) and outcome |
| Error and failure analysis | error status and redacted exception events; CODE annotations to label failure types |
| Evaluation and regression tracking | datasets of approved test questions; experiments per release with deterministic evaluators; LLM judges only after they are shown to agree with human labels |

## Conditions an enterprise deployment would need
- **Hosting.** Phoenix self-hosted inside the company network (ELv2 allows internal use), with `PHOENIX_ENABLE_AUTH=true`, TLS and PostgreSQL. Never exposed to third parties as a service.
- **Content.** Metadata-only tracing by default. Content capture only for approved test data, with redaction rules reviewed by security.
- **Retention.** A retention policy agreed with data governance.
- **Telemetry.** Phoenix telemetry and external resources off.
- **Endpoints.** An approved collector endpoint instead of the loopback-only rule used here.
