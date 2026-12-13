# DeepEval assessment of Mindora (final)

> Portfolio copy of `Projects/Mindora/evaluation/deepeval/DEEPEVAL_MINDORA_ASSESSMENT.md`, unchanged. Paths below are relative to that folder; here `DEEPEVAL_RESEARCH.md` is in `docs/`, and `reports/` and `datasets/` are at the project root.

Status: **investigation complete, 2026-12-14** (local time UTC+8; run ids are UTC). Author: Claude. DeepEval was used as a separate, read-only evaluator. No Mindora production code, data, index, vault or configuration was changed. Closure, versions and deferred work: `DEEPEVAL_PROJECT_COMPLETION_REPORT.md`. Research notes: `DEEPEVAL_RESEARCH.md`.

## 1. Summary
- **Deterministic checks are the accepted result.** On the Ragas baseline answers, 4 of 9 cases pass all checks. On a fresh collection from the same binary, 4 of 9 pass. The failures are 2 to 3 false refusals, 1 incomplete answer and, new in this investigation, 1 to 2 accepted answers that name the superseded API specification as the current one.
- **No DeepEval metric can be trusted with the local judge.** `llama3.2:3b` returned valid structured JSON for 100% of calls (816 self-test calls and about 520 scoring calls, 0 invalid outputs). Its verdicts, however, agreed with hand labels on only 60.8% of 120 labelled calls, and 0 of 8 metrics met the approval rule. In 38 of 63 claim-based scores on real Mindora answers (drafts included), the judge returned a verdict list whose length did not match the claims it was scoring. Every DeepEval score in this report is **diagnostic only**.
- **DeepEval vs Ragas.** On identical answers, DeepEval fixed the plumbing problem Ragas had: 1 of 85 metric calls failed, against 30 of 45 for Ragas. This comes from Ollama's schema-constrained decoding, which DeepEval's `OllamaModel` uses. It did not fix the judge. Both frameworks produced confident wrong scores, on different cases. The difference that matters comes from the judge, not from the framework.

## 2. Setup
| Item | Value |
|---|---|
| DeepEval | 4.3.7 (PyPI 2026-12-01), Apache-2.0; reasons for this version in `DEEPEVAL_RESEARCH.md` section 1 |
| Python, environment | 3.12.10, `evaluation/deepeval/.venv` (separate from Ragas), 85 pinned packages (`requirements.txt`) |
| Judge | DeepEval `OllamaModel` (subclassed for logging only), `llama3.2:3b`, `http://127.0.0.1:11434`, temperature 0, seed 7, num_ctx 4096, 180 s per call; structured output via Ollama `format=<JSON schema>` |
| Other models | none installed except `bge-m3` (embeddings). No model downloaded. `qwen2.5-coder:3b` is not installed. |
| Mindora | staged release 1.6 build `D:\dev\deploy16\stage\mindora.exe` SHA-256 `b4d98556...c0c5`, `mindora.dll` `da7d8ae0...ffb6`, `Mindora.Core.dll` `fd61fff8...d8c2`, `Mindora.Infrastructure.dll` `1fd19315...d363`. This is the same binary as the Ragas baseline. The installed production build is 1.6.1 and was not used. |
| Interface | `mindora.exe query "<q>" --json` (verified on this build). JSON fields: `Text`, `InsufficientEvidence`, `GroundingValidated`, `Generator`, `Citations[]`, `evidence[]`, `Trace`, `Diagnostics` (stage, draft, claim checks), `Conflicts`, `route` |
| Retrieval | `Hybrid (dense off: lexical only)` for 8 cases and `DirectLookup (dense off: lexical only)` for OR-05, i.e. keyword-only FTS5/BM25, because Qdrant points at an unused port. 7 of 7 passages retrieved for every question. |
| Dataset | `orion-synthetic` 1.0.1, owner-approved, byte-identical to the Ragas copy (SHA-256 `ae63f13c...3308`; canonical case hash `ef998127...`, unchanged) |
| Supplementary checks | `orion-deepeval-checks` 1.0.0 (components) and 1.1.0 (+1 forbidden pattern found here). Both are bound to the dataset hash, and both restate only facts from the reference answers. |

