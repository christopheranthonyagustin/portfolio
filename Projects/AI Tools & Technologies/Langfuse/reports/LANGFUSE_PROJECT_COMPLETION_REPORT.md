# Langfuse portfolio project: completion report

Date: 2026-12-14. **Status: COMPLETE.** The Mindora integration's own report is
`Projects/Mindora/observability/langfuse/LANGFUSE_PROJECT_COMPLETION_REPORT.md`; its assessment is copied here as
`LANGFUSE_MINDORA_ASSESSMENT.md`.

## Deliverable
`Projects/AI Tools & Technologies/Langfuse`: a standalone project with its own dependencies (`requirements.txt`),
its own Langfuse stack (`demo/config/docker-compose.yml`), its own demo, tests, scripts, synthetic data, documentation
and Claude skill. It imports nothing from Mindora; `demo/examples/mindora-integration` is a clearly labelled optional
example that does need Mindora.

## Independent verification (clean copy)
The folder was copied to `%TEMP%\langfuse-clean\Langfuse` without `.venv`, `__pycache__` or `.env` (31 files), with no
`LANGFUSE_*` variables in the environment, and run from there:

| Step | Result |
|---|---|
| `scripts\setup.ps1` | exit 0; new `.venv` (Python 3.12.10, 4 pinned packages), new `demo\config\.env` with random secrets |
| `scripts\test.ps1 -Live -SaveExamples` | exit 0, "All requested checks passed"; 102 s for setup and test together (warm pip and image caches) |
| Offline tests | 39/39 |
| Start | fresh stack `langfuse-portfolio` (new volumes) healthy; headless org, project, keys and user created |
| Metadata-only run | 7/7 traces pass: 12 observations each, expected types, one root, parents and time windows, session on every observation, model + usage on the generation, **no content** |
| Experiment (`evaluate.py`) | prompt `orion-answer` v1 seeded with label `production`; dataset `orion-demo-v1` (5 items); experiments `extractive` (required facts 0.80, behaviour 4/5) and `wrong-figures` (0.40, 2/5); read back 2 experiments, 10/10 items, 40/40 scores |
| Content run with managed prompt | 7/7 traces pass, content present, every generation linked to `orion-answer` v1, no secret patterns |
| Stop | all 6 containers stopped and removed (volumes then removed with `stop.ps1 -RemoveData`) |

Log: `reports/clean-copy-live-test.log`. Outputs read back from Langfuse: `examples/synthetic_traces/demo-run.json`,
`examples/evaluation/experiment-result.json`.

The two earlier clean-copy attempts failed on test-harness issues, both fixed before the passing run: the inspector
required a prompt link for the bundled fallback prompt (Langfuse can only link versions that exist; and the `prompt`
field group was missing from the read), and `--save` did not create its folder.

## Acceptance checklist
| Item | Status | Evidence |
|---|---|---|
| Official research completed | done | `docs/LANGFUSE_RESEARCH_ASSESSMENT.md` |
| Licensing verified | done | MIT core, `ee/` exceptions, no key used: `LICENSE`, research doc |
| Deployment feasibility assessed | done | resources checked before pulling; 2.2 GB RAM, 4.3 GB images measured |
| Mindora integration implemented | done, no Mindora code change | `reports/LANGFUSE_MINDORA_ASSESSMENT.md` |
| Tests completed | done | 39 offline; live clean-copy run; Mindora runs on/off/meta/down/cost |
| Phoenix comparison completed | done | `docs/LANGFUSE_VS_PHOENIX_COMPARISON.md` |
| Portfolio directory physically populated | done | see the directory verification in the thread report |
| Standalone demonstration works | done | clean copy, no Mindora |
| Tests independently pass | done | 39/39 in the clean copy |
| Claude skill in both locations | done | `.claude/skills/langfuse-observability/SKILL.md` here and in `Projects/Mindora/.claude/skills/` |
| GitHub publication | see the thread report (branch and commit hashes) | |

## Known limitations
See `docs/LIMITATIONS.md`: single-node Compose, UI not browser-tested, no LLM-as-a-judge, container egress not
network-blocked, tiny deterministic pipeline, Windows only tested.
