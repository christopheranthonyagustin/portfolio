# Arize Phoenix for Mindora: assessment

> **Portfolio copy.** This is the original report from the Mindora investigation, unchanged below this note. Paths refer to `Projects/Mindora/observability/phoenix` in the Mindora repository, and to the portfolio layout of commit `f5ee75e5` (`demo/tests`, `examples/...`). The portfolio folder was recovered and reorganized on 2026-12-14; see [PHOENIX_PORTFOLIO_RECOVERY_REPORT.md](PHOENIX_PORTFOLIO_RECOVERY_REPORT.md).

Date: 2026-12-14. Mindora build traced: `cf6d44b0` plus the optional OpenTelemetry instrumentation
(branch `claude/project-thread-ub4gb2`). Data: the synthetic Orion snapshot only (7 notes, 7 chunks),
dataset `orion-synthetic-v1.0.1` (sha256 `ae63f13c...3d1308`), never production data.
Observations (sections 1 to 13) are kept apart from recommendations (section 14). No recommendation was implemented.

## 1. Phoenix version and architecture

- `arize-phoenix==23.0.0`, installed from PyPI into an isolated venv
  (`observability/phoenix/.venv`, Python 3.12.10). The full lock is in `requirements.lock.txt`:
  - `arize-phoenix-client` 5.0.0
  - `arize-phoenix-otel` 0.17.3
  - `arize-phoenix-evals` 5.0.0
  - `openinference-semantic-conventions` 0.1.48
  - `opentelemetry-sdk` 1.46.1
  - pandas 3.1.2
  - SQLAlchemy 2.1.10
- The server is one Python process (FastAPI with a GraphQL and REST API and a React UI) and stores data in SQLite in `PHOENIX_WORKING_DIR` (`observability/phoenix/data/phoenix.db`). PostgreSQL is optional and not used here.
- It receives traces over OTLP/HTTP at `/v1/traces` on port 6006 and over OTLP/gRPC on port 4317.
- Verified endpoints: `/healthz` returns 200; `/arize_phoenix_version` returns `23.0.0`.
- I verified the settings in the installed `phoenix/config.py` because the online docs were unreachable from here (TLS errors). The defaults are `HOST=127.0.0.1`, `PORT=6006` and `GRPC_PORT=4317`.
- Data model:
  - **projects** hold traces of spans, using OpenInference span kinds;
  - **annotations** attach to spans, documents and traces, from a HUMAN, LLM or CODE annotator;
  - **datasets** hold versioned examples;
  - **experiments** run a task over a dataset with evaluators.

## 2. License findings

- The Phoenix server is licensed under the **Elastic License 2.0 (ELv2)**. It is source-available, not OSI open source. ELv2 has three limitations:
  1. You may not provide the software to third parties as a hosted or managed service that gives them substantial access to its features.
  2. You may not circumvent license-key functionality.
  3. You may not remove licensing or copyright notices.
- Running Phoenix locally for one's own development, as here, is allowed. Offering a Phoenix instance as a service to other organisations would not be.
- The client, OTel and OpenInference packages, and the bundled agent skills (`phoenix-tracing`, `phoenix-experiments`), are Apache-2.0.
- The OpenTelemetry .NET packages Mindora uses (1.21.0) are Apache-2.0.
- No Phoenix code is copied into Mindora. Mindora only emits standard OTLP, so it does not depend on Phoenix and could export to any OTLP collector.

## 3. Integration architecture

```
mindora.exe (CLI query / worker)                      observability/phoenix (separate venv)
  Mindora.Core  ActivitySource "Mindora.Rag"  ---- no listener: no spans (default)
     QueryEngine / ClaimGate spans
  Mindora.Infrastructure  HybridRetriever, OllamaClient spans
  Mindora.App   Tracing.Start (only if Observability:Enabled
                and the endpoint is loopback)
     OpenTelemetry SDK  BatchExportProcessor  --OTLP/HTTP protobuf-->  Phoenix 23.0.0 127.0.0.1:6006
     (background thread, 2 s export timeout,                            SQLite data/phoenix.db
      queue 2048, failures dropped)                                     UI, REST, phoenix-client
```