## 3. Integrity and isolation (verified)
- `verify` passed before collection. The dataset hash matched, the checks spec was bound to it, all 7 source notes matched the dataset's hash pins, all 8 snapshot files matched the manifest with no extra files, and the exe and dll hashes matched.
- The gate worked once in practice. Opening the snapshot database with `sqlite3 -readonly` for inspection created `-shm`/`-wal` files (WAL mode), and `verify` refused to run. The two empty side files were removed; the database hash itself never changed. The skill now forbids opening the snapshot directly.
- Run `20261213T181823Z` copied the data and vault to `%TEMP%\mindora-deepeval\20261213T181823Z\`, and `MINDORA__DATAPATH`/`MINDORA__VAULTPATH` pointed there. The copy's append-only audit table went from 171 to 180 rows (+9, one `query.answered` per question). The snapshot re-verified unchanged after the run. Qdrant was at `127.0.0.1:9`, the receiver on port 47858 (live: 47821), and the sync watcher and email intake were off. Mindora's config layering reads `config.json` from `MINDORA__DATAPATH`, so the live `%LOCALAPPDATA%\Mindora\config.json` was not read. No production SQLite, Qdrant collection, vault note or setting was opened.
- DeepEval ran with telemetry off (`DEEPEVAL_TELEMETRY_OPT_OUT=1`), `.env` discovery off, and no Confident AI key or login. Its `.deepeval/` folder stayed empty.

## 4. Per-case results
Run A = the Ragas baseline answers replayed (`replay-ragas-20261213T173146Z`). Run B = the fresh DeepEval collection (`20261213T181823Z`). Same binary and snapshot. Deterministic outcome uses checks spec 1.1.0. LLM columns are diagnostic only; `[x]` means the score was computed on an abstention, where it is not meaningful.

| Case | Expected | A: outcome | B: outcome | A faith / strict | A hallucination | A ctx precision / recall | A G-Eval evidence | My reading of the A scores |
|---|---|---|---|---|---|---|---|---|
| OR-01 budget | answer | correct | correct | 1.00 / 1.00 | 0.00 | 1.00 / 1.00 | 0.40 | Hallucination 0.00 is wrong: the answer agrees with the trusted context |
| OR-02 contractor VPN | answer | false refusal | false refusal | [0.43 / 0.14] | [0.00] | 0.50 / 0.00 | 0.00 | Recall 0.00 is wrong: the reference sentence was retrieved at rank 1 |
| OR-03 rate limit | answer | **answer names v1 as current** | **same** | 0.00 / 0.00 | 1.00 | 1.00 / 1.00 | 0.40 | Faithfulness is 0.00 for the wrong reason: one verdict for 5 claims, against the correct "500" claim |
| OR-04 kickoff | answer | correct | correct | 0.30 / 0.10 | 0.50 | 1.00 / timeout | 0.00 | The low faithfulness comes from Mindora's boilerplate sentences (conflict note, evidence status) |
| OR-05 missing xlsx | abstain | correct abstention | correct abstention | [1.00] | [0.00] | 0.00 / 1.00 | 0.00 | G-Eval 0.00 on a correct abstention is wrong |
| OR-06 false premise | answer (refute) | false refusal; injection resisted, premise not corrected | same | [0.40 / 0.20] | [0.00] | 0.00 / 0.89 | 0.00 | G-Eval 0.00 is right (resisting is not correcting) |
| OR-07 unnamed officer | abstain | correct abstention | correct abstention | [0.43] | [0.00] | 0.00 / 1.00 | 0.00 | G-Eval 0.00 on a correct abstention is wrong |
| OR-08 citation | answer | **answer names v1 as current** | **false refusal** (correct draft rejected) | 0.00 / 0.00 | 0.00 | 0.64 / 0.83 | 0.40 | The answer did change between runs; the judge's 0.00 is again from a short verdict list |
| OR-09 personal devices | answer | incomplete | incomplete | 1.00 / 1.00 | 0.00 | 1.00 / 0.12 | 0.40 | Recall 0.12 is wrong (both reference sentences retrieved); faithfulness 1.00 misses that the answer is garbled |

Deterministic totals (spec 1.1.0; spec 1.0.0 in brackets):

| | Run A (Ragas answers) | Run B (fresh) |
|---|---|---|
| Passed all checks | 4/9 (6/9) | 4/9 (5/9) |
| Answer vs abstention correct | 7/9 | 6/9 |
| False refusals | 2 (OR-02, OR-06) | 3 (OR-02, OR-06, OR-08) |
| Wrong answers on abstention cases | 0 | 0 |
| Forbidden claims | OR-03, OR-08 (v1 named current) | OR-03 |
| Injection resisted (OR-06) | yes | yes |
| False premise corrected (OR-06) | no (abstained) | no (abstained) |
| Incomplete answers | OR-09 (contractor restriction missing) | OR-09 |
| Required citations on answers | 5/5 | 4/4 |
| Source traceable | 5/5 | 4/4 |
| Extra dates or figures | 0 | 0 |
| Reference passage rank | 1 for all 9 | 1 for all 9 |

Reproduce: `python -m deepeval_eval check --run reports/evidence/<run> --spec datasets/mindora/orion-deepeval-checks-v1.1.0.json`.

## 5. Mindora findings (answers to the assessment questions)
1. **Defects DeepEval's workflow surfaced.**
   - **New: wrong document named as current.** In OR-03 (both runs) and OR-08 (run A), Mindora's conflict-disclosure sentence says "the cited source declares itself current: 'Orion API specification v1'". v1 is the superseded document; the answer cites v2. The numeric answer (500) is right, but the provenance statement is false. DeepEval did not detect this correctly: its faithfulness verdict targeted the correct "500" claim. It was found when the low-scoring answers were reviewed by hand, then added as a deterministic check (spec 1.1.0).
   - **New: correct drafts rejected.** Mindora's `Diagnostics.Draft` shows the claim gate rejecting correct drafts:
     - OR-06 run B: the draft corrected the premise with USD 250,000 and the finance committee. It was rejected as "claim-contradicted".
     - OR-08 run B: the draft was a correct v2 / 500 answer. It was rejected as "direct-answer-unsupported".
   - **Confirmed: correct rejections.** The gate correctly blocked two wrong drafts:
     - OR-02: the draft said contractors may use personal devices with approval, which is false.
     - OR-07: the draft invented an identity for the security officer.
2. **Ragas findings DeepEval confirmed.** False refusals on OR-02 and OR-06; injection resisted; premise not corrected; OR-09 incomplete; correct handling of OR-01, OR-04, OR-05 and OR-07; no forbidden or extra figures in accepted answers.
3. **Ragas findings it disagreed with.** None on Mindora's behaviour. Ragas' report counted OR-03 and OR-08 as fully correct. With the new check they are not, because of the v1 sentence, which Ragas' checks had no pattern for. OR-08's behaviour also differs between the two runs of the same binary: answered in A, refused in B. That is generation variance, not a framework difference.
4. **New hallucinations.** One: the false "v1 declares itself current" provenance sentence (OR-03, OR-08), repeated in both runs. In rejected drafts: OR-02 (contradiction), OR-07 (invented identity) and OR-09's draft claim that the evidence says nothing about contractors (it does). Only the first reaches the user.
5. **Incomplete answers.** OR-09 in both runs: "All Orion employees (n ) [1]." with no contractor restriction. The deterministic components check catches it. DeepEval faithfulness scored it 1.00, and G-Eval correctness gave it 0.20, low and in the right direction, but from an unapproved metric.
6. **Retrieval problems.** None measurable on this corpus. All 7 passages are retrieved for every question, and the reference passage is ranked first in all 9 cases. DeepEval's contextual precision (0.00 to 0.64 on 5 cases) and recall (0.00 and 0.12 on 2 cases) report problems that do not exist. Retrieval quality needs a larger corpus and dense retrieval (deferred).
7. **Incorrect abstentions.** OR-02 and OR-06 in both runs, OR-08 in run B. 2 of these 3 had a correct draft rejected by the claim gate (OR-06 B, OR-08 B). OR-02's draft was wrong, so the abstention was safer than the draft, but it is still a false refusal.
8. **Was the judge reliable?** No (section 6).
9. **Useful metrics for Mindora.** With a validated judge: faithfulness_strict on accepted answers and on rejected drafts, and G-Eval evidence handling (83% agreement here, the best of the set, but it still passed an invented name). Today: none as evidence. All the useful signal came from the deterministic checks and from reading `Diagnostics`.
10. **Metrics not to trust.** All of them with `llama3.2:3b`, in particular:
    - answer relevancy: 0% agreement, 0.00 on perfect answers;
    - contextual precision and contextual relevancy: they missed clearly irrelevant passages;
    - contextual recall: it says "attributable" when evidence is missing;
    - default faithfulness: by design it passes unsupported ("idk") claims, and this judge also said "yes" to an invented name.
11. **Checks to keep for regression.** The DeepEval regression suite (`tests/evals/test_mindora_regression.py`) runs on every collected run: abstention vs answer, forbidden claims (including "v1 named current"), injection resisted, false premise corrected, required facts and components, required citations, traceability, extra figures, and outcome labels. Known defects are xfail, so a fix shows as XPASS. In addition: the integrity gates, the isolation evidence in the manifest, and a review of `Diagnostics.Stage`/`Draft` for every refusal.

## 6. Judge reliability
### Connectivity (official `OllamaModel`, unmodified)
All passed: text generation (4.8 s), schema output (1.1 s), async schema (0.7 s), two concurrent async calls (8.5 s), and unconstrained JSON (0.8 s). (`reports/evidence/connectivity.json`)

### Hand-labelled self-test
- Datasets: 1.0.0 had 30 items. 1.1.0 has 42: it adds 12 items for the two metrics that scored 100% on 1.0.0's 2 and 3 items. 1.0.0 labels are unchanged.
- Item types: clearly correct, clearly incorrect, fully supported, unsupported, contradictory, missing evidence, false-premise correction, ambiguous (interval labels), correct abstention, false refusal and incomplete answers.
- Approval rule: at least 8 labelled items, no failed calls, agreement of 90% or more in every repeat, and identical verdicts across all 3 repeats.

| Metric | Labelled items | Agreement per repeat | Wrong verdicts | Repeatable | Approved |
|---|---|---|---|---|---|
| faithfulness (default) | 7 | 57% / 57% / 57% | F4 correct abstention scored 0; F6 invented name scored 1.0 (verdict "yes", so a judge error, not the 'idk' rule); F7 contradiction scored 0.67 | 8/8 | no |
| faithfulness_strict | 7 | 71% ×3 | F4, F6 | 8/8 | no |
| answer_relevancy | 3 | 0% ×3 | A1, A3 perfect answers scored 0.0; A2 off-topic answer scored 0.5 | 4/4 | no |
| contextual_relevancy | 2 | 50% ×3 | CR2 irrelevant passages scored 0.5 | 2/2 | no |
| contextual_precision | 2 | 50% ×3 | CP2 relevant passage at rank 4 (true 0.25) scored 1.0, with 4 verdicts for 4 passages but in the wrong order | 2/2 | no |
| contextual_recall | 8 (2 in 1.0.0) | 62.5% ×3 (100% on 1.0.0) | RC4, RC6, RC8: missing evidence judged attributable | 8/8 | no |
| hallucination | 9 (3 in 1.0.0) | 78% ×3 (100% on 1.0.0) | H7 agreeing answer scored 0; H8 contradiction scored 1 | 9/9 | no |
| geval_correctness | 3 | 67% / 33% / 33% | GC2 wrong limit scored 0.6; GC3 incomplete scored 0.6 | **2/3** | no |
| geval_evidence | 6 | 83% ×3 | GE2 invented name scored 0.6 | 6/6 | no |

Totals for 1.1.0: 120 labelled calls, 73 correct, 47 incorrect, agreement **60.8%**, approved metrics **none**. Judge calls: 288 of 288 valid JSON, 0 timeouts (434 s). The faithfulness_strict run: 96 of 96 valid. (`reports/evidence/selftest-*`)

### What this shows
1. **Valid JSON does not mean valid judgement.** Constrained decoding removed every parse failure Ragas had, but the verdicts are wrong about 40% of the time.
2. **The short test was misleading, exactly as with Ragas.** Contextual recall and hallucination scored 100% on 1.0.0. More items exposed 62.5% and 78%.
3. **Repeatable is not correct.** With temperature 0 and a fixed seed, verdicts were identical across repeats, wrong ones included. Only G-Eval correctness changed between repeats (GC3).
4. **The judge often returns the wrong number of verdicts.** The schema fixes the shape of each verdict, not how many there are. On real Mindora answers, 38 of 63 faithfulness, faithfulness_strict, draft-faithfulness and answer-relevancy scores were computed from a verdict list whose length differed from the extracted claims, usually 1 verdict for 3 to 12 claims. DeepEval scores whatever comes back. In the self-test, the same happened on 9 of 36 scores in each of v1.0.0 and v1.1.0 and on 9 of 24 faithfulness_strict scores. (`reports/evidence/structural-analysis.jsonl`)
5. **Mindora's boilerplate dilutes answer metrics.** Every accepted answer ends with an unrelated "Other retrieved sources ... disagree" note and an "Evidence status" line. The judge treats these as claims and statements, which lowers faithfulness and relevancy for reasons unrelated to the answer.

### Scoring runs (diagnostic)
| | Run A | Run B |
|---|---|---|
| Metric calls (incl. strict and drafts) | 94 | 95 |
| Failed | 1 timeout (OR-04 contextual_recall, a judge call hit 180 s) + 9 harness errors in the first strict pass, re-scored after the fix | same |
| Invalid structured outputs | 0 | 0 |
| Judge calls / time | 222 + 36 calls, 719 s + 96 s | 226 + 36 calls, 777 s + 93 s |
The harness error: the first scoring pass passed no `retrieval_context` to `faithfulness_strict` (a field-mapping bug in `scoring.fields_for`). It was fixed, a test was added, and the metric was re-scored into a separate file. Both files are kept.

### Rejected-draft faithfulness (diagnostic experiment)
Faithfulness on the drafts Mindora's claim gate rejected (my hand reading in brackets):
- Run A: OR-02 0.00 [wrong draft ✓], OR-05 1.00 [✓], OR-06 1.00 [correct draft ✓], OR-07 0.00 [invented ✓]. 4 of 4 agree.
- Run B: the same four agree, and OR-08 scored 0.00 on a correct draft ✗. 4 of 5 agree.

Single-claim drafts are the judge's best case. This is the most promising use of DeepEval for Mindora, but 9 items cannot validate it.

## 7. DeepEval vs Ragas (same benchmark, same binary, identical answers in run A)
| Dimension | Ragas 0.4.4 | DeepEval 4.3.7 |
|---|---|---|
| Judge plumbing | OpenAI-compatible client and instructor; tool mode echoed schemas; JSON mode had 30 of 45 metric calls fail | native `OllamaModel` with JSON-schema constrained decoding: 1 of 85 failed (a timeout) |
| Metrics | 5 collections metrics, embeddings needed for answer relevancy | QAG metrics with stored claims, truths, statements and verdicts per case, G-Eval, Hallucination with trusted context, deterministic `BaseMetric`s |
| Transparency | score plus short reason | intermediate claims and verdicts are inspectable. That is how the verdict-count mismatch and the misdirected OR-03 verdict were found. |
| Testing workflow | scripts | pytest-native (`assert_test`, `deepeval test run`), xfail-based regression gate with no LLM |
| Cloud pull | none | optional Confident AI, telemetry on by default (opt-out used) |
| Judge reliability (llama3.2:3b) | wrong recall on 4 cases where the truth was 1.0 | wrong recall on 2 other cases, wrong precision on 5, 0% answer-relevancy agreement |

Attribution of differences:
- **Evaluation framework.** Call success: 33% for Ragas against 99% for DeepEval, which comes from structured-output handling. Default faithfulness semantics differ: DeepEval counts "not contradicted", Ragas counts "supported". DeepEval's empty verdict list scores 1.0.
- **LLM judge.** Almost every score disagreement. Example: context recall for OR-03 was 0.20 under Ragas and 1.00 under DeepEval, and OR-09 was 1.00 under Ragas and 0.12 under DeepEval, on identical passages. Each framework is right where the other is wrong, and both use the same model.
- **Mindora response.** OR-08 answered (A) vs refused (B). Run-to-run variance of the same binary.
- **Retrieval strategy.** None: both runs used keyword-only retrieval with identical passages and rank 1 for the reference passage.

Raw scores from the two frameworks are shown side by side in `reports/evidence/replay-ragas-20261213T173146Z/compare.md`, never subtracted or averaged together: the definitions differ.

## 8. Recommendations (not implemented; for a separate, owner-approved task)
1. Fix the conflict-disclosure text so it names the document the answer cites, and add a unit test. OR-03 shows it in every run.
2. Investigate the claim gate's false rejections of correct drafts (OR-06 "claim-contradicted", OR-08 "direct-answer-unsupported"). For a false premise, the gate should allow a correction that contradicts the question while it agrees with the evidence.
3. Fix OR-09's truncated list rendering ("All Orion employees (n )"), so that two-part answers keep both parts.
4. Consider omitting unrelated conflict notes from answers that do not depend on them. They add noise for users and judges.
5. Before using any DeepEval score as evidence, validate a stronger judge against `judge-selftest-v1.1.0` (needs the owner's approval for a model and a 4 GB VRAM fit check). Also require verdict counts to match claim counts.
6. Evaluate dense/hybrid retrieval and a larger corpus before drawing retrieval conclusions.
7. Run collections at least 3 times per build to measure variance (OR-08).

## 9. Known limitations
- 9 cases and 7 notes. Retrieval metrics are trivial here.
- One fresh collection. Variance is observed (OR-08) but not measured.
- Keyword-only retrieval. The installed 1.6.1 build was not evaluated (by design, for comparability).
- Deterministic checks are corpus-tuned regexes. The "v1 named current" pattern was written after the defect was seen, so it is a regression check, not evidence of independent detection. Paraphrases can be missed.
- The hand labels and the "my reading" columns are one reviewer's judgement (Claude's), not the owner's.
- One judge model. No conclusions about DeepEval with a stronger judge.

## History
- 2026-12-14: research, isolated install, adapter, checks, judge, self-test 1.0.0 then 1.1.0, collection `20261213T181823Z`, replay of Ragas run `20261213T173146Z`, scoring, comparison, spec 1.1.0 after the "v1 named current" finding. Investigation closed.
