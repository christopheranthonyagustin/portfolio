# DeepEval evaluation for Mindora

An independent, read-only evaluation harness built on DeepEval 4.3.7. It asks Mindora the approved Orion benchmark questions through its CLI on a disposable copy of a frozen synthetic snapshot, runs deterministic checks, tests the local Ollama judge against hand labels, and scores the answers with a small set of DeepEval metrics. It does not import, patch or configure Mindora, and it shares nothing with the Ragas harness except a byte-identical copy of the approved dataset.

- Findings: `DEEPEVAL_MINDORA_ASSESSMENT.md`
- Closure, versions and deferred work: `DEEPEVAL_PROJECT_COMPLETION_REPORT.md`
- Workflow rules for Claude Code: `../../.claude/skills/deepeval/SKILL.md`
- Standalone portfolio version: `C:\portfolio\Projects\AI Tools & Technologies\DeepEval`

## Layout
| Path | Purpose |
|---|---|
| `requirements.in` / `requirements.txt` | Top-level pins / full lock (pip freeze, Python 3.12.10) |
| `config/apps/mindora.json` | Adapter, pinned exe/dll hashes, isolation variables, judge settings, Ragas baseline paths |
| `config/snapshots/orion-synthetic-20261214.json` | SHA-256 of the 8 snapshot files (the snapshot folder itself is gitignored) |
| `datasets/mindora/orion-synthetic-v1.0.1.json` | Approved dataset, byte-identical to the Ragas copy (never edited) |
| `datasets/mindora/orion-deepeval-checks-v1.1.0.json` | Supplementary deterministic components, bound to the dataset hash (1.0.0 kept for reproduction) |
| `datasets/judge/judge-selftest-v1.1.0.json` | 42 hand-labelled judge self-test items (1.0.0, 30 items, kept) |
| `deepeval_eval/adapters/` | `mindora_cli` (live, disposable copy) and `replay` (re-use answers already collected) |
| `deepeval_eval/checks.py` | Deterministic checks |
| `deepeval_eval/judge.py` | DeepEval `OllamaModel`, instrumented |
| `deepeval_eval/metrics.py`, `scoring.py` | Metric selection, test-case fields, per-call scoring |
| `deepeval_eval/selftest.py` | Connectivity probes and the hand-labelled self-test |
| `deepeval_eval/compare.py` | Side-by-side comparison with the Ragas baseline |
| `deepeval_eval/deterministic_metric.py` | The checks as a DeepEval `BaseMetric` for `assert_test` |
| `tests/test_offline.py`, `tests/evals/` | Offline tests and the DeepEval regression suite |
| `reports/evidence/` | Published evidence of the final runs (synthetic data only) |
| `reports/runs/` | Working run output (gitignored) |

## Setup (once)
```powershell
& "$env:LOCALAPPDATA\Programs\Python\Python312\python.exe" -m venv .venv
.\.venv\Scripts\python -m pip install -r requirements.txt
```
The snapshot folder `snapshots/orion-synthetic-20261214/` is a copy of the Ragas harness's snapshot; `verify` checks all 8 files against the manifest.

## Run
```powershell
.\.venv\Scripts\python -m pytest -q
.\.venv\Scripts\python -m deepeval_eval verify
.\.venv\Scripts\python -m deepeval_eval collect
.\.venv\Scripts\python -m deepeval_eval check --run <run_id>
.\.venv\Scripts\python -m deepeval_eval selftest --repeats 3
.\.venv\Scripts\python -m deepeval_eval score --run <run_id> --drafts
.\.venv\Scripts\python -m deepeval_eval compare --run replay-ragas-20261213T173146Z
```