- **Configuration** is `Mindora:Observability` (`MindoraOptions.ObservabilityOptions`):

  | Setting | Default |
  |---|---|
  | `Enabled` | false |
  | `OtlpEndpoint` | `http://127.0.0.1:6006/v1/traces` |
  | `ProjectName` | `mindora` |
  | `CaptureContent` | false |
  | `MaxContentChars` | 1000 |
  | `ExportTimeoutMs` | 2000 |

  Environment overrides follow the usual pattern, for example `MINDORA__Observability__Enabled=true`.
- **Spans** come from `System.Diagnostics.Activity`, which is built into .NET. Core and Infrastructure do not depend on OpenTelemetry. Only `Mindora.App` references the SDK and the OTLP exporter.
- **The project name** is sent as the resource attribute `openinference.project.name`.
- **The CLI** starts tracing after the host is built and flushes it, with a 3 s limit, before exit. The worker starts tracing after `app.Build()`.
- **Endpoint check:** a non-loopback endpoint, an endpoint with credentials or a non-http scheme turns tracing off and logs a warning.

## 4. Instrumented Mindora stages

| Stage | Span (kind) | What is recorded |
|---|---|---|
| Query lifecycle | `mindora.query` (CHAIN) | query id (= trace id), route, generator, stage, overridden stage, grounding, insufficient evidence, conflicts, rejections, LLM and retrieval call counts, input/output (capture only) |
| Routing | `mindora.route` (CHAIN) | strategy, reason, forced |
| Retrieval | `mindora.retrieve` (RETRIEVER) | strategy, fallback, dense availability, relevance grading, top 10 documents (id, score, source, title, status, kind, retriever) |
| Lexical | `mindora.retrieve.lexical` (RETRIEVER) | engine (SQLite FTS5 BM25), exclusions |
| Dense | `mindora.retrieve.embed_query` (EMBEDDING), `mindora.retrieve.dense` (RETRIEVER) | model, engine, executed, error status when unavailable |
| Fusion | `mindora.retrieve.fusion` (CHAIN) | method (RRF), candidates in and out |
| Rerank | `mindora.retrieve.rerank` (RERANKER) | reranked, duplicates collapsed, low-relevance rejected, `reranker.output_documents` |
| Context assembly | `mindora.context` (CHAIN) | passages in and selected, chars used and budget, estimated tokens, untrusted spans removed, answerability coverage, sufficiency and missing terms |
| Generation | `mindora.llm.generate` / `mindora.llm.regenerate` (LLM) | model, prompt, completion and total tokens, invocation parameters (temperature, seed, max tokens), Ollama load, prompt-eval and eval ms, done reason |
| ClaimGate | `mindora.claim_gate` (GUARDRAIL), one per draft (draft-1, source-statements, draft-2) | accepted, stage, reason, claims, kept, removed, counts per status, up to 12 claims with status, evidence chunk and issues (claim text only with capture) |
| Citation and response | `mindora.response` (GUARDRAIL) | decision guard, conflicts, conflict override, citations, out-of-range citations, cited sources, final grounding |

Not instrumented: worker jobs (ingestion, embedding sync, email intake), MCP tool calls and the HTTP receiver. See section 12.

## 5. Actual trace examples

The full trees are in `runs/20261214T025119Z/trace-examples.txt`, produced by `scripts/trace_tree.py`. The run produced 27 traces and 363 spans, about 13 spans per question. OR-02 (abridged):

```
mindora.query (CHAIN) 3344.5 ms   generator source-statements, overridden_stage claim-contradicted, grounded true
  mindora.route (CHAIN) 18.6 ms   Hybrid (default)
  mindora.retrieve (RETRIEVER) 2189.0 ms   fallback lexical-only, dense_available false, kept 7
    mindora.retrieve.lexical 55.4 ms   sqlite-fts5-bm25
    mindora.retrieve.fusion 7.4 ms   rrf 7 -> 7
    mindora.retrieve.dense 0.0 ms [ERROR dense retrieval unavailable]
    mindora.retrieve.embed_query 0.0 ms [ERROR dense retrieval unavailable]
    mindora.retrieve.rerank 22.6 ms   7 reranked
  mindora.context 2.1 ms   7 passages, 670/9000 chars, coverage 1.0
  mindora.answer 927.3 ms
    mindora.llm.generate (LLM) 711.7 ms   659 prompt / 20 completion tokens, seed 42
    mindora.claim_gate (GUARDRAIL) 138.3 ms   draft-1 rejected: claim-contradicted ("the source denies 'personal devices'")
    mindora.claim_gate (GUARDRAIL) 45.2 ms   source-statements accepted: 3 supported claims
  mindora.response (GUARDRAIL) 44.5 ms   1 citation, access-policy.md, grounded
```

