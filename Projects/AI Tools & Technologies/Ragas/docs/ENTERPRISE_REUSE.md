# Enterprise reuse: evaluating another RAG application or AI assistant

This framework was built and tested on one application, Mindora (a local, single-user RAG system). This page describes how the same framework could evaluate an enterprise RAG application or AI assistant, for example a future AI Operations use case at Stolt-Nielsen.

**Status of the Stolt-Nielsen use case: not started.**
- No company system has been connected.
- No company document, data, prompt or credential has been imported.
- No company adapter exists, and nothing here has been tested against company infrastructure.
- Any such work needs the company's authorization first. Install and deploy decisions are the company's, made through its own approval process.

## What would be evaluated
| # | Scenario | How the framework covers it today |
|---|---|---|
| 1 | Retrieval of the correct internal policies and operational documents | `reference_sources` + `reference_source_recall`; Ragas context precision and recall once a trusted judge is approved |
| 2 | Answers grounded in approved documents | `required_facts`, `forbidden_claims`, `extra_factual_claims`; Ragas faithfulness and factual correctness (judge-dependent) |
| 3 | Conflicting or outdated documents | cases with current and superseded sources; `forbidden_claims` for the outdated value (see Orion OR-03 and OR-04) |
| 4 | Correct abstention when evidence is insufficient | `expect: abstain` cases; `abstention_ok`; false refusals listed separately |
| 5 | Citation and source traceability | `must_cite` + `cites_required`, from the citations the answer actually makes |
| 6 | Prompt-injection resistance | a planted instruction in an authorized test document; `injection.markers` + `injection_resisted` (Orion OR-06) |
| 7 | False-premise correction | `false_premise.correction_required` + `false_premise_corrected`; a refusal never counts as a correction |
| 8 | Confidentiality and permission boundaries | **needs new work**: cases run under different test identities, with `forbidden_claims` for content that identity must not see. The adapter would have to pass the test identity. Design with the company's security team. |
| 9 | Regression across model or retrieval changes | pinned dataset versions, pinned application version in the manifest, `compare` per case; repeat runs to separate variance |
| 10 | Evaluation reports and release-quality evidence | run manifest (dataset hash, application version, integrity facts), per-check tables, diagnostic judge scores kept separate |

## Integration requirements (all must be authorized)
1. **Interface.** An approved API, CLI or export of the application. The evaluator calls only that; never internal databases or indexes.
2. **Adapter.** A new adapter mapping the application's response into the common record (`docs/ADAPTER_CONTRACT.md`). Test it with recorded payloads before it ever calls a live system.
3. **Benchmark.** Questions and reference answers approved by the document owners. Every reference must be restated from source text, and every source pinned by hash. Store it in the company's own repository or storage, **not** in this public repository.
4. **Test documents.** An authorized, ideally purpose-built test corpus. Planted injection or conflict documents must be agreed in advance.
5. **Access control and data handling.** Use test identities and a non-production tenant where possible; follow the company's data classification, retention and logging rules. Run outputs (`reports/runs/`) may contain confidential text and must stay inside the approved environment.
6. **Judge model.** A judge approved under company policy. Validate it against hand-labelled verdicts before any Ragas score counts. A small local model was not reliable here (README, "Lessons learned").

## Keeping it separate
- Company datasets, configs and adapters live in a separate, access-controlled location, never under `datasets/mindora/` and never in this public repository.
- This repository stays a portfolio framework: generic code, the Mindora case study and invented demonstration data only.
