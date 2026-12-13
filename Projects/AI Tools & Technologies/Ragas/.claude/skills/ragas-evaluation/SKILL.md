---
name: ragas-evaluation
description: Use when working in the standalone Ragas evaluation project (AI Tools & Technologies/Ragas) - running or extending the framework, writing an adapter for a RAG application, adding or versioning a benchmark dataset, reading deterministic checks or Ragas scores, or comparing two runs for regressions. Covers the core/adapter/dataset separation, integrity gates, the deterministic checks, Ragas 0.4.4 judge limits and data-handling boundaries (Mindora, examples, future enterprise use).
---

# Ragas evaluation framework

## Layout
- `ragas_eval/` is the core, which is application-independent: contract, datasets, integrity, checks, judge and runner. It never imports or calls an application.
- `adapters/` holds one module per application. `mindora_cli` is the first tested adapter. `replay` reads recorded answers.
- `config/apps/<app>.json` names an application's adapter, dataset folder, corpus and pins. `config/evaluator.json` configures the judge.
- `datasets/<app>/` holds versioned benchmarks, one folder per application. `datasets/examples/` holds invented demonstration data only.
- `reports/runs/` is gitignored. Curated, redacted baselines go under `reports/<app>/`.

## Rules
- **Never edit a released dataset version.** A change is a new version, with a changelog entry and a justification. Reference answers come only from source text the application can actually retrieve; never fabricate ground truth.
- **Integrity first.** `collect` stops if a corpus hash, snapshot file or pinned binary differs. Don't weaken a gate to make a run pass; re-pin only with the owner's approval.
- **Deterministic checks are the primary result.** Ragas scores are diagnostic until the judge has been validated against hand labels. A passing self-test is necessary but not sufficient. `llama3.2:3b` failed 30 of 45 calls and gave wrong context recall.
- **Evaluate answer metrics only on answered cases.** Report false refusals separately. A refusal never counts as a false-premise correction.
- Don't tune an application on judge scores.
- **No paid API and no model download** without the owner's typed yes.
- **Data boundaries.** This repository is public. Only synthetic or invented data goes here. Private or enterprise datasets, configs, adapters and run outputs live in a separate, access-controlled location. Stolt-Nielsen work needs company authorization first: no connection to company systems, no company data, and no claims of having tested it (`docs/ENTERPRISE_REUSE.md`).
- **Mindora isolation.** Reach Mindora only through `mindora.exe query --json`, against a temp copy of the snapshot, with Qdrant on an unused port. Never use `%LOCALAPPDATA%\Mindora` or the real vault.

## Commands
```powershell
.\.venv\Scripts\python -m pytest tests -q
.\.venv\Scripts\python -m ragas_eval validate --app mindora
.\.venv\Scripts\python -m ragas_eval collect --app mindora --dataset 1.0.1
.\.venv\Scripts\python -m ragas_eval check --app mindora
.\.venv\Scripts\python -m ragas_eval selftest
.\.venv\Scripts\python -m ragas_eval score --app mindora
.\.venv\Scripts\python -m ragas_eval compare --app mindora --base <run dir> --head <run dir>
```

## New application
Follow `docs/ADAPTER_CONTRACT.md`:
1. Write the adapter.
2. Register it in `adapters/__init__.py`.
3. Add `config/apps/<app>.json` and `datasets/<app>/`.
4. Add a `normalize` test with a recorded payload.
