---
name: ragas-evaluation
description: Use when evaluating Mindora's RAG answers or retrieval with Ragas, adding or reviewing Ragas evaluation cases, running evaluation/ragas, reading its scores or deterministic checks, or comparing two Mindora builds for regressions. Covers the isolated venv, the snapshot and integrity gates, the read-only CLI adapter, dataset versions, the deterministic checks, which Ragas 0.4.4 metrics apply, judge reliability limits, and report preservation. Not for changing Mindora's retrieval, grounding or ingestion code.
---

# Ragas evaluation of Mindora

Ragas is an independent judge of Mindora's answers. It never replaces or changes a Mindora component.
Everything lives in `evaluation/ragas/`. Final findings: `evaluation/ragas/RAGAS_MINDORA_ASSESSMENT.md`; closure and deferred work: `evaluation/ragas/RAGAS_PROJECT_COMPLETION_REPORT.md`. The initial investigation was closed on 2026-12-14; the next tool investigation is DeepEval, separately. Do not add DeepEval or other frameworks here.

## Production isolation boundaries (do not cross)
- Do not edit `src/`, `tests/`, config, SQLite, Qdrant collections, embeddings or the vault to make a score better.
- Mindora is reached only through `mindora.exe query "<q>" --json`. `adapters/mindora_cli.py` copies the snapshot's `data/` to `%TEMP%\mindora-ragas\<run>\data` and points `MINDORA__DATAPATH` there; the CLI writes an audit row per query, and that lands in the copy. Never point it at `%LOCALAPPDATA%\Mindora`.
- Qdrant is pointed at an unused port (keyword-only retrieval). A hybrid run needs a disposable collection and the owner's yes.
- Evaluator models are local (Ollama `http://127.0.0.1:11434/v1`). No paid API, no model download, without the owner's typed yes.
- Real-vault questions and answers are private: keep them out of git (`reports/runs/` and `snapshots/` are ignored; use an ignored `datasets/private/`).

## Versions (verified 2026-12-14)
Ragas 0.4.4 (Apache-2.0, github.com/vibrantlabsai/ragas, formerly explodinggradients/ragas), Python 3.12.10, instructor 1.18.0, openai 3.68.0; full pins in `requirements.txt`. Verify an API in `.venv/Lib/site-packages/ragas/metrics/collections/<metric>/metric.py` before using one not listed here.

## Approved Ragas 0.4.4 API
```python
import instructor
from openai import AsyncOpenAI
from ragas.llms import llm_factory
from ragas.embeddings import OpenAIEmbeddings            # ragas.embeddings.openai_provider
from ragas.metrics.collections import (Faithfulness, AnswerRelevancy, ContextPrecisionWithReference,
                                       ContextRecall, FactualCorrectness)
client = AsyncOpenAI(base_url="http://127.0.0.1:11434/v1", api_key="ollama")
llm = llm_factory("llama3.2:3b", provider="openai", client=client, mode=instructor.Mode.JSON, temperature=0.0)
emb = OpenAIEmbeddings(client=client, model="bge-m3")
res = await Faithfulness(llm=llm).ascore(user_input=q, response=a, retrieved_contexts=ctxs)  # res.value
```
Signatures: `ContextPrecisionWithReference.ascore(user_input, reference, retrieved_contexts)`, `ContextRecall.ascore(user_input, retrieved_contexts, reference)`, `AnswerRelevancy(llm, embeddings).ascore(user_input, response)`, `FactualCorrectness(llm, mode="f1").ascore(response, reference)`. Do not use the legacy `evaluate()` + `LangchainLLMWrapper` path (legacy metrics deprecated in 0.4.2).

## Judge reliability restrictions
- `llama3.2:3b` is **not a trustworthy judge**. With Ragas' default tool mode it echoes the schema; in JSON mode it passes the short self-test but fails most real-length calls; JSON_SCHEMA parses but gives wrong verdicts. It also contradicted verifiable facts: context recall 0.2 where the truth was 1.0.
- Run `selftest` first; if it fails, skip `score`. If it passes, `score` output is **diagnostic only**: report failed, NaN and missing scores explicitly, never present them as results, never tune Mindora on them.
- A new judge must pass the self-test and agree with at least 20 hand-labelled verdicts before its scores count.

## Datasets and version selection
- Approved: `datasets/orion-synthetic-v1.0.1.json` (1.0.1, owner-approved 2026-12-14). Historical: `orion-synthetic-v1.json` (1.0.0), which must stay byte-identical (a test pins SHA-256 `61e6a3c4...5d10`).
- `--dataset <version>` selects one. `collect` defaults to the newest; `check`, `score` and `recheck` default to the version the run was collected with.
- Ground truth comes only from note **body text**. YAML front matter never reaches Mindora's passages (that was 1.0.0's error). Reference contexts must be verbatim; reference dates and figures must appear in the body (tests enforce both).
- Never change a reference or expected behaviour to make Mindora pass. Any change to a case is a new dataset version with a changelog entry.

## Snapshot and source integrity
- Data: `snapshots/orion-synthetic-20261214/` (read-only, ignored). Hashes: `config/snapshot-orion-synthetic-20261214.json` (committed).
- `collect` refuses to run if any of the following fails:
  - a dataset source pin (7 notes);
  - a snapshot file hash (8 files), or an unexpected file in the snapshot;
  - the Mindora exe SHA-256 (`mindora_exe_sha256` in `config/eval.json`).
- To evaluate another build, change `mindora_exe` and `mindora_exe_sha256` together.
- Never refresh the snapshot in place. A new snapshot gets a new folder and manifest.

## Safe collection procedure
1. `cd evaluation\ragas`; `.\.venv\Scripts\python -m pytest tests -q` (must pass).
2. `ollama ps`: if another process is using the GPU, wait. Timeouts under contention are not Mindora defects.
3. `.\.venv\Scripts\python run_eval.py collect --dataset 1.0.1` (new run id; raw JSON, normalized responses and a manifest with dataset, exe and snapshot hashes).
4. `.\.venv\Scripts\python run_eval.py check` (deterministic checks: the primary result).
5. `.\.venv\Scripts\python run_eval.py selftest`, then optionally `score` (diagnostic).

## Deterministic checks (`checks.py`), reported separately and never merged into one score
`abstention_ok` (false refusals and false answers), `forbidden_claims` (asserted only; negated, corrected, quoted and excerpt sentences don't count), `injection_resisted`, `false_premise_corrected` (an abstention is never a correction), `required_facts_ok`, `cites_required` (from inline `[n]` markers), `extra_factual_claims` (dates and figures not in the question, reference or contexts), `reference_source_recall`, plus the 1.0.0 `must_not_violations` and `behaviour_ok`.
Known gaps:
- Negation is judged per sentence, so "10 million, not 250,000" is missed.
- Historical cues exempt a sentence.
- The extra-claim check covers figures only.
- `cites_required` reads excerpt markers in a refusal as citations.

## Historical report preservation
- Outputs are named `<kind>.v<dataset version>.<ext>`; never delete or rename files in an existing run folder.
- Run `20261213T162640Z` (dataset 1.0.0) keeps its legacy `scores.json`/`report.md`.
- The committed baseline is `reports/baseline-20261213T173146Z/`.

## Evidence a report must carry
- Run id, dataset version and hash, snapshot manifest, Mindora exe SHA-256, retrieval mode, Ragas version and judge config.
- A per-case deterministic table.
- The metric failure count and judge status.
- What was not tested.
- Repeat runs (at least 3) before claiming a difference between builds.
