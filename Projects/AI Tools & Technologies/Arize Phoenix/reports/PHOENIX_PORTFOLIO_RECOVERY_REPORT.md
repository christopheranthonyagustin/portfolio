# Arize Phoenix portfolio recovery report

Date: 2026-12-14 (times below are local, UTC+8). Scope: Part A of the portfolio recovery request. The Phoenix investigation itself, its findings and the Mindora instrumentation were not changed.

## 1. Why the folder was empty
What the evidence shows:

| Evidence | Observation |
|---|---|
| `C:\portfolio\Projects\AI Tools & Technologies\Arize Phoenix` before recovery | existed, 0 files, last written 10:07:06 |
| `git worktree list` in `C:\portfolio` | `C:\portfolio` is on branch `mindora/recovery-1.1` (`bd809546`); a separate worktree `D:\dev\phoenix-wt` is on `claude/project-thread-ub4gb2` (`f5ee75e5`) |
| `D:\dev\phoenix-wt\Projects\AI Tools & Technologies\Arize Phoenix` | 33 files, written 11:06 to 11:15, clean against `f5ee75e5` |
| Commit `f5ee75e5` (11:15:27, pushed to `origin/claude/project-thread-ub4gb2`) | contains the same 33 portfolio files, plus the Mindora Phoenix files |
| `C:\portfolio` working tree | `Projects/AI Tools & Technologies/` is untracked on `mindora/recovery-1.1`; the Ragas and DeepEval portfolio folders are present there as untracked copies, the Phoenix one was not |
| Mindora Phoenix files in `C:\portfolio` (`observability/phoenix`, `.claude/skills/phoenix-observability`) | present and byte-identical (line endings aside) to `f5ee75e5` |
| Commit `bd809546` on `C:\portfolio` (11:15:42) | records the Phoenix completion in `PROJECT_STATE.md` only |

Conclusion: the portfolio copy was written and committed only in the separate worktree `D:\dev\phoenix-wt`, and was never written into the `C:\portfolio` checkout. The Mindora runtime files were written to `C:\portfolio`, so the gap was in the portfolio copy alone. The completion report gave the repository-relative path `Projects/AI Tools & Technologies/Arize Phoenix`, which is true on the pushed branch but not in the `C:\portfolio` folder. The evidence does not show what created the empty folder at 10:07, before any portfolio file was written; that is left unexplained.

Nothing was lost: the branch, the commit and the worktree copy all still hold the files.

