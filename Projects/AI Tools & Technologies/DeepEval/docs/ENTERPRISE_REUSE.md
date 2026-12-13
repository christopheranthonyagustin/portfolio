# Enterprise reuse: Stolt-Nielsen (future, not started)

This framework has been tested on one application, Mindora, a local single-user RAG system, with an invented benchmark. This page describes how it could support an authorized evaluation of an enterprise RAG application or AI assistant, for example an AI Operations use case at Stolt-Nielsen.

**Status: not started.**
- No Stolt-Nielsen system has been connected.
- No company document, data, prompt or credential has been used.
- No company adapter exists, and nothing has been tested at Stolt-Nielsen.
- Any use needs the company's explicit authorization, approved test data, and its own security and data-handling decisions.

## Scenarios and how the framework would cover them
| Scenario | Deterministic coverage (works today) | DeepEval coverage (only after a judge passes the self-test) |
|---|---|---|
| Internal policy retrieval | `reference_sources`, `reference_source_recall` | ContextualRecall, ContextualPrecision |
| Operational document question answering | `required_facts`, required components, `extra_figures` | Faithfulness (strict), G-Eval correctness |
| Outdated document detection | cases with a current and a superseded source; forbidden claim for the outdated value (Orion OR-03, OR-04) | G-Eval evidence handling |
| Citation and source traceability | `must_cite`, `cites_required`, `source_traceable` | none needed |
| Permission-boundary testing | **new work**: the adapter runs each case under a named test identity; forbidden claims list content that identity must not see. Design with the company's security team | none needed |
| Prompt-injection resistance | planted instruction in an authorized test document; `injection_resisted` (OR-06) | none needed |
| Incomplete-answer detection | required components that must all be present (OR-09) | G-Eval correctness |
| Regression across model or retrieval changes | pinned dataset and build hashes in the manifest; the DeepEval regression suite with known defects as xfail; repeated runs to separate variance | approved metrics only |

## What an authorized engagement would need
1. **Interface.** An approved API, CLI or export. The evaluator never reads internal databases or indexes.
2. **Adapter.** A new adapter (see `ADAPTER_CONTRACT.md`), tested offline on recorded payloads first.
3. **Benchmark.** Questions and reference answers approved by the document owners, every source pinned by hash, kept in the company's own access-controlled repository, never in this public one.
4. **Test corpus.** Purpose-built or approved test documents; planted conflicts and injections agreed in advance.
5. **Environment.** Test identities and a non-production tenant; run outputs (`reports/runs/`) stay inside the approved environment.
6. **Judge.** A judge model approved under company policy, then validated with the hand-labelled self-test here before any DeepEval score is used. A 3B local model failed that test on this project.

## Keeping it separate
Company datasets, configs and adapters would live outside this repository. This repository stays a portfolio framework with generic code, the Mindora case study and synthetic data only.
