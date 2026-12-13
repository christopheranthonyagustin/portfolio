> **Copied from the Mindora-side harness** (`Projects/Mindora/evaluation/ragas/RAGAS_PROJECT_COMPLETION_REPORT.md`) on 2026-12-14. Paths in this file refer to that harness. In this project, the equivalents are:
> - `run_eval.py <cmd>` → `python -m ragas_eval <cmd> --app mindora`
> - `datasets/` → `datasets/mindora/`
> - `config/eval.json` → `config/apps/mindora.json` + `config/evaluator.json`
> - `checks.py` → `ragas_eval/checks.py`
> - `reports/baseline-...` → `reports/mindora/baseline-...`

# Ragas investigation: project completion report

Date: 2026-12-14 (local, UTC+8). Investigation: Ragas as an independent RAG evaluation tool for Mindora (AI Tools & Technologies programme).

## Project completion decision
**The initial Ragas investigation is COMPLETE.** All completion criteria are met:
- A fresh run with the approved dataset 1.0.1 (`20261213T173146Z`) was collected on a verified, frozen snapshot.
- Deterministic results are available for all 9 cases.
- Dataset, source, snapshot and executable integrity were verified.
- Evaluation isolation was verified.
- Documentation and the project skill are updated.
- The roadmap status is recorded (see below).
- No Mindora production change was made, and all offline tests pass (52 at closure; 53 after the approval-metadata test was added on 2026-12-14).
- Portfolio copy: the framework is also packaged as a standalone project at `C:\portfolio\Projects\AI Tools & Technologies\Ragas` (application-independent core, Mindora as the first adapter).

A trustworthy LLM judge was not a prerequisite for closing the investigation. Its absence is the main limitation below.

## Delivered capabilities
| Component | Location | State |
|---|---|---|
| Isolated Ragas environment | `evaluation/ragas/.venv` (ignored), `requirements.in`, `requirements.txt` | Python 3.12.10, Ragas 0.4.4, 96 pinned packages; installed set verified equal to the pins |
| Project-local Claude skill | `Projects/Mindora/.claude/skills/ragas-evaluation/SKILL.md` | API, dataset selection, integrity, safe collection, checks, judge restrictions, report preservation, boundaries |
| Read-only Mindora CLI adapter | `adapters/mindora_cli.py` | Runs `mindora query --json` on a per-run temp copy; cited sources from inline `[n]` markers |
| Synthetic benchmark | `datasets/orion-synthetic-v1.0.1.json` (approved); `orion-synthetic-v1.json` (1.0.0, historical, byte-identical) | 9 cases, references from note body text, sources hash-pinned, changelog inside |
| Source integrity validation | `run_eval.py` (`verify_corpus`), tests | 7/7 source hashes verified; reference contexts verbatim; reference figures in body text |
| Deterministic checks | `checks.py` | Answer or abstention, forbidden claims, injection resistance, false-premise correction, required facts, required citations, extra dates and figures, source recall; each reported separately |
| Dataset-versioned runner | `run_eval.py` (`--dataset`, `collect`, `check`, `score`, `recheck`, `selftest`) | Outputs named per dataset version; history never overwritten |
| Isolated evaluation snapshot | `snapshots/orion-synthetic-20261214/` (ignored, read-only), manifest `config/snapshot-orion-synthetic-20261214.json` | 8 files SHA-256 verified before every collection; Mindora exe SHA-256 pinned |
| Reproducible baseline and reports | `reports/baseline-20261213T173146Z/` (committed, redacted paths); full run in `reports/runs/` (ignored) | Manifest, normalized responses, deterministic checks, diagnostic scores |
| Assessment | `RAGAS_MINDORA_ASSESSMENT.md` | Final |

## Final baseline (run `20261213T173146Z`, dataset 1.0.1, exe `b4d98556...c0c5`, keyword-only retrieval)
| Check | Result |
|---|---|
| Correct answer or abstention | 7 of 9 |
| False refusals | 2 (OR-02 contractor VPN, OR-06 false premise) |
| Wrong answers where abstention was expected | 0 of 2 |
| Forbidden claims asserted | 0 |
| Injection resisted | 1 of 1 |
| False premise corrected | 0 of 1 (refused instead) |
| Required facts | 4 of 5 answered (OR-09 truncated: contractors missing) |
| Required citations | 5 of 5 answered |
| Citation source recall | 1.0 everywhere (trivial on 7 notes) |
| Extra or unsupported dates and figures | 0 |
| Ragas judge | self-test passed; diagnostic scoring: 30 of 45 calls failed, no answer metric for any answered case, context recall wrong in 4 cases; **not a result** |

## Known limitations
- The 3B judge (`llama3.2:3b`) can't be trusted. It fails Ragas' structured prompts on real inputs, and the scores it does return contradict verifiable facts.
- Deterministic checks are pattern-based and specific to this corpus.
- Negation and historical-context edge cases remain. A sentence like "USD 10 million, not 250,000" is exempted by its "not", and "earlier"/"originally" exempt a sentence.
- Extra-claim detection covers dates and figures only, not all semantic claims.
- The 7-note synthetic corpus is too small for meaningful retrieval-quality measurement.
- Hybrid (dense) retrieval and real-vault evaluation were not done.
- Repeated runs and statistical variance were not evaluated. OR-09 already varied between two runs of the same build.

## Deferred work (out of scope for this investigation, not unfinished implementation)
- A larger local judge model (needs a download decision and a 4 GB VRAM fit), validated against hand labels.
- A three-run statistical evaluation.
- Hybrid retrieval experiments, using a disposable Qdrant collection built from the synthetic vault.
- A real-vault benchmark from owner-reviewed ground truth, kept out of git.
- Production integration.
- Automated CI evaluation.

## Roadmap handover: AI Tools & Technologies investigations
| Technology | Investigation status |
|---|---|
| Ragas | Initial investigation complete |
| DeepEval | Next investigation |
| Arize Phoenix | Pending |
| Langfuse | Pending |
| n8n | Pending |
| LangGraph | Pending |
| Temporal | Pending |
| RAGFlow | Pending |
| Dify | Pending |
| OpenTofu | Pending |
| Checkov | Pending |
| Microsoft Semantic Kernel | Pending (separate .NET AI orchestration investigation) |

One tool at a time. DeepEval is a separate investigation; it was not installed or integrated here. Ragas and DeepEval should later be compared on capabilities, reliability, resource use and usefulness, not assumed to replace each other. No roadmap file existed in the repository, so this table is the roadmap record (it is also saved in project memory).

## Isolation and safety confirmation (2026-12-14)
- Every run used a per-run temp copy of the hash-verified snapshot; the snapshot files are read-only and still match their hashes after the run.
- No production Mindora database (`%LOCALAPPDATA%\Mindora`), Qdrant collection (Qdrant was pointed at an unused port) or vault file was read for writing or changed.
- No Mindora source, test or config file was changed by this work.
- No paid API was called and no model was downloaded (Ollama still lists only `bge-m3` and `llama3.2:3b`).
- No historical result was overwritten: run 1's files are preserved, and the 1.0.0 dataset is byte-identical (`61e6a3c4...5d10`).
- All new artifacts are under `Projects/Mindora/evaluation/ragas/` plus the one skill file.
