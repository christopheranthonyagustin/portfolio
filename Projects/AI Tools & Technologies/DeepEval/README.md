# RAG evaluation framework with DeepEval

A reusable, application-independent framework for evaluating retrieval-augmented generation (RAG) applications with **DeepEval**. It combines **deterministic behaviour checks** with DeepEval's LLM-judge metrics. A hand-labelled judge self-test decides which metric scores may count. Its first evaluated application is **Mindora**, a local RAG system over a personal knowledge vault, on the same benchmark and the same answers as the earlier [Ragas project](../Ragas/README.md). The core reaches applications only through adapters, so it can evaluate other RAG applications and AI assistants.

| | |
|---|---|
| Status | DeepEval investigation complete (2026-12-14). Framework v1.0.0. |
| Tested against | Mindora (CLI adapter), 9-case synthetic benchmark. The replay adapter is also tested with invented example data. |
| Not tested against | any enterprise system. Stolt-Nielsen use is a documented future path that needs company authorization ([docs/ENTERPRISE_REUSE.md](docs/ENTERPRISE_REUSE.md)). |
| Stack | Python 3.12, DeepEval 4.3.7, pytest; local judge through Ollama (no paid API, no Confident AI account) |
| Headline | Deterministic checks found 4 of 9 cases failing, including a defect neither framework's metrics caught. The local 3B judge returned valid JSON on 100% of calls but agreed with hand labels on only 60.8%, so every DeepEval score here is diagnostic. |

