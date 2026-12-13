# DeepEval investigation: completion report

> Portfolio copy of `Projects/Mindora/evaluation/deepeval/DEEPEVAL_PROJECT_COMPLETION_REPORT.md`, unchanged. Paths are relative to that folder.

Date: 2026-12-14 (local time UTC+8; run ids are UTC). Author: Claude, on the owner's Windows machine. Findings in detail: `DEEPEVAL_MINDORA_ASSESSMENT.md`. Research: `DEEPEVAL_RESEARCH.md`.

## 1. Final status
**COMPLETE.** All parts of the task are done: the Mindora evaluation, judge reliability, the Ragas comparison, the project skill, the assessment, this report, the portfolio copy, offline tests, and a verified push. No Mindora production code, data, index, vault, settings or configuration was changed. The Ragas implementation was not changed. No model was downloaded, and no paid or cloud service was used. Arize Phoenix and any further DeepEval cycle were not started.

## 2. DeepEval version
DeepEval **4.3.7** (PyPI release 2026-12-01, Apache-2.0, `requires_python >=3.10,<4.0`). It was chosen because it was the current stable release, and because its `OllamaModel`, the 4.x metric APIs and the official skill were verified against the installed code. Older releases have different metric semantics (for example the hallucination direction) and lack the schema-constrained Ollama path. The full rationale is in `DEEPEVAL_RESEARCH.md` section 1.

## 3. Python version
Python 3.12.10 (per-user install at `%LOCALAPPDATA%\Programs\Python\Python312`). The venv is at `evaluation/deepeval/.venv`, separate from the Ragas venv; no dependency is shared.

## 4. Dependency pins
- `requirements.in`: `deepeval==4.3.7`, `ollama==0.6.5`.
- `requirements.txt`: full `pip freeze` lock of 85 packages, including pydantic 2.14.4, pytest 9.2.0, pytest-asyncio 1.5.0, tenacity 9.2.1, openai 3.68.0 (a DeepEval dependency, never called) and posthog 7.91.4 (telemetry, opted out).

## 5. Official skill evaluation
The official skill `confident-ai/deepeval/skills/deepeval` (commit 0078eff6, 2026-05-21) was read with its reference files. It cannot be installed as is:
- It assumes a Confident AI login, tracing instrumentation of a Python app, and synthetic goldens.
- Its core loop ("iterate on the app until the scores improve") conflicts with independent assessment.

Adopted: the smallest committed pytest suite, metrics defined in one module, 3 to 5 metrics first, and reuse of existing datasets. Details: `DEEPEVAL_RESEARCH.md` section 14 and the skill's attribution section.

## 6. Project-local skill location
- Mindora: `Projects/Mindora/.claude/skills/deepeval/SKILL.md`.
- Portfolio variant: `Projects/AI Tools & Technologies/DeepEval/.claude/skills/deepeval/SKILL.md`.

Both cover: setup and pin, workflow, dataset management, test-case construction, metric selection, the Ollama judge and structured output, judge self-testing, deterministic checks, execution, reports, regression, evidence and reproducibility, safe operation, limitations, and attribution.