## 6. Findings from OR-02, OR-06, OR-08 and OR-09

All 9 cases were run 3 times with tracing on, then 3 times with tracing off. The dataset's own `required_facts` passed 27 of 27 in both runs; abstention cases count as passing when Mindora did not ground an answer. With tracing on, the 3 repeats were identical for every case.

- **OR-02 (contractor personal devices).**
  - The trace shows the whole path: the model wrote the wrong claim, the first ClaimGate span rejected it as `claim-contradicted`, the source-statements ClaimGate span accepted the policy sentences, and the root reports `overridden_stage=claim-contradicted`. It took one LLM call.
  - Observation: the accepted source-statements claim "and never from personal devices" carries the issue "another passage states otherwise (chunk:1)". The "other" passage is the same chunk, because the same passage contains both the employee rule and the contractor exception.
- **OR-06 (false premise, USD 10 million / CEO).**
  - The draft was accepted with 2 supported claims, so the correction ("not USD 10 million, but USD 250,000 ... finance committee") passed on the first draft.
  - The answer also says "No retrieved source mentions CEO."
- **OR-08 (which document defines the current limit).**
  - The draft was accepted. The claim carries "another passage states otherwise (chunk:2)", which points to API spec v1.
  - The answer discloses v1 as an earlier version and names v2 as current. The trace shows that the superseded document reached the context and was handled at disclosure time, not at retrieval time.
- **OR-09 (who may use personal devices).**
  - With tracing on, the lead-in and exception were accepted as 2 supported claims in all 3 repeats.
  - In the tracing-off run, repeat 1 came out as a source-statements answer instead. The model wrote a different draft, and the required facts still passed.
  - That run also changed OR-08's wording in repeats 2 and 3. So llama3.2:3b with seed 42 is not fully deterministic when Ollama is shared; the difference is model variance, not tracing.
- **ClaimGate discards (OR-04, OR-07).**
  - OR-04: the gate accepted the draft after removing 1 of 2 claims, with "statements ... were removed" in the answer. The span lists the kept claim as `Contradicted`. The cause is the gate re-pointing a claim to the superseding passage ("moved from 2026-03-01 to 2026-03-15"): the span, like Mindora's own `Diagnostics.ClaimChecks`, records the verifier's statuses from before that resolution.
  - OR-07 (expected to abstain): three gate rejections in one query (draft-1 `claim-contradicted`, source-statements `off-question`, draft-2 `direct-answer-unsupported`), then an extractive abstention. The final answer is correct.
- **Conflicting evidence.**
  - Every trace has `conflicts=1`. It is the API spec v1 vs v2 pair. That disagreement is appended as "Other retrieved sources, not used for this answer, disagree with each other" even to OR-02, OR-06 and OR-09, which are not about the API.

## 7. Retrieval and ranking observations

- With the isolation settings (Qdrant at `127.0.0.1:9`), every trace shows `fallback=lexical-only` and error-status dense and embedding spans. Phoenix makes a degraded mode visible at a glance.
- **Untraced 2.1 s.** `mindora.retrieve` takes about 2,170 ms while its children add up to about 85 ms:
  - lexical 45 to 86 ms
  - fusion 3 to 8 ms
  - rerank 18 to 23 ms

  The remaining roughly 2.1 s is the vector-store availability probe against a closed port (a refused TCP connect on Windows). That probe has no span of its own. Phoenix located the gap; finer instrumentation would be needed to name it from the trace alone.
- **Candidate counts and ordering.** The fusion span (7 in, 7 out), the rerank span (7 results, 0 rejected) and the ordered `retrieval.documents` and `reranker.output_documents` lists are all visible. With 7 chunks in the corpus, every query retrieves the whole corpus, so ranking failures cannot occur on this dataset.
- **Routing.** OR-05 went `DirectLookup` (the question names a file); all others went `Hybrid`.

## 8. ClaimGate observations

- Each draft gets its own GUARDRAIL span, so the sequence "draft-1 rejected, source statements tried, draft-2 rejected" reads directly from the tree. The tree shows the per-claim status, evidence chunk and issue that caused each rejection.
- **Rejections in 27 traces:**

  | Case | Rejections |
  |---|---|
  | OR-02 | 3 (1 per query) |
  | OR-05 | 3 (`draft-abstained`, the model declined) |
  | OR-07 | 9 (3 per query) |
  | Others | 0 |

