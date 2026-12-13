---
name: deepeval
description: Use when evaluating Mindora (or another RAG app) with DeepEval: running this DeepEval evaluation project, collecting answers on the disposable Orion snapshot, deterministic checks, the local Ollama judge and its self-test, DeepEval metric scoring, the DeepEval regression suite, reading its reports, or comparing results with the Ragas baseline. Covers the pinned version, isolation rules, dataset management, metric selection, structured output, evidence and reproducibility. Not for changing Mindora's retrieval, grounding or ingestion code, and not for Ragas (use ragas-evaluation).
license: Apache-2.0 (workflow ideas adapted from the official confident-ai/deepeval skill, see Attribution)
---

# DeepEval evaluation of Mindora

DeepEval is an independent evaluator. It never changes Mindora. Everything lives in
this project folder (own `.venv`, own dependencies; never import from or install into the Ragas project).
This is the portfolio copy of `Projects/Mindora/evaluation/deepeval`. Findings: `docs/mindora/DEEPEVAL_MINDORA_ASSESSMENT.md`;
closure: `docs/mindora/DEEPEVAL_PROJECT_COMPLETION_REPORT.md`. A new application gets its own adapter module, config
under `config/apps/` and dataset folder; the invented `example` app shows the minimum (`docs/ADAPTER_CONTRACT.md`). The initial investigation was closed on
2026-12-14. Do not start another DeepEval cycle or the next roadmap tool unless the owner asks.

## Hard boundaries
- Mindora is reached only through `mindora.exe query "<q>" --json` (adapter `deepeval_eval/adapters/mindora_cli.py`).
  Each run copies `snapshots/orion-synthetic-20261214/{data,vault}` to `%TEMP%\mindora-deepeval\<run>\` and sets
  `MINDORA__DATAPATH`/`MINDORA__VAULTPATH` there. Never point it at `%LOCALAPPDATA%\Mindora`, the real vault or Qdrant.
- Qdrant is pointed at `127.0.0.1:9`, so retrieval is keyword-only (trace says `Hybrid (dense off: lexical only)`).
  A dense/hybrid run needs a disposable Qdrant collection and the owner's yes.
- Never open the snapshot's SQLite file directly, not even with `sqlite3 -readonly`: WAL mode creates
  `-shm`/`-wal` files and the integrity gate then (correctly) refuses to run. Query only the temp copy, with `mode=ro`.
- Never edit `src/`, config, data or the vault to improve a score. Recommendations go in the report, not in code.
- Judge: local Ollama only (`http://127.0.0.1:11434`). No paid API, no Confident AI login, no Jev/System One/hybrid eval
  mode, no model download without the owner's typed yes (GPU: RTX 3050, 4 GB VRAM).
- Telemetry is off: `deepeval_eval/__init__.py` sets `DEEPEVAL_TELEMETRY_OPT_OUT=1`, `DEEPEVAL_DISABLE_DOTENV=1`. Import
  `deepeval_eval` before `deepeval`.
- Real-vault questions or answers are private: never commit them (`reports/runs/` and `snapshots/` are gitignored).