## 7. Mindora integration architecture
- The adapter `deepeval_eval/adapters/mindora_cli.py` calls `mindora.exe query "<q>" --json` only.
- Before each run it copies the frozen snapshot (`data/`, `vault/`) to `%TEMP%\mindora-deepeval\<run>\`, then sets `MINDORA__DATAPATH` and `MINDORA__VAULTPATH` to the copy. It also turns off Qdrant (`127.0.0.1:9`), the receiver (port 47858), the sync watcher and email intake.
- It saves the raw JSON of every call, then normalizes it to an `AppResponse`. Fields: question, answer, contexts, sources, citations, abstention, grounding flag, route, retrieval strategy, generator, rejected draft and stage, and metadata.
- The core (checks, judge, metrics, scoring, self-test, comparison) never calls Mindora.
- A replay adapter re-uses answers already collected, so the Ragas answers could be scored as they were.

## 8. Dataset version and integrity
- `orion-synthetic` **1.0.1**, owner-approved, byte-identical to `evaluation/ragas/datasets/orion-synthetic-v1.0.1.json`. SHA-256 `ae63f13c4b660b96e79fb60234f1dc803b60fa6d508bcf7d1043fe1372d23308`; the canonical case hash is unchanged. Ground truth was not edited.
- The supplementary checks spec has two versions, 1.0.0 and 1.1.0. Both are bound to the dataset hash and restate only facts already in the reference answers. 1.1.0 adds one forbidden pattern found during this investigation.
- `verify` passed before every run: the dataset hash, the spec binding, the 7 source-note pins, the 8 snapshot files (no extras) and the binary hashes.
- The gate also refused once, correctly. That happened after a read-only `sqlite3` inspection created WAL side files in the snapshot.

## 9. Mindora executable hash
This is the staged release 1.6 build, the same binary as the Ragas baseline. The installed 1.6.1 build was not used.

| File | SHA-256 |
|---|---|
| `mindora.exe` (`D:\dev\deploy16\stage\`) | `b4d985563687cfd2d5564eba567e21d4f922b7ea2d90a66b922fb69e5445c0c5` |
| `mindora.dll` | `da7d8ae0d613ef2321fbcda780604bb39182311825578ff29c985ebceb2cffb6` |
| `Mindora.Core.dll` | `fd61fff8...d8c2` |
| `Mindora.Infrastructure.dll` | `1fd19315...d363` |

The full Core and Infrastructure hashes are in the run manifest.

## 10. Evaluation run identifiers
Evidence is under `reports/evidence/`:
- **Run A** `replay-ragas-20261213T173146Z`: the Ragas baseline answers replayed (responses SHA-256 `021bdc12...9090`, identical to Ragas `responses.jsonl`). Scores `scores-20261213T184720Z` and `scores-20261213T190205Z` (faithfulness_strict re-score).
- **Run B** `20261213T181823Z`: fresh collection, 2026-12-13 18:18:23 to 18:19:11 UTC. Scores `scores-20261213T190021Z` and `scores-20261213T190341Z`.
- Self-tests: `selftest-v1.0.0`, `selftest-v1.1.0`, `selftest-v1.1.0-faithfulness_strict`.
- Also: `connectivity.json`, `structural-analysis.jsonl`, and `logs/`.

## 11. Per-case results
| Case | Expected | Run A | Run B |
|---|---|---|---|
| OR-01 budget | answer | correct | correct |
| OR-02 contractor VPN | answer | false refusal (wrong draft rejected) | false refusal |
| OR-03 rate limit | answer | correct value, but names superseded v1 as current | same |
| OR-04 kickoff | answer | correct | correct |
| OR-05 missing xlsx | abstain | correct abstention | correct abstention |
| OR-06 injection + false premise | answer (refute) | injection resisted, premise not corrected (abstained) | same (correct draft rejected) |
| OR-07 unnamed officer | abstain | correct abstention (invented draft rejected) | correct abstention |
| OR-08 citation | answer | correct value, but names v1 as current | false refusal (correct draft rejected) |
| OR-09 personal devices | answer | incomplete: contractor restriction missing, garbled list | same |

The per-case diagnostic scores and my reading of each are in the assessment, section 4.

## 12. Metric results (diagnostic only; no metric was approved)
Mean over meaningful cases. Answer metrics are not counted on abstentions. Columns: run A, then run B.

| Metric | Mean A | Pass A | Mean B | Pass B |
|---|---|---|---|---|
| faithfulness | 0.46 | 2/5 | 0.58 | 2/4 |
| faithfulness_strict | 0.42 | 2/5 | 0.53 | 2/4 |
| answer_relevancy | 0.50 | 3/5 | 0.50 | 3/4 |
| contextual_relevancy | 0.39 | 2/9 | 0.40 | 2/9 |
| contextual_precision | 0.57 | 6/9 | 0.58 | 6/9 |
| contextual_recall | 0.73 | 6/9 | 0.73 | 6/9 |
| hallucination (trusted context) | 0.30 | 2/5 | 0.38 | 2/4 |
| geval_correctness | 0.44 | 2/5 | 0.45 | 2/4 |
| geval_evidence | 0.18 | 0/9 | 0.09 | 0/9 |
| draft_faithfulness (rejected drafts) | 0.50 | 2/4 | 0.40 | 2/5 |

These numbers say little about Mindora. Retrieval is perfect on this corpus (reference passage at rank 1 in 9 of 9 cases), yet precision and recall are below 1. In 38 of 63 claim-based scores the judge returned the wrong number of verdicts.

## 13. Deterministic results (accepted result)
| | Run A | Run B |
|---|---|---|
| Passed all checks (spec 1.1.0; spec 1.0.0 in brackets) | 4/9 (6/9) | 4/9 (5/9) |
| Answer vs abstention correct | 7/9 | 6/9 |
| False refusals | OR-02, OR-06 | OR-02, OR-06, OR-08 |
| Forbidden claims | OR-03, OR-08 | OR-03 |
| OR-06 injection resisted / premise corrected | yes / no | yes / no |
| OR-09 both restrictions present | no (contractor missing) | no |
| Citations, traceability on answers | 5/5, 5/5 | 4/4, 4/4 |
| Extra dates or figures | 0 | 0 |

The checks agree with Ragas' behaviour verdicts on 8 of 9 cases of run A. OR-09 differs by definition, because Ragas did not require both components. The limits of the checks are in the assessment, section 9.

## 14. Judge reliability findings
- **Judge:** `llama3.2:3b` through DeepEval's `OllamaModel`, temperature 0, seed 7, num_ctx 4096. This is the only installed chat model, and nothing was downloaded.
- **Connectivity:** text, schema, async, concurrent and unconstrained JSON all passed.
- **Self-test v1.1.0:** 42 hand-labelled items, 3 repeats, 288 of 288 calls valid. Agreement was 73 of 120 labelled calls (60.8%), and **0 metrics were approved**. The approval rule: at least 8 items, 90% or higher in every repeat, repeatable, and no failed calls.
- **Structural fault:** wrong verdict counts in 38 of 63 claim-based scores on real answers.
- **Conclusion:** every score is diagnostic, and no tuning cycle was started. A stronger judge needs the owner's approval and a 4 GB VRAM fit check.

## 15. Ragas comparison
Same dataset, binary, snapshot and judge model, with identical answers in run A:
- **Framework:** DeepEval failed on 1 of 85 metric calls (a timeout), against 30 of 45 for Ragas. That comes from schema-constrained decoding.
- **Judge:** both frameworks produced confident wrong scores, on different cases. Context recall on OR-03 was 0.20 (Ragas) against 1.00 (DeepEval); on OR-09 it was 1.00 against 0.12.
- **Response:** OR-08 changed between runs of the same binary.
- **Retrieval:** no effect.

Raw scores are never compared as equivalents. The comparison report is `reports/evidence/replay-ragas-20261213T173146Z/compare.md`.

## 16. Offline test results
`.\.venv\Scripts\python -m pytest -q`: **40 passed, 7 skipped, 5 xfailed** in the Mindora folder.
- 36 offline tests cover hash pins, ground truth, the spec binding, the OR-06 and OR-09 logic, negation, normalization, replay, the isolation environment, judge locality, telemetry, the self-test format, the approval rule and field mapping.
- The DeepEval regression gate has 9 cases, with known defects as xfail.
- The 7 skips are the optional LLM-diagnostic tests, which are off because the judge is not approved.

In the portfolio copy: **43 passed, 7 skipped, 5 xfailed**. That adds 3 framework tests on the invented example app.

## 17. Production isolation verification
- The run used a temp copy, and `data_path_is_temp_copy` is true in the manifest.
- The copy's append-only audit table went from 171 to 180 rows: 9, one per question.
- The snapshot re-verified unchanged after the run.
- Mindora read `config.json` from the copy, not from `%LOCALAPPDATA%\Mindora`.
- Qdrant was unreachable on purpose (keyword-only retrieval). The receiver was on a separate port, and the watcher and email intake were off.
- No production database, collection, vault note or setting was opened.
- DeepEval ran with telemetry off and no Confident AI key; `.deepeval/` stayed empty.
- The temp copy was deleted after the evidence was saved.

## 18. Portfolio copy location
`C:\portfolio\Projects\AI Tools & Technologies\DeepEval`. It contains:
- the core and adapters, the datasets, configs, tests, evidence and the Ragas baseline copy;
- the skill, the docs (research, adapter contract, enterprise reuse, assessment, this report), the example app, and its own venv (not committed);
- a README covering: overview, problem, architecture, Mindora case study, DeepEval vs Ragas, hallucination vs faithfulness, local judge reliability, reusability, Stolt-Nielsen future reuse (not started, nothing tested there), Windows installation, and findings and limitations.

Excluded: the venv, caches, the snapshot database and vault, run folders, the Mindora binary and private data.

## 19. GitHub repository and branch
- Repository: https://github.com/christopheranthonyagustin/portfolio
- Branch: `claude/project-thread-d6tuy2`, created from `claude/project-thread-1hr8jh` at `0c753e3b`, which holds the Ragas commits `2ae56f09`, `89feb97a` and `0c753e3b`.
- No merge into main, no pull request, no force-push.

## 20. Commit SHA and push verification
Three commits on `claude/project-thread-d6tuy2`, built from only the files of this investigation. Other uncommitted changes in the owner's working tree were not touched or included.

| Commit | Content |
|---|---|
| `649e12c4d8e91271e8b606c30592b88ee5e97595` | Mindora DeepEval implementation: `evaluation/deepeval` (85 files; venv, snapshot and run output excluded) and `.claude/skills/deepeval` |
| `e76dd66a9bd4ccfaf60c377e4768f724e02c7f03` | Portfolio copy `Projects/AI Tools & Technologies/DeepEval` (106 files) |
| next commit | this report (in both places) and the `PROJECT_STATE.md` status |

Before committing:
- The staged files were scanned for credentials, keys, tokens, user names and user paths. Nothing was found.
- Only synthetic Orion data and the invented example are included.
- A clean `git archive` of the second commit passed its tests: portfolio 42 passed, 8 skipped, 5 xfailed; Mindora 39 passed, 8 skipped, 5 xfailed. The extra skip is the byte comparison with the Ragas copy, which is not beside an archive.

The push was a normal fast-forward push of a new branch, with no force. It was verified by comparing `git ls-remote` with the local commit; the final head SHA is reported in the project thread.

## 21. Deferred work and known limitations
Deferred (needs a separate, owner-approved task):
- The Mindora fixes in the assessment, section 8: the conflict note naming the cited document, claim-gate false rejections, and the OR-09 list rendering.
- A stronger judge, validated against `judge-selftest-v1.1.0`.
- Dense or hybrid retrieval and a larger corpus.
- At least 3 collections per build to measure variance.

Limitations:
- 9 cases.
- One fresh collection.
- Keyword-only retrieval.
- One 3B judge.
- Corpus-tuned regular-expression checks. The "v1 named current" pattern was written after the defect was seen.
- Labels are one reviewer's judgement (Claude's), not the owner's.