- **The cost of rejections is visible.** OR-07 used 2 LLM calls, 1,422 prompt tokens and a 5.5 s median. Other cases used 1 call, about 660 tokens and 3.3 to 3.9 s.
- **Answerability did not stop OR-07.** The `mindora.context` span reported `answerability.sufficient=true, coverage=1.0` because "Orion" and "security officer" occur in the access policy, although no passage names the officer.
- **Fidelity gap.** As noted for OR-04, the recorded claim statuses are taken before superseding-source resolution. Read `accepted`, `kept` and the answer text together.

## 9. Latency and performance observations

Medians over 3 repeats per case, tracing on. Times are per CLI process, including .NET start-up.

| Stage | Median |
|---|---|
| Whole query (`mindora.query`) | 3.27 to 3.91 s (OR-07: 5.50 s) |
| Retrieval | about 2.17 s (about 2.1 s of it the dense probe in this isolated setup) |
| LLM generation | 0.69 to 1.33 s (OR-07: 2.87 s across 2 calls) |
| ClaimGate | 17 to 184 ms per decision |
| Response checks | about 45 ms |
| Routing | about 17 ms |
| Context assembly | about 2 ms |

- **Ollama.** Load time was 5 ms (model already resident). Prompt eval took 45 to 97 ms; eval took 554 to 1,868 ms.
- **Tracing overhead.** The 27 untraced queries took 117.2 s and the 27 traced queries took 115.3 s; the medians were 3.87 s untraced and 4.14 s traced. The difference is within run-to-run noise. Export runs on a background thread, and a test shows 6 queries against an unreachable collector finish under 5 s with shutdown bounded.

## 10. Security and privacy controls

- **Disabled by default.** No listener means no spans; tested.
- **Loopback only.** The endpoint check is tested with public hosts, a private IP, https on a public host, ftp, credentials in the URL and an invalid URL. Phoenix itself listens only on 127.0.0.1:6006 and 127.0.0.1:4317. `Get-NetTCPConnection` showed **0 non-loopback connections** for the Phoenix server process.
- **Phoenix telemetry off.** With `phoenix-env.ps1` loaded, `get_env_telemetry_enabled()` returns False and `get_env_allow_external_resources()` returns False. Model-cost auto-update is disabled.
- **No content by default.** Tested: no `input.value`, `output.value` or document content, and no question or passage text in any attribute. The OTLP export test also checks the wire bytes.
- **Redaction when content is captured:**
  - bearer tokens and JWTs
  - key=value secrets (password, token, api_key, secret)
  - provider keys (`sk-`, `ghp_`, `xox`)
  - email addresses
  - opaque tokens of 40 or more characters

  All become `[REDACTED]` and are truncated to 1000 characters. Exception messages on error spans are also redacted. Tested.
- **Retention.** Traces are purged after 30 days (`PHOENIX_DEFAULT_RETENTION_POLICY_DAYS=30`).
- **Isolation.** Trace runs use a hash-verified copy of the DeepEval snapshot in `%TEMP%`, with Qdrant, receiver (port 47873), sync and email off. Production data, the vault, the live Qdrant collection and the installed app were not touched.
- **Files.** A test confirms tracing writes no files to the data folder. Phoenix data and raw responses are gitignored.

## 11. Tests and results

- `tests/Mindora.Tests/Unit/ObservabilityTests.cs` has 26 tests, all passing. They cover:
  - disabled by default and no spans without a listener
  - non-loopback endpoints refused (6 cases) and loopback accepted (3 cases)
  - span hierarchy and correlation
  - OpenInference and Mindora attributes
  - ClaimGate rejection visible
  - content off by default
  - redaction and truncation
  - redaction patterns (5 cases)
  - error recording with a redacted message
  - identical answer with tracing on and off
  - OTLP protobuf export to a local fake collector (path `/v1/traces`, `application/x-protobuf`, project attribute, no content)
  - collector unreachable (queries not delayed, shutdown bounded)
  - no files written
- The whole suite without real services passes **632 of 632** on the Phoenix branch.
- End to end: Phoenix received 363 spans from 27 traced CLI queries. Required facts passed 27 of 27 traced and 27 of 27 untraced.

## 12. Integration limitations

