# Ragas evaluation for Mindora

An independent, read-only evaluation harness. It asks Mindora questions through its CLI on a copy of a data folder, then scores the answers with Ragas 0.4.4 and with deterministic checks. It does not import, patch or configure Mindora. Findings and limitations: `RAGAS_MINDORA_ASSESSMENT.md`; closure and deferred work: `RAGAS_PROJECT_COMPLETION_REPORT.md`. Data comes from a frozen, hash-verified snapshot (`config/snapshot-orion-synthetic-20261214.json`; the snapshot folder is ignored). Workflow rules for Claude: `../../.claude/skills/ragas-evaluation/SKILL.md`.

## Layout
| Path | Purpose |
|---|---|
| `requirements.in` / `requirements.txt` | Top-level ask / full pinned lock (pip freeze, Python 3.12.10) |
| `config/eval.json` | Mindora exe, source data folder to copy, vault, isolation variables, local evaluator |
| `datasets/orion-synthetic-v1.0.1.json` | Current: 9 cases over the synthetic Orion vault, references from note body text, files pinned by hash, changelog inside |
| `datasets/orion-synthetic-v1.json` | Dataset 1.0.0, historical baseline, never edited |
| `adapters/mindora_cli.py` | Copies the data folder, runs `mindora query --json`, normalizes the JSON |
| `checks.py` | Abstention, required citation, forbidden claims, reference-source recall |
| `run_eval.py` | `collect`, `score`, `selftest` |
| `tests/` | Offline tests (no Mindora, Ollama or Qdrant needed) |
| `reports/runs/` | Run output (gitignored) |

## Setup (once)
```powershell
winget install --id Python.Python.3.12 -e --scope user
& "$env:LOCALAPPDATA\Programs\Python\Python312\python.exe" -m venv .venv
.\.venv\Scripts\python -m pip install -r requirements.txt
```

## Run
```powershell
.\.venv\Scripts\python -m pytest tests -q
.\.venv\Scripts\python run_eval.py collect --dataset 1.0.1   # integrity gates, then asks Mindora
.\.venv\Scripts\python run_eval.py check                     # deterministic checks (primary result)
.\.venv\Scripts\python run_eval.py selftest                  # judge self-test
.\.venv\Scripts\python run_eval.py score                     # diagnostic Ragas scores only
```
`score` without `--run` scores the newest run. `--metrics faithfulness,context_recall` limits the metrics; `--cases OR-01,OR-03` limits `collect`.