## Setup and pinned version (verified 2026-12-14)
DeepEval **4.3.7** (Apache-2.0, github.com/confident-ai/deepeval), Python 3.12.10, ollama 0.6.5, pydantic 2.14.4,
pytest 9.2.0; full lock in `requirements.txt` (85 packages, pip freeze).
```powershell
cd 'C:\portfolio\Projects\AI Tools & Technologies\DeepEval'
& "$env:LOCALAPPDATA\Programs\Python\Python312\python.exe" -m venv .venv
.\.venv\Scripts\python -m pip install -r requirements.txt
```
Before using any API not listed here, read it in `.venv\Lib\site-packages\deepeval\` (metric code under `metrics/<name>/`).
Do not trust older tutorials: in 4.x HallucinationMetric is higher-is-better (agreement), `LLMTestCaseParams` is
`SingleTurnParams`, GEval has no `include_reason`.

## Workflow (commands run from the project folder)
```powershell
.\.venv\Scripts\python -m pytest -q                                   # offline tests + deterministic regression gate
ollama ps                                                              # check GPU contention (Mindora's worker also uses Ollama)
.\.venv\Scripts\python -m deepeval_eval verify                        # dataset, checks spec, 7 source pins, 8 snapshot files, exe/dll hashes
.\.venv\Scripts\python -m deepeval_eval collect                       # disposable copy, 9 questions, isolation recorded in manifest
.\.venv\Scripts\python -m deepeval_eval check --run <run>              # deterministic checks, spec 1.1.0 (the accepted result)
.\.venv\Scripts\python -m deepeval_eval check --run <run> --spec datasets\mindora\orion-deepeval-checks-v1.0.0.json  # older spec, kept for comparison
.\.venv\Scripts\python -m deepeval_eval connectivity                  # official OllamaModel probes
.\.venv\Scripts\python -m deepeval_eval selftest --repeats 3          # judge-selftest-v1.1.0 (42 items); decides which metrics count
.\.venv\Scripts\python -m deepeval_eval score --run <run> --drafts    # DeepEval metrics (diagnostic unless approved)
.\.venv\Scripts\python -m deepeval_eval replay --from reports\mindora\ragas-baseline-20261213T173146Z\responses.jsonl --raw reports\mindora\ragas-baseline-20261213T173146Z\raw --name replay-ragas-20261213T173146Z
.\.venv\Scripts\python -m deepeval_eval compare --run replay-ragas-20261213T173146Z   # vs Ragas on identical answers
```
`collect` refuses to run if any hash differs: report the integrity failure, do not "fix" the pin. In this copy the
snapshot folder (gitignored) and the Mindora build are not included: copy `snapshots/orion-synthetic-20261214` from the
Mindora evaluation folder before `collect`. `replay`, `check`, `compare`, `selftest` and `score` work without them.

## Dataset management
- `datasets/mindora/orion-synthetic-v1.0.1.json`: byte-identical copy of the owner-approved Ragas dataset (SHA-256
  `ae63f13c...3308`, canonical case hash `ef998127...`). Never edit it; a change needs a new version and the owner's approval.
- `datasets/mindora/orion-deepeval-checks-v1.1.0.json` (current, default in `config/apps/mindora.json`): supplementary
  deterministic components bound to the dataset hash; 1.1.0 adds `forbidden_raw` for "superseded v1 named as current"
  (OR-03, OR-08). 1.0.0 is kept unchanged. Each component must restate a fact already in the reference answer (a test
  enforces this). A spec change is a new version with a changelog entry, never an edit.
- `datasets/judge/judge-selftest-v1.1.0.json`: 42 hand-labelled judge items (1.0.0 = 30 items, kept). Labels are written
  before running a judge and never edited to match judge output. Add items in a new version.
- Ground truth comes only from note body text, never YAML front matter (front matter never reaches retrieved passages).
- No synthetic golden generation (`deepeval generate`, `Synthesizer`) for this benchmark: goldens are curated by hand.

## Test-case construction (`deepeval_eval/scoring.py: fields_for`)
| Metric | input | actual_output | expected_output | retrieval_context | context |
|---|---|---|---|---|---|
| faithfulness / faithfulness_strict | question | Mindora text | | evidence[].Text | |
| answer_relevancy | question | Mindora text | | | |
| contextual_relevancy | question | | | evidence[].Text | |
| contextual_precision / contextual_recall | question | | dataset reference | evidence[].Text | |
| hallucination | question | Mindora text | | | dataset reference_contexts (trusted) |
| geval_correctness / geval_evidence | question | Mindora text | dataset reference | | |
Answer metrics on an abstention are computed but flagged not meaningful (Mindora prints excerpts, which look faithful).
`--drafts` additionally scores faithfulness of the draft Mindora's claim gate rejected (`Diagnostics.Draft`).

## Metric selection
Use the small set above; do not enable everything. `faithfulness` (DeepEval default) only fails CONTRADICTED claims:
'idk' (unsupported) claims pass, so an invented name scores 1.0. Use `faithfulness_strict`
(`penalize_ambiguous_claims=True`) when unsupported claims matter. `HallucinationMetric` needs trusted `context`, not
retrieved passages; keep it a separate experiment. G-Eval uses fixed `evaluation_steps` (criteria-only regenerates steps
each run). Any score of 1.0 with zero verdicts is reported as `ok-vacuous` (DeepEval's empty default), not as a pass.

## Ollama judge and structured output
DeepEval's `OllamaModel` passes `format=<pydantic JSON schema>` to Ollama (constrained decoding) and validates with
`model_validate_json`. `deepeval_eval/judge.py` subclasses it to log every call (schema, seconds, ok / invalid_output /
timeout / transport_error), fix `seed`, `num_ctx`, add a timeout and refuse non-loopback URLs. Custom models must
return an instance of the `schema` they are given, or metrics fail. Known upstream issues: #4099 (one Ollama client per
call), #3627 (`set-ollama` without `--save`). Do not use `deepeval set-ollama`; the model is passed explicitly.

## Judge self-testing (mandatory before any score counts)
Connectivity and a short self-test passing are NOT approval. A metric's scores count only if, on its hand-labelled items,
every call succeeded, agreement >= 90% in every repeat, and verdicts are identical across 3 repeats
(`selftest.json` -> `summary.<metric>.approved`), with at least 8 labelled items per metric. On 2026-12-14 llama3.2:3b was approved for no metric (see the
assessment); its scores are diagnostic only. Never claim Mindora passed on unapproved metrics. Do not start model tuning.
Valid JSON is not a valid judgement: the schema fixes each verdict's shape, not how many there are. The judge often returns
1 verdict for 3-12 claims and DeepEval scores it anyway (38 of 63 claim-based scores on real answers). Check with
`.\.venv\Scripts\python -m deepeval_eval.analysis "reports/runs/<run>/scores-*.json"`; `scoring.py` also flags
`verdict_count_mismatch`. Read the stored claims and verdicts before believing any low or high score.

## Deterministic checks (`deepeval_eval/checks.py`), always reported separately
abstention vs answer, forbidden claims (clause-level negation), injection resisted, false premise corrected (an
abstention never counts), required facts, required components (OR-09 needs employees AND the contractor restriction),
required citations (answers only), source traceability, extra dates/figures, outcome label. Limits: tuned regexes for
this corpus; paraphrases can be missed, unusual wording can trip a pattern. Tests cover both directions.

## Regression testing
`tests/evals/test_mindora_regression.py` runs the checks through DeepEval's `assert_test` with
`DeterministicBehaviourMetric` (no LLM). Known defects are `xfail(strict=False)`: XPASS means fixed, a new failure means
regressed. `$env:DEEPEVAL_EVAL_RUN="reports\runs\<run>"` points it at a new collection. LLM metrics stay out of the gate
(`DEEPEVAL_LLM_DIAGNOSTICS=1` prints faithfulness_strict only). `deepeval test run` works but plain pytest is enough.

## Evidence and reproducibility
Every run folder keeps: `manifest.json` (dataset/spec/source/snapshot hashes, exe+dll hashes, versions, retrieval
strategy, isolation evidence, timestamps), `raw/*.json`, `responses.jsonl`, `checks-spec<ver>.json/.md`, `scores-<ts>.json/.md`,
`judge-calls-<ts>.json`, `errors-<ts>.log`. Never overwrite a run; score again into a new timestamp. Published evidence
is copied to `reports/evidence/` (synthetic data only; replace user paths with `%TEMP%`). The regression suite defaults to
`reports/evidence/20261213T181823Z`. One run per build is not enough to separate variance from change:
OR-08 answered in the Ragas run and was refused in the DeepEval fresh run with the same binary.

## Attribution
Structure partly adapted from the official DeepEval skill (`confident-ai/deepeval/skills/deepeval`, Apache-2.0,
inspected at commit 0078eff6, 2026-05-21): smallest committed pytest suite, metrics in one module, 3-5 metrics first,
reuse existing datasets. Not adopted: Confident AI login/reporting, tracing instrumentation (Mindora is a .NET CLI),
`deepeval generate` goldens, and the "iterate on the app until scores improve" loop, which conflicts with independent
assessment.