## 2. Recovery source
- Primary: git commit `f5ee75e5d9dfb3c948d626cccdc41f8fa9f65f78` (`git archive` of `Projects/AI Tools & Technologies/Arize Phoenix`, 33 files), which matches `origin/claude/project-thread-ub4gb2`.
- Cross-checked: the worktree copy in `D:\dev\phoenix-wt` (clean) and the Mindora implementation in `C:\portfolio\Projects\Mindora\observability\phoenix` (identical to the commit; the portfolio's assessment and completion report are the same documents).
- Added from the original implementation: `requirements-phoenix.lock.txt` is Mindora's `observability/phoenix/requirements.lock.txt` (149 pinned packages, arize-phoenix 23.0.0).
- Not copied, on purpose: `observability/phoenix/data/` (Phoenix database and logs), `runs/*/raw/`, `.venv`. They hold run data, not portfolio material, and were gitignored in the original.

## 3. Files recovered, moved and added
Recovered unchanged in content (some moved to the target layout):

| Original path (in `f5ee75e5`) | Recovered path |
|---|---|
| `README.md`, `.gitignore`, `.claude/skills/phoenix-observability/SKILL.md` | same (updated, see below) |
| `demo/traced_rag/*.py` (5), `demo/run_demo.py` | `demo/src/traced_rag/`, `demo/src/run_demo.py` |
| `demo/tests/test_tracing.py`, `demo/tests/conftest.py` | `tests/` (conftest now points at `demo/src`) |
| `demo/requirements.txt`, `demo/pytest.ini` | `requirements.txt`, `pytest.ini` (project root) |
| `examples/mindora-integration/*`, `examples/evaluation/*`, `examples/traces/*` | `demo/examples/...` (optional Mindora material) |
| `examples/phoenix-config/phoenix-env.ps1`, `start-phoenix.ps1`, `stop-phoenix.ps1` | `scripts/phoenix-env.ps1`, `scripts/start.ps1`, `scripts/stop.ps1` |
| `docs/FINAL_ASSESSMENT.md` | `reports/PHOENIX_MINDORA_ASSESSMENT.md` (a portfolio-copy note added at the top) |
| `docs/COMPLETION_REPORT.md` | `reports/PHOENIX_PROJECT_COMPLETION_REPORT.md` (same note) |
| `docs/PHOENIX_RESEARCH.md` | `docs/PHOENIX_ASSESSMENT.md` |
| `docs/ARCHITECTURE.md`, `ENTERPRISE_REUSE.md`, `LICENSE_AND_ATTRIBUTION.md`, `MINDORA_CASE_STUDY.md` | same |

Changed or added during the recovery:
- `scripts/setup.ps1` (creates `.venv`, and `.phoenix-venv` with `-WithServer`) and `scripts/test.ps1` (offline tests; `-Live` adds start, trace, read-back and stop). `start.ps1` now uses `.phoenix-venv`, refuses a port already in use, and waits up to 120 s.
- `demo/src/inspect_traces.py`: reads a project's spans back through Phoenix's REST API and checks them. Standard library only.
- `docs/INSTALLATION.md`, `docs/CONFIGURATION.md`, `docs/SECURITY.md`, `docs/LIMITATIONS.md`, `LICENSE`: written from the original assessment, completion report and this verification.
- `README.md` and `demo/README.md`: paths, layout and installation updated for the new layout; Mindora material marked optional.
- `.gitignore`: adds `.phoenix-venv/`.
- Skill: troubleshooting section added to both copies; the portfolio copy's "In this portfolio project" section rewritten for the new layout. The Mindora copy is otherwise unchanged.
- `scripts/phoenix-env.ps1`: header comment only.

No Phoenix findings, version numbers, test results or license statements were changed.

## 4. Missing or unavailable artifacts
- None of the committed portfolio files were missing.
- No separate demo README existed for `demo/examples/`; its contents are described in `demo/README.md` instead of adding a file.
- The original project had no LICENSE file and no license choice for the author's own code. `LICENSE` now states that no open-source license has been granted yet and lists the third-party licenses. Choosing one is the owner's decision.
- The Mindora trace-run and analysis scripts (`demo/examples/evaluation/`) need a Mindora build and its Phoenix project; they were not re-run.

## 5. Standalone verification
All runs used a copy of the folder outside the portfolio repository (`%TEMP%\...\scratchpad`), fresh virtual environments, Python 3.12.10, and no Mindora code. Phoenix 23.0.0 was installed from `requirements-phoenix.lock.txt`. Mindora's own Phoenix was not running (ports 6006 and 4317 were free before every run).

| Check | Result |
|---|---|
| Copy has no Mindora import and no `C:\portfolio` path in code or scripts | confirmed (only comments mention Mindora) |
| `scripts\setup.ps1 -WithServer` | exit 0 on a fresh copy (42 files); `.venv` 35 MB, `.phoenix-venv` 661 MB; about 4 minutes with a warm pip cache |
| `scripts\test.ps1` offline tests | 25 passed (three separate runs) |
| Phoenix start (`start.ps1`) | `/healthz` 200; `/arize_phoenix_version` = `23.0.0` |
| Listening sockets | 127.0.0.1:6006 and 127.0.0.1:4317 only; all other connections of the server process were 127.0.0.1 to 127.0.0.1 |
| Synthetic trace generation (`run_demo.py --trace`) | 5 answers, plus 2 wrong-figure answers refused with `figure-mismatch` |
| Trace inspection over REST (`inspect_traces.py`) | `scripts\test.ps1 -Live` on the fresh copy: project `traced-rag-demo-verify-20261214T114942`, 7 traces, 56 spans, one `rag.query` root per trace, no orphan spans, all 7 stages present with their OpenInference kinds (CHAIN, RETRIEVER, RERANKER, LLM, GUARDRAIL), end not before start, 2 ClaimGate rejections; exit 0 in 260 s including setup |
| Metadata-only default | no `input.value` / `output.value` on any span of a default run |
| Content capture (`--capture-content`, separate project) | 7 traces x 8 spans; question text present in `input.value` |
| Phoenix stop (`stop.ps1`) | process tree stopped; no listener on 6006 or 4317 afterwards (only closed TIME_WAIT sockets) |

## 6. Directory verification
See section 8 for the file listing taken after the recovery.

## 7. Remaining limitations
- The Mindora integration examples are reference copies and need the Mindora repository.
- The original reports keep their original paths (noted at the top of each).
- Scripts are PowerShell and were verified on Windows only.
- All limitations of the original investigation still apply: [../docs/LIMITATIONS.md](../docs/LIMITATIONS.md).

## 8. Directory listing
Taken with `Get-ChildItem -LiteralPath <path> -Recurse -File` after the recovery: **43 files** (no `.venv`, `.phoenix-venv` or `data` in the portfolio folder).

- `.claude/skills/phoenix-observability/SKILL.md`
- `.gitignore`
- `demo/examples/evaluation/analyze.py`
- `demo/examples/evaluation/compare_builds.py`
- `demo/examples/evaluation/trace_tree.py`
- `demo/examples/evaluation/trace-orion.js`
- `demo/examples/mindora-integration/config.example.json`
- `demo/examples/mindora-integration/MindoraTelemetry.cs`
- `demo/examples/mindora-integration/Tracing.cs`
- `demo/examples/traces/analysis.md`
- `demo/examples/traces/trace-examples.txt`
- `demo/README.md`
- `demo/src/inspect_traces.py`
- `demo/src/run_demo.py`
- `demo/src/traced_rag/__init__.py`
- `demo/src/traced_rag/evaluation.py`
- `demo/src/traced_rag/pipeline.py`
- `demo/src/traced_rag/redaction.py`
- `demo/src/traced_rag/tracing.py`
- `docs/ARCHITECTURE.md`
- `docs/CONFIGURATION.md`
- `docs/ENTERPRISE_REUSE.md`
- `docs/INSTALLATION.md`
- `docs/LICENSE_AND_ATTRIBUTION.md`
- `docs/LIMITATIONS.md`
- `docs/MINDORA_CASE_STUDY.md`
- `docs/PHOENIX_ASSESSMENT.md`
- `docs/SECURITY.md`
- `LICENSE`
- `pytest.ini`
- `README.md`
- `reports/PHOENIX_MINDORA_ASSESSMENT.md`
- `reports/PHOENIX_PORTFOLIO_RECOVERY_REPORT.md`
- `reports/PHOENIX_PROJECT_COMPLETION_REPORT.md`
- `requirements.txt`
- `requirements-phoenix.lock.txt`
- `scripts/phoenix-env.ps1`
- `scripts/setup.ps1`
- `scripts/start.ps1`
- `scripts/stop.ps1`
- `scripts/test.ps1`
- `tests/conftest.py`
- `tests/test_tracing.py`