- The dense availability probe, SQLite query logging after the answer, and the MCP, receiver and worker paths have no spans.
- Route, lexical, fusion and rerank spans are created retroactively from measured durations. Their start times are approximate and their order in the tree can differ from execution order (dense and embed spans appear after fusion).
- ClaimGate claim statuses are taken before superseding-source resolution (section 8).
- `mindora.gate.claims` (a count) and `mindora.gate.claims.<status>` share a prefix. Phoenix keeps the counts as dotted keys inside the nested attribute dict, which is readable but untidy.
- Up to 10 retrieval documents and 12 claims are recorded per span.
- Content capture is all or nothing (question, passages, prompts, claims, answer). It is meant only for synthetic data.
- The Orion corpus has 7 chunks, so retrieval and ranking failures cannot be observed. Dense retrieval was off by isolation design.
- Phoenix's own evaluators and LLM judges were not used. Under the DeepEval and Ragas findings, the only local judge (llama3.2:3b) is not reliable enough.
- The 3-build comparison replays recorded answers (DeepEval collect runs). The base 1.6.1 and remediation RC builds have no instrumentation, so only their final answers can be compared, not their spans.

## 13. Comparison with Ragas and DeepEval

| | Ragas 0.4.4 | DeepEval 4.3.7 | Phoenix 23.0.0 |
|---|---|---|---|
| What it measures | answer and retrieval quality scores | test-case metrics, pytest regression | how each answer was produced (traces) |
| Unit of analysis | dataset sample | test case | span within one query |
| Where a failure happens | no (score per sample) | no (score per case) | **yes**: route, retrieval, context, draft, ClaimGate, response |
| Latency, tokens, model parameters | no | no | yes, per stage |
| Needs an LLM judge for its main value | yes (3B judge unreliable) | yes (3B judge approved for no metric) | **no**: deterministic annotations and replay experiments work without a judge |
| Build comparison | separate reports | separate reports | experiments side by side on one dataset |
| License | Apache-2.0 | Apache-2.0 | ELv2 (server) |

The three tools complement each other. Ragas and DeepEval say whether an answer is good; Phoenix says why it came out that way.

On the Orion dataset, the replay experiments with the dataset's own `required_facts` check gave:
- base 1.6.1: 6/9 (OR-06, OR-08 and OR-09 fail)
- remediation RC: 8/9 (OR-02 fails)
- final RC: 9/9

The same direction as the stricter DeepEval checks (4/9, 7-8/9, 9/9).

## 14. Recommendations (not implemented)

1. Add a span or event for the dense availability probe, and consider a short-lived negative-availability cache for CLI runs. This makes the 2.1 s fallback cost explicit and avoids paying it again.
2. Return the post-resolution claim statuses from `ClaimGate.Decide` (or add a "resolved by a later source" status). Then diagnostics and spans match the accepted answer (OR-04).
3. Limit the "other retrieved sources disagree" disclosure to sources that relate to the question. Every Orion answer currently carries the API v1/v2 note.
4. Do not flag "another passage states otherwise" when the contradicting passage is the claim's own evidence chunk (OR-02 source statements).
5. For identity questions ("who is"), check before generation that a passage names a person. OR-07 spent 2 LLM calls and about 2.2 s on an unanswerable question.
6. Rename the count attribute to `mindora.gate.claims.total` to avoid the prefix collision.
7. Instrument MCP tool calls and worker jobs, and add `session.id` for MCP conversations, if production tracing (metadata only) is wanted later.
8. Keep `CaptureContent` limited to synthetic or disposable data; any production tracing should stay metadata only.

## 15. Should Phoenix remain part of Mindora's development toolchain?

**Yes, as an optional, local, development-time diagnostic tool, kept off in production by default.** It answered 11 of the 12 investigation questions positively:

| Question | Answer |
|---|---|
| Complete lifecycle | yes |
| Retrieval and ranking decisions | yes |
| Where evidence is lost | yes, down to the stage |
| Why ClaimGate rejects | yes, per claim |
| Per-stage cost | yes |
| Slow or failing components | yes (it found the untraced 2.1 s) |
| Correlation | yes, one trace id |
| Annotations and evaluations | yes, CODE annotations |
| Datasets and experiments | yes |
| Build comparison | yes, by replay |
| What is still missing | see section 12 |

The remaining caveats:
- It adds an ELv2 dependency, but only for local use and outside Mindora's code.
- It adds a Python venv of about 150 packages.
- Its value depends on the instrumentation staying accurate.
