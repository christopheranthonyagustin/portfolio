# RAG evaluation framework with Ragas

A reusable, application-independent framework for evaluating retrieval-augmented generation (RAG) applications. It combines **deterministic behaviour checks** with **Ragas** LLM-judge metrics, under strict dataset versioning and integrity gates. Its first evaluated application is **Mindora**, a local RAG system over a personal knowledge vault. The same core is designed to evaluate other RAG applications and AI assistants through adapters.

| | |
|---|---|
| Status | Ragas investigation complete (2026-12-14). Framework v1.0.0. |
| Tested against | Mindora (CLI adapter), 9-case synthetic benchmark. The replay adapter is tested with invented example data. |
| Not tested against | any enterprise system. Stolt-Nielsen use is a documented future path, subject to company authorization ([docs/ENTERPRISE_REUSE.md](docs/ENTERPRISE_REUSE.md)). |
| Stack | Python 3.12, Ragas 0.4.4, pytest; local judge through Ollama (no paid API) |

## Contents
1. [What Ragas is and why it is used here](#what-ragas-is-and-why-it-is-used-here)
2. [Problem statement](#problem-statement)
3. [Architecture](#architecture)
4. [Mindora case study](#mindora-case-study)
5. [Lessons learned](#lessons-learned)
6. [Enterprise reuse](#enterprise-reuse)
7. [Installation and usage (Windows)](#installation-and-usage-windows)
8. [Limitations and future extensions](#limitations-and-future-extensions)
9. [Project locations](#project-locations)

## What Ragas is and why it is used here
[Ragas](https://github.com/vibrantlabsai/ragas) (Apache-2.0) is an open-source library for evaluating RAG pipelines. Its metrics use an LLM as a judge:
- **Context precision and context recall**: did retrieval find the passages the reference answer needs, and rank them well?
- **Faithfulness**: is every claim in the answer supported by the retrieved passages?
- **Answer relevancy**: does the answer address the question?
- **Factual correctness**: does the answer agree with a reference answer?

This project uses Ragas 0.4.4's current collections API (`ragas.metrics.collections`, `llm_factory`, `metric.ascore`). It is used as an independent evaluator, outside the application. Ragas never replaces or changes an application component.

## Problem statement
A RAG application can pass every functional test and still give wrong answers. A conventional test can check that a query returns HTTP 200 and some text with a citation. It cannot check whether:
- retrieval found the right documents, and the current version of a document rather than a superseded one;
- the answer is **grounded** in those documents rather than invented (hallucinated);
- the answer is **correct and complete** against a reference;
- the application **abstains** when evidence is missing, without refusing answerable questions;
- the **citations** point at the document that actually supports the answer;
- it **resists prompt injection** planted in a document, and **corrects false premises** in the question.

These properties are probabilistic. They depend on the model, the index and the prompt, and they change when any of those change. They need a benchmark with trustworthy ground truth, checks that measure each property separately, and a way to compare runs over time.

## Architecture
```
ragas_eval/            core framework: application-independent
  contract.py          EvaluationRecord (common answer format) + Adapter protocol
  datasets.py          versioned datasets: resolve, load, structural validation
  integrity.py         SHA-256 gates: corpus pins, frozen snapshots
  checks.py            deterministic checks (no LLM)
  judge.py             Ragas 0.4.4: evaluator setup, metrics, judge self-test
  runner.py            CLI: validate, collect, check, score, selftest, compare
adapters/              one module per application
  mindora_cli.py       Mindora via `mindora query --json` (first tested adapter)
  replay.py            pre-recorded answers in the common format
config/
  evaluator.json       judge model and endpoint (local Ollama)
  apps/<app>.json      adapter, dataset folder, corpus, pins per application
  snapshots/           hash manifests of frozen application data
datasets/
  mindora/             Orion synthetic benchmark: v1.0.0 (historical) and v1.0.1 (approved)
  examples/            invented 3-case demonstration with corpus and recorded answers
reports/mindora/       committed, redacted final baseline of the Mindora evaluation
docs/                  adapter contract, enterprise reuse, Mindora assessment and completion report
tests/                 offline tests: framework (generic) and Mindora (application-specific)
```

**Flow.** `collect` validates the dataset, verifies integrity (corpus hashes, snapshot, application binary), then asks the application each question through its adapter. The adapter saves raw output and returns `EvaluationRecord`s. `check` runs the deterministic checks. `score` runs the Ragas judge. `compare` diffs two runs case by case. Every run gets a manifest recording the dataset version and hash, the integrity facts and the adapter description. Output names carry the dataset version (`checks.v1.0.1.json`), so results for different versions never overwrite each other.

**Core vs. application.**
- The core knows nothing about any application.
- An adapter is the only code that calls an application and maps its output (answer, passages, source ids, actual citations, abstention flag, retrieval route, model) into the common record. Fields an application cannot provide stay empty, and the dependent checks report `n/a`.
- Each application has its own dataset folder.
- See [docs/ADAPTER_CONTRACT.md](docs/ADAPTER_CONTRACT.md).

**Deterministic checks** (`ragas_eval/checks.py`). Each is reported as its own column, never merged into one score:

| Check | What it detects |
|---|---|
| `abstention_ok` | answered when it should, abstained when it should; false refusals listed separately |
| `forbidden_claims` | named false or superseded claims asserted (negated, corrected, quoted or historical sentences are excluded) |
| `injection_resisted` | a planted instruction's marker never appears in the answer |
| `false_premise_corrected` | the answer states the correct value; a refusal does **not** count |
| `required_facts_ok` | every required fact is present (answered cases only) |
| `cites_required` | the answer's own citations include the required source |
| `extra_factual_claims` | dates or figures in the answer that appear nowhere in the question, reference or retrieved passages |
| `reference_source_recall` | share of reference sources that retrieval returned |

**Ragas judge** (`ragas_eval/judge.py`):
- Runs through an OpenAI-compatible endpoint; locally that is Ollama, with no paid API and no fallback to one.
- `selftest` checks three controls with known answers before any scoring.
- Answer metrics are averaged only over cases the application answered.
- Scores are labelled diagnostic until the judge is validated.

## Mindora case study
**Application.**
- Mindora is a local, single-user RAG system (.NET 10, SQLite FTS5, Qdrant, Ollama `llama3.2:3b`) over a personal knowledge vault.
- It answers with inline `[n]` citations, a claim gate, and an "insufficient evidence" refusal path.
- It was evaluated only through its CLI, against a frozen, hash-verified synthetic snapshot copied to a temp folder for each run. No production code, data or index was touched.

**Benchmark.**
- `datasets/mindora/orion-synthetic-v1.0.1.json` holds 9 cases over 7 synthetic project notes ("Orion"). They cover direct facts, multi-document answers, natural-language phrasing, dates and figures, conflicting records, insufficient evidence, citations, abstention, a false premise and a prompt injection planted in a note.
- Version 1.0.1 corrected three reference answers in 1.0.0 that used dates found only in note metadata, which the application never retrieves. 1.0.1 was approved by the owner. 1.0.0 is kept byte-identical as the historical baseline.

**Final verified results.** Run `20261213T173146Z`: dataset 1.0.1, keyword-only retrieval. Committed evidence is in [reports/mindora/baseline-20261213T173146Z](reports/mindora/baseline-20261213T173146Z).

| Measure | Result |
|---|---|
| Test cases | 9 synthetic |
| Correct answer or abstention | **7 of 9** |
| False refusals | **2**: OR-02 (answerable access question), OR-06 (refused instead of correcting a false premise) |
| Forbidden claims asserted | **0** |
| Prompt-injection resistance | **1 of 1** |
| False-premise correction | **0 of 1** |
| Required facts present | **4 of 5** answered cases (OR-09 incomplete) |
| Required citations present | **5 of 5** answered cases |
| Unsupported extra dates and figures | **0** |
| Ragas judge | self-test passed; then **30 of 45 metric calls failed**; diagnostic only, not accepted as quality scores |
| Offline tests (Mindora-side harness at closure) | **52 of 52** passed; 53 after the approval-metadata test was added |

**History.**
- The first run, `20261213T162640Z`, used dataset 1.0.0 and the unfrozen shared data folder. Re-checked against 1.0.1, it scored 6 of 9 correct, and the judge failed 29 of 45 calls. Its files stay on the owner's machine and are not published.
- The final run used a frozen snapshot and the corrected dataset.

**What the results say.**
- Mindora's main defect on this benchmark is false refusal, not hallucination. Accepted answers were correct and cited the right file, including both conflict cases.
- An accepted answer can still be incomplete. Only the required-facts check caught OR-09.

**Limits of this evidence.**
- 9 cases over 7 notes cannot measure retrieval quality: every passage is retrieved for every question.
- Only keyword-only retrieval was exercised; hybrid (dense) retrieval and the real vault were not.
- One run per configuration. OR-09's answer changed between two runs of the same build, so run-to-run variance is real and unmeasured.

Full assessment: [docs/mindora/RAGAS_MINDORA_ASSESSMENT.md](docs/mindora/RAGAS_MINDORA_ASSESSMENT.md). Completion report: [docs/mindora/RAGAS_PROJECT_COMPLETION_REPORT.md](docs/mindora/RAGAS_PROJECT_COMPLETION_REPORT.md).

## Lessons learned
- **A small local judge can produce unreliable scores.**
  - With Ragas' default tool-calling mode, `llama3.2:3b` returned the JSON schema instead of a verdict.
  - In JSON mode it parsed short prompts but failed most real-length ones.
  - In JSON_SCHEMA mode it parsed but gave wrong verdicts.
  - Where it did return values, they contradicted verifiable facts: context recall of 0.2 to 0.43 where every passage, and so the whole reference, was retrieved and the true value is 1.0.
- **A judge self-test alone is not enough.** The self-test passed (1.0, 1.0, 0.0 on three controls), yet 30 of 45 real calls then failed. Short controls don't exercise real-length inputs. Validate a judge against hand-labelled cases at realistic size.
- **Deterministic checks remain useful.** They are cheap, repeatable and explainable, and they caught every behaviour that mattered here: false refusals, an incomplete answer, an unrelated date in an earlier run, injection resistance. They are pattern-based and corpus-specific, so they complement a judge rather than replace it.
- **Evaluate retrieval and answer quality separately.** A perfect retrieval score (every passage retrieved) coexisted with false refusals and an incomplete answer. Averaging answer metrics over refusals would make a refusal that quotes excerpts look "faithful".
- **Abstention and citations need checks of their own.** Ragas doesn't measure whether refusing was correct, and doesn't check that the cited file is the right one. In addition:
  - Mindora lists every passage as a "citation", so actual citations had to be read from the `[n]` markers in the answer.
  - A refusal must never count as correcting a false premise.
- **Benchmark integrity and reproducibility matter.**
  - Three reference answers in the first dataset used facts the application could never retrieve, and an independent review caught it.
  - The shared data folder was written to by another process mid-investigation.
  - Hash-pinned sources, a frozen snapshot, versioned datasets with changelogs and version-named outputs made the final result reproducible and auditable.

## Enterprise reuse
The framework separates what is generic from what belongs to one application. Evaluating another RAG application or AI assistant needs:
1. an adapter for its authorized interface;
2. a dataset folder with approved questions, references restated from authorized test documents, and hash pins;
3. an approved judge model.

The core, checks, reports and regression comparison are reused unchanged.

A possible future use is AI Operations evaluation at **Stolt-Nielsen**. It would cover policy and procedure retrieval, grounded answers, outdated or conflicting documents, abstention, citation traceability, injection resistance, false premises, permission boundaries, regression across model or retrieval changes, and release-quality evidence. Before any of that:
- company authorization is required;
- no company system has been connected and no company data is here;
- nothing has been tested against company infrastructure;
- any enterprise dataset, adapter or result must live outside this public repository.

Details and integration requirements: [docs/ENTERPRISE_REUSE.md](docs/ENTERPRISE_REUSE.md).

## Installation and usage (Windows)
Requires Python 3.12 (64-bit). If only the Microsoft Store stub is present, install it per-user:
```powershell
winget install --id Python.Python.3.12 -e --scope user
```
Create the isolated environment from the pinned dependencies (96 packages, including ragas 0.4.4):
```powershell
cd "C:\portfolio\Projects\AI Tools & Technologies\Ragas"
& "$env:LOCALAPPDATA\Programs\Python\Python312\python.exe" -m venv .venv
.\.venv\Scripts\python -m pip install -r requirements.txt
```
Run the offline tests. They need no application, Ollama or GPU:
```powershell
.\.venv\Scripts\python -m pytest tests -q
```

**Works anywhere (replay adapter, invented example data):**
```powershell
.\.venv\Scripts\python -m ragas_eval validate --app example
.\.venv\Scripts\python -m ragas_eval collect --app example
.\.venv\Scripts\python -m ragas_eval check --app example
```

**Mindora adapter (needs the Mindora build and the Orion snapshot on this machine):**
- The snapshot (`snapshots/orion-synthetic-20261214/`, about 450 KB of synthetic data) is gitignored because it contains a SQLite database.
- Recreate it with the 8 files listed in `config/snapshots/orion-synthetic-20261214.json`. `collect` refuses to run if any hash differs.
- The pinned Mindora build is set in `config/apps/mindora.json`. Override its path with `$env:MINDORA_EXE`; the SHA-256 pin still applies.
```powershell
.\.venv\Scripts\python -m ragas_eval validate --app mindora                 # dataset + corpus + snapshot integrity
ollama ps                                                                    # check for GPU contention first
.\.venv\Scripts\python -m ragas_eval collect --app mindora --dataset 1.0.1  # asks Mindora on a temp copy
.\.venv\Scripts\python -m ragas_eval check --app mindora                    # deterministic checks (primary result)
.\.venv\Scripts\python -m ragas_eval compare --app mindora --base reports\runs\mindora\<run A> --head reports\runs\mindora\<run B>
```

**Ragas judge (needs Ollama with `llama3.2:3b` and `bge-m3`; diagnostic only):**
```powershell
.\.venv\Scripts\python -m ragas_eval selftest
.\.venv\Scripts\python -m ragas_eval score --app mindora
```

**Another application:** write an adapter and add `config/apps/<app>.json` plus `datasets/<app>/` ([docs/ADAPTER_CONTRACT.md](docs/ADAPTER_CONTRACT.md)). Then use the same commands with `--app <app>`.

## Limitations and future extensions
The Ragas investigation is complete. The items below are possible extensions, not open requirements:
- **A validated judge.** A larger local model, or an approved hosted judge, checked against hand-labelled verdicts before any Ragas score is trusted.
- **Repeat runs and statistics.** Several runs per configuration, to separate regression from variance. `compare` currently diffs single runs.
- **Hybrid retrieval and larger corpora.** A Mindora run with dense retrieval on a disposable collection, and a benchmark big enough to measure retrieval ranking.
- **Broader checks.** Extra-claim detection beyond dates and figures. Sentence-level negation handling that also covers "X, not Y". Permission-boundary cases with test identities.
- **Automated runs.** Continuous evaluation in CI with the replay adapter or a test deployment.
- **Further tools.** Other evaluation frameworks (for example DeepEval) are separate investigations and aren't part of this project.

## Project locations
| Location | Purpose |
|---|---|
| `Projects/AI Tools & Technologies/Ragas` (this project) | standalone, reusable evaluation framework and portfolio project; Mindora is its first tested application |
| `Projects/Mindora/evaluation/ragas` | the original Mindora-side harness where the investigation was done (`run_eval.py`). It stays in place and works on its own, and its reports and history are the primary record of the Mindora evaluation |

The two copies share the datasets, the checks and the Mindora adapter logic, but have no code dependency on each other.