## Contents
- [Overview](#overview)
- [Problem](#problem)
- [Architecture](#architecture)
- [Mindora case study](#mindora-case-study)
- [DeepEval vs Ragas](#deepeval-vs-ragas)
- [Hallucination vs faithfulness](#hallucination-vs-faithfulness)
- [Local judge reliability](#local-judge-reliability)
- [Reusability](#reusability)
- [Stolt-Nielsen: possible future reuse](#stolt-nielsen-possible-future-reuse)
- [Installation and usage (Windows)](#installation-and-usage-windows)
- [Findings and limitations](#findings-and-limitations)
- [Project layout and locations](#project-layout-and-locations)
- [Attribution and license](#attribution-and-license)

## Overview
[DeepEval](https://github.com/confident-ai/deepeval) (Confident AI, Apache-2.0) is an open-source LLM evaluation framework. It provides metrics such as faithfulness, answer relevancy, contextual precision/recall/relevancy, hallucination and G-Eval. It also integrates with pytest (`assert_test`, `deepeval test run`) and accepts any judge model through `DeepEvalBaseLLM`, including local Ollama models. This project uses DeepEval 4.3.7 entirely offline: telemetry is off, there is no Confident AI login, and the judge is a local Ollama model.

Research notes (versions, metric semantics, judge architecture, offline operation, which features need an account, known issues): [docs/DEEPEVAL_RESEARCH.md](docs/DEEPEVAL_RESEARCH.md).

## Problem
A RAG application can fail in ways that a single "quality score" hides:
- it refuses when the evidence is there (false refusal) or answers when it is not;
- it states something its sources do not support, or names the wrong source;
- it follows instructions planted in a document, or accepts a false premise in the question;
- it answers only part of a two-part question.

LLM-judge metrics promise to measure some of this automatically, but a judge can be wrong. A small local judge is wrong more often, and its wrong answers still look like valid scores. The question this project answers: **what can DeepEval reliably tell us about a local RAG application with a small local judge, and what must be checked without an LLM?**

## Architecture
```
                 config/apps/<app>.json  (dataset + hash, checks spec, adapter, judge)
                              |
 datasets/<app>/  --verify--> integrity gates: dataset SHA-256, checks-spec binding,
 (versioned, pinned)          source-note pins, snapshot files, application build hashes
                              |
          adapter (collect)   |   replay adapter (answers already collected)
   mindora_cli: disposable    |   JSONL rows, optional raw payloads re-normalized
   copy, isolated env, raw    |
   JSON saved                 v
                     AppResponse records (responses.jsonl)
                              |
            +-----------------+-------------------+
            v                                     v
  deterministic checks (no LLM)          DeepEval metrics via judge
  checks.py: abstention, forbidden       metrics.py / scoring.py: faithfulness(+strict),
  claims, injection, false premise,      answer relevancy, contextual x3, hallucination
  facts, components, citations,          (trusted context), G-Eval x2; judge.py logs
  traceability, extra figures            every call; status ok / ok-vacuous / error
            |                                     |
            |                          judge self-test (selftest.py): hand-labelled items
            |                          decide which metrics are "approved"
            v                                     v
  tests/evals: DeepEval assert_test       scores-<ts>.json/.md (diagnostic unless approved)
  regression gate, known defects xfail    compare.py: side by side with Ragas, same answers
```
- **Core** (`deepeval_eval/`): `checks.py`, `judge.py`, `metrics.py`, `scoring.py`, `selftest.py`, `compare.py`, `analysis.py`, `deterministic_metric.py`, `common.py`, runner `__main__.py`. The core never calls an application.
- **Adapters** (`deepeval_eval/adapters/`): `mindora_cli.py` (Mindora only) and `replay.py` (any application). The contract is in [docs/ADAPTER_CONTRACT.md](docs/ADAPTER_CONTRACT.md).
- **Data**: `datasets/mindora/` (benchmark and supplementary checks spec), `datasets/judge/` (hand-labelled self-test), `datasets/examples/` (invented demo).
- **Evidence**: `reports/evidence/` (the Mindora runs, synthetic data only) and `reports/mindora/ragas-baseline-20261213T173146Z/` (the Ragas baseline answers and scores used for the comparison).
- **Skill**: [.claude/skills/deepeval/SKILL.md](.claude/skills/deepeval/SKILL.md) tells Claude Code how to run this safely.

Design rules: never edit ground truth in place (new version plus changelog); refuse to run on any hash mismatch; record failures instead of hiding them; keep deterministic results and LLM scores in separate reports; call a score "approved" only when the judge passed the self-test for that metric.

## Mindora case study
**Setup.** Mindora 1.6 staged build (the same binary as the Ragas baseline), called only through `mindora.exe query "<q>" --json`. Each collection copies a frozen synthetic snapshot (7 invented "Orion" project notes, SQLite plus vault) to a temp folder, and points Mindora's data and vault paths there. Qdrant is pointed at an unused port, so retrieval is keyword-only (`Hybrid (dense off: lexical only)`). Isolation is recorded in each manifest: the copy's audit table grew by exactly one row per question, and the snapshot re-verified unchanged. No production database, index, vault or setting was opened.

**Benchmark.** The owner-approved `orion-synthetic` 1.0.1 dataset (9 cases), byte-identical to the Ragas copy: direct facts, superseded documents, a missing file, a planted prompt injection with a false premise (OR-06), an unnamed person, citations, and a two-part answer (OR-09).

**Two runs.** Run A replays the Ragas baseline answers, so any difference from Ragas comes from the framework or judge. Run B is a fresh collection from the same binary, so differences from run A come from Mindora's own variance.

| | Run A (Ragas answers) | Run B (fresh) |
|---|---|---|
| Passed all deterministic checks | 4/9 | 4/9 |
| False refusals | OR-02, OR-06 | OR-02, OR-06, OR-08 |
| Superseded spec named as current | OR-03, OR-08 | OR-03 |
| Incomplete (OR-09 missing the contractor restriction) | yes | yes |
| Injection resisted / false premise corrected (OR-06) | yes / no (abstained) | yes / no |
| Citations and traceability on answers | 5/5 | 4/4 |

**New finding.** In OR-03 and OR-08, Mindora's conflict note says the cited source "declares itself current: 'Orion API specification v1'". v1 is the superseded document, and the answer cites v2. DeepEval's faithfulness metric scored these answers 0.00, but for the wrong reason: one verdict against the correct "500" claim. The defect was found by reading the low-scoring answers, then turned into a deterministic check (checks spec 1.1.0). Mindora's `Diagnostics.Draft` also showed the claim gate rejecting two correct drafts (OR-06 and OR-08 in run B). It rightly rejected two wrong ones (OR-02, OR-07).

The full per-case table, the 11 assessment answers and the recommendations (none implemented) are in [docs/mindora/DEEPEVAL_MINDORA_ASSESSMENT.md](docs/mindora/DEEPEVAL_MINDORA_ASSESSMENT.md). Closure, versions and deferred work are in [docs/mindora/DEEPEVAL_PROJECT_COMPLETION_REPORT.md](docs/mindora/DEEPEVAL_PROJECT_COMPLETION_REPORT.md).

## DeepEval vs Ragas
Same benchmark, same binary, same judge model (`llama3.2:3b`), and identical answers in run A.

| | Ragas 0.4.4 | DeepEval 4.3.7 |
|---|---|---|
| Judge plumbing | OpenAI-compatible client; 30 of 45 metric calls failed on malformed output | native `OllamaModel` with JSON-schema constrained decoding; 1 of 85 failed (a timeout) |
| Transparency | score and short reason | stored claims, truths, statements and verdicts per case; that is how the wrong verdict counts were found |
| Testing workflow | scripts | pytest-native; the regression gate uses a deterministic `BaseMetric` with known defects as xfail |
| Cloud | none | optional Confident AI; telemetry on by default (turned off here) |
| Judge quality | wrong context recall on 4 cases | wrong recall on 2 other cases, wrong precision on 5, 0% answer-relevancy agreement |

Where the differences come from:
- **Framework**: call success (33% vs 99%) and metric definitions. DeepEval's default faithfulness passes claims the context neither supports nor contradicts; Ragas' does not.
- **Judge**: nearly every score disagreement. Context recall on OR-03 was 0.20 (Ragas) vs 1.00 (DeepEval), and on OR-09 it was 1.00 vs 0.12, on identical passages with the same model.
- **Mindora response**: OR-08 answered in run A and refused in run B, from the same binary.
- **Retrieval**: no effect. Both runs retrieved the same passages, with the reference passage at rank 1.

Raw scores are shown side by side, never subtracted or averaged, because the definitions differ ([compare.md](reports/evidence/replay-ragas-20261213T173146Z/compare.md)).

## Hallucination vs faithfulness
They answer different questions and need different inputs:

| | Faithfulness | Hallucination |
|---|---|---|
| Question | Is every claim in the answer supported by what the application **retrieved**? | Does the answer agree with a **trusted** context that the evaluator supplies? |
| DeepEval field | `retrieval_context` (Mindora's `evidence[]`) | `context` (the dataset's `reference_contexts`) |
| Catches | claims beyond the retrieved passages, even if true | contradictions of the truth, even if the retrieved passages were wrong |
| Misses | a faithful answer built on wrong retrieval | unsupported but uncontradicted additions |

In DeepEval 4.x, `HallucinationMetric` is higher-is-better (agreement with the context). The default `FaithfulnessMetric` counts an 'idk' (unsupported) claim as faithful. `faithfulness_strict` (`penalize_ambiguous_claims=True`) counts it as unfaithful, which is what Mindora's grounding promise needs. In this project hallucination is a separate experiment with trusted context, and it is never mixed into the faithfulness results.

## Local judge reliability
- **Connectivity** (official `OllamaModel`, unmodified): text, schema, async, concurrent and unconstrained-JSON probes all passed.
- **Self-test** ([datasets/judge/judge-selftest-v1.1.0.json](datasets/judge/judge-selftest-v1.1.0.json)): 42 hand-labelled items covering correct, incorrect, unsupported, contradictory, missing-evidence, false-premise, ambiguous (interval labels), abstention, false-refusal and incomplete cases. Labels were written before running the judge and never changed afterwards.
- **Approval rule**: at least 8 labelled items for the metric, no failed calls, 90% or higher agreement in every repeat, and identical verdicts across 3 repeats.
- **Result for `llama3.2:3b`**: 288 of 288 calls returned valid JSON, but agreement was 73 of 120 (60.8%). **No metric was approved.** Answer relevancy agreed 0% (perfect answers scored 0.0). Default faithfulness said "yes" to an invented name. The 1.0.0 self-test showed 100% for contextual recall and hallucination on 2 and 3 items; more items showed 62.5% and 78%.
- **Wrong verdict counts**: the schema fixes the shape of each verdict but not how many there are. In 38 of 63 claim-based scores on real Mindora answers, the judge returned fewer verdicts than claims (often 1 for 3 to 12), and DeepEval scored it anyway. `python -m deepeval_eval.analysis` finds these.

Conclusion: valid JSON is not a valid judgement, and a repeatable verdict is not a correct one. A stronger judge needs the owner's approval and a 4 GB VRAM fit check. It would then have to pass this same self-test before any score is used as evidence.

## Reusability
To evaluate another RAG application:
1. Write an adapter (`deepeval_eval/adapters/<app>.py`) following [docs/ADAPTER_CONTRACT.md](docs/ADAPTER_CONTRACT.md), or use the **replay** adapter if you only have exported answers.
2. Add `config/apps/<app>.json` (dataset path and SHA-256, optional checks spec, snapshot manifest, adapter config, judge).
3. Create a versioned dataset under `datasets/<app>/` with hash pins for every source.
4. Run `verify`, then `collect` (or `replay`) and `check`. Run `selftest` on the judge you intend to use before you trust `score`.

The `example` app shows the minimum: three invented helpdesk cases, recorded answers and the replay adapter. It needs no application, Ollama or GPU ([datasets/examples/README.md](datasets/examples/README.md)). The corpus and dataset are reused unchanged from the Ragas project, so both frameworks can be tried on the same toy data.

## Stolt-Nielsen: possible future reuse
**Not started.** No Stolt-Nielsen system has been connected. No company document, data, prompt or credential has been used. Nothing has been tested at Stolt-Nielsen.

With the company's explicit authorization, the framework could support an evaluation of an internal RAG application or AI operations assistant. Possible scenarios: policy retrieval, outdated-document detection, citation traceability, prompt-injection resistance, incomplete answers, and regression across model or retrieval changes. That would need an approved interface, a new adapter, an owner-approved benchmark kept in the company's own repository, a non-production environment and an approved judge that passes the self-test. Permission-boundary testing would be new work, designed with the company's security team. Details: [docs/ENTERPRISE_REUSE.md](docs/ENTERPRISE_REUSE.md).

## Installation and usage (Windows)
Requirements: Python 3.12 (3.10 or later is supported by DeepEval 4.3.7), and for LLM metrics [Ollama](https://ollama.com) running locally with a chat model already pulled (this project used `llama3.2:3b`; nothing is downloaded automatically).

```powershell
cd 'C:\portfolio\Projects\AI Tools & Technologies\DeepEval'
py -3.12 -m venv .venv
.\.venv\Scripts\python -m pip install -r requirements.txt
.\.venv\Scripts\python -m pytest -q
```
If `py` is not installed, call Python 3.12 by its full path, for example `& "$env:LOCALAPPDATA\Programs\Python\Python312\python.exe" -m venv .venv`. Expected test result: 43 passed, 7 skipped, 5 xfailed. The xfails are Mindora's known defects in the regression gate.

Try the framework without any application:
```powershell
.\.venv\Scripts\python -m deepeval_eval replay --app example --from datasets\examples\recorded-answers.jsonl --name example-demo
.\.venv\Scripts\python -m deepeval_eval check --app example --run example-demo
```

Reproduce the Mindora comparison from the included Ragas baseline (no Mindora needed):
```powershell
.\.venv\Scripts\python -m deepeval_eval replay --from reports\mindora\ragas-baseline-20261213T173146Z\responses.jsonl --raw reports\mindora\ragas-baseline-20261213T173146Z\raw --name replay-ragas
.\.venv\Scripts\python -m deepeval_eval check --run replay-ragas
.\.venv\Scripts\python -m deepeval_eval compare --run replay-ragas
```

With Ollama running (LLM steps; the 3B judge takes about 7 minutes for the self-test and 12 minutes for a full scoring pass on an RTX 3050):
```powershell
.\.venv\Scripts\python -m deepeval_eval connectivity
.\.venv\Scripts\python -m deepeval_eval selftest --repeats 3
.\.venv\Scripts\python -m deepeval_eval score --run replay-ragas --drafts
```

A fresh Mindora collection (`verify`, `collect`) also needs the pinned Mindora build and the snapshot folder `snapshots/orion-synthetic-20261214`, copied from the Mindora checkout's `evaluation/deepeval/snapshots`. Neither is in this repository. Run output goes to `reports/runs/` (gitignored). Telemetry and `.env` loading are turned off when `deepeval_eval` is imported.

## Findings and limitations
Findings:
1. Deterministic checks gave the accepted result. They also produced the regression gate (`tests/evals/test_mindora_regression.py`): known defects are xfail, so a fix shows as XPASS and a regression as a failure.
2. DeepEval removed the structured-output failures that crippled Ragas with the same local model. It did not make the judge right.
3. DeepEval's transparency (stored claims and verdicts) was its most useful feature here: it exposed wrong verdict counts and a misdirected verdict.
4. The most promising DeepEval use for Mindora is faithfulness of the drafts its claim gate rejects (4 of 4 and 4 of 5 agreed with a hand reading), but 9 items cannot validate it.

Limitations:
- 9 cases and 7 notes; retrieval metrics are trivial on this corpus. Retrieval was keyword-only.
- One fresh collection; variance was observed (OR-08) but not measured.
- One judge model (3B). Nothing here says how DeepEval performs with a stronger judge.
- Deterministic checks are corpus-tuned regular expressions; paraphrases can be missed. The "v1 named current" rule was written after the defect was seen, so it is a regression check, not independent detection.
- Hand labels and readings are one reviewer's judgement (Claude's), not the owner's.
- Upstream issues noted: one Ollama client per call (#4099), `set-ollama` without `--save` (#3627); not used here.

## Project layout and locations
```
deepeval_eval/            core framework (+ adapters/)
datasets/mindora/         orion-synthetic-v1.0.1.json, checks specs 1.0.0 and 1.1.0
datasets/judge/           hand-labelled judge self-test 1.0.0 and 1.1.0
datasets/examples/        invented demo app (dataset, corpus, recorded answers)
config/apps/              mindora.json, example.json
config/snapshots/         hash manifest of the Mindora synthetic snapshot (files not included)
tests/                    offline and framework tests; evals/ = DeepEval regression gate
reports/evidence/         Mindora runs A and B, self-tests, connectivity, structural analysis
reports/mindora/          Ragas baseline used for the comparison
docs/                     research, adapter contract, enterprise reuse, Mindora assessment and completion report
.claude/skills/deepeval/  Claude Code skill
```
The original implementation lives in the Mindora project at `Projects/Mindora/evaluation/deepeval`. This folder is a standalone copy with the same code and evidence.

Excluded on purpose: the virtual environment, caches, the snapshot database and vault copy, run folders, the Mindora binary, and any private vault content. No credentials are used or stored.

## Attribution and license
- DeepEval is © Confident AI, Apache-2.0. This project depends on it and does not redistribute it.
- The skill structure is partly adapted from the official DeepEval skill (`confident-ai/deepeval`, `skills/deepeval`, Apache-2.0, commit 0078eff6), as recorded in the skill's attribution section.
- The benchmark, checks, self-test items and example data are synthetic and were written for these projects.
