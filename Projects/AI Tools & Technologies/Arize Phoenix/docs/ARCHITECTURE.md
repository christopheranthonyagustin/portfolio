# Architecture

```
Application process                                         Local Phoenix (separate venv, ELv2)
  pipeline stages -> spans (Activity / OTel API)            127.0.0.1:6006  UI, REST, OTLP/HTTP /v1/traces
     no listener / tracing off  -> no spans                 127.0.0.1:4317  OTLP/gRPC
     tracing on (loopback only) -> OTel SDK                 SQLite in PHOENIX_WORKING_DIR
         BatchSpanProcessor --OTLP/HTTP protobuf-->         projects -> traces -> spans
         (background thread, 2 s timeout, drop on error)    annotations, datasets, experiments
                                                                ^
Analysis scripts (phoenix-client 5.0.0) ------------------------+  read spans, annotate (CODE),
                                                                    create datasets, run replay experiments
```

## Design rules
1. **The application depends on OpenTelemetry, not Phoenix.** Spans use standard OTLP and OpenInference attributes, so any OTLP backend can receive them.
2. **Disabled by default.** In .NET, an `ActivitySource` without a listener returns `null` from `StartActivity`, so tracing costs almost nothing when off. In Python the no-op tracer provider does the same.
3. **Loopback only.** The endpoint must be http(s) on 127.0.0.1, ::1 or localhost, with no credentials in the URL. Anything else keeps tracing off (Mindora logs a warning; the demo raises an error).
4. **Metadata by default, content by choice.** Ids, scores, counts, decisions, timings and token counts are always recorded. Question, passages, prompts, claim text and answers are recorded only with `CaptureContent`, and then redacted and truncated.
5. **Never on the query path.** Export runs on a batch thread. An unreachable collector costs only the export timeout on that thread. Shutdown is bounded.
6. **Decisions on spans.** Each span carries why a stage did what it did, not only its output:
   - route reason
   - fallback mode
   - kept and rejected counts
   - answerability coverage
   - gate stage and per-claim status
   - conflict override

## Span model (Mindora)
```
mindora.query (CHAIN)                         query id = trace id; final generator, stage, grounding
  mindora.route (CHAIN)                       strategy, reason
  mindora.retrieve (RETRIEVER)                strategy, fallback, dense availability, grading, documents
    mindora.retrieve.lexical (RETRIEVER)      SQLite FTS5 BM25
    mindora.retrieve.embed_query (EMBEDDING)  bge-m3; error status when unavailable
    mindora.retrieve.dense (RETRIEVER)        Qdrant
    mindora.retrieve.fusion (CHAIN)           RRF, candidates in/out
    mindora.retrieve.rerank (RERANKER)        output documents, duplicates, low-relevance drops
  mindora.context (CHAIN)                     passages, chars/budget, tokens, answerability
  mindora.answer (CHAIN)
    mindora.llm.generate (LLM)                model, tokens, temperature/seed, Ollama timings
    mindora.claim_gate (GUARDRAIL)            per draft: accepted, stage, claims with status/evidence/issues
    mindora.llm.regenerate (LLM)              only after a rejected draft
    mindora.claim_gate (GUARDRAIL)
  mindora.response (GUARDRAIL)                citations, out-of-range citations, conflicts, final grounding
```
- Child spans of stages that are measured inside a single method (route, lexical, fusion, rerank) are created after the fact from measured durations (`startTime` plus `SetEndTime`). They are accurate in length but not exactly ordered.
- Not instrumented in Mindora: MCP tool calls, the HTTP receiver, worker jobs and the dense availability probe.

## Phoenix configuration (verified in arize-phoenix 23.0.0 `phoenix/config.py`)
| Variable | Value used | Why |
|---|---|---|
| `PHOENIX_HOST` | 127.0.0.1 | loopback only (also the default) |
| `PHOENIX_PORT` / `PHOENIX_GRPC_PORT` | 6006 / 4317 | defaults |
| `PHOENIX_WORKING_DIR` | project `data/` | isolated SQLite store |
| `PHOENIX_TELEMETRY_ENABLED` | false | product-analytics pixels off |
| `PHOENIX_ALLOW_EXTERNAL_RESOURCES` | false | no public-internet requests of its own |
| `PHOENIX_DISABLE_MODEL_COST_AUTO_UPDATE` | true | no price downloads |
| `PHOENIX_DEFAULT_RETENTION_POLICY_DAYS` | 30 | traces purged after 30 days (0 = forever) |
